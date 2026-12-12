using System.Text;
using System.Text.Json;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Storage.MySql;

/// <summary>
/// Production MySQL 8+ storage provider supporting both metadata and high-throughput batched event storage.
/// </summary>
public sealed class MySqlSunLogStorage : ISunLogMetadataStore, ISunLogEventStore
{
    private readonly string _connectionString;
    public string ProviderName => "mysql";

    public MySqlSunLogStorage(string connectionString)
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
            sample_event_id VARCHAR(64) NULL,
            ai_diagnosis_json LONGTEXT NULL,
            UNIQUE KEY uk_project_hash (project_id, stack_hash),
            KEY idx_project_status_last (project_id, status, last_seen_at DESC)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

        CREATE TABLE IF NOT EXISTS sunlog_stack_users (
            stack_id VARCHAR(64) NOT NULL,
            user_key VARCHAR(128) NOT NULL,
            PRIMARY KEY (stack_id, user_key)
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

        CREATE TABLE IF NOT EXISTS sunlog_events (
            id VARCHAR(64) PRIMARY KEY,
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
            message TEXT NOT NULL,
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
            FULLTEXT KEY ft_message (message, exception_type)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """;

    private async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new MySqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        foreach (var stmt in BuildSchemaDdl().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await using var cmd = new MySqlCommand(stmt, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using var cnt = new MySqlCommand("SELECT COUNT(*) FROM sunlog_projects", conn);
        if (Convert.ToInt64(await cnt.ExecuteScalarAsync(ct)) == 0)
        {
            await UpsertProjectAsync(new ProjectInfo
            {
                Id = "proj-default",
                Name = "默认示例项目",
                Slug = "default",
                Platform = "universal",
                ApiKey = "sl_demo_default_key_sunlog"
            }, ct);
        }
    }

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects ORDER BY created_at ASC", conn);
        var list = new List<ProjectInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadProject(r));
        return list;
    }

    public async Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadProject(r) : null;
    }

    public async Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE api_key = @key", conn);
        cmd.Parameters.AddWithValue("@key", apiKey);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadProject(r) : null;
    }

    public async Task<ProjectInfo> UpsertProjectAsync(ProjectInfo p, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("""
            INSERT INTO sunlog_projects (id, name, slug, platform, api_key, retention_days, created_at)
            VALUES (@id, @name, @slug, @platform, @key, @ret, @created)
            ON DUPLICATE KEY UPDATE name=VALUES(name), slug=VALUES(slug), platform=VALUES(platform), api_key=VALUES(api_key), retention_days=VALUES(retention_days)
            """, conn);
        cmd.Parameters.AddWithValue("@id", p.Id);
        cmd.Parameters.AddWithValue("@name", p.Name);
        cmd.Parameters.AddWithValue("@slug", p.Slug);
        cmd.Parameters.AddWithValue("@platform", p.Platform);
        cmd.Parameters.AddWithValue("@key", p.ApiKey);
        cmd.Parameters.AddWithValue("@ret", p.RetentionDays);
        cmd.Parameters.AddWithValue("@created", p.CreatedAt.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct);
        return p;
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("DELETE FROM sunlog_projects WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("@id", projectId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<StackUpsertResult> UpsertStackOccurrenceAsync(StackOccurrenceUpdate u, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = await GetStackByHashInternalAsync(conn, tx, u.ProjectId, u.StackHash, ct);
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

            await using var ins = new MySqlCommand("""
                INSERT INTO sunlog_issue_stacks (
                    id, project_id, stack_hash, title, exception_type, culprit, service_name, environment,
                    status, level, first_seen_at, last_seen_at, first_release, last_release,
                    total_occurrences, affected_users, sample_event_id
                ) VALUES (
                    @id, @pid, @hash, @title, @extype, @culprit, @svc, @env,
                    @status, @level, @first, @last, @frel, @lrel, 1, @users, @sample
                )
                """, conn, tx);
            ins.Parameters.AddWithValue("@id", created.Id);
            ins.Parameters.AddWithValue("@pid", created.ProjectId);
            ins.Parameters.AddWithValue("@hash", created.StackHash);
            ins.Parameters.AddWithValue("@title", created.Title);
            ins.Parameters.AddWithValue("@extype", (object?)created.ExceptionType ?? DBNull.Value);
            ins.Parameters.AddWithValue("@culprit", created.Culprit);
            ins.Parameters.AddWithValue("@svc", created.ServiceName);
            ins.Parameters.AddWithValue("@env", created.Environment);
            ins.Parameters.AddWithValue("@status", (int)created.Status);
            ins.Parameters.AddWithValue("@level", (int)created.Level);
            ins.Parameters.AddWithValue("@first", created.FirstSeenAt.UtcDateTime);
            ins.Parameters.AddWithValue("@last", created.LastSeenAt.UtcDateTime);
            ins.Parameters.AddWithValue("@frel", created.FirstRelease);
            ins.Parameters.AddWithValue("@lrel", created.LastRelease);
            ins.Parameters.AddWithValue("@users", created.AffectedUsers);
            ins.Parameters.AddWithValue("@sample", (object?)created.SampleEventId ?? DBNull.Value);
            await ins.ExecuteNonQueryAsync(ct);

            if (!string.IsNullOrWhiteSpace(u.UserId))
                await RecordStackUserAsync(conn, tx, created.Id, u.UserId!, ct);

            await tx.CommitAsync(ct);
            return new StackUpsertResult(created, true, false);
        }

        var regressed = existing.Status == IssueStatus.Fixed &&
            !string.Equals(existing.FixedInRelease, u.Release, StringComparison.OrdinalIgnoreCase);
        var addedUser = !string.IsNullOrWhiteSpace(u.UserId) && await RecordStackUserAsync(conn, tx, existing.Id, u.UserId!, ct);

        var updated = existing with
        {
            Status = regressed ? IssueStatus.Regressed : existing.Status,
            LastSeenAt = u.OccurredAt > existing.LastSeenAt ? u.OccurredAt : existing.LastSeenAt,
            LastRelease = u.Release,
            TotalOccurrences = existing.TotalOccurrences + 1,
            AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
            SampleEventId = u.SampleEventId
        };

        await using var upd = new MySqlCommand("""
            UPDATE sunlog_issue_stacks SET status=@status, last_seen_at=@last, last_release=@lrel,
                total_occurrences=@cnt, affected_users=@users, sample_event_id=@sample WHERE id=@id
            """, conn, tx);
        upd.Parameters.AddWithValue("@status", (int)updated.Status);
        upd.Parameters.AddWithValue("@last", updated.LastSeenAt.UtcDateTime);
        upd.Parameters.AddWithValue("@lrel", updated.LastRelease);
        upd.Parameters.AddWithValue("@cnt", updated.TotalOccurrences);
        upd.Parameters.AddWithValue("@users", updated.AffectedUsers);
        upd.Parameters.AddWithValue("@sample", (object?)updated.SampleEventId ?? DBNull.Value);
        upd.Parameters.AddWithValue("@id", updated.Id);
        await upd.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
        return new StackUpsertResult(updated, false, regressed);
    }

    private static async Task<bool> RecordStackUserAsync(MySqlConnection conn, MySqlTransaction tx, string stackId, string userKey, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("INSERT IGNORE INTO sunlog_stack_users (stack_id, user_key) VALUES (@sid, @uk)", conn, tx);
        cmd.Parameters.AddWithValue("@sid", stackId);
        cmd.Parameters.AddWithValue("@uk", userKey);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<IssueStack?> GetStackByHashInternalAsync(MySqlConnection conn, MySqlTransaction? tx, string pid, string hash, CancellationToken ct)
    {
        await using var cmd = new MySqlCommand("SELECT * FROM sunlog_issue_stacks WHERE project_id=@pid AND stack_hash=@hash", conn, tx);
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@hash", hash);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadStack(r) : null;
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        await using var cntCmd = new MySqlCommand { Connection = conn };
        await using var dataCmd = new MySqlCommand { Connection = conn };

        void AddP(string k, object v) { cntCmd.Parameters.AddWithValue(k, v); dataCmd.Parameters.AddWithValue(k, v); }
        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id=@pid"); AddP("@pid", q.ProjectId); }
        if (q.Status.HasValue) { where.Add("status=@st"); AddP("@st", (int)q.Status.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name=@svc"); AddP("@svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment=@env"); AddP("@env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.Search)) { where.Add("(title LIKE @q OR culprit LIKE @q)"); AddP("@q", $"%{q.Search.Trim()}%"); }

        var w = string.Join(" AND ", where);
        var order = q.SortBy == "occurrences" ? "total_occurrences DESC, last_seen_at DESC" : "last_seen_at DESC";
        cntCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_issue_stacks WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page);
        var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM sunlog_issue_stacks WHERE {w} ORDER BY {order} LIMIT @lim OFFSET @off";
        dataCmd.Parameters.AddWithValue("@lim", ps);
        dataCmd.Parameters.AddWithValue("@off", (page - 1) * ps);

        var items = new List<IssueStack>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadStack(r));
        return new PagedResult<IssueStack>(items, total, page, ps);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT * FROM sunlog_issue_stacks WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("@id", stackId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadStack(r) : null;
    }

    public async Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        return await GetStackByHashInternalAsync(conn, null, projectId, stackHash, ct);
    }

    public async Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("UPDATE sunlog_issue_stacks SET status=@st, fixed_in_release=COALESCE(@fr, fixed_in_release) WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("@st", (int)status);
        cmd.Parameters.AddWithValue("@fr", (object?)fixedInRelease ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", stackId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var w = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id=@pid";
        await using var cmd = new MySqlCommand($"SELECT COALESCE(SUM(CASE WHEN status IN (0,3) THEN 1 ELSE 0 END),0), COALESCE(SUM(CASE WHEN status=3 THEN 1 ELSE 0 END),0) FROM sunlog_issue_stacks {w}", conn);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt64(0), r.GetInt64(1)) : (0, 0);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand(
            string.IsNullOrWhiteSpace(projectId)
                ? "SELECT * FROM sunlog_alert_rules ORDER BY name ASC"
                : "SELECT * FROM sunlog_alert_rules WHERE project_id='*' OR project_id=@pid ORDER BY name ASC", conn);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        var list = new List<AlertRule>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadAlertRule(r));
        return list;
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("""
            INSERT INTO sunlog_alert_rules (id, project_id, name, trigger_type, window_minutes, threshold, cooldown_minutes, channel_type, webhook_url, enabled, last_triggered_at)
            VALUES (@id, @pid, @name, @trig, @win, @thr, @cd, @ch, @url, @en, @last)
            ON DUPLICATE KEY UPDATE project_id=VALUES(project_id), name=VALUES(name), trigger_type=VALUES(trigger_type),
                window_minutes=VALUES(window_minutes), threshold=VALUES(threshold), cooldown_minutes=VALUES(cooldown_minutes),
                channel_type=VALUES(channel_type), webhook_url=VALUES(webhook_url), enabled=VALUES(enabled)
            """, conn);
        cmd.Parameters.AddWithValue("@id", rule.Id);
        cmd.Parameters.AddWithValue("@pid", rule.ProjectId);
        cmd.Parameters.AddWithValue("@name", rule.Name);
        cmd.Parameters.AddWithValue("@trig", (int)rule.TriggerType);
        cmd.Parameters.AddWithValue("@win", rule.WindowMinutes);
        cmd.Parameters.AddWithValue("@thr", rule.Threshold);
        cmd.Parameters.AddWithValue("@cd", rule.CooldownMinutes);
        cmd.Parameters.AddWithValue("@ch", rule.ChannelType);
        cmd.Parameters.AddWithValue("@url", rule.WebhookUrl);
        cmd.Parameters.AddWithValue("@en", rule.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@last", (object?)rule.LastTriggeredAt?.UtcDateTime ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("DELETE FROM sunlog_alert_rules WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("@id", ruleId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("UPDATE sunlog_alert_rules SET last_triggered_at=@at WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("@at", triggeredAt.UtcDateTime);
        cmd.Parameters.AddWithValue("@id", ruleId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;
        await using var conn = await OpenAsync(ct);

        const int chunkSize = 200;
        for (var offset = 0; offset < events.Count; offset += chunkSize)
        {
            var chunk = events.Skip(offset).Take(chunkSize).ToList();
            var sb = new StringBuilder("""
                INSERT INTO sunlog_events (
                    id, timestamp_ms, timestamp_utc, project_id, level, event_type,
                    service_name, environment, release_version, stack_hash, trace_id, span_id,
                    duration_ms, user_id, user_email, message, exception_type, stack_trace,
                    stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
                ) VALUES 
                """);

            await using var cmd = new MySqlCommand { Connection = conn };
            for (var i = 0; i < chunk.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($"(@id{i},@ms{i},@utc{i},@pid{i},@lvl{i},@et{i},@svc{i},@env{i},@rel{i},@sh{i},@tid{i},@sid{i},@dur{i},@uid{i},@uem{i},@msg{i},@ext{i},@st{i},@fr{i},@bc{i},@hp{i},@tg{i},@pr{i})");
                var ev = chunk[i];
                cmd.Parameters.AddWithValue($"@id{i}", ev.Id);
                cmd.Parameters.AddWithValue($"@ms{i}", ev.Timestamp.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue($"@utc{i}", ev.Timestamp.UtcDateTime);
                cmd.Parameters.AddWithValue($"@pid{i}", ev.ProjectId);
                cmd.Parameters.AddWithValue($"@lvl{i}", (int)ev.Level);
                cmd.Parameters.AddWithValue($"@et{i}", (int)ev.EventType);
                cmd.Parameters.AddWithValue($"@svc{i}", ev.ServiceName);
                cmd.Parameters.AddWithValue($"@env{i}", ev.Environment);
                cmd.Parameters.AddWithValue($"@rel{i}", ev.Release);
                cmd.Parameters.AddWithValue($"@sh{i}", ev.StackHash);
                cmd.Parameters.AddWithValue($"@tid{i}", (object?)ev.TraceId ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@sid{i}", (object?)ev.SpanId ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@dur{i}", ev.DurationMs);
                cmd.Parameters.AddWithValue($"@uid{i}", (object?)ev.UserId ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@uem{i}", (object?)ev.UserEmail ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@msg{i}", ev.Message);
                cmd.Parameters.AddWithValue($"@ext{i}", (object?)ev.ExceptionType ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@st{i}", (object?)ev.StackTrace ?? DBNull.Value);
                cmd.Parameters.AddWithValue($"@fr{i}", JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default));
                cmd.Parameters.AddWithValue($"@bc{i}", JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default));
                cmd.Parameters.AddWithValue($"@hp{i}", ev.Http is null ? DBNull.Value : JsonSerializer.Serialize(ev.Http, SunLogJson.Default));
                cmd.Parameters.AddWithValue($"@tg{i}", JsonSerializer.Serialize(ev.Tags, SunLogJson.Default));
                cmd.Parameters.AddWithValue($"@pr{i}", JsonSerializer.Serialize(ev.Properties, SunLogJson.Default));
            }

            cmd.CommandText = sb.ToString();
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        await using var cntCmd = new MySqlCommand { Connection = conn };
        await using var dataCmd = new MySqlCommand { Connection = conn };

        void AddP(string k, object v) { cntCmd.Parameters.AddWithValue(k, v); dataCmd.Parameters.AddWithValue(k, v); }
        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id=@pid"); AddP("@pid", q.ProjectId); }
        if (q.MinLevel.HasValue) { where.Add("level>=@minl"); AddP("@minl", (int)q.MinLevel.Value); }
        if (q.ExactLevel.HasValue) { where.Add("level=@exl"); AddP("@exl", (int)q.ExactLevel.Value); }
        if (q.EventType.HasValue) { where.Add("event_type=@et"); AddP("@et", (int)q.EventType.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name=@svc"); AddP("@svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment=@env"); AddP("@env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.StackHash)) { where.Add("stack_hash=@sh"); AddP("@sh", q.StackHash); }
        if (!string.IsNullOrWhiteSpace(q.TraceId)) { where.Add("trace_id=@tid"); AddP("@tid", q.TraceId); }
        if (q.FromUtc.HasValue) { where.Add("timestamp_ms>=@fr"); AddP("@fr", q.FromUtc.Value.ToUnixTimeMilliseconds()); }
        if (q.ToUtc.HasValue) { where.Add("timestamp_ms<=@to"); AddP("@to", q.ToUtc.Value.ToUnixTimeMilliseconds()); }
        if (!string.IsNullOrWhiteSpace(q.Search)) { where.Add("(message LIKE @q OR exception_type LIKE @q OR service_name LIKE @q)"); AddP("@q", $"%{q.Search.Trim()}%"); }

        var w = string.Join(" AND ", where);
        cntCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_events WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page);
        var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM sunlog_events WHERE {w} ORDER BY timestamp_ms DESC LIMIT @lim OFFSET @off";
        dataCmd.Parameters.AddWithValue("@lim", ps);
        dataCmd.Parameters.AddWithValue("@off", (page - 1) * ps);

        var items = new List<LogEvent>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadEvent(r));
        return new PagedResult<LogEvent>(items, total, page, ps);
    }

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT * FROM sunlog_events WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("@id", eventId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadEvent(r) : null;
    }

    public async Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var bms = Math.Max(1, q.BucketMinutes) * 60_000L;
        var fromMs = q.FromUtc.ToUnixTimeMilliseconds();
        var toMs = q.ToUtc.ToUnixTimeMilliseconds();
        var pf = string.IsNullOrWhiteSpace(q.ProjectId) ? "" : "AND project_id=@pid";

        await using var cmd = new MySqlCommand($"""
            SELECT FLOOR(timestamp_ms / @bms) * @bms AS b, COUNT(*),
                   SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END)
            FROM sunlog_events WHERE timestamp_ms >= @fr AND timestamp_ms <= @to {pf}
            GROUP BY b ORDER BY b ASC
            """, conn);
        cmd.Parameters.AddWithValue("@bms", bms);
        cmd.Parameters.AddWithValue("@fr", fromMs);
        cmd.Parameters.AddWithValue("@to", toMs);
        if (!string.IsNullOrWhiteSpace(q.ProjectId)) cmd.Parameters.AddWithValue("@pid", q.ProjectId);

        var map = new Dictionary<long, (long, long, long)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) map[r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));

        var list = new List<HistogramBucket>();
        for (var ts = (fromMs / bms) * bms; ts <= toMs; ts += bms)
        {
            var s = map.GetValueOrDefault(ts);
            list.Add(new HistogramBucket(DateTimeOffset.FromUnixTimeMilliseconds(ts), s.Item1, s.Item2, s.Item3));
        }
        return list;
    }

    public async Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var cut = DateTimeOffset.UtcNow.AddHours(-Math.Max(1, hours)).ToUnixTimeMilliseconds();
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : "AND project_id=@pid";
        await using var cmd = new MySqlCommand($"SELECT COUNT(*), COALESCE(SUM(CASE WHEN level>=4 THEN 1 ELSE 0 END),0), COUNT(DISTINCT NULLIF(user_id,'')) FROM sunlog_events WHERE timestamp_ms>=@c {pf}", conn);
        cmd.Parameters.AddWithValue("@c", cut);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)) : (0, 0, 0);
    }

    public async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = @pid";
        await using var cmd = new MySqlCommand($"DELETE FROM sunlog_events WHERE timestamp_ms < @cut{pf}", conn);
        cmd.Parameters.AddWithValue("@cut", cutoffUtc.ToUnixTimeMilliseconds());
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static ProjectInfo ReadProject(MySqlDataReader r) => new()
    {
        Id = r.GetString(0), Name = r.GetString(1), Slug = r.GetString(2), Platform = r.GetString(3),
        ApiKey = r.GetString(4), RetentionDays = r.GetInt32(5), CreatedAt = new DateTimeOffset(r.GetDateTime(6), TimeSpan.Zero)
    };

    private static IssueStack ReadStack(MySqlDataReader r) => new()
    {
        Id = r.GetString(0), ProjectId = r.GetString(1), StackHash = r.GetString(2), Title = r.GetString(3),
        ExceptionType = r.IsDBNull(4) ? null : r.GetString(4), Culprit = r.GetString(5), ServiceName = r.GetString(6),
        Environment = r.GetString(7), Status = (IssueStatus)r.GetInt32(8), Level = (LogEventLevel)r.GetInt32(9),
        FirstSeenAt = new DateTimeOffset(r.GetDateTime(10), TimeSpan.Zero), LastSeenAt = new DateTimeOffset(r.GetDateTime(11), TimeSpan.Zero),
        FirstRelease = r.GetString(12), LastRelease = r.GetString(13), FixedInRelease = r.IsDBNull(14) ? null : r.GetString(14),
        TotalOccurrences = r.GetInt64(15), AffectedUsers = r.GetInt64(16), SampleEventId = r.IsDBNull(17) ? null : r.GetString(17)
    };

    private static AlertRule ReadAlertRule(MySqlDataReader r) => new()
    {
        Id = r.GetString(0), ProjectId = r.GetString(1), Name = r.GetString(2), TriggerType = (AlertTriggerType)r.GetInt32(3),
        WindowMinutes = r.GetInt32(4), Threshold = r.GetInt32(5), CooldownMinutes = r.GetInt32(6), ChannelType = r.GetString(7),
        WebhookUrl = r.GetString(8), Enabled = r.GetInt32(9) != 0,
        LastTriggeredAt = r.IsDBNull(10) ? null : new DateTimeOffset(r.GetDateTime(10), TimeSpan.Zero)
    };

    private static LogEvent ReadEvent(MySqlDataReader r) => new()
    {
        Id = r.GetString(0), Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
        ProjectId = r.GetString(3), Level = (LogEventLevel)r.GetInt32(4), EventType = (LogEventType)r.GetInt32(5),
        ServiceName = r.GetString(6), Environment = r.GetString(7), Release = r.GetString(8), StackHash = r.GetString(9),
        TraceId = r.IsDBNull(10) ? null : r.GetString(10), SpanId = r.IsDBNull(11) ? null : r.GetString(11),
        DurationMs = r.GetDouble(12), UserId = r.IsDBNull(13) ? null : r.GetString(13), UserEmail = r.IsDBNull(14) ? null : r.GetString(14),
        Message = r.GetString(15), ExceptionType = r.IsDBNull(16) ? null : r.GetString(16), StackTrace = r.IsDBNull(17) ? null : r.GetString(17),
        StackFrames = JsonSerializer.Deserialize<List<StackFrameInfo>>(r.GetString(18), SunLogJson.Default) ?? [],
        Breadcrumbs = JsonSerializer.Deserialize<List<BreadcrumbInfo>>(r.GetString(19), SunLogJson.Default) ?? [],
        Http = r.IsDBNull(20) ? null : JsonSerializer.Deserialize<HttpContextInfo>(r.GetString(20), SunLogJson.Default),
        Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(21), SunLogJson.Default) ?? new(),
        Properties = JsonSerializer.Deserialize<Dictionary<string, object?>>(r.GetString(22), SunLogJson.Default) ?? new()
    };
}
