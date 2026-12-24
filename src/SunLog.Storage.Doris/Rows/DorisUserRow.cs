using SunLog.Core.Models;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris.Rows;

internal sealed class DorisUserRow
{
    public string Id { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Email { get; init; }
    public string PasswordHash { get; init; } = string.Empty;
    public int Role { get; init; }
    public int Enabled { get; init; }
    public int MustChangePassword { get; init; }
    public string? ProjectIdsJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastLoginAt { get; init; }

    public UserAccount ToUserAccount() => new()
    {
        Id = Id,
        Username = Username,
        DisplayName = DisplayName,
        Email = Email,
        PasswordHash = PasswordHash,
        Role = (UserRole)Role,
        Enabled = Enabled != 0,
        MustChangePassword = MustChangePassword != 0,
        ProjectIds = DapperOlapStore.DeserializeProjectIds(ProjectIdsJson),
        CreatedAt = CreatedAt,
        LastLoginAt = LastLoginAt
    };
}
