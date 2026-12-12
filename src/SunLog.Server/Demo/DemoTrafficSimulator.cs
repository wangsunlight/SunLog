using SunLog.Core.Models;

namespace SunLog.Server.Demo;

/// <summary>
/// Generates realistic .NET backend + Vue 3 frontend production telemetry (errors, stack traces,
/// breadcrumbs, correlated distributed TraceIds, and histogram traffic) for one-click exploration.
/// </summary>
public static class DemoTrafficSimulator
{
    public static List<LogEvent> GenerateBatch(string projectId, int count = 36)
    {
        var now = DateTimeOffset.UtcNow;
        var events = new List<LogEvent>(count);
        var sharedTrace = $"tr_{Guid.NewGuid():N}"[..20];

        // 1. Correlated cross-stack distributed trace (Frontend -> Order API -> Payment Gateway failure)
        events.Add(new LogEvent
        {
            Timestamp = now.AddSeconds(-42),
            ProjectId = projectId,
            Level = LogEventLevel.Info,
            EventType = LogEventType.Trace,
            ServiceName = "mall-web-vue",
            Environment = "production",
            Release = "2.4.1",
            TraceId = sharedTrace,
            SpanId = "sp_fe_01",
            DurationMs = 18,
            UserId = "usr_10482",
            UserEmail = "zhangsan@acme.cn",
            Message = "用户点击「提交结算订单」，发起 POST /api/orders/checkout",
            Http = new HttpContextInfo { Method = "POST", Url = "https://shop.sunlog.dev/api/orders/checkout", StatusCode = 500, UserAgent = "Chrome/135.0 Windows" },
            Tags = new() { ["channel"] = "web", ["region"] = "cn-shanghai" }
        });

        events.Add(new LogEvent
        {
            Timestamp = now.AddSeconds(-41),
            ProjectId = projectId,
            Level = LogEventLevel.Warning,
            EventType = LogEventType.Log,
            ServiceName = "order-service",
            Environment = "production",
            Release = "2.4.1",
            TraceId = sharedTrace,
            SpanId = "sp_ord_02",
            DurationMs = 640,
            UserId = "usr_10482",
            Message = "库存校验耗时偏高（640ms），准备调用支付网关扣款，token=Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMDQ4MiJ9.secretSig998877",
            Tags = new() { ["sku"] = "SKU-9021", ["region"] = "cn-shanghai" }
        });

        events.Add(new LogEvent
        {
            Timestamp = now.AddSeconds(-40),
            ProjectId = projectId,
            Level = LogEventLevel.Error,
            EventType = LogEventType.Error,
            ServiceName = "payment-gateway",
            Environment = "production",
            Release = "2.4.1",
            TraceId = sharedTrace,
            SpanId = "sp_pay_03",
            DurationMs = 3012,
            UserId = "usr_10482",
            Message = "TimeoutException: 支付渠道网关响应超时（3000ms），订单号 9842103481，连接串 postgres://payuser:SuperSecretPwd123@10.0.12.8:5432/paydb",
            ExceptionType = "System.TimeoutException",
            StackTrace = """
                at Acme.Payment.GatewayClient+<ChargeAsync>d__18.MoveNext() in D:\src\Payment\GatewayClient.cs:line 142
                at Acme.Payment.PaymentProcessor+<ExecuteChargeAsync>d__7.MoveNext() in D:\src\Payment\PaymentProcessor.cs:line 88
                at Acme.Payment.Controllers.PayController.PostCharge(ChargeRequest req) in D:\src\Payment\Controllers\PayController.cs:line 51
                at Microsoft.AspNetCore.Mvc.Infrastructure.ActionMethodExecutor.Execute()
                """,
            Http = new HttpContextInfo
            {
                Method = "POST",
                Url = "https://pay.internal/v2/charges",
                StatusCode = 504,
                ClientIp = "10.0.8.21",
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer sk-live-99887766554433221100",
                    ["X-Request-Id"] = sharedTrace,
                    ["Content-Type"] = "application/json"
                }
            },
            Breadcrumbs =
            [
                new BreadcrumbInfo { Timestamp = now.AddSeconds(-42), Category = "http", Message = "收到上游 order-service 扣款请求", Level = "info" },
                new BreadcrumbInfo { Timestamp = now.AddSeconds(-41), Category = "db", Message = "锁定支付流水记录 pay_tx_88219", Level = "info" },
                new BreadcrumbInfo { Timestamp = now.AddSeconds(-40), Category = "http", Message = "远端渠道通道 3000ms 无响应触发取消", Level = "error" }
            ],
            Tags = new() { ["channel"] = "wechat_pay", ["region"] = "cn-shanghai" },
            Properties = new() { ["orderId"] = "ORD-9842103481", ["amountCents"] = 29900, ["apiKey"] = "sk-proj-sensitive-value-hidden" }
        });

        // 2. Repeated .NET NullReferenceException (demonstrates smart stacking collapsing dynamic order IDs)
        for (var i = 0; i < 4; i++)
        {
            var ordId = Random.Shared.Next(100000, 999999);
            var uid = $"usr_{10100 + i}";
            events.Add(new LogEvent
            {
                Timestamp = now.AddMinutes(-Random.Shared.Next(2, 180)),
                ProjectId = projectId,
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "order-service",
                Environment = "production",
                Release = "2.4.1",
                TraceId = $"tr_{Guid.NewGuid():N}"[..20],
                DurationMs = Random.Shared.Next(12, 95),
                UserId = uid,
                Message = $"Object reference not set to an instance of an object while calculating coupon discount for order {ordId}",
                ExceptionType = "System.NullReferenceException",
                StackTrace = """
                    at Acme.Order.Services.CouponCalculator.ApplyDiscount(OrderAggregate order, CouponSnapshot coupon) in D:\src\Order\Services\CouponCalculator.cs:line 64
                    at Acme.Order.Services.OrderCheckoutService+<CreateOrderAsync>d__14.MoveNext() in D:\src\Order\Services\OrderCheckoutService.cs:line 119
                    at Acme.Order.Endpoints.OrderEndpoints.CreateOrder(HttpContext ctx) in D:\src\Order\Endpoints\OrderEndpoints.cs:line 38
                    """,
                Http = new HttpContextInfo { Method = "POST", Url = $"/api/orders/{ordId}/apply-coupon", StatusCode = 500, ClientIp = "192.168.10.42" },
                Breadcrumbs =
                [
                    new BreadcrumbInfo { Timestamp = now.AddSeconds(-15), Category = "auth", Message = $"JWT 验签通过 userId={uid}", Level = "info" },
                    new BreadcrumbInfo { Timestamp = now.AddSeconds(-14), Category = "cache", Message = "Redis 优惠券快照未命中，回源返回 null", Level = "warning" }
                ],
                Tags = new() { ["module"] = "promotion" }
            });
        }

        // 3. Frontend Vue 3 TypeError with user click breadcrumbs
        for (var i = 0; i < 3; i++)
        {
            events.Add(new LogEvent
            {
                Timestamp = now.AddMinutes(-Random.Shared.Next(1, 240)),
                ProjectId = projectId,
                Level = LogEventLevel.Error,
                EventType = LogEventType.Frontend,
                ServiceName = "mall-web-vue",
                Environment = "production",
                Release = "2.4.1",
                TraceId = $"tr_{Guid.NewGuid():N}"[..20],
                UserId = $"usr_{20500 + i}",
                Message = "TypeError: Cannot read properties of undefined (reading 'skuPrice')",
                ExceptionType = "TypeError",
                StackTrace = """
                    at formatCartSummary (https://shop.sunlog.dev/assets/CheckoutView-a9c2f1.js:184:29)
                    at Proxy.renderCheckoutPanel (https://shop.sunlog.dev/assets/CheckoutView-a9c2f1.js:241:14)
                    at callWithErrorHandling (https://shop.sunlog.dev/assets/chunk-vue-runtime.js:158:22)
                    """,
                Http = new HttpContextInfo
                {
                    Method = "GET",
                    Url = "https://shop.sunlog.dev/checkout?step=confirm",
                    UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Chrome/135.0"
                },
                Breadcrumbs =
                [
                    new BreadcrumbInfo { Timestamp = now.AddSeconds(-28), Category = "navigation", Message = "路由切换 /cart -> /checkout", Level = "info" },
                    new BreadcrumbInfo { Timestamp = now.AddSeconds(-25), Category = "ui.click", Message = "点击按钮 button#apply-vip-coupon", Level = "info" },
                    new BreadcrumbInfo { Timestamp = now.AddSeconds(-24), Category = "fetch", Message = "GET /api/cart/preview -> 200 (items[0].pricing 缺失)", Level = "warning" }
                ],
                Tags = new() { ["browser"] = "Chrome 135", ["framework"] = "Vue 3" }
            });
        }

        // 4. Frontend ChunkLoadError after release deployment
        events.Add(new LogEvent
        {
            Timestamp = now.AddMinutes(-18),
            ProjectId = projectId,
            Level = LogEventLevel.Error,
            EventType = LogEventType.Frontend,
            ServiceName = "mall-web-vue",
            Environment = "production",
            Release = "2.4.0",
            UserId = "usr_30199",
            Message = "ChunkLoadError: Failed to fetch dynamically imported module: https://shop.sunlog.dev/assets/ReportChart-88e21a.js",
            ExceptionType = "ChunkLoadError",
            StackTrace = """
                at loadRouteComponent (https://shop.sunlog.dev/assets/router-3b7a11.js:92:18)
                at navigateAsync (https://shop.sunlog.dev/assets/router-3b7a11.js:144:9)
                """,
            Http = new HttpContextInfo { Method = "GET", Url = "https://shop.sunlog.dev/analytics/sales", StatusCode = 404 },
            Tags = new() { ["framework"] = "Vue 3", ["cdn"] = "aliyun-oss" }
        });

        // 5. Database deadlock / SQL issue in inventory service
        events.Add(new LogEvent
        {
            Timestamp = now.AddMinutes(-35),
            ProjectId = projectId,
            Level = LogEventLevel.Fatal,
            EventType = LogEventType.Error,
            ServiceName = "inventory-worker",
            Environment = "production",
            Release = "2.4.1",
            DurationMs = 5020,
            UserId = "sys_worker",
            Message = "NpgsqlException: 40P01: deadlock detected while updating warehouse_stock row id=77120",
            ExceptionType = "Npgsql.NpgsqlException",
            StackTrace = """
                at Acme.Inventory.StockRepository+<DeductBatchAsync>d__9.MoveNext() in D:\src\Inventory\StockRepository.cs:line 205
                at Acme.Inventory.Workers.StockSyncConsumer+<HandleAsync>d__4.MoveNext() in D:\src\Inventory\Workers\StockSyncConsumer.cs:line 77
                """,
            Tags = new() { ["db"] = "postgres", ["queue"] = "stock.deduct" }
        });

        // 6. Historical Info / Warning operational logs across last 22 hours so the 24h ECharts chart looks realistic
        var services = new[] { "order-service", "payment-gateway", "auth-service", "mall-web-vue", "inventory-worker" };
        var infoMsgs = new[]
        {
            "HTTP GET /api/products/hot completed in 24ms (200 OK)",
            "订单创建成功并已推送异步库存扣减消息",
            "定时刷新分布式配置中心缓存完成，共加载 42 项配置",
            "JWT 令牌续签成功，客户端 IP 10.0.4.18",
            "前端首屏 LCP 指标上报：812ms（优良）",
            "慢查询告警：SELECT * FROM order_items WHERE user_id = ? 耗时 1180ms",
            "下游物流查询接口限流触发，自动切换至本地缓存兜底"
        };

        var remaining = Math.Max(0, count - events.Count);
        for (var i = 0; i < remaining; i++)
        {
            var hoursAgo = Random.Shared.NextDouble() * 22.0;
            var isWarn = i % 5 == 0;
            var svc = services[i % services.Length];
            events.Add(new LogEvent
            {
                Timestamp = now.AddHours(-hoursAgo),
                ProjectId = projectId,
                Level = isWarn ? LogEventLevel.Warning : LogEventLevel.Info,
                EventType = svc == "mall-web-vue" ? LogEventType.Trace : LogEventType.Log,
                ServiceName = svc,
                Environment = "production",
                Release = "2.4.1",
                TraceId = $"tr_{Guid.NewGuid():N}"[..20],
                DurationMs = isWarn ? Random.Shared.Next(800, 1600) : Random.Shared.Next(8, 120),
                UserId = $"usr_{Random.Shared.Next(10000, 10040)}",
                Message = infoMsgs[i % infoMsgs.Length],
                Tags = new() { ["env"] = "prod", ["host"] = $"pod-{i % 4 + 1}" }
            });
        }

        return events;
    }
}
