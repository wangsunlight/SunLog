namespace SunLog.Core.Models;

public sealed record LogEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string ProjectId { get; init; } = string.Empty;
    public LogEventLevel Level { get; init; } = LogEventLevel.Info;
    public LogEventType EventType { get; init; } = LogEventType.Log;
    public string ServiceName { get; init; } = "default";
    public string Environment { get; init; } = "production";
    public string Release { get; init; } = string.Empty;
    public string StackHash { get; init; } = string.Empty;
    public string? TraceId { get; init; }
    public string? SpanId { get; init; }
    public double DurationMs { get; init; }
    public string? UserId { get; init; }
    public string? UserEmail { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? ExceptionType { get; init; }
    public string? StackTrace { get; init; }
    public List<StackFrameInfo> StackFrames { get; init; } = [];
    public List<BreadcrumbInfo> Breadcrumbs { get; init; } = [];
    public HttpContextInfo? Http { get; init; }
    public Dictionary<string, string> Tags { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, object?> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}
