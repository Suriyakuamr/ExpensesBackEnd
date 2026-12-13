using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ExpenseTracker.Api.Models;

public static class UserRoles
{
    public const string SuperAdmin = "SuperAdmin";
    public const string User = "User";
}

public class User
{
    [Key]
    public int UserId { get; set; }

    [Required, MaxLength(120)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string Email { get; set; } = string.Empty;

    [Required]
    public string PasswordHash { get; set; } = string.Empty;

    [Required, MaxLength(30)]
    public string Role { get; set; } = UserRoles.User;

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<Category> Categories { get; set; } = new List<Category>();
    public ICollection<Expense> Expenses { get; set; } = new List<Expense>();
    public ICollection<ImportHistory> ImportHistories { get; set; } = new List<ImportHistory>();
}

public class Category
{
    [Key]
    public int CategoryId { get; set; }

    [Required]
    public int UserId { get; set; }

    [Required, MaxLength(100)]
    public string CategoryName { get; set; } = string.Empty;

    [MaxLength(50)]
    public string Icon { get; set; } = "wallet";

    [MaxLength(30)]
    public string Color { get; set; } = "#6366f1";

    public bool IsActive { get; set; } = true;

    public User? User { get; set; }
    public ICollection<Expense> Expenses { get; set; } = new List<Expense>();
}

public class Expense
{
    [Key]
    public int ExpenseId { get; set; }

    [Required]
    public int UserId { get; set; }

    [Required]
    public int CategoryId { get; set; }

    [Column(TypeName = "decimal(18,2)")]
    public decimal Amount { get; set; }

    public DateTime ExpenseDate { get; set; }

    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(50)]
    public string PaymentMethod { get; set; } = "UPI";

    [MaxLength(128)]
    public string? ImportFingerprint { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public User? User { get; set; }
    public Category? Category { get; set; }
}

public class ImportHistory
{
    [Key]
    public int ImportId { get; set; }

    [Required]
    public int UserId { get; set; }

    [Required, MaxLength(260)]
    public string FileName { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? FileHash { get; set; }

    public DateTime ImportedAt { get; set; } = DateTime.UtcNow;

    public int TotalRecords { get; set; }
    public int SuccessfulRecords { get; set; }
    public int FailedRecords { get; set; }

    [Required, MaxLength(40)]
    public string ImportStatus { get; set; } = "Completed";

    public User? User { get; set; }
    public ICollection<ImportRecord> ImportRecords { get; set; } = new List<ImportRecord>();
}

public class ImportRecord
{
    [Key]
    public int ImportRecordId { get; set; }

    [Required]
    public int ImportId { get; set; }

    public int? ExpenseId { get; set; }

    public int SourceRow { get; set; }

    [Required, MaxLength(40)]
    public string ImportStatus { get; set; } = "Success";

    [MaxLength(500)]
    public string? ErrorMessage { get; set; }

    public ImportHistory? ImportHistory { get; set; }
    public Expense? Expense { get; set; }
}

public class GoogleToken
{
    [Key]
    public int GoogleTokenId { get; set; }

    [Required]
    public int UserId { get; set; }

    [Required]
    public string AccessToken { get; set; } = string.Empty;

    public string? RefreshToken { get; set; }

    public DateTime ExpiresAt { get; set; }

    [MaxLength(200)]
    public string? GoogleEmail { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public User? User { get; set; }
}

public class AuditLog
{
    [Key]
    public int AuditLogId { get; set; }

    public int? ActorUserId { get; set; }

    [Required, MaxLength(100)]
    public string Action { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? TargetEntity { get; set; }

    [MaxLength(100)]
    public string? TargetId { get; set; }

    [MaxLength(1000)]
    public string? Details { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class SystemSetting
{
    [Key, MaxLength(100)]
    public string SettingKey { get; set; } = string.Empty;

    [Required, MaxLength(1000)]
    public string SettingValue { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
