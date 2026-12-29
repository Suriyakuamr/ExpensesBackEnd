using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/google")]
[Authorize]
public class GoogleAuthController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly GoogleWorkspaceService _google;
    private readonly AuditLogService _audit;

    public GoogleAuthController(AppDbContext db, GoogleWorkspaceService google, AuditLogService audit)
    {
        _db = db;
        _google = google;
        _audit = audit;
    }

    [HttpGet("status")]
    public async Task<ActionResult<GoogleStatusDto>> GetStatus(CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        return Ok(await _google.GetStatusAsync(userId, ct));
    }

    [HttpGet("auth-url")]
    public IActionResult GetAuthUrl()
    {
        try
        {
            var userId = GetCurrentUserId();
            var url = _google.BuildAuthorizationUrl(userId);
            return Ok(new { authUrl = url, scopes = GoogleWorkspaceService.RequiredScopes });
        }
        catch (GoogleWorkspaceException ex)
        {
            return StatusCode((int)ex.StatusCode, new { message = ex.Message, errorCode = ex.ErrorCode });
        }
    }

    [AllowAnonymous]
    [HttpGet("callback")]
    public async Task<IActionResult> Callback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken ct)
    {
        var frontendBase = _google.FrontendBaseUrl;

        if (!string.IsNullOrWhiteSpace(error))
            return Redirect($"{frontendBase}/google?google=error&reason={Uri.EscapeDataString(error)}");

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            return Redirect($"{frontendBase}/google?google=error&reason=missing_code_or_state");

        if (!_google.TryValidateSignedState(state, out var userId))
            return Redirect($"{frontendBase}/google?google=error&reason=invalid_or_expired_state");

        try
        {
            var token = await _google.ExchangeCodeAndSaveAsync(userId, code, ct);
            await _audit.LogAsync(userId, "GoogleOAuthConnected", "GoogleToken", userId.ToString(),
                $"Connected Google account ({token.GoogleEmail ?? "unknown"})");
            return Redirect($"{frontendBase}/google?google=connected");
        }
        catch (GoogleWorkspaceException ex)
        {
            return Redirect($"{frontendBase}/google?google=error&reason={Uri.EscapeDataString(ex.ErrorCode)}");
        }
    }

    [HttpGet("token")]
    public async Task<IActionResult> GetAuthorizedToken(CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        try
        {
            var token = await _google.GetValidTokenAsync(userId, ct);
            return Ok(new
            {
                accessToken = token.AccessToken,
                refreshToken = token.RefreshToken,
                expiresAt = token.ExpiresAt,
                googleEmail = token.GoogleEmail
            });
        }
        catch (GoogleWorkspaceException ex) when (ex.ErrorCode == "google_not_connected")
        {
            return NotFound(new { message = ex.Message, errorCode = ex.ErrorCode });
        }
        catch (GoogleWorkspaceException ex)
        {
            return StatusCode((int)ex.StatusCode, new { message = ex.Message, errorCode = ex.ErrorCode });
        }
    }

    [HttpGet("drive/files")]
    public async Task<ActionResult<List<GoogleDriveFileDto>>> ListDriveFiles([FromQuery] string? query = null, CancellationToken ct = default)
    {
        var userId = GetCurrentUserId();
        try
        {
            var files = await _google.ListDriveSpreadsheetsAsync(userId, query, ct);
            return Ok(files);
        }
        catch (GoogleWorkspaceException ex)
        {
            return StatusCode((int)ex.StatusCode, new { message = ex.Message, errorCode = ex.ErrorCode });
        }
    }

    [HttpDelete("disconnect")]
    public async Task<IActionResult> Disconnect()
    {
        var userId = GetCurrentUserId();
        var token = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId);
        if (token != null)
        {
            _db.GoogleTokens.Remove(token);
            await _db.SaveChangesAsync();
            await _audit.LogAsync(userId, "GoogleOAuthDisconnected", "GoogleToken", userId.ToString(), "Disconnected Google account.");
        }
        return NoContent();
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
