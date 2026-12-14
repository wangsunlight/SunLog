using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using MySqlConnector;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris;

/// <summary>
/// Enterprise Apache Doris OLAP event store:
/// - Writes via native HTTP Stream Load (PUT /api/{db}/sunlog_events/_stream_load with JSON array + 307 BE redirect)
/// - Queries via MySQL wire protocol (FE port 9030) leveraging Doris Inverted Index &amp; Duplicate Key model.
/// </summary>
public sealed partial class DorisEventStore : DapperOlapStore
{
    private static readonly JsonSerializerOptions StreamLoadJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _mysqlQueryConnectionString;
    private readonly string _streamLoadBaseUrl;
    private readonly string _database;
    private readonly string _user;
    private readonly string _password;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public DorisEventStore(
        string mysqlQueryConnectionString,
        string streamLoadBaseUrl,
        string database = "sunlog",
        string user = "root",
        string password = "",
        HttpClient? httpClient = null) : base("doris")
    {
        _mysqlQueryConnectionString = mysqlQueryConnectionString ?? throw new ArgumentNullException(nameof(mysqlQueryConnectionString));
        _streamLoadBaseUrl = streamLoadBaseUrl.TrimEnd('/');
        _database = ValidateIdentifier(string.IsNullOrWhiteSpace(database) ? "sunlog" : database.Trim());
        _user = string.IsNullOrWhiteSpace(user) ? "root" : user;
        _password = password ?? string.Empty;
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsHttp) _http.Dispose();
        base.Dispose(disposing);
    }

    private static string ValidateIdentifier(string name)
    {
        if (!SafeIdentifierRegex().IsMatch(name))
            throw new ArgumentException($"Invalid Doris database identifier: '{name}'.", nameof(name));
        return name;
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_]{1,64}$", RegexOptions.Compiled)]
    private static partial Regex SafeIdentifierRegex();

    public static string BuildCreateTableDdl(string database = "sunlog")
    {
        var db = ValidateIdentifier(database);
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
        static string? Trunc(string? s, int max) => s is not null && s.Length > max ? s[..max] : s;

        var rows = events.Select(ev => new
        {
            project_id = Trunc(ev.ProjectId, 64)!,
            timestamp_utc = ev.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            event_type = (int)ev.EventType,
            level = (int)ev.Level,
            id = Trunc(ev.Id, 128)!,
            timestamp_ms = ev.Timestamp.ToUnixTimeMilliseconds(),
            service_name = Trunc(ev.ServiceName, 128)!,
            environment = Trunc(ev.Environment, 64)!,
            release_version = Trunc(ev.Release, 64)!,
            stack_hash = Trunc(ev.StackHash, 64)!,
            trace_id = Trunc(ev.TraceId, 128),
            span_id = Trunc(ev.SpanId, 64),
            duration_ms = ev.DurationMs,
            user_id = Trunc(ev.UserId, 128),
            user_email = Trunc(ev.UserEmail, 256),
            message = ev.Message,
            exception_type = Trunc(ev.ExceptionType, 256),
            stack_trace = ev.StackTrace,
            stack_frames_json = JsonSerializer.Serialize(ev.StackFrames, SunLogJson.Default),
            breadcrumbs_json = JsonSerializer.Serialize(ev.Breadcrumbs, SunLogJson.Default),
            http_json = ev.Http is null ? null : JsonSerializer.Serialize(ev.Http, SunLogJson.Default),
            tags_json = JsonSerializer.Serialize(ev.Tags, SunLogJson.Default),
            properties_json = JsonSerializer.Serialize(ev.Properties, SunLogJson.Default)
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
    }

    public override async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;

        var deduped = events.DistinctBy(e => e.Id, StringComparer.Ordinal).ToList();
        var payload = BuildStreamLoadJsonPayload(deduped);
        var label = BuildDeterministicLabel(deduped);
        var feUrl = $"{_streamLoadBaseUrl}/api/{_database}/sunlog_events/_stream_load";

        using var feReq = CreateStreamLoadRequest(feUrl, payload, label);
        using var feResp = await _http.SendAsync(feReq, ct);

        HttpResponseMessage? redirectedResp = null;
        try
        {
            var finalResp = feResp;
            if (feResp.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently &&
                feResp.Headers.Location is { } redirectUri)
            {
                var beUrl = redirectUri.IsAbsoluteUri ? redirectUri.ToString() : new Uri(new Uri(feUrl), redirectUri).ToString();
                using var beReq = CreateStreamLoadRequest(beUrl, payload, label);
                redirectedResp = await _http.SendAsync(beReq, ct);
                finalResp = redirectedResp;
            }

            var body = await finalResp.Content.ReadAsStringAsync(ct);
            if (!finalResp.IsSuccessStatusCode || !IsStreamLoadSucceeded(body, deduped.Count))
            {
                throw new InvalidOperationException($"Apache Doris Stream Load failed ({finalResp.StatusCode}): {body}");
            }
        }
        finally
        {
            redirectedResp?.Dispose();
        }
    }

    private static string BuildDeterministicLabel(IReadOnlyList<LogEvent> events)
    {
        // Deterministic label per batch ID set makes Doris Stream Load atomically idempotent on retry
        var canonical = string.Join('\n', events.Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
        return $"sunlog_{hash[..32]}";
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
        // Doris DUPLICATE KEY requires the key column timestamp_utc in DELETE predicates.
        var scope = string.IsNullOrWhiteSpace(projectId) ? "" : " AND project_id = @projectId";
        var cutoff = cutoffUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command($"DELETE FROM {EventTable} WHERE timestamp_utc < @cutoff{scope}",
            ct, new { cutoff, projectId }));
    }
}
