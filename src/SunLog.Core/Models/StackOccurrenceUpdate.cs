namespace SunLog.Core.Models;

public sealed record StackOccurrenceUpdate(
    string ProjectId,
    string StackHash,
    string Title,
    string? ExceptionType,
    string Culprit,
    string ServiceName,
    string Environment,
    LogEventLevel Level,
    DateTimeOffset OccurredAt,
    string SampleEventId,
    string? UserId
);
