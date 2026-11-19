namespace SolutionArchitect.Contracts;

// ---------------------------------------------------------------------------------------------
// Workflow inputs, outputs and the query-able pipeline state.
// ---------------------------------------------------------------------------------------------

public sealed class RunOptions
{
    /// <summary>Architect ↔ WAF iterations allowed inside one design round (child workflow).</summary>
    public int MaxIterationsPerRound { get; set; } = 4;

    /// <summary>Design rounds allowed (a new round starts when Approval or a human sends the design back).</summary>
    public int MaxDesignRounds { get; set; } = 3;

    /// <summary>WAF score (0-100) required to exit the refinement loop. High-severity findings always block.</summary>
    public int WafPassScore { get; set; } = 80;

    /// <summary>Pause for a human sign-off (Temporal Update) after the Approval Agent approves.</summary>
    public bool RequireHumanApproval { get; set; }

    public int HumanApprovalTimeoutMinutes { get; set; } = 24 * 60;

    /// <summary>Mock agent "thinking" time: 100 = normal, 50 = twice as fast.</summary>
    public int LatencyScalePct { get; set; } = 100;

    /// <summary>How quickly Temporal detects a dead agent worker.</summary>
    public int HeartbeatTimeoutSeconds { get; set; } = 10;

    /// <summary>Injected transient failures (model rate limits / timeouts / bad output, Azure API throttling).</summary>
    public List<TransientFailure> Failures { get; set; } = new();

    /// <summary>Demo switch: the mocked Azure Policy service reports a deny violation in the first N design rounds.</summary>
    public int SimulatedPolicyViolationRounds { get; set; }

    public AgentSettings ToAgentSettings() => new() { LatencyScalePct = LatencyScalePct, Failures = Failures };
}

public sealed class ArchitectureRequest
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ScenarioId { get; set; } = "";
    public string SampleId { get; set; } = "";
    public string BusinessInput { get; set; } = "";
    public RunOptions Options { get; set; } = new();
}

public sealed class IterationSummary
{
    public int Round { get; set; } = 1;
    public int Iteration { get; set; } = 1;
    public int Version { get; set; } = 1;

    /// <summary>architect_running | azure_checks | waf_running | completed</summary>
    public string Status { get; set; } = "architect_running";

    public int Score { get; set; }
    public string Verdict { get; set; } = "";
    public int HighFindings { get; set; }
    public int MediumFindings { get; set; }
    public int LowFindings { get; set; }
    public int ComponentsCount { get; set; }
    public int EstMonthlyCostUsd { get; set; }
    public int AzureWarnings { get; set; }
    public string AzureSummary { get; set; } = "";
    public string DesignSummary { get; set; } = "";
    public List<string> Changes { get; set; } = new();
    public List<string> AddressedFindings { get; set; } = new();
    public string StartedAt { get; set; } = "";
    public string CompletedAt { get; set; } = "";
    public AgentMeta? ArchitectMeta { get; set; }
    public AgentMeta? WafMeta { get; set; }
}

public sealed class DesignLoopInput
{
    public string RequestId { get; set; } = "";
    public int Round { get; set; } = 1;
    public int StartingVersion { get; set; } = 1;
    public RequirementsDocument Requirements { get; set; } = new();
    public ArchitectureDesign? PreviousDesign { get; set; }
    public AzureGrounding? PreviousGrounding { get; set; }
    public List<WafFinding> CarryOverFindings { get; set; } = new();
    public List<string> ApprovalFeedback { get; set; } = new();
    public List<string> RequiredPractices { get; set; } = new();
    public RunOptions Options { get; set; } = new();
}

public sealed class DesignLoopResult
{
    public int Round { get; set; } = 1;
    public bool Converged { get; set; }
    public ArchitectureDesign FinalDesign { get; set; } = new();
    public WafReview FinalReview { get; set; } = new();
    public AzureGrounding? FinalGrounding { get; set; }
    public List<IterationSummary> Iterations { get; set; } = new();
}

/// <summary>Query result of the child workflow (one design round).</summary>
public sealed class DesignLoopState
{
    public int Round { get; set; } = 1;
    public string Status { get; set; } = StageStatus.Running;

    /// <summary>architect | waf_review | done</summary>
    public string CurrentStep { get; set; } = NodeKeys.Architect;

    public int CurrentVersion { get; set; }
    public bool Converged { get; set; }
    public string StartedAt { get; set; } = "";
    public string CompletedAt { get; set; } = "";
    public List<IterationSummary> Iterations { get; set; } = new();
    public List<ArchitectureDesign> Designs { get; set; } = new();
    public List<WafReview> Reviews { get; set; } = new();
    public List<AzureGrounding> Groundings { get; set; } = new();
    public List<TimelineEvent> Events { get; set; } = new();
}

public sealed class StageState
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Language { get; set; } = "";
    public string TaskQueue { get; set; } = "";
    public string Status { get; set; } = StageStatus.Pending;
    public string Summary { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string CompletedAt { get; set; } = "";
    public int Runs { get; set; }
}

public sealed class DesignRoundState
{
    public int Round { get; set; } = 1;
    public string ChildWorkflowId { get; set; } = "";
    public string Status { get; set; } = StageStatus.Running;

    /// <summary>initial | approval_feedback | human_feedback</summary>
    public string Trigger { get; set; } = "initial";

    public bool Converged { get; set; }
    public int FinalVersion { get; set; }
    public int FinalScore { get; set; }
    public string StartedAt { get; set; } = "";
    public string CompletedAt { get; set; } = "";
}

public sealed class TimelineEvent
{
    public string At { get; set; } = "";
    public string Stage { get; set; } = "";

    /// <summary>info | success | warning | error | chaos</summary>
    public string Kind { get; set; } = "info";

    public string Message { get; set; } = "";

    /// <summary>workflow (recorded durably in workflow state) | temporal (observed via describe) | worker (supervisor)</summary>
    public string Source { get; set; } = "workflow";
}

public sealed class PipelineArtifacts
{
    public RequirementsDocument? Requirements { get; set; }
    public ArchitectureDesign? LatestDesign { get; set; }
    public WafReview? LatestReview { get; set; }
    public ApprovalDecision? Approval { get; set; }
    public List<ApprovalDecision> ApprovalHistory { get; set; } = new();
    public AzureGrounding? LatestGrounding { get; set; }
    public List<PolicyCheckResult> PolicyChecks { get; set; } = new();
    public ArchitectureDocument? Document { get; set; }
    public PublishResult? Publication { get; set; }
}

/// <summary>Everything the UI needs, maintained by the parent workflow and exposed via a Query.</summary>
public sealed class PipelineState
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ScenarioId { get; set; } = "";
    public string SampleId { get; set; } = "";
    public string Status { get; set; } = RunStatus.Running;
    public string CurrentStage { get; set; } = StageKeys.Requirements;
    public int CurrentRound { get; set; } = 1;
    public string StartedAt { get; set; } = "";
    public string CompletedAt { get; set; } = "";
    public string AwaitingHumanSince { get; set; } = "";
    public string HumanApprovalReason { get; set; } = "";
    public string Error { get; set; } = "";
    public RunOptions Options { get; set; } = new();
    public List<StageState> Stages { get; set; } = new();
    public List<DesignRoundState> DesignRounds { get; set; } = new();
    public List<IterationSummary> Iterations { get; set; } = new();
    public PipelineArtifacts Artifacts { get; set; } = new();
    public HumanDecision? HumanDecision { get; set; }
    public List<TimelineEvent> Events { get; set; } = new();
}

public sealed class ArchitectureResult
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = RunStatus.Completed;
    public int DesignRounds { get; set; }
    public int TotalIterations { get; set; }
    public int FinalScore { get; set; }
    public ArchitectureDocument? Document { get; set; }
    public PublishResult? Publication { get; set; }
    public ArchitectureDesign? Design { get; set; }
    public WafReview? FinalReview { get; set; }
    public ApprovalDecision? Approval { get; set; }
    public HumanDecision? HumanDecision { get; set; }
}
