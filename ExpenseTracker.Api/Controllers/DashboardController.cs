using System.Globalization;
using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class DashboardController : ControllerBase
{
    private readonly AppDbContext _db;

    public DashboardController(AppDbContext db)
    {
        _db = db;
    }

    [HttpGet("pie")]
    public async Task<ActionResult<object>> GetPieChart(
        [FromQuery] string period = "month",
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var userId = GetCurrentUserId();
        var today = DateTime.Today;
        DateTime start;
        DateTime end;
        string periodLabel;

        switch (period.Trim().ToLowerInvariant())
        {
            case "today":
                start = today;
                end = today;
                periodLabel = $"Today ({today:dd MMM yyyy})";
                break;
            case "week":
                int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
                start = today.AddDays(-diff);
                end = start.AddDays(6);
                periodLabel = $"This Week ({start:dd MMM} - {end:dd MMM})";
                break;
            case "year":
                start = new DateTime(today.Year, 1, 1);
                end = new DateTime(today.Year, 12, 31);
                periodLabel = $"Year {today.Year}";
                break;
            case "custom":
                if (!startDate.HasValue || !endDate.HasValue)
                    return BadRequest(new { message = "startDate and endDate are required for custom range." });
                start = startDate.Value.Date;
                end = endDate.Value.Date;
                if (end < start)
                    return BadRequest(new { message = "endDate cannot be earlier than startDate." });
                periodLabel = $"{start:dd MMM yyyy} - {end:dd MMM yyyy}";
                break;
            default: // "month"
                start = new DateTime(today.Year, today.Month, 1);
                end = start.AddMonths(1).AddDays(-1);
                periodLabel = today.ToString("MMMM yyyy");
                break;
        }

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.Amount > 0 && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .ToListAsync();

        var totalAmount = expenses.Sum(e => e.Amount);
        var categories = expenses
            .GroupBy(e => e.CategoryId)
            .Select(g =>
            {
                var cat = g.First().Category;
                var catTotal = g.Sum(x => x.Amount);
                var pct = totalAmount > 0 ? Math.Round((catTotal / totalAmount) * 100m, 2) : 0m;
                return new
                {
                    categoryId = g.Key,
                    categoryName = string.IsNullOrWhiteSpace(cat?.CategoryName) ? "Other" : cat!.CategoryName,
                    icon = cat?.Icon ?? "tag",
                    color = string.IsNullOrWhiteSpace(cat?.Color) ? "#64748b" : cat!.Color,
                    total = catTotal,
                    count = g.Count(),
                    percentage = pct
                };
            })
            .OrderByDescending(c => c.total)
            .ToList();

        return Ok(new
        {
            period = period.ToLowerInvariant(),
            periodLabel,
            startDate = start,
            endDate = end,
            totalAmount,
            transactionCount = expenses.Count,
            categories
        });
    }

    [HttpGet("today")]
    public async Task<ActionResult<TodaySummaryDto>> GetToday([FromQuery] DateTime? date = null)
    {
        var userId = GetCurrentUserId();
        var targetDate = (date ?? DateTime.Today).Date;

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate == targetDate)
            .OrderByDescending(e => e.Amount)
            .ToListAsync();

        var total = expenses.Sum(e => e.Amount);
        var highest = expenses.FirstOrDefault();
        var highestDto = highest == null ? null : ToDto(highest);
        var byCat = GroupByCategory(expenses);

        return Ok(new TodaySummaryDto(total, expenses.Count, highestDto, byCat));
    }

    [HttpGet("weekly")]
    public async Task<ActionResult<WeeklySummaryDto>> GetWeekly([FromQuery] DateTime? referenceDate = null)
    {
        var userId = GetCurrentUserId();
        var refDate = (referenceDate ?? DateTime.Today).Date;

        // Monday-start week
        int diff = (7 + (refDate.DayOfWeek - DayOfWeek.Monday)) % 7;
        var weekStart = refDate.AddDays(-diff);
        var weekEnd = weekStart.AddDays(6);

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= weekStart && e.ExpenseDate <= weekEnd)
            .ToListAsync();

        var daily = Enumerable.Range(0, 7)
            .Select(offset =>
            {
                var d = weekStart.AddDays(offset);
                var dayItems = expenses.Where(e => e.ExpenseDate.Date == d).ToList();
                return new DailyBreakdownDto(d.ToString("yyyy-MM-dd"), dayItems.Sum(x => x.Amount), dayItems.Count);
            })
            .ToList();

        return Ok(new WeeklySummaryDto(
            expenses.Sum(e => e.Amount),
            expenses.Count,
            weekStart,
            weekEnd,
            daily,
            GroupByCategory(expenses)
        ));
    }

    [HttpGet("overview")]
    public async Task<ActionResult<DashboardOverviewDto>> GetOverview()
    {
        var userId = GetCurrentUserId();
        var today = Services.ExpenseToolsService.GetUserLocalToday();

        var allExpenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId)
            .OrderByDescending(e => e.ExpenseDate)
            .ThenByDescending(e => e.ExpenseId)
            .ToListAsync();

        var totalAllTime = allExpenses.Sum(e => e.Amount);
        var todayItems = allExpenses.Where(e => e.ExpenseDate.Date == today).ToList();
        var todayHighest = todayItems.OrderByDescending(e => e.Amount).FirstOrDefault();

        int diff = (7 + (today.DayOfWeek - DayOfWeek.Monday)) % 7;
        var weekStart = today.AddDays(-diff);
        var weekEnd = weekStart.AddDays(6);
        var weekItems = allExpenses.Where(e => e.ExpenseDate.Date >= weekStart && e.ExpenseDate.Date <= weekEnd).ToList();

        var monthStart = new DateTime(today.Year, today.Month, 1);
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);
        var prevStart = monthStart.AddMonths(-1);
        var prevEnd = monthStart.AddDays(-1);

        var monthItems = allExpenses.Where(e => e.ExpenseDate.Date >= monthStart && e.ExpenseDate.Date <= monthEnd).ToList();
        var prevMonthTotal = allExpenses.Where(e => e.ExpenseDate.Date >= prevStart && e.ExpenseDate.Date <= prevEnd).Sum(e => e.Amount);
        var monthTotal = monthItems.Sum(e => e.Amount);
        var monthChangePct = prevMonthTotal > 0 ? Math.Round((monthTotal - prevMonthTotal) / prevMonthTotal * 100m, 2) : (monthTotal > 0 ? 100m : 0m);
        var avgDailyThisMonth = Math.Round(monthTotal / Math.Max(1, today.Day), 2);
        var monthTopCat = GroupByCategory(monthItems).FirstOrDefault();

        var yearItems = allExpenses.Where(e => e.ExpenseDate.Year == today.Year).ToList();
        var monthlyBreakdown = Enumerable.Range(1, 12)
            .Select(m =>
            {
                var items = yearItems.Where(e => e.ExpenseDate.Month == m).ToList();
                return new MonthlyBreakdownDto(m, CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m), items.Sum(x => x.Amount), items.Count);
            })
            .ToList();
        var yearHighestMonth = monthlyBreakdown.OrderByDescending(m => m.Total).FirstOrDefault(m => m.Total > 0);

        return Ok(new DashboardOverviewDto(
            totalAllTime,
            allExpenses.Count,
            todayItems.Sum(e => e.Amount),
            todayItems.Count,
            todayHighest == null ? null : ToDto(todayHighest),
            weekItems.Sum(e => e.Amount),
            weekItems.Count,
            monthTotal,
            prevMonthTotal,
            monthChangePct,
            avgDailyThisMonth,
            monthTopCat,
            yearItems.Sum(e => e.Amount),
            today.Year,
            yearHighestMonth,
            allExpenses.Take(8).Select(ToDto).ToList()));
    }

    [HttpGet("recent")]
    public async Task<ActionResult<List<ExpenseDto>>> GetRecent([FromQuery] int take = 10)
    {
        var userId = GetCurrentUserId();
        var items = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId)
            .OrderByDescending(e => e.ExpenseDate)
            .ThenByDescending(e => e.ExpenseId)
            .Take(Math.Clamp(take, 1, 50))
            .ToListAsync();
        return Ok(items.Select(ToDto).ToList());
    }

    [HttpGet("monthly")]
    public async Task<ActionResult<MonthlySummaryDto>> GetMonthly([FromQuery] int? year = null, [FromQuery] int? month = null)
    {
        var userId = GetCurrentUserId();
        var now = DateTime.Today;
        var y = year ?? now.Year;
        var m = month ?? now.Month;

        if (y < 2000 || y > 2100 || m < 1 || m > 12)
            return BadRequest(new { message = "Year must be 2000-2100 and month must be 1-12." });

        var monthStart = new DateTime(y, m, 1);
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);
        var prevStart = monthStart.AddMonths(-1);
        var prevEnd = monthStart.AddDays(-1);

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= monthStart && e.ExpenseDate <= monthEnd)
            .ToListAsync();

        var prevTotal = await _db.Expenses
            .Where(e => e.UserId == userId && e.ExpenseDate >= prevStart && e.ExpenseDate <= prevEnd)
            .SumAsync(e => (decimal?)e.Amount) ?? 0m;

        var total = expenses.Sum(e => e.Amount);
        decimal changePct = prevTotal > 0 ? Math.Round(((total - prevTotal) / prevTotal) * 100m, 2) : (total > 0 ? 100m : 0m);

        var byCat = GroupByCategory(expenses);
        var highestCat = byCat.OrderByDescending(c => c.Total).FirstOrDefault();

        var daily = expenses
            .GroupBy(e => e.ExpenseDate.Date)
            .OrderBy(g => g.Key)
            .Select(g => new DailyBreakdownDto(g.Key.ToString("yyyy-MM-dd"), g.Sum(x => x.Amount), g.Count()))
            .ToList();

        return Ok(new MonthlySummaryDto(y, m, total, prevTotal, changePct, highestCat, byCat, daily));
    }

    [HttpGet("yearly")]
    public async Task<ActionResult<YearlySummaryDto>> GetYearly([FromQuery] int? year = null)
    {
        var userId = GetCurrentUserId();
        var y = year ?? DateTime.Today.Year;
        if (y < 2000 || y > 2100)
            return BadRequest(new { message = "Year must be between 2000 and 2100." });

        var yearStart = new DateTime(y, 1, 1);
        var yearEnd = new DateTime(y, 12, 31);

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= yearStart && e.ExpenseDate <= yearEnd)
            .ToListAsync();

        var monthly = Enumerable.Range(1, 12)
            .Select(m =>
            {
                var items = expenses.Where(e => e.ExpenseDate.Month == m).ToList();
                return new MonthlyBreakdownDto(
                    m,
                    CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m),
                    items.Sum(x => x.Amount),
                    items.Count
                );
            })
            .ToList();

        var highestMonth = monthly.OrderByDescending(m => m.Total).FirstOrDefault(m => m.Total > 0);

        return Ok(new YearlySummaryDto(
            y,
            expenses.Sum(e => e.Amount),
            highestMonth,
            monthly,
            GroupByCategory(expenses)
        ));
    }

    [HttpGet("range")]
    public async Task<ActionResult<object>> GetCustomRange([FromQuery] DateTime startDate, [FromQuery] DateTime endDate)
    {
        var userId = GetCurrentUserId();
        var start = startDate.Date;
        var end = endDate.Date;
        if (end < start)
            return BadRequest(new { message = "endDate cannot be earlier than startDate." });

        var expenses = await _db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.ExpenseDate >= start && e.ExpenseDate <= end)
            .OrderByDescending(e => e.ExpenseDate)
            .ToListAsync();

        var daily = expenses
            .GroupBy(e => e.ExpenseDate.Date)
            .OrderBy(g => g.Key)
            .Select(g => new DailyBreakdownDto(g.Key.ToString("yyyy-MM-dd"), g.Sum(x => x.Amount), g.Count()))
            .ToList();

        return Ok(new
        {
            startDate = start,
            endDate = end,
            totalAmount = expenses.Sum(e => e.Amount),
            transactionCount = expenses.Count,
            categoryBreakdown = GroupByCategory(expenses),
            dailyBreakdown = daily
        });
    }

    [HttpGet("category/{categoryId:int}")]
    public async Task<ActionResult<CategoryAnalyticsDto>> GetCategoryAnalytics(int categoryId, [FromQuery] int? year = null)
    {
        var userId = GetCurrentUserId();
        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == categoryId && c.UserId == userId);
        if (cat == null) return NotFound();

        var query = _db.Expenses
            .Include(e => e.Category)
            .Where(e => e.UserId == userId && e.CategoryId == categoryId);

        var allCatExpenses = await query.OrderByDescending(e => e.ExpenseDate).ToListAsync();
        var targetYear = year ?? DateTime.Today.Year;
        var yearExpenses = allCatExpenses.Where(e => e.ExpenseDate.Year == targetYear).ToList();

        var daily = yearExpenses
            .GroupBy(e => e.ExpenseDate.Date)
            .OrderBy(g => g.Key)
            .Select(g => new DailyBreakdownDto(g.Key.ToString("yyyy-MM-dd"), g.Sum(x => x.Amount), g.Count()))
            .ToList();

        var monthly = Enumerable.Range(1, 12)
            .Select(m =>
            {
                var items = yearExpenses.Where(e => e.ExpenseDate.Month == m).ToList();
                return new MonthlyBreakdownDto(
                    m,
                    CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(m),
                    items.Sum(x => x.Amount),
                    items.Count
                );
            })
            .ToList();

        var yearly = allCatExpenses
            .GroupBy(e => e.ExpenseDate.Year)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var totalSpending = allCatExpenses.Sum(e => e.Amount);
        var catDto = new CategoryDto(cat.CategoryId, cat.CategoryName, cat.Icon, cat.Color, cat.IsActive, totalSpending, allCatExpenses.Count);

        return Ok(new CategoryAnalyticsDto(
            catDto,
            totalSpending,
            allCatExpenses.Count,
            daily,
            monthly,
            yearly,
            allCatExpenses.Select(ToDto).ToList()
        ));
    }

    private static List<CategoryTotalDto> GroupByCategory(List<Expense> expenses)
    {
        return expenses
            .GroupBy(e => e.CategoryId)
            .Select(g =>
            {
                var cat = g.First().Category;
                return new CategoryTotalDto(
                    g.Key,
                    cat?.CategoryName ?? "Other",
                    cat?.Icon ?? "tag",
                    cat?.Color ?? "#64748b",
                    g.Sum(x => x.Amount),
                    g.Count()
                );
            })
            .OrderByDescending(c => c.Total)
            .ToList();
    }

    private static ExpenseDto ToDto(Expense e) => new(
        e.ExpenseId, e.UserId, e.CategoryId,
        e.Category?.CategoryName ?? "Other",
        e.Category?.Icon ?? "tag",
        e.Category?.Color ?? "#64748b",
        e.Amount, e.ExpenseDate, e.Description, e.PaymentMethod,
        e.CreatedAt, e.UpdatedAt
    );

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
