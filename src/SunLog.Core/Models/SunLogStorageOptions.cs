namespace SunLog.Core.Models;

public sealed record SunLogStorageOptions
{
    /// <summary>Storage engine: sqlite | mysql | postgres | clickhouse | doris</summary>
    public string Provider { get; init; } = "sqlite";

    public SqliteStorageOptions Sqlite { get; init; } = new();
    public MySqlStorageOptions MySql { get; init; } = new();
    public PostgresStorageOptions Postgres { get; init; } = new();
    public ClickHouseStorageOptions ClickHouse { get; init; } = new();
    public DorisStorageOptions Doris { get; init; } = new();
}
