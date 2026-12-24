using System.Text.Json;
using SunLog.Core.Models;

namespace SunLog.Server.Ingestion;

internal static class LogDecodeHelpers
{
    public static LogEventLevel ParseLevelText(string? text, LogEventLevel fallback)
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

    public static string? TryReadString(JsonElement obj, string prop)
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
}
