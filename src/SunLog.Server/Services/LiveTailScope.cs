namespace SunLog.Server.Services;

internal sealed record LiveTailScope(string? EffectiveProjectId, HashSet<string>? AllowedSet);
