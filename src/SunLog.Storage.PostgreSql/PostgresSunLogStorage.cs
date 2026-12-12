using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Storage.PostgreSql;

/// <summary>
/// Production PostgreSQL 15+ storage provider featuring Npgsql binary COPY ingestion,
/// JSONB metadata, and GIN full-text indexing.
/// </summary>
public sealed class PostgresSunLogStorage : ISunLogMetadataStore, ISunLogEventStore
{
    private readonly string _connectionString;
    public string ProviderName => "postgres";

    public PostgresSunLogStorage(string connectionString)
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
            ai_diagnosis_json JSONB NULL,
            UNIQUE (project_id, stack_hash)
        );
        CREATE INDEX IF NOT EXISTS idx_pg_stacks_proj_status ON sunlog_issue_stacks(project_id, status, last_seen_at DESC);

        CREATE TABLE IF NOT EXISTS sunlog_stack_users (
            stack_id TEXT NOT NULL,
            user_key TEXT NOT NULL,
            PRIMARY KEY (stack_id, user_key)
        );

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

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(BuildSchemaDdl(), conn);
        await cmd.ExecuteNonQueryAsync(ct);

        await using var cnt = new NpgsqlCommand("SELECT COUNT(*) FROM sunlog_projects", conn);
        if (Convert.ToInt64(await cnt.ExecuteScalarAsync(ct)) == 0)
        {
            await UpsertProjectAsync(new ProjectInfo
            {
                Id = "proj-default", Name = "默认示例项目", Slug = "default",
                Platform = "universal", ApiKey = "sl_demo_default_key_sunlog"
            }, ct);
        }
    }

    public async Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects ORDER BY created_at ASC", conn);
        var list = new List<ProjectInfo>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadProject(r));
        return list;
    }

    public async Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("id", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadProject(r) : null;
    }

    public async Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id, name, slug, platform, api_key, retention_days, created_at FROM sunlog_projects WHERE api_key=@k", conn);
        cmd.Parameters.AddWithValue("k", apiKey);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadProject(r) : null;
    }

    public async Task<ProjectInfo> UpsertProjectAsync(ProjectInfo p, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sunlog_projects (id, name, slug, platform, api_key, retention_days, created_at)
            VALUES (@id, @name, @slug, @platform, @key, @ret, @created)
            ON CONFLICT (id) DO UPDATE SET name=EXCLUDED.name, slug=EXCLUDED.slug, platform=EXCLUDED.platform, api_key=EXCLUDED.api_key, retention_days=EXCLUDED.retention_days
            """, conn);
        cmd.Parameters.AddWithValue("id", p.Id);
        cmd.Parameters.AddWithValue("name", p.Name);
        cmd.Parameters.AddWithValue("slug", p.Slug);
        cmd.Parameters.AddWithValue("platform", p.Platform);
        cmd.Parameters.AddWithValue("key", p.ApiKey);
        cmd.Parameters.AddWithValue("ret", p.RetentionDays);
        cmd.Parameters.AddWithValue("created", p.CreatedAt);
        await cmd.ExecuteNonQueryAsync(ct);
        return p;
    }

    public async Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM sunlog_projects WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("id", projectId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<StackUpsertResult> UpsertStackOccurrenceAsync(StackOccurrenceUpdate u, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        IssueStack? existing = null;
        await using (var sel = new NpgsqlCommand("SELECT * FROM sunlog_issue_stacks WHERE project_id=@pid AND stack_hash=@hash", conn, tx))
        {
            sel.Parameters.AddWithValue("pid", u.ProjectId);
            sel.Parameters.AddWithValue("hash", u.StackHash);
            await using var r = await sel.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) existing = ReadStack(r);
        }

        if (existing is null)
        {
            var created = new IssueStack
            {
                ProjectId = u.ProjectId, StackHash = u.StackHash, Title = u.Title, ExceptionType = u.ExceptionType,
                Culprit = u.Culprit, ServiceName = u.ServiceName, Environment = u.Environment,
                Status = IssueStatus.Open, Level = u.Level, FirstSeenAt = u.OccurredAt, LastSeenAt = u.OccurredAt,
                FirstRelease = u.Release, LastRelease = u.Release, TotalOccurrences = 1,
                AffectedUsers = string.IsNullOrWhiteSpace(u.UserId) ? 0 : 1, SampleEventId = u.SampleEventId
            };

            await using var ins = new NpgsqlCommand("""
                INSERT INTO sunlog_issue_stacks (
                    id, project_id, stack_hash, title, exception_type, culprit, service_name, environment,
                    status, level, first_seen_at, last_seen_at, first_release, last_release, total_occurrences, affected_users, sample_event_id
                ) VALUES (@id,@pid,@hash,@title,@ext,@cul,@svc,@env,@st,@lvl,@first,@last,@frel,@lrel,1,@users,@sample)
                """, conn, tx);
            ins.Parameters.AddWithValue("id", created.Id);
            ins.Parameters.AddWithValue("pid", created.ProjectId);
            ins.Parameters.AddWithValue("hash", created.StackHash);
            ins.Parameters.AddWithValue("title", created.Title);
            ins.Parameters.AddWithValue("ext", (object?)created.ExceptionType ?? DBNull.Value);
            ins.Parameters.AddWithValue("cul", created.Culprit);
            ins.Parameters.AddWithValue("svc", created.ServiceName);
            ins.Parameters.AddWithValue("env", created.Environment);
            ins.Parameters.AddWithValue("st", (int)created.Status);
            ins.Parameters.AddWithValue("lvl", (int)created.Level);
            ins.Parameters.AddWithValue("first", created.FirstSeenAt);
            ins.Parameters.AddWithValue("last", created.LastSeenAt);
            ins.Parameters.AddWithValue("frel", created.FirstRelease);
            ins.Parameters.AddWithValue("lrel", created.LastRelease);
            ins.Parameters.AddWithValue("users", created.AffectedUsers);
            ins.Parameters.AddWithValue("sample", (object?)created.SampleEventId ?? DBNull.Value);
            await ins.ExecuteNonQueryAsync(ct);

            if (!string.IsNullOrWhiteSpace(u.UserId))
                await RecordUserAsync(conn, tx, created.Id, u.UserId!, ct);

            await tx.CommitAsync(ct);
            return new StackUpsertResult(created, true, false);
        }

        var regressed = existing.Status == IssueStatus.Fixed && !string.Equals(existing.FixedInRelease, u.Release, StringComparison.OrdinalIgnoreCase);
        var addedUser = !string.IsNullOrWhiteSpace(u.UserId) && await RecordUserAsync(conn, tx, existing.Id, u.UserId!, ct);
        var updated = existing with
        {
            Status = regressed ? IssueStatus.Regressed : existing.Status,
            LastSeenAt = u.OccurredAt > existing.LastSeenAt ? u.OccurredAt : existing.LastSeenAt,
            LastRelease = u.Release,
            TotalOccurrences = existing.TotalOccurrences + 1,
            AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
            SampleEventId = u.SampleEventId
        };

        await using var upd = new NpgsqlCommand("UPDATE sunlog_issue_stacks SET status=@st, last_seen_at=@last, last_release=@lrel, total_occurrences=@cnt, affected_users=@users, sample_event_id=@sample WHERE id=@id", conn, tx);
        upd.Parameters.AddWithValue("st", (int)updated.Status);
        upd.Parameters.AddWithValue("last", updated.LastSeenAt);
        upd.Parameters.AddWithValue("lrel", updated.LastRelease);
        upd.Parameters.AddWithValue("cnt", updated.TotalOccurrences);
        upd.Parameters.AddWithValue("users", updated.AffectedUsers);
        upd.Parameters.AddWithValue("sample", (object?)updated.SampleEventId ?? DBNull.Value);
        upd.Parameters.AddWithValue("id", updated.Id);
        await upd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return new StackUpsertResult(updated, false, regressed);
    }

    private static async Task<bool> RecordUserAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sid, string uk, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("INSERT INTO sunlog_stack_users (stack_id, user_key) VALUES (@s, @u) ON CONFLICT DO NOTHING", conn, tx);
        cmd.Parameters.AddWithValue("s", sid);
        cmd.Parameters.AddWithValue("u", uk);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        await using var cntCmd = new NpgsqlCommand { Connection = conn };
        await using var dataCmd = new NpgsqlCommand { Connection = conn };
        void AddP(string k, object v) { cntCmd.Parameters.AddWithValue(k, v); dataCmd.Parameters.AddWithValue(k, v); }

        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id=@pid"); AddP("pid", q.ProjectId); }
        if (q.Status.HasValue) { where.Add("status=@st"); AddP("st", (int)q.Status.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name=@svc"); AddP("svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment=@env"); AddP("env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.Search)) { where.Add("(title ILIKE @q OR culprit ILIKE @q)"); AddP("q", $"%{q.Search.Trim()}%"); }

        var w = string.Join(" AND ", where);
        var order = q.SortBy == "occurrences" ? "total_occurrences DESC, last_seen_at DESC" : "last_seen_at DESC";
        cntCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_issue_stacks WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));
        var page = Math.Max(1, q.Page); var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM sunlog_issue_stacks WHERE {w} ORDER BY {order} LIMIT @lim OFFSET @off";
        dataCmd.Parameters.AddWithValue("lim", ps); dataCmd.Parameters.AddWithValue("off", (page - 1) * ps);
        var items = new List<IssueStack>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadStack(r));
        return new PagedResult<IssueStack>(items, total, page, ps);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT * FROM sunlog_issue_stacks WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("id", stackId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadStack(r) : null;
    }

    public async Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT * FROM sunlog_issue_stacks WHERE project_id=@pid AND stack_hash=@h", conn);
        cmd.Parameters.AddWithValue("pid", projectId); cmd.Parameters.AddWithValue("h", stackHash);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadStack(r) : null;
    }

    public async Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("UPDATE sunlog_issue_stacks SET status=@st, fixed_in_release=COALESCE(@fr, fixed_in_release) WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("st", (int)status);
        cmd.Parameters.AddWithValue("fr", (object?)fixedInRelease ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id", stackId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var w = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id=@pid";
        await using var cmd = new NpgsqlCommand($"SELECT COALESCE(SUM(CASE WHEN status IN (0,3) THEN 1 ELSE 0 END),0), COALESCE(SUM(CASE WHEN status=3 THEN 1 ELSE 0 END),0) FROM sunlog_issue_stacks {w}", conn);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt64(0), r.GetInt64(1)) : (0, 0);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(string.IsNullOrWhiteSpace(projectId) ? "SELECT * FROM sunlog_alert_rules ORDER BY name ASC" : "SELECT * FROM sunlog_alert_rules WHERE project_id='*' OR project_id=@pid ORDER BY name ASC", conn);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("pid", projectId);
        var list = new List<AlertRule>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(ReadAlertRule(r));
        return list;
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO sunlog_alert_rules (id, project_id, name, trigger_type, window_minutes, threshold, cooldown_minutes, channel_type, webhook_url, enabled, last_triggered_at)
            VALUES (@id,@pid,@name,@trig,@win,@thr,@cd,@ch,@url,@en,@last)
            ON CONFLICT (id) DO UPDATE SET project_id=EXCLUDED.project_id, name=EXCLUDED.name, trigger_type=EXCLUDED.trigger_type,
                window_minutes=EXCLUDED.window_minutes, threshold=EXCLUDED.threshold, cooldown_minutes=EXCLUDED.cooldown_minutes,
                channel_type=EXCLUDED.channel_type, webhook_url=EXCLUDED.webhook_url, enabled=EXCLUDED.enabled
            """, conn);
        cmd.Parameters.AddWithValue("id", rule.Id); cmd.Parameters.AddWithValue("pid", rule.ProjectId);
        cmd.Parameters.AddWithValue("name", rule.Name); cmd.Parameters.AddWithValue("trig", (int)rule.TriggerType);
        cmd.Parameters.AddWithValue("win", rule.WindowMinutes); cmd.Parameters.AddWithValue("thr", rule.Threshold);
        cmd.Parameters.AddWithValue("cd", rule.CooldownMinutes); cmd.Parameters.AddWithValue("ch", rule.ChannelType);
        cmd.Parameters.AddWithValue("url", rule.WebhookUrl); cmd.Parameters.AddWithValue("en", rule.Enabled);
        cmd.Parameters.AddWithValue("last", (object?)rule.LastTriggeredAt ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM sunlog_alert_rules WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("id", ruleId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("UPDATE sunlog_alert_rules SET last_triggered_at=@at WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("at", triggeredAt); cmd.Parameters.AddWithValue("id", ruleId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Ultra-fast PostgreSQL Binary COPY ingestion (50k+ rows/sec).</summary>
    public async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;
        await using var conn = await OpenAsync(ct);
        await using var writer = await conn.BeginBinaryImportAsync("""
            COPY sunlog_events (
                id, timestamp_ms, timestamp_utc, project_id, level, event_type,
                service_name, environment, release_version, stack_hash, trace_id, span_id,
                duration_ms, user_id, user_email, message, exception_type, stack_trace,
                stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
            ) FROM STDIN (FORMAT BINARY)
            """, ct);

        foreach (var ev in events)
        {
            await writer.StartRowAsync(ct);
            await writer.WriteAsync(ev.Id, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.Timestamp.ToUnixTimeMilliseconds(), NpgsqlDbType.Bigint, ct);
            await writer.WriteAsync(ev.Timestamp.UtcDateTime, NpgsqlDbType.TimestampTz, ct);
            await writer.WriteAsync(ev.ProjectId, NpgsqlDbType.Text, ct);
            await writer.WriteAsync((int)ev.Level, NpgsqlDbType.Integer, ct);
            await writer.WriteAsync((int)ev.EventType, NpgsqlDbType.Integer, ct);
            await writer.WriteAsync(ev.ServiceName, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.Environment, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.Release, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.StackHash, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.TraceId, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.SpanId, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.DurationMs, NpgsqlDbType.Double, ct);
            await writer.WriteAsync(ev.UserId, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.UserEmail, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.Message, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.ExceptionType, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(ev.StackTrace, NpgsqlDbType.Text, ct);
            await writer.WriteAsync(JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default), NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default), NpgsqlDbType.Jsonb, ct);
            if (ev.Http is null) await writer.WriteNullAsync(ct);
            else await writer.WriteAsync(JsonSerializer.Serialize(ev.Http, SunLogJson.Default), NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(JsonSerializer.Serialize(ev.Tags, SunLogJson.Default), NpgsqlDbType.Jsonb, ct);
            await writer.WriteAsync(JsonSerializer.Serialize(ev.Properties, SunLogJson.Default), NpgsqlDbType.Jsonb, ct);
        }

        await writer.CompleteAsync(ct);
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        await using var cntCmd = new NpgsqlCommand { Connection = conn };
        await using var dataCmd = new NpgsqlCommand { Connection = conn };
        void AddP(string k, object v) { cntCmd.Parameters.AddWithValue(k, v); dataCmd.Parameters.AddWithValue(k, v); }

        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id=@pid"); AddP("pid", q.ProjectId); }
        if (q.MinLevel.HasValue) { where.Add("level>=@minl"); AddP("minl", (int)q.MinLevel.Value); }
        if (q.ExactLevel.HasValue) { where.Add("level=@exl"); AddP("exl", (int)q.ExactLevel.Value); }
        if (q.EventType.HasValue) { where.Add("event_type=@et"); AddP("et", (int)q.EventType.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name=@svc"); AddP("svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment=@env"); AddP("env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.StackHash)) { where.Add("stack_hash=@sh"); AddP("sh", q.StackHash); }
        if (!string.IsNullOrWhiteSpace(q.TraceId)) { where.Add("trace_id=@tid"); AddP("tid", q.TraceId); }
        if (q.FromUtc.HasValue) { where.Add("timestamp_ms>=@fr"); AddP("fr", q.FromUtc.Value.ToUnixTimeMilliseconds()); }
        if (q.ToUtc.HasValue) { where.Add("timestamp_ms<=@to"); AddP("to", q.ToUtc.Value.ToUnixTimeMilliseconds()); }
        if (!string.IsNullOrWhiteSpace(q.Search)) { where.Add("(message ILIKE @q OR exception_type ILIKE @q OR service_name ILIKE @q)"); AddP("q", $"%{q.Search.Trim()}%"); }

        var w = string.Join(" AND ", where);
        cntCmd.CommandText = $"SELECT COUNT(*) FROM sunlog_events WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));
        var page = Math.Max(1, q.Page); var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM sunlog_events WHERE {w} ORDER BY timestamp_ms DESC LIMIT @lim OFFSET @off";
        dataCmd.Parameters.AddWithValue("lim", ps); dataCmd.Parameters.AddWithValue("off", (page - 1) * ps);
        var items = new List<LogEvent>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadEvent(r));
        return new PagedResult<LogEvent>(items, total, page, ps);
    }

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT * FROM sunlog_events WHERE id=@id", conn);
        cmd.Parameters.AddWithValue("id", eventId);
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
        await using var cmd = new NpgsqlCommand($"""
            SELECT (timestamp_ms / @bms) * @bms AS b, COUNT(*),
                   SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END)
            FROM sunlog_events WHERE timestamp_ms >= @fr AND timestamp_ms <= @to {pf}
            GROUP BY b ORDER BY b ASC
            """, conn);
        cmd.Parameters.AddWithValue("bms", bms); cmd.Parameters.AddWithValue("fr", fromMs); cmd.Parameters.AddWithValue("to", toMs);
        if (!string.IsNullOrWhiteSpace(q.ProjectId)) cmd.Parameters.AddWithValue("pid", q.ProjectId);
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
        await using var cmd = new NpgsqlCommand($"SELECT COUNT(*), COALESCE(SUM(CASE WHEN level>=4 THEN 1 ELSE 0 END),0), COUNT(DISTINCT NULLIF(user_id,'')) FROM sunlog_events WHERE timestamp_ms>=@c {pf}", conn);
        cmd.Parameters.AddWithValue("c", cut);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)) : (0, 0, 0);
    }

    public async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = @pid";
        await using var cmd = new NpgsqlCommand($"DELETE FROM sunlog_events WHERE timestamp_ms < @cut{pf}", conn);
        cmd.Parameters.AddWithValue("cut", cutoffUtc.ToUnixTimeMilliseconds());
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("pid", projectId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static ProjectInfo ReadProject(NpgsqlDataReader r) => new()
    {
        Id = r.GetString(0), Name = r.GetString(1), Slug = r.GetString(2), Platform = r.GetString(3),
        ApiKey = r.GetString(4), RetentionDays = r.GetInt32(5), CreatedAt = r.GetFieldValue<DateTimeOffset>(6)
    };

    private static IssueStack ReadStack(NpgsqlDataReader r) => new()
    {
        Id = r.GetString(0), ProjectId = r.GetString(1), StackHash = r.GetString(2), Title = r.GetString(3),
        ExceptionType = r.IsDBNull(4) ? null : r.GetString(4), Culprit = r.GetString(5), ServiceName = r.GetString(6),
        Environment = r.GetString(7), Status = (IssueStatus)r.GetInt32(8), Level = (LogEventLevel)r.GetInt32(9),
        FirstSeenAt = r.GetFieldValue<DateTimeOffset>(10), LastSeenAt = r.GetFieldValue<DateTimeOffset>(11),
        FirstRelease = r.GetString(12), LastRelease = r.GetString(13), FixedInRelease = r.IsDBNull(14) ? null : r.GetString(14),
        TotalOccurrences = r.GetInt64(15), AffectedUsers = r.GetInt64(16), SampleEventId = r.IsDBNull(17) ? null : r.GetString(17)
    };

    private static AlertRule ReadAlertRule(NpgsqlDataReader r) => new()
    {
        Id = r.GetString(0), ProjectId = r.GetString(1), Name = r.GetString(2), TriggerType = (AlertTriggerType)r.GetInt32(3),
        WindowMinutes = r.GetInt32(4), Threshold = r.GetInt32(5), CooldownMinutes = r.GetInt32(6), ChannelType = r.GetString(7),
        WebhookUrl = r.GetString(8), Enabled = r.GetBoolean(9), LastTriggeredAt = r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10)
    };

    private static LogEvent ReadEvent(NpgsqlDataReader r) => new()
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
