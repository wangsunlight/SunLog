namespace SunLog.Server.Contracts;

public sealed record ResetPasswordRequest(string NewPassword, bool? MustChangePassword = null);
