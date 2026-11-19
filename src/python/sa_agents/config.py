"""Environment-driven configuration for the Python agent worker."""

from __future__ import annotations

import os
import socket
from dataclasses import dataclass
from pathlib import Path

TASK_QUEUE = "sa-python-agents"


def repo_root() -> Path:
    """Locate the repository root (folder containing scripts/democtl.py)."""
    env = os.environ.get("DEMO_ROOT")
    if env and (Path(env) / "scripts" / "democtl.py").exists():
        return Path(env)
    here = Path(__file__).resolve()
    for parent in [here, *here.parents]:
        if (parent / "scripts" / "democtl.py").exists():
            return parent
    return Path.cwd()


def load_dotenv(path: Path | None = None) -> None:
    """Minimal .env loader (no dependency). Existing environment variables win."""
    path = path or repo_root() / ".env"
    if not path.exists():
        return
    for raw in path.read_text(encoding="utf-8").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, _, value = line.partition("=")
        key = key.strip()
        value = value.strip().strip('"').strip("'")
        if key and key not in os.environ:
            os.environ[key] = value


def _env(name: str, default: str = "") -> str:
    value = os.environ.get(name, "")
    return value if value.strip() else default


@dataclass
class TemporalSettings:
    address: str
    namespace: str
    api_key: str
    tls_cert: str
    tls_key: str

    @staticmethod
    def from_env() -> "TemporalSettings":
        return TemporalSettings(
            address=_env("TEMPORAL_ADDRESS", "localhost:7233"),
            namespace=_env("TEMPORAL_NAMESPACE", "default"),
            api_key=_env("TEMPORAL_API_KEY"),
            tls_cert=_env("TEMPORAL_TLS_CERT"),
            tls_key=_env("TEMPORAL_TLS_KEY"),
        )


# Illustrative list prices in micro-USD per 1K tokens (input, output), used for the "model cost" figures.
# Override with LLM_PRICE_INPUT_PER_1K_MICRO_USD / LLM_PRICE_OUTPUT_PER_1K_MICRO_USD.
_DEFAULT_PRICES = {
    "claude-fable": (10000, 50000),
    "claude-opus": (4000, 20000),
    "claude-sonnet": (2000, 10000),
    "claude-haiku": (100, 500),
    "gpt-4.1-mini": (400, 1600),
    "gpt-4.1": (2000, 8000),
}


def _default_prices(model: str) -> tuple[int, int]:
    for prefix, prices in _DEFAULT_PRICES.items():
        if model.startswith(prefix):
            return prices
    return (2000, 8000)


@dataclass
class LlmSettings:
    provider: str  # anthropic | openai | azure_openai | mock
    base_url: str
    api_key: str
    model: str
    auth: str  # key | entra (azure_openai, or anthropic on Microsoft Foundry)
    token_scope: str
    anthropic_version: str
    effort: str  # anthropic output_config.effort: low | medium | high | xhigh | max | "" (model default)
    temperature: str  # openai-compatible only; never sent to Anthropic
    max_tokens: int
    timeout_seconds: int
    input_price_per_1k_micro: int
    output_price_per_1k_micro: int

    @property
    def is_mock(self) -> bool:
        return self.provider == "mock"

    @property
    def label(self) -> str:
        return "mock agents (offline)" if self.is_mock else f"{self.provider} ({self.model})"

    @staticmethod
    def from_env() -> "LlmSettings":
        provider = _env("LLM_PROVIDER", "anthropic").lower()
        provider = {"claude": "anthropic", "azure": "azure_openai", "aoai": "azure_openai"}.get(provider, provider)
        base_url, api_key, model = "", "", "mock-architect-v1"
        if provider == "anthropic":
            base_url = _env("ANTHROPIC_BASE_URL", "https://api.anthropic.com").rstrip("/")
            api_key = _env("ANTHROPIC_API_KEY")
            model = _env("ANTHROPIC_MODEL", "claude-sonnet-5-5")
        elif provider == "openai":
            base_url = _env("OPENAI_BASE_URL", "https://api.openai.com/v1").rstrip("/")
            api_key = _env("OPENAI_API_KEY")
            model = _env("OPENAI_MODEL", "gpt-4.1")
        elif provider == "azure_openai":
            endpoint = _env("AZURE_OPENAI_ENDPOINT").rstrip("/")
            base_url = endpoint if endpoint.endswith("/openai/v1") else f"{endpoint}/openai/v1"
            api_key = _env("AZURE_OPENAI_API_KEY")
            model = _env("AZURE_OPENAI_DEPLOYMENT", "gpt-4.1")
        elif provider != "mock":
            raise ValueError(f"Unknown LLM_PROVIDER '{provider}' (use anthropic, openai, azure_openai or mock)")
        if provider == "azure_openai":
            auth = "entra" if _env("AZURE_OPENAI_AUTH", "key").lower() == "entra" else "key"
            token_scope = _env("AZURE_OPENAI_TOKEN_SCOPE", "https://cognitiveservices.azure.com/.default")
        else:
            # Claude in Microsoft Foundry also accepts Entra ID tokens (ANTHROPIC_BASE_URL=https://<resource>.services.ai.azure.com/anthropic)
            auth = "entra" if provider == "anthropic" and _env("ANTHROPIC_AUTH", "key").lower() == "entra" else "key"
            token_scope = _env("ANTHROPIC_TOKEN_SCOPE", "https://ai.azure.com/.default")
        price_in, price_out = _default_prices(model)
        return LlmSettings(
            provider=provider,
            base_url=base_url,
            api_key=api_key,
            model=model,
            auth=auth,
            token_scope=token_scope,
            anthropic_version=_env("ANTHROPIC_VERSION", "2026-10-21"),
            effort=_env("LLM_EFFORT", "low").lower(),
            temperature=_env("LLM_TEMPERATURE"),
            max_tokens=int(_env("LLM_MAX_TOKENS", "16000")),
            timeout_seconds=int(_env("LLM_TIMEOUT_SECONDS", "180")),
            input_price_per_1k_micro=int(_env("LLM_PRICE_INPUT_PER_1K_MICRO_USD", str(price_in))),
            output_price_per_1k_micro=int(_env("LLM_PRICE_OUTPUT_PER_1K_MICRO_USD", str(price_out))),
        )


def worker_identity() -> str:
    return f"python-agents@{socket.gethostname()}:{os.getpid()}"
