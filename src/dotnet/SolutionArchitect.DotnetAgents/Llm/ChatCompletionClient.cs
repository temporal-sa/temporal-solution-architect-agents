using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Core;
using Azure.Identity;
using SolutionArchitect.Contracts;
using Temporalio.Exceptions;

namespace SolutionArchitect.DotnetAgents.Llm;

/// <summary>LLM settings from environment variables (the same variables the Python worker reads).</summary>
public sealed class LlmSettings
{
    private static readonly (string Prefix, long Input, long Output)[] DefaultPrices =
    {
        ("claude-fable", 10000, 50000),
        ("claude-opus", 4000, 20000),
        ("claude-sonnet", 2000, 10000),
        ("claude-haiku", 100, 500),
        ("gpt-4.1-mini", 400, 1600),
        ("gpt-4.1", 2000, 8000),
    };

    /// <summary>anthropic | openai | azure_openai | mock</summary>
    public string Provider { get; init; } = "anthropic";

    public string BaseUrl { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = "";
    public bool UseEntraId { get; init; }
    public string TokenScope { get; init; } = "https://cognitiveservices.azure.com/.default";
    public string AnthropicVersion { get; init; } = "2026-10-21";

    /// <summary>Anthropic output_config.effort (low | medium | high | xhigh | max); empty = model default.</summary>
    public string Effort { get; init; } = "low";

    /// <summary>OpenAI-compatible providers only; never sent to Anthropic.</summary>
    public string Temperature { get; init; } = "";

    public int MaxTokens { get; init; } = 16000;
    public int TimeoutSeconds { get; init; } = 180;

    /// <summary>Illustrative list prices (micro-USD per 1K tokens) used for the "model cost" figures in the UI.</summary>
    public long InputPricePer1KMicroUsd { get; init; } = 2000;

    public long OutputPricePer1KMicroUsd { get; init; } = 10000;

    public bool IsMock => Provider == "mock";

    public string Label => IsMock ? "mock agents (offline)" : $"{Provider} ({Model})";

    public string ApiKeyVariable => Provider switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "openai" => "OPENAI_API_KEY",
        _ => "AZURE_OPENAI_API_KEY",
    };

    public static LlmSettings FromEnvironment()
    {
        var provider = DotEnv.Get("LLM_PROVIDER", "anthropic").ToLowerInvariant();
        provider = provider switch
        {
            "claude" => "anthropic",
            "azure" or "aoai" => "azure_openai",
            _ => provider,
        };

        string baseUrl = "", apiKey = "", model = "mock-architect-v1";
        switch (provider)
        {
            case "anthropic":
                baseUrl = DotEnv.Get("ANTHROPIC_BASE_URL", "https://api.anthropic.com").TrimEnd('/');
                apiKey = DotEnv.Get("ANTHROPIC_API_KEY");
                model = DotEnv.Get("ANTHROPIC_MODEL", "claude-sonnet-5-5");
                break;
            case "openai":
                baseUrl = DotEnv.Get("OPENAI_BASE_URL", "https://api.openai.com/v1").TrimEnd('/');
                apiKey = DotEnv.Get("OPENAI_API_KEY");
                model = DotEnv.Get("OPENAI_MODEL", "gpt-4.1");
                break;
            case "azure_openai":
                var endpoint = DotEnv.Get("AZURE_OPENAI_ENDPOINT").TrimEnd('/');
                baseUrl = endpoint.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase) ? endpoint : $"{endpoint}/openai/v1";
                apiKey = DotEnv.Get("AZURE_OPENAI_API_KEY");
                model = DotEnv.Get("AZURE_OPENAI_DEPLOYMENT", "gpt-4.1");
                break;
            case "mock":
                break;
            default:
                throw new InvalidOperationException($"Unknown LLM_PROVIDER '{provider}' (use anthropic, openai, azure_openai or mock)");
        }

        var prices = DefaultPrices.FirstOrDefault(p => model.StartsWith(p.Prefix, StringComparison.Ordinal));
        var defaultIn = prices.Prefix == null ? 2000 : prices.Input;
        var defaultOut = prices.Prefix == null ? 8000 : prices.Output;
        return new LlmSettings
        {
            Provider = provider,
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Model = model,
            // Entra ID: Azure OpenAI, or Claude in Microsoft Foundry (ANTHROPIC_BASE_URL=https://<resource>.services.ai.azure.com/anthropic).
            UseEntraId = provider switch
            {
                "azure_openai" => DotEnv.Get("AZURE_OPENAI_AUTH", "key").Equals("entra", StringComparison.OrdinalIgnoreCase),
                "anthropic" => DotEnv.Get("ANTHROPIC_AUTH", "key").Equals("entra", StringComparison.OrdinalIgnoreCase),
                _ => false,
            },
            TokenScope = provider == "anthropic"
                ? DotEnv.Get("ANTHROPIC_TOKEN_SCOPE", "https://ai.azure.com/.default")
                : DotEnv.Get("AZURE_OPENAI_TOKEN_SCOPE", "https://cognitiveservices.azure.com/.default"),
            AnthropicVersion = DotEnv.Get("ANTHROPIC_VERSION", "2026-10-21"),
            Effort = DotEnv.Get("LLM_EFFORT", "low").ToLowerInvariant(),
            Temperature = DotEnv.Get("LLM_TEMPERATURE"),
            MaxTokens = int.TryParse(DotEnv.Get("LLM_MAX_TOKENS", "16000"), out var mt) ? mt : 16000,
            TimeoutSeconds = int.TryParse(DotEnv.Get("LLM_TIMEOUT_SECONDS", "180"), out var t) ? t : 180,
            InputPricePer1KMicroUsd = long.TryParse(DotEnv.Get("LLM_PRICE_INPUT_PER_1K_MICRO_USD"), out var pi) ? pi : defaultIn,
            OutputPricePer1KMicroUsd = long.TryParse(DotEnv.Get("LLM_PRICE_OUTPUT_PER_1K_MICRO_USD"), out var po) ? po : defaultOut,
        };
    }
}

public static class PromptLibrary
{
    private static readonly ConcurrentDictionary<string, JsonNode> Schemas = new();

    public static string Load(string name) => File.ReadAllText(DemoPaths.Combine("prompts", $"{name}.md"));

    /// <summary>JSON schema shared with the Python worker (prompts/schemas/*.json). Returns a fresh copy.</summary>
    public static JsonNode Schema(string name) =>
        Schemas.GetOrAdd(name, n => JsonNode.Parse(File.ReadAllText(DemoPaths.Combine("prompts", "schemas", $"{n}.json")))!)
            .DeepClone();
}

public sealed record ChatResult(JsonObject Json, long InputTokens, long OutputTokens);

/// <summary>
/// Provider-neutral LLM client with schema-enforced JSON output:
/// <list type="bullet">
/// <item><b>anthropic</b> (default): Claude via the Messages API, <c>output_config.format</c> = JSON schema, <c>output_config.effort</c>.</item>
/// <item><b>openai</b> / <b>azure_openai</b>: chat completions with a strict <c>json_schema</c> response format.</item>
/// </list>
/// HTTP failures become Temporal ApplicationFailureExceptions so the workflow's retry policy decides what happens.
/// Swap this class for an SDK, Microsoft.Extensions.AI or Microsoft Agent Framework - the Activity around it,
/// and therefore the durability, stays the same.
/// </summary>
public sealed class ChatCompletionClient
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static AccessToken? cachedToken;
    private readonly LlmSettings settings;

    public ChatCompletionClient(LlmSettings settings)
    {
        this.settings = settings;
    }

    public async Task<ChatResult> CompleteJsonAsync(
        string systemPrompt, string userContent, string schemaName, Action onWaiting, CancellationToken cancellationToken, int? maxTokens = null)
    {
        if (string.IsNullOrEmpty(settings.ApiKey) && !settings.UseEntraId)
        {
            throw new ApplicationFailureException(
                $"LLM_PROVIDER={settings.Provider} but {settings.ApiKeyVariable} is not set (see .env.example)",
                errorType: "ConfigurationError",
                nonRetryable: true);
        }

        using var request = await BuildRequestAsync(systemPrompt, userContent, schemaName, maxTokens, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        HttpResponseMessage response;
        try
        {
            var send = Http.SendAsync(request, timeout.Token);
            while (!send.IsCompleted)
            {
                await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
                if (!send.IsCompleted)
                {
                    onWaiting();
                }
            }

            response = await send;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ApplicationFailureException($"Model call timed out after {settings.TimeoutSeconds}s", errorType: "ModelTimeoutError");
        }
        catch (HttpRequestException ex)
        {
            throw new ApplicationFailureException($"Model call failed: {ex.Message}", errorType: "ModelServiceError");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw MapError(response, text);
            }

            var root = JsonNode.Parse(text)?.AsObject()
                       ?? throw new ApplicationFailureException("Empty model response", errorType: "InvalidModelOutputError");
            return settings.Provider == "anthropic" ? ParseAnthropic(root) : ParseOpenAi(root);
        }
    }

    private async Task<HttpRequestMessage> BuildRequestAsync(
        string systemPrompt, string userContent, string schemaName, int? maxTokens, CancellationToken cancellationToken)
    {
        var schema = PromptLibrary.Schema(schemaName);
        JsonObject body;
        string url;
        if (settings.Provider == "anthropic")
        {
            var outputConfig = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema },
            };
            if (!string.IsNullOrEmpty(settings.Effort))
            {
                outputConfig["effort"] = settings.Effort;
            }

            body = new JsonObject
            {
                ["model"] = settings.Model,
                ["max_tokens"] = maxTokens ?? settings.MaxTokens,
                ["system"] = systemPrompt,
                ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = userContent } },
                ["output_config"] = outputConfig,
            };
            url = $"{settings.BaseUrl}/v1/messages";
        }
        else
        {
            body = new JsonObject
            {
                ["model"] = settings.Model,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = userContent },
                },
                ["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = schemaName, ["strict"] = true, ["schema"] = schema },
                },
            };
            if (double.TryParse(settings.Temperature, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var temperature))
            {
                body["temperature"] = temperature;
            }

            url = $"{settings.BaseUrl}/chat/completions";
        }

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        switch (settings.Provider)
        {
            case "anthropic" when settings.UseEntraId:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetEntraTokenAsync(cancellationToken));
                request.Headers.Add("anthropic-version", settings.AnthropicVersion);
                break;
            case "anthropic":
                request.Headers.Add("x-api-key", settings.ApiKey);
                request.Headers.Add("anthropic-version", settings.AnthropicVersion);
                break;
            case "azure_openai" when settings.UseEntraId:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetEntraTokenAsync(cancellationToken));
                break;
            case "azure_openai":
                request.Headers.Add("api-key", settings.ApiKey);
                break;
            default:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
                break;
        }

        return request;
    }

    private ChatResult ParseAnthropic(JsonObject root)
    {
        var stop = root["stop_reason"]?.GetValue<string>();
        if (stop == "refusal")
        {
            throw new ApplicationFailureException("Claude declined to answer this request (stop_reason=refusal)", errorType: "ModelRefusalError", nonRetryable: true);
        }

        if (stop == "max_tokens")
        {
            throw new ApplicationFailureException(
                $"Model output hit max_tokens ({settings.MaxTokens}) before the JSON was complete; raise LLM_MAX_TOKENS or lower LLM_EFFORT",
                errorType: "ModelOutputTruncated",
                nonRetryable: true);
        }

        var text = new StringBuilder();
        foreach (var block in root["content"]?.AsArray() ?? new JsonArray())
        {
            if (block?["type"]?.GetValue<string>() == "text")
            {
                text.Append(block["text"]?.GetValue<string>());
            }
        }

        var usage = root["usage"];
        return new ChatResult(ExtractJson(text.ToString()), usage?["input_tokens"]?.GetValue<long>() ?? 0, usage?["output_tokens"]?.GetValue<long>() ?? 0);
    }

    private static ChatResult ParseOpenAi(JsonObject root)
    {
        var choice = root["choices"]?[0];
        var message = choice?["message"];
        var refusal = message?["refusal"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(refusal))
        {
            throw new ApplicationFailureException($"Model refused: {refusal}", errorType: "ModelRefusalError", nonRetryable: true);
        }

        if (choice?["finish_reason"]?.GetValue<string>() == "length")
        {
            throw new ApplicationFailureException("Model output hit the token limit before the JSON was complete", errorType: "ModelOutputTruncated", nonRetryable: true);
        }

        var usage = root["usage"];
        return new ChatResult(
            ExtractJson(message?["content"]?.GetValue<string>() ?? string.Empty),
            usage?["prompt_tokens"]?.GetValue<long>() ?? 0,
            usage?["completion_tokens"]?.GetValue<long>() ?? 0);
    }

    private static ApplicationFailureException MapError(HttpResponseMessage response, string body)
    {
        var detail = body.Length > 400 ? body[..400] : body;
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            if (error is JsonObject e)
            {
                detail = $"{e["type"]?.ToString() ?? e["code"]?.ToString()}: {e["message"]}";
            }
        }
        catch (JsonException)
        {
            // keep raw body
        }

        var code = (int)response.StatusCode;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return new ApplicationFailureException($"Model rate limited (HTTP 429): {detail}", errorType: "RateLimitError");
        }

        if (code >= 500)
        {
            // Includes Anthropic's 529 "overloaded".
            return new ApplicationFailureException($"Model service error (HTTP {code}): {detail}", errorType: "ModelServiceError");
        }

        return new ApplicationFailureException(
            $"Model request rejected (HTTP {code}): {detail}",
            errorType: "ModelRequestError",
            nonRetryable: code is 400 or 401 or 403 or 404);
    }

    private static JsonObject ExtractJson(string content)
    {
        var start = content.IndexOf('{', StringComparison.Ordinal);
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            throw new ApplicationFailureException("Model output did not contain a JSON object", errorType: "InvalidModelOutputError");
        }

        try
        {
            return JsonNode.Parse(content[start..(end + 1)])?.AsObject()
                   ?? throw new ApplicationFailureException("Model output was empty JSON", errorType: "InvalidModelOutputError");
        }
        catch (JsonException ex)
        {
            throw new ApplicationFailureException($"Model output was not valid JSON: {ex.Message}", errorType: "InvalidModelOutputError");
        }
    }

    private async Task<string> GetEntraTokenAsync(CancellationToken cancellationToken)
    {
        if (cachedToken is { } token && token.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            return token.Token;
        }

        var fresh = await new DefaultAzureCredential().GetTokenAsync(new TokenRequestContext(new[] { settings.TokenScope }), cancellationToken);
        cachedToken = fresh;
        return fresh.Token;
    }
}
