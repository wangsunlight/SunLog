using Dapper;
using SunLog.Core.Models;

namespace SunLog.Storage.Common;

public abstract class DapperOlapStore(string providerName) : DapperEventStore(providerName), IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing) _writeGate.Dispose();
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
