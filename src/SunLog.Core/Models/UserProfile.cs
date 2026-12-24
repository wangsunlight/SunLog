namespace SunLog.Core.Models;

public sealed record UserProfile(
    string Id,
    string Username,
    string DisplayName,
    string? Email,
    UserRole Role,
    bool Enabled,
    List<string> ProjectIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    bool HasMcpToken = false,
    bool MustChangePassword = false
);
