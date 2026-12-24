namespace SunLog.Core.Models;

public sealed record AuditLogQuery
{
    public string? Action { get; init; }
    public string? ActorUsername { get; init; }
    public string? ProjectId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}
