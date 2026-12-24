using Microsoft.Extensions.Hosting;

namespace SunLog.Sdk.AspNetCore;

internal sealed class SunLogFlushHostedService(SunLogClient client) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => client.FlushAsync(cancellationToken);
}
