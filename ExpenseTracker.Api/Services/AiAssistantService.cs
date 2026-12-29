using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

/// <summary>
/// Genuine LLM-orchestrated expense assistant.
/// Flow: User Question -> LLM (with conversation history & tool schemas) ->
///       Tool Selection -> Secure ExpenseToolsService (or MCP Server) ->
///       Structured DB Results -> LLM -> Grounded Natural-Language Answer.
/// Never silently falls back to hardcoded answers when the LLM is unavailable.
/// </summary>
public class AiAssistantService
{
    private readonly ILlmClient _llm;
    private readonly ExpenseToolsService _tools;
    private readonly McpClientService _mcp;
    private readonly AuditLogService _audit;
    private readonly ILogger<AiAssistantService> _logger;

    private static readonly JsonSerializerOptions SerializerOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public AiAssistantService(
        ILlmClient llm,
        ExpenseToolsService tools,
        McpClientService mcp,
        AuditLogService audit,
        ILogger<AiAssistantService> logger)
    {
        _llm = llm;
        _tools = tools;
        _mcp = mcp;
        _audit = audit;
        _logger = logger;
    }

    public AiStatusDto GetStatus()
    {
        var opts = _llm.CurrentOptions;
        var mcpOpts = _mcp.CurrentOptions;
        bool configured = opts.IsConfigured();
        string endpointDisplay = string.IsNullOrWhiteSpace(opts.Endpoint) ? "not set" : opts.Endpoint;

        string message = configured
            ? $"Connected configuration ready: {opts.Provider} ({opts.Model})."
            : "No LLM API key or local model endpoint is configured. Set AI_PROVIDER, AI_API_KEY, and AI_MODEL in backend environment variables (or OLLAMA_BASE_URL for local Ollama).";

        return new AiStatusDto(
            configured,
            opts.Provider,
            string.IsNullOrWhiteSpace(opts.Model) ? "unconfigured" : opts.Model,
            endpointDisplay,
            opts.UseMcpServer && mcpOpts.IsConfigured(),
            mcpOpts.IsConfigured() ? mcpOpts.ServerUrl : null,
            message);
    }

    public async Task<AiChatResponse> ProcessMessageAsync(
        int userId,
        AiChatRequest req,
        AppDbContext db,
        string? userJwt = null,
        CancellationToken ct = default)
    {
        if (req.ConfirmAction && req.PendingAction != null)
            return await ExecuteConfirmedActionAsync(userId, req.PendingAction, db, ct);

        var opts = _llm.CurrentOptions;
        if (!opts.IsConfigured())
        {
            return new AiChatResponse(
                "AI Assistant is currently unavailable because no LLM provider is configured on the backend. " +
                "Please configure AI_PROVIDER (OpenAI, AzureOpenAI, OpenAICompatible, or Ollama), AI_API_KEY, and AI_MODEL in your server environment variables.",
                false,
                null,
                null,
                IsError: true,
                Retryable: false,
                AiConfigured: false,
                Provider: opts.Provider,
                Model: opts.Model);
        }

        var today = ExpenseToolsService.GetUserLocalToday(opts.TimeZoneId);
        var userCategories = await db.Categories
            .AsNoTracking()
            .Where(c => c.UserId == userId && c.IsActive)
            .OrderBy(c => c.CategoryName)
            .Select(c => c.CategoryName)
            .ToListAsync(ct);

        var messages = new List<LlmMessage>
        {
            new("system", BuildSystemPrompt(today, opts.CurrencySymbol, userCategories))
        };

        // Include bounded multi-turn conversation history for follow-up questions
        if (req.History is { Count: > 0 })
        {
            foreach (var h in req.History.TakeLast(12))
            {
                var role = h.Role?.Trim().ToLowerInvariant();
                if ((role == "user" || role == "assistant") && !string.IsNullOrWhiteSpace(h.Content))
                {
                    var bounded = h.Content.Length > 2000 ? h.Content[..2000] : h.Content;
                    messages.Add(new LlmMessage(role, bounded));
                }
            }
        }

        messages.Add(new LlmMessage("user", req.Message.Trim()));

        var toolDefinitions = ExpenseToolsService.GetToolDefinitions();
        var toolsUsed = new List<string>();
        AiPendingAction? pendingAction = null;
        object? lastStructuredData = null;
        AiStructuredCard? lastCard = null;

        try
        {
            _logger.LogInformation("Processing LLM chat turn for UserId={UserId} via {Provider}/{Model} (history={HistoryCount})",
                userId, opts.Provider, opts.Model, req.History?.Count ?? 0);

            for (int step = 0; step < opts.MaxToolCalls; step++)
            {
                var completion = await _llm.CompleteAsync(messages, toolDefinitions, ct);

                if (completion.ToolCalls.Count == 0)
                {
                    var finalReply = string.IsNullOrWhiteSpace(completion.Content)
                        ? "I checked your expense data, but the AI model returned an empty reply. Please try asking again."
                        : completion.Content.Trim();

                    return new AiChatResponse(
                        finalReply,
                        RequiresConfirmation: pendingAction != null,
                        PendingAction: pendingAction,
                        Data: lastStructuredData,
                        IsError: false,
                        Retryable: false,
                        AiConfigured: true,
                        Provider: completion.Provider,
                        Model: completion.Model,
                        ToolsUsed: toolsUsed.Distinct().ToList(),
                        FollowUpSuggestions: BuildFollowUpSuggestions(toolsUsed),
                        Card: lastCard);
                }

                // Append assistant message with tool calls
                messages.Add(new LlmMessage("assistant", completion.Content, ToolCalls: completion.ToolCalls));

                foreach (var tc in completion.ToolCalls)
                {
                    toolsUsed.Add(tc.Name);
                    var toolResultObj = await DispatchToolAsync(userId, tc.Name, tc.ArgumentsJson, today, userJwt, opts, ct);

                    var jsonResult = JsonSerializer.Serialize(toolResultObj, SerializerOpts);
                    messages.Add(new LlmMessage("tool", jsonResult, ToolCallId: tc.Id, Name: tc.Name));

                    using var doc = JsonDocument.Parse(jsonResult);
                    var root = doc.RootElement;

                    if (tc.Name is "PrepareAddExpense" or "PrepareCreateCategory")
                    {
                        if (root.TryGetProperty("requiresConfirmation", out var reqConf) && reqConf.ValueKind == JsonValueKind.True &&
                            root.TryGetProperty("pendingAction", out var paEl))
                        {
                            pendingAction = JsonSerializer.Deserialize<AiPendingAction>(paEl.GetRawText(), new JsonSerializerOptions
                            {
                                PropertyNameCaseInsensitive = true
                            });
                        }
                    }
                    else
                    {
                        lastStructuredData = ExtractTransactionsOrData(root);
                        var candidateCard = BuildStructuredCard(tc.Name, root, opts.CurrencySymbol);
                        if (candidateCard != null) lastCard = candidateCard;
                    }
                }
            }

            // Reached max tool call iterations — ask LLM one final time without tools
            var wrapUp = await _llm.CompleteAsync(messages, Array.Empty<AiToolDefinitionDto>(), ct);
            return new AiChatResponse(
                wrapUp.Content?.Trim() ?? "I gathered your expense data but hit the tool step limit. Please narrow your question.",
                RequiresConfirmation: pendingAction != null,
                PendingAction: pendingAction,
                Data: lastStructuredData,
                IsError: false,
                Retryable: false,
                AiConfigured: true,
                Provider: wrapUp.Provider,
                Model: wrapUp.Model,
                ToolsUsed: toolsUsed.Distinct().ToList(),
                FollowUpSuggestions: BuildFollowUpSuggestions(toolsUsed),
                Card: lastCard);
        }
        catch (LlmException ex)
        {
            _logger.LogWarning("LLM error ({Code}) for UserId={UserId}: {Message}", ex.ErrorCode, userId, ex.Message);
            return new AiChatResponse(
                ex.Message,
                false,
                null,
                null,
                IsError: true,
                Retryable: ex.Retryable,
                AiConfigured: ex.ErrorCode != "not_configured",
                Provider: opts.Provider,
                Model: opts.Model,
                ToolsUsed: toolsUsed.Distinct().ToList());
        }
    }

    private async Task<object> DispatchToolAsync(
        int userId,
        string toolName,
        string argumentsJson,
        DateTime today,
        string? userJwt,
        AiOptions opts,
        CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            args = doc.RootElement.Clone();
        }
        catch
        {
            return new { error = "Invalid JSON tool arguments returned by model." };
        }

        // Route read-only expense tools through MCP server when explicitly enabled and reachable
        if (opts.UseMcpServer && _mcp.CurrentOptions.IsConfigured() && !string.IsNullOrWhiteSpace(userJwt) &&
            !toolName.StartsWith("Prepare", StringComparison.OrdinalIgnoreCase))
        {
            var mcpToolName = ToSnakeCase(toolName);
            try
            {
                var argDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(args.GetRawText()) ?? new();
                var (isErr, contentText) = await _mcp.CallToolAsync(mcpToolName, argDict, userJwt, ct);
                if (!isErr && !string.IsNullOrWhiteSpace(contentText))
                {
                    using var mcpDoc = JsonDocument.Parse(contentText);
                    return mcpDoc.RootElement.Clone();
                }
                _logger.LogWarning("MCP tool {Tool} returned error or empty content; falling back to direct backend service.", mcpToolName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MCP call failed for {Tool}; falling back to direct backend service.", mcpToolName);
            }
        }

        return await _tools.ExecuteToolAsync(userId, toolName, args, today);
    }

    private async Task<AiChatResponse> ExecuteConfirmedActionAsync(
        int userId,
        AiPendingAction action,
        AppDbContext db,
        CancellationToken ct)
    {
        if (action.ActionType == "CreateCategory" && !string.IsNullOrWhiteSpace(action.CategoryName))
        {
            var name = action.CategoryName.Trim();
            var exists = await db.Categories.AnyAsync(c => c.UserId == userId && c.CategoryName.ToLower() == name.ToLower(), ct);
            if (exists)
                return new AiChatResponse($"Category '{name}' already exists.", false, null, null);

            var cat = new Category
            {
                UserId = userId,
                CategoryName = name,
                Icon = "tag",
                Color = "#6366f1",
                IsActive = true
            };
            db.Categories.Add(cat);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(userId, "AiCreateCategory", "Category", cat.CategoryId.ToString(), $"Created category via AI confirmation: {cat.CategoryName}");
            return new AiChatResponse($"Category '{cat.CategoryName}' has been created.", false, null, cat);
        }

        if (action.ActionType == "AddExpense")
        {
            if (!action.Amount.HasValue || action.Amount.Value <= 0)
                return new AiChatResponse("Cannot save expense without a valid positive amount.", false, null, null, IsError: true);

            if (!action.CategoryId.HasValue)
                return new AiChatResponse("Cannot save expense without a valid category.", false, null, null, IsError: true);

            var cat = await db.Categories.FirstOrDefaultAsync(c => c.CategoryId == action.CategoryId.Value && c.UserId == userId, ct);
            if (cat == null)
                return new AiChatResponse("Selected category was not found for your account.", false, null, null, IsError: true);

            var date = (action.ExpenseDate ?? DateTime.Today).Date;
            var now = DateTime.UtcNow;
            var expense = new Expense
            {
                UserId = userId,
                CategoryId = cat.CategoryId,
                Amount = action.Amount.Value,
                ExpenseDate = date,
                Description = string.IsNullOrWhiteSpace(action.Description) ? cat.CategoryName : action.Description.Trim(),
                PaymentMethod = string.IsNullOrWhiteSpace(action.PaymentMethod) ? "UPI" : action.PaymentMethod.Trim(),
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Expenses.Add(expense);
            await db.SaveChangesAsync(ct);
            await _audit.LogAsync(userId, "AiAddExpense", "Expense", expense.ExpenseId.ToString(), $"Recorded expense via AI confirmation ({cat.CategoryName})");

            return new AiChatResponse(
                $"Your {cat.CategoryName} expense of ₹{expense.Amount:N2} has been recorded for {date:dd MMM yyyy}.",
                false,
                null,
                new { expense.ExpenseId, Category = cat.CategoryName, expense.Amount, Date = date.ToString("yyyy-MM-dd") });
        }

        return new AiChatResponse("Unsupported confirmation action.", false, null, null, IsError: true);
    }

    private static string BuildSystemPrompt(DateTime today, string currency, List<string> categories)
    {
        var catList = categories.Count > 0 ? string.Join(", ", categories) : "none yet";
        return $"""
            You are MyExpenses AI, a precise, helpful personal finance assistant embedded in the MyExpenses application.
            Today's date is {today:yyyy-MM-dd} ({today:dddd, dd MMMM yyyy}). Primary currency: INR ({currency}).
            The authenticated user's active categories are: {catList}.

            STRICT ACCURACY & SECURITY RULES:
            1. NEVER invent, estimate, or fabricate transactions, categories, totals, percentages, or dates.
            2. ALWAYS call the provided backend tools to fetch actual recorded data from the database before answering any question about spending, categories, comparisons, trends, or transactions.
            3. You do NOT have SQL access and NEVER ask for or trust a user ID from the user message. All tools are automatically scoped to the authenticated user.
            4. If tool results show no recorded expenses (hasData=false or totalAmount=0), tell the user clearly that no expenses were found for that period.
            5. For analytical or money-saving recommendations, clearly separate ACTUAL recorded figures from SUGGESTIONS/ESTIMATES.
            6. If a user's question is ambiguous (missing category, unclear timeframe, or multiple interpretations), ask a brief clarifying question instead of guessing.
            7. Understand follow-up context from previous turns (e.g., "What about last month?", "Only food", "Compare it with the previous year").
            8. When the user asks to record/add an expense or create a category, call PrepareAddExpense or PrepareCreateCategory so the user can review and confirm before saving.
            9. Keep answers clear, concise, friendly, and formatted nicely using {currency} with comma grouping (e.g., {currency}12,450.00).
            """;
    }

    private static object? ExtractTransactionsOrData(JsonElement root)
    {
        if (root.TryGetProperty("transactions", out var txArr) && txArr.ValueKind == JsonValueKind.Array)
        {
            return JsonSerializer.Deserialize<List<object>>(txArr.GetRawText());
        }
        if (root.TryGetProperty("topTransactions", out var topArr) && topArr.ValueKind == JsonValueKind.Array)
        {
            return JsonSerializer.Deserialize<List<object>>(topArr.GetRawText());
        }
        return JsonSerializer.Deserialize<object>(root.GetRawText());
    }

    private static AiStructuredCard? BuildStructuredCard(string toolName, JsonElement root, string currency)
    {
        if (root.TryGetProperty("error", out _)) return null;
        if (root.TryGetProperty("hasData", out var hd) && hd.ValueKind == JsonValueKind.False) return null;

        try
        {
            if (toolName == "CompareMonthlyExpenses" && root.TryGetProperty("period1", out var p1) && root.TryGetProperty("period2", out var p2))
            {
                var pct = root.GetProperty("percentageChange").GetDecimal();
                var diff = root.GetProperty("difference").GetDecimal();
                return new AiStructuredCard(
                    "Monthly Comparison",
                    "comparison",
                    new List<AiStructuredCardMetric>
                    {
                        new(p1.GetProperty("label").GetString() ?? "Current", FormatMoney(p1.GetProperty("totalAmount").GetDecimal(), currency)),
                        new(p2.GetProperty("label").GetString() ?? "Previous", FormatMoney(p2.GetProperty("totalAmount").GetDecimal(), currency)),
                        new("Change", $"{(diff >= 0 ? "+" : "")}{FormatMoney(diff, currency)}", $"{(pct >= 0 ? "+" : "")}{pct:0.#}%")
                    });
            }

            if (toolName == "CompareWeeklyExpenses" && root.TryGetProperty("thisWeek", out var tw) && root.TryGetProperty("lastWeek", out var lw))
            {
                var pct = root.GetProperty("percentageChange").GetDecimal();
                var diff = root.GetProperty("difference").GetDecimal();
                return new AiStructuredCard(
                    "Weekly Comparison",
                    "comparison",
                    new List<AiStructuredCardMetric>
                    {
                        new("This Week", FormatMoney(tw.GetProperty("totalAmount").GetDecimal(), currency)),
                        new("Last Week", FormatMoney(lw.GetProperty("totalAmount").GetDecimal(), currency)),
                        new("Change", $"{(diff >= 0 ? "+" : "")}{FormatMoney(diff, currency)}", $"{(pct >= 0 ? "+" : "")}{pct:0.#}%")
                    });
            }

            if (root.TryGetProperty("totalAmount", out var totEl))
            {
                var metrics = new List<AiStructuredCardMetric>
                {
                    new("Total", FormatMoney(totEl.GetDecimal(), currency))
                };
                if (root.TryGetProperty("transactionCount", out var cntEl))
                    metrics.Add(new("Transactions", cntEl.GetInt32().ToString()));
                if (root.TryGetProperty("averageDaily", out var avgEl))
                    metrics.Add(new("Avg / Day", FormatMoney(avgEl.GetDecimal(), currency)));
                else if (root.TryGetProperty("averageMonthlySpending", out var avgMoEl))
                    metrics.Add(new("Avg / Month", FormatMoney(avgMoEl.GetDecimal(), currency)));

                if (root.TryGetProperty("highestCategory", out var hc) && hc.ValueKind == JsonValueKind.Object)
                {
                    metrics.Add(new("Top Category", hc.GetProperty("category").GetString() ?? "Other",
                        FormatMoney(hc.GetProperty("totalAmount").GetDecimal(), currency)));
                }

                List<object>? catRows = null;
                if (root.TryGetProperty("categoryBreakdown", out var cb) && cb.ValueKind == JsonValueKind.Array && cb.GetArrayLength() > 0)
                {
                    catRows = JsonSerializer.Deserialize<List<object>>(cb.GetRawText())?.Take(6).ToList();
                }

                return new AiStructuredCard(
                    toolName switch
                    {
                        "GetTodayExpenses" => "Today's Spending",
                        "GetYesterdayExpenses" => "Yesterday's Spending",
                        "GetWeeklyExpenses" => "Weekly Summary",
                        "GetMonthlyExpenses" => root.TryGetProperty("monthName", out var mn) ? mn.GetString() ?? "Monthly Summary" : "Monthly Summary",
                        "GetYearlyExpenses" => root.TryGetProperty("year", out var yr) ? $"Year {yr.GetInt32()} Summary" : "Yearly Summary",
                        "GetOverallExpenses" => "Overall Expenses",
                        _ => "Expense Summary"
                    },
                    catRows is { Count: > 0 } ? "categories" : "summary",
                    metrics,
                    catRows);
            }
        }
        catch
        {
            // non-fatal UI card generation
        }

        return null;
    }

    private static List<string> BuildFollowUpSuggestions(List<string> toolsUsed)
    {
        if (toolsUsed.Contains("GetMonthlyExpenses") || toolsUsed.Contains("CompareMonthlyExpenses"))
            return new List<string> { "Show only food expenses", "What are my top 5 expenses this month?", "Compare with last month" };
        if (toolsUsed.Contains("GetTodayExpenses") || toolsUsed.Contains("GetYesterdayExpenses"))
            return new List<string> { "Which category did I spend the most on?", "How much did I spend this week?" };
        if (toolsUsed.Contains("GetYearlyExpenses") || toolsUsed.Contains("GetMonthlyExpenseTrend"))
            return new List<string> { "What is my average monthly spending?", "Which month had the highest expenses?" };

        return new List<string> { "Compare this month with last month", "Where can I reduce my spending?" };
    }

    private static string FormatMoney(decimal amount, string currency) =>
        $"{currency}{amount:N2}";

    private static string ToSnakeCase(string name)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
