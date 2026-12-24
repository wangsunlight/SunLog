using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Pipeline;
using SunLog.Server.Mcp;
using SunLog.Server.Services;
using Xunit;

namespace SunLog.Tests;

/// <summary>
/// End-to-end interoperability tests using the official ModelContextProtocol C# SDK client
/// (<see cref="McpClient"/> + <see cref="HttpClientTransport"/>) against SunLog's built-in
/// <c>/mcp</c> Streamable HTTP server endpoint.
/// </summary>
public sealed class McpSdkInteropTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-mcpsdk-{Guid.NewGuid():N}");

    public McpSdkInteropTests()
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

    private static Task<McpClient> CreateSdkClientAsync(HttpClient httpClient, string bearerToken, string? protocolVersion = null)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = $"Bearer {bearerToken}"
                }
            },
            httpClient,
            ownsHttpClient: false);

        return McpClient.CreateAsync(transport, new McpClientOptions
        {
            ProtocolVersion = protocolVersion,
            ClientInfo = new Implementation { Name = "sunlog-sdk-interop-test", Version = "1.0.0" }
        });
    }

    [Fact]
    public async Task OfficialMcpClient_Connects_DiscoversAll10ToolsWithAnnotations_AndEnforcesRbac()
    {
        await using var factory = TestHarness.CreateFactory(_tempDir, "mcp-sdk-interop.db");
        using var adminHttp = factory.CreateClient();
        var (adminToken, _) = await TestHarness.LoginAsync(adminHttp, "admin", "admin123");
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var projA = await TestHarness.CreateProjectAsync(adminHttp, "SDK Alpha");
        var projB = await TestHarness.CreateProjectAsync(adminHttp, "SDK Beta");

        var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        pipeline.EnqueueBatch(
        [
            new LogEvent
            {
                Id = $"{projA.Id}:ev-a1", ProjectId = projA.Id, Level = LogEventLevel.Error,
                EventType = LogEventType.Error, ServiceName = "alpha-api", Environment = "production",
                TraceId = "trace-sdk-alpha", ExceptionType = "System.InvalidOperationException",
                Message = "Alpha SDK interop error"
            },
            new LogEvent
            {
                Id = $"{projB.Id}:ev-b1", ProjectId = projB.Id, Level = LogEventLevel.Error,
                EventType = LogEventType.Error, ServiceName = "beta-api", Environment = "production",
                TraceId = "trace-sdk-beta", ExceptionType = "System.TimeoutException",
                Message = "Beta SDK secret error"
            }
        ]);
        await pipeline.FlushNowAsync();

        var issueA = Assert.Single((await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={projA.Id}", SunLogJson.Default))!.Items);
        var issueB = Assert.Single((await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={projB.Id}", SunLogJson.Default))!.Items);

        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "sdk_dev",
            password = "Password#1",
            displayName = "SDK Dev",
            role = "developer",
            projectIds = new[] { projA.Id }
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "sdk_viewer",
            password = "Password#1",
            displayName = "SDK Viewer",
            role = "viewer",
            projectIds = new[] { projA.Id }
        })).StatusCode);

        using var devHttp = factory.CreateClient();
        var (devSession, _) = await TestHarness.LoginAsync(devHttp, "sdk_dev", "Password#1");
        devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devSession);
        var devMcpToken = (await (await devHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "SDK Dev Client" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        using var viewerHttp = factory.CreateClient();
        var (viewerSession, _) = await TestHarness.LoginAsync(viewerHttp, "sdk_viewer", "Password#1");
        viewerHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerSession);
        var viewerMcpToken = (await (await viewerHttp.PostAsJsonAsync("/api/auth/mcp-token", new { name = "SDK Viewer Client" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // 1. Connect official ModelContextProtocol.Client.McpClient using personal sl_mcp_* credential
        //    Verify both default latest protocol (2026-07-28) and initialize-handshake protocol (2025-11-25)
        using var transportHttp = factory.CreateClient();
        await using var devClient = await CreateSdkClientAsync(transportHttp, devMcpToken);

        Assert.NotNull(devClient.ServerInfo);
        Assert.Equal("sunlog-mcp", devClient.ServerInfo!.Name);
        Assert.Equal(SunLogVersion.Current, devClient.ServerInfo.Version);
        Assert.False(string.IsNullOrWhiteSpace(devClient.ServerInstructions));

        using var legacyHttp = factory.CreateClient();
        await using var legacyClient = await CreateSdkClientAsync(legacyHttp, devMcpToken, protocolVersion: "2025-11-25");
        Assert.Equal("sunlog-mcp", legacyClient.ServerInfo?.Name);
        await legacyClient.PingAsync();

        // 2. Discover all 10 tools + verify annotations & schemas
        var tools = await devClient.ListToolsAsync();
        Assert.Equal(10, tools.Count);

        var toolsByName = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        string[] readOnlyTools =
        [
            "list_projects", "get_dashboard_summary", "list_issues", "get_issue_detail",
            "search_logs", "get_surrounding_logs", "get_trace_timeline", "list_alerts"
        ];
        foreach (var name in readOnlyTools)
        {
            Assert.True(toolsByName.TryGetValue(name, out var tool), $"Missing tool {name}");
            Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint, $"Tool {name} should advertise ReadOnlyHint=true");
        }
        Assert.False(toolsByName["resolve_issue"].ProtocolTool.Annotations?.ReadOnlyHint);
        Assert.False(toolsByName["add_issue_comment"].ProtocolTool.Annotations?.ReadOnlyHint);

        // Verify required parameters are reflected in generated inputSchema
        var addCommentSchema = toolsByName["add_issue_comment"].ProtocolTool.InputSchema;
        var requiredFields = addCommentSchema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToHashSet();
        Assert.Contains("issueId", requiredFields);
        Assert.Contains("content", requiredFields);
        Assert.DoesNotContain("projectId", requiredFields);
        Assert.DoesNotContain("commitRef", requiredFields);

        // Verify numeric parameter schema stays clean JSON Schema (integer, without regex string-number pattern noise)
        var searchLimitSchema = toolsByName["search_logs"].ProtocolTool.InputSchema.GetProperty("properties").GetProperty("limit");
        Assert.False(searchLimitSchema.TryGetProperty("pattern", out _), $"Unexpected regex pattern in limit schema: {searchLimitSchema.GetRawText()}");

        // 3. Call list_projects -> only Alpha visible, ApiKey never leaked
        var projectsRes = await devClient.CallToolAsync("list_projects");
        Assert.False(projectsRes.IsError ?? false);
        var projectsText = Assert.IsType<TextContentBlock>(Assert.Single(projectsRes.Content)).Text;
        Assert.Contains(projA.Id, projectsText);
        Assert.DoesNotContain(projB.Id, projectsText);
        Assert.DoesNotContain(projA.ApiKey, projectsText);

        // 4. Call get_trace_timeline -> sees Alpha trace
        var traceRes = await devClient.CallToolAsync("get_trace_timeline", new Dictionary<string, object?> { ["traceId"] = "trace-sdk-alpha" });
        Assert.False(traceRes.IsError ?? false);
        var traceText = Assert.IsType<TextContentBlock>(Assert.Single(traceRes.Content)).Text;
        Assert.Contains("Alpha SDK interop error", traceText);

        // 5. Call resolve_issue on Alpha succeeds; calling on unauthorized Beta throws McpProtocolException(-32003)
        var resolveOk = await devClient.CallToolAsync("resolve_issue", new Dictionary<string, object?>
        {
            ["issueId"] = issueA.Id,
            ["status"] = "Fixed"
        });
        Assert.False(resolveOk.IsError ?? false);

        var forbiddenEx = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await devClient.CallToolAsync("resolve_issue", new Dictionary<string, object?>
            {
                ["issueId"] = issueB.Id,
                ["status"] = "Fixed"
            }));
        Assert.Equal(SunLogMcpTools.ForbiddenErrorCode, forbiddenEx.ErrorCode);

        // 6. Domain not-found returns CallToolResult with IsError = true (not protocol exception)
        var notFoundRes = await devClient.CallToolAsync("get_issue_detail", new Dictionary<string, object?>
        {
            ["issueId"] = "iss-does-not-exist"
        });
        Assert.True(notFoundRes.IsError);

        // 7. Viewer client can read Alpha issues but is denied add_issue_comment with -32003
        using var viewerTransportHttp = factory.CreateClient();
        await using var viewerClient = await CreateSdkClientAsync(viewerTransportHttp, viewerMcpToken);
        var viewerIssues = await viewerClient.CallToolAsync("list_issues");
        Assert.False(viewerIssues.IsError ?? false);
        Assert.Contains(issueA.Id, Assert.IsType<TextContentBlock>(Assert.Single(viewerIssues.Content)).Text);

        var viewerForbidden = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await viewerClient.CallToolAsync("add_issue_comment", new Dictionary<string, object?>
            {
                ["issueId"] = issueA.Id,
                ["content"] = "Viewer should not comment"
            }));
        Assert.Equal(SunLogMcpTools.ForbiddenErrorCode, viewerForbidden.ErrorCode);
    }

    [Fact]
    public async Task McpEndpoint_EnforcesPayloadLimit413_AndRequiresStreamableHttpAcceptHeader()
    {
        await using var factory = TestHarness.CreateFactory(_tempDir, "mcp-limits.db");
        using var http = factory.CreateClient();
        var (token, _) = await TestHarness.LoginAsync(http, "admin", "admin123");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Missing Accept: text/event-stream is rejected with 406 Not Acceptable per Streamable HTTP spec
        using var noAcceptResp = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.NotAcceptable, noAcceptResp.StatusCode);

        // Oversized POST body (> 512 KB) is rejected with 413 Payload Too Large
        var oversizedJson = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"pad\":\"" + new string('a', 600 * 1024) + "\"}}";
        using var bigReq = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        bigReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        bigReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        bigReq.Content = new StringContent(oversizedJson, Encoding.UTF8, "application/json");
        using var bigResp = await http.SendAsync(bigReq);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
    }
}
