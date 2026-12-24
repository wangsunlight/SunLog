namespace SunLog.Core.Models;

public sealed record AlertDeliveryRecord
{
    public string Id { get; init; } = $"dlv-{Guid.NewGuid():N}"[..16];
    public string RuleId { get; init; } = string.Empty;
    public string RuleName { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string? IssueId { get; init; }
    public string? IssueTitle { get; init; }
    public string ChannelType { get; init; } = "webhook";
    public string TriggerReason { get; init; } = string.Empty;
    public bool Success { get; init; }
    public int StatusCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset SentAt { get; init; } = DateTimeOffset.UtcNow;
}
