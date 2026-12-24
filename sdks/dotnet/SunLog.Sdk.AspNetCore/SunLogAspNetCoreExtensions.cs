using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SunLog.Sdk.AspNetCore;

/// <summary>
/// Dependency injection and middleware registration extensions for integrating SunLog into ASP.NET Core applications.
/// </summary>
public static class SunLogAspNetCoreExtensions
{
    /// <summary>
    /// Registers <see cref="SunLogClient"/>, the <see cref="ILogger"/> sink, and graceful shutdown flushing with one line of code.
    /// </summary>
    /// <param name="builder">The web application builder.</param>
    /// <param name="configure">Callback used to configure <see cref="SunLogClientOptions"/>.</param>
    /// <returns>The same <see cref="WebApplicationBuilder"/> instance for chaining.</returns>
    public static WebApplicationBuilder AddSunLog(this WebApplicationBuilder builder, Action<SunLogClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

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
    /// <param name="app">The application builder pipeline.</param>
    /// <returns>The same <see cref="IApplicationBuilder"/> instance for chaining.</returns>
    public static IApplicationBuilder UseSunLog(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<SunLogExceptionMiddleware>();
    }
}
