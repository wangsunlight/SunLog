using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Storage.ClickHouse.Rows;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    private const string UserSelectCols =
        "id AS Id, username AS Username, display_name AS DisplayName, nullIf(email, '') AS Email, " +
        "password_hash AS PasswordHash, role AS Role, enabled AS Enabled, must_change_password AS MustChangePassword, " +
        "project_ids_json AS ProjectIdsJson, created_at_ms AS CreatedAt, nullIf(last_login_at_ms, 0) AS LastLoginAt";

    private static readonly string[] UserWriteCols =
    [
        "id", "username", "display_name", "email", "password_hash", "role", "enabled",
        "must_change_password", "project_ids_json", "created_at_ms", "last_login_at_ms", "ver", "is_deleted"
    ];

    private const string McpTokenSelectCols =
        "id, user_id, name, token_hash, token_prefix, created_at_ms AS created_at, nullIf(last_used_at_ms, 0) AS last_used_at";

    private static readonly string[] McpTokenWriteCols =
        ["user_id", "id", "name", "token_hash", "token_prefix", "created_at_ms", "last_used_at_ms", "ver", "is_deleted"];

    private Task WriteUserRowsAsync(DbConnection db, IReadOnlyList<UserAccount> users, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = users.Select(u =>
        {
            var username = u.Username.Trim();
            var displayName = string.IsNullOrWhiteSpace(u.DisplayName) ? username : u.DisplayName.Trim();
            return new object[]
            {
                u.Id, username, displayName, u.Email ?? string.Empty, u.PasswordHash,
                (int)u.Role, (byte)(u.Enabled ? 1 : 0), (byte)(u.MustChangePassword ? 1 : 0),
                SerializeProjectIds(u.ProjectIds),
                u.CreatedAt.ToUnixTimeMilliseconds(), u.LastLoginAt?.ToUnixTimeMilliseconds() ?? 0L,
                ver, del
            };
        }).ToList();
        return BulkInsertAsync(db, "sunlog_users", UserWriteCols, rows, ct);
    }

    public async Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await LoadAllUsersInternalAsync(db, ct);
    }

    private async Task<List<UserAccount>> LoadAllUsersInternalAsync(DbConnection db, CancellationToken ct)
    {
        var rows = await db.QueryAsync<ChUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {TblFinal("sunlog_users")} WHERE is_deleted = 0 ORDER BY created_at_ms", ct));
        return rows.Select(r => r.ToUserAccount()).ToList();
    }

    public async Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("userId", userId)}");
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<ChUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {TblFinal("sunlog_users")}{f.Where} LIMIT 1", ct, f.Parameters));
        return row?.ToUserAccount();
    }

    public async Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"lowerUTF8(username) = lowerUTF8({f.Bind("v", username.Trim())})");
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<ChUserRow>(Command(
            $"SELECT {UserSelectCols} FROM {TblFinal("sunlog_users")}{f.Where} LIMIT 1", ct, f.Parameters));
        return row?.ToUserAccount();
    }

    public async Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteUserRowsAsync(db, [user], isDeleted: false, ct);
        return user;
    }

    public async Task DeleteUserAsync(string userId, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);

            var vf = new SqlFilter(clickHouse: true);
            vf.Add("is_deleted = 0");
            vf.Add($"user_id = {vf.Bind("uid", userId)}");
            var views = (await db.QueryAsync<ChSavedViewRow>(Command(
                $"SELECT {SavedViewSelectCols} FROM {TblFinal("sunlog_saved_views")}{vf.Where}", ct, vf.Parameters)))
                .Select(r => r.ToSavedView()).ToList();
            if (views.Count > 0)
                await WriteSavedViewRowsAsync(db, views, isDeleted: true, ct);

            var token = await GetUserMcpTokenByUserIdAsync(userId, ct);
            if (token is not null)
                await WriteMcpTokenRowAsync(db, token, isDeleted: true, ct);

            var user = await GetUserByIdAsync(userId, ct);
            if (user is not null)
                await WriteUserRowsAsync(db, [user], isDeleted: true, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var existing = await GetUserByIdAsync(userId, ct);
            if (existing is null) return;
            await using var db = await OpenAsync(ct);
            await WriteUserRowsAsync(db, [existing with { LastLoginAt = at }], isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default)
    {
        await using (var db = await OpenAsync(ct))
        {
            var count = await db.ExecuteScalarAsync<long>(Command(
                $"SELECT count() FROM {TblFinal("sunlog_users")} WHERE is_deleted = 0", ct));
            if (count > 0) return;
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

    private Task WriteMcpTokenRowAsync(DbConnection db, UserMcpToken token, bool isDeleted, CancellationToken ct)
        => BulkInsertAsync(db, "sunlog_mcp_tokens", McpTokenWriteCols,
        [
            [
                token.UserId, token.Id,
                string.IsNullOrWhiteSpace(token.Name) ? "个人 MCP 凭证" : token.Name.Trim(),
                token.TokenHash, token.TokenPrefix,
                token.CreatedAt.ToUnixTimeMilliseconds(), token.LastUsedAt?.ToUnixTimeMilliseconds() ?? 0L,
                NextMonotonicVersion(), (byte)(isDeleted ? 1 : 0)
            ]
        ], ct);

    public async Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"user_id = {f.Bind("userId", userId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            $"SELECT {McpTokenSelectCols} FROM {TblFinal("sunlog_mcp_tokens")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"token_hash = {f.Bind("tokenHash", tokenHash)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
            $"SELECT {McpTokenSelectCols} FROM {TblFinal("sunlog_mcp_tokens")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var ids = await db.QueryAsync<string>(Command(
            $"SELECT user_id FROM {TblFinal("sunlog_mcp_tokens")} WHERE is_deleted = 0", ct));
        return ids.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteMcpTokenRowAsync(db, token, isDeleted: false, ct);
        return token;
    }

    public async Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default)
    {
        var existing = await GetUserMcpTokenByUserIdAsync(userId, ct);
        if (existing is null) return;
        await using var db = await OpenAsync(ct);
        await WriteMcpTokenRowAsync(db, existing, isDeleted: true, ct);
    }

    public async Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var f = new SqlFilter(clickHouse: true);
            f.Add("is_deleted = 0");
            f.Add($"id = {f.Bind("tokenId", tokenId)}");
            await using var db = await OpenAsync(ct);
            var existing = await db.QueryFirstOrDefaultAsync<UserMcpToken>(Command(
                $"SELECT {McpTokenSelectCols} FROM {TblFinal("sunlog_mcp_tokens")}{f.Where} LIMIT 1", ct, f.Parameters));
            if (existing is null) return;
            await WriteMcpTokenRowAsync(db, existing with { LastUsedAt = at }, isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }
}
