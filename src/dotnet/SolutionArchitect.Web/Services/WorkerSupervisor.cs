using System.Diagnostics;
using System.Text.RegularExpressions;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.Web.Services;

public sealed record WorkerDefinition(
    string Name, string DisplayName, string Language, string TaskQueue, string Hosts, string Project);

/// <summary>
/// Starts, kills and restarts the three worker processes so failures can be demonstrated from the UI.
/// This plays the role Kubernetes / Azure Container Apps would play in production (restart policy,
/// process supervision) - Temporal itself needs none of it to recover work.
/// </summary>
public sealed partial class WorkerSupervisor : IHostedService, IDisposable
{
    public static readonly IReadOnlyList<WorkerDefinition> Definitions = new[]
    {
        new WorkerDefinition(WorkerNames.Orchestrator, ".NET orchestrator", "dotnet", TaskQueues.Orchestrator,
            "SolutionArchitectureWorkflow, DesignRefinementWorkflow", "SolutionArchitect.OrchestratorWorker"),
        new WorkerDefinition(WorkerNames.DotnetAgents, ".NET agents", "dotnet", TaskQueues.DotnetAgents,
            "Architect, Approval and Documentation agents; Azure tools", "SolutionArchitect.DotnetAgents"),
        new WorkerDefinition(WorkerNames.PythonAgents, "Python agents", "python", TaskQueues.PythonAgents,
            "Requirements and WAF Review agents", "sa_agents.worker"),
    };

    private readonly object gate = new();
    private readonly Dictionary<string, ManagedWorker> workers;
    private readonly List<TimelineEvent> events = new();
    private readonly ILogger<WorkerSupervisor> logger;
    private readonly IConfiguration configuration;
    private readonly string logDir;
    private volatile bool stopping;

    public WorkerSupervisor(ILogger<WorkerSupervisor> logger, IConfiguration configuration)
    {
        this.logger = logger;
        this.configuration = configuration;
        logDir = DemoPaths.Combine(".run", "logs");
        var defaultDelay = configuration.GetValue("Demo:AutoRestartDelaySeconds", 5);
        workers = Definitions.ToDictionary(d => d.Name, d => new ManagedWorker(d) { AutoRestartDelaySeconds = defaultDelay });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(logDir);
        var autoStart = configuration.GetValue("Demo:AutoStartWorkers", true);
        var env = DotEnv.Get("DEMO_AUTOSTART_WORKERS");
        if (!string.IsNullOrEmpty(env))
        {
            autoStart = env is "1" or "true" or "True" or "yes";
        }

        if (autoStart)
        {
            foreach (var d in Definitions)
            {
                Start(d.Name, "started by the demo control plane");
            }
        }
        else
        {
            AddEvent("all", "info", "Worker auto-start disabled - start workers from the UI or run them in your own terminals");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        foreach (var d in Definitions)
        {
            Kill(d.Name, "control plane shutting down", quiet: true);
        }

        return Task.CompletedTask;
    }

    public (bool Ok, string Message) Start(string name, string reason = "started from the demo UI")
    {
        if (!workers.TryGetValue(name, out var w))
        {
            return (false, $"Unknown worker '{name}'");
        }

        lock (gate)
        {
            CancelScheduledRestart(w);
            if (w.Process is { } existing && !HasExited(existing))
            {
                return (false, $"{w.Definition.DisplayName} is already running (pid {existing.Id})");
            }

            var psi = BuildStartInfo(w.Definition, out var command, out var error);
            if (psi == null)
            {
                w.LastError = error;
                w.Status = "error";
                AddEvent(name, "error", $"Could not start {w.Definition.DisplayName}: {error}");
                return (false, error);
            }

            try
            {
                var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) => OnOutput(w, e.Data);
                process.ErrorDataReceived += (_, e) => OnOutput(w, e.Data);
                process.Exited += (_, _) => OnExited(w, process);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                w.Process = process;
                w.Status = "running";
                w.StartedAt = DateTime.UtcNow;
                w.KillRequested = false;
                w.LastError = string.Empty;
                w.Command = command;
                if (w.StartCount++ > 0)
                {
                    w.Restarts++;
                }

                AppendLog(w, $"──────── {DateTime.Now:HH:mm:ss} starting {w.Definition.DisplayName} (pid {process.Id}) ────────");
                AddEvent(name, "info", $"▶ {w.Definition.DisplayName} worker started (pid {process.Id}) - {reason}");
                return (true, $"Started {w.Definition.DisplayName} (pid {process.Id})");
            }
            catch (Exception ex)
            {
                w.LastError = ex.Message;
                w.Status = "error";
                AddEvent(name, "error", $"Could not start {w.Definition.DisplayName}: {ex.Message}");
                return (false, ex.Message);
            }
        }
    }

    /// <summary>Hard-kills the worker process tree (like SIGKILL / a node failure). No graceful shutdown.</summary>
    public (bool Ok, string Message) Kill(string name, string reason = "killed from the demo UI", bool quiet = false)
    {
        if (!workers.TryGetValue(name, out var w))
        {
            return (false, $"Unknown worker '{name}'");
        }

        lock (gate)
        {
            if (!quiet)
            {
                CancelScheduledRestart(w);
            }

            if (w.Process is not { } process || HasExited(process))
            {
                return (false, $"{w.Definition.DisplayName} is not running under the control plane");
            }

            w.KillRequested = true;
            w.Status = "killing";
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }

            if (!quiet)
            {
                AddEvent(name, "chaos", $"💥 {w.Definition.DisplayName} worker killed (pid {process.Id}) - {reason}");
            }

            return (true, $"Killed {w.Definition.DisplayName} (pid {process.Id})");
        }
    }

    public (bool Ok, string Message) Restart(string name)
    {
        var killed = Kill(name, "restart requested");
        ScheduleStart(name, TimeSpan.FromSeconds(killed.Ok ? 1 : 0), "restart requested");
        return (true, killed.Ok ? "Restarting…" : "Starting…");
    }

    public void ScheduleStart(string name, TimeSpan delay, string reason)
    {
        if (!workers.TryGetValue(name, out var w))
        {
            return;
        }

        lock (gate)
        {
            ScheduleStartLocked(w, delay, reason);
        }
    }

    public void SetAutoRestart(string name, bool enabled, int delaySeconds)
    {
        foreach (var w in Select(name))
        {
            lock (gate)
            {
                w.AutoRestart = enabled;
                w.AutoRestartDelaySeconds = Math.Clamp(delaySeconds, 1, 120);
            }
        }

        AddEvent(name, "info", enabled
            ? $"Auto-restart enabled for {name} ({delaySeconds}s delay, like a Kubernetes restart policy)"
            : $"Auto-restart disabled for {name}");
    }

    public IEnumerable<string> Names(string nameOrAll) => Select(nameOrAll).Select(w => w.Definition.Name);

    public List<WorkerStatus> Snapshot()
    {
        lock (gate)
        {
            return Definitions.Select(d =>
            {
                var w = workers[d.Name];
                var running = w.Process is { } p && !HasExited(p);
                return new WorkerStatus
                {
                    Name = d.Name,
                    DisplayName = d.DisplayName,
                    Language = d.Language,
                    TaskQueue = d.TaskQueue,
                    Hosts = d.Hosts,
                    Status = running ? "running" : w.Status,
                    Pid = running ? w.Process!.Id : null,
                    StartedAt = running && w.StartedAt is { } s ? s.ToString("O") : string.Empty,
                    UptimeSeconds = running && w.StartedAt is { } s2 ? (DateTime.UtcNow - s2).TotalSeconds : 0,
                    Restarts = w.Restarts,
                    LastExitCode = w.LastExitCode,
                    AutoRestart = w.AutoRestart,
                    AutoRestartDelaySeconds = w.AutoRestartDelaySeconds,
                    RestartScheduledAt = w.RestartScheduledAt?.ToString("O") ?? string.Empty,
                    LastError = w.LastError,
                    Command = w.Command,
                };
            }).ToList();
        }
    }

    public List<string> Tail(string name, int lines)
    {
        if (!workers.TryGetValue(name, out var w))
        {
            return new List<string>();
        }

        lock (w.LogGate)
        {
            return w.Log.Skip(Math.Max(0, w.Log.Count - lines)).ToList();
        }
    }

    public List<TimelineEvent> Events(DateTime fromUtc, DateTime toUtc)
    {
        var from = fromUtc.ToString("O");
        var to = toUtc.ToString("O");
        lock (events)
        {
            return events.Where(e => string.CompareOrdinal(e.At, from) >= 0 && string.CompareOrdinal(e.At, to) <= 0).ToList();
        }
    }

    public void Dispose()
    {
        foreach (var w in workers.Values)
        {
            w.LogFile?.Dispose();
            w.RestartCts?.Dispose();
        }
    }

    // ------------------------------------------------------------------------------------ internals
    private IEnumerable<ManagedWorker> Select(string nameOrAll) =>
        nameOrAll == "all" ? workers.Values : workers.TryGetValue(nameOrAll, out var w) ? new[] { w } : Array.Empty<ManagedWorker>();

    private void ScheduleStartLocked(ManagedWorker w, TimeSpan delay, string reason)
    {
        CancelScheduledRestart(w);
        var cts = new CancellationTokenSource();
        w.RestartCts = cts;
        w.RestartScheduledAt = DateTime.UtcNow + delay;
        if (delay > TimeSpan.Zero)
        {
            AddEvent(w.Definition.Name, "info", $"↻ {w.Definition.DisplayName} worker will restart in {delay.TotalSeconds:0}s ({reason})");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (gate)
            {
                if (!ReferenceEquals(w.RestartCts, cts))
                {
                    return;
                }

                w.RestartCts = null;
                w.RestartScheduledAt = null;
            }

            if (!stopping)
            {
                Start(w.Definition.Name, reason);
            }
        });
    }

    private static void CancelScheduledRestart(ManagedWorker w)
    {
        if (w.RestartCts != null)
        {
            w.RestartCts.Cancel();
            w.RestartCts = null;
        }

        w.RestartScheduledAt = null;
    }

    private void OnExited(ManagedWorker w, Process process)
    {
        lock (gate)
        {
            if (!ReferenceEquals(w.Process, process))
            {
                return;
            }

            int? code = null;
            try
            {
                code = process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                // Exit code not available.
            }

            w.Process = null;
            w.LastExitCode = code;
            var killed = w.KillRequested;
            w.Status = killed ? "killed" : "crashed";
            AppendLog(w, $"──────── {DateTime.Now:HH:mm:ss} process exited (code {code?.ToString() ?? "?"}) ────────");
            if (!killed && !stopping)
            {
                AddEvent(w.Definition.Name, "error", $"✖ {w.Definition.DisplayName} worker exited unexpectedly (exit code {code?.ToString() ?? "?"})");
            }

            if (w.AutoRestart && !stopping)
            {
                ScheduleStartLocked(w, TimeSpan.FromSeconds(w.AutoRestartDelaySeconds), "auto-restart policy");
            }
        }
    }

    private void OnOutput(ManagedWorker w, string? line)
    {
        if (line == null)
        {
            return;
        }

        AppendLog(w, line);
    }

    private void AppendLog(ManagedWorker w, string line)
    {
        lock (w.LogGate)
        {
            try
            {
                w.LogFile ??= new StreamWriter(Path.Combine(logDir, $"{w.Definition.Name}.log"), append: true) { AutoFlush = true };
                w.LogFile.WriteLine(line);
            }
            catch (IOException ex)
            {
                logger.LogDebug(ex, "Could not write worker log");
            }

            w.Log.Enqueue(AnsiPattern().Replace(line, string.Empty));
            while (w.Log.Count > 500)
            {
                w.Log.Dequeue();
            }
        }
    }

    private void AddEvent(string worker, string kind, string message)
    {
        logger.LogInformation("{Message}", message);
        lock (events)
        {
            events.Add(new TimelineEvent
            {
                At = DateTime.UtcNow.ToString("O"),
                Stage = worker,
                Kind = kind,
                Message = message,
                Source = "worker",
            });
            if (events.Count > 2000)
            {
                events.RemoveRange(0, 500);
            }
        }
    }

    private ProcessStartInfo? BuildStartInfo(WorkerDefinition d, out string command, out string error)
    {
        var root = DemoPaths.RepoRoot;
        command = string.Empty;
        error = string.Empty;
        ProcessStartInfo psi;
        if (d.Language == "python")
        {
            var python = PythonExecutable(root);
            psi = new ProcessStartInfo(python) { WorkingDirectory = Path.Combine(root, "src", "python") };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(d.Project);
            psi.Environment["PYTHONUNBUFFERED"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            command = $"{python} -u -m {d.Project}";
        }
        else
        {
            var dll = FindDll(root, d.Project);
            if (dll == null)
            {
                error = $"{d.Project}.dll not found - build the solution first (python scripts/democtl.py build)";
                return null;
            }

            psi = new ProcessStartInfo("dotnet") { WorkingDirectory = root };
            psi.ArgumentList.Add(dll);
            command = $"dotnet {Path.GetRelativePath(root, dll)}";
        }

        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.Environment["DEMO_ROOT"] = root;
        psi.Environment["DEMO_WORKER_NAME"] = d.Name;
        return psi;
    }

    private string PythonExecutable(string root)
    {
        var configured = configuration["Demo:PythonExecutable"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var venv = OperatingSystem.IsWindows()
            ? Path.Combine(root, "src", "python", ".venv", "Scripts", "python.exe")
            : Path.Combine(root, "src", "python", ".venv", "bin", "python");
        if (File.Exists(venv))
        {
            return venv;
        }

        return OperatingSystem.IsWindows() ? "python" : "python3";
    }

    private static string? FindDll(string root, string project)
    {
        var bin = Path.Combine(root, "src", "dotnet", project, "bin");
        if (!Directory.Exists(bin))
        {
            return null;
        }

        var refDir = $"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}";
        return Directory.EnumerateFiles(bin, $"{project}.dll", SearchOption.AllDirectories)
            .Where(p => !p.Contains(refDir, StringComparison.Ordinal))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    [GeneratedRegex("\\x1B\\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiPattern();

    private sealed class ManagedWorker
    {
        public ManagedWorker(WorkerDefinition definition)
        {
            Definition = definition;
        }

        public WorkerDefinition Definition { get; }
        public Process? Process { get; set; }
        public string Status { get; set; } = "stopped";
        public DateTime? StartedAt { get; set; }
        public int StartCount { get; set; }
        public int Restarts { get; set; }
        public int? LastExitCode { get; set; }
        public bool KillRequested { get; set; }
        public bool AutoRestart { get; set; }
        public int AutoRestartDelaySeconds { get; set; } = 5;
        public DateTime? RestartScheduledAt { get; set; }
        public CancellationTokenSource? RestartCts { get; set; }
        public string LastError { get; set; } = "";
        public string Command { get; set; } = "";
        public object LogGate { get; } = new();
        public Queue<string> Log { get; } = new();
        public StreamWriter? LogFile { get; set; }
    }
}
