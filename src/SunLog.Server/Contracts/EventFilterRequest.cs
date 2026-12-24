namespace SunLog.Server.Contracts;

/// <summary>Shared query-string filter parameters for log search and export endpoints.</summary>
public sealed class EventFilterRequest
{
    public string? ProjectId { get; init; }
    public string? MinLevel { get; init; }
    public string? Level { get; init; }
    public string? EventType { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? UserId { get; init; }
    public string? Release { get; init; }
    public double? MinDurationMs { get; init; }
    public string? StackHash { get; init; }
    public string? TraceId { get; init; }
    public string? Search { get; init; }
    public string? FromUtc { get; init; }
    public string? ToUtc { get; init; }
}
