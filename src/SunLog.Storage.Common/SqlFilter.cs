using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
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
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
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

/// <summary>Predicate fragments come from the store. Values always travel as parameters.</summary>
public sealed class SqlFilter(bool clickHouse = false)
{
    private readonly List<string> _predicates = [];
    public DynamicParameters Parameters { get; } = new();
    public string Where => _predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", _predicates);

    public void Add(string predicate) => _predicates.Add(predicate);

    public string Bind(string name, object value)
    {
        Parameters.Add(name, value);
        if (!clickHouse) return "@" + name;
        var type = value switch
        {
            int => "Int32",
            long => "Int64",
            double => "Float64",
            string => "String",
            _ => throw new ArgumentException($"Unsupported ClickHouse parameter type {value.GetType().Name}")
        };
        return $"{{{name}:{type}}}";
    }

    public void Equal(string column, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            Add($"{column} = {Bind(column, value)}");
    }

    public void In(string column, IEnumerable<string> values)
    {
        var names = values.Select((value, index) => Bind($"{column}{index}", value)).ToArray();
        Add(names.Length == 0 ? "1 = 0" : $"{column} IN ({string.Join(", ", names)})");
    }

    public void Projects(string? projectId, IReadOnlyCollection<string>? scope)
    {
        // When both are present they must intersect. An empty scope never means "all".
        Equal("project_id", projectId);
        if (scope is not null)
            In("project_id", scope.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
