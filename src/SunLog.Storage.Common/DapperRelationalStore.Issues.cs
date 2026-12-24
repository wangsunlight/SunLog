using System.Data.Common;
using Dapper;
using SunLog.Core.Models;

namespace SunLog.Storage.Common;

public abstract partial class DapperRelationalStore
{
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
            var op = ProviderName == "postgres" ? "ILIKE" : "LIKE";
            var esc = StorageHelpers.LikeEscapeLiteral(ProviderName);
            filter.Add($"(title {op} @q ESCAPE '{esc}' OR culprit {op} @q ESCAPE '{esc}' OR exception_type {op} @q ESCAPE '{esc}')");
            filter.Parameters.Add("q", $"%{EscapeLike(query.Search.Trim())}%");
        }
        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at DESC, id DESC",
            "affected_users" => "affected_users DESC, total_occurrences DESC, last_seen_at DESC, id DESC",
            "first_seen" => "first_seen_at DESC, id DESC",
            _ => "last_seen_at DESC, id DESC"
        };
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<IssueStack>(db, "*", "sunlog_issue_stacks", filter, order, page, size, ct);
    }

    public async Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<IssueStack>(Command(
            "SELECT * FROM sunlog_issue_stacks WHERE id = @stackId", ct, new { stackId }));
    }

    private Task<IssueStack?> FindStackAsync(DbConnection db, DbTransaction? tx, string projectId, string stackHash, CancellationToken ct)
    {
        var lockRow = tx is not null && ProviderName != "sqlite" ? " FOR UPDATE" : "";
        return db.QuerySingleOrDefaultAsync<IssueStack>(Command(
            "SELECT * FROM sunlog_issue_stacks WHERE project_id = @projectId AND stack_hash = @stackHash" + lockRow,
            ct, new { projectId, stackHash }, tx));
    }

    public Task UpdateStackStatusAsync(
        string stackId,
        IssueStatus status,
        DateTimeOffset? snoozeUntil = null,
        CancellationToken ct = default)
        => ExecuteWriteAsync("""
            UPDATE sunlog_issue_stacks
            SET status = @status,
                snooze_until = @snoozeUntil
            WHERE id = @stackId
            """, new { stackId, status, snoozeUntil = status == IssueStatus.Ignored ? Time(snoozeUntil) : null }, ct);

    public Task<IssueActivity> AddIssueActivityAsync(IssueActivity activity, CancellationToken ct = default)
        => WriteAsync(async db =>
        {
            await InsertIssueActivityInternalAsync(db, null, activity, ct);
            return activity;
        }, ct);

    private Task<int> InsertIssueActivityInternalAsync(DbConnection db, DbTransaction? tx, IssueActivity activity, CancellationToken ct)
        => db.ExecuteAsync(Command("""
            INSERT INTO sunlog_issue_activities (
                id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at, created_at_ms)
            VALUES (
                @Id, @ProjectId, @IssueId, @ActivityType, @ActorUserId, @ActorName, @Content, @CreatedAt, @CreatedAtMs)
            """, ct, new
            {
                activity.Id,
                activity.ProjectId,
                activity.IssueId,
                ActivityType = Limit(activity.ActivityType, 32),
                activity.ActorUserId,
                ActorName = Limit(activity.ActorName, 128),
                activity.Content,
                CreatedAt = Time(activity.CreatedAt),
                CreatedAtMs = activity.CreatedAt.ToUnixTimeMilliseconds()
            }, tx));

    public async Task<List<IssueActivity>> GetIssueActivitiesAsync(string issueId, int limit = 100, CancellationToken ct = default)
    {
        var capped = Math.Clamp(limit, 1, 200);
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return (await db.QueryAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM sunlog_issue_activities WHERE issue_id = @issueId ORDER BY created_at_ms ASC, id ASC LIMIT @capped",
            ct, new { issueId, capped }))).AsList();
    }

    public async Task<IssueActivity?> GetIssueActivityByIdAsync(string activityId, CancellationToken ct = default)
    {
        const string cols = "id, project_id, issue_id, activity_type, actor_user_id, actor_name, content, created_at";
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<IssueActivity>(Command(
            $"SELECT {cols} FROM sunlog_issue_activities WHERE id = @activityId", ct, new { activityId }));
    }

    public Task<bool> DeleteIssueActivityAsync(string activityId, CancellationToken ct = default)
        => WriteAsync(async db => await db.ExecuteAsync(Command(
            "DELETE FROM sunlog_issue_activities WHERE id = @activityId", ct, new { activityId })) > 0, ct);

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
        return await db.ExecuteScalarAsync<long>(Command($"SELECT COUNT(*) FROM sunlog_issue_stacks{filter.Where}", ct, filter.Parameters));
    }

    public Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
        => InTransactionAsync<StackUpsertResult?>(async (db, tx) =>
        {
            if (!string.IsNullOrWhiteSpace(update.SampleEventId))
            {
                const string cols = "INTO sunlog_stack_events (event_id, project_id, created_at_ms) VALUES (@eventId, @projectId, @createdAtMs)";
                var claimSql = ProviderName == "mysql"
                    ? "INSERT IGNORE " + cols
                    : "INSERT " + cols + " ON CONFLICT DO NOTHING";
                var claimed = await db.ExecuteAsync(Command(claimSql, ct, new
                {
                    eventId = Limit(update.SampleEventId, 128),
                    projectId = Limit(update.ProjectId, 64),
                    createdAtMs = update.OccurredAt.ToUnixTimeMilliseconds()
                }, tx));
                if (claimed == 0)
                    return null;
            }

            return await UpsertStackCoreAsync(db, tx, update, ct);
        }, ct);

    private async Task<StackUpsertResult> UpsertStackCoreAsync(DbConnection db, DbTransaction tx, StackOccurrenceUpdate update, CancellationToken ct)
    {
        var existing = await FindStackAsync(db, tx, update.ProjectId, update.StackHash, ct);
        if (existing is null)
        {
            var created = new IssueStack
            {
                ProjectId = update.ProjectId, StackHash = update.StackHash,
                Title = update.Title, ExceptionType = update.ExceptionType, Culprit = update.Culprit,
                ServiceName = update.ServiceName, Environment = update.Environment, Level = update.Level,
                FirstSeenAt = update.OccurredAt, LastSeenAt = update.OccurredAt,
                SampleEventId = update.SampleEventId, AffectedUsers = string.IsNullOrWhiteSpace(update.UserId) ? 0 : 1
            };
            if (await TryInsertStackAsync(db, tx, created, ct))
            {
                if (!string.IsNullOrWhiteSpace(update.UserId))
                    await RecordUserAsync(db, tx, created.Id, update.UserId, ct);
                return new StackUpsertResult(created, true, update.OccurredAt);
            }

            // Concurrent writer created the same (project_id, stack_hash) first: lock and update it cleanly
            existing = await FindStackAsync(db, tx, update.ProjectId, update.StackHash, ct)
                ?? throw new InvalidOperationException($"Concurrent issue stack disappeared for {update.ProjectId}/{update.StackHash}");
        }

        var snoozeExpired = existing.Status == IssueStatus.Ignored
            && existing.SnoozeUntil.HasValue
            && update.OccurredAt >= existing.SnoozeUntil.Value;

        var addedUser = !string.IsNullOrWhiteSpace(update.UserId) &&
            await RecordUserAsync(db, tx, existing.Id, update.UserId, ct);
        var isNewerOrSameEvent = update.OccurredAt >= existing.LastSeenAt;
        var isEarlierEvent = update.OccurredAt < existing.FirstSeenAt;
        var nextStatus = snoozeExpired ? IssueStatus.Open : existing.Status;
        var next = existing with
        {
            Status = nextStatus,
            SnoozeUntil = snoozeExpired ? null : existing.SnoozeUntil,
            FirstSeenAt = isEarlierEvent ? update.OccurredAt : existing.FirstSeenAt,
            LastSeenAt = isNewerOrSameEvent ? update.OccurredAt : existing.LastSeenAt,
            TotalOccurrences = existing.TotalOccurrences + 1,
            AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
            SampleEventId = isNewerOrSameEvent ? update.SampleEventId : existing.SampleEventId
        };
        await db.ExecuteAsync(Command("""
            UPDATE sunlog_issue_stacks
            SET status = @Status,
                snooze_until = @snoozeUntil,
                first_seen_at = @firstSeen,
                last_seen_at = @lastSeen,
                total_occurrences = @TotalOccurrences,
                affected_users = @AffectedUsers,
                sample_event_id = @SampleEventId
            WHERE id = @Id
            """, ct, new
            {
                next.Id, next.Status, snoozeUntil = Time(next.SnoozeUntil),
                firstSeen = Time(next.FirstSeenAt), lastSeen = Time(next.LastSeenAt),
                next.TotalOccurrences, next.AffectedUsers, next.SampleEventId
            }, tx));

        if (snoozeExpired)
        {
            await InsertIssueActivityInternalAsync(db, tx, new IssueActivity
            {
                ProjectId = next.ProjectId,
                IssueId = next.Id,
                ActivityType = "snooze_expired",
                ActorName = "系统",
                Content = "定时忽略窗口已到期，收到新异常后已自动重新开启",
                CreatedAt = update.OccurredAt
            }, ct);
        }

        return new StackUpsertResult(next, false, update.OccurredAt);
    }

    private string? Limit(string? value, int max)
        => ProviderName == "mysql" ? StorageHelpers.Truncate(value, max) : value;

    private async Task<bool> TryInsertStackAsync(DbConnection db, DbTransaction tx, IssueStack issue, CancellationToken ct)
    {
        var prefix = ProviderName == "mysql" ? "INSERT IGNORE INTO" : "INSERT INTO";
        var suffix = ProviderName == "mysql" ? "" : " ON CONFLICT (project_id, stack_hash) DO NOTHING";
        var affected = await db.ExecuteAsync(Command($"""
            {prefix} sunlog_issue_stacks (id, project_id, stack_hash, title, exception_type, culprit,
                service_name, environment, status, level, first_seen_at, last_seen_at,
                total_occurrences, affected_users, sample_event_id)
            VALUES (@Id, @ProjectId, @StackHash, @title, @exceptionType, @culprit, @serviceName, @environment,
                @Status, @Level, @seen, @seen, 1, @AffectedUsers, @SampleEventId){suffix}
            """, ct, new
            {
                issue.Id, issue.ProjectId, issue.StackHash, title = Limit(issue.Title, 500),
                exceptionType = Limit(issue.ExceptionType, 250), culprit = Limit(issue.Culprit, 500),
                serviceName = Limit(issue.ServiceName, 128), environment = Limit(issue.Environment, 64),
                issue.Status, issue.Level, seen = Time(issue.FirstSeenAt),
                issue.AffectedUsers, issue.SampleEventId
            }, tx));
        return affected > 0;
    }

    private async Task<bool> RecordUserAsync(DbConnection db, DbTransaction tx, string stackId, string userKey, CancellationToken ct)
    {
        const string insert = "INTO sunlog_stack_users (stack_id, user_key) VALUES (@stackId, @userKey)";
        var sql = ProviderName == "mysql" ? "INSERT IGNORE " + insert : "INSERT " + insert + " ON CONFLICT DO NOTHING";
        return await db.ExecuteAsync(Command(sql, ct, new { stackId, userKey = Limit(userKey, 128) }, tx)) > 0;
    }
}
