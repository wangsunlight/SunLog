using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Contracts;
using SunLog.Server.Security;
using SunLog.Server.Services;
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
            version = SunLogVersion.Current,
            provider = meta.ProviderName,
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
                healthy = metaHealthy && eventHealthy,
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
                securityOptions.IngestRateLimitPerMinute,
                securityOptions.AllowPrivateAlertWebhooks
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
}
