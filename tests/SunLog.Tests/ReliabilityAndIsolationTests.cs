using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

/// <summary>
/// Regression suite proving all 8 P0/P1 reliability, security, isolation, WAL recovery,
/// idempotency, alert cooldown, and per-project retention fixes.
/// </summary>
public sealed class ReliabilityAndIsolationTests
{
    [Fact]
    public async Task WalReplay_RecoversBothEventsAndIssueStacks_AndToleratesCorruptLines()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-wal-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "wal.db");
        var walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
            await store.InitializeAsync();

            var ev1 = new LogEvent
            {
                Id = "proj-default:wal-ev-1",
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "billing-api",
                ExceptionType = "System.InvalidOperationException",
                Message = "Crash happened right after WAL write",
                StackTrace = "at Acme.Billing.InvoiceService.Issue() in D:\\src\\Invoice.cs:line 42"
            };
            var ev2 = new LogEvent
            {
                Id = "proj-default:wal-ev-2",
                ProjectId = "proj-default",
                Level = LogEventLevel.Info,
                ServiceName = "billing-api",
                Message = "Healthy info event after corrupt line"
            };

            // Simulate a crash WAL file containing 1 valid error + 1 corrupt truncated JSON line + 1 valid info
            var walFile = Path.Combine(walDir, "wal-0001-crash.jsonl");
            var content = string.Join('\n',
                JsonSerializer.Serialize(ev1, SunLogJson.Default),
                "{\"id\":\"corrupt-half-written-line",
                JsonSerializer.Serialize(ev2, SunLogJson.Default));
            await File.WriteAllTextAsync(walFile, content, Encoding.UTF8);

            using var httpClient = new HttpClient();
            var alertEngine = new AlertEngine(store, httpClient, NullLogger<AlertEngine>.Instance);
            var pipeline = new SunLogIngestionPipeline(
                store, store,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                alertEngine, NullLogger<SunLogIngestionPipeline>.Instance);

            var replayed = await pipeline.ReplayPendingWalAsync();
            Assert.Equal(2, replayed);
            Assert.False(File.Exists(walFile));

            // BOTH events AND the grouped IssueStack must be restored!
            var evRes = await store.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" });
            Assert.Equal(2, evRes.TotalCount);

            var stacks = await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            Assert.Single(stacks.Items);
            Assert.Equal("System.InvalidOperationException", stacks.Items[0].ExceptionType);
            Assert.Equal(1, stacks.Items[0].TotalOccurrences);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DuplicateRetries_AreStrictlyIdempotent_ForEventsFtsAndStackOccurrences()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-idemp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "idemp.db");

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
            await store.InitializeAsync();

            using var httpClient = new HttpClient();
            var alertEngine = new AlertEngine(store, httpClient, NullLogger<AlertEngine>.Instance);
            var pipeline = new SunLogIngestionPipeline(
                store, store,
                new SunLogPipelineOptions { EnableDiskWal = false },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                alertEngine, NullLogger<SunLogIngestionPipeline>.Instance);

            var duplicateEvent = new LogEvent
            {
                Id = "proj-default:retry-evt-001",
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "order-api",
                ExceptionType = "System.TimeoutException",
                Message = "IdempotentRetryUniqueToken timeout"
            };

            // Retry same event 3 times (including within same batch and across separate flushes)
            pipeline.EnqueueBatch([duplicateEvent, duplicateEvent]);
            await pipeline.FlushNowAsync();
            pipeline.EnqueueBatch([duplicateEvent]);
            await pipeline.FlushNowAsync();

            var evs = await store.QueryEventsAsync(new EventQuery { Search = "IdempotentRetryUniqueToken" });
            Assert.Equal(1, evs.TotalCount);

            var stacks = await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            Assert.Single(stacks.Items);
            Assert.Equal(1, stacks.Items[0].TotalOccurrences);
            Assert.True(pipeline.TotalDuplicatesSkipped >= 2);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task AlertEngine_AtomicCooldown_PreventsIntraBatchStorm()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-alert-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "alert.db");

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
            await store.InitializeAsync();

            await store.UpsertAlertRuleAsync(new AlertRule
            {
                Id = "rule-spike-1",
                ProjectId = "proj-default",
                Name = "防风暴冷却验证",
                TriggerType = AlertTriggerType.SpikeRate,
                WindowMinutes = 5,
                Threshold = 1,
                CooldownMinutes = 15,
                ChannelType = "webhook",
                WebhookUrl = "https://mock.webhook.local/alert",
                Enabled = true
            });

            var counter = new CountingWebhookHandler();
            using var httpClient = new HttpClient(counter);
            var alertEngine = new AlertEngine(store, httpClient, NullLogger<AlertEngine>.Instance);

            var stack = new IssueStack
            {
                Id = "stk-1",
                ProjectId = "proj-default",
                StackHash = "hash-storm-1",
                Title = "Storm error",
                ServiceName = "api",
                TotalOccurrences = 1
            };

            // 20 identical upserts in ONE batch must dispatch AT MOST ONCE!
            var upserts = Enumerable.Range(0, 20)
                .Select(_ => new StackUpsertResult(stack, IsNew: false, IsRegressed: false))
                .ToList();

            await alertEngine.EvaluateAsync(upserts);
            await Task.Delay(150); // Allow fire-and-forget dispatch to hit handler

            Assert.Equal(1, counter.CallCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task PerProjectRetentionPurge_HonorsEachProjectRetentionDaysIndependently()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-ret-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "ret.db");

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
            await store.InitializeAsync();

            await store.UpsertProjectAsync(new ProjectInfo { Id = "proj-short", Name = "短期项目", Slug = "short", ApiKey = "sl_short_key_1234567890123456", RetentionDays = 7 });
            await store.UpsertProjectAsync(new ProjectInfo { Id = "proj-long", Name = "长期项目", Slug = "long", ApiKey = "sl_long_key_12345678901234567", RetentionDays = 90 });

            var thirtyDaysAgo = DateTimeOffset.UtcNow.AddDays(-30);
            await store.WriteBatchIdempotentAsync(
            [
                new LogEvent { Id = "proj-short:old", ProjectId = "proj-short", Timestamp = thirtyDaysAgo, Message = "Should be purged" },
                new LogEvent { Id = "proj-long:old", ProjectId = "proj-long", Timestamp = thirtyDaysAgo, Message = "Should be kept" }
            ]);

            using var httpClient = new HttpClient();
            var alertEngine = new AlertEngine(store, httpClient, NullLogger<AlertEngine>.Instance);
            var pipeline = new SunLogIngestionPipeline(
                store, store,
                new SunLogPipelineOptions { EnableDiskWal = false },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                alertEngine, NullLogger<SunLogIngestionPipeline>.Instance);

            var deleted = await pipeline.RunRetentionPurgeNowAsync();
            Assert.Equal(1, deleted);

            var shortEvs = await store.QueryEventsAsync(new EventQuery { ProjectId = "proj-short" });
            var longEvs = await store.QueryEventsAsync(new EventQuery { ProjectId = "proj-long" });
            Assert.Equal(0, shortEvs.TotalCount);
            Assert.Equal(1, longEvs.TotalCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ProjectIsolation_PartialBatchTolerance_And_PersistedKeyRotation_WorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-iso-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("SunLog:Storage:Provider", "sqlite");
            b.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={Path.Combine(tempDir, "iso.db")};Cache=Shared");
            b.UseSetting("SunLog:Pipeline:WalDirectory", Path.Combine(tempDir, "wal"));
        });

        try
        {
            using var http = factory.CreateClient();
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
            var loginJson = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginJson.RootElement.GetProperty("token").GetString());

            // Create two isolated projects
            var pA = await (await http.PostAsJsonAsync("/api/projects", new { name = "ProjA", platform = "dotnet", retentionDays = 30 }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var pB = await (await http.PostAsJsonAsync("/api/projects", new { name = "ProjB", platform = "dotnet", retentionDays = 30 }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(pA);
            Assert.NotNull(pB);

            // 1. Batch with 1 poison malformed item + 1 valid event -> valid event survives (no whole-batch loss!)
            var mixedArray = """
            [
              { "id": "shared-001", "level": "error", "eventType": "error", "traceId": "shared-trace-99", "serviceName": "svc-a", "message": "Project A error", "exceptionType": "System.Exception" },
              { "level": 9999999999999999999999999999999 }
            ]
            """;
            using (var reqA = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                reqA.Headers.Add("X-SunLog-Key", pA!.ApiKey);
                reqA.Content = new StringContent(mixedArray, Encoding.UTF8, "application/json");
                var respA = await http.SendAsync(reqA);
                Assert.Equal(HttpStatusCode.Accepted, respA.StatusCode);
                var bodyA = await respA.Content.ReadAsStringAsync();
                Assert.Contains("\"accepted\":1", bodyA);
                Assert.Contains("\"rejected\":1", bodyA);
            }

            // 2. Submit SAME client event ID & SAME TraceId into Project B -> must NOT collide or leak into Project A!
            var payloadB = """
            [{ "id": "shared-001", "level": "error", "eventType": "error", "traceId": "shared-trace-99", "serviceName": "svc-b", "message": "Project B error", "exceptionType": "System.Exception" }]
            """;
            using (var reqB = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                reqB.Headers.Add("X-SunLog-Key", pB!.ApiKey);
                reqB.Content = new StringContent(payloadB, Encoding.UTF8, "application/json");
                var respB = await http.SendAsync(reqB);
                Assert.Equal(HttpStatusCode.Accepted, respB.StatusCode);
            }

            var pipe = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
            await pipe.FlushNowAsync();

            var issuesA = await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pA.Id}", SunLogJson.Default);
            var issuesB = await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pB.Id}", SunLogJson.Default);
            Assert.Single(issuesA!.Items);
            Assert.Single(issuesB!.Items);

            // Issue A detail traceEvents must ONLY contain Project A's event, NEVER Project B's!
            var detailAJson = await http.GetStringAsync($"/api/issues/{issuesA.Items[0].Id}");
            Assert.Contains("Project A error", detailAJson);
            Assert.DoesNotContain("Project B error", detailAJson);

            // Cross-project lookup with wrong projectId must return 404
            var crossResp = await http.GetAsync($"/api/issues/{issuesA.Items[0].Id}?projectId={pB.Id}");
            Assert.Equal(HttpStatusCode.NotFound, crossResp.StatusCode);

            // 3. Verify API key rotation actually persists to SQLite (old key rejected, new key accepted!)
            var oldKeyA = pA.ApiKey;
            var rotResp = await http.PostAsync($"/api/projects/{pA.Id}/rotate-key", null);
            var rotatedA = await rotResp.Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotEqual(oldKeyA, rotatedA!.ApiKey);

            var meta = factory.Services.GetRequiredService<ISunLogMetadataStore>();
            Assert.Null(await meta.GetProjectByApiKeyAsync(oldKeyA));
            Assert.NotNull(await meta.GetProjectByApiKeyAsync(rotatedA.ApiKey));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class CountingWebhookHandler : HttpMessageHandler
    {
        private int _count;
        public int CallCount => Volatile.Read(ref _count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
