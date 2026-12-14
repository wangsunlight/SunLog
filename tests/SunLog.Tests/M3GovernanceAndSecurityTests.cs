using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Pipeline;
using Xunit;

namespace SunLog.Tests;

public sealed class M3GovernanceAndSecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-m3-{Guid.NewGuid():N}");

    public M3GovernanceAndSecurityTests()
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
    public async Task Quota_AuditLogs_SystemSettings_PasswordPolicy_AndMetrics_EndToEnd()
    {
        using var factory = TestHarness.CreateFactory(_tempDir, "m3-e2e.db");
        using var adminHttp = factory.CreateClient();
        var (adminToken, _) = await TestHarness.LoginAsync(adminHttp, "admin", "admin123");
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        // 1. Create Project A with dailyEventQuota = 3, and Project B unlimited
        var projA = await (await adminHttp.PostAsJsonAsync("/api/projects", new
        {
            name = "Quota Shop",
            platform = "vue",
            retentionDays = 30,
            dailyEventQuota = 3
        })).Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        Assert.Equal(3, projA!.DailyEventQuota);

        var projB = await (await adminHttp.PostAsJsonAsync("/api/projects", new
        {
            name = "Secret Core",
            platform = "dotnet",
            retentionDays = 30
        })).Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);

        // 2. Daily Event Quota enforcement: first 3 events accepted (202), 4th returns HTTP 429
        using var ingestHttp = factory.CreateClient();
        ingestHttp.DefaultRequestHeaders.Add("X-SunLog-Key", projA.ApiKey);

        var batch3 = await ingestHttp.PostAsJsonAsync("/api/v1/ingest", new object[]
        {
            new { level = "info", eventType = "log", serviceName = "web", environment = "production", release = "1.0.0", userId = "u1", message = "ok 1" },
            new { level = "error", eventType = "frontend", serviceName = "web", environment = "production", release = "1.0.0", userId = "u1", message = "boom v1", exceptionType = "TypeError", stackTrace = "TypeError: boom\n at App.render (app.js:10:2)" },
            new { level = "error", eventType = "frontend", serviceName = "web", environment = "production", release = "1.1.0", userId = "u2", message = "boom v1.1", exceptionType = "RangeError", stackTrace = "RangeError: oob\n at Cart.calc (cart.js:22:4)" }
        });
        Assert.Equal(HttpStatusCode.Accepted, batch3.StatusCode);

        var overQuota = await ingestHttp.PostAsJsonAsync("/api/v1/ingest", new
        {
            level = "info",
            eventType = "log",
            serviceName = "web",
            environment = "production",
            release = "1.1.0",
            message = "exceeded event"
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, overQuota.StatusCode);

        var pipeline = factory.Services.GetRequiredService<SunLogIngestionPipeline>();
        await pipeline.FlushNowAsync();

        // 3. System Settings update & persistence
        var settingsUpdateResp = await adminHttp.PutAsJsonAsync("/api/system/settings", new
        {
            publicBaseUrl = "https://logs.example.internal"
        });
        Assert.Equal(HttpStatusCode.OK, settingsUpdateResp.StatusCode);

        // 4. Must-Change-Password policy enforcement + RBAC on issues & audit logs
        var createForced = await adminHttp.PostAsJsonAsync("/api/users", new
        {
            username = "new_dev",
            password = "InitPassword1",
            displayName = "New Dev",
            role = "developer",
            projectIds = new[] { projA.Id },
            mustChangePassword = true
        });
        Assert.Equal(HttpStatusCode.Created, createForced.StatusCode);

        using var devHttp = factory.CreateClient();
        var loginResp = await devHttp.PostAsJsonAsync("/api/auth/login", new { username = "new_dev", password = "InitPassword1" });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var loginDoc = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(loginDoc.GetProperty("user").GetProperty("mustChangePassword").GetBoolean());
        var tempToken = loginDoc.GetProperty("token").GetString()!;
        devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tempToken);

        // Blocked from business APIs until password is changed
        var blockedIssues = await devHttp.GetAsync("/api/issues");
        Assert.Equal(HttpStatusCode.Forbidden, blockedIssues.StatusCode);
        var blockedBody = await blockedIssues.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PASSWORD_CHANGE_REQUIRED", blockedBody.GetProperty("code").GetString());

        // Change password clears flag and returns fresh token
        var changeResp = await devHttp.PostAsJsonAsync("/api/auth/change-password", new
        {
            oldPassword = "InitPassword1",
            newPassword = "StrongNewPassword#2"
        });
        Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);
        var changeDoc = await changeResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(changeDoc.GetProperty("user").GetProperty("mustChangePassword").GetBoolean());
        devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", changeDoc.GetProperty("token").GetString()!);

        // Now allowed to access projA issues, and still denied admin audit logs
        var devIssuesResp = await devHttp.GetAsync($"/api/issues?projectId={projA.Id}");
        Assert.Equal(HttpStatusCode.OK, devIssuesResp.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/issues?projectId={projB!.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync("/api/system/audit-logs")).StatusCode);

        // 5. Governance Audit Logs recorded across mutations + export
        var rotateResp = await adminHttp.PostAsync($"/api/projects/{projA.Id}/rotate-key", null);
        Assert.Equal(HttpStatusCode.OK, rotateResp.StatusCode);
        var exportResp = await adminHttp.GetAsync($"/api/events/export?format=json&projectId={projA.Id}");
        Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);

        var auditPage = await adminHttp.GetFromJsonAsync<PagedResult<AuditLogRecord>>("/api/system/audit-logs?pageSize=50", SunLogJson.Default);
        Assert.NotNull(auditPage);
        var actions = auditPage!.Items.Select(a => a.Action).ToHashSet();
        Assert.Contains("project.create", actions);
        Assert.Contains("project.rotate_key", actions);
        Assert.Contains("user.create", actions);
        Assert.Contains("auth.change_password", actions);
        Assert.Contains("system.settings_update", actions);
        Assert.Contains("logs.export", actions);

        // 6. Prometheus /metrics endpoint: rejects anonymous & non-admin, succeeds for admin
        using var anonHttp = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonHttp.GetAsync("/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await devHttp.GetAsync("/metrics")).StatusCode);

        var metricsResp = await adminHttp.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
        Assert.Contains("text/plain", metricsResp.Content.Headers.ContentType!.MediaType);
        var metricsText = await metricsResp.Content.ReadAsStringAsync();
        Assert.Contains("sunlog_up 1", metricsText);
        Assert.Contains("sunlog_pipeline_quota_dropped_events_total 1", metricsText);
        Assert.Contains("sunlog_issues_open_total", metricsText);
    }
}
