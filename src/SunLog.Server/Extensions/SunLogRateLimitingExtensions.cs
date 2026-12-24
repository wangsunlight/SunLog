using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using SunLog.Core.Models;
using SunLog.Server.Security;
using SunLog.Server.Services;

namespace SunLog.Server.Extensions;

/// <summary>
/// Configures sliding/fixed-window rate limiting policies for ingestion, login, and MCP endpoints.
/// </summary>
public static class SunLogRateLimitingExtensions
{
    public static IServiceCollection AddSunLogRateLimiting(this IServiceCollection services, SunLogSecurityOptions securityOpts)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.AddPolicy(SunLogServerExtensions.IngestRateLimitPolicy, httpContext =>
            {
                // Partition by API key when provided (preventing cross-project starvation behind shared NAT/proxy), else IP
                var partition = ResolveIngestRateLimitKey(httpContext);
                var limit = Math.Max(60, securityOpts.IngestRateLimitPerMinute);
                return RateLimitPartition.GetSlidingWindowLimiter(partition, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });

            options.AddPolicy(SunLogServerExtensions.LoginRateLimitPolicy, httpContext =>
            {
                var ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                var limit = Math.Max(5, securityOpts.LoginRateLimitPerMinute);
                return RateLimitPartition.GetFixedWindowLimiter($"login:{ipKey}", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });

            options.AddPolicy(SunLogServerExtensions.McpRateLimitPolicy, httpContext =>
            {
                var ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                var rawToken = httpContext.Request.Headers["X-SunLog-Mcp-Token"].FirstOrDefault()?.Trim()
                    ?? ExtractBearerToken(httpContext.Request.Headers.Authorization.FirstOrDefault());
                // Only partition on recognized SunLog MCP/session tokens; random attacker headers fall back to IP
                var key = !string.IsNullOrWhiteSpace(rawToken)
                    && (rawToken.StartsWith(UserAuthService.McpTokenPrefix, StringComparison.Ordinal) || rawToken.StartsWith("v2.", StringComparison.Ordinal))
                    ? $"mcp:tok:{HashShort(rawToken)}"
                    : $"mcp:ip:{ipKey}";
                return RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 300,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });

        return services;
    }

    private static string HashShort(string input)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];

    private static string? ExtractBearerToken(string? authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader)) return null;
        return authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader[7..].Trim()
            : authHeader.Trim();
    }

    private static string ResolveIngestRateLimitKey(HttpContext httpContext)
    {
        var apiKey = IngestProjectResolver.ExtractApiKey(httpContext.Request);
        // Only partition by API key when it carries SunLog's sl_ prefix; arbitrary/invalid attacker headers fall back to IP
        if (!string.IsNullOrWhiteSpace(apiKey) && apiKey.StartsWith("sl_", StringComparison.Ordinal))
            return $"ingest:key:{HashShort(apiKey)}";
        return $"ingest:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
    }
}
