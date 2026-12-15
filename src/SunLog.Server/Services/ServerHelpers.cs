using System.Globalization;
using System.Reflection;
using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Server.Services;

public static class SunLogVersion
{
    public static string Current { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var asm = typeof(SunLogVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}

/// <summary>
/// Owns instantiated storage backends so ASP.NET Core DI disposes them cleanly on shutdown
/// (without double-disposing when metadata and event stores share a single instance).
/// </summary>
public sealed class StorageLifetimeHolder(ISunLogMetadataStore metadata, ISunLogEventStore events) : IDisposable
{
    public ISunLogMetadataStore Metadata { get; } = metadata;
    public ISunLogEventStore Events { get; } = events;

    public void Dispose()
    {
        if (Metadata is IDisposable metaDisp)
            metaDisp.Dispose();
        if (!ReferenceEquals(Metadata, Events) && Events is IDisposable eventDisp)
            eventDisp.Dispose();
    }
}

/// <summary>
/// Dedicated SSRF-hardened HttpClient wrapper strictly for outbound alert webhooks
/// so the DI container's global HttpClient is never polluted with AllowAutoRedirect=false.
/// </summary>
public sealed class AlertWebhookHttpClient(HttpClient client) : IDisposable
{
    public HttpClient Client { get; } = client;
    public void Dispose() => Client.Dispose();
}

/// <summary>Shared UTC timestamp &amp; enum query parameter parsing for REST controllers and MCP tools.</summary>
public static class QueryParsing
{
    public static bool TryParseOptionalUtc(string? raw, out DateTimeOffset? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            parsed = dt;
            return true;
        }
        return false;
    }

    public static bool TryParseOptionalEnum<TEnum>(string? raw, out TEnum? parsed) where TEnum : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, out _)) return false;
        if (Enum.TryParse<TEnum>(trimmed, true, out var val) && Enum.IsDefined(val))
        {
            parsed = val;
            return true;
        }
        return false;
    }

    public static DateTimeOffset? ParseOptionalUtcStrict(string? raw, string paramName)
    {
        if (TryParseOptionalUtc(raw, out var dt))
            return dt;
        throw new ArgumentException($"Invalid {paramName} timestamp '{raw}'. Expected ISO-8601 UTC format.");
    }

    public static TEnum? ParseOptionalEnumStrict<TEnum>(string? raw, string paramName) where TEnum : struct, Enum
    {
        if (TryParseOptionalEnum<TEnum>(raw, out var parsed))
            return parsed;
        throw new ArgumentException($"Invalid {paramName} value '{raw}'. Allowed values: {string.Join(", ", Enum.GetNames<TEnum>())}.");
    }
}

/// <summary>Shared issue detail assembly and lifecycle status transition logic used by REST and MCP.</summary>
public static class IssueWorkflow
{
    public sealed record IssueDetailSnapshot(
        IssueStack Issue,
        LogEvent? SampleEvent,
        List<LogEvent> RecentEvents,
        long RecentTotalCount,
        IReadOnlyList<LogEvent> TraceEvents,
        List<IssueActivity> Activities);

    public static async Task<IssueDetailSnapshot> LoadDetailAsync(
        ISunLogMetadataStore meta,
        ISunLogEventStore events,
        IssueStack stack,
        int recentLimit,
        int activitiesLimit,
        CancellationToken ct)
    {
        LogEvent? sample = null;
        if (!string.IsNullOrWhiteSpace(stack.SampleEventId))
            sample = await events.GetEventAsync(stack.SampleEventId, ct);

        if (sample is not null && !string.Equals(sample.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
            sample = null;

        var recent = await events.QueryEventsAsync(new EventQuery
        {
            ProjectId = stack.ProjectId,
            StackHash = stack.StackHash,
            Page = 1,
            PageSize = recentLimit
        }, ct);

        var recentList = recent.Items.ToList();
        sample ??= recentList.FirstOrDefault();

        IReadOnlyList<LogEvent> traceEvents = [];
        if (!string.IsNullOrWhiteSpace(sample?.TraceId))
        {
            var tr = await events.QueryEventsAsync(new EventQuery
            {
                ProjectId = stack.ProjectId,
                TraceId = sample.TraceId,
                Page = 1,
                PageSize = 50,
                IncludeTotalCount = false
            }, ct);
            traceEvents = tr.Items.OrderBy(e => e.Timestamp).ToList();
        }

        var activities = await meta.GetIssueActivitiesAsync(stack.Id, activitiesLimit, ct);
        return new IssueDetailSnapshot(stack, sample, recentList, recent.TotalCount, traceEvents, activities);
    }

    public static DateTimeOffset? ResolveSnoozeUntil(IssueStatus status, int? snoozeHours)
        => status == IssueStatus.Ignored && snoozeHours.HasValue && snoozeHours.Value > 0
            ? DateTimeOffset.UtcNow.AddHours(Math.Clamp(snoozeHours.Value, 1, 8760))
            : null;

    public static string FormatStatusChangeSummary(
        IssueStatus from,
        IssueStatus to,
        int? snoozeHours,
        bool viaMcp = false)
    {
        static string Label(IssueStatus s) => s switch
        {
            IssueStatus.Open => "待处理",
            IssueStatus.Fixed => "已修复",
            IssueStatus.Ignored => "已忽略",
            _ => s.ToString()
        };

        var detail = to switch
        {
            IssueStatus.Ignored when snoozeHours.HasValue && snoozeHours.Value > 0 => $"（定时忽略 {snoozeHours.Value} 小时）",
            IssueStatus.Ignored => "（永久忽略）",
            _ => string.Empty
        };

        return viaMcp
            ? $"通过 MCP 将状态从「{Label(from)}」变更为「{Label(to)}」{detail}"
            : $"将状态从「{Label(from)}」变更为「{Label(to)}」{detail}";
    }
}
