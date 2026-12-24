namespace SunLog.Core.Models;

public sealed record HistogramBucket(
    DateTimeOffset BucketStartUtc,
    long TotalCount,
    long ErrorCount,
    long WarningCount
);
