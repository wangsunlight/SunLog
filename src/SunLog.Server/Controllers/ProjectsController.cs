using System.Text;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Contracts;

namespace SunLog.Server.Controllers;

[Route("api/projects")]
public sealed class ProjectsController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SunLogIngestionPipeline pipeline,
    AlertEngine alertEngine,
    SourceMapSymbolicator symbolicator,
    ILogger<ProjectsController> logger) : SunLogControllerBase
{
    [HttpGet]
    public async Task<IActionResult> ListProjects(CancellationToken ct)
    {
        var all = await meta.GetProjectsAsync(ct);
        if (IsAdmin)
            return Ok(all);

        // Non-admin users only see their authorized projects; Viewers do not receive plaintext API Keys
        var user = CurrentUser;
        var scoped = all
            .Where(p => CanAccessProject(p.Id))
            .Select(p => user.Role == UserRole.Viewer ? p with { ApiKey = "sl_••••••••••••(只读隐藏)" } : p)
            .ToList();
        return Ok(scoped);
    }

    [HttpPost]
    public async Task<IActionResult> CreateProject([FromBody] CreateProjectRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (req is null || string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "项目名称不能为空" });

        var trimmedName = req.Name.Trim();
        if (trimmedName.Length > 100)
            return BadRequest(new { error = "项目名称不能超过 100 个字符" });

        var slugBase = SanitizeSlug(string.IsNullOrWhiteSpace(req.Slug) ? trimmedName : req.Slug);
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var slug = $"{slugBase}-{suffix}";

        var platform = string.IsNullOrWhiteSpace(req.Platform) ? "universal" : req.Platform.Trim().ToLowerInvariant();
        if (platform.Length > 32) platform = platform[..32];

        var project = new ProjectInfo
        {
            Id = $"proj-{Guid.NewGuid():N}"[..13],
            Name = trimmedName,
            Slug = slug,
            Platform = platform,
            ApiKey = $"sl_{Guid.NewGuid():N}",
            RetentionDays = Math.Clamp(req.RetentionDays ?? 30, 1, 3650),
            CreatedAt = DateTimeOffset.UtcNow
        };

        await meta.UpsertProjectAsync(project, ct);
        return Created($"/api/projects/{project.Id}", project);
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> UpdateProject(string id, [FromBody] UpdateProjectRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (req is null) return BadRequest(new { error = "无效的项目更新请求" });

        var existing = await meta.GetProjectByIdAsync(id, ct);
        if (existing is null) return NotFound();

        var nextName = string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim();
        if (nextName.Length > 100)
            return BadRequest(new { error = "项目名称不能超过 100 个字符" });

        var nextPlatform = string.IsNullOrWhiteSpace(req.Platform) ? existing.Platform : req.Platform.Trim().ToLowerInvariant();
        if (nextPlatform.Length > 32) nextPlatform = nextPlatform[..32];

        var updated = existing with
        {
            Name = nextName,
            Platform = nextPlatform,
            RetentionDays = req.RetentionDays.HasValue ? Math.Clamp(req.RetentionDays.Value, 1, 3650) : existing.RetentionDays
        };

        await meta.UpsertProjectAsync(updated, ct);
        return Ok(updated);
    }

    [HttpPost("{id}/rotate-key")]
    public async Task<IActionResult> RotateApiKey(string id, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        var existing = await meta.GetProjectByIdAsync(id, ct);
        if (existing is null) return NotFound();

        var rotated = existing with { ApiKey = $"sl_{Guid.NewGuid():N}" };
        await meta.UpsertProjectAsync(rotated, ct);
        return Ok(rotated);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteProject(string id, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        if (string.Equals(id, "proj-default", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "默认示例项目不可删除" });

        var existing = await meta.GetProjectByIdAsync(id, ct);
        if (existing is null) return NotFound();

        // Serialize project deletion with pipeline flushes; mark deleted ONLY after DB delete succeeds
        // so a failed delete never permanently blocks ingestion for a still-existing project!
        await pipeline.ExecuteWithFlushLockAsync(async () =>
        {
            await meta.DeleteProjectAsync(id, ct);
            pipeline.MarkProjectDeleted(id);
            if (!ReferenceEquals(meta, events))
            {
                try
                {
                    await events.PurgeOlderThanAsync(DateTimeOffset.UtcNow.AddYears(10), id, ct);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Best-effort OLAP cleanup failed after deleting project {ProjectId}", id);
                }
            }
        }, ct);

        await alertEngine.InvalidateProjectCooldownsAsync(id, ct);
        symbolicator.DeleteProjectMaps(id);
        return NoContent();
    }

    private static string SanitizeSlug(string input)
    {
        var sb = new StringBuilder(Math.Min(input.Length, 48));
        var lastWasDash = false;
        foreach (var ch in input.Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }

            if (sb.Length >= 48) break;
        }

        var result = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? "project" : result;
    }
}
