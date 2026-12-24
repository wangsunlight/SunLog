namespace SunLog.Core.Models;

public sealed record BreadcrumbInfo
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string Category { get; init; } = "default";
    public string Message { get; init; } = string.Empty;
    public string Level { get; init; } = "info";
    public Dictionary<string, string>? Data { get; init; }
}
