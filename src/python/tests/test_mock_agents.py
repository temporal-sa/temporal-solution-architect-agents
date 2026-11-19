"""Unit tests for the deterministic mock agents (no Temporal server needed).

Run from src/python:   python -m pytest -q
"""

from __future__ import annotations

import asyncio
import dataclasses
from pathlib import Path

import pytest

from sa_agents import mock_requirements, mock_waf
from sa_agents.config import repo_root
from sa_agents.models import ArchitectureDesign

SAMPLES = repo_root() / "samples" / "inputs"


def _req(sample: str):
    text = (SAMPLES / f"{sample}.md").read_text(encoding="utf-8")
    return mock_requirements.analyze("test", "", text)


def test_retail_requirements_are_structured():
    doc = _req("retail-order-platform")
    assert doc.title == "Omnichannel Order Management Platform"
    assert {"pci", "high_availability", "multi_region", "burst_scale"} <= set(doc.tags)
    assert doc.availability.sla_basis_points == 9995
    assert doc.availability.rto_minutes == 30 and doc.availability.rpo_minutes == 5
    assert len(doc.functional) == 6 and doc.functional[0].id == "FR-01"
    assert any(r.category == "dr" for r in doc.non_functional)


def test_requirements_are_deterministic():
    assert dataclasses.asdict(_req("pharmacy-refill-service")) == dataclasses.asdict(_req("pharmacy-refill-service"))


def test_free_form_input_still_produces_requirements():
    doc = mock_requirements.analyze("t", "Chat app", "We need an internal chat app. Employees must be able to "
                                                     "search history. It should support 99.9% availability.")
    assert doc.functional, "capability sentences become functional requirements"
    assert "internal" in doc.tags


def test_waf_review_flags_gaps_and_checkpoints_by_pillar():
    req = _req("retail-order-platform")
    design = ArchitectureDesign(version=1, practices=["managed_identity", "observability", "iac_cicd"])
    results = [mock_waf.evaluate_pillar(p, req, design) for p in mock_waf.pillars()]
    review = mock_waf.assemble_review("test", 1, 85, design, results)
    assert review.verdict == "needs_revision"
    assert any(f.id == "WAF-REL-02" and f.severity == "high" for f in review.findings)
    # Each pillar result is JSON-friendly so it can live in heartbeat details.
    assert all(isinstance(r["findings"], list) for r in results)


def test_waf_review_approves_complete_design():
    req = _req("enterprise-knowledge-assistant")
    from sa_agents.knowledge import load_knowledge
    all_practices = [p["key"] for p in load_knowledge()["practices"]]
    design = ArchitectureDesign(version=3, practices=all_practices)
    results = [mock_waf.evaluate_pillar(p, req, design) for p in mock_waf.pillars()]
    review = mock_waf.assemble_review("test", 3, 85, design, results)
    assert review.verdict == "approved" and review.overall_score == 100
