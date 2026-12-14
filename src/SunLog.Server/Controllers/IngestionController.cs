using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SunLog.Core.Models;
using SunLog.Pipeline;
using SunLog.Server.Extensions;
using SunLog.Server.Ingestion;
using SunLog.Server.Services;

namespace SunLog.Server.Controllers;

/// <summary>
/// High-throughput fault-isolated ingestion endpoints supporting SunLog Native JSON, OpenTelemetry OTLP, and Serilog/Seq CLEF.
/// </summary>
[ApiController]
[EnableCors(SunLogServerExtensions.IngestCorsPolicy)]
[EnableRateLimiting(SunLogServerExtensions.IngestRateLimitPolicy)]
public sealed class IngestionController(
    IngestProjectResolver projectResolver,
    SunLogSecurityOptions securityOptions,
    SunLogIngestionPipeline pipeline) : ControllerBase
{
    [HttpPost("/api/v1/ingest")]
    public Task<IActionResult> IngestNative(CancellationToken ct)
        => IngestCoreAsync(
            ProtocolDecoders.DecodeNativePayloadTolerant,
            "无效的 SunLog 日志载荷格式",
            onQuotaExhausted: (proj, accepted, received, rejected, quotaRejected) =>
                StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    error = $"项目「{proj.Name}」今日日志配额（{proj.DailyEventQuota} 条/日）已耗尽",
                    projectId = proj.Id,
                    dailyQuota = proj.DailyEventQuota,
                    accepted,
                    received,
                    rejected,
                    quotaRejected
                }),
            onAccepted: (proj, accepted, received, rejected, quotaRejected) =>
                Accepted(new { accepted, received, rejected, quotaRejected, projectId = proj.Id }),
            ct);

    [HttpPost("/v1/logs")]
    public Task<IActionResult> IngestOtlpLogs(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(Request.ContentType)
            && Request.ContentType.Contains("protobuf", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<IActionResult>(StatusCode(StatusCodes.Status415UnsupportedMediaType, new
            {
                error = "当前 OTLP /v1/logs 端点使用 JSON 编码（application/json），请设置 OTEL_EXPORTER_OTLP_PROTOCOL=http/json"
            }));
        }

        return IngestCoreAsync(
            ProtocolDecoders.DecodeOtlpLogsJsonTolerant,
            "无效的 OTLP JSON 日志载荷",
            onQuotaExhausted: (proj, _, _, rejected, quotaRejected) =>
                StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    error = $"项目「{proj.Name}」今日日志配额（{proj.DailyEventQuota} 条/日）已耗尽",
                    partialSuccess = new { rejectedLogRecords = rejected },
                    quotaRejected
                }),
            onAccepted: (_, accepted, received, rejected, quotaRejected) =>
                Ok(new
                {
                    partialSuccess = new { rejectedLogRecords = rejected },
                    accepted,
                    received,
                    rejected,
                    quotaRejected
                }),
            ct);
    }

    [HttpPost("/api/events/raw")]
    public Task<IActionResult> IngestClefRaw(CancellationToken ct)
        => IngestCoreAsync(
            ProtocolDecoders.DecodeClefLinesTolerant,
            "无效的 CLEF 日志行格式",
            onQuotaExhausted: (proj, _, _, _, quotaRejected) =>
                StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    error = $"项目「{proj.Name}」今日日志配额（{proj.DailyEventQuota} 条/日）已耗尽",
                    quotaRejected,
                    projectId = proj.Id
                }),
            onAccepted: (proj, accepted, received, rejected, quotaRejected) =>
                StatusCode(StatusCodes.Status201Created, new
                {
                    accepted,
                    received,
                    rejected,
                    quotaRejected,
                    projectId = proj.Id
                }),
            ct);

    private async Task<IActionResult> IngestCoreAsync(
        Func<string, string, (List<LogEvent> Events, int Rejected)> decode,
        string invalidPayloadMessage,
        Func<ProjectInfo, int, int, int, int, IActionResult> onQuotaExhausted,
        Func<ProjectInfo, int, int, int, int, IActionResult> onAccepted,
        CancellationToken ct)
    {
        if (Request.ContentLength > securityOptions.MaxIngestPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var project = await projectResolver.ResolveAsync(Request, ct);
        if (project is null) return Unauthorized();

        try
        {
            var body = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, securityOptions.MaxIngestPayloadBytes, ct);
            var (events, rejected) = decode(body, project.Id);
            var (accepted, quotaRejected) = pipeline.EnqueueBatchWithQuota(events, project.DailyEventQuota);
            var received = events.Count + rejected;
            var totalRejected = rejected + (events.Count - accepted);

            if (events.Count > 0 && accepted == 0 && quotaRejected > 0)
                return onQuotaExhausted(project, accepted, received, totalRejected, quotaRejected);

            return onAccepted(project, accepted, received, totalRejected, quotaRejected);
        }
        catch (PayloadTooLargeException)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        {
            return BadRequest(new { error = invalidPayloadMessage, detail = ex.Message });
        }
    }
}
