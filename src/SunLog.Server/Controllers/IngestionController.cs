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
    public async Task<IActionResult> IngestNative(CancellationToken ct)
    {
        if (Request.ContentLength > securityOptions.MaxIngestPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var project = await projectResolver.ResolveAsync(Request, ct);
        if (project is null) return Unauthorized();

        try
        {
            var body = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, securityOptions.MaxIngestPayloadBytes, ct);
            var (events, rejected) = ProtocolDecoders.DecodeNativePayloadTolerant(body, project.Id);
            var accepted = pipeline.EnqueueBatch(events);
            var totalRejected = rejected + (events.Count - accepted);
            return Accepted(new { accepted, received = events.Count + rejected, rejected = totalRejected, projectId = project.Id });
        }
        catch (PayloadTooLargeException)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        {
            return BadRequest(new { error = "无效的 SunLog 日志载荷格式", detail = ex.Message });
        }
    }

    [HttpPost("/v1/logs")]
    public async Task<IActionResult> IngestOtlpLogs(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(Request.ContentType)
            && Request.ContentType.Contains("protobuf", StringComparison.OrdinalIgnoreCase))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType, new
            {
                error = "当前 OTLP /v1/logs 端点使用 JSON 编码（application/json），请设置 OTEL_EXPORTER_OTLP_PROTOCOL=http/json"
            });
        }

        if (Request.ContentLength > securityOptions.MaxIngestPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var project = await projectResolver.ResolveAsync(Request, ct);
        if (project is null) return Unauthorized();

        try
        {
            var body = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, securityOptions.MaxIngestPayloadBytes, ct);
            var (events, rejected) = ProtocolDecoders.DecodeOtlpLogsJsonTolerant(body, project.Id);
            var accepted = pipeline.EnqueueBatch(events);
            var totalRejected = rejected + (events.Count - accepted);
            return Ok(new
            {
                partialSuccess = new { rejectedLogRecords = totalRejected },
                accepted,
                received = events.Count + rejected,
                rejected = totalRejected
            });
        }
        catch (PayloadTooLargeException)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        {
            return BadRequest(new { error = "无效的 OTLP JSON 日志载荷", detail = ex.Message });
        }
    }

    [HttpPost("/api/events/raw")]
    public async Task<IActionResult> IngestClefRaw(CancellationToken ct)
    {
        if (Request.ContentLength > securityOptions.MaxIngestPayloadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var project = await projectResolver.ResolveAsync(Request, ct);
        if (project is null) return Unauthorized();

        try
        {
            var body = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, securityOptions.MaxIngestPayloadBytes, ct);
            var (events, rejected) = ProtocolDecoders.DecodeClefLinesTolerant(body, project.Id);
            var accepted = pipeline.EnqueueBatch(events);
            var totalRejected = rejected + (events.Count - accepted);
            return StatusCode(StatusCodes.Status201Created, new
            {
                accepted,
                received = events.Count + rejected,
                rejected = totalRejected,
                projectId = project.Id
            });
        }
        catch (PayloadTooLargeException)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
        {
            return BadRequest(new { error = "无效的 CLEF 日志行格式", detail = ex.Message });
        }
    }
}
