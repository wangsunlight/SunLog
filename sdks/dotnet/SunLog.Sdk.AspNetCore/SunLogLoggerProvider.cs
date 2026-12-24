using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// <see cref="ILoggerProvider"/> implementation that forwards structured <see cref="ILogger"/> events and <c>BeginScope</c> properties directly into <see cref="SunLogClient"/>.
/// </summary>
public sealed class SunLogLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly SunLogClient _client;
    private readonly LoggerExternalScopeProvider _fallbackScopeProvider = new();
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new(StringComparer.Ordinal);
    private IExternalScopeProvider? _externalScopeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="SunLogLoggerProvider"/>.
    /// </summary>
    /// <param name="client">The <see cref="SunLogClient"/> used to ship captured log entries.</param>
    public SunLogLoggerProvider(SunLogClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    internal IExternalScopeProvider ScopeProvider => _externalScopeProvider ?? _fallbackScopeProvider;

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _externalScopeProvider = scopeProvider;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new SunLogCategoryLogger(this, _client, name));

    /// <inheritdoc />
    public void Dispose() => _loggers.Clear();
}
