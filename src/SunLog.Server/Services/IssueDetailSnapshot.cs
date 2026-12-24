using SunLog.Core.Models;

namespace SunLog.Server.Services;

public sealed record IssueDetailSnapshot(
    IssueStack Issue,
    LogEvent? SampleEvent,
    List<LogEvent> RecentEvents,
    long RecentTotalCount,
    IReadOnlyList<LogEvent> TraceEvents,
    List<IssueActivity> Activities);
