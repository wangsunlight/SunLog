using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;
using SunLog.Server.Extensions;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

[Route("api/auth")]
public sealed class AuthController(UserAuthService authService, ISunLogMetadataStore meta) : SunLogControllerBase
{
    private static (string PasswordHash, bool IsDefault)? _defaultAdminPwdCache;

    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var user = await authService.ResolveRequestUserAsync(Request, meta, ct);
        return Ok(new
        {
            authRequired = authService.IsAuthEnabled,
            authenticated = user is not null,
            usingDefaultPassword = user is not null && IsUsingDefaultAdminPassword(user),
            user = user?.ToProfile()
        });
    }

    [HttpGet("me")]
    public IActionResult GetMe() => Ok(CurrentUser.ToProfile());

    [HttpPost("login")]
    [EnableRateLimiting(SunLogServerExtensions.LoginRateLimitPolicy)]
    public async Task<IActionResult> Login([FromBody] LoginRequest? body, CancellationToken ct)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
            return BadRequest(new { error = "请输入用户名和密码" });
        if (body.Password.Length > 128)
            return UnauthorizedJson("用户名或密码错误");

        var user = await meta.GetUserByUsernameAsync(body.Username.Trim(), ct);
        if (user is null)
        {
            PasswordHasher.VerifyDummy(body.Password);
            return UnauthorizedJson("用户名或密码错误");
        }

        if (!PasswordHasher.Verify(body.Password, user.PasswordHash))
            return UnauthorizedJson("用户名或密码错误");

        if (!user.Enabled)
            return ForbiddenJson("该账号已被管理员禁用");

        var now = DateTimeOffset.UtcNow;
        await meta.UpdateUserLastLoginAsync(user.Id, now, ct);
        user = user with { LastLoginAt = now };

        var token = authService.IssueToken(user);
        AppendSessionCookie(token);

        return Ok(new
        {
            authenticated = true,
            token,
            usingDefaultPassword = IsUsingDefaultAdminPassword(user),
            user = user.ToProfile()
        });
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        Response.Cookies.Delete(UserAuthService.CookieName, new CookieOptions { Path = "/" });
        return Ok(new { authenticated = false });
    }

    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest? body, CancellationToken ct)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.NewPassword) || body.NewPassword.Length is < 6 or > 128)
            return BadRequest(new { error = "新密码长度需在 6 ~ 128 位之间" });
        if (string.IsNullOrEmpty(body.OldPassword) || body.OldPassword.Length > 128)
            return BadRequest(new { error = "当前密码不正确" });

        var dbUser = await meta.GetUserByIdAsync(CurrentUser.Id, ct);
        if (dbUser is null) return NotFound();

        if (!PasswordHasher.Verify(body.OldPassword, dbUser.PasswordHash))
            return BadRequest(new { error = "当前密码不正确" });

        var updated = dbUser with { PasswordHash = PasswordHasher.Hash(body.NewPassword) };
        await meta.UpsertUserAsync(updated, ct);

        // Refresh current session cookie with new security stamp while invalidating all prior tokens
        var newToken = authService.IssueToken(updated);
        AppendSessionCookie(newToken);
        return Ok(new { ok = true, token = newToken });
    }

    [HttpGet("mcp-token")]
    public async Task<IActionResult> GetMcpToken(CancellationToken ct)
    {
        var existing = await meta.GetUserMcpTokenByUserIdAsync(CurrentUser.Id, ct);
        return Ok(existing is null ? UserMcpTokenSummary.Empty : existing.ToSummary());
    }

    [HttpPost("mcp-token")]
    public async Task<IActionResult> CreateOrRotateMcpToken(CancellationToken ct)
    {
        string? requestedName = null;
        if (Request.ContentLength is > 0 || Request.Headers.TransferEncoding.Count > 0)
        {
            try
            {
                var body = await JsonSerializer.DeserializeAsync<CreateMcpTokenRequest>(Request.Body, SunLogJson.Default, ct);
                requestedName = body?.Name;
            }
            catch (JsonException)
            {
                return BadRequest(new { error = "无效的请求体格式" });
            }
        }

        var user = CurrentUser;
        var name = string.IsNullOrWhiteSpace(requestedName) ? $"{user.Username} 的 MCP 凭证" : requestedName.Trim();
        if (name.Length > 64) name = name[..64];

        var rawToken = UserAuthService.GenerateMcpToken();
        var record = new UserMcpToken
        {
            UserId = user.Id,
            Name = name,
            TokenHash = UserAuthService.HashMcpToken(rawToken),
            TokenPrefix = UserAuthService.BuildMcpTokenPrefix(rawToken),
            CreatedAt = DateTimeOffset.UtcNow,
            LastUsedAt = null
        };

        var saved = await meta.UpsertUserMcpTokenAsync(record, ct);
        return Ok(new { token = rawToken, credential = saved.ToSummary() });
    }

    [HttpDelete("mcp-token")]
    public async Task<IActionResult> RevokeMcpToken(CancellationToken ct)
    {
        await meta.DeleteUserMcpTokenByUserIdAsync(CurrentUser.Id, ct);
        return NoContent();
    }

    private bool IsUsingDefaultAdminPassword(UserAccount user)
    {
        if (!authService.IsAuthEnabled || !string.Equals(user.Username, "admin", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrEmpty(user.PasswordHash))
            return false;

        var cached = _defaultAdminPwdCache;
        if (cached.HasValue && string.Equals(cached.Value.PasswordHash, user.PasswordHash, StringComparison.Ordinal))
            return cached.Value.IsDefault;

        var isDefault = PasswordHasher.Verify("admin123", user.PasswordHash);
        _defaultAdminPwdCache = (user.PasswordHash, isDefault);
        return isDefault;
    }

    private void AppendSessionCookie(string token)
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
}
