using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

/// <summary>
/// Base controller providing authenticated user resolution, shared query parsing, cookie helper, and RBAC responses.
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

    protected IActionResult ForbiddenJson(string message = "无权限执行该操作")
        => StatusCode(StatusCodes.Status403Forbidden, new { error = message });

    protected IActionResult UnauthorizedJson(string message)
        => StatusCode(StatusCodes.Status401Unauthorized, new { error = message });

    protected void AppendSessionCookie(string token)
    {
        Response.Cookies.Append(UserAuthService.CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.AddDays(7)
        });
    }

    protected static bool TryParseOptionalUtc(string? raw, out DateTimeOffset? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            parsed = dt;
            return true;
        }
        return false;
    }

    protected static bool TryParseOptionalEnum<TEnum>(string? raw, out TEnum? parsed) where TEnum : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, out _)) return false;
        if (Enum.TryParse<TEnum>(trimmed, true, out var val) && Enum.IsDefined(val))
        {
            parsed = val;
            return true;
        }
        return false;
    }
}
