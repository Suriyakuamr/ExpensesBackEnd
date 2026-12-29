using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ExpensesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ExcelService _excel;
    private readonly ExcelReportService _excelReport;
    private readonly AuditLogService _audit;

    public ExpensesController(AppDbContext db, ExcelService excel, ExcelReportService excelReport, AuditLogService audit)
    {
        _db = db;
        _excel = excel;
        _excelReport = excelReport;
        _audit = audit;
    }

    [HttpGet]
    public async Task<ActionResult<List<ExpenseDto>>> GetAll(
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        [FromQuery] int? categoryId,
        [FromQuery] string? search,
        [FromQuery] string? paymentMethod)
    {
        var userId = GetCurrentUserId();
        var query = BuildFilteredQuery(userId, startDate, endDate, categoryId, search, paymentMethod);

        var items = await query
            .OrderByDescending(e => e.ExpenseDate)
            .ThenByDescending(e => e.ExpenseId)
            .Select(e => new ExpenseDto(
                e.ExpenseId,
                e.UserId,
                e.CategoryId,
                e.Category!.CategoryName,
                e.Category.Icon,
                e.Category.Color,
                e.Amount,
                e.ExpenseDate,
                e.Description,
                e.PaymentMethod,
                e.CreatedAt,
                e.UpdatedAt
            ))
            .ToListAsync();

        return Ok(items);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ExpenseDto>> GetById(int id)
    {
        var userId = GetCurrentUserId();
        var e = await _db.Expenses
            .Include(x => x.Category)
            .FirstOrDefaultAsync(x => x.ExpenseId == id && x.UserId == userId);

        if (e == null) return NotFound();

        return Ok(new ExpenseDto(
            e.ExpenseId, e.UserId, e.CategoryId,
            e.Category?.CategoryName ?? "Other",
            e.Category?.Icon ?? "tag",
            e.Category?.Color ?? "#64748b",
            e.Amount, e.ExpenseDate, e.Description, e.PaymentMethod,
            e.CreatedAt, e.UpdatedAt
        ));
    }

    [HttpPost]
    public async Task<ActionResult<ExpenseDto>> Create([FromBody] CreateExpenseRequest req)
    {
        var userId = GetCurrentUserId();

        if (req.Amount <= 0)
            return BadRequest(new { message = "Amount must be greater than zero." });

        if (req.ExpenseDate.Year < 2000 || req.ExpenseDate.Year > 2100)
            return BadRequest(new { message = "Expense date must be between year 2000 and 2100." });

        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == req.CategoryId && c.UserId == userId);
        if (cat == null)
            return BadRequest(new { message = "Invalid category for this user." });

        var now = DateTime.UtcNow;
        var expense = new Expense
        {
            UserId = userId,
            CategoryId = req.CategoryId,
            Amount = req.Amount,
            ExpenseDate = req.ExpenseDate.Date,
            Description = req.Description?.Trim() ?? string.Empty,
            PaymentMethod = string.IsNullOrWhiteSpace(req.PaymentMethod) ? "UPI" : req.PaymentMethod.Trim(),
            CreatedAt = now,
            UpdatedAt = now
        };

        _db.Expenses.Add(expense);
        await _db.SaveChangesAsync();

        var dto = new ExpenseDto(
            expense.ExpenseId, expense.UserId, expense.CategoryId,
            cat.CategoryName, cat.Icon, cat.Color,
            expense.Amount, expense.ExpenseDate, expense.Description, expense.PaymentMethod,
            expense.CreatedAt, expense.UpdatedAt
        );

        return CreatedAtAction(nameof(GetById), new { id = expense.ExpenseId }, dto);
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<ExpenseDto>> Update(int id, [FromBody] UpdateExpenseRequest req)
    {
        var userId = GetCurrentUserId();
        var expense = await _db.Expenses.FirstOrDefaultAsync(e => e.ExpenseId == id && e.UserId == userId);
        if (expense == null) return NotFound();

        if (req.Amount <= 0)
            return BadRequest(new { message = "Amount must be greater than zero." });

        if (req.ExpenseDate.Year < 2000 || req.ExpenseDate.Year > 2100)
            return BadRequest(new { message = "Expense date must be between year 2000 and 2100." });

        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == req.CategoryId && c.UserId == userId);
        if (cat == null)
            return BadRequest(new { message = "Invalid category for this user." });

        expense.CategoryId = req.CategoryId;
        expense.Amount = req.Amount;
        expense.ExpenseDate = req.ExpenseDate.Date;
        expense.Description = req.Description?.Trim() ?? string.Empty;
        expense.PaymentMethod = string.IsNullOrWhiteSpace(req.PaymentMethod) ? "UPI" : req.PaymentMethod.Trim();
        expense.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        return Ok(new ExpenseDto(
            expense.ExpenseId, expense.UserId, expense.CategoryId,
            cat.CategoryName, cat.Icon, cat.Color,
            expense.Amount, expense.ExpenseDate, expense.Description, expense.PaymentMethod,
            expense.CreatedAt, expense.UpdatedAt
        ));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var userId = GetCurrentUserId();
        var expense = await _db.Expenses.FirstOrDefaultAsync(e => e.ExpenseId == id && e.UserId == userId);
        if (expense == null) return NotFound();

        _db.Expenses.Remove(expense);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpGet("export/xlsx")]
    public async Task<IActionResult> ExportExcel(
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        [FromQuery] int? categoryId)
    {
        var userId = GetCurrentUserId();
        var reportType = startDate.HasValue && endDate.HasValue
            ? "custom"
            : (categoryId.HasValue ? "category" : "overall");

        try
        {
            var ds = await _excelReport.BuildReportDatasetAsync(
                userId,
                new ReportRequest(reportType, StartDate: startDate, EndDate: endDate, CategoryId: categoryId),
                _db);
            var bytes = _excelReport.GenerateWorkbook(ds);
            await _audit.LogAsync(userId, "GenerateExcelReport", "ExpensesExport", ds.ReportType,
                $"Period={ds.PeriodLabel}, Rows={ds.TotalTransactions}");
            return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ds.FileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("export/csv")]
    public async Task<IActionResult> ExportCsv(
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        [FromQuery] int? categoryId)
    {
        var userId = GetCurrentUserId();
        var list = await BuildFilteredQuery(userId, startDate, endDate, categoryId, null, null)
            .Include(e => e.Category)
            .OrderByDescending(e => e.ExpenseDate)
            .ToListAsync();

        var bytes = _excel.ExportToCsv(list);
        return File(bytes, "text/csv", $"expenses_{DateTime.UtcNow:yyyyMMdd}.csv");
    }

    [HttpGet("export/pdf")]
    public async Task<IActionResult> ExportPdf(
        [FromQuery] DateTime? startDate,
        [FromQuery] DateTime? endDate,
        [FromQuery] int? categoryId)
    {
        var userId = GetCurrentUserId();
        var user = await _db.Users.FindAsync(userId);
        var list = await BuildFilteredQuery(userId, startDate, endDate, categoryId, null, null)
            .Include(e => e.Category)
            .OrderByDescending(e => e.ExpenseDate)
            .ToListAsync();

        var bytes = _excel.ExportToPdf(list, user?.Name ?? "User");
        return File(bytes, "application/pdf", $"expenses_{DateTime.UtcNow:yyyyMMdd}.pdf");
    }

    private IQueryable<Expense> BuildFilteredQuery(
        int userId,
        DateTime? startDate,
        DateTime? endDate,
        int? categoryId,
        string? search,
        string? paymentMethod)
    {
        var query = _db.Expenses.AsNoTracking().Where(e => e.UserId == userId);

        if (startDate.HasValue)
            query = query.Where(e => e.ExpenseDate >= startDate.Value.Date);

        if (endDate.HasValue)
            query = query.Where(e => e.ExpenseDate <= endDate.Value.Date);

        if (categoryId.HasValue)
            query = query.Where(e => e.CategoryId == categoryId.Value);

        if (!string.IsNullOrWhiteSpace(paymentMethod))
            query = query.Where(e => e.PaymentMethod == paymentMethod);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(e =>
                e.Description.ToLower().Contains(term) ||
                e.Category!.CategoryName.ToLower().Contains(term));
        }

        return query;
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
