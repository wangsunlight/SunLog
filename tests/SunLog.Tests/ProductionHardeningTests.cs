using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Pipeline;
using Xunit;

namespace SunLog.Tests;

public sealed class ProductionHardeningTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-hardening-{Guid.NewGuid():N}");
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _factory = TestHarness.CreateFactory(_tempDir, "hardening.db", new Dictionary<string, string>
        {
            ["SunLog:Security:InitialAdminPassword"] = "SuperAdmin#2026"
        });
        _http = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task AdminAuth_StrictApiKey_MalformedJson400_And_OpsCrud_AllWork()
    {
        // 1. Admin auth blocks unauthenticated console APIs and /mcp
        var unauthIssues = await _http.GetAsync("/api/issues");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthIssues.StatusCode);

        var unauthMcp = await _http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthMcp.StatusCode);

        // 2. Mandatory API key rejects anonymous ingestion across all ingestion protocols (no env switch needed)
        var anonIngest = await _http.PostAsync("/api/v1/ingest", new StringContent("{\"message\":\"anon\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonIngest.StatusCode);
        var anonOtlp = await _http.PostAsync("/v1/logs", new StringContent("{\"resourceLogs\":[]}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonOtlp.StatusCode);
        var anonClef = await _http.PostAsync("/api/events/raw", new StringContent("{\"@m\":\"anon\"}", Encoding.UTF8, "application/vnd.serilog.clef"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonClef.StatusCode);

        // 3. Admin login succeeds, fresh instance starts with 0 projects, and creating a project issues an API key
        var badLogin = await _http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        var okLogin = await _http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "SuperAdmin#2026" });
        Assert.Equal(HttpStatusCode.OK, okLogin.StatusCode);
        var loginDoc = JsonDocument.Parse(await okLogin.Content.ReadAsStringAsync());
        var token = loginDoc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var initialProjects = await _http.GetFromJsonAsync<List<ProjectInfo>>("/api/projects", SunLogJson.Default);
        Assert.NotNull(initialProjects);
        Assert.Empty(initialProjects!);

        var project = await TestHarness.CreateProjectAsync(_http, "生产压测项目");

        // Even after a project exists, anonymous ingestion without an API key is still rejected with 401
        using (var anonAfterProj = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
        {
            anonAfterProj.Content = new StringContent("{\"message\":\"anon\"}", Encoding.UTF8, "application/json");
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(anonAfterProj)).StatusCode);
        }

        // 4. Malformed JSON with a valid project key returns 400 Bad Request instead of 500
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
        {
            badReq.Headers.Add("X-SunLog-Key", project.ApiKey);
            badReq.Content = new StringContent("{not-valid-json", Encoding.UTF8, "application/json");
            var badResp = await _http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 5. Ingest a frontend error + Chinese 2-char log ("超时")
        var frontendPayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                level = "error",
                eventType = "frontend",
                serviceName = "mall-web-vue",
                release = "2.4.1",
                message = "TypeError: Cannot read properties of undefined (reading 'skuPrice') 超时测试",
                exceptionType = "TypeError",
                stackTrace = "at applyVipCoupon (https://shop.sunlog.dev/assets/CheckoutView.js:12:4)"
            }
        });
        using (var ingestReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
        {
            ingestReq.Headers.Add("X-SunLog-Key", project.ApiKey);
            ingestReq.Content = new StringContent(frontendPayload, Encoding.UTF8, "application/json");
            var ingestResp = await _http.SendAsync(ingestReq);
            Assert.Equal(HttpStatusCode.Accepted, ingestResp.StatusCode);
        }

        var pipe = _factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        await pipe.FlushNowAsync();

        // 6. Verify FTS5 trigram search (3+ chars) AND short Chinese fallback ("超时")
        var ftsEn = await _http.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?search=skuPrice", SunLogJson.Default);
        Assert.NotNull(ftsEn);
        Assert.Equal(1, ftsEn!.TotalCount);

        var ftsZhShort = await _http.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?search=%E8%B6%85%E6%97%B6", SunLogJson.Default);
        Assert.NotNull(ftsZhShort);
        Assert.Equal(1, ftsZhShort!.TotalCount);

        // 7. Verify Issue Detail returns parsed JS frame cleanly
        var issues = await _http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues", SunLogJson.Default);
        Assert.NotNull(issues);
        Assert.Single(issues!.Items);
        var issueId = issues.Items[0].Id;

        var detailResp = await _http.GetStringAsync($"/api/issues/{issueId}");
        Assert.Contains("CheckoutView.js", detailResp);
        Assert.Contains("applyVipCoupon", detailResp);

        // 9. Verify Bulk Issue Status update
        var bulkResp = await _http.PostAsJsonAsync("/api/issues/bulk-status", new { ids = new[] { issueId }, status = "fixed" });
        Assert.Equal(HttpStatusCode.OK, bulkResp.StatusCode);
        var fixedIssues = await _http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues?status=fixed", SunLogJson.Default);
        Assert.Single(fixedIssues!.Items);

        // 10. Verify CSV Export (with UTF-8 BOM)
        var csvResp = await _http.GetAsync("/api/events/export?format=csv");
        Assert.Equal(HttpStatusCode.OK, csvResp.StatusCode);
        var csvText = await csvResp.Content.ReadAsStringAsync();
        Assert.Contains("Timestamp,Level,Type,Service", csvText);
        Assert.Contains("skuPrice", csvText);

        // 11. Verify Project Key Rotation & Alert Rule Toggle
        var projResp = await _http.PostAsJsonAsync("/api/projects", new { name = "密钥轮换测试", platform = "dotnet", retentionDays = 14 });
        var createdProj = await projResp.Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        Assert.NotNull(createdProj);

        var rotResp = await _http.PostAsync($"/api/projects/{createdProj!.Id}/rotate-key", null);
        var rotatedProj = await rotResp.Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        Assert.NotNull(rotatedProj);
        Assert.NotEqual(createdProj.ApiKey, rotatedProj!.ApiKey);

        var alertResp = await _http.PostAsJsonAsync("/api/alerts", new
        {
            name = "启停测试规则",
            triggerType = "firstSeen",
            channelType = "webhook",
            webhookUrl = "https://example.invalid/hook",
            enabled = true
        });
        var savedAlert = await alertResp.Content.ReadFromJsonAsync<AlertRule>(SunLogJson.Default);
        Assert.True(savedAlert!.Enabled);

        var toggleResp = await _http.PatchAsync($"/api/alerts/{savedAlert.Id}/toggle", null);
        var toggledAlert = await toggleResp.Content.ReadFromJsonAsync<AlertRule>(SunLogJson.Default);
        Assert.False(toggledAlert!.Enabled);
    }
}
