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
/// Exhaustive regression tests reproducing and verifying EVERY P0/P1 and Dapper storage issue
/// reported in the production audit checklist.
/// </summary>
public sealed class AuditImageRegressionTests
{
    private static WebApplicationFactory<Program> CreateFactory(string tempDir, Action<IServiceCollection>? configureServices = null)
    {
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "audit-img.db");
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
    public async Task P0_PartialDatabaseWriteFailure_RetainsWalAndRecoversRemainingEvent()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-p0-partial-{Guid.NewGuid():N}");
        var walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);

        try
        {
            using var inner = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "partial.db")};Cache=Shared");
            await inner.InitializeAsync();
            var flakyEvents = new PartialFailingEventStore(inner) { FailingEventId = "proj-default:partial-2" };

            using var http = new HttpClient();
            var pipeline = new SunLogIngestionPipeline(
                inner, flakyEvents,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(inner, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            pipeline.EnqueueBatch(
            [
                new LogEvent { Id = "proj-default:partial-1", ProjectId = "proj-default", Message = "Event 1 succeeds" },
                new LogEvent { Id = "proj-default:partial-2", ProjectId = "proj-default", Message = "Event 2 transiently fails" }
            ]);
            await pipeline.FlushNowAsync();

            // Event 1 saved, Event 2 failed -> WAL MUST still exist on disk!
            var afterPartial = await inner.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" });
            Assert.Equal(1, afterPartial.TotalCount);
            Assert.NotEmpty(Directory.GetFiles(walDir, "*.jsonl"));

            // Storage recovers -> WAL replay inserts Event 2 and cleans WAL with zero duplicates!
            flakyEvents.FailingEventId = null;
            var replayed = await pipeline.ReplayPendingWalAsync();
            Assert.Equal(1, replayed);
            Assert.Empty(Directory.GetFiles(walDir, "*.jsonl"));

            var afterRecovery = await inner.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" });
            Assert.Equal(2, afterRecovery.TotalCount);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P1_StackUpsertFailure_RetainsWalAndRecoversIssueOnRetryOrReIngest()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-p1-stackfail-{Guid.NewGuid():N}");
        var walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);

        try
        {
            using var inner = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "stack.db")};Cache=Shared");
            await inner.InitializeAsync();
            var flakyMeta = new StackFailingMetadataStore(inner) { FailStackUpsert = true };

            using var http = new HttpClient();
            var pipeline = new SunLogIngestionPipeline(
                flakyMeta, inner,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                new AlertEngine(flakyMeta, http, NullLogger<AlertEngine>.Instance),
                NullLogger<SunLogIngestionPipeline>.Instance);

            var errEv = new LogEvent
            {
                Id = "proj-default:stack-fail-1",
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "checkout-api",
                ExceptionType = "System.InvalidOperationException",
                Message = "Stack upsert temporarily failed"
            };

            pipeline.EnqueueBatch([errEv]);
            await pipeline.FlushNowAsync();

            // Event row exists, issue stack failed -> WAL retained & stack missing
            Assert.Equal(1, (await inner.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.Empty((await inner.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" })).Items);
            Assert.NotEmpty(Directory.GetFiles(walDir, "*.jsonl"));

            // Metadata recovers -> re-ingesting same event recovers the missing issue stack without duplicating event!
            flakyMeta.FailStackUpsert = false;
            pipeline.EnqueueBatch([errEv]);
            await pipeline.FlushNowAsync();

            Assert.Equal(1, (await inner.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            var stacks = await inner.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            var recovered = Assert.Single(stacks.Items);
            Assert.Equal(1, recovered.TotalOccurrences);

            // Replaying pending WAL does not double-count the already recovered issue stack and deletes WAL
            await pipeline.ReplayPendingWalAsync();
            Assert.Empty(Directory.GetFiles(walDir, "*.jsonl"));
            var stacksAfterWal = await inner.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            Assert.Equal(1, Assert.Single(stacksAfterWal.Items).TotalOccurrences);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P0_DotNetSdk_UnserializableProperty_DoesNotDropHealthyBatch_AndTracksDroppedAccurately()
    {
        var capturedBatches = new List<string>();
        var handler = new CaptureHttpHandler(body => capturedBatches.Add(body));

        await using var client = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://localhost:5100",
            ApiKey = "sl_test",
            BatchSize = 10,
            FlushIntervalMs = 60_000,
            EnableGzip = false,
            HttpMessageHandler = handler
        });

        var circular = new CircularProp { Name = "cycle" };
        circular.Self = circular;

        client.Info("Healthy log 1");
        client.Info("Log with circular + throwing prop", new Dictionary<string, object?>
        {
            ["cycle"] = circular,
            ["boom"] = new ThrowingObject()
        });
        client.Info("Healthy log 3");

        await client.FlushAsync();

        // All 3 logs survive (bad properties safely downgraded instead of losing all 3 logs!)
        Assert.Equal(3, client.SentCount);
        Assert.Equal(0, client.DroppedCount);
        Assert.Single(capturedBatches);
        Assert.Contains("Healthy log 1", capturedBatches[0]);
        Assert.Contains("Healthy log 3", capturedBatches[0]);
        Assert.Contains("[Unserializable:ThrowingObject]", capturedBatches[0]);
    }

    [Fact]
    public async Task P1_GlobalSpikeAlertRule_DoesNotSuppressOtherProject_WhenFirstProjectTriggers()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-p1-alert-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "alert.db")};Cache=Shared");
            await store.InitializeAsync();

            await store.UpsertAlertRuleAsync(new AlertRule
            {
                Id = "rule-global-spike",
                ProjectId = "*",
                Name = "全局突增规则",
                TriggerType = AlertTriggerType.SpikeRate,
                WindowMinutes = 5,
                Threshold = 1,
                CooldownMinutes = 15,
                ChannelType = "webhook",
                WebhookUrl = "https://mock.webhook.local/alert",
                Enabled = true
            });

            var hits = 0;
            using var http = new HttpClient(new CaptureHttpHandler(_ => Interlocked.Increment(ref hits)));
            var engine = new AlertEngine(store, http, NullLogger<AlertEngine>.Instance);

            var stackA = new IssueStack { Id = "stk-a", ProjectId = "proj-a", StackHash = "hash-a", Title = "Err A", ServiceName = "svc-a" };
            var stackB = new IssueStack { Id = "stk-b", ProjectId = "proj-b", StackHash = "hash-b", Title = "Err B", ServiceName = "svc-b" };

            // Project A triggers the global "*" spike rule
            await engine.EvaluateAsync([new StackUpsertResult(stackA, false, false)]);
            // Project B spikes immediately afterwards -> MUST NOT be suppressed by Project A's cooldown!
            await engine.EvaluateAsync([new StackUpsertResult(stackB, false, false)]);
            await Task.Delay(150);

            Assert.Equal(2, Volatile.Read(ref hits));

            // Project A spiking again within cooldown IS suppressed
            await engine.EvaluateAsync([new StackUpsertResult(stackA, false, false)]);
            await Task.Delay(100);
            Assert.Equal(2, Volatile.Read(ref hits));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task P0_P1_EndToEnd_LongIds_StatusValidation_SemVerBackfill_DeleteProject_Export251_Mcp_Trace115_And_SqliteEmojiChineseSearch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-e2e-img-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var http = factory.CreateClient();
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            var token = loginDoc.RootElement.GetProperty("token").GetString()!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
            var proj = await (await http.PostAsJsonAsync("/api/projects", new { name = "验收核心项目" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(proj);

            async Task IngestJsonAsync(string apiKey, object payload)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
                req.Headers.Add("X-SunLog-Key", apiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(payload, SunLogJson.Default), Encoding.UTF8, "application/json");
                var resp = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            }

            // 1. P0-3: Two distinct long IDs sharing 60-char prefix must BOTH persist (no truncation collision!)
            var sharedPrefix = new string('x', 60);
            await IngestJsonAsync(proj!.ApiKey, new[]
            {
                new { id = $"{sharedPrefix}-alpha-1", level = "info", serviceName = "id-svc", message = "Long ID Alpha" },
                new { id = $"{sharedPrefix}-beta-2", level = "info", serviceName = "id-svc", message = "Long ID Beta" },
                new { id = $"{sharedPrefix}-alpha-1", level = "info", serviceName = "id-svc", message = "Long ID Alpha duplicate retry" }
            });
            await pipeline.FlushNowAsync();

            var longIdRes = await http.GetFromJsonAsync<PagedResult<LogEvent>>($"/api/events?projectId={proj.Id}&serviceName=id-svc", SunLogJson.Default);
            Assert.Equal(2, longIdRes!.TotalCount);

            // 2. Dapper-SQLite: Short 2-char Chinese tag ("支付") & Emoji ("🔥", "🔥🔥", "🔥a") MUST match!
            await IngestJsonAsync(proj.ApiKey, new[]
            {
                new
                {
                    id = "sqlite-cn-emoji-1",
                    level = "error",
                    serviceName = "search-svc",
                    message = "网关异常 🔥a 触发熔断",
                    tags = new Dictionary<string, string> { ["biz"] = "支付", ["flag"] = "🔥🔥" }
                }
            });
            await pipeline.FlushNowAsync();

            foreach (var kw in new[] { "支付", "🔥", "🔥🔥", "🔥a" })
            {
                var found = await http.GetFromJsonAsync<PagedResult<LogEvent>>(
                    $"/api/events?projectId={proj.Id}&search={Uri.EscapeDataString(kw)}", SunLogJson.Default);
                Assert.True(found!.TotalCount >= 1, $"Expected SQLite search to match keyword '{kw}'");
            }

            // 3. P1-7 & P1-8 & P1-12: Missing status {}, invalid status 99, MCP invalid status, and SemVer backfill
            var now = DateTimeOffset.UtcNow;
            await IngestJsonAsync(proj.ApiKey, new[]
            {
                new
                {
                    id = "ver-ev-1",
                    timestamp = now,
                    level = "error",
                    eventType = "error",
                    serviceName = "ver-svc",
                    release = "2.0.0",
                    exceptionType = "System.InvalidOperationException",
                    message = "Versioned failure check"
                }
            });
            await pipeline.FlushNowAsync();

            var issue = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={proj.Id}&serviceName=ver-svc", SunLogJson.Default))!.Items);

            // Mark Fixed in 2.0.0
            var fixedResp = await http.PatchAsJsonAsync($"/api/issues/{issue.Id}/status", new { status = "fixed", fixedInRelease = "2.0.0" });
            Assert.Equal(HttpStatusCode.OK, fixedResp.StatusCode);

            // Missing status {} MUST return 400 and NOT reopen the fixed issue!
            using (var emptyPatch = new HttpRequestMessage(HttpMethod.Patch, $"/api/issues/{issue.Id}/status"))
            {
                emptyPatch.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(emptyPatch)).StatusCode);
            }

            // Invalid numeric status 99 MUST return 400!
            using (var bad99Patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/issues/{issue.Id}/status"))
            {
                bad99Patch.Content = new StringContent("{\"status\":99}", Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(bad99Patch)).StatusCode);
            }

            // MCP resolve_issue with numeric 99 or invalid string MUST return isError:true and NOT alter status!
            foreach (var badArg in new object[] { new { issueId = issue.Id, status = 99 }, new { issueId = issue.Id, status = "not_a_status" } })
            {
                var mcpBody = await (await http.PostAsJsonAsync("/mcp", new
                {
                    jsonrpc = "2.0",
                    id = 10,
                    method = "tools/call",
                    @params = new { name = "resolve_issue", arguments = badArg }
                })).Content.ReadAsStringAsync();
                Assert.Contains("\"isError\":true", mcpBody);
            }

            var stillFixed = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={proj.Id}&serviceName=ver-svc", SunLogJson.Default))!.Items);
            Assert.Equal(IssueStatus.Fixed, stillFixed.Status);

            // P1-8: Backfilling older release 1.9.0 MUST NOT regress fixed 2.0.0 issue!
            await IngestJsonAsync(proj.ApiKey, new[]
            {
                new
                {
                    id = "ver-ev-old",
                    timestamp = now.AddMinutes(-30),
                    level = "error",
                    eventType = "error",
                    serviceName = "ver-svc",
                    release = "1.9.0",
                    exceptionType = "System.InvalidOperationException",
                    message = "Versioned failure check"
                }
            });
            await pipeline.FlushNowAsync();
            var afterOldBackfill = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={proj.Id}&serviceName=ver-svc", SunLogJson.Default))!.Items);
            Assert.Equal(IssueStatus.Fixed, afterOldBackfill.Status);
            Assert.Equal("2.0.0", afterOldBackfill.LastRelease);

            // Newer release 2.0.1 DOES trigger Regressed!
            await IngestJsonAsync(proj.ApiKey, new[]
            {
                new
                {
                    id = "ver-ev-new",
                    timestamp = now.AddMinutes(1),
                    level = "error",
                    eventType = "error",
                    serviceName = "ver-svc",
                    release = "2.0.1",
                    exceptionType = "System.InvalidOperationException",
                    message = "Versioned failure check"
                }
            });
            await pipeline.FlushNowAsync();
            var afterNewRelease = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={proj.Id}&serviceName=ver-svc", SunLogJson.Default))!.Items);
            Assert.Equal(IssueStatus.Regressed, afterNewRelease.Status);

            // 4. P1-10 (Export 251 > 200) & P1-13 (Trace timeline 115 > 100)
            var bulkProj = await (await http.PostAsJsonAsync("/api/projects", new { name = "大批量导出与链路测试" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var traceBatch = Enumerable.Range(1, 251).Select(i => new
            {
                id = $"bulk-ev-{i:D4}",
                timestamp = now.AddMilliseconds(i * 10),
                level = "info",
                serviceName = "bulk-svc",
                traceId = i <= 115 ? "tr_full_115_check" : null,
                message = $"Bulk event {i}"
            }).ToList();

            await IngestJsonAsync(bulkProj!.ApiKey, traceBatch);
            await pipeline.FlushNowAsync();

            var exportResp = await http.GetAsync($"/api/events/export?format=json&projectId={bulkProj.Id}");
            Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
            Assert.Equal("251", exportResp.Headers.GetValues("X-SunLog-Total-Count").Single());
            Assert.Equal("251", exportResp.Headers.GetValues("X-SunLog-Exported-Count").Single());
            var exportedEvents = await exportResp.Content.ReadFromJsonAsync<List<LogEvent>>(SunLogJson.Default);
            Assert.Equal(251, exportedEvents!.Count);

            var traceMcpResp = await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 11,
                method = "tools/call",
                @params = new { name = "get_trace_timeline", arguments = new { traceId = "tr_full_115_check", projectId = bulkProj.Id } }
            });
            using var traceMcpDoc = JsonDocument.Parse(await traceMcpResp.Content.ReadAsStringAsync());
            var traceText = traceMcpDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using var traceData = JsonDocument.Parse(traceText);
            Assert.Equal(115, traceData.RootElement.GetProperty("total").GetInt64());
            Assert.Equal(115, traceData.RootElement.GetProperty("returned").GetInt32());
            Assert.Equal(115, traceData.RootElement.GetProperty("timeline").GetArrayLength());

            // 5. P1-9: Enqueue events for Project -> Delete Project BEFORE flush -> Flush writes ZERO zombie events!
            var doomedProj = await (await http.PostAsJsonAsync("/api/projects", new { name = "即将删除项目" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            await IngestJsonAsync(doomedProj!.ApiKey, new[]
            {
                new { id = "zombie-1", level = "error", serviceName = "ghost-svc", message = "Must never be written after delete" }
            });
            // Delete BEFORE FlushNowAsync!
            Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/projects/{doomedProj.Id}")).StatusCode);
            await pipeline.FlushNowAsync();

            var store = factory.Services.GetRequiredService<ISunLogEventStore>();
            var metaStore = factory.Services.GetRequiredService<ISunLogMetadataStore>();
            Assert.Equal(0, (await store.QueryEventsAsync(new EventQuery { ProjectId = doomedProj.Id })).TotalCount);
            Assert.Empty((await metaStore.QueryStacksAsync(new StackQuery { ProjectId = doomedProj.Id })).Items);

            // 6. Health endpoint reflects live healthy DB
            var healthResp = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            using var healthDoc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync());
            Assert.Equal("healthy", healthDoc.RootElement.GetProperty("status").GetString());
            Assert.True(healthDoc.RootElement.GetProperty("metadataHealthy").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task HealthEndpoint_Returns503Unhealthy_WhenDatabasePingFails()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-health503-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir, services =>
        {
            var metaDesc = services.Single(d => d.ServiceType == typeof(ISunLogMetadataStore));
            services.Remove(metaDesc);
            var realMeta = new SqliteSunLogStorage($"Data Source={Path.Combine(tempDir, "h.db")};Cache=Shared");
            var failingMeta = new FailingPingMetadataStore(realMeta);
            services.AddSingleton<ISunLogMetadataStore>(failingMeta);
        });

        try
        {
            using var http = factory.CreateClient();
            var resp = await http.GetAsync("/health");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains("\"status\":\"unhealthy\"", body);
            Assert.Contains("\"metadataHealthy\":false", body);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class CircularProp
    {
        public string Name { get; set; } = string.Empty;
        public CircularProp? Self { get; set; }
    }

    private sealed class ThrowingObject
    {
        public string Broken => throw new InvalidOperationException("Property getter failure");
        public override string ToString() => throw new InvalidOperationException("ToString failure");
    }

    private sealed class CaptureHttpHandler(Action<string> onBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            onBody(body);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class PartialFailingEventStore(ISunLogEventStore inner) : ISunLogEventStore
    {
        public string? FailingEventId { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => WriteBatchIdempotentAsync(events, ct);

        public Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
        {
            if (FailingEventId is not null && events.Any(e => e.Id == FailingEventId))
                throw new IOException($"Simulated partial failure on {FailingEventId}");
            return inner.WriteBatchIdempotentAsync(events, ct);
        }

        public Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default) => inner.QueryEventsAsync(query, ct);
        public Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
        public Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
        public Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsAsync(projectId, hours, ct);
        public Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
    }

    private sealed class StackFailingMetadataStore(ISunLogMetadataStore inner) : ISunLogMetadataStore
    {
        public bool FailStackUpsert { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
        public Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default) => inner.GetProjectsAsync(ct);
        public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default) => inner.GetProjectByIdAsync(projectId, ct);
        public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default) => inner.GetProjectByApiKeyAsync(apiKey, ct);
        public Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default) => inner.UpsertProjectAsync(project, ct);
        public Task DeleteProjectAsync(string projectId, CancellationToken ct = default) => inner.DeleteProjectAsync(projectId, ct);

        public Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
            => FailStackUpsert ? throw new IOException("Simulated stack upsert failure") : inner.UpsertStackOccurrenceAsync(update, ct);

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

    private sealed class FailingPingMetadataStore(ISunLogMetadataStore inner) : ISunLogMetadataStore
    {
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task<bool> PingAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default) => inner.GetProjectsAsync(ct);
        public Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default) => inner.GetProjectByIdAsync(projectId, ct);
        public Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default) => inner.GetProjectByApiKeyAsync(apiKey, ct);
        public Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default) => inner.UpsertProjectAsync(project, ct);
        public Task DeleteProjectAsync(string projectId, CancellationToken ct = default) => inner.DeleteProjectAsync(projectId, ct);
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
}
