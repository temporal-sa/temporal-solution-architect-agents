# Architecture

## Components

```mermaid
flowchart LR
  subgraph client["Demo control plane (ASP.NET Core)"]
    ui["Web UI"]
    api["REST API + RunMonitor"]
    sup["Worker supervisor"]
  end

  subgraph temporal["Temporal Service (dev server, self-hosted or Temporal Cloud)"]
    hist[("Event histories")]
    tq1["sa-orchestrator"]
    tq2["sa-dotnet-agents"]
    tq3["sa-python-agents"]
  end

  subgraph w1["orchestrator worker (.NET)"]
    wf1["SolutionArchitectureWorkflow"]
    wf2["DesignRefinementWorkflow (child)"]
  end

  subgraph w2["dotnet-agents worker (.NET)"]
    a2["architect_agent"]
    a4["approval_agent"]
    a5["documentation_agent"]
    tools["azure_region_check, azure_cost_estimate,<br/>azure_policy_check, azure_publish_document"]
  end

  subgraph w3["python-agents worker (Python)"]
    a1["requirements_agent"]
    a3["waf_review_agent"]
  end

  llm["Model: Claude (Claude API or Microsoft Foundry),<br/>OpenAI or Azure OpenAI"]
  az["Azure APIs (mocked by MockAzureCloud)"]

  ui --> api
  api -- "start, query, update, describe" --> temporal
  sup -. "start / kill processes" .-> w1 & w2 & w3
  w1 -- "poll" --> tq1
  w2 -- "poll" --> tq2
  w3 -- "poll" --> tq3
  a1 & a2 & a3 & a4 & a5 --> llm
  tools --> az
```

- **Workers** only make outbound connections: they long-poll their Task Queue, run the code, and report results.
- **The workflow never calls a model or Azure.** It schedules Activities by name; Temporal routes each to a
  worker polling the right Task Queue. That is how a .NET workflow uses Python agents.
- **Tool calls are Activities too.** Region availability, pricing, policy evaluation and publishing each run as
  their own Activity with their own timeout and retry policy, so a throttled Azure API never re-runs the model
  call before it.
- **The control plane** is demo tooling. It starts workflows with the Temporal client, reads state, and
  supervises worker processes so they can be killed from the browser. In production, Kubernetes or Azure
  Container Apps plays the supervisor role; Temporal needs none of it to recover work.

## One run, step by step

```mermaid
sequenceDiagram
  autonumber
  participant UI as Control plane
  participant T as Temporal Service
  participant O as Orchestrator (.NET)
  participant P as Python agents
  participant D as .NET agents

  UI->>T: StartWorkflow(SolutionArchitectureWorkflow)
  T->>O: workflow task
  O->>T: schedule requirements_agent on sa-python-agents
  T->>P: activity task
  P-->>T: heartbeats (progress), then result
  O->>T: start child DesignRefinementWorkflow (round 1)
  loop until WAF passes or budget is spent
    T->>D: architect_agent (design vN)
    D-->>T: design
    par Azure checks
      T->>D: azure_region_check (design vN)
    and
      T->>D: azure_cost_estimate (design vN)
    end
    T->>P: waf_review_agent (design vN + Azure results)
    P-->>T: heartbeat per pillar (checkpoint), then review
  end
  O->>T: schedule azure_policy_check, then approval_agent
  T->>D: azure_policy_check, approval_agent
  alt rejected, or Azure Policy deny, and rounds remain
    O->>T: start child DesignRefinementWorkflow (round 2) with feedback
  else human sign-off required
    UI->>T: UpdateWorkflow(SubmitHumanDecision)
  end
  O->>T: schedule documentation_agent
  T->>D: documentation_agent (checkpoint per section)
  O->>T: schedule azure_publish_document
  T->>D: azure_publish_document
  O->>T: complete workflow
```

Every arrow into the Temporal Service is persisted before anything else happens. A worker that dies after
step N leaves steps 1…N in the event history; the next worker continues from N+1.

## Shared contracts across languages

- .NET serializes with `JsonNamingPolicy.SnakeCaseLower` (see `TemporalJson` in
  `SolutionArchitect.Contracts/Infrastructure.cs`); Python dataclasses use snake_case field names. The same
  JSON flows both ways through Temporal's default JSON payload converter.
- Every field has a default, nulls are omitted, and only strings, integers, booleans, lists and nested objects
  are used, so either side can add a field without breaking the other.
- Activity names are constants (`ActivityNames` in .NET, `@activity.defn(name=...)` in Python).
- Model output is constrained by the same JSON schemas on both sides (`prompts/schemas/*.json`): Claude
  structured outputs (`output_config.format`) or OpenAI's strict `json_schema` response format.

## Models and Azure APIs

**Models.** `LLM_PROVIDER` selects the model for both workers: `anthropic` (default; the Claude API, or Claude
in Microsoft Foundry by pointing `ANTHROPIC_BASE_URL` at `https://<resource>.services.ai.azure.com/anthropic`),
`openai`, `azure_openai`, or `mock` (offline, deterministic). The clients
(`ChatCompletionClient.cs`, `llm.py`) translate HTTP results into Temporal failure types:

| HTTP result | Temporal failure | Retried? |
|---|---|---|
| 429, 5xx, 529 overloaded, network error, timeout | `RateLimitError` / `ModelServiceError` / `ModelTimeoutError` | Yes, with backoff (Retry-After honoured in Python) |
| Output that doesn't parse or match the schema | `InvalidModelOutputError` | Yes |
| 400, 401, 403, 404, missing key | `ConfigurationError` / `ModelRequestError` | No: the run fails fast with the reason |
| Refusal, or output cut off at `max_tokens` | `ModelRefusalError` / `ModelOutputTruncated` | No |

**Azure APIs.** Every Azure call goes through `IAzureCloud`, implemented by `MockAzureCloud`:

| Method | Activity | Real API it stands in for |
|---|---|---|
| `CheckRegionAvailabilityAsync` | `azure_region_check` | Resource provider locations, `Microsoft.Compute/skus`, Azure OpenAI model availability per region |
| `EstimateCostAsync` | `azure_cost_estimate` | Azure Retail Prices API (`https://prices.azure.com/api/retail/prices`) |
| `EvaluatePolicyAsync` | `azure_policy_check` | Azure Policy Insights `checkPolicyRestrictions`, or a what-if deployment of the generated Bicep |
| `PublishDocumentAsync` | `azure_publish_document` | Azure Blob Storage (`Azure.Storage.Blobs` with `DefaultAzureCredential`) |

The mock is deterministic: a small service and region catalog, a price list with SKU and region factors, and
a landing-zone initiative (allowed locations, Key Vault, private endpoints for data services, diagnostics,
Defender, geo-redundant backup). The `simulated_policy_violation_rounds` run option injects a deny for demos.
To call a subscription, implement the interface and register it in the .NET agent worker's `Program.cs`; the
workflows, retries and UI don't change.

## What fails, and what Temporal does

| Failure | Detection | Recovery | Work lost |
|---|---|---|---|
| Agent worker process dies mid-activity | Heartbeat timeout (10s) | Activity retried on any worker polling the queue | Only the unfinished part of that one step; checkpointed agents resume |
| Orchestrator worker dies | Workflow task / sticky queue timeout (~5s) | Next orchestrator worker replays history and continues | None; running activities complete independently |
| All workers down | Nothing to detect: tasks wait in queues | Workers poll again on restart | None |
| Model returns 429 / times out / bad JSON | Activity throws `ApplicationFailureException` / `ApplicationError` | Retry policy with backoff (Retry-After honoured in Python) | Only that call |
| Azure API throttles (429) or is unavailable (503) | Tool Activity fails | Tool retry policy (1s, doubling, up to 10 attempts) | Only that tool call; the model call before it is kept |
| Azure Policy returns a deny | Workflow code checks the result | Approval is blocked; the violation goes back to the Architect in a new round | None |
| Bad configuration (401, missing key) | Non-retryable error type | Activity fails fast; workflow marks the stage failed | Run stops with a clear error |
| Temporal Service restarts (dev server) | Clients see connection errors | Workers and clients reconnect; state was on disk | None |
| Human never answers | Durable timer (`HumanApprovalTimeoutMinutes`) | Treated as "changes requested" by `system` | None |

Agents don't need to be idempotent for the orchestration to be correct: a step that completed is never
re-executed. A step that crashed part-way *is* retried, which is why external side effects (tickets, commits)
should use idempotency keys such as the workflow ID plus activity ID.

## How the UI knows what's happening

`RunMonitor` combines three sources once per second:

1. **Workflow Query** `GetState()`: the pipeline as the workflow sees it: stages, design rounds, artifacts,
   and the events the workflow recorded. Queries are answered by a workflow worker, so they pause while the
   orchestrator is down; the UI then shows the last known state.
2. **`DescribeWorkflowExecution`** on the parent and the current child: pending activities with attempt
   number, last failure, last worker identity and heartbeat details (progress and checkpoints). This is served
   by the Temporal Service itself, so it keeps working when every worker is gone.
3. **Worker supervisor events**: process kills, crashes and restarts.

Attempt changes seen in (2) become timeline entries such as "attempt 1 failed (Heartbeat timeout) → Temporal
scheduled attempt 2".

## Deploying on Azure

```mermaid
flowchart LR
  user["Architects / requesters"] --> app

  subgraph azure["Azure subscription"]
    subgraph aca["Azure Container Apps (or AKS)"]
      app["API / portal / Teams bot<br/>(Temporal client)"]
      orch["Orchestrator workers"]
      dn["Agent workers (.NET)"]
      py["Agent workers (Python)"]
    end
    foundry["Microsoft Foundry<br/>Claude or Azure OpenAI deployments"]
    arm["Azure Resource Manager,<br/>Policy Insights, Retail Prices"]
    blob[("Blob Storage<br/>large artifacts")]
    kv["Key Vault"]
    mon["Azure Monitor / App Insights"]
  end

  tc["Temporal Service<br/>(Temporal Cloud, or self-hosted on AKS)"]

  app -- "start / query / update" --> tc
  orch & dn & py -- "outbound gRPC (TLS)" --> tc
  dn & py -- "managed identity, Private Link" --> foundry
  dn -- "managed identity" --> arm
  dn & py --> blob
  orch & dn & py -.-> mon
  app & orch & dn & py -.-> kv
```

- One container app (or deployment) per Task Queue. Scale agent workers on CPU or on Task Queue backlog;
  the orchestrator needs very little capacity.
- The Temporal Service is either Temporal Cloud or a self-hosted cluster on AKS with PostgreSQL. The
  application code is identical; only `TEMPORAL_ADDRESS`, `TEMPORAL_NAMESPACE` and credentials change.
- Workers authenticate to Foundry with managed identity (`ANTHROPIC_AUTH=entra` for Claude in Foundry,
  `AZURE_OPENAI_AUTH=entra` for Azure OpenAI) and need no inbound ports.

## Production checklist

- **Payload size.** Temporal payloads default to a 2 MB limit and every result is stored in history. Keep large
  artifacts (long documents, diagrams, retrieved context) in Blob Storage and pass references.
- **Encryption.** Add a payload codec (`IPayloadCodec` / `PayloadCodec`) so business data is encrypted before it
  leaves your workers; run a codec server for the Temporal UI.
- **Versioning.** Use Worker Versioning or patching (`Workflow.Patched`) when changing workflow logic with runs
  in flight; activities can change freely as long as their contracts stay compatible.
- **Timeouts and retries.** Size `StartToCloseTimeout` to the slowest model call, keep `HeartbeatTimeout` short,
  classify configuration errors as non-retryable, and cap attempts or use `ScheduleToCloseTimeout` for cost
  control.
- **Side effects.** Make external writes idempotent (workflow ID + activity ID as the key).
- **Observability.** Enable the SDK OpenTelemetry interceptors and metrics; search runs with custom Search
  Attributes (for example stage, scenario, requester).
- **Testing.** Use the SDK test environments (time-skipping for long waits) and replay tests against
  recorded histories before deploying workflow changes.
- **Workflow history growth.** Long-lived agent sessions should use Continue-As-New; one design run like this one
  stays far below the limits.
