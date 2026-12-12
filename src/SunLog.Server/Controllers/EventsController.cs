using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

public sealed class EventsController(
    ISunLogEventStore events,
    ISunLogMetadataStore meta,
    LiveTailHub hub,
    UserAuthService authService,
    SunLogSecurityOptions securityOptions) : SunLogControllerBase
{
    [HttpGet("/api/events")]
    public async Task<IActionResult> QueryEvents(
        [FromQuery] string? projectId,
        [FromQuery] string? minLevel,
        [FromQuery] string? level,
        [FromQuery] string? eventType,
        [FromQuery] string? serviceName,
        [FromQuery] string? environment,
        [FromQuery] string? stackHash,
        [FromQuery] string? traceId,
        [FromQuery] string? search,
        [FromQuery] DateTimeOffset? fromUtc,
        [FromQuery] DateTimeOffset? toUtc,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(new PagedResult<LogEvent>([], 0, 1, pageSize ?? 50));

        LogEventLevel? parsedMin = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
        LogEventLevel? parsedExact = Enum.TryParse<LogEventLevel>(level, true, out var el) ? el : null;
        LogEventType? parsedType = Enum.TryParse<LogEventType>(eventType, true, out var et) ? et : null;

        var result = await events.QueryEventsAsync(new EventQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            MinLevel = parsedMin,
            ExactLevel = parsedExact,
            EventType = parsedType,
            ServiceName = serviceName,
            Environment = environment,
            StackHash = stackHash,
            TraceId = traceId,
            Search = search,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Page = Math.Max(1, page ?? 1),
            PageSize = Math.Clamp(pageSize ?? 50, 1, 200)
        }, ct);

        return Ok(result);
    }

    [HttpGet("/api/events/export")]
    public async Task<IActionResult> ExportEvents(
        [FromQuery] string? format,
        [FromQuery] string? projectId,
        [FromQuery] string? minLevel,
        [FromQuery] string? eventType,
        [FromQuery] string? serviceName,
        [FromQuery] string? traceId,
        [FromQuery] string? search,
        [FromQuery] DateTimeOffset? fromUtc,
        [FromQuery] DateTimeOffset? toUtc,
        CancellationToken ct)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        const int exportPageSize = 200;
        const int maxExportRows = 5000;
        var items = new List<LogEvent>();
        long totalMatched = 0;

        if (allowedSet is not { Count: 0 })
        {
            LogEventLevel? parsedMin = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
            LogEventType? parsedType = Enum.TryParse<LogEventType>(eventType, true, out var et) ? et : null;

            for (var page = 1; items.Count < maxExportRows; page++)
            {
                var res = await events.QueryEventsAsync(new EventQuery
                {
                    ProjectId = effectivePid,
                    AllowedProjectIds = effectivePid is null ? allowedSet : null,
                    MinLevel = parsedMin,
                    EventType = parsedType,
                    ServiceName = serviceName,
                    TraceId = traceId,
                    Search = search,
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    Page = page,
                    PageSize = exportPageSize
                }, ct);

                totalMatched = res.TotalCount;
                if (res.Items.Count == 0)
                    break;

                var remaining = maxExportRows - items.Count;
                items.AddRange(res.Items.Take(remaining));

                if (res.Items.Count < exportPageSize || items.Count >= totalMatched)
                    break;
            }
        }

        Response.Headers["X-SunLog-Total-Count"] = totalMatched.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-SunLog-Exported-Count"] = items.Count.ToString(CultureInfo.InvariantCulture);

        var tsTag = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            sb.AppendLine("Timestamp,Level,Type,Service,Environment,Release,DurationMs,UserId,TraceId,ExceptionType,Message");
            foreach (var e in items)
            {
                sb.AppendLine(string.Join(',',
                    EscapeCsv(e.Timestamp.ToString("O", CultureInfo.InvariantCulture)),
                    EscapeCsv(e.Level.ToString()),
                    EscapeCsv(e.EventType.ToString()),
                    EscapeCsv(e.ServiceName),
                    EscapeCsv(e.Environment),
                    EscapeCsv(e.Release),
                    e.DurationMs.ToString("F1", CultureInfo.InvariantCulture),
                    EscapeCsv(e.UserId),
                    EscapeCsv(e.TraceId),
                    EscapeCsv(e.ExceptionType),
                    EscapeCsv(e.Message)));
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            return File(bytes, "text/csv; charset=utf-8", $"sunlog-events-{tsTag}.csv");
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(items, SunLogJson.Default);
        return File(jsonBytes, "application/json; charset=utf-8", $"sunlog-events-{tsTag}.json");
    }

    [HttpGet("/api/events/{id}")]
    public async Task<IActionResult> GetEventById(string id, [FromQuery] string? projectId, CancellationToken ct)
    {
        var ev = await events.GetEventAsync(id, ct);
        if (ev is null) return NotFound();
        if (!CanAccessProject(ev.ProjectId)) return ForbiddenJson();
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(ev.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return NotFound();
        return Ok(ev);
    }

    [HttpGet("/api/live-tail")]
    public async Task LiveTail(
        [FromQuery] string? projectId,
        [FromQuery] string? minLevel,
        [FromQuery] string? eventType,
        [FromQuery] string? serviceName,
        [FromQuery] string? traceId,
        CancellationToken ct)
    {
        var user = CurrentUser;
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (hub.ActiveSubscribers >= Math.Max(8, securityOptions.MaxLiveTailSubscribers))
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await Response.WriteAsJsonAsync(new { error = "实时日志流连接数已达上限，请稍后重试" }, ct);
            return;
        }

        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";
        Response.Headers["X-Accel-Buffering"] = "no";

        LogEventLevel? minLv = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
        LogEventType? parsedType = Enum.TryParse<LogEventType>(eventType, true, out var et) ? et : null;
        var reader = hub.Subscribe(out var subId);
        var lastAuthCheckUtc = DateTimeOffset.UtcNow;

        async Task<bool> RefreshAndVerifyAccessAsync()
        {
            lastAuthCheckUtc = DateTimeOffset.UtcNow;
            if (!authService.IsAuthEnabled) return true;

            var latest = await meta.GetUserByIdAsync(user.Id, ct);
            if (latest is not { Enabled: true })
                return false;
            if (!string.Equals(latest.PasswordHash, user.PasswordHash, StringComparison.Ordinal) || latest.Role != user.Role)
                return false;

            var (stillAllowed, nextEffectivePid, nextAllowedSet) = UserAuthService.ResolveProjectScope(latest, projectId);
            if (!stillAllowed)
                return false;

            effectivePid = nextEffectivePid;
            allowedSet = nextAllowedSet;
            return true;
        }

        try
        {
            await Response.WriteAsync(": sunlog-live-tail-connected\n\n", ct);
            await Response.Body.FlushAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                if ((DateTimeOffset.UtcNow - lastAuthCheckUtc) >= TimeSpan.FromSeconds(15))
                {
                    if (!await RefreshAndVerifyAccessAsync())
                        break;
                }

                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (!await reader.WaitToReadAsync(heartbeatCts.Token))
                        break;

                    if ((DateTimeOffset.UtcNow - lastAuthCheckUtc) >= TimeSpan.FromSeconds(15))
                    {
                        if (!await RefreshAndVerifyAccessAsync())
                            break;
                    }

                    while (reader.TryRead(out var ev))
                    {
                        if (allowedSet is not null && !allowedSet.Contains(ev.ProjectId))
                            continue;
                        if (!string.IsNullOrWhiteSpace(effectivePid) && !string.Equals(ev.ProjectId, effectivePid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (minLv.HasValue && ev.Level < minLv.Value)
                            continue;
                        if (parsedType.HasValue && ev.EventType != parsedType.Value)
                            continue;
                        if (!string.IsNullOrWhiteSpace(serviceName) && !string.Equals(ev.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.IsNullOrWhiteSpace(traceId) && !string.Equals(ev.TraceId, traceId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var json = JsonSerializer.Serialize(ev, SunLogJson.Default);
                        await Response.WriteAsync($"data: {json}\n\n", ct);
                    }

                    await Response.Body.FlushAsync(ct);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (!await RefreshAndVerifyAccessAsync())
                        break;

                    await Response.WriteAsync(": heartbeat\n\n", ct);
                    await Response.Body.FlushAsync(ct);
                }
            }
        }
        finally
        {
            hub.Unsubscribe(subId);
        }
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // Neutralize Excel/Calc CSV formula injection
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            value = "'" + value;
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return $"\"{value.Replace("\"", "\"\"")}\"";
        return value;
    }
}
