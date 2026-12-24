using SunLog.Core.Models;

namespace SunLog.Storage.Doris.Rows;

internal sealed class DorisAlertRuleRow
{
    public string Id { get; init; } = string.Empty;
    public string ProjectId { get; init; } = "*";
    public string Name { get; init; } = string.Empty;
    public int TriggerType { get; init; }
    public int WindowMinutes { get; init; }
    public int Threshold { get; init; }
    public int CooldownMinutes { get; init; }
    public string ChannelType { get; init; } = "webhook";
    public string WebhookUrl { get; init; } = string.Empty;
    public string? WebhookSecret { get; init; }
    public string? Environment { get; init; }
    public int? MinLevel { get; init; }
    public string? ServiceName { get; init; }
    public int Enabled { get; init; }
    public DateTimeOffset? LastTriggeredAt { get; init; }

    public AlertRule ToAlertRule() => new()
    {
        Id = Id, ProjectId = ProjectId, Name = Name, TriggerType = (AlertTriggerType)TriggerType,
        WindowMinutes = WindowMinutes, Threshold = Threshold, CooldownMinutes = CooldownMinutes,
        ChannelType = ChannelType, WebhookUrl = WebhookUrl, WebhookSecret = WebhookSecret,
        Environment = Environment, MinLevel = MinLevel.HasValue ? (LogEventLevel)MinLevel.Value : null,
        ServiceName = ServiceName, Enabled = Enabled != 0, LastTriggeredAt = LastTriggeredAt
    };
}
