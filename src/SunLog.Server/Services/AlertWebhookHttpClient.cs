namespace SunLog.Server.Services;

/// <summary>
/// Dedicated SSRF-hardened HttpClient wrapper strictly for outbound alert webhooks
/// so the DI container's global HttpClient is never polluted with AllowAutoRedirect=false.
/// </summary>
public sealed class AlertWebhookHttpClient(HttpClient client) : IDisposable
{
    public HttpClient Client { get; } = client;

    public void Dispose() => Client.Dispose();
}
