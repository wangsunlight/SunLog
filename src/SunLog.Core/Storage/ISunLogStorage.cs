using SunLog.Core.Models;

namespace SunLog.Core.Storage;

/// <summary>
/// Pluggable metadata &amp; issue-lifecycle store (SQLite, MySQL, PostgreSQL).
/// </summary>
public interface ISunLogMetadataStore
{
    string ProviderName { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(true);

    Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default);
    Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default);
    Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default);
    Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default);
    Task DeleteProjectAsync(string projectId, CancellationToken ct = default);

    /// <summary>
    /// Atomically claims SampleEventId in durable storage before creating/updating the issue stack so restarts,
    /// WAL replays, and mutated duplicate event IDs never double-count or create a second issue stack.
    /// Returns null when the event ID was already aggregated.
    /// </summary>
    Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default);
    Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default);
    Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default);
    Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default);
    Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default);
    Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default);
    async Task<(long OpenCount, long RegressedCount)> GetIssueCountsForProjectsAsync(
        IReadOnlyCollection<string> projectIds,
        CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return (0, 0);
        long open = 0, reg = 0;
        foreach (var pid in projectIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (o, r) = await GetIssueCountsAsync(pid, ct);
            open += o;
            reg += r;
        }
        return (open, reg);
    }

    // Persistent system settings (e.g. generated CSPRNG token signing secret)
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    async Task<bool> TrySetSettingIfAbsentAsync(string key, string value, CancellationToken ct = default)
    {
        if (await GetSettingAsync(key, ct) is not null) return false;
        await SetSettingAsync(key, value, ct);
        return true;
    }
    Task DeleteSettingsByPrefixAsync(string prefix, CancellationToken ct = default) => Task.CompletedTask;
    Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => Task.FromResult(0L);

    Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default);
    Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default);
    Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default);
    Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default);

    // User & RBAC management
    Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default);
    Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default);
    Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default);
    Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default);
    Task DeleteUserAsync(string userId, CancellationToken ct = default);
    Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default);
    Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default);

    // Per-user personal MCP credentials
    Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default) => Task.FromResult<UserMcpToken?>(null);
    Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default) => Task.FromResult<UserMcpToken?>(null);
    Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default) => Task.FromResult(new HashSet<string>(StringComparer.Ordinal));
    Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default) => Task.FromResult(token);
    Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default) => Task.CompletedTask;
    Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// Pluggable high-throughput event &amp; log OLAP store (SQLite FTS5, MySQL, PostgreSQL, ClickHouse, Apache Doris).
/// </summary>
public interface ISunLogEventStore
{
    string ProviderName { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(true);

    Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default);

    /// <summary>
    /// Idempotently writes a batch of events and returns the set of event IDs newly inserted
    /// (excluding duplicates already stored). Prevents duplicate FTS rows, duplicate stack occurrence
    /// increments, and cross-project overwrites on SDK retries or WAL replay.
    /// </summary>
    async Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        await WriteBatchAsync(events, ct);
        return events.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
    }

    Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default);
    Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default);
    Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default);
    Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default);
    async Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsForProjectsAsync(
        IReadOnlyCollection<string> projectIds,
        int hours = 24,
        CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return (0, 0, 0);
        long total = 0, err = 0, users = 0;
        foreach (var pid in projectIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (t, e, u) = await GetRecentMetricsAsync(pid, hours, ct);
            total += t;
            err += e;
            users += u;
        }
        return (total, err, users);
    }
    Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default);
}
