using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Server.Services;

/// <summary>Shared issue detail assembly and lifecycle status transition logic used by REST and MCP.</summary>
public static class IssueWorkflow
{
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
