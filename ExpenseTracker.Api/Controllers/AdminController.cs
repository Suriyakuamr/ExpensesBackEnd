using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = UserRoles.SuperAdmin)]
public class AdminController : ControllerBase
{
    private readonly AppDbContext _db;

    public AdminController(AppDbContext db)
    {
        _db = db;
    }

    [HttpGet("users")]
    public async Task<ActionResult<List<UserDto>>> GetUsers()
    {
        var users = await _db.Users
            .OrderByDescending(u => u.CreatedAt)
            .Select(u => new UserDto(u.UserId, u.Name, u.Email, u.Role, u.IsActive, u.CreatedAt))
            .ToListAsync();
        return Ok(users);
    }

    [HttpPost("users")]
    public async Task<ActionResult<UserDto>> CreateUser([FromBody] AdminCreateUserRequest req)
    {
        if (req.Role != UserRoles.SuperAdmin && req.Role != UserRoles.User)
            return BadRequest(new { message = "Role must be 'SuperAdmin' or 'User'." });

        var email = req.Email.Trim().ToLowerInvariant();
        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == email))
            return Conflict(new { message = "Email already exists." });

        var user = new User
        {
            Name = req.Name.Trim(),
            Email = email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.Password),
            Role = req.Role,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        await DefaultCategoriesSeeder.SeedUserCategoriesAsync(_db, user.UserId);

        await LogAuditAsync("AdminCreateUser", "User", user.UserId.ToString(), $"Created {user.Email} with role {user.Role}");
        return Ok(new UserDto(user.UserId, user.Name, user.Email, user.Role, user.IsActive, user.CreatedAt));
    }

    [HttpPut("users/{id:int}/role")]
    public async Task<IActionResult> UpdateRole(int id, [FromBody] AdminUpdateRoleRequest req)
    {
        if (req.Role != UserRoles.SuperAdmin && req.Role != UserRoles.User)
            return BadRequest(new { message = "Role must be 'SuperAdmin' or 'User'." });

        var user = await _db.Users.FindAsync(id);
        if (user == null) return NotFound();

        var oldRole = user.Role;
        user.Role = req.Role;
        await _db.SaveChangesAsync();

        await LogAuditAsync("UpdateUserRole", "User", id.ToString(), $"Changed role from {oldRole} to {req.Role}");
        return Ok(new UserDto(user.UserId, user.Name, user.Email, user.Role, user.IsActive, user.CreatedAt));
    }

    [HttpPut("users/{id:int}/status")]
    public async Task<IActionResult> ToggleActive(int id, [FromBody] AdminToggleActiveRequest req)
    {
        var currentUserId = GetCurrentUserId();
        if (id == currentUserId && !req.IsActive)
            return BadRequest(new { message = "You cannot deactivate your own SuperAdmin account." });

        var user = await _db.Users.FindAsync(id);
        if (user == null) return NotFound();

        user.IsActive = req.IsActive;
        await _db.SaveChangesAsync();

        await LogAuditAsync("ToggleUserActive", "User", id.ToString(), $"Set IsActive={req.IsActive}");
        return Ok(new UserDto(user.UserId, user.Name, user.Email, user.Role, user.IsActive, user.CreatedAt));
    }

    [HttpGet("stats")]
    public async Task<ActionResult<PlatformStatsDto>> GetPlatformStats()
    {
        var totalUsers = await _db.Users.CountAsync();
        var activeUsers = await _db.Users.CountAsync(u => u.IsActive);
        var totalExpenses = await _db.Expenses.CountAsync();
        var totalAmount = await _db.Expenses.SumAsync(e => (decimal?)e.Amount) ?? 0m;
        var totalImports = await _db.ImportHistories.CountAsync();
        var totalCategories = await _db.Categories.CountAsync();

        return Ok(new PlatformStatsDto(totalUsers, activeUsers, totalExpenses, totalAmount, totalImports, totalCategories));
    }

    [HttpGet("settings")]
    public async Task<ActionResult<List<SystemSetting>>> GetSettings()
    {
        return Ok(await _db.SystemSettings.OrderBy(s => s.SettingKey).ToListAsync());
    }

    [HttpPut("settings")]
    public async Task<IActionResult> UpdateSetting([FromBody] SystemSettingUpdateRequest req)
    {
        var setting = await _db.SystemSettings.FindAsync(req.SettingKey);
        if (setting == null)
        {
            setting = new SystemSetting
            {
                SettingKey = req.SettingKey,
                SettingValue = req.SettingValue,
                UpdatedAt = DateTime.UtcNow
            };
            _db.SystemSettings.Add(setting);
        }
        else
        {
            setting.SettingValue = req.SettingValue;
            setting.UpdatedAt = DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        await LogAuditAsync("UpdateSystemSetting", "SystemSetting", req.SettingKey, $"Set value={req.SettingValue}");
        return Ok(setting);
    }

    [HttpGet("audit-logs")]
    public async Task<ActionResult<List<AuditLog>>> GetAuditLogs([FromQuery] int take = 100)
    {
        var logs = await _db.AuditLogs
            .OrderByDescending(a => a.CreatedAt)
            .Take(Math.Clamp(take, 1, 500))
            .ToListAsync();
        return Ok(logs);
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }

    private async Task LogAuditAsync(string action, string targetEntity, string targetId, string details)
    {
        _db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = GetCurrentUserId(),
            Action = action,
            TargetEntity = targetEntity,
            TargetId = targetId,
            Details = details,
            CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
    }
}
