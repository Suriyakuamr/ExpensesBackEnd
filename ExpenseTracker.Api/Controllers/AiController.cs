using System.Security.Claims;
using System.Text.Json;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AiController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly AiAssistantService _ai;
    private readonly ExpenseToolsService _tools;
    private readonly ILogger<AiController> _logger;

    public AiController(
        AppDbContext db,
        AiAssistantService ai,
        ExpenseToolsService tools,
        ILogger<AiController> logger)
    {
        _db = db;
        _ai = ai;
        _tools = tools;
        _logger = logger;
    }

    [HttpGet("status")]
    public ActionResult<AiStatusDto> GetStatus()
    {
        return Ok(_ai.GetStatus());
    }

    [HttpGet("tools")]
    public ActionResult<IReadOnlyList<AiToolDefinitionDto>> ListTools()
    {
        return Ok(ExpenseToolsService.GetToolDefinitions());
    }

    [HttpPost("tools/{toolName}")]
    public async Task<IActionResult> ExecuteTool(string toolName, [FromBody] AiToolCallRequest? req)
    {
        var userId = GetCurrentUserId();
        var allowed = ExpenseToolsService.GetToolDefinitions().Any(t =>
            string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase) &&
            !t.Name.StartsWith("Prepare", StringComparison.OrdinalIgnoreCase));

        if (!allowed)
            return NotFound(new { message = $"Expense tool '{toolName}' is not available." });

        var canonicalName = ExpenseToolsService.GetToolDefinitions()
            .First(t => string.Equals(t.Name, toolName, StringComparison.OrdinalIgnoreCase)).Name;

        var argsElement = req?.Arguments != null
            ? JsonSerializer.SerializeToElement(req.Arguments)
            : JsonSerializer.SerializeToElement(new { });

        var result = await _tools.ExecuteToolAsync(userId, canonicalName, argsElement);
        return Ok(result);
    }

    [HttpPost("chat")]
    [EnableRateLimiting("ai")]
    public async Task<ActionResult<AiChatResponse>> Chat([FromBody] AiChatRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Message) && !req.ConfirmAction)
            return BadRequest(new { message = "Please enter a question or expense command." });

        if (req.Message != null && req.Message.Length > 2000)
            return BadRequest(new { message = "Message is too long (maximum 2000 characters)." });

        try
        {
            var userId = GetCurrentUserId();
            var jwt = ExtractBearerToken();
            var response = await _ai.ProcessMessageAsync(userId, req, _db, jwt, ct);
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing AI assistant message.");
            return StatusCode(500, new AiChatResponse(
                "I'm having trouble processing your request right now. Please try again in a moment.",
                false,
                null,
                null,
                IsError: true,
                Retryable: true));
        }
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }

    private string? ExtractBearerToken()
    {
        var auth = Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
    }
}
