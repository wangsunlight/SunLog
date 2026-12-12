using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SunLog.Core.Models;
using SunLog.Core.Stacking;
using SunLog.Server.Extensions;
using SunLog.Server.Ingestion;
using SunLog.Server.Services;

namespace SunLog.Server.Controllers;

public sealed class SourceMapsController(
    IngestProjectResolver projectResolver,
    SunLogSecurityOptions securityOptions,
    SourceMapSymbolicator symbolicator) : SunLogControllerBase
{
    [HttpPost("/api/v1/sourcemaps")]
    [EnableCors(SunLogServerExtensions.IngestCorsPolicy)]
    [EnableRateLimiting(SunLogServerExtensions.IngestRateLimitPolicy)]
    public async Task<IActionResult> UploadSourceMap([FromQuery] string? release, [FromQuery] string? fileName, CancellationToken ct)
    {
        var maxMapBytes = Math.Max(securityOptions.MaxIngestPayloadBytes, 16 * 1024 * 1024L);
        if (Request.ContentLength > maxMapBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var project = await projectResolver.ResolveAsync(Request, ct);
        if (project is null) return Unauthorized();

        var rel = string.IsNullOrWhiteSpace(release) ? "1.0.0" : release.Trim();
        var fn = string.IsNullOrWhiteSpace(fileName) ? "app.js.map" : fileName.Trim();

        try
        {
            var body = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, maxMapBytes, ct);
            var saved = await symbolicator.SaveAsync(project.Id, rel, fn, body, ct);
            return Created($"/api/sourcemaps?projectId={project.Id}", saved);
        }
        catch (PayloadTooLargeException)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException)
        {
            return BadRequest(new { error = "无效的 SourceMap v3 文件", detail = ex.Message });
        }
    }

    [HttpGet("/api/sourcemaps")]
    public IActionResult ListSourceMaps([FromQuery] string? projectId)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(Array.Empty<SourceMapArtifactInfo>());

        var list = symbolicator.ListArtifacts(effectivePid);
        if (allowedSet is not null)
            list = list.Where(x => allowedSet.Contains(x.ProjectId)).ToList();
        return Ok(list);
    }
}
