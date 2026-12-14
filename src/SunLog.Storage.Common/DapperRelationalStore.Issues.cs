using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Stacking;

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
            filter.Add("status IN (0, 3)");
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var op = ProviderName == "postgres" ? "ILIKE" : "LIKE";
            var esc = ProviderName == "mysql" ? "\\\\" : "\\";
            filter.Add($"(title {op} @q ESCAPE '{esc}' OR culprit {op} @q ESCAPE '{esc}' OR exception_type {op} @q ESCAPE '{esc}')");
            filter.Parameters.Add("q", $"%{EscapeLike(query.Search.Trim())}%");
        }
        var order = query.SortBy switch
        {
            "occurrences" => "total_occurrences DESC, last_seen_at DESC, id DESC",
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

    public async Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await FindStackAsync(db, null, projectId, stackHash, ct);
    }

    private Task<IssueStack?> FindStackAsync(DbConnection db, DbTransaction? tx, string projectId, string stackHash, CancellationToken ct)
    {
        var lockRow = tx is not null && ProviderName != "sqlite" ? " FOR UPDATE" : "";
        return db.QuerySingleOrDefaultAsync<IssueStack>(Command(
            "SELECT * FROM sunlog_issue_stacks WHERE project_id = @projectId AND stack_hash = @stackHash" + lockRow,
            ct, new { projectId, stackHash }, tx));
    }

    public Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default)
    {
        if (status == IssueStatus.Fixed)
        {
            var normalized = string.IsNullOrWhiteSpace(fixedInRelease) ? null : Limit(fixedInRelease.Trim(), 64);
            return ExecuteWriteAsync("""
                UPDATE sunlog_issue_stacks
                SET status = @status, fixed_in_release = COALESCE(@fixedInRelease, last_release)
                WHERE id = @stackId
                """, new { stackId, status, fixedInRelease = normalized }, ct);
        }

        return ExecuteWriteAsync("""
            UPDATE sunlog_issue_stacks
            SET status = @status, fixed_in_release = NULL
            WHERE id = @stackId
            """, new { stackId, status }, ct);
    }

    public Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default)
        => CountsAsync(projectId, null, ct);

    public Task<(long OpenCount, long RegressedCount)> GetIssueCountsForProjectsAsync(
        IReadOnlyCollection<string> projectIds, CancellationToken ct = default)
        => CountsAsync(null, projectIds, ct);

    private async Task<(long, long)> CountsAsync(string? projectId, IReadOnlyCollection<string>? scope, CancellationToken ct)
    {
        if (scope is { Count: 0 }) return default;
        var filter = new SqlFilter();
        filter.Projects(projectId, scope);
        var sql = $"""
            SELECT COALESCE(SUM(CASE WHEN status IN (0, 3) THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN status = 3 THEN 1 ELSE 0 END), 0)
            FROM sunlog_issue_stacks{filter.Where}
            """;
        await using var db = await OpenAsync(ct);
        return await db.QuerySingleAsync<(long, long)>(Command(sql, ct, filter.Parameters));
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
                FirstRelease = update.Release, LastRelease = update.Release,
                SampleEventId = update.SampleEventId, AffectedUsers = string.IsNullOrWhiteSpace(update.UserId) ? 0 : 1
            };
            if (await TryInsertStackAsync(db, tx, created, ct))
            {
                if (!string.IsNullOrWhiteSpace(update.UserId))
                    await RecordUserAsync(db, tx, created.Id, update.UserId, ct);
                return new StackUpsertResult(created, true, false, update.OccurredAt);
            }

            // Concurrent writer created the same (project_id, stack_hash) first: lock and update it cleanly
            existing = await FindStackAsync(db, tx, update.ProjectId, update.StackHash, ct)
                ?? throw new InvalidOperationException($"Concurrent issue stack disappeared for {update.ProjectId}/{update.StackHash}");
        }

        var regressed = existing.Status == IssueStatus.Fixed
            && ReleaseVersionComparer.ShouldTriggerRegression(
                existing.FixedInRelease, update.Release, existing.LastSeenAt, update.OccurredAt);
        var addedUser = !string.IsNullOrWhiteSpace(update.UserId) &&
            await RecordUserAsync(db, tx, existing.Id, update.UserId, ct);
        var isNewerOrSameEvent = update.OccurredAt >= existing.LastSeenAt;
        var isEarlierEvent = update.OccurredAt < existing.FirstSeenAt;
        var next = existing with
        {
            Status = regressed ? IssueStatus.Regressed : existing.Status,
            FirstSeenAt = isEarlierEvent ? update.OccurredAt : existing.FirstSeenAt,
            FirstRelease = isEarlierEvent ? (Limit(update.Release, 64) ?? update.Release) : existing.FirstRelease,
            LastSeenAt = isNewerOrSameEvent ? update.OccurredAt : existing.LastSeenAt,
            LastRelease = isNewerOrSameEvent ? (Limit(update.Release, 64) ?? update.Release) : existing.LastRelease,
            TotalOccurrences = existing.TotalOccurrences + 1,
            AffectedUsers = existing.AffectedUsers + (addedUser ? 1 : 0),
            SampleEventId = isNewerOrSameEvent ? update.SampleEventId : existing.SampleEventId
        };
        await db.ExecuteAsync(Command("""
            UPDATE sunlog_issue_stacks
            SET status = @Status,
                first_seen_at = @firstSeen,
                first_release = @FirstRelease,
                last_seen_at = @lastSeen,
                last_release = @LastRelease,
                total_occurrences = @TotalOccurrences,
                affected_users = @AffectedUsers,
                sample_event_id = @SampleEventId
            WHERE id = @Id
            """, ct, new
            {
                next.Id, next.Status, firstSeen = Time(next.FirstSeenAt), next.FirstRelease,
                lastSeen = Time(next.LastSeenAt), next.LastRelease, next.TotalOccurrences,
                next.AffectedUsers, next.SampleEventId
            }, tx));
        return new StackUpsertResult(next, false, regressed, update.OccurredAt);
    }

    private string? Limit(string? value, int max)
        => ProviderName == "mysql" && value?.Length > max ? value[..max] : value;

    private async Task<bool> TryInsertStackAsync(DbConnection db, DbTransaction tx, IssueStack issue, CancellationToken ct)
    {
        var prefix = ProviderName == "mysql" ? "INSERT IGNORE INTO" : "INSERT INTO";
        var suffix = ProviderName == "mysql" ? "" : " ON CONFLICT (project_id, stack_hash) DO NOTHING";
        var affected = await db.ExecuteAsync(Command($"""
            {prefix} sunlog_issue_stacks (id, project_id, stack_hash, title, exception_type, culprit,
                service_name, environment, status, level, first_seen_at, last_seen_at, first_release, last_release,
                total_occurrences, affected_users, sample_event_id)
            VALUES (@Id, @ProjectId, @StackHash, @title, @exceptionType, @culprit, @serviceName, @environment,
                @Status, @Level, @seen, @seen, @firstRelease, @lastRelease, 1, @AffectedUsers, @SampleEventId){suffix}
            """, ct, new
            {
                issue.Id, issue.ProjectId, issue.StackHash, title = Limit(issue.Title, 500),
                exceptionType = Limit(issue.ExceptionType, 250), culprit = Limit(issue.Culprit, 500),
                serviceName = Limit(issue.ServiceName, 128), environment = Limit(issue.Environment, 64),
                issue.Status, issue.Level, seen = Time(issue.FirstSeenAt),
                firstRelease = Limit(issue.FirstRelease, 64), lastRelease = Limit(issue.LastRelease, 64),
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
