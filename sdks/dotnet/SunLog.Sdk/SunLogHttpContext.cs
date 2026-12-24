namespace SunLog.Sdk;

/// <summary>
/// Captures HTTP request and response metadata attached to a SunLog event.
/// </summary>
public sealed class SunLogHttpContext
{
    /// <summary>Gets or sets the HTTP request method (for example, <c>GET</c> or <c>POST</c>).</summary>
    public string? Method { get; set; }

    /// <summary>Gets or sets the full request URL.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the HTTP response status code.</summary>
    public int? StatusCode { get; set; }

    /// <summary>Gets or sets the remote client IP address.</summary>
    public string? ClientIp { get; set; }

    /// <summary>Gets or sets the request <c>User-Agent</c> header value.</summary>
    public string? UserAgent { get; set; }

    /// <summary>Gets or sets an optional captured request body excerpt.</summary>
    public string? RequestBody { get; set; }

    /// <summary>Gets or sets safe request headers attached to the event.</summary>
    public Dictionary<string, string>? Headers { get; set; }
}
