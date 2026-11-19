// Solution Architect Agents - demo UI (no build step, no framework).
// Polls the control-plane API and renders the pipeline, workers, timeline and agent artifacts.

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];

const NODE_ORDER = ["requirements", "architect", "waf_review", "approval", "human_approval", "documentation"];
const WORKERS = ["orchestrator", "dotnet-agents", "python-agents"];
const WORKER_LABEL = { orchestrator: ".NET orchestrator", "dotnet-agents": ".NET agents", "python-agents": "Python agents", all: "all workers" };
const STAGE_LABEL = {
  requirements: "Requirements Agent", architect: "Azure Architect Agent", waf_review: "WAF Review Agent",
  approval: "Approval Agent", human_approval: "Human sign-off", documentation: "Documentation Agent",
  azure_region: "Azure region check", azure_cost: "Azure cost estimate", azure_policy: "Azure Policy check", azure_publish: "Azure Storage publish",
};
const FAILURE_LABEL = {
  rate_limit: "HTTP 429 rate limit", timeout: "timeout", invalid_output: "invalid JSON output",
  throttled: "HTTP 429 throttling", unavailable: "HTTP 503 unavailable",
};
const PROVIDER_LABEL = { anthropic: "Claude", openai: "OpenAI", azure_openai: "Azure OpenAI", mock: "Mock agents" };

const ui = {
  config: null,
  samples: [],
  scenarios: [],
  scenarioId: null,
  runId: null,
  view: null,
  artifacts: null,
  artifactsVersion: -1,
  tab: "timeline",
  designVersion: null,
  reviewVersion: null,
  workers: [],
  logWorker: "python-agents",
  lastLog: "",
  runs: [],
  timelineCount: -1,
  signoffFor: null,
  inputEdited: false,
  inputChosen: false, // true once the user picks a sample or edits the text; scenarios then keep it
};

// ───────────────────────────────────────────────────────────────── helpers
const esc = (v) => String(v ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

async function api(path, options = {}) {
  const res = await fetch(`/api${path}`, {
    headers: { "Content-Type": "application/json" },
    ...options,
    body: options.body ? JSON.stringify(options.body) : undefined,
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) throw new Error(data?.message || data?.detail || `${res.status} ${res.statusText}`);
  return data;
}

const icon = {
  ext: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/></svg>',
  copy: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="1"/><path d="M5 15V5a1 1 0 0 1 1-1h10"/></svg>',
  check: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12.5l4.5 4.5L19 7.5"/></svg>',
  play: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M10 8.5v7l5.5-3.5z"/></svg>',
  warn: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 3 22 20H2Z"/><path d="M12 10v4M12 17h.01"/></svg>',
  x: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M9 9l6 6M15 9l-6 6"/></svg>',
  clock: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>',
  dash: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9" stroke-dasharray="3 3"/></svg>',
  user: '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="8" r="4"/><path d="M4 21c1-4 4-6 8-6s7 2 8 6"/></svg>',
  flow: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="4" width="7" height="6"/><rect x="14" y="14" width="7" height="6"/><path d="M6.5 10v4a3 3 0 0 0 3 3H14"/></svg>',
  server: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="4" width="18" height="7" rx="1"/><rect x="3" y="13" width="18" height="7" rx="1"/><path d="M7 7.5h.01M7 16.5h.01"/></svg>',
  cpu: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="6" y="6" width="12" height="12" rx="1"/><path d="M9 2v4M15 2v4M9 18v4M15 18v4M2 9h4M2 15h4M18 9h4M18 15h4"/></svg>',
};

function toast(message, isError = false) {
  const el = $("#toast");
  el.textContent = message;
  el.className = `toast${isError ? " error" : ""}`;
  el.hidden = false;
  clearTimeout(toast.t);
  toast.t = setTimeout(() => (el.hidden = true), isError ? 6000 : 3500);
}

function clock(iso) {
  if (!iso) return "";
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? "" : d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });
}

function duration(seconds) {
  if (seconds == null || Number.isNaN(seconds)) return "";
  const s = Math.max(0, Math.round(seconds));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m ${String(s % 60).padStart(2, "0")}s`;
  return `${Math.floor(m / 60)}h ${String(m % 60).padStart(2, "0")}m`;
}

function ago(iso) {
  if (!iso) return "";
  const s = (Date.now() - new Date(iso).getTime()) / 1000;
  if (s < 60) return "just now";
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  return new Date(iso).toLocaleDateString();
}

const tokens = (n) => (n >= 1000 ? `${(n / 1000).toFixed(n >= 100000 ? 0 : 1)}k` : String(n ?? 0));
const dollars = (micro) => {
  const usd = (micro || 0) / 1_000_000;
  return usd < 1 ? `$${usd.toFixed(3)}` : `$${usd.toFixed(2)}`;
};
const shortIdentity = (id) => (id || "").replace(/^([^@]+)@([^:]+):(\d+)$/, "$1 pid $3");
const extLink = (href, label, cls = "link-btn") => `<a class="${cls}" href="${esc(href)}" target="_blank" rel="noopener">${label}${icon.ext}</a>`;

// ───────────────────────────────────────────────────────────────── boot
async function boot() {
  wireStaticEvents();
  try {
    [ui.config, ui.samples, ui.scenarios] = await Promise.all([api("/config"), api("/samples"), api("/scenarios")]);
  } catch (err) {
    toast(`Could not reach the demo control plane: ${err.message}`, true);
    return;
  }
  renderTopbar();
  renderScenarioList();
  renderSampleSelect();
  selectScenario(ui.scenarios[0]?.id);

  const fromHash = new URLSearchParams(location.hash.slice(1)).get("run");
  if (fromHash) openRun(fromHash);

  loop(refreshRun, 1000);
  loop(refreshWorkers, 2000);
  loop(refreshLogs, 2000);
  loop(refreshRuns, 6000);
}

function loop(fn, ms) {
  const tick = async () => {
    try { await fn(); } catch (err) { console.debug(err); }
    setTimeout(tick, ms);
  };
  tick();
}

function wireStaticEvents() {
  $("#collapse-setup").addEventListener("click", () => setSetupCollapsed(true));
  $("#expand-setup").addEventListener("click", () => setSetupCollapsed(false));
  $("#start-run").addEventListener("click", startRun);
  $("#sample-select").addEventListener("change", (e) => {
    const sample = ui.samples.find((s) => s.id === e.target.value);
    if (sample) {
      applySample(sample);
      ui.inputChosen = true;
      renderInputNote();
    }
  });
  $("#business-input").addEventListener("input", () => {
    ui.inputEdited = true;
    ui.inputChosen = true;
    renderInputSource();
    renderInputNote();
  });
  $("#tabs").addEventListener("click", (e) => {
    const btn = e.target.closest("button[data-tab]");
    if (!btn) return;
    ui.tab = btn.dataset.tab;
    ui.timelineCount = -1;
    renderTabs();
  });
  document.addEventListener("click", onDelegatedClick);
  document.addEventListener("change", onDelegatedChange);
}

function setSetupCollapsed(collapsed) {
  $("#layout").classList.toggle("setup-collapsed", collapsed);
  $("#expand-setup").hidden = !collapsed;
}

async function onDelegatedClick(e) {
  const workerBtn = e.target.closest("[data-worker-action]");
  if (workerBtn) {
    const { worker, workerAction } = workerBtn.dataset;
    workerBtn.disabled = true;
    try {
      const res = await api(`/workers/${worker}/${workerAction}`, { method: "POST" });
      toast(res.message || `${workerAction} ${worker}`);
      await refreshWorkers();
    } catch (err) {
      toast(err.message, true);
    } finally {
      workerBtn.disabled = false;
    }
    return;
  }

  const runBtn = e.target.closest("[data-run]");
  if (runBtn) return openRun(runBtn.dataset.run);

  if (e.target.closest("[data-use-default-input]")) {
    const s = ui.scenarios.find((x) => x.id === ui.scenarioId);
    const sample = ui.samples.find((x) => x.id === s?.sample_id);
    if (sample) applySample(sample);
    ui.inputChosen = false;
    return renderInputNote();
  }

  const rev = e.target.closest("[data-rev]");
  if (rev) {
    ui.designVersion = Number(rev.dataset.rev);
    ui.reviewVersion = Number(rev.dataset.rev);
    ui.tab = rev.dataset.tab || "design";
    renderTabs();
    $("#tabs").scrollIntoView({ behavior: "smooth", block: "start" });
    return;
  }

  const pick = e.target.closest("[data-pick]");
  if (pick) {
    if (pick.dataset.pick === "design") ui.designVersion = Number(pick.dataset.version);
    else ui.reviewVersion = Number(pick.dataset.version);
    renderTabs();
    return;
  }

  const logTab = e.target.closest("[data-log]");
  if (logTab) {
    ui.logWorker = logTab.dataset.log;
    ui.lastLog = "";
    renderLogTabs();
    refreshLogs();
    return;
  }

  const copy = e.target.closest("[data-copy]");
  if (copy) {
    navigator.clipboard?.writeText(copy.dataset.copy).then(() => toast("Workflow ID copied"));
    return;
  }

  const decide = e.target.closest("[data-decide]");
  if (decide) return submitDecision(decide.dataset.decide === "approve");

  if (e.target.closest("#cancel-run")) {
    if (!confirm("Cancel this run? The workflow will receive a cancellation request.")) return;
    try {
      await api(`/runs/${encodeURIComponent(ui.runId)}/cancel`, { method: "POST" });
      toast("Cancellation requested");
    } catch (err) {
      toast(err.message, true);
    }
  }
}

async function onDelegatedChange(e) {
  const scenarioInput = e.target.closest("input[name=scenario]");
  if (scenarioInput) return selectScenario(scenarioInput.value);

  const auto = e.target.closest("[data-auto-restart]");
  if (auto) {
    try {
      await api(`/workers/${auto.dataset.autoRestart}/auto-restart`, { method: "POST", body: { enabled: auto.checked, delay_seconds: 5 } });
      toast(auto.checked ? `Auto-restart on for ${WORKER_LABEL[auto.dataset.autoRestart]}` : "Auto-restart off");
    } catch (err) {
      toast(err.message, true);
    }
  }
}

// ───────────────────────────────────────────────────────────────── setup panel
function renderTopbar() {
  const c = ui.config;
  const model = c.llm_provider === "mock" ? "mock agents (offline)"
    : c.llm_provider === "anthropic" ? c.llm_model || "Claude"
    : `${c.llm_model || ""} (${PROVIDER_LABEL[c.llm_provider] || c.llm_provider})`.trim();
  $("#topbar-meta").innerHTML = `
    <span>Temporal <code>${esc(c.namespace)}</code> at <code>${esc(c.temporal_address)}</code></span>
    <span class="pill${c.llm_ready ? "" : " bad"}" title="LLM_PROVIDER=${esc(c.llm_provider)}${c.llm_ready ? "" : " (not configured)"}">Model: ${esc(model)}</span>
    <span class="pill" title="Azure API calls are simulated by MockAzureCloud">Azure: ${esc(c.azure_mode === "mock" ? "mocked" : c.azure_mode)}</span>
    <a href="${esc(c.temporal_ui_url)}/namespaces/${encodeURIComponent(c.namespace)}/workflows" target="_blank" rel="noopener">Open Temporal UI</a>`;
  const warn = $("#config-warning");
  warn.hidden = !!c.llm_ready;
  warn.innerHTML = c.llm_ready ? "" : `<strong>No model key configured.</strong> ${esc(c.llm_setup_hint)}, then restart with <code>./demo down</code> and <code>./demo up</code>. To run offline, set <code>LLM_PROVIDER=mock</code>.`;
}

function renderScenarioList() {
  const html = ui.scenarios.map((s, i) => `
    <label class="scenario" data-scenario="${esc(s.id)}">
      <input type="radio" name="scenario" value="${esc(s.id)}">
      <span class="num">${i + 1}</span>
      <span class="name">${esc(s.name)}</span>
      <span class="kind">${esc(s.tagline)}</span>
    </label>`).join("");
  $("#scenario-list").insertAdjacentHTML("beforeend", html);
}

function renderSampleSelect() {
  $("#sample-select").innerHTML = ui.samples.map((s) => `<option value="${esc(s.id)}">${esc(s.title)} (${esc(s.industry)})</option>`).join("");
}

function selectScenario(id) {
  const s = ui.scenarios.find((x) => x.id === id);
  if (!s) return;
  ui.scenarioId = id;
  $$(".scenario").forEach((el) => el.classList.toggle("selected", el.dataset.scenario === id));
  const radio = $(`.scenario[data-scenario="${CSS.escape(id)}"] input`);
  if (radio) radio.checked = true;

  // A scenario brings a default sample, but never overwrites an input the user picked or typed.
  const sample = ui.samples.find((x) => x.id === s.sample_id);
  if (sample && !ui.inputChosen) applySample(sample);

  const o = s.options || {};
  $("#opt-pass").value = o.waf_pass_score ?? 80;
  $("#opt-iterations").value = o.max_iterations_per_round ?? 4;
  $("#opt-rounds").value = o.max_design_rounds ?? 3;
  $("#opt-heartbeat").value = o.heartbeat_timeout_seconds ?? 10;
  $("#opt-human").checked = !!o.require_human_approval;
  const speed = String(o.latency_scale_pct ?? 100);
  $("#opt-speed").value = [...$("#opt-speed").options].some((x) => x.value === speed) ? speed : "100";

  const failures = (o.failures || []).map((f) => `${STAGE_LABEL[f.agent] || f.agent}: ${FAILURE_LABEL[f.kind] || f.kind} on the first ${f.attempts} attempt(s)`);
  if (o.simulated_policy_violation_rounds > 0) {
    failures.push(`Azure Policy (mock): a deny violation in the first ${o.simulated_policy_violation_rounds} design round(s)`);
  }
  const chaos = (s.chaos || []).map(describeChaos);
  $("#scenario-detail").innerHTML = `
    <p><strong>What to watch</strong></p>
    <ul>${(s.what_to_watch || []).map((w) => `<li>${esc(w)}</li>`).join("")}</ul>
    ${chaos.length ? `<p style="margin-top:8px"><strong>Injected failure</strong></p><ul>${chaos.map((c) => `<li>${esc(c)}</li>`).join("")}</ul>` : ""}
    ${failures.length ? `<p style="margin-top:8px"><strong>Simulated model and Azure errors</strong></p><ul>${failures.map((c) => `<li>${esc(c)}</li>`).join("")}</ul>` : ""}
    ${(s.manual_steps || []).length ? `<div class="manual"><strong>During the run:</strong> ${s.manual_steps.map(esc).join(" Then ")}</div>` : ""}
    <div id="input-note"></div>`;
  renderInputNote();
}

function applySample(sample) {
  $("#sample-select").value = sample.id;
  $("#business-input").value = sample.content;
  ui.inputEdited = false;
  renderInputSource();
}

function currentInputLabel() {
  const sample = ui.samples.find((x) => x.id === $("#sample-select").value);
  if (!sample) return "custom text";
  return ui.inputEdited ? `${sample.title}, edited` : sample.title;
}

function renderInputSource() {
  $("#input-source").textContent = currentInputLabel();
}

/** States which business input the run will use, and offers the scenario's default when it differs. */
function renderInputNote() {
  const note = $("#input-note");
  if (!note) return;
  const s = ui.scenarios.find((x) => x.id === ui.scenarioId);
  const fallback = ui.samples.find((x) => x.id === s?.sample_id);
  const differs = fallback && (ui.inputEdited || $("#sample-select").value !== fallback.id);
  note.className = "input-note";
  note.innerHTML = `Runs with <strong>${esc(currentInputLabel())}</strong>.` +
    (differs ? ` <button class="btn small" data-use-default-input>Use the scenario's sample (${esc(fallback.title)})</button>` : "");
}

function describeChaos(c) {
  const target = c.worker === "all" ? "every worker" : `the ${WORKER_LABEL[c.worker] || c.worker} worker`;
  const when = `${STAGE_LABEL[c.stage] || c.stage}${c.version ? ` (design v${c.version})` : ""}`;
  const restart = c.restart_after_seconds > 0 ? `, then restart it after ${c.restart_after_seconds}s` : ", and leave it down";
  const unit = c.stage === "documentation" ? "section" : c.stage === "waf_review" ? "pillar" : "item";
  return c.min_checkpoints > 0
    ? `Kill ${target} once the ${when} has checkpointed ${c.min_checkpoints} ${unit}${c.min_checkpoints === 1 ? "" : "s"}${restart}`
    : `Kill ${target} ${c.delay_seconds}s into ${when}${restart}`;
}

async function startRun() {
  const scenario = ui.scenarios.find((s) => s.id === ui.scenarioId);
  const sampleId = $("#sample-select").value;
  const sample = ui.samples.find((s) => s.id === sampleId);
  const input = $("#business-input").value;
  const body = {
    scenario_id: ui.scenarioId,
    sample_id: sampleId,
    business_input: sample && input === sample.content ? undefined : input,
    options: {
      waf_pass_score: Number($("#opt-pass").value) || 80,
      max_iterations_per_round: Number($("#opt-iterations").value) || 4,
      max_design_rounds: Number($("#opt-rounds").value) || 3,
      latency_scale_pct: Number($("#opt-speed").value) || 100,
      heartbeat_timeout_seconds: Number($("#opt-heartbeat").value) || 10,
      require_human_approval: $("#opt-human").checked,
      failures: scenario?.options?.failures || [],
      simulated_policy_violation_rounds: scenario?.options?.simulated_policy_violation_rounds || 0,
    },
    chaos: scenario?.chaos || [],
  };
  const btn = $("#start-run");
  const msg = $("#start-message");
  btn.disabled = true;
  msg.className = "form-message";
  msg.textContent = "Starting workflow…";
  try {
    const res = await api("/runs", { method: "POST", body });
    msg.textContent = "";
    openRun(res.workflow_id);
    setSetupCollapsed(true);
    refreshRuns();
  } catch (err) {
    msg.className = "form-message error";
    msg.textContent = `Could not start the run: ${err.message}`;
  } finally {
    btn.disabled = false;
  }
}

function openRun(id) {
  if (!id) return;
  ui.runId = id;
  ui.view = null;
  ui.artifacts = null;
  ui.artifactsVersion = -1;
  ui.designVersion = null;
  ui.reviewVersion = null;
  ui.timelineCount = -1;
  ui.signoffFor = null;
  history.replaceState(null, "", `#run=${encodeURIComponent(id)}`);
  if (window.innerWidth > 1000) setSetupCollapsed(true);
  $("#empty-state").hidden = true;
  $("#run-area").hidden = false;
  $("#title-block").innerHTML = `<div class="tb-cell"><div class="tb-title">Loading ${esc(id)}…</div></div>`;
  renderRecent();
  refreshRun();
}

// ───────────────────────────────────────────────────────────────── polling
async function refreshRun() {
  if (!ui.runId) return;
  const id = ui.runId;
  const view = await api(`/runs/${encodeURIComponent(id)}`);
  if (id !== ui.runId) return;
  ui.view = view;
  renderRun();
  if (view.artifacts_version !== ui.artifactsVersion) {
    const artifacts = await api(`/runs/${encodeURIComponent(id)}/artifacts`).catch(() => null);
    if (artifacts && id === ui.runId) {
      ui.artifacts = artifacts;
      ui.artifactsVersion = view.artifacts_version;
      if (ui.tab !== "timeline") renderTabs();
    }
  }
}

async function refreshWorkers() {
  ui.workers = await api("/workers");
  renderWorkers();
}

async function refreshLogs() {
  const res = await api(`/workers/${ui.logWorker}/logs?lines=160`);
  const text = (res.lines || []).join("\n");
  if (text === ui.lastLog) return;
  ui.lastLog = text;
  const pre = $("#log-output");
  const atBottom = pre.scrollTop + pre.clientHeight >= pre.scrollHeight - 30;
  pre.textContent = text || "No output yet.";
  if (atBottom) pre.scrollTop = pre.scrollHeight;
}

async function refreshRuns() {
  ui.runs = await api("/runs");
  renderRecent();
}

// ───────────────────────────────────────────────────────────────── run rendering
function renderRun() {
  const v = ui.view;
  if (!v) return;
  renderTitleBlock(v);
  renderSchematic(v);
  renderNarration(v);
  renderLedger(v);
  renderSignoff(v);
  renderChaosPlan(v);
  renderTabs();
}

function statusWord(v) {
  const map = {
    running: "Running", awaiting_human_approval: "Awaiting sign-off", completed: "Approved", rejected: "Not approved",
    failed: "Failed", canceled: "Canceled", terminated: "Terminated", timedout: "Timed out", loading: "Loading",
  };
  return map[v.status] || v.status || "Unknown";
}

function renderTitleBlock(v) {
  const scenario = ui.scenarios.find((s) => s.id === v.scenario_id);
  const iterations = (v.rounds || []).flatMap((r) => r.iterations || []);
  const scored = iterations.filter((i) => i.verdict);
  const latest = scored[scored.length - 1];
  const maxRounds = v.options?.max_design_rounds ?? 3;
  const source = { live: "Live query", cached: "Cached (query unavailable)", none: "Waiting for first query" }[v.state_source] || v.state_source;
  const running = v.temporal_status === "Running";
  $("#title-block").innerHTML = `
    <div class="tb-cell">
      <div class="tb-label">Drawing</div>
      <div class="tb-title">${esc(v.title || v.workflow_id)}</div>
      <div class="tb-id">Workflow <code>${esc(v.workflow_id)}</code>
        <button class="copy-btn" data-copy="${esc(v.workflow_id)}" title="Copy workflow ID" aria-label="Copy workflow ID">${icon.copy}</button></div>
      <div class="tb-actions">
        ${extLink(v.temporal_url, "Open in Temporal UI")}
        ${running ? '<button class="btn small" id="cancel-run">Cancel run</button>' : ""}
      </div>
    </div>
    <div class="tb-cell"><div class="tb-label">Status</div><div class="status-word ${esc(v.status)}">${esc(statusWord(v))}</div></div>
    <div class="tb-cell"><div class="tb-label">Elapsed</div><div class="tb-value">${esc(duration(v.elapsed_seconds))}</div></div>
    <div class="tb-cell"><div class="tb-label">Scenario</div><div class="tb-value" title="${esc(scenario?.name || v.scenario_id)}">${esc(scenario?.name || v.scenario_id || "Custom")}</div></div>
    <div class="tb-cell bottom"><div class="tb-label">Design round</div><div class="tb-value">${v.current_round ? `${v.current_round} of ${maxRounds}` : "Not started"}</div></div>
    <div class="tb-cell bottom"><div class="tb-label">Latest WAF score</div><div class="tb-value">${latest ? `${latest.score} / 100 on v${latest.version}` : "None yet"}</div></div>
    <div class="tb-cell bottom"><div class="tb-label">Workflow state</div><div class="tb-value" title="${esc(v.state_error)}">${esc(source)}</div></div>`;
}

function nodeByKey(v, key) {
  return (v.nodes || []).find((n) => n.key === key) || { key, title: STAGE_LABEL[key], status: "pending", language: "", summary: "" };
}

const STATUS_TEXT = {
  pending: [icon.dash, "Not started"],
  queued: [icon.clock, "Queued for a worker"],
  running: [icon.play, "Running"],
  stalled: [icon.warn, "No heartbeat"],
  retrying: [icon.warn, "Retrying"],
  waiting: [icon.user, "Waiting for a decision"],
  completed: [icon.check, "Completed"],
  failed: [icon.x, "Failed"],
  skipped: [icon.dash, "Not required"],
};

function nodeHtml(n) {
  const [ico, label] = STATUS_TEXT[n.status] || [icon.dash, n.status];
  const attempt = n.attempt > 1 ? `, attempt ${n.attempt}` : "";
  const langLabel = { dotnet: ".NET", python: "Python", human: "Human" }[n.language] || "";
  const live = ["running", "stalled"].includes(n.status);
  const phase = live && n.phase ? `${n.phase}${n.total_steps ? ` (${n.step} of ${n.total_steps})` : ""}` : n.status === "queued" || n.status === "retrying" ? n.phase : "";
  const bar = live && n.total_steps ? `<div class="bar"><span style="width:${Math.max(4, n.progress_pct)}%"></span></div>` : "";
  const failure = n.last_failure && ["retrying", "stalled", "queued"].includes(n.status) ? `<div class="node-failure">${esc(n.last_failure)}</div>` : "";
  const note = n.checkpoint_note ? `<div class="node-note">${esc(n.resumed ? "Resumed from checkpoint" : n.checkpoint_note)}</div>` : "";
  const summary = !live && n.summary ? `<div class="node-summary">${esc(n.summary)}</div>` : "";
  const who = n.worker_identity ? shortIdentity(n.worker_identity) : n.task_queue || "";
  const dur = n.status === "completed" && n.duration_ms ? duration(n.duration_ms / 1000) : "";
  const tools = (n.tools || []).length ? `<div class="tools" aria-label="Azure API calls">${n.tools.map(toolHtml).join("")}</div>` : "";
  return `
    <article class="node ${esc(n.status)}" aria-label="${esc(n.title)}: ${esc(label)}">
      <div class="node-head"><span class="node-title">${esc(n.title)}</span>${langLabel ? `<span class="lang ${esc(n.language)}">${langLabel}</span>` : ""}</div>
      <div class="node-status">${ico}<span>${esc(label + attempt)}</span></div>
      ${phase ? `<div class="node-phase">${esc(phase)}</div>` : ""}
      ${bar}${failure}${note}${summary}${tools}
      <div class="node-foot"><span class="who" title="${esc(n.worker_identity || n.task_queue)}">${esc(who)}${dur ? ` in ${dur}` : ""}</span>
        ${n.temporal_url ? `<a href="${esc(n.temporal_url)}" target="_blank" rel="noopener" title="Open in Temporal UI" aria-label="Open ${esc(n.title)} in Temporal UI">${icon.ext}</a>` : ""}</div>
    </article>`;
}

const TOOL_STATE = { running: "calling…", queued: "queued", retrying: "retrying", pending: "not called" };

function toolHtml(t) {
  const live = ["running", "queued", "retrying"].includes(t.status);
  const detail = live ? `${TOOL_STATE[t.status]}${t.attempt > 1 ? ` (attempt ${t.attempt})` : ""}` : t.detail || TOOL_STATE[t.status] || "";
  const title = [`${t.label}: ${t.activity_type} activity`, t.calls ? `${t.calls} call(s) so far` : "", t.last_failure ? `Last failure: ${t.last_failure}` : ""].filter(Boolean).join("\n");
  return `<span class="tool ${esc(t.status)}" title="${esc(title)}"><b>${esc(t.label)}</b> ${esc(detail)}</span>`;
}

function revisionMarks(v) {
  const rounds = v.rounds || [];
  if (!rounds.length) return '<span class="hint">Design versions appear here as revision marks with their WAF score.</span>';
  return rounds.map((r) => {
    const marks = (r.iterations || []).map((i) => {
      const done = !!i.verdict;
      const cls = !done ? "wip" : i.verdict === "approved" ? "pass" : "fail";
      return `<button class="rev ${cls}" data-rev="${i.version}" data-tab="${done ? "review" : "design"}" title="Design v${i.version}${done ? `: WAF ${i.score}/100, ${i.verdict.replace("_", " ")}` : ": in progress"}">
          <svg viewBox="0 0 30 26" aria-hidden="true"><path d="M15 2 28 24H2Z"/><text x="15" y="20">${i.version}</text></svg>
          <span class="score">${done ? i.score : "…"}</span></button>`;
    }).join("");
    return `${rounds.length > 1 ? `<span class="rev-round">Round ${r.round}</span>` : ""}${marks}`;
  }).join("");
}

function renderSchematic(v) {
  const n = Object.fromEntries(NODE_ORDER.map((k) => [k, nodeByKey(v, k)]));
  const rounds = v.rounds || [];
  const current = rounds[rounds.length - 1];
  const loopActive = ["running", "stalled", "retrying", "queued"].includes(n.architect.status) || ["running", "stalled", "retrying", "queued"].includes(n.waf_review.status);
  const TRIGGER = { approval_feedback: "sent back by the Approval Agent", policy_violation: "blocked by Azure Policy", human_feedback: "changes requested by a reviewer" };
  const trigger = current && current.trigger !== "initial" ? TRIGGER[current.trigger] || current.trigger.replaceAll("_", " ") : "";
  const wire = (from) => `<div class="wire${["pending", "skipped"].includes(from) ? " dim" : ""}" aria-hidden="true"></div>`;
  $("#schematic").innerHTML = `
    ${nodeHtml(n.requirements)}
    ${wire(n.requirements.status)}
    <div class="loop${loopActive ? " active" : ""}">
      <div class="loop-label"><strong>Design round ${current ? current.round : 1}</strong>
        <span class="muted">${trigger ? esc(trigger) : "child workflow"}</span>
        ${current?.temporal_url ? `<a href="${esc(current.temporal_url)}" target="_blank" rel="noopener">history</a>` : ""}</div>
      <div class="loop-row">
        ${nodeHtml(n.architect)}
        <div class="loop-wires" aria-hidden="true"><span>design</span><div class="w fwd"></div><div class="w back"></div><span>findings</span></div>
        ${nodeHtml(n.waf_review)}
      </div>
      <div class="revisions">${revisionMarks(v)}</div>
    </div>
    ${wire(n.approval.status)}
    ${nodeHtml(n.approval)}
    ${wire(n.human_approval.status === "skipped" ? n.documentation.status : n.human_approval.status)}
    ${nodeHtml(n.human_approval)}
    ${wire(n.documentation.status)}
    ${nodeHtml(n.documentation)}`;
}

function renderNarration(v) {
  const el = $("#narration");
  const nodes = (v.nodes || []);
  const workerUp = (name) => ui.workers.find((w) => w.name === name)?.status === "running";
  let cls = "";
  let html = "";
  const iterations = (v.rounds || []).flatMap((r) => r.iterations || []);
  const timeout = v.options?.heartbeat_timeout_seconds ?? 10;

  if (v.connection_error) {
    cls = "bad";
    html = `Cannot reach the Temporal Service: ${esc(v.connection_error)}. Workers and runs resume once it is back.`;
  } else if (v.status === "completed") {
    html = `<strong>Done.</strong> The architecture was approved and documented after ${iterations.length} design iteration(s) in ${esc(duration(v.elapsed_seconds))}. Open the Document tab to read it.`;
  } else if (["rejected", "failed", "canceled", "terminated", "timedout"].includes(v.status)) {
    cls = "bad";
    html = `<strong>${esc(statusWord(v))}.</strong> ${esc(v.error || "The run ended without an approved design.")}`;
  } else if (v.human?.awaiting) {
    cls = "warn";
    html = `<strong>Waiting for your sign-off on design v${v.human.design_version}.</strong> The workflow is parked durably: no worker is busy, and it survives worker or server restarts.`;
  } else {
    const pick = ["stalled", "retrying", "running", "queued"].map((s) => nodes.find((x) => x.status === s)).find(Boolean);
    if (!pick) {
      html = v.status === "loading" ? "Loading run state…" : "Waiting for the next step…";
    } else if (pick.status === "stalled") {
      cls = "warn";
      html = `<strong>No heartbeat from ${esc(WORKER_LABEL[pick.worker] || pick.worker)}</strong> for ${Math.round(pick.heartbeat_age_seconds)}s while running the ${esc(pick.title)}. Temporal will fail attempt ${pick.attempt} at ${timeout}s and retry it on the next available worker.`;
    } else if (pick.status === "retrying") {
      cls = "warn";
      const down = pick.worker && !workerUp(pick.worker) ? ` The ${esc(WORKER_LABEL[pick.worker])} worker is down, so the retry waits until one is polling.` : " The retry will start automatically.";
      html = `<strong>${esc(pick.title)} attempt ${pick.attempt - 1} failed</strong>: ${esc(pick.last_failure || "error")}.${down}`;
    } else if (pick.status === "running") {
      const phase = pick.phase ? `${pick.phase.charAt(0).toLowerCase()}${pick.phase.slice(1)}` : "working";
      const steps = pick.total_steps ? ` (step ${pick.step} of ${pick.total_steps})` : "";
      html = `<strong>${esc(pick.title)}</strong> is ${esc(phase)}${steps} on <code>${esc(shortIdentity(pick.worker_identity))}</code>${pick.attempt > 1 ? `, attempt ${pick.attempt}` : ""}.`;
    } else {
      const down = pick.worker && !workerUp(pick.worker);
      cls = down ? "warn" : "";
      html = `<strong>${esc(pick.title)}</strong> is queued on <code>${esc(pick.task_queue)}</code>.${down ? ` The ${esc(WORKER_LABEL[pick.worker])} worker is down; the task starts as soon as one polls the queue.` : " It starts as soon as a worker polls the queue."}`;
    }
    if (v.state_source === "cached") {
      html = `<strong>Orchestrator offline</strong>, showing last known state. ${html}`;
      cls = "warn";
    }
  }
  el.className = `narration ${cls}`;
  el.innerHTML = html;
}

function renderLedger(v) {
  const w = v.work || {};
  const kills = w.worker_kills || 0;
  const failed = w.failed_attempts || 0;
  const plural = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;
  const causes = [kills ? plural(kills, "worker kill") : "", failed ? plural(failed, "failed attempt") : ""].filter(Boolean).join(" and ");
  const recovered = causes
    ? `<div class="recovered">Recovered automatically from ${causes}. All ${w.completed_agent_calls || 0} completed model calls and ${plural(w.azure_tool_calls || 0, "Azure call")} were kept; none re-ran.${w.checkpoint_resumes ? ` ${plural(w.checkpoint_resumes, "agent")} resumed from a heartbeat checkpoint.` : ""}</div>`
    : `<div class="recovered none">No failures yet. Use the Workers panel to kill a worker at any point.</div>`;
  const mock = ui.config?.llm_provider === "mock";
  $("#ledger").innerHTML = `
    <div class="cell"><div class="k">Agent calls completed</div><div class="v">${w.completed_agent_calls || 0}</div></div>
    <div class="cell"><div class="k">Azure calls${ui.config?.azure_mode === "mock" ? " (mock)" : ""}</div><div class="v">${w.azure_tool_calls || 0}</div></div>
    <div class="cell"><div class="k">Tokens (in / out)${mock ? ", estimated" : ""}</div><div class="v">${tokens(w.input_tokens)} / ${tokens(w.output_tokens)}</div></div>
    <div class="cell" title="Tokens priced at list rates for the configured model; your bill may differ"><div class="k">Model cost${mock ? " (illustrative)" : " (list price)"}</div><div class="v">${dollars(w.est_cost_micro_usd)}</div></div>
    <div class="cell"><div class="k">Failures survived</div><div class="v">${kills + failed}</div></div>
    ${recovered}`;
}

function renderSignoff(v) {
  const panel = $("#signoff");
  if (!v.human?.awaiting) {
    panel.hidden = true;
    ui.signoffFor = null;
    return;
  }
  const key = `${v.workflow_id}:${v.human.since}`;
  if (ui.signoffFor === key) return;
  ui.signoffFor = key;
  panel.hidden = false;
  panel.innerHTML = `
    <h3>Sign off design v${v.human.design_version}</h3>
    <p>${esc(v.human.reason)}. Your decision is sent to the workflow as a Temporal Update and acknowledged synchronously.</p>
    <textarea id="signoff-comments" rows="2" placeholder="Comments (sent to the Architect if you request changes)"></textarea>
    <div class="row">
      <input id="signoff-name" placeholder="Your name" value="Lead architect" aria-label="Reviewer name">
      <button class="btn approve" data-decide="approve">Approve design</button>
      <button class="btn" data-decide="changes">Request changes</button>
    </div>`;
}

async function submitDecision(approved) {
  const comments = $("#signoff-comments")?.value || "";
  const reviewer = $("#signoff-name")?.value || "";
  if (!approved && !comments.trim() && !confirm("Request changes without a comment?")) return;
  $$("[data-decide]").forEach((b) => (b.disabled = true));
  try {
    const res = await api(`/runs/${encodeURIComponent(ui.runId)}/human-decision`, { method: "POST", body: { approved, comments, reviewer } });
    toast(res.message || (approved ? "Design approved" : "Changes requested"));
  } catch (err) {
    toast(err.message, true);
    $$("[data-decide]").forEach((b) => (b.disabled = false));
  }
}

function renderChaosPlan(v) {
  const box = $("#chaos-plan");
  const chaos = v.chaos || [];
  if (!chaos.length) {
    box.hidden = true;
    return;
  }
  box.hidden = false;
  box.innerHTML = `<h3>Planned failure for this run</h3><ul>${chaos.map((c) => `
    <li class="${c.fired ? "fired" : ""}">${esc(describeChaos(c))}
      <small>${c.fired ? `Fired at ${esc(clock(c.fired_at))}: ${esc(c.outcome)}` : "Armed: waits for that agent to be running"}</small></li>`).join("")}</ul>`;
}

// ───────────────────────────────────────────────────────────────── recent runs
function renderRecent() {
  const list = [...ui.runs];
  if (ui.runId && !list.some((r) => r.workflow_id === ui.runId)) {
    list.unshift({ workflow_id: ui.runId, title: ui.view?.title || ui.runId, status: "Running", started_at: new Date().toISOString() });
  }
  $("#recent-runs").innerHTML = list.length ? list.map((r) => `
    <li><button data-run="${esc(r.workflow_id)}" aria-current="${r.workflow_id === ui.runId}">
      <span class="dot ${esc(r.status)}" title="${esc(r.status)}"></span>
      <span class="t" title="${esc(r.workflow_id)}">${esc(r.title)}</span>
      <span class="when">${esc(ago(r.started_at))}</span></button></li>`).join("")
    : '<li class="muted" style="font-size:13px">No runs yet.</li>';
}

// ───────────────────────────────────────────────────────────────── workers
function renderWorkers() {
  const html = ui.workers.map((w) => {
    const running = w.status === "running";
    const restarting = !running && w.restart_scheduled_at;
    const live = (w.pollers || []).filter((p) => p.seconds_ago >= 0 && p.seconds_ago < 75);
    const stateText = running ? "Running" : restarting
      ? `Restarting in ${Math.max(0, Math.round((new Date(w.restart_scheduled_at) - Date.now()) / 1000))}s`
      : { killed: "Killed", crashed: "Crashed", error: "Cannot start", stopped: "Stopped", killing: "Stopping" }[w.status] || w.status;
    const lang = w.language === "python" ? "Python" : ".NET";
    return `
      <div class="worker ${running ? "" : restarting ? "pending-restart" : "down"}">
        <div class="worker-head">
          <span class="worker-name">${esc(w.display_name)} <span class="lang ${esc(w.language)}">${lang}</span></span>
          <span class="worker-state ${running ? "running" : "down"}">${esc(stateText)}</span>
        </div>
        <div class="worker-hosts">${esc(w.hosts)}</div>
        <dl class="worker-facts">
          <dt>Task queue</dt><dd><code>${esc(w.task_queue)}</code></dd>
          ${running ? `<dt>Process</dt><dd>pid ${w.pid}, up ${esc(duration(w.uptime_seconds))}</dd>` : ""}
          <dt>Restarts</dt><dd>${w.restarts}${w.last_exit_code != null && !running ? `, last exit code ${w.last_exit_code}` : ""}</dd>
          <dt>Temporal sees</dt><dd title="${esc((w.pollers || []).map((p) => `${p.identity} (${Math.round(p.seconds_ago)}s ago)`).join("\n"))}">${live.length} poller${live.length === 1 ? "" : "s"}${live[0] ? `, last ${Math.round(live[0].seconds_ago)}s ago` : ""}</dd>
          ${w.last_error ? `<dt>Error</dt><dd title="${esc(w.last_error)}">${esc(w.last_error)}</dd>` : ""}
        </dl>
        <div class="worker-foot">
          <div class="btn-row">
            ${running ? `<button class="btn small danger" data-worker-action="kill" data-worker="${esc(w.name)}">Kill</button>
                         <button class="btn small" data-worker-action="restart" data-worker="${esc(w.name)}">Restart</button>`
                      : `<button class="btn small" data-worker-action="start" data-worker="${esc(w.name)}">Start</button>`}
          </div>
          <label class="toggle"><input type="checkbox" data-auto-restart="${esc(w.name)}" ${w.auto_restart ? "checked" : ""}> Auto-restart</label>
        </div>
      </div>`;
  }).join("");
  const box = $("#workers");
  if (box.dataset.html !== html) {
    box.innerHTML = html;
    box.dataset.html = html;
  }
  if (!$("#log-tabs").children.length) renderLogTabs();
}

function renderLogTabs() {
  $("#log-tabs").innerHTML = WORKERS.map((w) => `<button role="tab" data-log="${w}" aria-selected="${w === ui.logWorker}">${esc(WORKER_LABEL[w])}</button>`).join("");
}

// ───────────────────────────────────────────────────────────────── tabs
function renderTabs() {
  $$("#tabs button").forEach((b) => b.setAttribute("aria-selected", String(b.dataset.tab === ui.tab)));
  const panel = $("#tab-panel");
  const v = ui.view;
  if (!v) return;
  if (ui.tab === "timeline") return renderTimeline(panel, v);
  const a = ui.artifacts;
  const renderers = { requirements: renderRequirements, design: renderDesign, review: renderReview, approval: renderApproval, document: renderDocument };
  const key = `${ui.tab}:${ui.artifactsVersion}:${ui.designVersion}:${ui.reviewVersion}`;
  if (panel.dataset.key === key) return;
  panel.dataset.key = key;
  renderers[ui.tab]?.(panel, a || {});
}

function renderTimeline(panel, v) {
  const events = v.events || [];
  if (panel.dataset.key === "timeline" && ui.timelineCount === events.length) return;
  const list = panel.querySelector(".timeline");
  const atBottom = !list || list.scrollTop + list.clientHeight >= list.scrollHeight - 40;
  ui.timelineCount = events.length;
  panel.dataset.key = "timeline";
  const srcIcon = { workflow: icon.flow, temporal: icon.server, worker: icon.cpu };
  const from = (e) => (e.source === "worker" ? WORKER_LABEL[e.stage] || e.stage : STAGE_LABEL[e.stage] || "");
  panel.innerHTML = `
    <div class="legend">
      <span>${icon.flow} recorded by the workflow</span>
      <span>${icon.server} observed in Temporal (attempts, failures)</span>
      <span>${icon.cpu} worker process events</span>
    </div>
    <ol class="timeline">${events.map((e) => `
      <li><time>${esc(clock(e.at))}</time><span class="src" title="${esc(e.source)}">${srcIcon[e.source] || ""}</span>
        <span class="k-${esc(e.kind)}">${esc(e.message)}${from(e) && e.source !== "workflow" ? `<span class="from">${esc(from(e))}</span>` : ""}</span></li>`).join("")}</ol>`;
  const newList = panel.querySelector(".timeline");
  if (atBottom) newList.scrollTop = newList.scrollHeight;
}

const metaLine = (m) => !m ? "" :
  `<span class="art-meta">${esc(m.display_name || m.agent)} on ${esc(shortIdentity(m.worker_identity))}, ${m.provider === "mock" ? "mock model" : m.provider === "mock-azure" ? "mocked Azure API" : esc(m.model)}, attempt ${m.attempt}, ${esc(duration((m.duration_ms || 0) / 1000))}${m.resumed_from_checkpoint ? ", resumed from checkpoint" : ""}</span>`;
const usd = (n) => `$${Number(n || 0).toLocaleString("en-US")}`;

const reqTable = (items) => `<table class="grid"><thead><tr><th>ID</th><th>Requirement</th><th>Category</th><th>Priority</th></tr></thead>
  <tbody>${items.map((r) => `<tr><td class="id">${esc(r.id)}</td><td>${esc(r.text)}</td><td>${esc(r.category)}</td><td>${esc(r.priority)}</td></tr>`).join("")}</tbody></table>`;

const listSection = (title, items) => items?.length ? `<div class="art-section"><h4>${esc(title)}</h4><ul>${items.map((i) => `<li>${esc(i)}</li>`).join("")}</ul></div>` : "";

function renderRequirements(panel, a) {
  const r = a.requirements;
  if (!r) return (panel.innerHTML = '<p class="placeholder">The Requirements Agent has not finished yet.</p>');
  const av = r.availability || {}, sec = r.security || {}, sc = r.scale || {};
  const mins = (m) => (m == null || m < 0 ? "Not specified" : m >= 60 && m % 60 === 0 ? `${m / 60} h` : `${m} min`);
  panel.innerHTML = `
    <div class="art-head"><h3>${esc(r.title)}</h3>${metaLine(r.agent_meta)}</div>
    <p class="lede">${esc(r.summary)}</p>
    <div class="chips">${(r.tags || []).map((t) => `<span class="chip">${esc(t.replaceAll("_", " "))}</span>`).join("")}</div>
    <div class="art-section"><h4>Architecture profile</h4>
      <div class="kv">
        <div><span class="k">Workload type</span>${esc(r.workload_type)}</div>
        <div><span class="k">Availability target</span>${esc(av.target_sla)}</div>
        <div><span class="k">RTO / RPO</span>${esc(mins(av.rto_minutes))} / ${esc(mins(av.rpo_minutes))}</div>
        <div><span class="k">Multi-region</span>${av.multi_region ? "Required" : "Not required"}</div>
        <div><span class="k">Compliance</span>${esc((sec.compliance || []).join(", ") || "None stated")}</div>
        <div><span class="k">Data classification</span>${esc(sec.data_classification)}</div>
        <div><span class="k">Identity</span>${esc(sec.identity)}</div>
        <div><span class="k">Scale</span>${esc(sc.peak_load || sc.users || "Not specified")}</div>
      </div></div>
    <div class="art-section"><h4>Functional requirements</h4>${reqTable(r.functional || [])}</div>
    <div class="art-section"><h4>Non-functional requirements</h4>${reqTable(r.non_functional || [])}</div>
    ${listSection("Constraints", r.constraints)}${listSection("Assumptions", r.assumptions)}${listSection("Open questions", r.open_questions)}`;
}

function picker(kind, versions, selected) {
  return `<div class="version-picker">Version ${versions.map((v) => `<button data-pick="${kind}" data-version="${v}" aria-pressed="${v === selected}">v${v}</button>`).join("")}</div>`;
}

function renderDesign(panel, a) {
  const designs = a.designs || [];
  if (!designs.length) return (panel.innerHTML = '<p class="placeholder">No design yet. The Azure Architect Agent starts after the requirements are structured.</p>');
  const versions = designs.map((d) => d.version);
  const selected = versions.includes(ui.designVersion) ? ui.designVersion : versions[versions.length - 1];
  const d = designs.find((x) => x.version === selected);
  const prev = designs.find((x) => x.version === selected - 1);
  const prevKeys = new Set((prev?.components || []).map((c) => c.key));
  const layers = {};
  (d.components || []).forEach((c) => (layers[c.layer] ||= []).push(c));
  panel.innerHTML = `
    ${picker("design", versions, selected)}
    <div class="art-head"><h3>Design v${d.version}</h3>${metaLine(d.agent_meta)}</div>
    <p class="lede">${esc(d.summary)}</p>
    <div class="art-section"><h4>Request path</h4><div class="diagram" data-mermaid="${esc(designToMermaid(d))}"></div>
      <p class="muted" style="font-size:13px;margin:6px 0 0">Not drawn: services used by every component, such as ${esc((d.components || []).filter((c) => ["security", "operations"].includes(c.layer) || CROSS_CUTTING.has(c.key)).map((c) => c.name).join(", "))}.</p></div>
    ${listSection(d.version === 1 ? "Notes" : `Changes from v${d.version - 1}`, d.changes_from_previous)}
    ${azureChecksHtml((a.groundings || []).find((g) => g.design_version === d.version), d)}
    <div class="art-section"><h4>Components (${(d.components || []).length})</h4>
      <div class="layers">${Object.entries(layers).map(([layer, comps]) => `
        <div class="layer"><h5>${esc(layer)}</h5><ul>${comps.map((c) => `
          <li class="${prev && !prevKeys.has(c.key) ? "new" : ""}" title="${prev && !prevKeys.has(c.key) ? "Added in this version" : ""}">${esc(c.name)}
            <small>${esc(c.sku)}${c.addresses?.length ? `; addresses ${esc(c.addresses.join(", "))}` : ""}</small></li>`).join("")}</ul></div>`).join("")}
      </div></div>
    <div class="art-section"><h4>Architecture decisions</h4>
      <table class="grid"><thead><tr><th>ID</th><th>Decision</th><th>Rationale</th></tr></thead><tbody>
      ${(d.decisions || []).map((x) => `<tr><td class="id">${esc(x.id)}</td><td><strong>${esc(x.title)}</strong><br>${esc(x.decision)}</td><td>${esc(x.rationale)}</td></tr>`).join("")}
      </tbody></table></div>`;
  renderMermaid(panel);
}

function azureChecksHtml(g, d) {
  if (!g) return `<div class="art-section"><h4>Azure checks</h4><p class="muted">Region and pricing checks for v${d.version} have not run yet.</p></div>`;
  const region = g.region_check || {};
  const cost = g.cost_estimate || {};
  const items = [...(cost.line_items || [])].sort((x, y) => y.monthly_usd - x.monthly_usd);
  const unavailable = (region.checks || []).filter((c) => !c.available);
  const delta = d.est_monthly_cost_usd && cost.monthly_total_usd ? Math.round(((d.est_monthly_cost_usd - cost.monthly_total_usd) * 100) / cost.monthly_total_usd) : 0;
  return `
    <div class="art-section azure">
      <div class="art-head"><h4>Azure checks for v${d.version}</h4>${metaLine(region.tool_meta)}</div>
      <p class="muted">Results of the <code>azure_region_check</code> and <code>azure_cost_estimate</code> activities (${esc(region.source || cost.source || "")}). They ran in parallel after the architect, and both the WAF reviewer and the next architect iteration receive them.</p>
      <div class="azure-grid">
        <div>
          <h5>Region availability: ${esc(region.primary_region || "?")}${region.secondary_region ? ` and ${esc(region.secondary_region)}` : ""}</h5>
          ${(region.warnings || []).length
            ? `<ul class="warn-list">${region.warnings.map((w) => `<li>${esc(w)}</li>`).join("")}</ul>`
            : `<p class="ok-line">All ${(region.checks || []).length} service and region checks passed.</p>`}
          ${unavailable.length ? `<p class="muted">Unavailable: ${esc(unavailable.map((c) => `${c.service} in ${c.region}`).join("; "))}</p>` : ""}
        </div>
        <div>
          <h5>Estimated run cost: ${usd(cost.monthly_total_usd)} / month</h5>
          ${delta && Math.abs(delta) >= 25 ? `<p class="muted">The architect estimated ${usd(d.est_monthly_cost_usd)} (${delta > 0 ? "+" : ""}${delta}%).</p>` : ""}
          <table class="grid compact"><thead><tr><th>Service</th><th>SKU</th><th>Region</th><th class="num">USD / month</th></tr></thead><tbody>
          ${items.slice(0, 12).map((i) => `<tr><td>${esc(i.service)}</td><td>${esc(i.sku)}</td><td>${esc(i.region)}</td><td class="num">${usd(i.monthly_usd)}</td></tr>`).join("")}
          ${items.length > 12 ? `<tr><td colspan="3" class="muted">${items.length - 12} smaller line items</td><td class="num">${usd(items.slice(12).reduce((t, i) => t + i.monthly_usd, 0))}</td></tr>` : ""}
          </tbody></table>
          ${(cost.assumptions || []).length ? `<details><summary>Assumptions</summary><ul>${cost.assumptions.map((x) => `<li>${esc(x)}</li>`).join("")}</ul></details>` : ""}
        </div>
      </div>
    </div>`;
}

function policyHtml(p) {
  if (!p) return "";
  const denies = (p.violations || []).filter((v) => v.effect === "deny");
  const audits = (p.violations || []).filter((v) => v.effect !== "deny");
  return `
    <div class="policy ${p.compliant ? "ok" : "deny"}">
      <div class="art-head"><h4>Azure Policy: ${p.compliant ? "compliant" : `${denies.length} deny violation${denies.length === 1 ? "" : "s"}`}</h4>${metaLine(p.tool_meta)}</div>
      <p class="muted">${esc(p.initiative)}, ${(p.evaluated_policies || []).length} policies evaluated against design v${p.design_version}. A deny blocks approval in the workflow code, whatever the Approval Agent decides.</p>
      ${(p.violations || []).length ? `<table class="grid compact"><thead><tr><th>Effect</th><th>Policy</th><th>Finding</th><th>Remediation</th></tr></thead><tbody>
        ${[...denies, ...audits].map((v) => `<tr><td><span class="sev ${v.effect === "deny" ? "high" : "low"}">${esc(v.effect)}</span></td><td>${esc(v.policy_name)}${v.simulated ? '<br><small class="muted">injected by the scenario</small>' : ""}</td><td>${esc(v.message)}</td><td>${esc(v.remediation)}</td></tr>`).join("")}
      </tbody></table>` : ""}
    </div>`;
}

function renderReview(panel, a) {
  const reviews = a.reviews || [];
  if (!reviews.length) return (panel.innerHTML = '<p class="placeholder">No WAF review yet.</p>');
  const versions = reviews.map((r) => r.design_version);
  const selected = versions.includes(ui.reviewVersion) ? ui.reviewVersion : versions[versions.length - 1];
  const r = reviews.find((x) => x.design_version === selected);
  const ok = r.verdict === "approved";
  const order = { high: 0, medium: 1, low: 2 };
  const findings = [...(r.findings || [])].sort((x, y) => order[x.severity] - order[y.severity]);
  panel.innerHTML = `
    ${picker("review", versions, selected)}
    <div class="art-head"><h3>Well-Architected review of design v${r.design_version}</h3>${metaLine(r.agent_meta)}</div>
    <div style="display:flex;gap:28px;align-items:center;flex-wrap:wrap;margin-bottom:10px">
      <div><div class="big-score">${r.overall_score}<small> / 100</small></div><div class="verdict ${ok ? "ok" : "no"}">${ok ? "Passed" : "Needs revision"} (pass mark ${r.pass_score})</div></div>
      <div class="pillars">${(r.pillar_scores || []).map((p) => `
        <div class="pillar"><span>${esc(p.pillar)}</span><div class="track"><span class="${p.score < 50 ? "low" : p.score < 80 ? "mid" : ""}" style="width:${p.score}%"></span></div><b>${p.score}</b></div>`).join("")}</div>
    </div>
    <p class="lede">${esc(r.summary)}</p>
    ${r.agent_meta?.checkpoint_note ? `<p class="node-note">${esc(r.agent_meta.checkpoint_note)}</p>` : ""}
    ${r.resolved_since_previous?.length ? `<p class="muted">Resolved since the previous version: ${esc(r.resolved_since_previous.join(", "))}</p>` : ""}
    <div class="art-section"><h4>Open findings (${findings.length})</h4>
      ${findings.length ? `<table class="grid"><thead><tr><th>ID</th><th>Severity</th><th>Finding</th><th>Recommendation</th></tr></thead><tbody>
      ${findings.map((f) => `<tr><td class="id">${esc(f.id)}</td><td><span class="sev ${esc(f.severity)}">${esc(f.severity)}</span></td>
        <td><strong>${esc(f.title)}</strong><br><span class="muted">${esc(f.pillar)}. ${esc(f.rationale)}</span></td><td>${esc(f.recommendation)}</td></tr>`).join("")}
      </tbody></table>` : '<p class="muted">No open findings.</p>'}</div>`;
}

function renderApproval(panel, a) {
  const approvals = a.approvals || [];
  if (!approvals.length) return (panel.innerHTML = '<p class="placeholder">The Approval Agent runs after the design passes its WAF review.</p>');
  const human = a.human_decision;
  const policies = a.policy_checks || [];
  panel.innerHTML = [...approvals].reverse().map((x) => {
    const policy = policies.find((p) => p.round === x.round && p.design_version === x.design_version);
    const blocked = x.approved && policy && !policy.compliant;
    return `
    <div class="art-section">
      <div class="art-head"><h3>Round ${x.round}: design v${x.design_version} ${blocked ? "approved by the agent, blocked by Azure Policy" : x.approved ? "approved" : "sent back"}</h3>${metaLine(x.agent_meta)}</div>
      ${policyHtml(policy)}
      <p class="lede">${esc(x.rationale)}</p>
      ${listSection("Blocking feedback for the architect", x.feedback)}
      ${listSection("Conditions and follow-ups", x.conditions)}
      <details><summary>Traceability (${(x.traceability || []).filter((t) => t.satisfied).length} of ${(x.traceability || []).length} satisfied)</summary>
        <table class="grid"><thead><tr><th>Requirement</th><th>Satisfied</th><th>Evidence</th></tr></thead><tbody>
        ${(x.traceability || []).map((t) => `<tr><td class="id">${esc(t.requirement_id)}</td><td>${t.satisfied ? "Yes" : "<strong>No</strong>"}</td><td>${esc(t.note)}</td></tr>`).join("")}
        </tbody></table></details>
    </div>`;
  }).join("") + (human ? `<div class="art-section"><h4>Human decision</h4><p>${human.approved ? "Approved" : "Changes requested"} by ${esc(human.reviewer)} at ${esc(clock(human.decided_at))}${human.comments ? `: “${esc(human.comments)}”` : ""}</p></div>` : "");
}

function renderDocument(panel, a) {
  const doc = a.document;
  if (!doc) return (panel.innerHTML = '<p class="placeholder">The Documentation Agent writes the final document after approval.</p>');
  const pub = a.publication;
  const published = pub
    ? `<div class="publication"><strong>Published</strong> by the <code>azure_publish_document</code> activity to <code>${esc(pub.url)}</code>
        ${pub.source === "mock-azure" ? `<span class="muted">(mock: nothing was uploaded; a copy was written to <code>${esc(pub.local_copy)}</code>)</span>` : ""}
        <br><small class="muted">${esc(pub.bytes.toLocaleString("en-US"))} bytes, SHA-256 ${esc((pub.content_sha256 || "").slice(0, 16))}…, blob name fixed per design version so a retried upload overwrites the same blob.</small></div>`
    : '<div class="publication muted">Publishing to Azure Storage once the document is written…</div>';
  panel.innerHTML = `<div class="art-head"><span></span>${metaLine(doc.agent_meta)}</div>${published}<div class="doc">${markdown(doc.markdown)}</div>`;
  renderMermaid(panel);
}

// ───────────────────────────────────────────────────────────────── diagrams & markdown
// Request-path diagram: cross-cutting services (identity, secrets, monitoring) are listed, not drawn,
// and layers are shown by colour - this keeps Mermaid's layout readable.
const CROSS_CUTTING = new Set(["entra_id", "key_vault", "monitor"]);
const LAYER_STYLE = {
  edge: "fill:#e4ebfb,stroke:#2557d6", compute: "fill:#ffffff,stroke:#15233b", data: "fill:#e2f2ea,stroke:#1b8a5a",
  integration: "fill:#fbf0d9,stroke:#b87700", ai: "fill:#f6e6f0,stroke:#a1307a", analytics: "fill:#eef0f3,stroke:#5b6b7f",
  resilience: "fill:#f8e3e1,stroke:#c23b32", network: "fill:#f3f6f9,stroke:#5b6b7f", security: "fill:#f3f6f9,stroke:#5b6b7f",
  operations: "fill:#f3f6f9,stroke:#5b6b7f",
};

function designToMermaid(d) {
  const id = (k) => `n_${String(k).replace(/[^A-Za-z0-9]/g, "_")}`;
  const label = (t) => String(t).replace(/"/g, "#quot;").replace(/\|/g, "/");
  const byKey = Object.fromEntries((d.components || []).map((c) => [c.key, c]));
  const flows = (d.data_flows || []).filter((f) => !CROSS_CUTTING.has(f.source) && !CROSS_CUTTING.has(f.target));
  const used = [...new Set(flows.flatMap((f) => [f.source, f.target]))];
  const actors = { users: '(["Users"])', devices: '(["Devices / sensors"])', onprem: '[("On-premises systems")]' };
  const lines = ["flowchart LR"];
  used.forEach((k) => {
    if (actors[k]) lines.push(`  ${id(k)}${actors[k]}`);
    else if (byKey[k]) lines.push(`  ${id(k)}["${label(byKey[k].name)}"]`);
  });
  flows.forEach((f) => lines.push(`  ${id(f.source)} -->${f.label ? `|${label(f.label)}|` : ""} ${id(f.target)}`));
  lines.push("  classDef actor fill:#15233b,stroke:#15233b,color:#ffffff");
  Object.entries(LAYER_STYLE).forEach(([layer, style]) => lines.push(`  classDef ${layer} ${style},color:#15233b`));
  const actorIds = used.filter((k) => actors[k]).map(id);
  if (actorIds.length) lines.push(`  class ${actorIds.join(",")} actor`);
  Object.keys(LAYER_STYLE).forEach((layer) => {
    const members = used.filter((k) => byKey[k]?.layer === layer).map(id);
    if (members.length) lines.push(`  class ${members.join(",")} ${layer}`);
  });
  return lines.join("\n");
}

const MERMAID_CONFIG = {
  startOnLoad: false,
  securityLevel: "strict",
  theme: "base",
  flowchart: { curve: "basis", htmlLabels: true },
  themeVariables: {
    fontFamily: "Barlow, Segoe UI, sans-serif", fontSize: "13px",
    primaryColor: "#ffffff", primaryBorderColor: "#15233b", primaryTextColor: "#15233b",
    lineColor: "#5b6b7f", clusterBkg: "#f3f6f9", clusterBorder: "#c5cfd9", tertiaryColor: "#edf1f4",
  },
};

let mermaidLib = null;
function loadScript(src) {
  return new Promise((resolve, reject) => {
    const el = document.createElement("script");
    el.src = src;
    el.onload = resolve;
    el.onerror = reject;
    document.head.appendChild(el);
  });
}

/** Mermaid from wwwroot/vendor (bundled, works offline) or the jsDelivr CDN. */
async function loadMermaid() {
  if (mermaidLib !== null) return mermaidLib;
  try {
    await loadScript("vendor/mermaid.min.js");
    mermaidLib = window.mermaid;
  } catch {
    try {
      mermaidLib = (await import("https://cdn.jsdelivr.net/npm/mermaid@11/dist/mermaid.esm.min.mjs")).default;
    } catch (err) {
      console.warn("Mermaid unavailable - showing diagram source instead", err);
      mermaidLib = false;
    }
  }
  if (mermaidLib) mermaidLib.initialize(MERMAID_CONFIG);
  return mermaidLib;
}

let mermaidCounter = 0;
async function renderMermaid(root) {
  const targets = $$("[data-mermaid]", root);
  if (!targets.length) return;
  const lib = await loadMermaid();
  for (const el of targets) {
    const code = el.dataset.mermaid;
    const fallback = (why) => `<p class="offline">${why}</p><details><summary>Show Mermaid source</summary><pre>${esc(code)}</pre></details>`;
    if (!lib) {
      el.innerHTML = fallback("The diagram renderer could not be loaded (vendor/mermaid.min.js is missing and cdn.jsdelivr.net is unreachable).");
      continue;
    }
    try {
      const { svg } = await lib.render(`mmd-${++mermaidCounter}`, code);
      el.innerHTML = svg;
    } catch (err) {
      el.innerHTML = fallback(`The diagram could not be rendered: ${esc(err?.message || err)}`);
    }
  }
}

function inline(text) {
  return esc(text)
    .replace(/`([^`]+)`/g, "<code>$1</code>")
    .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
    .replace(/(^|[\s(])\*([^*\s][^*]*)\*/g, "$1<em>$2</em>")
    .replace(/\[([^\]]+)\]\((https?:[^)\s]+)\)/g, '<a href="$2" target="_blank" rel="noopener">$1</a>');
}

/** Small Markdown renderer (headings, lists, tables, quotes, code, mermaid) so the UI works offline. */
function markdown(src) {
  const lines = String(src || "").replace(/\r/g, "").split("\n");
  const out = [];
  let i = 0;
  const cells = (row) => row.trim().replace(/^\||\|$/g, "").split("|").map((c) => c.trim());
  while (i < lines.length) {
    const line = lines[i];
    const fence = line.match(/^```\s*(\w*)/);
    if (fence) {
      const body = [];
      i++;
      while (i < lines.length && !lines[i].startsWith("```")) body.push(lines[i++]);
      i++;
      out.push(fence[1] === "mermaid" ? `<div class="diagram" data-mermaid="${esc(body.join("\n"))}"></div>` : `<pre><code>${esc(body.join("\n"))}</code></pre>`);
      continue;
    }
    const heading = line.match(/^(#{1,4})\s+(.*)$/);
    if (heading) {
      out.push(`<h${heading[1].length}>${inline(heading[2])}</h${heading[1].length}>`);
      i++;
      continue;
    }
    if (/^\s*\|/.test(line) && i + 1 < lines.length && /^\s*\|?\s*:?-{2,}/.test(lines[i + 1])) {
      const head = cells(line);
      i += 2;
      const rows = [];
      while (i < lines.length && /^\s*\|/.test(lines[i])) rows.push(cells(lines[i++]));
      out.push(`<table><thead><tr>${head.map((h) => `<th>${inline(h)}</th>`).join("")}</tr></thead><tbody>${rows.map((r) => `<tr>${r.map((c) => `<td>${inline(c)}</td>`).join("")}</tr>`).join("")}</tbody></table>`);
      continue;
    }
    if (/^>\s?/.test(line)) {
      const body = [];
      while (i < lines.length && /^>\s?/.test(lines[i])) body.push(lines[i++].replace(/^>\s?/, ""));
      out.push(`<blockquote>${inline(body.join(" "))}</blockquote>`);
      continue;
    }
    if (/^\s*[-*]\s+/.test(line) || /^\s*\d+\.\s+/.test(line)) {
      const ordered = /^\s*\d+\.\s+/.test(line);
      const items = [];
      while (i < lines.length && (ordered ? /^\s*\d+\.\s+/ : /^\s*[-*]\s+/).test(lines[i])) items.push(lines[i++].replace(/^\s*(?:[-*]|\d+\.)\s+/, ""));
      out.push(`<${ordered ? "ol" : "ul"}>${items.map((x) => `<li>${inline(x)}</li>`).join("")}</${ordered ? "ol" : "ul"}>`);
      continue;
    }
    if (!line.trim()) {
      i++;
      continue;
    }
    const para = [];
    while (i < lines.length && lines[i].trim() && !/^(#{1,4}\s|```|>|\s*[-*]\s|\s*\d+\.\s|\s*\|)/.test(lines[i])) para.push(lines[i++]);
    if (!para.length) para.push(lines[i++]);
    out.push(`<p>${inline(para.join(" "))}</p>`);
  }
  return out.join("\n");
}

boot();
