using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

public class GoogleWorkspaceException : Exception
{
    public string ErrorCode { get; }
    public HttpStatusCode StatusCode { get; }

    public GoogleWorkspaceException(string message, string errorCode, HttpStatusCode statusCode = HttpStatusCode.BadGateway, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
        StatusCode = statusCode;
    }
}

public class GoogleWorkspaceService
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GoogleWorkspaceService> _logger;

    public static readonly string[] RequiredScopes =
    {
        "https://www.googleapis.com/auth/drive.file",
        "https://www.googleapis.com/auth/drive.readonly",
        "https://www.googleapis.com/auth/spreadsheets",
        "https://www.googleapis.com/auth/presentations",
        "https://www.googleapis.com/auth/userinfo.email"
    };

    public GoogleWorkspaceService(
        AppDbContext db,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<GoogleWorkspaceService> logger)
    {
        _db = db;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string ClientId => FirstNonEmpty(_config["GoogleOAuth:ClientId"], Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID"));
    public string ClientSecret => FirstNonEmpty(_config["GoogleOAuth:ClientSecret"], Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET"));
    public string RedirectUri => FirstNonEmpty(
        _config["GoogleOAuth:RedirectUri"],
        Environment.GetEnvironmentVariable("GOOGLE_REDIRECT_URI"),
        "http://localhost:5050/api/google/callback");
    public string FrontendBaseUrl => FirstNonEmpty(
        _config["GoogleOAuth:FrontendBaseUrl"],
        Environment.GetEnvironmentVariable("FRONTEND_BASE_URL"),
        _config.GetSection("Cors:AllowedOrigins").Get<string[]>()?.LastOrDefault(o => o.StartsWith("https://", StringComparison.OrdinalIgnoreCase)),
        "http://localhost:3000").TrimEnd('/');

    public bool IsOAuthConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);

    public string BuildSignedState(int userId)
    {
        var payload = $"{userId}:{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}:{Guid.NewGuid():N}";
        var sig = ComputeStateSignature(payload);
        var raw = $"{payload}:{sig}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    public bool TryValidateSignedState(string state, out int userId)
    {
        userId = 0;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(state));
            var parts = decoded.Split(':');
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[0], out userId)) return false;
            if (!long.TryParse(parts[1], out var ts)) return false;

            // 15-minute validity window
            var age = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts);
            if (age > 900) return false;

            var payload = $"{parts[0]}:{parts[1]}:{parts[2]}";
            var expected = ComputeStateSignature(payload);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected),
                Encoding.UTF8.GetBytes(parts[3]));
        }
        catch
        {
            return false;
        }
    }

    public string BuildAuthorizationUrl(int userId)
    {
        if (!IsOAuthConfigured)
            throw new GoogleWorkspaceException(
                "Google OAuth credentials (ClientId and ClientSecret) are not configured on the backend.",
                "oauth_not_configured",
                HttpStatusCode.BadRequest);

        var scopes = Uri.EscapeDataString(string.Join(" ", RequiredScopes));
        var state = BuildSignedState(userId);
        return $"https://accounts.google.com/o/oauth2/v2/auth?client_id={Uri.EscapeDataString(ClientId)}" +
               $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
               $"&response_type=code&scope={scopes}&access_type=offline&prompt=consent&state={Uri.EscapeDataString(state)}";
    }

    public async Task<GoogleToken> ExchangeCodeAndSaveAsync(int userId, string code, CancellationToken ct = default)
    {
        var client = _httpClientFactory.CreateClient("GoogleOAuth");
        client.Timeout = TimeSpan.FromSeconds(20);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = ClientId,
            ["client_secret"] = ClientSecret,
            ["redirect_uri"] = RedirectUri,
            ["grant_type"] = "authorization_code"
        });

        using var resp = await client.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Google OAuth token exchange failed ({Status}).", (int)resp.StatusCode);
            throw new GoogleWorkspaceException("Failed to exchange Google authorization code.", "token_exchange_failed", HttpStatusCode.BadRequest);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var accessToken = root.GetProperty("access_token").GetString() ?? "";
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;

        var email = await TryFetchGoogleEmailAsync(accessToken, ct);

        var existing = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId, ct);
        if (existing == null)
        {
            existing = new GoogleToken
            {
                UserId = userId,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
                GoogleEmail = email,
                UpdatedAt = DateTime.UtcNow
            };
            _db.GoogleTokens.Add(existing);
        }
        else
        {
            existing.AccessToken = accessToken;
            if (!string.IsNullOrWhiteSpace(refreshToken)) existing.RefreshToken = refreshToken;
            existing.ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn);
            if (!string.IsNullOrWhiteSpace(email)) existing.GoogleEmail = email;
            existing.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync(ct);
        return existing;
    }

    public async Task<GoogleStatusDto> GetStatusAsync(int userId, CancellationToken ct = default)
    {
        var token = await _db.GoogleTokens.AsNoTracking().FirstOrDefaultAsync(g => g.UserId == userId, ct);
        bool connected = token != null && !string.IsNullOrWhiteSpace(token.AccessToken);
        bool isExpired = token != null && token.ExpiresAt <= DateTime.UtcNow;
        bool hasRefresh = token != null && !string.IsNullOrWhiteSpace(token.RefreshToken);

        string? message = null;
        if (!IsOAuthConfigured)
            message = "Google OAuth ClientId/ClientSecret are not configured on the backend. Local .xlsx export still works.";
        else if (!connected)
            message = "Connect your Google account to export formatted reports to Google Sheets and browse Google Drive files.";
        else if (isExpired && !hasRefresh)
            message = "Your Google session has expired. Please reconnect your Google account.";
        else if (isExpired && hasRefresh)
            message = "Access token expired and will refresh automatically on your next Google request.";

        return new GoogleStatusDto(
            IsOAuthConfigured,
            connected,
            token?.GoogleEmail,
            token?.ExpiresAt,
            isExpired,
            hasRefresh,
            HasWriteScopes: IsOAuthConfigured,
            RequiredScopes.ToList(),
            message);
    }

    /// <summary>
    /// Returns a valid Google access token, automatically refreshing via RefreshToken when expired or expiring soon.
    /// </summary>
    public async Task<GoogleToken> GetValidTokenAsync(int userId, CancellationToken ct = default)
    {
        var token = await _db.GoogleTokens.FirstOrDefaultAsync(g => g.UserId == userId, ct);
        if (token == null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            throw new GoogleWorkspaceException(
                "Google account is not connected. Please connect your Google account under Google Integration or download a local .xlsx report instead.",
                "google_not_connected",
                HttpStatusCode.PreconditionFailed);
        }

        // Refresh if expired or within 2 minutes of expiry
        if (token.ExpiresAt <= DateTime.UtcNow.AddMinutes(2))
        {
            if (string.IsNullOrWhiteSpace(token.RefreshToken) || !IsOAuthConfigured)
            {
                throw new GoogleWorkspaceException(
                    "Your Google access token has expired and cannot be refreshed automatically. Please reconnect your Google account.",
                    "google_token_expired",
                    HttpStatusCode.Unauthorized);
            }

            await RefreshAccessTokenAsync(token, ct);
        }

        return token;
    }

    private async Task RefreshAccessTokenAsync(GoogleToken token, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("GoogleOAuth");
        client.Timeout = TimeSpan.FromSeconds(15);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["client_secret"] = ClientSecret,
            ["refresh_token"] = token.RefreshToken!,
            ["grant_type"] = "refresh_token"
        });

        using var resp = await client.PostAsync("https://oauth2.googleapis.com/token", form, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Google refresh token failed for UserId={UserId} ({Status}).", token.UserId, (int)resp.StatusCode);
            throw new GoogleWorkspaceException(
                "Your Google authorization expired or was revoked. Please reconnect your Google account.",
                "google_refresh_failed",
                HttpStatusCode.Unauthorized);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        token.AccessToken = root.GetProperty("access_token").GetString() ?? "";
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
        token.ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn);
        token.UpdatedAt = DateTime.UtcNow;

        if (string.IsNullOrWhiteSpace(token.GoogleEmail))
            token.GoogleEmail = await TryFetchGoogleEmailAsync(token.AccessToken, ct);

        await _db.SaveChangesAsync(ct);
    }

    public async Task<List<GoogleDriveFileDto>> ListDriveSpreadsheetsAsync(int userId, string? query = null, CancellationToken ct = default)
    {
        var token = await GetValidTokenAsync(userId, ct);
        var client = _httpClientFactory.CreateClient("GoogleDrive");
        client.Timeout = TimeSpan.FromSeconds(20);

        var mimeFilter = "(mimeType='application/vnd.google-apps.spreadsheet' or mimeType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet')";
        var q = string.IsNullOrWhiteSpace(query)
            ? $"{mimeFilter} and trashed=false"
            : $"{mimeFilter} and trashed=false and name contains '{query.Replace("'", "\\'")}'";

        var url = $"https://www.googleapis.com/drive/v3/files?q={Uri.EscapeDataString(q)}&pageSize=30&fields=files(id,name,mimeType,modifiedTime,size,webViewLink)&orderBy=modifiedTime%20desc";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);

        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        ThrowIfGoogleError(resp, body, "listing Google Drive files");

        using var doc = JsonDocument.Parse(body);
        var list = new List<GoogleDriveFileDto>();
        if (doc.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in files.EnumerateArray())
            {
                DateTime? mod = null;
                if (f.TryGetProperty("modifiedTime", out var mt) && DateTime.TryParse(mt.GetString(), out var parsedMt))
                    mod = parsedMt;

                list.Add(new GoogleDriveFileDto(
                    f.GetProperty("id").GetString() ?? "",
                    f.GetProperty("name").GetString() ?? "Untitled",
                    f.GetProperty("mimeType").GetString() ?? "",
                    mod,
                    f.TryGetProperty("size", out var sz) ? sz.GetString() : null,
                    f.TryGetProperty("webViewLink", out var link) ? link.GetString() : null));
            }
        }
        return list;
    }

    /// <summary>
    /// Creates a formatted 4-sheet Google Spreadsheet and verifies export-to-.xlsx via Google Drive API.
    /// </summary>
    public async Task<GoogleReportExportResponse> CreateGoogleSheetReportAsync(
        int userId,
        BuiltReportDataset ds,
        CancellationToken ct = default)
    {
        var token = await GetValidTokenAsync(userId, ct);
        var client = _httpClientFactory.CreateClient("GoogleSheets");
        client.Timeout = TimeSpan.FromSeconds(30);

        // 1. Create spreadsheet with 4 required sheets
        var createBody = new
        {
            properties = new { title = $"{ds.ReportTitle} — {ds.PeriodLabel}" },
            sheets = ExcelReportService.SheetNames.Select((name, idx) => new
            {
                properties = new { sheetId = idx + 1, title = name, index = idx, gridProperties = new { frozenRowCount = name == "Expense Summary" ? 4 : 1 } }
            }).ToList()
        };

        using var createReq = new HttpRequestMessage(HttpMethod.Post, "https://sheets.googleapis.com/v4/spreadsheets");
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        createReq.Content = new StringContent(JsonSerializer.Serialize(createBody), Encoding.UTF8, "application/json");

        using var createResp = await client.SendAsync(createReq, ct);
        var createJson = await createResp.Content.ReadAsStringAsync(ct);
        ThrowIfGoogleError(createResp, createJson, "creating Google Spreadsheet");

        using var createDoc = JsonDocument.Parse(createJson);
        var spreadsheetId = createDoc.RootElement.GetProperty("spreadsheetId").GetString()!;
        var spreadsheetUrl = createDoc.RootElement.TryGetProperty("spreadsheetUrl", out var su)
            ? su.GetString()
            : $"https://docs.google.com/spreadsheets/d/{spreadsheetId}/edit";

        // 2. Populate all 4 sheets via values.batchUpdate
        var summaryValues = new List<List<object>>
        {
            new() { ds.ReportTitle, "", "" },
            new() { $"Prepared for: {ds.UserName} | Generated: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC", "", "" },
            new() { "", "", "" },
            new() { "Metric", "Value", "Notes" },
            new() { "Report Title", ds.ReportTitle, "" },
            new() { "Selected Period", ds.PeriodLabel, ds.ReportType.ToUpperInvariant() },
            new() { "Total Expenses", ds.TotalExpenses, "INR" },
            new() { "Total Transactions", ds.TotalTransactions, ds.TotalTransactions == 0 ? "No records" : "Recorded entries" },
            new() { "Average Daily Expense", ds.AverageDailyExpense, "INR" },
            new() { "Highest Expense Category", ds.HighestExpenseCategory, ds.HighestExpenseCategoryAmount }
        };

        var txValues = new List<List<object>>
        {
            new() { "Date", "Description", "Category", "Amount", "Payment Method" }
        };
        if (ds.Transactions.Count == 0)
        {
            txValues.Add(new List<object> { "No transactions recorded for this period.", "", "", "", "" });
        }
        else
        {
            foreach (var e in ds.Transactions)
            {
                txValues.Add(new List<object>
                {
                    e.ExpenseDate.ToString("yyyy-MM-dd"),
                    e.Description ?? "",
                    e.Category?.CategoryName ?? "Other",
                    e.Amount,
                    e.PaymentMethod ?? "UPI"
                });
            }
            txValues.Add(new List<object> { "", "", "TOTAL", ds.TotalExpenses, "" });
        }

        var catValues = new List<List<object>>
        {
            new() { "Category", "Total Amount", "% of Total", "Transaction Count", "Avg Amount" }
        };
        if (ds.CategoryAnalysis.Count == 0)
        {
            catValues.Add(new List<object> { "No category data for this period.", "", "", "", "" });
        }
        else
        {
            foreach (var c in ds.CategoryAnalysis)
            {
                catValues.Add(new List<object> { c.Category, c.TotalAmount, c.Percentage / 100m, c.TransactionCount, c.AverageAmount });
            }
        }

        var monthValues = new List<List<object>>
        {
            new() { "Month", "Total Expenses", "Monthly Comparison (Delta)", "% Change", "Transaction Count" }
        };
        if (ds.MonthlyAnalysis.Count == 0)
        {
            monthValues.Add(new List<object> { "No monthly data for this period.", "", "", "", "" });
        }
        else
        {
            foreach (var m in ds.MonthlyAnalysis)
            {
                monthValues.Add(new List<object> { m.MonthLabel, m.TotalAmount, m.Delta, m.PercentageChange / 100m, m.TransactionCount });
            }
        }

        var batchValuesPayload = new
        {
            valueInputOption = "USER_ENTERED",
            data = new[]
            {
                new { range = "'Expense Summary'!A1:C10", values = summaryValues },
                new { range = $"'Transactions'!A1:E{txValues.Count}", values = txValues },
                new { range = $"'Category Analysis'!A1:E{catValues.Count}", values = catValues },
                new { range = $"'Monthly Analysis'!A1:E{monthValues.Count}", values = monthValues }
            }
        };

        using var valReq = new HttpRequestMessage(HttpMethod.Post, $"https://sheets.googleapis.com/v4/spreadsheets/{spreadsheetId}/values:batchUpdate");
        valReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        valReq.Content = new StringContent(JsonSerializer.Serialize(batchValuesPayload), Encoding.UTF8, "application/json");
        using var valResp = await client.SendAsync(valReq, ct);
        var valJson = await valResp.Content.ReadAsStringAsync(ct);
        ThrowIfGoogleError(valResp, valJson, "writing data to Google Spreadsheet");

        // 3. Apply bold header styling & basic filter
        var formatRequests = new List<object>
        {
            BuildHeaderFormatRequest(sheetId: 1, startRow: 3, endRow: 4, colCount: 3),
            BuildHeaderFormatRequest(sheetId: 2, startRow: 0, endRow: 1, colCount: 5),
            BuildHeaderFormatRequest(sheetId: 3, startRow: 0, endRow: 1, colCount: 5),
            BuildHeaderFormatRequest(sheetId: 4, startRow: 0, endRow: 1, colCount: 5)
        };
        using var fmtReq = new HttpRequestMessage(HttpMethod.Post, $"https://sheets.googleapis.com/v4/spreadsheets/{spreadsheetId}:batchUpdate");
        fmtReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        fmtReq.Content = new StringContent(JsonSerializer.Serialize(new { requests = formatRequests }), Encoding.UTF8, "application/json");
        await client.SendAsync(fmtReq, ct); // styling failure is non-fatal

        // 4. Verify export-to-Excel (.xlsx) succeeds via Drive API
        bool exportVerified = false;
        try
        {
            var exportUrl = $"https://www.googleapis.com/drive/v3/files/{spreadsheetId}/export?mimeType={Uri.EscapeDataString("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")}";
            using var expReq = new HttpRequestMessage(HttpMethod.Get, exportUrl);
            expReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            using var expResp = await client.SendAsync(expReq, ct);
            if (expResp.IsSuccessStatusCode)
            {
                var exportedBytes = await expResp.Content.ReadAsByteArrayAsync(ct);
                exportVerified = exportedBytes.Length > 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Verification export to .xlsx failed for SpreadsheetId={SpreadsheetId}.", spreadsheetId);
        }

        return new GoogleReportExportResponse(
            Success: true,
            SpreadsheetId: spreadsheetId,
            SpreadsheetUrl: spreadsheetUrl,
            FileName: ds.FileName,
            ReportType: ds.ReportType,
            PeriodLabel: ds.PeriodLabel,
            TotalExpenses: ds.TotalExpenses,
            TotalTransactions: ds.TotalTransactions,
            ExportVerified: exportVerified,
            SheetNames: ExcelReportService.SheetNames.ToList(),
            Method: "google-sheets-api",
            Message: exportVerified
                ? "Google Sheets report created and verified for .xlsx export."
                : "Google Sheets report created successfully.");
    }

    private static object BuildHeaderFormatRequest(int sheetId, int startRow, int endRow, int colCount) => new
    {
        repeatCell = new
        {
            range = new { sheetId, startRowIndex = startRow, endRowIndex = endRow, startColumnIndex = 0, endColumnIndex = colCount },
            cell = new
            {
                userEnteredFormat = new
                {
                    backgroundColor = new { red = 0.216, green = 0.188, blue = 0.639 },
                    textFormat = new { bold = true, foregroundColor = new { red = 1.0, green = 1.0, blue = 1.0 } }
                }
            },
            fields = "userEnteredFormat(backgroundColor,textFormat)"
        }
    };

    private async Task<string?> TryFetchGoogleEmailAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("GoogleOAuth");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("email", out var em) ? em.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ThrowIfGoogleError(HttpResponseMessage resp, string body, string action)
    {
        if (resp.IsSuccessStatusCode) return;

        string errMsg = $"Google API error while {action} (HTTP {(int)resp.StatusCode}).";
        string errCode = "google_api_error";

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            errCode = "google_unauthorized";
            errMsg = "Google authorization expired or is invalid. Please reconnect your Google account.";
        }
        else if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            errCode = "google_permission_denied";
            errMsg = "Insufficient Google permissions. Please reconnect your Google account to grant Drive and Sheets write scopes.";
        }
        else if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            errCode = "google_rate_limited";
            errMsg = "Google API rate limit reached. Please retry in a few moments.";
        }
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m))
                    errMsg = $"Google API error while {action}: {m.GetString()}";
            }
            catch
            {
                // ignore
            }
        }

        throw new GoogleWorkspaceException(errMsg, errCode, resp.StatusCode);
    }

    private string ComputeStateSignature(string payload)
    {
        var secret = _config["Jwt:Key"] ?? "ExpenseTrackerStateSigningKey";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()[..24];
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return string.Empty;
    }
}
