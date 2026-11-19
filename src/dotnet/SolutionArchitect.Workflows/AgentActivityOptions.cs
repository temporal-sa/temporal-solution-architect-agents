using SolutionArchitect.Contracts;
using Temporalio.Common;
using Temporalio.Workflows;

namespace SolutionArchitect.Workflows;

/// <summary>
/// Activity options for agent calls. This is where Temporal earns its keep for AI agents:
/// <list type="bullet">
/// <item><b>TaskQueue</b> routes each agent to the right language/worker fleet.</item>
/// <item><b>HeartbeatTimeout</b> detects a crashed worker within seconds instead of waiting for the full timeout.</item>
/// <item><b>RetryPolicy</b> handles 429s, timeouts and malformed model output with backoff - no retry code in the agents.</item>
/// <item><b>Summary</b> labels each call in the Temporal UI timeline.</item>
/// </list>
/// </summary>
public static class AgentActivityOptions
{
    private static readonly string[] NonRetryable = { "ConfigurationError", "InvalidInputError" };

    public static ActivityOptions Python(RunOptions options, string summary, int startToCloseMinutes = 5) =>
        Create(TaskQueues.PythonAgents, options, summary, startToCloseMinutes);

    public static ActivityOptions Dotnet(RunOptions options, string summary, int startToCloseMinutes = 5) =>
        Create(TaskQueues.DotnetAgents, options, summary, startToCloseMinutes);

    /// <summary>
    /// Azure tool calls: short timeouts and fast retries, because a throttled or briefly unavailable Azure API
    /// usually recovers within seconds. Retrying a tool never re-runs the model call that preceded it.
    /// </summary>
    public static ActivityOptions AzureTool(RunOptions options, string summary) => new()
    {
        TaskQueue = TaskQueues.DotnetAgents,
        StartToCloseTimeout = TimeSpan.FromSeconds(30),
        HeartbeatTimeout = TimeSpan.FromSeconds(Math.Max(3, options.HeartbeatTimeoutSeconds)),
        Summary = summary,
        RetryPolicy = new RetryPolicy
        {
            InitialInterval = TimeSpan.FromSeconds(1),
            BackoffCoefficient = 2,
            MaximumInterval = TimeSpan.FromSeconds(10),
            MaximumAttempts = 10,
            NonRetryableErrorTypes = NonRetryable,
        },
    };

    private static ActivityOptions Create(string taskQueue, RunOptions options, string summary, int startToCloseMinutes) => new()
    {
        TaskQueue = taskQueue,
        StartToCloseTimeout = TimeSpan.FromMinutes(startToCloseMinutes),
        HeartbeatTimeout = TimeSpan.FromSeconds(Math.Max(3, options.HeartbeatTimeoutSeconds)),
        Summary = summary,
        RetryPolicy = new RetryPolicy
        {
            InitialInterval = TimeSpan.FromSeconds(2),
            BackoffCoefficient = 2,
            MaximumInterval = TimeSpan.FromSeconds(20),
            MaximumAttempts = 12,
            NonRetryableErrorTypes = NonRetryable,
        },
    };
}
