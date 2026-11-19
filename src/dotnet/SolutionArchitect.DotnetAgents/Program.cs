// .NET agent worker: hosts the Azure Architect, Approval and Documentation agents as Temporal Activities,
// plus the Azure "tool" Activities (region check, cost estimate, policy check, publish) they rely on.
//
// Run several copies to scale out - Temporal load-balances across every worker polling sa-dotnet-agents.
// Kill one mid-activity: the heartbeat timeout fires, Temporal retries the activity on another worker
// (or this one after a restart), and checkpointed agents resume from their last heartbeat.

using Microsoft.Extensions.Logging;
using SolutionArchitect.Contracts;
using SolutionArchitect.DotnetAgents.Agents;
using SolutionArchitect.DotnetAgents.AzureApis;
using SolutionArchitect.DotnetAgents.Llm;
using SolutionArchitect.DotnetAgents.Mock;
using Temporalio.Worker;

DotEnv.Load();
var identity = $"dotnet-agents@{Environment.MachineName}:{Environment.ProcessId}";
var llm = LlmSettings.FromEnvironment();

// Azure APIs are mocked so the demo runs without a subscription. To call a real subscription, implement
// IAzureCloud (see AzureApis/IAzureCloud.cs for the APIs each method maps to) and create it here.
IAzureCloud azure = new MockAzureCloud();
if (!llm.IsMock && string.IsNullOrEmpty(llm.ApiKey) && !llm.UseEntraId)
{
    ConsoleLog.Warn($"{llm.ApiKeyVariable} is not set: agent calls will fail (non-retryable) until it is. See .env.example.");
}
if (llm.IsMock)
{
    _ = MockKnowledge.Instance; // fail fast if knowledge/mock-azure-knowledge.json cannot be found
}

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
    new TemporalWorkerOptions(TaskQueues.DotnetAgents)
    {
        Identity = identity,
        LoggerFactory = loggerFactory,
        MaxConcurrentActivities = int.TryParse(DotEnv.Get("DOTNET_AGENTS_MAX_CONCURRENCY", "20"), out var c) ? c : 20,
        // Send heartbeats (and therefore checkpoints) to the server at least every second.
        MaxHeartbeatThrottleInterval = TimeSpan.FromSeconds(1),
        DefaultHeartbeatThrottleInterval = TimeSpan.FromSeconds(1),
    }
    .AddAllActivities(new ArchitectAgent(llm, identity))
    .AddAllActivities(new ApprovalAgent(llm, identity))
    .AddAllActivities(new DocumentationAgent(llm, identity))
    .AddAllActivities(new AzureTools(azure, llm, identity)));

var line = new string('═', 78);
Console.ForegroundColor = ConsoleColor.Blue;
Console.WriteLine(line);
Console.WriteLine($" .NET agent worker online  ·  {identity}");
Console.WriteLine($" Task queue: {TaskQueues.DotnetAgents}  ·  Temporal: {TemporalEnvironment.Address} / {TemporalEnvironment.Namespace}");
Console.WriteLine($" Agents: architect_agent, approval_agent, documentation_agent  ·  LLM: {llm.Label}");
Console.WriteLine($" Azure tools: azure_region_check, azure_cost_estimate, azure_policy_check, azure_publish_document  ·  Azure: {azure.Source}");
Console.WriteLine(line);
Console.ResetColor();

try
{
    await worker.ExecuteAsync(cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine(".NET agent worker stopped.");
}
