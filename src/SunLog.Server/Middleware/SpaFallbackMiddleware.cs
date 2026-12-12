namespace SunLog.Server.Middleware;

/// <summary>
/// Serves the embedded Vue SPA index.html only for unmatched GET/HEAD browser navigation paths
/// outside /api, /mcp, and file-extension asset paths, so missing assets and removed/unknown
/// API endpoints (including POST) always return genuine 404 Not Found responses.
/// </summary>
public sealed class SpaFallbackMiddleware(RequestDelegate next, IWebHostEnvironment env)
{
    public async Task InvokeAsync(HttpContext context)
    {
        await next(context);

        if (context.Response.HasStarted || context.Response.StatusCode != StatusCodes.Status404NotFound)
            return;

        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            return;

        var path = context.Request.Path.Value ?? string.Empty;
        if (path.Equals("/api", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/mcp/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/v1", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
            || Path.HasExtension(path))
        {
            return;
        }

        var indexFile = env.WebRootFileProvider.GetFileInfo("index.html");
        if (!indexFile.Exists)
            return;

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/html; charset=utf-8";
        if (!HttpMethods.IsHead(context.Request.Method))
            await context.Response.SendFileAsync(indexFile, context.RequestAborted);
    }
}
