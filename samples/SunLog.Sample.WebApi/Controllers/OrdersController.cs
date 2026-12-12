using Microsoft.AspNetCore.Mvc;
using SunLog.Sdk;

namespace SunLog.Sample.WebApi.Controllers;

[ApiController]
public sealed class OrdersController(SunLogClient sunlog, ILogger<OrdersController> logger) : ControllerBase
{
    [HttpGet("/")]
    public IActionResult Index() => Ok(new
    {
        service = "SunLog.Sample.WebApi",
        endpoints = new[] { "/api/orders", "/api/orders/boom" }
    });

    [HttpGet("/api/orders")]
    public IActionResult ListOrders()
    {
        sunlog.AddBreadcrumb("db", "Querying top 20 active orders");
        logger.LogInformation("Fetched active orders list successfully");
        return Ok(new { count = 20, status = "ok" });
    }

    [HttpGet("/api/orders/boom")]
    public IActionResult SimulateFailure()
    {
        sunlog.AddBreadcrumb("payment", "Preparing charge request for order #9527");
        throw new InvalidOperationException("Simulated payment gateway signature mismatch on order #9527");
    }
}
