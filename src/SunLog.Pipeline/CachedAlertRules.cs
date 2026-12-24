using SunLog.Core.Models;

namespace SunLog.Pipeline;

internal sealed record CachedAlertRules(List<AlertRule> Rules, DateTimeOffset ExpiresAtUtc);
