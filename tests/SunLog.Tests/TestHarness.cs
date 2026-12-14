using System.Net;
using System.Net.Http.Json;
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
            b.UseSetting("SunLog:Storage:ConnectionString", $"Data Source={Path.Combine(tempDir, dbFileName)};Cache=Shared");
            b.UseSetting("SunLog:Pipeline:WalDirectory", Path.Combine(tempDir, "wal"));
            b.UseSetting("SunLog:Pipeline:FlushIntervalMs", "60000");
            b.UseSetting("SunLog:Security:InitialAdminPassword", "admin123");
            b.UseSetting("SunLog:Security:SourceMapDirectory", Path.Combine(tempDir, "sourcemaps"));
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

    public static SunLogIngestionPipeline CreatePipeline(
        ISunLogMetadataStore meta,
        ISunLogEventStore events,
        string walDir,
        HttpClient httpClient,
        SourceMapSymbolicator? symbolicator = null,
        bool enableWal = true)
        => new(
            meta,
            events,
            new SunLogPipelineOptions { EnableDiskWal = enableWal, WalDirectory = walDir },
            new StackFingerprintEngine(),
            new PiiScrubber(),
            new LiveTailHub(),
            new AlertEngine(meta, httpClient, NullLogger<AlertEngine>.Instance),
            NullLogger<SunLogIngestionPipeline>.Instance,
            symbolicator);
}

internal class DelegatingMetadataStore(ISunLogMetadataStore inner) : ISunLogMetadataStore
{
    public virtual string ProviderName => inner.ProviderName;
    public virtual Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
    public virtual Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
    public virtual Task<List<ProjectInfo>> GetProjectsAsync(CancellationToken ct = default) => inner.GetProjectsAsync(ct);
    public virtual Task<ProjectInfo?> GetProjectByIdAsync(string projectId, CancellationToken ct = default) => inner.GetProjectByIdAsync(projectId, ct);
    public virtual Task<ProjectInfo?> GetProjectByApiKeyAsync(string apiKey, CancellationToken ct = default) => inner.GetProjectByApiKeyAsync(apiKey, ct);
    public virtual Task<ProjectInfo> UpsertProjectAsync(ProjectInfo project, CancellationToken ct = default) => inner.UpsertProjectAsync(project, ct);
    public virtual Task DeleteProjectAsync(string projectId, CancellationToken ct = default) => inner.DeleteProjectAsync(projectId, ct);
    public virtual Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default) => inner.UpsertStackOccurrenceAsync(update, ct);
    public virtual Task<PagedResult<IssueStack>> QueryStacksAsync(StackQuery query, CancellationToken ct = default) => inner.QueryStacksAsync(query, ct);
    public virtual Task<IssueStack?> GetStackAsync(string stackId, CancellationToken ct = default) => inner.GetStackAsync(stackId, ct);
    public virtual Task<IssueStack?> GetStackByHashAsync(string projectId, string stackHash, CancellationToken ct = default) => inner.GetStackByHashAsync(projectId, stackHash, ct);
    public virtual Task UpdateStackStatusAsync(string stackId, IssueStatus status, string? fixedInRelease = null, CancellationToken ct = default) => inner.UpdateStackStatusAsync(stackId, status, fixedInRelease, ct);
    public virtual Task<(long OpenCount, long RegressedCount)> GetIssueCountsAsync(string? projectId, CancellationToken ct = default) => inner.GetIssueCountsAsync(projectId, ct);
    public virtual Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => inner.GetSettingAsync(key, ct);
    public virtual Task SetSettingAsync(string key, string value, CancellationToken ct = default) => inner.SetSettingAsync(key, value, ct);
    public virtual Task<bool> TrySetSettingIfAbsentAsync(string key, string value, CancellationToken ct = default) => inner.TrySetSettingIfAbsentAsync(key, value, ct);
    public virtual Task DeleteSettingsByPrefixAsync(string prefix, CancellationToken ct = default) => inner.DeleteSettingsByPrefixAsync(prefix, ct);
    public virtual Task<long> PurgeStackEventsOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeStackEventsOlderThanAsync(cutoffUtc, projectId, ct);
    public virtual Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default) => inner.GetAlertRulesAsync(projectId, ct);
    public virtual Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default) => inner.UpsertAlertRuleAsync(rule, ct);
    public virtual Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default) => inner.DeleteAlertRuleAsync(ruleId, ct);
    public virtual Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default) => inner.MarkAlertTriggeredAsync(ruleId, triggeredAt, ct);
    public virtual Task<List<UserAccount>> GetUsersAsync(CancellationToken ct = default) => inner.GetUsersAsync(ct);
    public virtual Task<UserAccount?> GetUserByIdAsync(string userId, CancellationToken ct = default) => inner.GetUserByIdAsync(userId, ct);
    public virtual Task<UserAccount?> GetUserByUsernameAsync(string username, CancellationToken ct = default) => inner.GetUserByUsernameAsync(username, ct);
    public virtual Task<UserAccount> UpsertUserAsync(UserAccount user, CancellationToken ct = default) => inner.UpsertUserAsync(user, ct);
    public virtual Task DeleteUserAsync(string userId, CancellationToken ct = default) => inner.DeleteUserAsync(userId, ct);
    public virtual Task UpdateUserLastLoginAsync(string userId, DateTimeOffset at, CancellationToken ct = default) => inner.UpdateUserLastLoginAsync(userId, at, ct);
    public virtual Task EnsureDefaultAdminAsync(string initialPassword, CancellationToken ct = default) => inner.EnsureDefaultAdminAsync(initialPassword, ct);
    public virtual Task<UserMcpToken?> GetUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default) => inner.GetUserMcpTokenByUserIdAsync(userId, ct);
    public virtual Task<UserMcpToken?> GetUserMcpTokenByHashAsync(string tokenHash, CancellationToken ct = default) => inner.GetUserMcpTokenByHashAsync(tokenHash, ct);
    public virtual Task<HashSet<string>> GetUserIdsWithMcpTokenAsync(CancellationToken ct = default) => inner.GetUserIdsWithMcpTokenAsync(ct);
    public virtual Task<UserMcpToken> UpsertUserMcpTokenAsync(UserMcpToken token, CancellationToken ct = default) => inner.UpsertUserMcpTokenAsync(token, ct);
    public virtual Task DeleteUserMcpTokenByUserIdAsync(string userId, CancellationToken ct = default) => inner.DeleteUserMcpTokenByUserIdAsync(userId, ct);
    public virtual Task UpdateUserMcpTokenLastUsedAsync(string tokenId, DateTimeOffset at, CancellationToken ct = default) => inner.UpdateUserMcpTokenLastUsedAsync(tokenId, at, ct);
}

internal class DelegatingEventStore(ISunLogEventStore inner) : ISunLogEventStore
{
    public virtual string ProviderName => inner.ProviderName;
    public virtual Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
    public virtual Task<bool> PingAsync(CancellationToken ct = default) => inner.PingAsync(ct);
    public virtual Task WriteBatchAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchAsync(events, ct);
    public virtual Task<HashSet<string>> WriteBatchIdempotentAsync(IReadOnlyList<LogEvent> events, CancellationToken ct = default) => inner.WriteBatchIdempotentAsync(events, ct);
    public virtual Task<PagedResult<LogEvent>> QueryEventsAsync(EventQuery query, CancellationToken ct = default) => inner.QueryEventsAsync(query, ct);
    public virtual Task<LogEvent?> GetEventAsync(string eventId, CancellationToken ct = default) => inner.GetEventAsync(eventId, ct);
    public virtual Task<List<HistogramBucket>> GetHistogramAsync(HistogramQuery query, CancellationToken ct = default) => inner.GetHistogramAsync(query, ct);
    public virtual Task<(long Total24h, long Errors24h, long Users24h)> GetRecentMetricsAsync(string? projectId, int hours = 24, CancellationToken ct = default) => inner.GetRecentMetricsAsync(projectId, hours, ct);
    public virtual Task<long> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, string? projectId = null, CancellationToken ct = default) => inner.PurgeOlderThanAsync(cutoffUtc, projectId, ct);
}
