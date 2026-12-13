using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class CategoriesController : ControllerBase
{
    private readonly AppDbContext _db;

    public CategoriesController(AppDbContext db)
    {
        _db = db;
    }

    private static readonly string[] ColorPalette =
    {
        "#f97316", "#ef4444", "#22c55e", "#ec4899", "#3b82f6",
        "#8b5cf6", "#eab308", "#06b6d4", "#0ea5e9", "#f43f5e",
        "#a855f7", "#14b8a6", "#d946ef", "#64748b", "#84cc16",
        "#10b981", "#6366f1", "#f59e0b", "#e11d48", "#0284c7"
    };

    private async Task<string> GenerateUniqueColorAsync(int userId)
    {
        var usedColors = (await _db.Categories
            .AsNoTracking()
            .Where(c => c.UserId == userId)
            .Select(c => c.Color.ToLower())
            .ToListAsync()).ToHashSet();

        foreach (var hex in ColorPalette)
        {
            if (!usedColors.Contains(hex.ToLowerInvariant()))
                return hex;
        }

        // Golden-angle HSL fallback when all palette colors are taken
        int index = usedColors.Count;
        double hue = (index * 137.508) % 360.0;
        return HslToHex(hue, 70, 50);
    }

    private static string HslToHex(double h, double s, double l)
    {
        s /= 100.0;
        l /= 100.0;
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2.0;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }
        int ri = (int)Math.Round((r + m) * 255);
        int gi = (int)Math.Round((g + m) * 255);
        int bi = (int)Math.Round((b + m) * 255);
        return $"#{ri:x2}{gi:x2}{bi:x2}";
    }

    [HttpGet]
    public async Task<ActionResult<List<CategoryDto>>> GetAll([FromQuery] bool includeInactive = true)
    {
        var userId = GetCurrentUserId();

        var query = _db.Categories.AsNoTracking().Where(c => c.UserId == userId);
        if (!includeInactive)
            query = query.Where(c => c.IsActive);

        var cats = await query
            .OrderBy(c => c.CategoryName)
            .ToListAsync();

        if (cats.Count == 0 && !await _db.Categories.AsNoTracking().AnyAsync(c => c.UserId == userId))
        {
            await Services.DefaultCategoriesSeeder.SeedUserCategoriesAsync(_db, userId);
            cats = await query.OrderBy(c => c.CategoryName).ToListAsync();
        }

        var totals = await _db.Expenses
            .AsNoTracking()
            .Where(e => e.UserId == userId)
            .GroupBy(e => e.CategoryId)
            .Select(g => new
            {
                CategoryId = g.Key,
                Total = g.Sum(e => e.Amount),
                Count = g.Count()
            })
            .ToDictionaryAsync(x => x.CategoryId);

        var categories = cats.Select(c =>
        {
            totals.TryGetValue(c.CategoryId, out var t);
            return new CategoryDto(
                c.CategoryId,
                c.CategoryName,
                c.Icon,
                c.Color,
                c.IsActive,
                t?.Total ?? 0m,
                t?.Count ?? 0
            );
        }).ToList();

        return Ok(categories);
    }

    [HttpPost]
    public async Task<ActionResult<CategoryDto>> Create([FromBody] CreateCategoryRequest req)
    {
        var userId = GetCurrentUserId();
        var name = req.CategoryName.Trim();

        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { message = "Category name is required." });

        var exists = await _db.Categories.AnyAsync(c =>
            c.UserId == userId && c.CategoryName.ToLower() == name.ToLower());
        if (exists)
            return Conflict(new { message = $"Category '{name}' already exists." });

        var uniqueColor = await GenerateUniqueColorAsync(userId);
        var cat = new Category
        {
            UserId = userId,
            CategoryName = name,
            Icon = string.IsNullOrWhiteSpace(req.Icon) ? "tag" : req.Icon.Trim(),
            Color = uniqueColor,
            IsActive = true
        };

        _db.Categories.Add(cat);
        await _db.SaveChangesAsync();

        return CreatedAtAction(nameof(GetAll), new CategoryDto(cat.CategoryId, cat.CategoryName, cat.Icon, cat.Color, cat.IsActive, 0m, 0));
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<CategoryDto>> Update(int id, [FromBody] UpdateCategoryRequest req)
    {
        var userId = GetCurrentUserId();
        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == id && c.UserId == userId);
        if (cat == null) return NotFound();

        var name = req.CategoryName.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { message = "Category name is required." });

        var duplicate = await _db.Categories.AnyAsync(c =>
            c.UserId == userId && c.CategoryId != id && c.CategoryName.ToLower() == name.ToLower());
        if (duplicate)
            return Conflict(new { message = $"Category '{name}' already exists." });

        cat.CategoryName = name;
        cat.Icon = string.IsNullOrWhiteSpace(req.Icon) ? cat.Icon : req.Icon.Trim();
        cat.IsActive = req.IsActive;

        await _db.SaveChangesAsync();

        var total = await _db.Expenses.Where(e => e.UserId == userId && e.CategoryId == id).SumAsync(e => (decimal?)e.Amount) ?? 0m;
        var count = await _db.Expenses.CountAsync(e => e.UserId == userId && e.CategoryId == id);

        return Ok(new CategoryDto(cat.CategoryId, cat.CategoryName, cat.Icon, cat.Color, cat.IsActive, total, count));
    }

    [HttpPatch("{id:int}/status")]
    public async Task<IActionResult> ToggleStatus(int id, [FromBody] AdminToggleActiveRequest req)
    {
        var userId = GetCurrentUserId();
        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == id && c.UserId == userId);
        if (cat == null) return NotFound();

        cat.IsActive = req.IsActive;
        await _db.SaveChangesAsync();
        return Ok(new { cat.CategoryId, cat.IsActive });
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var userId = GetCurrentUserId();
        var cat = await _db.Categories.FirstOrDefaultAsync(c => c.CategoryId == id && c.UserId == userId);
        if (cat == null) return NotFound();

        var hasExpenses = await _db.Expenses.AnyAsync(e => e.UserId == userId && e.CategoryId == id);
        if (hasExpenses)
            return BadRequest(new { message = "Cannot delete a category that has recorded expenses. Deactivate it or remove its expenses first." });

        _db.Categories.Remove(cat);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
