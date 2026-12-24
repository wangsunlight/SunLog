using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record UpdateUserRequest(
    string? DisplayName,
    string? Email,
    UserRole? Role,
    bool? Enabled,
    List<string>? ProjectIds,
    bool? MustChangePassword = null);
