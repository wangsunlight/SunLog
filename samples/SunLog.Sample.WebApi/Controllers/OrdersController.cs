using Microsoft.AspNetCore.Mvc;
using SunLog.Sdk;

namespace SunLog.Sample.WebApi.Controllers;

[ApiController]
public sealed partial class OrdersController(SunLogClient sunlog, ILogger<OrdersController> logger) : ControllerBase
{
    private static readonly string[] SampleEndpoints = ["/api/orders", "/api/orders/boom"];

    [HttpGet("/")]
    public IActionResult Index() => Ok(new
    {
        service = "SunLog.Sample.WebApi",
        endpoints = SampleEndpoints
    });

    [HttpGet("/api/orders")]
    public IActionResult ListOrders()
    {
        sunlog.AddBreadcrumb("db", "Querying top 20 active orders");
        LogFetchedActiveOrders(logger);
        return Ok(new { count = 20, status = "ok" });
    }

    [HttpGet("/api/orders/boom")]
    public IActionResult SimulateFailure()
    {
        sunlog.AddBreadcrumb("payment", "Preparing charge request for order #9527");
        throw new InvalidOperationException("Simulated payment gateway signature mismatch on order #9527");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Fetched active orders list successfully")]
    private static partial void LogFetchedActiveOrders(ILogger logger);
}
