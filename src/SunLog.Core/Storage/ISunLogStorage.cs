using SunLog.Core.Models;

namespace SunLog.Core.Storage;

/// <summary>
/// Pluggable metadata &amp; issue-lifecycle store (SQLite, MySQL, PostgreSQL).
/// </summary>
public interface ISunLogMetadataStore
{
    string ProviderName { get; }
    Task InitializeAsync(CancellationToken ct = default);

    Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default);
    Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default);
    Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default);
    Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default);
    Task DeleteProjectAsync(string projectId, CancellationToken ct = default);

    Task<StackUpsertResult> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default);
    Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default);
    Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default);
    Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default);
    Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default);
    Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default);

    Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default);
    Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default);
    Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default);
    Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default);
}

/// <summary>
/// Pluggable high-throughput event &amp; log OLAP store (SQLite FTS5, MySQL, PostgreSQL, ClickHouse, Apache Doris).
/// </summary>
public interface ISunLogEventStore
{
    string ProviderName { get; }
    Task InitializeAsync(CancellationToken ct = default);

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
    Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default);
}
