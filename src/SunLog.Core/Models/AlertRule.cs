namespace SunLog.Core.Models;

public sealed record AlertRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string ProjectId { get; init; } = "*";
    public string Name { get; init; } = string.Empty;
    public AlertTriggerType TriggerType { get; init; } = AlertTriggerType.FirstSeen;
    public int WindowMinutes { get; init; } = 5;
    public int Threshold { get; init; } = 10;
    public int CooldownMinutes { get; init; } = 15;
    public string ChannelType { get; init; } = "webhook"; // feishu | dingtalk | wecom | slack | webhook
    public string WebhookUrl { get; init; } = string.Empty;
    public string? WebhookSecret { get; init; }
    public string? Environment { get; init; }
    public LogEventLevel? MinLevel { get; init; }
    public string? ServiceName { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset? LastTriggeredAt { get; init; }
}
