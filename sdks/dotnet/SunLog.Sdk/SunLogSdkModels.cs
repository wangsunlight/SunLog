namespace SunLog.Sdk;

public sealed class SunLogBreadcrumb
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Category { get; set; } = "default";
    public string Message { get; set; } = string.Empty;
    public string Level { get; set; } = "info";
    public Dictionary<string, string>? Data { get; set; }
}

public sealed class SunLogHttpContext
{
    public string? Method { get; set; }
    public string? Url { get; set; }
    public int? StatusCode { get; set; }
    public string? ClientIp { get; set; }
    public string? UserAgent { get; set; }
    public string? RequestBody { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
}

public sealed class SunLogPayload
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "info";
    public string EventType { get; set; } = "log";
    public string ServiceName { get; set; } = "dotnet-app";
    public string Environment { get; set; } = "production";
    public string Release { get; set; } = "1.0.0";
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }
    public double DurationMs { get; set; }
    public string? UserId { get; set; }
    public string? UserEmail { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? ExceptionType { get; set; }
    public string? StackTrace { get; set; }
    public List<SunLogBreadcrumb> Breadcrumbs { get; set; } = [];
    public SunLogHttpContext? Http { get; set; }
    public Dictionary<string, string> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, object?> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
