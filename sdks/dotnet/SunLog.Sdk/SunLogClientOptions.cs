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
    public Dictionary<string, string> DefaultTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional custom HttpMessageHandler (for proxies, mTLS, or WebApplicationFactory testing).
    /// </summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }
}
