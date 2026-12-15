using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using ExpenseTracker.Api.Models;
using Xunit;

namespace ExpenseTracker.Tests;

public class ExpenseTrackerTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public ExpenseTrackerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private async Task<(HttpClient Client, AuthResponse Auth)> RegisterAndAuthAsync(string name, string email)
    {
        var client = _factory.CreateClient();
        var regResp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(name, email, "Password123!"));
        regResp.EnsureSuccessStatusCode();
        var auth = await regResp.Content.ReadFromJsonAsync<AuthResponse>();
        Assert.NotNull(auth);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
        return (client, auth);
    }

    private async Task<HttpClient> LoginAdminAsync()
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin@expensetracker.local", "Admin@123"));
        resp.EnsureSuccessStatusCode();
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
        return client;
    }

    [Fact]
    public async Task Auth_RegisterAndLogin_Works()
    {
        var (_, auth) = await RegisterAndAuthAsync("Alice", $"alice_{Guid.NewGuid()}@test.com");
        Assert.Equal("User", auth.User.Role);
        Assert.True(auth.User.IsActive);
    }

    [Fact]
    public async Task RoleBasedAuthorization_NormalUserCannotAccessAdmin_SuperAdminCan()
    {
        var (userClient, _) = await RegisterAndAuthAsync("Bob", $"bob_{Guid.NewGuid()}@test.com");
        var forbiddenResp = await userClient.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);

        var adminClient = await LoginAdminAsync();
        var okResp = await adminClient.GetAsync("/api/admin/users");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
    }

    [Fact]
    public async Task UserDataIsolation_CannotReadOrModifyOtherUsersExpenses()
    {
        var (clientA, _) = await RegisterAndAuthAsync("UserA", $"usera_{Guid.NewGuid()}@test.com");
        var (clientB, _) = await RegisterAndAuthAsync("UserB", $"userb_{Guid.NewGuid()}@test.com");

        var catsA = await clientA.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        Assert.NotNull(catsA);
        var petrolA = catsA!.First(c => c.CategoryName == "Petrol");

        var createResp = await clientA.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(
            petrolA.CategoryId, 400m, DateTime.Today, "Bike fuel", "UPI"));
        createResp.EnsureSuccessStatusCode();
        var created = await createResp.Content.ReadFromJsonAsync<ExpenseDto>();

        // User B must not see or edit User A's expense
        var listB = await clientB.GetFromJsonAsync<List<ExpenseDto>>("/api/expenses");
        Assert.DoesNotContain(listB!, e => e.ExpenseId == created!.ExpenseId);

        var getRespB = await clientB.GetAsync($"/api/expenses/{created!.ExpenseId}");
        Assert.Equal(HttpStatusCode.NotFound, getRespB.StatusCode);
    }

    [Fact]
    public async Task ExpenseCrud_And_CustomCategory_And_Summaries_CalculateAccurately()
    {
        var (client, _) = await RegisterAndAuthAsync("CalcUser", $"calc_{Guid.NewGuid()}@test.com");

        // Create custom category
        var catResp = await client.PostAsJsonAsync("/api/categories", new CreateCategoryRequest("Bike Maintenance", "wrench", "#f59e0b"));
        catResp.EnsureSuccessStatusCode();
        var customCat = await catResp.Content.ReadFromJsonAsync<CategoryDto>();
        Assert.Equal("Bike Maintenance", customCat!.CategoryName);

        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var petrol = cats!.First(c => c.CategoryName == "Petrol");

        var today = DateTime.Today;
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(petrol.CategoryId, 400m, today, "Fuel", "UPI"));
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(customCat.CategoryId, 850m, today, "Oil change", "Cash"));

        var todaySummary = await client.GetFromJsonAsync<TodaySummaryDto>("/api/dashboard/today");
        Assert.Equal(1250m, todaySummary!.TotalAmount);
        Assert.Equal(2, todaySummary.TransactionCount);
        Assert.Equal(850m, todaySummary.HighestExpense!.Amount);

        var weekly = await client.GetFromJsonAsync<WeeklySummaryDto>("/api/dashboard/weekly");
        Assert.True(weekly!.TotalAmount >= 1250m);

        var monthly = await client.GetFromJsonAsync<MonthlySummaryDto>($"/api/dashboard/monthly?year={today.Year}&month={today.Month}");
        Assert.Equal(1250m, monthly!.TotalAmount);

        var yearly = await client.GetFromJsonAsync<YearlySummaryDto>($"/api/dashboard/yearly?year={today.Year}");
        Assert.Equal(1250m, yearly!.TotalAmount);
    }

    [Fact]
    public async Task ExcelImport_DetectsMonthsSummaryRowsAndDuplicates_AndRejectsInvalidFiles()
    {
        var (client, _) = await RegisterAndAuthAsync("ExcelUser", $"excel_{Guid.NewGuid()}@test.com");
        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var personalCare = cats!.First(c => c.CategoryName == "Personal Care");

        // Build a 2026.xlsx-style workbook
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("2026");
        ws.Cell(1, 1).Value = "Description";
        ws.Cell(1, 2).Value = "January";
        ws.Cell(1, 3).Value = "February";
        ws.Cell(1, 4).Value = "March";

        ws.Cell(2, 1).Value = "Sallon";
        ws.Cell(2, 2).Value = 150;
        ws.Cell(3, 1).Value = "Finished.Recharged";
        ws.Cell(3, 3).Value = 299;
        ws.Cell(4, 1).Value = "Trip";
        ws.Cell(4, 4).Value = 2000;
        ws.Cell(5, 1).Value = "Petrol";
        ws.Cell(5, 2).Value = 400;
        ws.Cell(5, 3).Value = 500;
        ws.Cell(5, 4).Value = 600;
        ws.Cell(6, 1).Value = "Monthly Total";
        ws.Cell(6, 2).Value = 550;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        var bytes = ms.ToArray();

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", "2026.xlsx");

        var previewResp = await client.PostAsync("/api/import/preview", form);
        previewResp.EnsureSuccessStatusCode();
        var preview = await previewResp.Content.ReadFromJsonAsync<ExcelPreviewResponse>();

        Assert.Contains("January", preview!.DetectedMonthColumns);
        Assert.Contains(preview.Candidates, c => c.RawDescription == "Sallon" && c.Amount == 150m && !c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.IsSummaryRow); // Petrol summary & Monthly Total flagged

        // Confirm import of Sallon
        var confirmReq = new ConfirmImportRequest(
            "2026.xlsx",
            preview.FileHash,
            new List<ApprovedImportRow>
            {
                new(2, personalCare.CategoryId, 150m, new DateTime(2026, 1, 10), "Sallon", "UPI")
            }
        );
        var confirmResp = await client.PostAsJsonAsync("/api/import/confirm", confirmReq);
        confirmResp.EnsureSuccessStatusCode();
        var result = await confirmResp.Content.ReadFromJsonAsync<ImportResultDto>();
        Assert.Equal(1, result!.SuccessfulRecords);

        // Duplicate detection on re-import
        var dupResp = await client.PostAsJsonAsync("/api/import/confirm", confirmReq);
        dupResp.EnsureSuccessStatusCode();
        var dupResult = await dupResp.Content.ReadFromJsonAsync<ImportResultDto>();
        Assert.Equal(0, dupResult!.SuccessfulRecords);
        Assert.Equal(1, dupResult.FailedRecords);

        // Invalid spreadsheet data
        using var badForm = new MultipartFormDataContent();
        badForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("not an excel file")), "file", "bad.xlsx");
        var badResp = await client.PostAsync("/api/import/preview", badForm);
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
    }

    [Fact]
    public async Task AiAssistant_RecordsExpenseAndQueriesTotalsFromDb()
    {
        var (client, _) = await RegisterAndAuthAsync("AiUser", $"ai_{Guid.NewGuid()}@test.com");

        var addResp = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("I spent ₹400 on petrol today."));
        addResp.EnsureSuccessStatusCode();
        var addResult = await addResp.Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.False(addResult!.RequiresConfirmation);
        Assert.Contains("400", addResult.Reply);

        var queryResp = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("How much did I spend on petrol this month?"));
        queryResp.EnsureSuccessStatusCode();
        var queryResult = await queryResp.Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("400", queryResult!.Reply);

        var compareResp = await client.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("Compare this month with last month."));
        compareResp.EnsureSuccessStatusCode();
        var compareResult = await compareResp.Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("400", compareResult!.Reply);
    }

    [Fact]
    public async Task GoogleAuth_StatusAndTokenIsolation_Works()
    {
        var (client, _) = await RegisterAndAuthAsync("GoogleUser", $"g_{Guid.NewGuid()}@test.com");
        var statusResp = await client.GetAsync("/api/google/status");
        statusResp.EnsureSuccessStatusCode();
        var json = await statusResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("connected").GetBoolean());

        var tokenResp = await client.GetAsync("/api/google/token");
        Assert.Equal(HttpStatusCode.NotFound, tokenResp.StatusCode);
    }

    [Fact]
    public async Task ExcelImport_HandlesReal2026Layout_CompoundCellsAndSummaryRows()
    {
        var (client, _) = await RegisterAndAuthAsync("Real2026", $"real2026_{Guid.NewGuid()}@test.com");

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Sheet1");
        ws.Cell(1, 1).Value = "JANUARY";
        ws.Cell(1, 2).Value = "FEBRUARY";
        ws.Cell(1, 3).Value = "OCTOBER";

        ws.Cell(2, 1).Value = 300;
        ws.Cell(2, 2).Value = "Sallon(100)";
        ws.Cell(2, 3).Value = "1027 Sallon(122)";
        ws.Cell(3, 1).Value = "50.Finished.Recharged(999)";
        ws.Cell(3, 3).Value = "5266.3(Trip)";

        // Row 4: unlabeled monthly total row (350, 100, 6415.3)
        ws.Cell(4, 1).Value = 1349;
        ws.Cell(4, 2).Value = 100;
        ws.Cell(4, 3).Value = 6415.3;

        // Row 5: Petrol summary row
        ws.Cell(5, 1).Value = "Petrol: 2130";
        ws.Cell(5, 2).Value = 2170;
        ws.Cell(5, 3).Value = 1700;

        using var ms = new MemoryStream();
        wb.SaveAs(ms);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(ms.ToArray()), "file", "2026.xlsx");

        var previewResp = await client.PostAsync("/api/import/preview", form);
        previewResp.EnsureSuccessStatusCode();
        var preview = await previewResp.Content.ReadFromJsonAsync<ExcelPreviewResponse>();

        Assert.Contains(preview!.Candidates, c => c.RawDescription == "Sallon" && c.Amount == 122m && !c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.Amount == 1027m && !c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.RawDescription == "Finished.Recharged" && c.Amount == 999m && !c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.RawDescription == "Trip" && c.Amount == 5266.3m && !c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.Amount == 1349m && c.IsSummaryRow);
        Assert.Contains(preview.Candidates, c => c.Amount == 2170m && c.IsSummaryRow);
    }

    [Fact]
    public async Task CategoryDelete_SucceedsWhenUnused_AndBlocksWhenExpensesExist()
    {
        var (client, _) = await RegisterAndAuthAsync("DelCat", $"delcat_{Guid.NewGuid()}@test.com");

        var createResp = await client.PostAsJsonAsync("/api/categories", new CreateCategoryRequest("TempCat", "tag", "#6366f1"));
        createResp.EnsureSuccessStatusCode();
        var tempCat = await createResp.Content.ReadFromJsonAsync<CategoryDto>();

        var delOk = await client.DeleteAsync($"/api/categories/{tempCat!.CategoryId}");
        Assert.Equal(HttpStatusCode.NoContent, delOk.StatusCode);

        // Create another category and attach an expense
        var createResp2 = await client.PostAsJsonAsync("/api/categories", new CreateCategoryRequest("UsedCat", "tag", "#6366f1"));
        createResp2.EnsureSuccessStatusCode();
        var usedCat = await createResp2.Content.ReadFromJsonAsync<CategoryDto>();

        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(usedCat!.CategoryId, 100m, DateTime.Today, "Test", "UPI"));
        var delBlocked = await client.DeleteAsync($"/api/categories/{usedCat.CategoryId}");
        Assert.Equal(HttpStatusCode.BadRequest, delBlocked.StatusCode);
    }

    [Fact]
    public async Task PieChartEndpoint_CalculatesPercentagesAndFiltersCorrectly_AndHandlesEmptyData()
    {
        var (client, _) = await RegisterAndAuthAsync("PieUser", $"pie_{Guid.NewGuid()}@test.com");

        // Empty data check
        var emptyPie = await client.GetFromJsonAsync<JsonElement>("/api/dashboard/pie?period=month");
        Assert.Equal(0m, emptyPie.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(0, emptyPie.GetProperty("categories").GetArrayLength());

        var cats = await client.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var petrol = cats!.First(c => c.CategoryName == "Petrol");
        var food = cats.First(c => c.CategoryName == "Food");
        var shopping = cats.First(c => c.CategoryName == "Shopping");
        var travel = cats.First(c => c.CategoryName == "Travel");

        var today = DateTime.Today;
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(petrol.CategoryId, 2000m, today, "Fuel", "UPI"));
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(food.CategoryId, 1500m, today, "Lunch", "UPI"));
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(shopping.CategoryId, 1000m, today, "Shoes", "Card"));
        await client.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(travel.CategoryId, 500m, today, "Bus", "Cash"));

        var pieToday = await client.GetFromJsonAsync<JsonElement>("/api/dashboard/pie?period=today");
        Assert.Equal(5000m, pieToday.GetProperty("totalAmount").GetDecimal());
        var pieCats = pieToday.GetProperty("categories").EnumerateArray().ToList();
        Assert.Equal(4, pieCats.Count);
        Assert.Equal("Petrol", pieCats[0].GetProperty("categoryName").GetString());
        Assert.Equal(40m, pieCats[0].GetProperty("percentage").GetDecimal());
        Assert.Equal(30m, pieCats[1].GetProperty("percentage").GetDecimal());
        Assert.Equal(20m, pieCats[2].GetProperty("percentage").GetDecimal());
        Assert.Equal(10m, pieCats[3].GetProperty("percentage").GetDecimal());

        // Custom range filter check
        var startStr = today.AddDays(-1).ToString("yyyy-MM-dd");
        var endStr = today.ToString("yyyy-MM-dd");
        var pieCustom = await client.GetFromJsonAsync<JsonElement>($"/api/dashboard/pie?period=custom&startDate={startStr}&endDate={endStr}");
        Assert.Equal(5000m, pieCustom.GetProperty("totalAmount").GetDecimal());
    }

    [Fact]
    public async Task AiAssistant_HandlesNaturalLanguageQueries_AndEnforcesAuthAndIsolation()
    {
        // Unauthenticated request must fail
        var anonClient = _factory.CreateClient();
        var unauthResp = await anonClient.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("How much did I spend today?"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        var (clientA, _) = await RegisterAndAuthAsync("AiUserA", $"aia_{Guid.NewGuid()}@test.com");
        var (clientB, _) = await RegisterAndAuthAsync("AiUserB", $"aib_{Guid.NewGuid()}@test.com");

        // Empty DB response
        var emptyRes = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("Summary last 2 weeks expenses")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("no recorded expenses", emptyRes!.Reply, StringComparison.OrdinalIgnoreCase);

        var catsA = await clientA.GetFromJsonAsync<List<CategoryDto>>("/api/categories");
        var petrolA = catsA!.First(c => c.CategoryName == "Petrol");
        var foodA = catsA.First(c => c.CategoryName == "Food");

        await clientA.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(petrolA.CategoryId, 2000m, DateTime.Today, "Tank full", "UPI"));
        await clientA.PostAsJsonAsync("/api/expenses", new CreateExpenseRequest(foodA.CategoryId, 600m, DateTime.Today.AddDays(-5), "Dinner", "UPI"));

        // Last 2 weeks summary
        var twoWeeks = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("Summary last 2 weeks expenses")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("2,600", twoWeeks!.Reply);

        // Highest spending category
        var highestCat = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("What is my highest spending category?")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("Petrol", highestCat!.Reply);

        // Top 5 categories
        var top5 = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("What are my top 5 expense categories?")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("Petrol", top5!.Reply);
        Assert.Contains("Food", top5.Reply);

        // Latest 5 transactions
        var latest5 = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("Show my latest 5 transactions")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("2 transaction", latest5!.Reply);

        // Highest individual expense
        var highestExp = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("What was my highest individual expense?")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("2,000", highestExp!.Reply);

        // Unknown question fallback
        var unknown = await (await clientA.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("Tell me a joke about bananas")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("didn't quite catch that", unknown!.Reply, StringComparison.OrdinalIgnoreCase);

        // User B must not see User A's expenses
        var userBRes = await (await clientB.PostAsJsonAsync("/api/ai/chat", new AiChatRequest("How much did I spend today?")))
            .Content.ReadFromJsonAsync<AiChatResponse>();
        Assert.Contains("no recorded expenses", userBRes!.Reply, StringComparison.OrdinalIgnoreCase);
    }
}
