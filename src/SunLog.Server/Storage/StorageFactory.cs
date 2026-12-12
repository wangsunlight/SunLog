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
    bool IsHybridMode,
    IReadOnlyList<StorageDriverDescriptor> SupportedDrivers
);

public sealed record StorageDriverDescriptor(
    string Id,
    string Name,
    string Category,
    bool SupportsMetadata,
    bool SupportsEvents,
    string RecommendedScale,
    string Highlights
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
        if (primary is "clickhouse" or "doris" && eventOverride is null)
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
            return primary switch
            {
                "mysql" => Pair(new MySqlSunLogStorage(options.ConnectionString)),
                "postgres" => Pair(new PostgresSunLogStorage(options.ConnectionString)),
                _ => Pair(new SqliteSunLogStorage(options.ConnectionString))
            };
        }

        // Hybrid mode: OLTP relational metadata + OLAP / separate event store
        var resolvedEventProvider = eventOverride ?? primary;
        ISunLogMetadataStore metadata = primary switch
        {
            "mysql" => new MySqlSunLogStorage(options.ConnectionString),
            "postgres" => new PostgresSunLogStorage(options.ConnectionString),
            _ => new SqliteSunLogStorage(options.ConnectionString)
        };

        var eventConn = string.IsNullOrWhiteSpace(options.EventConnectionString)
            ? options.ConnectionString
            : options.EventConnectionString;
        var events = CreateEventStore(resolvedEventProvider, eventConn, options);
        return (metadata, events);
    }

    public static StorageTopologyInfo DescribeTopology(ISunLogMetadataStore metadata, ISunLogEventStore events)
    {
        return new StorageTopologyInfo(
            MetadataProvider: metadata.ProviderName,
            EventProvider: events.ProviderName,
            IsHybridMode: !string.Equals(metadata.ProviderName, events.ProviderName, StringComparison.OrdinalIgnoreCase),
            SupportedDrivers:
            [
                new("sqlite", "SQLite 3 (默认)", "嵌入式单机", true, true, "≤ 100 万条/天", "零配置、单文件 WAL 模式 + FTS5 全文检索，Docker 开箱即用"),
                new("mysql", "MySQL 8+", "关系型生产库", true, true, "100 万 ~ 1000 万条/天", "InnoDB + FULLTEXT 索引 + 批量多行写入，兼容现有运维体系"),
                new("postgres", "PostgreSQL 15+", "关系型生产库", true, true, "100 万 ~ 3000 万条/天", "Npgsql Binary COPY 极速写入 + JSONB + GIN 全文索引"),
                new("clickhouse", "ClickHouse", "海量列式 OLAP", false, true, "1 亿+ 条/天", "MergeTree 按天分区 + TTL 自动淘汰 + BloomFilter 索引 + 10:1 压缩"),
                new("doris", "Apache Doris", "MPP 实时分析数仓", false, true, "1 亿+ 条/天", "HTTP Stream Load 毫秒级高吞吐导入 + 倒排全文索引 + MySQL 协议查询")
            ]
        );
    }

    private static (ISunLogMetadataStore, ISunLogEventStore) Pair<T>(T store)
        where T : ISunLogMetadataStore, ISunLogEventStore
        => (store, store);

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
