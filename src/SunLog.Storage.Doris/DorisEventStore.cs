using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Storage.Doris;

/// <summary>
/// Enterprise Apache Doris OLAP event store:
/// - Writes via native HTTP Stream Load (PUT /api/{db}/sunlog_events/_stream_load with JSON array + 307 BE redirect)
/// - Queries via MySQL wire protocol (FE port 9030) leveraging Doris Inverted Index &amp; Duplicate Key model.
/// </summary>
public sealed class DorisEventStore : ISunLogEventStore
{
    private readonly string _mysqlQueryConnectionString;
    private readonly string _streamLoadBaseUrl;
    private readonly string _database;
    private readonly string _user;
    private readonly string _password;
    private readonly HttpClient _http;

    public string ProviderName => "doris";

    public DorisEventStore(
        string mysqlQueryConnectionString,
        string streamLoadBaseUrl,
        string database = "sunlog",
        string user = "root",
        string password = "",
        HttpClient? httpClient = null)
    {
        _mysqlQueryConnectionString = mysqlQueryConnectionString ?? throw new ArgumentNullException(nameof(mysqlQueryConnectionString));
        _streamLoadBaseUrl = streamLoadBaseUrl.TrimEnd('/');
        _database = string.IsNullOrWhiteSpace(database) ? "sunlog" : database;
        _user = string.IsNullOrWhiteSpace(user) ? "root" : user;
        _password = password ?? string.Empty;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static string BuildCreateTableDdl(string database = "sunlog") => $"""
        CREATE TABLE IF NOT EXISTS `{database}`.`sunlog_events` (
            `project_id` VARCHAR(64) NOT NULL,
            `timestamp_utc` DATETIME(3) NOT NULL,
            `event_type` INT NOT NULL,
            `level` INT NOT NULL,
            `id` VARCHAR(64) NOT NULL,
            `timestamp_ms` BIGINT NOT NULL,
            `service_name` VARCHAR(128) NOT NULL,
            `environment` VARCHAR(64) NOT NULL,
            `release_version` VARCHAR(64) NOT NULL,
            `stack_hash` VARCHAR(64) NOT NULL,
            `trace_id` VARCHAR(128) NULL,
            `span_id` VARCHAR(64) NULL,
            `duration_ms` DOUBLE NOT NULL,
            `user_id` VARCHAR(128) NULL,
            `user_email` VARCHAR(256) NULL,
            `message` STRING NOT NULL,
            `exception_type` VARCHAR(256) NULL,
            `stack_trace` STRING NULL,
            `stack_frames_json` STRING NOT NULL,
            `breadcrumbs_json` STRING NOT NULL,
            `http_json` STRING NULL,
            `tags_json` STRING NOT NULL,
            `properties_json` STRING NOT NULL,
            INDEX idx_msg_inv (`message`) USING INVERTED PROPERTIES("parser" = "unicode")
        )
        DUPLICATE KEY(`project_id`, `timestamp_utc`, `event_type`, `level`)
        DISTRIBUTED BY HASH(`project_id`, `stack_hash`) BUCKETS AUTO
        PROPERTIES (
            "replication_allocation" = "tag.location.default: 1"
        )
        """;

    public static string BuildStreamLoadJsonPayload(IReadOnlyList<LogEvent> events)
    {
        var rows = events.Select(ev => new
        {
            project_id = ev.ProjectId,
            timestamp_utc = ev.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff"),
            event_type = (int)ev.EventType,
            level = (int)ev.Level,
            id = ev.Id,
            timestamp_ms = ev.Timestamp.ToUnixTimeMilliseconds(),
            service_name = ev.ServiceName,
            environment = ev.Environment,
            release_version = ev.Release,
            stack_hash = ev.StackHash,
            trace_id = ev.TraceId,
            span_id = ev.SpanId,
            duration_ms = ev.DurationMs,
            user_id = ev.UserId,
            user_email = ev.UserEmail,
            message = ev.Message,
            exception_type = ev.ExceptionType,
            stack_trace = ev.StackTrace,
            stack_frames_json = JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default),
            breadcrumbs_json = JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default),
            http_json = ev.Http is null ? null : JsonSerializer.Serialize(ev.Http, SunLogJson.Default),
            tags_json = JsonSerializer.Serialize(ev.Tags, SunLogJson.Default),
            properties_json = JsonSerializer.Serialize(ev.Properties, SunLogJson.Default)
        });
        return JsonSerializer.Serialize(rows);
    }

    public HttpRequestMessage CreateStreamLoadRequest(string targetUrl, string jsonPayload, string label)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, targetUrl);
        var authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_user}:{_password}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", authToken);
        req.Headers.TryAddWithoutValidation("Expect", "100-continue");
        req.Headers.TryAddWithoutValidation("format", "json");
        req.Headers.TryAddWithoutValidation("strip_outer_array", "true");
        req.Headers.TryAddWithoutValidation("label", label);
        req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        return req;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
        await using (var dbCmd = new MySqlCommand($"CREATE DATABASE IF NOT EXISTS `{_database}`", conn))
            await dbCmd.ExecuteNonQueryAsync(ct);
        await using (var tblCmd = new MySqlCommand(BuildCreateTableDdl(_database), conn))
            await tblCmd.ExecuteNonQueryAsync(ct);
    }

    public async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;

        var payload = BuildStreamLoadJsonPayload(events);
        var label = $"sunlog_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..36];
        var feUrl = $"{_streamLoadBaseUrl}/api/{_database}/sunlog_events/_stream_load";

        using var feReq = CreateStreamLoadRequest(feUrl, payload, label);
        using var feResp = await _http.SendAsync(feReq, ct);

        HttpResponseMessage finalResp = feResp;
        if (feResp.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently &&
            feResp.Headers.Location is { } redirectUri)
        {
            var beUrl = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(feUrl), redirectUri).ToString();
            using var beReq = CreateStreamLoadRequest(beUrl, payload, label);
            finalResp = await _http.SendAsync(beReq, ct);
        }

        var body = await finalResp.Content.ReadAsStringAsync(ct);
        if (!finalResp.IsSuccessStatusCode || body.Contains("\"Status\":\"Fail\"", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Apache Doris Stream Load failed ({finalResp.StatusCode}): {body}");
        }
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery q, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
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
        if (!string.IsNullOrWhiteSpace(q.Search)) { where.Add("(message MATCH_ANY @q OR exception_type LIKE @ql)"); AddP("@q", q.Search.Trim()); AddP("@ql", $"%{q.Search.Trim()}%"); }

        var w = string.Join(" AND ", where);
        cntCmd.CommandText = $"SELECT COUNT(*) FROM `{_database}`.`sunlog_events` WHERE {w}";
        var total = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct));

        var page = Math.Max(1, q.Page); var ps = Math.Clamp(q.PageSize, 1, 200);
        dataCmd.CommandText = $"""
            SELECT id, timestamp_ms, project_id, level, event_type, service_name, environment, release_version,
                   stack_hash, trace_id, span_id, duration_ms, user_id, user_email, message, exception_type,
                   stack_trace, stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
            FROM `{_database}`.`sunlog_events` WHERE {w} ORDER BY timestamp_ms DESC LIMIT @lim OFFSET @off
            """;
        dataCmd.Parameters.AddWithValue("@lim", ps);
        dataCmd.Parameters.AddWithValue("@off", (page - 1) * ps);

        var items = new List<LogEvent>();
        await using var r = await dataCmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(ReadEvent(r));
        return new PagedResult<LogEvent>(items, total, page, ps);
    }

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new MySqlCommand($"""
            SELECT id, timestamp_ms, project_id, level, event_type, service_name, environment, release_version,
                   stack_hash, trace_id, span_id, duration_ms, user_id, user_email, message, exception_type,
                   stack_trace, stack_frames_json, breadcrumbs_json, http_json, tags_json, properties_json
            FROM `{_database}`.`sunlog_events` WHERE id=@id LIMIT 1
            """, conn);
        cmd.Parameters.AddWithValue("@id", eventId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadEvent(r) : null;
    }

    public async Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery q, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
        var bms = Math.Max(1, q.BucketMinutes) * 60_000L;
        var fromMs = q.FromUtc.ToUnixTimeMilliseconds();
        var toMs = q.ToUtc.ToUnixTimeMilliseconds();
        var pf = string.IsNullOrWhiteSpace(q.ProjectId) ? "" : "AND project_id=@pid";

        await using var cmd = new MySqlCommand($"""
            SELECT FLOOR(timestamp_ms / @bms) * @bms AS b, COUNT(*),
                   SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END),
                   SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END)
            FROM `{_database}`.`sunlog_events` WHERE timestamp_ms >= @fr AND timestamp_ms <= @to {pf}
            GROUP BY b ORDER BY b ASC
            """, conn);
        cmd.Parameters.AddWithValue("@bms", bms); cmd.Parameters.AddWithValue("@fr", fromMs); cmd.Parameters.AddWithValue("@to", toMs);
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
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
        var cut = DateTimeOffset.UtcNow.AddHours(-Math.Max(1, hours)).ToUnixTimeMilliseconds();
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : "AND project_id=@pid";
        await using var cmd = new MySqlCommand($"SELECT COUNT(*), COALESCE(SUM(CASE WHEN level>=4 THEN 1 ELSE 0 END),0), COUNT(DISTINCT NULLIF(user_id,'')) FROM `{_database}`.`sunlog_events` WHERE timestamp_ms>=@c {pf}", conn);
        cmd.Parameters.AddWithValue("@c", cut);
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)) : (0, 0, 0);
    }

    public async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(_mysqlQueryConnectionString);
        await conn.OpenAsync(ct);
        var pf = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = @pid";
        await using var cmd = new MySqlCommand($"DELETE FROM `{_database}`.`sunlog_events` WHERE timestamp_ms < @cut{pf}", conn);
        cmd.Parameters.AddWithValue("@cut", cutoffUtc.ToUnixTimeMilliseconds());
        if (!string.IsNullOrWhiteSpace(projectId)) cmd.Parameters.AddWithValue("@pid", projectId);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static LogEvent ReadEvent(MySqlDataReader r) => new()
    {
        Id = r.GetString(0), Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
        ProjectId = r.GetString(2), Level = (LogEventLevel)r.GetInt32(3), EventType = (LogEventType)r.GetInt32(4),
        ServiceName = r.GetString(5), Environment = r.GetString(6), Release = r.GetString(7), StackHash = r.GetString(8),
        TraceId = r.IsDBNull(9) ? null : r.GetString(9), SpanId = r.IsDBNull(10) ? null : r.GetString(10),
        DurationMs = r.GetDouble(11), UserId = r.IsDBNull(12) ? null : r.GetString(12), UserEmail = r.IsDBNull(13) ? null : r.GetString(13),
        Message = r.GetString(14), ExceptionType = r.IsDBNull(15) ? null : r.GetString(15), StackTrace = r.IsDBNull(16) ? null : r.GetString(16),
        StackFrames = JsonSerializer.Deserialize<List<StackFrameInfo>>(r.GetString(17), SunLogJson.Default) ?? [],
        Breadcrumbs = JsonSerializer.Deserialize<List<BreadcrumbInfo>>(r.GetString(18), SunLogJson.Default) ?? [],
        Http = r.IsDBNull(19) ? null : JsonSerializer.Deserialize<HttpContextInfo>(r.GetString(19), SunLogJson.Default),
        Tags = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(20), SunLogJson.Default) ?? new(),
        Properties = JsonSerializer.Deserialize<Dictionary<string, object?>>(r.GetString(21), SunLogJson.Default) ?? new()
    };
}
