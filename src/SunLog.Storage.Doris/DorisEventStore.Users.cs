using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Storage.Common;
using SunLog.Storage.Doris.Rows;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
    private const string UserSelectCols =
        "id AS Id, username AS Username, display_name AS DisplayName, email AS Email, password_hash AS PasswordHash, " +
        "role AS Role, CAST(enabled AS INT) AS Enabled, CAST(must_change_password AS INT) AS MustChangePassword, " +
        "project_ids_json AS ProjectIdsJson, created_at AS CreatedAt, last_login_at AS LastLoginAt";

    public async Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await LoadAllUsersInternalAsync(db, ct);
    }

    private async Task<List<UserAccount>> LoadAllUsersInternalAsync(DbConnection db, CancellationToken ct)
    {
        var rows = await db.QueryAsync<DorisUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {Tbl("sunlog_users")} ORDER BY created_at", ct));
        return rows.Select(r => r.ToUserAccount()).ToList();
    }

    public async Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<DorisUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {Tbl("sunlog_users")} WHERE id = @userId LIMIT 1", ct, new { userId }));
        return row?.ToUserAccount();
    }

    public async Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<DorisUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {Tbl("sunlog_users")} WHERE LOWER(username) = LOWER(@value) LIMIT 1",
            ct, new { value = username.Trim() }));
        return row?.ToUserAccount();
    }

    public async Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await SaveUserInternalAsync(db, user, ct);
    }

    private async Task<UserAccount> SaveUserInternalAsync(DbConnection db, UserAccount user, CancellationToken ct)
    {
        var username = StorageHelpers.Truncate(user.Username.Trim(), 64)!;
        var displayName = StorageHelpers.Truncate(string.IsNullOrWhiteSpace(user.DisplayName) ? username : user.DisplayName.Trim(), 128)!;
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_users")} (
                id, username, display_name, email, password_hash, role, enabled, must_change_password, project_ids_json, created_at, last_login_at)
            VALUES (
                @Id, @username, @displayName, @Email, @PasswordHash, @Role, @Enabled, @MustChangePassword, @projectIdsJson, @created, @lastLogin)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(user.Id, 64)!,
            username,
            displayName,
            Email = StorageHelpers.Truncate(user.Email, 256),
            PasswordHash = StorageHelpers.Truncate(user.PasswordHash, 256)!,
            Role = (int)user.Role,
            Enabled = user.Enabled ? 1 : 0,
            MustChangePassword = user.MustChangePassword ? 1 : 0,
            projectIdsJson = SerializeProjectIds(user.ProjectIds),
            created = FormatDorisUtc(user.CreatedAt),
            lastLogin = FormatDorisUtc(user.LastLoginAt)
        }));
        return user;
    }

    public async Task DeleteUserAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var args = new { userId };
        var viewIds = (await db.QueryAsync<string>(Command(
            $"SELECT id FROM {Tbl("sunlog_saved_views")} WHERE user_id = @userId", ct, args))).AsList();
        await DeleteByKeysChunkedAsync(db, "sunlog_saved_views", "id", viewIds, ct);
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_mcp_tokens")} WHERE user_id = @userId", ct, args));
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_users")} WHERE id = @userId", ct, args));
    }

    public async Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_users")} SET last_login_at = @at WHERE id = @userId",
            ct, new { userId, at = FormatDorisUtc(at) }));
    }

    public async Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default)
    {
        await using (var db = await OpenAsync(ct))
        {
            if (await db.ExecuteScalarAsync<long>(Command($"SELECT COUNT(*) FROM {Tbl("sunlog_users")}", ct)) > 0)
                return;
        }
        await UpsertUserAsync(new UserAccount
        {
            Id = "usr-admin",
            Username = "admin",
            DisplayName = "系统管理员",
            Email = "admin@sunlog.local",
            PasswordHash = PasswordHasher.Hash(string.IsNullOrWhiteSpace(initialPassword) ? "admin123" : initialPassword),
            Role = UserRole.Admin,
            Enabled = true
        }, ct);
    }

    public async Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            $"SELECT id, user_id, name, token_hash, token_prefix, created_at, last_used_at FROM {Tbl("sunlog_mcp_tokens")} WHERE user_id = @userId LIMIT 1",
            ct, new { userId }));
    }

    public async Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            $"SELECT id, user_id, name, token_hash, token_prefix, created_at, last_used_at FROM {Tbl("sunlog_mcp_tokens")} WHERE token_hash = @tokenHash LIMIT 1",
            ct, new { tokenHash }));
    }

    public async Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ids = await db.QueryAsync<string>(Command($"SELECT user_id FROM {Tbl("sunlog_mcp_tokens")}", ct));
        return ids.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_mcp_tokens")} (user_id, id, name, token_hash, token_prefix, created_at, last_used_at)
            VALUES (@UserId, @Id, @Name, @TokenHash, @TokenPrefix, @created, @lastUsed)
            """, ct, new
        {
            UserId = StorageHelpers.Truncate(token.UserId, 64)!,
            Id = StorageHelpers.Truncate(token.Id, 64)!,
            Name = StorageHelpers.Truncate(string.IsNullOrWhiteSpace(token.Name) ? "个人 MCP 凭证" : token.Name.Trim(), 128)!,
            TokenHash = StorageHelpers.Truncate(token.TokenHash, 128)!,
            TokenPrefix = StorageHelpers.Truncate(token.TokenPrefix, 64)!,
            created = FormatDorisUtc(token.CreatedAt),
            lastUsed = FormatDorisUtc(token.LastUsedAt)
        }));
        return token;
    }

    public async Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_mcp_tokens")} WHERE user_id = @userId", ct, new { userId }));
    }

    public async Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_mcp_tokens")} SET last_used_at = @at WHERE id = @tokenId",
            ct, new { tokenId, at = FormatDorisUtc(at) }));
    }
}
