using Microsoft.AspNetCore.Diagnostics;

namespace SunLog.Server.Middleware;

/// <summary>
/// Converts unexpected server/storage exceptions into consistent JSON 500 responses
/// without leaking internal stack traces or crashing test/production hosts.
/// </summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        logger.LogError(exception, "Unhandled exception while processing {Method} {Path}",
            httpContext.Request.Method, httpContext.Request.Path);

        if (httpContext.Response.HasStarted)
            return false;

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await httpContext.Response.WriteAsJsonAsync(
            new { error = "服务器内部异常，请稍后重试" },
            cancellationToken);
        return true;
    }
}
