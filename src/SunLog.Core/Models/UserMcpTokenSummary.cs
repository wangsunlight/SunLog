namespace SunLog.Core.Models;

public sealed record UserMcpTokenSummary(
    bool HasToken,
    string? Id,
    string? Name,
    string? TokenPrefix,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastUsedAt
)
{
    public static UserMcpTokenSummary Empty { get; } = new(false, null, null, null, null, null);
}
