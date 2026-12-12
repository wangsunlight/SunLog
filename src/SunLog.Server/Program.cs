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

builder.Services.AddSunLogServer(builder.Configuration);

var app = builder.Build();

await app.InitializeSunLogAsync();

app.UseForwardedHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();

app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseMiddleware<SunLogAuthMiddleware>();

app.MapControllers();
app.MapFallbackToFile("{*path:nonfile:regex(^(?!api(?:/|$)|mcp(?:/|$)).*)}", "index.html");

app.Run();

public partial class Program;
