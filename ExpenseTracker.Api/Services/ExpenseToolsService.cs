using System.Globalization;
using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

/// <summary>
/// Strongly-typed backend expense query and analytics tools.
/// Every method requires an authenticated userId obtained from JWT claims
/// and never accepts user identity from chat text or LLM tool arguments.
/// </summary>
public class ExpenseToolsService
{
    private readonly AppDbContext _db;

    public ExpenseToolsService(AppDbContext db)
    {
        _db = db;
    }

    public static IReadOnlyList<AiToolDefinitionDto> GetToolDefinitions() => ToolDefinitions;

    private static readonly IReadOnlyList<AiToolDefinitionDto> ToolDefinitions = new List<AiToolDefinitionDto>
    {
        new("GetTodayExpenses", "Get total spending, transaction count, category breakdown, and transactions for today.", EmptySchema()),
        new("GetYesterdayExpenses", "Get total spending, transaction count, category breakdown, and transactions for yesterday.", EmptySchema()),
        new("GetExpensesByDate", "Get expenses recorded on a specific calendar date (YYYY-MM-DD).", new
        {
            type = "object",
            properties = new
            {
                date = new { type = "string", description = "Date in YYYY-MM-DD format." },
                category = new { type = "string", description = "Optional category name filter." }
            },
            required = new[] { "date" }
        }),
        new("GetWeeklyExpenses", "Get weekly expenses (Monday-Sunday) including daily breakdown and category breakdown.", new
        {
            type = "object",
            properties = new
            {
                referenceDate = new { type = "string", description = "Optional date within the target week (YYYY-MM-DD). Defaults to today." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetMonthlyExpenses", "Get monthly expenses summary, category breakdown, daily trend, and comparison with the previous month.", new
        {
            type = "object",
            properties = new
            {
                year = new { type = "integer", description = "Year (e.g. 2026). Defaults to current year." },
                month = new { type = "integer", description = "Month 1-12. Defaults to current month." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetYearlyExpenses", "Get yearly expenses summary, monthly breakdown, average monthly spend, highest month, and category breakdown.", new
        {
            type = "object",
            properties = new
            {
                year = new { type = "integer", description = "Year (e.g. 2026). Defaults to current year." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetOverallExpenses", "Get all-time overall expense total, transaction count, date span, average monthly spend, and category totals.", EmptySchema()),
        new("GetCategoryWiseExpenses", "Get category-wise spending totals, percentages, and transaction counts for a date range or category.", new
        {
            type = "object",
            properties = new
            {
                category = new { type = "string", description = "Optional specific category name to filter." },
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." }
            }
        }),
        new("GetExpenseTransactions", "List recorded expense transactions with optional date range, category filter, limit, and sorting.", new
        {
            type = "object",
            properties = new
            {
                category = new { type = "string", description = "Optional category name filter." },
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." },
                limit = new { type = "integer", description = "Max transactions to return (1-50, default 10)." },
                sortByAmountDesc = new { type = "boolean", description = "If true, sort highest amount first; else newest first." }
            }
        }),
        new("GetHighestExpenseCategory", "Find the highest spending category (or top N categories) for a date range.", new
        {
            type = "object",
            properties = new
            {
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD. Defaults to start of current month." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD. Defaults to end of current month." },
                topN = new { type = "integer", description = "How many top categories to return (1-15, default 1)." }
            }
        }),
        new("GetTopExpenseTransactions", "Get the biggest individual expense transactions within a date range.", new
        {
            type = "object",
            properties = new
            {
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." },
                category = new { type = "string", description = "Optional category name filter." },
                limit = new { type = "integer", description = "Number of top transactions to return (1-25, default 5)." }
            }
        }),
        new("CompareMonthlyExpenses", "Compare spending between two months (defaults to this month vs last month), optionally filtered by category.", new
        {
            type = "object",
            properties = new
            {
                year1 = new { type = "integer", description = "Current/first year. Defaults to current year." },
                month1 = new { type = "integer", description = "Current/first month 1-12. Defaults to current month." },
                year2 = new { type = "integer", description = "Comparison/previous year. Defaults to previous month's year." },
                month2 = new { type = "integer", description = "Comparison/previous month 1-12. Defaults to previous month." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("CompareWeeklyExpenses", "Compare this week's spending (Monday-Sunday) with last week's spending, optionally filtered by category.", new
        {
            type = "object",
            properties = new
            {
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetAverageMonthlyExpenses", "Calculate average monthly spending across months with recorded expenses (or all elapsed months in a year).", new
        {
            type = "object",
            properties = new
            {
                year = new { type = "integer", description = "Optional year filter." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetDailyExpenseTrend", "Get daily expense totals over a date range (defaults to last 14 days), optionally filtered by category.", new
        {
            type = "object",
            properties = new
            {
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("GetMonthlyExpenseTrend", "Get monthly spending totals across a number of recent months (e.g. last 3, 6, or 12 months), optionally filtered by category.", new
        {
            type = "object",
            properties = new
            {
                monthsBack = new { type = "integer", description = "Number of months to include (1-24, default 6)." },
                category = new { type = "string", description = "Optional category name filter." },
                year = new { type = "integer", description = "Optional explicit year (12 months of that year)." }
            }
        }),
        new("GetExpenseSummary", "Get a comprehensive expense summary for a custom date range including total, average daily, top category, payment methods, and category breakdown.", new
        {
            type = "object",
            properties = new
            {
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." },
                category = new { type = "string", description = "Optional category name filter." }
            }
        }),
        new("SearchExpenses", "Search expenses by keyword in description or category name, with optional date range and category filter.", new
        {
            type = "object",
            properties = new
            {
                query = new { type = "string", description = "Search keyword (description, note, merchant, or category)." },
                startDate = new { type = "string", description = "Optional start date YYYY-MM-DD." },
                endDate = new { type = "string", description = "Optional end date YYYY-MM-DD." },
                category = new { type = "string", description = "Optional category name filter." },
                limit = new { type = "integer", description = "Max results (1-50, default 20)." }
            },
            required = new[] { "query" }
        }),
        new("GetUserCategories", "List the authenticated user's expense categories so valid categories are known.", EmptySchema()),
        new("PrepareAddExpense", "Prepare an expense record for USER CONFIRMATION (does NOT save directly to the database). Use when the user asks to record/add an expense.", new
        {
            type = "object",
            properties = new
            {
                amount = new { type = "number", description = "Expense amount (positive number)." },
                category = new { type = "string", description = "Category name." },
                date = new { type = "string", description = "Expense date YYYY-MM-DD." },
                description = new { type = "string", description = "Short description of the expense." },
                paymentMethod = new { type = "string", description = "UPI, Cash, Card, or NetBanking." }
            },
            required = new[] { "amount", "category" }
        }),
        new("PrepareCreateCategory", "Prepare a new expense category for USER CONFIRMATION (does NOT save directly to the database).", new
        {
            type = "object",
            properties = new
            {
                categoryName = new { type = "string", description = "Name of the new expense category." }
            },
            required = new[] { "categoryName" }
        })
    };

    private static object EmptySchema() => new
    {
        type = "object",
        properties = new { }
    };

    public async Task<object> ExecuteToolAsync(int userId, string toolName, JsonElement args, DateTime? referenceToday = null)
    {
        var today = (referenceToday ?? GetUserLocalToday()).Date;

        return toolName switch
        {
            "GetTodayExpenses" => await GetExpensesByDateAsync(userId, today, GetString(args, "category")),
            "GetYesterdayExpenses" => await GetExpensesByDateAsync(userId, today.AddDays(-1), GetString(args, "category")),
            "GetExpensesByDate" => await GetExpensesByDateAsync(userId, ParseDate(args, "date") ?? today, GetString(args, "category")),
            "GetWeeklyExpenses" => await GetWeeklyExpensesAsync(userId, ParseDate(args, "referenceDate") ?? today, GetString(args, "category")),
            "GetMonthlyExpenses" => await GetMonthlyExpensesAsync(
                userId,
                GetInt(args, "year") ?? today.Year,
                GetInt(args, "month") ?? today.Month,
                GetString(args, "category")),
            "GetYearlyExpenses" => await GetYearlyExpensesAsync(userId, GetInt(args, "year") ?? today.Year, GetString(args, "category")),
            "GetOverallExpenses" => await GetOverallExpensesAsync(userId),
            "GetCategoryWiseExpenses" => await GetCategoryWiseExpensesAsync(
                userId,
                GetString(args, "category"),
                ParseDate(args, "startDate"),
                ParseDate(args, "endDate")),
            "GetExpenseTransactions" => await GetExpenseTransactionsAsync(
                userId,
                GetString(args, "category"),
                ParseDate(args, "startDate"),
                ParseDate(args, "endDate"),
                GetInt(args, "limit") ?? 10,
                GetBool(args, "sortByAmountDesc") ?? false),
            "GetHighestExpenseCategory" => await GetHighestExpenseCategoryAsync(
                userId,
                ParseDate(args, "startDate") ?? new DateTime(today.Year, today.Month, 1),
                ParseDate(args, "endDate") ?? new DateTime(today.Year, today.Month, 1).AddMonths(1).AddDays(-1),
                GetInt(args, "topN") ?? 1),
            "GetTopExpenseTransactions" => await GetTopExpenseTransactionsAsync(
                userId,
                ParseDate(args, "startDate"),
                ParseDate(args, "endDate"),
                GetString(args, "category"),
                GetInt(args, "limit") ?? 5),
            "CompareMonthlyExpenses" => await CompareMonthlyExpensesAsync(
                userId,
                GetInt(args, "year1") ?? today.Year,
                GetInt(args, "month1") ?? today.Month,
                GetInt(args, "year2"),
                GetInt(args, "month2"),
                GetString(args, "category")),
            "CompareWeeklyExpenses" => await CompareWeeklyExpensesAsync(userId, today, GetString(args, "category")),
            "GetAverageMonthlyExpenses" => await GetAverageMonthlyExpensesAsync(userId, GetInt(args, "year"), GetString(args, "category")),
            "GetDailyExpenseTrend" => await GetDailyExpenseTrendAsync(
                userId,
                ParseDate(args, "startDate") ?? today.AddDays(-13),
                ParseDate(args, "endDate") ?? today,
                GetString(args, "category")),
            "GetMonthlyExpenseTrend" => await GetMonthlyExpenseTrendAsync(
                userId,
                GetInt(args, "monthsBack") ?? 6,
                GetInt(args, "year"),
                GetString(args, "category"),
                today),
            "GetExpenseSummary" => await GetExpenseSummaryAsync(
                userId,
                ParseDate(args, "startDate") ?? new DateTime(today.Year, today.Month, 1),
                ParseDate(args, "endDate") ?? new DateTime(today.Year, today.Month, 1).AddMonths(1).AddDays(-1),
                GetString(args, "category")),
            "SearchExpenses" => await SearchExpensesAsync(
                userId,
                GetString(args, "query") ?? string.Empty,
                ParseDate(args, "startDate"),
                ParseDate(args, "endDate"),
                GetString(args, "category"),
                GetInt(args, "limit") ?? 20),
            "GetUserCategories" => await GetUserCategoriesAsync(userId),
            "PrepareAddExpense" => await PrepareAddExpenseAsync(
                userId,
                GetDecimal(args, "amount"),
                GetString(args, "category"),
                ParseDate(args, "date") ?? today,
                GetString(args, "description"),
                GetString(args, "paymentMethod")),
            "PrepareCreateCategory" => await PrepareCreateCategoryAsync(userId, GetString(args, "categoryName")),
            _ => new { error = $"Unknown tool '{toolName}'." }
        };
    }

    public async Task<object> GetExpensesByDateAsync(int userId, DateTime date, string? category = null)
    {
        var d = date.Date;
        var items = await BuildQuery(userId, d, d, category).OrderByDescending(e => e.Amount).ToListAsync();
        var total = items.Sum(e => e.Amount);
        var byCat = GroupByCategory(items, total);

        return new
        {
            date = d.ToString("yyyy-MM-dd"),
            totalAmount = total,
            transactionCount = items.Count,
            highestCategory = byCat.FirstOrDefault(),
            categoryBreakdown = byCat,
            transactions = items.Take(25).Select(ToRow).ToList(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetWeeklyExpensesAsync(int userId, DateTime referenceDate, string? category = null)
    {
        var refD = referenceDate.Date;
        int diff = (7 + (refD.DayOfWeek - DayOfWeek.Monday)) % 7;
        var start = refD.AddDays(-diff);
        var end = start.AddDays(6);

        var items = await BuildQuery(userId, start, end, category).ToListAsync();
        var total = items.Sum(e => e.Amount);
        var daily = Enumerable.Range(0, 7).Select(i =>
        {
            var day = start.AddDays(i);
            var dayItems = items.Where(x => x.ExpenseDate.Date == day).ToList();
            return new
            {
                date = day.ToString("yyyy-MM-dd"),
                dayName = day.ToString("dddd", CultureInfo.InvariantCulture),
                totalAmount = dayItems.Sum(x => x.Amount),
                transactionCount = dayItems.Count
            };
        }).ToList();

        var highestDay = daily.OrderByDescending(x => x.totalAmount).FirstOrDefault(x => x.totalAmount > 0);

        return new
        {
            weekStart = start.ToString("yyyy-MM-dd"),
            weekEnd = end.ToString("yyyy-MM-dd"),
            totalAmount = total,
            transactionCount = items.Count,
            averageDaily = Math.Round(total / 7m, 2),
            highestSpendingDay = highestDay,
            dailyBreakdown = daily,
            categoryBreakdown = GroupByCategory(items, total),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetMonthlyExpensesAsync(int userId, int year, int month, string? category = null)
    {
        if (year < 2000 || year > 2100 || month < 1 || month > 12)
            return new { error = "Invalid year or month. Year must be 2000-2100 and month must be 1-12." };

        var start = new DateTime(year, month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var prevStart = start.AddMonths(-1);
        var prevEnd = start.AddDays(-1);

        var items = await BuildQuery(userId, start, end, category).ToListAsync();
        var prevTotal = await BuildQuery(userId, prevStart, prevEnd, category).SumAsync(e => (decimal?)e.Amount) ?? 0m;

        var total = items.Sum(e => e.Amount);
        var diff = total - prevTotal;
        var pct = prevTotal > 0 ? Math.Round(diff / prevTotal * 100m, 2) : (total > 0 ? 100m : 0m);
        var daysElapsed = (year == DateTime.Today.Year && month == DateTime.Today.Month)
            ? Math.Max(1, DateTime.Today.Day)
            : DateTime.DaysInMonth(year, month);
        var byCat = GroupByCategory(items, total);

        return new
        {
            year,
            month,
            monthName = start.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            totalAmount = total,
            transactionCount = items.Count,
            averageDaily = Math.Round(total / daysElapsed, 2),
            previousMonth = prevStart.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            previousMonthTotal = prevTotal,
            difference = diff,
            percentageChange = pct,
            highestCategory = byCat.FirstOrDefault(),
            categoryBreakdown = byCat,
            topTransactions = items.OrderByDescending(e => e.Amount).Take(5).Select(ToRow).ToList(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetYearlyExpensesAsync(int userId, int year, string? category = null)
    {
        if (year < 2000 || year > 2100)
            return new { error = "Invalid year. Must be between 2000 and 2100." };

        var start = new DateTime(year, 1, 1);
        var end = new DateTime(year, 12, 31);
        var items = await BuildQuery(userId, start, end, category).ToListAsync();
        var total = items.Sum(e => e.Amount);

        var monthly = Enumerable.Range(1, 12).Select(m =>
        {
            var mItems = items.Where(e => e.ExpenseDate.Month == m).ToList();
            return new
            {
                month = m,
                monthName = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(m),
                totalAmount = mItems.Sum(e => e.Amount),
                transactionCount = mItems.Count
            };
        }).ToList();

        var activeMonths = monthly.Count(m => m.totalAmount > 0);
        var highestMonth = monthly.OrderByDescending(m => m.totalAmount).FirstOrDefault(m => m.totalAmount > 0);

        return new
        {
            year,
            totalAmount = total,
            transactionCount = items.Count,
            activeMonthsCount = activeMonths,
            averageMonthlySpending = activeMonths > 0 ? Math.Round(total / activeMonths, 2) : 0m,
            highestSpendingMonth = highestMonth,
            monthlyBreakdown = monthly,
            categoryBreakdown = GroupByCategory(items, total),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetOverallExpensesAsync(int userId)
    {
        var items = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId)
            .OrderByDescending(e => e.ExpenseDate)
            .ToListAsync();

        if (items.Count == 0)
        {
            return new
            {
                totalAmount = 0m,
                transactionCount = 0,
                hasData = false,
                categoryBreakdown = Array.Empty<object>(),
                yearlyBreakdown = Array.Empty<object>()
            };
        }

        var total = items.Sum(e => e.Amount);
        var firstDate = items.Min(e => e.ExpenseDate).Date;
        var lastDate = items.Max(e => e.ExpenseDate).Date;
        var activeMonths = items.Select(e => (e.ExpenseDate.Year, e.ExpenseDate.Month)).Distinct().Count();
        var totalDays = Math.Max(1, (lastDate - firstDate).Days + 1);

        return new
        {
            totalAmount = total,
            transactionCount = items.Count,
            firstExpenseDate = firstDate.ToString("yyyy-MM-dd"),
            lastExpenseDate = lastDate.ToString("yyyy-MM-dd"),
            activeMonthsCount = activeMonths,
            averageMonthlySpending = Math.Round(total / Math.Max(1, activeMonths), 2),
            averageDailySpending = Math.Round(total / totalDays, 2),
            categoryBreakdown = GroupByCategory(items, total),
            yearlyBreakdown = items
                .GroupBy(e => e.ExpenseDate.Year)
                .OrderBy(g => g.Key)
                .Select(g => new { year = g.Key, totalAmount = g.Sum(x => x.Amount), transactionCount = g.Count() })
                .ToList(),
            hasData = true
        };
    }

    public async Task<object> GetCategoryWiseExpensesAsync(int userId, string? category, DateTime? startDate, DateTime? endDate)
    {
        if (startDate.HasValue && endDate.HasValue && endDate.Value.Date < startDate.Value.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var items = await BuildQuery(userId, startDate, endDate, category).ToListAsync();
        var total = items.Sum(e => e.Amount);

        return new
        {
            categoryFilter = category,
            startDate = startDate?.ToString("yyyy-MM-dd"),
            endDate = endDate?.ToString("yyyy-MM-dd"),
            totalAmount = total,
            transactionCount = items.Count,
            categories = GroupByCategory(items, total),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetExpenseTransactionsAsync(
        int userId, string? category, DateTime? startDate, DateTime? endDate, int limit, bool sortByAmountDesc)
    {
        if (startDate.HasValue && endDate.HasValue && endDate.Value.Date < startDate.Value.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var query = BuildQuery(userId, startDate, endDate, category);
        query = sortByAmountDesc
            ? query.OrderByDescending(e => e.Amount).ThenByDescending(e => e.ExpenseDate)
            : query.OrderByDescending(e => e.ExpenseDate).ThenByDescending(e => e.ExpenseId);

        var clamped = Math.Clamp(limit, 1, 50);
        var items = await query.Take(clamped).ToListAsync();
        var totalReturned = items.Sum(e => e.Amount);

        return new
        {
            count = items.Count,
            totalReturnedAmount = totalReturned,
            categoryFilter = category,
            startDate = startDate?.ToString("yyyy-MM-dd"),
            endDate = endDate?.ToString("yyyy-MM-dd"),
            transactions = items.Select(ToRow).ToList(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetHighestExpenseCategoryAsync(int userId, DateTime startDate, DateTime endDate, int topN)
    {
        if (endDate.Date < startDate.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var items = await BuildQuery(userId, startDate, endDate, null).ToListAsync();
        var total = items.Sum(e => e.Amount);
        var top = GroupByCategory(items, total).Take(Math.Clamp(topN, 1, 15)).ToList();

        return new
        {
            startDate = startDate.ToString("yyyy-MM-dd"),
            endDate = endDate.ToString("yyyy-MM-dd"),
            totalAmount = total,
            topCategories = top,
            highestCategory = top.FirstOrDefault(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetTopExpenseTransactionsAsync(int userId, DateTime? startDate, DateTime? endDate, string? category, int limit)
    {
        return await GetExpenseTransactionsAsync(userId, category, startDate, endDate, Math.Clamp(limit, 1, 25), sortByAmountDesc: true);
    }

    public async Task<object> CompareMonthlyExpensesAsync(
        int userId, int year1, int month1, int? year2, int? month2, string? category)
    {
        if (year1 < 2000 || year1 > 2100 || month1 < 1 || month1 > 12)
            return new { error = "Invalid primary year or month." };

        var p1Start = new DateTime(year1, month1, 1);
        var p1End = p1Start.AddMonths(1).AddDays(-1);

        DateTime p2Start;
        if (year2.HasValue && month2.HasValue)
        {
            if (year2.Value < 2000 || year2.Value > 2100 || month2.Value < 1 || month2.Value > 12)
                return new { error = "Invalid comparison year or month." };
            p2Start = new DateTime(year2.Value, month2.Value, 1);
        }
        else
        {
            p2Start = p1Start.AddMonths(-1);
        }
        var p2End = p2Start.AddMonths(1).AddDays(-1);

        var list1 = await BuildQuery(userId, p1Start, p1End, category).ToListAsync();
        var list2 = await BuildQuery(userId, p2Start, p2End, category).ToListAsync();

        var total1 = list1.Sum(e => e.Amount);
        var total2 = list2.Sum(e => e.Amount);
        var diff = total1 - total2;
        var pct = total2 > 0 ? Math.Round(diff / total2 * 100m, 2) : (total1 > 0 ? 100m : 0m);

        var cats1 = list1.GroupBy(e => e.Category?.CategoryName ?? "Other").ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.OrdinalIgnoreCase);
        var cats2 = list2.GroupBy(e => e.Category?.CategoryName ?? "Other").ToDictionary(g => g.Key, g => g.Sum(x => x.Amount), StringComparer.OrdinalIgnoreCase);
        var allCatNames = cats1.Keys.Union(cats2.Keys, StringComparer.OrdinalIgnoreCase).ToList();

        var categoryComparison = allCatNames.Select(name =>
        {
            cats1.TryGetValue(name, out var a1);
            cats2.TryGetValue(name, out var a2);
            var cd = a1 - a2;
            return new { category = name, period1Amount = a1, period2Amount = a2, difference = cd };
        }).OrderByDescending(x => Math.Abs(x.difference)).Take(8).ToList();

        return new
        {
            categoryFilter = category,
            period1 = new { label = p1Start.ToString("MMMM yyyy", CultureInfo.InvariantCulture), totalAmount = total1, transactionCount = list1.Count },
            period2 = new { label = p2Start.ToString("MMMM yyyy", CultureInfo.InvariantCulture), totalAmount = total2, transactionCount = list2.Count },
            difference = diff,
            percentageChange = pct,
            trend = diff > 0 ? "increased" : (diff < 0 ? "decreased" : "unchanged"),
            categoryChanges = categoryComparison,
            hasData = list1.Count > 0 || list2.Count > 0
        };
    }

    public async Task<object> CompareWeeklyExpensesAsync(int userId, DateTime today, string? category)
    {
        int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
        var thisMon = today.Date.AddDays(-diff);
        var thisSun = thisMon.AddDays(6);
        var lastMon = thisMon.AddDays(-7);
        var lastSun = thisMon.AddDays(-1);

        var thisItems = await BuildQuery(userId, thisMon, thisSun, category).ToListAsync();
        var lastItems = await BuildQuery(userId, lastMon, lastSun, category).ToListAsync();

        var thisTotal = thisItems.Sum(e => e.Amount);
        var lastTotal = lastItems.Sum(e => e.Amount);
        var delta = thisTotal - lastTotal;
        var pct = lastTotal > 0 ? Math.Round(delta / lastTotal * 100m, 2) : (thisTotal > 0 ? 100m : 0m);

        return new
        {
            categoryFilter = category,
            thisWeek = new { start = thisMon.ToString("yyyy-MM-dd"), end = thisSun.ToString("yyyy-MM-dd"), totalAmount = thisTotal, transactionCount = thisItems.Count },
            lastWeek = new { start = lastMon.ToString("yyyy-MM-dd"), end = lastSun.ToString("yyyy-MM-dd"), totalAmount = lastTotal, transactionCount = lastItems.Count },
            difference = delta,
            percentageChange = pct,
            trend = delta > 0 ? "increased" : (delta < 0 ? "decreased" : "unchanged"),
            hasData = thisItems.Count > 0 || lastItems.Count > 0
        };
    }

    public async Task<object> GetAverageMonthlyExpensesAsync(int userId, int? year, string? category)
    {
        DateTime? start = year.HasValue ? new DateTime(year.Value, 1, 1) : null;
        DateTime? end = year.HasValue ? new DateTime(year.Value, 12, 31) : null;

        var items = await BuildQuery(userId, start, end, category).ToListAsync();
        if (items.Count == 0)
        {
            return new { year, categoryFilter = category, averageMonthly = 0m, activeMonthsCount = 0, totalAmount = 0m, hasData = false };
        }

        var monthlyTotals = items
            .GroupBy(e => new { e.ExpenseDate.Year, e.ExpenseDate.Month })
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .Select(g => new
            {
                period = new DateTime(g.Key.Year, g.Key.Month, 1).ToString("MMM yyyy", CultureInfo.InvariantCulture),
                totalAmount = g.Sum(x => x.Amount),
                transactionCount = g.Count()
            })
            .ToList();

        var total = items.Sum(e => e.Amount);
        return new
        {
            year,
            categoryFilter = category,
            totalAmount = total,
            activeMonthsCount = monthlyTotals.Count,
            averageMonthly = Math.Round(total / monthlyTotals.Count, 2),
            months = monthlyTotals,
            hasData = true
        };
    }

    public async Task<object> GetDailyExpenseTrendAsync(int userId, DateTime startDate, DateTime endDate, string? category)
    {
        if (endDate.Date < startDate.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var items = await BuildQuery(userId, startDate, endDate, category).ToListAsync();
        var grouped = items
            .GroupBy(e => e.ExpenseDate.Date)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                date = g.Key.ToString("yyyy-MM-dd"),
                totalAmount = g.Sum(x => x.Amount),
                transactionCount = g.Count()
            })
            .ToList();

        return new
        {
            startDate = startDate.ToString("yyyy-MM-dd"),
            endDate = endDate.ToString("yyyy-MM-dd"),
            categoryFilter = category,
            totalAmount = items.Sum(e => e.Amount),
            dailyTrend = grouped,
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetMonthlyExpenseTrendAsync(int userId, int monthsBack, int? year, string? category, DateTime today)
    {
        DateTime start;
        DateTime end;
        if (year.HasValue)
        {
            if (year.Value < 2000 || year.Value > 2100)
                return new { error = "Invalid year. Must be between 2000 and 2100." };
            start = new DateTime(year.Value, 1, 1);
            end = new DateTime(year.Value, 12, 31);
        }
        else
        {
            var clamped = Math.Clamp(monthsBack, 1, 24);
            var endMonth = new DateTime(today.Year, today.Month, 1);
            start = endMonth.AddMonths(-(clamped - 1));
            end = endMonth.AddMonths(1).AddDays(-1);
        }

        var items = await BuildQuery(userId, start, end, category).ToListAsync();
        var months = new List<object>();
        for (var cursor = new DateTime(start.Year, start.Month, 1); cursor <= end; cursor = cursor.AddMonths(1))
        {
            var mItems = items.Where(e => e.ExpenseDate.Year == cursor.Year && e.ExpenseDate.Month == cursor.Month).ToList();
            months.Add(new
            {
                year = cursor.Year,
                month = cursor.Month,
                label = cursor.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                totalAmount = mItems.Sum(x => x.Amount),
                transactionCount = mItems.Count
            });
        }

        return new
        {
            startDate = start.ToString("yyyy-MM-dd"),
            endDate = end.ToString("yyyy-MM-dd"),
            categoryFilter = category,
            totalAmount = items.Sum(e => e.Amount),
            monthlyTrend = months,
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetExpenseSummaryAsync(int userId, DateTime startDate, DateTime endDate, string? category)
    {
        if (endDate.Date < startDate.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var items = await BuildQuery(userId, startDate, endDate, category).ToListAsync();
        var total = items.Sum(e => e.Amount);
        var spanDays = Math.Max(1, (endDate.Date - startDate.Date).Days + 1);
        var byCat = GroupByCategory(items, total);
        var byMethod = items
            .GroupBy(e => e.PaymentMethod)
            .Select(g => new { method = g.Key, totalAmount = g.Sum(x => x.Amount), transactionCount = g.Count() })
            .OrderByDescending(x => x.totalAmount)
            .ToList();

        return new
        {
            startDate = startDate.ToString("yyyy-MM-dd"),
            endDate = endDate.ToString("yyyy-MM-dd"),
            categoryFilter = category,
            totalAmount = total,
            transactionCount = items.Count,
            averageDaily = Math.Round(total / spanDays, 2),
            averageTransaction = items.Count > 0 ? Math.Round(total / items.Count, 2) : 0m,
            highestCategory = byCat.FirstOrDefault(),
            categoryBreakdown = byCat,
            paymentMethodBreakdown = byMethod,
            topTransactions = items.OrderByDescending(e => e.Amount).Take(5).Select(ToRow).ToList(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> SearchExpensesAsync(
        int userId, string query, DateTime? startDate, DateTime? endDate, string? category, int limit)
    {
        if (startDate.HasValue && endDate.HasValue && endDate.Value.Date < startDate.Value.Date)
            return new { error = "Invalid date range: endDate cannot be earlier than startDate." };

        var q = BuildQuery(userId, startDate, endDate, category);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim().ToLower();
            q = q.Where(e =>
                e.Description.ToLower().Contains(term) ||
                e.PaymentMethod.ToLower().Contains(term) ||
                (e.Category != null && e.Category.CategoryName.ToLower().Contains(term)));
        }

        var items = await q.OrderByDescending(e => e.ExpenseDate).Take(Math.Clamp(limit, 1, 50)).ToListAsync();
        return new
        {
            query,
            count = items.Count,
            totalAmount = items.Sum(e => e.Amount),
            transactions = items.Select(ToRow).ToList(),
            hasData = items.Count > 0
        };
    }

    public async Task<object> GetUserCategoriesAsync(int userId)
    {
        var cats = await _db.Categories
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .OrderBy(c => c.CategoryName)
            .Select(c => new { c.CategoryId, c.CategoryName, c.IsActive })
            .ToListAsync();

        return new { categories = cats };
    }

    public async Task<object> PrepareAddExpenseAsync(
        int userId, decimal? amount, string? categoryName, DateTime date, string? description, string? paymentMethod)
    {
        if (!amount.HasValue || amount.Value <= 0)
            return new { error = "Amount must be a positive number." };

        var cat = await _db.Categories.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId && c.IsActive &&
                categoryName != null && c.CategoryName.ToLower() == categoryName.Trim().ToLower());

        if (cat == null)
        {
            var available = await _db.Categories.AsNoTracking()
                .Where(c => c.UserId == userId && c.IsActive)
                .Select(c => c.CategoryName)
                .ToListAsync();
            return new
            {
                requiresConfirmation = false,
                error = $"Category '{categoryName}' was not found. Available categories: {string.Join(", ", available)}."
            };
        }

        var method = string.IsNullOrWhiteSpace(paymentMethod) ? "UPI" : paymentMethod.Trim();
        var pending = new AiPendingAction(
            "AddExpense",
            amount.Value,
            cat.CategoryName,
            cat.CategoryId,
            date.Date,
            string.IsNullOrWhiteSpace(description) ? cat.CategoryName : description.Trim(),
            method);

        return new { requiresConfirmation = true, pendingAction = pending, message = "Confirmation required from user before saving." };
    }

    public async Task<object> PrepareCreateCategoryAsync(int userId, string? categoryName)
    {
        if (string.IsNullOrWhiteSpace(categoryName))
            return new { error = "Category name is required." };

        var clean = categoryName.Trim();
        var exists = await _db.Categories.AsNoTracking()
            .AnyAsync(c => c.UserId == userId && c.CategoryName.ToLower() == clean.ToLower());

        if (exists)
            return new { requiresConfirmation = false, error = $"Category '{clean}' already exists." };

        var pending = new AiPendingAction("CreateCategory", null, clean, null, null, null, null);
        return new { requiresConfirmation = true, pendingAction = pending, message = "Confirmation required from user before creating category." };
    }

    private IQueryable<Expense> BuildQuery(int userId, DateTime? startDate, DateTime? endDate, string? category)
    {
        var query = _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId);

        if (startDate.HasValue)
            query = query.Where(e => e.ExpenseDate >= startDate.Value.Date);

        if (endDate.HasValue)
            query = query.Where(e => e.ExpenseDate <= endDate.Value.Date);

        if (!string.IsNullOrWhiteSpace(category))
        {
            var catLower = category.Trim().ToLower();
            query = query.Where(e => e.Category != null && e.Category.CategoryName.ToLower().Contains(catLower));
        }

        return query;
    }

    private static List<object> GroupByCategory(List<Expense> items, decimal total)
    {
        return items
            .GroupBy(e => e.Category?.CategoryName ?? "Other")
            .Select(g =>
            {
                var catTotal = g.Sum(x => x.Amount);
                var pct = total > 0 ? Math.Round(catTotal / total * 100m, 1) : 0m;
                return new
                {
                    category = g.Key,
                    totalAmount = catTotal,
                    percentage = pct,
                    transactionCount = g.Count()
                };
            })
            .OrderByDescending(x => x.totalAmount)
            .Cast<object>()
            .ToList();
    }

    private static object ToRow(Expense e) => new
    {
        expenseId = e.ExpenseId,
        date = e.ExpenseDate.ToString("yyyy-MM-dd"),
        category = e.Category?.CategoryName ?? "Other",
        description = e.Description,
        paymentMethod = e.PaymentMethod,
        amount = e.Amount
    };

    public static DateTime GetUserLocalToday(string timeZoneId = "India Standard Time")
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Date;
        }
        catch
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz).Date;
            }
            catch
            {
                return DateTime.Today;
            }
        }
    }

    private static string? GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? GetInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)) return v;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var s)) return s;
        return null;
    }

    private static decimal? GetDecimal(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var v)) return v;
        if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s)) return s;
        return null;
    }

    private static bool? GetBool(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.True) return true;
        if (prop.ValueKind == JsonValueKind.False) return false;
        return null;
    }

    private static DateTime? ParseDate(JsonElement el, string name)
    {
        var str = GetString(el, name);
        if (string.IsNullOrWhiteSpace(str)) return null;
        if (DateTime.TryParseExact(str.Trim(), new[] { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact.Date;
        if (DateTime.TryParse(str.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return parsed.Date;
        return null;
    }
}
