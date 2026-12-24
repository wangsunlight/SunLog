using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record CreateUserRequest(
    string Username,
    string Password,
    string? DisplayName,
    string? Email,
    UserRole Role = UserRole.Developer,
    bool? Enabled = true,
    List<string>? ProjectIds = null,
    bool? MustChangePassword = null);
