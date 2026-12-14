using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Pipeline;

namespace SunLog.Server.Controllers;

public sealed class AnalyticsController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SunLogIngestionPipeline pipeline) : SunLogControllerBase
{
    [HttpGet("/api/dashboard")]
    public async Task<IActionResult> GetDashboard(
        [FromQuery] string? projectId,
        [FromQuery] int? hours,
        [FromQuery] string? environment,
        CancellationToken ct)
    {
        if (ValidateHours(hours) is { } hoursErr) return hoursErr;

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var windowHours = hours ?? 24;
        var env = string.IsNullOrWhiteSpace(environment) ? null : environment.Trim();
        var projects = await meta.GetProjectsAsync(ct);
        var showGlobalPipeline = IsAdmin && effectivePid is null && env is null;

        var now = DateTimeOffset.UtcNow;
        var currentStart = now.AddHours(-windowHours);
        var prevStart = currentStart.AddHours(-windowHours);
        var scopeSet = effectivePid is null ? allowedSet : null;

        var (total, errors, users) = await events.GetMetricsInRangeAsync(effectivePid, scopeSet, currentStart, now, env, ct);
        var (prevTotal, prevErrors, prevUsers) = await events.GetMetricsInRangeAsync(effectivePid, scopeSet, prevStart, currentStart, env, ct);
        var openIssues = await meta.GetOpenIssueCountAsync(effectivePid, scopeSet, env, ct);

        return Ok(new DashboardStats
        {
            TotalEvents24h = total,
            ErrorEvents24h = errors,
            OpenIssuesCount = openIssues,
            AffectedUsers24h = users,
            PreviousTotalEvents = prevTotal,
            PreviousErrorEvents = prevErrors,
            PreviousAffectedUsers = prevUsers,
            Environment = env,
            TotalProjects = allowedSet is null ? projects.Count : projects.Count(p => allowedSet.Contains(p.Id)),
            QueuedInPipeline = showGlobalPipeline ? pipeline.QueuedCount : 0,
            TotalIngestedSinceBoot = showGlobalPipeline ? pipeline.TotalIngested : 0
        });
    }

    [HttpGet("/api/histogram")]
    public async Task<IActionResult> GetHistogram(
        [FromQuery] string? projectId,
        [FromQuery] int? hours,
        [FromQuery] int? bucketMinutes,
        [FromQuery] string? environment,
        [FromQuery] string? stackHash,
        CancellationToken ct)
    {
        if (ValidateHours(hours) is { } hoursErr) return hoursErr;
        if (bucketMinutes.HasValue && (bucketMinutes.Value < 1 || bucketMinutes.Value > 1440))
            return BadRequest(new { error = "时间桶粒度 bucketMinutes 必须在 1~1440 之间" });

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var h = hours ?? 24;
        var b = bucketMinutes ?? (h <= 6 ? 15 : 60);
        var now = DateTimeOffset.UtcNow;
        var env = string.IsNullOrWhiteSpace(environment) ? null : environment.Trim();
        var hash = string.IsNullOrWhiteSpace(stackHash) ? null : stackHash.Trim();

        if (allowedSet is { Count: 0 })
            return Ok(Array.Empty<HistogramBucket>());

        var buckets = await events.GetHistogramAsync(new HistogramQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            Environment = env,
            StackHash = hash,
            FromUtc = now.AddHours(-h),
            ToUtc = now,
            BucketMinutes = b
        }, ct);

        return Ok(buckets);
    }

    [HttpGet("/api/analytics/services")]
    public async Task<IActionResult> GetServiceHotspots(
        [FromQuery] string? projectId,
        [FromQuery] int? hours,
        [FromQuery] string? environment,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        if (ValidateHours(hours) is { } hoursErr) return hoursErr;
        if (limit.HasValue && (limit.Value < 1 || limit.Value > 50))
            return BadRequest(new { error = "返回数量 limit 必须在 1~50 之间" });

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(Array.Empty<ServiceHotspotItem>());

        var h = hours ?? 24;
        var now = DateTimeOffset.UtcNow;
        var env = string.IsNullOrWhiteSpace(environment) ? null : environment.Trim();

        var hotspots = await events.GetServiceHotspotsAsync(
            effectivePid,
            effectivePid is null ? allowedSet : null,
            now.AddHours(-h),
            now,
            env,
            limit ?? 10,
            ct);

        return Ok(hotspots);
    }

    [HttpGet("/api/analytics/environments")]
    public async Task<IActionResult> GetEnvironments([FromQuery] string? projectId, CancellationToken ct)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(Array.Empty<string>());

        var envs = await events.GetDistinctEnvironmentsAsync(
            effectivePid,
            effectivePid is null ? allowedSet : null,
            ct);
        return Ok(envs);
    }
}
