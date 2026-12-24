namespace SunLog.Core.Models;

public sealed record AlertDeliveryQuery
{
    public string? ProjectId { get; init; }
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public string? RuleId { get; init; }
    public bool? Success { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}
