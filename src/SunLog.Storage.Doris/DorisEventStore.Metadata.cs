using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
    public bool SupportsBatchedStackUpsert => true;

    private string Tbl(string name) => $"`{_database}`.`{name}`";

    private static string FormatDorisUtc(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string? FormatDorisUtc(DateTimeOffset? value)
        => value.HasValue ? FormatDorisUtc(value.Value) : null;

    public static IReadOnlyList<string> BuildMetadataSchemaDdls(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "Doris");
        const string props = """
            PROPERTIES (
                "replication_allocation" = "tag.location.default: 1",
                "enable_unique_key_merge_on_write" = "true"
            )
            """;

        return
        [
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_projects` (
                `id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `slug` VARCHAR(128) NOT NULL,
                `platform` VARCHAR(32) NOT NULL,
                `api_key` VARCHAR(128) NOT NULL,
                `retention_days` INT NOT NULL DEFAULT "30",
                `daily_event_quota` BIGINT NOT NULL DEFAULT "0",
                `created_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_issue_stacks` (
                `project_id` VARCHAR(64) NOT NULL,
                `stack_hash` VARCHAR(64) NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `title` VARCHAR(512) NOT NULL,
                `exception_type` VARCHAR(256) NULL,
                `culprit` VARCHAR(512) NOT NULL,
                `service_name` VARCHAR(128) NOT NULL,
                `environment` VARCHAR(64) NOT NULL,
                `status` INT NOT NULL,
                `level` INT NOT NULL,
                `first_seen_at` DATETIME(3) NOT NULL,
                `last_seen_at` DATETIME(3) NOT NULL,
                `snooze_until` DATETIME(3) NULL,
                `total_occurrences` BIGINT NOT NULL DEFAULT "1",
                `affected_users` BIGINT NOT NULL DEFAULT "0",
                `sample_event_id` VARCHAR(128) NULL
            )
            UNIQUE KEY(`project_id`, `stack_hash`)
            DISTRIBUTED BY HASH(`project_id`, `stack_hash`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_issue_activities` (
                `id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NOT NULL,
                `issue_id` VARCHAR(64) NOT NULL,
                `activity_type` VARCHAR(32) NOT NULL,
                `actor_user_id` VARCHAR(64) NULL,
                `actor_name` VARCHAR(128) NOT NULL,
                `content` STRING NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `created_at_ms` BIGINT NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_saved_views` (
                `id` VARCHAR(64) NOT NULL,
                `user_id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NULL,
                `name` VARCHAR(128) NOT NULL,
                `query_json` STRING NOT NULL,
                `is_shared` TINYINT NOT NULL DEFAULT "0",
                `created_at` DATETIME(3) NOT NULL,
                `created_at_ms` BIGINT NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_stack_users` (
                `stack_id` VARCHAR(64) NOT NULL,
                `user_key` VARCHAR(128) NOT NULL
            )
            UNIQUE KEY(`stack_id`, `user_key`)
            DISTRIBUTED BY HASH(`stack_id`, `user_key`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_stack_events` (
                `project_id` VARCHAR(64) NOT NULL,
                `event_id` VARCHAR(128) NOT NULL,
                `created_at_ms` BIGINT NOT NULL DEFAULT "0"
            )
            UNIQUE KEY(`project_id`, `event_id`)
            DISTRIBUTED BY HASH(`project_id`, `event_id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_alert_rules` (
                `id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `trigger_type` INT NOT NULL,
                `window_minutes` INT NOT NULL,
                `threshold` INT NOT NULL,
                `cooldown_minutes` INT NOT NULL,
                `channel_type` VARCHAR(32) NOT NULL,
                `webhook_url` VARCHAR(1024) NOT NULL,
                `webhook_secret` VARCHAR(512) NULL,
                `environment` VARCHAR(128) NULL,
                `min_level` INT NULL,
                `service_name` VARCHAR(128) NULL,
                `enabled` TINYINT NOT NULL DEFAULT "1",
                `last_triggered_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_alert_deliveries` (
                `project_id` VARCHAR(64) NOT NULL,
                `sent_at_ms` BIGINT NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `rule_id` VARCHAR(64) NOT NULL,
                `rule_name` VARCHAR(128) NOT NULL,
                `issue_id` VARCHAR(64) NULL,
                `issue_title` VARCHAR(512) NULL,
                `channel_type` VARCHAR(32) NOT NULL,
                `trigger_reason` VARCHAR(256) NOT NULL,
                `success` TINYINT NOT NULL,
                `status_code` INT NOT NULL,
                `message` VARCHAR(512) NOT NULL,
                `sent_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`project_id`, `sent_at_ms`, `id`)
            DISTRIBUTED BY HASH(`project_id`, `id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_users` (
                `id` VARCHAR(64) NOT NULL,
                `username` VARCHAR(64) NOT NULL,
                `display_name` VARCHAR(128) NOT NULL,
                `email` VARCHAR(256) NULL,
                `password_hash` VARCHAR(256) NOT NULL,
                `role` INT NOT NULL,
                `enabled` TINYINT NOT NULL DEFAULT "1",
                `must_change_password` TINYINT NOT NULL DEFAULT "0",
                `project_ids_json` STRING NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `last_login_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_mcp_tokens` (
                `user_id` VARCHAR(64) NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `token_hash` VARCHAR(128) NOT NULL,
                `token_prefix` VARCHAR(64) NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `last_used_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`user_id`)
            DISTRIBUTED BY HASH(`user_id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_settings` (
                `setting_key` VARCHAR(128) NOT NULL,
                `setting_value` STRING NOT NULL
            )
            UNIQUE KEY(`setting_key`)
            DISTRIBUTED BY HASH(`setting_key`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_audit_logs` (
                `created_at_ms` BIGINT NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `actor_user_id` VARCHAR(64) NULL,
                `actor_username` VARCHAR(64) NOT NULL,
                `action` VARCHAR(64) NOT NULL,
                `target_type` VARCHAR(32) NOT NULL,
                `target_id` VARCHAR(128) NULL,
                `project_id` VARCHAR(64) NULL,
                `summary` VARCHAR(512) NOT NULL,
                `client_ip` VARCHAR(64) NULL,
                `created_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`created_at_ms`, `id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS AUTO
            {props}
            """
        ];
    }

    // -------------------------------------------------------------------------
    // Projects
    // -------------------------------------------------------------------------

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
            // Tables keyed by `id`: select primary keys first and delete by key IN (...) for broad Doris version compatibility
            foreach (var idKeyedTable in new[] { "sunlog_issue_activities", "sunlog_saved_views", "sunlog_alert_rules" })
            {
                var ids = (await db.QueryAsync<string>(Command(
                    $"SELECT id FROM {Tbl(idKeyedTable)} WHERE project_id = @projectId", ct, args))).AsList();
                await DeleteByKeysChunkedAsync(db, idKeyedTable, "id", ids, ct);
            }

            // Tables whose FIRST UNIQUE KEY column is `project_id`
            foreach (var projKeyedTable in new[]
            {
                "sunlog_stack_events",
                "sunlog_issue_stacks",
                "sunlog_alert_deliveries",
                "sunlog_events"
            })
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

    // -------------------------------------------------------------------------
    // Issue Stacks (Batched Stream Load on hot path — zero per-event UPDATEs!)
    // -------------------------------------------------------------------------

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

            // 1. Check already-claimed event IDs in sunlog_stack_events (chunked, key-pruned by project_id)
            var alreadyClaimed = new HashSet<string>(StringComparer.Ordinal);
            var candidateEvents = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.SampleEventId))
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, EventId: StorageHelpers.Truncate(u.SampleEventId, 128)!))
                .Distinct()
                .ToList();

            foreach (var chunk in candidateEvents.Chunk(200))
            {
                var f = new SqlFilter();
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("event_id", chunk.Select(c => c.EventId).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<string>(Command(
                    $"SELECT DISTINCT event_id FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
                foreach (var id in found) alreadyClaimed.Add(id);
            }

            // 2. Load existing stacks for (project_id, stack_hash) pairs in this batch
            var existingStacks = new Dictionary<(string ProjectId, string StackHash), IssueStack>();
            var stackKeys = updates
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, StackHash: StorageHelpers.Truncate(u.StackHash, 64)!))
                .Distinct()
                .ToList();

            foreach (var chunk in stackKeys.Chunk(200))
            {
                var f = new SqlFilter();
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("stack_hash", chunk.Select(c => c.StackHash).Distinct(StringComparer.Ordinal));
                var rows = await db.QueryAsync<IssueStack>(Command(
                    $"SELECT id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id FROM {Tbl("sunlog_issue_stacks")}{f.Where}",
                    ct, f.Parameters));
                foreach (var row in rows)
                    existingStacks[(row.ProjectId, row.StackHash)] = row;
            }

            // 3. Load existing (stack_id, user_key) pairs for accurate AffectedUsers counting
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
                var f = new SqlFilter();
                f.In("stack_id", chunk.Select(c => c.StackId).Distinct(StringComparer.Ordinal));
                f.In("user_key", chunk.Select(c => c.UserKey).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<(string StackId, string UserKey)>(Command(
                    $"SELECT stack_id, user_key FROM {Tbl("sunlog_stack_users")}{f.Where}", ct, f.Parameters));
                foreach (var pair in found) existingUsers.Add(pair);
            }

            // 4. Merge the entire batch in memory & commit at most ONE Stream Load per touched table
            var merge = ComputeStackBatchMerge(updates, alreadyClaimed, existingStacks, existingUsers);
            await PersistStackBatchMergeAsync(merge, ct);
            return merge.Results;
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task PersistStackBatchMergeAsync(OlapStackBatchMerge merge, CancellationToken ct = default)
    {
        if (merge.StacksToWrite.Count == 0 && merge.NewStackEvents.Count == 0)
            return;

        var labelSeeds = merge.NewStackEvents.Count > 0
            ? merge.NewStackEvents.Select(e => e.EventId)
            : merge.StacksToWrite.Select(s => $"{s.Id}:{s.TotalOccurrences}:{s.LastSeenAt.ToUnixTimeMilliseconds()}");
        var batchSeed = labelSeeds.ToList();

        if (merge.StacksToWrite.Count > 0)
        {
            var payload = BuildStackStreamLoadPayload(merge.StacksToWrite);
            await StreamLoadJsonAsync("sunlog_issue_stacks", payload, BuildDeterministicLabel("sunlog_stacks", batchSeed), merge.StacksToWrite.Count, ct);
        }

        if (merge.NewStackUsers.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewStackUsers.Select(u => new { stack_id = u.StackId, user_key = u.UserKey }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_stack_users", payload, BuildDeterministicLabel("sunlog_susers", batchSeed), merge.NewStackUsers.Count, ct);
        }

        if (merge.NewActivities.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewActivities.Select(a => new
                {
                    id = StorageHelpers.Truncate(a.Id, 64)!,
                    project_id = StorageHelpers.Truncate(a.ProjectId, 64)!,
                    issue_id = StorageHelpers.Truncate(a.IssueId, 64)!,
                    activity_type = StorageHelpers.Truncate(a.ActivityType, 32)!,
                    actor_user_id = StorageHelpers.Truncate(a.ActorUserId, 64),
                    actor_name = StorageHelpers.Truncate(a.ActorName, 128)!,
                    content = a.Content,
                    created_at = FormatDorisUtc(a.CreatedAt),
                    created_at_ms = a.CreatedAt.ToUnixTimeMilliseconds()
                }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_issue_activities", payload, BuildDeterministicLabel("sunlog_sacts", batchSeed), merge.NewActivities.Count, ct);
        }

        // Write sunlog_stack_events LAST so any failure above retains WAL recovery eligibility
        if (merge.NewStackEvents.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewStackEvents.Select(e => new
                {
                    project_id = e.ProjectId,
                    event_id = e.EventId,
                    created_at_ms = e.CreatedAtMs
                }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_stack_events", payload, BuildDeterministicLabel("sunlog_sevts", batchSeed), merge.NewStackEvents.Count, ct);
        }
    }

    public static string BuildStackStreamLoadPayload(IReadOnlyList<IssueStack> stacks)
    {
        var rows = stacks.Select(s => new
        {
            project_id = StorageHelpers.Truncate(s.ProjectId, 64)!,
            stack_hash = StorageHelpers.Truncate(s.StackHash, 64)!,
            id = StorageHelpers.Truncate(s.Id, 64)!,
            title = StorageHelpers.Truncate(s.Title, 512)!,
            exception_type = StorageHelpers.Truncate(s.ExceptionType, 256),
            culprit = StorageHelpers.Truncate(s.Culprit, 512)!,
            service_name = StorageHelpers.Truncate(s.ServiceName, 128)!,
            environment = StorageHelpers.Truncate(s.Environment, 64)!,
            status = (int)s.Status,
            level = (int)s.Level,
            first_seen_at = FormatDorisUtc(s.FirstSeenAt),
            last_seen_at = FormatDorisUtc(s.LastSeenAt),
            snooze_until = FormatDorisUtc(s.SnoozeUntil),
            total_occurrences = s.TotalOccurrences,
            affected_users = s.AffectedUsers,
            sample_event_id = StorageHelpers.Truncate(s.SampleEventId, 128)
        });
        return JsonSerializer.Serialize(rows, StreamLoadJsonOptions);
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter();
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("service_name", query.ServiceName);
        filter.Equal("environment", query.Environment);
        if (query.Status is { } status)
            filter.Add($"status = {filter.Bind("status", (int)status)}");
        else if (query.ActiveOnly)
            filter.Add("status = 0");
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            filter.Add("(title LIKE @q OR culprit LIKE @q OR exception_type LIKE @q)");
            filter.Parameters.Add("q", $"%{EscapeLike(query.Search.Trim())}%");
        }

        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at DESC, id DESC",
            "affected_users" => "affected_users DESC, total_occurrences DESC, last_seen_at DESC, id DESC",
            "first_seen" => "first_seen_at DESC, id DESC",
            _ => "last_seen_at DESC, id DESC"
        };

        const string cols = "id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id";
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<IssueStack>(db, cols, Tbl("sunlog_issue_stacks"), filter, order, page, size, ct);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueStack>(Command(
            $"SELECT id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id FROM {Tbl("sunlog_issue_stacks")} WHERE id = @stackId LIMIT 1",
            ct, new { stackId }));
    }

    public async Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_issue_stacks")} SET status = @status, snooze_until = @snoozeUntil WHERE id = @stackId",
            ct, new { stackId, status = (int)status, snoozeUntil = status == IssueStatus.Ignored ? FormatDorisUtc(snoozeUntil) : null }));
    }

    public async Task<long> GetOpenIssueCountAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds = null,
        string? environment = null,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return 0;
        var filter = new SqlFilter();
        filter.Projects(projectId, allowedProjectIds);
        filter.Equal("environment", environment);
        filter.Add("status = 0");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteScalarAsync<long>(Command($"SELECT COUNT(*) FROM {Tbl("sunlog_issue_stacks")}{filter.Where}", ct, filter.Parameters));
    }

    public async Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter();
        f.Equal("project_id", projectId);
        f.Add("created_at_ms > 0");
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
    }

    // -------------------------------------------------------------------------
    // Issue Activities
    // -------------------------------------------------------------------------

    public async Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_issue_activities")} (
                id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at, created_at_ms)
            VALUES (
                @Id, @ProjectId, @IssueId, @ActivityType, @ActorUserId, @ActorName, @Content, @CreatedAt, @CreatedAtMs)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(activity.Id, 64)!,
            ProjectId = StorageHelpers.Truncate(activity.ProjectId, 64)!,
            IssueId = StorageHelpers.Truncate(activity.IssueId, 64)!,
            ActivityType = StorageHelpers.Truncate(activity.ActivityType, 32)!,
            ActorUserId = StorageHelpers.Truncate(activity.ActorUserId, 64),
            ActorName = StorageHelpers.Truncate(activity.ActorName, 128)!,
            activity.Content,
            CreatedAt = FormatDorisUtc(activity.CreatedAt),
            CreatedAtMs = activity.CreatedAt.ToUnixTimeMilliseconds()
        }));
        return activity;
    }

    public async Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM {Tbl("sunlog_issue_activities")} WHERE issue_id = @issueId ORDER BY created_at_ms ASC, id ASC LIMIT @capped",
            ct, new { issueId, capped }))).AsList();
    }

    public async Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default)
    {
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId LIMIT 1",
            ct, new { activityId }));
    }

    public async Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var exists = await db.ExecuteScalarAsync<long>(Command(
            $"SELECT COUNT(*) FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId", ct, new { activityId }));
        if (exists == 0) return false;
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId", ct, new { activityId }));
        return true;
    }

    // -------------------------------------------------------------------------
    // Saved Views (explicit CAST(is_shared AS INT) avoids Doris TINYINT/sbyte -> bool cast issues)
    // -------------------------------------------------------------------------

    private const string SavedViewSelectCols =
        "id AS Id, user_id AS UserId, project_id AS ProjectId, name AS Name, query_json AS QueryJson, " +
        "CAST(is_shared AS INT) AS IsShared, created_at AS CreatedAt";

    private sealed class DorisSavedViewRow
    {
        public string Id { get; init; } = string.Empty;
        public string UserId { get; init; } = string.Empty;
        public string? ProjectId { get; init; }
        public string Name { get; init; } = string.Empty;
        public string QueryJson { get; init; } = "{}";
        public int IsShared { get; init; }
        public DateTimeOffset CreatedAt { get; init; }

        public SavedLogView ToSavedView() => new()
        {
            Id = Id, UserId = UserId, ProjectId = ProjectId, Name = Name,
            QueryJson = QueryJson, IsShared = IsShared != 0, CreatedAt = CreatedAt
        };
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

    // -------------------------------------------------------------------------
    // Settings
    // -------------------------------------------------------------------------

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

    // -------------------------------------------------------------------------
    // Alert Rules & Deliveries
    // -------------------------------------------------------------------------

    private const string AlertRuleSelectCols =
        "id AS Id, project_id AS ProjectId, name AS Name, trigger_type AS TriggerType, window_minutes AS WindowMinutes, " +
        "threshold AS Threshold, cooldown_minutes AS CooldownMinutes, channel_type AS ChannelType, webhook_url AS WebhookUrl, " +
        "webhook_secret AS WebhookSecret, environment AS Environment, min_level AS MinLevel, service_name AS ServiceName, " +
        "CAST(enabled AS INT) AS Enabled, last_triggered_at AS LastTriggeredAt";

    private sealed class DorisAlertRuleRow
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
        public int? MinLevel { get; init; }
        public string? ServiceName { get; init; }
        public int Enabled { get; init; }
        public DateTimeOffset? LastTriggeredAt { get; init; }

        public AlertRule ToAlertRule() => new()
        {
            Id = Id, ProjectId = ProjectId, Name = Name, TriggerType = (AlertTriggerType)TriggerType,
            WindowMinutes = WindowMinutes, Threshold = Threshold, CooldownMinutes = CooldownMinutes,
            ChannelType = ChannelType, WebhookUrl = WebhookUrl, WebhookSecret = WebhookSecret,
            Environment = Environment, MinLevel = MinLevel.HasValue ? (LogEventLevel)MinLevel.Value : null,
            ServiceName = ServiceName, Enabled = Enabled != 0, LastTriggeredAt = LastTriggeredAt
        };
    }

    private const string AlertDeliverySelectCols =
        "id AS Id, rule_id AS RuleId, rule_name AS RuleName, project_id AS ProjectId, issue_id AS IssueId, " +
        "issue_title AS IssueTitle, channel_type AS ChannelType, trigger_reason AS TriggerReason, " +
        "CAST(success AS INT) AS Success, status_code AS StatusCode, message AS Message, sent_at AS SentAt";

    private sealed class DorisAlertDeliveryRow
    {
        public string Id { get; init; } = string.Empty;
        public string RuleId { get; init; } = string.Empty;
        public string RuleName { get; init; } = string.Empty;
        public string ProjectId { get; init; } = string.Empty;
        public string? IssueId { get; init; }
        public string? IssueTitle { get; init; }
        public string ChannelType { get; init; } = "webhook";
        public string TriggerReason { get; init; } = string.Empty;
        public int Success { get; init; }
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

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var where = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id = '*' OR project_id = @projectId";
        var rows = await db.QueryAsync<DorisAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {Tbl("sunlog_alert_rules")} {where} ORDER BY name",
            ct, new { projectId }));
        return rows.Select(r => r.ToAlertRule()).ToList();
    }

    public async Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<DorisAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {Tbl("sunlog_alert_rules")} WHERE id = @ruleId LIMIT 1",
            ct, new { ruleId }));
        return row?.ToAlertRule();
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_alert_rules")} (
                id, project_id, name, trigger_type, window_minutes, threshold,
                cooldown_minutes, channel_type, webhook_url, webhook_secret,
                environment, min_level, service_name, enabled, last_triggered_at)
            VALUES (
                @Id, @ProjectId, @Name, @TriggerType, @WindowMinutes, @Threshold,
                @CooldownMinutes, @ChannelType, @WebhookUrl, @WebhookSecret,
                @Environment, @MinLevel, @ServiceName, @Enabled, @LastTriggeredAt)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(rule.Id, 64)!,
            ProjectId = StorageHelpers.Truncate(rule.ProjectId, 64)!,
            Name = StorageHelpers.Truncate(rule.Name, 128)!,
            TriggerType = (int)rule.TriggerType,
            rule.WindowMinutes,
            rule.Threshold,
            rule.CooldownMinutes,
            ChannelType = StorageHelpers.Truncate(rule.ChannelType, 32)!,
            WebhookUrl = StorageHelpers.Truncate(rule.WebhookUrl, 1024)!,
            WebhookSecret = StorageHelpers.Truncate(rule.WebhookSecret, 512),
            Environment = StorageHelpers.Truncate(rule.Environment, 128),
            MinLevel = rule.MinLevel.HasValue ? (int?)rule.MinLevel.Value : null,
            ServiceName = StorageHelpers.Truncate(rule.ServiceName, 128),
            Enabled = rule.Enabled ? 1 : 0,
            LastTriggeredAt = FormatDorisUtc(rule.LastTriggeredAt)
        }));
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_alert_rules")} WHERE id = @ruleId", ct, new { ruleId }));
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_alert_rules")} SET last_triggered_at = @at WHERE id = @ruleId",
            ct, new { at = FormatDorisUtc(triggeredAt), ruleId }));
    }

    public async Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_alert_deliveries")} (
                project_id, sent_at_ms, id, rule_id, rule_name, issue_id, issue_title, channel_type,
                trigger_reason, success, status_code, message, sent_at)
            VALUES (
                @ProjectId, @SentAtMs, @Id, @RuleId, @RuleName, @IssueId, @IssueTitle, @ChannelType,
                @TriggerReason, @Success, @StatusCode, @Message, @SentAt)
            """, ct, new
        {
            ProjectId = StorageHelpers.Truncate(record.ProjectId, 64)!,
            SentAtMs = record.SentAt.ToUnixTimeMilliseconds(),
            Id = StorageHelpers.Truncate(record.Id, 64)!,
            RuleId = StorageHelpers.Truncate(record.RuleId, 64)!,
            RuleName = StorageHelpers.Truncate(record.RuleName, 128)!,
            IssueId = StorageHelpers.Truncate(record.IssueId, 64),
            IssueTitle = StorageHelpers.Truncate(record.IssueTitle, 512),
            ChannelType = StorageHelpers.Truncate(record.ChannelType, 32)!,
            TriggerReason = StorageHelpers.Truncate(record.TriggerReason, 256)!,
            Success = record.Success ? 1 : 0,
            record.StatusCode,
            Message = StorageHelpers.Truncate(record.Message, 512)!,
            SentAt = FormatDorisUtc(record.SentAt)
        }));
    }

    public async Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter();
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("rule_id", query.RuleId);
        if (query.Success.HasValue)
            filter.Add($"success = {filter.Bind("success", query.Success.Value ? 1 : 0)}");

        await using var db = await OpenAsync(ct);
        var raw = await ReadPageAsync<DorisAlertDeliveryRow>(db, AlertDeliverySelectCols, Tbl("sunlog_alert_deliveries"), filter, "sent_at_ms DESC, id DESC", page, size, ct);
        return new(raw.Items.Select(r => r.ToRecord()).ToList(), raw.TotalCount, raw.Page, raw.PageSize);
    }

    public async Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command(
            $"DELETE FROM {Tbl("sunlog_alert_deliveries")} WHERE sent_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() }));
    }

    // -------------------------------------------------------------------------
    // Audit Logs
    // -------------------------------------------------------------------------

    public async Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_audit_logs")} (
                created_at_ms, id, actor_user_id, actor_username, action, target_type, target_id, project_id, summary, client_ip, created_at)
            VALUES (
                @CreatedAtMs, @Id, @ActorUserId, @ActorUsername, @Action, @TargetType, @TargetId, @ProjectId, @Summary, @ClientIp, @CreatedAt)
            """, ct, new
        {
            CreatedAtMs = record.CreatedAt.ToUnixTimeMilliseconds(),
            Id = StorageHelpers.Truncate(record.Id, 64)!,
            ActorUserId = StorageHelpers.Truncate(record.ActorUserId, 64),
            ActorUsername = StorageHelpers.Truncate(record.ActorUsername, 64)!,
            Action = StorageHelpers.Truncate(record.Action, 64)!,
            TargetType = StorageHelpers.Truncate(record.TargetType, 32)!,
            TargetId = StorageHelpers.Truncate(record.TargetId, 128),
            ProjectId = StorageHelpers.Truncate(record.ProjectId, 64),
            Summary = StorageHelpers.Truncate(record.Summary, 512)!,
            ClientIp = StorageHelpers.Truncate(record.ClientIp, 64),
            CreatedAt = FormatDorisUtc(record.CreatedAt)
        }));
    }

    public async Task<PagedResult<AuditLogRecord>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        var filter = new SqlFilter();
        filter.Equal("action", query.Action);
        filter.Equal("actor_username", query.ActorUsername);
        filter.Equal("project_id", query.ProjectId);

        const string cols = "id, actor_user_id, actor_username, action, target_type, target_id, project_id, summary, client_ip, created_at";
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<AuditLogRecord>(db, cols, Tbl("sunlog_audit_logs"), filter, "created_at_ms DESC, id DESC", page, size, ct);
    }

    public async Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command(
            $"DELETE FROM {Tbl("sunlog_audit_logs")} WHERE created_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() }));
    }

    // -------------------------------------------------------------------------
    // Users, RBAC & Personal MCP Tokens
    // -------------------------------------------------------------------------

    private const string UserSelectCols =
        "id AS Id, username AS Username, display_name AS DisplayName, email AS Email, password_hash AS PasswordHash, " +
        "role AS Role, CAST(enabled AS INT) AS Enabled, CAST(must_change_password AS INT) AS MustChangePassword, " +
        "project_ids_json AS ProjectIdsJson, created_at AS CreatedAt, last_login_at AS LastLoginAt";

    private sealed class DorisUserRow
    {
        public string Id { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string? Email { get; init; }
        public string PasswordHash { get; init; } = string.Empty;
        public int Role { get; init; }
        public int Enabled { get; init; }
        public int MustChangePassword { get; init; }
        public string? ProjectIdsJson { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? LastLoginAt { get; init; }

        public UserAccount ToUserAccount() => new()
        {
            Id = Id,
            Username = Username,
            DisplayName = DisplayName,
            Email = Email,
            PasswordHash = PasswordHash,
            Role = (UserRole)Role,
            Enabled = Enabled != 0,
            MustChangePassword = MustChangePassword != 0,
            ProjectIds = DeserializeProjectIds(ProjectIdsJson),
            CreatedAt = CreatedAt,
            LastLoginAt = LastLoginAt
        };
    }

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

    private async Task DeleteByKeysChunkedAsync(DbConnection db, string table, string keyColumn, List<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0) return;
        foreach (var chunk in keys.Distinct(StringComparer.Ordinal).Chunk(200))
        {
            var f = new SqlFilter();
            f.In(keyColumn, chunk);
            await db.ExecuteAsync(Command($"DELETE FROM {Tbl(table)}{f.Where}", ct, f.Parameters));
        }
    }
}
