using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
/// Full-stack security, reliability, multi-project RBAC pushdown, and audit regression test suite.
/// Verifies every P0/P1/P2 finding fixed in the production hardening pass.
/// </summary>
public sealed class SecurityAndAuditRegressionTests
{
    private static WebApplicationFactory<Program> CreateFactory(
        string tempDir,
        Dictionary<string, string>? extraSettings = null)
    {
        Directory.CreateDirectory(tempDir);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("SunLog:Storage:Provider", "sqlite");
            b.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={Path.Combine(tempDir, "audit.db")};Cache=Shared");
            b.UseSetting("SunLog:Pipeline:WalDirectory", Path.Combine(tempDir, "wal"));
            b.UseSetting("SunLog:Security:SourceMapDirectory", Path.Combine(tempDir, "sourcemaps"));
            if (extraSettings is not null)
            {
                foreach (var kv in extraSettings)
                    b.UseSetting(kv.Key, kv.Value);
            }
        });
    }

    private static async Task<(string Token, UserProfile User)> LoginAsync(HttpClient client, string username, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString()!;
        var user = JsonSerializer.Deserialize<UserProfile>(doc.RootElement.GetProperty("user").GetRawText(), SunLogJson.Default)!;
        return (token, user);
    }

    [Fact]
    public async Task TrailingSlashMcpPath_CannotBypassAuthMiddleware()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-mcp-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var http = factory.CreateClient();
            var payload = new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "list_issues", arguments = new { } } };

            // Exact /mcp, trailing slash /mcp/, and sub-path /mcp/foo MUST all require auth (401)
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/mcp", payload)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/mcp/", payload)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/mcp/sub", payload)).StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DurableCsprngSigningSecret_RejectsForgedDefaultKey_And_PasswordChangeRevokesOldTokens()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-secret-{Guid.NewGuid():N}");

        try
        {
            string issuedTokenBeforeRestart;
            string adminId;

            // 1. First boot WITHOUT configured TokenSecret -> generates durable CSPRNG secret in DB
            await using (var factory1 = CreateFactory(tempDir))
            {
                using var http1 = factory1.CreateClient();
                var (token1, admin) = await LoginAsync(http1, "admin", "admin123");
                issuedTokenBeforeRestart = token1;
                adminId = admin.Id;

                // Attempt forged v1 token signed with old deterministic "sunlog-user-token::admin123" key -> MUST be rejected (401)
                var exp = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
                var legacyKey = SHA256.HashData(Encoding.UTF8.GetBytes("sunlog-user-token::admin123"));
                using var hmac = new HMACSHA256(legacyKey);
                var forgedPayload = $"{adminId}.{exp}";
                var forgedSig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(forgedPayload)));
                using var forgedReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
                forgedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{forgedPayload}.{forgedSig}");
                Assert.Equal(HttpStatusCode.Unauthorized, (await http1.SendAsync(forgedReq)).StatusCode);
            }

            // 2. Second boot against SAME SQLite DB -> durable secret reloaded, previous token still valid
            await using (var factory2 = CreateFactory(tempDir))
            {
                using var http2 = factory2.CreateClient();
                http2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuedTokenBeforeRestart);
                Assert.Equal(HttpStatusCode.OK, (await http2.GetAsync("/api/auth/me")).StatusCode);

                // 3. Change password -> returns fresh token AND immediately invalidates old token via security stamp!
                var changeResp = await http2.PostAsJsonAsync("/api/auth/change-password", new
                {
                    oldPassword = "admin123",
                    newPassword = "RotatedStrong#2026"
                });
                Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);
                using var changeDoc = JsonDocument.Parse(await changeResp.Content.ReadAsStringAsync());
                var freshToken = changeDoc.RootElement.GetProperty("token").GetString();
                Assert.False(string.IsNullOrWhiteSpace(freshToken));
                Assert.NotEqual(issuedTokenBeforeRestart, freshToken);

                // Old token is now IMMEDIATELY rejected (401)
                using var staleClient = factory2.CreateClient();
                staleClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuedTokenBeforeRestart);
                Assert.Equal(HttpStatusCode.Unauthorized, (await staleClient.GetAsync("/api/auth/me")).StatusCode);

                // Fresh token returned by change-password works immediately (200)
                using var freshClient = factory2.CreateClient();
                freshClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", freshToken);
                Assert.Equal(HttpStatusCode.OK, (await freshClient.GetAsync("/api/auth/me")).StatusCode);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task AlertSsrfGuard_BlocksPrivateUrls_And_EnforcesRbacOnMaskingAndTesting()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-ssrf-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var adminHttp = factory.CreateClient();
            var (adminToken, _) = await LoginAsync(adminHttp, "admin", "admin123");
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // Private / loopback / IMDS / non-HTTP URLs must all be rejected with 400 Bad Request
            string[] blockedUrls =
            [
                "http://127.0.0.1:5100/health",
                "http://localhost:5100/api/users",
                "http://169.254.169.254/latest/meta-data/",
                "http://10.0.0.1/internal",
                "http://192.168.1.10/admin",
                "http://user:pass@example.invalid/hook",
                "file:///etc/passwd"
            ];

            foreach (var badUrl in blockedUrls)
            {
                var resp = await adminHttp.PostAsJsonAsync("/api/alerts", new
                {
                    name = "SSRF Attempt",
                    projectId = "*",
                    triggerType = "firstSeen",
                    channelType = "webhook",
                    webhookUrl = badUrl
                });
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            }

            // Admin creates a global '*' rule with a real public-syntax webhook URL
            var globalRuleResp = await adminHttp.PostAsJsonAsync("/api/alerts", new
            {
                name = "Global Secret Hook",
                projectId = "*",
                triggerType = "firstSeen",
                channelType = "feishu",
                webhookUrl = "https://hooks.example.invalid/secret-token-9999"
            });
            Assert.Equal(HttpStatusCode.OK, globalRuleResp.StatusCode);
            var globalRule = await globalRuleResp.Content.ReadFromJsonAsync<AlertRule>(SunLogJson.Default);
            Assert.NotNull(globalRule);

            // Create Developer & Viewer scoped to proj-default
            Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "dev_ssrf",
                password = "DevPassword#1",
                role = "developer",
                projectIds = new[] { "proj-default" }
            })).StatusCode);

            Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "viewer_ssrf",
                password = "ViewerPassword#1",
                role = "viewer",
                projectIds = new[] { "proj-default" }
            })).StatusCode);

            // Developer: global rule's secret path is masked AND testing global '*' rule is 403 Forbidden
            using var devHttp = factory.CreateClient();
            var (devToken, _) = await LoginAsync(devHttp, "dev_ssrf", "DevPassword#1");
            devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devToken);

            var devRules = await devHttp.GetFromJsonAsync<List<AlertRule>>("/api/alerts", SunLogJson.Default);
            var devSeenGlobal = Assert.Single(devRules!);
            Assert.DoesNotContain("secret-token-9999", devSeenGlobal.WebhookUrl);
            Assert.Contains("•••", devSeenGlobal.WebhookUrl);

            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.PostAsync($"/api/alerts/{globalRule!.Id}/test", null)).StatusCode);

            // Viewer: all webhook URLs are masked and /api/system/storage is Admin-only (403)
            using var viewerHttp = factory.CreateClient();
            var (viewerToken, _) = await LoginAsync(viewerHttp, "viewer_ssrf", "ViewerPassword#1");
            viewerHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);

            var viewerRules = await viewerHttp.GetFromJsonAsync<List<AlertRule>>("/api/alerts", SunLogJson.Default);
            var viewerSeen = Assert.Single(viewerRules!);
            Assert.DoesNotContain("secret-token-9999", viewerSeen.WebhookUrl);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.GetAsync("/api/system/storage")).StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task WalSegment_IsRetainedOnDatabaseOutage_AndReplayedAfterRecovery()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sunlog-wal-outage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "outage.db");
        var walDir = Path.Combine(dir, "wal");

        try
        {
            using var realStore = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
            await realStore.InitializeAsync();

            var flakyStore = new ToggleableFailingEventStore(realStore) { FailWrites = true };
            using var httpClient = new HttpClient();
            var alertEngine = new AlertEngine(realStore, httpClient, NullLogger<AlertEngine>.Instance);
            var pipeline = new SunLogIngestionPipeline(
                realStore, flakyStore,
                new SunLogPipelineOptions { EnableDiskWal = true, WalDirectory = walDir },
                new StackFingerprintEngine(), new PiiScrubber(), new LiveTailHub(),
                alertEngine, NullLogger<SunLogIngestionPipeline>.Instance);

            pipeline.EnqueueBatch(
            [
                new LogEvent
                {
                    Id = "proj-default:outage-ev-1",
                    ProjectId = "proj-default",
                    Level = LogEventLevel.Error,
                    EventType = LogEventType.Error,
                    ServiceName = "checkout-api",
                    ExceptionType = "System.TimeoutException",
                    Message = "Order payment timed out during DB outage"
                }
            ]);

            // Flush while DB is down -> MUST retain WAL file instead of deleting it!
            await pipeline.FlushNowAsync();
            Assert.NotEmpty(Directory.GetFiles(walDir, "wal-*.jsonl"));
            Assert.Equal(0, (await realStore.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);

            // DB recovers -> replay restores event + issue stack and deletes WAL file!
            flakyStore.FailWrites = false;
            var replayed = await pipeline.ReplayPendingWalAsync();
            Assert.Equal(1, replayed);
            Assert.Empty(Directory.GetFiles(walDir, "wal-*.jsonl"));
            Assert.Equal(1, (await realStore.QueryEventsAsync(new EventQuery { ProjectId = "proj-default" })).TotalCount);
            Assert.Single((await realStore.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" })).Items);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task MultiProjectSqlPushdown_AccuratePagination_And_ZeroProjectDeveloperBlockedFromDemo()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-multip-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var adminHttp = factory.CreateClient();
            var (adminToken, _) = await LoginAsync(adminHttp, "admin", "admin123");
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var pA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "MultiA", platform = "dotnet" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var pB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "MultiB", platform = "vue" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var pC = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "SecretC", platform = "go" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);

            async Task IngestManyAsync(string apiKey, string prefix, int count, DateTimeOffset baseTs)
            {
                var batch = Enumerable.Range(0, count).Select(i => new
                {
                    id = $"{prefix}-{i}",
                    timestamp = baseTs.AddSeconds(i),
                    level = "error",
                    eventType = "error",
                    serviceName = prefix,
                    exceptionType = $"Ex.{prefix}.{i}",
                    message = $"Unique msg {prefix} #{i}"
                }).ToList();

                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
                req.Headers.Add("X-SunLog-Key", apiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(batch), Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await adminHttp.SendAsync(req)).StatusCode);
            }

            // Older events in A (2) and B (2), and 30 NEWER events in unauthorized Project C!
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-20);
            await IngestManyAsync(pA!.ApiKey, "svcA", 2, t0);
            await IngestManyAsync(pB!.ApiKey, "svcB", 2, t0.AddMinutes(1));
            await IngestManyAsync(pC!.ApiKey, "svcC", 30, t0.AddMinutes(5));
            await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();

            // Multi-project developer (authorized for A and B, NOT C)
            Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "dev_ab",
                password = "DevPassword#1",
                role = "developer",
                projectIds = new[] { pA.Id, pB.Id }
            })).StatusCode);

            // Zero-project developer
            Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "dev_zero",
                password = "DevPassword#1",
                role = "developer",
                projectIds = Array.Empty<string>()
            })).StatusCode);

            using var devAbHttp = factory.CreateClient();
            var (devAbToken, _) = await LoginAsync(devAbHttp, "dev_ab", "DevPassword#1");
            devAbHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devAbToken);

            // PageSize=2 must STILL find Project A & B issues/events with exact TotalCount=4 despite 30 newer events in Project C!
            var evPage = await devAbHttp.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?page=1&pageSize=2", SunLogJson.Default);
            Assert.Equal(4, evPage!.TotalCount);
            Assert.Equal(2, evPage.Items.Count);
            Assert.All(evPage.Items, e => Assert.NotEqual(pC.Id, e.ProjectId));

            var issuePage = await devAbHttp.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues?page=1&pageSize=2", SunLogJson.Default);
            Assert.Equal(4, issuePage!.TotalCount);
            Assert.Equal(2, issuePage.Items.Count);
            Assert.All(issuePage.Items, s => Assert.NotEqual(pC.Id, s.ProjectId));

            // Zero-project developer gets 0 results AND removed /api/demo/simulate returns 404 NotFound
            using var devZeroHttp = factory.CreateClient();
            var (devZeroToken, _) = await LoginAsync(devZeroHttp, "dev_zero", "DevPassword#1");
            devZeroHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devZeroToken);

            var zeroEvents = await devZeroHttp.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events", SunLogJson.Default);
            Assert.Equal(0, zeroEvents!.TotalCount);
            Assert.Empty(zeroEvents.Items);

            Assert.Equal(HttpStatusCode.NotFound, (await devZeroHttp.PostAsync("/api/demo/simulate", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devZeroHttp.PostAsJsonAsync("/api/alerts", new
            {
                name = "Unauthorized Rule",
                projectId = pA!.Id,
                webhookUrl = "https://example.invalid/hook"
            })).StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task GzipBombReturns413_CsvFormulaNeutralized_And_LoginRateLimitReturns429()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-dos-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir, new Dictionary<string, string>
        {
            ["SunLog:Security:MaxIngestPayloadBytes"] = "4096",
            ["SunLog:Security:LoginRateLimitPerMinute"] = "4"
        });

        try
        {
            using var http = factory.CreateClient();

            // 1. Highly-compressible Gzip payload whose compressed size is ~100 bytes but decompressed size is 64 KB (> 4096 cap)
            var rawJson = "{\"message\":\"" + new string('A', 65536) + "\"}";
            using var ms = new MemoryStream();
            await using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                await gz.WriteAsync(Encoding.UTF8.GetBytes(rawJson));
            }
            var compressedBytes = ms.ToArray();
            Assert.True(compressedBytes.Length < 4096);

            using (var bombReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                bombReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                bombReq.Content = new ByteArrayContent(compressedBytes);
                bombReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                bombReq.Content.Headers.ContentEncoding.Add("gzip");
                var bombResp = await http.SendAsync(bombReq);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bombResp.StatusCode);
            }

            // 2. CSV formula injection neutralization
            var (adminToken, _) = await LoginAsync(http, "admin", "admin123");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            using (var formulaReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
            {
                formulaReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                formulaReq.Content = new StringContent(
                    """[{"level":"info","serviceName":"=HYPERLINK(\"http://evil\")","message":"=CMD|' /C calc'!A0"}]""",
                    Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(formulaReq)).StatusCode);
            }
            await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();

            var csvText = await http.GetStringAsync("/api/events/export?format=csv");
            Assert.Contains("'=CMD", csvText);
            Assert.Contains("'=HYPERLINK", csvText);

            // 3. Login rate limiting (limit = 4/min; we already did 1 successful login above -> 4 more pushes past limit -> 429)
            HttpStatusCode lastCode = HttpStatusCode.OK;
            for (var i = 0; i < 6; i++)
            {
                var r = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "wrong-password" });
                lastCode = r.StatusCode;
                if (lastCode == HttpStatusCode.TooManyRequests) break;
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, lastCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void PiiScrubber_HandlesCaseCollidingKeysAndDeepNesting_And_StackParserHandlesAsyncAndFirefoxFrames()
    {
        var scrubber = new PiiScrubber();
        var ev = new LogEvent
        {
            Message = "Test",
            Properties = new Dictionary<string, object?>
            {
                ["payload"] = JsonDocument.Parse("""{"id":1,"Id":2,"rsa_private_key":"secret-pem","d1":{"d2":{"d3":{"d4":{"d5":{"d6":{"d7":{"d8":{"d9":{"deep":"sk-12345678901234567890123456"}}}}}}}}}}""").RootElement
            }
        };

        // Must NOT throw ArgumentException on duplicate case-insensitive keys ("id" vs "Id")!
        var scrubbed = scrubber.Scrub(ev);
        var json = JsonSerializer.Serialize(scrubbed.Properties);
        Assert.DoesNotContain("secret-pem", json);
        Assert.DoesNotContain("sk-12345678901234567890123456", json);
        Assert.Contains("[REDACTED]", json);
        Assert.Contains("[TRUNCATED]", json);

        // V8 async + Firefox/Safari stack frame parsing
        var v8AsyncFrames = StackFingerprintEngine.ParseStackTrace("    at async submitOrder (https://app.sunlog.dev/assets/order.js:42:17)");
        Assert.Single(v8AsyncFrames);
        Assert.Equal("submitOrder", v8AsyncFrames[0].Function);
        Assert.Equal(42, v8AsyncFrames[0].LineNumber);
        Assert.Equal(17, v8AsyncFrames[0].ColumnNumber);

        var firefoxFrames = StackFingerprintEngine.ParseStackTrace("checkoutHandler@https://app.sunlog.dev/assets/checkout.js:88:12");
        Assert.Single(firefoxFrames);
        Assert.Equal("checkoutHandler", firefoxFrames[0].Function);
        Assert.Equal(88, firefoxFrames[0].LineNumber);
        Assert.Equal(12, firefoxFrames[0].ColumnNumber);

        // Personal MCP token with URL-safe hyphens must also be redacted by PiiScrubber
        var leakedMcp = PiiScrubber.ScrubText("header Authorization: Bearer sl_mcp_AbCdEfGh-12345678_ZyXwVuTsRqPoNmLk");
        Assert.DoesNotContain("sl_mcp_", leakedMcp);
    }

    [Fact]
    public async Task PerUserMcpCredential_FollowsUserRbacScope_IsConfinedToMcp_RotatesAndRevokesCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-usermcp-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var adminHttp = factory.CreateClient();
            var (adminToken, _) = await LoginAsync(adminHttp, "admin", "admin123");
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            var pA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "McpAlpha", platform = "dotnet" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var pB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "McpBeta", platform = "vue" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(pA);
            Assert.NotNull(pB);

            async Task IngestErrAsync(string apiKey, string svc, string msg)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
                req.Headers.Add("X-SunLog-Key", apiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(new[]
                {
                    new { level = "error", eventType = "error", serviceName = svc, exceptionType = "System.Exception", message = msg }
                }), Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await adminHttp.SendAsync(req)).StatusCode);
            }

            await IngestErrAsync(pA!.ApiKey, "alpha-api", "Alpha exclusive error");
            await IngestErrAsync(pB!.ApiKey, "beta-web", "Beta exclusive error");
            await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();

            var issueA = Assert.Single((await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pA.Id}", SunLogJson.Default))!.Items);
            var issueB = Assert.Single((await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pB.Id}", SunLogJson.Default))!.Items);

            // Create Developer (Alpha only) and Viewer (Beta only)
            var devUser = await (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "dev_mcp",
                password = "DevPassword#1",
                role = "developer",
                projectIds = new[] { pA.Id }
            })).Content.ReadFromJsonAsync<UserProfile>(SunLogJson.Default);
            Assert.NotNull(devUser);

            Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "viewer_mcp",
                password = "ViewerPassword#1",
                role = "viewer",
                projectIds = new[] { pB.Id }
            })).StatusCode);

            // Developer creates personal MCP token
            using var devHttp = factory.CreateClient();
            var (devSession, _) = await LoginAsync(devHttp, "dev_mcp", "DevPassword#1");
            devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devSession);

            var initialSummary = await devHttp.GetFromJsonAsync<UserMcpTokenSummary>("/api/auth/mcp-token", SunLogJson.Default);
            Assert.False(initialSummary!.HasToken);

            var createResp = await devHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "Dev Cursor IDE" });
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            var devMcpToken1 = createDoc.RootElement.GetProperty("token").GetString()!;
            Assert.StartsWith("sl_mcp_", devMcpToken1);

            // GET /api/auth/mcp-token never exposes raw token, only masked prefix
            var afterCreateSummary = await devHttp.GetFromJsonAsync<UserMcpTokenSummary>("/api/auth/mcp-token", SunLogJson.Default);
            Assert.True(afterCreateSummary!.HasToken);
            Assert.Equal("Dev Cursor IDE", afterCreateSummary.Name);
            Assert.DoesNotContain(devMcpToken1, afterCreateSummary.TokenPrefix!);
            Assert.Contains("••••", afterCreateSummary.TokenPrefix!);

            // MCP client authenticated solely by Developer's personal MCP token
            using var devMcpClient = factory.CreateClient();
            devMcpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devMcpToken1);

            // 1. Confined to /mcp ONLY -> console APIs reject personal MCP token with 401!
            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.GetAsync("/api/issues")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.GetAsync("/api/projects")).StatusCode);

            // 2. /mcp works & strictly inherits Developer's project scope (sees Alpha, never Beta)
            var mcpListResp = await devMcpClient.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "list_issues", arguments = new { limit = 20 } }
            });
            Assert.Equal(HttpStatusCode.OK, mcpListResp.StatusCode);
            var mcpListBody = await mcpListResp.Content.ReadAsStringAsync();
            Assert.Contains(issueA.Id, mcpListBody);
            Assert.DoesNotContain(issueB.Id, mcpListBody);

            // lastUsedAt is recorded
            var usedSummary = await devHttp.GetFromJsonAsync<UserMcpTokenSummary>("/api/auth/mcp-token", SunLogJson.Default);
            Assert.NotNull(usedSummary!.LastUsedAt);

            // Cross-project resolve blocked with -32003
            var crossResolve = await devMcpClient.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new { name = "resolve_issue", arguments = new { issueId = issueB.Id } }
            });
            Assert.Contains("-32003", await crossResolve.Content.ReadAsStringAsync());

            // 3. Viewer creates their own independent MCP token -> sees ONLY Beta & cannot mutate
            using var viewerHttp = factory.CreateClient();
            var (viewerSession, _) = await LoginAsync(viewerHttp, "viewer_mcp", "ViewerPassword#1");
            viewerHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerSession);

            using var viewerCreateDoc = JsonDocument.Parse(await (await viewerHttp.PostAsJsonAsync("/api/auth/mcp-token", new { })).Content.ReadAsStringAsync());
            var viewerMcpToken = viewerCreateDoc.RootElement.GetProperty("token").GetString()!;

            using var viewerMcpClient = factory.CreateClient();
            viewerMcpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerMcpToken);
            var viewerListBody = await (await viewerMcpClient.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "list_issues", arguments = new { limit = 20 } }
            })).Content.ReadAsStringAsync();
            Assert.Contains(issueB.Id, viewerListBody);
            Assert.DoesNotContain(issueA.Id, viewerListBody);

            var viewerResolveBody = await (await viewerMcpClient.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "resolve_issue", arguments = new { issueId = issueB.Id } }
            })).Content.ReadAsStringAsync();
            Assert.Contains("-32003", viewerResolveBody);

            // 4. Rotation immediately invalidates old token & activates new token
            using var rotateDoc = JsonDocument.Parse(await (await devHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "Rotated" })).Content.ReadAsStringAsync());
            var devMcpToken2 = rotateDoc.RootElement.GetProperty("token").GetString()!;
            Assert.NotEqual(devMcpToken1, devMcpToken2);

            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 5, method = "ping" })).StatusCode);

            devMcpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devMcpToken2);
            Assert.Equal(HttpStatusCode.OK, (await devMcpClient.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 6, method = "ping" })).StatusCode);

            // 5. Disabling user immediately rejects their personal MCP token
            Assert.Equal(HttpStatusCode.OK, (await adminHttp.PatchAsJsonAsync($"/api/users/{devUser!.Id}", new { enabled = false })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 7, method = "ping" })).StatusCode);

            // Re-enable -> works again; self-revoke via DELETE immediately invalidates
            Assert.Equal(HttpStatusCode.OK, (await adminHttp.PatchAsJsonAsync($"/api/users/{devUser.Id}", new { enabled = true })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await devMcpClient.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 8, method = "ping" })).StatusCode);

            Assert.Equal(HttpStatusCode.NoContent, (await devHttp.DeleteAsync("/api/auth/mcp-token")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await devMcpClient.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 9, method = "ping" })).StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ProductionReadiness_McpStreamableSpec_IssueLifecycle_Validation_And_Otlp415_AllWork()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-audit-prodready-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var http = factory.CreateClient();

            // 1. HEAD /health returns 200 OK (not index.html fallback)
            using (var headReq = new HttpRequestMessage(HttpMethod.Head, "/health"))
            {
                var headResp = await http.SendAsync(headReq);
                Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            }

            // 2. OTLP protobuf returns clear 415 Unsupported Media Type
            using (var pbReq = new HttpRequestMessage(HttpMethod.Post, "/v1/logs"))
            {
                pbReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
                pbReq.Content = new ByteArrayContent([0x0a, 0x00]);
                pbReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await http.SendAsync(pbReq)).StatusCode);
            }

            // 3. Login reports usingDefaultPassword=true for default admin123
            var loginResp = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            Assert.True(loginDoc.RootElement.GetProperty("usingDefaultPassword").GetBoolean());
            var token = loginDoc.RootElement.GetProperty("token").GetString()!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            // 4. Authenticated GET /mcp returns 405 Method Not Allowed (NOT 200 HTML!), DELETE returns 204
            var mcpGet = await http.GetAsync("/mcp");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, mcpGet.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("/mcp")).StatusCode);

            // 5. MCP protocol 2025-03-26 negotiation, list_projects, -32601 unknown method, and isError=true domain error
            var initBody = await (await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { protocolVersion = "2025-03-26" }
            })).Content.ReadAsStringAsync();
            Assert.Contains("\"protocolVersion\":\"2025-03-26\"", initBody);

            var unknownMethodBody = await (await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "resources/list"
            })).Content.ReadAsStringAsync();
            Assert.Contains("-32601", unknownMethodBody);

            var missingIssueBody = await (await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "get_issue_detail", arguments = new { issueId = "nonexistent-id" } }
            })).Content.ReadAsStringAsync();
            Assert.Contains("\"isError\":true", missingIssueBody);

            var listProjBody = await (await http.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "tools/call",
                @params = new { name = "list_projects", arguments = new { } }
            })).Content.ReadAsStringAsync();
            Assert.Contains("proj-default", listProjBody);
            Assert.DoesNotContain("sl_demo_default_key_sunlog", listProjBody);

            // 6. Chinese project name generates pure ASCII slug, and DELETE unknown returns 404
            var cnProj = await (await http.PostAsJsonAsync("/api/projects", new { name = "订单支付中心" }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(cnProj);
            Assert.Matches("^[a-z0-9-]+$", cnProj!.Slug);
            Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync("/api/projects/proj-does-not-exist")).StatusCode);

            // 7. Alert bounds validation rejects invalid thresholds/windows and returns 400
            var badAlert = await http.PostAsJsonAsync("/api/alerts", new
            {
                name = "Invalid Bounds",
                projectId = "*",
                triggerType = "spikeRate",
                windowMinutes = 0,
                threshold = -5,
                cooldownMinutes = 10,
                channelType = "webhook",
                webhookUrl = "https://example.invalid/hook"
            });
            Assert.Equal(HttpStatusCode.BadRequest, badAlert.StatusCode);

            // 8. Fixed -> same release does NOT falsely regress; newer release DOES regress; reopen clears fixedInRelease
            async Task IngestReleaseErrAsync(string rel, string evId)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
                req.Headers.Add("X-SunLog-Key", cnProj.ApiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(new[]
                {
                    new { id = evId, level = "error", eventType = "error", serviceName = "pay-svc", release = rel, exceptionType = "System.InvalidOperationException", message = "Fixed regression lifecycle check" }
                }), Encoding.UTF8, "application/json");
                Assert.Equal(HttpStatusCode.Accepted, (await http.SendAsync(req)).StatusCode);
                await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();
            }

            await IngestReleaseErrAsync("1.0.0", "reg-ev-1");
            var stack = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={cnProj.Id}", SunLogJson.Default))!.Items);

            // Mark Fixed without passing fixedInRelease -> defaults to LastRelease ("1.0.0")
            var fixedStack = await (await http.PatchAsJsonAsync($"/api/issues/{stack.Id}/status", new { status = "fixed" }))
                .Content.ReadFromJsonAsync<IssueStack>(SunLogJson.Default);
            Assert.Equal("1.0.0", fixedStack!.FixedInRelease);

            // Same release 1.0.0 must NOT trigger false Regressed!
            await IngestReleaseErrAsync("1.0.0", "reg-ev-2");
            var afterSameRel = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={cnProj.Id}", SunLogJson.Default))!.Items);
            Assert.Equal(IssueStatus.Fixed, afterSameRel.Status);

            // Newer release 1.1.0 MUST trigger Regressed!
            await IngestReleaseErrAsync("1.1.0", "reg-ev-3");
            var afterNewRel = Assert.Single((await http.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={cnProj.Id}", SunLogJson.Default))!.Items);
            Assert.Equal(IssueStatus.Regressed, afterNewRel.Status);

            // Reopening clears FixedInRelease to null
            var reopened = await (await http.PatchAsJsonAsync($"/api/issues/{stack.Id}/status", new { status = "open" }))
                .Content.ReadFromJsonAsync<IssueStack>(SunLogJson.Default);
            Assert.Null(reopened!.FixedInRelease);

            // 9. UsersController rejects unknown projectIds and reports hasMcpToken
            var badUser = await http.PostAsJsonAsync("/api/users", new
            {
                username = "bad_proj_user",
                password = "Password#1",
                role = "developer",
                projectIds = new[] { "proj-nonexistent" }
            });
            Assert.Equal(HttpStatusCode.BadRequest, badUser.StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync("/api/auth/mcp-token", new { name = "Admin IDE" })).StatusCode);
            var usersList = await http.GetFromJsonAsync<List<UserProfile>>("/api/users", SunLogJson.Default);
            Assert.True(usersList!.Single(u => u.Username == "admin").HasMcpToken);

            // 10. Static SPA assets serve real JS MIME type; missing files & unknown /api paths return 404 (not index.html)
            var indexResp = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, indexResp.StatusCode);
            var indexHtml = await indexResp.Content.ReadAsStringAsync();
            var scriptMatch = System.Text.RegularExpressions.Regex.Match(indexHtml, @"src=""(/assets/[^""]+\.js)""");
            Assert.True(scriptMatch.Success, "Expected bundled JS asset script tag in index.html");

            var assetResp = await http.GetAsync(scriptMatch.Groups[1].Value);
            Assert.Equal(HttpStatusCode.OK, assetResp.StatusCode);
            Assert.Contains("javascript", assetResp.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/assets/does-not-exist-123.js")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/does-not-exist-123")).StatusCode);

            var spaRouteResp = await http.GetAsync("/logs");
            Assert.Equal(HttpStatusCode.OK, spaRouteResp.StatusCode);
            Assert.Contains("text/html", spaRouteResp.Content.Headers.ContentType?.MediaType ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class ToggleableFailingEventStore(ISunLogEventStore inner) : ISunLogEventStore
    {
        public bool FailWrites { get; set; }
        public string ProviderName => inner.ProviderName;
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);

        public Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
            => FailWrites ? throw new IOException("Simulated database outage") : inner.WriteBatchAsync(events, ct);

        public Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default)
            => FailWrites ? throw new IOException("Simulated database outage") : inner.WriteBatchIdempotentAsync(events, ct);

        public Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default) => inner.QueryEventsAsync(query, ct);
        public Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
        public Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
        public Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsAsync(projectId, hours, ct);
        public Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsForProjectsAsync(IReadOnlyCollection<string> projectIds, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsForProjectsAsync(projectIds, hours, ct);
        public Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
    }
}
