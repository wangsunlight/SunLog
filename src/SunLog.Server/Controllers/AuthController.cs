using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;
using SunLog.Server.Extensions;
using SunLog.Server.Ingestion;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

[Route("api/auth")]
public sealed class AuthController(UserAuthService authService, ISunLogMetadataStore meta) : SunLogControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var user = await authService.ResolveRequestUserAsync(Request, meta, ct);
        UserProfile? profile = null;
        if (user is not null)
        {
            var hasMcp = await meta.GetUserMcpTokenByUserIdAsync(user.Id, ct) is not null;
            profile = user.ToProfile() with { HasMcpToken = hasMcp };
        }
        return Ok(new
        {
            authRequired = authService.IsAuthEnabled,
            authenticated = user is not null,
            usingDefaultPassword = user is not null && authService.IsUsingDefaultAdminPassword(user),
            user = profile
        });
    }

    [HttpGet("me")]
    public async Task<IActionResult> GetMe(CancellationToken ct)
    {
        var hasMcp = await meta.GetUserMcpTokenByUserIdAsync(CurrentUser.Id, ct) is not null;
        return Ok(CurrentUser.ToProfile() with { HasMcpToken = hasMcp });
    }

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
        var hasMcp = await meta.GetUserMcpTokenByUserIdAsync(user.Id, ct) is not null;

        return Ok(new
        {
            authenticated = true,
            token,
            usingDefaultPassword = authService.IsUsingDefaultAdminPassword(user),
            user = user.ToProfile() with { HasMcpToken = hasMcp }
        });
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        Response.Cookies.Delete(UserAuthService.CookieName, BuildSessionCookieOptions());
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

        var updated = dbUser with
        {
            PasswordHash = PasswordHasher.Hash(body.NewPassword),
            MustChangePassword = false
        };
        await meta.UpsertUserAsync(updated, ct);
        await RecordAuditAsync(meta, "auth.change_password", "user", updated.Id, null, $"账号「{updated.Username}」完成了密码修改", ct);

        // Refresh current session cookie with new security stamp while invalidating all prior tokens
        var newToken = authService.IssueToken(updated);
        AppendSessionCookie(newToken);
        var hasMcp = await meta.GetUserMcpTokenByUserIdAsync(updated.Id, ct) is not null;
        return Ok(new { ok = true, token = newToken, user = updated.ToProfile() with { HasMcpToken = hasMcp } });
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
                var rawBody = await ProtocolDecoders.ReadRequestBodyTextAsync(Request, 4096, ct);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    var body = JsonSerializer.Deserialize<CreateMcpTokenRequest>(rawBody, SunLogJson.Default);
                    requestedName = body?.Name;
                }
            }
            catch (PayloadTooLargeException)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "请求体过大" });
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
        await RecordAuditAsync(meta, "auth.mcp_token_rotate", "user", user.Id, null, $"账号「{user.Username}」生成/轮换了个人 MCP 凭证（{name}）", ct);
        return Ok(new { token = rawToken, credential = saved.ToSummary() });
    }

    [HttpDelete("mcp-token")]
    public async Task<IActionResult> RevokeMcpToken(CancellationToken ct)
    {
        await meta.DeleteUserMcpTokenByUserIdAsync(CurrentUser.Id, ct);
        await RecordAuditAsync(meta, "auth.mcp_token_revoke", "user", CurrentUser.Id, null, $"账号「{CurrentUser.Username}」吊销了个人 MCP 凭证", ct);
        return NoContent();
    }
}
