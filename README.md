# Solution Architect Agents on Temporal

A runnable, multi-language reference demo of a **durable multi-agent AI pipeline**. Five AI agents, backed by
a real model (Claude by default, OpenAI or Azure OpenAI with one setting), take a business request through an
automated architecture lifecycle:

```
Requirements → Azure Design → WAF Review ↔ Design Refinement → Approval → Architecture Documentation
```

The orchestration is a **Temporal Workflow written in .NET**. The agents, and the Azure API calls they rely
on, are **Temporal Activities** split across a **.NET worker** and a **Python worker**. You can kill any
worker, at any step, from the UI or the command line, and watch the run continue without losing or repeating
completed work: no model call that finished is ever paid for twice.

The Azure side (region availability, pricing, Azure Policy, publishing to Blob Storage) is **mocked**, so you
need an LLM API key but no Azure subscription.

| | |
|---|---|
| Orchestrator | .NET 8/9/10, Temporal .NET SDK (`Temporalio` 1.22) |
| Agents | .NET (Architect, Approval, Documentation) and Python 3.10+ (Requirements, WAF Review) |
| Model | Claude via the Claude API (default) or Claude in Microsoft Foundry; OpenAI; Azure OpenAI. Offline mock agents for rehearsals |
| Azure APIs | Mocked behind one interface (`IAzureCloud`), called as separate Temporal Activities |
| Demo UI | ASP.NET Core minimal API + static HTML/JS, with links into the Temporal UI for every step |
| Temporal Service | Local dev server by default; Temporal Cloud or self-hosted via environment variables |

---

## What it demonstrates

- **Completed work is never lost.** Each finished agent call is recorded in the workflow's event history.
  Crash a worker during design iteration 3 and iterations 1 and 2 (and their tokens) are not re-run.
- **Fast failure detection and resume-from-checkpoint.** Agents heartbeat their progress. A dead worker is
  noticed within the heartbeat timeout (10s here, not the 5-minute activity timeout), and the WAF Review and
  Documentation agents resume from their last checkpointed pillar or section, so only unfinished model calls
  run again.
- **Polyglot by design.** The .NET workflow calls Python agents by name on their own Task Queue. Same JSON
  contracts on both sides, no glue code.
- **Retries without retry code.** Model 429s, timeouts and malformed JSON, and Azure API throttling, are
  handled by declarative retry policies
  ([`AgentActivityOptions.cs`](src/dotnet/SolutionArchitect.Workflows/AgentActivityOptions.cs)).
  Tool calls are their own Activities, so a throttled Azure API is retried without repeating the model call
  before it.
- **Guardrails in code.** An Azure Policy `deny` blocks approval in the workflow itself, whatever the model
  concludes.
- **Loops, branches and humans are just code.** The Architect ↔ WAF loop is a `for` loop in a child
  workflow; Approval can send the design back for another round; a human sign-off is a durable wait on a
  Temporal Update that can last minutes or months.

---

## Quick start

Already have the .NET SDK, Python and the Temporal CLI? Three commands:

```bash
cp .env.example .env        # then set ANTHROPIC_API_KEY=... in .env
./demo doctor               # check prerequisites and the model key
./demo up                   # first run: creates the Python venv, builds .NET, starts everything, opens the UI
```

New to Temporal, or setting up a fresh machine? Follow [Run it locally, step by step](#run-it-locally-step-by-step).

---

## Run it locally, step by step

This section assumes no prior Temporal experience. Plan on about 15 minutes, most of it installing tools.

### 1. Temporal in two minutes

Temporal runs your code durably: if a process crashes, the work continues where it left off instead of
starting over. A few terms you will see throughout this demo:

| Term | What it is | In this demo |
|---|---|---|
| [Temporal Service](https://docs.temporal.io/temporal-service) | The server that stores every workflow's state and event history and hands out work | The local **dev server** (`temporal server start-dev`); Temporal Cloud in production |
| [Workflow](https://docs.temporal.io/workflows) | Your orchestration logic, written as ordinary code. Its progress is recorded, so it survives crashes | `SolutionArchitectureWorkflow` (.NET), plus one child workflow per design round |
| [Activity](https://docs.temporal.io/activities) | A single step that talks to the outside world (a model call, an API call). Retried automatically when it fails | Each AI agent, and each mocked Azure API call |
| [Worker](https://docs.temporal.io/workers) | A process you run that executes your workflows and activities | Three processes: `orchestrator` and `dotnet-agents` (.NET), `python-agents` (Python) |
| [Task Queue](https://docs.temporal.io/task-queue) | A named queue that connects the Temporal Service to the workers that can do a given kind of work | One per worker, so each can be scaled or killed on its own |
| [Web UI](https://docs.temporal.io/web-ui) | A browser view of every workflow, its inputs, outputs and full event history | <http://localhost:8233> |

The demo has its own UI as well (<http://localhost:5080>), which draws the pipeline and lets you kill and
restart workers. Every step in it links to the matching page in the Temporal Web UI.

### 2. Install the prerequisites

You need four things: the .NET SDK (8 or newer), Python (3.10 or newer), the Temporal CLI, and Git.

**macOS** (with [Homebrew](https://brew.sh)):

```bash
brew install --cask dotnet-sdk
brew install python temporal git
```

**Windows** (PowerShell, with [winget](https://learn.microsoft.com/windows/package-manager/winget/)):

```powershell
winget install Microsoft.DotNet.SDK.10
winget install Python.Python.3.12
winget install Git.Git
```

For the Temporal CLI on Windows, download
[the Windows build](https://temporal.download/cli/archive/latest?platform=windows&arch=amd64)
([arm64](https://temporal.download/cli/archive/latest?platform=windows&arch=arm64)), extract `temporal.exe` to a
folder such as `C:\tools\temporal`, and add that folder to your `PATH`. Open a new terminal afterwards so
the updated `PATH` is picked up.

**Linux** (Ubuntu or Debian; for other distributions see the
[.NET install guide](https://learn.microsoft.com/dotnet/core/install/linux)):

```bash
sudo apt-get update
sudo apt-get install -y dotnet-sdk-8.0 python3 python3-venv git

# Temporal CLI: Homebrew (brew install temporal) works too
mkdir -p /tmp/temporal-cli
curl -sSL "https://temporal.download/cli/archive/latest?platform=linux&arch=amd64" | tar -xz -C /tmp/temporal-cli
sudo mv /tmp/temporal-cli/temporal /usr/local/bin/
```

Use `arch=arm64` on ARM machines. `python3-venv` matters: the demo creates a Python virtual environment
and fails without it.

**Check the installs** (open a new terminal first):

```bash
dotnet --list-sdks      # any line starting with 8, 9, 10 or 11
python3 --version       # 3.10 or newer (on Windows: py --version)
temporal --version
git --version
```

### 3. Get the code and add a model key

```bash
git clone https://gh.ali360.cloudns.ch/<owner>/temporal-solution-architect-agents.git
cd temporal-solution-architect-agents
cp .env.example .env    # Windows PowerShell: Copy-Item .env.example .env
```

Open `.env` in an editor and paste your key after `ANTHROPIC_API_KEY=`. Create a key in the
[Claude Console](https://platform.claude.com/) (API keys page). To use OpenAI or Azure OpenAI instead, see
[Choosing the model](#choosing-the-model). No key yet? Set `LLM_PROVIDER=mock` to run everything offline with
rule-based agents; the Temporal behaviour is identical.

`.env` is listed in `.gitignore`, so your key is never committed.

### 4. Start the Temporal dev server

The dev server is a complete Temporal Service in one process, built for local development. You can let the
demo start it for you (step 5 does this automatically), but starting it yourself once shows you what it is.
In its own terminal, from the repository folder:

```bash
mkdir -p .run           # Windows: mkdir .run
temporal server start-dev --db-filename .run/temporal.db
```

Leave it running. You now have:

- the Temporal Service on `localhost:7233`, which workers and clients connect to;
- the Temporal Web UI at <http://localhost:8233>. Open it: the workflow list is empty for now.

Without `--db-filename` the dev server keeps everything in memory and forgets it when it stops. With it,
workflow history survives a restart, which the demo uses to show that the Temporal Service itself can be
restarted mid-run. Stop the server with Ctrl+C.

### 5. Start the demo

In a second terminal, from the repository folder:

```bash
./demo doctor           # checks .NET, Python, the Temporal CLI and your model key
./demo up
```

On Windows, use `demo doctor` and `demo up` in Command Prompt, or `.\demo.cmd doctor` and `.\demo.cmd up` in
PowerShell. (`.\demo.ps1` also works if your PowerShell execution policy allows scripts.) Every command is
also available as `python scripts/democtl.py <command>`.

The first `./demo up` takes a minute or two: it creates a Python virtual environment, installs the Temporal
Python SDK, builds the .NET solution (NuGet downloads the Temporal .NET SDK) and then starts:

| Process | Where | What it does |
|---|---|---|
| Temporal dev server | `localhost:7233`, UI on <http://localhost:8233> | Reused if you started it in step 4; otherwise started for you, with state in `.run/temporal.db` |
| Demo control plane + UI | <http://localhost:5080> | Starts runs, shows live state, supervises the workers |
| `orchestrator` worker | .NET, Task Queue `sa-orchestrator` | Hosts the workflows only |
| `dotnet-agents` worker | .NET, Task Queue `sa-dotnet-agents` | Azure Architect, Approval and Documentation agents, plus the Azure tool activities |
| `python-agents` worker | Python, Task Queue `sa-python-agents` | Requirements and WAF Review agents |

The demo UI opens in your browser. The three workers appear on the right; each one is an ordinary
process, and its log is in `.run/logs/`.

### 6. Run your first scenario

1. In the demo UI, keep **Golden path** selected and click **Start run**. Watch the agents run one after another.
2. Open the Temporal Web UI (<http://localhost:8233>, or **Open Temporal UI** in the demo). Click the
   running workflow and look at its **Event History**. Every agent call appears as `ActivityTaskScheduled`,
   `ActivityTaskStarted` and `ActivityTaskCompleted`, with the model's output in the result. This history is
   what lets Temporal resume a run after a crash.
3. Start a second run and, while the Architect or WAF Review node is busy, click **Kill** on a worker in the
   Workers panel. The node turns amber, Temporal notices the missing worker within about 10 seconds, and once
   you click **Start** (or tick **Auto-restart** beforehand) the run carries on. Steps that had already
   finished are not run again.
4. Try the crash scenarios (2 to 4 and 8), which do the killing for you. [Scenarios](#scenarios) explains
   what each one shows.

**What a run costs.** With the default `claude-sonnet-5-5` at `LLM_EFFORT=low`, a golden-path run makes
about 20 to 30 model calls (most of them small, several in parallel) and takes a few minutes. The ledger under
the drawing shows tokens and the list price for each run. Use `ANTHROPIC_MODEL=claude-haiku-5-5` for cheaper
rehearsals, or `LLM_PROVIDER=mock` to run offline with no key at all.

### 7. Stop, restart and reset

```bash
./demo down             # stops the workers, the demo UI and the dev server if the demo started it
./demo up               # starts everything again; earlier runs are still listed
```

- If you started the dev server yourself (step 4), stop it with Ctrl+C in its terminal.
- After editing `.env`, run `./demo down` and then `./demo up`: the workers read their settings when they start.
- To start from a clean slate, stop everything and delete the `.run` folder (workflow history, logs and
  published documents).
- `./demo status` shows what is running; `./demo logs <worker> -f` follows a worker's log.

### Next steps for learning Temporal

- [Temporal 101 and the .NET and Python tutorials](https://learn.temporal.io/) cover workflows, activities
  and workers from first principles.
- In this repository, start with
  [`DesignRefinementWorkflow.workflow.cs`](src/dotnet/SolutionArchitect.Workflows/DesignRefinementWorkflow.workflow.cs)
  (a short workflow with a loop) and
  [`AgentActivityOptions.cs`](src/dotnet/SolutionArchitect.Workflows/AgentActivityOptions.cs) (timeouts and retry
  policies). [Code tour](#code-tour) lists the rest.

---

## Choosing the model

Every agent asks the model for JSON that matches a schema in [`prompts/schemas/`](prompts/schemas/) (Claude
structured outputs, or OpenAI's strict `json_schema` response format), using the system prompts in
[`prompts/`](prompts/). Both workers read the same variables:

| `LLM_PROVIDER` | Set | Notes |
|---|---|---|
| `anthropic` (default) | `ANTHROPIC_API_KEY`, optional `ANTHROPIC_MODEL` (default `claude-sonnet-5-5`) | Claude Messages API with `output_config.format` and `output_config.effort` |
| `anthropic` on Microsoft Foundry | `ANTHROPIC_BASE_URL=https://<resource>.services.ai.azure.com/anthropic`, `ANTHROPIC_API_KEY=<Foundry key>`, `ANTHROPIC_MODEL=<deployment name>` | Or `ANTHROPIC_AUTH=entra` for Microsoft Entra ID (DefaultAzureCredential) instead of a key |
| `openai` | `OPENAI_API_KEY`, optional `OPENAI_MODEL`, `OPENAI_BASE_URL` | Chat Completions with a strict `json_schema` response format; works with compatible gateways |
| `azure_openai` | `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_DEPLOYMENT`, `AZURE_OPENAI_API_KEY` or `AZURE_OPENAI_AUTH=entra` | Azure OpenAI v1 endpoint (`/openai/v1/chat/completions`) |
| `mock` | nothing | Deterministic rule-based agents: offline, free, identical timing every run |

Swapping providers changes nothing else: the same workflow, retries, checkpoints and UI. Each worker reads
its own environment, so you can even mix them (start workers yourself with `./demo up --no-workers` and
`./demo run-worker <name>`).

The model call is a small HTTP client in each language (no vendor SDK)
([`ChatCompletionClient.cs`](src/dotnet/SolutionArchitect.DotnetAgents/Llm/ChatCompletionClient.cs),
[`llm.py`](src/python/sa_agents/llm.py)) that maps HTTP errors to Temporal failures: 429 and 5xx are
retryable; bad keys, bad requests and refusals are not.

## The mocked Azure APIs

The agents ground their work in four Azure "tools", each one its own Temporal Activity on the .NET agent
worker:

| Activity | Called | What the mock returns |
|---|---|---|
| `azure_region_check` | After every design, in parallel with pricing | Service availability per region (for example Azure OpenAI is not offered in some regions), zone support, warnings |
| `azure_cost_estimate` | After every design, in parallel with region check | Monthly estimate per service from a small price catalog, plus a warm-standby secondary region |
| `azure_policy_check` | Before approval | A landing-zone initiative: allowed locations, Key Vault, private endpoints for data services, diagnostics, Defender, geo-backup |
| `azure_publish_document` | After the document is written | A Blob Storage URL; writes a local copy to `.run/published/` |

Region and pricing results go to the WAF reviewer and to the Architect's next iteration. A policy `deny` goes
to the Approval Agent and is also enforced by the workflow. All four live behind
[`IAzureCloud`](src/dotnet/SolutionArchitect.DotnetAgents/AzureApis/IAzureCloud.cs); its doc comment lists the
real Azure APIs each method maps to. Implement it against a subscription and register it in
[`Program.cs`](src/dotnet/SolutionArchitect.DotnetAgents/Program.cs). Nothing else changes.

---

## Using the UI

1. **Pick a scenario** on the left (each one preloads a sample business input and, optionally, a failure to
   inject) and click **Start run**. Any scenario works with any business input: pick another sample or edit
   the text under **Business input**, and switching scenarios keeps your choice. The line above **Start run**
   says which input the run will use.
2. **Watch the drawing.** Each agent is a node; the Architect ↔ WAF loop sits in a dashed frame (it is a
   child workflow). Small call-outs under a node show its Azure calls (Regions, Pricing, Azure Policy,
   Publish), including retries. Every design version gets a revision mark with its WAF score.
3. **Break things.** Use **Kill** / **Restart** on the Workers panel at any moment, or let the scenario do it.
   The narration line and the timeline explain what Temporal is doing: heartbeat timeouts, retries,
   checkpoint resumes, replays.
4. **Follow the links.** The ↗ on each node, the round's *history* link and **Open Temporal UI** jump
   to the exact workflow (parent or child) in the Temporal UI.
5. **Read the artifacts.** Tabs show the structured requirements, every design version with its diagram and
   Azure checks, every WAF review, approval with the policy evaluation, and the final document with where it
   was published.

---

## Scenarios

Run them from the UI, or from a terminal with `./demo scenario <number|id> [--sample <id|number>] [--watch]`
(`--sample` swaps in another business input; `--watch` streams the timeline into the terminal; `./demo scenarios`
lists both).

| # | Scenario | What happens | What it proves |
|---|---|---|---|
| 1 | `happy-path` | Retail order platform from requirements to published document | Multi-agent, multi-language orchestration; child workflow per design round; parallel tool calls |
| 2 | `python-worker-crash` | Python worker killed once the WAF review has checkpointed a pillar, restarted 6s later | Heartbeat timeout, retry on a new worker, resume from checkpointed pillars |
| 3 | `orchestrator-crash` | The .NET worker running the workflow is killed during the first WAF review | Agents keep running; the workflow replays its history and continues |
| 4 | `dotnet-agent-crash` | .NET agent worker dies after 3 document sections are written | Minutes of upstream work preserved; the document resumes from its checkpoint |
| 5 | `flaky-apis` | Model 429s, a timeout and malformed JSON; Azure pricing throttled, Azure Policy briefly unavailable | Declarative retries; only the failed step is retried |
| 6 | `policy-blocks-approval` | The design passes WAF, then Azure Policy returns a deny | A guardrail in workflow code; a second design round driven by the violation |
| 7 | `human-in-the-loop` | Pauses for an architect's sign-off (kill all workers while it waits) | Durable waits, Temporal Updates, request-changes loop |
| 8 | `total-outage` | All three workers killed during the first design, back after 12s | A run with no workers is simply paused |

Crash scenarios fire on the agent's progress (for example "once 3 sections are checkpointed"), so they land
mid-task however fast the model answers. Model output varies between runs: the number of design iterations
and the exact findings will differ, which is a good moment to point out that the recovery behaviour does not.

Manual failure drills (any time, any run):

```bash
./demo kill python-agents          # or: orchestrator | dotnet-agents | all
./demo start python-agents
./demo restart all
./demo server-restart --down 15    # kill the local Temporal Service itself, bring it back with state intact
./demo run-worker python-agents    # extra copy in this terminal: scale out, then Ctrl+C it mid-activity
```

See [`docs/DEMO-RUNBOOK.md`](docs/DEMO-RUNBOOK.md) for a 60-minute talk track.

---

## How the agents map to Temporal

| Agent (PoC role) | Temporal construct | Language / Task Queue | Notable Temporal features |
|---|---|---|---|
| Orchestration | `SolutionArchitectureWorkflow` | .NET / `sa-orchestrator` | Query for live state, Update for human sign-off, policy gate, durable timers |
| Requirements Agent | Activity `requirements_agent` | Python / `sa-python-agents` | Retry policy for model errors, progress heartbeats |
| Azure Architect Agent | Activity `architect_agent` | .NET / `sa-dotnet-agents` | Runs once per design version; results recorded in history |
| Azure region and pricing checks | Activities `azure_region_check`, `azure_cost_estimate` | .NET / `sa-dotnet-agents` | Run in parallel (`Workflow.WhenAllAsync`), own retry policy |
| WAF Review Agent | Activity `waf_review_agent` | Python / `sa-python-agents` | One model call per pillar, run concurrently; each pillar checkpointed in heartbeat details |
| Architect ↔ WAF refinement loop | Child workflow `DesignRefinementWorkflow` | .NET / `sa-orchestrator` | One child per design round, own history and Temporal UI page |
| Azure Policy evaluation | Activity `azure_policy_check` | .NET / `sa-dotnet-agents` | A deny is enforced in workflow code |
| Approval Agent | Activity `approval_agent` | .NET / `sa-dotnet-agents` | Rejection starts a new design round with structured feedback |
| Human sign-off (optional) | `[WorkflowUpdate] SubmitHumanDecisionAsync` | Temporal Update | Validator, synchronous acknowledgement, timeout |
| Documentation Agent | Activity `documentation_agent` | .NET / `sa-dotnet-agents` | Sections written concurrently; each finished section checkpointed |
| Publish | Activity `azure_publish_document` | .NET / `sa-dotnet-agents` | Idempotent: same blob name per design version |

### Code tour

| Path | What to look at |
|---|---|
| [`src/dotnet/SolutionArchitect.Workflows/SolutionArchitectureWorkflow.workflow.cs`](src/dotnet/SolutionArchitect.Workflows/SolutionArchitectureWorkflow.workflow.cs) | The whole pipeline: stages, design rounds, policy gate, approval loop, human Update, publish |
| [`src/dotnet/SolutionArchitect.Workflows/DesignRefinementWorkflow.workflow.cs`](src/dotnet/SolutionArchitect.Workflows/DesignRefinementWorkflow.workflow.cs) | The Architect → Azure checks → WAF loop (a plain `for` loop) |
| [`src/dotnet/SolutionArchitect.Workflows/AgentActivityOptions.cs`](src/dotnet/SolutionArchitect.Workflows/AgentActivityOptions.cs) | Task Queue routing, timeouts, heartbeat timeout, retry policies for agents and tools |
| [`src/python/sa_agents/activities.py`](src/python/sa_agents/activities.py) | Python agents; concurrent WAF pillars with checkpointing via `activity.heartbeat` |
| [`src/dotnet/SolutionArchitect.DotnetAgents/Agents/DotnetAgents.cs`](src/dotnet/SolutionArchitect.DotnetAgents/Agents/DotnetAgents.cs) | .NET agents; Documentation section checkpointing |
| [`src/dotnet/SolutionArchitect.DotnetAgents/AzureApis/`](src/dotnet/SolutionArchitect.DotnetAgents/AzureApis/) | `IAzureCloud`, the mock, and the four tool activities |
| [`src/dotnet/SolutionArchitect.DotnetAgents/Llm/ChatCompletionClient.cs`](src/dotnet/SolutionArchitect.DotnetAgents/Llm/ChatCompletionClient.cs) & [`src/python/sa_agents/llm.py`](src/python/sa_agents/llm.py) | Provider-neutral model clients (Claude, OpenAI, Azure OpenAI) |
| [`src/dotnet/SolutionArchitect.Contracts/`](src/dotnet/SolutionArchitect.Contracts/) & [`src/python/sa_agents/models.py`](src/python/sa_agents/models.py) | The shared snake_case JSON contracts |
| [`src/dotnet/SolutionArchitect.Web/Services/RunMonitor.cs`](src/dotnet/SolutionArchitect.Web/Services/RunMonitor.cs) | How the UI reads state: Query + DescribeWorkflowExecution |
| [`prompts/`](prompts/) | System prompts and JSON schemas, shared by both languages |
| [`samples/`](samples/) | Sample business inputs and the scenario presets |
| [`knowledge/mock-azure-knowledge.json`](knowledge/mock-azure-knowledge.json) | Rules behind the offline mock agents (`LLM_PROVIDER=mock`) |

---

## Use Temporal Cloud

Set `TEMPORAL_ADDRESS`, `TEMPORAL_NAMESPACE` and either `TEMPORAL_API_KEY` or `TEMPORAL_TLS_CERT` /
`TEMPORAL_TLS_KEY` in `.env` (see `.env.example`). `./demo up` then skips the local dev server and the UI links
point to `https://cloud.temporal.io`. The workflow and agent code do not change.

## Run the pieces by hand

Useful for showing that workers are just processes, or for running several copies:

```bash
temporal server start-dev --db-filename .run/temporal.db          # terminal 1
./demo up --no-workers                                           # terminal 2 (UI + control plane only)
./demo run-worker orchestrator                                   # terminal 3
./demo run-worker dotnet-agents                                  # terminal 4
./demo run-worker python-agents                                  # terminal 5 (start two to scale out)
```

Or without the CLI: `dotnet run --project src/dotnet/SolutionArchitect.OrchestratorWorker` and
`cd src/python && .venv/bin/python -m sa_agents.worker`.

---

## Extending it

- **Swap in your own agent framework.** Each agent is an ordinary method. Replace the body of an activity
  (for example `ArchitectAgent.DesignAsync`) with a Microsoft Agent Framework agent, a
  `Microsoft.Extensions.AI` `IChatClient`, a Foundry Agent Service call, the Anthropic SDK, or LangGraph /
  OpenAI Agents SDK on the Python side. The workflow, retries and recovery stay the same. For deeper Agent
  Framework integration (agent sessions as workflows, durable tool calls), see the community
  [temporal-dotnet-agents](https://gh.ali360.cloudns.ch/temporal-community/temporal-dotnet-agents) packages.
- **Call real Azure.** Implement `IAzureCloud` (see above).
- **Add an agent or a tool.** Add a contract to `SolutionArchitect.Contracts` (and `models.py` if it is a
  Python agent), implement an activity with `[Activity("my_agent")]` or `@activity.defn(name="my_agent")`,
  register it on the worker, and call it from the workflow with `Workflow.ExecuteActivityAsync<T>("my_agent", …)`.
- **Tune the demo.** Scenario presets live in `samples/scenarios.json`, sample inputs in `samples/inputs/`,
  prompts and output schemas in `prompts/`.

## From PoC to production

[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) covers the Azure deployment shape (client, workers and the
Temporal Service alongside Microsoft Foundry) and the production checklist: payload size and claim-check,
payload encryption, workflow versioning, worker scaling and observability.

## Troubleshooting

| Symptom | Fix |
|---|---|
| Red **Model** badge, or agents fail with `ConfigurationError` | The provider key is missing: set it in `.env`, then `./demo down && ./demo up` |
| Agents fail with HTTP 401 / 403 / 404 (non-retryable) | Wrong key, or a model or deployment name the endpoint does not know (`ANTHROPIC_MODEL`, `AZURE_OPENAI_DEPLOYMENT`) |
| `ModelOutputTruncated` | Raise `LLM_MAX_TOKENS`, or keep `LLM_EFFORT=low` |
| A crash scenario's planned failure stays *Armed* | The agent finished before the trigger point (fast model). Kill the worker by hand from the Workers panel |
| `./demo up` says the Temporal CLI is missing | Install it ([step 2](#2-install-the-prerequisites)), open a new terminal so `PATH` is refreshed, or point `TEMPORAL_ADDRESS` at an existing service |
| `temporal server start-dev` fails because port 7233 or 8233 is in use | Another dev server is already running: use it, or stop it first. `./demo up` reuses a server already on 7233 |
| Creating the Python virtual environment fails (`ensurepip is not available`) | Install the venv module: `sudo apt-get install python3-venv` on Ubuntu/Debian, then `./demo setup` |
| PowerShell: "running scripts is disabled on this system" | Use `.\demo.cmd up` instead of `.\demo.ps1 up` |
| A .NET process exits with "You must install or update .NET to run this application" | Install the .NET SDK version `./demo doctor` reports building for, or set `DEMO_TARGET_FRAMEWORK` in `.env` to an SDK you have and run `./demo build` |
| Build fails with an SDK / target framework error | `./demo doctor` shows the detected SDKs; force one with `DEMO_TARGET_FRAMEWORK=net8.0` |
| Port 5080 in use | `./demo up --port 5090` |
| A worker shows **Cannot start** | Check `.run/logs/<worker>.log`; for Python, rerun `./demo setup` |
| UI says *Live query unavailable* | Expected while the orchestrator worker is down; state comes back when it restarts |
| Old runs fail with a non-determinism error after you change workflow code | Expected for runs started before the change: start a new run, or delete `.run/temporal.db` while the demo is down |
| Diagrams show Mermaid source instead of a picture | `src/dotnet/SolutionArchitect.Web/wwwroot/vendor/mermaid.min.js` is missing and the CDN is blocked |
| Python tests | `./demo test` (model-client request/response mapping, mock agents, checkpoint/resume) |

---

Sample inputs are fictional and industry-generic. Agent output is model-generated and Azure results are
mocked: treat both as illustrative, not as architecture advice or a price quote.
