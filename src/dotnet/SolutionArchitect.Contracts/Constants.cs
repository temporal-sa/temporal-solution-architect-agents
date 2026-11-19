namespace SolutionArchitect.Contracts;

/// <summary>Task Queues: one per worker fleet. Workers can be scaled or killed independently.</summary>
public static class TaskQueues
{
    /// <summary>.NET worker hosting the orchestration Workflows (no agent code).</summary>
    public const string Orchestrator = "sa-orchestrator";

    /// <summary>.NET worker hosting the Architect, Approval and Documentation agents.</summary>
    public const string DotnetAgents = "sa-dotnet-agents";

    /// <summary>Python worker hosting the Requirements and WAF Review agents.</summary>
    public const string PythonAgents = "sa-python-agents";
}

/// <summary>
/// Activity type names. Agents are invoked by name so the Workflow does not care which language
/// implements them - the Python worker registers "requirements_agent" and "waf_review_agent".
/// </summary>
public static class ActivityNames
{
    public const string RequirementsAgent = "requirements_agent";
    public const string ArchitectAgent = "architect_agent";
    public const string WafReviewAgent = "waf_review_agent";
    public const string ApprovalAgent = "approval_agent";
    public const string DocumentationAgent = "documentation_agent";

    // Azure tool calls (mocked Azure APIs, hosted by the .NET agent worker)
    public const string AzureRegionCheck = "azure_region_check";
    public const string AzureCostEstimate = "azure_cost_estimate";
    public const string AzurePolicyCheck = "azure_policy_check";
    public const string AzurePublishDocument = "azure_publish_document";

    public static bool IsAzureTool(string activityType) => activityType.StartsWith("azure_", StringComparison.Ordinal);

    public static string DisplayName(string activityType) => activityType switch
    {
        RequirementsAgent => "Requirements Agent",
        ArchitectAgent => "Azure Architect Agent",
        WafReviewAgent => "WAF Review Agent",
        ApprovalAgent => "Approval Agent",
        DocumentationAgent => "Documentation Agent",
        AzureRegionCheck => "Azure region & SKU availability (mock)",
        AzureCostEstimate => "Azure cost estimate (mock)",
        AzurePolicyCheck => "Azure Policy evaluation (mock)",
        AzurePublishDocument => "Publish document to Azure Storage (mock)",
        _ => activityType,
    };

    public static string NodeKey(string activityType) => activityType switch
    {
        RequirementsAgent => StageKeys.Requirements,
        ArchitectAgent => NodeKeys.Architect,
        WafReviewAgent => NodeKeys.WafReview,
        ApprovalAgent => StageKeys.Approval,
        DocumentationAgent => StageKeys.Documentation,
        AzureRegionCheck or AzureCostEstimate => NodeKeys.Architect,
        AzurePolicyCheck => StageKeys.Approval,
        AzurePublishDocument => StageKeys.Documentation,
        _ => activityType,
    };

    public static string ForNode(string nodeKey) => nodeKey switch
    {
        StageKeys.Requirements => RequirementsAgent,
        NodeKeys.Architect => ArchitectAgent,
        NodeKeys.WafReview => WafReviewAgent,
        StageKeys.Approval => ApprovalAgent,
        StageKeys.Documentation => DocumentationAgent,
        _ => nodeKey,
    };
}

/// <summary>Stages tracked by the parent Workflow.</summary>
public static class StageKeys
{
    public const string Requirements = "requirements";
    public const string DesignReview = "design_review";
    public const string Approval = "approval";
    public const string HumanApproval = "human_approval";
    public const string Documentation = "documentation";
}

/// <summary>Nodes drawn by the UI (the design_review stage expands into two nodes).</summary>
public static class NodeKeys
{
    public const string Architect = "architect";
    public const string WafReview = "waf_review";
}

public static class RunStatus
{
    public const string Running = "running";
    public const string AwaitingHumanApproval = "awaiting_human_approval";
    public const string Completed = "completed";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
}

public static class StageStatus
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Waiting = "waiting";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

public static class WorkerNames
{
    public const string Orchestrator = "orchestrator";
    public const string DotnetAgents = "dotnet-agents";
    public const string PythonAgents = "python-agents";

    public static string ForActivity(string activityType) => activityType switch
    {
        ActivityNames.RequirementsAgent or ActivityNames.WafReviewAgent => PythonAgents,
        _ => DotnetAgents,
    };
}
