using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Doris;
using SunLog.Storage.MySql;
using SunLog.Storage.PostgreSql;
using SunLog.Storage.Sqlite;

namespace SunLog.Server.Storage;

public sealed record StorageTopologyInfo(
    string Provider
);

/// <summary>
/// Instantiates the active single-database storage engine from per-database configuration.
/// All five engines (SQLite, MySQL, PostgreSQL, ClickHouse, Apache Doris) store both metadata
/// and events in the same database using their own dedicated configuration variables.
/// </summary>
public static class StorageFactory
{
    public static (ISunLogMetadataStore Metadata, ISunLogEventStore Events) Create(SunLogStorageOptions options)
    {
        var provider = NormalizeProvider(options.Provider);
        var connectionString = ResolveConnectionString(options);

        switch (provider)
        {
            case "mysql":
            {
                var store = new MySqlSunLogStorage(connectionString);
                return (store, store);
            }
            case "postgres":
            {
                var store = new PostgresSunLogStorage(connectionString);
                return (store, store);
            }
            case "clickhouse":
            {
                var cfg = options.ClickHouse ?? new ClickHouseStorageOptions();
                var store = new ClickHouseEventStore(connectionString, cfg.Database);
                return (store, store);
            }
            case "doris":
            {
                var cfg = options.Doris ?? new DorisStorageOptions();
                var streamLoadUrl = DorisEventStore.BuildStreamLoadBaseUrl(cfg.Host, cfg.HttpPort, cfg.Ssl);
                var store = new DorisEventStore(
                    mysqlQueryConnectionString: connectionString,
                    streamLoadBaseUrl: streamLoadUrl,
                    database: cfg.Database,
                    user: cfg.User,
                    password: cfg.Password);
                return (store, store);
            }
            default:
            {
                var store = new SqliteSunLogStorage(connectionString);
                return (store, store);
            }
        }
    }

    public static StorageTopologyInfo DescribeTopology(ISunLogMetadataStore metadata, ISunLogEventStore events)
        => new(Provider: metadata.ProviderName);

    public static string ResolveConnectionString(SunLogStorageOptions options)
    {
        var provider = NormalizeProvider(options.Provider);
        switch (provider)
        {
            case "mysql":
            {
                var cfg = options.MySql ?? new MySqlStorageOptions();
                return MySqlSunLogStorage.BuildConnectionString(cfg.Host, cfg.Port, cfg.Database, cfg.User, cfg.Password, cfg.Ssl);
            }
            case "postgres":
            {
                var cfg = options.Postgres ?? new PostgresStorageOptions();
                return PostgresSunLogStorage.BuildConnectionString(cfg.Host, cfg.Port, cfg.Database, cfg.User, cfg.Password, cfg.Ssl);
            }
            case "clickhouse":
            {
                var cfg = options.ClickHouse ?? new ClickHouseStorageOptions();
                return ClickHouseEventStore.BuildConnectionString(cfg.Host, cfg.Port, cfg.Database, cfg.User, cfg.Password, cfg.Ssl);
            }
            case "doris":
            {
                var cfg = options.Doris ?? new DorisStorageOptions();
                return DorisEventStore.BuildConnectionString(cfg.Host, cfg.QueryPort, cfg.Database, cfg.User, cfg.Password, cfg.Ssl);
            }
            default:
                return SqliteSunLogStorage.BuildConnectionStringFromPath(options.Sqlite?.Path);
        }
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
