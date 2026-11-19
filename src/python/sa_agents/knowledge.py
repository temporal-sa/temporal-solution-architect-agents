"""Loads the shared mock knowledge base (knowledge/mock-azure-knowledge.json)."""

from __future__ import annotations

import json
from functools import lru_cache
from typing import Any, Iterable

from .config import repo_root


@lru_cache(maxsize=1)
def load_knowledge() -> dict[str, Any]:
    path = repo_root() / "knowledge" / "mock-azure-knowledge.json"
    with path.open(encoding="utf-8") as f:
        return json.load(f)


def condition_matches(cond: Any, tags: Iterable[str], design_practices: Iterable[str] = ()) -> bool:
    """Evaluate a KB condition: true/false, {always}, {any_tags}, {not_tags}, {design_any}."""
    if cond is True:
        return True
    if not cond:
        return False
    tag_set = set(tags)
    if cond.get("always"):
        result = True
    else:
        result = False
        if "any_tags" in cond:
            result = bool(tag_set.intersection(cond["any_tags"]))
        if "design_any" in cond:
            result = result or bool(set(design_practices).intersection(cond["design_any"]))
    if result and "not_tags" in cond and tag_set.intersection(cond["not_tags"]):
        return False
    # A condition that only contains not_tags means "everything except".
    if set(cond.keys()) == {"not_tags"}:
        return not tag_set.intersection(cond["not_tags"])
    return result


def practice_severity(practice: dict[str, Any], tags: Iterable[str]) -> str:
    severity = practice.get("severity", "medium")
    for override in practice.get("severity_overrides", []):
        if condition_matches({"any_tags": override["any_tags"]}, tags):
            severity = override["severity"]
    return severity
