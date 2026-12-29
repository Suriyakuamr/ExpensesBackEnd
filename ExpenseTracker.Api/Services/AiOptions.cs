namespace ExpenseTracker.Api.Services;

public class AiOptions
{
    public const string SectionName = "Ai";

    /// <summary>
    /// Supported: OpenAI, AzureOpenAI, OpenAICompatible, Ollama
    /// </summary>
    public string Provider { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Base URL, e.g. https://api.openai.com/v1 or https://&lt;resource&gt;.openai.azure.com or http://localhost:11434/v1
    /// </summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>
    /// Model or Azure deployment name, e.g. gpt-4o-mini, llama3.1, gemini-2.0-flash
    /// </summary>
    public string Model { get; set; } = string.Empty;

    public string AzureApiVersion { get; set; } = "2024-10-21";

    public int TimeoutSeconds { get; set; } = 30;

    public int MaxRetries { get; set; } = 2;

    public int MaxToolCalls { get; set; } = 6;

    public double Temperature { get; set; } = 0.2;

    public bool UseMcpServer { get; set; } = false;

    public string CurrencySymbol { get; set; } = "₹";

    public string TimeZoneId { get; set; } = "India Standard Time";

    public AiOptions ResolveFromEnvironment(IConfiguration config)
    {
        var opts = new AiOptions();
        config.GetSection(SectionName).Bind(opts);

        opts.Provider = FirstNonEmpty(
            opts.Provider,
            Environment.GetEnvironmentVariable("AI_PROVIDER"),
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY")) ? "AzureOpenAI" : null,
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")) ? "OpenAI" : null,
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OLLAMA_BASE_URL")) ? "Ollama" : null
        );

        opts.ApiKey = FirstNonEmpty(
            opts.ApiKey,
            Environment.GetEnvironmentVariable("AI_API_KEY"),
            Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
            Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY")
        );

        opts.Endpoint = FirstNonEmpty(
            opts.Endpoint,
            Environment.GetEnvironmentVariable("AI_ENDPOINT"),
            Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT"),
            Environment.GetEnvironmentVariable("OLLAMA_BASE_URL")
        );

        opts.Model = FirstNonEmpty(
            opts.Model,
            Environment.GetEnvironmentVariable("AI_MODEL"),
            Environment.GetEnvironmentVariable("OPENAI_MODEL"),
            Environment.GetEnvironmentVariable("AZURE_OPENAI_DEPLOYMENT")
        );

        opts.AzureApiVersion = FirstNonEmpty(
            opts.AzureApiVersion,
            Environment.GetEnvironmentVariable("AZURE_OPENAI_API_VERSION"),
            "2024-10-21"
        );

        if (string.IsNullOrWhiteSpace(opts.Provider))
            opts.Provider = "OpenAI";

        if (string.IsNullOrWhiteSpace(opts.Endpoint))
        {
            opts.Endpoint = opts.Provider.ToLowerInvariant() switch
            {
                "ollama" => "http://localhost:11434/v1",
                "openai" => "https://api.openai.com/v1",
                _ => string.Empty
            };
        }

        if (string.IsNullOrWhiteSpace(opts.Model))
        {
            opts.Model = opts.Provider.ToLowerInvariant() switch
            {
                "ollama" => "llama3.1",
                "openai" => "gpt-4o-mini",
                _ => string.Empty
            };
        }

        opts.TimeoutSeconds = Math.Clamp(opts.TimeoutSeconds, 5, 120);
        opts.MaxRetries = Math.Clamp(opts.MaxRetries, 0, 4);
        opts.MaxToolCalls = Math.Clamp(opts.MaxToolCalls, 1, 10);

        return opts;
    }

    public bool IsConfigured()
    {
        if (string.IsNullOrWhiteSpace(Model)) return false;
        if (string.Equals(Provider, "Ollama", StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(Endpoint);

        return !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(Endpoint);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return string.Empty;
    }
}

public class McpOptions
{
    public const string SectionName = "Mcp";
    public string ServerUrl { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 25;

    public McpOptions ResolveFromEnvironment(IConfiguration config)
    {
        var opts = new McpOptions();
        config.GetSection(SectionName).Bind(opts);
        var envUrl = Environment.GetEnvironmentVariable("MCP_SERVER_URL");
        if (string.IsNullOrWhiteSpace(opts.ServerUrl) && !string.IsNullOrWhiteSpace(envUrl))
            opts.ServerUrl = envUrl.Trim();
        opts.TimeoutSeconds = Math.Clamp(opts.TimeoutSeconds, 5, 90);
        return opts;
    }

    public bool IsConfigured() => !string.IsNullOrWhiteSpace(ServerUrl);
}
