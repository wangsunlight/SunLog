namespace SunLog.Server.Contracts;

public sealed record LoginRequest(string Username, string Password);

public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);

public sealed record CreateMcpTokenRequest(string? Name);
