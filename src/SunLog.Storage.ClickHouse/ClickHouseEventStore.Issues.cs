using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    private const string StackSelectCols =
        "id, project_id, stack_hash, title, nullIf(exception_type, '') AS exception_type, culprit, service_name, environment, " +
        "status, level, first_seen_at_ms AS first_seen_at, last_seen_at_ms AS last_seen_at, nullIf(snooze_until_ms, 0) AS snooze_until, " +
        "total_occurrences, affected_users, nullIf(sample_event_id, '') AS sample_event_id";

    private static readonly string[] StackWriteCols =
    [
        "project_id", "stack_hash", "id", "title", "exception_type", "culprit", "service_name", "environment",
        "status", "level", "first_seen_at_ms", "last_seen_at_ms", "snooze_until_ms", "total_occurrences",
        "affected_users", "sample_event_id", "ver", "is_deleted"
    ];

    private static readonly string[] StackUserWriteCols = ["stack_id", "user_key"];
    private static readonly string[] StackEventWriteCols = ["project_id", "event_id", "created_at_ms"];

    private const string ActivitySelectCols =
        "id, project_id, issue_id, activity_type, nullIf(actor_user_id, '') AS actor_user_id, actor_name, content, created_at_ms AS created_at";

    private static readonly string[] ActivityWriteCols =
        ["id", "project_id", "issue_id", "activity_type", "actor_user_id", "actor_name", "content", "created_at_ms", "ver", "is_deleted"];

    private Task WriteStackRowsAsync(DbConnection db, IReadOnlyList<IssueStack> stacks, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = stacks.Select(s => new object[]
        {
            s.ProjectId, s.StackHash, s.Id, s.Title, s.ExceptionType ?? string.Empty, s.Culprit,
            s.ServiceName, s.Environment, (int)s.Status, (int)s.Level,
            s.FirstSeenAt.ToUnixTimeMilliseconds(), s.LastSeenAt.ToUnixTimeMilliseconds(),
            s.SnoozeUntil?.ToUnixTimeMilliseconds() ?? 0L,
            s.TotalOccurrences, s.AffectedUsers, s.SampleEventId ?? string.Empty,
            ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_issue_stacks", StackWriteCols, rows, ct);
    }

    public async Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
    {
        var results = await UpsertStackOccurrencesBatchAsync([update], ct);
        return results.Count > 0 ? results[0] : null;
    }

    public async Task<List<StackUpsertResult?>> UpsertStackOccurrencesBatchAsync(
        IReadOnlyList<StackOccurrenceUpdate> updates,
        CancellationToken ct = default)
    {
        if (updates.Count == 0) return [];

        await MetaGate.WaitAsync(ct);
        try
        {
            await using var db = await OpenAsync(ct);

            // 1. Check already-claimed event IDs
            var alreadyClaimed = new HashSet<string>(StringComparer.Ordinal);
            var candidateEvents = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.SampleEventId))
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, EventId: StorageHelpers.Truncate(u.SampleEventId, 128)!))
                .Distinct()
                .ToList();

            foreach (var chunk in candidateEvents.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("event_id", chunk.Select(c => c.EventId).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<string>(Command(
                    $"SELECT DISTINCT event_id FROM {TblFinal("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
                foreach (var id in found) alreadyClaimed.Add(id);
            }

            // 2. Load existing active stacks
            var existingStacks = new Dictionary<(string ProjectId, string StackHash), IssueStack>();
            var stackKeys = updates
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, StackHash: StorageHelpers.Truncate(u.StackHash, 64)!))
                .Distinct()
                .ToList();

            foreach (var chunk in stackKeys.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.Add("is_deleted = 0");
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("stack_hash", chunk.Select(c => c.StackHash).Distinct(StringComparer.Ordinal));
                var rows = await db.QueryAsync<IssueStack>(Command(
                    $"SELECT {StackSelectCols} FROM {TblFinal("sunlog_issue_stacks")}{f.Where}", ct, f.Parameters));
                foreach (var row in rows)
                    existingStacks[(row.ProjectId, row.StackHash)] = row;
            }

            // 3. Load existing (stack_id, user_key) pairs
            var existingUsers = new HashSet<(string StackId, string UserKey)>();
            var userLookupPairs = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.UserId))
                .Select(u => (
                    Key: (StorageHelpers.Truncate(u.ProjectId, 64)!, StorageHelpers.Truncate(u.StackHash, 64)!),
                    UserKey: StorageHelpers.Truncate(u.UserId, 128)!))
                .Where(x => existingStacks.ContainsKey(x.Key))
                .Select(x => (StackId: existingStacks[x.Key].Id, x.UserKey))
                .Distinct()
                .ToList();

            foreach (var chunk in userLookupPairs.Chunk(200))
            {
                var f = new SqlFilter(clickHouse: true);
                f.In("stack_id", chunk.Select(c => c.StackId).Distinct(StringComparer.Ordinal));
                f.In("user_key", chunk.Select(c => c.UserKey).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<(string StackId, string UserKey)>(Command(
                    $"SELECT DISTINCT stack_id, user_key FROM {TblFinal("sunlog_stack_users")}{f.Where}", ct, f.Parameters));
                foreach (var pair in found) existingUsers.Add(pair);
            }

            // 4. Merge in memory & write ONE BulkCopy batch per touched table
            var merge = ComputeStackBatchMerge(updates, alreadyClaimed, existingStacks, existingUsers);

            if (merge.StacksToWrite.Count > 0)
                await WriteStackRowsAsync(db, merge.StacksToWrite, isDeleted: false, ct);

            if (merge.NewStackUsers.Count > 0)
            {
                await BulkInsertAsync(db, "sunlog_stack_users", StackUserWriteCols,
                    merge.NewStackUsers.Select(u => new object[] { u.StackId, u.UserKey }).ToList(), ct);
            }

            if (merge.NewActivities.Count > 0)
                await WriteActivityRowsAsync(db, merge.NewActivities, isDeleted: false, ct);

            // Write sunlog_stack_events LAST so any failure above retains WAL recovery eligibility
            if (merge.NewStackEvents.Count > 0)
            {
                await BulkInsertAsync(db, "sunlog_stack_events", StackEventWriteCols,
                    merge.NewStackEvents.Select(e => new object[] { e.ProjectId, e.EventId, e.CreatedAtMs }).ToList(), ct);
            }

            return merge.Results;
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter(clickHouse: true);
        filter.Add("is_deleted = 0");
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("service_name", query.ServiceName);
        filter.Equal("environment", query.Environment);
        if (query.Status is { } status)
            filter.Add($"status = {filter.Bind("status", (int)status)}");
        else if (query.ActiveOnly)
            filter.Add("status = 0");
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var q = filter.Bind("q", query.Search.Trim());
            filter.Add($"(positionCaseInsensitive(title, {q}) > 0 OR positionCaseInsensitive(culprit, {q}) > 0 OR positionCaseInsensitive(exception_type, {q}) > 0)");
        }

        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at_ms DESC, id DESC",
            "affected_users" => "affected_users DESC, total_occurrences DESC, last_seen_at_ms DESC, id DESC",
            "first_seen" => "first_seen_at_ms DESC, id DESC",
            _ => "last_seen_at_ms DESC, id DESC"
        };

        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<IssueStack>(db, StackSelectCols, TblFinal("sunlog_issue_stacks"), filter, order, page, size, ct);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("stackId", stackId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueStack>(Command(
            $"SELECT {StackSelectCols} FROM {TblFinal("sunlog_issue_stacks")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var existing = await GetStackAsync(stackId, ct);
            if (existing is null) return;
            var updated = existing with
            {
                Status = status,
                SnoozeUntil = status == IssueStatus.Ignored ? snoozeUntil : null
            };
            await using var db = await OpenAsync(ct);
            await WriteStackRowsAsync(db, [updated], isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task<long> GetOpenIssueCountAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds = null,
        string? environment = null,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return 0;
        var filter = new SqlFilter(clickHouse: true);
        filter.Add("is_deleted = 0");
        filter.Projects(projectId, allowedProjectIds);
        filter.Equal("environment", environment);
        filter.Add("status = 0");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {TblFinal("sunlog_issue_stacks")}{filter.Where}", ct, filter.Parameters));
    }

    public async Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Equal("project_id", projectId);
        f.Add("created_at_ms > 0");
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_stack_events")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }

    private Task WriteActivityRowsAsync(DbConnection db, IReadOnlyList<IssueActivity> activities, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = activities.Select(a => new object[]
        {
            a.Id, a.ProjectId, a.IssueId, a.ActivityType, a.ActorUserId ?? string.Empty,
            a.ActorName, a.Content, a.CreatedAt.ToUnixTimeMilliseconds(), ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_issue_activities", ActivityWriteCols, rows, ct);
    }

    public async Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteActivityRowsAsync(db, [activity], isDeleted: false, ct);
        return activity;
    }

    public async Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"issue_id = {f.Bind("issueId", issueId)}");
        var lim = f.Bind("capped", capped);
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<IssueActivity>(Command(
            $"SELECT {ActivitySelectCols} FROM {TblFinal("sunlog_issue_activities")}{f.Where} ORDER BY created_at_ms ASC, id ASC LIMIT {lim}",
            ct, f.Parameters))).AsList();
    }

    public async Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("activityId", activityId)}");
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueActivity>(Command(
            $"SELECT {ActivitySelectCols} FROM {TblFinal("sunlog_issue_activities")}{f.Where} LIMIT 1", ct, f.Parameters));
    }

    public async Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default)
    {
        var existing = await GetIssueActivityByIdAsync(activityId, ct);
        if (existing is null) return false;
        await using var db = await OpenAsync(ct);
        await WriteActivityRowsAsync(db, [existing], isDeleted: true, ct);
        return true;
    }
}
