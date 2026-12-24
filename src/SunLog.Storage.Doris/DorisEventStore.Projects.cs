using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.Common;
using SunLog.Storage.Doris.Rows;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
    private static readonly string[] IdKeyedProjectTables =
        ["sunlog_issue_activities", "sunlog_saved_views", "sunlog_alert_rules"];

    private static readonly string[] ProjectKeyedTables =
        ["sunlog_stack_events", "sunlog_issue_stacks", "sunlog_alert_deliveries", "sunlog_events"];

    private const string SavedViewSelectCols =
        "id AS Id, user_id AS UserId, project_id AS ProjectId, name AS Name, query_json AS QueryJson, " +
        "CAST(is_shared AS INT) AS IsShared, created_at AS CreatedAt";

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<ProjectInfo>(Command(
            $"SELECT id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at FROM {Tbl("sunlog_projects")} ORDER BY created_at", ct))).AsList();
    }

    public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
        => FindProjectAsync("id", projectId, ct);

    public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
        => FindProjectAsync("api_key", apiKey, ct);

    private async Task<ProjectInfo?> FindProjectAsync(string column, string value, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<ProjectInfo>(Command(
            $"SELECT id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at FROM {Tbl("sunlog_projects")} WHERE {column} = @value LIMIT 1",
            ct, new { value }));
    }

    public async Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await SaveProjectInternalAsync(db, project, ct);
    }

    private async Task<ProjectInfo> SaveProjectInternalAsync(DbConnection db, ProjectInfo project, CancellationToken ct)
    {
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_projects")} (id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at)
            VALUES (@Id, @Name, @Slug, @Platform, @ApiKey, @RetentionDays, @DailyEventQuota, @CreatedAt)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(project.Id, 64)!,
            Name = StorageHelpers.Truncate(project.Name, 128)!,
            Slug = StorageHelpers.Truncate(project.Slug, 128)!,
            Platform = StorageHelpers.Truncate(project.Platform, 32)!,
            ApiKey = StorageHelpers.Truncate(project.ApiKey, 128)!,
            project.RetentionDays,
            project.DailyEventQuota,
            CreatedAt = FormatDorisUtc(project.CreatedAt)
        }));
        return project;
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);

            // Clean up per-project alert cooldown settings via explicit key delete (Doris DELETE does not support LIKE)
            var cdKeys = (await db.QueryAsync<string>(Command(
                $"SELECT setting_key FROM {Tbl("sunlog_settings")} WHERE setting_key LIKE @pattern",
                ct, new { pattern = $"alert_cd:%:{EscapeLike(projectId)}:%" }))).AsList();
            await DeleteByKeysChunkedAsync(db, "sunlog_settings", "setting_key", cdKeys, ct);

            // Remove projectId from users' project_ids_json
            var users = await LoadAllUsersInternalAsync(db, ct);
            foreach (var user in users)
            {
                if (user.ProjectIds.RemoveAll(p => string.Equals(p, projectId, StringComparison.OrdinalIgnoreCase)) > 0)
                    await SaveUserInternalAsync(db, user, ct);
            }

            // Clean up stack users by stack_id (Doris DELETE does not support subqueries)
            var stackIds = (await db.QueryAsync<string>(Command(
                $"SELECT id FROM {Tbl("sunlog_issue_stacks")} WHERE project_id = @projectId",
                ct, new { projectId }))).AsList();
            await DeleteByKeysChunkedAsync(db, "sunlog_stack_users", "stack_id", stackIds, ct);

            var args = new { projectId };
            foreach (var idKeyedTable in IdKeyedProjectTables)
            {
                var ids = (await db.QueryAsync<string>(Command(
                    $"SELECT id FROM {Tbl(idKeyedTable)} WHERE project_id = @projectId", ct, args))).AsList();
                await DeleteByKeysChunkedAsync(db, idKeyedTable, "id", ids, ct);
            }

            foreach (var projKeyedTable in ProjectKeyedTables)
            {
                await db.ExecuteAsync(Command($"DELETE FROM {Tbl(projKeyedTable)} WHERE project_id = @projectId", ct, args));
            }

            await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_projects")} WHERE id = @projectId", ct, args));
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task<List<SavedLogView>> GetSavedViewsAsync(
        string userId,
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default)
    {
        var f = new SqlFilter();
        f.Add($"(user_id = {f.Bind("uid", userId)} OR is_shared = 1)");

        if (allowedProjectIds is not null)
        {
            if (allowedProjectIds.Count == 0)
            {
                f.Add("(project_id IS NULL OR project_id = '')");
            }
            else
            {
                var pids = allowedProjectIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var placeholders = new List<string>(pids.Length);
                for (var i = 0; i < pids.Length; i++)
                    placeholders.Add(f.Bind($"ap{i}", pids[i]));
                f.Add($"(project_id IS NULL OR project_id = '' OR project_id IN ({string.Join(',', placeholders)}))");
            }
        }

        if (!string.IsNullOrWhiteSpace(projectId))
            f.Add($"(project_id IS NULL OR project_id = '' OR project_id = {f.Bind("pid", projectId.Trim())})");

        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<DorisSavedViewRow>(Command(
            $"SELECT {SavedViewSelectCols} FROM {Tbl("sunlog_saved_views")}{f.Where} ORDER BY is_shared DESC, created_at_ms DESC LIMIT 100",
            ct, f.Parameters));
        return rows.Select(r => r.ToSavedView()).ToList();
    }

    public async Task<SavedLogView?> GetSavedViewByIdAsync(string viewId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<DorisSavedViewRow>(Command(
            $"SELECT {SavedViewSelectCols} FROM {Tbl("sunlog_saved_views")} WHERE id = @viewId LIMIT 1", ct, new { viewId }));
        return row?.ToSavedView();
    }

    public async Task<SavedLogView> UpsertSavedViewAsync(SavedLogView view, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_saved_views")} (id, user_id, project_id, name, query_json, is_shared, created_at, created_at_ms)
            VALUES (@Id, @UserId, @ProjectId, @Name, @QueryJson, @IsShared, @CreatedAt, @CreatedAtMs)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(view.Id, 64)!,
            UserId = StorageHelpers.Truncate(view.UserId, 64)!,
            ProjectId = string.IsNullOrWhiteSpace(view.ProjectId) ? null : StorageHelpers.Truncate(view.ProjectId.Trim(), 64),
            Name = StorageHelpers.Truncate(view.Name.Trim(), 128)!,
            view.QueryJson,
            IsShared = view.IsShared ? 1 : 0,
            CreatedAt = FormatDorisUtc(view.CreatedAt),
            CreatedAtMs = view.CreatedAt.ToUnixTimeMilliseconds()
        }));
        return view;
    }

    public async Task<bool> DeleteSavedViewAsync(string viewId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var exists = await db.ExecuteScalarAsync<long>(Command(
            $"SELECT COUNT(*) FROM {Tbl("sunlog_saved_views")} WHERE id = @viewId", ct, new { viewId }));
        if (exists == 0) return false;
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_saved_views")} WHERE id = @viewId", ct, new { viewId }));
        return true;
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<string>(Command(
            $"SELECT setting_value FROM {Tbl("sunlog_settings")} WHERE setting_key = @key LIMIT 1", ct, new { key }));
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"INSERT INTO {Tbl("sunlog_settings")} (setting_key, setting_value) VALUES (@key, @value)",
            ct, new { key = StorageHelpers.Truncate(key, 128)!, value }));
    }

    public async Task<bool> TrySetSettingIfAbsentAsync(string key, string value, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            if (await GetSettingAsync(key, ct) is not null) return false;
            await SetSettingAsync(key, value, ct);
            return true;
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task DeleteSettingsByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        await using var db = await OpenAsync(ct);
        var keys = (await db.QueryAsync<string>(Command(
            $"SELECT setting_key FROM {Tbl("sunlog_settings")} WHERE setting_key LIKE @pattern",
            ct, new { pattern = $"{EscapeLike(prefix)}%" }))).AsList();
        await DeleteByKeysChunkedAsync(db, "sunlog_settings", "setting_key", keys, ct);
    }
}
