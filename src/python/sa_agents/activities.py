"""Python agent Activities: Requirements Agent and WAF Review Agent.

The .NET orchestrator Workflow calls these by name ("requirements_agent", "waf_review_agent") on the
``sa-python-agents`` Task Queue. Temporal handles retries, timeouts and failover between workers; the code
here only has to (1) do the work, (2) heartbeat progress, and (3) resume from the last heartbeat
checkpoint when an earlier attempt died part-way through.
"""

from __future__ import annotations

import asyncio
import dataclasses
import json
import time
from datetime import timedelta
from typing import Any, Optional

from temporalio import activity
from temporalio.exceptions import ApplicationError

from . import llm, mock_requirements, mock_waf
from .config import LlmSettings
from .models import (
    AgentMeta,
    AgentSettings,
    AvailabilityProfile,
    Requirement,
    RequirementsAgentInput,
    RequirementsDocument,
    ScaleProfile,
    SecurityProfile,
    WafReview,
    WafReviewInput,
)

RESET = "\033[0m"
COLORS = {"info": "\033[36m", "ok": "\033[32m", "warn": "\033[33m", "err": "\033[31m", "dim": "\033[90m"}


def log(kind: str, message: str) -> None:
    stamp = time.strftime("%H:%M:%S")
    print(f"{COLORS['dim']}{stamp}{RESET} {COLORS.get(kind, '')}{message}{RESET}", flush=True)


def _json(obj: Any) -> str:
    return json.dumps(dataclasses.asdict(obj) if dataclasses.is_dataclass(obj) else obj, default=str)


class AgentRun:
    """Per-attempt helper: timing, chaos injection, heartbeats and AgentMeta bookkeeping."""

    def __init__(self, agent: str, display: str, settings: AgentSettings, llm_settings: LlmSettings, identity: str):
        self.agent = agent
        self.display = display
        self.settings = settings or AgentSettings()
        self.llm = llm_settings
        self.identity = identity
        self.info = activity.info()
        self.started = time.monotonic()
        self.input_tokens = 0
        self.output_tokens = 0
        self.resumed = False
        self.checkpoint_note = ""
        self.notes: list[str] = []
        # Merged into every heartbeat so the latest checkpoint is never overwritten by a progress-only beat.
        self.sticky: dict[str, Any] = {}

    # -- chaos -----------------------------------------------------------------------------------------------
    def _failure(self, kind: str):
        for failure in self.settings.failures or []:
            if failure.agent == self.agent and failure.kind == kind and self.info.attempt <= failure.attempts:
                return failure
        return None

    async def chaos_before_work(self) -> None:
        if self._failure("rate_limit"):
            await asyncio.sleep(0.8)
            log("err", f"✖ {self.display} · attempt {self.info.attempt} · HTTP 429 from model endpoint (chaos)")
            raise ApplicationError(
                f"HTTP 429 Too Many Requests from model deployment '{self.llm.model}' "
                f"(simulated by demo chaos settings, attempt {self.info.attempt})",
                type="RateLimitError",
                next_retry_delay=timedelta(seconds=3),
            )
        if self._failure("timeout"):
            await self.think("Calling model", 0, 1, seconds=2.5)
            log("err", f"✖ {self.display} · attempt {self.info.attempt} · model call timed out (chaos)")
            raise ApplicationError(
                f"Model call timed out after 30s (simulated by demo chaos settings, attempt {self.info.attempt})",
                type="ModelTimeoutError",
            )

    def chaos_after_work(self) -> None:
        if self._failure("invalid_output"):
            log("err", f"✖ {self.display} · attempt {self.info.attempt} · output failed schema validation (chaos)")
            raise ApplicationError(
                "Model output failed JSON schema validation: required property missing "
                f"(simulated by demo chaos settings, attempt {self.info.attempt})",
                type="InvalidModelOutputError",
            )

    # -- progress --------------------------------------------------------------------------------------------
    def heartbeat(self, phase: str, step: int, total: int, **extra: Any) -> None:
        details = {"agent": self.agent, "phase": phase, "step": step, "total_steps": total,
                   "attempt": self.info.attempt, **self.sticky, **extra}
        activity.heartbeat(details)

    async def think(self, phase: str, step: int, total: int, seconds: float, **extra: Any) -> None:
        """Simulated model latency, heartbeating every half second so a dead worker is noticed quickly."""
        remaining = seconds * max(10, self.settings.latency_scale_pct) / 100.0
        while remaining > 0:
            self.heartbeat(phase, step, total, **extra)
            chunk = min(0.5, remaining)
            await asyncio.sleep(chunk)
            remaining -= chunk

    def add_usage(self, input_tokens: int, output_tokens: int) -> None:
        self.input_tokens += input_tokens
        self.output_tokens += output_tokens

    def meta(self) -> AgentMeta:
        cost = (self.input_tokens * self.llm.input_price_per_1k_micro
                + self.output_tokens * self.llm.output_price_per_1k_micro) // 1000
        return AgentMeta(
            agent=self.agent,
            display_name=self.display,
            language="python",
            provider=self.llm.provider,
            model=self.llm.model,
            worker_identity=self.identity,
            attempt=self.info.attempt,
            duration_ms=int((time.monotonic() - self.started) * 1000),
            input_tokens=self.input_tokens,
            output_tokens=self.output_tokens,
            est_cost_micro_usd=cost,
            resumed_from_checkpoint=self.resumed,
            checkpoint_note=self.checkpoint_note,
            notes=self.notes,
        )


class PythonAgents:
    def __init__(self, llm_settings: LlmSettings, identity: str):
        self.llm = llm_settings
        self.identity = identity

    # ======================================================================================== Requirements
    @activity.defn(name="requirements_agent")
    async def requirements_agent(self, inp: RequirementsAgentInput) -> RequirementsDocument:
        run = AgentRun("requirements", "Requirements Agent", inp.agent_settings, self.llm, self.identity)
        log("info", f"▶ Requirements Agent · {inp.request_id} · attempt {run.info.attempt} · {self.llm.label}")
        await run.chaos_before_work()

        system_prompt = llm.load_prompt("requirements_agent")
        if self.llm.is_mock:
            total = len(mock_requirements.PHASES)
            for i, phase in enumerate(mock_requirements.PHASES, start=1):
                await run.think(phase, i, total, seconds=1.3)
            doc = mock_requirements.analyze(inp.request_id, inp.title, inp.business_input)
            run.add_usage(len(system_prompt) // 4 + len(inp.business_input) // 4 + 350, len(_json(doc)) // 4)
        else:
            run.heartbeat("Calling model", 1, 2)
            data, tokens_in, tokens_out = await llm.complete_json(
                self.llm,
                system_prompt,
                json.dumps({"title": inp.title, "business_input": inp.business_input}),
                "requirements",
                heartbeat=lambda: {"agent": "requirements", "phase": f"Waiting for {self.llm.model}", "step": 1,
                                   "total_steps": 2, "attempt": run.info.attempt},
            )
            run.add_usage(tokens_in, tokens_out)
            run.heartbeat("Validating structured output", 2, 2)
            doc = requirements_from_llm(inp, data)

        run.chaos_after_work()
        doc.agent_meta = run.meta()
        log("ok", f"✔ Requirements Agent · {len(doc.functional)} functional / {len(doc.non_functional)} "
                  f"non-functional requirements · tags={','.join(doc.tags)}")
        return doc

    # ======================================================================================== WAF review
    @activity.defn(name="waf_review_agent")
    async def waf_review_agent(self, inp: WafReviewInput) -> WafReview:
        run = AgentRun("waf_review", "WAF Review Agent", inp.agent_settings, self.llm, self.identity)
        pillars = mock_waf.pillars()

        # Resume from the last heartbeat checkpoint if a previous attempt died mid-review.
        completed: list[dict[str, Any]] = []
        saved = _last_checkpoint()
        if saved and saved.get("design_version") == inp.design.version:
            completed = list(saved.get("pillar_results") or [])
        if completed:
            run.resumed = True
            done_names = ", ".join(r["pillar"] for r in completed)
            run.checkpoint_note = (f"Resumed from heartbeat checkpoint of attempt {run.info.attempt - 1}: "
                                   f"{len(completed)}/{len(pillars)} pillars reused ({done_names})")
            log("warn", f"↻ WAF Review · design v{inp.design.version} · attempt {run.info.attempt} · {run.checkpoint_note}")
        else:
            log("info", f"▶ WAF Review Agent · design v{inp.design.version} · attempt {run.info.attempt} · "
                        f"{self.llm.label}")

        run.sticky = {"design_version": inp.design.version, "pillar_results": completed,
                      "completed_pillars": [r["pillar"] for r in completed]}
        await run.chaos_before_work()
        system_prompt = llm.load_prompt("waf_review_agent")

        remaining = [(i, p) for i, p in enumerate(pillars, start=1) if not any(r["pillar"] == p for r in completed)]

        def checkpoint(result: dict[str, Any], index: int) -> None:
            # The pillar result becomes durable in Temporal via the heartbeat details.
            completed.append(result)
            run.sticky = {"design_version": inp.design.version, "pillar_results": completed,
                          "completed_pillars": [r["pillar"] for r in completed]}
            run.heartbeat(f"{result['pillar']} complete", len(completed), len(pillars))
            log("dim", f"   · {result['pillar']}: score {result['score']} ({len(result['findings'])} findings) [checkpointed]")

        if self.llm.is_mock:
            for index, pillar in remaining:
                await run.think(f"Evaluating {pillar}", index, len(pillars), seconds=2.0)
                result = mock_waf.evaluate_pillar(pillar, inp.requirements, inp.design)
                run.add_usage(len(system_prompt) // 4 + len(_json(inp.design)) // 4 + 400,
                              len(json.dumps(result)) // 4 + 120)
                checkpoint(result, index)
        else:
            # Real model: evaluate the remaining pillars concurrently, checkpointing each as it finishes.
            context = {
                "requirements": dataclasses.asdict(inp.requirements),
                "design": dataclasses.asdict(inp.design),
                "azure_checks": dataclasses.asdict(inp.grounding) if inp.grounding else None,
            }
            names = ", ".join(p for _, p in remaining)
            run.heartbeat(f"Evaluating {len(remaining)} pillars in parallel", len(completed) + 1, len(pillars))

            async def review_pillar(index: int, pillar: str) -> None:
                data, tokens_in, tokens_out = await llm.complete_json(
                    self.llm, system_prompt, json.dumps({"pillar": pillar, **context}), "waf_pillar",
                    heartbeat=lambda: {"agent": "waf_review", "phase": f"Evaluating {names} ({self.llm.model})",
                                       "step": len(completed) + 1, "total_steps": len(pillars),
                                       "attempt": run.info.attempt, **run.sticky})
                run.add_usage(tokens_in, tokens_out)
                checkpoint(pillar_from_llm(pillar, data), index)

            tasks = [asyncio.ensure_future(review_pillar(i, p)) for i, p in remaining]
            try:
                await asyncio.gather(*tasks)
            except BaseException:
                # One pillar failed (e.g. a 429): stop the others. Pillars already checkpointed are kept and the
                # retry only re-evaluates what is missing.
                for t in tasks:
                    t.cancel()
                raise

        ordered = sorted(completed, key=lambda r: pillars.index(r["pillar"]) if r["pillar"] in pillars else 99)
        review = mock_waf.assemble_review(inp.request_id, inp.iteration, inp.pass_score, inp.design, ordered,
                                          scoring="weights" if self.llm.is_mock else "pillar_mean")
        run.chaos_after_work()
        review.agent_meta = run.meta()
        log("ok" if review.verdict == "approved" else "warn",
            f"✔ WAF Review · design v{inp.design.version} · score {review.overall_score}/100 · {review.verdict}")
        return review


def _last_checkpoint() -> Optional[dict[str, Any]]:
    details = activity.info().heartbeat_details
    if not details:
        return None
    last = details[0]
    return last if isinstance(last, dict) else None


# ============================================================================================ LLM mapping
def _str_list(value: Any) -> list[str]:
    if isinstance(value, list):
        return [str(v) if not isinstance(v, dict) else str(v.get("text") or v) for v in value]
    return [str(value)] if value else []


def _requirements(items: Any, prefix: str, kind: str) -> list[Requirement]:
    result: list[Requirement] = []
    for i, item in enumerate(items or [], start=1):
        if isinstance(item, str):
            item = {"text": item}
        result.append(Requirement(
            id=str(item.get("id") or f"{prefix}-{i:02d}"),
            kind=kind,
            category=str(item.get("category") or ("application" if kind == "functional" else "general")),
            text=str(item.get("text") or item.get("description") or ""),
            priority=str(item.get("priority") or "must").lower(),
            source=str(item.get("source") or "input"),
        ))
    return result


def requirements_from_llm(inp: RequirementsAgentInput, data: dict[str, Any]) -> RequirementsDocument:
    avail = data.get("availability") or {}
    sec = data.get("security") or {}
    scale = data.get("scale") or {}
    functional = _requirements(data.get("functional"), "FR", "functional")
    if not functional:
        raise ApplicationError("Model output contained no functional requirements", type="InvalidModelOutputError")

    def _int(value: Any, default: int) -> int:
        try:
            return int(value)
        except (TypeError, ValueError):
            return default

    return RequirementsDocument(
        request_id=inp.request_id,
        title=str(data.get("title") or inp.title),
        summary=str(data.get("summary") or ""),
        workload_type=str(data.get("workload_type") or ""),
        functional=functional,
        non_functional=_requirements(data.get("non_functional"), "NFR", "non_functional"),
        constraints=_str_list(data.get("constraints")),
        assumptions=_str_list(data.get("assumptions")),
        open_questions=_str_list(data.get("open_questions")),
        integrations=_str_list(data.get("integrations")),
        availability=AvailabilityProfile(
            target_sla=str(avail.get("target_sla") or ""),
            sla_basis_points=_int(avail.get("sla_basis_points"), 0),
            rto_minutes=_int(avail.get("rto_minutes"), -1),
            rpo_minutes=_int(avail.get("rpo_minutes"), -1),
            multi_region=bool(avail.get("multi_region")),
            notes=str(avail.get("notes") or ""),
        ),
        security=SecurityProfile(
            compliance=_str_list(sec.get("compliance")),
            data_classification=str(sec.get("data_classification") or "internal"),
            identity=str(sec.get("identity") or "Microsoft Entra ID"),
            network_isolation=bool(sec.get("network_isolation")),
            encryption=str(sec.get("encryption") or ""),
            notes=_str_list(sec.get("notes")),
        ),
        scale=ScaleProfile(
            users=str(scale.get("users") or ""),
            peak_load=str(scale.get("peak_load") or ""),
            latency_target=str(scale.get("latency_target") or ""),
            data_volume=str(scale.get("data_volume") or ""),
        ),
        tags=sorted({str(t) for t in data.get("tags") or []}),
    )


def pillar_from_llm(pillar: str, data: dict[str, Any]) -> dict[str, Any]:
    abbreviations = {"Reliability": "REL", "Security": "SEC", "Cost Optimization": "COST",
                     "Operational Excellence": "OPS", "Performance Efficiency": "PERF"}
    findings = []
    for i, f in enumerate(data.get("findings") or [], start=1):
        severity = str(f.get("severity") or "medium").lower()
        findings.append({
            "id": str(f.get("id") or f"WAF-{abbreviations.get(pillar, 'GEN')}-L{i:02d}"),
            "pillar": pillar,
            "severity": severity if severity in ("high", "medium", "low") else "medium",
            "title": str(f.get("title") or ""),
            "recommendation": str(f.get("recommendation") or ""),
            "rationale": str(f.get("rationale") or ""),
            "practice": "",
        })
    # Score is computed from the findings (not taken from the model) so iterations are comparable:
    # 100 - 20 per high - 8 per medium - 2 per low.
    penalty = {"high": 20, "medium": 8, "low": 2}
    score = max(0, 100 - sum(penalty[f["severity"]] for f in findings))
    highs = sum(1 for f in findings if f["severity"] == "high")
    summary = str(data.get("summary") or "") or (f"{len(findings)} finding(s)" + (f", {highs} high" if highs else ""))
    return {"pillar": pillar, "score": score, "summary": summary, "findings": findings}
