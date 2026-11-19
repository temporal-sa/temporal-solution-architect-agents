"""Request/response mapping for each LLM provider (no network calls)."""

from __future__ import annotations

import dataclasses

import pytest

pytest.importorskip("temporalio")

from temporalio.exceptions import ApplicationError  # noqa: E402

from sa_agents import llm  # noqa: E402
from sa_agents.config import LlmSettings  # noqa: E402


def settings(provider: str, **overrides) -> LlmSettings:
    base = LlmSettings(provider=provider, base_url="https://example.test", api_key="k", model="m", auth="key",
                       token_scope="", anthropic_version="2026-10-21", effort="low", temperature="", max_tokens=1000,
                       timeout_seconds=5, input_price_per_1k_micro=1, output_price_per_1k_micro=1)
    return dataclasses.replace(base, **overrides)


def test_anthropic_request_uses_messages_api_with_json_schema_and_effort():
    url, headers, body = llm.build_request(settings("anthropic"), "sys", "user", "waf_pillar")
    assert url == "https://example.test/v1/messages"
    assert headers["x-api-key"] == "k" and headers["anthropic-version"] == "2026-10-21"
    assert body["system"] == "sys" and body["messages"] == [{"role": "user", "content": "user"}]
    assert body["output_config"]["format"]["type"] == "json_schema"
    assert body["output_config"]["effort"] == "low"
    assert "temperature" not in body


def test_openai_request_uses_strict_json_schema():
    url, headers, body = llm.build_request(settings("openai", temperature="0.2"), "sys", "user", "approval")
    assert url == "https://example.test/chat/completions"
    assert headers["Authorization"] == "Bearer k"
    assert body["response_format"]["json_schema"]["strict"] is True
    assert body["temperature"] == 0.2


def test_azure_openai_uses_api_key_header():
    _, headers, _ = llm.build_request(settings("azure_openai"), "s", "u", "doc_section")
    assert headers["api-key"] == "k"


def test_parse_anthropic_skips_thinking_blocks():
    data, tokens_in, tokens_out = llm.parse_response(settings("anthropic"), {
        "stop_reason": "end_turn",
        "content": [{"type": "thinking", "thinking": "..."}, {"type": "text", "text": '{"markdown": "## Hi"}'}],
        "usage": {"input_tokens": 10, "output_tokens": 5},
    })
    assert data == {"markdown": "## Hi"} and (tokens_in, tokens_out) == (10, 5)


def test_parse_anthropic_truncation_is_non_retryable():
    with pytest.raises(ApplicationError) as err:
        llm.parse_response(settings("anthropic"), {"stop_reason": "max_tokens", "content": [], "usage": {}})
    assert err.value.non_retryable


def test_parse_openai():
    data, tokens_in, tokens_out = llm.parse_response(settings("openai"), {
        "choices": [{"message": {"content": '{"approved": true}'}, "finish_reason": "stop"}],
        "usage": {"prompt_tokens": 3, "completion_tokens": 4},
    })
    assert data == {"approved": True} and (tokens_in, tokens_out) == (3, 4)
