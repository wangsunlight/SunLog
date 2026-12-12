using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Security;
using SunLog.Server.Storage;

namespace SunLog.Server.Controllers;

public sealed class SystemController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SunLogIngestionPipeline pipeline,
    SunLogPipelineOptions pipelineOptions,
    SunLogSecurityOptions securityOptions,
    UserAuthService authService) : SunLogControllerBase
{
    [HttpGet("/health")]
    [HttpHead("/health")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(TimeSpan.FromSeconds(3));

        var metaHealthy = await meta.PingAsync(probeCts.Token);
        var eventHealthy = ReferenceEquals(meta, events)
            ? metaHealthy
            : await events.PingAsync(probeCts.Token);
        var overallHealthy = metaHealthy && eventHealthy;

        var payload = new
        {
            status = overallHealthy ? "healthy" : "unhealthy",
            service = "SunLog.Server",
            version = "1.0.0",
            metadataProvider = meta.ProviderName,
            eventProvider = events.ProviderName,
            metadataHealthy = metaHealthy,
            eventStoreHealthy = eventHealthy,
            queued = pipeline.QueuedCount,
            ingested = pipeline.TotalIngested,
            dropped = pipeline.TotalDropped,
            duplicatesSkipped = pipeline.TotalDuplicatesSkipped,
            poisonQuarantined = pipeline.TotalPoisonQuarantined,
            utcTime = DateTimeOffset.UtcNow
        };

        return overallHealthy
            ? Ok(payload)
            : StatusCode(StatusCodes.Status503ServiceUnavailable, payload);
    }

    [HttpGet("/api/system/storage")]
    public IActionResult GetStorageInfo()
    {
        if (!IsAdmin) return ForbiddenJson();

        var topology = StorageFactory.DescribeTopology(meta, events);
        return Ok(new
        {
            topology,
            pipeline = new
            {
                pipelineOptions.ChannelCapacity,
                pipelineOptions.BatchSize,
                pipelineOptions.FlushIntervalMs,
                pipelineOptions.InfoSampleRate,
                pipelineOptions.EnableDiskWal,
                pipelineOptions.EnablePiiScrubbing
            },
            security = new
            {
                authEnabled = authService.IsAuthEnabled,
                securityOptions.RequireApiKey,
                securityOptions.IngestRateLimitPerMinute
            },
            mcp = new
            {
                enabled = true,
                endpoint = "/mcp"
            }
        });
    }
}
