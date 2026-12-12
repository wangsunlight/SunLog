using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Storage.Sqlite;

/// <summary>
/// Default zero-dependency SQLite storage provider (WAL + FTS5 full-text search)
/// implementing both metadata/issue lifecycle and event/log analytics.
/// </summary>
public sealed class SqliteSunLogStorage : ISunLogMetadataStore, ISunLogEventStore, IDisposable
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string ProviderName => "sqlite";

    public SqliteSunLogStorage(string connectionString)
    {
        _connectionString = string.IsNullOrWhiteSpace(connectionString)
            ? "Data Source=data/sunlog.db;Cache=Shared"
            : connectionString;

        EnsureDirectoryExists(_connectionString);
    }

    private static void EnsureDirectoryExists(string connStr)
    {
        var csb = new SqliteConnectionStringBuilder(connStr);
        if (!string.IsNullOrWhiteSpace(csb.DataSource) &&
            !string.Equals(csb.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(csb.DataSource));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            using (var walCmd = conn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-32000;";
                await walCmd.ExecuteNonQueryAsync(ct);
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS sunlog_projects (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    slug TEXT NOT NULL UNIQUE,
                    platform TEXT NOT NULL,
                    api_key TEXT NOT NULL UNIQUE,
                    retention_days INTEGER NOT NULL DEFAULT 30,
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
                    first_release TEXT NOT NULL,
                    last_release TEXT NOT NULL,
                    fixed_in_release TEXT,
                    total_occurrences INTEGER NOT NULL DEFAULT 1,
                    affected_users INTEGER NOT NULL DEFAULT 0,
                    sample_event_id TEXT,
                    ai_diagnosis_json TEXT,
                    UNIQUE(project_id, stack_hash)
                );

                CREATE INDEX IF NOT EXISTS idx_stacks_project_status_last
                    ON sunlog_issue_stacks(project_id, status, last_seen_at DESC);

                CREATE TABLE IF NOT EXISTS sunlog_stack_users (
                    stack_id TEXT NOT NULL,
                    user_key TEXT NOT NULL,
                    PRIMARY KEY (stack_id, user_key)
                );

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
                    enabled INTEGER NOT NULL,
                    last_triggered_at TEXT
                );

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
            await cmd.ExecuteNonQueryAsync(ct);

            // Seed default project if empty for instant out-of-the-box onboarding
            using var cntCmd = conn.CreateCommand();
            cntCmd.CommandText = "SELECT COUNT(*) FROM sunlog_projects;";
            var count = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));
            if (count == 0)
            {
                await UpsertProjectInternalAsync(conn, new ProjectInfo
                {
                    Id = "proj-default",
                    Name = "默认示例项目",
                    Slug = "default",
                    Platform = "universal",
                    ApiKey = "sl_demo_default_key_sunlog",
                    RetentionDays = 30
                }, ct);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects ORDER BY created_at ASC;";
        var list = new List<ProjectInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(ReadProject(reader));
        return list;
    }

    public async Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", projectId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProject(reader) : null;
    }

    public async Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE api_key = $key;";
        cmd.Parameters.AddWithValue("$key", apiKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProject(reader) : null;
    }

    public async Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await UpsertProjectInternalAsync(conn, project, ct);
            return project;
        }
        finally { _writeLock.Release(); }
    }

    private static async Task UpsertProjectInternalAsync(SqliteConnection conn, ProjectInfo p, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sunlog_projects (id, name, slug, platform, api_key, retention_days, created_at)
            VALUES ($id, $name, $slug, $platform, $key, $ret, $created)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                slug = excluded.slug,
                platform = excluded.platform,
                api_key = excluded.api_key,
                retention_days = excluded.retention_days;
            """;
        cmd.Parameters.AddWithValue("$id", p.Id);
        cmd.Parameters.AddWithValue("$name", p.Name);
        cmd.Parameters.AddWithValue("$slug", p.Slug);
        cmd.Parameters.AddWithValue("$platform", p.Platform);
        cmd.Parameters.AddWithValue("$key", p.ApiKey);
        cmd.Parameters.AddWithValue("$ret", p.RetentionDays);
        cmd.Parameters.AddWithValue("$created", p.CreatedAt.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            string[] stmts =
            [
                "DELETE FROM sunlog_stack_users WHERE stack_id IN (SELECT id FROM sunlog_issue_stacks WHERE project_id = $id);",
                "DELETE FROM sunlog_issue_stacks WHERE project_id = $id;",
                "DELETE FROM sunlog_alert_rules WHERE project_id = $id;",
                "DELETE FROM sunlog_events_fts WHERE event_id IN (SELECT id FROM sunlog_events WHERE project_id = $id);",
                "DELETE FROM sunlog_events WHERE project_id = $id;",
                "DELETE FROM sunlog_projects WHERE id = $id;"
            ];

            foreach (var sql in stmts)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$id", projectId);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<StackUpsertResult> UpsertStackOccurrenceAsync(StackOccurrenceUpdate u, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            IssueStack? existing = null;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT * FROM sunlog_issue_stacks WHERE project_id = $pid AND stack_hash = $hash;";
                sel.Parameters.AddWithValue("$pid", u.ProjectId);
                sel.Parameters.AddWithValue("$hash", u.StackHash);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) existing = ReadStack(r);
            }

            if (existing is null)
            {
                var created = new IssueStack
                {
                    ProjectId = u.ProjectId,
                    StackHash = u.StackHash,
                    Title = u.Title,
                    ExceptionType = u.ExceptionType,
                    Culprit = u.Culprit,
                    ServiceName = u.ServiceName,
                    Environment = u.Environment,
                    Status = IssueStatus.Open,
                    Level = u.Level,
                    FirstSeenAt = u.OccurredAt,
                    LastSeenAt = u.OccurredAt,
                    FirstRelease = u.Release,
                    LastRelease = u.Release,
                    TotalOccurrences = 1,
                    AffectedUsers = string.IsNullOrWhiteSpace(u.UserId) ? 0 : 1,
                    SampleEventId = u.SampleEventId
                };

                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO sunlog_issue_stacks (
                            id, project_id, stack_hash, title, exception_type, culprit, service_name, environment,
                            status, level, first_seen_at, last_seen_at, first_release, last_release, fixed_in_release,
                            total_occurrences, affected_users, sample_event_id, ai_diagnosis_json
                        ) VALUES (
                            $id, $pid, $hash, $title, $extype, $culprit, $svc, $env,
                            $status, $level, $first, $last, $frel, $lrel, NULL,
                            1, $users, $sample, NULL
                        );
                        """;
                    ins.Parameters.AddWithValue("$id", created.Id);
                    ins.Parameters.AddWithValue("$pid", created.ProjectId);
                    ins.Parameters.AddWithValue("$hash", created.StackHash);
                    ins.Parameters.AddWithValue("$title", created.Title);
                    ins.Parameters.AddWithValue("$extype", (object?)created.ExceptionType ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$culprit", created.Culprit);
                    ins.Parameters.AddWithValue("$svc", created.ServiceName);
                    ins.Parameters.AddWithValue("$env", created.Environment);
                    ins.Parameters.AddWithValue("$status", (int)created.Status);
                    ins.Parameters.AddWithValue("$level", (int)created.Level);
                    ins.Parameters.AddWithValue("$first", created.FirstSeenAt.ToString("O"));
                    ins.Parameters.AddWithValue("$last", created.LastSeenAt.ToString("O"));
                    ins.Parameters.AddWithValue("$frel", created.FirstRelease);
                    ins.Parameters.AddWithValue("$lrel", created.LastRelease);
                    ins.Parameters.AddWithValue("$users", created.AffectedUsers);
                    ins.Parameters.AddWithValue("$sample", (object?)created.SampleEventId ?? DBNull.Value);
                    await ins.ExecuteNonQueryAsync(ct);
                }

                if (!string.IsNullOrWhiteSpace(u.UserId))
                    await RecordStackUserAsync(conn, tx, created.Id, u.UserId, ct);

                await tx.CommitAsync(ct);
                return new StackUpsertResult(created, IsNew: true, IsRegressed: false);
            }

            var regressed = existing.Status == IssueStatus.Fixed &&
                !string.Equals(existing.FixedInRelease, u.Release, StringComparison.OrdinalIgnoreCase);

            var nextStatus = regressed ? IssueStatus.Regressed : existing.Status;
            var addedUser = !string.IsNullOrWhiteSpace(u.UserId) && await RecordStackUserAsync(conn, tx, existing.Id, u.UserId!, ct);

            var updated = existing with
            {
                Status = nextStatus,
                LastSeenAt = u.OccurredAt > existing.LastSeenAt ? u.OccurredAt : existing.LastSeenAt,
                LastRelease = u.Release,
                TotalOccurrences = existing.TotalOccurrences + 1,
                AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
                SampleEventId = u.SampleEventId
            };

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE sunlog_issue_stacks SET
                        status = $status,
                        last_seen_at = $last,
                        last_release = $lrel,
                        total_occurrences = $cnt,
                        affected_users = $users,
                        sample_event_id = $sample
                    WHERE id = $id;
                    """;
                upd.Parameters.AddWithValue("$status", (int)updated.Status);
                upd.Parameters.AddWithValue("$last", updated.LastSeenAt.ToString("O"));
                upd.Parameters.AddWithValue("$lrel", updated.LastRelease);
                upd.Parameters.AddWithValue("$cnt", updated.TotalOccurrences);
                upd.Parameters.AddWithValue("$users", updated.AffectedUsers);
                upd.Parameters.AddWithValue("$sample", (object?)updated.SampleEventId ?? DBNull.Value);
                upd.Parameters.AddWithValue("$id", updated.Id);
                await upd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new StackUpsertResult(updated, IsNew: false, IsRegressed: regressed);
        }
        finally { _writeLock.Release(); }
    }

    private static async Task<bool> RecordStackUserAsync(SqliteConnection conn, SqliteTransaction tx, string stackId, string userKey, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO sunlog_stack_users (stack_id, user_key) VALUES ($sid, $uk);";
        cmd.Parameters.AddWithValue("$sid", stackId);
        cmd.Parameters.AddWithValue("$uk", userKey);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        using var countCmd = conn.CreateCommand();
        using var dataCmd = conn.CreateCommand();

        void AddParam(string name, object val)
        {
            countCmd.Parameters.AddWithValue(name, val);
            dataCmd.Parameters.AddWithValue(name, val);
        }

        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id = $pid"); AddParam("$pid", q.ProjectId); }
        if (q.Status.HasValue) { where.Add("status = $status"); AddParam("$status", (int)q.Status.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name = $svc"); AddParam("$svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment = $env"); AddParam("$env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            where.Add("(title LIKE $q OR culprit LIKE $q OR exception_type LIKE $q)");
            AddParam("$q", $"%{q.Search.Trim()}%");
        }

        var whereClause = string.Join(" AND ", where);
        var orderBy = q.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at DESC",
            "first_seen" => "first_seen_at DESC",
            _ => "last_seen_at DESC"
        };

        countCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_issue_stacks WHERE {whereClause};";
        var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM sunlog_issue_stacks WHERE {whereClause} ORDER BY {orderBy} LIMIT $lim OFFSET $off;";
        dataCmd.Parameters.AddWithValue("$lim", pageSize);
        dataCmd.Parameters.AddWithValue("$off", (page - 1) * pageSize);

        var items = new List<IssueStack>();
        await using var reader = await dataCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(ReadStack(reader));

        return new PagedResult<IssueStack>(items, total, page, pageSize);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sunlog_issue_stacks WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", stackId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadStack(reader) : null;
    }

    public async Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sunlog_issue_stacks WHERE project_id = $pid AND stack_hash = $hash;";
        cmd.Parameters.AddWithValue("$pid", projectId);
        cmd.Parameters.AddWithValue("$hash", stackHash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadStack(reader) : null;
    }

    public async Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sunlog_issue_stacks SET status = $status, fixed_in_release = COALESCE($frel, fixed_in_release) WHERE id = $id;";
            cmd.Parameters.AddWithValue("$status", (int)status);
            cmd.Parameters.AddWithValue("$frel", (object?)fixedInRelease ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", stackId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        var filter = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id = $pid";
        cmd.CommandText = $"""
            SELECT
                COALESCE(SUM(CASE WHEN status IN (0, 3) THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN status = 3 THEN 1 ELSE 0 END), 0)
            FROM sunlog_issue_stacks {filter};
            """;
        if (!string.IsNullOrWhiteSpace(projectId))
            cmd.Parameters.AddWithValue("$pid", projectId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetInt64(0), reader.GetInt64(1)) : (0, 0);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(projectId))
        {
            cmd.CommandText = "SELECT * FROM sunlog_alert_rules ORDER BY name ASC;";
        }
        else
        {
            cmd.CommandText = "SELECT * FROM sunlog_alert_rules WHERE project_id = '*' OR project_id = $pid ORDER BY name ASC;";
            cmd.Parameters.AddWithValue("$pid", projectId);
        }

        var list = new List<AlertRule>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(ReadAlertRule(reader));
        return list;
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sunlog_alert_rules (
                    id, project_id, name, trigger_type, window_minutes, threshold,
                    cooldown_minutes, channel_type, webhook_url, enabled, last_triggered_at
                ) VALUES (
                    $id, $pid, $name, $trig, $win, $thr, $cd, $ch, $url, $en, $last
                )
                ON CONFLICT(id) DO UPDATE SET
                    project_id = excluded.project_id,
                    name = excluded.name,
                    trigger_type = excluded.trigger_type,
                    window_minutes = excluded.window_minutes,
                    threshold = excluded.threshold,
                    cooldown_minutes = excluded.cooldown_minutes,
                    channel_type = excluded.channel_type,
                    webhook_url = excluded.webhook_url,
                    enabled = excluded.enabled;
                """;
            cmd.Parameters.AddWithValue("$id", rule.Id);
            cmd.Parameters.AddWithValue("$pid", rule.ProjectId);
            cmd.Parameters.AddWithValue("$name", rule.Name);
            cmd.Parameters.AddWithValue("$trig", (int)rule.TriggerType);
            cmd.Parameters.AddWithValue("$win", rule.WindowMinutes);
            cmd.Parameters.AddWithValue("$thr", rule.Threshold);
            cmd.Parameters.AddWithValue("$cd", rule.CooldownMinutes);
            cmd.Parameters.AddWithValue("$ch", rule.ChannelType);
            cmd.Parameters.AddWithValue("$url", rule.WebhookUrl);
            cmd.Parameters.AddWithValue("$en", rule.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$last", (object?)rule.LastTriggeredAt?.ToString("O") ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sunlog_alert_rules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE sunlog_alert_rules SET last_triggered_at = $at WHERE id = $id;";
            cmd.Parameters.AddWithValue("$at", triggeredAt.ToString("O"));
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    // ==================== ISunLogEventStore ====================

    public Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
        => WriteBatchIdempotentAsync(events, ct);

    public async Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        var inserted = new HashSet<string>(StringComparer.Ordinal);
        if (events.Count == 0) return inserted;

        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            using var evCmd = conn.CreateCommand();
            evCmd.Transaction = tx;
            evCmd.CommandText = """
                INSERT OR IGNORE INTO sunlog_events (
                    id, timestamp_ms, timestamp_iso, project_id, level, event_type,
                    service_name, environment, release_version, stack_hash, trace_id, span_id,
                    duration_ms, user_id, user_email, message, exception_type, stack_trace,
                    stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
                ) VALUES (
                    $id, $tsms, $tsiso, $pid, $lvl, $etype,
                    $svc, $env, $rel, $shash, $tid, $sid,
                    $dur, $uid, $uemail, $msg, $extype, $st,
                    $frames, $bc, $http, $tags, $props
                );
                """;

            using var ftsCmd = conn.CreateCommand();
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = """
                INSERT INTO sunlog_events_fts (event_id, message, exception_type, service_name, tags_text)
                VALUES ($id, $msg, $extype, $svc, $tags);
                """;

            foreach (var ev in events)
            {
                evCmd.Parameters.Clear();
                evCmd.Parameters.AddWithValue("$id", ev.Id);
                evCmd.Parameters.AddWithValue("$tsms", ev.Timestamp.ToUnixTimeMilliseconds());
                evCmd.Parameters.AddWithValue("$tsiso", ev.Timestamp.ToString("O"));
                evCmd.Parameters.AddWithValue("$pid", ev.ProjectId);
                evCmd.Parameters.AddWithValue("$lvl", (int)ev.Level);
                evCmd.Parameters.AddWithValue("$etype", (int)ev.EventType);
                evCmd.Parameters.AddWithValue("$svc", ev.ServiceName);
                evCmd.Parameters.AddWithValue("$env", ev.Environment);
                evCmd.Parameters.AddWithValue("$rel", ev.Release);
                evCmd.Parameters.AddWithValue("$shash", ev.StackHash);
                evCmd.Parameters.AddWithValue("$tid", (object?)ev.TraceId ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$sid", (object?)ev.SpanId ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$dur", ev.DurationMs);
                evCmd.Parameters.AddWithValue("$uid", (object?)ev.UserId ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$uemail", (object?)ev.UserEmail ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$msg", ev.Message);
                evCmd.Parameters.AddWithValue("$extype", (object?)ev.ExceptionType ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$st", (object?)ev.StackTrace ?? DBNull.Value);
                evCmd.Parameters.AddWithValue("$frames", JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default));
                evCmd.Parameters.AddWithValue("$bc", JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default));
                evCmd.Parameters.AddWithValue("$http", ev.Http is null ? DBNull.Value : JsonSerializer.Serialize(ev.Http, SunLogJson.Default));
                evCmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(ev.Tags, SunLogJson.Default));
                evCmd.Parameters.AddWithValue("$props", JsonSerializer.Serialize(ev.Properties, SunLogJson.Default));

                var affected = await evCmd.ExecuteNonQueryAsync(ct);
                if (affected <= 0)
                    continue; // Duplicate event ID: skip FTS insert and stack double-counting!

                inserted.Add(ev.Id);

                ftsCmd.Parameters.Clear();
                ftsCmd.Parameters.AddWithValue("$id", ev.Id);
                ftsCmd.Parameters.AddWithValue("$msg", ev.Message);
                ftsCmd.Parameters.AddWithValue("$extype", ev.ExceptionType ?? string.Empty);
                ftsCmd.Parameters.AddWithValue("$svc", ev.ServiceName);
                var tagsText = string.Join(' ', ev.Tags.Select(kv => $"{kv.Key}:{kv.Value}"));
                if (!string.IsNullOrWhiteSpace(ev.TraceId))
                    tagsText = string.IsNullOrEmpty(tagsText) ? ev.TraceId : $"{tagsText} {ev.TraceId}";
                ftsCmd.Parameters.AddWithValue("$tags", tagsText);
                await ftsCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return inserted;
        }
        finally { _writeLock.Release(); }
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        using var countCmd = conn.CreateCommand();
        using var dataCmd = conn.CreateCommand();

        void AddParam(string name, object val)
        {
            countCmd.Parameters.AddWithValue(name, val);
            dataCmd.Parameters.AddWithValue(name, val);
        }

        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("e.project_id = $pid"); AddParam("$pid", q.ProjectId); }
        if (q.MinLevel.HasValue) { where.Add("e.level >= $minlvl"); AddParam("$minlvl", (int)q.MinLevel.Value); }
        if (q.ExactLevel.HasValue) { where.Add("e.level = $exlvl"); AddParam("$exlvl", (int)q.ExactLevel.Value); }
        if (q.EventType.HasValue) { where.Add("e.event_type = $etype"); AddParam("$etype", (int)q.EventType.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("e.service_name = $svc"); AddParam("$svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("e.environment = $env"); AddParam("$env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.StackHash)) { where.Add("e.stack_hash = $shash"); AddParam("$shash", q.StackHash); }
        if (!string.IsNullOrWhiteSpace(q.TraceId)) { where.Add("e.trace_id = $tid"); AddParam("$tid", q.TraceId); }
        if (q.FromUtc.HasValue) { where.Add("e.timestamp_ms >= $from"); AddParam("$from", q.FromUtc.Value.ToUnixTimeMilliseconds()); }
        if (q.ToUtc.HasValue) { where.Add("e.timestamp_ms <= $to"); AddParam("$to", q.ToUtc.Value.ToUnixTimeMilliseconds()); }

        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var term = q.Search.Trim();
            var ftsExpr = BuildSafeTrigramFtsQuery(term);
            if (ftsExpr is not null)
            {
                where.Add("e.id IN (SELECT event_id FROM sunlog_events_fts WHERE sunlog_events_fts MATCH $fts)");
                AddParam("$fts", ftsExpr);
            }
            else
            {
                where.Add("(e.message LIKE $q OR e.exception_type LIKE $q OR e.service_name LIKE $q OR e.trace_id LIKE $q OR e.tags_json LIKE $q)");
                AddParam("$q", $"%{term}%");
            }
        }

        var whereClause = string.Join(" AND ", where);
        countCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_events e WHERE {whereClause};";
        var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT e.* FROM sunlog_events e WHERE {whereClause} ORDER BY e.timestamp_ms DESC LIMIT $lim OFFSET $off;";
        dataCmd.Parameters.AddWithValue("$lim", pageSize);
        dataCmd.Parameters.AddWithValue("$off", (page - 1) * pageSize);

        var items = new List<LogEvent>();
        await using var reader = await dataCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(ReadEvent(reader));

        return new PagedResult<LogEvent>(items, total, page, pageSize);
    }

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sunlog_events WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", eventId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadEvent(reader) : null;
    }

    public async Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var bucketMs = Math.Max(1, q.BucketMinutes) * 60_000L;
        var fromMs = q.FromUtc.ToUnixTimeMilliseconds();
        var toMs = q.ToUtc.ToUnixTimeMilliseconds();

        using var cmd = conn.CreateCommand();
        var projectFilter = string.IsNullOrWhiteSpace(q.ProjectId) ? "" : "AND project_id = $pid";
        cmd.CommandText = $"""
            SELECT
                (timestamp_ms / $bms) * $bms AS bucket_ms,
                COUNT(*) AS total_cnt,
                SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END) AS err_cnt,
                SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END) AS warn_cnt
            FROM sunlog_events
            WHERE timestamp_ms >= $from AND timestamp_ms <= $to {projectFilter}
            GROUP BY bucket_ms
            ORDER BY bucket_ms ASC;
            """;
        cmd.Parameters.AddWithValue("$bms", bucketMs);
        cmd.Parameters.AddWithValue("$from", fromMs);
        cmd.Parameters.AddWithValue("$to", toMs);
        if (!string.IsNullOrWhiteSpace(q.ProjectId))
            cmd.Parameters.AddWithValue("$pid", q.ProjectId);

        var map = new Dictionary<long, (long Total, long Err, long Warn)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            map[reader.GetInt64(0)] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        // Fill empty time buckets cleanly for smooth ECharts histograms
        var buckets = new List<HistogramBucket>();
        var alignedStart = (fromMs / bucketMs) * bucketMs;
        for (var ts = alignedStart; ts <= toMs; ts += bucketMs)
        {
            var stats = map.GetValueOrDefault(ts);
            buckets.Add(new HistogramBucket(DateTimeOffset.FromUnixTimeMilliseconds(ts), stats.Total, stats.Err, stats.Warn));
        }
        return buckets;
    }

    public async Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var cutoffMs = DateTimeOffset.UtcNow.AddHours(-Math.Max(1, hours)).ToUnixTimeMilliseconds();
        using var cmd = conn.CreateCommand();
        var filter = string.IsNullOrWhiteSpace(projectId) ? "" : "AND project_id = $pid";
        cmd.CommandText = $"""
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END), 0),
                COUNT(DISTINCT CASE WHEN user_id IS NOT NULL AND user_id != '' THEN user_id END)
            FROM sunlog_events
            WHERE timestamp_ms >= $cut {filter};
            """;
        cmd.Parameters.AddWithValue("$cut", cutoffMs);
        if (!string.IsNullOrWhiteSpace(projectId))
            cmd.Parameters.AddWithValue("$pid", projectId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)) : (0, 0, 0);
    }

    public async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenAsync(ct);
            var cutoffMs = cutoffUtc.ToUnixTimeMilliseconds();
            var projFilter = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = $pid";

            using var ftsDel = conn.CreateCommand();
            ftsDel.CommandText = $"DELETE FROM sunlog_events_fts WHERE event_id IN (SELECT id FROM sunlog_events WHERE timestamp_ms < $cut{projFilter});";
            ftsDel.Parameters.AddWithValue("$cut", cutoffMs);
            if (!string.IsNullOrWhiteSpace(projectId)) ftsDel.Parameters.AddWithValue("$pid", projectId);
            await ftsDel.ExecuteNonQueryAsync(ct);

            using var del = conn.CreateCommand();
            del.CommandText = $"DELETE FROM sunlog_events WHERE timestamp_ms < $cut{projFilter};";
            del.Parameters.AddWithValue("$cut", cutoffMs);
            if (!string.IsNullOrWhiteSpace(projectId)) del.Parameters.AddWithValue("$pid", projectId);
            return await del.ExecuteNonQueryAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    private static string? BuildSafeTrigramFtsQuery(string raw)
    {
        var tokens = raw.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return null;
        // SQLite FTS5 trigram tokenizer indexes 3+ char grams; short 1-2 char tokens (like "超时") fall back cleanly to LIKE.
        if (tokens.Any(t => t.Length < 3))
            return null;

        return string.Join(" AND ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\""));
    }

    private static ProjectInfo ReadProject(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Name = r.GetString(1),
        Slug = r.GetString(2),
        Platform = r.GetString(3),
        ApiKey = r.GetString(4),
        RetentionDays = r.GetInt32(5),
        CreatedAt = DateTimeOffset.Parse(r.GetString(6))
    };

    private static IssueStack ReadStack(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        ProjectId = r.GetString(1),
        StackHash = r.GetString(2),
        Title = r.GetString(3),
        ExceptionType = r.IsDBNull(4) ? null : r.GetString(4),
        Culprit = r.GetString(5),
        ServiceName = r.GetString(6),
        Environment = r.GetString(7),
        Status = (IssueStatus)r.GetInt32(8),
        Level = (LogEventLevel)r.GetInt32(9),
        FirstSeenAt = DateTimeOffset.Parse(r.GetString(10)),
        LastSeenAt = DateTimeOffset.Parse(r.GetString(11)),
        FirstRelease = r.GetString(12),
        LastRelease = r.GetString(13),
        FixedInRelease = r.IsDBNull(14) ? null : r.GetString(14),
        TotalOccurrences = r.GetInt64(15),
        AffectedUsers = r.GetInt64(16),
        SampleEventId = r.IsDBNull(17) ? null : r.GetString(17)
    };

    private static AlertRule ReadAlertRule(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        ProjectId = r.GetString(1),
        Name = r.GetString(2),
        TriggerType = (AlertTriggerType)r.GetInt32(3),
        WindowMinutes = r.GetInt32(4),
        Threshold = r.GetInt32(5),
        CooldownMinutes = r.GetInt32(6),
        ChannelType = r.GetString(7),
        WebhookUrl = r.GetString(8),
        Enabled = r.GetInt32(9) != 0,
        LastTriggeredAt = r.IsDBNull(10) ? null : DateTimeOffset.Parse(r.GetString(10))
    };

    private static LogEvent ReadEvent(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Timestamp = DateTimeOffset.Parse(r.GetString(2)),
        ProjectId = r.GetString(3),
        Level = (LogEventLevel)r.GetInt32(4),
        EventType = (LogEventType)r.GetInt32(5),
        ServiceName = r.GetString(6),
        Environment = r.GetString(7),
        Release = r.GetString(8),
        StackHash = r.GetString(9),
        TraceId = r.IsDBNull(10) ? null : r.GetString(10),
        SpanId = r.IsDBNull(11) ? null : r.GetString(11),
        DurationMs = r.GetDouble(12),
        UserId = r.IsDBNull(13) ? null : r.GetString(13),
        UserEmail = r.IsDBNull(14) ? null : r.GetString(14),
        Message = r.GetString(15),
        ExceptionType = r.IsDBNull(16) ? null : r.GetString(16),
        StackTrace = r.IsDBNull(17) ? null : r.GetString(17),
        StackFrames = JsonSerializer.Deserialize<List<StackFrameInfo>>(r.GetString(18), SunLogJson.Default) ?? [],
        Breadcrumbs = JsonSerializer.Deserialize<List<BreadcrumbInfo>>(r.GetString(19), SunLogJson.Default) ?? [],
        Http = r.IsDBNull(20) ? null : JsonSerializer.Deserialize<HttpContextInfo>(r.GetString(20), SunLogJson.Default),
        Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(21), SunLogJson.Default) ?? new(),
        Properties = JsonSerializer.Deserialize<Dictionary<string, object?>>(r.GetString(22), SunLogJson.Default) ?? new()
    };

    public void Dispose() => _writeLock.Dispose();
}
