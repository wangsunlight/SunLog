using SunLog.Server.Extensions;
using SunLog.Server.Middleware;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSunLogServer(builder.Configuration);

var app = builder.Build();

await app.InitializeSunLogAsync();

app.UseForwardedHeaders();
app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseMiddleware<SunLogAuthMiddleware>();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapFallbackToFile("{*path:regex(^(?!api(?:/|$)|mcp(?:/|$)).*)}", "index.html");

app.Run();

public partial class Program;
