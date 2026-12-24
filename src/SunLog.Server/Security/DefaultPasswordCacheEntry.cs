namespace SunLog.Server.Security;

internal sealed record DefaultPasswordCacheEntry(string PasswordHash, bool IsDefault);
