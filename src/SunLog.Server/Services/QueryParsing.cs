using System.Globalization;

namespace SunLog.Server.Services;

/// <summary>Shared UTC timestamp &amp; enum query parameter parsing for REST controllers and MCP tools.</summary>
public static class QueryParsing
{
    public static bool TryParseOptionalUtc(string? raw, out DateTimeOffset? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            parsed = dt;
            return true;
        }
        return false;
    }

    public static bool TryParseOptionalEnum<TEnum>(string? raw, out TEnum? parsed) where TEnum : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return false;
        if (Enum.TryParse<TEnum>(trimmed, true, out var val) && Enum.IsDefined(val))
        {
            parsed = val;
            return true;
        }
        return false;
    }

    public static DateTimeOffset? ParseOptionalUtcStrict(string? raw, string paramName)
    {
        if (TryParseOptionalUtc(raw, out var dt))
            return dt;
        throw new ArgumentException($"Invalid {paramName} timestamp '{raw}'. Expected ISO-8601 UTC format.");
    }

    public static TEnum? ParseOptionalEnumStrict<TEnum>(string? raw, string paramName) where TEnum : struct, Enum
    {
        if (TryParseOptionalEnum<TEnum>(raw, out var parsed))
            return parsed;
        throw new ArgumentException($"Invalid {paramName} value '{raw}'. Allowed values: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }
}
