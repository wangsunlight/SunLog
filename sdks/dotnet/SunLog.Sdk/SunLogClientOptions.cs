namespace SunLog.Sdk;

/// <summary>
/// Configuration options for <see cref="SunLogClient"/> and the ASP.NET Core integration.
/// </summary>
public sealed class SunLogClientOptions
{
    /// <summary>Gets or sets the base URL of the SunLog Server (default <c>http://localhost:5100</c>).</summary>
    public string ServerUrl { get; set; } = "http://localhost:5100";

    /// <summary>Gets or sets the project ingestion API key (<c>sl_...</c>).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the logical service name reported with every event.</summary>
    public string ServiceName { get; set; } = AppDomain.CurrentDomain.FriendlyName;

    /// <summary>Gets or sets the deployment environment name (defaults to <c>ASPNETCORE_ENVIRONMENT</c> or <c>production</c>).</summary>
    public string Environment { get; set; } = System.Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "production";

    /// <summary>Gets or sets the application release identifier.</summary>
    public string Release { get; set; } = "1.0.0";

    /// <summary>Gets or sets the minimum severity level accepted by the client (default <c>Info</c>).</summary>
    public string MinimumLevel { get; set; } = "Info";

    /// <summary>Gets or sets the maximum number of events sent in a single HTTP batch (default <c>100</c>).</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Gets or sets the background flush interval in milliseconds (default <c>800</c>).</summary>
    public int FlushIntervalMs { get; set; } = 800;

    /// <summary>Gets or sets the bounded in-memory event queue capacity (default <c>10000</c>).</summary>
    public int QueueCapacity { get; set; } = 10_000;

    /// <summary>Gets or sets whether batches are Gzip-compressed before HTTP transmission (default <see langword="true"/>).</summary>
    public bool EnableGzip { get; set; } = true;

    /// <summary>Gets or sets the maximum number of breadcrumbs retained per async scope (default <c>20</c>).</summary>
    public int MaxBreadcrumbs { get; set; } = 20;

    /// <summary>Gets or sets the maximum retry attempts for transient HTTP errors (default <c>3</c>).</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>
    /// Gets or sets the slow HTTP request warning threshold in milliseconds (default <c>1500</c>). Set to 0 or negative to disable.
    /// </summary>
    public double SlowRequestThresholdMs { get; set; } = 1500;

    /// <summary>
    /// Gets or sets whether HTTP 5xx responses are automatically captured even if an exception handler swallowed the exception (default <see langword="true"/>).
    /// </summary>
    public bool CaptureHttp5xx { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional hook invoked before enqueueing each event. Return <see langword="null"/> to drop the event, or return a mutated/replacement payload.
    /// </summary>
    public Func<SunLogPayload, SunLogPayload?>? BeforeSend { get; set; }

    /// <summary>Gets or sets default tags merged into every outgoing event.</summary>
    public Dictionary<string, string> DefaultTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets an optional custom <see cref="HttpMessageHandler"/> (for proxies, mTLS, or WebApplicationFactory testing).
    /// </summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }
}
