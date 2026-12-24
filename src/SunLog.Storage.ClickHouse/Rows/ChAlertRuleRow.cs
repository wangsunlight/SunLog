using SunLog.Core.Models;

namespace SunLog.Storage.ClickHouse.Rows;

internal sealed class ChAlertRuleRow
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
    public int MinLevel { get; init; } = -1;
    public string? ServiceName { get; init; }
    public byte Enabled { get; init; }
    public DateTimeOffset? LastTriggeredAt { get; init; }

    public AlertRule ToAlertRule() => new()
    {
        Id = Id, ProjectId = ProjectId, Name = Name, TriggerType = (AlertTriggerType)TriggerType,
        WindowMinutes = WindowMinutes, Threshold = Threshold, CooldownMinutes = CooldownMinutes,
        ChannelType = ChannelType, WebhookUrl = WebhookUrl, WebhookSecret = WebhookSecret,
        Environment = Environment, MinLevel = MinLevel < 0 ? null : (LogEventLevel)MinLevel,
        ServiceName = ServiceName, Enabled = Enabled != 0, LastTriggeredAt = LastTriggeredAt
    };
}
