using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Storage.Common;

/// <summary>Shared parameterized queries over SunLog's five event schemas.</summary>
public abstract class DapperEventStore : ISunLogEventStore
{
    protected DapperEventStore(string providerName)
    {
        ProviderName = providerName;
        DapperConfiguration.Initialize();
    }

    public string ProviderName { get; }
    public virtual string TargetFingerprint => ProviderName;
    protected virtual string EventTable => "sunlog_events";
    protected virtual string EventQuerySource => EventTable;
    protected abstract DbConnection CreateConnection();
    public abstract Task InitializeAsync(CancellationToken ct = default);

    public virtual async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            await using var db = await OpenAsync(ct);
            var ok = await db.ExecuteScalarAsync<int>(Command("SELECT 1", ct));
            return ok == 1;
        }
        catch
        {
            return false;
        }
    }
    public virtual Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
        => WriteBatchIdempotentAsync(events, ct);
    public abstract Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default);

    protected virtual Task ConfigureConnectionAsync(DbConnection db, CancellationToken ct)
        => ProviderName == "sqlite"
            ? db.ExecuteAsync(Command("PRAGMA busy_timeout=5000", ct))
            : Task.CompletedTask;

    protected async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var db = CreateConnection();
        try
        {
            await db.OpenAsync(ct);
            await ConfigureConnectionAsync(db, ct);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    protected static CommandDefinition Command(string sql, CancellationToken ct, object? args = null, DbTransaction? tx = null)
        => new(sql, args, transaction: tx, cancellationToken: ct);

    // SQLite keeps the full ISO timestamp. Other drivers use Unix milliseconds.
    // ClickHouse stores nullable strings as empty values.
    private string EventColumns
    {
        get
        {
            var time = ProviderName == "sqlite" ? "timestamp_iso" : "timestamp_ms";
            string Optional(string name) => ProviderName == "clickhouse" ? $"nullIf({name}, '') AS {name.Replace("_", "")}" : name;
            return $"""
                id, {time} AS EventTime, project_id, level, event_type, service_name, environment,
                release_version AS ReleaseName, stack_hash, {Optional("trace_id")}, {Optional("span_id")}, duration_ms,
                {Optional("user_id")}, {Optional("user_email")}, message, {Optional("exception_type")}, {Optional("stack_trace")},
                stack_frames_json AS StackFrames, breadcrumbs_json AS Breadcrumbs, http_json AS Http,
                tags_json AS Tags, properties_json AS Properties
                """;
        }
    }

    private SqlFilter Filter() => new(ProviderName == "clickhouse");

    public async Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default)
    {
        var f = Filter();
        f.Add($"id = {f.Bind("id", eventId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<LogEvent>(Command(
            $"SELECT {EventColumns} FROM {EventQuerySource}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var f = Filter();
        f.Projects(query.ProjectId, query.AllowedProjectIds);
        if (query.MinLevel is { } min) f.Add($"level >= {f.Bind("minLevel", (int)min)}");
        if (query.ExactLevel is { } level) f.Add($"level = {f.Bind("level", (int)level)}");
        if (query.EventType is { } type) f.Add($"event_type = {f.Bind("eventType", (int)type)}");
        f.Equal("service_name", query.ServiceName);
        f.Equal("environment", query.Environment);
        f.Equal("user_id", query.UserId);
        f.Equal("release_version", query.Release);
        f.Equal("stack_hash", query.StackHash);
        f.Equal("trace_id", query.TraceId);
        if (query.MinDurationMs is { } minDur && minDur > 0)
            f.Add($"duration_ms >= {f.Bind("minDur", minDur)}");
        if (query.FromUtc is { } from) f.Add($"timestamp_ms >= {f.Bind("startMs", from.ToUnixTimeMilliseconds())}");
        if (query.ToUtc is { } to) f.Add($"timestamp_ms <= {f.Bind("endMs", to.ToUnixTimeMilliseconds())}");
        if (query.CursorTimestampMs is { } cMs && !string.IsNullOrWhiteSpace(query.CursorEventId))
        {
            var pMs = f.Bind("cursorMs", cMs);
            var pId = f.Bind("cursorId", query.CursorEventId);
            f.Add($"(timestamp_ms < {pMs} OR (timestamp_ms = {pMs} AND id < {pId}))");
            page = 1;
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
            AppendSearchFilter(ProviderName, f, query.Search.Trim());

        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<LogEvent>(db, EventColumns, EventQuerySource, f, "timestamp_ms DESC, id DESC", page, size, ct, query.IncludeTotalCount);
    }

    /// <summary>
    /// Builds the provider-specific full-text / substring search predicate and binds parameters cleanly.
    /// </summary>
    public static string BuildEventSearchClause(string providerName, string term)
    {
        var f = new SqlFilter(providerName == "clickhouse");
        AppendSearchFilter(providerName, f, term.Trim());
        return f.Where;
    }

    private static void AppendSearchFilter(string providerName, SqlFilter f, string term)
    {
        switch (providerName)
        {
            case "sqlite":
            {
                // SQLite FTS5 trigram counts Unicode code points (Runes), NOT UTF-16 char.Length,
                // so short CJK terms (e.g. "支付") and Emoji surrogate pairs (e.g. "🔥a", "🔥🔥") must use LIKE.
                var tokens = term.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                var canUseTrigramFts = tokens.Length > 0 && tokens.All(t =>
                    !t.Any(char.IsSurrogate) && t.EnumerateRunes().Count() >= 3);
                if (canUseTrigramFts)
                {
                    var expression = string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", "\"\"") + "\""));
                    f.Add("id IN (SELECT event_id FROM sunlog_events_fts WHERE sunlog_events_fts MATCH @fts)");
                    f.Parameters.Add("fts", expression);
                }
                else
                {
                    // sunlog_events_fts.tags_text stores unescaped UTF-8 tags (including astral Emoji like 🔥🔥),
                    // whereas System.Text.Json still escapes surrogate pairs (\ud83d\udd25) in tags_json.
                    f.Add("(message LIKE @q ESCAPE '\\' OR exception_type LIKE @q ESCAPE '\\' OR service_name LIKE @q ESCAPE '\\' OR trace_id LIKE @q ESCAPE '\\' OR tags_json LIKE @q ESCAPE '\\' OR id IN (SELECT event_id FROM sunlog_events_fts WHERE tags_text LIKE @q ESCAPE '\\'))");
                    f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                }
                break;
            }
            case "mysql":
            {
                var ft = BuildMySqlBooleanQuery(term);
                if (!string.IsNullOrEmpty(ft))
                {
                    f.Add("(MATCH(message, exception_type) AGAINST(@ft IN BOOLEAN MODE) OR service_name LIKE @q ESCAPE '\\\\' OR trace_id LIKE @q ESCAPE '\\\\' OR CAST(tags_json AS CHAR) LIKE @q ESCAPE '\\\\')");
                    f.Parameters.Add("ft", ft);
                    f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                }
                else
                {
                    f.Add("(message LIKE @q ESCAPE '\\\\' OR exception_type LIKE @q ESCAPE '\\\\' OR service_name LIKE @q ESCAPE '\\\\' OR trace_id LIKE @q ESCAPE '\\\\' OR CAST(tags_json AS CHAR) LIKE @q ESCAPE '\\\\')");
                    f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                }
                break;
            }
            case "postgres":
            {
                // Matches idx_pg_events_fts GIN index expression character-for-character so Postgres uses an index scan
                f.Add("(to_tsvector('simple', coalesce(message,'') || ' ' || coalesce(exception_type,'')) @@ plainto_tsquery('simple', @ft) OR service_name ILIKE @q ESCAPE '\\' OR trace_id ILIKE @q ESCAPE '\\' OR tags_json::text ILIKE @q ESCAPE '\\')");
                f.Parameters.Add("ft", term);
                f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                break;
            }
            case "clickhouse":
            {
                var p = f.Bind("q", term);
                f.Add($"(positionCaseInsensitive(message, {p}) > 0 OR positionCaseInsensitive(exception_type, {p}) > 0 OR positionCaseInsensitive(service_name, {p}) > 0 OR positionCaseInsensitive(trace_id, {p}) > 0 OR positionCaseInsensitive(tags_json, {p}) > 0)");
                break;
            }
            case "doris":
            {
                f.Add("(message MATCH_ANY @term OR exception_type LIKE @q OR service_name LIKE @q OR trace_id LIKE @q OR tags_json LIKE @q)");
                f.Parameters.Add("term", term);
                f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                break;
            }
            default:
            {
                f.Add("(message LIKE @q ESCAPE '\\' OR exception_type LIKE @q ESCAPE '\\' OR service_name LIKE @q ESCAPE '\\' OR trace_id LIKE @q ESCAPE '\\')");
                f.Parameters.Add("q", $"%{EscapeLike(term)}%");
                break;
            }
        }
    }

    protected static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string BuildMySqlBooleanQuery(string term)
    {
        // Strip MySQL FULLTEXT boolean mode control characters to prevent syntax errors on user input
        var cleaned = new string(term.Select(ch => ch is '+' or '-' or '>' or '<' or '(' or ')' or '~' or '*' or '"' or '@' ? ' ' : ch).ToArray());
        var tokens = cleaned.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        // MySQL ngram default ngram_token_size=2 ignores 1-rune tokens; fall back to LIKE for short terms
        if (tokens.Length == 0 || tokens.Any(t => t.EnumerateRunes().Count() < 2)) return string.Empty;
        return string.Join(' ', tokens.Select(t => $"+{t}*"));
    }

    protected static async Task<PagedResult<T>> ReadPageAsync<T>(DbConnection db, string columns, string table,
        SqlFilter filter, string order, int page, int size, CancellationToken ct, bool includeTotalCount = true)
    {
        var source = $"FROM {table}{filter.Where}";
        long total = 0;
        var offset = (long)(page - 1) * size;
        if (includeTotalCount)
        {
            total = await db.ExecuteScalarAsync<long>(Command($"SELECT COUNT(*) {source}", ct, filter.Parameters));
            if (offset >= total) return new([], total, page, size);
        }
        var sql = $"SELECT {columns} {source} ORDER BY {order} LIMIT {filter.Bind("pageSize", size)} OFFSET {filter.Bind("skipRows", offset)}";
        var items = (await db.QueryAsync<T>(Command(sql, ct, filter.Parameters))).AsList();
        return new(items, includeTotalCount ? total : items.Count, page, size);
    }

    private const int MaxHistogramBuckets = 720;

    public async Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default)
    {
        if (query.AllowedProjectIds is { Count: 0 }) return [];
        var from = query.FromUtc.ToUnixTimeMilliseconds();
        var to = query.ToUtc.ToUnixTimeMilliseconds();
        if (to < from) return [];

        var interval = Math.Max(1, query.BucketMinutes) * 60_000L;
        var spanMs = to - from;
        if (spanMs / interval >= MaxHistogramBuckets)
        {
            var minMinutes = (long)Math.Ceiling(spanMs / (double)(MaxHistogramBuckets * 60_000L));
            interval = Math.Max(1L, minMinutes) * 60_000L;
        }
        var f = Filter();
        f.Projects(query.ProjectId, query.AllowedProjectIds);
        f.Equal("environment", query.Environment);
        f.Equal("stack_hash", query.StackHash);
        f.Add($"timestamp_ms >= {f.Bind("startMs", from)}");
        f.Add($"timestamp_ms <= {f.Bind("endMs", to)}");
        var bucket = f.Bind("bucketMs", interval);
        var division = ProviderName switch
        {
            "mysql" => $"timestamp_ms DIV {bucket}",
            "clickhouse" => $"intDiv(timestamp_ms, {bucket})",
            "doris" => $"CAST(FLOOR(timestamp_ms / {bucket}) AS BIGINT)",
            _ => $"timestamp_ms / {bucket}"
        };
        var counts = ProviderName == "clickhouse"
            ? "count(), countIf(level >= 4), countIf(level = 3)"
            : "COUNT(*), SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END), SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END)";
        var sql = $"SELECT ({division}) * {bucket} AS bucket_start, {counts} FROM {EventQuerySource}{f.Where} GROUP BY bucket_start";
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<(long Start, long Total, long Errors, long Warnings)>(Command(sql, ct, f.Parameters));
        var lookup = rows.ToDictionary(r => r.Start);
        var result = new List<HistogramBucket>();
        for (var ms = from / interval * interval; ms <= to; ms += interval)
        {
            var r = lookup.GetValueOrDefault(ms);
            result.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(ms), r.Total, r.Errors, r.Warnings));
        }
        return result;
    }

    public async Task<(long Total, long Errors, long Users)> GetMetricsInRangeAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? environment = null,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return default;
        var f = Filter();
        f.Projects(projectId, allowedProjectIds);
        f.Equal("environment", environment);
        f.Add($"timestamp_ms >= {f.Bind("cutoff", fromUtc.ToUnixTimeMilliseconds())}");
        f.Add($"timestamp_ms <= {f.Bind("endMs", toUtc.ToUnixTimeMilliseconds())}");
        var counts = ProviderName == "clickhouse"
            ? "count(), countIf(level >= 4), uniqExactIf(user_id, user_id != '')"
            : "COUNT(*), COALESCE(SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END), 0), COUNT(DISTINCT NULLIF(user_id, ''))";
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleAsync<(long, long, long)>(Command($"SELECT {counts} FROM {EventQuerySource}{f.Where}", ct, f.Parameters));
    }

    public async Task<List<ServiceHotspotItem>> GetServiceHotspotsAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? environment = null,
        int limit = 10,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return [];
        var top = Math.Clamp(limit, 1, 50);
        var f = Filter();
        f.Projects(projectId, allowedProjectIds);
        f.Equal("environment", environment);
        f.Add($"timestamp_ms >= {f.Bind("startMs", fromUtc.ToUnixTimeMilliseconds())}");
        f.Add($"timestamp_ms <= {f.Bind("endMs", toUtc.ToUnixTimeMilliseconds())}");

        var sql = ProviderName == "clickhouse"
            ? $"""
               SELECT service_name,
                      count() AS total_events,
                      countIf(level >= 4) AS error_events,
                      countIf(level = 3) AS warning_events,
                      uniqExactIf(stack_hash, level >= 4 AND stack_hash != '') AS distinct_issues,
                      max(level) AS max_level
               FROM {EventQuerySource}{f.Where}
               GROUP BY service_name
               HAVING error_events > 0
               ORDER BY error_events DESC, total_events DESC
               LIMIT {f.Bind("top", top)}
               """
            : $"""
               SELECT service_name,
                      COUNT(*) AS total_events,
                      COALESCE(SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END), 0) AS error_events,
                      COALESCE(SUM(CASE WHEN level = 3 THEN 1 ELSE 0 END), 0) AS warning_events,
                      COUNT(DISTINCT CASE WHEN level >= 4 AND stack_hash <> '' THEN stack_hash ELSE NULL END) AS distinct_issues,
                      MAX(level) AS max_level
               FROM {EventQuerySource}{f.Where}
               GROUP BY service_name
               HAVING COALESCE(SUM(CASE WHEN level >= 4 THEN 1 ELSE 0 END), 0) > 0
               ORDER BY error_events DESC, total_events DESC
               LIMIT {f.Bind("top", top)}
               """;

        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<(string Service, long Total, long Errors, long Warnings, long Issues, int MaxLevel)>(
            Command(sql, ct, f.Parameters));
        return rows.Select(r => new ServiceHotspotItem(
            ServiceName: r.Service,
            TotalEvents: r.Total,
            ErrorEvents: r.Errors,
            WarningEvents: r.Warnings,
            DistinctIssues: r.Issues,
            HasFatal: r.MaxLevel >= (int)LogEventLevel.Fatal)).ToList();
    }

    public async Task<List<LogEvent>> GetSurroundingEventsAsync(
        LogEvent anchor,
        int windowSeconds = 30,
        int halfLimit = 20,
        CancellationToken ct = default)
    {
        var secs = Math.Clamp(windowSeconds, 1, 3600);
        var limit = Math.Clamp(halfLimit, 1, 100);
        var anchorMs = anchor.Timestamp.ToUnixTimeMilliseconds();
        var minMs = anchorMs - secs * 1000L;
        var maxMs = anchorMs + secs * 1000L;

        var fBefore = Filter();
        fBefore.Equal("project_id", anchor.ProjectId);
        fBefore.Equal("service_name", anchor.ServiceName);
        var bMin = fBefore.Bind("minMs", minMs);
        var bAnc = fBefore.Bind("ancMs", anchorMs);
        var bId = fBefore.Bind("ancId", anchor.Id);
        fBefore.Add($"timestamp_ms >= {bMin}");
        fBefore.Add($"(timestamp_ms < {bAnc} OR (timestamp_ms = {bAnc} AND id < {bId}))");
        var sqlBefore = $"SELECT {EventColumns} FROM {EventQuerySource}{fBefore.Where} ORDER BY timestamp_ms DESC, id DESC LIMIT {fBefore.Bind("lim", limit)}";

        var fAfter = Filter();
        fAfter.Equal("project_id", anchor.ProjectId);
        fAfter.Equal("service_name", anchor.ServiceName);
        var aMax = fAfter.Bind("maxMs", maxMs);
        var aAnc = fAfter.Bind("ancMs", anchorMs);
        var aId = fAfter.Bind("ancId", anchor.Id);
        fAfter.Add($"timestamp_ms <= {aMax}");
        fAfter.Add($"(timestamp_ms > {aAnc} OR (timestamp_ms = {aAnc} AND id > {aId}))");
        var sqlAfter = $"SELECT {EventColumns} FROM {EventQuerySource}{fAfter.Where} ORDER BY timestamp_ms ASC, id ASC LIMIT {fAfter.Bind("lim", limit)}";

        await using var db = await OpenAsync(ct);
        var before = (await db.QueryAsync<LogEvent>(Command(sqlBefore, ct, fBefore.Parameters))).AsList();
        var after = (await db.QueryAsync<LogEvent>(Command(sqlAfter, ct, fAfter.Parameters))).AsList();

        before.Reverse();
        var combined = new List<LogEvent>(before.Count + 1 + after.Count);
        combined.AddRange(before);
        combined.Add(anchor);
        combined.AddRange(after);
        return combined;
    }

    public async Task<List<string>> GetDistinctEnvironmentsAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return [];
        var f = Filter();
        f.Projects(projectId, allowedProjectIds);
        f.Add("environment <> ''");
        await using var db = await OpenAsync(ct);
        var list = await db.QueryAsync<string>(Command(
            $"SELECT DISTINCT environment FROM {EventQuerySource}{f.Where} ORDER BY environment LIMIT 50",
            ct, f.Parameters));
        return list.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    public abstract Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default);
}
