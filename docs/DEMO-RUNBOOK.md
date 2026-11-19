# Demo runbook: 60-minute technical deep dive

A talk track for presenting this demo to a team that is building, or planning, a multi-agent AI system. It
covers three topics:

1. Failure recovery: an AI pipeline that survives crashes and outages without losing or repeating finished work.
2. How a multi-agent design maps to Temporal Workflows and Activities.
3. Where the client, the workers and the Temporal Service sit in an Azure and Microsoft Foundry deployment.

Timings assume Claude (`claude-sonnet-5-5`, `LLM_EFFORT=low`). A golden-path run takes a few minutes and
model output differs from run to run: the number of design iterations, the scores and the findings change.
The recovery behaviour does not, and that is worth saying out loud.

---

## Before the call (30 minutes ahead)

- [ ] `.env` has `ANTHROPIC_API_KEY`. `./demo doctor` shows the model as configured, then `./demo up`. The
      **Model** badge in the top bar must not be red.
- [ ] Run **Golden path** once end to end. It warms up the JIT and the dev server, confirms the key works and
      leaves a finished run you can fall back on if the network misbehaves.
- [ ] Optionally start the Golden path a second time just before the call so a completed, recent run is in
      *Recent runs* to open while you talk.
- [ ] Browser: demo UI (<http://localhost:5080>) and Temporal UI (<http://localhost:8233>) in two tabs, zoom 110–125% for screen sharing.
- [ ] Terminal (optional but effective): `./demo logs python-agents -f` in a visible window, so the audience sees the worker die and come back.
- [ ] Have the code open at `SolutionArchitectureWorkflow.workflow.cs`, `DesignRefinementWorkflow.workflow.cs`,
      `AgentActivityOptions.cs`, `src/python/sa_agents/activities.py` and `AzureApis/IAzureCloud.cs`.
- [ ] Silence notifications. Close unrelated apps that might steal ports 5080, 7233 or 8233.
- [ ] If the audience has a scenario of its own, paste its description into *Business input* for one run.
- [ ] **Plan B:** if the model endpoint is down or rate limited on the day, set `LLM_PROVIDER=mock` in `.env`
      and `./demo down && ./demo up`. Every scenario works the same way offline, with identical timing.

Reset between rehearsals with `./demo down && rm -rf .run && ./demo up` (clears workflow history).

---

## 0:00–0:05 Context

**Say:** "This is a pipeline of five agents: requirements, Azure design, a WAF review loop, approval and
documentation. It is realistic enough to discuss a real PoC rather than a toy example. The orchestration
is a .NET workflow; two agents run in a Python worker and three in a .NET worker. The agents call Claude for
real. The Azure APIs they need (region availability, pricing, Azure Policy, Blob Storage) are mocked behind
one interface, because the interesting part is how the calls are orchestrated, not the subscription."

**Show:** the drawing in the UI; point at the language tags, the Model and Azure badges in the top bar, and
the three worker cards on the right.

## 0:05–0:10 The problem with multi-agent pipelines

Frame the problem before the demo (if the audience has described the failures they worry about, use their
words):

- A full run makes 20–30 model calls and a dozen tool calls over minutes (days with a human approval).
  Any process can die mid-run, and any API can throttle.
- Without durable execution you rebuild the same machinery every time: a state store, a queue, retry and
  backoff code, idempotency keys, timeouts, a scheduler for waits, and a way to resume half-finished steps.
- Re-running from the top on every failure costs tokens and time, and gives different results: a new design
  from the model, not the one that was already reviewed and approved.

## 0:10–0:30 Live demo (agenda item 1)

### Golden path (scenario 1), about 5 minutes

1. Start **Golden path**. While it runs, narrate the nodes: Requirements (Python) → Architect (.NET) ⇄
   WAF Review (Python) → Approval (.NET) → Documentation (.NET).
2. After each design, the **Regions** and **Pricing** call-outs under the Architect flash: two Azure tool
   calls running in parallel as their own Activities. "Their results go to the reviewer and back to the
   architect, so the next design is grounded in what Azure says, not what the model remembers."
3. Point at the revision marks and their WAF scores. "The loop is a `for` loop in a child workflow. It stops
   when the score passes or the iteration budget runs out."
4. Click **Open Temporal UI**. Show the event history: each `ActivityTaskScheduled` → `Completed`, the
   activity summaries ("WAF Review Agent: review design v2", "Azure: cost estimate for design v2"), the input
   and output payloads (the actual model output), and the child workflow for the design round.
5. Back in the UI, open the **Design** tab (diagram, Azure checks, cost table) and the **Document** tab (the
   final document and where it was published).

**Point out:** the orchestration code never mentions Python or Claude. It calls `"waf_review_agent"` on the
`sa-python-agents` Task Queue, and whichever worker polls that queue runs it.

### Python worker crash (scenario 2), about 3 minutes

1. Start **Python agent worker crashes mid-review**.
2. The WAF Review Agent reviews the five pillars as five concurrent model calls and checkpoints each pillar
   as it finishes. Once at least one pillar is checkpointed, the scenario kills the Python worker. The node
   turns amber: *No heartbeat*.
3. **Say:** "Temporal hasn't heard a heartbeat for a few seconds. At 10 seconds it declares this attempt dead
   and schedules attempt 2. The worker restarts (that's the control plane playing Kubernetes) and picks it up."
4. When attempt 2 starts, the node shows *Resumed from checkpoint* and the WAF review tab says how many
   pillars were reused. The ledger reads "All N completed model calls and M Azure calls were kept; none re-ran."
5. In the Temporal UI, open the child workflow and the WAF activity: attempt count 2, the heartbeat timeout
   failure on attempt 1.

**Point out:** Requirements, the design and its Azure checks were not re-run, and even inside the failed step
only the unfinished pillars called the model again. That is real money and latency.

If the model is so fast that the review finishes before the trigger, the planned failure stays *Armed*:
kill the Python worker by hand from the Workers panel during the next review instead.

### Orchestrator crash (scenario 3), about 3 minutes

1. Start **Orchestrator (workflow) worker crashes**. It kills the .NET worker hosting the *workflow* during
   the first WAF review.
2. **Say:** "The process running the orchestration code is gone. Watch the WAF review: it keeps running on the
   Python worker, because agents don't depend on the orchestrator process."
3. The title block switches to *Cached (query unavailable)*: queries need a workflow worker, but the run's
   state is in Temporal.
4. When the orchestrator restarts, the workflow replays its history in milliseconds, picks up the finished WAF
   result and moves on. No agent or Azure call runs twice.

### Flaky model and Azure APIs (scenario 5), about 3 minutes

1. Start **Flaky model and Azure APIs**. Requirements returns malformed JSON once, the Architect gets two
   429s, WAF times out once; the Azure pricing call is throttled twice and Azure Policy returns a 503 once.
2. Watch the **Pricing** call-out go amber (*retrying, attempt 2*). "The architect's model call finished and
   is recorded. Only the pricing call is retried. That's why tool calls are separate Activities."
3. Open `AgentActivityOptions.cs`: "This is all the retry code in the system." Show `RetryPolicy`,
   `HeartbeatTimeout`, `NonRetryableErrorTypes`, and the separate `AzureTool` policy with shorter timeouts.
4. In the Temporal UI, show the failed attempts with their error messages on the Requirements activity.

### Azure Policy blocks approval (scenario 6), about 4 minutes (optional)

1. Start **Azure Policy blocks approval**. The design passes its WAF review, then `azure_policy_check`
   returns a deny (customer-managed keys required; injected by the scenario).
2. **Say:** "The Approval Agent sees the deny and rejects. But even if a model said 'looks fine', the
   workflow wouldn't accept it: a deny blocks approval in plain C#. Guardrails that must always hold belong in
   code, not in a prompt." Show the policy gate in `SolutionArchitectureWorkflow.workflow.cs`.
3. Round 2 starts as a second child workflow with the violation as feedback. The **Approval** tab shows both
   policy evaluations.

### Human sign-off with a total outage (scenario 7), about 3 minutes

1. Start **Human sign-off (durable wait)**. When it reaches *Human sign-off*, click **Kill all** on the
   Workers panel.
2. **Say:** "Nothing is running. No process, no thread, no container is holding this approval. It could wait a
   month. The state is in the Temporal Service."
3. Click **Start all**, type a comment and click **Request changes**: a new design round starts with your
   comment as feedback. Approve the next one.

**Optional, if time allows:** `./demo server-restart --down 15` kills the Temporal Service itself mid-run.
Workers log connection errors, then reconnect, and the run continues. "On Temporal Cloud this is our problem,
not yours."

## 0:30–0:45 Map the PoC to Workflows and Activities (agenda item 2)

Walk through the code in this order:

1. **`SolutionArchitectureWorkflow.workflow.cs`**: the stages as plain async C#. Show the design-round loop,
   the policy gate, and where Approval feedback sends the design back. Mention determinism: workflow code
   orchestrates and never calls the LLM or Azure directly.
2. **`DesignRefinementWorkflow.workflow.cs`**: the Architect → Azure checks (`Workflow.WhenAllAsync`) → WAF
   loop. Why a child workflow: separate history per round, can be reused or versioned independently, keeps
   the parent history small.
3. **`AgentActivityOptions.cs`**: Task Queue routing per language, timeouts, heartbeats, retries for agents
   and for tools.
4. **`activities.py` → `waf_review_agent`**: concurrent pillar calls, heartbeat details as a checkpoint
   (`activity.info().heartbeat_details`).
5. **`ChatCompletionClient.cs` / `llm.py`**: one small client, three providers. HTTP errors become Temporal
   failures: 429 and 5xx retry, auth errors and refusals don't.
6. **`AzureApis/IAzureCloud.cs`**: the seam for real Azure calls; the doc comment names the API behind each method.
7. **Contracts**: snake_case JSON shared by .NET classes and Python dataclasses; nothing custom on the wire.

Then map their stack:

| Their PoC | In this demo | On Temporal |
|---|---|---|
| Agent (Microsoft Agent Framework / Foundry agent) | Activity body (`ArchitectAgent.DesignAsync`) | Activity: retried, timed out, heartbeated |
| Agent orchestration / handoffs | `SolutionArchitectureWorkflow` | Workflow: durable, replayable |
| Architect ↔ WAF loop | `DesignRefinementWorkflow` | Child workflow |
| Tool calls (pricing, region availability, Azure Policy, publishing) | `azure_*` activities behind `IAzureCloud` | Separate Activities with their own retry policies |
| Approval / human-in-the-loop | Approval Agent + policy gate + `SubmitHumanDecisionAsync` | Activity + workflow code + Update + durable wait |
| Model choice | `LLM_PROVIDER` (Claude, OpenAI, Azure OpenAI) | Unchanged: the model call is inside an Activity |

Mention the community **temporal-dotnet-agents** packages for running Microsoft Agent Framework agents
durably, and that Python agents (LangGraph, OpenAI Agents SDK, Semantic Kernel) slot into Activities the same way.

## 0:45–0:55 Azure and Microsoft Foundry architecture (agenda item 3)

Use the diagram in [`ARCHITECTURE.md`](ARCHITECTURE.md#deploying-on-azure). Key points:

- **Client**: whatever starts runs: an API on Azure Container Apps / App Service, a Teams bot, a portal. It
  only needs the Temporal client.
- **Workers**: containers on Azure Container Apps or AKS, one deployment per Task Queue, scaled independently
  (agent workers scale with model concurrency; the orchestrator stays small). Workers make outbound
  connections only: to the Temporal Service, to Foundry and to Azure Resource Manager.
- **Microsoft Foundry**: model deployments called from Activities with managed identity. Claude is available
  in Foundry too, through the same Messages API this demo uses (`ANTHROPIC_BASE_URL` pointing at the Foundry
  resource, `ANTHROPIC_AUTH=entra` for keyless access). Azure OpenAI works with `AZURE_OPENAI_AUTH=entra`.
- **Azure APIs**: the tool Activities call Azure Resource Manager and Policy Insights with the worker's managed
  identity, and the public Retail Prices API (no credentials).
- **Temporal Service**: Temporal Cloud or self-hosted on AKS with PostgreSQL. Same code either way: three
  environment variables.
- **Data**: payloads above a few hundred KB (large documents, diagrams) go to Blob Storage with a reference in
  the workflow (claim-check); sensitive payloads are encrypted client-side with a payload codec.

## 0:55–1:00 Next steps

- Share this repository as a PoC starting point: point it at their Foundry deployment, replace the
  agent bodies with their Agent Framework / Foundry agents where they have them, implement `IAzureCloud`
  against a sandbox subscription, keep the workflow.
- Agree PoC success criteria, for example: recover from worker loss with no repeated model calls; WAF loop
  bounded and observable; Azure Policy enforced as a gate; human approval over days; run on Azure Container
  Apps against Temporal Cloud.
- Schedule a working session on their code.

---

## Q&A preparation

**LLMs are non-deterministic. Doesn't Temporal require determinism?** Only workflow code must be
deterministic. Model calls happen in Activities; their results are recorded once and replayed from history,
so a replay never calls the model again. This demo is the proof: kill the orchestrator and the run carries on
with the exact design that was already reviewed.

**What is the overhead?** A few milliseconds per step and some Temporal actions; negligible next to multi-second
model calls. Heartbeats are throttled (here to one per second).

**Long-running streaming responses?** Stream inside the Activity and heartbeat while streaming. Cancellation
is delivered through the heartbeat. (The demo's model clients heartbeat every 2 seconds while waiting.)

**Why are tool calls separate Activities instead of happening inside the agent?** Each gets its own timeout,
retry policy and history entry, and a failing tool never re-runs the model call before it. Inside an agent
loop with model-chosen tools, the same idea applies: run each tool call as an Activity.

**Payload size limits?** 2 MB per payload by default. Keep large artifacts in Blob Storage and pass
references (claim-check pattern).

**Changing workflow code while runs are in flight?** Use Worker Versioning or `Workflow.Patched` for
in-place changes; new code applies to new runs, old runs finish on the old path.

**Can .NET and Python share one workflow?** Yes, this demo is exactly that. Workflows and Activities can each
be in any SDK language; they meet on Task Queues with a shared JSON contract.

**Where does conversation / agent memory live?** In workflow state (small), or in your store with references in
the workflow (large). Agent Framework sessions can be modeled as long-lived workflows.

**Testing?** The .NET and Python SDKs ship test environments with time-skipping (a 3-day approval timeout
runs in milliseconds) and replay testing against recorded histories. `LLM_PROVIDER=mock` gives repeatable runs
for tests and rehearsals.

**Security?** Workers make outbound connections only. Payloads can be encrypted with a codec so Temporal
Cloud never sees plaintext; the Temporal UI decrypts through a codec server you host.
