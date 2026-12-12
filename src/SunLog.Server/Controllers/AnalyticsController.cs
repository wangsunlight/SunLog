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
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var windowHours = Math.Clamp(hours ?? 24, 1, 720);
        var projects = await meta.GetProjectsAsync(ct);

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
                MetadataProvider = meta.ProviderName,
                EventProvider = events.ProviderName,
                QueuedInPipeline = pipeline.QueuedCount,
                TotalIngestedSinceBoot = pipeline.TotalIngested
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
            MetadataProvider = meta.ProviderName,
            EventProvider = events.ProviderName,
            QueuedInPipeline = pipeline.QueuedCount,
            TotalIngestedSinceBoot = pipeline.TotalIngested
        });
    }

    [HttpGet("/api/histogram")]
    public async Task<IActionResult> GetHistogram(
        [FromQuery] string? projectId,
        [FromQuery] int? hours,
        [FromQuery] int? bucketMinutes,
        CancellationToken ct)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var h = Math.Clamp(hours ?? 24, 1, 720);
        var b = Math.Clamp(bucketMinutes ?? (h <= 6 ? 15 : 60), 1, 1440);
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
