using System.Globalization;
using ClosedXML.Excel;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

public record BuiltReportDataset(
    string ReportTitle,
    string ReportType,
    string PeriodLabel,
    string FileName,
    DateTime? StartDate,
    DateTime? EndDate,
    string UserName,
    decimal TotalExpenses,
    int TotalTransactions,
    decimal AverageDailyExpense,
    string HighestExpenseCategory,
    decimal HighestExpenseCategoryAmount,
    List<Expense> Transactions,
    List<ReportCategoryRowDto> CategoryAnalysis,
    List<ReportMonthlyRowDto> MonthlyAnalysis
);

/// <summary>
/// Builds rich, formatted 4-sheet Excel (.xlsx) expense reports:
/// Sheet 1: Expense Summary
/// Sheet 2: Transactions
/// Sheet 3: Category Analysis
/// Sheet 4: Monthly Analysis
/// </summary>
public class ExcelReportService
{
    public static readonly string[] SheetNames =
    {
        "Expense Summary",
        "Transactions",
        "Category Analysis",
        "Monthly Analysis"
    };

    private static readonly XLColor HeaderBg = XLColor.FromHtml("#3730A3"); // Indigo 800
    private static readonly XLColor SubHeaderBg = XLColor.FromHtml("#EEF2FF"); // Indigo 50
    private static readonly XLColor ZebraBg = XLColor.FromHtml("#F8FAFC"); // Slate 50
    private static readonly XLColor BorderColor = XLColor.FromHtml("#CBD5E1"); // Slate 300
    private static readonly XLColor TotalBg = XLColor.FromHtml("#E0E7FF"); // Indigo 100

    public async Task<BuiltReportDataset> BuildReportDatasetAsync(int userId, ReportRequest req, AppDbContext db)
    {
        var today = ExpenseToolsService.GetUserLocalToday();
        var type = (req.ReportType ?? "monthly").Trim().ToLowerInvariant();
        DateTime? start = null;
        DateTime? end = null;
        string periodLabel;
        string reportTitle;
        string slug;

        switch (type)
        {
            case "daily":
                var d = (req.Date ?? today).Date;
                start = d;
                end = d;
                periodLabel = d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
                reportTitle = "Daily Expense Report";
                slug = $"daily_{d:yyyyMMdd}";
                break;

            case "weekly":
                var refD = (req.Date ?? today).Date;
                int diff = (7 + (refD.DayOfWeek - DayOfWeek.Monday)) % 7;
                start = refD.AddDays(-diff);
                end = start.Value.AddDays(6);
                periodLabel = $"{start.Value:dd MMM yyyy} - {end.Value:dd MMM yyyy}";
                reportTitle = "Weekly Expense Report";
                slug = $"weekly_{start.Value:yyyyMMdd}_{end.Value:yyyyMMdd}";
                break;

            case "monthly":
                int my = req.Year ?? today.Year;
                int mm = req.Month ?? today.Month;
                if (my < 2000 || my > 2100 || mm < 1 || mm > 12)
                    throw new ArgumentException("Invalid month or year for monthly report.");
                start = new DateTime(my, mm, 1);
                end = start.Value.AddMonths(1).AddDays(-1);
                periodLabel = start.Value.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
                reportTitle = "Monthly Expense Report";
                slug = $"monthly_{my}_{mm:D2}";
                break;

            case "yearly":
                int yy = req.Year ?? today.Year;
                if (yy < 2000 || yy > 2100)
                    throw new ArgumentException("Invalid year for yearly report.");
                start = new DateTime(yy, 1, 1);
                end = new DateTime(yy, 12, 31);
                periodLabel = $"Year {yy}";
                reportTitle = "Yearly Expense Report";
                slug = $"yearly_{yy}";
                break;

            case "category":
                if (req.StartDate.HasValue && req.EndDate.HasValue && req.EndDate.Value.Date < req.StartDate.Value.Date)
                    throw new ArgumentException("End date cannot be earlier than start date.");
                start = req.StartDate?.Date;
                end = req.EndDate?.Date;
                var catName = "All Categories";
                if (req.CategoryId.HasValue)
                {
                    var cat = await db.Categories.AsNoTracking()
                        .FirstOrDefaultAsync(c => c.CategoryId == req.CategoryId.Value && c.UserId == userId);
                    if (cat == null)
                        throw new ArgumentException("Selected category was not found.");
                    catName = cat.CategoryName;
                }
                periodLabel = start.HasValue && end.HasValue
                    ? $"{catName} ({start.Value:dd MMM yyyy} - {end.Value:dd MMM yyyy})"
                    : $"{catName} (All Dates)";
                reportTitle = $"Category Expense Report — {catName}";
                slug = $"category_{SanitizeSlug(catName)}";
                break;

            case "custom":
                if (!req.StartDate.HasValue || !req.EndDate.HasValue)
                    throw new ArgumentException("Start date and end date are required for a custom report.");
                start = req.StartDate.Value.Date;
                end = req.EndDate.Value.Date;
                if (end.Value < start.Value)
                    throw new ArgumentException("End date cannot be earlier than start date.");
                periodLabel = $"{start.Value:dd MMM yyyy} - {end.Value:dd MMM yyyy}";
                reportTitle = "Custom Range Expense Report";
                slug = $"custom_{start.Value:yyyyMMdd}_{end.Value:yyyyMMdd}";
                break;

            case "overall":
                periodLabel = "All Recorded Dates";
                reportTitle = "Overall Expense Report";
                slug = $"overall_{today:yyyyMMdd}";
                break;

            default:
                throw new ArgumentException($"Unsupported report type '{req.ReportType}'. Supported: daily, weekly, monthly, yearly, category, custom, overall.");
        }

        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == userId);
        var query = db.Expenses
            .AsNoTracking()
            .Include(e => e.Category)
            .Where(e => e.UserId == userId);

        if (start.HasValue) query = query.Where(e => e.ExpenseDate >= start.Value);
        if (end.HasValue) query = query.Where(e => e.ExpenseDate <= end.Value);
        if (req.CategoryId.HasValue) query = query.Where(e => e.CategoryId == req.CategoryId.Value);

        var transactions = await query
            .OrderByDescending(e => e.ExpenseDate)
            .ThenByDescending(e => e.ExpenseId)
            .ToListAsync();

        var total = transactions.Sum(e => e.Amount);
        var count = transactions.Count;

        int spanDays = 1;
        if (start.HasValue && end.HasValue)
            spanDays = Math.Max(1, (end.Value - start.Value).Days + 1);
        else if (count > 0)
            spanDays = Math.Max(1, (transactions.Max(e => e.ExpenseDate).Date - transactions.Min(e => e.ExpenseDate).Date).Days + 1);

        var avgDaily = Math.Round(total / spanDays, 2);

        var categoryAnalysis = transactions
            .GroupBy(e => e.Category?.CategoryName ?? "Other")
            .Select(g =>
            {
                var catTotal = g.Sum(x => x.Amount);
                var pct = total > 0 ? Math.Round(catTotal / total * 100m, 2) : 0m;
                return new ReportCategoryRowDto(
                    g.Key,
                    catTotal,
                    pct,
                    g.Count(),
                    g.Count() > 0 ? Math.Round(catTotal / g.Count(), 2) : 0m);
            })
            .OrderByDescending(c => c.TotalAmount)
            .ToList();

        var highestCat = categoryAnalysis.FirstOrDefault();

        var monthlyGrouped = transactions
            .GroupBy(e => new { e.ExpenseDate.Year, e.ExpenseDate.Month })
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .Select(g => new
            {
                g.Key.Year,
                g.Key.Month,
                Total = g.Sum(x => x.Amount),
                Count = g.Count()
            })
            .ToList();

        var monthlyAnalysis = new List<ReportMonthlyRowDto>();
        decimal prevTotal = 0m;
        for (int i = 0; i < monthlyGrouped.Count; i++)
        {
            var m = monthlyGrouped[i];
            var dt = new DateTime(m.Year, m.Month, 1);
            var delta = i == 0 ? 0m : m.Total - prevTotal;
            var pctChange = i == 0
                ? 0m
                : (prevTotal > 0 ? Math.Round(delta / prevTotal * 100m, 2) : (m.Total > 0 ? 100m : 0m));
            monthlyAnalysis.Add(new ReportMonthlyRowDto(
                m.Year,
                m.Month,
                dt.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                m.Total,
                i == 0 ? 0m : prevTotal,
                delta,
                pctChange,
                m.Count));
            prevTotal = m.Total;
        }

        return new BuiltReportDataset(
            reportTitle,
            type,
            periodLabel,
            $"MyExpenses_{slug}.xlsx",
            start,
            end,
            user?.Name ?? "User",
            total,
            count,
            avgDaily,
            highestCat?.Category ?? "N/A",
            highestCat?.TotalAmount ?? 0m,
            transactions,
            categoryAnalysis,
            monthlyAnalysis);
    }

    public ReportPreviewDto ToPreview(BuiltReportDataset ds) => new(
        ds.ReportTitle,
        ds.ReportType,
        ds.PeriodLabel,
        ds.StartDate,
        ds.EndDate,
        ds.TotalExpenses,
        ds.TotalTransactions,
        ds.AverageDailyExpense,
        ds.HighestExpenseCategory,
        ds.HighestExpenseCategoryAmount,
        ds.CategoryAnalysis,
        ds.MonthlyAnalysis,
        SheetNames.ToList());

    public byte[] GenerateWorkbook(BuiltReportDataset ds)
    {
        using var wb = new XLWorkbook();

        BuildSummarySheet(wb.Worksheets.Add("Expense Summary"), ds);
        BuildTransactionsSheet(wb.Worksheets.Add("Transactions"), ds);
        BuildCategorySheet(wb.Worksheets.Add("Category Analysis"), ds);
        BuildMonthlySheet(wb.Worksheets.Add("Monthly Analysis"), ds);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static void BuildSummarySheet(IXLWorksheet ws, BuiltReportDataset ds)
    {
        ws.Cell(1, 1).Value = ds.ReportTitle;
        ws.Range(1, 1, 1, 3).Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 16;
        ws.Cell(1, 1).Style.Font.FontColor = XLColor.White;
        ws.Cell(1, 1).Style.Fill.BackgroundColor = HeaderBg;
        ws.Cell(1, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        ws.Row(1).Height = 34;

        ws.Cell(2, 1).Value = $"Prepared for: {ds.UserName}  |  Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC";
        ws.Range(2, 1, 2, 3).Merge();
        ws.Cell(2, 1).Style.Fill.BackgroundColor = SubHeaderBg;
        ws.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#312E81");
        ws.Cell(2, 1).Style.Font.Italic = true;
        ws.Row(2).Height = 20;

        ws.Cell(4, 1).Value = "Metric";
        ws.Cell(4, 2).Value = "Value";
        ws.Cell(4, 3).Value = "Notes";
        StyleHeaderRow(ws, 4, 1, 3);

        var rows = new (string Label, object Value, string? NumFmt, string Notes)[]
        {
            ("Report Title", ds.ReportTitle, null, ""),
            ("Selected Period", ds.PeriodLabel, null, ds.ReportType.ToUpperInvariant()),
            ("Total Expenses", ds.TotalExpenses, "₹#,##0.00", "Sum of all recorded expenses in period"),
            ("Total Transactions", ds.TotalTransactions, "#,##0", ds.TotalTransactions == 0 ? "No records found" : "Individual entries"),
            ("Average Daily Expense", ds.AverageDailyExpense, "₹#,##0.00", "Total divided by days in period"),
            ("Highest Expense Category", ds.HighestExpenseCategory, null, ds.HighestExpenseCategoryAmount > 0 ? $"₹{ds.HighestExpenseCategoryAmount:N2}" : "N/A")
        };

        int r = 5;
        foreach (var item in rows)
        {
            ws.Cell(r, 1).Value = item.Label;
            ws.Cell(r, 1).Style.Font.Bold = true;

            var valCell = ws.Cell(r, 2);
            if (item.Value is decimal dec) valCell.Value = dec;
            else if (item.Value is int iVal) valCell.Value = iVal;
            else valCell.Value = item.Value?.ToString() ?? "";

            if (!string.IsNullOrEmpty(item.NumFmt))
                valCell.Style.NumberFormat.Format = item.NumFmt;

            ws.Cell(r, 3).Value = item.Notes;

            if (r % 2 == 0)
                ws.Range(r, 1, r, 3).Style.Fill.BackgroundColor = ZebraBg;

            StyleThinBorder(ws.Range(r, 1, r, 3));
            ws.Row(r).Height = 22;
            r++;
        }

        ws.Column(1).Width = 30;
        ws.Column(2).Width = 28;
        ws.Column(3).Width = 38;
        ws.SheetView.FreezeRows(4);
    }

    private static void BuildTransactionsSheet(IXLWorksheet ws, BuiltReportDataset ds)
    {
        var headers = new[] { "Date", "Description", "Category", "Amount (₹)", "Payment Method" };
        for (int c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];
        StyleHeaderRow(ws, 1, 1, headers.Length);

        int r = 2;
        if (ds.Transactions.Count == 0)
        {
            ws.Cell(r, 1).Value = "No transactions recorded for this period.";
            ws.Range(r, 1, r, 5).Merge();
            ws.Cell(r, 1).Style.Font.Italic = true;
            ws.Cell(r, 1).Style.Font.FontColor = XLColor.FromHtml("#64748B");
            StyleThinBorder(ws.Range(r, 1, r, 5));
        }
        else
        {
            foreach (var e in ds.Transactions)
            {
                ws.Cell(r, 1).Value = e.ExpenseDate.Date;
                ws.Cell(r, 1).Style.DateFormat.Format = "yyyy-MM-dd";
                ws.Cell(r, 2).Value = SanitizeCellText(e.Description);
                ws.Cell(r, 3).Value = SanitizeCellText(e.Category?.CategoryName ?? "Other");
                ws.Cell(r, 4).Value = e.Amount;
                ws.Cell(r, 4).Style.NumberFormat.Format = "₹#,##0.00";
                ws.Cell(r, 5).Value = SanitizeCellText(e.PaymentMethod);

                if (r % 2 == 1)
                    ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = ZebraBg;
                StyleThinBorder(ws.Range(r, 1, r, 5));
                r++;
            }

            // Total Row with Excel SUM formula
            ws.Cell(r, 3).Value = "TOTAL";
            ws.Cell(r, 3).Style.Font.Bold = true;
            ws.Cell(r, 4).FormulaA1 = $"SUM(D2:D{r - 1})";
            ws.Cell(r, 4).Style.NumberFormat.Format = "₹#,##0.00";
            ws.Cell(r, 4).Style.Font.Bold = true;
            ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = TotalBg;
            StyleThinBorder(ws.Range(r, 1, r, 5));

            ws.Range(1, 1, r - 1, 5).SetAutoFilter();
        }

        ws.Column(1).Width = 14;
        ws.Column(2).Width = 38;
        ws.Column(3).Width = 20;
        ws.Column(4).Width = 16;
        ws.Column(5).Width = 18;
        ws.SheetView.FreezeRows(1);
    }

    private static void BuildCategorySheet(IXLWorksheet ws, BuiltReportDataset ds)
    {
        var headers = new[] { "Category", "Total Amount (₹)", "% of Total Spending", "Transaction Count", "Avg per Transaction (₹)" };
        for (int c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];
        StyleHeaderRow(ws, 1, 1, headers.Length);

        int r = 2;
        if (ds.CategoryAnalysis.Count == 0)
        {
            ws.Cell(r, 1).Value = "No category data for this period.";
            ws.Range(r, 1, r, 5).Merge();
            ws.Cell(r, 1).Style.Font.Italic = true;
            StyleThinBorder(ws.Range(r, 1, r, 5));
        }
        else
        {
            foreach (var c in ds.CategoryAnalysis)
            {
                ws.Cell(r, 1).Value = SanitizeCellText(c.Category);
                ws.Cell(r, 2).Value = c.TotalAmount;
                ws.Cell(r, 2).Style.NumberFormat.Format = "₹#,##0.00";
                ws.Cell(r, 3).Value = c.Percentage / 100m;
                ws.Cell(r, 3).Style.NumberFormat.Format = "0.0%";
                ws.Cell(r, 4).Value = c.TransactionCount;
                ws.Cell(r, 4).Style.NumberFormat.Format = "#,##0";
                ws.Cell(r, 5).Value = c.AverageAmount;
                ws.Cell(r, 5).Style.NumberFormat.Format = "₹#,##0.00";

                if (r % 2 == 1)
                    ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = ZebraBg;
                StyleThinBorder(ws.Range(r, 1, r, 5));
                r++;
            }

            ws.Cell(r, 1).Value = "TOTAL";
            ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 2).FormulaA1 = $"SUM(B2:B{r - 1})";
            ws.Cell(r, 2).Style.NumberFormat.Format = "₹#,##0.00";
            ws.Cell(r, 2).Style.Font.Bold = true;
            ws.Cell(r, 3).Value = 1m;
            ws.Cell(r, 3).Style.NumberFormat.Format = "0.0%";
            ws.Cell(r, 3).Style.Font.Bold = true;
            ws.Cell(r, 4).FormulaA1 = $"SUM(D2:D{r - 1})";
            ws.Cell(r, 4).Style.NumberFormat.Format = "#,##0";
            ws.Cell(r, 4).Style.Font.Bold = true;
            ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = TotalBg;
            StyleThinBorder(ws.Range(r, 1, r, 5));

            ws.Range(1, 1, r - 1, 5).SetAutoFilter();
        }

        ws.Column(1).Width = 24;
        ws.Column(2).Width = 18;
        ws.Column(3).Width = 20;
        ws.Column(4).Width = 18;
        ws.Column(5).Width = 22;
        ws.SheetView.FreezeRows(1);
    }

    private static void BuildMonthlySheet(IXLWorksheet ws, BuiltReportDataset ds)
    {
        var headers = new[] { "Month", "Total Expenses (₹)", "Monthly Comparison (Δ ₹)", "% Change", "Transaction Count" };
        for (int c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];
        StyleHeaderRow(ws, 1, 1, headers.Length);

        int r = 2;
        if (ds.MonthlyAnalysis.Count == 0)
        {
            ws.Cell(r, 1).Value = "No monthly data for this period.";
            ws.Range(r, 1, r, 5).Merge();
            ws.Cell(r, 1).Style.Font.Italic = true;
            StyleThinBorder(ws.Range(r, 1, r, 5));
        }
        else
        {
            foreach (var m in ds.MonthlyAnalysis)
            {
                ws.Cell(r, 1).Value = m.MonthLabel;
                ws.Cell(r, 2).Value = m.TotalAmount;
                ws.Cell(r, 2).Style.NumberFormat.Format = "₹#,##0.00";
                ws.Cell(r, 3).Value = m.Delta;
                ws.Cell(r, 3).Style.NumberFormat.Format = "+₹#,##0.00;-₹#,##0.00;₹0.00";
                ws.Cell(r, 4).Value = m.PercentageChange / 100m;
                ws.Cell(r, 4).Style.NumberFormat.Format = "+0.0%;-0.0%;0.0%";
                ws.Cell(r, 5).Value = m.TransactionCount;
                ws.Cell(r, 5).Style.NumberFormat.Format = "#,##0";

                if (r % 2 == 1)
                    ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = ZebraBg;
                StyleThinBorder(ws.Range(r, 1, r, 5));
                r++;
            }

            ws.Cell(r, 1).Value = "TOTAL";
            ws.Cell(r, 1).Style.Font.Bold = true;
            ws.Cell(r, 2).FormulaA1 = $"SUM(B2:B{r - 1})";
            ws.Cell(r, 2).Style.NumberFormat.Format = "₹#,##0.00";
            ws.Cell(r, 2).Style.Font.Bold = true;
            ws.Cell(r, 5).FormulaA1 = $"SUM(E2:E{r - 1})";
            ws.Cell(r, 5).Style.NumberFormat.Format = "#,##0";
            ws.Cell(r, 5).Style.Font.Bold = true;
            ws.Range(r, 1, r, 5).Style.Fill.BackgroundColor = TotalBg;
            StyleThinBorder(ws.Range(r, 1, r, 5));

            ws.Range(1, 1, r - 1, 5).SetAutoFilter();
        }

        ws.Column(1).Width = 16;
        ws.Column(2).Width = 20;
        ws.Column(3).Width = 24;
        ws.Column(4).Width = 14;
        ws.Column(5).Width = 18;
        ws.SheetView.FreezeRows(1);
    }

    private static void StyleHeaderRow(IXLWorksheet ws, int row, int startCol, int endCol)
    {
        var range = ws.Range(row, startCol, row, endCol);
        range.Style.Font.Bold = true;
        range.Style.Font.FontColor = XLColor.White;
        range.Style.Fill.BackgroundColor = HeaderBg;
        range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        StyleThinBorder(range);
        ws.Row(row).Height = 24;
    }

    private static void StyleThinBorder(IXLRange range)
    {
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.OutsideBorderColor = BorderColor;
        range.Style.Border.InsideBorderColor = BorderColor;
    }

    /// <summary>
    /// Mitigate Excel formula injection for user-supplied text fields.
    /// </summary>
    private static string SanitizeCellText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        char first = value[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
            return "'" + value;
        return value;
    }

    private static string SanitizeSlug(string raw)
    {
        var chars = raw.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars).Trim('_');
    }
}
