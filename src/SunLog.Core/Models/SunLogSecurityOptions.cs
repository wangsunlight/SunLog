namespace SunLog.Core.Models;

public sealed record SunLogSecurityOptions
{
    /// <summary>Initial password for the seeded 'admin' account on first boot (default: admin123).</summary>
    public string InitialAdminPassword { get; init; } = "admin123";
    /// <summary>Optional signing secret for auth tokens (auto-derived if empty).</summary>
    public string? TokenSecret { get; init; }
    /// <summary>Disable console login requirement (for local unauthenticated dev/testing only; default false).</summary>
    public bool DisableAuth { get; init; }
    /// <summary>Optional comma-separated CORS origins for console APIs.</summary>
    public string? AllowedOrigins { get; init; }
    /// <summary>Max request payload bytes accepted by ingestion endpoints (default 4 MB).</summary>
    public long MaxIngestPayloadBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Per-key/IP sliding ingestion rate limit per minute.</summary>
    public int IngestRateLimitPerMinute { get; init; } = 6000;
    /// <summary>Allow alert webhooks to target loopback/private RFC1918 hosts (default false for SSRF defense).</summary>
    public bool AllowPrivateAlertWebhooks { get; init; }
    /// <summary>Per-IP login rate limit per minute to mitigate brute-force and PBKDF2 CPU DoS.</summary>
    public int LoginRateLimitPerMinute { get; init; } = 20;
    /// <summary>Max concurrent Live Tail SSE connections allowed server-wide.</summary>
    public int MaxLiveTailSubscribers { get; init; } = 128;
    /// <summary>Comma-separated trusted reverse proxy IPs/CIDRs (or "*" to trust any proxy) for X-Forwarded-For/Proto.</summary>
    public string? TrustedProxies { get; init; }
    /// <summary>Optional public base URL of SunLog Console (e.g. https://log.company.com) used in outbound alert deep links.</summary>
    public string? PublicBaseUrl { get; init; }
}
