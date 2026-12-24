namespace SunLog.Core.Models;

public sealed record HistogramQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public string? Environment { get; init; }
    public string? StackHash { get; init; }
    public DateTimeOffset FromUtc { get; init; } = DateTimeOffset.UtcNow.AddHours(-24);
    public DateTimeOffset ToUtc { get; init; } = DateTimeOffset.UtcNow;
    public int BucketMinutes { get; init; } = 60;
}
