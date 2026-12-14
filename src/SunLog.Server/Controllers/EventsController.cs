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
        [FromQuery] string? projectId, [FromQuery] string? minLevel, [FromQuery] string? level,
        [FromQuery] string? eventType, [FromQuery] string? serviceName, [FromQuery] string? environment,
        [FromQuery] string? userId, [FromQuery] string? release, [FromQuery] double? minDurationMs,
        [FromQuery] string? stackHash, [FromQuery] string? traceId, [FromQuery] string? search,
        [FromQuery] string? fromUtc, [FromQuery] string? toUtc,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct)
    {
        if (ValidatePagination(page, pageSize, 200) is { } pageErr) return pageErr;

        var (query, empty, err) = BuildValidatedEventQuery(
            projectId, minLevel, level, eventType, serviceName, environment, userId, release, minDurationMs,
            stackHash, traceId, search, fromUtc, toUtc, page ?? 1, pageSize ?? 50);
        if (err is not null) return err;
        if (empty) return Ok(new PagedResult<LogEvent>([], 0, page ?? 1, pageSize ?? 50));

        return Ok(await events.QueryEventsAsync(query!, ct));
    }

    [HttpGet("/api/events/export")]
    public async Task<IActionResult> ExportEvents(
        [FromQuery] string? format, [FromQuery] string? projectId, [FromQuery] string? minLevel,
        [FromQuery] string? level, [FromQuery] string? eventType, [FromQuery] string? serviceName,
        [FromQuery] string? environment, [FromQuery] string? userId, [FromQuery] string? release,
        [FromQuery] double? minDurationMs, [FromQuery] string? stackHash, [FromQuery] string? traceId,
        [FromQuery] string? search, [FromQuery] string? fromUtc, [FromQuery] string? toUtc, CancellationToken ct)
    {
        const int exportPageSize = 200;
        const int maxExportRows = 5000;

        var (baseQuery, empty, err) = BuildValidatedEventQuery(
            projectId, minLevel, level, eventType, serviceName, environment, userId, release, minDurationMs,
            stackHash, traceId, search, fromUtc, toUtc, 1, exportPageSize);
        if (err is not null) return err;

        var items = new List<LogEvent>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        long totalMatched = 0;

        if (!empty)
        {
            long? cursorMs = null;
            string? cursorId = null;

            while (items.Count < maxExportRows)
            {
                var res = await events.QueryEventsAsync(baseQuery! with
                {
                    CursorTimestampMs = cursorMs,
                    CursorEventId = cursorId,
                    IncludeTotalCount = cursorMs is null
                }, ct);

                if (cursorMs is null) totalMatched = res.TotalCount;
                if (res.Items.Count == 0) break;

                foreach (var ev in res.Items)
                {
                    if (items.Count >= maxExportRows) break;
                    if (seenIds.Add(ev.Id)) items.Add(ev);
                }

                if (res.Items.Count < exportPageSize) break;
                var last = res.Items[^1];
                cursorMs = last.Timestamp.ToUnixTimeMilliseconds();
                cursorId = last.Id;
            }

            if (items.Count > totalMatched) totalMatched = items.Count;
        }

        Response.Headers["X-SunLog-Total-Count"] = totalMatched.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-SunLog-Exported-Count"] = items.Count.ToString(CultureInfo.InvariantCulture);

        var fmt = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase) ? "CSV" : "JSON";
        await RecordAuditAsync(meta, "logs.export", "logs", null, baseQuery?.ProjectId,
            $"批量导出 {items.Count} 条 {fmt} 日志（总命中 {totalMatched} 条）", ct);

        var tsTag = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
        {
            Response.ContentType = "text/csv; charset=utf-8";
            Response.Headers.ContentDisposition = $"attachment; filename=\"sunlog-events-{tsTag}.csv\"";
            await using var writer = new StreamWriter(Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 16 * 1024, leaveOpen: true);
            await writer.WriteLineAsync("Timestamp,Level,Type,Service,Environment,Release,DurationMs,UserId,TraceId,ExceptionType,Message");
            foreach (var e in items)
            {
                await writer.WriteLineAsync(string.Join(',',
                    EscapeCsv(e.Timestamp.ToString("O", CultureInfo.InvariantCulture)),
                    EscapeCsv(e.Level.ToString()), EscapeCsv(e.EventType.ToString()),
                    EscapeCsv(e.ServiceName), EscapeCsv(e.Environment), EscapeCsv(e.Release),
                    e.DurationMs.ToString("F1", CultureInfo.InvariantCulture),
                    EscapeCsv(e.UserId), EscapeCsv(e.TraceId), EscapeCsv(e.ExceptionType), EscapeCsv(e.Message)));
            }
            await writer.FlushAsync(ct);
            return new EmptyResult();
        }

        Response.ContentType = "application/json; charset=utf-8";
        Response.Headers.ContentDisposition = $"attachment; filename=\"sunlog-events-{tsTag}.json\"";
        await JsonSerializer.SerializeAsync(Response.Body, items, SunLogJson.Default, ct);
        return new EmptyResult();
    }

    private (EventQuery? Query, bool EmptyScope, IActionResult? Error) BuildValidatedEventQuery(
        string? projectId, string? minLevel, string? level, string? eventType,
        string? serviceName, string? environment, string? userId, string? release, double? minDurationMs,
        string? stackHash, string? traceId, string? search, string? fromUtc, string? toUtc, int page, int pageSize)
    {
        if (!TryParseOptionalUtc(fromUtc, out var parsedFrom))
            return (null, false, BadRequest(new { error = $"无效的开始时间参数 fromUtc: '{fromUtc}'" }));
        if (!TryParseOptionalUtc(toUtc, out var parsedTo))
            return (null, false, BadRequest(new { error = $"无效的结束时间参数 toUtc: '{toUtc}'" }));
        if (parsedFrom.HasValue && parsedTo.HasValue && parsedFrom.Value > parsedTo.Value)
            return (null, false, BadRequest(new { error = "开始时间 fromUtc 不能晚于结束时间 toUtc" }));
        if (minDurationMs.HasValue && (double.IsNaN(minDurationMs.Value) || double.IsInfinity(minDurationMs.Value) || minDurationMs.Value < 0))
            return (null, false, BadRequest(new { error = "最小耗时 minDurationMs 必须为大于等于 0 的数字" }));
        if (!TryParseOptionalEnum<LogEventLevel>(minLevel, out var parsedMin))
            return (null, false, BadRequest(new { error = $"无效的日志级别参数 minLevel: '{minLevel}'" }));
        if (!TryParseOptionalEnum<LogEventLevel>(level, out var parsedExact))
            return (null, false, BadRequest(new { error = $"无效的日志级别参数 level: '{level}'" }));
        if (!TryParseOptionalEnum<LogEventType>(eventType, out var parsedType))
            return (null, false, BadRequest(new { error = $"无效的日志来源参数 eventType: '{eventType}'" }));

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return (null, false, ForbiddenJson());
        if (allowedSet is { Count: 0 }) return (null, true, null);

        return (new EventQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            MinLevel = parsedMin,
            ExactLevel = parsedExact,
            EventType = parsedType,
            ServiceName = serviceName,
            Environment = environment,
            UserId = userId,
            Release = release,
            MinDurationMs = minDurationMs,
            StackHash = stackHash,
            TraceId = traceId,
            Search = search,
            FromUtc = parsedFrom,
            ToUtc = parsedTo,
            Page = page,
            PageSize = pageSize
        }, false, null);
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

    [HttpGet("/api/events/{id}/surrounding")]
    public async Task<IActionResult> GetSurroundingEvents(
        string id,
        [FromQuery] string? projectId,
        [FromQuery] int? windowSeconds,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        var anchor = await events.GetEventAsync(id, ct);
        if (anchor is null) return NotFound(new { error = "未找到指定的日志事件" });
        if (!CanAccessProject(anchor.ProjectId)) return ForbiddenJson();
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(anchor.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return NotFound(new { error = "在指定项目中未找到该日志事件" });

        var secs = Math.Clamp(windowSeconds ?? 30, 1, 3600);
        var halfLimit = Math.Clamp(limit ?? 20, 1, 100);
        var items = await events.GetSurroundingEventsAsync(anchor, secs, halfLimit, ct);
        return Ok(new
        {
            anchorEventId = anchor.Id,
            projectId = anchor.ProjectId,
            serviceName = anchor.ServiceName,
            windowSeconds = secs,
            items
        });
    }

    [HttpGet("/api/live-tail")]
    public async Task LiveTail(
        [FromQuery] string? projectId,
        [FromQuery] string? minLevel,
        [FromQuery] string? eventType,
        [FromQuery] string? serviceName,
        [FromQuery] string? environment,
        [FromQuery] string? userId,
        [FromQuery] string? release,
        [FromQuery] double? minDurationMs,
        [FromQuery] string? traceId,
        [FromQuery] string? fromUtc,
        [FromQuery] string? toUtc,
        CancellationToken ct)
    {
        if (!TryParseOptionalUtc(fromUtc, out var parsedFrom)
            || !TryParseOptionalUtc(toUtc, out var parsedTo)
            || (parsedFrom.HasValue && parsedTo.HasValue && parsedFrom.Value > parsedTo.Value))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = "无效的时间范围参数 fromUtc / toUtc" }, ct);
            return;
        }
        if (!TryParseOptionalEnum<LogEventLevel>(minLevel, out var minLv)
            || !TryParseOptionalEnum<LogEventType>(eventType, out var parsedType))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = "无效的过滤级别或事件类型参数" }, ct);
            return;
        }
        if (minDurationMs.HasValue && (double.IsNaN(minDurationMs.Value) || double.IsInfinity(minDurationMs.Value) || minDurationMs.Value < 0))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = "最小耗时 minDurationMs 必须为大于等于 0 的数字" }, ct);
            return;
        }

        var user = CurrentUser;
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            await Response.WriteAsJsonAsync(new { error = "无权访问指定项目的实时日志流" }, ct);
            return;
        }

        // Snapshot dynamic scope in an immutable reference so LiveTailHub filters events BEFORE enqueueing
        // (prevents noisy other-project traffic from evicting this subscriber's events)
        var scopeRef = new LiveTailScope(effectivePid, allowedSet);
        bool MatchesFilter(LogEvent ev)
        {
            var cur = Volatile.Read(ref scopeRef);
            if (cur.AllowedSet is not null && !cur.AllowedSet.Contains(ev.ProjectId)) return false;
            if (!string.IsNullOrWhiteSpace(cur.EffectiveProjectId) && !string.Equals(ev.ProjectId, cur.EffectiveProjectId, StringComparison.OrdinalIgnoreCase)) return false;
            if (minLv.HasValue && ev.Level < minLv.Value) return false;
            if (parsedType.HasValue && ev.EventType != parsedType.Value) return false;
            if (!string.IsNullOrWhiteSpace(serviceName) && !string.Equals(ev.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(environment) && !string.Equals(ev.Environment, environment, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(userId) && !string.Equals(ev.UserId, userId, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(release) && !string.Equals(ev.Release, release, StringComparison.OrdinalIgnoreCase)) return false;
            if (minDurationMs.HasValue && minDurationMs.Value > 0 && ev.DurationMs < minDurationMs.Value) return false;
            if (!string.IsNullOrWhiteSpace(traceId) && !string.Equals(ev.TraceId, traceId, StringComparison.OrdinalIgnoreCase)) return false;
            if (parsedFrom.HasValue && ev.Timestamp < parsedFrom.Value) return false;
            if (parsedTo.HasValue && ev.Timestamp > parsedTo.Value) return false;
            return true;
        }

        if (!hub.TrySubscribe(Math.Max(8, securityOptions.MaxLiveTailSubscribers), MatchesFilter, out var subId, out var reader))
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await Response.WriteAsJsonAsync(new { error = "实时日志流连接数已达上限，请稍后重试" }, ct);
            return;
        }

        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";
        Response.Headers["X-Accel-Buffering"] = "no";

        var lastAuthCheckUtc = DateTimeOffset.UtcNow;
        var tokenExpiryUnix = HttpContext.Items.TryGetValue(UserAuthService.HttpContextTokenExpiryKey, out var expObj) && expObj is long exp
            ? (long?)exp
            : null;

        async Task<bool> RefreshAndVerifyAccessAsync()
        {
            lastAuthCheckUtc = DateTimeOffset.UtcNow;
            if (!authService.IsAuthEnabled) return true;
            if (tokenExpiryUnix.HasValue && DateTimeOffset.UtcNow.ToUnixTimeSeconds() > tokenExpiryUnix.Value)
                return false;

            var latest = await meta.GetUserByIdAsync(user.Id, ct);
            if (latest is not { Enabled: true } || latest.MustChangePassword)
                return false;
            if (!string.Equals(latest.PasswordHash, user.PasswordHash, StringComparison.Ordinal) || latest.Role != user.Role)
                return false;

            var (stillAllowed, nextEffectivePid, nextAllowedSet) = UserAuthService.ResolveProjectScope(latest, projectId);
            if (!stillAllowed)
                return false;

            Volatile.Write(ref scopeRef, new LiveTailScope(nextEffectivePid, nextAllowedSet));
            return true;
        }

        try
        {
            await Response.WriteAsync(": sunlog-live-tail-connected\n\n", ct);
            await Response.Body.FlushAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (!await reader!.WaitToReadAsync(heartbeatCts.Token))
                        break;

                    if ((DateTimeOffset.UtcNow - lastAuthCheckUtc) >= TimeSpan.FromSeconds(15)
                        && !await RefreshAndVerifyAccessAsync())
                        break;

                    while (reader.TryRead(out var ev))
                    {
                        if (!MatchesFilter(ev)) continue;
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

    private sealed record LiveTailScope(string? EffectiveProjectId, HashSet<string>? AllowedSet);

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
