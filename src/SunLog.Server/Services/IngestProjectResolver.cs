using System.Collections.Concurrent;
using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Server.Services;

/// <summary>
/// Resolves the target SunLog project for SDK ingestion (Native / OTLP / CLEF)
/// with a short-TTL in-memory cache invalidated immediately on project mutations.
/// </summary>
public sealed class IngestProjectResolver(ISunLogMetadataStore meta, SunLogSecurityOptions securityOptions)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
    private sealed record CacheEntry(ProjectInfo? Project, DateTimeOffset ExpiresAtUtc);

    private readonly ConcurrentDictionary<string, CacheEntry> _apiKeyCache = new(StringComparer.Ordinal);
    private volatile CacheEntry? _defaultProjectCache;

    public void InvalidateCache()
    {
        _apiKeyCache.Clear();
        _defaultProjectCache = null;
    }

    public static string? ExtractApiKey(HttpRequest request)
    {
        var raw = request.Headers["X-SunLog-Key"].FirstOrDefault()
            ?? request.Query["apiKey"].FirstOrDefault()
            ?? ExtractBearerOrSeqKey(request.Headers.Authorization.FirstOrDefault())
            ?? request.Headers["X-Seq-ApiKey"].FirstOrDefault();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public async Task<ProjectInfo?> ResolveAsync(HttpRequest request, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var apiKey = ExtractApiKey(request);

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (_apiKeyCache.TryGetValue(apiKey, out var cached) && cached.ExpiresAtUtc > now)
                return cached.Project;

            var project = await meta.GetProjectByApiKeyAsync(apiKey, ct);
            // Cache positive matches only so brute-force random keys cannot bloat the cache
            if (project is not null)
            {
                if (_apiKeyCache.Count > 512) _apiKeyCache.Clear();
                _apiKeyCache[apiKey] = new CacheEntry(project, now + CacheTtl);
            }
            return project;
        }

        if (securityOptions.RequireApiKey)
            return null;

        var defaultEntry = _defaultProjectCache;
        if (defaultEntry is not null && defaultEntry.ExpiresAtUtc > now)
            return defaultEntry.Project;

        var projects = await meta.GetProjectsAsync(ct);
        var first = projects.FirstOrDefault();
        _defaultProjectCache = new CacheEntry(first, now + CacheTtl);
        return first;
    }

    private static string? ExtractBearerOrSeqKey(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header[7..].Trim();
        if (header.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
            return header[7..].Trim();
        return null;
    }
}
