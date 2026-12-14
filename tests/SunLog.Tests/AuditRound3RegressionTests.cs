using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Sdk;
using SunLog.Server.Mcp;
using SunLog.Server.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Common;
using SunLog.Storage.Doris;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

/// <summary>
/// Regression tests verifying all Round-3 deep audit fixes across SSRF, OLAP, WAL poison quarantine,
/// MCP hardening, V8 frame parsing + ingestion-time SourceMap symbolication, StorageFactory, LIKE escaping,
/// retention cleanup of sunlog_stack_events/alert_cd, export filters, dashboard isolation, and SDK drop accounting.
/// </summary>
public sealed class AuditRound3RegressionTests
{
    [Theory]
    [InlineData("http://[64:ff9b::127.0.0.1]/hook", false)]
    [InlineData("http://[64:ff9b::169.254.169.254]/latest/meta-data/", false)]
    [InlineData("http://[64:ff9b:1::1]/hook", false)]
    [InlineData("http://[2002:7f00:0001::1]/hook", false)]
    [InlineData("http://[::127.0.0.1]/hook", false)]
    [InlineData("http://[::ffff:0:127.0.0.1]/hook", false)]
    [InlineData("https://[2606:4700:4700::1111]/hook", true)]
    public void AlertWebhookGuard_BlocksIpv6TransitionAndEmbeddedPrivateAddresses(string url, bool expectedValid)
    {
        var (ok, _) = AlertWebhookGuard.ValidateUrlFormat(url, allowPrivateHosts: false);
        Assert.Equal(expectedValid, ok);
    }

    [Fact]
    public void StackFingerprintEngine_ParsesV8NewAndAsFrames_AndStripsQueryStrings()
    {
        var stack = """
            TypeError: Boom
                at new CheckoutError (https://cdn.example.com/assets/app-a1b2c3.js:12:34)
                at Object.handleClick [as onClick] (https://cdn.example.com/assets/app-a1b2c3.js:56:78)
                at async submitOrder (https://cdn.example.com/assets/app-a1b2c3.js:90:12)
            """;

        var frames = StackFingerprintEngine.ParseStackTrace(stack);
        Assert.Equal(3, frames.Count);

        Assert.Equal("new CheckoutError", frames[0].Function);
        Assert.Equal("https://cdn.example.com/assets/app-a1b2c3.js", frames[0].FileName);
        Assert.Equal(12, frames[0].LineNumber);
        Assert.Equal(34, frames[0].ColumnNumber);

        Assert.Equal("Object.handleClick [as onClick]", frames[1].Function);
        Assert.Equal("https://cdn.example.com/assets/app-a1b2c3.js", frames[1].FileName);
        Assert.Equal(56, frames[1].LineNumber);

        var fp1 = new StackFingerprintEngine().Compute(new LogEvent
        {
            ProjectId = "p1", Level = LogEventLevel.Error, EventType = LogEventType.Frontend,
            ExceptionType = "HttpFetchError", Message = "HTTP 500 on GET /api/orders?cursor=abc&t=111"
        });
        var fp2 = new StackFingerprintEngine().Compute(new LogEvent
        {
            ProjectId = "p1", Level = LogEventLevel.Error, EventType = LogEventType.Frontend,
            ExceptionType = "HttpFetchError", Message = "HTTP 500 on GET /api/orders?cursor=xyz&t=999"
        });
        Assert.Equal(fp1.StackHash, fp2.StackHash);
    }

    [Theory]
    [InlineData("clickhouse", "clickhouse", "sqlite", "clickhouse")]
    [InlineData("doris", "doris", "sqlite", "doris")]
    public void StorageFactory_HandlesSameOlapProviderAndEventProviderWithoutSqliteCrash(
        string provider, string eventProvider, string expectedMeta, string expectedEvent)
    {
        var (meta, evs) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = provider,
            EventProvider = eventProvider,
            ConnectionString = "Host=clickhouse;Port=8123;Database=sunlog",
            DorisStreamLoadUrl = "http://doris:8030"
        });

        Assert.Equal(expectedMeta, meta.ProviderName);
        Assert.Equal(expectedEvent, evs.ProviderName);
    }

    [Fact]
    public void DorisPayloadTruncatesVarcharAndKeepsExplicitNullKeys_AndMySqlSingleCharFallsBackToLike()
    {
        var overlong = new string('x', 400);
        var json = DorisEventStore.BuildStreamLoadJsonPayload(
        [
            new LogEvent
            {
                Id = "ev-1", ProjectId = "proj-1", ServiceName = overlong, Environment = overlong,
                Release = overlong, UserId = overlong, UserEmail = overlong, ExceptionType = overlong,
                Message = "中文日志测试", Http = null
            }
        ]);

        Assert.Contains("中文日志测试", json);
        using var doc = JsonDocument.Parse(json);
        var row = doc.RootElement[0];
        Assert.Equal(128, row.GetProperty("service_name").GetString()!.Length);
        Assert.Equal(64, row.GetProperty("environment").GetString()!.Length);
        Assert.Equal(64, row.GetProperty("release_version").GetString()!.Length);
        Assert.Equal(256, row.GetProperty("exception_type").GetString()!.Length);
        Assert.True(row.TryGetProperty("http_json", out var httpEl) && httpEl.ValueKind == JsonValueKind.Null);

        // MySQL 1-rune search must fall back to LIKE (ngram_token_size=2 misses 1-char tokens)
        var mysqlSingle = DapperEventStore.BuildEventSearchClause("mysql", "错");
        Assert.DoesNotContain("MATCH(message, exception_type)", mysqlSingle);
        Assert.Contains("CAST(tags_json AS CHAR) LIKE @q", mysqlSingle);

        // PostgreSQL & ClickHouse search clauses also include tags_json
        Assert.Contains("tags_json::text ILIKE @q", DapperEventStore.BuildEventSearchClause("postgres", "vip"));
        Assert.Contains("positionCaseInsensitive(tags_json", DapperEventStore.BuildEventSearchClause("clickhouse", "vip"));
    }

    [Fact]
    public async Task ClickHouseIdempotentWrite_ScopesDeduplicationByProjectAndTimestamp()
    {
        using var handler = new CapturingClickHouseHandler();
        using var client = new HttpClient(handler);
        var store = new ClickHouseEventStore("Host=example.invalid;Port=8123;Database=logs;Compression=false", "logs", client);

        var ts = DateTimeOffset.Parse("2026-06-01T12:00:00Z");
        var inserted = await store.WriteBatchIdempotentAsync(
        [
            new LogEvent { Id = "p1:e1", ProjectId = "p1", Timestamp = ts, Message = "ok" }
        ]);

        Assert.Empty(inserted); // Mock returns p1:e1 as existing so WriteBatchAsync isn't even needed
        var sql = Assert.Single(handler.Queries);
        Assert.Contains("project_id =", sql);
        Assert.Contains("timestamp_ms >=", sql);
        Assert.Contains("timestamp_ms <=", sql);
    }

    [Fact]
    public async Task WalPoisonEvent_IsQuarantinedAfterBoundedPartialRetries_AndStackEventsPurgeWithRetention()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-r3-poison-{Guid.NewGuid():N}");
        var walDir = Path.Combine(dir, "wal");
        Directory.CreateDirectory(walDir);

        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={Path.Combine(dir, "p.db")};Pooling=False");
            await store.InitializeAsync();
            var poisonEvents = new PermanentSingleEventFailureStore(store) { PoisonId = "proj-default:poison-1" };
            using var http = new HttpClient();
            var pipe = TestHarness.CreatePipeline(store, poisonEvents, walDir, http);

            pipe.EnqueueBatch(
            [
                new LogEvent { Id = "proj-default:good-1", ProjectId = "proj-default", Level = LogEventLevel.Error, Message = "healthy", Timestamp = DateTimeOffset.UtcNow.AddDays(-60) },
                new LogEvent { Id = "proj-default:poison-1", ProjectId = "proj-default", Level = LogEventLevel.Error, Message = "poison" }
            ]);
            await pipe.FlushNowAsync();
            Assert.NotEmpty(Directory.GetFiles(walDir, "*.jsonl"));

            // Replay 3 times: after 3 partial failures against a healthy DB, poison event is quarantined and WAL cleaned!
            for (var i = 0; i < 3; i++)
                await pipe.ReplayPendingWalAsync();

            Assert.Empty(Directory.GetFiles(walDir, "*.jsonl"));
            Assert.Equal(1, pipe.TotalPoisonQuarantined);

            // Retention purge also purges expired rows from sunlog_stack_events
            var purgedStackClaims = await store.PurgeStackEventsOlderThanAsync(DateTimeOffset.UtcNow.AddDays(-30), "proj-default");
            Assert.Equal(1, purgedStackClaims);

            // LIKE wildcards in QueryStacksAsync are escaped
            var wildcardResult = await store.QueryStacksAsync(new StackQuery { ProjectId = "proj-default", Search = "%" });
            Assert.Equal(0, wildcardResult.TotalCount);

            // TrySetSettingIfAbsentAsync never overwrites an existing key
            Assert.True(await store.TrySetSettingIfAbsentAsync("replica_secret", "first-secret"));
            Assert.False(await store.TrySetSettingIfAbsentAsync("replica_secret", "second-secret"));
            Assert.Equal("first-secret", await store.GetSettingAsync("replica_secret"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task McpHardening_EventSymbolication_ExportFilters_AlertCleanup_AndDashboardIsolation_WorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-r3-e2e-{Guid.NewGuid():N}");
        await using var factory = TestHarness.CreateFactory(tempDir, "r3.db");

        try
        {
            using var http = factory.CreateClient();
            var (adminToken, _) = await TestHarness.LoginAsync(http, "admin", "admin123");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // 1. MCP handles string/null limit without -32603 crash, rejects invalid status, rejects >20 batch
            var strLimitResp = await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "search_logs", arguments = new { limit = "10" } }
            });
            Assert.Equal(HttpStatusCode.OK, strLimitResp.StatusCode);
            Assert.Contains("\"isError\":false", await strLimitResp.Content.ReadAsStringAsync());

            var badStatusResp = await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0", id = 2, method = "tools/call",
                @params = new { name = "list_issues", arguments = new { status = "BogusStatus" } }
            });
            Assert.Equal(HttpStatusCode.OK, badStatusResp.StatusCode);
            Assert.Contains("\"isError\":true", await badStatusResp.Content.ReadAsStringAsync());

            var hugeBatch = Enumerable.Range(0, 25).Select(i => new { jsonrpc = "2.0", id = i, method = "ping" }).ToArray();
            var batchResp = await http.PostAsJsonAsync("/mcp", hugeBatch);
            Assert.Equal(HttpStatusCode.BadRequest, batchResp.StatusCode);

            // 2. Upload SourceMap then ingest frontend error -> GET /api/events/{id} returns symbolicated frames!
            const string mapJson = """
            {"version":3,"sources":["src/Checkout.ts"],"sourcesContent":["export function checkout() {\n  throw new Error('boom');\n}"],"names":["checkout"],"mappings":";AAAA"}
            """;
            using (var smReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sourcemaps?release=2.0.0&fileName=app-hash.js.map"))
            {
                smReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                smReq.Content = new StringContent(mapJson, Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Created, (await http.SendAsync(smReq)).StatusCode);
            }

            using (var ingestReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                ingestReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                ingestReq.Content = new StringContent(JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        id = "fe-sm-1", level = "error", eventType = "frontend", serviceName = "web",
                        environment = "staging", release = "2.0.0", message = "boom",
                        stackTrace = "at new a (https://cdn.example.com/assets/app-hash.js:2:1)"
                    },
                    new
                    {
                        id = "fe-sm-2", level = "warning", eventType = "log", serviceName = "web",
                        environment = "production", release = "2.0.0", message = "warn only"
                    }
                }), Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(ingestReq)).StatusCode);
            }

            await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();

            var evDetail = await http.GetFromJsonAsync<LogEvent>("/api/events/proj-default:fe-sm-1", SunLogJson.Default);
            Assert.NotNull(evDetail);
            Assert.Contains(evDetail!.StackFrames, f => f.OriginalFileName == "src/Checkout.ts" && !string.IsNullOrEmpty(f.SourceContext));

            // 3. Export endpoint honors exact level & environment filters
            var exportedJson = await http.GetStringAsync("/api/events/export?format=json&level=warning&environment=production");
            var exported = JsonSerializer.Deserialize<List<LogEvent>>(exportedJson, SunLogJson.Default)!;
            Assert.Single(exported);
            Assert.Equal("proj-default:fe-sm-2", exported[0].Id);

            // 4. Dashboard hides server-wide pipeline counters on single-project scope
            var globalDash = await http.GetFromJsonAsync<DashboardStats>("/api/dashboard", SunLogJson.Default);
            var scopedDash = await http.GetFromJsonAsync<DashboardStats>("/api/dashboard?projectId=proj-default", SunLogJson.Default);
            Assert.True(globalDash!.TotalIngestedSinceBoot >= 2);
            Assert.Equal(0, scopedDash!.TotalIngestedSinceBoot);

            // 5. Deleting an alert rule cleans up its persisted alert_cd:{ruleId}:* cooldown settings
            var meta = factory.Services.GetRequiredService<ISunLogMetadataStore>();
            var createdRule = await (await http.PostAsJsonAsync("/api/alerts", new
            {
                name = "Spike Rule", projectId = "proj-default", triggerType = "spikeRate",
                windowMinutes = 5, threshold = 2, cooldownMinutes = 10, channelType = "webhook",
                webhookUrl = "https://hooks.example.com/sunlog", enabled = true
            })).Content.ReadFromJsonAsync<AlertRule>(SunLogJson.Default);
            await meta.SetSettingAsync($"alert_cd:{createdRule!.Id}:proj-default:abc", DateTimeOffset.UtcNow.ToString("O"));
            Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/api/alerts/{createdRule.Id}")).StatusCode);
            Assert.Null(await meta.GetSettingAsync($"alert_cd:{createdRule.Id}:proj-default:abc"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DotNetSdk_CountsDroppedEventsWhenFlushIsCancelled()
    {
        using var blocker = new BlockingHandler();
        await using var client = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://localhost:5100",
            BatchSize = 10,
            FlushIntervalMs = 60_000,
            MaxRetries = 0,
            EnableGzip = false,
            HttpMessageHandler = blocker
        });

        client.Info("Will be cancelled");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.FlushAsync(cts.Token));
        Assert.Equal(1L, client.DroppedCount);
    }

    private sealed class PermanentSingleEventFailureStore(ISunLogEventStore inner) : DelegatingEventStore(inner)
    {
        public string? PoisonId { get; set; }
        public override Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => WriteBatchIdempotentAsync(events, ct);
        public override Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
        {
            if (PoisonId is not null && events.Any(e => e.Id == PoisonId))
                throw new InvalidOperationException("Simulated permanent poison event error");
            return base.WriteBatchIdempotentAsync(events, ct);
        }
    }

    private sealed class CapturingClickHouseHandler : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = await request.Content!.ReadAsStringAsync(ct);
            if (sql.Contains("version()"))
                return new(HttpStatusCode.OK) { Content = new StringContent("24.8.1.1\tUTC\n") };

            Queries.Add(sql);
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write((byte)1);
            bw.Write("id");
            bw.Write("String");
            bw.Write("p1:e1");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(ms.ToArray()) };
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
