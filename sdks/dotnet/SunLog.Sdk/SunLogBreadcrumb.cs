namespace SunLog.Sdk;

/// <summary>
/// Represents a single contextual breadcrumb recorded prior to an error or log event.
/// </summary>
public sealed class SunLogBreadcrumb
{
    /// <summary>Gets or sets the UTC timestamp when the breadcrumb was recorded.</summary>
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Gets or sets the logical category (for example, <c>http.request</c>, <c>db</c>, or <c>auth</c>).</summary>
    public string Category { get; set; } = "default";

    /// <summary>Gets or sets the human-readable breadcrumb message.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the severity level of the breadcrumb (default <c>info</c>).</summary>
    public string Level { get; set; } = "info";

    /// <summary>Gets or sets optional structured metadata associated with this breadcrumb.</summary>
    public Dictionary<string, string>? Data { get; set; }
}
