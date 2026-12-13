using ExpenseTracker.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ImportHistory> ImportHistories => Set<ImportHistory>();
    public DbSet<ImportRecord> ImportRecords => Set<ImportRecord>();
    public DbSet<GoogleToken> GoogleTokens => Set<GoogleToken>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users");
            entity.HasIndex(u => u.Email).IsUnique();
        });

        modelBuilder.Entity<Category>(entity =>
        {
            entity.ToTable("Categories");
            entity.HasIndex(c => new { c.UserId, c.CategoryName }).IsUnique();
            entity.HasOne(c => c.User)
                  .WithMany(u => u.Categories)
                  .HasForeignKey(c => c.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Expense>(entity =>
        {
            entity.ToTable("Expenses");
            entity.HasIndex(e => new { e.UserId, e.ExpenseDate });
            entity.HasIndex(e => new { e.UserId, e.CategoryId });
            entity.HasIndex(e => new { e.UserId, e.ImportFingerprint });

            entity.HasOne(e => e.User)
                  .WithMany(u => u.Expenses)
                  .HasForeignKey(e => e.UserId)
                  .OnDelete(DeleteBehavior.NoAction);

            entity.HasOne(e => e.Category)
                  .WithMany(c => c.Expenses)
                  .HasForeignKey(e => e.CategoryId)
                  .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<ImportHistory>(entity =>
        {
            entity.ToTable("ImportHistory");
            entity.HasIndex(i => new { i.UserId, i.ImportedAt });
            entity.HasIndex(i => new { i.UserId, i.FileHash });

            entity.HasOne(i => i.User)
                  .WithMany(u => u.ImportHistories)
                  .HasForeignKey(i => i.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ImportRecord>(entity =>
        {
            entity.ToTable("ImportRecords");
            entity.HasOne(r => r.ImportHistory)
                  .WithMany(i => i.ImportRecords)
                  .HasForeignKey(r => r.ImportId)
                  .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(r => r.Expense)
                  .WithMany()
                  .HasForeignKey(r => r.ExpenseId)
                  .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<GoogleToken>(entity =>
        {
            entity.ToTable("GoogleTokens");
            entity.HasIndex(g => g.UserId).IsUnique();
            entity.HasOne(g => g.User)
                  .WithMany()
                  .HasForeignKey(g => g.UserId)
                  .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasIndex(a => a.CreatedAt);
        });

        modelBuilder.Entity<SystemSetting>(entity =>
        {
            entity.ToTable("SystemSettings");
        });
    }
}
