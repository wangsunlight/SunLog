using System.Text;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Contracts;
using SunLog.Server.Services;

namespace SunLog.Server.Controllers;

[Route("api/projects")]
public sealed partial class ProjectsController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SunLogIngestionPipeline pipeline,
    AlertEngine alertEngine,
    IngestProjectResolver projectResolver,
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
            DailyEventQuota = Math.Clamp(req.DailyEventQuota ?? 0, 0, 1_000_000_000),
            CreatedAt = DateTimeOffset.UtcNow
        };

        await meta.UpsertProjectAsync(project, ct);
        projectResolver.InvalidateCache();
        await RecordAuditAsync(meta, "project.create", "project", project.Id, project.Id, $"创建项目「{project.Name}」（保留 {project.RetentionDays} 天，日配额 {(project.DailyEventQuota > 0 ? $"{project.DailyEventQuota} 条" : "不限")}）", ct);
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
            RetentionDays = req.RetentionDays.HasValue ? Math.Clamp(req.RetentionDays.Value, 1, 3650) : existing.RetentionDays,
            DailyEventQuota = req.DailyEventQuota.HasValue ? Math.Clamp(req.DailyEventQuota.Value, 0, 1_000_000_000) : existing.DailyEventQuota
        };

        await meta.UpsertProjectAsync(updated, ct);
        projectResolver.InvalidateCache();
        await RecordAuditAsync(meta, "project.update", "project", updated.Id, updated.Id, $"更新项目「{updated.Name}」（保留 {updated.RetentionDays} 天，日配额 {(updated.DailyEventQuota > 0 ? $"{updated.DailyEventQuota} 条" : "不限")}）", ct);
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
        projectResolver.InvalidateCache();
        await RecordAuditAsync(meta, "project.rotate_key", "project", rotated.Id, rotated.Id, $"轮换了项目「{rotated.Name}」的上报 API Key", ct);
        return Ok(rotated);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteProject(string id, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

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
                    LogOlapCleanupFailed(logger, ex, id);
                }
            }
        }, ct);

        projectResolver.InvalidateCache();
        alertEngine.InvalidateProjectCooldowns(id);
        await RecordAuditAsync(meta, "project.delete", "project", existing.Id, existing.Id, $"删除了项目「{existing.Name}」及全部关联日志与异常数据", ct);
        return NoContent();
    }

    [HttpPost("{id}/test-event")]
    public async Task<IActionResult> SendTestEvent(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        if (!CanAccessProject(id)) return ForbiddenJson();

        var project = await meta.GetProjectByIdAsync(id, ct);
        if (project is null) return NotFound(new { error = "目标项目不存在" });

        var traceId = Guid.NewGuid().ToString("N");
        var eventId = $"{project.Id}:test-{Guid.NewGuid():N}"[..40];
        var isFrontend = project.Platform is "web" or "vue" or "react" or "javascript";
        var testEvent = new LogEvent
        {
            Id = eventId,
            Timestamp = DateTimeOffset.UtcNow,
            ProjectId = project.Id,
            Level = LogEventLevel.Error,
            EventType = isFrontend ? LogEventType.Frontend : LogEventType.Error,
            ServiceName = $"{project.Slug}-verify",
            Environment = "development",
            TraceId = traceId,
            DurationMs = 128,
            UserId = CurrentUser.Username,
            Message = $"[SunLog 接入连通性验证] 项目「{project.Name}」测试异常事件上报成功",
            ExceptionType = isFrontend ? "SunLogVerificationError" : "SunLog.Sdk.VerificationException",
            StackTrace = isFrontend
                ? $"SunLogVerificationError: Connectivity check for {project.Slug}\n    at verifySunLogConnection (https://app.local/main.ts:12:5)"
                : $"SunLog.Sdk.VerificationException: Connectivity check for {project.Slug}\n   at SunLog.Verification.Probe.ExecuteAsync() in Probe.cs:line 18",
            Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["source"] = "console-verify",
                ["platform"] = project.Platform
            },
            Properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["triggeredBy"] = CurrentUser.Username,
                ["projectName"] = project.Name
            }
        };

        pipeline.EnqueueBatch([testEvent]);
        await pipeline.FlushNowAsync(ct);

        return Ok(new
        {
            ok = true,
            eventId,
            traceId,
            projectId = project.Id,
            message = "测试异常已写入 SunLog，可在日志中心与异常聚合中查看"
        });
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort OLAP cleanup failed after deleting project {ProjectId}")]
    private static partial void LogOlapCleanupFailed(ILogger logger, Exception ex, string projectId);
}
