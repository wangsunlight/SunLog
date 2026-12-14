using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Security;

namespace SunLog.Storage.Common;

public abstract partial class DapperRelationalStore
{
    public async Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var users = (await db.QueryAsync<UserAccount>(Command("SELECT * FROM sunlog_users ORDER BY created_at", ct))).AsList();
        var byId = users.ToDictionary(u => u.Id);
        var links = await db.QueryAsync<(string UserId, string ProjectId)>(
            Command("SELECT user_id, project_id FROM sunlog_user_projects", ct));
        foreach (var link in links)
            if (byId.TryGetValue(link.UserId, out var user)) user.ProjectIds.Add(link.ProjectId);
        return users;
    }

    public Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default)
        => FindUserAsync("id = @value", userId, ct);

    public Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default)
        => FindUserAsync("LOWER(username) = LOWER(@value)", username.Trim(), ct);

    private async Task<UserAccount?> FindUserAsync(string predicate, string value, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var user = await db.QueryFirstOrDefaultAsync<UserAccount>(Command(
            $"SELECT * FROM sunlog_users WHERE {predicate} LIMIT 1", ct, new { value }));
        if (user is null) return null;
        var projects = await db.QueryAsync<string>(Command(
            "SELECT project_id FROM sunlog_user_projects WHERE user_id = @Id", ct, new { user.Id }));
        return user with { ProjectIds = projects.AsList() };
    }

    public Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default)
        => InTransactionAsync(async (db, tx) =>
        {
            var username = user.Username.Trim();
            var sql = $"""
                INSERT INTO sunlog_users (id, username, display_name, email, password_hash, role, enabled, must_change_password, created_at, last_login_at)
                VALUES (@Id, @username, @displayName, @Email, @PasswordHash, @Role, @Enabled, @MustChangePassword, @created, @lastLogin)
                {OnConflict("id", "username", "display_name", "email", "password_hash", "role", "enabled", "must_change_password")}
                """;
            await db.ExecuteAsync(Command(sql, ct, new
            {
                user.Id, username, displayName = string.IsNullOrWhiteSpace(user.DisplayName) ? username : user.DisplayName.Trim(),
                user.Email, user.PasswordHash, user.Role, user.Enabled, user.MustChangePassword, created = Time(user.CreatedAt), lastLogin = Time(user.LastLoginAt)
            }, tx));
            await db.ExecuteAsync(Command("DELETE FROM sunlog_user_projects WHERE user_id = @Id", ct, new { user.Id }, tx));
            var links = user.ProjectIds.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(projectId => new { user.Id, projectId });
            await db.ExecuteAsync(Command(
                "INSERT INTO sunlog_user_projects (user_id, project_id) VALUES (@Id, @projectId)", ct, links, tx));
            return user;
        }, ct);

    public Task DeleteUserAsync(string userId, CancellationToken ct = default)
        => InTransactionAsync(async (db, tx) =>
        {
            var args = new { userId };
            await db.ExecuteAsync(Command("DELETE FROM sunlog_saved_views WHERE user_id = @userId", ct, args, tx));
            await db.ExecuteAsync(Command("DELETE FROM sunlog_mcp_tokens WHERE user_id = @userId", ct, args, tx));
            await db.ExecuteAsync(Command("DELETE FROM sunlog_user_projects WHERE user_id = @userId", ct, args, tx));
            return await db.ExecuteAsync(Command("DELETE FROM sunlog_users WHERE id = @userId", ct, args, tx));
        }, ct);

    public Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default)
        => ExecuteWriteAsync("UPDATE sunlog_users SET last_login_at = @at WHERE id = @userId",
            new { userId, at = Time(at) }, ct);

    public async Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            "SELECT * FROM sunlog_mcp_tokens WHERE user_id = @userId LIMIT 1", ct, new { userId }));
    }

    public async Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            "SELECT * FROM sunlog_mcp_tokens WHERE token_hash = @tokenHash LIMIT 1", ct, new { tokenHash }));
    }

    public async Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ids = await db.QueryAsync<string>(Command("SELECT user_id FROM sunlog_mcp_tokens", ct));
        return ids.ToHashSet(StringComparer.Ordinal);
    }

    public Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default)
        => InTransactionAsync(async (db, tx) =>
        {
            await db.ExecuteAsync(Command(
                "DELETE FROM sunlog_mcp_tokens WHERE user_id = @UserId", ct, new { token.UserId }, tx));
            await db.ExecuteAsync(Command(
                """
                INSERT INTO sunlog_mcp_tokens (id, user_id, name, token_hash, token_prefix, created_at, last_used_at)
                VALUES (@Id, @UserId, @Name, @TokenHash, @TokenPrefix, @created, @lastUsed)
                """,
                ct,
                new
                {
                    token.Id,
                    token.UserId,
                    Name = string.IsNullOrWhiteSpace(token.Name) ? "个人 MCP 凭证" : token.Name.Trim(),
                    token.TokenHash,
                    token.TokenPrefix,
                    created = Time(token.CreatedAt),
                    lastUsed = Time(token.LastUsedAt)
                },
                tx));
            return token;
        }, ct);

    public Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
        => ExecuteWriteAsync("DELETE FROM sunlog_mcp_tokens WHERE user_id = @userId", new { userId }, ct);

    public Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default)
        => ExecuteWriteAsync("UPDATE sunlog_mcp_tokens SET last_used_at = @at WHERE id = @tokenId",
            new { tokenId, at = Time(at) }, ct);

    public async Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default)
    {
        await using (var db = await OpenAsync(ct))
        {
            if (await db.ExecuteScalarAsync<int>(Command("SELECT 1 FROM sunlog_users LIMIT 1", ct)) == 1) return;
        }
        await UpsertUserAsync(new UserAccount
        {
            Id = "usr-admin", Username = "admin", DisplayName = "系统管理员", Email = "admin@sunlog.local",
            PasswordHash = PasswordHasher.Hash(string.IsNullOrWhiteSpace(initialPassword) ? "admin123" : initialPassword),
            Role = UserRole.Admin, Enabled = true
        }, ct);
    }
}
