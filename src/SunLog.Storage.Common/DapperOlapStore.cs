using Dapper;
using SunLog.Core.Models;

namespace SunLog.Storage.Common;

public abstract class DapperOlapStore(string providerName) : DapperEventStore(providerName)
{
    public abstract override Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default);

    // ClickHouse and Doris bulk loaders do not return per-row IDs. Check prior batches
    // before the native import. This cannot serialize concurrent writers to the same ID.
    public override async Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
    {
        if (events.Count == 0) return new(StringComparer.Ordinal);
        var rows = events.DistinctBy(e => e.Id, StringComparer.Ordinal).ToList();
        var ids = rows.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

        await using (var db = await OpenAsync(ct))
        {
            foreach (var group in rows.Chunk(200))
            {
                var filter = new SqlFilter(ProviderName == "clickhouse");
                filter.In("id", group.Select(e => e.Id));
                var existing = await db.QueryAsync<string>(Command($"SELECT DISTINCT id FROM {EventTable}{filter.Where}",
                    ct, filter.Parameters));
                ids.ExceptWith(existing);
            }
        }

        if (ids.Count != 0)
            await WriteBatchAsync(rows.Where(e => ids.Contains(e.Id)).ToList(), ct);
        return ids;
    }
}
