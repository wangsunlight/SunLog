using SunLog.Server.Extensions;
using SunLog.Server.Middleware;

var fallbackWebRoot = !Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"))
    && Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot"))
        ? Path.Combine(AppContext.BaseDirectory, "wwwroot")
        : null;

var builder = fallbackWebRoot is not null
    ? WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
        WebRootPath = fallbackWebRoot
    })
    : WebApplication.CreateBuilder(args);

if (!builder.Environment.IsEnvironment("Testing")
    && string.IsNullOrWhiteSpace(builder.Configuration[WebHostDefaults.ServerUrlsKey])
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_URLS")))
{
    builder.WebHost.UseUrls("http://0.0.0.0:5100");
}

builder.Services.AddSunLogServer(builder.Configuration);

var app = builder.Build();

await app.InitializeSunLogAsync();

app.UseExceptionHandler();
app.UseForwardedHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseMiddleware<SunLogAuthMiddleware>();
app.UseSunLogMcpPayloadLimit();
app.UseMiddleware<SpaFallbackMiddleware>();

app.MapControllers();
app.MapSunLogMcp();

app.Run();

public partial class Program;
