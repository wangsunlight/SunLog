using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Storage.Common;

namespace SunLog.Storage.Sqlite;

/// <summary>
/// Default SQLite storage provider (WAL + FTS5 full-text search)
/// implementing both metadata/issue lifecycle and event/log analytics.
/// </summary>
public sealed class SqliteSunLogStorage : DapperRelationalStore
{
    private readonly string _connectionString;
    private readonly string _targetFingerprint;
    private string? _jsonIterator;

    public SqliteSunLogStorage(string connectionString) : base("sqlite")
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString)
            ? "Data Source=data/sunlog.db;Cache=Shared"
            : connectionString;

        var csb = new SqliteConnectionStringBuilder(_connectionString);
        var normalizedTarget = string.IsNullOrWhiteSpace(csb.DataSource) ||
            string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            ? _connectionString
            : Path.GetFullPath(csb.DataSource);
        _targetFingerprint = StorageHelpers.ComputeTargetFingerprint("sqlite", normalizedTarget);

        EnsureDirectoryExists(csb);
    }

    public override string TargetFingerprint => _targetFingerprint;

    private static void EnsureDirectoryExists(SqliteConnectionStringBuilder csb)
    {
        if (!string.IsNullOrWhiteSpace(csb.DataSource) &&
            !string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(csb.DataSource));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
    }

    protected override DbConnection CreateConnection() => new SqliteConnection(_connectionString);

    protected override async Task ConfigureSchemaConnectionAsync(DbConnection db, CancellationToken ct)
    {
        // Prefer WAL for high-concurrency throughput on native filesystems; automatically fall back
        // to DELETE journal mode on bind mounts (e.g. Docker Desktop Windows, NFS, SMB) that reject
        // SQLite WAL shared-memory (-shm mmap) locking with SQLITE_IOERR (Error 10).
        try
        {
            await db.ExecuteAsync(Command("PRAGMA journal_mode=WAL;", ct));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 10 or 5 or 14)
        {
            await db.ExecuteAsync(Command("PRAGMA journal_mode=DELETE;", ct));
        }

        await db.ExecuteAsync(Command("PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-32000;", ct));
    }

    protected override string SchemaSql => """
        CREATE TABLE IF NOT EXISTS sunlog_projects (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            slug TEXT NOT NULL UNIQUE,
            platform TEXT NOT NULL,
            api_key TEXT NOT NULL UNIQUE,
            retention_days INTEGER NOT NULL DEFAULT 30,
            daily_event_quota INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_issue_stacks (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            stack_hash TEXT NOT NULL,
            title TEXT NOT NULL,
            exception_type TEXT,
            culprit TEXT NOT NULL,
            service_name TEXT NOT NULL,
            environment TEXT NOT NULL,
            status INTEGER NOT NULL,
            level INTEGER NOT NULL,
            first_seen_at TEXT NOT NULL,
            last_seen_at TEXT NOT NULL,
            snooze_until TEXT,
            total_occurrences INTEGER NOT NULL DEFAULT 1,
            affected_users INTEGER NOT NULL DEFAULT 0,
            sample_event_id TEXT,
            UNIQUE(project_id, stack_hash)
        );

        CREATE INDEX IF NOT EXISTS idx_stacks_project_status_last
            ON sunlog_issue_stacks(project_id, status, last_seen_at DESC);

        CREATE TABLE IF NOT EXISTS sunlog_issue_activities (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            issue_id TEXT NOT NULL,
            activity_type TEXT NOT NULL,
            actor_user_id TEXT,
            actor_name TEXT NOT NULL,
            content TEXT NOT NULL,
            created_at TEXT NOT NULL,
            created_at_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_issue_activities_issue_ts
            ON sunlog_issue_activities(issue_id, created_at_ms ASC);
        CREATE INDEX IF NOT EXISTS idx_issue_activities_project
            ON sunlog_issue_activities(project_id);

        CREATE TABLE IF NOT EXISTS sunlog_saved_views (
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL,
            project_id TEXT,
            name TEXT NOT NULL,
            query_json TEXT NOT NULL,
            is_shared INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            created_at_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_saved_views_user
            ON sunlog_saved_views(user_id, created_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_saved_views_shared
            ON sunlog_saved_views(is_shared, created_at_ms DESC);

        CREATE TABLE IF NOT EXISTS sunlog_stack_users (
            stack_id TEXT NOT NULL,
            user_key TEXT NOT NULL,
            PRIMARY KEY (stack_id, user_key)
        );

        CREATE TABLE IF NOT EXISTS sunlog_stack_events (
            event_id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            created_at_ms INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_stack_events_project ON sunlog_stack_events(project_id, created_at_ms);

        CREATE TABLE IF NOT EXISTS sunlog_alert_rules (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            name TEXT NOT NULL,
            trigger_type INTEGER NOT NULL,
            window_minutes INTEGER NOT NULL,
            threshold INTEGER NOT NULL,
            cooldown_minutes INTEGER NOT NULL,
            channel_type TEXT NOT NULL,
            webhook_url TEXT NOT NULL,
            webhook_secret TEXT,
            environment TEXT,
            min_level INTEGER,
            service_name TEXT,
            enabled INTEGER NOT NULL,
            last_triggered_at TEXT
        );

        CREATE TABLE IF NOT EXISTS sunlog_alert_deliveries (
            id TEXT PRIMARY KEY,
            rule_id TEXT NOT NULL,
            rule_name TEXT NOT NULL,
            project_id TEXT NOT NULL,
            issue_id TEXT,
            issue_title TEXT,
            channel_type TEXT NOT NULL,
            trigger_reason TEXT NOT NULL,
            success INTEGER NOT NULL,
            status_code INTEGER NOT NULL,
            message TEXT NOT NULL,
            sent_at TEXT NOT NULL,
            sent_at_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_alert_deliveries_proj_ts
            ON sunlog_alert_deliveries(project_id, sent_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_alert_deliveries_rule_ts
            ON sunlog_alert_deliveries(rule_id, sent_at_ms DESC);

        CREATE TABLE IF NOT EXISTS sunlog_users (
            id TEXT PRIMARY KEY,
            username TEXT NOT NULL UNIQUE,
            display_name TEXT NOT NULL,
            email TEXT,
            password_hash TEXT NOT NULL,
            role INTEGER NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 1,
            must_change_password INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            last_login_at TEXT
        );

        CREATE TABLE IF NOT EXISTS sunlog_user_projects (
            user_id TEXT NOT NULL,
            project_id TEXT NOT NULL,
            PRIMARY KEY (user_id, project_id)
        );

        CREATE TABLE IF NOT EXISTS sunlog_mcp_tokens (
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            token_hash TEXT NOT NULL UNIQUE,
            token_prefix TEXT NOT NULL,
            created_at TEXT NOT NULL,
            last_used_at TEXT
        );

        CREATE TABLE IF NOT EXISTS sunlog_settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_audit_logs (
            id TEXT PRIMARY KEY,
            actor_user_id TEXT,
            actor_username TEXT NOT NULL,
            action TEXT NOT NULL,
            target_type TEXT NOT NULL,
            target_id TEXT,
            project_id TEXT,
            summary TEXT NOT NULL,
            client_ip TEXT,
            created_at TEXT NOT NULL,
            created_at_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_audit_logs_ts ON sunlog_audit_logs(created_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_audit_logs_action_ts ON sunlog_audit_logs(action, created_at_ms DESC);

        CREATE TABLE IF NOT EXISTS sunlog_events (
            id TEXT PRIMARY KEY,
            timestamp_ms INTEGER NOT NULL,
            timestamp_iso TEXT NOT NULL,
            project_id TEXT NOT NULL,
            level INTEGER NOT NULL,
            event_type INTEGER NOT NULL,
            service_name TEXT NOT NULL,
            environment TEXT NOT NULL,
            release_version TEXT NOT NULL,
            stack_hash TEXT NOT NULL,
            trace_id TEXT,
            span_id TEXT,
            duration_ms REAL NOT NULL,
            user_id TEXT,
            user_email TEXT,
            message TEXT NOT NULL,
            exception_type TEXT,
            stack_trace TEXT,
            stack_frames_json TEXT NOT NULL,
            breadcrumbs_json TEXT NOT NULL,
            http_json TEXT,
            tags_json TEXT NOT NULL,
            properties_json TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_events_project_ts ON sunlog_events(project_id, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_events_proj_svc_ts ON sunlog_events(project_id, service_name, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_events_proj_env ON sunlog_events(project_id, environment);
        CREATE INDEX IF NOT EXISTS idx_events_stack_ts ON sunlog_events(stack_hash, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_events_trace ON sunlog_events(trace_id);
        CREATE INDEX IF NOT EXISTS idx_events_ts ON sunlog_events(timestamp_ms DESC);

        CREATE VIRTUAL TABLE IF NOT EXISTS sunlog_events_fts USING fts5(
            event_id UNINDEXED,
            message,
            exception_type,
            service_name,
            tags_text,
            tokenize='trigram'
        );
        """;

    private static async Task<string> ResolveJsonIteratorAsync(DbConnection db, DbTransaction tx, CancellationToken ct)
    {
        // JSON table functions can be available even when absent from pragma_module_list.
        try
        {
            await db.ExecuteAsync(Command("SELECT 1 FROM jsonb_each('[]') LIMIT 0", ct, tx: tx));
            return "jsonb_each";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table: jsonb_each"))
        {
            return "json_each";
        }
    }

    public override async Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return new(StringComparer.Ordinal);
        return await InTransactionAsync(async (db, tx) =>
        {
            _jsonIterator ??= await ResolveJsonIteratorAsync(db, tx, ct);

            // Transport rows as one bound JSON value per chunk instead of preparing 23 parameters per log.
            // RETURNING is the authority on which IDs to index, including when replaying an existing batch.
            var insert = $"""
                INSERT INTO sunlog_events (
                    id, timestamp_ms, timestamp_iso, project_id, level, event_type, service_name, environment,
                    release_version, stack_hash, trace_id, span_id, duration_ms, user_id, user_email,
                    message, exception_type, stack_trace, stack_frames_json, breadcrumbs_json, http_json,
                    tags_json, properties_json
                )
                SELECT json_extract(value, '$.id'), json_extract(value, '$.ms'), json_extract(value, '$.iso'), json_extract(value, '$.projectId'),
                       json_extract(value, '$.level'), json_extract(value, '$.eventType'), json_extract(value, '$.serviceName'), json_extract(value, '$.environment'),
                       json_extract(value, '$.release'), json_extract(value, '$.stackHash'), json_extract(value, '$.traceId'), json_extract(value, '$.spanId'),
                       json_extract(value, '$.durationMs'), json_extract(value, '$.userId'), json_extract(value, '$.userEmail'), json_extract(value, '$.message'),
                       json_extract(value, '$.exceptionType'), json_extract(value, '$.stackTrace'), json_extract(value, '$.stackFrames'),
                       json_extract(value, '$.breadcrumbs'), json_extract(value, '$.http'), json_extract(value, '$.tags'), json_extract(value, '$.properties')
                FROM {_jsonIterator}(@rows) WHERE true
                ON CONFLICT(id) DO NOTHING RETURNING id
                """;
            var index = $"""
                INSERT INTO sunlog_events_fts (event_id, message, exception_type, service_name, tags_text)
                SELECT json_extract(value, '$.id'), json_extract(value, '$.message'), json_extract(value, '$.exceptionType'),
                       json_extract(value, '$.serviceName'), json_extract(value, '$.tagsText')
                FROM {_jsonIterator}(@rows)
                """;
            var inserted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in events.DistinctBy(e => e.Id, StringComparer.Ordinal).Chunk(500))
            {
                ct.ThrowIfCancellationRequested();
                var rows = JsonSerializer.Serialize(chunk.Select(e => new
                {
                    e.Id, ms = e.Timestamp.ToUnixTimeMilliseconds(), iso = e.Timestamp.ToUniversalTime().ToString("O"),
                    e.ProjectId, level = (int)e.Level, eventType = (int)e.EventType, e.ServiceName, e.Environment,
                    e.Release, e.StackHash, e.TraceId, e.SpanId, e.DurationMs, e.UserId, e.UserEmail, e.Message,
                    e.ExceptionType, e.StackTrace, e.StackFrames, e.Breadcrumbs, e.Http, e.Tags, e.Properties
                }), SunLogJson.Default);
                var ids = (await db.QueryAsync<string>(Command(insert, ct, new { rows }, tx))).AsList();
                if (ids.Count == 0) continue;
                inserted.UnionWith(ids);
                var entries = chunk.Where(e => inserted.Contains(e.Id)).Select(e => new
                {
                    e.Id, e.Message, exceptionType = e.ExceptionType ?? "", e.ServiceName,
                    tagsText = string.Join(' ', e.Tags.Select(kv => $"{kv.Key}:{kv.Value}").Append(e.TraceId)).Trim()
                });
                var tags = JsonSerializer.Serialize(entries, SunLogJson.Default);
                await db.ExecuteAsync(Command(index, ct, new { rows = tags }, tx));
            }
            return inserted;
        }, ct);
    }
}
