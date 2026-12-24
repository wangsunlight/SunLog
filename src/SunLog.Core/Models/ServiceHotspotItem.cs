namespace SunLog.Core.Models;

public sealed record ServiceHotspotItem(
    string ServiceName,
    long TotalEvents,
    long ErrorEvents,
    long WarningEvents,
    long DistinctIssues,
    bool HasFatal
);
