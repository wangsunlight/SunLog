using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;
using SunLog.Server.Security;

namespace SunLog.Server.Controllers;

[Route("api/users")]
public sealed partial class UsersController(ISunLogMetadataStore meta, UserAuthService authService) : SunLogControllerBase
{
    [GeneratedRegex("^[a-zA-Z0-9._-]{2,64}$", RegexOptions.Compiled)]
    private static partial Regex UsernameRegex();

    [HttpGet]
    public async Task<IActionResult> ListUsers(CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        var users = await meta.GetUsersAsync(ct);
        var mcpUserIds = await meta.GetUserIdsWithMcpTokenAsync(ct);
        return Ok(users.Select(u => u.ToProfile() with { HasMcpToken = mcpUserIds.Contains(u.Id) }).ToList());
    }

    [HttpPost]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (req is null) return BadRequest(new { error = "无效的用户请求体" });

        var username = (req.Username ?? string.Empty).Trim();
        if (!UsernameRegex().IsMatch(username))
            return BadRequest(new { error = "用户名需为 2~64 位字母、数字或 . _ - 字符" });
        if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length is < 6 or > 128)
            return BadRequest(new { error = "初始密码长度需在 6 ~ 128 位之间" });
        if (!Enum.IsDefined(req.Role))
            return BadRequest(new { error = "无效的系统角色" });

        var (displayName, email, profileErr) = ValidateProfileFields(req.DisplayName, req.Email, username);
        if (profileErr is not null)
            return BadRequest(new { error = profileErr });

        var duplicate = await meta.GetUserByUsernameAsync(username, ct);
        if (duplicate is not null)
            return Conflict(new { error = $"用户名「{username}」已存在" });

        var (validProjects, projectError) = await NormalizeProjectIdsAsync(req.Role, req.ProjectIds, ct);
        if (projectError is not null)
            return BadRequest(new { error = projectError });

        var account = new UserAccount
        {
            Id = $"usr-{Guid.NewGuid():N}"[..12],
            Username = username,
            DisplayName = displayName,
            Email = email,
            PasswordHash = PasswordHasher.Hash(req.Password),
            Role = req.Role,
            Enabled = req.Enabled ?? true,
            MustChangePassword = req.MustChangePassword ?? false,
            ProjectIds = validProjects,
            CreatedAt = DateTimeOffset.UtcNow
        };

        try
        {
            await meta.UpsertUserAsync(account, ct);
        }
        catch (Exception ex) when (ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
                                || ex.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { error = $"用户名「{username}」已存在" });
        }
        await RecordAuditAsync(meta, "user.create", "user", account.Id, null, $"创建账号「{account.Username}」（角色：{account.Role}，首次改密：{account.MustChangePassword}）", ct);
        return Created($"/api/users/{account.Id}", account.ToProfile());
    }

    [HttpPatch("{id}")]
    public async Task<IActionResult> UpdateUser(string id, [FromBody] UpdateUserRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();
        if (req is null) return BadRequest(new { error = "无效的用户更新请求" });

        var existing = await meta.GetUserByIdAsync(id, ct);
        if (existing is null) return NotFound();

        if (req.Role.HasValue && !Enum.IsDefined(req.Role.Value))
            return BadRequest(new { error = "无效的系统角色" });

        var nextRole = req.Role ?? existing.Role;
        var nextEnabled = req.Enabled ?? existing.Enabled;

        // Prevent disabling or demoting the last active administrator
        if (existing.Role == UserRole.Admin && (nextRole != UserRole.Admin || !nextEnabled))
        {
            var allUsers = await meta.GetUsersAsync(ct);
            var activeAdmins = allUsers.Count(u => u.Role == UserRole.Admin && u.Enabled && u.Id != existing.Id);
            if (activeAdmins == 0)
                return BadRequest(new { error = "系统至少需要保留一名启用状态的超级管理员" });
        }

        var (displayName, email, profileErr) = ValidateProfileFields(req.DisplayName, req.Email ?? existing.Email, existing.DisplayName);
        if (profileErr is not null)
            return BadRequest(new { error = profileErr });

        List<string> nextProjects;
        if (nextRole == UserRole.Admin)
        {
            nextProjects = [];
        }
        else if (req.ProjectIds is not null)
        {
            var (validProjects, projectError) = await NormalizeProjectIdsAsync(nextRole, req.ProjectIds, ct);
            if (projectError is not null)
                return BadRequest(new { error = projectError });
            nextProjects = validProjects;
        }
        else
        {
            nextProjects = existing.ProjectIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        var updated = existing with
        {
            DisplayName = displayName,
            Email = email,
            Role = nextRole,
            Enabled = nextEnabled,
            MustChangePassword = req.MustChangePassword ?? existing.MustChangePassword,
            ProjectIds = nextProjects
        };

        await meta.UpsertUserAsync(updated, ct);
        await RecordAuditAsync(meta, "user.update", "user", updated.Id, null, $"更新账号「{updated.Username}」（角色：{updated.Role}，启用：{updated.Enabled}）", ct);
        var hasMcp = await meta.GetUserMcpTokenByUserIdAsync(updated.Id, ct) is not null;
        return Ok(updated.ToProfile() with { HasMcpToken = hasMcp });
    }

    [HttpPost("{id}/reset-password")]
    public async Task<IActionResult> ResetPassword(string id, [FromBody] ResetPasswordRequest? req, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        if (req is null || string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length is < 6 or > 128)
            return BadRequest(new { error = "新密码长度需在 6 ~ 128 位之间" });

        var existing = await meta.GetUserByIdAsync(id, ct);
        if (existing is null) return NotFound();

        var isSelf = string.Equals(CurrentUser.Id, existing.Id, StringComparison.OrdinalIgnoreCase);
        var requireChange = req.MustChangePassword ?? !isSelf;
        var updated = existing with
        {
            PasswordHash = PasswordHasher.Hash(req.NewPassword),
            MustChangePassword = requireChange
        };
        await meta.UpsertUserAsync(updated, ct);
        await RecordAuditAsync(meta, "user.reset_password", "user", updated.Id, null, $"重置了账号「{updated.Username}」的登录密码（强制改密：{requireChange}）", ct);

        // If admin reset their own password, refresh their session cookie so they are not immediately logged out
        if (isSelf)
        {
            var freshToken = authService.IssueToken(updated);
            AppendSessionCookie(freshToken);
            return Ok(new { ok = true, token = freshToken });
        }

        return Ok(new { ok = true, mustChangePassword = requireChange });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteUser(string id, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        if (string.Equals(CurrentUser.Id, id, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "不能删除当前登录账号" });

        var existing = await meta.GetUserByIdAsync(id, ct);
        if (existing is null) return NotFound();

        if (existing.Role == UserRole.Admin)
        {
            var allUsers = await meta.GetUsersAsync(ct);
            if (allUsers.Count(u => u.Role == UserRole.Admin && u.Enabled && u.Id != existing.Id) == 0)
                return BadRequest(new { error = "不能删除最后一名系统管理员" });
        }

        await meta.DeleteUserAsync(id, ct);
        await RecordAuditAsync(meta, "user.delete", "user", existing.Id, null, $"删除账号「{existing.Username}」", ct);
        return NoContent();
    }

    [HttpDelete("{id}/mcp-token")]
    public async Task<IActionResult> RevokeUserMcpToken(string id, CancellationToken ct)
    {
        if (!IsAdmin) return ForbiddenJson();

        var target = await meta.GetUserByIdAsync(id, ct);
        if (target is null) return NotFound(new { error = "目标用户不存在" });

        await meta.DeleteUserMcpTokenByUserIdAsync(id, ct);
        await RecordAuditAsync(meta, "user.revoke_mcp_token", "user", target.Id, null, $"吊销了用户「{target.Username}」的个人 MCP 凭证", ct);
        return NoContent();
    }

    private static (string DisplayName, string? Email, string? Error) ValidateProfileFields(
        string? rawDisplayName,
        string? rawEmail,
        string fallbackDisplayName)
    {
        var displayName = string.IsNullOrWhiteSpace(rawDisplayName) ? fallbackDisplayName : rawDisplayName.Trim();
        if (displayName.Length > 128)
            return (displayName, null, "显示名称不能超过 128 个字符");

        var email = string.IsNullOrWhiteSpace(rawEmail) ? null : rawEmail.Trim();
        if (email is { Length: > 256 })
            return (displayName, null, "邮箱地址不能超过 256 个字符");

        return (displayName, email, null);
    }

    private async Task<(List<string> ProjectIds, string? Error)> NormalizeProjectIdsAsync(
        UserRole role,
        List<string>? requested,
        CancellationToken ct)
    {
        if (role == UserRole.Admin || requested is null || requested.Count == 0)
            return ([], null);

        var allProjects = await meta.GetProjectsAsync(ct);
        var canonicalById = allProjects.ToDictionary(p => p.Id, p => p.Id, StringComparer.OrdinalIgnoreCase);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (!canonicalById.TryGetValue(trimmed, out var canonicalId))
                return ([], $"指定的授权项目「{trimmed}」不存在");
            if (seen.Add(canonicalId))
                result.Add(canonicalId);
        }

        return (result, null);
    }
}
