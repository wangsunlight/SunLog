using System.Data.Common;
using System.Text.Json;
using ClickHouse.Client.ADO;
using ClickHouse.Client.Copy;
using ClickHouse.Client.Utility;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Storage.ClickHouse;

/// <summary>
/// High-scale ClickHouse OLAP event store (MergeTree + daily partition + TTL + BloomFilter + ClickHouseBulkCopy).
/// Capable of 100M+ logs/day with ~10:1 columnar compression.
/// </summary>
public sealed class ClickHouseEventStore : ISunLogEventStore
{
    private readonly string _connectionString;
    private readonly string _database;

    public string ProviderName => "clickhouse";

    public ClickHouseEventStore(string connectionString, string database = "sunlog")
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _database = string.IsNullOrWhiteSpace(database) ? "sunlog" : database;
    }

    public static string BuildCreateTableDdl(string database = "sunlog") => $"""
        CREATE TABLE IF NOT EXISTS {database}.sunlog_events (
            id String,
            timestamp_ms Int64,
            timestamp_utc DateTime64(3, 'UTC'),
            project_id LowCardinality(String),
            level Int32,
            event_type Int32,
            service_name LowCardinality(String),
            environment LowCardinality(String),
            release_version LowCardinality(String),
            stack_hash String,
            trace_id String,
            span_id String,
            duration_ms Float64,
            user_id String,
            user_email String,
            message String,
            exception_type String,
            stack_trace String,
            stack_frames_json String,
            breadcrumbs_json String,
            http_json String,
            tags_json String,
            properties_json String,
            INDEX idx_message_bf message TYPE tokenbf_v1(32768, 3, 0) GRANULARITY 4
        )
        ENGINE = MergeTree
        PARTITION BY toYYYYMMDD(timestamp_utc)
        ORDER BY (project_id, event_type, timestamp_ms, stack_hash)
        TTL toDateTime(timestamp_utc) + INTERVAL 30 DAY
        """;

    private async Task<ClickHouseConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new ClickHouseConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await conn.ExecuteStatementAsync($"CREATE DATABASE IF NOT EXISTS {_database}");
        await conn.ExecuteStatementAsync(BuildCreateTableDdl(_database));
    }

    public async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;
        await using var conn = await OpenAsync(ct);

        using var bulk = new ClickHouseBulkCopy(conn)
        {
            DestinationTableName = $"{_database}.sunlog_events",
            BatchSize = Math.Max(1000, events.Count),
            ColumnNames =
            [
                "id", "timestamp_ms", "timestamp_utc", "project_id", "level", "event_type",
                "service_name", "environment", "release_version", "stack_hash", "trace_id", "span_id",
                "duration_ms", "user_id", "user_email", "message", "exception_type", "stack_trace",
                "stack_frames_json", "breadcrumbs_json", "http_json", "tags_json", "properties_json"
            ]
        };

        await bulk.InitAsync();
        var rows = events.Select(ev => new object[]
        {
            ev.Id, ev.Timestamp.ToUnixTimeMilliseconds(), ev.Timestamp.UtcDateTime,
            ev.ProjectId, (int)ev.Level, (int)ev.EventType,
            ev.ServiceName, ev.Environment, ev.Release, ev.StackHash,
            ev.TraceId ?? string.Empty, ev.SpanId ?? string.Empty, ev.DurationMs,
            ev.UserId ?? string.Empty, ev.UserEmail ?? string.Empty,
            ev.Message, ev.ExceptionType ?? string.Empty, ev.StackTrace ?? string.Empty,
            JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default),
            ev.Http is null ? string.Empty : JsonSerializer.Serialize(ev.Http, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Tags, SunLogJson.Default),
            JsonSerializer.Serialize(ev.Properties, SunLogJson.Default)
        });

        await bulk.WriteToServerAsync(rows, ct);
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var where = new List<string> { "1=1" };
        using var cntCmd = conn.CreateCommand();
        using var dataCmd = conn.CreateCommand();

        void AddP(string name, object value)
        {
            cntCmd.AddParameter(name, value);
            dataCmd.AddParameter(name, value);
        }

        if (!string.IsNullOrWhiteSpace(q.ProjectId)) { where.Add("project_id = {pid:String}"); AddP("pid", q.ProjectId); }
        if (q.MinLevel.HasValue) { where.Add("level >= {minl:Int32}"); AddP("minl", (int)q.MinLevel.Value); }
        if (q.ExactLevel.HasValue) { where.Add("level = {exl:Int32}"); AddP("exl", (int)q.ExactLevel.Value); }
        if (q.EventType.HasValue) { where.Add("event_type = {et:Int32}"); AddP("et", (int)q.EventType.Value); }
        if (!string.IsNullOrWhiteSpace(q.ServiceName)) { where.Add("service_name = {svc:String}"); AddP("svc", q.ServiceName); }
        if (!string.IsNullOrWhiteSpace(q.Environment)) { where.Add("environment = {env:String}"); AddP("env", q.Environment); }
        if (!string.IsNullOrWhiteSpace(q.StackHash)) { where.Add("stack_hash = {sh:String}"); AddP("sh", q.StackHash); }
        if (!string.IsNullOrWhiteSpace(q.TraceId)) { where.Add("trace_id = {tid:String}"); AddP("tid", q.TraceId); }
        if (q.FromUtc.HasValue) { where.Add("timestamp_ms >= {fr:Int64}"); AddP("fr", q.FromUtc.Value.ToUnixTimeMilliseconds()); }
        if (q.ToUtc.HasValue) { where.Add("timestamp_ms <= {to:Int64}"); AddP("to", q.ToUtc.Value.ToUnixTimeMilliseconds()); }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            where.Add("(positionCaseInsensitive(message, {q:String}) > 0 OR positionCaseInsensitive(exception_type, {q:String}) > 0)");
            AddP("q", q.Search.Trim());
        }

        var w = string.Join(" AND ", where);
        cntCmd.CommandText = $"SELECT count() FROM {_database}.sunlog_events WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page);
        var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"SELECT * FROM {_database}.sunlog_events WHERE {w} ORDER BY timestamp_ms DESC LIMIT {ps} OFFSET {(page - 1) * ps}";

        var items = new List<LogEvent>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadEvent(r));
        return new PagedResult<LogEvent>(items, total, page, ps);
    }

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {_database}.sunlog_events WHERE id = {{id:String}} LIMIT 1";
        cmd.AddParameter("id", eventId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadEvent(r) : null;
    }

    public async Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery q, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        var bms = Math.Max(1, q.BucketMinutes) * 60_000L;
        var fromMs = q.FromUtc.ToUnixTimeMilliseconds();
        var toMs = q.ToUtc.ToUnixTimeMilliseconds();
        var pf = string.IsNullOrWhiteSpace(q.ProjectId) ? "" : "AND project_id = {pid:String}";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $$"""
            SELECT intDiv(timestamp_ms, {bms:Int64}) * {bms:Int64} AS b,
                   count(),
                   countIf(level >= 4),
                   countIf(level = 3)
            FROM {{_database}}.sunlog_events
            WHERE timestamp_ms >= {fr:Int64} AND timestamp_ms <= {to:Int64} {{pf}}
            GROUP BY b ORDER BY b ASC
            """;
        cmd.AddParameter("bms", bms);
        cmd.AddParameter("fr", fromMs);
        cmd.AddParameter("to", toMs);
        if (!string.IsNullOrWhiteSpace(q.ProjectId)) cmd.AddParameter("pid", q.ProjectId);

        var map = new Dictionary<long, (long, long, long)>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            map[Convert.ToInt64(r.GetValue(0))] = (Convert.ToInt64(r.GetValue(1)), Convert.ToInt64(r.GetValue(2)), Convert.ToInt64(r.GetValue(3)));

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
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : "AND project_id = {pid:String}";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(), countIf(level >= 4), uniqExactIf(user_id, user_id != '') FROM {_database}.sunlog_events WHERE timestamp_ms >= {{c:Int64}} {pf}";
        cmd.AddParameter("c", cut);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.AddParameter("pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (Convert.ToInt64(r.GetValue(0)), Convert.ToInt64(r.GetValue(1)), Convert.ToInt64(r.GetValue(2))) : (0, 0, 0);
    }

    public async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = {pid:String}";
        cmd.CommandText = $"ALTER TABLE {_database}.sunlog_events DELETE WHERE timestamp_ms < {{cut:Int64}}{pf}";
        cmd.AddParameter("cut", cutoffUtc.ToUnixTimeMilliseconds());
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.AddParameter("pid", projectId);
        await cmd.ExecuteNonQueryAsync(ct);
        return 0;
    }

    private static LogEvent ReadEvent(DbDataReader r) => new()
    {
        Id = r.GetString(0),
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
        ProjectId = r.GetString(3),
        Level = (LogEventLevel)r.GetInt32(4),
        EventType = (LogEventType)r.GetInt32(5),
        ServiceName = r.GetString(6),
        Environment = r.GetString(7),
        Release = r.GetString(8),
        StackHash = r.GetString(9),
        TraceId = EmptyToNull(r.GetString(10)),
        SpanId = EmptyToNull(r.GetString(11)),
        DurationMs = r.GetDouble(12),
        UserId = EmptyToNull(r.GetString(13)),
        UserEmail = EmptyToNull(r.GetString(14)),
        Message = r.GetString(15),
        ExceptionType = EmptyToNull(r.GetString(16)),
        StackTrace = EmptyToNull(r.GetString(17)),
        StackFrames = DeserializeOrEmpty<List<StackFrameInfo>>(r.GetString(18)) ?? [],
        Breadcrumbs = DeserializeOrEmpty<List<BreadcrumbInfo>>(r.GetString(19)) ?? [],
        Http = string.IsNullOrWhiteSpace(r.GetString(20)) ? null : DeserializeOrEmpty<HttpContextInfo>(r.GetString(20)),
        Tags = DeserializeOrEmpty<Dictionary<string, string>>(r.GetString(21)) ?? new(),
        Properties = DeserializeOrEmpty<Dictionary<string, object?>>(r.GetString(22)) ?? new()
    };

    private static string? EmptyToNull(string s) => string.IsNullOrEmpty(s) ? null : s;
    private static T? DeserializeOrEmpty<T>(string json) => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, SunLogJson.Default);
}
