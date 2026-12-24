using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.ClickHouse.Rows;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    private const string ProjectCols =
        "id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at_ms AS created_at";

    private static readonly string[] ProjectWriteCols =
        ["id", "name", "slug", "platform", "api_key", "retention_days", "daily_event_quota", "created_at_ms", "ver", "is_deleted"];

    private static readonly string[] ProjectScopedAppendTables =
        ["sunlog_stack_events", "sunlog_alert_deliveries", "sunlog_events"];

    private const string SavedViewSelectCols =
        "id AS Id, user_id AS UserId, nullIf(project_id, '') AS ProjectId, name AS Name, query_json AS QueryJson, is_shared AS IsShared, created_at_ms AS CreatedAt";

    private static readonly string[] SavedViewWriteCols =
        ["id", "user_id", "project_id", "name", "query_json", "is_shared", "created_at_ms", "ver", "is_deleted"];

    private static readonly string[] SettingWriteCols =
        ["setting_key", "setting_value", "ver", "is_deleted"];

    private Task WriteProjectRowAsync(DbConnection db, ProjectInfo project, bool isDeleted, CancellationToken ct)
        => BulkInsertAsync(db, "sunlog_projects", ProjectWriteCols,
        [
            [
                project.Id, project.Name, project.Slug, project.Platform, project.ApiKey,
                project.RetentionDays, project.DailyEventQuota, project.CreatedAt.ToUnixTimeMilliseconds(),
                NextMonotonicVersion(), (byte)(isDeleted ? 1 : 0)
            ]
        ], ct);

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<ProjectInfo>(Command(
            $"SELECT {ProjectCols} FROM {TblFinal("sunlog_projects")} WHERE is_deleted = 0 ORDER BY created_at_ms", ct))).AsList();
    }

    public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
        => FindProjectAsync("id", projectId, ct);

    public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
        => FindProjectAsync("api_key", apiKey, ct);

    private async Task<ProjectInfo?> FindProjectAsync(string column, string value, CancellationToken ct)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"{column} = {f.Bind("v", value)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<ProjectInfo>(Command(
            $"SELECT {ProjectCols} FROM {TblFinal("sunlog_projects")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteProjectRowAsync(db, project, isDeleted: false, ct);
        return project;
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);

            // 1. Tombstone alert_cd settings for this project
            var cdFilter = new SqlFilter(clickHouse: true);
            cdFilter.Add("is_deleted = 0");
            cdFilter.Add($"startsWith(setting_key, 'alert_cd:') AND position(setting_key, {cdFilter.Bind("needle", $":{projectId}:")}) > 0");
            var cdKeys = (await db.QueryAsync<string>(Command(
                $"SELECT setting_key FROM {TblFinal("sunlog_settings")}{cdFilter.Where}", ct, cdFilter.Parameters))).AsList();
            await WriteSettingTombstonesAsync(db, cdKeys, ct);

            // 2. Remove projectId from users' project_ids_json
            var users = await LoadAllUsersInternalAsync(db, ct);
            var updatedUsers = new List<UserAccount>();
            foreach (var user in users)
            {
                if (user.ProjectIds.RemoveAll(p => string.Equals(p, projectId, StringComparison.OrdinalIgnoreCase)) > 0)
                    updatedUsers.Add(user);
            }
            if (updatedUsers.Count > 0)
                await WriteUserRowsAsync(db, updatedUsers, isDeleted: false, ct);

            // 3. Tombstone issue stacks, activities, saved views, alert rules, and the project itself (zero mutations on metadata)
            var projFilter = new SqlFilter(clickHouse: true);
            projFilter.Add("is_deleted = 0");
            projFilter.Equal("project_id", projectId);

            var stacks = (await db.QueryAsync<IssueStack>(Command(
                $"SELECT {StackSelectCols} FROM {TblFinal("sunlog_issue_stacks")}{projFilter.Where}", ct, projFilter.Parameters))).AsList();
            if (stacks.Count > 0)
            {
                await WriteStackRowsAsync(db, stacks, isDeleted: true, ct);
                foreach (var chunk in stacks.Select(s => s.Id).Chunk(200))
                {
                    var suf = new SqlFilter(clickHouse: true);
                    suf.In("stack_id", chunk);
                    var cnt = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_stack_users")}{suf.Where}", ct, suf.Parameters));
                    if (cnt > 0)
                        await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_stack_users")} DELETE{suf.Where}", ct, suf.Parameters));
                }
            }

            var activities = (await db.QueryAsync<IssueActivity>(Command(
                $"SELECT {ActivitySelectCols} FROM {TblFinal("sunlog_issue_activities")}{projFilter.Where}", ct, projFilter.Parameters))).AsList();
            if (activities.Count > 0)
                await WriteActivityRowsAsync(db, activities, isDeleted: true, ct);

            var views = (await db.QueryAsync<ChSavedViewRow>(Command(
                $"SELECT {SavedViewSelectCols} FROM {TblFinal("sunlog_saved_views")}{projFilter.Where}", ct, projFilter.Parameters)))
                .Select(r => r.ToSavedView()).ToList();
            if (views.Count > 0)
                await WriteSavedViewRowsAsync(db, views, isDeleted: true, ct);

            var rules = (await db.QueryAsync<ChAlertRuleRow>(Command(
                $"SELECT {AlertRuleSelectCols} FROM {TblFinal("sunlog_alert_rules")}{projFilter.Where}", ct, projFilter.Parameters)))
                .Select(r => r.ToAlertRule()).ToList();
            if (rules.Count > 0)
                await WriteAlertRuleRowsAsync(db, rules, isDeleted: true, ct);

            // 4. Clean append-only / dedup tables scoped by project_id (skip mutation if empty)
            var pf = new SqlFilter(clickHouse: true);
            pf.Equal("project_id", projectId);
            foreach (var table in ProjectScopedAppendTables)
            {
                var cnt = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl(table)}{pf.Where}", ct, pf.Parameters));
                if (cnt > 0)
                    await db.ExecuteAsync(Command($"ALTER TABLE {Tbl(table)} DELETE{pf.Where}", ct, pf.Parameters));
            }

            var project = await FindProjectAsync("id", projectId, ct);
            if (project is not null)
                await WriteProjectRowAsync(db, project, isDeleted: true, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    private Task WriteSavedViewRowsAsync(DbConnection db, IReadOnlyList<SavedLogView> views, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = views.Select(v => new object[]
        {
            v.Id, v.UserId, string.IsNullOrWhiteSpace(v.ProjectId) ? string.Empty : v.ProjectId.Trim(),
            v.Name.Trim(), v.QueryJson, (byte)(v.IsShared ? 1 : 0),
            v.CreatedAt.ToUnixTimeMilliseconds(), ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_saved_views", SavedViewWriteCols, rows, ct);
    }

    public async Task<List<SavedLogView>> GetSavedViewsAsync(
        string userId,
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"(user_id = {f.Bind("uid", userId)} OR is_shared = 1)");

        if (allowedProjectIds is not null)
        {
            if (allowedProjectIds.Count == 0)
            {
                f.Add("project_id = ''");
            }
            else
            {
                var pids = allowedProjectIds.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var placeholders = new List<string>(pids.Length);
                for (var i = 0; i < pids.Length; i++)
                    placeholders.Add(f.Bind($"ap{i}", pids[i]));
                f.Add($"(project_id = '' OR project_id IN ({string.Join(',', placeholders)}))");
            }
        }

        if (!string.IsNullOrWhiteSpace(projectId))
            f.Add($"(project_id = '' OR project_id = {f.Bind("pid", projectId.Trim())})");

        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<ChSavedViewRow>(Command(
            $"SELECT {SavedViewSelectCols} FROM {TblFinal("sunlog_saved_views")}{f.Where} ORDER BY is_shared DESC, created_at_ms DESC LIMIT 100",
            ct, f.Parameters));
        return rows.Select(r => r.ToSavedView()).ToList();
    }

    public async Task<SavedLogView?> GetSavedViewByIdAsync(string viewId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("viewId", viewId)}");
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<ChSavedViewRow>(Command(
            $"SELECT {SavedViewSelectCols} FROM {TblFinal("sunlog_saved_views")}{f.Where} LIMIT 1", ct, f.Parameters));
        return row?.ToSavedView();
    }

    public async Task<SavedLogView> UpsertSavedViewAsync(SavedLogView view, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteSavedViewRowsAsync(db, [view], isDeleted: false, ct);
        return view;
    }

    public async Task<bool> DeleteSavedViewAsync(string viewId, CancellationToken ct = default)
    {
        var existing = await GetSavedViewByIdAsync(viewId, ct);
        if (existing is null) return false;
        await using var db = await OpenAsync(ct);
        await WriteSavedViewRowsAsync(db, [existing], isDeleted: true, ct);
        return true;
    }

    private Task WriteSettingTombstonesAsync(DbConnection db, List<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0) return Task.CompletedTask;
        var ver = NextMonotonicVersion();
        var rows = keys.Select(k => new object[] { k, string.Empty, ver, (byte)1 }).ToList();
        return BulkInsertAsync(db, "sunlog_settings", SettingWriteCols, rows, ct);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"setting_key = {f.Bind("key", key)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<string>(Command(
            $"SELECT setting_value FROM {TblFinal("sunlog_settings")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await BulkInsertAsync(db, "sunlog_settings", SettingWriteCols,
            [[key, value, NextMonotonicVersion(), (byte)0]], ct);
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
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"startsWith(setting_key, {f.Bind("prefix", prefix)})");
        await using var db = await OpenAsync(ct);
        var keys = (await db.QueryAsync<string>(Command(
            $"SELECT setting_key FROM {TblFinal("sunlog_settings")}{f.Where}", ct, f.Parameters))).AsList();
        await WriteSettingTombstonesAsync(db, keys, ct);
    }
}
