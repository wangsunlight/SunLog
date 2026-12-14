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
    public async Task<IActionResult> GetDashboard([FromQuery] string? projectId, [FromQuery] int? hours, CancellationToken ct)
    {
        if (hours.HasValue && (hours.Value < 1 || hours.Value > 720))
            return BadRequest(new { error = "统计窗口 hours 必须在 1~720 之间" });

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var windowHours = hours ?? 24;
        var projects = await meta.GetProjectsAsync(ct);

        var showGlobalPipeline = IsAdmin && effectivePid is null;
        if (allowedSet is not null && effectivePid is null)
        {
            var (total, errors, users) = await events.GetRecentMetricsForProjectsAsync(allowedSet, windowHours, ct);
            var (open, regressed) = await meta.GetIssueCountsForProjectsAsync(allowedSet, ct);
            return Ok(new DashboardStats
            {
                TotalEvents24h = total,
                ErrorEvents24h = errors,
                OpenIssuesCount = open,
                RegressedIssuesCount = regressed,
                AffectedUsers24h = users,
                TotalProjects = projects.Count(p => allowedSet.Contains(p.Id)),
                QueuedInPipeline = 0,
                TotalIngestedSinceBoot = 0
            });
        }

        var (t24, e24, u24) = await events.GetRecentMetricsAsync(effectivePid, windowHours, ct);
        var (openIssues, regressedIssues) = await meta.GetIssueCountsAsync(effectivePid, ct);

        return Ok(new DashboardStats
        {
            TotalEvents24h = t24,
            ErrorEvents24h = e24,
            OpenIssuesCount = openIssues,
            RegressedIssuesCount = regressedIssues,
            AffectedUsers24h = u24,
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
        CancellationToken ct)
    {
        if (hours.HasValue && (hours.Value < 1 || hours.Value > 720))
            return BadRequest(new { error = "统计窗口 hours 必须在 1~720 之间" });
        if (bucketMinutes.HasValue && (bucketMinutes.Value < 1 || bucketMinutes.Value > 1440))
            return BadRequest(new { error = "时间桶粒度 bucketMinutes 必须在 1~1440 之间" });

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var h = hours ?? 24;
        var b = bucketMinutes ?? (h <= 6 ? 15 : 60);
        var now = DateTimeOffset.UtcNow;

        if (allowedSet is { Count: 0 })
            return Ok(Array.Empty<HistogramBucket>());

        var buckets = await events.GetHistogramAsync(new HistogramQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            FromUtc = now.AddHours(-h),
            ToUtc = now,
            BucketMinutes = b
        }, ct);

        return Ok(buckets);
    }
}
