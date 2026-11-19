using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SolutionArchitect.Contracts;
using SolutionArchitect.Workflows;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Failure = Temporalio.Api.Failure.V1.Failure;
using ProtoTaskQueue = Temporalio.Api.TaskQueue.V1.TaskQueue;
using ProtoWorkflowExecution = Temporalio.Api.Common.V1.WorkflowExecution;

namespace SolutionArchitect.Web.Services;

/// <summary>Settings for links into the Temporal UI.</summary>
public sealed class DemoOptions
{
    public string TemporalUiUrl { get; init; } = "http://localhost:8233";
    public string Namespace { get; init; } = "default";
    public string Address { get; init; } = "localhost:7233";

    public string WorkflowUrl(string workflowId, string? runId)
    {
        var baseUrl = $"{TemporalUiUrl.TrimEnd('/')}/namespaces/{Uri.EscapeDataString(Namespace)}/workflows";
        if (string.IsNullOrEmpty(runId))
        {
            var query = Uri.EscapeDataString("WorkflowId=\"" + workflowId + "\"");
            return $"{baseUrl}?query={query}";
        }

        return $"{baseUrl}/{Uri.EscapeDataString(workflowId)}/{runId}/history";
    }

    public string TaskQueueUrl(string taskQueue) =>
        $"{TemporalUiUrl.TrimEnd('/')}/namespaces/{Uri.EscapeDataString(Namespace)}/task-queues/{Uri.EscapeDataString(taskQueue)}";
}

/// <summary>
/// Builds the live view of each run for the UI from three Temporal sources:
/// <list type="number">
/// <item>Workflow <b>Query</b> (GetState) - the pipeline as the workflow sees it (needs a workflow worker).</item>
/// <item><b>DescribeWorkflowExecution</b> - pending activities, attempt numbers, last failure, heartbeat details
/// (served by the Temporal Service itself, so it keeps working while workers are down).</item>
/// <item>Worker supervisor events - process kills and restarts.</item>
/// </list>
/// It also fires the scenario "chaos" actions (kill worker X while agent Y is running).
/// </summary>
public sealed class RunMonitor : BackgroundService
{
    private static readonly string[] NodeOrder =
    {
        StageKeys.Requirements, NodeKeys.Architect, NodeKeys.WafReview, StageKeys.Approval, StageKeys.HumanApproval, StageKeys.Documentation,
    };

    private readonly ITemporalClient client;
    private readonly WorkerSupervisor supervisor;
    private readonly DemoOptions demo;
    private readonly ILogger<RunMonitor> logger;
    private readonly ConcurrentDictionary<string, TrackedRun> runs = new();
    private readonly ConcurrentDictionary<string, List<PollerView>> pollers = new();
    private DateTime lastPollerRefresh = DateTime.MinValue;

    public RunMonitor(ITemporalClient client, WorkerSupervisor supervisor, DemoOptions demo, ILogger<RunMonitor> logger)
    {
        this.client = client;
        this.supervisor = supervisor;
        this.demo = demo;
        this.logger = logger;
    }

    public void Track(string workflowId, string title, string scenarioId, List<ChaosAction> chaos)
    {
        var run = runs.GetOrAdd(workflowId, id => new TrackedRun(id));
        run.Title = title;
        run.ScenarioId = scenarioId;
        run.Chaos = chaos;
        run.LastViewedUtc = DateTime.UtcNow;
    }

    public string? KnownTitle(string workflowId) => runs.TryGetValue(workflowId, out var r) && !string.IsNullOrEmpty(r.Title) ? r.Title : null;

    public string? KnownScenario(string workflowId) => runs.TryGetValue(workflowId, out var r) && !string.IsNullOrEmpty(r.ScenarioId) ? r.ScenarioId : null;

    public List<PollerView> Pollers(string taskQueue) => pollers.TryGetValue(taskQueue, out var list) ? list : new List<PollerView>();

    public async Task<RunView?> GetViewAsync(string workflowId, CancellationToken ct)
    {
        var run = runs.GetOrAdd(workflowId, id => new TrackedRun(id));
        run.LastViewedUtc = DateTime.UtcNow;
        if (run.View == null)
        {
            await RefreshAsync(run, ct);
        }

        return run.View;
    }

    public RunArtifactsView? GetArtifacts(string workflowId)
    {
        if (!runs.TryGetValue(workflowId, out var run))
        {
            return null;
        }

        lock (run.Sync)
        {
            var state = run.State;
            var children = run.Children.Values.OrderBy(c => c.State?.Round ?? 0).ToList();
            var designs = children.SelectMany(c => c.State?.Designs ?? new List<ArchitectureDesign>())
                .GroupBy(d => d.Version).Select(g => g.Last()).OrderBy(d => d.Version).ToList();
            var reviews = children.SelectMany(c => c.State?.Reviews ?? new List<WafReview>())
                .GroupBy(r => r.DesignVersion).Select(g => g.Last()).OrderBy(r => r.DesignVersion).ToList();
            if (designs.Count == 0 && state?.Artifacts.LatestDesign != null)
            {
                designs.Add(state.Artifacts.LatestDesign);
            }

            if (reviews.Count == 0 && state?.Artifacts.LatestReview != null)
            {
                reviews.Add(state.Artifacts.LatestReview);
            }

            var groundings = children.SelectMany(c => c.State?.Groundings ?? new List<AzureGrounding>())
                .GroupBy(g => g.DesignVersion).Select(g => g.Last()).OrderBy(g => g.DesignVersion).ToList();
            if (groundings.Count == 0 && state?.Artifacts.LatestGrounding != null)
            {
                groundings.Add(state.Artifacts.LatestGrounding);
            }

            return new RunArtifactsView
            {
                Requirements = state?.Artifacts.Requirements,
                Designs = designs,
                Reviews = reviews,
                Approvals = state?.Artifacts.ApprovalHistory ?? new List<ApprovalDecision>(),
                Document = state?.Artifacts.Document,
                HumanDecision = state?.HumanDecision,
                Groundings = groundings,
                PolicyChecks = state?.Artifacts.PolicyChecks ?? new List<PolicyCheckResult>(),
                Publication = state?.Artifacts.Publication,
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var due = runs.Values.Where(r => r.NeedsRefresh(now)).ToList();
                await Task.WhenAll(due.Select(r => RefreshAsync(r, stoppingToken)));
                if (now - lastPollerRefresh > TimeSpan.FromSeconds(3))
                {
                    lastPollerRefresh = now;
                    await RefreshPollersAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug(ex, "Monitor loop error");
            }

            try
            {
                await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // ===================================================================================== refresh
    private async Task RefreshAsync(TrackedRun run, CancellationToken ct)
    {
        if (!await run.Refreshing.WaitAsync(0, ct))
        {
            return;
        }

        try
        {
            var now = DateTime.UtcNow;
            run.LastRefreshUtc = now;

            // 1) Describe (served by the Temporal Service - works even when every worker is down)
            DescribeWorkflowExecutionResponse description;
            try
            {
                description = await DescribeAsync(run.WorkflowId, ct);
                run.ConnectionError = string.Empty;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                run.ConnectionError = Short(ex.Message);
                lock (run.Sync)
                {
                    run.View = BuildView(run, new List<PendingActivityView>(), now);
                }

                return;
            }

            var info = description.WorkflowExecutionInfo;
            run.RunId = info.Execution?.RunId ?? run.RunId;
            run.TemporalStatus = info.Status.ToString();
            run.StartTime = info.StartTime?.ToDateTime();
            run.CloseTime = info.CloseTime?.ToDateTime();
            run.Closed = info.Status != WorkflowExecutionStatus.Running;

            var pending = description.PendingActivities.Select(p => ToView(run.WorkflowId, p, now)).ToList();

            // 2) Query the parent workflow
            var queriesWorking = run.FinalStateCaptured || run.StateSource == "live";
            if (!run.FinalStateCaptured && run.QueryBackoffUntil <= now)
            {
                queriesWorking = false;
                try
                {
                    var handle = client.GetWorkflowHandle<SolutionArchitectureWorkflow>(run.WorkflowId);
                    var state = await handle.QueryAsync(wf => wf.GetState(), QueryOptions(ct));
                    lock (run.Sync)
                    {
                        run.State = state;
                    }

                    run.StateSource = "live";
                    run.StateError = string.Empty;
                    run.QueryFailures = 0;
                    queriesWorking = true;
                    if (run.Closed)
                    {
                        run.FinalStateCaptured = true;
                    }

                    if (run.QueryUnavailableSince != null)
                    {
                        AddInfra(run, state.CurrentStage, "success",
                            "Workflow query is answering again: the orchestrator worker is back and rebuilt the workflow state by replaying its event history");
                        run.QueryUnavailableSince = null;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    run.QueryFailures++;
                    run.StateSource = run.State == null ? "none" : "cached";
                    run.StateError = Short(ex.Message);
                    run.QueryBackoffUntil = now.AddSeconds(Math.Min(4, run.QueryFailures));
                    if (run.QueryUnavailableSince == null && !run.Closed)
                    {
                        run.QueryUnavailableSince = now;
                        AddInfra(run, run.State?.CurrentStage ?? string.Empty, "warning",
                            "Live workflow query unavailable - no orchestrator worker is polling. Progress is safe in Temporal's event history; showing the last known state.");
                    }
                }
            }

            // 3) Child workflows (one per design round)
            var childIds = new List<string>();
            lock (run.Sync)
            {
                if (run.State != null)
                {
                    childIds.AddRange(run.State.DesignRounds.Select(r => r.ChildWorkflowId));
                }
            }

            childIds.AddRange(description.PendingChildren.Select(c => c.WorkflowId));
            foreach (var childId in childIds.Distinct())
            {
                var child = run.Children.GetOrAdd(childId, id => new TrackedChild(id));
                if (child.Final)
                {
                    continue;
                }

                try
                {
                    var childDescription = await DescribeAsync(childId, ct);
                    child.RunId = childDescription.WorkflowExecutionInfo.Execution?.RunId ?? child.RunId;
                    var childClosed = childDescription.WorkflowExecutionInfo.Status != WorkflowExecutionStatus.Running;
                    pending.AddRange(childDescription.PendingActivities.Select(p => ToView(childId, p, now)));
                    // Child queries are served by the same orchestrator worker: skip them while it is down.
                    if (queriesWorking && child.QueryBackoffUntil <= now)
                    {
                        try
                        {
                            var childState = await client.GetWorkflowHandle<DesignRefinementWorkflow>(childId)
                                .QueryAsync(wf => wf.GetState(), QueryOptions(ct));
                            lock (run.Sync)
                            {
                                child.State = childState;
                            }

                            child.QueryFailures = 0;
                            child.Final = childClosed && childState.Status == StageStatus.Completed;
                        }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            child.QueryFailures++;
                            child.QueryBackoffUntil = now.AddSeconds(Math.Min(4, child.QueryFailures));
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Describe child {ChildId} failed", childId);
                }
            }

            // 4) Turn attempt changes into timeline events, 5) fire chaos, 6) build the view
            TrackAttempts(run, pending);
            FireChaos(run, pending, now);
            lock (run.Sync)
            {
                run.View = BuildView(run, pending, now);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Refreshing {WorkflowId} failed", run.WorkflowId);
        }
        finally
        {
            run.Refreshing.Release();
        }
    }

    private Task<DescribeWorkflowExecutionResponse> DescribeAsync(string workflowId, CancellationToken ct) =>
        client.Connection.WorkflowService.DescribeWorkflowExecutionAsync(
            new DescribeWorkflowExecutionRequest
            {
                Namespace = demo.Namespace,
                Execution = new ProtoWorkflowExecution { WorkflowId = workflowId },
            },
            new RpcOptions { Timeout = TimeSpan.FromSeconds(5), CancellationToken = ct });

    private static WorkflowQueryOptions QueryOptions(CancellationToken ct) => new()
    {
        Rpc = new RpcOptions { Timeout = TimeSpan.FromSeconds(2), CancellationToken = ct },
    };

    private async Task RefreshPollersAsync(CancellationToken ct)
    {
        foreach (var d in WorkerSupervisor.Definitions)
        {
            try
            {
                var response = await client.Connection.WorkflowService.DescribeTaskQueueAsync(
                    new DescribeTaskQueueRequest
                    {
                        Namespace = demo.Namespace,
                        TaskQueue = new ProtoTaskQueue { Name = d.TaskQueue },
                        TaskQueueType = d.Name == WorkerNames.Orchestrator ? TaskQueueType.Workflow : TaskQueueType.Activity,
                    },
                    new RpcOptions { Timeout = TimeSpan.FromSeconds(3), CancellationToken = ct });
                var now = DateTime.UtcNow;
                pollers[d.TaskQueue] = response.Pollers
                    .Select(p =>
                    {
                        var last = p.LastAccessTime?.ToDateTime();
                        return new PollerView
                        {
                            Identity = p.Identity,
                            LastAccessTime = last?.ToString("O") ?? string.Empty,
                            SecondsAgo = last.HasValue ? Math.Max(0, (now - last.Value).TotalSeconds) : -1,
                        };
                    })
                    .OrderBy(p => p.SecondsAgo)
                    .ToList();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug(ex, "DescribeTaskQueue failed for {Queue}", d.TaskQueue);
            }
        }
    }

    // ===================================================================================== attempts & chaos
    private static PendingActivityView ToView(string workflowId, Temporalio.Api.Workflow.V1.PendingActivityInfo p, DateTime now)
    {
        JsonNode? heartbeat = null;
        var payload = p.HeartbeatDetails?.Payloads_.FirstOrDefault();
        if (payload != null)
        {
            try
            {
                heartbeat = JsonNode.Parse(payload.Data.ToStringUtf8());
                if (heartbeat is JsonObject obj)
                {
                    // Keep the UI payload small: drop bulky checkpoint content, keep the counts.
                    if (obj["pillar_results"] is JsonArray pillarResults)
                    {
                        obj["checkpointed_items"] = pillarResults.Count;
                        obj.Remove("pillar_results");
                    }

                    if (obj["parts"] is JsonArray parts)
                    {
                        obj["checkpointed_items"] = parts.Count;
                        obj.Remove("parts");
                    }
                }
            }
            catch (Exception)
            {
                heartbeat = null;
            }
        }

        var lastHeartbeat = p.LastHeartbeatTime?.ToDateTime();
        var lastStarted = p.LastStartedTime?.ToDateTime();
        var type = p.ActivityType?.Name ?? string.Empty;
        return new PendingActivityView
        {
            WorkflowId = workflowId,
            ActivityId = p.ActivityId,
            ActivityType = type,
            DisplayName = ActivityNames.DisplayName(type),
            State = p.State.ToString(),
            Attempt = p.Attempt,
            MaximumAttempts = p.MaximumAttempts,
            LastFailure = FailureText(p.LastFailure),
            LastWorkerIdentity = p.LastWorkerIdentity,
            LastStartedTime = lastStarted,
            LastHeartbeatTime = lastHeartbeat,
            ScheduledTime = p.ScheduledTime?.ToDateTime(),
            HeartbeatAgeSeconds = (lastHeartbeat ?? lastStarted) is { } t ? Math.Max(0, (now - t).TotalSeconds) : 0,
            Heartbeat = heartbeat,
        };
    }

    private static string FailureText(Failure? failure)
    {
        if (failure == null)
        {
            return string.Empty;
        }

        if (failure.TimeoutFailureInfo != null)
        {
            return failure.TimeoutFailureInfo.TimeoutType == TimeoutType.Heartbeat
                ? "Heartbeat timeout - no heartbeat from the worker (process gone?)"
                : $"{failure.TimeoutFailureInfo.TimeoutType} timeout";
        }

        var type = failure.ApplicationFailureInfo?.Type;
        var message = string.IsNullOrEmpty(type) ? failure.Message : $"{type}: {failure.Message}";
        return Short(message, 220);
    }

    private static void TrackAttempts(TrackedRun run, List<PendingActivityView> pending)
    {
        foreach (var p in pending)
        {
            var key = $"{p.WorkflowId}|{p.ActivityId}";
            var node = ActivityNames.NodeKey(p.ActivityType);
            if (!run.Attempts.TryGetValue(key, out var previous))
            {
                run.Attempts[key] = (p.Attempt, p.LastFailure, p.State);
                if (p.Attempt > 1 && !string.IsNullOrEmpty(p.LastFailure))
                {
                    run.FailedAttempts += p.Attempt - 1;
                    AddInfra(run, node, "warning", $"{p.DisplayName}: attempt {p.Attempt - 1} failed ({p.LastFailure}) → Temporal is retrying (attempt {p.Attempt})");
                }

                continue;
            }

            if (p.Attempt > previous.Attempt)
            {
                run.FailedAttempts += p.Attempt - previous.Attempt;
                AddInfra(run, node, "warning",
                    $"{p.DisplayName}: attempt {previous.Attempt} failed ({(string.IsNullOrEmpty(p.LastFailure) ? "unknown error" : p.LastFailure)}) → Temporal scheduled attempt {p.Attempt}");
            }

            if (p.State.Contains("Started", StringComparison.Ordinal) && !previous.State.Contains("Started", StringComparison.Ordinal) && p.Attempt > 1)
            {
                AddInfra(run, node, "info", $"{p.DisplayName}: attempt {p.Attempt} picked up by {p.LastWorkerIdentity}");
            }

            run.Attempts[key] = (p.Attempt, p.LastFailure, p.State);
        }
    }

    private void FireChaos(TrackedRun run, List<PendingActivityView> pending, DateTime now)
    {
        foreach (var action in run.Chaos.Where(a => !a.Fired))
        {
            var activityType = ActivityNames.ForNode(action.Stage);
            var activity = pending.FirstOrDefault(p => p.ActivityType == activityType && p.State.Contains("Started", StringComparison.Ordinal));
            if (activity == null)
            {
                continue;
            }

            if (action.Version > 0 && action.Stage is NodeKeys.Architect or NodeKeys.WafReview)
            {
                var version = run.Children.TryGetValue(activity.WorkflowId, out var child) ? child.State?.CurrentVersion ?? 0 : 0;
                if (version != action.Version)
                {
                    continue;
                }
            }

            if (activity.LastStartedTime is { } started && (now - started).TotalSeconds < action.DelaySeconds)
            {
                continue;
            }

            if (action.MinCheckpoints > 0 && TryInt(activity.Heartbeat?["checkpointed_items"]) < action.MinCheckpoints)
            {
                continue;
            }

            action.Fired = true;
            action.FiredAt = now.ToString("O");
            var phase = activity.Heartbeat?["phase"]?.GetValue<string>();
            var checkpointed = TryInt(activity.Heartbeat?["checkpointed_items"]);
            if (checkpointed > 0)
            {
                phase = $"{phase}; {checkpointed} item(s) checkpointed";
            }

            var reason = $"chaos: {activity.DisplayName} was running" + (string.IsNullOrEmpty(phase) ? string.Empty : $" ({phase})");
            var results = supervisor.Names(action.Worker).Select(name => (name, result: supervisor.Kill(name, reason))).ToList();
            var killed = results.Where(r => r.result.Ok).Select(r => r.name).ToList();
            action.Outcome = killed.Count > 0
                ? $"Killed {string.Join(", ", killed)}" + (action.RestartAfterSeconds > 0 ? $"; restart in {action.RestartAfterSeconds}s" : "; restart manually")
                : $"Nothing to kill ({string.Join("; ", results.Select(r => r.result.Message))})";
            AddInfra(run, ActivityNames.NodeKey(activityType), "chaos",
                $"⚡ Chaos: {action.Outcome} while {activity.DisplayName} attempt {activity.Attempt} was running" +
                (string.IsNullOrEmpty(phase) ? string.Empty : $" - \"{phase}\""));
            if (action.RestartAfterSeconds > 0)
            {
                foreach (var name in killed)
                {
                    supervisor.ScheduleStart(name, TimeSpan.FromSeconds(action.RestartAfterSeconds), "scenario restart");
                }
            }
        }
    }

    private static void AddInfra(TrackedRun run, string stage, string kind, string message)
    {
        lock (run.Sync)
        {
            run.InfraEvents.Add(new TimelineEvent
            {
                At = DateTime.UtcNow.ToString("O"),
                Stage = stage,
                Kind = kind,
                Message = message,
                Source = "temporal",
            });
        }
    }

    // ===================================================================================== view
    private RunView BuildView(TrackedRun run, List<PendingActivityView> pending, DateTime now)
    {
        var state = run.State;
        var children = run.Children.Values.Where(c => c.State != null).OrderBy(c => c.State!.Round).ToList();
        var currentChild = children.LastOrDefault();
        var start = run.StartTime ?? now;
        var end = run.CloseTime ?? now;

        var view = new RunView
        {
            WorkflowId = run.WorkflowId,
            RunId = run.RunId,
            Title = !string.IsNullOrEmpty(run.Title) ? run.Title : state?.Title ?? run.WorkflowId,
            ScenarioId = !string.IsNullOrEmpty(run.ScenarioId) ? run.ScenarioId : state?.ScenarioId ?? string.Empty,
            TemporalStatus = run.TemporalStatus,
            Status = state?.Status ?? run.TemporalStatus.ToLowerInvariant(),
            StartedAt = run.StartTime?.ToString("O") ?? string.Empty,
            ClosedAt = run.CloseTime?.ToString("O") ?? string.Empty,
            ElapsedSeconds = Math.Max(0, (end - start).TotalSeconds),
            TemporalUrl = demo.WorkflowUrl(run.WorkflowId, run.RunId),
            StateSource = run.StateSource,
            StateError = run.StateError,
            ConnectionError = run.ConnectionError,
            CurrentStage = state?.CurrentStage ?? string.Empty,
            CurrentRound = state?.CurrentRound ?? 0,
            Error = state?.Error ?? string.Empty,
            Options = state?.Options,
            PendingActivities = pending,
            Chaos = run.Chaos,
        };

        // A closed workflow is the source of truth for status even if the cached state is older.
        if (run.Closed && run.StateSource != "live")
        {
            view.Status = run.TemporalStatus.ToLowerInvariant();
        }

        // Rounds
        foreach (var round in state?.DesignRounds ?? new List<DesignRoundState>())
        {
            var child = run.Children.TryGetValue(round.ChildWorkflowId, out var c) ? c : null;
            view.Rounds.Add(new RoundView
            {
                Round = round.Round,
                ChildWorkflowId = round.ChildWorkflowId,
                Status = child?.State?.Status ?? round.Status,
                Trigger = round.Trigger,
                Converged = round.Converged,
                FinalVersion = round.FinalVersion,
                FinalScore = round.FinalScore,
                TemporalUrl = demo.WorkflowUrl(round.ChildWorkflowId, child?.RunId),
                Iterations = child?.State?.Iterations ?? state!.Iterations.Where(i => i.Round == round.Round).ToList(),
            });
        }

        var iterations = view.Rounds.SelectMany(r => r.Iterations).ToList();
        var groundings = children.SelectMany(c => c.State!.Groundings).ToList();
        view.Nodes = NodeOrder.Select(key => BuildNode(key, run, state, currentChild, iterations, groundings, pending, now)).ToList();

        // Timeline: workflow events (durable) + child events + Temporal observations + worker supervisor events
        var timeline = new List<TimelineEvent>();
        if (state != null)
        {
            timeline.AddRange(state.Events);
        }

        foreach (var child in children)
        {
            timeline.AddRange(child.State!.Events);
        }

        timeline.AddRange(run.InfraEvents);
        timeline.AddRange(supervisor.Events(start.AddSeconds(-2), end.AddSeconds(2)));
        view.Events = timeline.OrderBy(e => e.At, StringComparer.Ordinal).ToList();

        // Work preserved
        var metas = new List<AgentMeta>();
        if (state?.Artifacts.Requirements is { } req)
        {
            metas.Add(req.AgentMeta);
        }

        metas.AddRange(iterations.Select(i => i.ArchitectMeta).OfType<AgentMeta>());
        metas.AddRange(iterations.Select(i => i.WafMeta).OfType<AgentMeta>());
        if (state != null)
        {
            metas.AddRange(state.Artifacts.ApprovalHistory.Select(a => a.AgentMeta));
            if (state.Artifacts.Document != null)
            {
                metas.Add(state.Artifacts.Document.AgentMeta);
            }
        }

        // Azure tool calls (each one a separate Activity)
        var toolMetas = new List<AgentMeta>();
        foreach (var g in groundings)
        {
            if (g.RegionCheck != null)
            {
                toolMetas.Add(g.RegionCheck.ToolMeta);
            }

            if (g.CostEstimate != null)
            {
                toolMetas.Add(g.CostEstimate.ToolMeta);
            }
        }

        if (state != null)
        {
            toolMetas.AddRange(state.Artifacts.PolicyChecks.Select(p => p.ToolMeta));
            if (state.Artifacts.Publication != null)
            {
                toolMetas.Add(state.Artifacts.Publication.ToolMeta);
            }
        }

        view.Work = new WorkSummary
        {
            CompletedAgentCalls = metas.Count,
            InputTokens = metas.Sum(m => m.InputTokens),
            OutputTokens = metas.Sum(m => m.OutputTokens),
            EstCostMicroUsd = metas.Sum(m => m.EstCostMicroUsd),
            CheckpointResumes = metas.Count(m => m.ResumedFromCheckpoint),
            RetriedCalls = metas.Count(m => m.Attempt > 1) + toolMetas.Count(m => m.Attempt > 1),
            FailedAttempts = run.FailedAttempts,
            WorkerKills = supervisor.Events(start, end.AddSeconds(2)).Count(e => e.Kind == "chaos"),
            AzureToolCalls = toolMetas.Count,
            AzureSource = toolMetas.Select(m => m.Provider).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? string.Empty,
        };
        view.ArtifactsVersion = (metas.Count * 100) + (toolMetas.Count * 2) + (state?.HumanDecision != null ? 1 : 0);

        view.Human = new HumanApprovalView
        {
            Awaiting = state?.Status == RunStatus.AwaitingHumanApproval,
            Since = state?.AwaitingHumanSince ?? string.Empty,
            Reason = state?.HumanApprovalReason ?? string.Empty,
            DesignVersion = state?.Artifacts.LatestDesign?.Version ?? 0,
        };
        return view;
    }

    private NodeView BuildNode(
        string key,
        TrackedRun run,
        PipelineState? state,
        TrackedChild? child,
        List<IterationSummary> iterations,
        List<AzureGrounding> groundings,
        List<PendingActivityView> pending,
        DateTime now)
    {
        var node = new NodeView { Key = key };
        var parentUrl = demo.WorkflowUrl(run.WorkflowId, run.RunId);
        var childUrl = child != null ? demo.WorkflowUrl(child.WorkflowId, child.RunId) : parentUrl;
        StageState? stage = state?.Stages.FirstOrDefault(s => s.Key == (key is NodeKeys.Architect or NodeKeys.WafReview ? StageKeys.DesignReview : key));
        AgentMeta? meta = null;

        switch (key)
        {
            case StageKeys.Requirements:
                Describe(node, "Requirements Agent", "Turns business input into structured functional & non-functional requirements", "python", TaskQueues.PythonAgents, WorkerNames.PythonAgents, parentUrl);
                meta = state?.Artifacts.Requirements?.AgentMeta;
                ApplyStage(node, stage);
                break;
            case NodeKeys.Architect:
            case NodeKeys.WafReview:
            {
                var isArchitect = key == NodeKeys.Architect;
                Describe(node,
                    isArchitect ? "Azure Architect Agent" : "WAF Review Agent",
                    isArchitect ? "Designs and refines the Azure architecture" : "Independent review against the 5 Well-Architected pillars",
                    isArchitect ? "dotnet" : "python",
                    isArchitect ? TaskQueues.DotnetAgents : TaskQueues.PythonAgents,
                    isArchitect ? WorkerNames.DotnetAgents : WorkerNames.PythonAgents,
                    childUrl);
                var last = iterations.LastOrDefault();
                var current = child?.State;
                if (stage == null || stage.Status == StageStatus.Pending)
                {
                    node.Status = StageStatus.Pending;
                }
                else if (stage.Status == StageStatus.Running && current != null && current.Status != StageStatus.Completed)
                {
                    var step = current.CurrentStep;
                    node.Status = (isArchitect && step == NodeKeys.Architect) || (!isArchitect && step == NodeKeys.WafReview)
                        ? StageStatus.Running
                        : (isArchitect || iterations.Any(i => i.WafMeta != null) ? StageStatus.Completed : StageStatus.Pending);
                }
                else
                {
                    node.Status = stage.Status == StageStatus.Running ? StageStatus.Running : stage.Status;
                }

                var withMeta = iterations.LastOrDefault(i => (isArchitect ? i.ArchitectMeta : i.WafMeta) != null);
                meta = withMeta == null ? null : isArchitect ? withMeta.ArchitectMeta : withMeta.WafMeta;
                if (last != null)
                {
                    node.IterationLabel = $"v{last.Version}, round {last.Round}";
                }

                if (isArchitect)
                {
                    node.Summary = last == null ? "Waiting for requirements"
                        : node.Status == StageStatus.Running ? $"Producing design v{last.Version}"
                        : $"Design v{withMeta?.Version ?? last.Version}: {withMeta?.ComponentsCount ?? 0} components, ≈${withMeta?.EstMonthlyCostUsd ?? 0:N0}/mo";
                }
                else
                {
                    var reviewed = iterations.LastOrDefault(i => i.WafMeta != null);
                    node.Summary = node.Status == StageStatus.Running ? $"Reviewing design v{last?.Version}"
                        : reviewed == null ? "Waiting for a design"
                        : $"v{reviewed.Version}: score {reviewed.Score} → {(reviewed.Verdict == "approved" ? "passed" : "needs revision")}";
                }

                node.Runs = iterations.Count(i => isArchitect ? i.ArchitectMeta != null : i.WafMeta != null);
                break;
            }

            case StageKeys.Approval:
                Describe(node, "Approval Agent", "Verifies requirements are met and significant findings are closed", "dotnet", TaskQueues.DotnetAgents, WorkerNames.DotnetAgents, parentUrl);
                meta = state?.Artifacts.Approval?.AgentMeta;
                ApplyStage(node, stage);
                break;
            case StageKeys.HumanApproval:
                Describe(node, "Human sign-off", "Optional architect approval via Temporal Update", "human", "Temporal Update", string.Empty, parentUrl);
                ApplyStage(node, stage);
                if (stage == null && state == null)
                {
                    node.Status = StageStatus.Pending;
                }

                break;
            case StageKeys.Documentation:
                Describe(node, "Documentation Agent", "Writes the approved architecture document", "dotnet", TaskQueues.DotnetAgents, WorkerNames.DotnetAgents, parentUrl);
                meta = state?.Artifacts.Document?.AgentMeta;
                ApplyStage(node, stage);
                break;
        }

        if (meta != null && node.Status is StageStatus.Completed or StageStatus.Running)
        {
            node.Attempt = meta.Attempt;
            node.DurationMs = meta.DurationMs;
            node.WorkerIdentity = meta.WorkerIdentity;
            node.Resumed = meta.ResumedFromCheckpoint;
            node.CheckpointNote = meta.CheckpointNote;
        }

        node.Tools = BuildTools(key, state, groundings, pending);

        // Overlay live activity information from DescribeWorkflowExecution: the agent itself, or else an Azure
        // tool call made for this node (the one in the most trouble first).
        var activityType = ActivityNames.ForNode(key);
        var activity = pending.FirstOrDefault(p => p.ActivityType == activityType)
                       ?? pending.Where(p => ActivityNames.IsAzureTool(p.ActivityType) && ActivityNames.NodeKey(p.ActivityType) == key)
                           .OrderByDescending(p => p.Attempt)
                           .FirstOrDefault();
        var isTool = activity != null && ActivityNames.IsAzureTool(activity.ActivityType);
        if (activity != null)
        {
            node.TemporalUrl = demo.WorkflowUrl(activity.WorkflowId, activity.WorkflowId == run.WorkflowId ? run.RunId : child?.RunId);
            node.Attempt = activity.Attempt;
            node.LastFailure = activity.LastFailure;
            node.WorkerIdentity = string.IsNullOrEmpty(activity.LastWorkerIdentity) ? node.WorkerIdentity : activity.LastWorkerIdentity;
            node.Resumed = false;
            node.CheckpointNote = string.Empty;
            var started = activity.State.Contains("Started", StringComparison.Ordinal);
            if (started)
            {
                node.HeartbeatAgeSeconds = activity.HeartbeatAgeSeconds;
                var timeout = state?.Options.HeartbeatTimeoutSeconds ?? 10;
                // Heartbeats arrive about once a second (every ~2s while waiting on a real model call).
                node.Status = activity.HeartbeatAgeSeconds > 5 ? "stalled" : StageStatus.Running;
                if (node.Status == "stalled")
                {
                    node.LastFailure = $"No heartbeat for {activity.HeartbeatAgeSeconds:0}s - Temporal will fail this attempt at {timeout}s and retry it";
                }

                var hb = activity.Heartbeat;
                node.Phase = hb?["phase"]?.GetValue<string>() ?? string.Empty;
                if (isTool)
                {
                    node.Phase = $"{activity.DisplayName}: {node.Phase}";
                }

                node.Step = TryInt(hb?["step"]);
                node.TotalSteps = TryInt(hb?["total_steps"]);
                node.ProgressPct = node.TotalSteps > 0 ? Math.Clamp((int)Math.Round(100.0 * Math.Max(0, node.Step - 1) / node.TotalSteps), 0, 100) : 0;
                var checkpointed = TryInt(hb?["checkpointed_items"]);
                if (checkpointed > 0 && node.TotalSteps > 0)
                {
                    node.ProgressPct = Math.Max(node.ProgressPct, (int)Math.Round(100.0 * checkpointed / node.TotalSteps));
                    node.CheckpointNote = $"{checkpointed}/{node.TotalSteps} checkpointed";
                }
            }
            else
            {
                node.Status = activity.Attempt > 1 || !string.IsNullOrEmpty(activity.LastFailure) ? "retrying" : "queued";
                node.Phase = node.Status == "queued" ? "Waiting for a worker to pick up the task" : "Waiting for retry / an available worker";
                if (isTool)
                {
                    node.Phase = $"{activity.DisplayName}: {node.Phase.ToLowerInvariant()}";
                }
            }
        }

        return node;
    }

    /// <summary>Chips for the Azure tool calls a node depends on: last result, or live state while in flight.</summary>
    private static List<ToolCallView> BuildTools(string key, PipelineState? state, List<AzureGrounding> groundings, List<PendingActivityView> pending)
    {
        var tools = new List<ToolCallView>();
        var latest = groundings.LastOrDefault() ?? state?.Artifacts.LatestGrounding;
        switch (key)
        {
            case NodeKeys.Architect:
            {
                var region = latest?.RegionCheck;
                tools.Add(Tool("region", "Regions", ActivityNames.AzureRegionCheck, pending, groundings.Count(g => g.RegionCheck != null),
                    region == null ? null : region.Warnings.Count == 0 ? "all available" : $"{region.Warnings.Count} warning(s)",
                    region != null && region.Warnings.Count > 0));
                var cost = latest?.CostEstimate;
                tools.Add(Tool("cost", "Pricing", ActivityNames.AzureCostEstimate, pending, groundings.Count(g => g.CostEstimate != null),
                    cost == null ? null : $"≈ ${cost.MonthlyTotalUsd:N0}/mo", false));
                break;
            }

            case StageKeys.Approval:
            {
                var checks = state?.Artifacts.PolicyChecks ?? new List<PolicyCheckResult>();
                var policy = checks.LastOrDefault();
                var denies = policy?.Violations.Count(v => v.Effect == "deny") ?? 0;
                tools.Add(Tool("policy", "Azure Policy", ActivityNames.AzurePolicyCheck, pending, checks.Count,
                    policy == null ? null : policy.Compliant ? $"compliant, {policy.Violations.Count} audit" : $"{denies} deny",
                    policy != null && !policy.Compliant));
                break;
            }

            case StageKeys.Documentation:
            {
                var publication = state?.Artifacts.Publication;
                tools.Add(Tool("publish", "Publish", ActivityNames.AzurePublishDocument, pending, publication == null ? 0 : 1,
                    publication == null ? null : $"{publication.Bytes / 1024.0:0.#} KB", false));
                break;
            }
        }

        return tools;
    }

    private static ToolCallView Tool(
        string key, string label, string activityType, List<PendingActivityView> pending, int calls, string? detail, bool warning)
    {
        var tool = new ToolCallView
        {
            Key = key,
            Label = label,
            ActivityType = activityType,
            Calls = calls,
            Detail = detail ?? string.Empty,
            Status = detail == null ? StageStatus.Pending : warning ? "warning" : StageStatus.Completed,
        };
        var live = pending.FirstOrDefault(p => p.ActivityType == activityType);
        if (live != null)
        {
            var started = live.State.Contains("Started", StringComparison.Ordinal);
            tool.Attempt = live.Attempt;
            tool.LastFailure = live.LastFailure;
            tool.Status = started ? StageStatus.Running : live.Attempt > 1 || !string.IsNullOrEmpty(live.LastFailure) ? "retrying" : "queued";
        }

        return tool;
    }

    private static void Describe(NodeView node, string title, string role, string language, string taskQueue, string worker, string url)
    {
        node.Title = title;
        node.Role = role;
        node.Language = language;
        node.TaskQueue = taskQueue;
        node.Worker = worker;
        node.TemporalUrl = url;
    }

    private static void ApplyStage(NodeView node, StageState? stage)
    {
        if (stage == null)
        {
            return;
        }

        node.Status = stage.Status;
        node.Summary = stage.Summary;
        node.Runs = stage.Runs;
    }

    private static int TryInt(JsonNode? node)
    {
        try
        {
            return node?.GetValue<int>() ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string Short(string text, int max = 180) => text.Length <= max ? text : text[..(max - 1)] + "…";

    // ===================================================================================== tracking types
    private sealed class TrackedRun
    {
        public TrackedRun(string workflowId)
        {
            WorkflowId = workflowId;
        }

        public string WorkflowId { get; }
        public object Sync { get; } = new();
        public SemaphoreSlim Refreshing { get; } = new(1, 1);
        public string Title { get; set; } = "";
        public string ScenarioId { get; set; } = "";
        public List<ChaosAction> Chaos { get; set; } = new();
        public string RunId { get; set; } = "";
        public string TemporalStatus { get; set; } = "Unknown";
        public DateTime? StartTime { get; set; }
        public DateTime? CloseTime { get; set; }
        public bool Closed { get; set; }
        public PipelineState? State { get; set; }
        public string StateSource { get; set; } = "none";
        public string StateError { get; set; } = "";
        public string ConnectionError { get; set; } = "";
        public int QueryFailures { get; set; }
        public DateTime QueryBackoffUntil { get; set; } = DateTime.MinValue;
        public DateTime? QueryUnavailableSince { get; set; }
        public bool FinalStateCaptured { get; set; }
        public ConcurrentDictionary<string, TrackedChild> Children { get; } = new();
        public Dictionary<string, (int Attempt, string LastFailure, string State)> Attempts { get; } = new();
        public List<TimelineEvent> InfraEvents { get; } = new();
        public int FailedAttempts { get; set; }
        public DateTime LastViewedUtc { get; set; } = DateTime.UtcNow;
        public DateTime LastRefreshUtc { get; set; } = DateTime.MinValue;
        public RunView? View { get; set; }

        public bool NeedsRefresh(DateTime now)
        {
            if (!Closed)
            {
                // Keep watching open runs while someone looked at them in the last 10 minutes.
                return now - LastViewedUtc < TimeSpan.FromMinutes(10) || Chaos.Any(c => !c.Fired);
            }

            return !FinalStateCaptured && now - LastRefreshUtc > TimeSpan.FromSeconds(2) && now - LastViewedUtc < TimeSpan.FromMinutes(2);
        }
    }

    private sealed class TrackedChild
    {
        public TrackedChild(string workflowId)
        {
            WorkflowId = workflowId;
        }

        public string WorkflowId { get; }
        public string RunId { get; set; } = "";
        public DesignLoopState? State { get; set; }
        public bool Final { get; set; }
        public int QueryFailures { get; set; }
        public DateTime QueryBackoffUntil { get; set; } = DateTime.MinValue;
    }
}
