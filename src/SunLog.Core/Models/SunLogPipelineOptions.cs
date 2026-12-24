namespace SunLog.Core.Models;

public sealed record SunLogPipelineOptions
{
    public int ChannelCapacity { get; init; } = 50_000;
    public int BatchSize { get; init; } = 1_000;
    public int FlushIntervalMs { get; init; } = 400;
    public double InfoSampleRate { get; init; } = 1.0;
    public bool EnableDiskWal { get; init; } = true;
    public string WalDirectory { get; init; } = "data/wal";
}
