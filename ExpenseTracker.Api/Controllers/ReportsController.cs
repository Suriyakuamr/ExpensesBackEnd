using System.Security.Claims;
using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ReportsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ExcelReportService _excelReport;
    private readonly GoogleWorkspaceService _google;
    private readonly McpClientService _mcp;
    private readonly AuditLogService _audit;
    private readonly ILogger<ReportsController> _logger;

    public ReportsController(
        AppDbContext db,
        ExcelReportService excelReport,
        GoogleWorkspaceService google,
        McpClientService mcp,
        AuditLogService audit,
        ILogger<ReportsController> logger)
    {
        _db = db;
        _excelReport = excelReport;
        _google = google;
        _mcp = mcp;
        _audit = audit;
        _logger = logger;
    }

    [HttpPost("preview")]
    public async Task<ActionResult<ReportPreviewDto>> Preview([FromBody] ReportRequest req)
    {
        try
        {
            var userId = GetCurrentUserId();
            var ds = await _excelReport.BuildReportDatasetAsync(userId, req, _db);
            return Ok(_excelReport.ToPreview(ds));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("export/xlsx")]
    [EnableRateLimiting("reports")]
    public async Task<IActionResult> ExportExcel([FromBody] ReportRequest req)
    {
        try
        {
            var userId = GetCurrentUserId();
            var ds = await _excelReport.BuildReportDatasetAsync(userId, req, _db);
            var bytes = _excelReport.GenerateWorkbook(ds);

            await _audit.LogAsync(userId, "GenerateExcelReport", "Report", ds.ReportType,
                $"Period={ds.PeriodLabel}, Rows={ds.TotalTransactions}, Total={ds.TotalExpenses:F2}");

            return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ds.FileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate Excel report.");
            return StatusCode(500, new { message = "Failed to generate the Excel report. Please try again." });
        }
    }

    [HttpGet("export/xlsx")]
    [EnableRateLimiting("reports")]
    public async Task<IActionResult> ExportExcelGet(
        [FromQuery] string reportType = "monthly",
        [FromQuery] DateTime? date = null,
        [FromQuery] int? year = null,
        [FromQuery] int? month = null,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null,
        [FromQuery] int? categoryId = null)
    {
        return await ExportExcel(new ReportRequest(reportType, date, year, month, startDate, endDate, categoryId));
    }

    [HttpPost("export/google")]
    [EnableRateLimiting("reports")]
    public async Task<ActionResult<GoogleReportExportResponse>> ExportToGoogle([FromBody] ReportRequest req, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        BuiltReportDataset ds;
        try
        {
            ds = await _excelReport.BuildReportDatasetAsync(userId, req, _db);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new GoogleReportExportResponse(
                false, null, null, null, req.ReportType, "", 0m, 0, false,
                new List<string>(), ErrorCode: "invalid_request", Message: ex.Message, FallbackAvailable: false));
        }

        // 1. Validate/refresh Google token up front so errors are clear & accurate
        try
        {
            await _google.GetValidTokenAsync(userId, ct);
        }
        catch (GoogleWorkspaceException gex)
        {
            return StatusCode((int)gex.StatusCode, new GoogleReportExportResponse(
                false, null, null, ds.FileName, ds.ReportType, ds.PeriodLabel, ds.TotalExpenses, ds.TotalTransactions, false,
                new List<string>(), ErrorCode: gex.ErrorCode, Message: gex.Message, FallbackAvailable: true));
        }

        // 2. Prefer Google MCP tool when MCP server is configured
        if (_mcp.CurrentOptions.IsConfigured())
        {
            var userJwt = ExtractBearerToken();
            try
            {
                var (isErr, contentText) = await _mcp.CallToolAsync("export_excel_report_to_google", new
                {
                    reportType = ds.ReportType,
                    date = req.Date?.ToString("yyyy-MM-dd"),
                    year = req.Year,
                    month = req.Month,
                    startDate = ds.StartDate?.ToString("yyyy-MM-dd"),
                    endDate = ds.EndDate?.ToString("yyyy-MM-dd"),
                    categoryId = req.CategoryId
                }, userJwt, ct);

                if (!isErr && !string.IsNullOrWhiteSpace(contentText))
                {
                    using var doc = JsonDocument.Parse(contentText);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("spreadsheetId", out var sid))
                    {
                        var response = new GoogleReportExportResponse(
                            true,
                            sid.GetString(),
                            r.TryGetProperty("spreadsheetUrl", out var surl) ? surl.GetString() : null,
                            ds.FileName,
                            ds.ReportType,
                            ds.PeriodLabel,
                            ds.TotalExpenses,
                            ds.TotalTransactions,
                            r.TryGetProperty("exportVerified", out var ev) && ev.ValueKind == JsonValueKind.True,
                            ExcelReportService.SheetNames.ToList(),
                            Method: "google-mcp",
                            Message: "Report created in Google Sheets via Google MCP server.");

                        await _audit.LogAsync(userId, "ExportGoogleReportMcp", "Report", response.SpreadsheetId,
                            $"Type={ds.ReportType}, Period={ds.PeriodLabel}");
                        return Ok(response);
                    }
                }
                _logger.LogWarning("MCP export_excel_report_to_google returned error; falling back to direct Google Workspace API.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MCP export failed; falling back to direct Google Workspace API.");
            }
        }

        // 3. Direct Google Sheets + Drive API export (uses same refreshed token)
        try
        {
            var result = await _google.CreateGoogleSheetReportAsync(userId, ds, ct);
            await _audit.LogAsync(userId, "ExportGoogleReport", "Report", result.SpreadsheetId,
                $"Type={ds.ReportType}, Period={ds.PeriodLabel}, ExportVerified={result.ExportVerified}");
            return Ok(result);
        }
        catch (GoogleWorkspaceException gex)
        {
            return StatusCode((int)gex.StatusCode, new GoogleReportExportResponse(
                false, null, null, ds.FileName, ds.ReportType, ds.PeriodLabel, ds.TotalExpenses, ds.TotalTransactions, false,
                new List<string>(), ErrorCode: gex.ErrorCode, Message: gex.Message, FallbackAvailable: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure exporting Google Sheets report.");
            return StatusCode(500, new GoogleReportExportResponse(
                false, null, null, ds.FileName, ds.ReportType, ds.PeriodLabel, ds.TotalExpenses, ds.TotalTransactions, false,
                new List<string>(), ErrorCode: "google_export_failed",
                Message: "Failed to create the Google Sheets report. You can download a local .xlsx report instead.",
                FallbackAvailable: true));
        }
    }

    [HttpGet("history")]
    public async Task<ActionResult<object>> GetHistory()
    {
        var userId = GetCurrentUserId();
        var logs = await _db.AuditLogs
            .AsNoTracking()
            .Where(a => a.ActorUserId == userId &&
                (a.Action == "GenerateExcelReport" || a.Action == "ExportGoogleReport" || a.Action == "ExportGoogleReportMcp"))
            .OrderByDescending(a => a.CreatedAt)
            .Take(25)
            .Select(a => new
            {
                a.AuditLogId,
                a.Action,
                a.TargetId,
                a.Details,
                a.CreatedAt
            })
            .ToListAsync();

        return Ok(logs);
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }

    private string? ExtractBearerToken()
    {
        var auth = Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
    }
}
