"""Deterministic Well-Architected Framework (WAF) review used when LLM_PROVIDER=mock.

The review is evaluated pillar by pillar so the Activity can checkpoint after each pillar via heartbeat
details. If the worker dies mid-review, the next attempt resumes from the last completed pillar instead
of starting over (in LLM mode that saves real model calls and money).
"""

from __future__ import annotations

from typing import Any

from .knowledge import condition_matches, load_knowledge, practice_severity
from .models import (
    ArchitectureDesign,
    PillarScore,
    RequirementsDocument,
    WafFinding,
    WafReview,
)

PILLAR_PENALTY = {"high": 24, "medium": 12, "low": 3}


def pillars() -> list[str]:
    return list(load_knowledge()["pillars"])


def _rationale(practice: dict[str, Any], req: RequirementsDocument) -> str:
    kb = load_knowledge()
    for nfr in req.non_functional:
        if practice["key"] in kb["nfr_category_practices"].get(nfr.category, []):
            return f"Needed to satisfy {nfr.id}: {nfr.text[:110]}"
    tags = set(req.tags)
    if "regulated" in tags and practice["pillar"] == "Security":
        frameworks = ", ".join(req.security.compliance) or "regulatory obligations"
        return f"Expected control for {frameworks}."
    return "Well-Architected Framework recommendation for this workload profile."


def evaluate_pillar(pillar: str, req: RequirementsDocument, design: ArchitectureDesign) -> dict[str, Any]:
    """Evaluate one pillar. Returns a JSON-friendly dict so it can be stored in a heartbeat checkpoint."""
    kb = load_knowledge()
    applied = set(design.practices)
    findings: list[dict[str, Any]] = []
    for practice in kb["practices"]:
        if practice["pillar"] != pillar:
            continue
        if practice["key"] in applied:
            continue
        if not condition_matches(practice["applies"], req.tags, applied):
            continue
        findings.append(
            {
                "id": practice["id"],
                "pillar": pillar,
                "severity": practice_severity(practice, req.tags),
                "title": practice["title"],
                "recommendation": practice["recommendation"],
                "rationale": _rationale(practice, req),
                "practice": practice["key"],
            }
        )
    penalty = sum(PILLAR_PENALTY[f["severity"]] for f in findings)
    score = max(20, 100 - penalty)
    highs = sum(1 for f in findings if f["severity"] == "high")
    if not findings:
        summary = "No material gaps found."
    else:
        summary = f"{len(findings)} open finding(s)" + (f", {highs} high severity" if highs else "") + "."
    return {"pillar": pillar, "score": score, "summary": summary, "findings": findings}


def assemble_review(
    request_id: str,
    iteration: int,
    pass_score: int,
    design: ArchitectureDesign,
    pillar_results: list[dict[str, Any]],
    scoring: str = "weights",
) -> WafReview:
    """Combine per-pillar results into one review.

    scoring="weights"     - mock mode: 100 minus the knowledge-base weight of every open finding
    scoring="pillar_mean" - LLM mode: the mean of the five pillar scores
    """
    kb = load_knowledge()
    weights = kb["severity_weights"]
    findings = [WafFinding(**f) for result in pillar_results for f in result["findings"]]
    if scoring == "pillar_mean" and pillar_results:
        overall = round(sum(r["score"] for r in pillar_results) / len(pillar_results))
    else:
        overall = max(0, 100 - sum(weights[f.severity] for f in findings))
    highs = [f for f in findings if f.severity == "high"]
    approved = overall >= pass_score and not highs
    current_ids = {f.id for f in findings}
    resolved = [fid for fid in design.addressed_findings if fid not in current_ids]
    if approved:
        summary = (f"Design v{design.version} meets the bar: score {overall}/100 (pass {pass_score}) with no "
                   f"high-severity findings. {len(findings)} lower-severity item(s) remain as recommendations.")
    else:
        reasons = []
        if overall < pass_score:
            reasons.append(f"score {overall} is below the pass mark of {pass_score}")
        if highs:
            reasons.append(f"{len(highs)} high-severity finding(s) are open")
        summary = f"Design v{design.version} needs revision: " + " and ".join(reasons) + "."
    return WafReview(
        request_id=request_id,
        design_version=design.version,
        iteration=iteration,
        overall_score=overall,
        pass_score=pass_score,
        verdict="approved" if approved else "needs_revision",
        summary=summary,
        pillar_scores=[
            PillarScore(pillar=r["pillar"], score=r["score"], summary=r["summary"], findings_count=len(r["findings"]))
            for r in pillar_results
        ],
        findings=findings,
        resolved_since_previous=resolved,
    )
