using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Services;

public static class DefaultCategoriesSeeder
{
    public static readonly (string Name, string Icon, string Color)[] Defaults = new[]
    {
        ("Petrol", "fuel", "#f97316"),
        ("Food", "utensils", "#ef4444"),
        ("Groceries", "shopping-cart", "#22c55e"),
        ("Shopping", "shopping-bag", "#ec4899"),
        ("Travel", "plane", "#3b82f6"),
        ("Rent", "home", "#8b5cf6"),
        ("Electricity", "zap", "#eab308"),
        ("Mobile Recharge", "smartphone", "#06b6d4"),
        ("Internet", "wifi", "#0ea5e9"),
        ("Medical", "heart-pulse", "#f43f5e"),
        ("Entertainment", "film", "#a855f7"),
        ("Education", "graduation-cap", "#14b8a6"),
        ("Personal Care", "sparkles", "#d946ef"),
        ("Other", "more-horizontal", "#64748b")
    };

    public static async Task SeedUserCategoriesAsync(AppDbContext db, int userId)
    {
        var existingNames = await db.Categories
            .Where(c => c.UserId == userId)
            .Select(c => c.CategoryName.ToLower())
            .ToListAsync();

        var toAdd = Defaults
            .Where(d => !existingNames.Contains(d.Name.ToLower()))
            .Select(d => new Category
            {
                UserId = userId,
                CategoryName = d.Name,
                Icon = d.Icon,
                Color = d.Color,
                IsActive = true
            })
            .ToList();

        if (toAdd.Count > 0)
        {
            db.Categories.AddRange(toAdd);
            await db.SaveChangesAsync();
        }
    }

    public static async Task EnsureDatabaseSeededAsync(AppDbContext db)
    {
        if (!db.Database.IsRelational())
        {
            await db.Database.EnsureCreatedAsync();
        }
        else
        {
            await EnsureSqlServerSchemaAsync(db);
        }

        // Seed default system settings
        var defaultSettings = new Dictionary<string, string>
        {
            ["CurrencySymbol"] = "₹",
            ["AllowRegistration"] = "true",
            ["MaxImportRows"] = "5000"
        };

        foreach (var kv in defaultSettings)
        {
            if (!await db.SystemSettings.AnyAsync(s => s.SettingKey == kv.Key))
            {
                db.SystemSettings.Add(new SystemSetting
                {
                    SettingKey = kv.Key,
                    SettingValue = kv.Value,
                    UpdatedAt = DateTime.UtcNow
                });
            }
        }

        // Seed SuperAdmin if none exists
        if (!await db.Users.AnyAsync(u => u.Role == UserRoles.SuperAdmin))
        {
            var admin = new User
            {
                Name = "Super Admin",
                Email = "admin@expensetracker.local",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("Admin@123"),
                Role = UserRoles.SuperAdmin,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            await SeedUserCategoriesAsync(db, admin.UserId);
        }

        await db.SaveChangesAsync();
    }

    private static async Task EnsureSqlServerSchemaAsync(AppDbContext db)
    {
        const string sql = """
            IF OBJECT_ID(N'[dbo].[Users]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[Users] (
                    [UserId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [Name] NVARCHAR(120) NOT NULL,
                    [Email] NVARCHAR(200) NOT NULL,
                    [PasswordHash] NVARCHAR(MAX) NOT NULL,
                    [Role] NVARCHAR(30) NOT NULL,
                    [IsActive] BIT NOT NULL,
                    [CreatedAt] DATETIME2 NOT NULL
                );
                CREATE UNIQUE INDEX [IX_Users_Email] ON [dbo].[Users] ([Email]);
            END;

            IF OBJECT_ID(N'[dbo].[Categories]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[Categories] (
                    [CategoryId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserId] INT NOT NULL,
                    [CategoryName] NVARCHAR(100) NOT NULL,
                    [Icon] NVARCHAR(50) NOT NULL,
                    [Color] NVARCHAR(30) NOT NULL,
                    [IsActive] BIT NOT NULL,
                    CONSTRAINT [FK_Categories_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([UserId]) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX [IX_Categories_UserId_CategoryName] ON [dbo].[Categories] ([UserId], [CategoryName]);
            END;

            IF OBJECT_ID(N'[dbo].[Expenses]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[Expenses] (
                    [ExpenseId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserId] INT NOT NULL,
                    [CategoryId] INT NOT NULL,
                    [Amount] DECIMAL(18,2) NOT NULL,
                    [ExpenseDate] DATETIME2 NOT NULL,
                    [Description] NVARCHAR(500) NOT NULL,
                    [PaymentMethod] NVARCHAR(50) NOT NULL,
                    [ImportFingerprint] NVARCHAR(128) NULL,
                    [CreatedAt] DATETIME2 NOT NULL,
                    [UpdatedAt] DATETIME2 NOT NULL,
                    CONSTRAINT [FK_Expenses_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([UserId]),
                    CONSTRAINT [FK_Expenses_Categories_CategoryId] FOREIGN KEY ([CategoryId]) REFERENCES [dbo].[Categories] ([CategoryId])
                );
                CREATE INDEX [IX_Expenses_UserId_ExpenseDate] ON [dbo].[Expenses] ([UserId], [ExpenseDate]);
                CREATE INDEX [IX_Expenses_UserId_CategoryId] ON [dbo].[Expenses] ([UserId], [CategoryId]);
                CREATE INDEX [IX_Expenses_UserId_ImportFingerprint] ON [dbo].[Expenses] ([UserId], [ImportFingerprint]);
            END;

            IF OBJECT_ID(N'[dbo].[ImportHistory]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[ImportHistory] (
                    [ImportId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserId] INT NOT NULL,
                    [FileName] NVARCHAR(260) NOT NULL,
                    [FileHash] NVARCHAR(64) NULL,
                    [ImportedAt] DATETIME2 NOT NULL,
                    [TotalRecords] INT NOT NULL,
                    [SuccessfulRecords] INT NOT NULL,
                    [FailedRecords] INT NOT NULL,
                    [ImportStatus] NVARCHAR(40) NOT NULL,
                    CONSTRAINT [FK_ImportHistory_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([UserId]) ON DELETE CASCADE
                );
                CREATE INDEX [IX_ImportHistory_UserId_ImportedAt] ON [dbo].[ImportHistory] ([UserId], [ImportedAt]);
                CREATE INDEX [IX_ImportHistory_UserId_FileHash] ON [dbo].[ImportHistory] ([UserId], [FileHash]);
            END;

            IF OBJECT_ID(N'[dbo].[ImportRecords]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[ImportRecords] (
                    [ImportRecordId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [ImportId] INT NOT NULL,
                    [ExpenseId] INT NULL,
                    [SourceRow] INT NOT NULL,
                    [ImportStatus] NVARCHAR(40) NOT NULL,
                    [ErrorMessage] NVARCHAR(500) NULL,
                    CONSTRAINT [FK_ImportRecords_ImportHistory_ImportId] FOREIGN KEY ([ImportId]) REFERENCES [dbo].[ImportHistory] ([ImportId]) ON DELETE CASCADE,
                    CONSTRAINT [FK_ImportRecords_Expenses_ExpenseId] FOREIGN KEY ([ExpenseId]) REFERENCES [dbo].[Expenses] ([ExpenseId]) ON DELETE SET NULL
                );
            END;

            IF OBJECT_ID(N'[dbo].[GoogleTokens]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[GoogleTokens] (
                    [GoogleTokenId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserId] INT NOT NULL,
                    [AccessToken] NVARCHAR(MAX) NOT NULL,
                    [RefreshToken] NVARCHAR(MAX) NULL,
                    [ExpiresAt] DATETIME2 NOT NULL,
                    [GoogleEmail] NVARCHAR(200) NULL,
                    [UpdatedAt] DATETIME2 NOT NULL,
                    CONSTRAINT [FK_GoogleTokens_Users_UserId] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([UserId]) ON DELETE CASCADE
                );
                CREATE UNIQUE INDEX [IX_GoogleTokens_UserId] ON [dbo].[GoogleTokens] ([UserId]);
            END;

            IF OBJECT_ID(N'[dbo].[AuditLogs]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[AuditLogs] (
                    [AuditLogId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [ActorUserId] INT NULL,
                    [Action] NVARCHAR(100) NOT NULL,
                    [TargetEntity] NVARCHAR(100) NULL,
                    [TargetId] NVARCHAR(100) NULL,
                    [Details] NVARCHAR(1000) NULL,
                    [CreatedAt] DATETIME2 NOT NULL
                );
                CREATE INDEX [IX_AuditLogs_CreatedAt] ON [dbo].[AuditLogs] ([CreatedAt]);
            END;

            IF OBJECT_ID(N'[dbo].[SystemSettings]', N'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[SystemSettings] (
                    [SettingKey] NVARCHAR(100) NOT NULL PRIMARY KEY,
                    [SettingValue] NVARCHAR(1000) NOT NULL,
                    [UpdatedAt] DATETIME2 NOT NULL
                );
            END;
            """;

        await db.Database.ExecuteSqlRawAsync(sql);
    }
}
