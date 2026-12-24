using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

public sealed class DapperStorageTests : IAsyncLifetime, IDisposable
{
    private static readonly string[] ScopeProjects = ["A", "B", "C"];
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"sunlog-dapper-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_path};Pooling=False";
    private SqliteSunLogStorage _store = null!;

    public async Task InitializeAsync()
    {
        _store = new SqliteSunLogStorage(ConnectionString);
        await _store.InitializeAsync();
    }

    public void Dispose()
    {
        _store?.Dispose();
    }

    public Task DisposeAsync()
    {
        Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Event_RoundTripsTypedFieldsAndNestedJson()
    {
        var time = DateTimeOffset.Parse("2026-01-20T03:04:05.1234567+08:00", CultureInfo.InvariantCulture);
        var e = new LogEvent
        {
            Id = "id ' @ : 01", ProjectId = "p'1", Level = LogEventLevel.Fatal,
            Timestamp = time, EventType = LogEventType.Frontend, Release = "v3.2.0",
            ServiceName = "billing", DurationMs = 22.125, TraceId = "trace-9826", StackHash = "stack-01",
            Message = "支付超时 🚀\n'quoted'", Tags = new() { ["zone"] = "西区" },
            StackFrames = [new() { Function = "charge", LineNumber = 24, InApp = false }],
            Breadcrumbs = [new() { Timestamp = time, Message = "pay" }],
            Http = new() { Method = "POST", StatusCode = 502, Headers = new() { ["x-test"] = "test" } },
            Properties = new() { ["order"] = 9007199254740993L, ["nested"] = new { enabled = true } }
        };
        await _store.WriteBatchAsync([e]);
        var item = Assert.IsType<LogEvent>(await _store.GetEventAsync(e.Id));
        Assert.Equal(time, item.Timestamp);
        Assert.Equal(e.Level, item.Level);
        Assert.Equal(e.EventType, item.EventType);
        Assert.Equal(e.ProjectId, item.ProjectId);
        Assert.Equal(e.Release, item.Release);
        Assert.Equal(e.DurationMs, item.DurationMs);
        Assert.Equal(e.Message, item.Message);
        Assert.Equal(e.Tags["zone"], item.Tags["zone"]);
        Assert.Equal(e.StackFrames[0], Assert.Single(item.StackFrames));
        Assert.Equal(time, Assert.Single(item.Breadcrumbs).Timestamp);
        Assert.Equal("test", item.Http?.Headers?["x-test"]);
        Assert.Equal(9007199254740993L, Assert.IsType<JsonElement>(item.Properties["order"]).GetInt64());
        Assert.True(Assert.IsType<JsonElement>(item.Properties["nested"]).GetProperty("enabled").GetBoolean());
        Assert.Null(item.ExceptionType);
        Assert.Null(await _store.GetEventAsync("missing"));
        foreach (var keyword in new[] { "超时", "trace-9826" })
        {
            var page = await _store.QueryEventsAsync(new EventQuery
            {
                ProjectId = e.ProjectId, Search = keyword, EventType = e.EventType, MinLevel = LogEventLevel.Error,
                TraceId = e.TraceId, StackHash = e.StackHash, ServiceName = e.ServiceName, ExactLevel = e.Level,
                Environment = e.Environment, FromUtc = time.AddSeconds(-1), ToUtc = time.AddSeconds(1)
            });
            Assert.Equal(e.Id, Assert.Single(page.Items).Id);
        }
    }

    [Fact]
    public async Task Batch_ReturnsOnlyNewIdsAndIndexesOnlyTheFirstOccurrence()
    {
        var input = Enumerable.Range(0, 520)
            .Select(i => new LogEvent { Id = $"log-{i}", ProjectId = "A", Message = $"original {i}" }).ToList();
        await _store.WriteBatchAsync([input[0]]);
        input.Add(input[1] with { Message = "unexpected" });
        var added = await _store.WriteBatchIdempotentAsync(input);
        Assert.Equal(519, added.Count);
        Assert.DoesNotContain(input[0].Id, added);
        Assert.Empty(await _store.WriteBatchIdempotentAsync(input));
        var page = await _store.QueryEventsAsync(new EventQuery { Search = "original" });
        Assert.Equal(520, page.TotalCount);
        Assert.Empty((await _store.QueryEventsAsync(new EventQuery { Search = "unexpected" })).Items);
        Assert.Null((await _store.GetEventAsync(input[1].Id))!.Http);
        await using var db = new SqliteConnection(ConnectionString);
        await db.OpenAsync();
        Assert.Equal(520L, await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sunlog_events_fts"));
    }

    [Fact]
    public async Task FailedBatch_RollsBackBothTablesAndReleasesWriter()
    {
        var input = Enumerable.Range(0, 505)
            .Select(i => new LogEvent { Id = $"log-{i}", ProjectId = "A", Message = "searchable" }).ToList();
        await using (var db = new SqliteConnection(ConnectionString))
        {
            await db.OpenAsync();
            await db.ExecuteAsync("""
                CREATE TRIGGER interrupt_batch BEFORE INSERT ON sunlog_events WHEN NEW.id = 'log-504'
                BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
                """);
            await Assert.ThrowsAsync<SqliteException>(() => _store.WriteBatchAsync(input));
            Assert.Equal(0L, await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sunlog_events_fts"));
        }
        Assert.Equal(0L, (await _store.QueryEventsAsync(new EventQuery())).TotalCount);
        Assert.Single(await _store.WriteBatchIdempotentAsync([input[0]]));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.QueryEventsAsync(new EventQuery(), stop.Token));
    }

    [Fact]
    public async Task Metadata_RoundTripsDatesAndReplacesUserAssignments()
    {
        var time = DateTimeOffset.Parse("2026-01-20T15:04:05.7654321+08:00", CultureInfo.InvariantCulture);
        var project = new ProjectInfo { Id = "a", Name = "Test", CreatedAt = time, Slug = "team-a", RetentionDays = 14 };
        await _store.UpsertProjectAsync(project);
        Assert.Equal(project, await _store.GetProjectByApiKeyAsync(project.ApiKey));
        var user = new UserAccount
        {
            Username = "Reader", CreatedAt = time, ProjectIds = ["a", "a", "b"],
            Role = UserRole.Viewer, Enabled = false, LastLoginAt = null
        };
        await _store.UpsertUserAsync(user);
        var saved = (await _store.GetUserByUsernameAsync(" reader "))!;
        Assert.False(saved.Enabled);
        Assert.Equal(time, saved.CreatedAt);
        Assert.Null(saved.LastLoginAt);
        Assert.Equal(UserRole.Viewer, saved.Role);
        Assert.Equal(["a", "b"], saved.ProjectIds.Order());
        await _store.UpsertUserAsync(user with { ProjectIds = ["a"], Enabled = true });
        await _store.UpdateUserLastLoginAsync(user.Id, time.AddHours(2));
        var updated = Assert.Single(await _store.GetUsersAsync());
        Assert.Equal(time.AddHours(2), updated.LastLoginAt);
        Assert.Equal("a", Assert.Single(updated.ProjectIds));
        var rule = new AlertRule { ProjectId = "a", Name = "global", TriggerType = AlertTriggerType.SpikeRate, Enabled = false };
        await _store.UpsertAlertRuleAsync(rule);
        await _store.MarkAlertTriggeredAsync(rule.Id, time);
        await _store.UpsertAlertRuleAsync(rule with { Enabled = true });
        Assert.Equal(rule with { Enabled = true, LastTriggeredAt = time }, Assert.Single(await _store.GetAlertRulesAsync("a")));
        await _store.SetSettingAsync("value", "first");
        await _store.SetSettingAsync("value", "second");
        Assert.Equal("second", await _store.GetSettingAsync("value"));
        await _store.DeleteProjectAsync("a");
        Assert.Empty((await _store.GetUserByIdAsync(user.Id))!.ProjectIds);
        Assert.Empty(await _store.GetAlertRulesAsync());
    }

    [Fact]
    public async Task ProjectScope_IsAppliedBeforeCountPagingAndStatistics()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var rows = ScopeProjects.Select(project => new LogEvent
        {
            Id = project, ProjectId = project, Timestamp = now,
            Message = "payment", UserId = "shared", Level = LogEventLevel.Error
        }).ToList();
        await _store.WriteBatchAsync(rows);
        foreach (var row in rows)
            await _store.UpsertStackOccurrenceAsync(new(row.ProjectId, "hash", row.Message, null, "charge",
                "service", "production", row.Level, now, row.Id, row.UserId));

        string[] scope = ["A", "B"];
        var filter = new EventQuery { PageSize = 1, AllowedProjectIds = scope };
        var first = await _store.QueryEventsAsync(filter);
        var second = await _store.QueryEventsAsync(filter with { Page = 2 });
        Assert.Equal(2L, first.TotalCount);
        Assert.Equal("B", Assert.Single(first.Items).ProjectId);
        Assert.Equal("A", Assert.Single(second.Items).ProjectId);
        Assert.Empty((await _store.QueryEventsAsync(filter with { ProjectId = "C" })).Items);
        Assert.Empty((await _store.QueryEventsAsync(filter with { AllowedProjectIds = [] })).Items);
        var stacks = await _store.QueryStacksAsync(new StackQuery { AllowedProjectIds = scope, Search = "pay", PageSize = 1 });
        Assert.Equal(2L, stacks.TotalCount);
        Assert.Equal(2L, await _store.GetOpenIssueCountAsync(null, scope));
        Assert.Equal((2L, 2L, 1L), await _store.GetMetricsInRangeAsync(null, scope, now.AddHours(-1), now.AddHours(1)));
        var buckets = await _store.GetHistogramAsync(new HistogramQuery { AllowedProjectIds = scope });
        Assert.Equal(2L, buckets.Sum(b => b.TotalCount));
        Assert.Equal(1, await _store.PurgeOlderThanAsync(now.AddSeconds(1), "B"));
        Assert.Equal("A", Assert.Single((await _store.QueryEventsAsync(filter with { Search = "payment" })).Items).ProjectId);

        // Verify no default project is seeded on fresh init, and Fixed status stays Fixed when new occurrence arrives
        Assert.Empty(await _store.GetProjectsAsync());
        var stackA = Assert.Single((await _store.QueryStacksAsync(new StackQuery { ProjectId = "A" })).Items);
        await _store.UpdateStackStatusAsync(stackA.Id, IssueStatus.Fixed);
        var updated = await _store.UpsertStackOccurrenceAsync(new("A", "hash", "payment", null, "charge",
            "service", "production", LogEventLevel.Error, now.AddMinutes(1), "A-next", "u2"));
        Assert.False(updated!.IsNew);
        Assert.Equal(IssueStatus.Fixed, updated.Stack.Status);
        Assert.Equal(2, updated.Stack.TotalOccurrences);
    }
}
