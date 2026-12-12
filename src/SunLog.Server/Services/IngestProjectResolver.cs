using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Server.Services;

/// <summary>
/// Resolves the target SunLog project for SDK ingestion (Native / OTLP / CLEF) and SourceMap uploads.
/// </summary>
public sealed class IngestProjectResolver(ISunLogMetadataStore meta, SunLogSecurityOptions securityOptions)
{
    public async Task<ProjectInfo?> ResolveAsync(HttpRequest request, CancellationToken ct)
    {
        var apiKey = request.Headers["X-SunLog-Key"].FirstOrDefault()
            ?? request.Query["apiKey"].FirstOrDefault()
            ?? ExtractBearerOrSeqKey(request.Headers.Authorization.FirstOrDefault())
            ?? request.Headers["X-Seq-ApiKey"].FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(apiKey))
            return await meta.GetProjectByApiKeyAsync(apiKey.Trim(), ct);

        if (securityOptions.RequireApiKey)
            return null;

        var projects = await meta.GetProjectsAsync(ct);
        return projects.FirstOrDefault();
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
