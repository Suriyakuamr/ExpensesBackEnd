using System.Security.Claims;
using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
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
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;

    public GoogleAuthController(AppDbContext db, IConfiguration config, IHttpClientFactory httpClientFactory)
    {
        _db = db;
        _config = config;
        _httpClientFactory = httpClientFactory;
    }

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus()
    {
        var userId = GetCurrentUserId();
        var token = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId);
        var clientId = _config["GoogleOAuth:ClientId"];

        return Ok(new
        {
            configured = !string.IsNullOrWhiteSpace(clientId),
            connected = token != null && !string.IsNullOrWhiteSpace(token.AccessToken),
            googleEmail = token?.GoogleEmail,
            expiresAt = token?.ExpiresAt
        });
    }

    [HttpGet("auth-url")]
    public IActionResult GetAuthUrl()
    {
        var clientId = _config["GoogleOAuth:ClientId"];
        var redirectUri = _config["GoogleOAuth:RedirectUri"] ?? "http://localhost:5050/api/google/callback";
        if (string.IsNullOrWhiteSpace(clientId))
            return BadRequest(new { message = "Google OAuth ClientId is not configured in appsettings.json." });

        var userId = GetCurrentUserId();
        var scopes = Uri.EscapeDataString("https://www.googleapis.com/auth/drive.readonly https://www.googleapis.com/auth/spreadsheets.readonly https://www.googleapis.com/auth/presentations https://www.googleapis.com/auth/userinfo.email");
        var state = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{userId}:{Guid.NewGuid()}"));

        var url = $"https://accounts.google.com/o/oauth2/v2/auth?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&scope={scopes}&access_type=offline&prompt=consent&state={Uri.EscapeDataString(state)}";
        return Ok(new { authUrl = url });
    }

    [AllowAnonymous]
    [HttpGet("callback")]
    public async Task<IActionResult> Callback([FromQuery] string code, [FromQuery] string state)
    {
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
            return BadRequest("Missing code or state.");

        var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(state));
        var parts = decoded.Split(':');
        if (!int.TryParse(parts[0], out var userId))
            return BadRequest("Invalid state.");

        var clientId = _config["GoogleOAuth:ClientId"] ?? "";
        var clientSecret = _config["GoogleOAuth:ClientSecret"] ?? "";
        var redirectUri = _config["GoogleOAuth:RedirectUri"] ?? "http://localhost:5050/api/google/callback";

        var client = _httpClientFactory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        });

        var resp = await client.PostAsync("https://oauth2.googleapis.com/token", form);
        if (!resp.IsSuccessStatusCode)
            return BadRequest("Failed to exchange Google OAuth code.");

        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var accessToken = root.GetProperty("access_token").GetString() ?? "";
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

        var existing = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId);
        if (existing == null)
        {
            _db.GoogleTokens.Add(new GoogleToken
            {
                UserId = userId,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
                UpdatedAt = DateTime.UtcNow
            });
        }
        else
        {
            existing.AccessToken = accessToken;
            if (!string.IsNullOrWhiteSpace(refreshToken)) existing.RefreshToken = refreshToken;
            existing.ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn);
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        return Redirect("http://localhost:3000/settings?google=connected");
    }

    [HttpGet("token")]
    public async Task<IActionResult> GetAuthorizedToken()
    {
        var userId = GetCurrentUserId();
        var token = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId);
        if (token == null)
            return NotFound(new { message = "Google account is not connected." });

        return Ok(new
        {
            accessToken = token.AccessToken,
            refreshToken = token.RefreshToken,
            expiresAt = token.ExpiresAt
        });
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
        }
        return NoContent();
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
