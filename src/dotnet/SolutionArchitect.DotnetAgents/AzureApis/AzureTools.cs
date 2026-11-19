using SolutionArchitect.Contracts;
using SolutionArchitect.DotnetAgents.Agents;
using SolutionArchitect.DotnetAgents.Llm;
using Temporalio.Activities;
using Temporalio.Exceptions;

namespace SolutionArchitect.DotnetAgents.AzureApis;

/// <summary>
/// The agents' Azure "tools", each one a separate Temporal Activity. Keeping tool calls out of the agent
/// Activities means a throttled or failing Azure API is retried on its own, with its own timeout and retry
/// policy, without re-running (and re-paying for) the model call that came before it. Each call also shows
/// up as its own event in the Temporal UI.
/// </summary>
public sealed class AzureTools
{
    private readonly IAzureCloud cloud;
    private readonly LlmSettings llm;
    private readonly string identity;

    public AzureTools(IAzureCloud cloud, LlmSettings llm, string identity)
    {
        this.cloud = cloud;
        this.llm = llm;
        this.identity = identity;
    }

    [Activity(ActivityNames.AzureRegionCheck)]
    public async Task<RegionCheckResult> CheckRegionsAsync(AzureToolInput input)
    {
        var run = await StartAsync(
            "azure_region", ActivityNames.AzureRegionCheck, input.AgentSettings, $"Checking region and SKU availability for design v{input.Design.Version}");
        var result = await cloud.CheckRegionAvailabilityAsync(input.Design, input.Requirements, run.CancellationToken);
        result.ToolMeta = Meta(run);
        Done(run, result.Warnings.Count == 0
            ? $"design v{input.Design.Version}: {result.Checks.Count} service/region checks passed"
            : $"design v{input.Design.Version}: {result.Warnings.Count} warning(s), {result.Checks.Count(c => !c.Available)} unavailable", result.Warnings.Count == 0);
        return result;
    }

    [Activity(ActivityNames.AzureCostEstimate)]
    public async Task<CostEstimate> EstimateCostAsync(AzureToolInput input)
    {
        var run = await StartAsync(
            "azure_cost", ActivityNames.AzureCostEstimate, input.AgentSettings, $"Pricing {input.Design.Components.Count} services for design v{input.Design.Version}");
        var result = await cloud.EstimateCostAsync(input.Design, input.Requirements, run.CancellationToken);
        result.ToolMeta = Meta(run);
        Done(run, $"design v{input.Design.Version}: ≈ ${result.MonthlyTotalUsd:N0}/month across {result.LineItems.Count} line items", true);
        return result;
    }

    [Activity(ActivityNames.AzurePolicyCheck)]
    public async Task<PolicyCheckResult> CheckPolicyAsync(AzureToolInput input)
    {
        var run = await StartAsync(
            "azure_policy", ActivityNames.AzurePolicyCheck, input.AgentSettings, $"Evaluating the policy initiative against design v{input.Design.Version}");
        var result = await cloud.EvaluatePolicyAsync(input.Design, input.Requirements, input.Round, input.SimulatePolicyViolation, run.CancellationToken);
        result.ToolMeta = Meta(run);
        var deny = result.Violations.Count(v => v.Effect == "deny");
        var audit = result.Violations.Count - deny;
        Done(run, $"design v{input.Design.Version}: {(result.Compliant ? "compliant" : "NON-COMPLIANT")} ({deny} deny, {audit} audit)", result.Compliant);
        return result;
    }

    [Activity(ActivityNames.AzurePublishDocument)]
    public async Task<PublishResult> PublishAsync(PublishInput input)
    {
        var run = await StartAsync(
            "azure_publish", ActivityNames.AzurePublishDocument, input.AgentSettings, $"Uploading the architecture document for design v{input.DesignVersion}");
        var result = await cloud.PublishDocumentAsync(input, run.CancellationToken);
        result.ToolMeta = Meta(run);
        Done(run, $"{result.Bytes:N0} bytes → {result.Url}" + (string.IsNullOrEmpty(result.LocalCopy) ? string.Empty : $" (local copy {result.LocalCopy})"), true);
        return result;
    }

    // ------------------------------------------------------------------------------------ helpers
    private async Task<AgentRun> StartAsync(string tool, string activity, AgentSettings? settings, string phase)
    {
        var run = new AgentRun(tool, ActivityNames.DisplayName(activity), settings, llm, identity);
        ConsoleLog.Info($"▶ {run.DisplayName} · attempt {run.Attempt}");
        if (cloud is MockAzureCloud)
        {
            // Simulated API latency; heartbeats while "waiting" so a killed worker is noticed quickly.
            await run.ThinkAsync(phase, 1, 2, MockAzureCloud.LatencySeconds(activity));
        }

        if (run.Failure("throttled") != null)
        {
            ConsoleLog.Error($"✖ {run.DisplayName} · attempt {run.Attempt} · HTTP 429 from Azure (chaos)");
            throw new ApplicationFailureException(
                $"Azure Resource Manager returned HTTP 429 Too Many Requests (subscription read quota exhausted; simulated by demo chaos settings, attempt {run.Attempt})",
                errorType: "AzureThrottledError");
        }

        if (run.Failure("unavailable") != null)
        {
            ConsoleLog.Error($"✖ {run.DisplayName} · attempt {run.Attempt} · HTTP 503 from Azure (chaos)");
            throw new ApplicationFailureException(
                $"Azure returned HTTP 503 Service Unavailable (simulated by demo chaos settings, attempt {run.Attempt})",
                errorType: "AzureServiceUnavailableError");
        }

        run.Heartbeat(phase, 2, 2);
        return run;
    }

    private AgentMeta Meta(AgentRun run)
    {
        var meta = run.Meta();
        meta.Provider = cloud.Source;
        meta.Model = string.Empty;
        meta.InputTokens = 0;
        meta.OutputTokens = 0;
        meta.EstCostMicroUsd = 0;
        return meta;
    }

    private static void Done(AgentRun run, string message, bool ok)
    {
        if (ok)
        {
            ConsoleLog.Ok($"✔ {run.DisplayName} · {message}");
        }
        else
        {
            ConsoleLog.Warn($"⚠ {run.DisplayName} · {message}");
        }
    }
}
