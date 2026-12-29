using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ExpenseTracker.Api.Models;

namespace ExpenseTracker.Api.Services;

/// <summary>
/// Streamable HTTP MCP client implementing initialize, notifications/initialized,
/// tools/list, and tools/call over JSON-RPC 2.0.
/// Forwards authenticated user JWT via Authorization Bearer header (never in tool arguments).
/// </summary>
public class McpClientService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<McpClientService> _logger;

    private const string ProtocolVersion = "2025-03-26";

    public McpClientService(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        ILogger<McpClientService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _logger = logger;
    }

    public McpOptions CurrentOptions => new McpOptions().ResolveFromEnvironment(_config);

    public async Task<McpStatusDto> GetStatusAsync(string? userJwt = null, CancellationToken ct = default)
    {
        var opts = CurrentOptions;
        if (!opts.IsConfigured())
        {
            return new McpStatusDto(false, false, null, null, 0, "MCP_SERVER_URL is not configured.");
        }

        try
        {
            var baseUrl = NormalizeBaseUrl(opts.ServerUrl);
            var client = _httpClientFactory.CreateClient("McpClient");
            client.Timeout = TimeSpan.FromSeconds(Math.Min(opts.TimeoutSeconds, 10));

            using var healthResp = await client.GetAsync($"{baseUrl}/health", ct);
            if (!healthResp.IsSuccessStatusCode)
            {
                return new McpStatusDto(true, false, baseUrl, null, 0, $"MCP server /health returned {(int)healthResp.StatusCode}.");
            }

            var init = await SendJsonRpcAsync(opts, "initialize", new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "ExpenseTracker.Api", version = "2.0.0" }
            }, userJwt, ct);

            var negotiatedVersion = init.TryGetProperty("protocolVersion", out var pv) ? pv.GetString() : ProtocolVersion;
            var toolsResult = await SendJsonRpcAsync(opts, "tools/list", new { }, userJwt, ct);
            int toolCount = toolsResult.TryGetProperty("tools", out var toolsArr) && toolsArr.ValueKind == JsonValueKind.Array
                ? toolsArr.GetArrayLength()
                : 0;

            return new McpStatusDto(true, true, baseUrl, negotiatedVersion, toolCount);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MCP status check failed.");
            return new McpStatusDto(true, false, NormalizeBaseUrl(opts.ServerUrl), null, 0, ex.Message);
        }
    }

    public async Task<List<McpToolDto>> ListToolsAsync(string? userJwt = null, CancellationToken ct = default)
    {
        var opts = CurrentOptions;
        if (!opts.IsConfigured()) return new List<McpToolDto>();

        var result = await SendJsonRpcAsync(opts, "tools/list", new { }, userJwt, ct);
        var list = new List<McpToolDto>();
        if (result.TryGetProperty("tools", out var toolsArr) && toolsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in toolsArr.EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var desc = t.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(name))
                    list.Add(new McpToolDto(name, desc));
            }
        }
        return list;
    }

    public async Task<(bool IsError, string ContentText)> CallToolAsync(
        string toolName,
        object arguments,
        string? userJwt,
        CancellationToken ct = default)
    {
        var opts = CurrentOptions;
        if (!opts.IsConfigured())
            return (true, "MCP server is not configured.");

        var result = await SendJsonRpcAsync(opts, "tools/call", new
        {
            name = toolName,
            arguments
        }, userJwt, ct);

        bool isError = result.TryGetProperty("isError", out var ie) && ie.ValueKind == JsonValueKind.True;
        var textParts = new List<string>();

        if (result.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in contentArr.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                    textParts.Add(txt.GetString() ?? "");
            }
        }

        return (isError, string.Join("\n", textParts));
    }

    private async Task<JsonElement> SendJsonRpcAsync(
        McpOptions opts,
        string method,
        object @params,
        string? userJwt,
        CancellationToken ct)
    {
        var mcpUrl = BuildMcpEndpoint(opts.ServerUrl);
        var client = _httpClientFactory.CreateClient("McpClient");
        client.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds);

        var rpcPayload = new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method,
            @params
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, mcpUrl);
        req.Content = new StringContent(JsonSerializer.Serialize(rpcPayload), Encoding.UTF8, "application/json");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrWhiteSpace(userJwt))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userJwt);

        using var resp = await client.SendAsync(req, ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"MCP endpoint returned HTTP {(int)resp.StatusCode}: {raw}");

        // Streamable HTTP may return SSE ("data: {...}") or plain JSON
        var jsonPayload = ExtractJsonFromPossibleSse(raw);
        using var doc = JsonDocument.Parse(jsonPayload);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var err))
        {
            var errMsg = err.TryGetProperty("message", out var m) ? m.GetString() : err.GetRawText();
            throw new InvalidOperationException($"MCP error for '{method}': {errMsg}");
        }

        if (!root.TryGetProperty("result", out var result))
            throw new InvalidOperationException($"MCP response for '{method}' did not include a result object.");

        return result.Clone();
    }

    private static string ExtractJsonFromPossibleSse(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("{")) return trimmed;

        var dataLines = trimmed
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l[5..].Trim())
            .Where(l => l.StartsWith("{"))
            .ToList();

        return dataLines.LastOrDefault() ?? trimmed;
    }

    private static string NormalizeBaseUrl(string url)
    {
        var clean = url.Trim().TrimEnd('/');
        if (clean.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            clean = clean[..^4].TrimEnd('/');
        return clean;
    }

    private static string BuildMcpEndpoint(string url)
    {
        var clean = url.Trim().TrimEnd('/');
        return clean.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean}/mcp";
    }
}
