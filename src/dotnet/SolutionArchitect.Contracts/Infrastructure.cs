using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Converters;

namespace SolutionArchitect.Contracts;

/// <summary>
/// JSON settings shared by every .NET process. snake_case keeps payloads identical to the Python
/// dataclasses, so .NET workflows and Python activities exchange the same JSON with no custom mapping.
/// </summary>
public static class TemporalJson
{
    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        WriteIndented = false,
    };

    /// <summary>Temporal data converter using the snake_case JSON settings above.</summary>
    public static DataConverter DataConverter { get; } = DataConverter.Default with
    {
        PayloadConverter = new SnakeCasePayloadConverter(),
    };
}

public sealed class SnakeCasePayloadConverter : DefaultPayloadConverter
{
    public SnakeCasePayloadConverter()
        : base(TemporalJson.Create())
    {
    }
}

/// <summary>Finds the repository root (the folder that contains scripts/democtl.py).</summary>
public static class DemoPaths
{
    private static readonly Lazy<string> Root = new(FindRoot);

    public static string RepoRoot => Root.Value;

    public static string Combine(params string[] parts) => Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray());

    private static string FindRoot()
    {
        var env = Environment.GetEnvironmentVariable("DEMO_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(Path.Combine(env, "scripts", "democtl.py")))
        {
            return Path.GetFullPath(env);
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "scripts", "democtl.py")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        return Directory.GetCurrentDirectory();
    }
}

/// <summary>Minimal .env loader (no dependency). Variables already set in the environment win.</summary>
public static class DotEnv
{
    public static void Load()
    {
        var path = DemoPaths.Combine(".env");
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var idx = line.IndexOf('=', StringComparison.Ordinal);
            if (idx <= 0)
            {
                continue;
            }

            var key = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim().Trim('"').Trim('\'');
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    public static string Get(string name, string fallback = "")
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}

/// <summary>
/// The configured model as the control plane reports it to the UI (never exposes keys). The agent workers
/// read the same variables in LlmSettings (.NET) and sa_agents/config.py (Python).
/// </summary>
public static class LlmEnvironment
{
    public static string Provider => DotEnv.Get("LLM_PROVIDER", "anthropic").ToLowerInvariant() switch
    {
        "claude" => "anthropic",
        "azure" or "aoai" => "azure_openai",
        var p => p,
    };

    public static string Model => Provider switch
    {
        "anthropic" => DotEnv.Get("ANTHROPIC_MODEL", "claude-sonnet-5-5"),
        "openai" => DotEnv.Get("OPENAI_MODEL", "gpt-4.1"),
        "azure_openai" => DotEnv.Get("AZURE_OPENAI_DEPLOYMENT", "gpt-4.1"),
        _ => string.Empty,
    };

    public static string ApiKeyVariable => Provider switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "openai" => "OPENAI_API_KEY",
        "azure_openai" => "AZURE_OPENAI_API_KEY",
        _ => string.Empty,
    };

    /// <summary>True when the provider has what it needs to make calls (always true for mock).</summary>
    public static bool Ready => Provider switch
    {
        "mock" => true,
        "azure_openai" => !string.IsNullOrEmpty(DotEnv.Get("AZURE_OPENAI_ENDPOINT")) &&
                          (!string.IsNullOrEmpty(DotEnv.Get(ApiKeyVariable)) ||
                           DotEnv.Get("AZURE_OPENAI_AUTH", "key").Equals("entra", StringComparison.OrdinalIgnoreCase)),
        "anthropic" => !string.IsNullOrEmpty(DotEnv.Get(ApiKeyVariable)) ||
                       DotEnv.Get("ANTHROPIC_AUTH", "key").Equals("entra", StringComparison.OrdinalIgnoreCase),
        "openai" => !string.IsNullOrEmpty(DotEnv.Get(ApiKeyVariable)),
        _ => false,
    };

    public static string SetupHint => Provider switch
    {
        "mock" => string.Empty,
        "azure_openai" => "Set AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_DEPLOYMENT and AZURE_OPENAI_API_KEY (or AZURE_OPENAI_AUTH=entra) in .env",
        "anthropic" or "openai" => $"Set {ApiKeyVariable} in .env",
        _ => "LLM_PROVIDER must be anthropic, openai, azure_openai or mock",
    };
}

/// <summary>
/// Builds a Temporal client from environment variables. Works unchanged against the local dev server,
/// a self-hosted cluster or Temporal Cloud (API key or mTLS).
/// </summary>
public static class TemporalEnvironment
{
    public static string Address => DotEnv.Get("TEMPORAL_ADDRESS", "localhost:7233");

    public static string Namespace => DotEnv.Get("TEMPORAL_NAMESPACE", "default");

    public static TemporalClientConnectOptions CreateOptions(string identity, ILoggerFactory? loggerFactory = null)
    {
        var options = new TemporalClientConnectOptions(Address)
        {
            Namespace = Namespace,
            Identity = identity,
            DataConverter = TemporalJson.DataConverter,
        };
        if (loggerFactory != null)
        {
            options.LoggerFactory = loggerFactory;
        }

        var apiKey = DotEnv.Get("TEMPORAL_API_KEY");
        var certPath = DotEnv.Get("TEMPORAL_TLS_CERT");
        var keyPath = DotEnv.Get("TEMPORAL_TLS_KEY");
        if (!string.IsNullOrEmpty(apiKey))
        {
            options.ApiKey = apiKey;
            options.Tls = new TlsOptions();
        }
        else if (!string.IsNullOrEmpty(certPath) && !string.IsNullOrEmpty(keyPath))
        {
            options.Tls = new TlsOptions
            {
                ClientCert = File.ReadAllBytes(certPath),
                ClientPrivateKey = File.ReadAllBytes(keyPath),
            };
        }

        return options;
    }

    /// <summary>Connects, retrying until the Temporal Service is reachable (it may still be starting).</summary>
    public static async Task<TemporalClient> ConnectWithRetryAsync(
        string identity, ILoggerFactory? loggerFactory = null, CancellationToken cancellationToken = default)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                return await TemporalClient.ConnectAsync(CreateOptions(identity, loggerFactory));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine($"[{identity}] Temporal Service not reachable at {Address} ({ex.Message}); retrying in {delay.TotalSeconds:0}s");
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
            }
        }
    }
}
