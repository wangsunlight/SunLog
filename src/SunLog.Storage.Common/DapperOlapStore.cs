using System.Text.Json;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Storage.Common;

public sealed record OlapStackBatchMerge(
    List<IssueStack> StacksToWrite,
    List<(string EventId, string ProjectId, long CreatedAtMs)> NewStackEvents,
    List<(string StackId, string UserKey)> NewStackUsers,
    List<IssueActivity> NewActivities,
    List<StackUpsertResult?> Results
);

public abstract class DapperOlapStore(string providerName) : DapperEventStore(providerName), IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _metaGate = new(1, 1);
    private long _versionSeq;

    protected SemaphoreSlim MetaGate => _metaGate;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _writeGate.Dispose();
            _metaGate.Dispose();
        }
    }

    protected long NextMonotonicVersion()
    {
        var nowMicros = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        while (true)
        {
            var prev = Volatile.Read(ref _versionSeq);
            var next = nowMicros > prev ? nowMicros : prev + 1;
            if (Interlocked.CompareExchange(ref _versionSeq, next, prev) == prev)
                return next;
        }
    }

    public static string SerializeProjectIds(IReadOnlyCollection<string>? projectIds)
    {
        if (projectIds is null || projectIds.Count == 0) return "[]";
        var cleaned = projectIds
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return JsonSerializer.Serialize(cleaned, SunLogJson.Default);
    }

    public static List<string> DeserializeProjectIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, SunLogJson.Default) ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Merges an entire flush batch of issue stack occurrences in memory so OLAP stores (Doris / ClickHouse)
    /// write at most ONE batch per touched table instead of issuing per-event UPDATEs.
    /// </summary>
    public static OlapStackBatchMerge ComputeStackBatchMerge(
        IReadOnlyList<StackOccurrenceUpdate> updates,
        IReadOnlySet<string> alreadyClaimedEventIds,
        IReadOnlyDictionary<(string ProjectId, string StackHash), IssueStack> existingStacks,
        IReadOnlySet<(string StackId, string UserKey)> existingStackUsers)
    {
        var results = new List<StackUpsertResult?>(updates.Count);
        var claimedInBatch = new HashSet<string>(StringComparer.Ordinal);
        var newStackEvents = new List<(string EventId, string ProjectId, long CreatedAtMs)>();
        var workingStacks = new Dictionary<(string ProjectId, string StackHash), IssueStack>(existingStacks);
        var touchedKeys = new HashSet<(string ProjectId, string StackHash)>();
        var knownUsers = new HashSet<(string StackId, string UserKey)>(existingStackUsers);
        var newStackUsers = new List<(string StackId, string UserKey)>();
        var newActivities = new List<IssueActivity>();
        var resultSlots = new List<(int Index, (string ProjectId, string StackHash) Key, bool IsNew, DateTimeOffset OccurredAt)>();

        foreach (var update in updates)
        {
            if (!string.IsNullOrWhiteSpace(update.SampleEventId))
            {
                var eventId = StorageHelpers.Truncate(update.SampleEventId, 128)!;
                if (alreadyClaimedEventIds.Contains(eventId) || !claimedInBatch.Add(eventId))
                {
                    results.Add(null);
                    continue;
                }
                newStackEvents.Add((
                    eventId,
                    StorageHelpers.Truncate(update.ProjectId, 64)!,
                    update.OccurredAt.ToUnixTimeMilliseconds()));
            }

            var projectId = StorageHelpers.Truncate(update.ProjectId, 64)!;
            var stackHash = StorageHelpers.Truncate(update.StackHash, 64)!;
            var key = (projectId, stackHash);
            var userKey = string.IsNullOrWhiteSpace(update.UserId) ? null : StorageHelpers.Truncate(update.UserId, 128);
            var sampleEventId = StorageHelpers.Truncate(update.SampleEventId, 128);

            if (!workingStacks.TryGetValue(key, out var existing))
            {
                var created = new IssueStack
                {
                    ProjectId = projectId,
                    StackHash = stackHash,
                    Title = StorageHelpers.Truncate(update.Title, 500) ?? string.Empty,
                    ExceptionType = StorageHelpers.Truncate(update.ExceptionType, 250),
                    Culprit = StorageHelpers.Truncate(update.Culprit, 500) ?? string.Empty,
                    ServiceName = StorageHelpers.Truncate(update.ServiceName, 128) ?? string.Empty,
                    Environment = StorageHelpers.Truncate(update.Environment, 64) ?? "production",
                    Level = update.Level,
                    FirstSeenAt = update.OccurredAt,
                    LastSeenAt = update.OccurredAt,
                    TotalOccurrences = 1,
                    AffectedUsers = userKey is null ? 0 : 1,
                    SampleEventId = sampleEventId
                };

                workingStacks[key] = created;
                touchedKeys.Add(key);
                if (userKey is not null && knownUsers.Add((created.Id, userKey)))
                    newStackUsers.Add((created.Id, userKey));

                resultSlots.Add((results.Count, key, true, update.OccurredAt));
                results.Add(null);
                continue;
            }

            var snoozeExpired = existing.Status == IssueStatus.Ignored
                && existing.SnoozeUntil.HasValue
                && update.OccurredAt >= existing.SnoozeUntil.Value;

            var addedUser = userKey is not null && knownUsers.Add((existing.Id, userKey));
            if (addedUser)
                newStackUsers.Add((existing.Id, userKey!));

            var isNewerOrSame = update.OccurredAt >= existing.LastSeenAt;
            var isEarlier = update.OccurredAt < existing.FirstSeenAt;
            var next = existing with
            {
                Status = snoozeExpired ? IssueStatus.Open : existing.Status,
                SnoozeUntil = snoozeExpired ? null : existing.SnoozeUntil,
                FirstSeenAt = isEarlier ? update.OccurredAt : existing.FirstSeenAt,
                LastSeenAt = isNewerOrSame ? update.OccurredAt : existing.LastSeenAt,
                TotalOccurrences = existing.TotalOccurrences + 1,
                AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
                SampleEventId = isNewerOrSame ? sampleEventId : existing.SampleEventId
            };

            workingStacks[key] = next;
            touchedKeys.Add(key);

            if (snoozeExpired)
            {
                newActivities.Add(new IssueActivity
                {
                    ProjectId = next.ProjectId,
                    IssueId = next.Id,
                    ActivityType = "snooze_expired",
                    ActorName = "系统",
                    Content = "定时忽略窗口已到期，收到新异常后已自动重新开启",
                    CreatedAt = update.OccurredAt
                });
            }

            resultSlots.Add((results.Count, key, false, update.OccurredAt));
            results.Add(null);
        }

        foreach (var slot in resultSlots)
            results[slot.Index] = new StackUpsertResult(workingStacks[slot.Key], slot.IsNew, slot.OccurredAt);

        var stacksToWrite = touchedKeys.Select(k => workingStacks[k]).ToList();
        return new OlapStackBatchMerge(stacksToWrite, newStackEvents, newStackUsers, newActivities, results);
    }

    public abstract override Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default);

    // ClickHouse (ReplacingMergeTree + FINAL) and Doris (UNIQUE KEY Merge-on-Write + deterministic label)
    // deduplicate natively at storage level across concurrent writers; _writeGate serializes local batches
    // so returned newly-inserted IDs stay accurate for issue stack aggregation.
    public override async Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return new(StringComparer.Ordinal);
        var rows = events.DistinctBy(e => e.Id, StringComparer.Ordinal).ToList();
        var ids = rows.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

        await _writeGate.WaitAsync(ct);
        try
        {
            await using (var db = await OpenAsync(ct))
            {
                foreach (var group in rows.Chunk(200))
                {
                    var filter = new SqlFilter(ProviderName == "clickhouse");
                    // Scope lookup by project_id + batch timestamp range so ClickHouse & Doris prune partitions and primary keys
                    var projects = group.Select(e => e.ProjectId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (projects.Length == 1) filter.Equal("project_id", projects[0]);
                    else filter.In("project_id", projects);

                    var minMs = group.Min(e => e.Timestamp.ToUnixTimeMilliseconds());
                    var maxMs = group.Max(e => e.Timestamp.ToUnixTimeMilliseconds());
                    filter.Add($"timestamp_ms >= {filter.Bind("minMs", minMs)}");
                    filter.Add($"timestamp_ms <= {filter.Bind("maxMs", maxMs)}");
                    filter.In("id", group.Select(e => e.Id));

                    var existing = await db.QueryAsync<string>(Command($"SELECT DISTINCT id FROM {EventQuerySource}{filter.Where}",
                        ct, filter.Parameters));
                    ids.ExceptWith(existing);
                }
            }

            if (ids.Count != 0)
                await WriteBatchAsync(rows.Where(e => ids.Contains(e.Id)).ToList(), ct);
            return ids;
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
