using System.Collections.Concurrent;
using System.Threading.Channels;
using SunLog.Core.Models;

namespace SunLog.Pipeline;

/// <summary>
/// Lock-free broadcast hub for Server-Sent Events (SSE) real-time Live Tail log streaming.
/// </summary>
public sealed class LiveTailHub
{
    private sealed record SubscriberEntry(Channel<LogEvent> Channel, Func<LogEvent, bool>? Filter);

    private readonly ConcurrentDictionary<Guid, SubscriberEntry> _subscribers = new();
    private readonly object _subscribeGate = new();

    public int ActiveSubscribers => _subscribers.Count;

    public ChannelReader<LogEvent> Subscribe(out Guid subscriberId, Func<LogEvent, bool>? filter = null)
    {
        TrySubscribe(int.MaxValue, filter, out subscriberId, out var reader);
        return reader!;
    }

    /// <summary>
    /// Atomically enforces <paramref name="maxSubscribers"/> and registers a pre-filtered per-subscriber channel
    /// so noisy traffic from unrelated projects never evicts events matching this subscriber's filter.
    /// </summary>
    public bool TrySubscribe(
        int maxSubscribers,
        Func<LogEvent, bool>? filter,
        out Guid subscriberId,
        out ChannelReader<LogEvent>? reader)
    {
        lock (_subscribeGate)
        {
            if (_subscribers.Count >= Math.Max(1, maxSubscribers))
            {
                subscriberId = Guid.Empty;
                reader = null;
                return false;
            }

            subscriberId = Guid.NewGuid();
            var channel = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(500)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _subscribers[subscriberId] = new SubscriberEntry(channel, filter);
            reader = channel.Reader;
            return true;
        }
    }

    public void Unsubscribe(Guid subscriberId)
    {
        if (_subscribers.TryRemove(subscriberId, out var entry))
        {
            entry.Channel.Writer.TryComplete();
        }
    }

    public void Publish(IReadOnlyList<LogEvent> batch)
    {
        if (_subscribers.IsEmpty || batch.Count == 0) return;

        foreach (var kvp in _subscribers)
        {
            var entry = kvp.Value;
            var writer = entry.Channel.Writer;
            var filter = entry.Filter;
            foreach (var ev in batch)
            {
                if (filter is not null)
                {
                    try
                    {
                        if (!filter(ev)) continue;
                    }
                    catch
                    {
                        continue;
                    }
                }
                writer.TryWrite(ev);
            }
        }
    }
}
