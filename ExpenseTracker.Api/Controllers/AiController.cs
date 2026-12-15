using System.Security.Claims;
using ExpenseTracker.Api.Data;
using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AiController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly AiAssistantService _ai;
    private readonly ILogger<AiController> _logger;

    public AiController(AppDbContext db, AiAssistantService ai, ILogger<AiController> logger)
    {
        _db = db;
        _ai = ai;
        _logger = logger;
    }

    [HttpPost("chat")]
    public async Task<ActionResult<AiChatResponse>> Chat([FromBody] AiChatRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Message) && !req.ConfirmAction)
            return BadRequest(new { message = "Please enter a question or expense command." });

        try
        {
            var userId = GetCurrentUserId();
            var response = await _ai.ProcessMessageAsync(userId, req, _db);
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing AI assistant message.");
            return StatusCode(500, new AiChatResponse(
                "I'm having trouble retrieving your expense data right now. Please try again in a moment.",
                false,
                null,
                null
            ));
        }
    }

    private int GetCurrentUserId()
    {
        var idStr = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return int.Parse(idStr!);
    }
}
