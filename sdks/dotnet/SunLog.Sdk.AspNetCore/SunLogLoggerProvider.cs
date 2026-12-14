using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using SunLog.Sdk;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// Microsoft.Extensions.Logging provider that forwards structured ILogger events and BeginScope properties directly into SunLogClient.
/// </summary>
public sealed class SunLogLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly SunLogClient _client;
    private readonly LoggerExternalScopeProvider _fallbackScopeProvider = new();
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);
    private IExternalScopeProvider? _externalScopeProvider;

    public SunLogLoggerProvider(SunLogClient client)
    {
        _client = client;
    }

    internal IExternalScopeProvider ScopeProvider => _externalScopeProvider ?? _fallbackScopeProvider;

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _externalScopeProvider = scopeProvider;
    }

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new SunLogCategoryLogger(this, _client, name));

    public void Dispose() => _loggers.Clear();

    private sealed class SunLogCategoryLogger(SunLogLoggerProvider provider, SunLogClient client, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => provider.ScopeProvider.Push(state);

        public bool IsEnabled(LogLevel logLevel)
            => logLevel != LogLevel.None && client.IsLevelEnabled(MapLevel(logLevel));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            // Avoid duplicate logging when SunLogExceptionMiddleware already captured this unhandled exception
            if (exception is not null && exception.Data.Contains("SunLog.Captured"))
                return;

            var level = MapLevel(logLevel);
            var props = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["loggerCategory"] = category
            };
            if (eventId.Id != 0) props["eventId"] = eventId.Id;

            // Collect AsyncLocal BeginScope values (outer -> inner; log state takes precedence)
            List<string>? scalarScopes = null;
            provider.ScopeProvider.ForEachScope((scope, acc) =>
            {
                if (scope is null) return;
                if (scope is IEnumerable<KeyValuePair<string, object?>> scopeKvs)
                {
                    foreach (var kv in scopeKvs)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Key != "{OriginalFormat}")
                            acc[kv.Key] = SanitizeStateValue(kv.Value);
                    }
                }
                else
                {
                    var text = scope.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        scalarScopes ??= [];
                        scalarScopes.Add(text);
                    }
                }
            }, props);

            if (scalarScopes is { Count: > 0 })
                props["scope"] = string.Join(" => ", scalarScopes);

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
