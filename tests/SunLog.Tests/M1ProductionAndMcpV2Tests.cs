using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

public sealed class M1ProductionAndMcpV2Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-m1-{Guid.NewGuid():N}");

    public M1ProductionAndMcpV2Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // ignore cleanup locks on Windows
        }
    }

    [Fact]
    public async Task AlertEngine_FiltersSigningsDeepLinks_AndDeliveryHistory()
    {
        var dbPath = Path.Combine(_tempDir, "alert-m1.db");
        using var store = new SqliteSunLogStorage($"Data Source={dbPath};Cache=Shared");
        await store.InitializeAsync();

        var captured = new List<(string Url, string Body, string? SigHeader)>();
        var mockHandler = new RecordingHandler(captured);
        using var http = new HttpClient(mockHandler);

        var engine = new AlertEngine(
            store,
            http,
            NullLogger<AlertEngine>.Instance,
            allowPrivateWebhooks: true,
            publicBaseUrl: "https://log.example.com/");

        var feishuRule = new AlertRule
        {
            Id = "alr-feishu",
            ProjectId = "proj-default",
            Name = "Prod Pay Error Feishu",
            TriggerType = AlertTriggerType.FirstSeen,
            ChannelType = "feishu",
            WebhookUrl = "https://hooks.example.com/feishu",
            WebhookSecret = "feishu_secret_xyz",
            Environment = "production",
            MinLevel = LogEventLevel.Error,
            ServiceName = "pay-api",
            Enabled = true
        };
        var dingRule = new AlertRule
        {
            Id = "alr-ding",
            ProjectId = "proj-default",
            Name = "Prod Pay DingTalk",
            TriggerType = AlertTriggerType.FirstSeen,
            ChannelType = "dingtalk",
            WebhookUrl = "https://hooks.example.com/dingtalk?access_token=abc",
            WebhookSecret = "SEC_ding_secret_123",
            Environment = "production",
            Enabled = true
        };
        var webhookRule = new AlertRule
        {
            Id = "alr-webhook",
            ProjectId = "proj-default",
            Name = "Prod Generic HMAC",
            TriggerType = AlertTriggerType.FirstSeen,
            ChannelType = "webhook",
            WebhookUrl = "https://hooks.example.com/generic",
            WebhookSecret = "generic_hmac_key",
            Environment = "production",
            Enabled = true
        };
        await store.UpsertAlertRuleAsync(feishuRule);
        await store.UpsertAlertRuleAsync(dingRule);
        await store.UpsertAlertRuleAsync(webhookRule);

        // Non-matching staging & warning & other-service issues must NOT trigger
        var stagingStack = new IssueStack
        {
            Id = "iss-staging", ProjectId = "proj-default", StackHash = "h1", Title = "Staging boom",
            Culprit = "Pay.Run", ServiceName = "pay-api", Environment = "staging", Level = LogEventLevel.Error
        };
        var warningStack = new IssueStack
        {
            Id = "iss-warn", ProjectId = "proj-default", StackHash = "h2", Title = "Prod warn",
            Culprit = "Pay.Run", ServiceName = "pay-api", Environment = "production", Level = LogEventLevel.Warning
        };
        var otherServiceStack = new IssueStack
        {
            Id = "iss-other", ProjectId = "proj-default", StackHash = "h3", Title = "Order boom",
            Culprit = "Order.Run", ServiceName = "order-api", Environment = "production", Level = LogEventLevel.Error
        };
        await engine.EvaluateAsync([
            new StackUpsertResult(stagingStack, IsNew: true),
            new StackUpsertResult(warningStack, IsNew: true)
        ]);
        await Task.Delay(150);

        // Staging skipped all 3 rules; warning skipped feishu (MinLevel=Error) but fired ding + webhook
        Assert.Equal(2, captured.Count);
        captured.Clear();

        // Matching production pay-api Error triggers all 3 rules
        var prodStack = new IssueStack
        {
            Id = "iss-prod-pay", ProjectId = "proj-default", StackHash = "h4", Title = "Payment timeout",
            Culprit = "PayService.Charge", ServiceName = "pay-api", Environment = "production", Level = LogEventLevel.Error
        };
        await engine.EvaluateAsync([new StackUpsertResult(prodStack, IsNew: true)]);

        // Wait for async fire-and-forget dispatch & delivery recording
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (captured.Count < 3 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(30);

        Assert.Equal(3, captured.Count);

        var feishuReq = captured.Single(c => c.Url.Contains("/feishu"));
        using (var doc = JsonDocument.Parse(feishuReq.Body))
        {
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("timestamp").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("sign").GetString()));
            var text = doc.RootElement.GetProperty("content").GetProperty("text").GetString()!;
            Assert.Contains("https://log.example.com/?tab=issues&projectId=proj-default&issueId=iss-prod-pay", text);
        }

        var dingReq = captured.Single(c => c.Url.Contains("/dingtalk"));
        Assert.Contains("&timestamp=", dingReq.Url);
        Assert.Contains("&sign=", dingReq.Url);
        Assert.Contains("https://log.example.com/?tab=issues&projectId=proj-default&issueId=iss-prod-pay", dingReq.Body);

        var genericReq = captured.Single(c => c.Url.Contains("/generic"));
        var expectedSig = AlertPayloadFormatter.ComputeGenericWebhookSignature("generic_hmac_key", Encoding.UTF8.GetBytes(genericReq.Body));
        Assert.Equal(expectedSig, genericReq.SigHeader);
        Assert.Contains("https://log.example.com/?tab=issues&projectId=proj-default&issueId=iss-prod-pay", genericReq.Body);

        // Verify delivery history persisted
        var deliveries = await store.QueryAlertDeliveriesAsync(new AlertDeliveryQuery { ProjectId = "proj-default", PageSize = 20 });
        Assert.True(deliveries.TotalCount >= 5);
        Assert.Contains(deliveries.Items, d => d.RuleId == "alr-feishu" && d.IssueId == "iss-prod-pay" && d.Success && d.StatusCode == 200);

        // Verify other-service does NOT match feishu rule with ServiceName="pay-api"
        captured.Clear();
        await engine.EvaluateAsync([new StackUpsertResult(otherServiceStack, IsNew: true)]);
        await Task.Delay(150);
        Assert.DoesNotContain(captured, c => c.Url.Contains("/feishu"));
    }

    [Fact]
    public async Task AlertsApi_SecretsMasked_PreservedOnEdit_AndDeliveriesScopedByRbac()
    {
        using var factory = TestHarness.CreateFactory(_tempDir, "alerts-api.db", new Dictionary<string, string>
        {
            ["SunLog:Security:AllowPrivateAlertWebhooks"] = "true"
        });
        using var adminHttp = factory.CreateClient();
        var (adminToken, _) = await TestHarness.LoginAsync(adminHttp, "admin", "admin123");
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var projA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Alpha", platform = "dotnet", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        var projB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Beta", platform = "vue", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);

        // Create alert with webhookSecret
        var createResp = await adminHttp.PostAsJsonAsync("/api/alerts", new
        {
            name = "Alpha Prod Alert",
            projectId = projA!.Id,
            triggerType = "firstSeen",
            channelType = "feishu",
            webhookUrl = "https://example.invalid/hook",
            webhookSecret = "super_secret_bot_key",
            environment = "production",
            minLevel = "error",
            serviceName = "alpha-api",
            enabled = true
        });
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<AlertRule>(SunLogJson.Default);
        Assert.NotNull(created);
        Assert.NotEqual("super_secret_bot_key", created!.WebhookSecret);
        Assert.Contains("•••", created.WebhookSecret);
        Assert.Equal("production", created.Environment);
        Assert.Equal(LogEventLevel.Error, created.MinLevel);
        Assert.Equal("alpha-api", created.ServiceName);

        // Verify stored secret preserved when editing without resending webhookSecret
        var updateResp = await adminHttp.PostAsJsonAsync("/api/alerts", new
        {
            id = created.Id,
            name = "Alpha Prod Alert Renamed",
            projectId = projA.Id,
            triggerType = "firstSeen",
            channelType = "feishu",
            webhookUrl = "https://example.invalid/hook",
            environment = "production",
            minLevel = "error",
            serviceName = "alpha-api",
            enabled = true
        });
        Assert.Equal(HttpStatusCode.OK, updateResp.StatusCode);
        var meta = factory.Services.GetRequiredService<ISunLogMetadataStore>();
        var rawRule = (await meta.GetAlertRulesAsync(projA.Id)).Single(r => r.Id == created.Id);
        Assert.Equal("super_secret_bot_key", rawRule.WebhookSecret);

        // Verify explicit clearWebhookSecret clears stored secret
        var clearResp = await adminHttp.PostAsJsonAsync("/api/alerts", new
        {
            id = created.Id,
            name = "Alpha Prod Alert Renamed",
            projectId = projA.Id,
            triggerType = "firstSeen",
            channelType = "feishu",
            webhookUrl = "https://example.invalid/hook",
            clearWebhookSecret = true,
            enabled = true
        });
        Assert.Equal(HttpStatusCode.OK, clearResp.StatusCode);
        rawRule = (await meta.GetAlertRulesAsync(projA.Id)).Single(r => r.Id == created.Id);
        Assert.Null(rawRule.WebhookSecret);

        // Seed delivery records in both projA and projB
        await meta.RecordAlertDeliveryAsync(new AlertDeliveryRecord
        {
            RuleId = created.Id, RuleName = "Alpha Rule", ProjectId = projA.Id,
            IssueId = "iss-a", IssueTitle = "Alpha error", ChannelType = "feishu",
            TriggerReason = "首次出现", Success = true, StatusCode = 200, Message = "ok"
        });
        await meta.RecordAlertDeliveryAsync(new AlertDeliveryRecord
        {
            RuleId = "alr-b", RuleName = "Beta Rule", ProjectId = projB!.Id,
            IssueId = "iss-b", IssueTitle = "Beta error", ChannelType = "dingtalk",
            TriggerReason = "首次出现", Success = false, StatusCode = 500, Message = "fail"
        });

        // Create developer scoped only to projA
        var createDev = await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "dev_a",
            password = "password123",
            displayName = "Dev A",
            role = "developer",
            projectIds = new[] { projA.Id }
        });
        Assert.Equal(HttpStatusCode.Created, createDev.StatusCode);

        using var devHttp = factory.CreateClient();
        var (devToken, _) = await TestHarness.LoginAsync(devHttp, "dev_a", "password123");
        devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devToken);

        var devDeliveries = await devHttp.GetFromJsonAsync<PagedResult<AlertDeliveryRecord>>("/api/alerts/deliveries", SunLogJson.Default);
        Assert.NotNull(devDeliveries);
        Assert.Single(devDeliveries!.Items);
        Assert.Equal(projA.Id, devDeliveries.Items[0].ProjectId);

        var forbiddenB = await devHttp.GetAsync($"/api/alerts/deliveries?projectId={projB.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenB.StatusCode);
    }

    [Fact]
    public async Task McpV2_All10Tools_And_Analytics_Surrounding_SystemApi_EndToEnd()
    {
        using var factory = TestHarness.CreateFactory(_tempDir, "m1-e2e.db");
        using var adminHttp = factory.CreateClient();
        var (adminToken, _) = await TestHarness.LoginAsync(adminHttp, "admin", "admin123");
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var projA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Order Center", platform = "dotnet", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        var projB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Secret Billing", platform = "vue", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);

        // Seed rich multi-release / multi-environment events in projA and projB
        var now = DateTimeOffset.UtcNow;
        var anchorTime = now.AddMinutes(-5);
        var evBefore = new LogEvent
        {
            Id = $"{projA!.Id}:evt-before", Timestamp = anchorTime.AddSeconds(-4), ProjectId = projA.Id,
            Level = LogEventLevel.Info, EventType = LogEventType.Log, ServiceName = "order-api",
            Environment = "production", Release = "1.0.0", UserId = "u-42", DurationMs = 120,
            Message = "Start processing order #888"
        };
        var evAnchor = new LogEvent
        {
            Id = $"{projA.Id}:evt-anchor", Timestamp = anchorTime, ProjectId = projA.Id,
            Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
            Environment = "production", Release = "1.0.0", UserId = "u-42", DurationMs = 2150,
            Message = "Database deadlock on order #888", ExceptionType = "SqlDeadlockException",
            StackTrace = "SqlDeadlockException: deadlock\n   at OrderService.SaveAsync() in OrderService.cs:line 88"
        };
        var evAfter = new LogEvent
        {
            Id = $"{projA.Id}:evt-after", Timestamp = anchorTime.AddSeconds(3), ProjectId = projA.Id,
            Level = LogEventLevel.Warning, EventType = LogEventType.Log, ServiceName = "order-api",
            Environment = "production", Release = "1.0.0", UserId = "u-42", DurationMs = 30,
            Message = "Rollback completed for order #888"
        };
        var evStaging = new LogEvent
        {
            Id = $"{projA.Id}:evt-staging", Timestamp = now.AddMinutes(-2), ProjectId = projA.Id,
            Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "staging-worker",
            Environment = "staging", Release = "1.0.0", UserId = "u-qa", DurationMs = 50,
            Message = "Staging smoke error", ExceptionType = "StagingOnlyException"
        };
        var evProjB = new LogEvent
        {
            Id = $"{projB!.Id}:evt-b", Timestamp = now.AddMinutes(-1), ProjectId = projB.Id,
            Level = LogEventLevel.Fatal, EventType = LogEventType.Error, ServiceName = "billing-api",
            Environment = "production", Release = "1.0.0", UserId = "u-vip", DurationMs = 400,
            Message = "Billing secret crash", ExceptionType = "BillingFatalException"
        };

        var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        pipeline.EnqueueBatch([evBefore, evAnchor, evAfter, evStaging, evProjB]);
        await pipeline.FlushNowAsync();

        // Mark evAnchor's issue Fixed, then ingest another occurrence + a brand new issue
        var issues100 = await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>(
            $"/api/issues?projectId={projA.Id}&environment=production&sortBy=affected_users", SunLogJson.Default);
        Assert.NotNull(issues100);
        var deadlockIssue = Assert.Single(issues100!.Items);
        var fixResp = await adminHttp.PatchAsJsonAsync($"/api/issues/{deadlockIssue.Id}/status", new { status = "fixed" });
        Assert.Equal(HttpStatusCode.OK, fixResp.StatusCode);

        var evRepeat = evAnchor with
        {
            Id = $"{projA.Id}:evt-repeat",
            Timestamp = now.AddMinutes(-1),
            UserId = "u-99"
        };
        var evNewIssue = new LogEvent
        {
            Id = $"{projA.Id}:evt-new-issue", Timestamp = now.AddSeconds(-30), ProjectId = projA.Id,
            Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
            Environment = "production", UserId = "u-77", DurationMs = 95,
            Message = "NullReference in coupon calculator", ExceptionType = "NullReferenceException",
            StackTrace = "NullReferenceException: null\n   at CouponEngine.Apply() in CouponEngine.cs:line 12"
        };
        pipeline.EnqueueBatch([evRepeat, evNewIssue]);
        await pipeline.FlushNowAsync();

        // 1. Analytics: environments + real time-windowed service hotspots + environment-filtered dashboard
        var envs = await adminHttp.GetFromJsonAsync<List<string>>($"/api/analytics/environments?projectId={projA.Id}", SunLogJson.Default);
        Assert.Contains("production", envs!);
        Assert.Contains("staging", envs!);

        var prodHotspots = await adminHttp.GetFromJsonAsync<List<ServiceHotspotItem>>(
            $"/api/analytics/services?projectId={projA.Id}&hours=24&environment=production", SunLogJson.Default);
        Assert.NotNull(prodHotspots);
        Assert.Single(prodHotspots!);
        Assert.Equal("order-api", prodHotspots[0].ServiceName);
        Assert.Equal(3, prodHotspots[0].ErrorEvents);

        var prodDash = await adminHttp.GetFromJsonAsync<DashboardStats>(
            $"/api/dashboard?projectId={projA.Id}&hours=24&environment=production", SunLogJson.Default);
        Assert.Equal(3, prodDash!.ErrorEvents24h);
        Assert.Equal(1, prodDash.OpenIssuesCount);

        // 2. Surrounding logs REST API
        var surr = await adminHttp.GetFromJsonAsync<JsonElement>($"/api/events/{Uri.EscapeDataString(evAnchor.Id)}/surrounding?windowSeconds=30", SunLogJson.Default);
        var surrItems = surr.GetProperty("items");
        Assert.Equal(3, surrItems.GetArrayLength());
        Assert.Equal(evBefore.Id, surrItems[0].GetProperty("id").GetString());
        Assert.Equal(evAnchor.Id, surrItems[1].GetProperty("id").GetString());
        Assert.Equal(evAfter.Id, surrItems[2].GetProperty("id").GetString());

        // 3. Project test-event from console
        var testEvResp = await adminHttp.PostAsync($"/api/projects/{projA.Id}/test-event", null);
        Assert.Equal(HttpStatusCode.OK, testEvResp.StatusCode);

        // 4. System storage, settings update, and manual retention purge
        var setResp = await adminHttp.PutAsJsonAsync("/api/system/settings", new { publicBaseUrl = "https://sunlog.internal.io/" });
        Assert.Equal(HttpStatusCode.OK, setResp.StatusCode);
        var sysInfo = await adminHttp.GetFromJsonAsync<JsonElement>("/api/system/storage", SunLogJson.Default);
        Assert.Equal("sqlite", sysInfo.GetProperty("topology").GetProperty("provider").GetString());
        Assert.Equal("healthy", sysInfo.GetProperty("health").GetProperty("status").GetString());
        Assert.True(sysInfo.GetProperty("health").GetProperty("healthy").GetBoolean());
        Assert.Equal("https://sunlog.internal.io", sysInfo.GetProperty("settings").GetProperty("publicBaseUrl").GetString());

        var healthInfo = await adminHttp.GetFromJsonAsync<JsonElement>("/health", SunLogJson.Default);
        Assert.Equal(SunLog.Server.Services.SunLogVersion.Current, healthInfo.GetProperty("version").GetString());
        Assert.Equal("sqlite", healthInfo.GetProperty("provider").GetString());

        var purgeResp = await adminHttp.PostAsync("/api/system/purge", null);
        Assert.Equal(HttpStatusCode.OK, purgeResp.StatusCode);

        // 5. Create dev user scoped ONLY to projA and generate personal MCP token
        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "mcp_dev",
            password = "password123",
            displayName = "MCP Dev",
            role = "developer",
            projectIds = new[] { projA.Id }
        })).StatusCode);

        using var devHttp = factory.CreateClient();
        var (devToken, _) = await TestHarness.LoginAsync(devHttp, "mcp_dev", "password123");
        devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devToken);

        // Dev cannot access admin system endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync("/api/system/storage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.PostAsync("/api/system/purge", null)).StatusCode);

        // Dev cannot inspect projB surrounding logs
        Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/events/{Uri.EscapeDataString(evProjB.Id)}/surrounding")).StatusCode);

        var mcpCredDoc = await (await devHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "IDE Dev" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var mcpToken = mcpCredDoc.GetProperty("token").GetString()!;

        using var mcpClient = factory.CreateClient();
        mcpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", mcpToken);

        // Verify initialize exposes dynamic server version and tools/list exposes all M1+ MCP 2.0 tools
        using var initResp = await TestHarness.CallMcpAsync(mcpClient, "initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "sunlog-test", version = "1.0.0" }
        });
        Assert.Equal(SunLog.Server.Services.SunLogVersion.Current,
            initResp.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());

        using var listResp = await TestHarness.CallMcpAsync(mcpClient, "tools/list", new { });
        var tools = listResp.RootElement.GetProperty("result").GetProperty("tools");
        Assert.True(tools.GetArrayLength() >= 10);

        // Test get_dashboard_summary
        using var dashMcp = await TestHarness.CallMcpToolJsonAsync(mcpClient, "get_dashboard_summary", new { environment = "production", hours = 24 });
        Assert.Equal(3, dashMcp.RootElement.GetProperty("errorEvents").GetInt64());
        Assert.Equal(1, dashMcp.RootElement.GetProperty("openIssuesCount").GetInt64());
        Assert.Equal("order-api", dashMcp.RootElement.GetProperty("serviceHotspots")[0].GetProperty("serviceName").GetString());

        // Test upgraded search_logs (userId + minDurationMs + fromUtc/toUtc + environment)
        using var searchMcp = await TestHarness.CallMcpToolJsonAsync(mcpClient, "search_logs", new
        {
            environment = "production",
            userId = "u-42",
            minDurationMs = 1500,
            fromUtc = anchorTime.AddMinutes(-2).ToString("O"),
            toUtc = anchorTime.AddMinutes(2).ToString("O")
        });
        Assert.Equal(1, searchMcp.RootElement.GetProperty("totalCount").GetInt64());
        Assert.Equal(evAnchor.Id, searchMcp.RootElement.GetProperty("items")[0].GetProperty("id").GetString());

        // Test get_surrounding_logs (allowed for projA, denied for projB)
        using var surrMcp = await TestHarness.CallMcpToolJsonAsync(mcpClient, "get_surrounding_logs", new { eventId = evAnchor.Id, windowSeconds = 30 });
        Assert.Equal(3, surrMcp.RootElement.GetProperty("count").GetInt32());

        using var deniedSurr = await TestHarness.CallMcpAsync(mcpClient, "tools/call", new { name = "get_surrounding_logs", arguments = new { eventId = evProjB.Id } });
        Assert.Equal(-32003, deniedSurr.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // Test list_alerts never exposes webhookUrl or webhookSecret
        await adminHttp.PostAsJsonAsync("/api/alerts", new
        {
            name = "MCP Safe Alert",
            projectId = projA.Id,
            triggerType = "firstSeen",
            channelType = "feishu",
            webhookUrl = "https://open.feishu.cn/open-apis/bot/v2/hook/secret-token",
            webhookSecret = "hidden_secret",
            enabled = true
        });
        using var alertsMcp = await TestHarness.CallMcpToolJsonAsync(mcpClient, "list_alerts", new { includeDeliveries = true });
        var rawAlertsJson = alertsMcp.RootElement.GetRawText();
        Assert.DoesNotContain("secret-token", rawAlertsJson);
        Assert.DoesNotContain("hidden_secret", rawAlertsJson);
        Assert.Equal(1, alertsMcp.RootElement.GetProperty("rules").GetArrayLength());
        Assert.True(alertsMcp.RootElement.GetProperty("rules")[0].GetProperty("hasWebhookSecret").GetBoolean());
    }

    private sealed class RecordingHandler(List<(string Url, string Body, string? SigHeader)> records) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var sig = request.Headers.TryGetValues("X-SunLog-Signature", out var vals) ? vals.FirstOrDefault() : null;
            lock (records)
            {
                records.Add((request.RequestUri?.ToString() ?? string.Empty, body, sig));
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        }
    }
}
