namespace SunLog.Core.Models;

public sealed record SavedLogView
{
    public string Id { get; init; } = $"view-{Guid.NewGuid():N}"[..16];
    public string UserId { get; init; } = string.Empty;
    public string? ProjectId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string QueryJson { get; init; } = "{}";
    public bool IsShared { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
