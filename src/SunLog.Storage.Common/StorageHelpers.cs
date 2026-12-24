using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Storage.Common;

/// <summary>Shared dialect, truncation, identifier validation, and JSON serialization helpers for all storage backends.</summary>
public static partial class StorageHelpers
{
    public static string ValidateIdentifier(string name, string providerLabel)
    {
        if (!SafeIdentifierRegex().IsMatch(name))
            throw new ArgumentException($"Invalid {providerLabel} database identifier: '{name}'.", nameof(name));
        return name;
    }

    public static int ValidatePort(int? port, int defaultPort, string label)
    {
        if (!port.HasValue) return defaultPort;
        if (port.Value is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port.Value, $"Invalid {label} port: {port.Value}. Expected 1..65535.");
        return port.Value;
    }

    public static string? Truncate(string? value, int max)
        => value is not null && value.Length > max ? value[..max] : value;

    public static string LikeEscapeLiteral(string providerName)
        => providerName == "mysql" ? "\\\\" : "\\";

    public static string ComputeTargetFingerprint(string providerName, string targetDescriptor)
    {
        var canonical = $"{providerName}:{targetDescriptor}".ToLowerInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return $"{providerName}:{hash[..16]}";
    }

    public static (string StackFrames, string Breadcrumbs, string? Http, string Tags, string Properties) SerializeEventJson(LogEvent ev)
        => (
            JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default),
            ev.Http is null ? null : JsonSerializer.Serialize(ev.Http, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Tags, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Properties, SunLogJson.Default)
        );

    [GeneratedRegex(@"^[a-zA-Z0-9_]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeIdentifierRegex();
}
