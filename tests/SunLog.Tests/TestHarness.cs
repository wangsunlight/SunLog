using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using Xunit;

namespace SunLog.Tests;

internal static class TestHarness
{
    public static WebApplicationFactory<Program> CreateFactory(
        string tempDir,
        string dbFileName = "test.db",
        Dictionary<string, string>? extraSettings = null,
        Action<IServiceCollection>? configureServices = null)
    {
        Directory.CreateDirectory(tempDir);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("SunLog:Storage:Provider", "sqlite");
            b.UseSetting("SunLog:Storage:Sqlite:Path", Path.Combine(tempDir, dbFileName));
            b.UseSetting("SunLog:Pipeline:WalDirectory", Path.Combine(tempDir, "wal"));
            b.UseSetting("SunLog:Pipeline:FlushIntervalMs", "60000");
            b.UseSetting("SunLog:Security:InitialAdminPassword", "admin123");
            if (extraSettings is not null)
            {
                foreach (var kv in extraSettings)
                    b.UseSetting(kv.Key, kv.Value);
            }
            if (configureServices is not null)
                b.ConfigureServices(configureServices);
        });
    }

    public static async Task<(string Token, UserProfile User)> LoginAsync(HttpClient client, string username, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString()!;
        var user = JsonSerializer.Deserialize<UserProfile>(doc.RootElement.GetProperty("user").GetRawText(), SunLogJson.Default)!;
        return (token, user);
    }

    public static async Task<HttpResponseMessage> PostMcpRawAsync(HttpClient client, object payload)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Content = JsonContent.Create(payload);
        return await client.SendAsync(req);
    }

    private static async Task<JsonDocument> ParseMcpResponseAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var dataLines = raw
                .Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => l.Length > 5 && l[5] == ' ' ? l[6..] : l[5..])
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();
            Assert.NotEmpty(dataLines);
            return JsonDocument.Parse(dataLines[^1]);
        }

        return JsonDocument.Parse(raw);
    }

    public static async Task<JsonDocument> CallMcpAsync(HttpClient client, string method, object? @params = null, int id = 1)
    {
        using var resp = await PostMcpRawAsync(client, new { jsonrpc = "2.0", id, method, @params });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await ParseMcpResponseAsync(resp);
    }

    public static async Task<JsonDocument> CallMcpToolJsonAsync(HttpClient client, string toolName, object arguments)
    {
        using var rpc = await CallMcpAsync(client, "tools/call", new { name = toolName, arguments });
        var result = rpc.RootElement.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var errEl) && errEl.GetBoolean();
        Assert.False(isError, result.GetRawText());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        return JsonDocument.Parse(text);
    }

    public static Task<ProjectInfo> SeedProjectAsync(
        ISunLogMetadataStore meta,
        string id = "proj-default",
        string apiKey = "sl_test_project_key")
        => meta.UpsertProjectAsync(new ProjectInfo
        {
            Id = id,
            Name = $"Test Project ({id})",
            Slug = id,
            Platform = "universal",
            ApiKey = apiKey
        });

    public static async Task<ProjectInfo> CreateProjectAsync(HttpClient adminClient, string name = "测试项目")
    {
        var resp = await adminClient.PostAsJsonAsync("/api/projects", new { name });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var project = await resp.Content.ReadFromJsonAsync<ProjectInfo>(SunLogJson.Default);
        Assert.NotNull(project);
        return project!;
    }

    public static SunLogIngestionPipeline CreatePipeline(
        ISunLogMetadataStore meta,
        ISunLogEventStore events,
        string walDir,
        HttpClient httpClient,
        bool enableWal = true)
        => new(
            meta,
            events,
            new SunLogPipelineOptions { EnableDiskWal = enableWal, WalDirectory = walDir },
            new StackFingerprintEngine(),
            new LiveTailHub(),
            new AlertEngine(meta, httpClient, NullLogger<AlertEngine>.Instance),
            NullLogger<SunLogIngestionPipeline>.Instance);
}
