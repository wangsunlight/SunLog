using System.Data.Common;
using System.Text.Json;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Storage.Common;

namespace SunLog.Storage.PostgreSql;

/// <summary>
/// Production PostgreSQL 15+ storage provider featuring Npgsql binary COPY ingestion,
/// JSONB metadata, and GIN full-text indexing.
/// </summary>
public sealed class PostgresSunLogStorage : DapperRelationalStore
{
    private readonly string _connectionString;

    public PostgresSunLogStorage(string connectionString) : base("postgres")
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
    }

    public static string BuildSchemaDdl() => """
        CREATE TABLE IF NOT EXISTS sunlog_projects (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            slug TEXT NOT NULL UNIQUE,
            platform TEXT NOT NULL,
            api_key TEXT NOT NULL UNIQUE,
            retention_days INT NOT NULL DEFAULT 30,
            created_at TIMESTAMPTZ NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_issue_stacks (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            stack_hash TEXT NOT NULL,
            title TEXT NOT NULL,
            exception_type TEXT NULL,
            culprit TEXT NOT NULL,
            service_name TEXT NOT NULL,
            environment TEXT NOT NULL,
            status INT NOT NULL,
            level INT NOT NULL,
            first_seen_at TIMESTAMPTZ NOT NULL,
            last_seen_at TIMESTAMPTZ NOT NULL,
            first_release TEXT NOT NULL,
            last_release TEXT NOT NULL,
            fixed_in_release TEXT NULL,
            total_occurrences BIGINT NOT NULL DEFAULT 1,
            affected_users BIGINT NOT NULL DEFAULT 0,
            sample_event_id TEXT NULL,
            UNIQUE (project_id, stack_hash)
        );
        CREATE INDEX IF NOT EXISTS idx_pg_stacks_proj_status ON sunlog_issue_stacks(project_id, status, last_seen_at DESC);

        CREATE TABLE IF NOT EXISTS sunlog_stack_users (
            stack_id TEXT NOT NULL,
            user_key TEXT NOT NULL,
            PRIMARY KEY (stack_id, user_key)
        );

        CREATE TABLE IF NOT EXISTS sunlog_stack_events (
            event_id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            created_at_ms BIGINT NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_pg_stack_events_project ON sunlog_stack_events(project_id, created_at_ms);

        CREATE TABLE IF NOT EXISTS sunlog_alert_rules (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            name TEXT NOT NULL,
            trigger_type INT NOT NULL,
            window_minutes INT NOT NULL,
            threshold INT NOT NULL,
            cooldown_minutes INT NOT NULL,
            channel_type TEXT NOT NULL,
            webhook_url TEXT NOT NULL,
            enabled BOOLEAN NOT NULL,
            last_triggered_at TIMESTAMPTZ NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_users (
            id TEXT PRIMARY KEY,
            username TEXT NOT NULL UNIQUE,
            display_name TEXT NOT NULL,
            email TEXT NULL,
            password_hash TEXT NOT NULL,
            role INT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            created_at TIMESTAMPTZ NOT NULL,
            last_login_at TIMESTAMPTZ NULL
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
            created_at TIMESTAMPTZ NOT NULL,
            last_used_at TIMESTAMPTZ NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_settings (
            setting_key TEXT PRIMARY KEY,
            setting_value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_events (
            id TEXT PRIMARY KEY,
            timestamp_ms BIGINT NOT NULL,
            timestamp_utc TIMESTAMPTZ NOT NULL,
            project_id TEXT NOT NULL,
            level INT NOT NULL,
            event_type INT NOT NULL,
            service_name TEXT NOT NULL,
            environment TEXT NOT NULL,
            release_version TEXT NOT NULL,
            stack_hash TEXT NOT NULL,
            trace_id TEXT NULL,
            span_id TEXT NULL,
            duration_ms DOUBLE PRECISION NOT NULL,
            user_id TEXT NULL,
            user_email TEXT NULL,
            message TEXT NOT NULL,
            exception_type TEXT NULL,
            stack_trace TEXT NULL,
            stack_frames_json JSONB NOT NULL,
            breadcrumbs_json JSONB NOT NULL,
            http_json JSONB NULL,
            tags_json JSONB NOT NULL,
            properties_json JSONB NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_pg_events_proj_ts ON sunlog_events(project_id, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_events_stack_ts ON sunlog_events(stack_hash, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_events_trace ON sunlog_events(trace_id);
        CREATE INDEX IF NOT EXISTS idx_pg_events_fts ON sunlog_events USING GIN (to_tsvector('simple', coalesce(message,'') || ' ' || coalesce(exception_type,'')));
        """;

    protected override DbConnection CreateConnection() => new NpgsqlConnection(_connectionString);
    protected override string SchemaSql => BuildSchemaDdl();

    public override Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return Task.FromResult(new HashSet<string>(StringComparer.Ordinal));
        return InTransactionAsync(async (db, tx) =>
        {
            var conn = (NpgsqlConnection)db;
            await db.ExecuteAsync(Command("CREATE TEMP TABLE tmp_sunlog_events (LIKE sunlog_events) ON COMMIT DROP", ct, tx: tx));

            await using (var writer = await conn.BeginBinaryImportAsync("""
                COPY tmp_sunlog_events (
                    id, timestamp_ms, timestamp_utc, project_id, level, event_type,
                    service_name, environment, release_version, stack_hash, trace_id, span_id,
                    duration_ms, user_id, user_email, message, exception_type, stack_trace,
                    stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
                ) FROM STDIN (FORMAT BINARY)
                """, ct))
            {
                foreach (var ev in events.DistinctBy(e => e.Id, StringComparer.Ordinal))
                {
                    // PostgreSQL UTF-8 TEXT and JSONB forbid embedded NUL (\0) bytes
                    static string? Clean(string? s) => s is null || !s.Contains('\0') ? s : s.Replace("\0", string.Empty);
                    static string CleanJson(string s) => s.Contains("\\u0000", StringComparison.OrdinalIgnoreCase)
                        ? s.Replace("\\u0000", string.Empty, StringComparison.OrdinalIgnoreCase)
                        : s;

                    await writer.StartRowAsync(ct);
                    await writer.WriteAsync(Clean(ev.Id)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(ev.Timestamp.ToUnixTimeMilliseconds(), NpgsqlDbType.Bigint, ct);
                    await writer.WriteAsync(ev.Timestamp.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
                    await writer.WriteAsync(Clean(ev.ProjectId)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync((int)ev.Level, NpgsqlDbType.Integer, ct);
                    await writer.WriteAsync((int)ev.EventType, NpgsqlDbType.Integer, ct);
                    await writer.WriteAsync(Clean(ev.ServiceName)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.Environment)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.Release)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.StackHash)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.TraceId), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.SpanId), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(ev.DurationMs, NpgsqlDbType.Double, ct);
                    await writer.WriteAsync(Clean(ev.UserId), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.UserEmail), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.Message)!, NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.ExceptionType), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(Clean(ev.StackTrace), NpgsqlDbType.Text, ct);
                    await writer.WriteAsync(CleanJson(JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default)), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default)), NpgsqlDbType.Jsonb, ct);
                    if (ev.Http is null) await writer.WriteNullAsync(ct);
                    else await writer.WriteAsync(CleanJson(JsonSerializer.Serialize(ev.Http, SunLogJson.Default)), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(JsonSerializer.Serialize(ev.Tags, SunLogJson.Default)), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(JsonSerializer.Serialize(ev.Properties, SunLogJson.Default)), NpgsqlDbType.Jsonb, ct);
                }
                await writer.CompleteAsync(ct);
            }

            var ids = await db.QueryAsync<string>(Command("""
                INSERT INTO sunlog_events SELECT * FROM tmp_sunlog_events
                ON CONFLICT (id) DO NOTHING RETURNING id
                """, ct, tx: tx));
            return ids.ToHashSet(StringComparer.Ordinal);
        }, ct);
    }
}
