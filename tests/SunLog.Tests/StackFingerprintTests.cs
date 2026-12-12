using SunLog.Core.Models;
using SunLog.Core.Stacking;
using Xunit;

namespace SunLog.Tests;

public sealed class StackFingerprintTests
{
    private readonly StackFingerprintEngine _engine = new();

    [Fact]
    public void DotNetAsyncStateMachineAndDynamicIds_CollapseToSameStackHash()
    {
        var ev1 = new LogEvent
        {
            ProjectId = "proj-1",
            Level = LogEventLevel.Error,
            EventType = LogEventType.Error,
            ServiceName = "order-api",
            ExceptionType = "System.NullReferenceException",
            Message = "Null ref for order 12345678 and user 550e8400-e29b-41d4-a716-446655440000",
            StackTrace = """
                at Acme.Orders.CheckoutService+<CreateAsync>d__14.MoveNext() in D:\src\CheckoutService.cs:line 88
                at Microsoft.AspNetCore.Mvc.Infrastructure.ActionMethodExecutor.Execute()
                """
        };

        var ev2 = new LogEvent
        {
            ProjectId = "proj-1",
            Level = LogEventLevel.Error,
            EventType = LogEventType.Error,
            ServiceName = "order-api",
            ExceptionType = "System.NullReferenceException",
            Message = "Null ref for order 99887766 and user 11111111-2222-3333-4444-555555555555",
            StackTrace = """
                at Acme.Orders.CheckoutService+<CreateAsync>d__99.MoveNext() in D:\src\CheckoutService.cs:line 92
                at Microsoft.AspNetCore.Mvc.Infrastructure.ActionMethodExecutor.Execute()
                """
        };

        var r1 = _engine.Compute(ev1);
        var r2 = _engine.Compute(ev2);

        Assert.Equal(r1.StackHash, r2.StackHash);
        Assert.Equal("Acme.Orders.CheckoutService.CreateAsync", r1.Culprit);
        Assert.Equal(2, r1.ParsedFrames.Count);
        Assert.True(r1.ParsedFrames[0].InApp);
        Assert.False(r1.ParsedFrames[1].InApp);
    }

    [Fact]
    public void JavaScriptV8StackTrace_ParsesFramesAndMarksChunkFramesOutOfApp()
    {
        var ev = new LogEvent
        {
            ProjectId = "proj-web",
            Level = LogEventLevel.Error,
            EventType = LogEventType.Frontend,
            ServiceName = "mall-web-vue",
            ExceptionType = "TypeError",
            Message = "Cannot read properties of undefined (reading 'price')",
            StackTrace = """
                at formatCartSummary (https://shop.sunlog.dev/assets/CheckoutView.js:184:29)
                at callWithErrorHandling (https://shop.sunlog.dev/assets/chunk-vue.js:158:22)
                """
        };

        var fp = _engine.Compute(ev);

        Assert.Equal(2, fp.ParsedFrames.Count);
        Assert.Equal("formatCartSummary", fp.ParsedFrames[0].Function);
        Assert.Equal("https://shop.sunlog.dev/assets/CheckoutView.js", fp.ParsedFrames[0].FileName);
        Assert.Equal(184, fp.ParsedFrames[0].LineNumber);
        Assert.Equal(29, fp.ParsedFrames[0].ColumnNumber);
        Assert.True(fp.ParsedFrames[0].InApp);
        Assert.False(fp.ParsedFrames[1].InApp);
    }
}
