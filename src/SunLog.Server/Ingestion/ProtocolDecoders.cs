using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Server.Ingestion;

public sealed class PayloadTooLargeException(long maxBytes)
    : Exception($"Payload exceeds maximum allowed size of {maxBytes} bytes.")
{
    public long MaxBytes { get; } = maxBytes;
}

/// <summary>
/// Multi-protocol payload decoders supporting:
/// 1. Native SunLog JSON / Array / NDJSON (with bounded Gzip decompression defense)
/// 2. OpenTelemetry OTLP HTTP/JSON (/v1/logs)
/// 3. Serilog / Seq Compact Log Event Format - CLEF (/api/events/raw)
/// </summary>
public static class ProtocolDecoders
{
    private const int MaxClientEventIdLength = 48;

    /// <summary>
    /// Reads request body (with optional Gzip decompression) while enforcing an incremental byte ceiling
    /// on the decompressed output to defend against Gzip bombs and chunked body DoS.
    /// </summary>
    public static async Task<string> ReadRequestBodyTextAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        var limit = Math.Max(1024, maxBytes);
        Stream source = request.Body;
        GZipStream? gzip = null;
        try
        {
            var encoding = request.Headers.ContentEncoding.ToString();
            if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
                source = gzip;
            }

            using var ms = new MemoryStream();
            var buffer = new byte[16 * 1024];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > limit)
                    throw new PayloadTooLargeException(limit);
                ms.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        finally
        {
            if (gzip is not null)
                await gzip.DisposeAsync();
        }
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

    public static (List<LogEvent> Events, int Rejected) DecodeOtlpLogsJsonTolerant(string body, string projectId)
    {
        var list = new List<LogEvent>();
        var rejected = 0;
        if (string.IsNullOrWhiteSpace(body)) return (list, 0);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("OTLP payload must be a JSON object.");

        if (!doc.RootElement.TryGetProperty("resourceLogs", out var resourceLogs)
            || resourceLogs.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("OTLP payload must contain a 'resourceLogs' array.");
        }

        foreach (var rl in resourceLogs.EnumerateArray())
        {
            if (rl.ValueKind != JsonValueKind.Object) { rejected++; continue; }

            var resAttrs = ParseOtlpAttributes(
                rl.TryGetProperty("resource", out var res) && res.ValueKind == JsonValueKind.Object && res.TryGetProperty("attributes", out var ra)
                    ? ra
                    : default);
            var serviceName = resAttrs.TryGetValue("service.name", out var sn) ? sn?.ToString() ?? "otlp-service" : "otlp-service";
            var environment = resAttrs.TryGetValue("deployment.environment", out var env) ? env?.ToString() ?? "production" : "production";
            var release = resAttrs.TryGetValue("service.version", out var ver) ? ver?.ToString() ?? "1.0.0" : "1.0.0";

            if (!rl.TryGetProperty("scopeLogs", out var scopeLogs) || scopeLogs.ValueKind != JsonValueKind.Array)
            {
                rejected++;
                continue;
            }

            foreach (var sl in scopeLogs.EnumerateArray())
            {
                if (sl.ValueKind != JsonValueKind.Object
                    || !sl.TryGetProperty("logRecords", out var records)
                    || records.ValueKind != JsonValueKind.Array)
                {
                    rejected++;
                    continue;
                }

                foreach (var rec in records.EnumerateArray())
                {
                    if (rec.ValueKind != JsonValueKind.Object) { rejected++; continue; }

                    try
                    {
                        if (!TryParseOtlpTimestamp(rec, out var ts))
                        {
                            rejected++;
                            continue;
                        }

                        var attrs = ParseOtlpAttributes(rec.TryGetProperty("attributes", out var la) ? la : default);

                        var sevNum = 0;
                        if (rec.TryGetProperty("severityNumber", out var sev) && sev.ValueKind != JsonValueKind.Null)
                        {
                            if (sev.ValueKind == JsonValueKind.Number && sev.TryGetInt32(out var s))
                                sevNum = s;
                            else
                            {
                                rejected++;
                                continue;
                            }
                        }

                        LogEventLevel level;
                        if (sevNum > 0)
                        {
                            level = sevNum switch
                            {
                                >= 21 => LogEventLevel.Fatal,
                                >= 17 => LogEventLevel.Error,
                                >= 13 => LogEventLevel.Warning,
                                >= 9 => LogEventLevel.Info,
                                >= 5 => LogEventLevel.Debug,
                                _ => LogEventLevel.Trace
                            };
                        }
                        else
                        {
                            var sevText = TryReadString(rec, "severityText");
                            level = ParseLevelText(sevText, LogEventLevel.Info);
                        }

                        var message = string.Empty;
                        if (rec.TryGetProperty("body", out var b))
                        {
                            message = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("stringValue", out var sv) && sv.ValueKind == JsonValueKind.String
                                ? sv.GetString() ?? ""
                                : b.ValueKind == JsonValueKind.String
                                    ? b.GetString() ?? ""
                                    : b.ToString();
                        }

                        var exType = attrs.TryGetValue("exception.type", out var et) ? et?.ToString() : null;
                        var exStack = attrs.TryGetValue("exception.stacktrace", out var es) ? es?.ToString() : null;
                        var exMsg = attrs.TryGetValue("exception.message", out var em) ? em?.ToString() : null;
                        if (string.IsNullOrWhiteSpace(message) && !string.IsNullOrWhiteSpace(exMsg))
                            message = exMsg;

                        var traceId = TryReadString(rec, "traceId");
                        var spanId = TryReadString(rec, "spanId");

                        list.Add(new LogEvent
                        {
                            Id = $"{projectId}:{Guid.NewGuid():N}",
                            Timestamp = ts.ToUniversalTime(),
                            ProjectId = projectId,
                            Level = level,
                            EventType = !string.IsNullOrWhiteSpace(exType) || level >= LogEventLevel.Error ? LogEventType.Error : LogEventType.Log,
                            ServiceName = string.IsNullOrWhiteSpace(serviceName) ? "otlp-service" : serviceName,
                            Environment = string.IsNullOrWhiteSpace(environment) ? "production" : environment,
                            Release = string.IsNullOrWhiteSpace(release) ? "1.0.0" : release,
                            TraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId,
                            SpanId = string.IsNullOrWhiteSpace(spanId) ? null : spanId,
                            Message = message,
                            ExceptionType = exType,
                            StackTrace = exStack,
                            Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["protocol"] = "otlp" },
                            Properties = attrs
                        });
                    }
                    catch
                    {
                        rejected++;
                    }
                }
            }
        }

        return (list, rejected);
    }

    public static (List<LogEvent> Events, int Rejected) DecodeClefLinesTolerant(string body, string projectId)
    {
        var list = new List<LogEvent>();
        if (string.IsNullOrWhiteSpace(body)) return (list, 0);

        var lines = body.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rejected = 0;
        foreach (var line in lines)
        {
            if (!line.StartsWith('{')) { rejected++; continue; }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) { rejected++; continue; }

                DateTimeOffset ts;
                if (root.TryGetProperty("@t", out var tEl) && tEl.ValueKind != JsonValueKind.Null)
                {
                    var tsRaw = tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(tsRaw) || !DateTimeOffset.TryParse(tsRaw, out var parsedTs))
                    {
                        rejected++;
                        continue;
                    }
                    ts = parsedTs.ToUniversalTime();
                }
                else
                {
                    ts = DateTimeOffset.UtcNow;
                }

                var levelStr = TryReadString(root, "@l");
                var level = ParseLevelText(levelStr, LogEventLevel.Info);

                var msg = TryReadString(root, "@m");
                if (string.IsNullOrWhiteSpace(msg))
                    msg = TryReadString(root, "@mt");

                var exRaw = TryReadString(root, "@x");
                string? exType = null;
                if (!string.IsNullOrWhiteSpace(exRaw))
                {
                    var firstLine = exRaw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    var colonIdx = firstLine.IndexOf(':');
                    exType = colonIdx > 0 ? firstLine[..colonIdx].Trim() : "Exception";
                }

                var traceId = TryReadString(root, "@tr");
                var spanId = TryReadString(root, "@sp");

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
                    TraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId,
                    SpanId = string.IsNullOrWhiteSpace(spanId) ? null : spanId,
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

        return (list, rejected);
    }

    private static LogEvent NormalizeEvent(LogEvent ev, string projectId)
    {
        var rawId = string.IsNullOrWhiteSpace(ev.Id) ? Guid.NewGuid().ToString("N") : ev.Id.Trim();
        var prefix = $"{projectId}:";
        if (rawId.StartsWith(prefix, StringComparison.Ordinal))
            rawId = rawId[prefix.Length..];
        if (rawId.Length > MaxClientEventIdLength)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawId))).ToLowerInvariant();
            rawId = $"h_{hash[..46]}";
        }
        var scopedId = $"{prefix}{rawId}";

        return ev with
        {
            Id = scopedId,
            Timestamp = (ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp).ToUniversalTime(),
            ProjectId = projectId,
            ServiceName = string.IsNullOrWhiteSpace(ev.ServiceName) ? "default-service" : ev.ServiceName.Trim(),
            Environment = string.IsNullOrWhiteSpace(ev.Environment) ? "production" : ev.Environment.Trim(),
            Release = string.IsNullOrWhiteSpace(ev.Release) ? "1.0.0" : ev.Release.Trim(),
            Message = ev.Message ?? string.Empty,
            StackFrames = ev.StackFrames ?? [],
            Breadcrumbs = ev.Breadcrumbs ?? [],
            Tags = ev.Tags ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Properties = ev.Properties ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        };
    }

    private static bool TryParseOtlpTimestamp(JsonElement rec, out DateTimeOffset timestamp)
    {
        timestamp = DateTimeOffset.UtcNow;
        foreach (var field in new[] { "timeUnixNano", "observedTimeUnixNano" })
        {
            if (rec.TryGetProperty(field, out var tn) && tn.ValueKind != JsonValueKind.Null)
            {
                var nanoStr = tn.ValueKind == JsonValueKind.String ? tn.GetString() : tn.GetRawText();
                if (!long.TryParse(nanoStr, out var nanos) || nanos < 0)
                    return false;
                if (nanos > 0)
                {
                    timestamp = DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000L);
                    return true;
                }
            }
        }
        return true;
    }

    private static LogEventLevel ParseLevelText(string? text, LogEventLevel fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        return text.Trim().ToLowerInvariant() switch
        {
            "verbose" or "trace" => LogEventLevel.Trace,
            "debug" => LogEventLevel.Debug,
            "info" or "information" => LogEventLevel.Info,
            "warning" or "warn" => LogEventLevel.Warning,
            "error" or "err" => LogEventLevel.Error,
            "fatal" or "critical" or "crit" => LogEventLevel.Fatal,
            _ => fallback
        };
    }

    private static string? TryReadString(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => el.ToString()
        };
    }

    private static Dictionary<string, object?> ParseOtlpAttributes(JsonElement attrsEl)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (attrsEl.ValueKind != JsonValueKind.Array) return dict;

        foreach (var item in attrsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var key = TryReadString(item, "key");
            if (string.IsNullOrWhiteSpace(key) || !item.TryGetProperty("value", out var vEl) || vEl.ValueKind != JsonValueKind.Object)
                continue;

            if (vEl.TryGetProperty("stringValue", out var sv) && sv.ValueKind == JsonValueKind.String)
                dict[key] = sv.GetString();
            else if (vEl.TryGetProperty("intValue", out var iv))
                dict[key] = iv.ValueKind == JsonValueKind.String ? iv.GetString() : iv.ToString();
            else if (vEl.TryGetProperty("doubleValue", out var dv) && dv.ValueKind == JsonValueKind.Number && dv.TryGetDouble(out var d))
                dict[key] = d;
            else if (vEl.TryGetProperty("boolValue", out var bv) && (bv.ValueKind == JsonValueKind.True || bv.ValueKind == JsonValueKind.False))
                dict[key] = bv.GetBoolean();
            else
                dict[key] = vEl.ToString();
        }
        return dict;
    }
}
