using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record UpsertAlertRuleRequest(
    string? Id = null,
    string? ProjectId = "*",
    string? Name = null,
    AlertTriggerType TriggerType = AlertTriggerType.FirstSeen,
    int WindowMinutes = 5,
    int Threshold = 10,
    int CooldownMinutes = 15,
    string? ChannelType = "webhook",
    string? WebhookUrl = null,
    bool Enabled = true);
