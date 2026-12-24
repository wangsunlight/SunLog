namespace SunLog.Core.Models;

public sealed record DorisStorageOptions
{
    public string? Host { get; init; }
    /// <summary>Apache Doris FE MySQL protocol query port (default: 9030).</summary>
    public int? QueryPort { get; init; }
    /// <summary>Apache Doris FE HTTP Stream Load port (default: 8030).</summary>
    public int? HttpPort { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}
