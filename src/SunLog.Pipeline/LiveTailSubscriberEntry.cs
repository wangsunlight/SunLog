using System.Threading.Channels;
using SunLog.Core.Models;

namespace SunLog.Pipeline;

internal sealed record LiveTailSubscriberEntry(Channel<LogEvent> Channel, Func<LogEvent, bool>? Filter);
