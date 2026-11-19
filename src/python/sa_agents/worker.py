"""Python agent worker.

Run with:  python -m sa_agents.worker      (from src/python, inside the virtualenv)

Polls the ``sa-python-agents`` Task Queue and executes the Requirements and WAF Review agents. Kill it at
any time (Ctrl+C, kill -9, the demo UI): in-flight attempts are detected via heartbeat timeout and retried
on the next available worker, resuming from their last checkpoint.
"""

from __future__ import annotations

import asyncio
import logging
import os
from datetime import timedelta

from temporalio.client import Client, TLSConfig
from temporalio.worker import Worker

from .activities import PythonAgents, log
from .config import TASK_QUEUE, LlmSettings, TemporalSettings, load_dotenv, worker_identity


async def connect(settings: TemporalSettings, identity: str) -> Client:
    kwargs: dict = {"namespace": settings.namespace, "identity": identity}
    if settings.api_key:
        kwargs.update(api_key=settings.api_key, tls=True)
    elif settings.tls_cert and settings.tls_key:
        with open(settings.tls_cert, "rb") as cert, open(settings.tls_key, "rb") as key:
            kwargs["tls"] = TLSConfig(client_cert=cert.read(), client_private_key=key.read())
    delay = 1.0
    while True:
        try:
            return await Client.connect(settings.address, **kwargs)
        except Exception as err:  # noqa: BLE001 - keep retrying until the Temporal Service is reachable
            log("warn", f"Temporal Service not reachable at {settings.address} ({err}); retrying in {delay:.0f}s")
            await asyncio.sleep(delay)
            delay = min(delay * 2, 10)


async def main() -> None:
    load_dotenv()
    logging.basicConfig(level=logging.WARNING, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    temporal = TemporalSettings.from_env()
    llm_settings = LlmSettings.from_env()
    identity = worker_identity()

    client = await connect(temporal, identity)
    agents = PythonAgents(llm_settings, identity)
    worker = Worker(
        client,
        task_queue=TASK_QUEUE,
        activities=[agents.requirements_agent, agents.waf_review_agent],
        identity=identity,
        max_concurrent_activities=int(os.environ.get("PYTHON_AGENTS_MAX_CONCURRENCY", "20")),
        # Send heartbeats (and therefore checkpoints) to the server at least every second.
        max_heartbeat_throttle_interval=timedelta(seconds=1),
        default_heartbeat_throttle_interval=timedelta(seconds=1),
    )
    log("ok", "═" * 78)
    log("ok", f" Python agent worker online  ·  {identity}")
    log("ok", f" Task queue: {TASK_QUEUE}  ·  Temporal: {temporal.address} / {temporal.namespace}")
    log("ok", f" Agents: requirements_agent, waf_review_agent  ·  LLM: {llm_settings.label}")
    log("ok", "═" * 78)
    if not llm_settings.is_mock and not llm_settings.api_key and llm_settings.auth != "entra":
        key = {"anthropic": "ANTHROPIC_API_KEY", "openai": "OPENAI_API_KEY"}.get(llm_settings.provider, "AZURE_OPENAI_API_KEY")
        log("warn", f"{key} is not set: agent calls will fail (non-retryable) until it is. See .env.example.")
    await worker.run()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        log("warn", "Python agent worker stopped (Ctrl+C)")
