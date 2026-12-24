namespace SunLog.Server.Contracts;

public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);
