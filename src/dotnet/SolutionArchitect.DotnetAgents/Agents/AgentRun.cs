using System.Diagnostics;
using SolutionArchitect.Contracts;
using SolutionArchitect.DotnetAgents.Llm;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace SolutionArchitect.DotnetAgents.Agents;

/// <summary>
/// Per-attempt helper shared by the .NET agents: heartbeats (progress + checkpoints), simulated latency,
/// chaos injection and <see cref="AgentMeta"/> bookkeeping. Mirrors AgentRun in the Python worker.
/// </summary>
public sealed class AgentRun
{
    private readonly ActivityExecutionContext context;
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();
    private readonly AgentSettings settings;
    private readonly LlmSettings llm;
    private readonly string identity;

    public AgentRun(string agent, string displayName, AgentSettings? settings, LlmSettings llm, string identity)
    {
        context = ActivityExecutionContext.Current;
        Agent = agent;
        DisplayName = displayName;
        this.settings = settings ?? new AgentSettings();
        this.llm = llm;
        this.identity = identity;
    }

    public string Agent { get; }

    public string DisplayName { get; }

    public int Attempt => context.Info.Attempt;

    public CancellationToken CancellationToken => context.CancellationToken;

    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    public bool Resumed { get; set; }

    public string CheckpointNote { get; set; } = "";

    public List<string> Notes { get; } = new();

    /// <summary>Merged into every heartbeat so the latest checkpoint is never overwritten by a progress beat.</summary>
    public Dictionary<string, object?> Sticky { get; set; } = new();

    public void Heartbeat(string phase, int step, int total)
    {
        var details = new Dictionary<string, object?>(Sticky)
        {
            ["agent"] = Agent,
            ["phase"] = phase,
            ["step"] = step,
            ["total_steps"] = total,
            ["attempt"] = Attempt,
        };
        context.Heartbeat(details);
    }

    /// <summary>Simulated model latency, heartbeating every 500 ms so a dead worker is detected fast.</summary>
    public async Task ThinkAsync(string phase, int step, int total, double seconds)
    {
        var remaining = TimeSpan.FromSeconds(seconds * Math.Max(10, settings.LatencyScalePct) / 100.0);
        while (remaining > TimeSpan.Zero)
        {
            Heartbeat(phase, step, total);
            var chunk = remaining < TimeSpan.FromMilliseconds(500) ? remaining : TimeSpan.FromMilliseconds(500);
            await Task.Delay(chunk, CancellationToken);
            remaining -= chunk;
        }
    }

    public void AddUsage(long input, long output)
    {
        InputTokens += input;
        OutputTokens += output;
    }

    /// <summary>Rough token estimate for mock mode (≈ 4 characters per token).</summary>
    public void AddEstimatedUsage(int inputChars, int outputChars) => AddUsage(inputChars / 4, outputChars / 4);

    public async Task<T?> CheckpointAsync<T>()
        where T : class
    {
        if (context.Info.HeartbeatDetails.Count == 0)
        {
            return null;
        }

        try
        {
            return await context.Info.HeartbeatDetailAtAsync<T>(0);
        }
        catch (Exception ex)
        {
            ConsoleLog.Warn($"Could not read heartbeat checkpoint: {ex.Message}");
            return null;
        }
    }

    // ------------------------------------------------------------------------------------ chaos
    /// <summary>The chaos setting that should fail this attempt, if any.</summary>
    public TransientFailure? Failure(string kind) =>
        settings.Failures.FirstOrDefault(f => f.Agent == Agent && f.Kind == kind && Attempt <= f.Attempts);

    public async Task ChaosBeforeWorkAsync()
    {
        if (Failure("rate_limit") != null)
        {
            await Task.Delay(800, CancellationToken);
            ConsoleLog.Error($"✖ {DisplayName} · attempt {Attempt} · HTTP 429 from model endpoint (chaos)");
            throw new ApplicationFailureException(
                $"HTTP 429 Too Many Requests from model deployment '{llm.Model}' (simulated by demo chaos settings, attempt {Attempt})",
                errorType: "RateLimitError");
        }

        if (Failure("timeout") != null)
        {
            await ThinkAsync("Calling model", 0, 1, 2.5);
            ConsoleLog.Error($"✖ {DisplayName} · attempt {Attempt} · model call timed out (chaos)");
            throw new ApplicationFailureException(
                $"Model call timed out after 30s (simulated by demo chaos settings, attempt {Attempt})",
                errorType: "ModelTimeoutError");
        }
    }

    public void ChaosAfterWork()
    {
        if (Failure("invalid_output") != null)
        {
            ConsoleLog.Error($"✖ {DisplayName} · attempt {Attempt} · output failed schema validation (chaos)");
            throw new ApplicationFailureException(
                $"Model output failed JSON schema validation: required property missing (simulated by demo chaos settings, attempt {Attempt})",
                errorType: "InvalidModelOutputError");
        }
    }

    public AgentMeta Meta() => new()
    {
        Agent = Agent,
        DisplayName = DisplayName,
        Language = "dotnet",
        Provider = llm.Provider,
        Model = llm.Model,
        WorkerIdentity = identity,
        Attempt = Attempt,
        DurationMs = stopwatch.ElapsedMilliseconds,
        InputTokens = InputTokens,
        OutputTokens = OutputTokens,
        EstCostMicroUsd = ((InputTokens * llm.InputPricePer1KMicroUsd) + (OutputTokens * llm.OutputPricePer1KMicroUsd)) / 1000,
        ResumedFromCheckpoint = Resumed,
        CheckpointNote = CheckpointNote,
        Notes = Notes,
    };
}

/// <summary>Colourful console output so the worker terminal tells the story during a demo.</summary>
public static class ConsoleLog
{
    private static readonly object Gate = new();

    public static void Info(string message) => Write(ConsoleColor.Cyan, message);

    public static void Ok(string message) => Write(ConsoleColor.Green, message);

    public static void Warn(string message) => Write(ConsoleColor.Yellow, message);

    public static void Error(string message) => Write(ConsoleColor.Red, message);

    public static void Dim(string message) => Write(ConsoleColor.DarkGray, message);

    private static void Write(ConsoleColor color, string message)
    {
        lock (Gate)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.Write($"{DateTime.Now:HH:mm:ss} ");
            Console.ForegroundColor = color;
            Console.WriteLine(message);
            Console.ResetColor();
        }
    }
}
