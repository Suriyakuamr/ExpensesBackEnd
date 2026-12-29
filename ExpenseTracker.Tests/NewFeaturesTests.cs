using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace ExpenseTracker.Tests;

internal class FakeLlmClient : ILlmClient
{
    public AiOptions CurrentOptions => new()
    {
        Provider = "TestProvider",
        Model = "test-llm-v1",
        Endpoint = "https://mock.local/v1",
        ApiKey = "test-key",
        MaxToolCalls = 6
    };

    public Func<IReadOnlyList<LlmMessage>, IReadOnlyList<AiToolDefinitionDto>, LlmCompletionResult>? Handler { get; set; }

    public Task<LlmCompletionResult> CompleteAsync(
        IReadOnlyList<LlmMessage> messages,
        IReadOnlyList<AiToolDefinitionDto> tools,
        CancellationToken ct = default)
    {
        if (Handler == null)
            throw new LlmException("No handler configured", "not_configured", false);
        return Task.FromResult(Handler(messages, tools));
    }
}

public class NewFeaturesTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public NewFeaturesTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, AuthResponse Auth)> RegisterAsync(WebApplicationFactory<Program> factory, string name)
    {
        var client = factory.CreateClient();
        var reg = await client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(name, $"{name.ToLower()}_{Guid.NewGuid():N}@test.com", "Password123!"));
        reg.EnsureSuccessStatusCode();
        var auth = await reg.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
        return (client, auth);
    }

    [Fact]
    public async Task LlmToolCalling_ExecutesBackendTools_UsesDbData_PassesHistory_AndHandlesErrors()
    {
        var fakeLlm = new FakeLlmClient();
        int callCount = 0;
        bool sawFollowUpHistory = false;

        fakeLlm.Handler = (messages, tools) =>
        {
            callCount++;
            Assert.True(tools.Count >= 18, "All expense tools should be provided to the LLM");

            if (messages.Any(m => m.Role == "user" && m.Content?.Contains("What about last month") == true))
            {
                sawFollowUpHistory = messages.Any(m => m.Role == "assistant" && m.Content?.Contains("2,600") == true);
                return new LlmCompletionResult("Checked follow-up history successfully.", new(), "stop", "TestProvider", "test-llm-v1");
            }

            if (messages.Any(m => m.Role == "user" && m.Content?.Contains("simulate rate limit") == true))
                throw new LlmException("Rate limited", "rate_limited", retryable: true);

            // Step 1: LLM decides to invoke GetMonthlyExpenses tool
            var toolMsg = messages.LastOrDefault(m => m.Role == "tool");
            if (toolMsg == null)
            {
                return new LlmCompletionResult(
                    null,
                    new List<LlmToolCall> { new("tc_1", "GetMonthlyExpenses", "{}") },
                    "tool_calls",
                    "TestProvider",
                    "test-llm-v1");
            }

            // Step 2: Tool returned REAL DB data (2600); LLM composes human-friendly reply
            using var doc = JsonDocument.Parse(toolMsg.Content!);
            var total = doc.RootElement.GetProperty("totalAmount").GetDecimal();
            return new LlmCompletionResult(
                $"You spent ₹{total:N2} this month.",
                new(),
                "stop",
                "TestProvider",
                "test-llm-v1");
        };

        using var llmFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILlmClient>();
                services.AddSingleton<ILlmClient>(fakeLlm);
            });
        });

        var (client, _) = await RegisterAsync(llmFactory, "LlmUser");
        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var food = cats!.First(c => c.CategoryName == "Food");
        var petrol = cats.First(c => c.CategoryName == "Petrol");

        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(petrol.CategoryId, 2000m, DateTime.Today, "Tank full", "UPI"));
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(food.CategoryId, 600m, DateTime.Today, "Lunch", "Card"));

        // Verify /api/ai/status reports configured LLM
        var status = await client.GetFromJsonAsync<AiStatusDto>("/api/ai/status");
        Assert.True(status!.Configured);
        Assert.Equal("TestProvider", status.Provider);

        // Turn 1: triggers real LLM -> tool call -> DB -> LLM reply + structured card
        var resp1 = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("How much did I spend this month?"));
        resp1.EnsureSuccessStatusCode();
        var r1 = await resp1.Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.False(r1!.IsError);
        Assert.Contains("2,600.00", r1.Reply);
        Assert.Contains("GetMonthlyExpenses", r1.ToolsUsed!);
        Assert.NotNull(r1.Card);
        Assert.Equal(2, callCount);

        // Turn 2: follow-up history forwarded to LLM
        var resp2 = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest(
            "What about last month?",
            History: new List<AiConversationMessage>
            {
                new("user", "How much did I spend this month?"),
                new("assistant", r1.Reply)
            }));
        resp2.EnsureSuccessStatusCode();
        Assert.True(sawFollowUpHistory);

        // Turn 3: LLM rate-limit error returns honest IsError + Retryable=true (NO fake answer!)
        var resp3 = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("simulate rate limit"));
        resp3.EnsureSuccessStatusCode();
        var r3 = await resp3.Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.True(r3!.IsError);
        Assert.True(r3.Retryable);
    }

    [Fact]
    public async Task All18ExpenseTools_ExecuteViaApi_AndEnforceUserIsolation()
    {
        var (clientA, _) = await RegisterAsync(_factory, "ToolsA");
        var (clientB, _) = await RegisterAsync(_factory, "ToolsB");

        var catsA = await clientA.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var food = catsA!.First(c => c.CategoryName == "Food");
        var travel = catsA.First(c => c.CategoryName == "Travel");

        await clientA.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(food.CategoryId, 1200m, DateTime.Today, "Pizza night", "UPI"));
        await clientA.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(travel.CategoryId, 800m, DateTime.Today.AddDays(-1), "Train ticket", "Card"));

        var tools = new[]
        {
            "GetTodayExpenses", "GetYesterdayExpenses", "GetExpensesByDate",
            "GetWeeklyExpenses", "GetMonthlyExpenses", "GetYearlyExpenses",
            "GetOverallExpenses", "GetCategoryWiseExpenses", "GetExpenseTransactions",
            "GetHighestExpenseCategory", "GetTopExpenseTransactions", "CompareMonthlyExpenses",
            "CompareWeeklyExpenses", "GetAverageMonthlyExpenses", "GetDailyExpenseTrend",
            "GetMonthlyExpenseTrend", "GetExpenseSummary", "SearchExpenses"
        };

        foreach (var t in tools)
        {
            var resp = await clientA.PostAsJsonAsync($"/api/ai/tools/{t}", new { arguments = new { query = "Pizza" } });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // User B must see 0 total in GetOverallExpenses (strict tenant isolation)
        var userBResp = await clientB.PostAsJsonAsync("/api/ai/tools/GetOverallExpenses", new { arguments = new { } });
        userBResp.EnsureSuccessStatusCode();
        var userBJson = await userBResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0m, userBJson.GetProperty("totalAmount").GetDecimal());
    }

    [Fact]
    public async Task ExcelReports_All7Types_Produce4FormattedSheets_AndValidateRanges_AndHandleEmpty()
    {
        var (client, _) = await RegisterAsync(_factory, "ReportUser");

        // Empty dataset check
        var emptyResp = await client.PostAsJsonAsync("/api/reports/export/xlsx", new ReportRequest("monthly", Year: 2026, Month: 12));
        emptyResp.EnsureSuccessStatusCode();
        var emptyBytes = await emptyResp.Content.ReadAsByteArrayAsync();
        using (var wb = new XLWorkbook(new MemoryStream(emptyBytes)))
        {
            Assert.Equal(4, wb.Worksheets.Count);
            Assert.Contains(wb.Worksheets, w => w.Name == "Expense Summary");
            Assert.Contains(wb.Worksheets, w => w.Name == "Transactions");
            Assert.Contains(wb.Worksheets, w => w.Name == "Category Analysis");
            Assert.Contains(wb.Worksheets, w => w.Name == "Monthly Analysis");
        }

        // Populate data including potential formula-injection description
        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var food = cats!.First(c => c.CategoryName == "Food");
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(food.CategoryId, 750m, DateTime.Today, "=SUM(A1:A2)", "UPI"));

        foreach (var type in new[] { "daily", "weekly", "monthly", "yearly", "category", "overall" })
        {
            var resp = await client.PostAsJsonAsync("/api/reports/export/xlsx", new ReportRequest(type, Date: DateTime.Today, Year: DateTime.Today.Year, Month: DateTime.Today.Month));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // Custom report + verify formula injection sanitized
        var customResp = await client.PostAsJsonAsync("/api/reports/export/xlsx",
            new ReportRequest("custom", StartDate: DateTime.Today.AddDays(-5), EndDate: DateTime.Today));
        customResp.EnsureSuccessStatusCode();
        using (var wb = new XLWorkbook(new MemoryStream(await customResp.Content.ReadAsByteArrayAsync())))
        {
            var txSheet = wb.Worksheet("Transactions");
            var cell = txSheet.Cell(2, 2);
            Assert.False(cell.HasFormula);
            Assert.Equal(XLDataType.Text, cell.DataType);
            Assert.Equal("=SUM(A1:A2)", cell.GetString());
        }

        // Invalid custom date range must return 400
        var badRange = await client.PostAsJsonAsync("/api/reports/export/xlsx",
            new ReportRequest("custom", StartDate: DateTime.Today, EndDate: DateTime.Today.AddDays(-5)));
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);

        // Google export when not connected must return honest error + FallbackAvailable=true
        var gResp = await client.PostAsJsonAsync("/api/reports/export/google", new ReportRequest("monthly"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, gResp.StatusCode);
        var gJson = await gResp.Content.ReadFromJsonAsync<GoogleReportExportResponse>();
        Assert.False(gJson!.Success);
        Assert.True(gJson.FallbackAvailable);
        Assert.Equal("google_not_connected", gJson.ErrorCode);
    }

    [Fact]
    public async Task DashboardOverview_AndValidation_AndSignedGoogleState_Work()
    {
        var (client, _) = await RegisterAsync(_factory, "OverviewUser");
        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var food = cats!.First(c => c.CategoryName == "Food");
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(food.CategoryId, 500m, DateTime.Today, "Brunch", "UPI"));

        var ov = await client.GetFromJsonAsync<DashboardOverviewDto>("/api/dashboard/overview");
        Assert.NotNull(ov);
        Assert.Equal(500m, ov!.TotalAllTime);
        Assert.Equal(500m, ov.TodayTotal);
        Assert.Equal(500m, ov.MonthTotal);
        Assert.Single(ov.RecentTransactions);

        // Invalid month must return 400 instead of 500
        var badMonth = await client.GetAsync("/api/dashboard/monthly?year=2026&month=15");
        Assert.Equal(HttpStatusCode.BadRequest, badMonth.StatusCode);

        // Invalid custom range must return 400
        var badRange = await client.GetAsync("/api/dashboard/range?startDate=2026-12-20&endDate=2026-12-01");
        Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);

        // Tampered OAuth state redirects to error
        var noRedirectClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var callbackResp = await noRedirectClient.GetAsync("/api/google/callback?code=abc&state=tampered");
        Assert.Equal(HttpStatusCode.Redirect, callbackResp.StatusCode);
        Assert.Contains("google=error", callbackResp.Headers.Location?.ToString() ?? "");
    }
}
