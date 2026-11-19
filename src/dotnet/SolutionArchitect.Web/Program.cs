// Demo control plane: serves the UI, starts runs, exposes live run state and supervises the worker
// processes (so they can be killed / restarted from the browser or the CLI).

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SolutionArchitect.Contracts;
using SolutionArchitect.Web.Services;
using SolutionArchitect.Workflows;
using Temporalio.Client;

DotEnv.Load();
var root = DemoPaths.RepoRoot;
var projectDir = Path.Combine(root, "src", "dotnet", "SolutionArchitect.Web");
var webOptions = Directory.Exists(projectDir)
    ? new WebApplicationOptions { Args = args, ContentRootPath = projectDir, WebRootPath = Path.Combine(projectDir, "wwwroot") }
    : new WebApplicationOptions { Args = args };
var builder = WebApplication.CreateBuilder(webOptions);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
});

var address = TemporalEnvironment.Address;
var uiUrl = DotEnv.Get(
    "TEMPORAL_UI_URL",
    (address.Contains("tmprl.cloud", StringComparison.OrdinalIgnoreCase) || address.Contains("api.temporal.io", StringComparison.OrdinalIgnoreCase))
        ? "https://cloud.temporal.io"
        : builder.Configuration["Demo:TemporalUiUrl"] ?? "http://localhost:8233");
var demo = new DemoOptions { TemporalUiUrl = uiUrl, Namespace = TemporalEnvironment.Namespace, Address = address };

Console.WriteLine($"[web] Connecting to Temporal at {address} (namespace '{demo.Namespace}')…");
var client = await TemporalEnvironment.ConnectWithRetryAsync($"demo-web@{Environment.MachineName}");
builder.Services.AddSingleton<ITemporalClient>(client);
builder.Services.AddSingleton(demo);
builder.Services.AddSingleton<Catalog>();
builder.Services.AddSingleton<WorkerSupervisor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkerSupervisor>());
builder.Services.AddSingleton<RunMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RunMonitor>());

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

var api = app.MapGroup("/api");

api.MapGet("/health", () => Results.Ok(new { ok = true }));

api.MapGet("/config", (DemoOptions d) => Results.Ok(new
{
    temporal_ui_url = d.TemporalUiUrl,
    temporal_address = d.Address,
    @namespace = d.Namespace,
    llm_provider = LlmEnvironment.Provider,
    llm_model = LlmEnvironment.Model,
    llm_ready = LlmEnvironment.Ready,
    llm_setup_hint = LlmEnvironment.Ready ? string.Empty : LlmEnvironment.SetupHint,
    azure_mode = "mock",
    task_queues = WorkerSupervisor.Definitions.Select(w => new { worker = w.Name, task_queue = w.TaskQueue, url = d.TaskQueueUrl(w.TaskQueue) }),
}));

api.MapGet("/samples", (Catalog catalog) => Results.Ok(catalog.Samples()));
api.MapGet("/scenarios", (Catalog catalog) => Results.Ok(catalog.Scenarios()));

// ------------------------------------------------------------------------------------------------ runs
api.MapGet("/runs", async (ITemporalClient temporal, RunMonitor monitor, CancellationToken ct) =>
{
    var list = new List<RunSummary>();
    try
    {
        await foreach (var wf in temporal.ListWorkflowsAsync($"WorkflowType = '{nameof(SolutionArchitectureWorkflow)}'").WithCancellation(ct))
        {
            list.Add(new RunSummary
            {
                WorkflowId = wf.Id,
                RunId = wf.RunId,
                Status = wf.Status.ToString(),
                Title = monitor.KnownTitle(wf.Id) ?? TitleFromId(wf.Id),
                ScenarioId = monitor.KnownScenario(wf.Id) ?? string.Empty,
                StartedAt = wf.StartTime.ToString("O"),
                ClosedAt = wf.CloseTime?.ToString("O") ?? string.Empty,
            });
            if (list.Count >= 25)
            {
                break;
            }
        }
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
        return Results.Problem(ex.Message, statusCode: 503);
    }

    return Results.Ok(list);
});

api.MapPost("/runs", async (StartRunRequest body, ITemporalClient temporal, Catalog catalog, RunMonitor monitor, DemoOptions d) =>
{
    var scenario = catalog.Scenario(body.ScenarioId);
    var sample = catalog.Sample(body.SampleId) ?? catalog.Sample(scenario?.SampleId);
    var input = string.IsNullOrWhiteSpace(body.BusinessInput) ? sample?.Content : body.BusinessInput;
    if (string.IsNullOrWhiteSpace(input))
    {
        return Results.BadRequest(new { message = "Provide business_input, a sample_id or a scenario_id." });
    }

    var options = body.Options ?? CloneOptions(scenario?.Options) ?? new RunOptions();
    var chaos = body.Chaos ?? scenario?.Chaos.Select(c => c.Clone()).ToList() ?? new List<ChaosAction>();
    var title = !string.IsNullOrWhiteSpace(body.Title) ? body.Title.Trim()
        : sample != null && input == sample.Content ? sample.Title
        : Regex.Match(input, "^#\\s+(.+)$", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value.Trim()
        : "Custom workload";
    var slug = Slug(sample != null && input == sample.Content ? sample.Id : title);
    var workflowId = $"arch-{slug}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
    var request = new ArchitectureRequest
    {
        RequestId = workflowId,
        Title = title,
        ScenarioId = scenario?.Id ?? "custom",
        SampleId = sample?.Id ?? "custom",
        BusinessInput = input,
        Options = options,
    };

    await temporal.StartWorkflowAsync(
        (SolutionArchitectureWorkflow wf) => wf.RunAsync(request),
        new WorkflowOptions(workflowId, TaskQueues.Orchestrator)
        {
            StaticSummary = title.Length > 180 ? title[..180] : title,
            StaticDetails = $"**Scenario:** {scenario?.Name ?? "custom"}\n\n**Business input:**\n\n{(input.Length > 6000 ? input[..6000] + "…" : input)}",
            Memo = new Dictionary<string, object>
            {
                ["title"] = title,
                ["scenario"] = scenario?.Id ?? "custom",
                ["sample"] = sample?.Id ?? "custom",
            },
        });
    monitor.Track(workflowId, title, scenario?.Id ?? "custom", chaos);
    return Results.Ok(new { workflow_id = workflowId, temporal_url = d.WorkflowUrl(workflowId, null) });
});

api.MapGet("/runs/{id}", async (string id, RunMonitor monitor, CancellationToken ct) =>
{
    var view = await monitor.GetViewAsync(id, ct);
    return Results.Ok(view ?? new RunView { WorkflowId = id, Status = "loading" });
});

api.MapGet("/runs/{id}/artifacts", (string id, RunMonitor monitor) =>
    monitor.GetArtifacts(id) is { } artifacts ? Results.Ok(artifacts) : Results.NotFound());

api.MapPost("/runs/{id}/human-decision", async (string id, HumanDecisionRequest body, ITemporalClient temporal) =>
{
    var decision = new HumanDecision
    {
        Approved = body.Approved,
        Comments = body.Comments?.Trim() ?? string.Empty,
        Reviewer = string.IsNullOrWhiteSpace(body.Reviewer) ? "Demo reviewer" : body.Reviewer.Trim(),
    };
    var handle = temporal.GetWorkflowHandle<SolutionArchitectureWorkflow>(id);
    var update = handle.ExecuteUpdateAsync(wf => wf.SubmitHumanDecisionAsync(decision));
    _ = update.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    var winner = await Task.WhenAny(update, Task.Delay(TimeSpan.FromSeconds(15)));
    if (winner != update)
    {
        return Results.Accepted(value: new { message = "Update sent - it will be applied as soon as an orchestrator worker is polling." });
    }

    try
    {
        return Results.Ok(new { message = await update });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { message = ex.InnerException?.Message ?? ex.Message });
    }
});

api.MapPost("/runs/{id}/cancel", async (string id, ITemporalClient temporal) =>
{
    try
    {
        await temporal.GetWorkflowHandle(id).CancelAsync();
        return Results.Ok(new { message = "Cancellation requested" });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
});

// ------------------------------------------------------------------------------------------------ workers
api.MapGet("/workers", (WorkerSupervisor supervisor, RunMonitor monitor) =>
{
    var workers = supervisor.Snapshot();
    foreach (var w in workers)
    {
        w.Pollers = monitor.Pollers(w.TaskQueue);
    }

    return Results.Ok(workers);
});

api.MapPost("/workers/{name}/{action}", (string name, string action, WorkerSupervisor supervisor) =>
{
    var targets = supervisor.Names(name).ToList();
    if (targets.Count == 0)
    {
        return Results.NotFound(new { message = $"Unknown worker '{name}'" });
    }

    var results = targets.Select(t => action switch
    {
        "start" => supervisor.Start(t),
        "kill" => supervisor.Kill(t),
        "restart" => supervisor.Restart(t),
        _ => (false, $"Unknown action '{action}'"),
    }).ToList();
    return Results.Ok(new { ok = results.Any(r => r.Item1), message = string.Join("; ", results.Select(r => r.Item2)) });
});

api.MapPost("/workers/{name}/auto-restart", (string name, AutoRestartRequest body, WorkerSupervisor supervisor) =>
{
    supervisor.SetAutoRestart(name, body.Enabled, body.DelaySeconds);
    return Results.Ok(new { ok = true });
});

api.MapGet("/workers/{name}/logs", (string name, int? lines, WorkerSupervisor supervisor) =>
    Results.Ok(new { name, lines = supervisor.Tail(name, Math.Clamp(lines ?? 120, 10, 500)) }));

api.MapPost("/admin/shutdown", (IHostApplicationLifetime lifetime) =>
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(300);
        lifetime.StopApplication();
    });
    return Results.Ok(new { message = "Shutting down the control plane and its workers" });
});

Console.WriteLine($"[web] Demo UI ready → {string.Join(", ", app.Urls.DefaultIfEmpty(builder.Configuration["Urls"] ?? "http://localhost:5080"))}");
Console.WriteLine($"[web] Temporal UI   → {demo.TemporalUiUrl}");
app.Run();

static RunOptions? CloneOptions(RunOptions? source) =>
    source == null ? null : JsonSerializer.Deserialize<RunOptions>(JsonSerializer.Serialize(source, TemporalJson.Options), TemporalJson.Options);

static string Slug(string text)
{
    var slug = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
    return slug.Length > 40 ? slug[..40].TrimEnd('-') : slug.Length == 0 ? "custom" : slug;
}

static string TitleFromId(string id)
{
    var m = Regex.Match(id, "^arch-(.+)-\\d{8}-\\d{6}$");
    var slug = m.Success ? m.Groups[1].Value : id;
    return string.Join(' ', slug.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}
