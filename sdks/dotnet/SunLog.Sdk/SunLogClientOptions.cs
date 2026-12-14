namespace SunLog.Sdk;

public sealed class SunLogClientOptions
{
    public string ServerUrl { get; set; } = "http://localhost:5100";
    public string ApiKey { get; set; } = string.Empty;
    public string ServiceName { get; set; } = AppDomain.CurrentDomain.FriendlyName;
    public string Environment { get; set; } = System.Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "production";
    public string Release { get; set; } = "1.0.0";
    public string MinimumLevel { get; set; } = "Info";
    public int BatchSize { get; set; } = 100;
    public int FlushIntervalMs { get; set; } = 800;
    public int QueueCapacity { get; set; } = 10_000;
    public bool EnableGzip { get; set; } = true;
    public int MaxBreadcrumbs { get; set; } = 20;
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Slow HTTP request warning threshold in milliseconds (default 1500ms). Set to 0 or negative to disable.
    /// </summary>
    public double SlowRequestThresholdMs { get; set; } = 1500;

    /// <summary>
    /// Automatically capture HTTP 5xx responses even if an exception handler swallowed the underlying exception (default true).
    /// </summary>
    public bool CaptureHttp5xx { get; set; } = true;

    /// <summary>
    /// Optional hook invoked before enqueueing each event. Return null to drop the event, or return a mutated/replacement payload.
    /// </summary>
    public Func<SunLogPayload, SunLogPayload?>? BeforeSend { get; set; }

    public Dictionary<string, string> DefaultTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional custom HttpMessageHandler (for proxies, mTLS, or WebApplicationFactory testing).
    /// </summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }
}
