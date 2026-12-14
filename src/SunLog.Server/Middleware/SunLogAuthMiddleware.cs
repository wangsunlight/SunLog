using SunLog.Core.Storage;
using SunLog.Server.Security;

namespace SunLog.Server.Middleware;

/// <summary>
/// Unified authentication middleware protecting console APIs (/api/*) and Streamable HTTP MCP endpoints (/mcp*).
/// Normalizes trailing slashes to prevent route-matching bypasses and confines personal MCP tokens strictly to /mcp.
/// </summary>
public sealed class SunLogAuthMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> PublicApiPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/auth/login",
        "/api/auth/logout",
        "/api/auth/status",
        "/api/v1/ingest",
        "/api/events/raw"
    };

    public async Task InvokeAsync(HttpContext context, UserAuthService authService, ISunLogMetadataStore metadataStore)
    {
        var rawPath = context.Request.Path.Value ?? string.Empty;
        var path = rawPath.Length > 1 ? rawPath.TrimEnd('/') : rawPath;
        var isMcp = path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/mcp/", StringComparison.OrdinalIgnoreCase);
        var isProtected = (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            && !PublicApiPaths.Contains(path))
            || isMcp;

        if (!isProtected)
        {
            await next(context);
            return;
        }

        var user = await authService.ResolveRequestUserAsync(
            context.Request,
            metadataStore,
            context.RequestAborted,
            allowMcpToken: isMcp);

        if (user is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "请先登录后再访问 SunLog 接口" }, context.RequestAborted);
            return;
        }

        if (user.MustChangePassword
            && !path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "账号首次登录或密码已被重置，请先修改登录密码后再继续操作",
                code = "PASSWORD_CHANGE_REQUIRED"
            }, context.RequestAborted);
            return;
        }

        context.Items[UserAuthService.HttpContextUserKey] = user;
        await next(context);
    }
}
