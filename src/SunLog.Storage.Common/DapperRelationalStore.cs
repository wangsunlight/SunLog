using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Storage.Common;

/// <summary>Metadata operations shared by SQLite, MySQL and PostgreSQL.</summary>
public abstract partial class DapperRelationalStore(string providerName)
    : DapperEventStore(providerName), ISunLogMetadataStore, IDisposable
{
    private readonly SemaphoreSlim? _writer = providerName == "sqlite" ? new(1, 1) : null;
    protected abstract string SchemaSql { get; }

    public void Dispose() => _writer?.Dispose();

    protected async Task<T> RunSerializedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (_writer is not null) await _writer.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            _writer?.Release();
        }
    }

    // Serialize writes only for SQLite. Acquire the gate before opening a connection.
    protected Task<T> WriteAsync<T>(Func<DbConnection, Task<T>> work, CancellationToken ct)
        => RunSerializedAsync(async () =>
        {
            await using var db = await OpenAsync(ct);
            return await work(db);
        }, ct);

    protected Task<T> InTransactionAsync<T>(Func<DbConnection, DbTransaction, Task<T>> work, CancellationToken ct)
        => WriteAsync(async db =>
        {
            await using var tx = await db.BeginTransactionAsync(ct);
            var result = await work(db, tx);
            await tx.CommitAsync(ct);
            return result;
        }, ct);

    private Task ExecuteWriteAsync(string sql, object args, CancellationToken ct)
        => WriteAsync(db => db.ExecuteAsync(Command(sql, ct, args)), ct);

    // Keep the existing SQLite ISO format and use native UTC timestamps elsewhere.
    private object? Time(DateTimeOffset? value)
    {
        if (value is null) return null;
        return ProviderName == "sqlite" ? value.Value.ToUniversalTime().ToString("O") : value.Value.UtcDateTime;
    }

    // Only static column lists from this class are used to build the dialect-specific clause.
    private string OnConflict(string key, params string[] columns)
    {
        if (ProviderName == "mysql")
            return "ON DUPLICATE KEY UPDATE " + string.Join(", ", columns.Select(c => $"{c}=VALUES({c})"));
        return $"ON CONFLICT ({key}) DO UPDATE SET " + string.Join(", ", columns.Select(c => $"{c}=excluded.{c}"));
    }

    protected async Task ApplySchemaAndSeedAsync(DbConnection db, CancellationToken ct)
    {
        if (ProviderName == "mysql")
        {
            foreach (var sql in SchemaSql.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                await db.ExecuteAsync(Command(sql, ct));
        }
        else
        {
            await db.ExecuteAsync(Command(SchemaSql, ct));
        }

        if (await db.ExecuteScalarAsync<long>(Command("SELECT COUNT(*) FROM sunlog_projects", ct)) == 0)
        {
            await SaveProjectAsync(db, new ProjectInfo
            {
                Id = "proj-default", Name = "默认示例项目", Slug = "default",
                Platform = "universal", ApiKey = "sl_demo_default_key_sunlog"
            }, ct);
        }
    }

    public override Task InitializeAsync(CancellationToken ct = default)
        => WriteAsync(async db =>
        {
            await ApplySchemaAndSeedAsync(db, ct);
            return true;
        }, ct);

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<ProjectInfo>(Command("SELECT * FROM sunlog_projects ORDER BY created_at", ct))).AsList();
    }

    public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
        => FindProjectAsync("id", projectId, ct);

    public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
        => FindProjectAsync("api_key", apiKey, ct);

    private async Task<ProjectInfo?> FindProjectAsync(string column, string value, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<ProjectInfo>(Command(
            $"SELECT * FROM sunlog_projects WHERE {column} = @value", ct, new { value }));
    }

    public Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default)
        => WriteAsync(db => SaveProjectAsync(db, project, ct), ct);

    private async Task<ProjectInfo> SaveProjectAsync(DbConnection db, ProjectInfo project, CancellationToken ct)
    {
        var sql = $"""
            INSERT INTO sunlog_projects (id, name, slug, platform, api_key, retention_days, daily_event_quota, created_at)
            VALUES (@Id, @Name, @Slug, @Platform, @ApiKey, @RetentionDays, @DailyEventQuota, @CreatedAt)
            {OnConflict("id", "name", "slug", "platform", "api_key", "retention_days", "daily_event_quota")}
            """;
        await db.ExecuteAsync(Command(sql, ct, new
        {
            project.Id, project.Name, project.Slug, project.Platform, project.ApiKey,
            project.RetentionDays, project.DailyEventQuota, CreatedAt = Time(project.CreatedAt)
        }));
        return project;
    }

    public Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
        => InTransactionAsync(async (db, tx) =>
        {
            var args = new { projectId };
            if (ProviderName == "sqlite")
            {
                await db.ExecuteAsync(Command("""
                    DELETE FROM sunlog_events_fts WHERE event_id IN
                    (SELECT id FROM sunlog_events WHERE project_id = @projectId)
                    """, ct, args, tx));
            }
            var names = SettingColumns;
            var esc = StorageHelpers.LikeEscapeLiteral(ProviderName);
            await db.ExecuteAsync(Command(
                $"DELETE FROM sunlog_settings WHERE {names.Key} LIKE @cdPattern ESCAPE '{esc}'",
                ct, new { cdPattern = $"alert_cd:%:{EscapeLike(projectId)}:%" }, tx));

            foreach (var statement in new[]
            {
                "DELETE FROM sunlog_user_projects WHERE project_id = @projectId",
                "DELETE FROM sunlog_stack_events WHERE project_id = @projectId",
                "DELETE FROM sunlog_stack_users WHERE stack_id IN (SELECT id FROM sunlog_issue_stacks WHERE project_id = @projectId)",
                "DELETE FROM sunlog_issue_activities WHERE project_id = @projectId",
                "DELETE FROM sunlog_issue_stacks WHERE project_id = @projectId",
                "DELETE FROM sunlog_saved_views WHERE project_id = @projectId",
                "DELETE FROM sunlog_alert_deliveries WHERE project_id = @projectId",
                "DELETE FROM sunlog_alert_rules WHERE project_id = @projectId",
                "DELETE FROM sunlog_events WHERE project_id = @projectId",
                "DELETE FROM sunlog_projects WHERE id = @projectId"
            })
                await db.ExecuteAsync(Command(statement, ct, args, tx));
            return true;
        }, ct);

    public Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
        => WriteAsync(async db =>
        {
            var f = new SqlFilter();
            f.Equal("project_id", projectId);
            f.Add("created_at_ms > 0");
            f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
            return (long)await db.ExecuteAsync(Command($"DELETE FROM sunlog_stack_events{f.Where}", ct, f.Parameters));
        }, ct);

    public override Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
        => InTransactionAsync(async (db, tx) =>
        {
            var f = new SqlFilter();
            f.Equal("project_id", projectId);
            f.Add($"timestamp_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
            if (ProviderName == "sqlite")
            {
                var sql = $"DELETE FROM sunlog_events_fts WHERE event_id IN (SELECT id FROM sunlog_events{f.Where})";
                await db.ExecuteAsync(Command(sql, ct, f.Parameters, tx));
            }
            return (long)await db.ExecuteAsync(Command($"DELETE FROM sunlog_events{f.Where}", ct, f.Parameters, tx));
        }, ct);

    private (string Key, string Value) SettingColumns
        => ProviderName == "sqlite" ? ("key", "value") : ("setting_key", "setting_value");

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        var names = SettingColumns;
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<string>(Command(
            $"SELECT {names.Value} FROM sunlog_settings WHERE {names.Key} = @key", ct, new { key }));
    }

    public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        var names = SettingColumns;
        return ExecuteWriteAsync($"""
            INSERT INTO sunlog_settings ({names.Key}, {names.Value}) VALUES (@key, @value)
            {OnConflict(names.Key, names.Value)}
            """, new { key, value }, ct);
    }

    public Task<bool> TrySetSettingIfAbsentAsync(string key, string value, CancellationToken ct = default)
    {
        var names = SettingColumns;
        var sql = ProviderName == "mysql"
            ? $"INSERT IGNORE INTO sunlog_settings ({names.Key}, {names.Value}) VALUES (@key, @value)"
            : $"INSERT INTO sunlog_settings ({names.Key}, {names.Value}) VALUES (@key, @value) ON CONFLICT ({names.Key}) DO NOTHING";
        return WriteAsync(async db => await db.ExecuteAsync(Command(sql, ct, new { key, value })) > 0, ct);
    }

    public Task DeleteSettingsByPrefixAsync(string prefix, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(prefix)) return Task.CompletedTask;
        var names = SettingColumns;
        var esc = StorageHelpers.LikeEscapeLiteral(ProviderName);
        return ExecuteWriteAsync(
            $"DELETE FROM sunlog_settings WHERE {names.Key} LIKE @pattern ESCAPE '{esc}'",
            new { pattern = $"{EscapeLike(prefix)}%" }, ct);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var where = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id = '*' OR project_id = @projectId";
        return (await db.QueryAsync<AlertRule>(Command(
            $"SELECT * FROM sunlog_alert_rules {where} ORDER BY name", ct, new { projectId }))).AsList();
    }

    public async Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<AlertRule>(Command(
            "SELECT * FROM sunlog_alert_rules WHERE id = @ruleId", ct, new { ruleId }));
    }

    public Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
        => ExecuteWriteAsync($"""
            INSERT INTO sunlog_alert_rules (id, project_id, name, trigger_type, window_minutes, threshold,
                cooldown_minutes, channel_type, webhook_url, webhook_secret, environment, min_level, service_name, enabled, last_triggered_at)
            VALUES (@Id, @ProjectId, @Name, @TriggerType, @WindowMinutes, @Threshold,
                @CooldownMinutes, @ChannelType, @WebhookUrl, @WebhookSecret, @Environment, @MinLevel, @ServiceName, @Enabled, @LastTriggeredAt)
            {OnConflict("id", "project_id", "name", "trigger_type", "window_minutes", "threshold",
                "cooldown_minutes", "channel_type", "webhook_url", "webhook_secret", "environment", "min_level", "service_name", "enabled")}
            """, new
            {
                rule.Id, rule.ProjectId, rule.Name, rule.TriggerType, rule.WindowMinutes, rule.Threshold,
                rule.CooldownMinutes, rule.ChannelType, rule.WebhookUrl, rule.WebhookSecret,
                rule.Environment, rule.MinLevel, rule.ServiceName, rule.Enabled, LastTriggeredAt = Time(rule.LastTriggeredAt)
            }, ct);

    public Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
        => ExecuteWriteAsync("DELETE FROM sunlog_alert_rules WHERE id = @ruleId", new { ruleId }, ct);

    public Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
        => ExecuteWriteAsync("UPDATE sunlog_alert_rules SET last_triggered_at = @at WHERE id = @ruleId",
            new { at = Time(triggeredAt), ruleId }, ct);

    public Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default)
        => ExecuteWriteAsync("""
            INSERT INTO sunlog_alert_deliveries (
                id, rule_id, rule_name, project_id, issue_id, issue_title, channel_type,
                trigger_reason, success, status_code, message, sent_at, sent_at_ms)
            VALUES (
                @Id, @RuleId, @RuleName, @ProjectId, @IssueId, @IssueTitle, @ChannelType,
                @TriggerReason, @Success, @StatusCode, @Message, @SentAt, @SentAtMs)
            """, new
            {
                record.Id,
                record.RuleId,
                RuleName = Limit(record.RuleName, 128),
                record.ProjectId,
                record.IssueId,
                IssueTitle = Limit(record.IssueTitle, 512),
                record.ChannelType,
                TriggerReason = Limit(record.TriggerReason, 256),
                record.Success,
                record.StatusCode,
                Message = Limit(record.Message, 512),
                SentAt = Time(record.SentAt),
                SentAtMs = record.SentAt.ToUnixTimeMilliseconds()
            }, ct);

    public async Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter();
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("rule_id", query.RuleId);
        if (query.Success.HasValue)
        {
            var val = ProviderName == "postgres" ? (object)query.Success.Value : (query.Success.Value ? 1 : 0);
            filter.Add($"success = {filter.Bind("success", val)}");
        }

        const string cols = "id, rule_id, rule_name, project_id, issue_id, issue_title, channel_type, trigger_reason, success, status_code, message, sent_at";
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<AlertDeliveryRecord>(db, cols, "sunlog_alert_deliveries", filter, "sent_at_ms DESC, id DESC", page, size, ct);
    }

    public Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
        => WriteAsync(async db => (long)await db.ExecuteAsync(Command(
            "DELETE FROM sunlog_alert_deliveries WHERE sent_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() })), ct);

    public async Task<List<SavedLogView>> GetSavedViewsAsync(
        string userId,
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default)
    {
        var f = new SqlFilter();
        var sharedVal = ProviderName == "postgres" ? (object)true : 1;
        f.Add($"(user_id = {f.Bind("uid", userId)} OR is_shared = {f.Bind("shared", sharedVal)})");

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

        const string cols = "id, user_id, project_id, name, query_json, is_shared, created_at";
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<SavedLogView>(Command(
            $"SELECT {cols} FROM sunlog_saved_views{f.Where} ORDER BY is_shared DESC, created_at_ms DESC LIMIT 100",
            ct, f.Parameters))).AsList();
    }

    public async Task<SavedLogView?> GetSavedViewByIdAsync(string viewId, CancellationToken ct = default)
    {
        const string cols = "id, user_id, project_id, name, query_json, is_shared, created_at";
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<SavedLogView>(Command(
            $"SELECT {cols} FROM sunlog_saved_views WHERE id = @viewId", ct, new { viewId }));
    }

    public Task<SavedLogView> UpsertSavedViewAsync(SavedLogView view, CancellationToken ct = default)
        => WriteAsync(async db =>
        {
            var sql = $"""
                INSERT INTO sunlog_saved_views (id, user_id, project_id, name, query_json, is_shared, created_at, created_at_ms)
                VALUES (@Id, @UserId, @ProjectId, @Name, @QueryJson, @IsShared, @CreatedAt, @CreatedAtMs)
                {OnConflict("id", "project_id", "name", "query_json", "is_shared")}
                """;
            await db.ExecuteAsync(Command(sql, ct, new
            {
                view.Id,
                view.UserId,
                ProjectId = string.IsNullOrWhiteSpace(view.ProjectId) ? null : Limit(view.ProjectId.Trim(), 64),
                Name = Limit(view.Name.Trim(), 128),
                view.QueryJson,
                view.IsShared,
                CreatedAt = Time(view.CreatedAt),
                CreatedAtMs = view.CreatedAt.ToUnixTimeMilliseconds()
            }));
            return view;
        }, ct);

    public Task<bool> DeleteSavedViewAsync(string viewId, CancellationToken ct = default)
        => WriteAsync(async db => await db.ExecuteAsync(Command(
            "DELETE FROM sunlog_saved_views WHERE id = @viewId", ct, new { viewId })) > 0, ct);

    public Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default)
        => ExecuteWriteAsync("""
            INSERT INTO sunlog_audit_logs (
                id, actor_user_id, actor_username, action, target_type, target_id, project_id, summary, client_ip, created_at, created_at_ms)
            VALUES (
                @Id, @ActorUserId, @ActorUsername, @Action, @TargetType, @TargetId, @ProjectId, @Summary, @ClientIp, @CreatedAt, @CreatedAtMs)
            """, new
            {
                record.Id,
                record.ActorUserId,
                ActorUsername = Limit(record.ActorUsername, 64),
                Action = Limit(record.Action, 64),
                TargetType = Limit(record.TargetType, 32),
                TargetId = Limit(record.TargetId, 128),
                ProjectId = Limit(record.ProjectId, 64),
                Summary = Limit(record.Summary, 512),
                ClientIp = Limit(record.ClientIp, 64),
                CreatedAt = Time(record.CreatedAt),
                CreatedAtMs = record.CreatedAt.ToUnixTimeMilliseconds()
            }, ct);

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
        return await ReadPageAsync<AuditLogRecord>(db, cols, "sunlog_audit_logs", filter, "created_at_ms DESC, id DESC", page, size, ct);
    }

    public Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
        => WriteAsync(async db => (long)await db.ExecuteAsync(Command(
            "DELETE FROM sunlog_audit_logs WHERE created_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() })), ct);
}
