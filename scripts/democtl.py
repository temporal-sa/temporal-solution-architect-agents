#!/usr/bin/env python3
"""democtl - one cross-platform CLI to set up, run and drive the Solution Architect Agents demo.

Usage (from the repository root):
    ./demo <command>            macOS / Linux / WSL / Git Bash
    .\\demo.ps1 <command>        Windows PowerShell
    demo <command>              Windows cmd (demo.cmd)
    python scripts/democtl.py <command>

Commands:
    doctor                      Check prerequisites (.NET SDK, Python, Temporal CLI, ports)
    setup                       Create the Python virtualenv and build the .NET solution
    build                       Rebuild the .NET solution only
    up [--no-workers] [--no-browser] [--port 5080]
                                Start the Temporal dev server (if local), the web control plane and workers
    down                        Stop the control plane, its workers and the dev server started by `up`
    status                      Show the Temporal Service, control plane and worker status
    scenarios                   List the scripted scenarios
    scenario <id> [--watch] [--speed 50|100|160]
                                Start a scenario run (the UI shows it live; --watch also streams it here)
    kill|start|restart <worker|all>
                                Control a worker: orchestrator, dotnet-agents, python-agents
    run-worker <worker>         Run a worker in this terminal (Ctrl+C to "crash" it, or run extra copies to scale out)
    server-restart [--down 10]  Kill the local Temporal dev server and bring it back (state is kept on disk)
    logs <worker|web|temporal> [-f]
                                Show a process log
    test                        Run the Python unit tests
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import signal
import socket
import subprocess
import sys
import time
import urllib.error
import urllib.request
import webbrowser
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
RUN = ROOT / ".run"
LOGS = RUN / "logs"
PIDS = RUN / "pids"
DOTNET_DIR = ROOT / "src" / "dotnet"
PY_DIR = ROOT / "src" / "python"
VENV = PY_DIR / ".venv"
SOLUTION = DOTNET_DIR / "SolutionArchitectDemo.sln"
IS_WINDOWS = os.name == "nt"
WORKERS = ["orchestrator", "dotnet-agents", "python-agents"]
WORKER_PROJECTS = {"orchestrator": "SolutionArchitect.OrchestratorWorker", "dotnet-agents": "SolutionArchitect.DotnetAgents"}

USE_COLOR = sys.stdout.isatty() and os.environ.get("NO_COLOR") is None
if IS_WINDOWS and USE_COLOR:
    os.system("")  # enables ANSI escape processing in Windows terminals


def c(code: str, text: str) -> str:
    return f"\033[{code}m{text}\033[0m" if USE_COLOR else text


def info(msg: str) -> None:
    print(c("36", "›"), msg)


def ok(msg: str) -> None:
    print(c("32", "✔"), msg)


def warn(msg: str) -> None:
    print(c("33", "!"), msg)


def fail(msg: str, code: int = 1) -> None:
    print(c("31", "✖"), msg)
    sys.exit(code)


# ------------------------------------------------------------------------------------------------ environment
def load_env() -> None:
    path = ROOT / ".env"
    if path.exists():
        for raw in path.read_text(encoding="utf-8").splitlines():
            line = raw.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            key, _, value = line.partition("=")
            key, value = key.strip(), value.strip().strip('"').strip("'")
            if key and not os.environ.get(key):
                os.environ[key] = value
    os.environ.setdefault("DEMO_ROOT", str(ROOT))


def llm_status() -> tuple[str, str, bool, str]:
    """(provider, model, ready, hint) - mirrors LlmEnvironment in the .NET control plane."""
    provider = (os.environ.get("LLM_PROVIDER") or "anthropic").strip().lower()
    provider = {"claude": "anthropic", "azure": "azure_openai", "aoai": "azure_openai"}.get(provider, provider)
    env = lambda name, default="": (os.environ.get(name) or default).strip()  # noqa: E731
    if provider == "mock":
        return provider, "offline mock agents", True, ""
    if provider == "anthropic":
        ready = bool(env("ANTHROPIC_API_KEY")) or env("ANTHROPIC_AUTH", "key").lower() == "entra"
        return provider, env("ANTHROPIC_MODEL", "claude-sonnet-5-5"), ready, \
            "set ANTHROPIC_API_KEY in .env (create a key in the Claude Console)"
    if provider == "openai":
        return provider, env("OPENAI_MODEL", "gpt-4.1"), bool(env("OPENAI_API_KEY")), "set OPENAI_API_KEY in .env"
    if provider == "azure_openai":
        ready = bool(env("AZURE_OPENAI_ENDPOINT")) and (bool(env("AZURE_OPENAI_API_KEY")) or env("AZURE_OPENAI_AUTH", "key").lower() == "entra")
        return provider, env("AZURE_OPENAI_DEPLOYMENT", "gpt-4.1"), ready, \
            "set AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_DEPLOYMENT and AZURE_OPENAI_API_KEY (or AZURE_OPENAI_AUTH=entra) in .env"
    return provider, "", False, "LLM_PROVIDER must be anthropic, openai, azure_openai or mock"


def temporal_address() -> str:
    return os.environ.get("TEMPORAL_ADDRESS") or "localhost:7233"


def is_local_temporal() -> bool:
    host = temporal_address().split(":")[0]
    return host in ("localhost", "127.0.0.1", "::1")


def port_open(host: str, port: int, timeout: float = 0.5) -> bool:
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False


def web_url(port: int | None = None) -> str:
    return f"http://localhost:{port or int(os.environ.get('DEMO_WEB_PORT', '5080'))}"


def http(method: str, path: str, body: dict | None = None, timeout: float = 10, port: int | None = None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(f"{web_url(port)}/api{path}", data=data, method=method,
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as res:
        text = res.read().decode() or "null"
        return json.loads(text)


def web_up(port: int | None = None) -> bool:
    try:
        http("GET", "/health", timeout=2, port=port)
        return True
    except Exception:  # noqa: BLE001
        return False


def require_web() -> None:
    if not web_up():
        fail(f"The demo control plane is not running at {web_url()}. Start it with:  ./demo up")


def venv_python() -> Path:
    return VENV / ("Scripts/python.exe" if IS_WINDOWS else "bin/python")


def system_python() -> str:
    return sys.executable or ("python" if IS_WINDOWS else "python3")


def dotnet_sdk_majors() -> list[int]:
    if not shutil.which("dotnet"):
        return []
    try:
        out = subprocess.run(["dotnet", "--list-sdks"], capture_output=True, text=True, timeout=30).stdout
    except (OSError, subprocess.SubprocessError):
        return []
    return sorted({int(m.group(1)) for m in re.finditer(r"^(\d+)\.\d+\.\d+", out, re.M)})


def target_framework() -> str:
    override = os.environ.get("DEMO_TARGET_FRAMEWORK")
    if override:
        return override
    majors = [m for m in dotnet_sdk_majors() if m >= 8]
    if not majors:
        fail(".NET SDK 8 or newer is required (https://dotnet.microsoft.com/download). Found: "
             + (", ".join(map(str, dotnet_sdk_majors())) or "none"))
    return f"net{min(max(majors), 10)}.0"


def find_dll(project: str) -> Path | None:
    bin_dir = DOTNET_DIR / project / "bin"
    if not bin_dir.exists():
        return None
    candidates = [p for p in bin_dir.rglob(f"{project}.dll") if "ref" not in p.parent.parts]
    return max(candidates, key=lambda p: p.stat().st_mtime) if candidates else None


# ------------------------------------------------------------------------------------------------ processes
def spawn(name: str, cmd: list[str], cwd: Path, extra_env: dict | None = None) -> int:
    LOGS.mkdir(parents=True, exist_ok=True)
    PIDS.mkdir(parents=True, exist_ok=True)
    log = open(LOGS / f"{name}.log", "ab")
    env = {**os.environ, **(extra_env or {})}
    kwargs: dict = {"cwd": str(cwd), "stdout": log, "stderr": subprocess.STDOUT, "stdin": subprocess.DEVNULL, "env": env}
    if IS_WINDOWS:
        kwargs["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP | 0x00000008  # DETACHED_PROCESS
    else:
        kwargs["start_new_session"] = True
    proc = subprocess.Popen(cmd, **kwargs)
    (PIDS / f"{name}.pid").write_text(str(proc.pid))
    return proc.pid


def read_pid(name: str) -> int | None:
    path = PIDS / f"{name}.pid"
    try:
        return int(path.read_text().strip())
    except (OSError, ValueError):
        return None


def pid_alive(pid: int) -> bool:
    if IS_WINDOWS:
        out = subprocess.run(["tasklist", "/FI", f"PID eq {pid}"], capture_output=True, text=True).stdout
        return str(pid) in out
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def kill_pid(pid: int, hard: bool = True) -> None:
    if IS_WINDOWS:
        subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], capture_output=True)
        return
    try:
        os.killpg(os.getpgid(pid), signal.SIGKILL if hard else signal.SIGTERM)
    except OSError:
        try:
            os.kill(pid, signal.SIGKILL if hard else signal.SIGTERM)
        except OSError:
            pass


def stop_managed(name: str, hard: bool = False) -> bool:
    pid = read_pid(name)
    if pid and pid_alive(pid):
        kill_pid(pid, hard=hard)
        for _ in range(30):
            if not pid_alive(pid):
                break
            time.sleep(0.2)
        if pid_alive(pid):
            kill_pid(pid, hard=True)
        (PIDS / f"{name}.pid").unlink(missing_ok=True)
        return True
    (PIDS / f"{name}.pid").unlink(missing_ok=True)
    return False


def start_temporal_server() -> None:
    if not is_local_temporal():
        info(f"Using remote Temporal Service at {temporal_address()} (not starting a local dev server)")
        return
    if port_open("127.0.0.1", 7233):
        ok("Temporal Service already listening on localhost:7233")
        return
    temporal = shutil.which("temporal")
    if not temporal:
        fail("Temporal CLI not found. Install it from https://docs.temporal.io/cli#install, e.g.\n"
             "    macOS:   brew install temporal\n"
             "    Linux:   brew install temporal, or download\n"
             "             https://temporal.download/cli/archive/latest?platform=linux&arch=amd64\n"
             "    Windows: download https://temporal.download/cli/archive/latest?platform=windows&arch=amd64,\n"
             "             extract temporal.exe and add its folder to PATH\n"
             "Or point TEMPORAL_ADDRESS at an existing Temporal Service.")
    RUN.mkdir(exist_ok=True)
    db = RUN / "temporal.db"
    pid = spawn("temporal", [temporal, "server", "start-dev", "--db-filename", str(db), "--ui-port", "8233",
                             "--log-level", "warn"], ROOT)
    info(f"Starting Temporal dev server (pid {pid}, state persisted in {db.relative_to(ROOT)})…")
    for _ in range(60):
        if port_open("127.0.0.1", 7233):
            ok("Temporal dev server ready: gRPC localhost:7233, UI http://localhost:8233")
            return
        time.sleep(0.5)
    fail(f"Temporal dev server did not start - see {LOGS / 'temporal.log'}")


# ------------------------------------------------------------------------------------------------ commands
def cmd_doctor(_: argparse.Namespace) -> None:
    problems = 0
    majors = dotnet_sdk_majors()
    if any(m >= 8 for m in majors):
        ok(f".NET SDK(s): {', '.join(map(str, majors))} → building for {target_framework()}")
    else:
        problems += 1
        warn(".NET SDK 8+ not found - install from https://dotnet.microsoft.com/download")
    if sys.version_info >= (3, 10):
        ok(f"Python {sys.version.split()[0]}")
    else:
        problems += 1
        warn(f"Python 3.10+ required (found {sys.version.split()[0]})")
    if shutil.which("temporal"):
        version = subprocess.run(["temporal", "--version"], capture_output=True, text=True).stdout.strip()
        ok(f"Temporal CLI: {version}")
    elif is_local_temporal():
        problems += 1
        warn("Temporal CLI not found (needed for the local dev server) - https://docs.temporal.io/cli#install")
    ok(f"Temporal address: {temporal_address()} (namespace {os.environ.get('TEMPORAL_NAMESPACE', 'default')})"
       + (" - reachable" if port_open(*_host_port(temporal_address())) else " - not reachable yet"))
    provider, model, ready, hint = llm_status()
    if ready:
        ok(f"LLM: {provider} / {model}" + (" (deterministic, no credentials needed)" if provider == "mock" else ""))
    else:
        problems += 1
        warn(f"LLM: {provider} / {model} is not configured - {hint}. Or set LLM_PROVIDER=mock to run offline.")
    ok("Azure APIs: mocked (MockAzureCloud) - no subscription needed")
    ok("Python virtualenv: " + ("present" if venv_python().exists() else "not created yet (run ./demo setup)"))
    built = all(find_dll(p) for p in ["SolutionArchitect.Web", *WORKER_PROJECTS.values()])
    ok(".NET build: " + ("present" if built else "not built yet (run ./demo setup)"))
    for port, label in ((5080, "demo UI"), (8233, "Temporal UI")):
        print(f"  port {port} ({label}): {'in use' if port_open('127.0.0.1', port) else 'free'}")
    if problems:
        fail(f"{problems} problem(s) found", code=2)
    ok("Ready")


def _host_port(address: str) -> tuple[str, int]:
    host, _, port = address.rpartition(":")
    return (host or "localhost", int(port or 7233))


def cmd_setup(args: argparse.Namespace) -> None:
    if sys.version_info < (3, 10):
        fail("Python 3.10+ is required")
    if not venv_python().exists():
        info("Creating Python virtualenv in src/python/.venv")
        subprocess.run([system_python(), "-m", "venv", str(VENV)], check=True)
    info("Installing Python dependencies")
    subprocess.run([str(venv_python()), "-m", "pip", "install", "--disable-pip-version-check", "-q", "-r",
                    str(PY_DIR / "requirements.txt")], check=True)
    ok("Python worker ready")
    cmd_build(args)


def cmd_build(_: argparse.Namespace) -> None:
    if not shutil.which("dotnet"):
        fail(".NET SDK not found - install from https://dotnet.microsoft.com/download")
    tfm = target_framework()
    info(f"Building the .NET solution for {tfm}")
    result = subprocess.run(["dotnet", "build", str(SOLUTION), "-c", "Debug", f"-p:DemoTargetFramework={tfm}",
                             "-nologo", "-v", "minimal"], cwd=str(ROOT))
    if result.returncode != 0:
        fail("dotnet build failed")
    ok(".NET solution built")


def cmd_up(args: argparse.Namespace) -> None:
    load_env()
    port = args.port
    os.environ["DEMO_WEB_PORT"] = str(port)
    if web_up(port):
        ok(f"Control plane already running at {web_url(port)}")
        if not args.no_browser:
            webbrowser.open(web_url(port))
        return
    provider, model, ready, hint = llm_status()
    if ready:
        info(f"LLM: {provider} / {model}  ·  Azure APIs: mocked")
    else:
        warn(f"LLM: {provider} / {model} is not configured - {hint}.")
        warn("Agent calls will fail until it is (restart with ./demo down && ./demo up), or set LLM_PROVIDER=mock to run offline.")
    needs_setup = not venv_python().exists() or not all(find_dll(p) for p in ["SolutionArchitect.Web", *WORKER_PROJECTS.values()])
    if needs_setup or args.rebuild:
        cmd_setup(args)
    start_temporal_server()

    dll = find_dll("SolutionArchitect.Web")
    if not dll:
        fail("Web control plane is not built - run ./demo setup")
    extra = {"DEMO_ROOT": str(ROOT)}
    if args.no_workers:
        extra["DEMO_AUTOSTART_WORKERS"] = "false"
    pid = spawn("web", ["dotnet", str(dll), "--urls", f"http://localhost:{port}"], ROOT, extra)
    info(f"Starting the demo control plane (pid {pid})" + ("" if args.no_workers else " and the three workers") + "…")
    for _ in range(120):
        if web_up(port):
            break
        if not pid_alive(pid):
            fail(f"The control plane exited - see {LOGS / 'web.log'}")
        time.sleep(0.5)
    else:
        fail(f"The control plane did not become ready - see {LOGS / 'web.log'}")
    ok(f"Demo UI:      {web_url(port)}")
    ok(f"Temporal UI:  {os.environ.get('TEMPORAL_UI_URL', 'http://localhost:8233')}")
    print(c("90", "  Logs in .run/logs/  ·  ./demo status  ·  ./demo down"))
    if not args.no_browser:
        webbrowser.open(web_url(port))


def cmd_down(_: argparse.Namespace) -> None:
    load_env()
    if web_up():
        try:
            http("POST", "/admin/shutdown")
            info("Asked the control plane to stop its workers and exit")
            time.sleep(2)
        except Exception:  # noqa: BLE001
            pass
    if stop_managed("web"):
        ok("Control plane stopped")
    for name in WORKERS:  # workers started with run-worker in the background (none by default)
        stop_managed(name)
    if stop_managed("temporal"):
        ok("Temporal dev server stopped (state kept in .run/temporal.db)")
    ok("Down")


def cmd_status(_: argparse.Namespace) -> None:
    load_env()
    reachable = port_open(*_host_port(temporal_address()))
    (ok if reachable else warn)(f"Temporal Service {temporal_address()}: {'reachable' if reachable else 'NOT reachable'}")
    if not web_up():
        warn(f"Control plane {web_url()}: not running")
        return
    ok(f"Control plane {web_url()}: running")
    for w in http("GET", "/workers"):
        state = w["status"]
        pollers = [p for p in w.get("pollers", []) if 0 <= p.get("seconds_ago", -1) < 75]
        line = f"{w['display_name']:<18} {state:<9} pid {w.get('pid') or '-':<7} restarts {w['restarts']:<3} " \
               f"pollers seen by Temporal: {len(pollers)}"
        (ok if state == "running" else warn)(line)


def cmd_scenarios(_: argparse.Namespace) -> None:
    scenarios = json.loads((ROOT / "samples" / "scenarios.json").read_text(encoding="utf-8"))
    for i, s in enumerate(scenarios, start=1):
        heading = f"{i}. {s['id']}"
        print(f"{c('1', heading)}  {s['name']}")
        print(f"   {c('90', s['tagline'])}")
    samples = json.loads((ROOT / "samples" / "inputs" / "index.json").read_text(encoding="utf-8"))
    print()
    print(c("1", "Business inputs") + c("90", "  (any scenario can use any of them: ./demo scenario <scenario> --sample <id or number>)"))
    for i, x in enumerate(samples, start=1):
        print(f"{i}. {x['id']}  {c('90', x['title'])}")


def cmd_scenario(args: argparse.Namespace) -> None:
    load_env()
    require_web()
    scenarios = {s["id"]: s for s in json.loads((ROOT / "samples" / "scenarios.json").read_text(encoding="utf-8"))}
    if args.id.isdigit():
        keys = list(scenarios)
        args.id = keys[int(args.id) - 1] if 0 < int(args.id) <= len(keys) else args.id
    scenario = scenarios.get(args.id)
    if not scenario:
        fail(f"Unknown scenario '{args.id}'. Try: ./demo scenarios")
    body: dict = {"scenario_id": args.id}
    if args.sample:
        samples = json.loads((ROOT / "samples" / "inputs" / "index.json").read_text(encoding="utf-8"))
        ids = [x["id"] for x in samples]
        if args.sample.isdigit() and 0 < int(args.sample) <= len(ids):
            args.sample = ids[int(args.sample) - 1]
        if args.sample not in ids:
            fail(f"Unknown sample '{args.sample}'. Choose one of: {', '.join(ids)}")
        body["sample_id"] = args.sample
    if args.speed:
        options = {"failures": [], **scenario.get("options", {})}
        options["latency_scale_pct"] = args.speed
        body.update(options=options, chaos=scenario.get("chaos", []))
    res = http("POST", "/runs", body)
    wid = res["workflow_id"]
    ok(f"Started {scenario['name']}" + (f" with sample '{args.sample}'" if args.sample else ""))
    print(f"  workflow id: {wid}")
    print(f"  demo UI:     {web_url()}/#run={wid}")
    print(f"  Temporal UI: {res.get('temporal_url')}")
    print(c("1", "  What to watch:"))
    for item in scenario.get("what_to_watch", []):
        print(f"   - {item}")
    for step in scenario.get("manual_steps", []):
        print(c("33", f"   ▸ {step}"))
    if args.watch:
        watch(wid)


def watch(wid: str) -> None:
    seen = 0
    last_status = ""
    print(c("90", "  Streaming the run timeline (Ctrl+C stops watching; the run continues)…"))
    try:
        while True:
            view = http("GET", f"/runs/{urllib.request.quote(wid, safe='')}")
            events = view.get("events", [])
            for e in events[seen:]:
                color = {"success": "32", "warning": "33", "error": "31", "chaos": "35"}.get(e.get("kind"), "0")
                stamp = e.get("at", "")[11:19]
                print(f"  {c('90', stamp)} {c(color, e.get('message', ''))}")
            seen = len(events)
            status = view.get("status", "")
            if status != last_status:
                last_status = status
            if view.get("temporal_status") not in (None, "", "Running", "Unknown") and view.get("state_source") == "live":
                ok(f"Run finished: {status} in {round(view.get('elapsed_seconds', 0))}s")
                return
            time.sleep(2)
    except KeyboardInterrupt:
        print()


def cmd_worker_action(args: argparse.Namespace) -> None:
    load_env()
    require_web()
    target = args.worker
    if target not in WORKERS + ["all"]:
        fail(f"Unknown worker '{target}'. Choose from: {', '.join(WORKERS + ['all'])}")
    res = http("POST", f"/workers/{target}/{args.command}")
    (ok if res.get("ok") else warn)(res.get("message", ""))


def cmd_run_worker(args: argparse.Namespace) -> None:
    load_env()
    name = args.worker
    if name == "python-agents":
        python = venv_python() if venv_python().exists() else Path(system_python())
        cmd, cwd = [str(python), "-u", "-m", "sa_agents.worker"], PY_DIR
    elif name in WORKER_PROJECTS:
        dll = find_dll(WORKER_PROJECTS[name])
        if not dll:
            fail("Not built yet - run ./demo setup")
        cmd, cwd = ["dotnet", str(dll)], ROOT
    else:
        fail(f"Unknown worker '{name}'. Choose from: {', '.join(WORKERS)}")
    info(f"Running {name} in this terminal - press Ctrl+C to stop it (or close the terminal to 'crash' it)")
    try:
        sys.exit(subprocess.call(cmd, cwd=str(cwd), env=os.environ.copy()))
    except KeyboardInterrupt:
        sys.exit(130)


def cmd_server_restart(args: argparse.Namespace) -> None:
    load_env()
    if not is_local_temporal():
        fail("server-restart only applies to the local Temporal dev server")
    pid = read_pid("temporal")
    if not pid or not pid_alive(pid):
        fail("No dev server started by ./demo up is running (it may have been started elsewhere).")
    warn(f"Killing the Temporal dev server (pid {pid}) - every worker and the UI lose their connection")
    kill_pid(pid, hard=True)
    (PIDS / "temporal.pid").unlink(missing_ok=True)
    for remaining in range(args.down, 0, -1):
        print(f"\r  Temporal Service down… restarting in {remaining:>2}s", end="", flush=True)
        time.sleep(1)
    print()
    start_temporal_server()
    ok("Workers reconnect automatically and in-flight runs continue from their persisted history")


def cmd_logs(args: argparse.Namespace) -> None:
    path = LOGS / f"{args.name}.log"
    if not path.exists():
        fail(f"No log at {path}")
    if not args.follow:
        lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
        print("\n".join(lines[-args.lines:]))
        return
    with path.open(encoding="utf-8", errors="replace") as f:
        f.seek(0, os.SEEK_END)
        try:
            while True:
                line = f.readline()
                if line:
                    print(line, end="")
                else:
                    time.sleep(0.3)
        except KeyboardInterrupt:
            print()


def cmd_test(_: argparse.Namespace) -> None:
    python = venv_python() if venv_python().exists() else Path(system_python())
    if subprocess.call([str(python), "-c", "import pytest"], stderr=subprocess.DEVNULL) != 0:
        info("Installing pytest into the virtualenv")
        subprocess.run([str(python), "-m", "pip", "install", "-q", "pytest"], check=True)
    sys.exit(subprocess.call([str(python), "-m", "pytest", "-q"], cwd=str(PY_DIR)))


def main() -> None:
    parser = argparse.ArgumentParser(prog="demo", description="Solution Architect Agents on Temporal - demo control",
                                     formatter_class=argparse.RawDescriptionHelpFormatter, epilog=__doc__.split("Commands:")[1])
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("doctor").set_defaults(func=cmd_doctor)
    sub.add_parser("setup").set_defaults(func=cmd_setup)
    sub.add_parser("build").set_defaults(func=cmd_build)
    up = sub.add_parser("up")
    up.add_argument("--no-workers", action="store_true", help="don't start the workers (run them yourself with run-worker)")
    up.add_argument("--no-browser", action="store_true")
    up.add_argument("--rebuild", action="store_true", help="run setup (venv + dotnet build) first")
    up.add_argument("--port", type=int, default=int(os.environ.get("DEMO_WEB_PORT", "5080")))
    up.set_defaults(func=cmd_up)
    sub.add_parser("down").set_defaults(func=cmd_down)
    sub.add_parser("status").set_defaults(func=cmd_status)
    sub.add_parser("scenarios").set_defaults(func=cmd_scenarios)
    sc = sub.add_parser("scenario")
    sc.add_argument("id", help="scenario id or number (see: demo scenarios)")
    sc.add_argument("--watch", action="store_true", help="stream the run timeline in this terminal")
    sc.add_argument("--sample", help="business input to use instead of the scenario's default (sample id or number, see samples/inputs/index.json)")
    sc.add_argument("--speed", type=int, choices=[50, 100, 160], help="simulated latency of mock agents and mocked Azure APIs: 50 fast, 160 slow")
    sc.set_defaults(func=cmd_scenario)
    for action in ("kill", "start", "restart"):
        p = sub.add_parser(action)
        p.add_argument("worker", help="orchestrator | dotnet-agents | python-agents | all")
        p.set_defaults(func=cmd_worker_action)
    rw = sub.add_parser("run-worker")
    rw.add_argument("worker", help="orchestrator | dotnet-agents | python-agents")
    rw.set_defaults(func=cmd_run_worker)
    sr = sub.add_parser("server-restart")
    sr.add_argument("--down", type=int, default=10, help="seconds to keep the Temporal Service down")
    sr.set_defaults(func=cmd_server_restart)
    lg = sub.add_parser("logs")
    lg.add_argument("name", help="orchestrator | dotnet-agents | python-agents | web | temporal")
    lg.add_argument("-f", "--follow", action="store_true")
    lg.add_argument("-n", "--lines", type=int, default=80)
    lg.set_defaults(func=cmd_logs)
    sub.add_parser("test").set_defaults(func=cmd_test)

    args = parser.parse_args()
    load_env()
    try:
        args.func(args)
    except urllib.error.URLError as err:
        fail(f"Could not reach the control plane at {web_url()}: {err}")
    except subprocess.CalledProcessError as err:
        fail(f"Command failed: {' '.join(map(str, err.cmd))}")


if __name__ == "__main__":
    main()
