using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SunLog.Server.Mcp;

namespace SunLog.Server.Controllers;

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) server endpoint with strict user-scoped RBAC.
/// Implements MCP Streamable HTTP semantics: POST JSON-RPC 2.0 (single or batch), GET -> 405, DELETE -> 204.
/// </summary>
[Route("mcp")]
public sealed class McpController(SunLogMcpHandler mcpHandler) : SunLogControllerBase
{
    [HttpGet]
    public IActionResult GetStreamNotSupported()
    {
        Response.Headers.Allow = "POST, DELETE";
        return StatusCode(StatusCodes.Status405MethodNotAllowed, new { error = "MCP endpoint uses POST JSON-RPC; server-initiated GET SSE is not enabled." });
    }

    [HttpDelete]
    public IActionResult TerminateSession() => NoContent();

    [HttpPost]
    public async Task<IActionResult> HandleJsonRpc(CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(Request.Body, cancellationToken: ct);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var results = new List<object>();
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var resp = await mcpHandler.HandleJsonRpcAsync(item, CurrentUser, ct);
                    if (resp is not null) results.Add(resp);
                }

                return results.Count == 0 ? StatusCode(StatusCodes.Status202Accepted) : Ok(results);
            }

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return BadRequest(new
                {
                    jsonrpc = "2.0",
                    id = (object?)null,
                    error = new { code = -32600, message = "Invalid Request: expected JSON-RPC object or batch array." }
                });
            }

            var response = await mcpHandler.HandleJsonRpcAsync(doc.RootElement, CurrentUser, ct);
            return response is null ? StatusCode(StatusCodes.Status202Accepted) : Ok(response);
        }
        catch (JsonException ex)
        {
            return BadRequest(new { jsonrpc = "2.0", id = (object?)null, error = new { code = -32700, message = ex.Message } });
        }
    }
}
