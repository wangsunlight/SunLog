namespace SunLog.Core.Models;

public sealed record SqliteStorageOptions
{
    /// <summary>SQLite database file path (default: data/sunlog.db).</summary>
    public string? Path { get; init; }
}
