using System.Text.Json.Serialization;

namespace SolutionArchitect.Contracts;

// ---------------------------------------------------------------------------------------------
// Agent payloads. Serialized as snake_case JSON (see TemporalJson) so the exact same shape is used by
// the Python agents (src/python/sa_agents/models.py). Every property has a default so missing keys are
// harmless in either direction; nulls are omitted on the wire.
// ---------------------------------------------------------------------------------------------

/// <summary>Chaos setting: make an agent fail its first <see cref="Attempts"/> attempts.</summary>
public sealed class TransientFailure
{
    /// <summary>
    /// Agents: requirements | architect | waf_review | approval | documentation.
    /// Azure tools: azure_region | azure_cost | azure_policy | azure_publish.
    /// </summary>
    public string Agent { get; set; } = "";

    /// <summary>Agents: rate_limit | timeout | invalid_output. Azure tools: throttled | unavailable.</summary>
    public string Kind { get; set; } = "rate_limit";

    public int Attempts { get; set; } = 1;
}

public sealed class AgentSettings
{
    public int LatencyScalePct { get; set; } = 100;
    public List<TransientFailure> Failures { get; set; } = new();
}

public sealed class AgentMeta
{
    public string Agent { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Language { get; set; } = "dotnet";
    public string Provider { get; set; } = "mock";
    public string Model { get; set; } = "";
    public string WorkerIdentity { get; set; } = "";
    public int Attempt { get; set; } = 1;
    public long DurationMs { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long EstCostMicroUsd { get; set; }
    public bool ResumedFromCheckpoint { get; set; }
    public string CheckpointNote { get; set; } = "";
    public List<string> Notes { get; set; } = new();
}

// --------------------------------------------------------------------------------- requirements
public sealed class Requirement
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "functional";
    public string Category { get; set; } = "application";
    public string Text { get; set; } = "";
    public string Priority { get; set; } = "must";
    public string Source { get; set; } = "derived";
}

public sealed class AvailabilityProfile
{
    public string TargetSla { get; set; } = "";
    public int SlaBasisPoints { get; set; }
    public int RtoMinutes { get; set; } = -1;
    public int RpoMinutes { get; set; } = -1;
    public bool MultiRegion { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class SecurityProfile
{
    public List<string> Compliance { get; set; } = new();
    public string DataClassification { get; set; } = "internal";
    public string Identity { get; set; } = "Microsoft Entra ID";
    public bool NetworkIsolation { get; set; }
    public string Encryption { get; set; } = "";
    public List<string> Notes { get; set; } = new();
}

public sealed class ScaleProfile
{
    public string Users { get; set; } = "";
    public string PeakLoad { get; set; } = "";
    public string LatencyTarget { get; set; } = "";
    public string DataVolume { get; set; } = "";
}

public sealed class RequirementsAgentInput
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public string BusinessInput { get; set; } = "";
    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class RequirementsDocument
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string WorkloadType { get; set; } = "";
    public List<Requirement> Functional { get; set; } = new();
    public List<Requirement> NonFunctional { get; set; } = new();
    public List<string> Constraints { get; set; } = new();
    public List<string> Assumptions { get; set; } = new();
    public List<string> OpenQuestions { get; set; } = new();
    public List<string> Integrations { get; set; } = new();
    public AvailabilityProfile Availability { get; set; } = new();
    public SecurityProfile Security { get; set; } = new();
    public ScaleProfile Scale { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public AgentMeta AgentMeta { get; set; } = new();

    public IEnumerable<Requirement> All() => Functional.Concat(NonFunctional);
}

// --------------------------------------------------------------------------------- design
public sealed class DesignComponent
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Service { get; set; } = "";
    public string Layer { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Purpose { get; set; } = "";
    public List<string> Serves { get; set; } = new();
    public List<string> Addresses { get; set; } = new();
}

public sealed class DataFlow
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class DesignDecision
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Decision { get; set; } = "";
    public string Rationale { get; set; } = "";
    public List<string> Alternatives { get; set; } = new();
    public List<string> RelatedFindings { get; set; } = new();
}

public sealed class ArchitectureDesign
{
    public string RequestId { get; set; } = "";
    public int Version { get; set; } = 1;
    public int Round { get; set; } = 1;
    public int Iteration { get; set; } = 1;
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string PrimaryRegion { get; set; } = "";
    public string SecondaryRegion { get; set; } = "";
    public List<DesignComponent> Components { get; set; } = new();
    public List<DataFlow> DataFlows { get; set; } = new();
    public List<DesignDecision> Decisions { get; set; } = new();
    public List<string> Practices { get; set; } = new();
    public List<string> ChangesFromPrevious { get; set; } = new();
    public List<string> AddressedFindings { get; set; } = new();
    public int EstMonthlyCostUsd { get; set; }
    public AgentMeta AgentMeta { get; set; } = new();
}

public sealed class ArchitectAgentInput
{
    public string RequestId { get; set; } = "";
    public int Round { get; set; } = 1;
    public int Iteration { get; set; } = 1;
    public int Version { get; set; } = 1;
    public RequirementsDocument Requirements { get; set; } = new();
    public ArchitectureDesign? PreviousDesign { get; set; }
    public List<WafFinding> WafFindings { get; set; } = new();
    public List<string> ApprovalFeedback { get; set; } = new();
    public List<string> RequiredPractices { get; set; } = new();

    /// <summary>Azure checks (region availability, cost) on the previous design version.</summary>
    public AzureGrounding? PreviousGrounding { get; set; }

    public AgentSettings AgentSettings { get; set; } = new();
}

// --------------------------------------------------------------------------------- WAF review
public sealed class WafFinding
{
    public string Id { get; set; } = "";
    public string Pillar { get; set; } = "";
    public string Severity { get; set; } = "medium";
    public string Title { get; set; } = "";
    public string Recommendation { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string Practice { get; set; } = "";
}

public sealed class PillarScore
{
    public string Pillar { get; set; } = "";
    public int Score { get; set; } = 100;
    public string Summary { get; set; } = "";
    public int FindingsCount { get; set; }
}

public sealed class WafReviewInput
{
    public string RequestId { get; set; } = "";
    public int Iteration { get; set; } = 1;
    public int PassScore { get; set; } = 85;
    public RequirementsDocument Requirements { get; set; } = new();
    public ArchitectureDesign Design { get; set; } = new();
    public AzureGrounding? Grounding { get; set; }
    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class WafReview
{
    public string RequestId { get; set; } = "";
    public int DesignVersion { get; set; } = 1;
    public int Iteration { get; set; } = 1;
    public int OverallScore { get; set; }
    public int PassScore { get; set; } = 85;
    public string Verdict { get; set; } = "needs_revision";
    public string Summary { get; set; } = "";
    public List<PillarScore> PillarScores { get; set; } = new();
    public List<WafFinding> Findings { get; set; } = new();
    public List<string> ResolvedSincePrevious { get; set; } = new();
    public AgentMeta AgentMeta { get; set; } = new();

    [JsonIgnore]
    public bool IsApproved => Verdict == "approved";
}

// --------------------------------------------------------------------------------- approval
public sealed class TraceItem
{
    public string RequirementId { get; set; } = "";
    public bool Satisfied { get; set; }
    public List<string> Components { get; set; } = new();
    public string Note { get; set; } = "";
}

public sealed class ApprovalInput
{
    public string RequestId { get; set; } = "";
    public int Round { get; set; } = 1;
    public RequirementsDocument Requirements { get; set; } = new();
    public ArchitectureDesign Design { get; set; } = new();
    public WafReview FinalReview { get; set; } = new();
    public PolicyCheckResult? PolicyCheck { get; set; }
    public AzureGrounding? Grounding { get; set; }
    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class ApprovalDecision
{
    public int Round { get; set; } = 1;
    public int DesignVersion { get; set; } = 1;
    public bool Approved { get; set; }
    public string Rationale { get; set; } = "";
    public List<TraceItem> Traceability { get; set; } = new();
    public List<string> UnresolvedFindings { get; set; } = new();
    public List<string> Feedback { get; set; } = new();
    public List<string> Conditions { get; set; } = new();

    /// <summary>Mock-mode hint for the Architect: practice keys that close the approval gaps.</summary>
    public List<string> RequiredPractices { get; set; } = new();

    public AgentMeta AgentMeta { get; set; } = new();
}

public sealed class HumanDecision
{
    public bool Approved { get; set; }
    public string Comments { get; set; } = "";
    public string Reviewer { get; set; } = "";
    public string DecidedAt { get; set; } = "";
}

// --------------------------------------------------------------------------------- documentation
public sealed class DocumentationInput
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public RequirementsDocument Requirements { get; set; } = new();
    public ArchitectureDesign Design { get; set; } = new();
    public WafReview FinalReview { get; set; } = new();
    public ApprovalDecision Approval { get; set; } = new();
    public List<IterationSummary> Iterations { get; set; } = new();
    public HumanDecision? HumanDecision { get; set; }
    public AzureGrounding? Grounding { get; set; }
    public PolicyCheckResult? PolicyCheck { get; set; }
    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class ArchitectureDocument
{
    public string Title { get; set; } = "";
    public string Markdown { get; set; } = "";
    public string Mermaid { get; set; } = "";
    public List<string> Sections { get; set; } = new();
    public int WordCount { get; set; }
    public AgentMeta AgentMeta { get; set; } = new();
}

// --------------------------------------------------------------------------------- Azure tool calls
// Results of the (mocked) Azure API calls made by the azure_* activities in the .NET agent worker.

public sealed class AzureToolInput
{
    public string RequestId { get; set; } = "";
    public int Round { get; set; } = 1;
    public ArchitectureDesign Design { get; set; } = new();
    public RequirementsDocument? Requirements { get; set; }

    /// <summary>Demo switch: make the mocked Azure Policy service report a deny violation for this call.</summary>
    public bool SimulatePolicyViolation { get; set; }

    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class RegionServiceCheck
{
    public string ComponentKey { get; set; } = "";
    public string Service { get; set; } = "";
    public string Region { get; set; } = "";
    public bool Available { get; set; } = true;
    public bool ZoneRedundant { get; set; } = true;
    public string Note { get; set; } = "";
}

public sealed class RegionCheckResult
{
    public int DesignVersion { get; set; }
    public string PrimaryRegion { get; set; } = "";
    public string SecondaryRegion { get; set; } = "";
    public bool AllAvailable { get; set; } = true;
    public List<RegionServiceCheck> Checks { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string Source { get; set; } = "";
    public AgentMeta ToolMeta { get; set; } = new();
}

public sealed class CostLineItem
{
    public string ComponentKey { get; set; } = "";
    public string Service { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Region { get; set; } = "";
    public int MonthlyUsd { get; set; }
    public string Note { get; set; } = "";
}

public sealed class CostEstimate
{
    public int DesignVersion { get; set; }
    public string Currency { get; set; } = "USD";
    public int MonthlyTotalUsd { get; set; }
    public List<CostLineItem> LineItems { get; set; } = new();
    public List<string> Assumptions { get; set; } = new();
    public string Source { get; set; } = "";
    public AgentMeta ToolMeta { get; set; } = new();
}

/// <summary>Azure facts about one design version, fed to the WAF reviewer, the next architect iteration and Approval.</summary>
public sealed class AzureGrounding
{
    public int DesignVersion { get; set; }
    public RegionCheckResult? RegionCheck { get; set; }
    public CostEstimate? CostEstimate { get; set; }
}

public sealed class PolicyViolation
{
    public string PolicyName { get; set; } = "";

    /// <summary>deny | audit</summary>
    public string Effect { get; set; } = "audit";

    public string ComponentKey { get; set; } = "";
    public string Message { get; set; } = "";
    public string Remediation { get; set; } = "";

    /// <summary>Well-Architected practice key that resolves the violation (used by the mock Approval and Architect agents).</summary>
    public string Practice { get; set; } = "";

    /// <summary>True when the violation was injected by the demo scenario rather than derived from the design.</summary>
    public bool Simulated { get; set; }
}

public sealed class PolicyCheckResult
{
    public int Round { get; set; } = 1;
    public int DesignVersion { get; set; }
    public bool Compliant { get; set; } = true;
    public string Initiative { get; set; } = "";
    public List<string> EvaluatedPolicies { get; set; } = new();
    public List<PolicyViolation> Violations { get; set; } = new();
    public string Source { get; set; } = "";
    public AgentMeta ToolMeta { get; set; } = new();
}

public sealed class PublishInput
{
    public string RequestId { get; set; } = "";
    public string Title { get; set; } = "";
    public int DesignVersion { get; set; }
    public string Markdown { get; set; } = "";
    public AgentSettings AgentSettings { get; set; } = new();
}

public sealed class PublishResult
{
    public string Url { get; set; } = "";
    public string Container { get; set; } = "";
    public string BlobName { get; set; } = "";
    public long Bytes { get; set; }
    public string ContentSha256 { get; set; } = "";
    public string LocalCopy { get; set; } = "";
    public string PublishedAt { get; set; } = "";
    public string Source { get; set; } = "";
    public AgentMeta ToolMeta { get; set; } = new();
}
