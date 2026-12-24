using System.Diagnostics;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// Captures unhandled ASP.NET Core exceptions, swallowed HTTP 5xx responses, and configurable slow requests
/// with full HTTP metadata, authenticated user claims, breadcrumbs, and W3C TraceId correlation.
/// </summary>
public sealed partial class SunLogExceptionMiddleware
{
    internal const string CapturedExceptionKey = "SunLog.Captured";

    private readonly RequestDelegate _next;
    private readonly SunLogClient _client;

    /// <summary>
    /// Initializes a new instance of <see cref="SunLogExceptionMiddleware"/>.
    /// </summary>
    /// <param name="next">The next middleware delegate in the ASP.NET Core request pipeline.</param>
    /// <param name="client">The <see cref="SunLogClient"/> used to record exceptions, 5xx errors, and slow requests.</param>
    public SunLogExceptionMiddleware(RequestDelegate next, SunLogClient client)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(client);
        _next = next;
        _client = client;
    }

    /// <summary>
    /// Executes the middleware for the given <see cref="HttpContext"/>.
    /// </summary>
    /// <param name="context">The current HTTP request context.</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _client.BeginScopeBreadcrumbs();
        _client.AddBreadcrumb("http.request", $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString.Value}");
        var fallbackTraceId = ResolveFallbackTraceId(context);
        var options = _client.Options;
        var sw = Stopwatch.StartNew();

        try
        {
            await _next(context);
            sw.Stop();

            var statusCode = context.Response.StatusCode;
            var elapsedMs = sw.Elapsed.TotalMilliseconds;

            if (options.CaptureHttp5xx && statusCode >= 500)
            {
                var handledEx = context.Features.Get<IExceptionHandlerFeature>()?.Error;
                if (handledEx is not null && !handledEx.Data.Contains(CapturedExceptionKey))
                {
                    _client.CaptureException(
                        handledEx,
                        http: BuildHttpContext(context, statusCode),
                        userId: ExtractUserId(context),
                        userEmail: context.User?.FindFirstValue(ClaimTypes.Email),
                        durationMs: elapsedMs,
                        traceId: fallbackTraceId);
                    try { handledEx.Data[CapturedExceptionKey] = true; }
                    catch (Exception) { }
                }
                else if (handledEx is null)
                {
                    _client.Log(
                        "error",
                        $"HTTP {statusCode} {context.Request.Method} {context.Request.Path}",
                        properties: new Dictionary<string, object?>
                        {
                            ["statusCode"] = statusCode,
                            ["path"] = context.Request.Path.Value ?? "/",
                            ["method"] = context.Request.Method,
                            ["source"] = "http_5xx"
                        },
                        durationMs: elapsedMs,
                        userId: ExtractUserId(context),
                        http: BuildHttpContext(context, statusCode),
                        traceId: fallbackTraceId,
                        exceptionType: $"Http{statusCode}Error");
                }
            }
            else if (options.SlowRequestThresholdMs > 0 && elapsedMs >= options.SlowRequestThresholdMs)
            {
                _client.Log(
                    "warning",
                    $"Slow HTTP {context.Request.Method} {context.Request.Path} completed in {elapsedMs:F0}ms ({statusCode})",
                    durationMs: elapsedMs,
                    userId: ExtractUserId(context),
                    http: BuildHttpContext(context, statusCode),
                    traceId: fallbackTraceId);
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            if (!ex.Data.Contains(CapturedExceptionKey))
            {
                _client.CaptureException(
                    ex,
                    http: BuildHttpContext(context, 500),
                    userId: ExtractUserId(context),
                    userEmail: context.User?.FindFirstValue(ClaimTypes.Email),
                    durationMs: sw.Elapsed.TotalMilliseconds,
                    traceId: fallbackTraceId);
                try { ex.Data[CapturedExceptionKey] = true; }
                catch (Exception) { }
            }
            throw;
        }
    }

    private static string? ResolveFallbackTraceId(HttpContext context)
    {
        if (Activity.Current is { IdFormat: ActivityIdFormat.W3C })
            return null;

        var raw = context.Request.Headers["traceparent"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var match = TraceparentRegex().Match(raw.Trim());
        if (!match.Success) return null;
        var traceId = match.Groups[1].Value.ToLowerInvariant();
        return traceId.All(c => c == '0') ? null : traceId;
    }

    [GeneratedRegex(@"^[\da-f]{2}-([\da-f]{32})-[\da-f]{16}-[\da-f]{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex TraceparentRegex();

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
        }

        return new SunLogHttpContext
        {
            Method = ctx.Request.Method,
            Url = $"{ctx.Request.Scheme}://{ctx.Request.Host}{ctx.Request.Path}{ctx.Request.QueryString.Value}",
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
