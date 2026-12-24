namespace SunLog.Core.Models;

/// <summary>
/// Per-user personal MCP credential bound to a single SunLog user account.
/// Only the SHA-256 hash and display prefix are persisted; plaintext is returned once on creation.
/// </summary>
public sealed record UserMcpToken
{
    public string Id { get; init; } = $"mcp-{Guid.NewGuid():N}"[..16];
    public string UserId { get; init; } = string.Empty;
    public string Name { get; init; } = "个人 MCP 凭证";
    public string TokenHash { get; init; } = string.Empty;
    public string TokenPrefix { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; init; }

    public UserMcpTokenSummary ToSummary() => new(true, Id, Name, TokenPrefix, CreatedAt, LastUsedAt);
}
