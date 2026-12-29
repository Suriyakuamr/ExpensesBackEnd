using System.ComponentModel.DataAnnotations;

namespace ExpenseTracker.Api.Models;

// Auth DTOs
public record RegisterRequest(
    [Required, MaxLength(120)] string Name,
    [Required, EmailAddress, MaxLength(200)] string Email,
    [Required, MinLength(6)] string Password
);

public record LoginRequest(
    [Required, EmailAddress] string Email,
    [Required] string Password
);

public record AuthResponse(
    string Token,
    UserDto User
);

public record UserDto(
    int UserId,
    string Name,
    string Email,
    string Role,
    bool IsActive,
    DateTime CreatedAt
);

public record UpdateProfileRequest(
    [Required, MaxLength(120)] string Name,
    [EmailAddress, MaxLength(200)] string? Email
);

public record ChangePasswordRequest(
    [Required] string CurrentPassword,
    [Required, MinLength(6)] string NewPassword
);

// Admin DTOs
public record AdminCreateUserRequest(
    [Required, MaxLength(120)] string Name,
    [Required, EmailAddress, MaxLength(200)] string Email,
    [Required, MinLength(6)] string Password,
    [Required] string Role
);

public record AdminUpdateRoleRequest([Required] string Role);
public record AdminToggleActiveRequest(bool IsActive);
public record SystemSettingUpdateRequest([Required] string SettingKey, [Required] string SettingValue);

public record PlatformStatsDto(
    int TotalUsers,
    int ActiveUsers,
    int TotalExpenses,
    decimal TotalExpenseAmount,
    int TotalImports,
    int TotalCategories
);

// Category DTOs
public record CategoryDto(
    int CategoryId,
    string CategoryName,
    string Icon,
    string Color,
    bool IsActive,
    decimal TotalSpent,
    int TransactionCount
);

public record CreateCategoryRequest(
    [Required, MaxLength(100)] string CategoryName,
    [MaxLength(50)] string Icon = "tag",
    [MaxLength(30)] string Color = "#6366f1"
);

public record UpdateCategoryRequest(
    [Required, MaxLength(100)] string CategoryName,
    [MaxLength(50)] string Icon,
    [MaxLength(30)] string Color,
    bool IsActive
);

// Expense DTOs
public record ExpenseDto(
    int ExpenseId,
    int UserId,
    int CategoryId,
    string CategoryName,
    string CategoryIcon,
    string CategoryColor,
    decimal Amount,
    DateTime ExpenseDate,
    string Description,
    string PaymentMethod,
    DateTime CreatedAt,
    DateTime UpdatedAt
);

public record CreateExpenseRequest(
    [Required] int CategoryId,
    [Range(0.01, 100000000)] decimal Amount,
    [Required] DateTime ExpenseDate,
    [MaxLength(500)] string Description = "",
    [MaxLength(50)] string PaymentMethod = "UPI"
);

public record UpdateExpenseRequest(
    [Required] int CategoryId,
    [Range(0.01, 100000000)] decimal Amount,
    [Required] DateTime ExpenseDate,
    [MaxLength(500)] string Description = "",
    [MaxLength(50)] string PaymentMethod = "UPI"
);

// Dashboard & Analytics DTOs
public record CategoryTotalDto(
    int CategoryId,
    string CategoryName,
    string Icon,
    string Color,
    decimal Total,
    int Count
);

public record DailyBreakdownDto(string Date, decimal Total, int Count);
public record MonthlyBreakdownDto(int Month, string MonthName, decimal Total, int Count);

public record TodaySummaryDto(
    decimal TotalAmount,
    int TransactionCount,
    ExpenseDto? HighestExpense,
    List<CategoryTotalDto> CategoryBreakdown
);

public record WeeklySummaryDto(
    decimal TotalAmount,
    int TransactionCount,
    DateTime WeekStart,
    DateTime WeekEnd,
    List<DailyBreakdownDto> DailyBreakdown,
    List<CategoryTotalDto> CategoryBreakdown
);

public record MonthlySummaryDto(
    int Year,
    int Month,
    decimal TotalAmount,
    decimal PreviousMonthTotal,
    decimal ChangePercentage,
    CategoryTotalDto? HighestSpendingCategory,
    List<CategoryTotalDto> CategoryBreakdown,
    List<DailyBreakdownDto> DailyBreakdown
);

public record YearlySummaryDto(
    int Year,
    decimal TotalAmount,
    MonthlyBreakdownDto? HighestSpendingMonth,
    List<MonthlyBreakdownDto> MonthlyBreakdown,
    List<CategoryTotalDto> CategoryBreakdown
);

public record CategoryAnalyticsDto(
    CategoryDto Category,
    decimal TotalSpending,
    int TransactionCount,
    List<DailyBreakdownDto> DailyBreakdown,
    List<MonthlyBreakdownDto> MonthlyBreakdown,
    Dictionary<int, decimal> YearlyBreakdown,
    List<ExpenseDto> Expenses
);

// Excel Import DTOs
public record ExcelPreviewCell(int Row, int Col, string Value, bool IsNumeric, decimal? NumericValue);

public record DetectedImportCandidateDto(
    int SourceRow,
    int SourceCol,
    string SheetName,
    string? MonthName,
    int? DetectedMonth,
    int? DetectedYear,
    string RawDescription,
    decimal Amount,
    bool IsSummaryRow,
    string? SummaryReason,
    DateTime? SuggestedDate,
    int? SuggestedCategoryId,
    string? SuggestedCategoryName,
    bool IsDuplicate
);

public record ExcelPreviewResponse(
    string FileName,
    string FileHash,
    bool FileAlreadyImported,
    List<string> SheetNames,
    List<string> DetectedMonthColumns,
    List<List<string>> RawPreviewGrid,
    List<DetectedImportCandidateDto> Candidates
);

public record ApprovedImportRow(
    int SourceRow,
    int CategoryId,
    decimal Amount,
    DateTime ExpenseDate,
    string Description,
    string PaymentMethod = "UPI"
);

public record ConfirmImportRequest(
    [Required] string FileName,
    string? FileHash,
    [Required] List<ApprovedImportRow> Rows
);

public record ImportResultDto(
    int ImportId,
    string FileName,
    int TotalRecords,
    int SuccessfulRecords,
    int FailedRecords,
    string ImportStatus,
    List<ImportRecordDto> Records
);

public record ImportRecordDto(
    int ImportRecordId,
    int SourceRow,
    int? ExpenseId,
    string ImportStatus,
    string? ErrorMessage
);

public record ImportHistoryDto(
    int ImportId,
    string FileName,
    DateTime ImportedAt,
    int TotalRecords,
    int SuccessfulRecords,
    int FailedRecords,
    string ImportStatus
);

// AI Assistant DTOs
public record AiConversationMessage(
    [Required] string Role, // "user" | "assistant"
    [Required] string Content
);

public record AiChatRequest(
    [Required] string Message,
    bool ConfirmAction = false,
    AiPendingAction? PendingAction = null,
    List<AiConversationMessage>? History = null
);

public record AiPendingAction(
    string ActionType, // "AddExpense" | "CreateCategory"
    decimal? Amount,
    string? CategoryName,
    int? CategoryId,
    DateTime? ExpenseDate,
    string? Description,
    string? PaymentMethod
);

public record AiStructuredCardMetric(string Label, string Value, string? Subtext = null);

public record AiStructuredCard(
    string Title,
    string Type, // "summary" | "comparison" | "categories" | "transactions"
    List<AiStructuredCardMetric> Metrics,
    List<object>? Rows = null
);

public record AiChatResponse(
    string Reply,
    bool RequiresConfirmation,
    AiPendingAction? PendingAction,
    object? Data,
    bool IsError = false,
    bool Retryable = false,
    bool AiConfigured = true,
    string? Provider = null,
    string? Model = null,
    List<string>? ToolsUsed = null,
    List<string>? FollowUpSuggestions = null,
    AiStructuredCard? Card = null
);

public record AiStatusDto(
    bool Configured,
    string Provider,
    string Model,
    string EndpointConfigured,
    bool McpEnabled,
    string? McpServerUrl,
    string Message
);

public record AiToolDefinitionDto(
    string Name,
    string Description,
    object ParametersSchema
);

public record AiToolCallRequest(
    Dictionary<string, System.Text.Json.JsonElement>? Arguments
);

// Extended Dashboard Overview DTO
public record DashboardOverviewDto(
    decimal TotalAllTime,
    int TotalTransactionsAllTime,
    decimal TodayTotal,
    int TodayCount,
    ExpenseDto? TodayHighest,
    decimal WeekTotal,
    int WeekCount,
    decimal MonthTotal,
    decimal PreviousMonthTotal,
    decimal MonthChangePercentage,
    decimal AverageDailyThisMonth,
    CategoryTotalDto? MonthTopCategory,
    decimal YearTotal,
    int Year,
    MonthlyBreakdownDto? YearHighestMonth,
    List<ExpenseDto> RecentTransactions
);

// Reports DTOs
public record ReportRequest(
    string ReportType = "monthly", // daily | weekly | monthly | yearly | category | custom | overall
    DateTime? Date = null,
    int? Year = null,
    int? Month = null,
    DateTime? StartDate = null,
    DateTime? EndDate = null,
    int? CategoryId = null
);

public record ReportCategoryRowDto(
    string Category,
    decimal TotalAmount,
    decimal Percentage,
    int TransactionCount,
    decimal AverageAmount
);

public record ReportMonthlyRowDto(
    int Year,
    int Month,
    string MonthLabel,
    decimal TotalAmount,
    decimal PreviousMonthAmount,
    decimal Delta,
    decimal PercentageChange,
    int TransactionCount
);

public record ReportPreviewDto(
    string ReportTitle,
    string ReportType,
    string PeriodLabel,
    DateTime? StartDate,
    DateTime? EndDate,
    decimal TotalExpenses,
    int TotalTransactions,
    decimal AverageDailyExpense,
    string HighestExpenseCategory,
    decimal HighestExpenseCategoryAmount,
    List<ReportCategoryRowDto> CategoryAnalysis,
    List<ReportMonthlyRowDto> MonthlyAnalysis,
    List<string> SheetsIncluded
);

public record GoogleReportExportResponse(
    bool Success,
    string? SpreadsheetId,
    string? SpreadsheetUrl,
    string? FileName,
    string ReportType,
    string PeriodLabel,
    decimal TotalExpenses,
    int TotalTransactions,
    bool ExportVerified,
    List<string> SheetNames,
    string? Method = null,
    string? ErrorCode = null,
    string? Message = null,
    bool FallbackAvailable = true
);

public record GoogleDriveFileDto(
    string Id,
    string Name,
    string MimeType,
    DateTime? ModifiedTime,
    string? Size,
    string? WebViewLink
);

public record GoogleStatusDto(
    bool Configured,
    bool Connected,
    string? GoogleEmail,
    DateTime? ExpiresAt,
    bool IsExpired,
    bool HasRefreshToken,
    bool HasWriteScopes,
    List<string> ConfiguredScopes,
    string? Message = null
);

public record McpStatusDto(
    bool Configured,
    bool Connected,
    string? ServerUrl,
    string? ProtocolVersion,
    int ToolCount,
    string? Error = null
);

public record McpToolDto(
    string Name,
    string Description
);

