using Microsoft.Extensions.Logging;
using SolutionArchitect.Contracts;
using Temporalio.Workflows;

namespace SolutionArchitect.Workflows;

/// <summary>
/// One design round: the Architect ↔ WAF Review refinement loop, run as a child workflow.
///
/// Azure Architect Agent (.NET) produces design vN → Azure tool calls (region availability and pricing, in
/// parallel) ground it in facts → WAF Review Agent (Python) scores it → repeat until the review passes or the
/// iteration budget is spent. Every completed agent and tool call is recorded in this workflow's event
/// history, so a crash at iteration 3 never re-runs iterations 1 and 2.
/// </summary>
[Workflow]
public class DesignRefinementWorkflow
{
    private readonly DesignLoopState state = new();

    [WorkflowQuery]
    public DesignLoopState GetState() => state;

    [WorkflowRun]
    public async Task<DesignLoopResult> RunAsync(DesignLoopInput input)
    {
        var options = input.Options ?? new RunOptions();
        var agentSettings = options.ToAgentSettings();
        state.Round = input.Round;
        state.StartedAt = Now();
        AddEvent(NodeKeys.Architect, "info", input.PreviousDesign == null
            ? $"Design round {input.Round} started"
            : $"Design round {input.Round} started to address {Describe(input)}");

        var design = input.PreviousDesign;
        var grounding = input.PreviousGrounding;
        var findings = input.CarryOverFindings ?? new List<WafFinding>();
        WafReview? review = null;
        var converged = false;

        for (var i = 1; i <= Math.Max(1, options.MaxIterationsPerRound); i++)
        {
            var version = input.StartingVersion + i - 1;
            var iteration = new IterationSummary
            {
                Round = input.Round,
                Iteration = i,
                Version = version,
                Status = "architect_running",
                StartedAt = Now(),
            };
            state.Iterations.Add(iteration);
            state.CurrentVersion = version;
            state.CurrentStep = NodeKeys.Architect;
            Workflow.CurrentDetails = $"Round {input.Round}: Azure Architect Agent producing design v{version}";

            // 1) Azure Architect Agent (.NET worker)
            design = await Workflow.ExecuteActivityAsync<ArchitectureDesign>(
                ActivityNames.ArchitectAgent,
                new object?[]
                {
                    new ArchitectAgentInput
                    {
                        RequestId = input.RequestId,
                        Round = input.Round,
                        Iteration = i,
                        Version = version,
                        Requirements = input.Requirements,
                        PreviousDesign = design,
                        PreviousGrounding = grounding,
                        WafFindings = findings,
                        ApprovalFeedback = i == 1 ? input.ApprovalFeedback : new List<string>(),
                        RequiredPractices = i == 1 ? input.RequiredPractices : new List<string>(),
                        AgentSettings = agentSettings,
                    },
                },
                AgentActivityOptions.Dotnet(options, $"Azure Architect Agent: design v{version} (round {input.Round})"));

            iteration.ArchitectMeta = design.AgentMeta;
            iteration.ComponentsCount = design.Components.Count;
            iteration.EstMonthlyCostUsd = design.EstMonthlyCostUsd;
            iteration.DesignSummary = design.Summary;
            iteration.Changes = design.ChangesFromPrevious;
            iteration.AddressedFindings = design.AddressedFindings;
            iteration.Status = "azure_checks";
            state.Designs.Add(design);
            AddEvent(NodeKeys.Architect, "success",
                $"Design v{version}: {design.Components.Count} components" +
                (design.AddressedFindings.Count > 0 ? $", addressed {design.AddressedFindings.Count} finding(s)" : string.Empty) +
                MetaSuffix(design.AgentMeta));
            Workflow.CurrentDetails = $"Round {input.Round}: checking design v{version} against Azure (regions, pricing)";

            // 2) Azure tool calls (.NET worker, mocked Azure APIs), in parallel. Each is its own Activity, so a
            //    throttled API is retried on its own without re-running the model call above.
            var toolInput = new AzureToolInput
            {
                RequestId = input.RequestId,
                Round = input.Round,
                Design = design,
                Requirements = input.Requirements,
                AgentSettings = agentSettings,
            };
            var regionTask = Workflow.ExecuteActivityAsync<RegionCheckResult>(
                ActivityNames.AzureRegionCheck,
                new object?[] { toolInput },
                AgentActivityOptions.AzureTool(options, $"Azure: region & SKU availability for design v{version}"));
            var costTask = Workflow.ExecuteActivityAsync<CostEstimate>(
                ActivityNames.AzureCostEstimate,
                new object?[] { toolInput },
                AgentActivityOptions.AzureTool(options, $"Azure: cost estimate for design v{version}"));
            await Workflow.WhenAllAsync(regionTask, costTask);
            var regionCheck = await regionTask;
            var costEstimate = await costTask;
            grounding = new AzureGrounding { DesignVersion = version, RegionCheck = regionCheck, CostEstimate = costEstimate };
            state.Groundings.Add(grounding);
            iteration.EstMonthlyCostUsd = costEstimate.MonthlyTotalUsd;
            iteration.AzureWarnings = regionCheck.Warnings.Count;
            iteration.AzureSummary = AzureSummary(design, regionCheck, costEstimate);
            iteration.Status = "waf_running";
            state.CurrentStep = NodeKeys.WafReview;
            AddEvent(NodeKeys.Architect, iteration.AzureWarnings > 0 ? "warning" : "info",
                $"Azure checks for v{version} ({regionCheck.Source}): {iteration.AzureSummary}");
            Workflow.CurrentDetails = $"Round {input.Round}: WAF Review Agent reviewing design v{version}";

            // 2) WAF Review Agent (Python worker)
            review = await Workflow.ExecuteActivityAsync<WafReview>(
                ActivityNames.WafReviewAgent,
                new object?[]
                {
                    new WafReviewInput
                    {
                        RequestId = input.RequestId,
                        Iteration = version,
                        PassScore = options.WafPassScore,
                        Requirements = input.Requirements,
                        Design = design,
                        Grounding = grounding,
                        AgentSettings = agentSettings,
                    },
                },
                AgentActivityOptions.Python(options, $"WAF Review Agent: review design v{version}"));

            iteration.WafMeta = review.AgentMeta;
            iteration.Score = review.OverallScore;
            iteration.Verdict = review.Verdict;
            iteration.HighFindings = review.Findings.Count(f => f.Severity == "high");
            iteration.MediumFindings = review.Findings.Count(f => f.Severity == "medium");
            iteration.LowFindings = review.Findings.Count(f => f.Severity == "low");
            iteration.Status = "completed";
            iteration.CompletedAt = Now();
            state.Reviews.Add(review);
            AddEvent(NodeKeys.WafReview, review.IsApproved ? "success" : "warning",
                $"WAF review of v{version}: score {review.OverallScore}/{review.PassScore}, " +
                $"{iteration.HighFindings} high / {iteration.MediumFindings} medium / {iteration.LowFindings} low → " +
                (review.IsApproved ? "passed" : "needs revision") + MetaSuffix(review.AgentMeta));

            if (review.IsApproved)
            {
                converged = true;
                break;
            }

            findings = review.Findings;
        }

        state.Converged = converged;
        state.Status = StageStatus.Completed;
        state.CurrentStep = "done";
        state.CompletedAt = Now();
        if (!converged)
        {
            AddEvent(NodeKeys.WafReview, "warning",
                $"Iteration budget ({options.MaxIterationsPerRound}) used without passing review - handing the best design to Approval");
            Workflow.Logger.LogWarning("Design round {Round} did not converge", input.Round);
        }

        return new DesignLoopResult
        {
            Round = input.Round,
            Converged = converged,
            FinalDesign = design!,
            FinalReview = review!,
            FinalGrounding = grounding,
            Iterations = state.Iterations,
        };
    }

    private static string AzureSummary(ArchitectureDesign design, RegionCheckResult region, CostEstimate cost)
    {
        var parts = new List<string> { $"≈ ${cost.MonthlyTotalUsd:N0}/month" };
        if (design.EstMonthlyCostUsd > 0 && cost.MonthlyTotalUsd > 0)
        {
            var delta = (design.EstMonthlyCostUsd - cost.MonthlyTotalUsd) * 100 / cost.MonthlyTotalUsd;
            if (Math.Abs(delta) >= 25)
            {
                parts.Add($"architect estimated ${design.EstMonthlyCostUsd:N0} ({(delta > 0 ? "+" : string.Empty)}{delta}%)");
            }
        }

        var unavailable = region.Checks.Count(c => !c.Available);
        parts.Add(region.Warnings.Count == 0
            ? "all services available in the chosen region(s)"
            : $"{region.Warnings.Count} region warning(s)" + (unavailable > 0 ? $", {unavailable} unavailable service(s)" : string.Empty));
        return string.Join("; ", parts);
    }

    private static string Describe(DesignLoopInput input)
    {
        var parts = new List<string>();
        if (input.ApprovalFeedback.Count > 0)
        {
            parts.Add($"{input.ApprovalFeedback.Count} reviewer feedback item(s)");
        }

        if (input.CarryOverFindings.Count > 0)
        {
            parts.Add($"{input.CarryOverFindings.Count} open WAF finding(s)");
        }

        return parts.Count == 0 ? "reviewer feedback" : string.Join(" and ", parts);
    }

    private static string MetaSuffix(AgentMeta meta)
    {
        var bits = new List<string>();
        if (meta.Attempt > 1)
        {
            bits.Add($"attempt {meta.Attempt}");
        }

        if (meta.ResumedFromCheckpoint)
        {
            bits.Add("resumed from checkpoint");
        }

        return bits.Count == 0 ? string.Empty : $" ({string.Join(", ", bits)})";
    }

    private static string Now() => Workflow.UtcNow.ToString("O");

    private void AddEvent(string stage, string kind, string message) =>
        state.Events.Add(new TimelineEvent { At = Now(), Stage = stage, Kind = kind, Message = message, Source = "workflow" });
}
