namespace SunLog.Sdk;

/// <summary>
/// Wire payload representing a structured log or error event shipped to SunLog Server.
/// </summary>
public sealed class SunLogPayload
{
    /// <summary>Gets or sets the unique client-generated event identifier.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Gets or sets the event occurrence timestamp.</summary>
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the normalized severity level (<c>trace</c>, <c>debug</c>, <c>info</c>, <c>warning</c>, <c>error</c>, or <c>fatal</c>).</summary>
    public string Level { get; set; } = "info";

    /// <summary>Gets or sets the event kind (<c>log</c> or <c>error</c>).</summary>
    public string EventType { get; set; } = "log";

    /// <summary>Gets or sets the originating service name.</summary>
    public string ServiceName { get; set; } = "dotnet-app";

    /// <summary>Gets or sets the deployment environment name (for example, <c>production</c> or <c>staging</c>).</summary>
    public string Environment { get; set; } = "production";

    /// <summary>Gets or sets the application release version.</summary>
    public string Release { get; set; } = "1.0.0";

    /// <summary>Gets or sets the distributed trace identifier.</summary>
    public string? TraceId { get; set; }

    /// <summary>Gets or sets the active span identifier.</summary>
    public string? SpanId { get; set; }

    /// <summary>Gets or sets the operation duration in milliseconds.</summary>
    public double DurationMs { get; set; }

    /// <summary>Gets or sets the optional authenticated user identifier.</summary>
    public string? UserId { get; set; }

    /// <summary>Gets or sets the optional authenticated user email address.</summary>
    public string? UserEmail { get; set; }

    /// <summary>Gets or sets the event message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the exception type name when the event captures an error.</summary>
    public string? ExceptionType { get; set; }

    /// <summary>Gets or sets the formatted exception stack trace.</summary>
    public string? StackTrace { get; set; }

    /// <summary>Gets or sets the breadcrumbs captured leading up to this event.</summary>
    public List<SunLogBreadcrumb> Breadcrumbs { get; set; } = [];

    /// <summary>Gets or sets the optional HTTP context metadata associated with this event.</summary>
    public SunLogHttpContext? Http { get; set; }

    /// <summary>Gets or sets low-cardinality string tags attached to the event.</summary>
    public Dictionary<string, string> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets structured arbitrary properties attached to the event.</summary>
    public Dictionary<string, object?> Properties { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
