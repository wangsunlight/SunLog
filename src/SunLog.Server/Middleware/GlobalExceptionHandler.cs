using Microsoft.AspNetCore.Diagnostics;

namespace SunLog.Server.Middleware;

/// <summary>
/// Converts unexpected server/storage exceptions into consistent JSON 500 responses
/// without leaking internal stack traces or crashing test/production hosts.
/// </summary>
public sealed partial class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        LogUnhandledException(logger, exception, httpContext.Request.Method, httpContext.Request.Path);

        if (httpContext.Response.HasStarted)
            return false;

        if (exception is BadHttpRequestException badReq)
        {
            httpContext.Response.StatusCode = badReq.StatusCode;
            await httpContext.Response.WriteAsJsonAsync(
                new { error = badReq.StatusCode == StatusCodes.Status413PayloadTooLarge ? "请求体超过大小限制" : "无效的 HTTP 请求" },
                cancellationToken);
            return true;
        }

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await httpContext.Response.WriteAsJsonAsync(
            new { error = "服务器内部异常，请稍后重试" },
            cancellationToken);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception while processing {Method} {Path}")]
    private static partial void LogUnhandledException(ILogger logger, Exception ex, string method, PathString path);
}
