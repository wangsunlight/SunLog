using SunLog.Core.Models;

namespace SunLog.Core.Storage;

/// <summary>
/// Pluggable high-throughput event &amp; log OLAP store (SQLite FTS5, MySQL, PostgreSQL, ClickHouse, Apache Doris).
/// </summary>
public interface ISunLogEventStore
{
    string ProviderName { get; }
    /// <summary>Stable non-secret fingerprint of the underlying event storage target (used to isolate WAL segments).</summary>
    string TargetFingerprint => ProviderName;
    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> PingAsync(CancellationToken ct = default);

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
    Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default);

    Task<(long Total, long Errors, long Users)> GetMetricsInRangeAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? environment = null,
        CancellationToken ct = default);

    Task<List<ServiceHotspotItem>> GetServiceHotspotsAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? environment = null,
        int limit = 10,
        CancellationToken ct = default);

    Task<List<LogEvent>> GetSurroundingEventsAsync(
        LogEvent anchor,
        int windowSeconds = 30,
        int halfLimit = 20,
        CancellationToken ct = default);

    Task<List<string>> GetDistinctEnvironmentsAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds,
        CancellationToken ct = default);
}
