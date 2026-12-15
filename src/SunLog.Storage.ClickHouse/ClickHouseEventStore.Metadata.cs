using System.Data.Common;
using ClickHouse.Client.ADO;
using ClickHouse.Client.Copy;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    public bool SupportsBatchedStackUpsert => true;

    private string Tbl(string name) => $"{_database}.{name}";
    private string TblFinal(string name) => $"{_database}.{name} FINAL";

    public static IReadOnlyList<string> BuildMetadataSchemaDdls(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "ClickHouse");
        return
        [
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_projects (
                id String,
                name String,
                slug String,
                platform String,
                api_key String,
                retention_days Int32,
                daily_event_quota Int64,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_issue_stacks (
                project_id LowCardinality(String),
                stack_hash String,
                id String,
                title String,
                exception_type String,
                culprit String,
                service_name LowCardinality(String),
                environment LowCardinality(String),
                status Int32,
                level Int32,
                first_seen_at_ms Int64,
                last_seen_at_ms Int64,
                snooze_until_ms Int64,
                total_occurrences Int64,
                affected_users Int64,
                sample_event_id String,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY (project_id, stack_hash)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_issue_activities (
                id String,
                project_id LowCardinality(String),
                issue_id String,
                activity_type LowCardinality(String),
                actor_user_id String,
                actor_name String,
                content String,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_saved_views (
                id String,
                user_id String,
                project_id String,
                name String,
                query_json String,
                is_shared UInt8,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_stack_users (
                stack_id String,
                user_key String
            )
            ENGINE = ReplacingMergeTree
            ORDER BY (stack_id, user_key)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_stack_events (
                project_id LowCardinality(String),
                event_id String,
                created_at_ms Int64
            )
            ENGINE = ReplacingMergeTree
            ORDER BY (project_id, event_id)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_alert_rules (
                id String,
                project_id LowCardinality(String),
                name String,
                trigger_type Int32,
                window_minutes Int32,
                threshold Int32,
                cooldown_minutes Int32,
                channel_type LowCardinality(String),
                webhook_url String,
                webhook_secret String,
                environment String,
                min_level Int32,
                service_name String,
                enabled UInt8,
                last_triggered_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_alert_deliveries (
                id String,
                rule_id String,
                rule_name String,
                project_id LowCardinality(String),
                issue_id String,
                issue_title String,
                channel_type LowCardinality(String),
                trigger_reason String,
                success UInt8,
                status_code Int32,
                message String,
                sent_at_ms Int64
            )
            ENGINE = MergeTree
            ORDER BY (project_id, sent_at_ms, id)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_users (
                id String,
                username String,
                display_name String,
                email String,
                password_hash String,
                role Int32,
                enabled UInt8,
                must_change_password UInt8,
                project_ids_json String,
                created_at_ms Int64,
                last_login_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_mcp_tokens (
                user_id String,
                id String,
                name String,
                token_hash String,
                token_prefix String,
                created_at_ms Int64,
                last_used_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY user_id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_settings (
                setting_key String,
                setting_value String,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY setting_key
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_audit_logs (
                id String,
                actor_user_id String,
                actor_username String,
                action LowCardinality(String),
                target_type LowCardinality(String),
                target_id String,
                project_id String,
                summary String,
                client_ip String,
                created_at_ms Int64
            )
            ENGINE = MergeTree
            ORDER BY (created_at_ms, id)
            """
        ];
    }

    private async Task BulkInsertAsync(
        DbConnection conn,
        string tableName,
        string[] columns,
        IReadOnlyList<object[]> rows,
        CancellationToken ct)
    {
        if (rows.Count == 0) return;
        using var bulk = new ClickHouseBulkCopy((ClickHouseConnection)conn)
        {
            DestinationTableName = Tbl(tableName),
            BatchSize = Math.Max(1000, rows.Count),
            ColumnNames = columns
        };
        await bulk.InitAsync();
        await bulk.WriteToServerAsync(rows, ct);
    }

    // -------------------------------------------------------------------------
    // Projects
    // -------------------------------------------------------------------------

    private const string ProjectCols =
        "id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at_ms AS created_at";

    private static readonly string[] ProjectWriteCols =
        ["id", "name", "slug", "platform", "api_key", "retention_days", "daily_event_quota", "created_at_ms", "ver", "is_deleted"];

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
            foreach (var table in new[] { "sunlog_stack_events", "sunlog_alert_deliveries", "sunlog_events" })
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

    // -------------------------------------------------------------------------
    // Issue Stacks (Batched BulkCopy on hot path — zero ALTER TABLE UPDATE!)
    // -------------------------------------------------------------------------

    private const string StackSelectCols =
        "id, project_id, stack_hash, title, nullIf(exception_type, '') AS exception_type, culprit, service_name, environment, " +
        "status, level, first_seen_at_ms AS first_seen_at, last_seen_at_ms AS last_seen_at, nullIf(snooze_until_ms, 0) AS snooze_until, " +
        "total_occurrences, affected_users, nullIf(sample_event_id, '') AS sample_event_id";

    private static readonly string[] StackWriteCols =
    [
        "project_id", "stack_hash", "id", "title", "exception_type", "culprit", "service_name", "environment",
        "status", "level", "first_seen_at_ms", "last_seen_at_ms", "snooze_until_ms", "total_occurrences",
        "affected_users", "sample_event_id", "ver", "is_deleted"
    ];

    private Task WriteStackRowsAsync(DbConnection db, IReadOnlyList<IssueStack> stacks, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = stacks.Select(s => new object[]
        {
            s.ProjectId, s.StackHash, s.Id, s.Title, s.ExceptionType ?? string.Empty, s.Culprit,
            s.ServiceName, s.Environment, (int)s.Status, (int)s.Level,
            s.FirstSeenAt.ToUnixTimeMilliseconds(), s.LastSeenAt.ToUnixTimeMilliseconds(),
            s.SnoozeUntil?.ToUnixTimeMilliseconds() ?? 0L,
            s.TotalOccurrences, s.AffectedUsers, s.SampleEventId ?? string.Empty,
            ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_issue_stacks", StackWriteCols, rows, ct);
    }

    public async Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
    {
        var results = await UpsertStackOccurrencesBatchAsync([update], ct);
        return results.Count > 0 ? results[0] : null;
    }

    public async Task<List<StackUpsertResult?>> UpsertStackOccurrencesBatchAsync(
        IReadOnlyList<StackOccurrenceUpdate> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0) return [];

        await MetaGate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);

            // 1. Check already-claimed event IDs
            var alreadyClaimed = new HashSet<string>(StringComparer.Ordinal);
            var candidateEvents = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.SampleEventId))
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, EventId: StorageHelpers.Truncate(u.SampleEventId, 128)!))
                .Distinct()
                .ToList();

            foreach (var chunk in candidateEvents.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("event_id", chunk.Select(c => c.EventId).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<string>(Command(
                    $"SELECT DISTINCT event_id FROM {TblFinal("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
                foreach (var id in found) alreadyClaimed.Add(id);
            }

            // 2. Load existing active stacks
            var existingStacks = new Dictionary<(string ProjectId, string StackHash), IssueStack>();
            var stackKeys = updates
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, StackHash: StorageHelpers.Truncate(u.StackHash, 64)!))
                .Distinct()
                .ToList();

            foreach (var chunk in stackKeys.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.Add("is_deleted = 0");
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("stack_hash", chunk.Select(c => c.StackHash).Distinct(StringComparer.Ordinal));
                var rows = await db.QueryAsync<IssueStack>(Command(
                    $"SELECT {StackSelectCols} FROM {TblFinal("sunlog_issue_stacks")}{f.Where}", ct, f.Parameters));
                foreach (var row in rows)
                    existingStacks[(row.ProjectId, row.StackHash)] = row;
            }

            // 3. Load existing (stack_id, user_key) pairs
            var existingUsers = new HashSet<(string StackId, string UserKey)>();
            var userLookupPairs = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.UserId))
                .Select(u => (
                    Key: (StorageHelpers.Truncate(u.ProjectId, 64)!, StorageHelpers.Truncate(u.StackHash, 64)!),
                    UserKey: StorageHelpers.Truncate(u.UserId, 128)!))
                .Where(x => existingStacks.ContainsKey(x.Key))
                .Select(x => (StackId: existingStacks[x.Key].Id, x.UserKey))
                .Distinct()
                .ToList();

            foreach (var chunk in userLookupPairs.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.In("stack_id", chunk.Select(c => c.StackId).Distinct(StringComparer.Ordinal));
                f.In("user_key", chunk.Select(c => c.UserKey).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<(string StackId, string UserKey)>(Command(
                    $"SELECT DISTINCT stack_id, user_key FROM {TblFinal("sunlog_stack_users")}{f.Where}", ct, f.Parameters));
                foreach (var pair in found) existingUsers.Add(pair);
            }

            // 4. Merge in memory & write ONE BulkCopy batch per touched table
            var merge = ComputeStackBatchMerge(updates, alreadyClaimed, existingStacks, existingUsers);

            if (merge.StacksToWrite.Count > 0)
                await WriteStackRowsAsync(db, merge.StacksToWrite, isDeleted: false, ct);

            if (merge.NewStackUsers.Count > 0)
            {
                await BulkInsertAsync(db, "sunlog_stack_users", ["stack_id", "user_key"],
                    merge.NewStackUsers.Select(u => new object[] { u.StackId, u.UserKey }).ToList(), ct);
            }

            if (merge.NewActivities.Count > 0)
                await WriteActivityRowsAsync(db, merge.NewActivities, isDeleted: false, ct);

            // Write sunlog_stack_events LAST so any failure above retains WAL recovery eligibility
            if (merge.NewStackEvents.Count > 0)
            {
                await BulkInsertAsync(db, "sunlog_stack_events", ["project_id", "event_id", "created_at_ms"],
                    merge.NewStackEvents.Select(e => new object[] { e.ProjectId, e.EventId, e.CreatedAtMs }).ToList(), ct);
            }

            return merge.Results;
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter(clickHouse: true);
        filter.Add("is_deleted = 0");
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("service_name", query.ServiceName);
        filter.Equal("environment", query.Environment);
        if (query.Status is { } status)
            filter.Add($"status = {filter.Bind("status", (int)status)}");
        else if (query.ActiveOnly)
            filter.Add("status = 0");
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var q = filter.Bind("q", query.Search.Trim());
            filter.Add($"(positionCaseInsensitive(title, {q}) > 0 OR positionCaseInsensitive(culprit, {q}) > 0 OR positionCaseInsensitive(exception_type, {q}) > 0)");
        }

        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at_ms DESC, id DESC",
            "affected_users" => "affected_users DESC, total_occurrences DESC, last_seen_at_ms DESC, id DESC",
            "first_seen" => "first_seen_at_ms DESC, id DESC",
            _ => "last_seen_at_ms DESC, id DESC"
        };

        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<IssueStack>(db, StackSelectCols, TblFinal("sunlog_issue_stacks"), filter, order, page, size, ct);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("stackId", stackId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueStack>(Command(
            $"SELECT {StackSelectCols} FROM {TblFinal("sunlog_issue_stacks")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var existing = await GetStackAsync(stackId, ct);
            if (existing is null) return;
            var updated = existing with
            {
                Status = status,
                SnoozeUntil = status == IssueStatus.Ignored ? snoozeUntil : null
            };
            await using var db = await OpenAsync(ct);
            await WriteStackRowsAsync(db, [updated], isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task<long> GetOpenIssueCountAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds = null,
        string? environment = null,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return 0;
        var filter = new SqlFilter(clickHouse: true);
        filter.Add("is_deleted = 0");
        filter.Projects(projectId, allowedProjectIds);
        filter.Equal("environment", environment);
        filter.Add("status = 0");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {TblFinal("sunlog_issue_stacks")}{filter.Where}", ct, filter.Parameters));
    }

    public async Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Equal("project_id", projectId);
        f.Add("created_at_ms > 0");
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_stack_events")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }

    // -------------------------------------------------------------------------
    // Issue Activities
    // -------------------------------------------------------------------------

    private const string ActivitySelectCols =
        "id, project_id, issue_id, activity_type, nullIf(actor_user_id, '') AS actor_user_id, actor_name, content, created_at_ms AS created_at";

    private static readonly string[] ActivityWriteCols =
        ["id", "project_id", "issue_id", "activity_type", "actor_user_id", "actor_name", "content", "created_at_ms", "ver", "is_deleted"];

    private Task WriteActivityRowsAsync(DbConnection db, IReadOnlyList<IssueActivity> activities, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = activities.Select(a => new object[]
        {
            a.Id, a.ProjectId, a.IssueId, a.ActivityType, a.ActorUserId ?? string.Empty,
            a.ActorName, a.Content, a.CreatedAt.ToUnixTimeMilliseconds(), ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_issue_activities", ActivityWriteCols, rows, ct);
    }

    public async Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteActivityRowsAsync(db, [activity], isDeleted: false, ct);
        return activity;
    }

    public async Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"issue_id = {f.Bind("issueId", issueId)}");
        var lim = f.Bind("capped", capped);
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<IssueActivity>(Command(
            $"SELECT {ActivitySelectCols} FROM {TblFinal("sunlog_issue_activities")}{f.Where} ORDER BY created_at_ms ASC, id ASC LIMIT {lim}",
            ct, f.Parameters))).AsList();
    }

    public async Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("activityId", activityId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueActivity>(Command(
            $"SELECT {ActivitySelectCols} FROM {TblFinal("sunlog_issue_activities")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default)
    {
        var existing = await GetIssueActivityByIdAsync(activityId, ct);
        if (existing is null) return false;
        await using var db = await OpenAsync(ct);
        await WriteActivityRowsAsync(db, [existing], isDeleted: true, ct);
        return true;
    }

    // -------------------------------------------------------------------------
    // Saved Views
    // -------------------------------------------------------------------------

    private const string SavedViewSelectCols =
        "id AS Id, user_id AS UserId, nullIf(project_id, '') AS ProjectId, name AS Name, query_json AS QueryJson, is_shared AS IsShared, created_at_ms AS CreatedAt";

    private static readonly string[] SavedViewWriteCols =
        ["id", "user_id", "project_id", "name", "query_json", "is_shared", "created_at_ms", "ver", "is_deleted"];

    private sealed class ChSavedViewRow
    {
        public string Id { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string? ProjectId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string QueryJson { get; init; } = "{}";
        public byte IsShared { get; init; }
        public DateTimeOffset CreatedAt { get; init; }

        public SavedLogView ToSavedView() => new()
        {
            Id = Id, UserId = UserId, ProjectId = ProjectId, Name = Name,
            QueryJson = QueryJson, IsShared = IsShared != 0, CreatedAt = CreatedAt
        };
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

    // -------------------------------------------------------------------------
    // Settings
    // -------------------------------------------------------------------------

    private static readonly string[] SettingWriteCols = ["setting_key", "setting_value", "ver", "is_deleted"];

    private Task WriteSettingTombstonesAsync(DbConnection db, IReadOnlyList<string> keys, CancellationToken ct)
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

    // -------------------------------------------------------------------------
    // Alert Rules & Deliveries
    // -------------------------------------------------------------------------

    private const string AlertRuleSelectCols =
        "id AS Id, project_id AS ProjectId, name AS Name, trigger_type AS TriggerType, window_minutes AS WindowMinutes, " +
        "threshold AS Threshold, cooldown_minutes AS CooldownMinutes, channel_type AS ChannelType, webhook_url AS WebhookUrl, " +
        "nullIf(webhook_secret, '') AS WebhookSecret, nullIf(environment, '') AS Environment, min_level AS MinLevel, " +
        "nullIf(service_name, '') AS ServiceName, enabled AS Enabled, nullIf(last_triggered_at_ms, 0) AS LastTriggeredAt";

    private static readonly string[] AlertRuleWriteCols =
    [
        "id", "project_id", "name", "trigger_type", "window_minutes", "threshold", "cooldown_minutes",
        "channel_type", "webhook_url", "webhook_secret", "environment", "min_level", "service_name",
        "enabled", "last_triggered_at_ms", "ver", "is_deleted"
    ];

    private sealed class ChAlertRuleRow
    {
        public string Id { get; init; } = string.Empty;
        public string ProjectId { get; init; } = "*";
        public string Name { get; init; } = string.Empty;
        public int TriggerType { get; init; }
        public int WindowMinutes { get; init; }
        public int Threshold { get; init; }
        public int CooldownMinutes { get; init; }
        public string ChannelType { get; init; } = "webhook";
        public string WebhookUrl { get; init; } = string.Empty;
        public string? WebhookSecret { get; init; }
        public string? Environment { get; init; }
        public int MinLevel { get; init; } = -1;
        public string? ServiceName { get; init; }
        public byte Enabled { get; init; }
        public DateTimeOffset? LastTriggeredAt { get; init; }

        public AlertRule ToAlertRule() => new()
        {
            Id = Id, ProjectId = ProjectId, Name = Name, TriggerType = (AlertTriggerType)TriggerType,
            WindowMinutes = WindowMinutes, Threshold = Threshold, CooldownMinutes = CooldownMinutes,
            ChannelType = ChannelType, WebhookUrl = WebhookUrl, WebhookSecret = WebhookSecret,
            Environment = Environment, MinLevel = MinLevel < 0 ? null : (LogEventLevel)MinLevel,
            ServiceName = ServiceName, Enabled = Enabled != 0, LastTriggeredAt = LastTriggeredAt
        };
    }

    private Task WriteAlertRuleRowsAsync(DbConnection db, IReadOnlyList<AlertRule> rules, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = rules.Select(r => new object[]
        {
            r.Id, r.ProjectId, r.Name, (int)r.TriggerType, r.WindowMinutes, r.Threshold, r.CooldownMinutes,
            r.ChannelType, r.WebhookUrl, r.WebhookSecret ?? string.Empty, r.Environment ?? string.Empty,
            r.MinLevel.HasValue ? (int)r.MinLevel.Value : -1, r.ServiceName ?? string.Empty,
            (byte)(r.Enabled ? 1 : 0), r.LastTriggeredAt?.ToUnixTimeMilliseconds() ?? 0L, ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_alert_rules", AlertRuleWriteCols, rows, ct);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        if (!string.IsNullOrWhiteSpace(projectId))
            f.Add($"(project_id = '*' OR project_id = {f.Bind("pid", projectId)})");
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<ChAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {TblFinal("sunlog_alert_rules")}{f.Where} ORDER BY name", ct, f.Parameters));
        return rows.Select(r => r.ToAlertRule()).ToList();
    }

    public async Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("ruleId", ruleId)}");
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<ChAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {TblFinal("sunlog_alert_rules")}{f.Where} LIMIT 1", ct, f.Parameters));
        return row?.ToAlertRule();
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteAlertRuleRowsAsync(db, [rule], isDeleted: false, ct);
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        var existing = await GetAlertRuleByIdAsync(ruleId, ct);
        if (existing is null) return;
        await using var db = await OpenAsync(ct);
        await WriteAlertRuleRowsAsync(db, [existing], isDeleted: true, ct);
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var existing = await GetAlertRuleByIdAsync(ruleId, ct);
            if (existing is null) return;
            await using var db = await OpenAsync(ct);
            await WriteAlertRuleRowsAsync(db, [existing with { LastTriggeredAt = triggeredAt }], isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    private const string AlertDeliverySelectCols =
        "id AS Id, rule_id AS RuleId, rule_name AS RuleName, project_id AS ProjectId, nullIf(issue_id, '') AS IssueId, " +
        "nullIf(issue_title, '') AS IssueTitle, channel_type AS ChannelType, trigger_reason AS TriggerReason, " +
        "success AS Success, status_code AS StatusCode, message AS Message, sent_at_ms AS SentAt";

    private sealed class ChAlertDeliveryRow
    {
        public string Id { get; init; } = string.Empty;
        public string RuleId { get; init; } = string.Empty;
        public string RuleName { get; init; } = string.Empty;
        public string ProjectId { get; init; } = string.Empty;
        public string? IssueId { get; init; }
        public string? IssueTitle { get; init; }
        public string ChannelType { get; init; } = "webhook";
        public string TriggerReason { get; init; } = string.Empty;
        public byte Success { get; init; }
        public int StatusCode { get; init; }
        public string Message { get; init; } = string.Empty;
        public DateTimeOffset SentAt { get; init; }

        public AlertDeliveryRecord ToRecord() => new()
        {
            Id = Id, RuleId = RuleId, RuleName = RuleName, ProjectId = ProjectId, IssueId = IssueId,
            IssueTitle = IssueTitle, ChannelType = ChannelType, TriggerReason = TriggerReason,
            Success = Success != 0, StatusCode = StatusCode, Message = Message, SentAt = SentAt
        };
    }

    public async Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await BulkInsertAsync(db, "sunlog_alert_deliveries",
        [
            "id", "rule_id", "rule_name", "project_id", "issue_id", "issue_title", "channel_type",
            "trigger_reason", "success", "status_code", "message", "sent_at_ms"
        ],
        [
            [
                record.Id, record.RuleId, StorageHelpers.Truncate(record.RuleName, 128)!,
                record.ProjectId, record.IssueId ?? string.Empty,
                StorageHelpers.Truncate(record.IssueTitle, 512) ?? string.Empty,
                record.ChannelType, StorageHelpers.Truncate(record.TriggerReason, 256)!,
                (byte)(record.Success ? 1 : 0), record.StatusCode,
                StorageHelpers.Truncate(record.Message, 512)!, record.SentAt.ToUnixTimeMilliseconds()
            ]
        ], ct);
    }

    public async Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter(clickHouse: true);
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("rule_id", query.RuleId);
        if (query.Success.HasValue)
            filter.Add($"success = {filter.Bind("success", query.Success.Value ? 1 : 0)}");

        await using var db = await OpenAsync(ct);
        var raw = await ReadPageAsync<ChAlertDeliveryRow>(db, AlertDeliverySelectCols, Tbl("sunlog_alert_deliveries"), filter, "sent_at_ms DESC, id DESC", page, size, ct);
        return new(raw.Items.Select(r => r.ToRecord()).ToList(), raw.TotalCount, raw.Page, raw.PageSize);
    }

    public async Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add($"sent_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_alert_deliveries")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_alert_deliveries")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }

    // -------------------------------------------------------------------------
    // Audit Logs
    // -------------------------------------------------------------------------

    private const string AuditLogSelectCols =
        "id, nullIf(actor_user_id, '') AS actor_user_id, actor_username, action, target_type, " +
        "nullIf(target_id, '') AS target_id, nullIf(project_id, '') AS project_id, summary, " +
        "nullIf(client_ip, '') AS client_ip, created_at_ms AS created_at";

    public async Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await BulkInsertAsync(db, "sunlog_audit_logs",
        [
            "id", "actor_user_id", "actor_username", "action", "target_type", "target_id",
            "project_id", "summary", "client_ip", "created_at_ms"
        ],
        [
            [
                record.Id, record.ActorUserId ?? string.Empty,
                StorageHelpers.Truncate(record.ActorUsername, 64)!,
                StorageHelpers.Truncate(record.Action, 64)!,
                StorageHelpers.Truncate(record.TargetType, 32)!,
                StorageHelpers.Truncate(record.TargetId, 128) ?? string.Empty,
                StorageHelpers.Truncate(record.ProjectId, 64) ?? string.Empty,
                StorageHelpers.Truncate(record.Summary, 512)!,
                StorageHelpers.Truncate(record.ClientIp, 64) ?? string.Empty,
                record.CreatedAt.ToUnixTimeMilliseconds()
            ]
        ], ct);
    }

    public async Task<PagedResult<AuditLogRecord>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        var filter = new SqlFilter(clickHouse: true);
        filter.Equal("action", query.Action);
        filter.Equal("actor_username", query.ActorUsername);
        filter.Equal("project_id", query.ProjectId);

        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<AuditLogRecord>(db, AuditLogSelectCols, Tbl("sunlog_audit_logs"), filter, "created_at_ms DESC, id DESC", page, size, ct);
    }

    public async Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_audit_logs")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_audit_logs")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }

    // -------------------------------------------------------------------------
    // Users, RBAC & Personal MCP Tokens
    // -------------------------------------------------------------------------

    private const string UserSelectCols =
        "id AS Id, username AS Username, display_name AS DisplayName, nullIf(email, '') AS Email, " +
        "password_hash AS PasswordHash, role AS Role, enabled AS Enabled, must_change_password AS MustChangePassword, " +
        "project_ids_json AS ProjectIdsJson, created_at_ms AS CreatedAt, nullIf(last_login_at_ms, 0) AS LastLoginAt";

    private static readonly string[] UserWriteCols =
    [
        "id", "username", "display_name", "email", "password_hash", "role", "enabled",
        "must_change_password", "project_ids_json", "created_at_ms", "last_login_at_ms", "ver", "is_deleted"
    ];

    private sealed class ChUserRow
    {
        public string Id { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string? Email { get; init; }
        public string PasswordHash { get; init; } = string.Empty;
        public int Role { get; init; }
        public byte Enabled { get; init; }
        public byte MustChangePassword { get; init; }
        public string? ProjectIdsJson { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? LastLoginAt { get; init; }

        public UserAccount ToUserAccount() => new()
        {
            Id = Id, Username = Username, DisplayName = DisplayName, Email = Email,
            PasswordHash = PasswordHash, Role = (UserRole)Role, Enabled = Enabled != 0,
            MustChangePassword = MustChangePassword != 0,
            ProjectIds = DeserializeProjectIds(ProjectIdsJson),
            CreatedAt = CreatedAt, LastLoginAt = LastLoginAt
        };
    }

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

    private const string McpTokenSelectCols =
        "id, user_id, name, token_hash, token_prefix, created_at_ms AS created_at, nullIf(last_used_at_ms, 0) AS last_used_at";

    private static readonly string[] McpTokenWriteCols =
        ["user_id", "id", "name", "token_hash", "token_prefix", "created_at_ms", "last_used_at_ms", "ver", "is_deleted"];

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
