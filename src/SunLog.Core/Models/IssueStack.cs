using System.Diagnostics.CodeAnalysis;

namespace SunLog.Core.Models;

[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Domain term representing an aggregated error issue stack, not a LIFO collection.")]
public sealed record IssueStack
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string ProjectId { get; init; } = string.Empty;
    public string StackHash { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? ExceptionType { get; init; }
    public string Culprit { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public string Environment { get; init; } = "production";
    public IssueStatus Status { get; init; } = IssueStatus.Open;
    public LogEventLevel Level { get; init; } = LogEventLevel.Error;
    public DateTimeOffset FirstSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SnoozeUntil { get; init; }
    public long TotalOccurrences { get; init; } = 1;
    public long AffectedUsers { get; init; }
    public string? SampleEventId { get; init; }
}
