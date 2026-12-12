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
using SunLog.Pipeline;
using Xunit;

namespace SunLog.Tests;

public sealed class UserAuthAndRbacTests
{
    private static WebApplicationFactory<Program> CreateFactory(string tempDir)
    {
        Directory.CreateDirectory(tempDir);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("SunLog:Storage:Provider", "sqlite");
            b.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={Path.Combine(tempDir, "rbac.db")};Cache=Shared");
            b.UseSetting("SunLog:Pipeline:WalDirectory", Path.Combine(tempDir, "wal"));
            b.UseSetting("SunLog:Security:TokenSecret", "test-rbac-secret-32-chars-minimum!");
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
    public async Task DefaultAdmin_Login_Me_And_ChangePassword_Works()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-rbac-auth-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var http = factory.CreateClient();

            // Unauthenticated check
            var unauth = await http.GetAsync("/api/issues");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            var status = await http.GetStringAsync("/api/auth/status");
            Assert.Contains("\"authRequired\":true", status);
            Assert.Contains("\"authenticated\":false", status);

            // Default seeded admin / admin123 works
            var (token, admin) = await LoginAsync(http, "admin", "admin123");
            Assert.Equal("admin", admin.Username);
            Assert.Equal(UserRole.Admin, admin.Role);

            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var me = await http.GetFromJsonAsync<UserProfile>("/api/auth/me", SunLogJson.Default);
            Assert.NotNull(me);
            Assert.Equal("admin", me!.Username);

            // Change password validates old password
            var badPwd = await http.PostAsJsonAsync("/api/auth/change-password", new { oldPassword = "wrong", newPassword = "NewPassword#2026" });
            Assert.Equal(HttpStatusCode.BadRequest, badPwd.StatusCode);

            var okPwd = await http.PostAsJsonAsync("/api/auth/change-password", new { oldPassword = "admin123", newPassword = "NewPassword#2026" });
            Assert.Equal(HttpStatusCode.OK, okPwd.StatusCode);

            // Old password fails, new password succeeds
            var oldLogin = await http.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin123" });
            Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

            var (newToken, _) = await LoginAsync(http, "admin", "NewPassword#2026");
            Assert.False(string.IsNullOrWhiteSpace(newToken));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task RbacRoles_And_PerProjectIsolation_AreStrictlyEnforced_AcrossConsoleAndMcp()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-rbac-scope-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var adminHttp = factory.CreateClient();
            var (adminToken, _) = await LoginAsync(adminHttp, "admin", "admin123");
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // Create two projects
            var pA = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Alpha API", platform = "dotnet", retentionDays = 30 }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            var pB = await (await adminHttp.PostAsJsonAsync("/api/projects", new { name = "Beta Web", platform = "vue", retentionDays = 30 }))
                .Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
            Assert.NotNull(pA);
            Assert.NotNull(pB);

            // Ingest one error event into each project
            async Task IngestErrorAsync(string apiKey, string svc, string msg)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ingest");
                req.Headers.Add("X-SunLog-Key", apiKey);
                req.Content = new StringContent(JsonSerializer.Serialize(new[]
                {
                    new { level = "error", eventType = "error", serviceName = svc, message = msg, exceptionType = "System.InvalidOperationException" }
                }), Encoding.UTF8, "application/json");
                var resp = await adminHttp.SendAsync(req);
                Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            }

            await IngestErrorAsync(pA!.ApiKey, "alpha-svc", "Alpha secret payment error");
            await IngestErrorAsync(pB!.ApiKey, "beta-svc", "Beta frontend render crash");
            await factory.Services.GetRequiredService<SunLogIngestionPipeline>().FlushNowAsync();

            var issuesA = await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pA.Id}", SunLogJson.Default);
            var issuesB = await adminHttp.GetFromJsonAsync<PagedResult<IssueStack>>($"/api/issues?projectId={pB.Id}", SunLogJson.Default);
            var issueA = Assert.Single(issuesA!.Items);
            var issueB = Assert.Single(issuesB!.Items);

            // Admin creates scoped Developer (Project A) and scoped Viewer (Project B)
            var devResp = await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "dev_alpha",
                password = "DevPassword#1",
                displayName = "Alpha Dev",
                role = "developer",
                projectIds = new[] { pA.Id }
            });
            Assert.Equal(HttpStatusCode.Created, devResp.StatusCode);

            var viewerResp = await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "viewer_beta",
                password = "ViewerPassword#1",
                displayName = "Beta Viewer",
                role = "viewer",
                projectIds = new[] { pB.Id }
            });
            Assert.Equal(HttpStatusCode.Created, viewerResp.StatusCode);

            // ---------------- Developer (Project A only) ----------------
            using var devHttp = factory.CreateClient();
            var (devToken, devProfile) = await LoginAsync(devHttp, "dev_alpha", "DevPassword#1");
            Assert.Equal(UserRole.Developer, devProfile.Role);
            devHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devToken);

            // Sees only Project A with plaintext API key
            var devProjects = await devHttp.GetFromJsonAsync<List<ProjectInfo>>("/api/projects", SunLogJson.Default);
            var onlyA = Assert.Single(devProjects!);
            Assert.Equal(pA.Id, onlyA.Id);
            Assert.Equal(pA.ApiKey, onlyA.ApiKey);

            // Unfiltered issues/events return only Project A
            var devIssues = await devHttp.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues", SunLogJson.Default);
            Assert.Single(devIssues!.Items);
            Assert.Equal(issueA.Id, devIssues.Items[0].Id);

            // Explicitly querying Project B returns 403 Forbidden
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/issues?projectId={pB.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/events?projectId={pB.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/dashboard?projectId={pB.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync($"/api/issues/{issueB.Id}")).StatusCode);

            // Can mutate Issue A, forbidden on Issue B
            Assert.Equal(HttpStatusCode.OK, (await devHttp.PatchAsJsonAsync($"/api/issues/{issueA.Id}/status", new { status = "fixed" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.PatchAsJsonAsync($"/api/issues/{issueB.Id}/status", new { status = "fixed" })).StatusCode);

            // Cannot access Admin endpoints (users, project creation, global '*' alert rule)
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.GetAsync("/api/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.PostAsJsonAsync("/api/projects", new { name = "Rogue" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await devHttp.PostAsJsonAsync("/api/alerts", new { name = "Global", projectId = "*", webhookUrl = "https://example.invalid" })).StatusCode);

            // Can create alert rule scoped to Project A
            var devAlertResp = await devHttp.PostAsJsonAsync("/api/alerts", new { name = "Alpha Rule", projectId = pA.Id, webhookUrl = "https://example.invalid" });
            Assert.Equal(HttpStatusCode.OK, devAlertResp.StatusCode);

            // MCP respects Developer project scope
            var devMcpList = await devHttp.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = "list_issues", arguments = new { limit = 20 } }
            });
            var devMcpBody = await devMcpList.Content.ReadAsStringAsync();
            Assert.Contains(issueA.Id, devMcpBody);
            Assert.DoesNotContain(issueB.Id, devMcpBody);

            var devMcpResolveB = await devHttp.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new { name = "resolve_issue", arguments = new { issueId = issueB.Id } }
            });
            var devMcpResolveBBody = await devMcpResolveB.Content.ReadAsStringAsync();
            Assert.Contains("-32003", devMcpResolveBBody);

            // ---------------- Viewer (Project B read-only) ----------------
            using var viewerHttp = factory.CreateClient();
            var (viewerToken, viewerProfile) = await LoginAsync(viewerHttp, "viewer_beta", "ViewerPassword#1");
            Assert.Equal(UserRole.Viewer, viewerProfile.Role);
            viewerHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", viewerToken);

            // Sees only Project B and API key is masked
            var viewerProjects = await viewerHttp.GetFromJsonAsync<List<ProjectInfo>>("/api/projects", SunLogJson.Default);
            var onlyB = Assert.Single(viewerProjects!);
            Assert.Equal(pB.Id, onlyB.Id);
            Assert.NotEqual(pB.ApiKey, onlyB.ApiKey);
            Assert.Contains("•••", onlyB.ApiKey);

            // Sees only Issue B
            var viewerIssues = await viewerHttp.GetFromJsonAsync<PagedResult<IssueStack>>("/api/issues", SunLogJson.Default);
            Assert.Single(viewerIssues!.Items);
            Assert.Equal(issueB.Id, viewerIssues.Items[0].Id);

            // All write mutations return 403 Forbidden
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PatchAsJsonAsync($"/api/issues/{issueB.Id}/status", new { status = "fixed" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PostAsJsonAsync("/api/issues/bulk-status", new { ids = new[] { issueB.Id }, status = "fixed" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PostAsJsonAsync("/api/alerts", new { name = "Nope", projectId = pB.Id, webhookUrl = "https://example.invalid" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.PostAsync($"/api/demo/simulate?projectId={pB.Id}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await viewerHttp.GetAsync("/api/users")).StatusCode);

            // MCP resolve_issue blocked for Viewer with -32003
            var viewerMcpResolve = await viewerHttp.PostAsJsonAsync("/mcp", new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new { name = "resolve_issue", arguments = new { issueId = issueB.Id } }
            });
            var viewerMcpBody = await viewerMcpResolve.Content.ReadAsStringAsync();
            Assert.Contains("-32003", viewerMcpBody);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DisablingUser_RevokesActiveTokenImmediately_And_LastAdminIsProtected()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-rbac-disable-{Guid.NewGuid():N}");
        await using var factory = CreateFactory(tempDir);

        try
        {
            using var adminHttp = factory.CreateClient();
            var (adminToken, adminProfile) = await LoginAsync(adminHttp, "admin", "admin123");
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

            // Cannot disable or delete the last active administrator
            var disableSelf = await adminHttp.PatchAsJsonAsync($"/api/users/{adminProfile.Id}", new { enabled = false });
            Assert.Equal(HttpStatusCode.BadRequest, disableSelf.StatusCode);

            var deleteSelf = await adminHttp.DeleteAsync($"/api/users/{adminProfile.Id}");
            Assert.Equal(HttpStatusCode.BadRequest, deleteSelf.StatusCode);

            // Create temporary developer
            var createResp = await adminHttp.PostAsJsonAsync("/api/users", new
            {
                username = "temp_dev",
                password = "TempPassword#1",
                displayName = "Temp Dev",
                role = "developer",
                projectIds = new[] { "proj-default" }
            });
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            var tempUser = await createResp.Content.ReadFromJsonAsync<UserProfile>(SunLogJson.Default);
            Assert.NotNull(tempUser);

            // Temp user logs in and accesses /api/auth/me
            using var tempHttp = factory.CreateClient();
            var (tempToken, _) = await LoginAsync(tempHttp, "temp_dev", "TempPassword#1");
            tempHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tempToken);
            Assert.Equal(HttpStatusCode.OK, (await tempHttp.GetAsync("/api/auth/me")).StatusCode);

            // Admin disables temp_dev -> active token immediately rejected with 401!
            var disableResp = await adminHttp.PatchAsJsonAsync($"/api/users/{tempUser!.Id}", new { enabled = false });
            Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);

            Assert.Equal(HttpStatusCode.Unauthorized, (await tempHttp.GetAsync("/api/auth/me")).StatusCode);

            // Disabled user cannot log in (403)
            var blockedLogin = await tempHttp.PostAsJsonAsync("/api/auth/login", new { username = "temp_dev", password = "TempPassword#1" });
            Assert.Equal(HttpStatusCode.Forbidden, blockedLogin.StatusCode);

            // Admin resets password & re-enables -> new password works
            var resetResp = await adminHttp.PostAsJsonAsync($"/api/users/{tempUser.Id}/reset-password", new { newPassword = "ResetPassword#9" });
            Assert.Equal(HttpStatusCode.OK, resetResp.StatusCode);
            var enableResp = await adminHttp.PatchAsJsonAsync($"/api/users/{tempUser.Id}", new { enabled = true });
            Assert.Equal(HttpStatusCode.OK, enableResp.StatusCode);

            var (reEnabledToken, _) = await LoginAsync(tempHttp, "temp_dev", "ResetPassword#9");
            Assert.False(string.IsNullOrWhiteSpace(reEnabledToken));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
