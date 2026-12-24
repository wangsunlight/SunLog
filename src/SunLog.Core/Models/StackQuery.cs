namespace SunLog.Core.Models;

public sealed record StackQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public IssueStatus? Status { get; init; }
    /// <summary>When true and Status is null, returns only unresolved active issues (Open).</summary>
    public bool ActiveOnly { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? Search { get; init; }
    public string SortBy { get; init; } = "last_seen"; // last_seen | occurrences | first_seen | affected_users
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}
