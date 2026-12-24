using System.Globalization;
using System.Text.Json;
using SunLog.Core.Models;

namespace SunLog.Server.Ingestion;

/// <summary>
/// Tolerant decoder for OpenTelemetry OTLP HTTP/JSON log batches (`/v1/logs`).
/// </summary>
public static class OtlpLogDecoder
{
    private static readonly string[] TimestampFields = ["timeUnixNano", "observedTimeUnixNano"];

    public static (List<LogEvent> Events, int Rejected) DecodeTolerant(string body, string projectId)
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

            var resAttrs = ParseAttributes(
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

                    if (TryDecodeRecord(rec, projectId, serviceName, environment, release, out var logEvent))
                        list.Add(logEvent!);
                    else
                        rejected++;
                }
            }
        }

        return (list, rejected);
    }

    private static bool TryDecodeRecord(
        JsonElement rec,
        string projectId,
        string serviceName,
        string environment,
        string release,
        out LogEvent? logEvent)
    {
        logEvent = null;
        try
        {
            if (!TryParseTimestamp(rec, out var ts))
                return false;

            var attrs = ParseAttributes(rec.TryGetProperty("attributes", out var la) ? la : default);

            var sevNum = 0;
            if (rec.TryGetProperty("severityNumber", out var sev) && sev.ValueKind != JsonValueKind.Null)
            {
                if (sev.ValueKind == JsonValueKind.Number && sev.TryGetInt32(out var s))
                    sevNum = s;
                else
                    return false;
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
                var sevText = LogDecodeHelpers.TryReadString(rec, "severityText");
                level = LogDecodeHelpers.ParseLevelText(sevText, LogEventLevel.Info);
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

            var traceId = LogDecodeHelpers.TryReadString(rec, "traceId");
            var spanId = LogDecodeHelpers.TryReadString(rec, "spanId");

            logEvent = new LogEvent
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
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool TryParseTimestamp(JsonElement rec, out DateTimeOffset timestamp)
    {
        timestamp = DateTimeOffset.UtcNow;
        foreach (var field in TimestampFields)
        {
            if (rec.TryGetProperty(field, out var tn) && tn.ValueKind != JsonValueKind.Null)
            {
                var nanoStr = tn.ValueKind == JsonValueKind.String ? tn.GetString() : tn.GetRawText();
                if (!long.TryParse(nanoStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nanos) || nanos < 0)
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

    private static Dictionary<string, object?> ParseAttributes(JsonElement attrsEl)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (attrsEl.ValueKind != JsonValueKind.Array) return dict;

        foreach (var item in attrsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var key = LogDecodeHelpers.TryReadString(item, "key");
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
