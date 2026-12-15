using System.Globalization;
using System.Text.RegularExpressions;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

public class AiAssistantService
{
    private readonly ILogger<AiAssistantService> _logger;

    private static readonly Dictionary<string, int> MonthLookup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["january"] = 1, ["jan"] = 1,
        ["february"] = 2, ["feb"] = 2,
        ["march"] = 3, ["mar"] = 3,
        ["april"] = 4, ["apr"] = 4,
        ["may"] = 5,
        ["june"] = 6, ["jun"] = 6,
        ["july"] = 7, ["jul"] = 7,
        ["august"] = 8, ["aug"] = 8,
        ["september"] = 9, ["sep"] = 9, ["sept"] = 9,
        ["october"] = 10, ["oct"] = 10,
        ["november"] = 11, ["nov"] = 11,
        ["december"] = 12, ["dec"] = 12
    };

    private static readonly Dictionary<string, int> WordNumbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10
    };

    public AiAssistantService(ILogger<AiAssistantService> logger)
    {
        _logger = logger;
    }

    public async Task<AiChatResponse> ProcessMessageAsync(int userId, AiChatRequest req, AppDbContext db)
    {
        if (req.ConfirmAction && req.PendingAction != null)
            return await ExecuteConfirmedActionAsync(userId, req.PendingAction, db);

        var msg = req.Message.Trim();
        var lower = msg.ToLowerInvariant();
        _logger.LogInformation("AI chat request for UserId={UserId}: {Message}", userId, msg);

        // 1. Add a new category command
        var catMatch = Regex.Match(msg, @"(?:add|create)\s+(?:a\s+)?(?:new\s+)?category\s+(?:called|named)?\s*[""']?([a-zA-Z0-9\s\-&]+?)[""']?\.?$", RegexOptions.IgnoreCase);
        if (catMatch.Success)
        {
            var catName = catMatch.Groups[1].Value.Trim();
            var existing = await db.Categories.AsNoTracking().FirstOrDefaultAsync(c =>
                c.UserId == userId && c.CategoryName.ToLower() == catName.ToLower());
            if (existing != null)
                return new AiChatResponse($"Category '{existing.CategoryName}' already exists.", false, null, existing);

            var pending = new AiPendingAction("CreateCategory", null, catName, null, null, null, null);
            return new AiChatResponse($"Please confirm: Create new expense category '{catName}'?", true, pending, null);
        }

        // 2. Record an expense ("I spent ₹400 on petrol today" / "Spent 250 on food yesterday")
        if (Regex.IsMatch(lower, @"\b(spent|paid|add expense|record expense)\b") && !lower.Contains("how much") && !lower.Contains("compare"))
        {
            return await HandleAddExpenseIntentAsync(userId, msg, lower, db);
        }

        var userCategories = await db.Categories.AsNoTracking().Where(c => c.UserId == userId).ToListAsync();
        var matchedCat = FindCategoryInText(lower, userCategories);

        // 3. Compare monthly expenses ("Compare this month with last month", "Compare Food expenses between this month and last month")
        if (lower.Contains("compare") && (lower.Contains("month") || lower.Contains("last month")))
        {
            return await CompareMonthlyExpenses(userId, db, matchedCat);
        }

        // 4. Highest / top spending category ("What is my highest spending category?", "Which category consumes most of my money?", "What are my top five expense categories?")
        if ((lower.Contains("highest") || lower.Contains("top") || lower.Contains("most") || lower.Contains("biggest"))
            && (lower.Contains("category") || lower.Contains("categories") || lower.Contains("consumes")))
        {
            var (start, end, periodLabel) = ResolveDateRange(lower);
            int topN = ExtractCount(lower, defaultCount: lower.Contains("categories") || lower.Contains("top") ? 5 : 1);
            return await GetHighestExpenseCategory(userId, db, start, end, periodLabel, topN);
        }

        // 5. Highest individual expense ("What was my highest individual expense?")
        if (lower.Contains("highest") && (lower.Contains("expense") || lower.Contains("transaction") || lower.Contains("individual")))
        {
            var (start, end, periodLabel) = ResolveDateRange(lower);
            return await GetExpenseTransactions(userId, db, matchedCat, start, end, periodLabel, limit: 1, sortByAmountDesc: true);
        }

        // 6. Monthly spending trend ("Show my monthly spending trend")
        if (lower.Contains("trend") || (lower.Contains("monthly") && lower.Contains("breakdown")))
        {
            return await GetYearlyExpenses(userId, db, DateTime.Today.Year, includeTrendText: true);
        }

        // 7. Latest / recent / specific transactions ("Show my latest five transactions", "Find my Petrol expenses from December", "Show my shopping expenses", "Show my expenses yesterday", "Show my expenses for last week")
        if (lower.Contains("transaction") || lower.Contains("latest") || lower.Contains("recent") || lower.Contains("find ") || lower.Contains("show "))
        {
            var (start, end, periodLabel) = ResolveDateRange(lower);
            int limit = ExtractCount(lower, defaultCount: lower.Contains("latest") || lower.Contains("recent") ? 5 : 10);
            return await GetExpenseTransactions(userId, db, matchedCat, start, end, periodLabel, limit, sortByAmountDesc: false);
        }

        // 8. Category-wise query ("How much did I spend on Petrol this month?")
        if (matchedCat != null)
        {
            var (start, end, periodLabel) = ResolveDateRange(lower);
            return await GetCategoryWiseExpenses(userId, db, matchedCat, start, end, periodLabel);
        }

        // 9. General period queries & summaries ("Summary last 2 weeks expenses", "How much did I spend today?", "What is my total expense this month?", "How much did I spend this year?")
        if (lower.Contains("today") && !lower.Contains("last"))
            return await GetTodayExpenses(userId, db);

        if (lower.Contains("yesterday"))
            return await GetExpenseSummary(userId, db, DateTime.Today.AddDays(-1), DateTime.Today.AddDays(-1), "yesterday");

        if (Regex.IsMatch(lower, @"\b(summary|summarize|total|how much|spend|spent|expense|expenses|week|weeks|month|year|days)\b"))
        {
            var (start, end, periodLabel) = ResolveDateRange(lower);

            if (periodLabel == "this week" || periodLabel == "last week")
                return await GetWeeklyExpenses(userId, db, start, end, periodLabel);

            if (lower.Contains("this year") || lower.Contains("yearly"))
                return await GetYearlyExpenses(userId, db, DateTime.Today.Year, includeTrendText: false);

            return await GetExpenseSummary(userId, db, start, end, periodLabel);
        }

        return new AiChatResponse(
            "I didn't quite catch that. Try asking: 'How much did I spend today?', 'Summary last 2 weeks expenses', 'How much did I spend on Petrol this month?', 'What are my top 5 expense categories?', 'Show my latest 5 transactions', or 'Compare this month with last month'.",
            false,
            null,
            null
        );
    }

    // --- Structured Backend Functions (strictly scoped by authenticated userId) ---

    public async Task<AiChatResponse> GetTodayExpenses(int userId, AppDbContext db)
    {
        var today = DateTime.Today;
        return await GetExpenseSummary(userId, db, today, today, $"today ({today:dd MMM yyyy})");
    }

    public async Task<AiChatResponse> GetWeeklyExpenses(int userId, AppDbContext db, DateTime start, DateTime end, string periodLabel)
    {
        return await GetExpenseSummary(userId, db, start, end, periodLabel);
    }

    public async Task<AiChatResponse> GetMonthlyExpenses(int userId, AppDbContext db, int year, int month)
    {
        var start = new DateTime(year, month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        return await GetExpenseSummary(userId, db, start, end, start.ToString("MMMM yyyy"));
    }

    public async Task<AiChatResponse> GetYearlyExpenses(int userId, AppDbContext db, int year, bool includeTrendText)
    {
        var start = new DateTime(year, 1, 1);
        var end = new DateTime(year, 12, 31);

        var expenses = await db.Expenses
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .ToListAsync();

        var total = expenses.Sum(e => e.Amount);
        var monthly = Enumerable.Range(1, 12)
            .Select(m => new
            {
                month = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m),
                total = expenses.Where(e => e.ExpenseDate.Month == m).Sum(e => e.Amount),
                count = expenses.Count(e => e.ExpenseDate.Month == m)
            })
            .Where(x => x.total > 0)
            .ToList();

        if (expenses.Count == 0)
            return new AiChatResponse($"You have no recorded expenses in {year}.", false, null, new { year, total = 0m, monthly });

        var trendSummary = includeTrendText
            ? " Monthly breakdown: " + string.Join(", ", monthly.Select(m => $"{m.month}: ₹{m.total:N2}")) + "."
            : string.Empty;

        return new AiChatResponse(
            $"You spent ₹{total:N2} in {year} across {expenses.Count} transaction(s).{trendSummary}",
            false,
            null,
            new { year, total, transactionCount = expenses.Count, monthly }
        );
    }

    public async Task<AiChatResponse> GetCategoryWiseExpenses(int userId, AppDbContext db, Category category, DateTime start, DateTime end, string periodLabel)
    {
        var expenses = await db.Expenses
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.CategoryId == category.CategoryId && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .OrderByDescending(e => e.ExpenseDate)
            .ToListAsync();

        var total = expenses.Sum(e => e.Amount);
        if (expenses.Count == 0)
            return new AiChatResponse($"You have no {category.CategoryName} expenses for {periodLabel}.", false, null, new { category = category.CategoryName, period = periodLabel, total = 0m, count = 0 });

        return new AiChatResponse(
            $"You spent ₹{total:N2} on {category.CategoryName} for {periodLabel} across {expenses.Count} transaction(s).",
            false,
            null,
            new { category = category.CategoryName, period = periodLabel, total, count = expenses.Count }
        );
    }

    public async Task<AiChatResponse> GetExpenseTransactions(
        int userId,
        AppDbContext db,
        Category? category,
        DateTime start,
        DateTime end,
        string periodLabel,
        int limit,
        bool sortByAmountDesc)
    {
        var query = db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end);

        if (category != null)
            query = query.Where(e => e.CategoryId == category.CategoryId);

        query = sortByAmountDesc
            ? query.OrderByDescending(e => e.Amount).ThenByDescending(e => e.ExpenseDate)
            : query.OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.ExpenseId);

        var items = await query
            .Take(Math.Clamp(limit, 1, 25))
            .Select(e => new
            {
                e.ExpenseId,
                Category = e.Category != null ? e.Category.CategoryName : "Other",
                e.Amount,
                e.Description,
                e.PaymentMethod,
                Date = e.ExpenseDate.ToString("yyyy-MM-dd")
            })
            .ToListAsync();

        var catText = category != null ? $"{category.CategoryName} " : "";
        if (items.Count == 0)
            return new AiChatResponse($"You have no {catText}transactions recorded for {periodLabel}.", false, null, items);

        if (sortByAmountDesc && limit == 1)
        {
            var top = items[0];
            return new AiChatResponse(
                $"Your highest individual {catText}expense for {periodLabel} was ₹{top.Amount:N2} in {top.Category} on {top.Date}" +
                (string.IsNullOrWhiteSpace(top.Description) ? "." : $" ({top.Description})."),
                false,
                null,
                items
            );
        }

        var total = items.Sum(i => i.Amount);
        return new AiChatResponse(
            $"Found {items.Count} {catText}transaction(s) for {periodLabel} totaling ₹{total:N2}.",
            false,
            null,
            items
        );
    }

    public async Task<AiChatResponse> GetHighestExpenseCategory(int userId, AppDbContext db, DateTime start, DateTime end, string periodLabel, int topN)
    {
        var expenses = await db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .ToListAsync();

        if (expenses.Count == 0)
            return new AiChatResponse($"You have no recorded expenses for {periodLabel}.", false, null, Array.Empty<object>());

        var totalAll = expenses.Sum(e => e.Amount);
        var grouped = expenses
            .GroupBy(e => e.Category?.CategoryName ?? "Other")
            .Select(g => new
            {
                Category = g.Key,
                Total = g.Sum(x => x.Amount),
                Count = g.Count(),
                Percentage = totalAll > 0 ? Math.Round(g.Sum(x => x.Amount) / totalAll * 100m, 1) : 0m
            })
            .OrderByDescending(x => x.Total)
            .Take(Math.Clamp(topN, 1, 10))
            .ToList();

        if (topN == 1)
        {
            var top = grouped[0];
            return new AiChatResponse(
                $"Your highest spending category for {periodLabel} is {top.Category} at ₹{top.Total:N2} ({top.Percentage}% of total spending across {top.Count} transaction(s)).",
                false,
                null,
                grouped
            );
        }

        var summaryList = string.Join(", ", grouped.Select((c, idx) => $"{idx + 1}. {c.Category} (₹{c.Total:N2}, {c.Percentage}%)"));
        return new AiChatResponse(
            $"Your top {grouped.Count} expense categories for {periodLabel}: {summaryList}.",
            false,
            null,
            grouped
        );
    }

    public async Task<AiChatResponse> CompareMonthlyExpenses(int userId, AppDbContext db, Category? category)
    {
        var now = DateTime.Today;
        var curStart = new DateTime(now.Year, now.Month, 1);
        var curEnd = curStart.AddMonths(1).AddDays(-1);
        var prevStart = curStart.AddMonths(-1);
        var prevEnd = curStart.AddDays(-1);

        var curQuery = db.Expenses.AsNoTracking().Where(e => e.UserId == userId && e.ExpenseDate >= curStart && e.ExpenseDate <= curEnd);
        var prevQuery = db.Expenses.AsNoTracking().Where(e => e.UserId == userId && e.ExpenseDate >= prevStart && e.ExpenseDate <= prevEnd);

        if (category != null)
        {
            curQuery = curQuery.Where(e => e.CategoryId == category.CategoryId);
            prevQuery = prevQuery.Where(e => e.CategoryId == category.CategoryId);
        }

        var curTotal = await curQuery.SumAsync(e => (decimal?)e.Amount) ?? 0m;
        var prevTotal = await prevQuery.SumAsync(e => (decimal?)e.Amount) ?? 0m;

        var diff = curTotal - prevTotal;
        var pct = prevTotal > 0 ? Math.Round((diff / prevTotal) * 100m, 1) : (curTotal > 0 ? 100m : 0m);
        var trend = diff >= 0 ? $"up by ₹{diff:N2} (+{pct}%)" : $"down by ₹{Math.Abs(diff):N2} ({pct}%)";
        var catPrefix = category != null ? $"{category.CategoryName} spending " : "Total spending ";

        return new AiChatResponse(
            $"{catPrefix}this month ({curStart:MMMM yyyy}): ₹{curTotal:N2}. Last month ({prevStart:MMMM yyyy}): ₹{prevTotal:N2}. Spending is {trend}.",
            false,
            null,
            new { category = category?.CategoryName, currentMonthTotal = curTotal, previousMonthTotal = prevTotal, difference = diff, percentageChange = pct }
        );
    }

    public async Task<AiChatResponse> GetExpenseSummary(int userId, AppDbContext db, DateTime start, DateTime end, string periodLabel)
    {
        var expenses = await db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .ToListAsync();

        if (expenses.Count == 0)
            return new AiChatResponse($"You have no recorded expenses for {periodLabel}.", false, null, new { period = periodLabel, total = 0m, transactionCount = 0 });

        var total = expenses.Sum(e => e.Amount);
        var byCat = expenses
            .GroupBy(e => e.Category?.CategoryName ?? "Other")
            .Select(g => new { Category = g.Key, Total = g.Sum(x => x.Amount), Count = g.Count() })
            .OrderByDescending(x => x.Total)
            .ToList();

        var topCat = byCat[0];
        var catSummary = string.Join(", ", byCat.Take(4).Select(c => $"{c.Category}: ₹{c.Total:N2}"));

        return new AiChatResponse(
            $"Summary for {periodLabel}: You spent ₹{total:N2} across {expenses.Count} transaction(s). Top category: {topCat.Category} (₹{topCat.Total:N2}). Breakdown: {catSummary}.",
            false,
            null,
            new { period = periodLabel, startDate = start.ToString("yyyy-MM-dd"), endDate = end.ToString("yyyy-MM-dd"), total, transactionCount = expenses.Count, categories = byCat }
        );
    }

    // --- Helpers ---

    private async Task<AiChatResponse> HandleAddExpenseIntentAsync(int userId, string msg, string lower, AppDbContext db)
    {
        var amountMatch = Regex.Match(msg, @"(?:₹|rs\.?|inr)?\s*(\d+(?:\.\d{1,2})?)", RegexOptions.IgnoreCase);
        decimal? amount = amountMatch.Success && decimal.TryParse(amountMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var a) && a > 0
            ? a
            : null;

        DateTime? expenseDate = null;
        if (lower.Contains("today")) expenseDate = DateTime.Today;
        else if (lower.Contains("yesterday")) expenseDate = DateTime.Today.AddDays(-1);
        else
        {
            var dateMatch = Regex.Match(msg, @"\b(\d{4}-\d{2}-\d{2}|\d{1,2}[/-]\d{1,2}[/-]\d{4})\b");
            if (dateMatch.Success && DateTime.TryParse(dateMatch.Groups[1].Value, out var parsedDate))
                expenseDate = parsedDate.Date;
        }

        var categories = await db.Categories.Where(c => c.UserId == userId && c.IsActive).ToListAsync();
        var matchedCat = FindCategoryInText(lower, categories);

        string paymentMethod = "UPI";
        if (lower.Contains("cash")) paymentMethod = "Cash";
        else if (lower.Contains("card") || lower.Contains("credit") || lower.Contains("debit")) paymentMethod = "Card";

        if (amount.HasValue && expenseDate.HasValue && matchedCat != null)
        {
            var now = DateTime.UtcNow;
            var expense = new Expense
            {
                UserId = userId,
                CategoryId = matchedCat.CategoryId,
                Amount = amount.Value,
                ExpenseDate = expenseDate.Value,
                Description = msg,
                PaymentMethod = paymentMethod,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Expenses.Add(expense);
            await db.SaveChangesAsync();

            return new AiChatResponse(
                $"Your {matchedCat.CategoryName} expense of ₹{amount.Value:N2} has been recorded for {expenseDate.Value:dd MMM yyyy}.",
                false,
                null,
                new { expense.ExpenseId, Category = matchedCat.CategoryName, expense.Amount, Date = expense.ExpenseDate.ToString("yyyy-MM-dd") }
            );
        }

        var pending = new AiPendingAction("AddExpense", amount, matchedCat?.CategoryName, matchedCat?.CategoryId, expenseDate ?? DateTime.Today, msg, paymentMethod);
        var missing = new List<string>();
        if (!amount.HasValue) missing.Add("amount");
        if (matchedCat == null) missing.Add("category");
        if (!expenseDate.HasValue) missing.Add("date (defaulting to today)");

        return new AiChatResponse($"Before saving, please confirm the {string.Join(", ", missing)} for this expense.", true, pending, null);
    }

    private static Category? FindCategoryInText(string lower, List<Category> categories)
    {
        return categories
            .OrderByDescending(c => c.CategoryName.Length)
            .FirstOrDefault(c => Regex.IsMatch(lower, $@"\b{Regex.Escape(c.CategoryName.ToLowerInvariant())}\b"));
    }

    private static (DateTime Start, DateTime End, string Label) ResolveDateRange(string lower)
    {
        var today = DateTime.Today;

        if (lower.Contains("today"))
            return (today, today, $"today ({today:dd MMM yyyy})");

        if (lower.Contains("yesterday"))
        {
            var y = today.AddDays(-1);
            return (y, y, $"yesterday ({y:dd MMM yyyy})");
        }

        // "last N weeks" or "past N weeks"
        var weeksMatch = Regex.Match(lower, @"(?:last|past)\s+(\d+|one|two|three|four|five|six)\s+weeks?");
        if (weeksMatch.Success)
        {
            int n = ParseWordOrInt(weeksMatch.Groups[1].Value, 1);
            var start = today.AddDays(-(n * 7 - 1));
            return (start, today, $"the last {n} week(s) ({start:dd MMM} - {today:dd MMM})");
        }

        // "last N days" or "past N days"
        var daysMatch = Regex.Match(lower, @"(?:last|past)\s+(\d+|one|two|three|four|five|six|seven|ten)\s+days?");
        if (daysMatch.Success)
        {
            int n = ParseWordOrInt(daysMatch.Groups[1].Value, 7);
            var start = today.AddDays(-(n - 1));
            return (start, today, $"the last {n} day(s) ({start:dd MMM} - {today:dd MMM})");
        }

        if (lower.Contains("last week"))
        {
            int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
            var thisMon = today.AddDays(-diff);
            var lastMon = thisMon.AddDays(-7);
            var lastSun = thisMon.AddDays(-1);
            return (lastMon, lastSun, $"last week ({lastMon:dd MMM} - {lastSun:dd MMM})");
        }

        if (lower.Contains("this week"))
        {
            int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
            var start = today.AddDays(-diff);
            return (start, start.AddDays(6), "this week");
        }

        if (lower.Contains("last month"))
        {
            var first = new DateTime(today.Year, today.Month, 1).AddMonths(-1);
            return (first, first.AddMonths(1).AddDays(-1), first.ToString("MMMM yyyy"));
        }

        if (lower.Contains("this year") || lower.Contains("yearly"))
            return (new DateTime(today.Year, 1, 1), new DateTime(today.Year, 12, 31), $"year {today.Year}");

        if (lower.Contains("last year"))
            return (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year - 1, 12, 31), $"year {today.Year - 1}");

        // Specific month name ("December", "in November", "from Jan")
        foreach (var kv in MonthLookup)
        {
            if (Regex.IsMatch(lower, $@"\b{kv.Key}\b"))
            {
                var start = new DateTime(today.Year, kv.Value, 1);
                return (start, start.AddMonths(1).AddDays(-1), start.ToString("MMMM yyyy"));
            }
        }

        // Default: this month
        var mStart = new DateTime(today.Year, today.Month, 1);
        return (mStart, mStart.AddMonths(1).AddDays(-1), mStart.ToString("MMMM yyyy"));
    }

    private static int ExtractCount(string lower, int defaultCount)
    {
        var match = Regex.Match(lower, @"\b(\d+|one|two|three|four|five|six|seven|eight|nine|ten)\b");
        return match.Success ? ParseWordOrInt(match.Groups[1].Value, defaultCount) : defaultCount;
    }

    private static int ParseWordOrInt(string token, int fallback)
    {
        if (int.TryParse(token, out var n) && n > 0) return n;
        return WordNumbers.TryGetValue(token, out var wn) ? wn : fallback;
    }

    private static async Task<AiChatResponse> ExecuteConfirmedActionAsync(int userId, AiPendingAction action, AppDbContext db)
    {
        if (action.ActionType == "CreateCategory" && !string.IsNullOrWhiteSpace(action.CategoryName))
        {
            var name = action.CategoryName.Trim();
            var exists = await db.Categories.AnyAsync(c => c.UserId == userId && c.CategoryName.ToLower() == name.ToLower());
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
            await db.SaveChangesAsync();
            return new AiChatResponse($"Category '{cat.CategoryName}' has been created.", false, null, cat);
        }

        if (action.ActionType == "AddExpense")
        {
            if (!action.Amount.HasValue || action.Amount.Value <= 0)
                return new AiChatResponse("Cannot save expense without a valid positive amount.", false, null, null);

            if (!action.CategoryId.HasValue)
                return new AiChatResponse("Cannot save expense without a valid category.", false, null, null);

            var cat = await db.Categories.FirstOrDefaultAsync(c => c.CategoryId == action.CategoryId.Value && c.UserId == userId);
            if (cat == null)
                return new AiChatResponse("Selected category was not found.", false, null, null);

            var date = (action.ExpenseDate ?? DateTime.Today).Date;
            var now = DateTime.UtcNow;
            var expense = new Expense
            {
                UserId = userId,
                CategoryId = cat.CategoryId,
                Amount = action.Amount.Value,
                ExpenseDate = date,
                Description = action.Description ?? cat.CategoryName,
                PaymentMethod = action.PaymentMethod ?? "UPI",
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Expenses.Add(expense);
            await db.SaveChangesAsync();

            return new AiChatResponse(
                $"Your {cat.CategoryName} expense of ₹{expense.Amount:N2} has been recorded for {date:dd MMM yyyy}.",
                false,
                null,
                new { expense.ExpenseId, Category = cat.CategoryName, expense.Amount, Date = date.ToString("yyyy-MM-dd") }
            );
        }

        return new AiChatResponse("Unsupported action.", false, null, null);
    }
}
