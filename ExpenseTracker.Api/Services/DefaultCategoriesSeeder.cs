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
        await db.Database.EnsureCreatedAsync();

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
}
