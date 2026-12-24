using SunLog.Core.Models;

namespace SunLog.Storage.ClickHouse.Rows;

internal sealed class ChAlertDeliveryRow
{
    public string Id { get; init; } = string.Empty;
    public string RuleId { get; init; } = string.Empty;
    public string RuleName { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string? IssueId { get; init; }
    public string? IssueTitle { get; init; }
    public string ChannelType { get; init; } = "webhook";
    public string TriggerReason { get; init; } = string.Empty;
    public byte Success { get; init; }
    public int StatusCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset SentAt { get; init; }

    public AlertDeliveryRecord ToRecord() => new()
    {
        Id = Id, RuleId = RuleId, RuleName = RuleName, ProjectId = ProjectId, IssueId = IssueId,
        IssueTitle = IssueTitle, ChannelType = ChannelType, TriggerReason = TriggerReason,
        Success = Success != 0, StatusCode = StatusCode, Message = Message, SentAt = SentAt
    };
}
