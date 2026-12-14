using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Server.Security;
using SunLog.Server.Services;

namespace SunLog.Server.Controllers;

/// <summary>
/// Base controller providing authenticated user resolution, shared query validation, cookie helper, audit logging, and RBAC responses.
/// </summary>
[ApiController]
public abstract class SunLogControllerBase : ControllerBase
{
    protected UserAccount CurrentUser => UserAuthService.GetRequiredUser(HttpContext);

    protected bool IsAdmin => UserAuthService.IsAdmin(CurrentUser);

    protected bool CanWriteIssues => UserAuthService.CanWriteIssues(CurrentUser);

    protected bool CanAccessProject(string projectId) => UserAuthService.CanAccessProject(CurrentUser, projectId);

    protected (bool Allowed, string? EffectiveProjectId, HashSet<string>? AllowedSet) ResolveProjectScope(string? requestedProjectId)
        => UserAuthService.ResolveProjectScope(CurrentUser, requestedProjectId);

    protected async Task RecordAuditAsync(
        ISunLogMetadataStore meta,
        string action,
        string targetType,
        string? targetId,
        string? projectId,
        string summary,
        CancellationToken ct)
    {
        try
        {
            var actor = HttpContext.Items.TryGetValue(UserAuthService.HttpContextUserKey, out var u) && u is UserAccount acc
                ? acc
                : null;
            await meta.RecordAuditLogAsync(new AuditLogRecord
            {
                ActorUserId = actor?.Id,
                ActorUsername = actor?.Username ?? "system",
                Action = action,
                TargetType = targetType,
                TargetId = targetId,
                ProjectId = projectId,
                Summary = summary,
                ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
        }
        catch
        {
            // Never allow audit logging failure to fail primary user action
        }
    }

    protected IActionResult ForbiddenJson(string message = "无权限执行该操作")
        => StatusCode(StatusCodes.Status403Forbidden, new { error = message });

    protected IActionResult UnauthorizedJson(string message)
        => StatusCode(StatusCodes.Status401Unauthorized, new { error = message });

    protected IActionResult? ValidatePagination(int? page, int? pageSize, int maxPageSize = 100)
    {
        if (page.HasValue && page.Value < 1)
            return BadRequest(new { error = "页码 page 必须为大于等于 1 的整数" });
        if (pageSize.HasValue && (pageSize.Value < 1 || pageSize.Value > maxPageSize))
            return BadRequest(new { error = $"每页数量 pageSize 必须在 1~{maxPageSize} 之间" });
        return null;
    }

    protected IActionResult? ValidateHours(int? hours)
        => hours.HasValue && (hours.Value < 1 || hours.Value > 720)
            ? BadRequest(new { error = "统计窗口 hours 必须在 1~720 之间" })
            : null;

    protected CookieOptions BuildSessionCookieOptions(DateTimeOffset? expires = null) => new()
    {
        HttpOnly = true,
        Secure = Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        Expires = expires
    };

    protected void AppendSessionCookie(string token)
        => Response.Cookies.Append(UserAuthService.CookieName, token, BuildSessionCookieOptions(DateTimeOffset.UtcNow.AddDays(7)));

    protected static bool TryParseOptionalUtc(string? raw, out DateTimeOffset? parsed)
        => QueryParsing.TryParseOptionalUtc(raw, out parsed);

    protected static bool TryParseOptionalEnum<TEnum>(string? raw, out TEnum? parsed) where TEnum : struct, Enum
        => QueryParsing.TryParseOptionalEnum(raw, out parsed);
}
