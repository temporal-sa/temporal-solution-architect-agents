using Microsoft.Extensions.Logging;
using SolutionArchitect.Contracts;
using Temporalio.Exceptions;
using Temporalio.Workflows;

namespace SolutionArchitect.Workflows;

/// <summary>
/// The Solution Architect pipeline as a single durable Temporal Workflow:
///
///   Requirements (Python) → [Architect (.NET) → Azure checks ↔ WAF Review (Python)]
///        → Azure Policy + Approval (.NET) → optional human sign-off (Update)
///        → Documentation (.NET) → publish to Azure Storage
///
/// The workflow holds no agent logic - it only orchestrates. Each agent and each Azure tool call is an
/// Activity on its own Task Queue, so agents can be written in different languages, scaled independently and
/// killed at any point: Temporal persists every completed step, retries failed ones and resumes exactly
/// where it left off. Guardrails that must always hold (an Azure Policy deny blocks approval) live here, in
/// code, rather than in a prompt.
/// </summary>
[Workflow]
public class SolutionArchitectureWorkflow
{
    private readonly PipelineState state = new();
    private HumanDecision? pendingDecision;
    private bool awaitingHuman;

    /// <summary>Live state for the demo UI (served from the workflow's in-memory state on the worker).</summary>
    [WorkflowQuery]
    public PipelineState GetState() => state;

    [WorkflowUpdateValidator(nameof(SubmitHumanDecisionAsync))]
    public void ValidateHumanDecision(HumanDecision decision)
    {
        if (!awaitingHuman)
        {
            throw new InvalidOperationException("This run is not waiting for a human decision right now.");
        }
    }

    /// <summary>Human sign-off. Sent as a Temporal Update so the caller gets an acknowledgement back.</summary>
    [WorkflowUpdate]
    public Task<string> SubmitHumanDecisionAsync(HumanDecision decision)
    {
        decision.DecidedAt = Now();
        if (string.IsNullOrWhiteSpace(decision.Reviewer))
        {
            decision.Reviewer = "reviewer";
        }

        pendingDecision = decision;
        return Task.FromResult(decision.Approved
            ? "Approved - documentation will be generated."
            : "Changes requested - the design will be refined in a new round.");
    }

    [WorkflowRun]
    public async Task<ArchitectureResult> RunAsync(ArchitectureRequest request)
    {
        var options = request.Options ?? new RunOptions();
        var agentSettings = options.ToAgentSettings();
        Initialize(request, options);

        try
        {
            // 1) Requirements Agent (Python worker) ------------------------------------------------
            StartStage(StageKeys.Requirements, "Structuring the business input into requirements");
            var requirements = await Workflow.ExecuteActivityAsync<RequirementsDocument>(
                ActivityNames.RequirementsAgent,
                new object?[]
                {
                    new RequirementsAgentInput
                    {
                        RequestId = state.RequestId,
                        Title = request.Title,
                        BusinessInput = request.BusinessInput,
                        AgentSettings = agentSettings,
                    },
                },
                AgentActivityOptions.Python(options, "Requirements Agent: structure business input"));
            state.Artifacts.Requirements = requirements;
            if (string.IsNullOrWhiteSpace(state.Title))
            {
                state.Title = requirements.Title;
            }

            CompleteStage(
                StageKeys.Requirements,
                $"{requirements.Functional.Count} functional + {requirements.NonFunctional.Count} non-functional requirements, {requirements.Tags.Count} architecture signals",
                requirements.AgentMeta);

            // 2-5) Design rounds: Architect ↔ WAF (child workflow) → Approval → optional human -------
            ArchitectureDesign? design = null;
            WafReview? review = null;
            ApprovalDecision? approval = null;
            AzureGrounding? grounding = null;
            PolicyCheckResult? policy = null;
            var carryOver = new List<WafFinding>();
            var feedback = new List<string>();
            var requiredPractices = new List<string>();
            var trigger = "initial";
            var nextVersion = 1;
            var rejected = false;

            for (var round = 1; ; round++)
            {
                state.CurrentRound = round;
                var lastRound = round >= Math.Max(1, options.MaxDesignRounds);

                var loop = await RunDesignRoundAsync(
                    round, nextVersion, trigger, requirements, design, grounding, carryOver, feedback, requiredPractices, options);
                design = loop.FinalDesign;
                review = loop.FinalReview;
                grounding = loop.FinalGrounding ?? grounding;
                nextVersion = design.Version + 1;

                // Azure Policy evaluation (Azure tool call, mocked) feeds the Approval Agent and the policy gate.
                StartStage(StageKeys.Approval, $"Evaluating design v{design.Version} against Azure Policy");
                policy = await Workflow.ExecuteActivityAsync<PolicyCheckResult>(
                    ActivityNames.AzurePolicyCheck,
                    new object?[]
                    {
                        new AzureToolInput
                        {
                            RequestId = state.RequestId,
                            Round = round,
                            Design = design,
                            Requirements = requirements,
                            SimulatePolicyViolation = round <= options.SimulatedPolicyViolationRounds,
                            AgentSettings = agentSettings,
                        },
                    },
                    AgentActivityOptions.AzureTool(options, $"Azure Policy: evaluate design v{design.Version}"));
                state.Artifacts.PolicyChecks.Add(policy);
                var denies = policy.Violations.Where(v => v.Effect == "deny").ToList();
                AddEvent(
                    StageKeys.Approval,
                    policy.Compliant ? "info" : "warning",
                    $"Azure Policy ({policy.Source}) on v{design.Version}: " +
                    (policy.Compliant ? "compliant" : $"{denies.Count} deny violation(s): {string.Join("; ", denies.Select(v => v.PolicyName))}") +
                    $", {policy.Violations.Count - denies.Count} audit finding(s)");

                // Approval Agent (.NET worker)
                SetStage(StageKeys.Approval, StageStatus.Running, $"Verifying design v{design.Version} against requirements, WAF findings and Azure Policy");
                Workflow.CurrentDetails = $"**Approval Agent**: verifying design v{design.Version}";
                approval = await Workflow.ExecuteActivityAsync<ApprovalDecision>(
                    ActivityNames.ApprovalAgent,
                    new object?[]
                    {
                        new ApprovalInput
                        {
                            RequestId = state.RequestId,
                            Round = round,
                            Requirements = requirements,
                            Design = design,
                            FinalReview = review,
                            PolicyCheck = policy,
                            Grounding = grounding,
                            AgentSettings = agentSettings,
                        },
                    },
                    AgentActivityOptions.Dotnet(options, $"Approval Agent: verify design v{design.Version}"));
                state.Artifacts.Approval = approval;
                state.Artifacts.ApprovalHistory.Add(approval);

                // Policy gate: a deterministic guardrail. Whatever the model concluded, a deny blocks approval.
                var policyBlocks = !policy.Compliant;
                var approved = approval.Approved && !policyBlocks;
                if (approval.Approved && policyBlocks)
                {
                    AddEvent(
                        StageKeys.Approval,
                        "warning",
                        $"Policy gate: the Approval Agent approved v{design.Version}, but Azure Policy denies it, so the workflow does not accept the approval");
                }

                if (!approved && !lastRound)
                {
                    CompleteStage(
                        StageKeys.Approval,
                        approval.Approved
                            ? $"Blocked by Azure Policy: {denies.Count} deny violation(s) sent back to the architect"
                            : $"Sent back to the architect: {approval.UnresolvedFindings.Count} blocking finding(s), {approval.Feedback.Count} feedback item(s)" +
                              (policyBlocks ? $", {denies.Count} Azure Policy deny violation(s)" : string.Empty),
                        approval.AgentMeta,
                        "warning");
                    carryOver = review.Findings;
                    feedback = new List<string>(approval.Feedback);
                    requiredPractices = new List<string>(approval.RequiredPractices);
                    foreach (var v in denies)
                    {
                        var line = $"Azure Policy deny - {v.PolicyName}: {v.Message} Remediation: {v.Remediation}";
                        if (!feedback.Any(f => f.Contains(v.PolicyName, StringComparison.Ordinal)))
                        {
                            feedback.Add(line);
                        }

                        if (!string.IsNullOrEmpty(v.Practice) && !requiredPractices.Contains(v.Practice))
                        {
                            requiredPractices.Add(v.Practice);
                        }
                    }

                    trigger = policyBlocks && approval.Approved ? "policy_violation" : "approval_feedback";
                    continue;
                }

                CompleteStage(
                    StageKeys.Approval,
                    approved
                        ? $"Approved design v{design.Version}" + (policy.Violations.Count > 0 ? $" ({policy.Violations.Count} Azure Policy audit finding(s) tracked)" : string.Empty)
                        : $"Could not approve within {round} round(s) - escalating to a human",
                    approval.AgentMeta,
                    approved ? "success" : "warning");

                var needsHuman = options.RequireHumanApproval || !approved;
                if (!needsHuman)
                {
                    break;
                }

                var decision = await WaitForHumanAsync(
                    design,
                    approved
                        ? "Human sign-off is required for this run"
                        : approval.Approved
                            ? "Azure Policy still denies the design after the last design round"
                            : "The Approval Agent could not approve the design within the round budget",
                    options);
                if (decision.Approved)
                {
                    break;
                }

                if (!lastRound)
                {
                    carryOver = review.Findings;
                    feedback = new List<string>
                    {
                        string.IsNullOrWhiteSpace(decision.Comments) ? "Human reviewer requested changes" : decision.Comments,
                    };
                    requiredPractices = new List<string>();
                    trigger = "human_feedback";
                    continue;
                }

                rejected = true;
                break;
            }

            if (rejected)
            {
                SetStage(StageKeys.Documentation, StageStatus.Skipped, "Skipped - the design was not approved");
                return Finish(RunStatus.Rejected, design, review, approval, null, null);
            }

            // 6) Documentation Agent (.NET worker) ------------------------------------------------
            StartStage(StageKeys.Documentation, "Writing the approved architecture document");
            var document = await Workflow.ExecuteActivityAsync<ArchitectureDocument>(
                ActivityNames.DocumentationAgent,
                new object?[]
                {
                    new DocumentationInput
                    {
                        RequestId = state.RequestId,
                        Title = state.Title,
                        Requirements = requirements,
                        Design = design!,
                        FinalReview = review!,
                        Approval = approval!,
                        Iterations = state.Iterations,
                        HumanDecision = state.HumanDecision,
                        Grounding = grounding,
                        PolicyCheck = policy,
                        AgentSettings = agentSettings,
                    },
                },
                AgentActivityOptions.Dotnet(options, "Documentation Agent: write architecture document", startToCloseMinutes: 10));
            state.Artifacts.Document = document;
            AddEvent(
                StageKeys.Documentation,
                "success",
                $"Documentation Agent: {document.Sections.Count} sections, {document.WordCount:N0} words{MetaSuffix(document.AgentMeta)}");

            // 7) Publish the document (Azure tool call, mocked Azure Blob Storage). Idempotent: same blob per version.
            SetStage(StageKeys.Documentation, StageStatus.Running, "Publishing the document to Azure Storage");
            Workflow.CurrentDetails = "**Documentation**: publishing the document to Azure Storage";
            var publication = await Workflow.ExecuteActivityAsync<PublishResult>(
                ActivityNames.AzurePublishDocument,
                new object?[]
                {
                    new PublishInput
                    {
                        RequestId = state.RequestId,
                        Title = state.Title,
                        DesignVersion = design!.Version,
                        Markdown = document.Markdown,
                        AgentSettings = agentSettings,
                    },
                },
                AgentActivityOptions.AzureTool(options, $"Azure Storage: publish architecture document v{design.Version}"));
            state.Artifacts.Publication = publication;
            CompleteStage(
                StageKeys.Documentation,
                $"{document.Sections.Count} sections, {document.WordCount:N0} words, published as {publication.BlobName}",
                null);

            return Finish(RunStatus.Completed, design, review, approval, document, publication);
        }
        catch (Exception ex) when (ex is ActivityFailureException or ChildWorkflowFailureException)
        {
            var stage = state.Stages.FirstOrDefault(s => s.Key == state.CurrentStage);
            if (stage != null)
            {
                stage.Status = StageStatus.Failed;
                stage.Summary = RootMessage(ex);
            }

            state.Status = RunStatus.Failed;
            state.Error = RootMessage(ex);
            state.CompletedAt = Now();
            AddEvent(state.CurrentStage, "error", $"Run failed: {state.Error}");
            Workflow.Logger.LogError(ex, "Solution architecture run failed");
            throw new ApplicationFailureException($"Agent pipeline failed at stage '{state.CurrentStage}': {state.Error}", errorType: "AgentPipelineFailed");
        }
    }

    private async Task<DesignLoopResult> RunDesignRoundAsync(
        int round,
        int startingVersion,
        string trigger,
        RequirementsDocument requirements,
        ArchitectureDesign? previous,
        AzureGrounding? previousGrounding,
        List<WafFinding> carryOver,
        List<string> feedback,
        List<string> requiredPractices,
        RunOptions options)
    {
        var childId = $"{Workflow.Info.WorkflowId}-design-r{round}";
        var roundState = new DesignRoundState
        {
            Round = round,
            ChildWorkflowId = childId,
            Trigger = trigger,
            StartedAt = Now(),
        };
        state.DesignRounds.Add(roundState);

        if (round > 1)
        {
            ResetStage(StageKeys.Approval);
            ResetStage(StageKeys.HumanApproval);
        }

        StartStage(
            StageKeys.DesignReview,
            round == 1
                ? "Architect ↔ WAF Review refinement loop (child workflow)"
                : $"Design round {round} triggered by {trigger.Replace('_', ' ')}");

        var loopInput = new DesignLoopInput
        {
            RequestId = state.RequestId,
            Round = round,
            StartingVersion = startingVersion,
            Requirements = requirements,
            PreviousDesign = previous,
            PreviousGrounding = previousGrounding,
            CarryOverFindings = carryOver,
            ApprovalFeedback = feedback,
            RequiredPractices = requiredPractices,
            Options = options,
        };

        var result = await Workflow.ExecuteChildWorkflowAsync(
            (DesignRefinementWorkflow wf) => wf.RunAsync(loopInput),
            new ChildWorkflowOptions
            {
                Id = childId,
                StaticSummary = $"Design ↔ WAF refinement, round {round}",
            });

        roundState.Status = StageStatus.Completed;
        roundState.Converged = result.Converged;
        roundState.FinalVersion = result.FinalDesign.Version;
        roundState.FinalScore = result.FinalReview.OverallScore;
        roundState.CompletedAt = Now();
        state.Iterations.AddRange(result.Iterations);
        state.Artifacts.LatestDesign = result.FinalDesign;
        state.Artifacts.LatestReview = result.FinalReview;
        state.Artifacts.LatestGrounding = result.FinalGrounding ?? state.Artifacts.LatestGrounding;
        CompleteStage(
            StageKeys.DesignReview,
            $"Round {round}: {result.Iterations.Count} iteration(s), final WAF score {result.FinalReview.OverallScore}/100" +
            (result.Converged ? string.Empty : " (iteration budget exhausted)"),
            null,
            result.Converged ? "success" : "warning");
        return result;
    }

    private async Task<HumanDecision> WaitForHumanAsync(ArchitectureDesign design, string reason, RunOptions options)
    {
        pendingDecision = null;
        awaitingHuman = true;
        state.Status = RunStatus.AwaitingHumanApproval;
        state.AwaitingHumanSince = Now();
        state.HumanApprovalReason = reason;
        var stage = Stage(StageKeys.HumanApproval);
        stage.Status = StageStatus.Waiting;
        stage.Summary = $"Waiting for a decision on design v{design.Version}";
        stage.StartedAt = Now();
        stage.CompletedAt = string.Empty;
        stage.Runs++;
        state.CurrentStage = StageKeys.HumanApproval;
        Workflow.CurrentDetails = $"**Human sign-off**: waiting for a decision on design v{design.Version}";
        AddEvent(
            StageKeys.HumanApproval,
            "info",
            $"{reason}. The workflow is durably waiting for a Temporal Update - no worker is busy while it waits (timeout {options.HumanApprovalTimeoutMinutes} min).");

        var received = await Workflow.WaitConditionAsync(
            () => pendingDecision != null,
            TimeSpan.FromMinutes(Math.Max(1, options.HumanApprovalTimeoutMinutes)));

        awaitingHuman = false;
        state.Status = RunStatus.Running;
        state.AwaitingHumanSince = string.Empty;
        var decision = received && pendingDecision != null
            ? pendingDecision
            : new HumanDecision { Approved = false, Comments = "Timed out waiting for a human decision", Reviewer = "system", DecidedAt = Now() };
        state.HumanDecision = decision;
        CompleteStage(
            StageKeys.HumanApproval,
            decision.Approved
                ? $"Approved by {decision.Reviewer}"
                : $"Changes requested by {decision.Reviewer}" + (string.IsNullOrWhiteSpace(decision.Comments) ? string.Empty : $": {decision.Comments}"),
            null,
            decision.Approved ? "success" : "warning");
        return decision;
    }

    private ArchitectureResult Finish(
        string status,
        ArchitectureDesign? design,
        WafReview? review,
        ApprovalDecision? approval,
        ArchitectureDocument? document,
        PublishResult? publication)
    {
        state.Status = status;
        state.CurrentStage = "done";
        state.CompletedAt = Now();
        Workflow.CurrentDetails = $"**{status}**: {state.Iterations.Count} design iteration(s) across {state.DesignRounds.Count} round(s)";
        AddEvent("done", status == RunStatus.Completed ? "success" : "warning",
            status == RunStatus.Completed
                ? $"Architecture approved and documented after {state.Iterations.Count} design iteration(s)"
                : "Run finished without an approved design");
        return new ArchitectureResult
        {
            RequestId = state.RequestId,
            Title = state.Title,
            Status = status,
            DesignRounds = state.DesignRounds.Count,
            TotalIterations = state.Iterations.Count,
            FinalScore = review?.OverallScore ?? 0,
            Design = design,
            FinalReview = review,
            Approval = approval,
            Document = document,
            Publication = publication,
            HumanDecision = state.HumanDecision,
        };
    }

    private void Initialize(ArchitectureRequest request, RunOptions options)
    {
        state.RequestId = string.IsNullOrWhiteSpace(request.RequestId) ? Workflow.Info.WorkflowId : request.RequestId;
        state.Title = request.Title;
        state.ScenarioId = request.ScenarioId;
        state.SampleId = request.SampleId;
        state.Options = options;
        state.StartedAt = Now();
        state.Stages = new List<StageState>
        {
            new() { Key = StageKeys.Requirements, Name = "Requirements Agent", Language = "python", TaskQueue = TaskQueues.PythonAgents },
            new() { Key = StageKeys.DesignReview, Name = "Architect ↔ WAF Review", Language = "dotnet+python", TaskQueue = $"{TaskQueues.DotnetAgents} + {TaskQueues.PythonAgents}" },
            new() { Key = StageKeys.Approval, Name = "Approval Agent", Language = "dotnet", TaskQueue = TaskQueues.DotnetAgents },
            new()
            {
                Key = StageKeys.HumanApproval,
                Name = "Human sign-off",
                Language = "human",
                TaskQueue = "Temporal Update",
                Status = options.RequireHumanApproval ? StageStatus.Pending : StageStatus.Skipped,
                Summary = options.RequireHumanApproval ? "Required for this run" : "Not required (used for escalation)",
            },
            new() { Key = StageKeys.Documentation, Name = "Documentation Agent", Language = "dotnet", TaskQueue = TaskQueues.DotnetAgents },
        };
        AddEvent(
            StageKeys.Requirements,
            "info",
            $"Run started with WAF pass score {options.WafPassScore}, up to {options.MaxIterationsPerRound} iterations per round and {options.MaxDesignRounds} design round(s)" +
            (options.Failures.Count > 0 ? $", plus {options.Failures.Count} injected failure(s)" : string.Empty) +
            (options.SimulatedPolicyViolationRounds > 0 ? $", and a simulated Azure Policy deny in the first {options.SimulatedPolicyViolationRounds} round(s)" : string.Empty));
    }

    private StageState Stage(string key) => state.Stages.First(s => s.Key == key);

    private void StartStage(string key, string summary)
    {
        var stage = Stage(key);
        stage.Status = StageStatus.Running;
        stage.Summary = summary;
        stage.StartedAt = Now();
        stage.CompletedAt = string.Empty;
        stage.Runs++;
        state.CurrentStage = key;
        Workflow.CurrentDetails = $"**{stage.Name}**: {summary}";
        AddEvent(key, "info", $"{stage.Name} started" + (stage.Runs > 1 ? $" (run {stage.Runs})" : string.Empty));
    }

    private void CompleteStage(string key, string summary, AgentMeta? meta, string kind = "success")
    {
        var stage = Stage(key);
        stage.Status = StageStatus.Completed;
        stage.Summary = summary;
        stage.CompletedAt = Now();
        AddEvent(key, kind, $"{stage.Name}: {summary}{MetaSuffix(meta)}");
    }

    private void SetStage(string key, string status, string summary)
    {
        var stage = Stage(key);
        stage.Status = status;
        stage.Summary = summary;
    }

    private void ResetStage(string key)
    {
        var stage = Stage(key);
        if (stage.Status == StageStatus.Skipped)
        {
            return;
        }

        stage.Status = StageStatus.Pending;
        stage.CompletedAt = string.Empty;
    }

    private void AddEvent(string stage, string kind, string message) =>
        state.Events.Add(new TimelineEvent { At = Now(), Stage = stage, Kind = kind, Message = message, Source = "workflow" });

    private static string MetaSuffix(AgentMeta? meta)
    {
        if (meta == null)
        {
            return string.Empty;
        }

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

    private static string RootMessage(Exception ex)
    {
        var current = ex;
        while (current.InnerException != null)
        {
            current = current.InnerException;
        }

        return current.Message;
    }

    private static string Now() => Workflow.UtcNow.ToString("O");
}
