using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SunLog.Sdk;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// Captures unhandled ASP.NET Core exceptions and slow requests with full HTTP metadata,
/// authenticated user claims, breadcrumbs, and Activity TraceId correlation.
/// </summary>
public sealed class SunLogExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SunLogClient _client;

    public SunLogExceptionMiddleware(RequestDelegate next, SunLogClient client)
    {
        _next = next;
        _client = client;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        _client.BeginScopeBreadcrumbs();
        _client.AddBreadcrumb("http.request", $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}");
        var sw = Stopwatch.StartNew();

        try
        {
            await _next(context);
            sw.Stop();

            if (sw.Elapsed.TotalMilliseconds >= 1500)
            {
                _client.Log(
                    "warning",
                    $"Slow HTTP {context.Request.Method} {context.Request.Path} completed in {sw.Elapsed.TotalMilliseconds:F0}ms ({context.Response.StatusCode})",
                    durationMs: sw.Elapsed.TotalMilliseconds,
                    userId: ExtractUserId(context),
                    http: BuildHttpContext(context, context.Response.StatusCode));
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _client.CaptureException(
                ex,
                http: BuildHttpContext(context, 500),
                userId: ExtractUserId(context),
                userEmail: context.User?.FindFirstValue(ClaimTypes.Email),
                durationMs: sw.Elapsed.TotalMilliseconds);
            try { ex.Data["SunLog.Captured"] = true; } catch { }
            throw;
        }
    }

    private static SunLogHttpContext BuildHttpContext(HttpContext ctx, int statusCode)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in ctx.Request.Headers)
        {
            if (h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                || h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                || h.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase))
            {
                headers[h.Key] = h.Value.ToString();
            }
            else if (h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                // Never ship raw Authorization credentials over the wire from client SDK
                headers[h.Key] = "[REDACTED]";
            }
        }

        return new SunLogHttpContext
        {
            Method = ctx.Request.Method,
            Url = $"{ctx.Request.Scheme}://{ctx.Request.Host}{ctx.Request.Path}{ctx.Request.QueryString}",
            StatusCode = statusCode,
            ClientIp = ctx.Connection.RemoteIpAddress?.ToString(),
            UserAgent = ctx.Request.Headers.UserAgent.ToString(),
            Headers = headers
        };
    }

    private static string? ExtractUserId(HttpContext ctx)
        => ctx.User?.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? ctx.User?.Identity?.Name;
}
