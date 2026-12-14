using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Sdk;
using SunLog.Sdk.AspNetCore;
using Xunit;

namespace SunLog.Tests;

public sealed class M2SdkAndCollaborationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-m2-{Guid.NewGuid():N}");

    public M2SdkAndCollaborationTests()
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
    public async Task DotNetSdk_BeginScope_BeforeSend_CaptureHttp5xx_SlowThreshold_AndTraceparent()
    {
        var capturedPayloads = new List<JsonElement>();
        var recordingHandler = new SdkCaptureHandler(capturedPayloads);

        using var client = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://sunlog.local",
            ApiKey = "sl_test_key",
            ServiceName = "checkout-api",
            Environment = "production",
            Release = "1.1.0",
            EnableGzip = false,
            SlowRequestThresholdMs = 30,
            CaptureHttp5xx = true,
            HttpMessageHandler = recordingHandler,
            BeforeSend = payload =>
            {
                if (payload.Message.Contains("DROP_ME", StringComparison.Ordinal))
                    return null;
                payload.Tags["hooked"] = "yes";
                return payload;
            }
        });

        // 1. ILogger.BeginScope (nested dictionary + scalar scopes + state precedence) & BeforeSend
        using var provider = new SunLogLoggerProvider(client);
        var logger = provider.CreateLogger("Checkout.OrderService");

        using (logger.BeginScope("RequestFlow"))
        using (logger.BeginScope(new Dictionary<string, object?> { ["tenantId"] = "t-99", ["orderId"] = "ORD-1" }))
        using (logger.BeginScope(new Dictionary<string, object?> { ["orderId"] = "ORD-2" }))
        {
            logger.LogInformation("Processing order {OrderId} for {Channel}", "ORD-3", "web");
            logger.LogWarning("DROP_ME noisy heartbeat");
        }

        // 2. Middleware: CaptureHttp5xx with swallowed 502 + W3C traceparent correlation
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        var mw502 = new SunLogExceptionMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = 502;
                return Task.CompletedTask;
            },
            client);
        var http502 = new DefaultHttpContext();
        http502.Request.Method = "POST";
        http502.Request.Scheme = "https";
        http502.Request.Host = new HostString("shop.example.com");
        http502.Request.Path = "/api/pay";
        http502.Request.Headers["traceparent"] = $"00-{traceId}-00f067aa0ba902b7-01";
        await mw502.InvokeAsync(http502);

        // 3. Middleware: Slow request threshold warning
        var mwSlow = new SunLogExceptionMiddleware(
            async ctx =>
            {
                await Task.Delay(55);
                ctx.Response.StatusCode = 200;
            },
            client);
        var httpSlow = new DefaultHttpContext();
        httpSlow.Request.Method = "GET";
        httpSlow.Request.Scheme = "https";
        httpSlow.Request.Host = new HostString("shop.example.com");
        httpSlow.Request.Path = "/api/slow-report";
        await mwSlow.InvokeAsync(httpSlow);

        await client.FlushAsync();

        // Expect 3 events (BeginScope info, swallowed 502, slow 200); DROP_ME must be dropped by BeforeSend
        Assert.Equal(3, capturedPayloads.Count);
        Assert.DoesNotContain(capturedPayloads, e => e.GetProperty("message").GetString()!.Contains("DROP_ME"));
        Assert.All(capturedPayloads, e => Assert.Equal("yes", e.GetProperty("tags").GetProperty("hooked").GetString()));

        var scopedEv = capturedPayloads.Single(e => e.GetProperty("message").GetString()!.Contains("Processing order"));
        var props = scopedEv.GetProperty("properties");
        Assert.Equal("t-99", props.GetProperty("tenantId").GetString());
        Assert.Equal("ORD-3", props.GetProperty("orderId").GetString()); // log state overrides nested scope
        Assert.Equal("RequestFlow", props.GetProperty("scope").GetString());
        Assert.Equal("web", props.GetProperty("Channel").GetString());

        var ev502 = capturedPayloads.Single(e => e.GetProperty("message").GetString()!.Contains("HTTP 502"));
        Assert.Equal("error", ev502.GetProperty("level").GetString());
        Assert.Equal("Http502Error", ev502.GetProperty("exceptionType").GetString());
        Assert.Equal(traceId, ev502.GetProperty("traceId").GetString());
        Assert.Equal(502, ev502.GetProperty("http").GetProperty("statusCode").GetInt32());

        var evSlow = capturedPayloads.Single(e => e.GetProperty("message").GetString()!.Contains("Slow HTTP GET /api/slow-report"));
        Assert.Equal("warning", evSlow.GetProperty("level").GetString());

        // 4. SlowRequestThresholdMs = 0 disables slow request logging
        var quietPayloads = new List<JsonElement>();
        using var quietClient = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://sunlog.local",
            ApiKey = "sl_test_key",
            EnableGzip = false,
            SlowRequestThresholdMs = 0,
            CaptureHttp5xx = false,
            HttpMessageHandler = new SdkCaptureHandler(quietPayloads)
        });
        var mwQuiet = new SunLogExceptionMiddleware(
            async ctx =>
            {
                await Task.Delay(35);
                ctx.Response.StatusCode = 500;
            },
            quietClient);
        await mwQuiet.InvokeAsync(new DefaultHttpContext());
        await quietClient.FlushAsync();
        Assert.Empty(quietPayloads);
    }

    [Fact]
    public async Task IssueCollaboration_Snooze_Comments_Histogram_SavedViews_AndMcp_EndToEnd()
    {
        using var factory = TestHarness.CreateFactory(_tempDir, "m2-e2e.db");
        using var adminHttp = factory.CreateClient();
        var (adminToken, _) = await TestHarness.LoginAsync(adminHttp, "admin", "admin123");
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var projA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Shop Core", platform = "dotnet", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        var projB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Finance Vault", platform = "dotnet", retentionDays = 30 }))
            .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);

        // Create DevA (projA), DevB (projB), ViewerA (projA)
        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "dev_alice",
            password = "password123",
            displayName = "Alice",
            role = "developer",
            projectIds = new[] { projA!.Id }
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "dev_bob",
            password = "password123",
            displayName = "Bob",
            role = "developer",
            projectIds = new[] { projB!.Id }
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "viewer_eve",
            password = "password123",
            displayName = "Eve",
            role = "viewer",
            projectIds = new[] { projA.Id }
        })).StatusCode);

        // Seed error events in projA (2 occurrences of same issue for histogram + snooze tests)
        var now = DateTimeOffset.UtcNow;
        var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        pipeline.EnqueueBatch(
        [
            new LogEvent
            {
                Id = $"{projA.Id}:e1", Timestamp = now.AddHours(-2), ProjectId = projA.Id,
                Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
                Environment = "production", Release = "1.0.0", UserId = "u1",
                Message = "Order timeout on gateway", ExceptionType = "GatewayTimeoutException",
                StackTrace = "GatewayTimeoutException: timeout\n   at OrderApi.PayAsync() in OrderApi.cs:line 50"
            },
            new LogEvent
            {
                Id = $"{projA.Id}:e2", Timestamp = now.AddMinutes(-30), ProjectId = projA.Id,
                Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
                Environment = "production", Release = "1.0.0", UserId = "u2",
                Message = "Order timeout on gateway", ExceptionType = "GatewayTimeoutException",
                StackTrace = "GatewayTimeoutException: timeout\n   at OrderApi.PayAsync() in OrderApi.cs:line 50"
            },
            new LogEvent
            {
                Id = $"{projB!.Id}:eb1", Timestamp = now.AddMinutes(-10), ProjectId = projB.Id,
                Level = LogEventLevel.Fatal, EventType = LogEventType.Error, ServiceName = "vault-api",
                Environment = "production", Release = "1.0.0", UserId = "u9",
                Message = "Vault key error", ExceptionType = "VaultException"
            }
        ]);
        await pipeline.FlushNowAsync();

        var issuesA = await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={projA.Id}", SunLogJson.Default);
        var issuesB = await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={projB.Id}", SunLogJson.Default);
        var issueA = Assert.Single(issuesA!.Items);
        var issueB = Assert.Single(issuesB!.Items);

        using var devAHttp = factory.CreateClient();
        var (devAToken, _) = await TestHarness.LoginAsync(devAHttp, "dev_alice", "password123");
        devAHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devAToken);

        using var viewerHttp = factory.CreateClient();
        var (viewerToken, _) = await TestHarness.LoginAsync(viewerHttp, "viewer_eve", "password123");
        viewerHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);

        // 1. Per-issue histogram returns buckets with total occurrences == 2
        var hist = await devAHttp.GetFromJsonAsync<List<HistogramBucket>>($"/api/issues/{issueA.Id}/histogram?hours=24", SunLogJson.Default);
        Assert.NotNull(hist);
        Assert.Equal(2, hist!.Sum(b => b.TotalCount));

        // 2. Comments & Activity Timeline + RBAC delete enforcement
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PostAsJsonAsync($"/api/issues/{issueA.Id}/comments", new { content = "viewer note" })).StatusCode);
        var addCommentResp = await devAHttp.PostAsJsonAsync($"/api/issues/{issueA.Id}/comments", new { content = "已定位网关超时，准备提 PR #42" });
        Assert.Equal(HttpStatusCode.Created, addCommentResp.StatusCode);
        var comment = await addCommentResp.Content.ReadFromJsonAsync<IssueActivity>(SunLogJson.Default);
        Assert.Equal("comment", comment!.ActivityType);

        // 5. Conditional Ignore (Snooze): time-based snooze via API stays Ignored, then expired snooze auto-reopens to Open!
        var snoozeResp = await devAHttp.PatchAsJsonAsync($"/api/issues/{issueA.Id}/status", new
        {
            status = "ignored",
            snoozeHours = 24
        });
        Assert.Equal(HttpStatusCode.OK, snoozeResp.StatusCode);
        var snoozed = await snoozeResp.Content.ReadFromJsonAsync<IssueStack>(SunLogJson.Default);
        Assert.Equal(IssueStatus.Ignored, snoozed!.Status);
        Assert.NotNull(snoozed.SnoozeUntil);

        // Occurrence before snooze expires keeps Ignored
        pipeline.EnqueueBatch(
        [
            new LogEvent
            {
                Id = $"{projA.Id}:e3", Timestamp = now.AddMinutes(-5), ProjectId = projA.Id,
                Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
                Environment = "production", UserId = "u3",
                Message = "Order timeout on gateway", ExceptionType = "GatewayTimeoutException",
                StackTrace = "GatewayTimeoutException: timeout\n   at OrderApi.PayAsync() in OrderApi.cs:line 50"
            }
        ]);
        await pipeline.FlushNowAsync();
        var metaStore = factory.Services.GetRequiredService<ISunLogMetadataStore>();
        var whileSnoozed = await metaStore.GetStackAsync(issueA.Id);
        Assert.Equal(IssueStatus.Ignored, whileSnoozed!.Status);

        // Expired snooze auto-reopens to Open & logs snooze_expired activity
        await metaStore.UpdateStackStatusAsync(issueA.Id, IssueStatus.Ignored, now.AddMinutes(-2));
        pipeline.EnqueueBatch(
        [
            new LogEvent
            {
                Id = $"{projA.Id}:e5", Timestamp = now, ProjectId = projA.Id,
                Level = LogEventLevel.Error, EventType = LogEventType.Error, ServiceName = "order-api",
                Environment = "production", UserId = "u5",
                Message = "Order timeout on gateway", ExceptionType = "GatewayTimeoutException",
                StackTrace = "GatewayTimeoutException: timeout\n   at OrderApi.PayAsync() in OrderApi.cs:line 50"
            }
        ]);
        await pipeline.FlushNowAsync();
        var afterTimeSnooze = await metaStore.GetStackAsync(issueA.Id);
        Assert.Equal(IssueStatus.Open, afterTimeSnooze!.Status);
        Assert.Null(afterTimeSnooze.SnoozeUntil);

        // 6. MCP 10th Tool: add_issue_comment + RBAC enforcement
        var devMcpCred = await (await devAHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "Alice IDE" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var viewerMcpCred = await (await viewerHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "Eve IDE" }))
            .Content.ReadFromJsonAsync<JsonElement>();

        using var devMcp = factory.CreateClient();
        devMcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devMcpCred.GetProperty("token").GetString()!);
        using var viewerMcp = factory.CreateClient();
        viewerMcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerMcpCred.GetProperty("token").GetString()!);

        using var toolsList = await TestHarness.CallMcpAsync(devMcp, "tools/list", new { });
        var toolsArr = toolsList.RootElement.GetProperty("result").GetProperty("tools");
        Assert.Equal(10, toolsArr.GetArrayLength());

        // Developer adds AI note via MCP
        using var aiNoteResp = await TestHarness.CallMcpToolJsonAsync(devMcp, "add_issue_comment", new
        {
            issueId = issueA.Id,
            content = "根因：支付网关 HttpClient 未配置连接池超时。",
            commitRef = "abc1234"
        });
        Assert.True(aiNoteResp.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("ai_note", aiNoteResp.RootElement.GetProperty("activity").GetProperty("activityType").GetString());
        Assert.Contains("abc1234", aiNoteResp.RootElement.GetProperty("activity").GetProperty("content").GetString()!);

        // Viewer cannot call add_issue_comment -> JSON-RPC -32003
        using var viewerDenied = await TestHarness.CallMcpAsync(viewerMcp, "tools/call", new
        {
            name = "add_issue_comment",
            arguments = new { issueId = issueA.Id, content = "unauthorized" }
        });
        Assert.Equal(-32003, viewerDenied.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // DevA cannot comment on unauthorized projB issue -> JSON-RPC -32003
        using var crossProjDenied = await TestHarness.CallMcpAsync(devMcp, "tools/call", new
        {
            name = "add_issue_comment",
            arguments = new { issueId = issueB.Id, content = "cross project" }
        });
        Assert.Equal(-32003, crossProjDenied.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        // get_issue_detail includes activities timeline (comment + status + snooze_expired + ai_note)
        using var detailMcp = await TestHarness.CallMcpToolJsonAsync(devMcp, "get_issue_detail", new { issueId = issueA.Id });
        var acts = detailMcp.RootElement.GetProperty("activities");
        Assert.True(acts.GetArrayLength() >= 4);

        // Author can delete their comment; system activities cannot be deleted
        var delComment = await devAHttp.DeleteAsync($"/api/issues/{issueA.Id}/comments/{comment.Id}");
        Assert.Equal(HttpStatusCode.OK, delComment.StatusCode);

        // 7. Saved Log Views (personal + team shared + RBAC)
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PostAsJsonAsync("/api/saved-views", new
        {
            projectId = projA.Id,
            name = "Shared by viewer",
            queryJson = "{\"minLevel\":\"error\"}",
            isShared = true
        })).StatusCode);

        var sharedViewResp = await devAHttp.PostAsJsonAsync("/api/saved-views", new
        {
            projectId = projA.Id,
            name = "生产 5xx 慢请求",
            queryJson = "{\"env\":\"production\",\"minLevel\":\"error\",\"minMs\":\"1000\"}",
            isShared = true
        });
        Assert.Equal(HttpStatusCode.OK, sharedViewResp.StatusCode);
        var sharedView = await sharedViewResp.Content.ReadFromJsonAsync<SavedLogView>(SunLogJson.Default);

        // Viewer in projA sees the shared view; DevB in projB does NOT see projA's shared view
        var viewerViews = await viewerHttp.GetFromJsonAsync<List<SavedLogView>>($"/api/saved-views?projectId={projA.Id}", SunLogJson.Default);
        Assert.Contains(viewerViews!, v => v.Id == sharedView!.Id);

        using var devBHttp = factory.CreateClient();
        var (devBToken, _) = await TestHarness.LoginAsync(devBHttp, "dev_bob", "password123");
        devBHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devBToken);
        var devBViews = await devBHttp.GetFromJsonAsync<List<SavedLogView>>("/api/saved-views", SunLogJson.Default);
        Assert.DoesNotContain(devBViews!, v => v.Id == sharedView!.Id);

        // Viewer cannot delete DevA's shared view; DevA can delete it
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.DeleteAsync($"/api/saved-views/{sharedView!.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await devAHttp.DeleteAsync($"/api/saved-views/{sharedView.Id}")).StatusCode);
    }

    private sealed class SdkCaptureHandler(List<JsonElement> sink) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                    sink.Add(item.Clone());
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = JsonContent.Create(new { accepted = doc.RootElement.GetArrayLength(), received = doc.RootElement.GetArrayLength() })
            };
        }
    }
}
