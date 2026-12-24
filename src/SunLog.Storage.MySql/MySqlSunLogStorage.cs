using System.Data.Common;
using System.Globalization;
using System.Text;
using Dapper;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Storage.Common;

namespace SunLog.Storage.MySql;

/// <summary>
/// Production MySQL 8+ storage provider supporting both metadata and high-throughput batched event storage.
/// </summary>
public sealed class MySqlSunLogStorage : DapperRelationalStore
{
    private readonly string _connectionString;
    private readonly string _targetFingerprint;

    public MySqlSunLogStorage(string connectionString) : base("mysql")
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _connectionString = connectionString;
        var csb = new MySqlConnectionStringBuilder(_connectionString);
        _targetFingerprint = StorageHelpers.ComputeTargetFingerprint("mysql", $"{csb.Server}:{csb.Port}/{csb.Database}");
    }

    public static string BuildConnectionString(
        string? host,
        int? port = null,
        string? database = null,
        string? user = null,
        string? password = null,
        bool? ssl = null)
    {
        var resolvedPort = StorageHelpers.ValidatePort(port, 3306, "MySQL");
        var csb = new MySqlConnectionStringBuilder
        {
            Server = string.IsNullOrWhiteSpace(host) ? "localhost" : host.Trim(),
            Port = (uint)resolvedPort,
            Database = string.IsNullOrWhiteSpace(database) ? "sunlog" : database.Trim(),
            UserID = string.IsNullOrWhiteSpace(user) ? "root" : user.Trim(),
            Password = password ?? string.Empty
        };
        if (ssl.HasValue)
            csb.SslMode = ssl.Value ? MySqlSslMode.Required : MySqlSslMode.None;
        return csb.ConnectionString;
    }

    public override string TargetFingerprint => _targetFingerprint;

    public static string BuildSchemaDdl() => """
        CREATE TABLE IF NOT EXISTS sunlog_projects (
            id VARCHAR(64) PRIMARY KEY,
            name VARCHAR(128) NOT NULL,
            slug VARCHAR(128) NOT NULL UNIQUE,
            platform VARCHAR(32) NOT NULL,
            api_key VARCHAR(128) NOT NULL UNIQUE,
            retention_days INT NOT NULL DEFAULT 30,
            daily_event_quota BIGINT NOT NULL DEFAULT 0,
            created_at DATETIME(3) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_issue_stacks (
            id VARCHAR(64) PRIMARY KEY,
            project_id VARCHAR(64) NOT NULL,
            stack_hash VARCHAR(64) NOT NULL,
            title VARCHAR(512) NOT NULL,
            exception_type VARCHAR(256) NULL,
            culprit VARCHAR(512) NOT NULL,
            service_name VARCHAR(128) NOT NULL,
            environment VARCHAR(64) NOT NULL,
            status INT NOT NULL,
            level INT NOT NULL,
            first_seen_at DATETIME(3) NOT NULL,
            last_seen_at DATETIME(3) NOT NULL,
            snooze_until DATETIME(3) NULL,
            total_occurrences BIGINT NOT NULL DEFAULT 1,
            affected_users BIGINT NOT NULL DEFAULT 0,
            sample_event_id VARCHAR(128) NULL,
            UNIQUE KEY uk_project_hash (project_id, stack_hash),
            KEY idx_project_status_last (project_id, status, last_seen_at DESC)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_issue_activities (
            id VARCHAR(64) PRIMARY KEY,
            project_id VARCHAR(64) NOT NULL,
            issue_id VARCHAR(64) NOT NULL,
            activity_type VARCHAR(32) NOT NULL,
            actor_user_id VARCHAR(64) NULL,
            actor_name VARCHAR(128) NOT NULL,
            content TEXT NOT NULL,
            created_at DATETIME(3) NOT NULL,
            created_at_ms BIGINT NOT NULL,
            KEY idx_issue_activities_issue_ts (issue_id, created_at_ms),
            KEY idx_issue_activities_project (project_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_saved_views (
            id VARCHAR(64) PRIMARY KEY,
            user_id VARCHAR(64) NOT NULL,
            project_id VARCHAR(64) NULL,
            name VARCHAR(128) NOT NULL,
            query_json TEXT NOT NULL,
            is_shared TINYINT(1) NOT NULL DEFAULT 0,
            created_at DATETIME(3) NOT NULL,
            created_at_ms BIGINT NOT NULL,
            KEY idx_saved_views_user (user_id, created_at_ms DESC),
            KEY idx_saved_views_shared (is_shared, created_at_ms DESC)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_stack_users (
            stack_id VARCHAR(64) NOT NULL,
            user_key VARCHAR(128) NOT NULL,
            PRIMARY KEY (stack_id, user_key)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_stack_events (
            event_id VARCHAR(128) PRIMARY KEY,
            project_id VARCHAR(64) NOT NULL,
            created_at_ms BIGINT NOT NULL DEFAULT 0,
            KEY idx_stack_events_project (project_id, created_at_ms)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_alert_rules (
            id VARCHAR(64) PRIMARY KEY,
            project_id VARCHAR(64) NOT NULL,
            name VARCHAR(128) NOT NULL,
            trigger_type INT NOT NULL,
            window_minutes INT NOT NULL,
            threshold INT NOT NULL,
            cooldown_minutes INT NOT NULL,
            channel_type VARCHAR(32) NOT NULL,
            webhook_url VARCHAR(1024) NOT NULL,
            webhook_secret VARCHAR(512) NULL,
            environment VARCHAR(128) NULL,
            min_level INT NULL,
            service_name VARCHAR(128) NULL,
            enabled TINYINT(1) NOT NULL,
            last_triggered_at DATETIME(3) NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_alert_deliveries (
            id VARCHAR(64) PRIMARY KEY,
            rule_id VARCHAR(64) NOT NULL,
            rule_name VARCHAR(128) NOT NULL,
            project_id VARCHAR(64) NOT NULL,
            issue_id VARCHAR(64) NULL,
            issue_title VARCHAR(512) NULL,
            channel_type VARCHAR(32) NOT NULL,
            trigger_reason VARCHAR(256) NOT NULL,
            success TINYINT(1) NOT NULL,
            status_code INT NOT NULL,
            message VARCHAR(512) NOT NULL,
            sent_at DATETIME(3) NOT NULL,
            sent_at_ms BIGINT NOT NULL,
            KEY idx_alert_deliveries_proj_ts (project_id, sent_at_ms DESC),
            KEY idx_alert_deliveries_rule_ts (rule_id, sent_at_ms DESC)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_users (
            id VARCHAR(64) PRIMARY KEY,
            username VARCHAR(64) NOT NULL UNIQUE,
            display_name VARCHAR(128) NOT NULL,
            email VARCHAR(256) NULL,
            password_hash VARCHAR(256) NOT NULL,
            role INT NOT NULL,
            enabled TINYINT(1) NOT NULL DEFAULT 1,
            must_change_password TINYINT(1) NOT NULL DEFAULT 0,
            created_at DATETIME(3) NOT NULL,
            last_login_at DATETIME(3) NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_user_projects (
            user_id VARCHAR(64) NOT NULL,
            project_id VARCHAR(64) NOT NULL,
            PRIMARY KEY (user_id, project_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_mcp_tokens (
            id VARCHAR(64) PRIMARY KEY,
            user_id VARCHAR(64) NOT NULL UNIQUE,
            name VARCHAR(128) NOT NULL,
            token_hash VARCHAR(128) NOT NULL UNIQUE,
            token_prefix VARCHAR(64) NOT NULL,
            created_at DATETIME(3) NOT NULL,
            last_used_at DATETIME(3) NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_settings (
            setting_key VARCHAR(128) PRIMARY KEY,
            setting_value TEXT NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_audit_logs (
            id VARCHAR(64) PRIMARY KEY,
            actor_user_id VARCHAR(64) NULL,
            actor_username VARCHAR(64) NOT NULL,
            action VARCHAR(64) NOT NULL,
            target_type VARCHAR(32) NOT NULL,
            target_id VARCHAR(128) NULL,
            project_id VARCHAR(64) NULL,
            summary VARCHAR(512) NOT NULL,
            client_ip VARCHAR(64) NULL,
            created_at DATETIME(3) NOT NULL,
            created_at_ms BIGINT NOT NULL,
            KEY idx_audit_logs_ts (created_at_ms DESC),
            KEY idx_audit_logs_action_ts (action, created_at_ms DESC)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_events (
            id VARCHAR(128) PRIMARY KEY,
            timestamp_ms BIGINT NOT NULL,
            timestamp_utc DATETIME(3) NOT NULL,
            project_id VARCHAR(64) NOT NULL,
            level INT NOT NULL,
            event_type INT NOT NULL,
            service_name VARCHAR(128) NOT NULL,
            environment VARCHAR(64) NOT NULL,
            release_version VARCHAR(64) NOT NULL,
            stack_hash VARCHAR(64) NOT NULL,
            trace_id VARCHAR(128) NULL,
            span_id VARCHAR(64) NULL,
            duration_ms DOUBLE NOT NULL,
            user_id VARCHAR(128) NULL,
            user_email VARCHAR(256) NULL,
            message MEDIUMTEXT NOT NULL,
            exception_type VARCHAR(256) NULL,
            stack_trace LONGTEXT NULL,
            stack_frames_json LONGTEXT NOT NULL,
            breadcrumbs_json LONGTEXT NOT NULL,
            http_json LONGTEXT NULL,
            tags_json JSON NOT NULL,
            properties_json JSON NOT NULL,
            KEY idx_proj_ts (project_id, timestamp_ms DESC),
            KEY idx_proj_svc_ts (project_id, service_name, timestamp_ms DESC),
            KEY idx_proj_env (project_id, environment),
            KEY idx_ts (timestamp_ms DESC),
            KEY idx_stack_ts (stack_hash, timestamp_ms DESC),
            KEY idx_trace (trace_id),
            FULLTEXT KEY ft_message (message, exception_type) WITH PARSER ngram
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """;

    protected override DbConnection CreateConnection() => new MySqlConnection(_connectionString);
    protected override string SchemaSql => BuildSchemaDdl();

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        var csb = new MySqlConnectionStringBuilder(_connectionString);
        if (!string.IsNullOrWhiteSpace(csb.Database))
        {
            var dbName = StorageHelpers.ValidateIdentifier(csb.Database.Trim(), "MySQL");
            try
            {
                var bootstrapCsb = new MySqlConnectionStringBuilder(_connectionString) { Database = string.Empty };
                await using var bootstrap = new MySqlConnection(bootstrapCsb.ConnectionString);
                await bootstrap.OpenAsync(ct);
                await bootstrap.ExecuteAsync(Command(
                    $"CREATE DATABASE IF NOT EXISTS `{dbName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci", ct));
            }
            catch (MySqlException)
            {
                // Managed DB users may lack server-level CREATE DATABASE privileges when the target DB already exists
            }
        }

        await base.InitializeAsync(ct);
    }

    public override Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return Task.FromResult(new HashSet<string>(StringComparer.Ordinal));
        return InTransactionAsync(async (db, tx) =>
        {
            var inserted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in events.DistinctBy(e => e.Id, StringComparer.Ordinal).OrderBy(e => e.Id, StringComparer.Ordinal).Chunk(200))
            {
                var ids = chunk.Select(e => e.Id).ToArray();
                var existing = (await db.QueryAsync<string>(Command(
                    "SELECT id FROM sunlog_events WHERE id IN @ids", ct, new { ids }, tx)))
                    .ToHashSet(StringComparer.Ordinal);
                var pending = chunk.Where(e => !existing.Contains(e.Id)).ToList();
                if (pending.Count == 0) continue;
                await InsertChunkAsync(db, tx, pending, ct);
                foreach (var e in pending) inserted.Add(e.Id);
            }
            return inserted;
        }, ct);
    }

    private static async Task InsertChunkAsync(DbConnection db, DbTransaction tx, List<LogEvent> events, CancellationToken ct)
    {
        var sql = new StringBuilder("""
            INSERT INTO sunlog_events (
                id, timestamp_ms, timestamp_utc, project_id, level, event_type,
                service_name, environment, release_version, stack_hash, trace_id, span_id,
                duration_ms, user_id, user_email, message, exception_type, stack_trace,
                stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
            ) VALUES
            """);
        var args = new DynamicParameters();
        for (var i = 0; i < events.Count; i++)
        {
            if (i > 0) sql.Append(',');
            var ev = events[i];
            sql.Append(CultureInfo.InvariantCulture, $"(@id{i},@ms{i},@utc{i},@pid{i},@lvl{i},@et{i},@svc{i},@env{i},@rel{i},@sh{i},@tid{i},@sid{i},@dur{i},@uid{i},@uem{i},@msg{i},@ext{i},@st{i},@fr{i},@bc{i},@hp{i},@tg{i},@pr{i})");
            var json = StorageHelpers.SerializeEventJson(ev);
            args.Add($"id{i}", StorageHelpers.Truncate(ev.Id, 128)!);
            args.Add($"ms{i}", ev.Timestamp.ToUnixTimeMilliseconds());
            args.Add($"utc{i}", ev.Timestamp.UtcDateTime);
            args.Add($"pid{i}", StorageHelpers.Truncate(ev.ProjectId, 64)!);
            args.Add($"lvl{i}", (int)ev.Level);
            args.Add($"et{i}", (int)ev.EventType);
            args.Add($"svc{i}", StorageHelpers.Truncate(ev.ServiceName, 128)!);
            args.Add($"env{i}", StorageHelpers.Truncate(ev.Environment, 64)!);
            args.Add($"rel{i}", StorageHelpers.Truncate(ev.Release, 64)!);
            args.Add($"sh{i}", StorageHelpers.Truncate(ev.StackHash, 64)!);
            args.Add($"tid{i}", StorageHelpers.Truncate(ev.TraceId, 128));
            args.Add($"sid{i}", StorageHelpers.Truncate(ev.SpanId, 64));
            args.Add($"dur{i}", ev.DurationMs);
            args.Add($"uid{i}", StorageHelpers.Truncate(ev.UserId, 128));
            args.Add($"uem{i}", StorageHelpers.Truncate(ev.UserEmail, 256));
            args.Add($"msg{i}", ev.Message);
            args.Add($"ext{i}", StorageHelpers.Truncate(ev.ExceptionType, 256));
            args.Add($"st{i}", ev.StackTrace);
            args.Add($"fr{i}", json.StackFrames);
            args.Add($"bc{i}", json.Breadcrumbs);
            args.Add($"hp{i}", json.Http);
            args.Add($"tg{i}", json.Tags);
            args.Add($"pr{i}", json.Properties);
        }
        // Fail the transaction on a conflicting write instead of reporting an ignored row as new.
        await db.ExecuteAsync(Command(sql.ToString(), ct, args, tx));
    }
}
