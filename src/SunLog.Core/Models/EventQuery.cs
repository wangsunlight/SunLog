namespace SunLog.Core.Models;

public sealed record EventQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public LogEventLevel? MinLevel { get; init; }
    public LogEventLevel? ExactLevel { get; init; }
    public LogEventType? EventType { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? UserId { get; init; }
    public string? Release { get; init; }
    public double? MinDurationMs { get; init; }
    public string? StackHash { get; init; }
    public string? TraceId { get; init; }
    public string? Search { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    /// <summary>Optional keyset pagination cursor (ordered by timestamp_ms DESC, id DESC) to prevent concurrent drift duplicates.</summary>
    public long? CursorTimestampMs { get; init; }
    public string? CursorEventId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
    /// <summary>Set false on keyset cursor streams/exports to avoid redundant SELECT COUNT(*) full scans per page.</summary>
    public bool IncludeTotalCount { get; init; } = true;
}
