using System.Diagnostics;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Stacking;
using SunLog.Storage.Sqlite;

var totalEvents = args.Length > 0 && int.TryParse(args[0], out var n) ? Math.Clamp(n, 1000, 100_000) : 10_000;
const int batchSize = 500;
var tempDb = Path.Combine(Path.GetTempPath(), $"sunlog-bench-{Guid.NewGuid():N}.db");

Console.WriteLine($"SunLog Performance Benchmark (.NET {Environment.Version})");
Console.WriteLine($"Target volume: {totalEvents:N0} events | Batch size: {batchSize}");
Console.WriteLine(new string('-', 64));

try
{
    using var store = new SqliteSunLogStorage($"Data Source={tempDb};Cache=Shared");
    await store.InitializeAsync();

    var scrubber = new PiiScrubber();
    var fpEngine = new StackFingerprintEngine();
    var baseTs = DateTimeOffset.UtcNow.AddMinutes(-30);

    // Prepare realistic log payloads
    var allEvents = new List<LogEvent>(totalEvents);
    for (var i = 0; i < totalEvents; i++)
    {
        var isErr = i % 10 == 0;
        allEvents.Add(new LogEvent
        {
            Id = $"ev_{i:D8}",
            Timestamp = baseTs.AddMilliseconds(i * 150),
            ProjectId = "proj-default",
            Level = isErr ? LogEventLevel.Error : LogEventLevel.Info,
            EventType = isErr ? LogEventType.Error : LogEventType.Log,
            ServiceName = isErr ? "payment-gateway" : "order-service",
            Environment = "production",
            Release = "1.0.0",
            TraceId = $"tr_{i / 5:D8}",
            DurationMs = isErr ? 2400 : 18,
            UserId = $"usr_{i % 500}",
            Message = isErr
                ? $"PaymentTimeoutException: gateway timeout for order #{100000 + i} token=Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ0ZXN0In0.sig1234567890"
                : $"HTTP GET /api/orders/{i} completed in 18ms (200 OK)",
            ExceptionType = isErr ? "System.TimeoutException" : null,
            StackTrace = isErr
                ? "at Acme.Payment.Gateway+<ChargeAsync>d__4.MoveNext() in D:\\src\\Gateway.cs:line 88"
                : null
        });
    }

    // 1. Measure PII Scrubbing + Smart Fingerprinting CPU throughput
    var swCpu = Stopwatch.StartNew();
    for (var i = 0; i < allEvents.Count; i++)
    {
        var clean = scrubber.Scrub(allEvents[i]);
        if (clean.Level >= LogEventLevel.Error)
        {
            var fp = fpEngine.Compute(clean);
            clean = clean with { StackHash = fp.StackHash, StackFrames = fp.ParsedFrames };
        }
        allEvents[i] = clean;
    }
    swCpu.Stop();
    var cpuOps = totalEvents / Math.Max(0.001, swCpu.Elapsed.TotalSeconds);

    // 2. Measure SQLite WAL + FTS5 Trigram Batch Write Throughput
    var swWrite = Stopwatch.StartNew();
    for (var offset = 0; offset < allEvents.Count; offset += batchSize)
    {
        var slice = allEvents.GetRange(offset, Math.Min(batchSize, allEvents.Count - offset));
        await store.WriteBatchAsync(slice);
    }
    swWrite.Stop();
    var writeOps = totalEvents / Math.Max(0.001, swWrite.Elapsed.TotalSeconds);

    // 3. Measure FTS5 Trigram Full-Text Query Latency
    var swFts = Stopwatch.StartNew();
    var ftsRes = await store.QueryEventsAsync(new EventQuery { Search = "PaymentTimeout", PageSize = 50 });
    swFts.Stop();

    // 4. Measure 24h Histogram Aggregation Latency
    var swHist = Stopwatch.StartNew();
    var hist = await store.GetHistogramAsync(new HistogramQuery
    {
        ProjectId = "proj-default",
        FromUtc = DateTimeOffset.UtcNow.AddHours(-24),
        ToUtc = DateTimeOffset.UtcNow,
        BucketMinutes = 60
    });
    swHist.Stop();

    var memMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
    var dbSizeMb = new FileInfo(tempDb).Length / (1024.0 * 1024.0);

    Console.WriteLine($"| Metric | Result |");
    Console.WriteLine($"| :--- | :--- |");
    Console.WriteLine($"| PII Scrub + Stack Fingerprinting | {cpuOps:N0} events/sec ({swCpu.ElapsedMilliseconds} ms) |");
    Console.WriteLine($"| SQLite WAL + FTS5 Trigram Batch Write | {writeOps:N0} events/sec ({swWrite.ElapsedMilliseconds} ms for {totalEvents:N0}) |");
    Console.WriteLine($"| FTS5 Trigram Full-Text Search (matched {ftsRes.TotalCount:N0}) | {swFts.Elapsed.TotalMilliseconds:F2} ms |");
    Console.WriteLine($"| 24h Histogram Aggregation ({hist.Count} buckets) | {swHist.Elapsed.TotalMilliseconds:F2} ms |");
    Console.WriteLine($"| Process Working Set Memory | {memMb:F1} MB |");
    Console.WriteLine($"| SQLite DB File Size ({totalEvents:N0} events + FTS5) | {dbSizeMb:F2} MB |");
}
finally
{
    try { File.Delete(tempDb); } catch { }
    try { File.Delete(tempDb + "-wal"); } catch { }
    try { File.Delete(tempDb + "-shm"); } catch { }
}
