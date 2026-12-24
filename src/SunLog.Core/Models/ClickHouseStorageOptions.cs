namespace SunLog.Core.Models;

public sealed record ClickHouseStorageOptions
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}
