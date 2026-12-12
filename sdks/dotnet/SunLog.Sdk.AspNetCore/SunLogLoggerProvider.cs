using Microsoft.Extensions.Logging;
using SunLog.Sdk;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// Microsoft.Extensions.Logging provider that forwards structured ILogger events directly into SunLogClient.
/// </summary>
public sealed class SunLogLoggerProvider : ILoggerProvider
{
    private readonly SunLogClient _client;

    public SunLogLoggerProvider(SunLogClient client)
    {
        _client = client;
    }

    public ILogger CreateLogger(string categoryName) => new SunLogCategoryLogger(_client, categoryName);

    public void Dispose() { }

    private sealed class SunLogCategoryLogger(SunLogClient client, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            // Avoid recursion on HttpClient internal logs when shipping batches to SunLog
            if (category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal))
                return;

            var level = logLevel switch
            {
                LogLevel.Trace => "trace",
                LogLevel.Debug => "debug",
                LogLevel.Information => "info",
                LogLevel.Warning => "warning",
                LogLevel.Error => "error",
                LogLevel.Critical => "fatal",
                _ => "info"
            };

            var props = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["loggerCategory"] = category
            };
            if (eventId.Id != 0) props["eventId"] = eventId.Id;

            if (state is IEnumerable<KeyValuePair<string, object?>> kvs)
            {
                foreach (var kv in kvs)
                {
                    if (kv.Key != "{OriginalFormat}")
                        props[kv.Key] = kv.Value;
                }
            }

            var message = formatter(state, exception);
            client.Log(level, message, properties: props, exception: exception);
        }
    }
}
