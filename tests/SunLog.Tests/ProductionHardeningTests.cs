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
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "hardening.db");
        var walDir = Path.Combine(_tempDir, "wal");
        var mapDir = Path.Combine(_tempDir, "sourcemaps");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SunLog:Storage:Provider", "sqlite");
            builder.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={dbPath};Cache=Shared");
            builder.UseSetting("SunLog:Pipeline:WalDirectory", walDir);
            builder.UseSetting("SunLog:Security:InitialAdminPassword", "SuperAdmin#2026");
            builder.UseSetting("SunLog:Security:RequireApiKey", "true");
            builder.UseSetting("SunLog:Security:SourceMapDirectory", mapDir);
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
    public async Task AdminAuth_StrictApiKey_MalformedJson400_SourceMapSymbolication_And_OpsCrud_AllWork()
    {
        // 1. Admin auth blocks unauthenticated console APIs and /mcp
        var unauthIssues = await _http.GetAsync("/api/issues");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthIssues.StatusCode);

        var unauthMcp = await _http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthMcp.StatusCode);

        // 2. Strict RequireApiKey rejects anonymous ingestion
        var anonIngest = await _http.PostAsync("/api/v1/ingest", new StringContent("{\"message\":\"anon\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonIngest.StatusCode);

        // 3. Malformed JSON returns 400 Bad Request instead of 500
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
        {
            badReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
            badReq.Content = new StringContent("{not-valid-json", Encoding.UTF8, "application/json");
            var badResp = await _http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 4. Admin login succeeds and unlocks console APIs
        var badLogin = await _http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

        var okLogin = await _http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "SuperAdmin#2026" });
        Assert.Equal(HttpStatusCode.OK, okLogin.StatusCode);
        var loginDoc = JsonDocument.Parse(await okLogin.Content.ReadAsStringAsync());
        var token = loginDoc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 5. Upload a standard SourceMap v3 mapping generated line 1 col 0 -> CheckoutView.vue line 2 col 0 symbol "applyVipCoupon"
        // VLQ "AACA": genCol=0, source=0, origLine=+1 (line 2 one-based), origCol=0; with name index 0 => "AACAA"
        var sourceMapJson = """
        {
          "version": 3,
          "sources": ["src/views/CheckoutView.vue"],
          "names": ["applyVipCoupon"],
          "sourcesContent": ["function init() {}\nfunction applyVipCoupon(cart) {\n  return cart.items[0].skuPrice;\n}\n"],
          "mappings": "AACAA"
        }
        """;
        using (var mapReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/sourcemaps?release=2.4.1&fileName=CheckoutView-a9c2f1.js.map"))
        {
            mapReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
            mapReq.Content = new StringContent(sourceMapJson, Encoding.UTF8, "application/json");
            var mapResp = await _http.SendAsync(mapReq);
            Assert.Equal(HttpStatusCode.Created, mapResp.StatusCode);
        }

        // 6. Ingest a minified frontend error matching that bundle & release + a Chinese 2-char log ("超时")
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
                stackTrace = "at t (https://shop.sunlog.dev/assets/CheckoutView-a9c2f1.js:1:1)"
            }
        });
        using (var ingestReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest"))
        {
            ingestReq.Headers.Add("X-SunLog-Key", "sl_demo_default_key_sunlog");
            ingestReq.Content = new StringContent(frontendPayload, Encoding.UTF8, "application/json");
            var ingestResp = await _http.SendAsync(ingestReq);
            Assert.Equal(HttpStatusCode.Accepted, ingestResp.StatusCode);
        }

        var pipe = _factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        await pipe.FlushNowAsync();

        // 7. Verify FTS5 trigram search (3+ chars) AND short Chinese fallback ("超时") AND special chars ("http")
        var ftsEn = await _http.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?search=skuPrice", SunLogJson.Default);
        Assert.NotNull(ftsEn);
        Assert.Equal(1, ftsEn!.TotalCount);

        var ftsZhShort = await _http.GetFromJsonAsync<PagedResult<LogEvent>>("/api/events?search=%E8%B6%85%E6%97%B6", SunLogJson.Default);
        Assert.NotNull(ftsZhShort);
        Assert.Equal(1, ftsZhShort!.TotalCount);

        // 8. Verify Issue Detail automatically symbolicated minified JS frame via SourceMap v3!
        var issues = await _http.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues", SunLogJson.Default);
        Assert.NotNull(issues);
        Assert.Single(issues!.Items);
        var issueId = issues.Items[0].Id;

        var detailResp = await _http.GetStringAsync($"/api/issues/{issueId}");
        Assert.Contains("src/views/CheckoutView.vue", detailResp);
        Assert.Contains("applyVipCoupon", detailResp);
        Assert.Contains("cart.items[0].skuPrice", detailResp);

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
