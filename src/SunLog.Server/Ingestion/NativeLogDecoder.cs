using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Server.Ingestion;

/// <summary>
/// Tolerant decoder for native SunLog JSON objects, arrays, wrapped `{ "events": [...] }` payloads, and NDJSON streams.
/// </summary>
public static class NativeLogDecoder
{
    private const int MaxClientEventIdLength = 48;

    public static (List<LogEvent> Events, int Rejected) DecodeTolerant(string body, string projectId)
    {
        var list = new List<LogEvent>();
        var rejected = 0;
        var trimmed = body.Trim();
        if (string.IsNullOrEmpty(trimmed)) return (list, 0);

        void CollectArray(JsonElement arr)
        {
            foreach (var elem in arr.EnumerateArray())
            {
                try
                {
                    var item = elem.Deserialize<LogEvent>(SunLogJson.Default);
                    if (item is not null) list.Add(NormalizeEvent(item, projectId));
                    else rejected++;
                }
                catch (JsonException)
                {
                    rejected++;
                }
            }
        }

        if (trimmed.StartsWith('['))
        {
            using var doc = JsonDocument.Parse(trimmed);
            CollectArray(doc.RootElement);
            return (list, rejected);
        }

        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
                {
                    CollectArray(evArr);
                    return (list, rejected);
                }

                var single = doc.RootElement.Deserialize<LogEvent>(SunLogJson.Default);
                if (single is not null) list.Add(NormalizeEvent(single, projectId));
                return (list, rejected);
            }
            catch (JsonException) when (trimmed.Contains('\n'))
            {
                // Fall through to NDJSON line-by-line decoding
            }
        }

        foreach (var line in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var item = JsonSerializer.Deserialize<LogEvent>(line, SunLogJson.Default);
                if (item is not null) list.Add(NormalizeEvent(item, projectId));
                else rejected++;
            }
            catch (JsonException)
            {
                rejected++;
            }
        }

        if (list.Count == 0 && rejected > 0)
            throw new JsonException("No valid SunLog event lines found in payload.");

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
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawId)));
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
}
