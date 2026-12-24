using System.Text.Json;
using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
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

            // 1. Check already-claimed event IDs in sunlog_stack_events (chunked, key-pruned by project_id)
            var alreadyClaimed = new HashSet<string>(StringComparer.Ordinal);
            var candidateEvents = updates
                .Where(u => !string.IsNullOrWhiteSpace(u.SampleEventId))
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, EventId: StorageHelpers.Truncate(u.SampleEventId, 128)!))
                .Distinct()
                .ToList();

            foreach (var chunk in candidateEvents.Chunk(200))
            {
                var f = new SqlFilter();
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("event_id", chunk.Select(c => c.EventId).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<string>(Command(
                    $"SELECT DISTINCT event_id FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
                foreach (var id in found) alreadyClaimed.Add(id);
            }

            // 2. Load existing stacks for (project_id, stack_hash) pairs in this batch
            var existingStacks = new Dictionary<(string ProjectId, string StackHash), IssueStack>();
            var stackKeys = updates
                .Select(u => (ProjectId: StorageHelpers.Truncate(u.ProjectId, 64)!, StackHash: StorageHelpers.Truncate(u.StackHash, 64)!))
                .Distinct()
                .ToList();

            foreach (var chunk in stackKeys.Chunk(200))
            {
                var f = new SqlFilter();
                f.In("project_id", chunk.Select(c => c.ProjectId).Distinct(StringComparer.Ordinal));
                f.In("stack_hash", chunk.Select(c => c.StackHash).Distinct(StringComparer.Ordinal));
                var rows = await db.QueryAsync<IssueStack>(Command(
                    $"SELECT id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id FROM {Tbl("sunlog_issue_stacks")}{f.Where}",
                    ct, f.Parameters));
                foreach (var row in rows)
                    existingStacks[(row.ProjectId, row.StackHash)] = row;
            }

            // 3. Load existing (stack_id, user_key) pairs for accurate AffectedUsers counting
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
                var f = new SqlFilter();
                f.In("stack_id", chunk.Select(c => c.StackId).Distinct(StringComparer.Ordinal));
                f.In("user_key", chunk.Select(c => c.UserKey).Distinct(StringComparer.Ordinal));
                var found = await db.QueryAsync<(string StackId, string UserKey)>(Command(
                    $"SELECT stack_id, user_key FROM {Tbl("sunlog_stack_users")}{f.Where}", ct, f.Parameters));
                foreach (var pair in found) existingUsers.Add(pair);
            }

            // 4. Merge the entire batch in memory & commit at most ONE Stream Load per touched table
            var merge = ComputeStackBatchMerge(updates, alreadyClaimed, existingStacks, existingUsers);
            await PersistStackBatchMergeAsync(merge, ct);
            return merge.Results;
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task PersistStackBatchMergeAsync(OlapStackBatchMerge merge, CancellationToken ct = default)
    {
        if (merge.StacksToWrite.Count == 0 && merge.NewStackEvents.Count == 0)
            return;

        var labelSeeds = merge.NewStackEvents.Count > 0
            ? merge.NewStackEvents.Select(e => e.EventId)
            : merge.StacksToWrite.Select(s => $"{s.Id}:{s.TotalOccurrences}:{s.LastSeenAt.ToUnixTimeMilliseconds()}");
        var batchSeed = labelSeeds.ToList();

        if (merge.StacksToWrite.Count > 0)
        {
            var payload = BuildStackStreamLoadPayload(merge.StacksToWrite);
            await StreamLoadJsonAsync("sunlog_issue_stacks", payload, BuildDeterministicLabel("sunlog_stacks", batchSeed), merge.StacksToWrite.Count, ct);
        }

        if (merge.NewStackUsers.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewStackUsers.Select(u => new { stack_id = u.StackId, user_key = u.UserKey }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_stack_users", payload, BuildDeterministicLabel("sunlog_susers", batchSeed), merge.NewStackUsers.Count, ct);
        }

        if (merge.NewActivities.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewActivities.Select(a => new
                {
                    id = StorageHelpers.Truncate(a.Id, 64)!,
                    project_id = StorageHelpers.Truncate(a.ProjectId, 64)!,
                    issue_id = StorageHelpers.Truncate(a.IssueId, 64)!,
                    activity_type = StorageHelpers.Truncate(a.ActivityType, 32)!,
                    actor_user_id = StorageHelpers.Truncate(a.ActorUserId, 64),
                    actor_name = StorageHelpers.Truncate(a.ActorName, 128)!,
                    content = a.Content,
                    created_at = FormatDorisUtc(a.CreatedAt),
                    created_at_ms = a.CreatedAt.ToUnixTimeMilliseconds()
                }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_issue_activities", payload, BuildDeterministicLabel("sunlog_sacts", batchSeed), merge.NewActivities.Count, ct);
        }

        // Write sunlog_stack_events LAST so any failure above retains WAL recovery eligibility
        if (merge.NewStackEvents.Count > 0)
        {
            var payload = JsonSerializer.Serialize(
                merge.NewStackEvents.Select(e => new
                {
                    project_id = e.ProjectId,
                    event_id = e.EventId,
                    created_at_ms = e.CreatedAtMs
                }),
                StreamLoadJsonOptions);
            await StreamLoadJsonAsync("sunlog_stack_events", payload, BuildDeterministicLabel("sunlog_sevts", batchSeed), merge.NewStackEvents.Count, ct);
        }
    }

    public static string BuildStackStreamLoadPayload(IReadOnlyList<IssueStack> stacks)
    {
        var rows = stacks.Select(s => new
        {
            project_id = StorageHelpers.Truncate(s.ProjectId, 64)!,
            stack_hash = StorageHelpers.Truncate(s.StackHash, 64)!,
            id = StorageHelpers.Truncate(s.Id, 64)!,
            title = StorageHelpers.Truncate(s.Title, 512)!,
            exception_type = StorageHelpers.Truncate(s.ExceptionType, 256),
            culprit = StorageHelpers.Truncate(s.Culprit, 512)!,
            service_name = StorageHelpers.Truncate(s.ServiceName, 128)!,
            environment = StorageHelpers.Truncate(s.Environment, 64)!,
            status = (int)s.Status,
            level = (int)s.Level,
            first_seen_at = FormatDorisUtc(s.FirstSeenAt),
            last_seen_at = FormatDorisUtc(s.LastSeenAt),
            snooze_until = FormatDorisUtc(s.SnoozeUntil),
            total_occurrences = s.TotalOccurrences,
            affected_users = s.AffectedUsers,
            sample_event_id = StorageHelpers.Truncate(s.SampleEventId, 128)
        });
        return JsonSerializer.Serialize(rows, StreamLoadJsonOptions);
    }

    public async Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 200);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter();
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("service_name", query.ServiceName);
        filter.Equal("environment", query.Environment);
        if (query.Status is { } status)
            filter.Add($"status = {filter.Bind("status", (int)status)}");
        else if (query.ActiveOnly)
            filter.Add("status = 0");
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            filter.Add("(title LIKE @q OR culprit LIKE @q OR exception_type LIKE @q)");
            filter.Parameters.Add("q", $"%{EscapeLike(query.Search.Trim())}%");
        }

        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at DESC, id DESC",
            "affected_users" => "affected_users DESC, total_occurrences DESC, last_seen_at DESC, id DESC",
            "first_seen" => "first_seen_at DESC, id DESC",
            _ => "last_seen_at DESC, id DESC"
        };

        const string cols = "id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id";
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<IssueStack>(db, cols, Tbl("sunlog_issue_stacks"), filter, order, page, size, ct);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueStack>(Command(
            $"SELECT id, project_id, stack_hash, title, exception_type, culprit, service_name, environment, status, level, first_seen_at, last_seen_at, snooze_until, total_occurrences, affected_users, sample_event_id FROM {Tbl("sunlog_issue_stacks")} WHERE id = @stackId LIMIT 1",
            ct, new { stackId }));
    }

    public async Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_issue_stacks")} SET status = @status, snooze_until = @snoozeUntil WHERE id = @stackId",
            ct, new { stackId, status = (int)status, snoozeUntil = status == IssueStatus.Ignored ? FormatDorisUtc(snoozeUntil) : null }));
    }

    public async Task<long> GetOpenIssueCountAsync(
        string? projectId,
        IReadOnlyCollection<string>? allowedProjectIds = null,
        string? environment = null,
        CancellationToken ct = default)
    {
        if (allowedProjectIds is { Count: 0 }) return 0;
        var filter = new SqlFilter();
        filter.Projects(projectId, allowedProjectIds);
        filter.Equal("environment", environment);
        filter.Add("status = 0");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteScalarAsync<long>(Command($"SELECT COUNT(*) FROM {Tbl("sunlog_issue_stacks")}{filter.Where}", ct, filter.Parameters));
    }

    public async Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter();
        f.Equal("project_id", projectId);
        f.Add("created_at_ms > 0");
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_stack_events")}{f.Where}", ct, f.Parameters));
    }

    public async Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_issue_activities")} (
                id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at, created_at_ms)
            VALUES (
                @Id, @ProjectId, @IssueId, @ActivityType, @ActorUserId, @ActorName, @Content, @CreatedAt, @CreatedAtMs)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(activity.Id, 64)!,
            ProjectId = StorageHelpers.Truncate(activity.ProjectId, 64)!,
            IssueId = StorageHelpers.Truncate(activity.IssueId, 64)!,
            ActivityType = StorageHelpers.Truncate(activity.ActivityType, 32)!,
            ActorUserId = StorageHelpers.Truncate(activity.ActorUserId, 64),
            ActorName = StorageHelpers.Truncate(activity.ActorName, 128)!,
            activity.Content,
            CreatedAt = FormatDorisUtc(activity.CreatedAt),
            CreatedAtMs = activity.CreatedAt.ToUnixTimeMilliseconds()
        }));
        return activity;
    }

    public async Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM {Tbl("sunlog_issue_activities")} WHERE issue_id = @issueId ORDER BY created_at_ms ASC, id ASC LIMIT @capped",
            ct, new { issueId, capped }))).AsList();
    }

    public async Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default)
    {
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return await db.QueryFirstOrDefaultAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId LIMIT 1",
            ct, new { activityId }));
    }

    public async Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var exists = await db.ExecuteScalarAsync<long>(Command(
            $"SELECT COUNT(*) FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId", ct, new { activityId }));
        if (exists == 0) return false;
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_issue_activities")} WHERE id = @activityId", ct, new { activityId }));
        return true;
    }
}
