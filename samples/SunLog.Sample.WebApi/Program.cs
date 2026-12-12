using SunLog.Sdk;
using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// One-line SunLog integration!
builder.AddSunLog(opt =>
{
    opt.ServerUrl = Environment.GetEnvironmentVariable("SUNLOG_URL") ?? "http://localhost:5100";
    opt.ApiKey = Environment.GetEnvironmentVariable("SUNLOG_API_KEY") ?? "sl_demo_default_key_sunlog";
    opt.ServiceName = "sample-order-api";
    opt.Environment = builder.Environment.EnvironmentName.ToLowerInvariant();
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog();

app.MapGet("/", () => Results.Ok(new
{
    service = "SunLog.Sample.WebApi",
    endpoints = new[] { "/api/orders", "/api/orders/boom" }
}));

app.MapGet("/api/orders", (SunLogClient sunlog, ILogger<Program> logger) =>
{
    sunlog.AddBreadcrumb("db", "Querying top 20 active orders");
    logger.LogInformation("Fetched active orders list successfully");
    return Results.Ok(new { count = 20, status = "ok" });
});

app.MapGet("/api/orders/boom", (SunLogClient sunlog) =>
{
    sunlog.AddBreadcrumb("payment", "Preparing charge request for order #9527");
    throw new InvalidOperationException("Simulated payment gateway signature mismatch on order #9527");
});

app.Run();
