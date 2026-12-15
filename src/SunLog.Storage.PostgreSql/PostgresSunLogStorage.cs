using System.Data.Common;
using Dapper;
using Npgsql;
using NpgsqlTypes;
using SunLog.Core.Models;
using SunLog.Storage.Common;

namespace SunLog.Storage.PostgreSql;

/// <summary>
/// Production PostgreSQL 15+ storage provider featuring Npgsql binary COPY ingestion,
/// JSONB metadata, and GIN full-text indexing.
/// </summary>
public sealed class PostgresSunLogStorage : DapperRelationalStore
{
    private readonly string _connectionString;
    private readonly string _targetFingerprint;

    public PostgresSunLogStorage(string connectionString) : base("postgres")
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        var csb = new NpgsqlConnectionStringBuilder(_connectionString);
        _targetFingerprint = StorageHelpers.ComputeTargetFingerprint("postgres", $"{csb.Host}:{csb.Port}/{csb.Database}");
    }

    public static string BuildConnectionString(
        string? host,
        int? port = null,
        string? database = null,
        string? user = null,
        string? password = null,
        bool? ssl = null)
    {
        var resolvedPort = StorageHelpers.ValidatePort(port, 5432, "PostgreSQL");
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = string.IsNullOrWhiteSpace(host) ? "localhost" : host.Trim(),
            Port = resolvedPort,
            Database = string.IsNullOrWhiteSpace(database) ? "sunlog" : database.Trim(),
            Username = string.IsNullOrWhiteSpace(user) ? "postgres" : user.Trim(),
            Password = password ?? string.Empty
        };
        if (ssl.HasValue)
            csb.SslMode = ssl.Value ? SslMode.Require : SslMode.Disable;
        return csb.ConnectionString;
    }

    public override string TargetFingerprint => _targetFingerprint;

    public static string BuildSchemaDdl() => """
        CREATE TABLE IF NOT EXISTS sunlog_projects (
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            slug TEXT NOT NULL UNIQUE,
            platform TEXT NOT NULL,
            api_key TEXT NOT NULL UNIQUE,
            retention_days INT NOT NULL DEFAULT 30,
            daily_event_quota BIGINT NOT NULL DEFAULT 0,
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
            snooze_until TIMESTAMPTZ NULL,
            total_occurrences BIGINT NOT NULL DEFAULT 1,
            affected_users BIGINT NOT NULL DEFAULT 0,
            sample_event_id TEXT NULL,
            UNIQUE (project_id, stack_hash)
        );
        CREATE INDEX IF NOT EXISTS idx_pg_stacks_proj_status ON sunlog_issue_stacks(project_id, status, last_seen_at DESC);

        CREATE TABLE IF NOT EXISTS sunlog_issue_activities (
            id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            issue_id TEXT NOT NULL,
            activity_type TEXT NOT NULL,
            actor_user_id TEXT NULL,
            actor_name TEXT NOT NULL,
            content TEXT NOT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            created_at_ms BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_pg_issue_activities_issue_ts ON sunlog_issue_activities(issue_id, created_at_ms ASC);
        CREATE INDEX IF NOT EXISTS idx_pg_issue_activities_project ON sunlog_issue_activities(project_id);

        CREATE TABLE IF NOT EXISTS sunlog_saved_views (
            id TEXT PRIMARY KEY,
            user_id TEXT NOT NULL,
            project_id TEXT NULL,
            name TEXT NOT NULL,
            query_json TEXT NOT NULL,
            is_shared BOOLEAN NOT NULL DEFAULT FALSE,
            created_at TIMESTAMPTZ NOT NULL,
            created_at_ms BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_pg_saved_views_user ON sunlog_saved_views(user_id, created_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_saved_views_shared ON sunlog_saved_views(is_shared, created_at_ms DESC);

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
            webhook_secret TEXT NULL,
            environment TEXT NULL,
            min_level INT NULL,
            service_name TEXT NULL,
            enabled BOOLEAN NOT NULL,
            last_triggered_at TIMESTAMPTZ NULL
        );

        CREATE TABLE IF NOT EXISTS sunlog_alert_deliveries (
            id TEXT PRIMARY KEY,
            rule_id TEXT NOT NULL,
            rule_name TEXT NOT NULL,
            project_id TEXT NOT NULL,
            issue_id TEXT NULL,
            issue_title TEXT NULL,
            channel_type TEXT NOT NULL,
            trigger_reason TEXT NOT NULL,
            success BOOLEAN NOT NULL,
            status_code INT NOT NULL,
            message TEXT NOT NULL,
            sent_at TIMESTAMPTZ NOT NULL,
            sent_at_ms BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_pg_alert_deliveries_proj_ts ON sunlog_alert_deliveries(project_id, sent_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_alert_deliveries_rule_ts ON sunlog_alert_deliveries(rule_id, sent_at_ms DESC);

        CREATE TABLE IF NOT EXISTS sunlog_users (
            id TEXT PRIMARY KEY,
            username TEXT NOT NULL UNIQUE,
            display_name TEXT NOT NULL,
            email TEXT NULL,
            password_hash TEXT NOT NULL,
            role INT NOT NULL,
            enabled BOOLEAN NOT NULL DEFAULT TRUE,
            must_change_password BOOLEAN NOT NULL DEFAULT FALSE,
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

        CREATE TABLE IF NOT EXISTS sunlog_audit_logs (
            id TEXT PRIMARY KEY,
            actor_user_id TEXT NULL,
            actor_username TEXT NOT NULL,
            action TEXT NOT NULL,
            target_type TEXT NOT NULL,
            target_id TEXT NULL,
            project_id TEXT NULL,
            summary TEXT NOT NULL,
            client_ip TEXT NULL,
            created_at TIMESTAMPTZ NOT NULL,
            created_at_ms BIGINT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_pg_audit_logs_ts ON sunlog_audit_logs(created_at_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_audit_logs_action_ts ON sunlog_audit_logs(action, created_at_ms DESC);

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
        CREATE INDEX IF NOT EXISTS idx_pg_events_proj_svc_ts ON sunlog_events(project_id, service_name, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_events_proj_env ON sunlog_events(project_id, environment);
        CREATE INDEX IF NOT EXISTS idx_pg_events_ts ON sunlog_events(timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_events_stack_ts ON sunlog_events(stack_hash, timestamp_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_pg_events_trace ON sunlog_events(trace_id);
        CREATE INDEX IF NOT EXISTS idx_pg_events_fts ON sunlog_events USING GIN (to_tsvector('simple', coalesce(message,'') || ' ' || coalesce(exception_type,'')));
        """;

    protected override DbConnection CreateConnection() => new NpgsqlConnection(_connectionString);
    protected override string SchemaSql => BuildSchemaDdl();

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        var csb = new NpgsqlConnectionStringBuilder(_connectionString);
        if (!string.IsNullOrWhiteSpace(csb.Database)
            && !string.Equals(csb.Database.Trim(), "postgres", StringComparison.OrdinalIgnoreCase))
        {
            var dbName = StorageHelpers.ValidateIdentifier(csb.Database.Trim(), "PostgreSQL");
            try
            {
                var bootstrapCsb = new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres" };
                await using var bootstrap = new NpgsqlConnection(bootstrapCsb.ConnectionString);
                await bootstrap.OpenAsync(ct);
                var exists = await bootstrap.ExecuteScalarAsync<int>(Command(
                    "SELECT 1 FROM pg_database WHERE datname = @dbName", ct, new { dbName }));
                if (exists != 1)
                    await bootstrap.ExecuteAsync(Command($"CREATE DATABASE \"{dbName}\"", ct));
            }
            catch (PostgresException)
            {
                // Managed DB users may lack CREATEDB privileges when the target DB already exists
            }
        }

        await base.InitializeAsync(ct);
    }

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
                    var json = StorageHelpers.SerializeEventJson(ev);
                    await writer.WriteAsync(CleanJson(json.StackFrames), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(json.Breadcrumbs), NpgsqlDbType.Jsonb, ct);
                    if (json.Http is null) await writer.WriteNullAsync(ct);
                    else await writer.WriteAsync(CleanJson(json.Http), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(json.Tags), NpgsqlDbType.Jsonb, ct);
                    await writer.WriteAsync(CleanJson(json.Properties), NpgsqlDbType.Jsonb, ct);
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
