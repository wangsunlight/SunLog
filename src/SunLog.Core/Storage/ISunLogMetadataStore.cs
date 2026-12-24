using SunLog.Core.Models;

namespace SunLog.Core.Storage;

/// <summary>
/// Pluggable metadata &amp; issue-lifecycle store (SQLite, MySQL, PostgreSQL, ClickHouse, Apache Doris).
/// </summary>
public interface ISunLogMetadataStore
{
    string ProviderName { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default);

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

    /// <summary>
    /// True when the metadata store natively batches issue stack updates in one round-trip
    /// (e.g. Apache Doris Stream Load / ClickHouse BulkCopy) to avoid per-event write amplification.
    /// </summary>
    bool SupportsBatchedStackUpsert => false;

    /// <summary>
    /// Batch-aggregates issue stack occurrences in a single storage write.
    /// Returns one entry per input update (null for already-aggregated duplicate event IDs).
    /// </summary>
    async Task<List<StackUpsertResult?>> UpsertStackOccurrencesBatchAsync(
        IReadOnlyList<StackOccurrenceUpdate> updates,
        CancellationToken ct = default)
    {
        var results = new List<StackUpsertResult?>(updates.Count);
        foreach (var update in updates)
            results.Add(await UpsertStackOccurrenceAsync(update, ct));
        return results;
    }

    Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default);
    Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default);
    Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default);

    // Issue activity timeline & comments
    Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default);
    Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default);
    Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default);
    Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default);

    // Saved log search views
    Task<List<SavedLogView>> GetSavedViewsAsync(
        string userId,
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default);
    Task<SavedLogView?> GetSavedViewByIdAsync(string viewId, CancellationToken ct = default);
    Task<SavedLogView> UpsertSavedViewAsync(SavedLogView view, CancellationToken ct = default);
    Task<bool> DeleteSavedViewAsync(string viewId, CancellationToken ct = default);

    // Security & governance audit logs
    Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default);
    Task<PagedResult<AuditLogRecord>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default);
    Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default);
    Task<long> GetOpenIssueCountAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds = null,
        string? environment = null,
        CancellationToken ct = default);

    // Persistent system settings (e.g. generated CSPRNG token signing secret)
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);
    Task<bool> TrySetSettingIfAbsentAsync(string key, string value, CancellationToken ct = default);
    Task DeleteSettingsByPrefixAsync(string prefix, CancellationToken ct = default);
    Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default);

    Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default);
    Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default);
    Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default);
    Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default);
    Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default);
    Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default);
    Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default);
    Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default);

    // User & RBAC management
    Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default);
    Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default);
    Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default);
    Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default);
    Task DeleteUserAsync(string userId, CancellationToken ct = default);
    Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default);
    Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default);

    // Per-user personal MCP credentials
    Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default);
    Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default);
    Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default);
    Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default);
    Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default);
    Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default);
}
