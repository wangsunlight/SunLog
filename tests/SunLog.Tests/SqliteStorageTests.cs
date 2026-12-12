using SunLog.Core.Models;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

public sealed class SqliteStorageTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"sunlog-test-{Guid.NewGuid():N}.db");
    private readonly SqliteSunLogStorage _store;

    public SqliteStorageTests()
    {
        _store = new SqliteSunLogStorage($"Data Source={_dbPath};Cache=Shared");
    }

    public void Dispose()
    {
        _store.Dispose();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal"); } catch { }
        try { if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm"); } catch { }
    }

    [Fact]
    public async Task Initialize_SeedsDefaultProjectAndSupportsFullLifecycle()
    {
        await _store.InitializeAsync();

        var projects = await _store.GetProjectsAsync();
        Assert.Contains(projects, p => p.Id == "proj-default" && p.ApiKey == "sl_demo_default_key_sunlog");

        var now = DateTimeOffset.UtcNow;
        var traceId = "trace-sqlite-001";
        await _store.WriteBatchAsync(
        [
            new LogEvent
            {
                Id = "ev1",
                Timestamp = now.AddMinutes(-5),
                ProjectId = "proj-default",
                Level = LogEventLevel.Info,
                ServiceName = "order-api",
                TraceId = traceId,
                Message = "Order checkout started successfully"
            },
            new LogEvent
            {
                Id = "ev2",
                Timestamp = now.AddMinutes(-2),
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "payment-api",
                StackHash = "hash_timeout_001",
                TraceId = traceId,
                UserId = "u-100",
                Message = "Payment gateway timeout exceeded 3000ms"
            }
        ]);

        // Full-text search via FTS5
        var ftsRes = await _store.QueryEventsAsync(new EventQuery { Search = "timeout" });
        Assert.Equal(1, ftsRes.TotalCount);
        Assert.Equal("ev2", ftsRes.Items[0].Id);

        // Trace correlation
        var traceRes = await _store.QueryEventsAsync(new EventQuery { TraceId = traceId });
        Assert.Equal(2, traceRes.TotalCount);

        // Issue upsert + Fixed -> Regression lifecycle
        var up1 = await _store.UpsertStackOccurrenceAsync(new StackOccurrenceUpdate(
            "proj-default", "hash_timeout_001", "TimeoutException: gateway timeout",
            "System.TimeoutException", "Gateway.ChargeAsync", "payment-api", "production",
            LogEventLevel.Error, "1.0.0", now.AddMinutes(-2), "ev2", "u-100"));
        Assert.NotNull(up1);
        Assert.True(up1!.IsNew);
        Assert.False(up1.IsRegressed);

        await _store.UpdateStackStatusAsync(up1.Stack.Id, IssueStatus.Fixed, "1.0.1");

        var up2 = await _store.UpsertStackOccurrenceAsync(new StackOccurrenceUpdate(
            "proj-default", "hash_timeout_001", "TimeoutException: gateway timeout",
            "System.TimeoutException", "Gateway.ChargeAsync", "payment-api", "production",
            LogEventLevel.Error, "1.0.2", now, "ev3", "u-101"));
        Assert.NotNull(up2);
        Assert.False(up2!.IsNew);
        Assert.True(up2.IsRegressed);
        Assert.Equal(IssueStatus.Regressed, up2.Stack.Status);
        Assert.Equal(2, up2.Stack.TotalOccurrences);

        // Histogram + metrics + purge
        var metrics = await _store.GetRecentMetricsAsync("proj-default", 24);
        Assert.Equal(2, metrics.Total24h);
        Assert.Equal(1, metrics.Errors24h);

        var hist = await _store.GetHistogramAsync(new HistogramQuery { ProjectId = "proj-default", FromUtc = now.AddHours(-2), ToUtc = now, BucketMinutes = 60 });
        Assert.NotEmpty(hist);

        var deleted = await _store.PurgeOlderThanAsync(now.AddMinutes(-3));
        Assert.Equal(1, deleted);
    }
}
