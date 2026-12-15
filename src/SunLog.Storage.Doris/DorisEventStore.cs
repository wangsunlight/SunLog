using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris;

/// <summary>
/// Enterprise Apache Doris single-DB &amp; OLAP store (implements both ISunLogEventStore and ISunLogMetadataStore):
/// - High-throughput events &amp; batched stack aggregation via native HTTP Stream Load (PUT /api/{db}/{table}/_stream_load + 307 BE redirect)
/// - Queries &amp; low-frequency metadata CRUD via MySQL wire protocol (FE port 9030) leveraging Doris Inverted Index &amp; UNIQUE KEY Merge-on-Write.
/// </summary>
public sealed partial class DorisEventStore : DapperOlapStore, ISunLogMetadataStore
{
    private static readonly JsonSerializerOptions StreamLoadJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _mysqlQueryConnectionString;
    private readonly string _streamLoadBaseUrl;
    private readonly string _database;
    private readonly string _targetFingerprint;
    private readonly string _user;
    private readonly string _password;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public DorisEventStore(
        string mysqlQueryConnectionString,
        string? streamLoadBaseUrl = null,
        string? database = null,
        string? user = null,
        string? password = null,
        HttpClient? httpClient = null) : base("doris")
    {
        _mysqlQueryConnectionString = mysqlQueryConnectionString ?? throw new ArgumentNullException(nameof(mysqlQueryConnectionString));
        var csb = new MySqlConnectionStringBuilder(_mysqlQueryConnectionString);
        var rawHost = string.IsNullOrWhiteSpace(csb.Server) ? "localhost" : csb.Server.Trim();
        var hostForUrl = rawHost.Contains(':') && !rawHost.StartsWith('[') ? $"[{rawHost}]" : rawHost;
        _streamLoadBaseUrl = (string.IsNullOrWhiteSpace(streamLoadBaseUrl) ? $"http://{hostForUrl}:8030" : streamLoadBaseUrl.Trim()).TrimEnd('/');

        var resolvedDb = !string.IsNullOrWhiteSpace(database)
            ? database.Trim()
            : (!string.IsNullOrWhiteSpace(csb.Database) ? csb.Database.Trim() : "sunlog");
        _database = StorageHelpers.ValidateIdentifier(resolvedDb, "Doris");
        _targetFingerprint = StorageHelpers.ComputeTargetFingerprint("doris", $"{csb.Server}:{csb.Port}/{_database}");

        _user = !string.IsNullOrWhiteSpace(user)
            ? user
            : (!string.IsNullOrWhiteSpace(csb.UserID) ? csb.UserID : "root");
        _password = password ?? csb.Password ?? string.Empty;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public static string BuildConnectionString(
        string? host,
        int? port = null,
        string? database = null,
        string? user = null,
        string? password = null,
        bool? ssl = null)
    {
        var resolvedPort = StorageHelpers.ValidatePort(port, 9030, "Apache Doris");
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

    public static string BuildStreamLoadBaseUrl(string? host, int? httpPort = null, bool? ssl = null)
    {
        var rawHost = string.IsNullOrWhiteSpace(host) ? "localhost" : host.Trim();
        var hostForUrl = rawHost.Contains(':') && !rawHost.StartsWith('[') ? $"[{rawHost}]" : rawHost;
        var resolvedPort = StorageHelpers.ValidatePort(httpPort, 8030, "Apache Doris HTTP");
        var scheme = ssl == true ? "https" : "http";
        return $"{scheme}://{hostForUrl}:{resolvedPort}";
    }

    public override string TargetFingerprint => _targetFingerprint;

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsHttp) _http.Dispose();
        base.Dispose(disposing);
    }

    public static string BuildCreateTableDdl(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "Doris");
        return $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_events` (
                `project_id` VARCHAR(64) NOT NULL,
                `timestamp_utc` DATETIME(3) NOT NULL,
                `id` VARCHAR(128) NOT NULL,
                `event_type` INT NOT NULL,
                `level` INT NOT NULL,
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
            UNIQUE KEY(`project_id`, `timestamp_utc`, `id`)
            DISTRIBUTED BY HASH(`project_id`, `id`) BUCKETS AUTO
            PROPERTIES (
                "replication_allocation" = "tag.location.default: 1",
                "enable_unique_key_merge_on_write" = "true"
            )
            """;
    }

    public static string BuildStreamLoadJsonPayload(IReadOnlyList<LogEvent> events)
    {
        // Truncate VARCHAR columns to match DDL so strict_mode=true & max_filter_ratio=0 never reject batches
        var rows = events.Select(ev =>
        {
            var json = StorageHelpers.SerializeEventJson(ev);
            return new
            {
                project_id = StorageHelpers.Truncate(ev.ProjectId, 64)!,
                timestamp_utc = ev.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                event_type = (int)ev.EventType,
                level = (int)ev.Level,
                id = StorageHelpers.Truncate(ev.Id, 128)!,
                timestamp_ms = ev.Timestamp.ToUnixTimeMilliseconds(),
                service_name = StorageHelpers.Truncate(ev.ServiceName, 128)!,
                environment = StorageHelpers.Truncate(ev.Environment, 64)!,
                release_version = StorageHelpers.Truncate(ev.Release, 64)!,
                stack_hash = StorageHelpers.Truncate(ev.StackHash, 64)!,
                trace_id = StorageHelpers.Truncate(ev.TraceId, 128),
                span_id = StorageHelpers.Truncate(ev.SpanId, 64),
                duration_ms = ev.DurationMs,
                user_id = StorageHelpers.Truncate(ev.UserId, 128),
                user_email = StorageHelpers.Truncate(ev.UserEmail, 256),
                message = ev.Message,
                exception_type = StorageHelpers.Truncate(ev.ExceptionType, 256),
                stack_trace = ev.StackTrace,
                stack_frames_json = json.StackFrames,
                breadcrumbs_json = json.Breadcrumbs,
                http_json = json.Http,
                tags_json = json.Tags,
                properties_json = json.Properties
            };
        });
        return JsonSerializer.Serialize(rows, StreamLoadJsonOptions);
    }

    public HttpRequestMessage CreateStreamLoadRequest(string targetUrl, string jsonPayload, string label)
    {
        var req = new HttpRequestMessage(HttpMethod.Put, targetUrl);
        var authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_user}:{_password}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", authToken);
        req.Headers.TryAddWithoutValidation("Expect", "100-continue");
        req.Headers.TryAddWithoutValidation("format", "json");
        req.Headers.TryAddWithoutValidation("strip_outer_array", "true");
        req.Headers.TryAddWithoutValidation("max_filter_ratio", "0");
        req.Headers.TryAddWithoutValidation("strict_mode", "true");
        req.Headers.TryAddWithoutValidation("label", label);
        req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        return req;
    }

    protected override DbConnection CreateConnection() => new MySqlConnection(_mysqlQueryConnectionString);
    protected override string EventTable => $"`{_database}`.`sunlog_events`";

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        var csb = new MySqlConnectionStringBuilder(_mysqlQueryConnectionString) { Database = string.Empty };
        await using var db = new MySqlConnection(csb.ConnectionString);
        await db.OpenAsync(ct);
        await db.ExecuteAsync(Command($"CREATE DATABASE IF NOT EXISTS `{_database}`", ct));
        await db.ExecuteAsync(Command(BuildCreateTableDdl(_database), ct));
        foreach (var ddl in BuildMetadataSchemaDdls(_database))
            await db.ExecuteAsync(Command(ddl, ct));
    }

    public override async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;

        var deduped = events.DistinctBy(e => e.Id, StringComparer.Ordinal).ToList();
        var payload = BuildStreamLoadJsonPayload(deduped);
        var label = BuildDeterministicLabel("sunlog", deduped.Select(e => e.Id));
        await StreamLoadJsonAsync("sunlog_events", payload, label, deduped.Count, ct);
    }

    private async Task StreamLoadJsonAsync(
        string tableName,
        string jsonPayload,
        string label,
        int expectedRowCount,
        CancellationToken ct)
    {
        var feUrl = $"{_streamLoadBaseUrl}/api/{_database}/{tableName}/_stream_load";

        using var feReq = CreateStreamLoadRequest(feUrl, jsonPayload, label);
        using var feResp = await _http.SendAsync(feReq, ct);

        HttpResponseMessage? redirectedResp = null;
        try
        {
            var finalResp = feResp;
            if (feResp.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently &&
                feResp.Headers.Location is { } redirectUri)
            {
                var beUrl = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(feUrl), redirectUri).ToString();
                using var beReq = CreateStreamLoadRequest(beUrl, jsonPayload, label);
                redirectedResp = await _http.SendAsync(beReq, ct);
                finalResp = redirectedResp;
            }

            var body = await finalResp.Content.ReadAsStringAsync(ct);
            if (!finalResp.IsSuccessStatusCode || !IsStreamLoadSucceeded(body, expectedRowCount))
            {
                throw new InvalidOperationException($"Apache Doris Stream Load into {tableName} failed ({finalResp.StatusCode}): {body}");
            }
        }
        finally
        {
            redirectedResp?.Dispose();
        }
    }

    private static string BuildDeterministicLabel(string prefix, IEnumerable<string> keys)
    {
        // Deterministic label per batch makes Doris Stream Load atomically idempotent on retry
        var canonical = string.Join('\n', keys.OrderBy(id => id, StringComparer.Ordinal));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return $"{prefix}_{hash[..32]}";
    }

    private static bool IsStreamLoadSucceeded(string body, int expectedRowCount)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("Status", out var statusEl) || statusEl.ValueKind != JsonValueKind.String)
                return false;

            var status = statusEl.GetString();

            // Idempotent retry of an already-committed deterministic label
            if (string.Equals(status, "Label Already Exists", StringComparison.OrdinalIgnoreCase))
            {
                if (root.TryGetProperty("ExistingJobStatus", out var jobEl) && jobEl.ValueKind == JsonValueKind.String)
                {
                    var jobStatus = jobEl.GetString();
                    return string.Equals(jobStatus, "FINISHED", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(jobStatus, "VISIBLE", StringComparison.OrdinalIgnoreCase);
                }
                return false;
            }

            if (!string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, "Publish Timeout", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Reject partial loads: any filtered/unselected rows or fewer loaded rows than expected MUST fail so WAL is retained
            if (TryReadLong(root, "NumberFilteredRows", out var filtered) && filtered > 0)
                return false;
            if (TryReadLong(root, "NumberUnselectedRows", out var unselected) && unselected > 0)
                return false;
            if (TryReadLong(root, "NumberLoadedRows", out var loaded) && loaded < expectedRowCount)
                return false;
            if (TryReadLong(root, "NumberTotalRows", out var total) && total < expectedRowCount)
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadLong(JsonElement root, string prop, out long value)
    {
        value = 0;
        if (!root.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
    }

    public override async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        // Doris UNIQUE KEY requires the key column timestamp_utc in DELETE predicates.
        var scope = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = @projectId";
        var cutoff = cutoffUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command($"DELETE FROM {EventTable} WHERE timestamp_utc < @cutoff{scope}",
            ct, new { cutoff, projectId }));
    }
}
