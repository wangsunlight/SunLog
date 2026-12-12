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
    public IActionResult Health() => Ok(new
    {
        status = "healthy",
        service = "SunLog.Server",
        version = "1.0.0",
        metadataProvider = meta.ProviderName,
        eventProvider = events.ProviderName,
        queued = pipeline.QueuedCount,
        ingested = pipeline.TotalIngested,
        dropped = pipeline.TotalDropped,
        duplicatesSkipped = pipeline.TotalDuplicatesSkipped,
        poisonQuarantined = pipeline.TotalPoisonQuarantined,
        utcTime = DateTimeOffset.UtcNow
    });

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
