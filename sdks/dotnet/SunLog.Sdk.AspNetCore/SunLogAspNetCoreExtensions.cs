using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SunLog.Sdk;

namespace SunLog.Sdk.AspNetCore;

public static class SunLogAspNetCoreExtensions
{
    /// <summary>
    /// Registers SunLogClient, ILogger sink, and graceful shutdown flush with one line of code.
    /// </summary>
    public static WebApplicationBuilder AddSunLog(this WebApplicationBuilder builder, Action<SunLogClientOptions> configure)
    {
        var options = new SunLogClientOptions();
        configure(options);

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new SunLogClient(sp.GetRequiredService<SunLogClientOptions>()));
        builder.Services.AddHostedService<SunLogFlushHostedService>();
        builder.Services.AddSingleton<ILoggerProvider, SunLogLoggerProvider>();

        return builder;
    }

    /// <summary>
    /// Enables automatic unhandled exception capturing, HTTP context enrichment, and slow-request tracking.
    /// </summary>
    public static IApplicationBuilder UseSunLog(this IApplicationBuilder app)
        => app.UseMiddleware<SunLogExceptionMiddleware>();

    private sealed class SunLogFlushHostedService(SunLogClient client) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => client.FlushAsync(cancellationToken);
    }
}
