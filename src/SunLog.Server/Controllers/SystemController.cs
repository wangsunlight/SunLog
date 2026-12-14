using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Contracts;
using SunLog.Server.Security;
using SunLog.Server.Storage;

namespace SunLog.Server.Controllers;

public sealed class SystemController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SunLogIngestionPipeline pipeline,
    SunLogPipelineOptions pipelineOptions,
    SunLogSecurityOptions securityOptions,
    UserAuthService authService,
    AlertEngine alertEngine,
    LiveTailHub liveTailHub) : SunLogControllerBase
{
    [HttpGet("/health")]
    [HttpHead("/health")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        var (metaHealthy, eventHealthy) = await ProbeStorageHealthAsync(ct);
        var overallHealthy = metaHealthy && eventHealthy;

        var payload = new
        {
            status = overallHealthy ? "healthy" : "unhealthy",
            service = "SunLog.Server",
            version = "1.1.0",
            metadataProvider = meta.ProviderName,
            eventProvider = events.ProviderName,
            metadataHealthy = metaHealthy,
            eventStoreHealthy = eventHealthy,
            queued = pipeline.QueuedCount,
            ingested = pipeline.TotalIngested,
            dropped = pipeline.TotalDropped,
            quotaDropped = pipeline.TotalQuotaDropped,
            duplicatesSkipped = pipeline.TotalDuplicatesSkipped,
            poisonQuarantined = pipeline.TotalPoisonQuarantined,
            utcTime = DateTimeOffset.UtcNow
        };

        return overallHealthy
            ? Ok(payload)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, payload);
    }

    /// <summary>
    /// Lightweight Prometheus text exposition endpoint (0.0.4).
    /// Protected by Admin session, SUNLOG_METRICS_TOKEN Bearer auth, or explicit SUNLOG_ALLOW_ANONYMOUS_METRICS=true.
    /// </summary>
    [HttpGet("/metrics")]
    public async Task<IActionResult> PrometheusMetrics(CancellationToken ct)
    {
        if (!await IsAuthorizedForMetricsAsync(ct))
            return UnauthorizedJson("访问 /metrics 需要超级管理员权限或配置有效的 SUNLOG_METRICS_TOKEN");

        var (metaHealthy, eventHealthy) = await ProbeStorageHealthAsync(ct);
        using var countCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        countCts.CancelAfter(TimeSpan.FromSeconds(3));
        var openIssues = metaHealthy
            ? await meta.GetOpenIssueCountAsync(null, ct: countCts.Token)
            : 0L;

        var sb = new StringBuilder(1024);
        AppendMetric(sb, "sunlog_up", "gauge", "Whether SunLog metadata and event stores are healthy (1 = healthy, 0 = degraded).", (metaHealthy && eventHealthy) ? 1 : 0);
        AppendMetric(sb, "sunlog_storage_metadata_healthy", "gauge", "Metadata storage probe health.", metaHealthy ? 1 : 0);
        AppendMetric(sb, "sunlog_storage_events_healthy", "gauge", "Event storage probe health.", eventHealthy ? 1 : 0);
        AppendMetric(sb, "sunlog_pipeline_queued_events", "gauge", "Current number of events queued in the ingestion pipeline.", pipeline.QueuedCount);
        AppendMetric(sb, "sunlog_pipeline_ingested_events_total", "counter", "Total events ingested since server boot.", pipeline.TotalIngested);
        AppendMetric(sb, "sunlog_pipeline_dropped_events_total", "counter", "Total events dropped due to channel backpressure.", pipeline.TotalDropped);
        AppendMetric(sb, "sunlog_pipeline_quota_dropped_events_total", "counter", "Total events rejected by per-project daily event quotas.", pipeline.TotalQuotaDropped);
        AppendMetric(sb, "sunlog_pipeline_duplicates_skipped_total", "counter", "Total duplicate event IDs skipped idempotently.", pipeline.TotalDuplicatesSkipped);
        AppendMetric(sb, "sunlog_pipeline_poison_quarantined_total", "counter", "Total unrecoverable poison WAL events quarantined.", pipeline.TotalPoisonQuarantined);
        AppendMetric(sb, "sunlog_live_tail_subscribers", "gauge", "Current number of active SSE Live Tail subscribers.", liveTailHub.ActiveSubscribers);
        AppendMetric(sb, "sunlog_issues_open_total", "gauge", "Current number of active unresolved issues.", openIssues);

        return Content(sb.ToString(), "text/plain; version=0.0.4; charset=utf-8");
    }

    [HttpGet("/api/system/storage")]
    public async Task<IActionResult> GetStorageInfo(CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        var (metaHealthy, eventHealthy) = await ProbeStorageHealthAsync(ct);

        var publicBaseUrl = await alertEngine.ResolvePublicBaseUrlAsync(ct);
        var topology = StorageFactory.DescribeTopology(meta, events);
        return Ok(new
        {
            topology,
            health = new
            {
                status = metaHealthy && eventHealthy ? "healthy" : "unhealthy",
                metadataHealthy = metaHealthy,
                eventStoreHealthy = eventHealthy,
                utcTime = DateTimeOffset.UtcNow
            },
            runtime = new
            {
                queued = pipeline.QueuedCount,
                ingested = pipeline.TotalIngested,
                dropped = pipeline.TotalDropped,
                quotaDropped = pipeline.TotalQuotaDropped,
                duplicatesSkipped = pipeline.TotalDuplicatesSkipped,
                poisonQuarantined = pipeline.TotalPoisonQuarantined,
                liveTailSubscribers = liveTailHub.ActiveSubscribers
            },
            pipeline = new
            {
                pipelineOptions.ChannelCapacity,
                pipelineOptions.BatchSize,
                pipelineOptions.FlushIntervalMs,
                pipelineOptions.InfoSampleRate,
                pipelineOptions.EnableDiskWal
            },
            security = new
            {
                authEnabled = authService.IsAuthEnabled,
                securityOptions.RequireApiKey,
                securityOptions.IngestRateLimitPerMinute,
                securityOptions.AllowPrivateAlertWebhooks,
                metricsTokenConfigured = !string.IsNullOrWhiteSpace(securityOptions.MetricsToken),
                allowAnonymousMetrics = securityOptions.AllowAnonymousMetrics
            },
            settings = new
            {
                publicBaseUrl
            },
            mcp = new
            {
                enabled = true,
                endpoint = "/mcp"
            }
        });
    }

    [HttpPut("/api/system/settings")]
    public async Task<IActionResult> UpdateSettings([FromBody] UpdateSystemSettingsRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (req is null) return BadRequest(new { error = "无效的系统设置请求" });

        var changes = new List<string>();

        if (req.PublicBaseUrl is not null)
        {
            var rawUrl = req.PublicBaseUrl.Trim();
            if (string.IsNullOrEmpty(rawUrl))
            {
                await meta.SetSettingAsync(AlertEngine.PublicBaseUrlSettingKey, string.Empty, ct);
                alertEngine.SetRuntimePublicBaseUrl(null);
                changes.Add("清空 PublicBaseUrl");
            }
            else
            {
                var normalized = AlertEngine.NormalizePublicBaseUrl(rawUrl);
                if (normalized is null)
                    return BadRequest(new { error = "控制台公开访问地址需为有效的 http(s):// URL，例如 https://log.company.com" });

                await meta.SetSettingAsync(AlertEngine.PublicBaseUrlSettingKey, normalized, ct);
                alertEngine.SetRuntimePublicBaseUrl(normalized);
                changes.Add($"PublicBaseUrl={normalized}");
            }
        }

        if (changes.Count > 0)
        {
            await RecordAuditAsync(meta, "system.settings_update", "system", "settings", null, $"更新系统配置：{string.Join("；", changes)}", ct);
        }

        return Ok(new
        {
            publicBaseUrl = await alertEngine.ResolvePublicBaseUrlAsync(ct)
        });
    }

    [HttpPost("/api/system/purge")]
    public async Task<IActionResult> TriggerRetentionPurge(CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        var deleted = await pipeline.RunRetentionPurgeNowAsync(ct);
        await RecordAuditAsync(meta, "system.retention_purge", "system", "retention", null, $"手动执行过期数据清理，共回收 {deleted} 条日志事件", ct);
        return Ok(new
        {
            ok = true,
            purgedEvents = deleted,
            executedAtUtc = DateTimeOffset.UtcNow
        });
    }

    [HttpGet("/api/system/audit-logs")]
    public async Task<IActionResult> ListAuditLogs(
        [FromQuery] string? action,
        [FromQuery] string? actor,
        [FromQuery] string? projectId,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (ValidatePagination(page, pageSize, 100) is { } pageErr) return pageErr;

        var res = await meta.QueryAuditLogsAsync(new AuditLogQuery
        {
            Action = string.IsNullOrWhiteSpace(action) ? null : action.Trim(),
            ActorUsername = string.IsNullOrWhiteSpace(actor) ? null : actor.Trim(),
            ProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim(),
            Page = page ?? 1,
            PageSize = pageSize ?? 30
        }, ct);

        return Ok(res);
    }

    private async Task<bool> IsAuthorizedForMetricsAsync(CancellationToken ct)
    {
        if (securityOptions.AllowAnonymousMetrics)
            return true;

        if (!string.IsNullOrWhiteSpace(securityOptions.MetricsToken))
        {
            var authHeader = Request.Headers.Authorization.ToString();
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var supplied = authHeader["Bearer ".Length..].Trim();
                var expectedBytes = Encoding.UTF8.GetBytes(securityOptions.MetricsToken.Trim());
                var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
                if (expectedBytes.Length == suppliedBytes.Length
                    && CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
                {
                    return true;
                }
            }
        }

        var user = await authService.ResolveRequestUserAsync(Request, meta, ct, allowMcpToken: false);
        return user is { Enabled: true, Role: UserRole.Admin, MustChangePassword: false };
    }

    private async Task<(bool MetaHealthy, bool EventHealthy)> ProbeStorageHealthAsync(CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(3));
        var metaHealthy = await meta.PingAsync(probeCts.Token);
        var eventHealthy = ReferenceEquals(meta, events)
            ? metaHealthy
            : await events.PingAsync(probeCts.Token);
        return (metaHealthy, eventHealthy);
    }

    private static void AppendMetric(StringBuilder sb, string name, string type, string help, long value)
    {
        sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        sb.Append("# TYPE ").Append(name).Append(' ').AppendLine(type);
        sb.Append(name).Append(' ').AppendLine(value.ToString(CultureInfo.InvariantCulture));
    }
}
