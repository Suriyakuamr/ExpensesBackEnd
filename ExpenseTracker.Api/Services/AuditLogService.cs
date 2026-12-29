using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;

namespace ExpenseTracker.Api.Services;

public class AuditLogService
{
    private readonly AppDbContext _db;
    private readonly ILogger<AuditLogService> _logger;

    public AuditLogService(AppDbContext db, ILogger<AuditLogService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task LogAsync(int? actorUserId, string action, string? targetEntity = null, string? targetId = null, string? details = null)
    {
        try
        {
            var safeDetails = details != null && details.Length > 980 ? details[..980] : details;
            _db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = actorUserId,
                Action = action.Length > 100 ? action[..100] : action,
                TargetEntity = targetEntity,
                TargetId = targetId,
                Details = safeDetails,
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write audit log for action {Action}", action);
        }
    }
}
