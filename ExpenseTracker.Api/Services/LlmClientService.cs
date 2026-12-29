using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExpenseTracker.Api.Services;

public class LlmException : Exception
{
    public string ErrorCode { get; }
    public bool Retryable { get; }

    public LlmException(string message, string errorCode, bool retryable = false, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
        Retryable = retryable;
    }
}

public record LlmToolCall(string Id, string Name, string ArgumentsJson);

public record LlmMessage(
    string Role,
    string? Content = null,
    string? ToolCallId = null,
    string? Name = null,
    List<LlmToolCall>? ToolCalls = null
);

public record LlmCompletionResult(
    string? Content,
    List<LlmToolCall> ToolCalls,
    string FinishReason,
    string Provider,
    string Model
);

public interface ILlmClient
{
    AiOptions CurrentOptions { get; }
    Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<Models.AiToolDefinitionDto> tools,
        CancellationToken ct = default);
}

public class OpenAiCompatibleLlmClient : ILlmClient
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<OpenAiCompatibleLlmClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public OpenAiCompatibleLlmClient(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<OpenAiCompatibleLlmClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    public AiOptions CurrentOptions => new AiOptions().ResolveFromEnvironment(_config);

    public async Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<Models.AiToolDefinitionDto> tools,
        CancellationToken ct = default)
    {
        var opts = CurrentOptions;
        if (!opts.IsConfigured())
        {
            throw new LlmException(
                "No LLM provider is configured. Set AI_PROVIDER, AI_API_KEY, AI_MODEL (and AI_ENDPOINT for Azure/compatible/Ollama) in backend environment variables.",
                "not_configured",
                retryable: false);
        }

        var requestUrl = BuildChatCompletionsUrl(opts);
        var payload = BuildRequestPayload(opts, messages, tools);
        var jsonBody = JsonSerializer.Serialize(payload, JsonOpts);

        var client = _httpClientFactory.CreateClient("LlmClient");
        client.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds);

        Exception? lastException = null;
        for (int attempt = 0; attempt <= opts.MaxRetries; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, requestUrl);
                req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                if (string.Equals(opts.Provider, "AzureOpenAI", StringComparison.OrdinalIgnoreCase))
                {
                    req.Headers.Add("api-key", opts.ApiKey);
                }
                else if (!string.IsNullOrWhiteSpace(opts.ApiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);
                }

                using var resp = await client.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    lastException = new LlmException("The AI model is currently rate-limited. Please wait a moment and retry.", "rate_limited", retryable: true);
                    if (attempt < opts.MaxRetries)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)), ct);
                        continue;
                    }
                    throw lastException;
                }

                if ((int)resp.StatusCode >= 500)
                {
                    lastException = new LlmException($"AI provider returned a temporary server error ({(int)resp.StatusCode}). Please try again.", "provider_error", retryable: true);
                    if (attempt < opts.MaxRetries)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt)), ct);
                        continue;
                    }
                    throw lastException;
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                {
                    _logger.LogWarning("LLM provider authentication failed with status {Status} for provider {Provider}.", (int)resp.StatusCode, opts.Provider);
                    throw new LlmException("AI provider rejected the configured API credentials. Verify AI_API_KEY and permissions on the backend.", "auth_failed", retryable: false);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var errDetail = TryExtractErrorMessage(body);
                    _logger.LogWarning("LLM call failed ({Status}) for {Provider}: {Detail}", (int)resp.StatusCode, opts.Provider, errDetail);
                    throw new LlmException($"AI model request failed ({(int)resp.StatusCode}): {errDetail}", "request_failed", retryable: false);
                }

                return ParseResponse(body, opts);
            }
            catch (LlmException)
            {
                throw;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                lastException = new LlmException("The AI model took too long to respond. Please try again.", "timeout", retryable: true, ex);
                if (attempt < opts.MaxRetries) continue;
                throw lastException;
            }
            catch (HttpRequestException ex)
            {
                lastException = new LlmException($"Could not reach the configured AI provider ({opts.Provider}).", "network_error", retryable: true, ex);
                if (attempt < opts.MaxRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * Math.Pow(2, attempt)), ct);
                    continue;
                }
                throw lastException;
            }
        }

        throw lastException ?? new LlmException("AI request failed.", "unknown", retryable: true);
    }

    private static string BuildChatCompletionsUrl(AiOptions opts)
    {
        var baseUrl = opts.Endpoint.TrimEnd('/');
        if (string.Equals(opts.Provider, "AzureOpenAI", StringComparison.OrdinalIgnoreCase))
        {
            if (baseUrl.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return baseUrl;
            return $"{baseUrl}/openai/deployments/{Uri.EscapeDataString(opts.Model)}/chat/completions?api-version={Uri.EscapeDataString(opts.AzureApiVersion)}";
        }

        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return baseUrl;

        return $"{baseUrl}/chat/completions";
    }

    private static object BuildRequestPayload(
        AiOptions opts,
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<Models.AiToolDefinitionDto> tools)
    {
        var formattedMessages = messages.Select(m =>
        {
            var dict = new Dictionary<string, object?> { ["role"] = m.Role };
            if (m.Content != null) dict["content"] = m.Content;
            else if (m.ToolCalls is { Count: > 0 }) dict["content"] = null;

            if (!string.IsNullOrWhiteSpace(m.ToolCallId))
                dict["tool_call_id"] = m.ToolCallId;

            if (!string.IsNullOrWhiteSpace(m.Name))
                dict["name"] = m.Name;

            if (m.ToolCalls is { Count: > 0 })
            {
                dict["tool_calls"] = m.ToolCalls.Select(tc => new
                {
                    id = tc.Id,
                    type = "function",
                    function = new
                    {
                        name = tc.Name,
                        arguments = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                    }
                }).ToList();
            }
            return dict;
        }).ToList();

        var formattedTools = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = t.ParametersSchema
            }
        }).ToList();

        var payload = new Dictionary<string, object?>
        {
            ["messages"] = formattedMessages,
            ["temperature"] = opts.Temperature
        };

        // Azure OpenAI identifies model by deployment in the URL
        if (!string.Equals(opts.Provider, "AzureOpenAI", StringComparison.OrdinalIgnoreCase))
            payload["model"] = opts.Model;

        if (formattedTools.Count > 0)
        {
            payload["tools"] = formattedTools;
            payload["tool_choice"] = "auto";
        }

        return payload;
    }

    private static LlmCompletionResult ParseResponse(string json, AiOptions opts)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new LlmException("AI model returned an empty response.", "empty_response", retryable: true);

        var choice = choices[0];
        var finishReason = choice.TryGetProperty("finish_reason", out var fr) ? (fr.GetString() ?? "stop") : "stop";
        var msg = choice.GetProperty("message");

        string? content = null;
        if (msg.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            content = contentEl.GetString();

        var toolCalls = new List<LlmToolCall>();
        if (msg.TryGetProperty("tool_calls", out var tcArray) && tcArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var tc in tcArray.EnumerateArray())
            {
                var id = tc.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N");
                if (!tc.TryGetProperty("function", out var fn)) continue;
                var name = fn.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "") : "";
                var argsJson = fn.TryGetProperty("arguments", out var argsEl)
                    ? (argsEl.ValueKind == JsonValueKind.String ? argsEl.GetString() ?? "{}" : argsEl.GetRawText())
                    : "{}";

                if (!string.IsNullOrWhiteSpace(name))
                    toolCalls.Add(new LlmToolCall(id, name, argsJson));
            }
        }

        return new LlmCompletionResult(content, toolCalls, finishReason, opts.Provider, opts.Model);
    }

    private static string TryExtractErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? "Unknown error";
                if (err.TryGetProperty("message", out var msg)) return msg.GetString() ?? "Unknown error";
            }
        }
        catch
        {
            // ignore non-JSON errors
        }
        return string.IsNullOrWhiteSpace(body) ? "Unknown error" : body[..Math.Min(200, body.Length)];
    }
}
