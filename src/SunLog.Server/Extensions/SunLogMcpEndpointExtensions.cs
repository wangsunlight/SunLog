using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using SunLog.Server.Mcp;
using SunLog.Server.Services;

namespace SunLog.Server.Extensions;

/// <summary>
/// Registers and maps SunLog's built-in stateless Streamable HTTP MCP endpoint (`/mcp`).
/// </summary>
public static class SunLogMcpEndpointExtensions
{
    public const long MaxMcpPayloadBytes = 512 * 1024;

    public static IServiceCollection AddSunLogMcp(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "sunlog-mcp",
                    Version = SunLogVersion.Current
                };
                options.ServerInstructions =
                    "SunLog 日志检索、异常追踪、链路分析与告警观测 MCP 服务。所有工具自动继承当前凭证用户的角色与项目级 RBAC 权限隔离。";
            })
            .WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.Stateless;
            })
            .WithTools<SunLogMcpTools>(SunLogMcpTools.SerializerOptions);

        return services;
    }

    public static IApplicationBuilder UseSunLogMcpPayloadLimit(this IApplicationBuilder app)
        => app.Use(async (context, next) =>
        {
            if (HttpMethods.IsPost(context.Request.Method))
            {
                var rawPath = context.Request.Path.Value ?? string.Empty;
                var path = rawPath.Length > 1 ? rawPath.TrimEnd('/') : rawPath;
                if (path.Equals("/mcp", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/mcp/", StringComparison.OrdinalIgnoreCase))
                {
                    if (context.Request.ContentLength > MaxMcpPayloadBytes)
                    {
                        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                        return;
                    }

                    var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                    if (bodySizeFeature is { IsReadOnly: false })
                        bodySizeFeature.MaxRequestBodySize = MaxMcpPayloadBytes;
                }
            }

            await next();
        });

    public static IEndpointConventionBuilder MapSunLogMcp(this IEndpointRouteBuilder endpoints)
        => endpoints.MapMcp("/mcp").RequireRateLimiting(SunLogServerExtensions.McpRateLimitPolicy);
}
