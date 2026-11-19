using System.Text.Json;
using System.Text.Json.Nodes;
using SolutionArchitect.Contracts;

namespace SolutionArchitect.Web.Services;

// View models returned by the control-plane API (serialized as snake_case JSON).

public sealed class ChaosAction
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    /// <summary>orchestrator | dotnet-agents | python-agents | all</summary>
    public string Worker { get; set; } = WorkerNames.PythonAgents;

    /// <summary>Node key: requirements | architect | waf_review | approval | documentation</summary>
    public string Stage { get; set; } = NodeKeys.WafReview;

    /// <summary>Design version that must be in flight (architect / waf_review only). 0 = any.</summary>
    public int Version { get; set; }

    /// <summary>Seconds after the agent activity started before the worker is killed.</summary>
    public int DelaySeconds { get; set; } = 4;

    /// <summary>
    /// Also wait until the agent has checkpointed at least this many items in its heartbeat (WAF pillars or
    /// document sections). Makes crash scenarios land mid-task even though real model calls vary in speed.
    /// </summary>
    public int MinCheckpoints { get; set; }

    /// <summary>Restart the killed worker(s) after this many seconds. 0 = leave it down (restart manually).</summary>
    public int RestartAfterSeconds { get; set; } = 6;

    public bool Fired { get; set; }
    public string FiredAt { get; set; } = "";
    public string Outcome { get; set; } = "";

    public ChaosAction Clone() => new()
    {
        Worker = Worker,
        Stage = Stage,
        Version = Version,
        DelaySeconds = DelaySeconds,
        MinCheckpoints = MinCheckpoints,
        RestartAfterSeconds = RestartAfterSeconds,
    };
}

public sealed class StartRunRequest
{
    public string? Title { get; set; }
    public string? BusinessInput { get; set; }
    public string? SampleId { get; set; }
    public string? ScenarioId { get; set; }
    public RunOptions? Options { get; set; }
    public List<ChaosAction>? Chaos { get; set; }
}

public sealed class HumanDecisionRequest
{
    public bool Approved { get; set; }
    public string? Comments { get; set; }
    public string? Reviewer { get; set; }
}

public sealed class AutoRestartRequest
{
    public bool Enabled { get; set; }
    public int DelaySeconds { get; set; } = 5;
}

public sealed class SampleInput
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Industry { get; set; } = "";
    public string File { get; set; } = "";
    public List<string> Highlights { get; set; } = new();
    public string Content { get; set; } = "";
}

public sealed class ScenarioPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "baseline";
    public string Tagline { get; set; } = "";
    public string SampleId { get; set; } = "";
    public RunOptions Options { get; set; } = new();
    public List<ChaosAction> Chaos { get; set; } = new();
    public List<string> WhatToWatch { get; set; } = new();
    public List<string> ManualSteps { get; set; } = new();
}

public sealed class RunSummary
{
    public string WorkflowId { get; set; } = "";
    public string RunId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Title { get; set; } = "";
    public string ScenarioId { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string ClosedAt { get; set; } = "";
}

public sealed class NodeView
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Role { get; set; } = "";
    public string Language { get; set; } = "";
    public string TaskQueue { get; set; } = "";
    public string Worker { get; set; } = "";

    /// <summary>pending | queued | running | stalled | retrying | waiting | completed | failed | skipped</summary>
    public string Status { get; set; } = StageStatus.Pending;

    public string Summary { get; set; } = "";
    public string Phase { get; set; } = "";
    public int Step { get; set; }
    public int TotalSteps { get; set; }
    public int ProgressPct { get; set; }
    public int Attempt { get; set; }
    public string LastFailure { get; set; } = "";
    public string WorkerIdentity { get; set; } = "";
    public long DurationMs { get; set; }
    public double HeartbeatAgeSeconds { get; set; }
    public bool Resumed { get; set; }
    public string CheckpointNote { get; set; } = "";
    public string IterationLabel { get; set; } = "";
    public int Runs { get; set; }
    public string TemporalUrl { get; set; } = "";

    /// <summary>Azure tool calls made on behalf of this node (shown as chips).</summary>
    public List<ToolCallView> Tools { get; set; } = new();
}

public sealed class ToolCallView
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string ActivityType { get; set; } = "";

    /// <summary>pending | queued | running | retrying | completed | warning | failed</summary>
    public string Status { get; set; } = StageStatus.Pending;

    public string Detail { get; set; } = "";
    public int Attempt { get; set; }
    public int Calls { get; set; }
    public string LastFailure { get; set; } = "";
}

public sealed class PendingActivityView
{
    public string WorkflowId { get; set; } = "";
    public string ActivityId { get; set; } = "";
    public string ActivityType { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string State { get; set; } = "";
    public int Attempt { get; set; }
    public int MaximumAttempts { get; set; }
    public string LastFailure { get; set; } = "";
    public string LastWorkerIdentity { get; set; } = "";
    public DateTime? LastStartedTime { get; set; }
    public DateTime? LastHeartbeatTime { get; set; }
    public DateTime? ScheduledTime { get; set; }
    public double HeartbeatAgeSeconds { get; set; }
    public JsonNode? Heartbeat { get; set; }
}

public sealed class RoundView
{
    public int Round { get; set; }
    public string ChildWorkflowId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Trigger { get; set; } = "";
    public bool Converged { get; set; }
    public int FinalVersion { get; set; }
    public int FinalScore { get; set; }
    public string TemporalUrl { get; set; } = "";
    public List<IterationSummary> Iterations { get; set; } = new();
}

public sealed class WorkSummary
{
    public int CompletedAgentCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long EstCostMicroUsd { get; set; }
    public int FailedAttempts { get; set; }
    public int WorkerKills { get; set; }
    public int CheckpointResumes { get; set; }
    public int RetriedCalls { get; set; }
    public int AzureToolCalls { get; set; }
    public string AzureSource { get; set; } = "";
}

public sealed class HumanApprovalView
{
    public bool Awaiting { get; set; }
    public string Since { get; set; } = "";
    public string Reason { get; set; } = "";
    public int DesignVersion { get; set; }
}

public sealed class RunView
{
    public string WorkflowId { get; set; } = "";
    public string RunId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ScenarioId { get; set; } = "";
    public string TemporalStatus { get; set; } = "";
    public string Status { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string ClosedAt { get; set; } = "";
    public double ElapsedSeconds { get; set; }
    public string TemporalUrl { get; set; } = "";
    public string StateSource { get; set; } = "none";
    public string StateError { get; set; } = "";
    public string ConnectionError { get; set; } = "";
    public string CurrentStage { get; set; } = "";
    public int CurrentRound { get; set; }
    public string Error { get; set; } = "";
    public int ArtifactsVersion { get; set; }
    public RunOptions? Options { get; set; }
    public List<NodeView> Nodes { get; set; } = new();
    public List<RoundView> Rounds { get; set; } = new();
    public List<PendingActivityView> PendingActivities { get; set; } = new();
    public List<TimelineEvent> Events { get; set; } = new();
    public List<ChaosAction> Chaos { get; set; } = new();
    public WorkSummary Work { get; set; } = new();
    public HumanApprovalView Human { get; set; } = new();
}

public sealed class RunArtifactsView
{
    public RequirementsDocument? Requirements { get; set; }
    public List<ArchitectureDesign> Designs { get; set; } = new();
    public List<WafReview> Reviews { get; set; } = new();
    public List<ApprovalDecision> Approvals { get; set; } = new();
    public ArchitectureDocument? Document { get; set; }
    public HumanDecision? HumanDecision { get; set; }
    public List<AzureGrounding> Groundings { get; set; } = new();
    public List<PolicyCheckResult> PolicyChecks { get; set; } = new();
    public PublishResult? Publication { get; set; }
}

public sealed class PollerView
{
    public string Identity { get; set; } = "";
    public string LastAccessTime { get; set; } = "";
    public double SecondsAgo { get; set; }
}

public sealed class WorkerStatus
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Language { get; set; } = "";
    public string TaskQueue { get; set; } = "";
    public string Hosts { get; set; } = "";
    public string Status { get; set; } = "stopped";
    public int? Pid { get; set; }
    public string StartedAt { get; set; } = "";
    public double UptimeSeconds { get; set; }
    public int Restarts { get; set; }
    public int? LastExitCode { get; set; }
    public bool AutoRestart { get; set; }
    public int AutoRestartDelaySeconds { get; set; }
    public string RestartScheduledAt { get; set; } = "";
    public string LastError { get; set; } = "";
    public string Command { get; set; } = "";
    public List<PollerView> Pollers { get; set; } = new();
}

/// <summary>Loads samples/inputs/*.md and samples/scenarios.json.</summary>
public sealed class Catalog
{
    private readonly ILogger<Catalog> logger;

    public Catalog(ILogger<Catalog> logger)
    {
        this.logger = logger;
    }

    public List<SampleInput> Samples()
    {
        var dir = DemoPaths.Combine("samples", "inputs");
        var index = Path.Combine(dir, "index.json");
        if (!System.IO.File.Exists(index))
        {
            return new List<SampleInput>();
        }

        var samples = JsonSerializer.Deserialize<List<SampleInput>>(System.IO.File.ReadAllText(index), TemporalJson.Options) ?? new();
        foreach (var s in samples)
        {
            var path = Path.Combine(dir, s.File);
            s.Content = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : string.Empty;
        }

        return samples;
    }

    public SampleInput? Sample(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Samples().FirstOrDefault(s => s.Id == id);

    public List<ScenarioPreset> Scenarios()
    {
        var path = DemoPaths.Combine("samples", "scenarios.json");
        try
        {
            return System.IO.File.Exists(path)
                ? JsonSerializer.Deserialize<List<ScenarioPreset>>(System.IO.File.ReadAllText(path), TemporalJson.Options) ?? new()
                : new List<ScenarioPreset>();
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Could not parse {Path}", path);
            return new List<ScenarioPreset>();
        }
    }

    public ScenarioPreset? Scenario(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Scenarios().FirstOrDefault(s => s.Id == id);
}
