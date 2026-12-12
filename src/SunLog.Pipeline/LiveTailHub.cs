using System.Collections.Concurrent;
using System.Threading.Channels;
using SunLog.Core.Models;

namespace SunLog.Pipeline;

/// <summary>
/// Lock-free broadcast hub for Server-Sent Events (SSE) real-time Live Tail log streaming.
/// </summary>
public sealed class LiveTailHub
{
    private readonly ConcurrentDictionary<Guid, Channel<LogEvent>> _subscribers = new();

    public int ActiveSubscribers => _subscribers.Count;

    public ChannelReader<LogEvent> Subscribe(out Guid subscriberId)
    {
        subscriberId = Guid.NewGuid();
        var channel = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(500)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[subscriberId] = channel;
        return channel.Reader;
    }

    public void Unsubscribe(Guid subscriberId)
    {
        if (_subscribers.TryRemove(subscriberId, out var ch))
        {
            ch.Writer.TryComplete();
        }
    }

    public void Publish(IReadOnlyList<LogEvent> batch)
    {
        if (_subscribers.IsEmpty || batch.Count == 0) return;

        foreach (var kvp in _subscribers)
        {
            var writer = kvp.Value.Writer;
            foreach (var ev in batch)
            {
                writer.TryWrite(ev);
            }
        }
    }
}
