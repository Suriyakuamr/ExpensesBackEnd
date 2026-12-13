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
public class ImportController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ExcelService _excel;

    public ImportController(AppDbContext db, ExcelService excel)
    {
        _db = db;
        _excel = excel;
    }

    [HttpPost("preview")]
    [RequestSizeLimit(20_000_000)]
    public async Task<ActionResult<ExcelPreviewResponse>> Preview(IFormFile file, [FromQuery] int? year = null)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { message = "Please upload a valid .xlsx file." });

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (ext != ".xlsx")
            return BadRequest(new { message = "Only .xlsx Excel files are supported." });

        var userId = GetCurrentUserId();
        try
        {
            using var stream = file.OpenReadStream();
            var preview = await _excel.PreviewWorkbookAsync(stream, file.FileName, userId, _db, year);
            return Ok(preview);
        }
        catch (Exception ex)
        {
            return BadRequest(new { message = $"Invalid or corrupted Excel workbook: {ex.Message}" });
        }
    }

    [HttpPost("confirm")]
    public async Task<ActionResult<ImportResultDto>> Confirm([FromBody] ConfirmImportRequest req)
    {
        if (req.Rows == null || req.Rows.Count == 0)
            return BadRequest(new { message = "No rows selected for import." });

        var userId = GetCurrentUserId();
        var result = await _excel.ConfirmImportAsync(req, userId, _db);
        return Ok(result);
    }

    [HttpGet("history")]
    public async Task<ActionResult<List<ImportHistoryDto>>> GetHistory()
    {
        var userId = GetCurrentUserId();
        var history = await _db.ImportHistories
            .Where(i => i.UserId == userId)
            .OrderByDescending(i => i.ImportedAt)
            .Select(i => new ImportHistoryDto(
                i.ImportId,
                i.FileName,
                i.ImportedAt,
                i.TotalRecords,
                i.SuccessfulRecords,
                i.FailedRecords,
                i.ImportStatus
            ))
            .ToListAsync();

        return Ok(history);
    }

    [HttpGet("history/{importId:int}")]
    public async Task<ActionResult<ImportResultDto>> GetHistoryDetail(int importId)
    {
        var userId = GetCurrentUserId();
        var history = await _db.ImportHistories
            .Include(i => i.ImportRecords)
            .FirstOrDefaultAsync(i => i.ImportId == importId && i.UserId == userId);

        if (history == null) return NotFound();

        return Ok(new ImportResultDto(
            history.ImportId,
            history.FileName,
            history.TotalRecords,
            history.SuccessfulRecords,
            history.FailedRecords,
            history.ImportStatus,
            history.ImportRecords
                .Select(r => new ImportRecordDto(r.ImportRecordId, r.SourceRow, r.ExpenseId, r.ImportStatus, r.ErrorMessage))
                .ToList()
        ));
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
