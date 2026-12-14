using System.Data.Common;
using System.Text.Json;
using System.Text;
using Dapper;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Storage.Common;

namespace SunLog.Storage.MySql;

/// <summary>
/// Production MySQL 8+ storage provider supporting both metadata and high-throughput batched event storage.
/// </summary>
public sealed class MySqlSunLogStorage : DapperRelationalStore
{
    private readonly string _connectionString;

    public MySqlSunLogStorage(string connectionString) : base("mysql")
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
    }

    public static string BuildSchemaDdl() => """
        CREATE TABLE IF NOT EXISTS sunlog_projects (
            id VARCHAR(64) PRIMARY KEY,
            name VARCHAR(128) NOT NULL,
            slug VARCHAR(128) NOT NULL UNIQUE,
            platform VARCHAR(32) NOT NULL,
            api_key VARCHAR(128) NOT NULL UNIQUE,
            retention_days INT NOT NULL DEFAULT 30,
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
            first_release VARCHAR(64) NOT NULL,
            last_release VARCHAR(64) NOT NULL,
            fixed_in_release VARCHAR(64) NULL,
            total_occurrences BIGINT NOT NULL DEFAULT 1,
            affected_users BIGINT NOT NULL DEFAULT 0,
            sample_event_id VARCHAR(128) NULL,
            UNIQUE KEY uk_project_hash (project_id, stack_hash),
            KEY idx_project_status_last (project_id, status, last_seen_at DESC)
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
            enabled TINYINT(1) NOT NULL,
            last_triggered_at DATETIME(3) NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_users (
            id VARCHAR(64) PRIMARY KEY,
            username VARCHAR(64) NOT NULL UNIQUE,
            display_name VARCHAR(128) NOT NULL,
            email VARCHAR(256) NULL,
            password_hash VARCHAR(256) NOT NULL,
            role INT NOT NULL,
            enabled TINYINT(1) NOT NULL DEFAULT 1,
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
            KEY idx_stack_ts (stack_hash, timestamp_ms DESC),
            KEY idx_trace (trace_id),
            FULLTEXT KEY ft_message (message, exception_type) WITH PARSER ngram
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """;

    protected override DbConnection CreateConnection() => new MySqlConnection(_connectionString);
    protected override string SchemaSql => BuildSchemaDdl();

    public override Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return Task.FromResult(new HashSet<string>(StringComparer.Ordinal));
        return InTransactionAsync(async (db, tx) =>
        {
            var inserted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in events.DistinctBy(e => e.Id, StringComparer.Ordinal).Chunk(200))
            {
                var ids = chunk.Select(e => e.Id).ToArray();
                var existing = (await db.QueryAsync<string>(Command(
                    "SELECT id FROM sunlog_events WHERE id IN @ids FOR UPDATE", ct, new { ids }, tx)))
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
            sql.Append($"(@id{i},@ms{i},@utc{i},@pid{i},@lvl{i},@et{i},@svc{i},@env{i},@rel{i},@sh{i},@tid{i},@sid{i},@dur{i},@uid{i},@uem{i},@msg{i},@ext{i},@st{i},@fr{i},@bc{i},@hp{i},@tg{i},@pr{i})");
            static string? Trunc(string? s, int max) => s is not null && s.Length > max ? s[..max] : s;
            args.Add($"id{i}", Trunc(ev.Id, 128)!);
            args.Add($"ms{i}", ev.Timestamp.ToUnixTimeMilliseconds());
            args.Add($"utc{i}", ev.Timestamp.UtcDateTime);
            args.Add($"pid{i}", Trunc(ev.ProjectId, 64)!);
            args.Add($"lvl{i}", (int)ev.Level);
            args.Add($"et{i}", (int)ev.EventType);
            args.Add($"svc{i}", Trunc(ev.ServiceName, 128)!);
            args.Add($"env{i}", Trunc(ev.Environment, 64)!);
            args.Add($"rel{i}", Trunc(ev.Release, 64)!);
            args.Add($"sh{i}", Trunc(ev.StackHash, 64)!);
            args.Add($"tid{i}", Trunc(ev.TraceId, 128));
            args.Add($"sid{i}", Trunc(ev.SpanId, 64));
            args.Add($"dur{i}", ev.DurationMs);
            args.Add($"uid{i}", Trunc(ev.UserId, 128));
            args.Add($"uem{i}", Trunc(ev.UserEmail, 256));
            args.Add($"msg{i}", ev.Message);
            args.Add($"ext{i}", Trunc(ev.ExceptionType, 256));
            args.Add($"st{i}", ev.StackTrace);
            args.Add($"fr{i}", JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default));
            args.Add($"bc{i}", JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default));
            args.Add($"hp{i}", ev.Http is null ? null : JsonSerializer.Serialize(ev.Http, SunLogJson.Default));
            args.Add($"tg{i}", JsonSerializer.Serialize(ev.Tags, SunLogJson.Default));
            args.Add($"pr{i}", JsonSerializer.Serialize(ev.Properties, SunLogJson.Default));
        }
        // Fail the transaction on a conflicting write instead of reporting an ignored row as new.
        await db.ExecuteAsync(Command(sql.ToString(), ct, args, tx));
    }
}
