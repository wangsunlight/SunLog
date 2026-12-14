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

    // Serialize writes only for SQLite. Acquire the gate before opening a connection.
    protected async Task<T> WriteAsync<T>(Func<DbConnection, Task<T>> work, CancellationToken ct)
    {
        if (_writer is not null) await _writer.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);
            return await work(db);
        }
        finally
        {
            _writer?.Release();
        }
    }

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

    public override Task InitializeAsync(CancellationToken ct = default)
        => WriteAsync(async db =>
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

            await EnsureStackEventsTimestampColumnAsync(db, ct);

            if (await db.ExecuteScalarAsync<long>(Command("SELECT COUNT(*) FROM sunlog_projects", ct)) == 0)
            {
                await SaveProjectAsync(db, new ProjectInfo
                {
                    Id = "proj-default", Name = "默认示例项目", Slug = "default",
                    Platform = "universal", ApiKey = "sl_demo_default_key_sunlog"
                }, ct);
            }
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
            INSERT INTO sunlog_projects (id, name, slug, platform, api_key, retention_days, created_at)
            VALUES (@Id, @Name, @Slug, @Platform, @ApiKey, @RetentionDays, @CreatedAt)
            {OnConflict("id", "name", "slug", "platform", "api_key", "retention_days")}
            """;
        await db.ExecuteAsync(Command(sql, ct, new
        {
            project.Id, project.Name, project.Slug, project.Platform, project.ApiKey,
            project.RetentionDays, CreatedAt = Time(project.CreatedAt)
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
            var esc = ProviderName == "mysql" ? "\\\\" : "\\";
            await db.ExecuteAsync(Command(
                $"DELETE FROM sunlog_settings WHERE {names.Key} LIKE @cdPattern ESCAPE '{esc}'",
                ct, new { cdPattern = $"alert_cd:%:{EscapeLike(projectId)}:%" }, tx));

            foreach (var statement in new[]
            {
                "DELETE FROM sunlog_user_projects WHERE project_id = @projectId",
                "DELETE FROM sunlog_stack_events WHERE project_id = @projectId",
                "DELETE FROM sunlog_stack_users WHERE stack_id IN (SELECT id FROM sunlog_issue_stacks WHERE project_id = @projectId)",
                "DELETE FROM sunlog_issue_stacks WHERE project_id = @projectId",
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
        var esc = ProviderName == "mysql" ? "\\\\" : "\\";
        return ExecuteWriteAsync(
            $"DELETE FROM sunlog_settings WHERE {names.Key} LIKE @pattern ESCAPE '{esc}'",
            new { pattern = $"{EscapeLike(prefix)}%" }, ct);
    }

    private async Task EnsureStackEventsTimestampColumnAsync(DbConnection db, CancellationToken ct)
    {
        // Idempotently add created_at_ms to pre-existing sunlog_stack_events tables so TTL purge works on upgraded DBs
        try
        {
            var ddl = ProviderName == "sqlite"
                ? "ALTER TABLE sunlog_stack_events ADD COLUMN created_at_ms INTEGER NOT NULL DEFAULT 0"
                : "ALTER TABLE sunlog_stack_events ADD COLUMN created_at_ms BIGINT NOT NULL DEFAULT 0";
            await db.ExecuteAsync(Command(ddl, ct));
        }
        catch
        {
            // Column already exists
        }
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var where = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id = '*' OR project_id = @projectId";
        return (await db.QueryAsync<AlertRule>(Command(
            $"SELECT * FROM sunlog_alert_rules {where} ORDER BY name", ct, new { projectId }))).AsList();
    }

    public Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
        => ExecuteWriteAsync($"""
            INSERT INTO sunlog_alert_rules (id, project_id, name, trigger_type, window_minutes, threshold,
                cooldown_minutes, channel_type, webhook_url, enabled, last_triggered_at)
            VALUES (@Id, @ProjectId, @Name, @TriggerType, @WindowMinutes, @Threshold,
                @CooldownMinutes, @ChannelType, @WebhookUrl, @Enabled, @LastTriggeredAt)
            {OnConflict("id", "project_id", "name", "trigger_type", "window_minutes", "threshold",
                "cooldown_minutes", "channel_type", "webhook_url", "enabled")}
            """, new
            {
                rule.Id, rule.ProjectId, rule.Name, rule.TriggerType, rule.WindowMinutes, rule.Threshold,
                rule.CooldownMinutes, rule.ChannelType, rule.WebhookUrl, rule.Enabled, LastTriggeredAt = Time(rule.LastTriggeredAt)
            }, ct);

    public Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
        => ExecuteWriteAsync("DELETE FROM sunlog_alert_rules WHERE id = @ruleId", new { ruleId }, ct);

    public Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
        => ExecuteWriteAsync("UPDATE sunlog_alert_rules SET last_triggered_at = @at WHERE id = @ruleId",
            new { at = Time(triggeredAt), ruleId }, ct);
}
