using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Tests;

internal class DelegatingEventStore(ISunLogEventStore inner) : ISunLogEventStore
{
    public virtual string ProviderName => inner.ProviderName;
    public virtual string TargetFingerprint => inner.TargetFingerprint;
    public virtual Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
    public virtual Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
    public virtual Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchAsync(events, ct);
    public virtual Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchIdempotentAsync(events, ct);
    public virtual Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default) => inner.QueryEventsAsync(query, ct);
    public virtual Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
    public virtual Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
    public virtual Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
    public virtual Task<(long Total, long Errors, long Users)> GetMetricsInRangeAsync(string? projectId, IReadOnlyCollection<string>? allowedProjectIds, DateTimeOffset fromUtc, DateTimeOffset toUtc, string? environment = null, CancellationToken ct = default) => inner.GetMetricsInRangeAsync(projectId, allowedProjectIds, fromUtc, toUtc, environment, ct);
    public virtual Task<List<ServiceHotspotItem>> GetServiceHotspotsAsync(string? projectId, IReadOnlyCollection<string>? allowedProjectIds, DateTimeOffset fromUtc, DateTimeOffset toUtc, string? environment = null, int limit = 10, CancellationToken ct = default) => inner.GetServiceHotspotsAsync(projectId, allowedProjectIds, fromUtc, toUtc, environment, limit, ct);
    public virtual Task<List<LogEvent>> GetSurroundingEventsAsync(LogEvent anchor, int windowSeconds = 30, int halfLimit = 20, CancellationToken ct = default) => inner.GetSurroundingEventsAsync(anchor, windowSeconds, halfLimit, ct);
    public virtual Task<List<string>> GetDistinctEnvironmentsAsync(string? projectId, IReadOnlyCollection<string>? allowedProjectIds, CancellationToken ct = default) => inner.GetDistinctEnvironmentsAsync(projectId, allowedProjectIds, ct);
}
