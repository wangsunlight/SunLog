namespace SunLog.Pipeline;

internal sealed class SpikeWindowBucket
{
    public readonly List<DateTimeOffset> Timestamps = [];
    public DateTimeOffset LastUpdatedUtc;
}
