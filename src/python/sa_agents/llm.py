"""Provider-neutral LLM client (stdlib only) with schema-enforced JSON output.

Providers (LLM_PROVIDER):
  * ``anthropic``    - Claude via the Anthropic Messages API (default). Structured output through
                       ``output_config.format`` (JSON schema) and latency control through ``output_config.effort``.
  * ``openai``       - OpenAI or any OpenAI-compatible endpoint (``response_format`` json_schema, strict).
  * ``azure_openai`` - Azure OpenAI / Microsoft Foundry v1 endpoint, same wire format as OpenAI.

Every agent passes the name of a JSON schema in ``prompts/schemas``; the same schema is enforced on every
provider, so swapping providers never changes the shape of an agent's output.

Errors are mapped to Temporal ApplicationErrors so the Activity retry policy decides what happens:
429 / 5xx / overloaded / timeouts are retryable, auth / bad-request / refusals are not.
"""

from __future__ import annotations

import asyncio
import json
import re
import time
import urllib.error
import urllib.request
from datetime import timedelta
from functools import lru_cache
from typing import Any, Callable, Optional

from temporalio import activity
from temporalio.exceptions import ApplicationError

from .config import LlmSettings, repo_root

_entra_token: dict[str, Any] = {}


def load_prompt(name: str) -> str:
    return (repo_root() / "prompts" / f"{name}.md").read_text(encoding="utf-8")


@lru_cache(maxsize=None)
def load_schema(name: str) -> dict[str, Any]:
    return json.loads((repo_root() / "prompts" / "schemas" / f"{name}.json").read_text(encoding="utf-8"))


# ------------------------------------------------------------------------------------------- request / response
def build_request(settings: LlmSettings, system_prompt: str, user_content: str, schema_name: str,
                  max_tokens: Optional[int] = None) -> tuple[str, dict[str, str], dict[str, Any]]:
    """Return (url, headers, body) for one structured-output call. Pure function (unit tested)."""
    schema = load_schema(schema_name)
    if settings.provider == "anthropic":
        output_config: dict[str, Any] = {"format": {"type": "json_schema", "schema": schema}}
        if settings.effort:
            output_config["effort"] = settings.effort
        body: dict[str, Any] = {
            "model": settings.model,
            "max_tokens": max_tokens or settings.max_tokens,
            "system": system_prompt,
            "messages": [{"role": "user", "content": user_content}],
            "output_config": output_config,
        }
        headers = {"content-type": "application/json", "anthropic-version": settings.anthropic_version}
        if settings.auth == "entra":
            headers["Authorization"] = f"Bearer {_entra_bearer(settings)}"
        else:
            headers["x-api-key"] = settings.api_key
        return f"{settings.base_url}/v1/messages", headers, body

    body = {
        "model": settings.model,
        "messages": [
            {"role": "system", "content": system_prompt},
            {"role": "user", "content": user_content},
        ],
        "response_format": {
            "type": "json_schema",
            "json_schema": {"name": schema_name, "strict": True, "schema": schema},
        },
    }
    if settings.temperature:
        body["temperature"] = float(settings.temperature)
    headers = {"Content-Type": "application/json"}
    if settings.provider == "azure_openai":
        if settings.auth == "entra":
            headers["Authorization"] = f"Bearer {_entra_bearer(settings)}"
        else:
            headers["api-key"] = settings.api_key
    else:
        headers["Authorization"] = f"Bearer {settings.api_key}"
    return f"{settings.base_url}/chat/completions", headers, body


def parse_response(settings: LlmSettings, response: dict[str, Any]) -> tuple[dict[str, Any], int, int]:
    """Return (json_output, input_tokens, output_tokens). Pure function (unit tested)."""
    if settings.provider == "anthropic":
        stop = response.get("stop_reason")
        usage = response.get("usage") or {}
        tokens_in, tokens_out = int(usage.get("input_tokens", 0)), int(usage.get("output_tokens", 0))
        if stop == "refusal":
            raise ApplicationError("Claude declined to answer this request (stop_reason=refusal)",
                                   type="ModelRefusalError", non_retryable=True)
        if stop == "max_tokens":
            raise ApplicationError(f"Model output hit max_tokens ({settings.max_tokens}) before the JSON was complete; "
                                   "raise LLM_MAX_TOKENS or lower LLM_EFFORT", type="ModelOutputTruncated",
                                   non_retryable=True)
        text = "".join(block.get("text", "") for block in response.get("content", []) if block.get("type") == "text")
    else:
        choice = (response.get("choices") or [{}])[0]
        message = choice.get("message") or {}
        usage = response.get("usage") or {}
        tokens_in, tokens_out = int(usage.get("prompt_tokens", 0)), int(usage.get("completion_tokens", 0))
        if message.get("refusal"):
            raise ApplicationError(f"Model refused: {message['refusal']}", type="ModelRefusalError", non_retryable=True)
        if choice.get("finish_reason") == "length":
            raise ApplicationError("Model output hit the token limit before the JSON was complete",
                                   type="ModelOutputTruncated", non_retryable=True)
        text = message.get("content") or ""
    return _extract_json(text), tokens_in, tokens_out


def _extract_json(content: str) -> dict[str, Any]:
    text = content.strip()
    try:
        value = json.loads(text)
        if isinstance(value, dict):
            return value
    except json.JSONDecodeError:
        pass
    fenced = re.search(r"```(?:json)?\s*(.*?)```", text, re.S)
    if fenced:
        text = fenced.group(1)
    start, end = text.find("{"), text.rfind("}")
    if start < 0 or end < 0:
        raise ApplicationError("Model output did not contain a JSON object", type="InvalidModelOutputError")
    try:
        return json.loads(text[start : end + 1])
    except json.JSONDecodeError as err:
        raise ApplicationError(f"Model output was not valid JSON: {err}", type="InvalidModelOutputError") from err


# ------------------------------------------------------------------------------------------- transport
def _entra_bearer(settings: LlmSettings) -> str:
    cached = _entra_token.get("token")
    if cached and _entra_token.get("expires_on", 0) - 120 > time.time():
        return cached
    try:
        from azure.identity import DefaultAzureCredential  # type: ignore
    except ImportError as err:  # pragma: no cover - optional dependency
        raise ApplicationError("Entra ID auth (AZURE_OPENAI_AUTH / ANTHROPIC_AUTH = entra) requires the 'azure-identity' package (pip install azure-identity)",
                               type="ConfigurationError", non_retryable=True) from err
    token = DefaultAzureCredential().get_token(settings.token_scope)
    _entra_token.update(token=token.token, expires_on=token.expires_on)
    return token.token


def _error_detail(body: str) -> str:
    try:
        data = json.loads(body)
        error = data.get("error") if isinstance(data, dict) else None
        if isinstance(error, dict):
            return f"{error.get('type') or error.get('code') or ''}: {error.get('message') or ''}".strip(": ")
    except json.JSONDecodeError:
        pass
    return body[:300]


def _post(settings: LlmSettings, url: str, headers: dict[str, str], body: dict[str, Any]) -> dict[str, Any]:
    request = urllib.request.Request(url, data=json.dumps(body).encode("utf-8"), headers=headers, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=settings.timeout_seconds) as response:
            return json.loads(response.read().decode("utf-8"))
    except urllib.error.HTTPError as err:
        detail = _error_detail(err.read().decode("utf-8", errors="replace"))
        if err.code == 429:
            retry_after = err.headers.get("retry-after")
            try:
                delay = timedelta(seconds=min(60.0, float(retry_after))) if retry_after else None
            except ValueError:
                delay = None
            raise ApplicationError(f"Model rate limited (HTTP 429): {detail}", type="RateLimitError",
                                   next_retry_delay=delay) from err
        if err.code >= 500:  # includes Anthropic 529 overloaded
            raise ApplicationError(f"Model service error (HTTP {err.code}): {detail}", type="ModelServiceError") from err
        raise ApplicationError(f"Model request rejected (HTTP {err.code}): {detail}", type="ModelRequestError",
                               non_retryable=err.code in (400, 401, 403, 404)) from err
    except (urllib.error.URLError, TimeoutError) as err:
        raise ApplicationError(f"Model call failed: {err}", type="ModelTimeoutError") from err


async def complete_json(
    settings: LlmSettings,
    system_prompt: str,
    user_content: str,
    schema_name: str,
    heartbeat: Optional[Callable[[], Any]] = None,
    max_tokens: Optional[int] = None,
) -> tuple[dict[str, Any], int, int]:
    """Call the configured model and return (json, input_tokens, output_tokens), heartbeating while waiting."""
    if not settings.api_key and settings.auth != "entra":
        key_var = {"anthropic": "ANTHROPIC_API_KEY", "openai": "OPENAI_API_KEY"}.get(settings.provider, "AZURE_OPENAI_API_KEY")
        raise ApplicationError(f"LLM_PROVIDER={settings.provider} but {key_var} is not set (see .env.example)",
                               type="ConfigurationError", non_retryable=True)
    url, headers, body = build_request(settings, system_prompt, user_content, schema_name, max_tokens)
    task = asyncio.ensure_future(asyncio.to_thread(_post, settings, url, headers, body))
    while not task.done():
        done, _ = await asyncio.wait({task}, timeout=2.0)
        if not done:
            activity.heartbeat(heartbeat() if heartbeat else {"phase": "Waiting for model response"})
    return parse_response(settings, task.result())
