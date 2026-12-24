namespace SunLog.Core.Models;

public sealed record ProjectInfo
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Platform { get; init; } = "dotnet"; // dotnet | web | universal
    public string ApiKey { get; init; } = $"sl_{Guid.NewGuid():N}";
    public int RetentionDays { get; init; } = 30;
    /// <summary>Optional daily event ingestion quota per UTC day (0 = unlimited).</summary>
    public long DailyEventQuota { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
