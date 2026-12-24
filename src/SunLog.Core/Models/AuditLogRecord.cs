namespace SunLog.Core.Models;

public sealed record AuditLogRecord
{
    public string Id { get; init; } = $"aud-{Guid.NewGuid():N}"[..16];
    public string? ActorUserId { get; init; }
    public string ActorUsername { get; init; } = "system";
    public string Action { get; init; } = string.Empty;
    public string TargetType { get; init; } = string.Empty;
    public string? TargetId { get; init; }
    public string? ProjectId { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? ClientIp { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
