using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Pipeline;
using SunLog.Sdk;
using Xunit;

namespace SunLog.Tests;

public sealed class ServerAndSdkE2ETests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-e2e-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "e2e.db");
        var walDir = Path.Combine(_tempDir, "wal");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SunLog:Storage:Provider", "sqlite");
            builder.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={dbPath};Cache=Shared");
            builder.UseSetting("SunLog:Pipeline:WalDirectory", walDir);
            builder.UseSetting("SunLog:Pipeline:FlushIntervalMs", "100");
            builder.UseSetting("SunLog:Security:DisableAuth", "true");
        });

        _http = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task EndToEnd_DotNetSdk_Otlp_Clef_And_McpTools_AllSucceed()
    {
        // 1. Health check
        var health = await _http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // 2. Self-developed .NET SDK ingestion (with Gzip + breadcrumbs + exception)
        await using (var sdk = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = _http.BaseAddress!.ToString().TrimEnd('/'),
            ApiKey = "sl_demo_default_key_sunlog",
            ServiceName = "e2e-order-service",
            Environment = "staging",
            Release = "3.0.0",
            EnableGzip = true,
            HttpMessageHandler = _factory.Server.CreateHandler()
        }))
        {
            sdk.BeginScopeBreadcrumbs();
            sdk.AddBreadcrumb("checkout", "Validating cart items for user #42");
            sdk.Info("Order service booted cleanly");
            try
            {
                throw new InvalidOperationException("Inventory lock failed for SKU-7788 with key sk-proj-secret1234567890abcd");
            }
            catch (Exception ex)
            {
                sdk.CaptureException(ex, userId: "usr-e2e-42");
            }
            await sdk.FlushAsync();
        }

        // 3. OpenTelemetry OTLP /v1/logs ingestion
        var otlpJson = """
        {
          "resourceLogs": [{
            "resource": { "attributes": [{ "key": "service.name", "value": { "stringValue": "otlp-worker" } }] },
            "scopeLogs": [{
              "logRecords": [{
                "severityNumber": 17,
                "traceId": "abc123otlp",
                "body": { "stringValue": "OTLP downstream connection reset" },
                "attributes": [{ "key": "exception.type", "value": { "stringValue": "System.Net.Http.HttpRequestException" } }]
              }]
            }]
          }]
        }
        """;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/v1/logs"))
        {
            req.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
            req.Content = new StringContent(otlpJson, Encoding.UTF8, "application/json");
            var otlpResp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, otlpResp.StatusCode);
        }

        // 4. Serilog / Seq CLEF /api/events/raw ingestion
        var clef = "{\"@t\":\"2026-12-12T10:00:00Z\",\"@m\":\"CLEF payment reconciled\",\"@l\":\"Warning\",\"ServiceName\":\"clef-billing\"}\n";
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw"))
        {
            req.Headers.Add("X-Seq-ApiKey", "sl_demo_default_key_sunlog");
            req.Content = new StringContent(clef, Encoding.UTF8, "application/vnd.serilog.clef");
            var clefResp = await _http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, clefResp.StatusCode);
        }

        // Deterministically drain pipeline to storage
        var pipeline = _factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        await pipeline.FlushNowAsync();

        // 5. Verify events & PII scrubbing
        var evs = await _http.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?pageSize=50", SunLogJson.Default);
        Assert.NotNull(evs);
        Assert.True(evs!.TotalCount >= 4);
        Assert.Contains(evs.Items, e => e.ServiceName == "e2e-order-service" && !e.Message.Contains("sk-proj-secret1234567890abcd"));
        Assert.Contains(evs.Items, e => e.ServiceName == "otlp-worker" && e.TraceId == "abc123otlp");
        Assert.Contains(evs.Items, e => e.ServiceName == "clef-billing");

        // 6. Verify Issues aggregation
        var issues = await _http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues", SunLogJson.Default);
        Assert.NotNull(issues);
        Assert.True(issues!.TotalCount >= 2);

        var firstIssue = issues.Items[0];

        // 7. Verify Built-in Streamable HTTP MCP Server (/mcp) without any external AI dependency
        var mcpListResp = await _http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(HttpStatusCode.OK, mcpListResp.StatusCode);
        var mcpListBody = await mcpListResp.Content.ReadAsStringAsync();
        Assert.Contains("list_issues", mcpListBody);
        Assert.Contains("get_issue_detail", mcpListBody);
        Assert.Contains("search_logs", mcpListBody);
        Assert.Contains("get_trace_timeline", mcpListBody);

        var mcpCallResp = await _http.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new { name = "list_issues", arguments = new { limit = 10 } }
        });
        Assert.Equal(HttpStatusCode.OK, mcpCallResp.StatusCode);
        var mcpCallJson = await mcpCallResp.Content.ReadAsStringAsync();
        Assert.Contains(firstIssue.Id, mcpCallJson);

        var mcpDetailResp = await _http.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "get_issue_detail", arguments = new { issueId = firstIssue.Id } }
        });
        Assert.Equal(HttpStatusCode.OK, mcpDetailResp.StatusCode);
        var mcpDetailJson = await mcpDetailResp.Content.ReadAsStringAsync();
        Assert.Contains(firstIssue.StackHash, mcpDetailJson);
    }
}
