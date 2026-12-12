using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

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
app.MapControllers();

app.Run();
