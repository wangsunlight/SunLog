using SunLog.Core.Storage;

namespace SunLog.Server.Services;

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
