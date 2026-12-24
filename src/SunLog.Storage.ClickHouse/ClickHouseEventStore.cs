using System.Data.Common;
using ClickHouse.Client.ADO;
using ClickHouse.Client.Copy;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

/// <summary>
/// High-scale ClickHouse single-DB &amp; OLAP store (implements both ISunLogEventStore and ISunLogMetadataStore):
/// - Events: ReplacingMergeTree + daily partition + BloomFilter + ClickHouseBulkCopy
/// - Metadata: ReplacingMergeTree(ver) soft-tombstone upserts &amp; batched stack aggregation via ClickHouseBulkCopy (zero ALTER TABLE UPDATE mutations).
/// </summary>
public sealed partial class ClickHouseEventStore : DapperOlapStore, ISunLogMetadataStore
{
    private readonly string _connectionString;
    private readonly string _database;
    private readonly string _targetFingerprint;
    private readonly HttpClient? _httpClient;

    public ClickHouseEventStore(string connectionString, string? database = null) : base("clickhouse")
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _connectionString = connectionString;
        var csb = new ClickHouseConnectionStringBuilder(_connectionString);
        var resolvedDb = !string.IsNullOrWhiteSpace(database)
            ? database.Trim()
            : (!string.IsNullOrWhiteSpace(csb.Database) ? csb.Database.Trim() : "sunlog");
        _database = StorageHelpers.ValidateIdentifier(resolvedDb, "ClickHouse");
        _targetFingerprint = StorageHelpers.ComputeTargetFingerprint("clickhouse", $"{csb.Host}:{csb.Port}/{_database}");
    }

    public ClickHouseEventStore(string connectionString, string? database, HttpClient httpClient)
        : this(connectionString, database)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    public static string BuildConnectionString(
        string? host,
        int? port = null,
        string? database = null,
        string? user = null,
        string? password = null,
        bool? ssl = null)
    {
        var useHttps = ssl == true;
        var resolvedPort = StorageHelpers.ValidatePort(port, useHttps ? 8443 : 8123, "ClickHouse");
        var csb = new ClickHouseConnectionStringBuilder
        {
            Host = string.IsNullOrWhiteSpace(host) ? "localhost" : host.Trim(),
            Port = (ushort)resolvedPort,
            Database = string.IsNullOrWhiteSpace(database) ? "sunlog" : database.Trim(),
            Username = string.IsNullOrWhiteSpace(user) ? "default" : user.Trim(),
            Password = password ?? string.Empty,
            Protocol = useHttps ? "https" : "http"
        };
        return csb.ToString();
    }

    public override string TargetFingerprint => _targetFingerprint;

    public static string BuildCreateTableDdl(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "ClickHouse");
        return $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_events (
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
            ENGINE = ReplacingMergeTree
            PARTITION BY toYYYYMMDD(timestamp_utc)
            ORDER BY (project_id, timestamp_ms, id)
            """;
    }

    protected override DbConnection CreateConnection() => _httpClient is null
        ? new ClickHouseConnection(_connectionString)
        : new ClickHouseConnection(_connectionString, _httpClient);
    protected override string EventTable => $"{_database}.sunlog_events";
    protected override string EventQuerySource => $"{_database}.sunlog_events FINAL";

    public override async Task InitializeAsync(CancellationToken ct = default)
    {
        // Bootstrap database using ClickHouse's built-in "default" database so fresh custom databases don't fail with UNKNOWN_DATABASE
        var bootstrapBuilder = new ClickHouseConnectionStringBuilder(_connectionString) { Database = "default" };
        await using (var bootstrapConn = _httpClient is null
            ? new ClickHouseConnection(bootstrapBuilder.ToString())
            : new ClickHouseConnection(bootstrapBuilder.ToString(), _httpClient))
        {
            await bootstrapConn.OpenAsync(ct);
            await bootstrapConn.ExecuteAsync(Command($"CREATE DATABASE IF NOT EXISTS {_database}", ct));
        }

        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(BuildCreateTableDdl(_database), ct));
        foreach (var ddl in BuildMetadataSchemaDdls(_database))
            await db.ExecuteAsync(Command(ddl, ct));
    }

    public override async Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return;
        await using var conn = await OpenAsync(ct);

        using var bulk = new ClickHouseBulkCopy((ClickHouseConnection)conn)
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
        var rows = events.Select(ev =>
        {
            var json = StorageHelpers.SerializeEventJson(ev);
            return new object[]
            {
                ev.Id, ev.Timestamp.ToUnixTimeMilliseconds(), ev.Timestamp.UtcDateTime,
                ev.ProjectId, (int)ev.Level, (int)ev.EventType,
                ev.ServiceName, ev.Environment, ev.Release, ev.StackHash,
                ev.TraceId ?? string.Empty, ev.SpanId ?? string.Empty, ev.DurationMs,
                ev.UserId ?? string.Empty, ev.UserEmail ?? string.Empty,
                ev.Message, ev.ExceptionType ?? string.Empty, ev.StackTrace ?? string.Empty,
                json.StackFrames,
                json.Breadcrumbs,
                json.Http ?? string.Empty,
                json.Tags,
                json.Properties
            };
        });

        await bulk.WriteToServerAsync(rows, ct);
    }

    public override async Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var args = new DynamicParameters();
        args.Add("cutoff", cutoffUtc.ToUnixTimeMilliseconds());
        var where = "timestamp_ms < {cutoff:Int64}";
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            args.Add("pid", projectId);
            where += " AND project_id = {pid:String}";
        }

        // Skip background mutations for empty time ranges.
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {EventTable} WHERE {where}", ct, args));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {EventTable} DELETE WHERE {where}", ct, args));
        return count;
    }
}
