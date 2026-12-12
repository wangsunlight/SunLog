using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

/// <summary>
/// Base controller providing authenticated user resolution and consistent RBAC JSON responses.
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
}
