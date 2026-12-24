namespace SunLog.Core.Models;

public sealed record DashboardStats
{
    public long TotalEvents24h { get; init; }
    public long ErrorEvents24h { get; init; }
    public long OpenIssuesCount { get; init; }
    public long AffectedUsers24h { get; init; }
    public long TotalProjects { get; init; }
    public double ErrorRatePercent => TotalEvents24h <= 0 ? 0 : Math.Round((double)ErrorEvents24h / TotalEvents24h * 100.0, 2);
    public long PreviousTotalEvents { get; init; }
    public long PreviousErrorEvents { get; init; }
    public long PreviousAffectedUsers { get; init; }
    public double? TotalEventsChangePercent => PreviousTotalEvents <= 0
        ? null
        : Math.Round((double)(TotalEvents24h - PreviousTotalEvents) / PreviousTotalEvents * 100.0, 1);
    public double? ErrorEventsChangePercent => PreviousErrorEvents <= 0
        ? null
        : Math.Round((double)(ErrorEvents24h - PreviousErrorEvents) / PreviousErrorEvents * 100.0, 1);
    public string? Environment { get; init; }
    public long QueuedInPipeline { get; init; }
    public long TotalIngestedSinceBoot { get; init; }
}
