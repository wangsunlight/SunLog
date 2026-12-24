using SunLog.Core.Models;

namespace SunLog.Server.Services;

internal sealed record ProjectCacheEntry(ProjectInfo Project, DateTimeOffset ExpiresAtUtc);
