using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Doris;
using SunLog.Storage.MySql;
using SunLog.Storage.PostgreSql;
using SunLog.Storage.Sqlite;

namespace SunLog.Server.Storage;

public sealed record StorageTopologyInfo(
    string MetadataProvider,
    string EventProvider,
    bool IsHybridMode
);

/// <summary>
/// Instantiates the active metadata and event storage engines from configuration.
/// Supports zero-config SQLite, single-DB MySQL/PostgreSQL, and hybrid OLAP (ClickHouse / Apache Doris).
/// </summary>
public static class StorageFactory
{
    public static (ISunLogMetadataStore Metadata, ISunLogEventStore Events) Create(SunLogStorageOptions options)
    {
        var primary = NormalizeProvider(options.Provider);
        var eventOverride = string.IsNullOrWhiteSpace(options.EventProvider)
            ? null
            : NormalizeProvider(options.EventProvider);

        // If user set Provider directly to an OLAP store (clickhouse / doris), pair with local SQLite metadata store
        if (primary is "clickhouse" or "doris" && (eventOverride is null || string.Equals(eventOverride, primary, StringComparison.OrdinalIgnoreCase)))
        {
            var metaSqlite = new SqliteSunLogStorage("Data Source=data/sunlog-meta.db;Cache=Shared");
            var olapConn = string.IsNullOrWhiteSpace(options.EventConnectionString)
                ? options.ConnectionString
                : options.EventConnectionString;
            var olapEvents = CreateEventStore(primary, olapConn, options);
            return (metaSqlite, olapEvents);
        }

        // Single-store shared instance when EventProvider is omitted, OR matches Provider without a distinct EventConnectionString
        var hasDistinctEventConn = !string.IsNullOrWhiteSpace(options.EventConnectionString)
            && !string.Equals(options.EventConnectionString.Trim(), options.ConnectionString.Trim(), StringComparison.OrdinalIgnoreCase);

        if (eventOverride is null || (string.Equals(primary, eventOverride, StringComparison.OrdinalIgnoreCase) && !hasDistinctEventConn))
        {
            var shared = CreateRelationalStore(primary, options.ConnectionString);
            return (shared, shared);
        }

        // Hybrid mode: OLTP relational metadata + OLAP / separate event store
        var metadata = CreateRelationalStore(primary, options.ConnectionString);
        var eventConn = string.IsNullOrWhiteSpace(options.EventConnectionString)
            ? options.ConnectionString
            : options.EventConnectionString;
        var events = CreateEventStore(eventOverride, eventConn, options);
        return (metadata, events);
    }

    public static StorageTopologyInfo DescribeTopology(ISunLogMetadataStore metadata, ISunLogEventStore events)
    {
        return new StorageTopologyInfo(
            MetadataProvider: metadata.ProviderName,
            EventProvider: events.ProviderName,
            IsHybridMode: !ReferenceEquals(metadata, events)
        );
    }

    private static SunLog.Storage.Common.DapperRelationalStore CreateRelationalStore(string provider, string connectionString)
        => provider switch
        {
            "mysql" => new MySqlSunLogStorage(connectionString),
            "postgres" => new PostgresSunLogStorage(connectionString),
            _ => new SqliteSunLogStorage(connectionString)
        };

    private static ISunLogEventStore CreateEventStore(string provider, string connectionString, SunLogStorageOptions options)
    {
        return provider switch
        {
            "mysql" => new MySqlSunLogStorage(connectionString),
            "postgres" => new PostgresSunLogStorage(connectionString),
            "clickhouse" => new ClickHouseEventStore(connectionString, options.ClickHouseDatabase ?? "sunlog"),
            "doris" => new DorisEventStore(
                mysqlQueryConnectionString: connectionString,
                streamLoadBaseUrl: options.DorisStreamLoadUrl ?? "http://localhost:8030",
                database: options.DorisDatabase ?? "sunlog",
                user: options.DorisUser ?? "root",
                password: options.DorisPassword ?? string.Empty),
            _ => new SqliteSunLogStorage(connectionString)
        };
    }

    private static string NormalizeProvider(string? provider) => (provider ?? "sqlite").Trim().ToLowerInvariant() switch
    {
        "pgsql" or "postgresql" or "postgres" or "pg" => "postgres",
        "mysql" or "mariadb" => "mysql",
        "clickhouse" or "ch" => "clickhouse",
        "doris" or "apache-doris" => "doris",
        _ => "sqlite"
    };
}
