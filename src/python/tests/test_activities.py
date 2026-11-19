"""Activity-level test using Temporal's ActivityEnvironment (requires the temporalio package)."""

from __future__ import annotations

import asyncio
import dataclasses

import pytest

pytest.importorskip("temporalio")

from sa_agents import mock_requirements, mock_waf  # noqa: E402
from sa_agents.config import repo_root  # noqa: E402
from sa_agents.models import ArchitectureDesign  # noqa: E402


def _req(sample: str):
    text = (repo_root() / "samples" / "inputs" / f"{sample}.md").read_text(encoding="utf-8")
    return mock_requirements.analyze("test", "", text)



def test_waf_activity_resumes_from_heartbeat_checkpoint(monkeypatch):
    pytest.importorskip("temporalio.testing")
    from temporalio.testing import ActivityEnvironment

    from sa_agents.activities import PythonAgents
    from sa_agents.config import LlmSettings
    from sa_agents.models import AgentSettings, WafReviewInput

    req = _req("retail-order-platform")
    design = ArchitectureDesign(version=1, practices=["managed_identity"])
    first_two = [mock_waf.evaluate_pillar(p, req, design) for p in mock_waf.pillars()[:2]]

    env = ActivityEnvironment()
    env.info = dataclasses.replace(env.info, attempt=2,
                                   heartbeat_details=[{"design_version": 1, "pillar_results": first_two}])
    monkeypatch.setenv("LLM_PROVIDER", "mock")  # the resume logic is the same for real models; no key needed here
    agents = PythonAgents(LlmSettings.from_env(), "test-worker")
    inp = WafReviewInput(request_id="t", iteration=1, pass_score=85, requirements=req, design=design,
                         agent_settings=AgentSettings(latency_scale_pct=10))
    review = asyncio.run(env.run(agents.waf_review_agent, inp))
    assert review.agent_meta.resumed_from_checkpoint
    assert len(review.pillar_scores) == 5
