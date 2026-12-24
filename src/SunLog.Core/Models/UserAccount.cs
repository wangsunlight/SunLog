namespace SunLog.Core.Models;

public sealed record UserAccount
{
    public string Id { get; init; } = $"usr-{Guid.NewGuid():N}"[..12];
    public string Username { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Email { get; init; }
    public string PasswordHash { get; init; } = string.Empty;
    public UserRole Role { get; init; } = UserRole.Developer;
    public bool Enabled { get; init; } = true;
    public bool MustChangePassword { get; init; }
    public List<string> ProjectIds { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLoginAt { get; init; }

    public UserProfile ToProfile() => new(
        Id, Username, DisplayName, Email, Role, Enabled, ProjectIds, CreatedAt, LastLoginAt, false, MustChangePassword);
}
