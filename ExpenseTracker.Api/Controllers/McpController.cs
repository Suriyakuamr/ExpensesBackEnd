using ExpenseTracker.Api.Models;
using ExpenseTracker.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExpenseTracker.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class McpController : ControllerBase
{
    private readonly McpClientService _mcp;

    public McpController(McpClientService mcp)
    {
        _mcp = mcp;
    }

    [HttpGet("status")]
    public async Task<ActionResult<McpStatusDto>> GetStatus(CancellationToken ct)
    {
        var jwt = ExtractBearerToken();
        return Ok(await _mcp.GetStatusAsync(jwt, ct));
    }

    [HttpGet("tools")]
    public async Task<ActionResult<List<McpToolDto>>> GetTools(CancellationToken ct)
    {
        var jwt = ExtractBearerToken();
        try
        {
            return Ok(await _mcp.ListToolsAsync(jwt, ct));
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { message = $"Unable to discover MCP tools: {ex.Message}" });
        }
    }

    private string? ExtractBearerToken()
    {
        var auth = Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
    }
}
