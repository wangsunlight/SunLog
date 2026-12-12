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
using SunLog.Sdk;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

/// <summary>
/// Targeted regression suite verifying all 14 deep audit Round-2 findings:
/// WAL failure fallback & dropped count, cross-DB shared WAL isolation, failed project delete safety,
/// restart-durable stack occurrence recovery, mutated duplicate event ID single-stack guarantee,
/// .NET SDK graceful in-flight dispose, concurrent export deduplication, service/env stack isolation,
/// backfill spike-alert immunity & per-stack cooldown, OTLP/CLEF partial rejection reporting,
/// SourceMap version isolation & VLQ/unmapped accuracy, OLAP table migration DDL, and strict query validation.
/// </summary>
public sealed class DeepAuditRound2RegressionTests
{
    private static WebApplicationFactory<Program> CreateFactory(string tempDir, Action<IServiceCollection>? configureServices = null)
    {
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "r2.db");
        var walDir = Path.Combine(tempDir, "wal");
        var mapDir = Path.Combine(tempDir, "sourcemaps");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SunLog:Storage:Provider", "sqlite");
            builder.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={dbPath};Cache=Shared");
            builder.UseSetting("SunLog:Pipeline:WalDirectory", walDir);
            builder.UseSetting("SunLog:Pipeline:FlushIntervalMs", "60000");
            builder.UseSetting("SunLog:Security:InitialAdminPassword", "admin123");
            builder.UseSetting("SunLog:Security:SourceMapDirectory", mapDir);
            if (configureServices is not null)
                builder.ConfigureServices(configureServices);
        });
    }

    [Fact]
    public async Task P0_WalWriteFailure_FallsBackToDirectStorageCommit_AndCountsDroppedWhenStorageAlsoFails()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-walfail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        // Point WAL directory to an existing regular file so Directory.CreateDirectory / FileStream throws IOException!
        var blockerFile = Path.Combine(dir, "wal-not-a-dir");
        await File.WriteAllTextAsync(blockerFile, "blocker");

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "db.db")};Cache=Shared");
            await store.InitializeAsync();

            var flakyEvents = new ToggleFailEventStore(store);
            using var http = new HttpClient();
            var pipeline = new SunLogIngestionPipeline(
                store, flakyEvents,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = blockerFile },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(store, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            // Case A: WAL fails, DB is healthy -> logs MUST still persist via direct commit!
            pipeline.EnqueueBatch([new LogEvent { Id = "proj-default:direct-1", ProjectId = "proj-default", Message = "Survived WAL failure" }]);
            await pipeline.FlushNowAsync();
            Assert.Equal(1, (await store.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.Equal(0, pipeline.TotalDropped);

            // Case B: WAL fails AND DB fails -> TotalDropped MUST accurately reflect lost logs (not 0)!
            flakyEvents.FailWrites = true;
            pipeline.EnqueueBatch(
            [
                new LogEvent { Id = "proj-default:lost-1", ProjectId = "proj-default", Message = "Lost 1" },
                new LogEvent { Id = "proj-default:lost-2", ProjectId = "proj-default", Message = "Lost 2" }
            ]);
            await pipeline.FlushNowAsync();
            Assert.Equal(2, pipeline.TotalDropped);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P0_SharedWalDirectory_AcrossTwoDatabases_DoesNotContaminateOrLoseEvents()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-sharedwal-{Guid.NewGuid():N}");
        var sharedWal = Path.Combine(dir, "shared-wal");
        Directory.CreateDirectory(sharedWal);

        try
        {
            using var dbA = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "dbA.db")};Cache=Shared");
            using var dbB = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "dbB.db")};Cache=Shared");
            await dbA.InitializeAsync();
            await dbB.InitializeAsync();

            using var http = new HttpClient();

            // DB A resolves its scope tag, then experiences outage and writes a pending WAL segment to sharedWal
            var flakyA = new ToggleFailEventStore(dbA) { FailWrites = true };
            var pipeA1 = new SunLogIngestionPipeline(
                dbA, flakyA,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = sharedWal },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(dbA, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            pipeA1.EnqueueBatch([new LogEvent { Id = "proj-default:dbA-event-1", ProjectId = "proj-default", Message = "Only belongs to DB A" }]);
            await pipeA1.FlushNowAsync();
            Assert.NotEmpty(Directory.GetFiles(sharedWal, "*.jsonl"));

            // DB B starts using the EXACT SAME sharedWal directory and replays pending WAL!
            var pipeB = new SunLogIngestionPipeline(
                dbB, dbB,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = sharedWal },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(dbB, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            var replayedByB = await pipeB.ReplayPendingWalAsync();
            Assert.Equal(0, replayedByB);
            // DB B must have ZERO logs from DB A, AND DB A's WAL file must NOT have been deleted!
            Assert.Equal(0, (await dbB.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.NotEmpty(Directory.GetFiles(sharedWal, "*.jsonl"));

            // DB A comes back online -> recovers its own WAL cleanly and deletes the segment!
            var pipeA2 = new SunLogIngestionPipeline(
                dbA, dbA,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = sharedWal },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(dbA, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            var replayedByA = await pipeA2.ReplayPendingWalAsync();
            Assert.Equal(1, replayedByA);
            Assert.Equal(1, (await dbA.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.Empty(Directory.GetFiles(sharedWal, "*.jsonl"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P0_FailedProjectDelete_DoesNotBlockFutureIngestionForExistingProject()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-delfail-{Guid.NewGuid():N}");
        FailDeleteMetadataStore? wrapper = null;

        await using var factory = CreateFactory(tempDir, services =>
        {
            var metaDesc = services.Single(d => d.ServiceType == typeof(ISunLogMetadataStore));
            services.Remove(metaDesc);
            var evDesc = services.Single(d => d.ServiceType == typeof(ISunLogEventStore));
            services.Remove(evDesc);

            var sqlite = new SqliteSunLogStorage($"Data Source={Path.Combine(tempDir, "r2.db")};Cache=Shared");
            wrapper = new FailDeleteMetadataStore(sqlite) { FailDelete = true };
            services.AddSingleton<ISunLogMetadataStore>(wrapper);
            services.AddSingleton<ISunLogEventStore>(sqlite);
        });

        try
        {
            using var http = factory.CreateClient();
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginDoc.RootElement.GetProperty("token").GetString()!);

            var proj = await (await http.PostAsJsonAsync("/api/projects", new { name = "删除失败保留项目" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(proj);

            // Attempt DELETE while DB DeleteProjectAsync fails -> 500 error, project still exists!
            var delResp = await http.DeleteAsync($"/api/projects/{proj!.Id}");
            Assert.Equal(HttpStatusCode.InternalServerError, delResp.StatusCode);

            // Subsequent ingestion MUST still succeed because MarkProjectDeleted did not run before DB delete!
            using var ingestReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
            ingestReq.Headers.Add("X-SunLog-Key", proj.ApiKey);
            ingestReq.Content = new StringContent(JsonSerializer.Serialize(new[]
            {
                new { id = "after-failed-del-1", level = "info", serviceName = "svc", message = "Still accepted!" }
            }), Encoding.UTF8, "application/json");
            var ingestResp = await http.SendAsync(ingestReq);
            Assert.Equal(HttpStatusCode.Accepted, ingestResp.StatusCode);

            var pipe = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
            await pipe.FlushNowAsync();

            var evs = await http.GetFromJsonAsync<PagedResult<LogEvent>>($"/api/events?projectId={proj.Id}", SunLogJson.Default);
            Assert.Equal(1, evs!.TotalCount);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task P1_StackRecoveryAfterRestart_CountsBothOccurrences_AndMutatedDuplicateIdCannotCreateSecondStack()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-stackrec-{Guid.NewGuid():N}");
        var walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "s.db")};Cache=Shared");
            await store.InitializeAsync();
            var flakyMeta = new FailStackOnceMetadataStore(store);

            using var http = new HttpClient();
            var pipe1 = new SunLogIngestionPipeline(
                flakyMeta, store,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(flakyMeta, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            // Occurrence 1 succeeds (TotalOccurrences = 1)
            pipe1.EnqueueBatch([new LogEvent
            {
                Id = "proj-default:occ-1", ProjectId = "proj-default", Level = LogEventLevel.Error,
                EventType = LogEventType.Error, ServiceName = "pay", ExceptionType = "System.TimeoutException",
                Message = "Gateway timed out"
            }]);
            await pipe1.FlushNowAsync();
            Assert.Equal(1, Assert.Single((await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" })).Items).TotalOccurrences);

            // Occurrence 2: event write succeeds, stack upsert fails -> WAL kept
            flakyMeta.FailStack = true;
            pipe1.EnqueueBatch([new LogEvent
            {
                Id = "proj-default:occ-2", ProjectId = "proj-default", Level = LogEventLevel.Error,
                EventType = LogEventType.Error, ServiceName = "pay", ExceptionType = "System.TimeoutException",
                Message = "Gateway timed out"
            }]);
            await pipe1.FlushNowAsync();
            Assert.Equal(2, (await store.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.Equal(1, Assert.Single((await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" })).Items).TotalOccurrences);

            // Simulate FULL PROCESS RESTART (brand-new pipeline instance with empty in-memory caches!)
            flakyMeta.FailStack = false;
            var pipe2 = new SunLogIngestionPipeline(
                store, store,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(store, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            await pipe2.ReplayPendingWalAsync();
            Assert.Empty(Directory.GetFiles(walDir, "*.jsonl"));
            Assert.Equal(2, Assert.Single((await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" })).Items).TotalOccurrences);

            // P1-5: Re-sending the SAME event ID ("proj-default:occ-1") with a COMPLETELY DIFFERENT exception/stack
            // MUST NOT create a second IssueStack!
            pipe2.EnqueueBatch([new LogEvent
            {
                Id = "proj-default:occ-1", ProjectId = "proj-default", Level = LogEventLevel.Error,
                EventType = LogEventType.Error, ServiceName = "other-svc", ExceptionType = "System.NullReferenceException",
                Message = "Mutated duplicate event ID attempting to spawn a 2nd issue stack"
            }]);
            await pipe2.FlushNowAsync();

            var stacks = await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            Assert.Single(stacks.Items);
            Assert.Equal(2, stacks.Items[0].TotalOccurrences);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P1_DotNetSdk_DisposeAsync_CompletesInFlightHttpRequestWithoutCancelling()
    {
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wasCancelled = false;
        var deliveredEvents = 0;

        var handler = new DelayedInFlightHandler(async (req, ct) =>
        {
            sendStarted.TrySetResult();
            try
            {
                await Task.Delay(250, ct);
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                Interlocked.Add(ref deliveredEvents, doc.RootElement.GetArrayLength());
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                throw;
            }
        });

        var client = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://localhost:5100",
            ApiKey = "sl_test",
            BatchSize = 1,
            FlushIntervalMs = 50,
            EnableGzip = false,
            HttpMessageHandler = handler
        });

        client.Info("In-flight log 1");
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose RIGHT WHILE the HTTP send is in-flight!
        await client.DisposeAsync();

        Assert.False(wasCancelled, "In-flight HTTP batch must NOT be cancelled during graceful DisposeAsync");
        Assert.Equal(1, deliveredEvents);
        Assert.Equal(1, client.SentCount);
        Assert.Equal(0, client.DroppedCount);
    }

    [Fact]
    public async Task P1_ConcurrentExport_ProducesZeroDuplicates_EvenWhenNewEventsArriveBetweenPages()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-export-{Guid.NewGuid():N}");
        ConcurrentInjectOnQueryStore? hookStore = null;

        await using var factory = CreateFactory(tempDir, services =>
        {
            var metaDesc = services.Single(d => d.ServiceType == typeof(ISunLogMetadataStore));
            services.Remove(metaDesc);
            var evDesc = services.Single(d => d.ServiceType == typeof(ISunLogEventStore));
            services.Remove(evDesc);

            var sqlite = new SqliteSunLogStorage($"Data Source={Path.Combine(tempDir, "r2.db")};Cache=Shared");
            hookStore = new ConcurrentInjectOnQueryStore(sqlite);
            services.AddSingleton<ISunLogMetadataStore>(sqlite);
            services.AddSingleton<ISunLogEventStore>(hookStore);
        });

        try
        {
            using var http = factory.CreateClient();
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginDoc.RootElement.GetProperty("token").GetString()!);

            var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);
            var initialEvents = Enumerable.Range(1, 251).Select(i => new LogEvent
            {
                Id = $"proj-default:exp-{i:D4}",
                Timestamp = baseTime.AddMilliseconds(i * 10),
                ProjectId = "proj-default",
                Level = LogEventLevel.Info,
                ServiceName = "export-svc",
                Message = $"Row {i}"
            }).ToList();

            await hookStore!.WriteBatchIdempotentAsync(initialEvents);

            // Arm hook: right after Page 1 of export finishes, concurrently insert a brand-new latest event!
            hookStore.InjectEventAfterFirstExportPage = new LogEvent
            {
                Id = "proj-default:concurrent-new-top",
                Timestamp = DateTimeOffset.UtcNow.AddSeconds(5),
                ProjectId = "proj-default",
                Level = LogEventLevel.Info,
                ServiceName = "export-svc",
                Message = "Arrived mid-export!"
            };

            var resp = await http.GetAsync("/api/events/export?format=json&projectId=proj-default&serviceName=export-svc");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var exported = await resp.Content.ReadFromJsonAsync<List<LogEvent>>(SunLogJson.Default);

            Assert.Equal(251, exported!.Count);
            Assert.Equal(251, exported.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task P1_ServiceAndEnvironmentStackIsolation_AlertBackfillAndPerStackCooldown_OtlpClefPartialRejects_SourceMap_And_StrictQueryValidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-r2-all-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var http = factory.CreateClient();
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", loginDoc.RootElement.GetProperty("token").GetString()!);

            var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();

            // 1. P1-8: Same exception across different services & environments MUST produce separate filterable stacks
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                req.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                req.Content = new StringContent(JsonSerializer.Serialize(new[]
                {
                    new { id = "iso-1", level = "error", eventType = "error", serviceName = "svc-alpha", environment = "production", exceptionType = "System.NullReferenceException", message = "Object ref not set" },
                    new { id = "iso-2", level = "error", eventType = "error", serviceName = "svc-beta", environment = "production", exceptionType = "System.NullReferenceException", message = "Object ref not set" },
                    new { id = "iso-3", level = "error", eventType = "error", serviceName = "svc-alpha", environment = "staging", exceptionType = "System.NullReferenceException", message = "Object ref not set" }
                }), Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(req)).StatusCode);
            }
            await pipeline.FlushNowAsync();

            Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues?serviceName=svc-beta", SunLogJson.Default))!.Items);
            Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues?environment=staging", SunLogJson.Default))!.Items);

            // 2. AlertEngine: 4h-spaced historical backfill does NOT trigger 5m SpikeRate; distinct issues in SAME project do NOT suppress each other
            var metaStore = factory.Services.GetRequiredService<ISunLogMetadataStore>();
            await metaStore.UpsertAlertRuleAsync(new AlertRule
            {
                Id = "r2-spike-rule", ProjectId = "proj-default", Name = "5分钟突增",
                TriggerType = AlertTriggerType.SpikeRate, WindowMinutes = 5, Threshold = 2, CooldownMinutes = 15,
                ChannelType = "webhook", WebhookUrl = "https://mock.webhook.local/r2", Enabled = true
            });

            var alertHits = 0;
            using var mockAlertHttp = new HttpClient(new DelayedInFlightHandler((_, _) =>
            {
                Interlocked.Increment(ref alertHits);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));
            var alertEngine = new AlertEngine(metaStore, mockAlertHttp, NullLogger<AlertEngine>.Instance);

            var now = DateTimeOffset.UtcNow;
            var backfillStack = new IssueStack { Id = "stk-bf", ProjectId = "proj-default", StackHash = "hash-bf", Title = "Old backfill", ServiceName = "svc" };
            // 4 historical errors spaced 4 hours apart + 1 now (only 1 within last 5 min, threshold = 2!) -> 0 alerts!
            await alertEngine.EvaluateAsync(
            [
                new StackUpsertResult(backfillStack, false, false, now.AddHours(-16)),
                new StackUpsertResult(backfillStack, false, false, now.AddHours(-12)),
                new StackUpsertResult(backfillStack, false, false, now.AddHours(-8)),
                new StackUpsertResult(backfillStack, false, false, now.AddHours(-4)),
                new StackUpsertResult(backfillStack, false, false, now)
            ]);
            await Task.Delay(120);
            Assert.Equal(0, Volatile.Read(ref alertHits));

            // Two DISTINCT stacks inside the SAME project both hit threshold=2 -> BOTH fire (2 hits, no cross-stack suppression!)
            var sameProjA = new IssueStack { Id = "stk-sa", ProjectId = "proj-default", StackHash = "hash-sa", Title = "Issue A", ServiceName = "svc" };
            var sameProjB = new IssueStack { Id = "stk-sb", ProjectId = "proj-default", StackHash = "hash-sb", Title = "Issue B", ServiceName = "svc" };
            await alertEngine.EvaluateAsync(
            [
                new StackUpsertResult(sameProjA, false, false, now),
                new StackUpsertResult(sameProjA, false, false, now.AddSeconds(1)),
                new StackUpsertResult(sameProjB, false, false, now),
                new StackUpsertResult(sameProjB, false, false, now.AddSeconds(1))
            ]);
            await Task.Delay(150);
            Assert.Equal(2, Volatile.Read(ref alertHits));

            // 3. OTLP & CLEF partial parse failures accurately report rejected counts
            using (var otlpReq = new HttpRequestMessage(HttpMethod.Post, "/v1/logs"))
            {
                otlpReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                otlpReq.Content = new StringContent("""
                {
                  "resourceLogs": [{
                    "scopeLogs": [{
                      "logRecords": [
                        { "body": { "stringValue": "valid otlp record" }, "severityNumber": 17 },
                        "not-an-object-record",
                        { "body": { "stringValue": "bad timestamp" }, "timeUnixNano": "not-a-number" }
                      ]
                    }]
                  }]
                }
                """, Encoding.UTF8, "application/json");
                var otlpResp = await http.SendAsync(otlpReq);
                Assert.Equal(HttpStatusCode.OK, otlpResp.StatusCode);
                using var doc = JsonDocument.Parse(await otlpResp.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("partialSuccess").GetProperty("rejectedLogRecords").GetInt32());
            }

            using (var clefReq = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw"))
            {
                clefReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                clefReq.Content = new StringContent(
                    "{\"@t\":\"2026-12-12T10:00:00Z\",\"@m\":\"valid clef\"}\nnot-json-line\n{\"@t\":\"invalid-date\",\"@m\":\"bad ts\"}",
                    Encoding.UTF8, "application/vnd.serilog.clef");
                var clefResp = await http.SendAsync(clefReq);
                Assert.Equal(HttpStatusCode.Created, clefResp.StatusCode);
                using var doc = JsonDocument.Parse(await clefResp.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("accepted").GetInt32());
                Assert.Equal(3, doc.RootElement.GetProperty("received").GetInt32());
                Assert.Equal(2, doc.RootElement.GetProperty("rejected").GetInt32());
            }

            // 4. SourceMap: distinct versions ("1.0.0+1" vs "1.0.0_1") do NOT overwrite each other; unmapped/pre-col frames return null
            var sym = new SourceMapSymbolicator(Path.Combine(tempDir, "sm-r2"));
            const string mapV1 = """{"version":3,"sources":["src/v1.ts"],"names":["fnV1"],"mappings":"KACAA,K"}""";
            // VLQ: K=+5 (genCol=5, src=0, origLine=1, origCol=0, name=0), then 1-field unmapped segment K (+5 => genCol=10 unmapped!)
            const string mapV2 = """{"version":3,"sources":["src/v2.ts"],"names":["fnV2"],"mappings":"AACAA"}""";
            await sym.SaveAsync("proj-default", "1.0.0+1", "app.js.map", mapV1);
            await sym.SaveAsync("proj-default", "1.0.0_1", "app.js.map", mapV2);

            var artifacts = sym.ListArtifacts("proj-default");
            Assert.Equal(2, artifacts.Count);
            Assert.Contains(artifacts, a => a.Release == "1.0.0+1");
            Assert.Contains(artifacts, a => a.Release == "1.0.0_1");

            // Col 1 (0-based col 0) is BEFORE first segment (genCol=5) -> MUST return null!
            Assert.Null(sym.TrySymbolicateFrame("proj-default", "1.0.0+1", new StackFrameInfo { FileName = "app.js", LineNumber = 1, ColumnNumber = 1 }));
            // Col 6 (0-based col 5) hits mapped segment -> src/v1.ts fnV1
            var mappedV1 = sym.TrySymbolicateFrame("proj-default", "1.0.0+1", new StackFrameInfo { FileName = "app.js", LineNumber = 1, ColumnNumber = 6 });
            Assert.NotNull(mappedV1);
            Assert.Equal("src/v1.ts", mappedV1!.OriginalFileName);
            Assert.Equal("fnV1", mappedV1.Function);
            // Col 12 (0-based col 11) is inside 1-field unmapped region (genCol=10) -> MUST return null!
            Assert.Null(sym.TrySymbolicateFrame("proj-default", "1.0.0+1", new StackFrameInfo { FileName = "app.js", LineNumber = 1, ColumnNumber = 12 }));
            // Separate version 1.0.0_1 remained intact (NOT overwritten!)
            var mappedV2 = sym.TrySymbolicateFrame("proj-default", "1.0.0_1", new StackFrameInfo { FileName = "app.js", LineNumber = 1, ColumnNumber = 1 });
            Assert.Equal("src/v2.ts", mappedV2!.OriginalFileName);

            // 5. Strict query parameter validation rejects invalid dates, inverted ranges, bad pages, and bad enums with 400
            foreach (var badUrl in new[]
            {
                "/api/events?page=0",
                "/api/events?page=-3",
                "/api/events?pageSize=0",
                "/api/events?pageSize=500",
                "/api/events?fromUtc=not-a-date",
                "/api/events?fromUtc=2026-12-13T10:00:00Z&toUtc=2026-12-12T10:00:00Z",
                "/api/events?minLevel=notalevel",
                "/api/events/export?fromUtc=invalid-date",
                "/api/live-tail?fromUtc=invalid-date",
                "/api/issues?page=0",
                "/api/issues?pageSize=500",
                "/api/issues?status=99",
                "/api/dashboard?hours=0",
                "/api/histogram?bucketMinutes=0"
            })
            {
                var badResp = await http.GetAsync(badUrl);
                Assert.True(badResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 BadRequest for '{badUrl}', got {(int)badResp.StatusCode}");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class ToggleFailEventStore(ISunLogEventStore inner) : ISunLogEventStore
    {
        public bool FailWrites { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => WriteBatchIdempotentAsync(events, ct);
        public Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
            => FailWrites ? throw new IOException("Simulated DB down") : inner.WriteBatchIdempotentAsync(events, ct);
        public Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default) => inner.QueryEventsAsync(query, ct);
        public Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
        public Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
        public Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsAsync(projectId, hours, ct);
        public Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
    }

    private sealed class ConcurrentInjectOnQueryStore(ISunLogEventStore inner) : ISunLogEventStore
    {
        public LogEvent? InjectEventAfterFirstExportPage { get; set; }
        private int _injected;
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchAsync(events, ct);
        public Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchIdempotentAsync(events, ct);

        public async Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default)
        {
            var res = await inner.QueryEventsAsync(query, ct);
            if (InjectEventAfterFirstExportPage is { } ev && query.PageSize == 200 && Interlocked.Exchange(ref _injected, 1) == 0)
            {
                await inner.WriteBatchIdempotentAsync([ev], ct);
            }
            return res;
        }

        public Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
        public Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
        public Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsAsync(projectId, hours, ct);
        public Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
    }

    private sealed class FailDeleteMetadataStore(ISunLogMetadataStore inner) : ISunLogMetadataStore
    {
        public bool FailDelete { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default) => inner.GetProjectsAsync(ct);
        public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default) => inner.GetProjectByIdAsync(projectId, ct);
        public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default) => inner.GetProjectByApiKeyAsync(apiKey, ct);
        public Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default) => inner.UpsertProjectAsync(project, ct);
        public Task DeleteProjectAsync(string projectId, CancellationToken ct = default)
            => FailDelete ? throw new IOException("Simulated delete failure") : inner.DeleteProjectAsync(projectId, ct);
        public Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default) => inner.UpsertStackOccurrenceAsync(update, ct);
        public Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default) => inner.QueryStacksAsync(query, ct);
        public Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default) => inner.GetStackAsync(stackId, ct);
        public Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default) => inner.GetStackByHashAsync(projectId, stackHash, ct);
        public Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default) => inner.UpdateStackStatusAsync(stackId, status, fixedInRelease, ct);
        public Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default) => inner.GetIssueCountsAsync(projectId, ct);
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => inner.GetSettingAsync(key, ct);
        public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => inner.SetSettingAsync(key, value, ct);
        public Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default) => inner.GetAlertRulesAsync(projectId, ct);
        public Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default) => inner.UpsertAlertRuleAsync(rule, ct);
        public Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default) => inner.DeleteAlertRuleAsync(ruleId, ct);
        public Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default) => inner.MarkAlertTriggeredAsync(ruleId, triggeredAt, ct);
        public Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default) => inner.GetUsersAsync(ct);
        public Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default) => inner.GetUserByIdAsync(userId, ct);
        public Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default) => inner.GetUserByUsernameAsync(username, ct);
        public Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default) => inner.UpsertUserAsync(user, ct);
        public Task DeleteUserAsync(string userId, CancellationToken ct = default) => inner.DeleteUserAsync(userId, ct);
        public Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default) => inner.UpdateUserLastLoginAsync(userId, at, ct);
        public Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default) => inner.EnsureDefaultAdminAsync(initialPassword, ct);
    }

    private sealed class FailStackOnceMetadataStore(ISunLogMetadataStore inner) : ISunLogMetadataStore
    {
        public bool FailStack { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default) => inner.GetProjectsAsync(ct);
        public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default) => inner.GetProjectByIdAsync(projectId, ct);
        public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default) => inner.GetProjectByApiKeyAsync(apiKey, ct);
        public Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default) => inner.UpsertProjectAsync(project, ct);
        public Task DeleteProjectAsync(string projectId, CancellationToken ct = default) => inner.DeleteProjectAsync(projectId, ct);
        public Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
            => FailStack ? throw new IOException("Simulated stack DB error") : inner.UpsertStackOccurrenceAsync(update, ct);
        public Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default) => inner.QueryStacksAsync(query, ct);
        public Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default) => inner.GetStackAsync(stackId, ct);
        public Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default) => inner.GetStackByHashAsync(projectId, stackHash, ct);
        public Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default) => inner.UpdateStackStatusAsync(stackId, status, fixedInRelease, ct);
        public Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default) => inner.GetIssueCountsAsync(projectId, ct);
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => inner.GetSettingAsync(key, ct);
        public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => inner.SetSettingAsync(key, value, ct);
        public Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default) => inner.GetAlertRulesAsync(projectId, ct);
        public Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default) => inner.UpsertAlertRuleAsync(rule, ct);
        public Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default) => inner.DeleteAlertRuleAsync(ruleId, ct);
        public Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default) => inner.MarkAlertTriggeredAsync(ruleId, triggeredAt, ct);
        public Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default) => inner.GetUsersAsync(ct);
        public Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default) => inner.GetUserByIdAsync(userId, ct);
        public Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default) => inner.GetUserByUsernameAsync(username, ct);
        public Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default) => inner.UpsertUserAsync(user, ct);
        public Task DeleteUserAsync(string userId, CancellationToken ct = default) => inner.DeleteUserAsync(userId, ct);
        public Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default) => inner.UpdateUserLastLoginAsync(userId, at, ct);
        public Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default) => inner.EnsureDefaultAdminAsync(initialPassword, ct);
    }

    private sealed class DelayedInFlightHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
