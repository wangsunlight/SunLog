using System.Globalization;
using System.Text.Json;
using SunLog.Core.Models;

namespace SunLog.Server.Ingestion;

/// <summary>
/// Tolerant decoder for Serilog / Seq Compact Log Event Format (CLEF) lines (`/api/events/raw`).
/// </summary>
public static class ClefLogDecoder
{
    public static (List<LogEvent> Events, int Rejected) DecodeTolerant(string body, string projectId)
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
                    if (string.IsNullOrWhiteSpace(tsRaw)
                        || !DateTimeOffset.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedTs))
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

                var levelStr = LogDecodeHelpers.TryReadString(root, "@l");
                var level = LogDecodeHelpers.ParseLevelText(levelStr, LogEventLevel.Info);

                var msg = LogDecodeHelpers.TryReadString(root, "@m");
                if (string.IsNullOrWhiteSpace(msg))
                    msg = LogDecodeHelpers.TryReadString(root, "@mt");

                var exRaw = LogDecodeHelpers.TryReadString(root, "@x");
                string? exType = null;
                if (!string.IsNullOrWhiteSpace(exRaw))
                {
                    var firstLine = exRaw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    var colonIdx = firstLine.IndexOf(':');
                    exType = colonIdx > 0 ? firstLine[..colonIdx].Trim() : "Exception";
                }

                var traceId = LogDecodeHelpers.TryReadString(root, "@tr");
                var spanId = LogDecodeHelpers.TryReadString(root, "@sp");

                var props = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                var serviceName = "serilog-app";
                var environment = "production";

                foreach (var p in root.EnumerateObject())
                {
                    if (p.Name.StartsWith('@')) continue;
                    // Preserve JsonElement structure so nested objects/arrays keep JSON types and undergo recursive PII scrubbing
                    object? val = p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString(),
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        _ => p.Value.Clone()
                    };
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
}
