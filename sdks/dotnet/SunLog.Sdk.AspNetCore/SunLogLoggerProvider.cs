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

        public bool IsEnabled(LogLevel logLevel)
            => logLevel != LogLevel.None && client.IsLevelEnabled(MapLevel(logLevel));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            // Avoid recursion on HttpClient internal logs when shipping batches to SunLog
            if (category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal))
                return;

            // Avoid duplicate logging when SunLogExceptionMiddleware already captured this unhandled exception
            if (exception is not null && exception.Data.Contains("SunLog.Captured"))
                return;

            var level = MapLevel(logLevel);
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
                        props[kv.Key] = SanitizeStateValue(kv.Value);
                }
            }

            var message = formatter(state, exception);
            client.Log(level, message, properties: props, exception: exception);
        }

        private static string MapLevel(LogLevel logLevel) => logLevel switch
        {
            LogLevel.Trace => "trace",
            LogLevel.Debug => "debug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warning",
            LogLevel.Error => "error",
            LogLevel.Critical => "fatal",
            _ => "info"
        };

        private static object? SanitizeStateValue(object? value) => value switch
        {
            null => null,
            string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or Guid or DateTime or DateTimeOffset => value,
            Enum e => e.ToString(),
            _ => value.ToString()
        };
    }
}
