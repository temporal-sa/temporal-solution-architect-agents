// .NET orchestrator worker: hosts the workflow definitions only (no agent code).
//
// Kill this process mid-run and restart it: the workflow replays its event history, skips every agent call
// that already completed and continues from the exact step it was on. Agent activities that were running on
// other workers keep running and their results are delivered when the orchestrator comes back.

using Microsoft.Extensions.Logging;
using SolutionArchitect.Contracts;
using SolutionArchitect.Workflows;
using Temporalio.Worker;

DotEnv.Load();
var identity = $"orchestrator@{Environment.MachineName}:{Environment.ProcessId}";

using var loggerFactory = LoggerFactory.Create(builder => builder
    .AddSimpleConsole(o =>
    {
        o.SingleLine = true;
        o.TimestampFormat = "HH:mm:ss ";
    })
    .SetMinimumLevel(LogLevel.Information)
    .AddFilter("Temporalio", LogLevel.Warning));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try
    {
        cts.Cancel();
    }
    catch (ObjectDisposedException)
    {
        // Already shutting down.
    }
};

var client = await TemporalEnvironment.ConnectWithRetryAsync(identity, loggerFactory, cts.Token);

using var worker = new TemporalWorker(
    client,
    new TemporalWorkerOptions(TaskQueues.Orchestrator)
    {
        Identity = identity,
        LoggerFactory = loggerFactory,
    }
    .AddWorkflow<SolutionArchitectureWorkflow>()
    .AddWorkflow<DesignRefinementWorkflow>());

Banner.Print(identity, TaskQueues.Orchestrator, "SolutionArchitectureWorkflow, DesignRefinementWorkflow (workflows only)");

try
{
    await worker.ExecuteAsync(cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Orchestrator worker stopped.");
}

internal static class Banner
{
    public static void Print(string identity, string taskQueue, string hosts)
    {
        var line = new string('═', 78);
        Console.ForegroundColor = ConsoleColor.Magenta;
        Console.WriteLine(line);
        Console.WriteLine($" .NET orchestrator worker online  ·  {identity}");
        Console.WriteLine($" Task queue: {taskQueue}  ·  Temporal: {TemporalEnvironment.Address} / {TemporalEnvironment.Namespace}");
        Console.WriteLine($" Hosts: {hosts}");
        Console.WriteLine(line);
        Console.ResetColor();
    }
}
