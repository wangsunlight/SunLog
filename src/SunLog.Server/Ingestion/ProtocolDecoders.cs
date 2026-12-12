using System.IO.Compression;
using System.Text;
using System.Text.Json;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Server.Ingestion;

/// <summary>
/// Multi-protocol payload decoders supporting:
/// 1. Native SunLog JSON / Array / NDJSON (with optional Gzip Content-Encoding)
/// 2. OpenTelemetry OTLP HTTP/JSON (/v1/logs)
/// 3. Serilog / Seq Compact Log Event Format - CLEF (/api/events/raw)
/// </summary>
public static class ProtocolDecoders
{
    public static async Task<string> ReadRequestBodyTextAsync(HttpRequest request, CancellationToken ct)
    {
        Stream stream = request.Body;
        var encoding = request.Headers.ContentEncoding.ToString();
        if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            await using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }

        using var plainReader = new StreamReader(stream, Encoding.UTF8);
        return await plainReader.ReadToEndAsync(ct);
    }

    public static (List<LogEvent> Events, int Rejected) DecodeNativePayloadTolerant(string body, string projectId)
    {
        var list = new List<LogEvent>();
        var rejected = 0;
        var trimmed = body.Trim();
        if (string.IsNullOrEmpty(trimmed)) return (list, 0);

        if (trimmed.StartsWith('['))
        {
            using var doc = JsonDocument.Parse(trimmed);
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                try
                {
                    var item = elem.Deserialize<LogEvent>(SunLogJson.Default);
                    if (item is not null) list.Add(NormalizeEvent(item, projectId));
                    else rejected++;
                }
                catch
                {
                    rejected++;
                }
            }
            return (list, rejected);
        }

        if (trimmed.StartsWith('{'))
        {
            // Could be a single object, { "events": [...] }, or NDJSON lines
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in evArr.EnumerateArray())
                    {
                        try
                        {
                            var item = elem.Deserialize<LogEvent>(SunLogJson.Default);
                            if (item is not null) list.Add(NormalizeEvent(item, projectId));
                            else rejected++;
                        }
                        catch
                        {
                            rejected++;
                        }
                    }
                    return (list, rejected);
                }

                var single = doc.RootElement.Deserialize<LogEvent>(SunLogJson.Default);
                if (single is not null)
                    list.Add(NormalizeEvent(single, projectId));
                return (list, rejected);
            }
            catch (JsonException)
            {
                // Fall through to line-by-line NDJSON parsing if multiline
                if (!trimmed.Contains('\n'))
                    throw;
            }
        }

        var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            try
            {
                var item = JsonSerializer.Deserialize<LogEvent>(line, SunLogJson.Default);
                if (item is not null) list.Add(NormalizeEvent(item, projectId));
                else rejected++;
            }
            catch
            {
                rejected++;
            }
        }

        if (list.Count == 0 && rejected > 0)
            throw new JsonException("No valid SunLog event lines found in payload.");

        return (list, rejected);
    }

    public static List<LogEvent> DecodeNativePayload(string body, string projectId)
        => DecodeNativePayloadTolerant(body, projectId).Events;

    public static List<LogEvent> DecodeOtlpLogsJson(string body, string projectId)
    {
        var list = new List<LogEvent>();
        if (string.IsNullOrWhiteSpace(body)) return list;

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("resourceLogs", out var resourceLogs) || resourceLogs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var rl in resourceLogs.EnumerateArray())
        {
            var resAttrs = ParseOtlpAttributes(rl.TryGetProperty("resource", out var res) && res.TryGetProperty("attributes", out var ra) ? ra : default);
            var serviceName = resAttrs.TryGetValue("service.name", out var sn) ? sn?.ToString() ?? "otlp-service" : "otlp-service";
            var environment = resAttrs.TryGetValue("deployment.environment", out var env) ? env?.ToString() ?? "production" : "production";
            var release = resAttrs.TryGetValue("service.version", out var ver) ? ver?.ToString() ?? "1.0.0" : "1.0.0";

            if (!rl.TryGetProperty("scopeLogs", out var scopeLogs) || scopeLogs.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var sl in scopeLogs.EnumerateArray())
            {
                if (!sl.TryGetProperty("logRecords", out var records) || records.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var rec in records.EnumerateArray())
                {
                    var attrs = ParseOtlpAttributes(rec.TryGetProperty("attributes", out var la) ? la : default);
                    var ts = DateTimeOffset.UtcNow;
                    if (rec.TryGetProperty("timeUnixNano", out var tn))
                    {
                        var nanoStr = tn.ValueKind == JsonValueKind.String ? tn.GetString() : tn.GetRawText();
                        if (long.TryParse(nanoStr, out var nanos) && nanos > 0)
                            ts = DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000L);
                    }

                    var sevNum = rec.TryGetProperty("severityNumber", out var sev) && sev.TryGetInt32(out var s) ? s : 9;
                    var level = sevNum switch
                    {
                        >= 21 => LogEventLevel.Fatal,
                        >= 17 => LogEventLevel.Error,
                        >= 13 => LogEventLevel.Warning,
                        >= 9 => LogEventLevel.Info,
                        >= 5 => LogEventLevel.Debug,
                        _ => LogEventLevel.Trace
                    };

                    var message = string.Empty;
                    if (rec.TryGetProperty("body", out var b))
                    {
                        message = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("stringValue", out var sv)
                            ? sv.GetString() ?? ""
                            : b.ToString();
                    }

                    var exType = attrs.TryGetValue("exception.type", out var et) ? et?.ToString() : null;
                    var exStack = attrs.TryGetValue("exception.stacktrace", out var es) ? es?.ToString() : null;
                    var exMsg = attrs.TryGetValue("exception.message", out var em) ? em?.ToString() : null;
                    if (string.IsNullOrWhiteSpace(message) && !string.IsNullOrWhiteSpace(exMsg))
                        message = exMsg;

                    var traceId = rec.TryGetProperty("traceId", out var tid) ? tid.GetString() : null;
                    var spanId = rec.TryGetProperty("spanId", out var sid) ? sid.GetString() : null;

                    list.Add(new LogEvent
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Timestamp = ts,
                        ProjectId = projectId,
                        Level = level,
                        EventType = !string.IsNullOrWhiteSpace(exType) || level >= LogEventLevel.Error ? LogEventType.Error : LogEventType.Log,
                        ServiceName = serviceName,
                        Environment = environment,
                        Release = release,
                        TraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId,
                        SpanId = string.IsNullOrWhiteSpace(spanId) ? null : spanId,
                        Message = message,
                        ExceptionType = exType,
                        StackTrace = exStack,
                        Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["protocol"] = "otlp" },
                        Properties = attrs
                    });
                }
            }
        }

        return list;
    }

    public static List<LogEvent> DecodeClefLines(string body, string projectId)
    {
        var list = new List<LogEvent>();
        if (string.IsNullOrWhiteSpace(body)) return list;

        var lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rejected = 0;
        foreach (var line in lines)
        {
            if (!line.StartsWith('{')) { rejected++; continue; }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                var ts = root.TryGetProperty("@t", out var tEl) && DateTimeOffset.TryParse(tEl.GetString(), out var parsedTs)
                    ? parsedTs
                    : DateTimeOffset.UtcNow;

                var levelStr = root.TryGetProperty("@l", out var lEl) ? lEl.GetString() : "Information";
                var level = (levelStr ?? "Information").ToLowerInvariant() switch
                {
                    "verbose" or "trace" => LogEventLevel.Trace,
                    "debug" => LogEventLevel.Debug,
                    "warning" or "warn" => LogEventLevel.Warning,
                    "error" => LogEventLevel.Error,
                    "fatal" or "critical" => LogEventLevel.Fatal,
                    _ => LogEventLevel.Info
                };

                var msg = root.TryGetProperty("@m", out var mEl) ? mEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(msg) && root.TryGetProperty("@mt", out var mtEl))
                    msg = mtEl.GetString();

                var exRaw = root.TryGetProperty("@x", out var xEl) ? xEl.GetString() : null;
                string? exType = null;
                if (!string.IsNullOrWhiteSpace(exRaw))
                {
                    var firstLine = exRaw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    var colonIdx = firstLine.IndexOf(':');
                    exType = colonIdx > 0 ? firstLine[..colonIdx].Trim() : "Exception";
                }

                var traceId = root.TryGetProperty("@tr", out var trEl) ? trEl.GetString() : null;
                var spanId = root.TryGetProperty("@sp", out var spEl) ? spEl.GetString() : null;

                var props = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var serviceName = "serilog-app";
                var environment = "production";

                foreach (var p in root.EnumerateObject())
                {
                    if (p.Name.StartsWith('@')) continue;
                    var val = p.Value.ValueKind == JsonValueKind.String ? (object?)p.Value.GetString() : p.Value.ToString();
                    props[p.Name] = val;
                    if (p.Name.Equals("Application", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("ServiceName", StringComparison.OrdinalIgnoreCase))
                        serviceName = val?.ToString() ?? serviceName;
                    else if (p.Name.Equals("Environment", StringComparison.OrdinalIgnoreCase))
                        environment = val?.ToString() ?? environment;
                }

                list.Add(new LogEvent
                {
                    Id = $"{projectId}:{Guid.NewGuid():N}",
                    Timestamp = ts,
                    ProjectId = projectId,
                    Level = level,
                    EventType = !string.IsNullOrWhiteSpace(exRaw) || level >= LogEventLevel.Error ? LogEventType.Error : LogEventType.Log,
                    ServiceName = serviceName,
                    Environment = environment,
                    TraceId = traceId,
                    SpanId = spanId,
                    Message = msg ?? exType ?? "(CLEF Event)",
                    ExceptionType = exType,
                    StackTrace = exRaw,
                    Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["protocol"] = "clef" },
                    Properties = props
                });
            }
            catch (JsonException)
            {
                rejected++;
            }
        }

        if (list.Count == 0 && rejected > 0)
            throw new JsonException("No valid CLEF event lines found.");

        return list;
    }

    private static LogEvent NormalizeEvent(LogEvent ev, string projectId)
    {
        var rawId = string.IsNullOrWhiteSpace(ev.Id) ? Guid.NewGuid().ToString("N") : ev.Id.Trim();
        var prefix = $"{projectId}:";
        var scopedId = rawId.StartsWith(prefix, StringComparison.Ordinal) ? rawId : $"{prefix}{rawId}";

        return ev with
        {
            Id = scopedId,
            Timestamp = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp,
            ProjectId = projectId,
            ServiceName = string.IsNullOrWhiteSpace(ev.ServiceName) ? "default-service" : ev.ServiceName,
            Environment = string.IsNullOrWhiteSpace(ev.Environment) ? "production" : ev.Environment,
            Release = string.IsNullOrWhiteSpace(ev.Release) ? "1.0.0" : ev.Release
        };
    }

    private static Dictionary<string, object?> ParseOtlpAttributes(JsonElement attrsEl)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (attrsEl.ValueKind != JsonValueKind.Array) return dict;

        foreach (var item in attrsEl.EnumerateArray())
        {
            if (!item.TryGetProperty("key", out var kEl) || !item.TryGetProperty("value", out var vEl))
                continue;
            var key = kEl.GetString();
            if (string.IsNullOrWhiteSpace(key)) continue;

            if (vEl.TryGetProperty("stringValue", out var sv)) dict[key] = sv.GetString();
            else if (vEl.TryGetProperty("intValue", out var iv)) dict[key] = iv.ToString();
            else if (vEl.TryGetProperty("doubleValue", out var dv)) dict[key] = dv.GetDouble();
            else if (vEl.TryGetProperty("boolValue", out var bv)) dict[key] = bv.GetBoolean();
            else dict[key] = vEl.ToString();
        }
        return dict;
    }
}
