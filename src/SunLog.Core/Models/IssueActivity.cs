namespace SunLog.Core.Models;

public sealed record IssueActivity
{
    public string Id { get; init; } = $"act-{Guid.NewGuid():N}"[..16];
    public string ProjectId { get; init; } = string.Empty;
    public string IssueId { get; init; } = string.Empty;
    /// <summary>comment | ai_note | status_change | snooze_expired</summary>
    public string ActivityType { get; init; } = "comment";
    public string? ActorUserId { get; init; }
    public string ActorName { get; init; } = "系统";
    public string Content { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
