using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SunLog.Sdk;

/// <summary>
/// Zero-dependency, non-blocking .NET client for SunLog.
/// Uses a lock-free bounded queue + background micro-batching + Gzip compression + exponential retry
/// with race-free atomic FlushAsync() and graceful shutdown draining.
/// </summary>
public sealed class SunLogClient : IAsyncDisposable, IDisposable
{
    private static readonly string SdkTag =
        $"sunlog-dotnet/{typeof(SunLogClient).Assembly.GetName().Version?.ToString(3) ?? "1.2.1"}";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AsyncLocal<ConcurrentQueue<SunLogBreadcrumb>?> _requestBreadcrumbs = new();

    private readonly SunLogClientOptions _options;
    private readonly HttpClient _httpClient;
    private readonly ConcurrentQueue<SunLogPayload> _queue = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // _loopCts wakes/stops the background wait loop immediately on Dispose;
    // _shutdownCts stays uncancelled during the graceful shutdown window so in-flight HTTP batches finish cleanly!
    private readonly CancellationTokenSource _loopCts = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;
    private readonly Uri _ingestUri;

    private int _disposed;
    private int _currentQueued;
    private long _enqueuedCount;
    private long _sentCount;
    private long _droppedCount;
    private long _admittedCount;
    private long _notAdmittedCount;
    private long _unconfirmedAdmissionCount;

    /// <summary>Gets the active client configuration options.</summary>
    public SunLogClientOptions Options => _options;

    /// <summary>Gets the total number of events enqueued for delivery.</summary>
    public long EnqueuedCount => Volatile.Read(ref _enqueuedCount);

    /// <summary>Gets the number of events sent in requests that received an HTTP success status.</summary>
    public long SentCount => Volatile.Read(ref _sentCount);

    /// <summary>Gets the number of events dropped due to queue saturation, serialization failure, or delivery failure.</summary>
    public long DroppedCount => Volatile.Read(ref _droppedCount);

    /// <summary>Gets the number of events the server confirmed entering its queue, not necessarily persisted.</summary>
    public long AdmittedCount => Volatile.Read(ref _admittedCount);

    /// <summary>Gets the number of events the server confirmed it did not enqueue in successful HTTP requests.</summary>
    public long NotAdmittedCount => Volatile.Read(ref _notAdmittedCount);

    /// <summary>Gets the number of events sent successfully over HTTP without a usable admission receipt.</summary>
    public long UnconfirmedAdmissionCount => Volatile.Read(ref _unconfirmedAdmissionCount);

    /// <summary>
    /// Initializes a new instance of <see cref="SunLogClient"/> and starts its background micro-batching worker.
    /// </summary>
    /// <param name="options">Client connection, batching, and retry options.</param>
    public SunLogClient(SunLogClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        var baseUrl = string.IsNullOrWhiteSpace(_options.ServerUrl)
            ? "http://localhost:5100"
            : _options.ServerUrl.TrimEnd('/');
        _ingestUri = new Uri($"{baseUrl}/api/v1/ingest");

        _httpClient = _options.HttpMessageHandler is not null
            ? new HttpClient(_options.HttpMessageHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        _workerTask = Task.Run(() => WorkerLoopAsync(_loopCts.Token, _shutdownCts.Token));
    }

    /// <summary>
    /// Starts a fresh async-local breadcrumb scope for the current request or logical operation.
    /// </summary>
    public void BeginScopeBreadcrumbs()
    {
        _requestBreadcrumbs.Value = new ConcurrentQueue<SunLogBreadcrumb>();
    }

    /// <summary>
    /// Appends a contextual breadcrumb to the current async-local scope.
    /// </summary>
    /// <param name="category">Logical breadcrumb category (for example, <c>db</c> or <c>http.request</c>).</param>
    /// <param name="message">Human-readable breadcrumb message.</param>
    /// <param name="level">Severity level of the breadcrumb (default <c>info</c>).</param>
    /// <param name="data">Optional key/value metadata attached to the breadcrumb.</param>
    public void AddBreadcrumb(string category, string message, string level = "info", Dictionary<string, string>? data = null)
    {
        var q = _requestBreadcrumbs.Value;
        if (q is null)
        {
            q = new ConcurrentQueue<SunLogBreadcrumb>();
            _requestBreadcrumbs.Value = q;
        }

        q.Enqueue(new SunLogBreadcrumb
        {
            Timestamp = DateTimeOffset.UtcNow,
            Category = category,
            Message = message,
            Level = level,
            Data = data
        });

        var max = Math.Max(1, _options.MaxBreadcrumbs);
        while (q.Count > max)
            q.TryDequeue(out _);
    }

    /// <summary>
    /// Captures and enqueues an exception event along with stack trace, HTTP metadata, and current scope breadcrumbs.
    /// </summary>
    /// <param name="exception">The exception to capture.</param>
    /// <param name="message">Optional override message (defaults to <see cref="Exception.Message"/>).</param>
    /// <param name="http">Optional HTTP request/response context.</param>
    /// <param name="tags">Optional event tags.</param>
    /// <param name="properties">Optional structured event properties.</param>
    /// <param name="userId">Optional authenticated user identifier.</param>
    /// <param name="userEmail">Optional authenticated user email.</param>
    /// <param name="durationMs">Optional operation duration in milliseconds.</param>
    /// <param name="traceId">Optional fallback distributed trace identifier.</param>
    public void CaptureException(
        Exception exception,
        string? message = null,
        SunLogHttpContext? http = null,
        Dictionary<string, string>? tags = null,
        Dictionary<string, object?>? properties = null,
        string? userId = null,
        string? userEmail = null,
        double durationMs = 0,
        string? traceId = null)
    {
        if (exception is null) return;

        var payload = BuildBasePayload("error", "error", message ?? exception.Message, tags, properties, userId, userEmail, durationMs, traceId);
        payload.ExceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        payload.StackTrace = exception.ToString();
        payload.Http = http;
        payload.Breadcrumbs = SnapshotBreadcrumbs();

        Enqueue(payload);
    }

    /// <summary>
    /// Enqueues a structured log or error event if <paramref name="level"/> meets <see cref="SunLogClientOptions.MinimumLevel"/>.
    /// </summary>
    /// <param name="level">Severity level string (for example, <c>info</c>, <c>warning</c>, or <c>error</c>).</param>
    /// <param name="message">Event message text.</param>
    /// <param name="tags">Optional event tags.</param>
    /// <param name="properties">Optional structured properties.</param>
    /// <param name="durationMs">Optional operation duration in milliseconds.</param>
    /// <param name="userId">Optional user identifier.</param>
    /// <param name="http">Optional HTTP context.</param>
    /// <param name="exception">Optional exception associated with the log entry.</param>
    /// <param name="traceId">Optional fallback distributed trace identifier.</param>
    /// <param name="exceptionType">Optional explicit exception type name when <paramref name="exception"/> is null.</param>
    public void Log(
        string level,
        string message,
        Dictionary<string, string>? tags = null,
        Dictionary<string, object?>? properties = null,
        double durationMs = 0,
        string? userId = null,
        SunLogHttpContext? http = null,
        Exception? exception = null,
        string? traceId = null,
        string? exceptionType = null)
    {
        if (!IsLevelEnabled(level)) return;

        var normalizedLevel = NormalizeLevel(level);
        var eventType = exception is not null || normalizedLevel is "error" or "fatal" ? "error" : "log";
        var payload = BuildBasePayload(normalizedLevel, eventType, message, tags, properties, userId, null, durationMs, traceId);
        payload.Http = http;
        if (exception is not null)
        {
            payload.ExceptionType = exceptionType ?? exception.GetType().FullName ?? exception.GetType().Name;
            payload.StackTrace = exception.ToString();
            payload.Breadcrumbs = SnapshotBreadcrumbs();
        }
        else if (normalizedLevel is "error" or "fatal")
        {
            if (!string.IsNullOrWhiteSpace(exceptionType))
                payload.ExceptionType = exceptionType;
            payload.Breadcrumbs = SnapshotBreadcrumbs();
        }

        Enqueue(payload);
    }

    /// <summary>Enqueues an informational log event.</summary>
    /// <param name="message">Event message text.</param>
    /// <param name="properties">Optional structured properties.</param>
    public void Info(string message, Dictionary<string, object?>? properties = null) => Log("info", message, properties: properties);

    /// <summary>Enqueues a warning log event.</summary>
    /// <param name="message">Event message text.</param>
    /// <param name="properties">Optional structured properties.</param>
    public void Warn(string message, Dictionary<string, object?>? properties = null) => Log("warning", message, properties: properties);

    /// <summary>Enqueues an error log event with an optional exception.</summary>
    /// <param name="message">Event message text.</param>
    /// <param name="ex">Optional exception to attach.</param>
    /// <param name="properties">Optional structured properties.</param>
    public void Error(string message, Exception? ex = null, Dictionary<string, object?>? properties = null) => Log("error", message, properties: properties, exception: ex);

    /// <summary>
    /// Atomically drains and ships all queued events to SunLog Server.
    /// </summary>
    public Task FlushAsync(CancellationToken ct = default)
        => FlushInternalAsync(maxRetriesOverride: null, ct);

    private async Task FlushInternalAsync(int? maxRetriesOverride, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var maxBatch = Math.Max(1, _options.BatchSize);
            var batch = new List<SunLogPayload>(Math.Min(maxBatch, 256));

            while (true)
            {
                batch.Clear();
                while (batch.Count < maxBatch && _queue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref _currentQueued);
                    batch.Add(item);
                }

                if (batch.Count == 0)
                    break;

                await SendBatchCoreAsync(batch, maxRetriesOverride, ct);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private SunLogPayload BuildBasePayload(
        string level,
        string eventType,
        string message,
        Dictionary<string, string>? tags,
        Dictionary<string, object?>? properties,
        string? userId,
        string? userEmail,
        double durationMs,
        string? traceIdOverride = null)
    {
        var mergedTags = new Dictionary<string, string>(_options.DefaultTags, StringComparer.OrdinalIgnoreCase)
        {
            ["sdk"] = SdkTag,
            ["machine"] = Environment.MachineName
        };
        if (tags is not null)
        {
            foreach (var kv in tags)
                mergedTags[kv.Key] = kv.Value;
        }

        var activity = Activity.Current;
        var isW3c = activity is { IdFormat: ActivityIdFormat.W3C };
        var resolvedTraceId = !string.IsNullOrWhiteSpace(traceIdOverride)
            ? traceIdOverride
            : (isW3c ? activity!.TraceId.ToString() : null);
        return new SunLogPayload
        {
            Timestamp = DateTimeOffset.UtcNow,
            Level = level,
            EventType = eventType,
            ServiceName = _options.ServiceName,
            Environment = _options.Environment,
            Release = _options.Release,
            TraceId = resolvedTraceId,
            SpanId = isW3c ? activity!.SpanId.ToString() : null,
            DurationMs = durationMs,
            UserId = userId,
            UserEmail = userEmail,
            Message = message,
            Tags = mergedTags,
            Properties = properties is null
                ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(properties, StringComparer.OrdinalIgnoreCase)
        };
    }

    private List<SunLogBreadcrumb> SnapshotBreadcrumbs()
    {
        var q = _requestBreadcrumbs.Value;
        return q is null ? [] : q.ToList();
    }

    private void Enqueue(SunLogPayload payload)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_options.BeforeSend is { } beforeSend)
        {
            try
            {
                var transformed = beforeSend(payload);
                if (transformed is null)
                    return;
                payload = transformed;
            }
            catch
            {
                // Never allow user BeforeSend hook exceptions to disrupt host application execution
            }
        }

        var cap = Math.Max(100, _options.QueueCapacity);
        if (Volatile.Read(ref _currentQueued) >= cap && _queue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _currentQueued);
            Interlocked.Increment(ref _droppedCount);
        }

        _queue.Enqueue(payload);
        var count = Interlocked.Increment(ref _currentQueued);
        Interlocked.Increment(ref _enqueuedCount);

        if ((count == 1 || count % Math.Max(1, _options.BatchSize) == 0) && _signal.CurrentCount == 0)
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task WorkerLoopAsync(CancellationToken loopCt, CancellationToken sendCt)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_options.FlushIntervalMs, 100, 10_000));

        while (!loopCt.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(interval, loopCt);

                // Coalesce bursty writes briefly unless batch size already reached
                if (Volatile.Read(ref _currentQueued) > 0 && Volatile.Read(ref _currentQueued) < _options.BatchSize)
                {
                    await Task.Delay(Math.Min(150, _options.FlushIntervalMs), loopCt);
                }

                if (Volatile.Read(ref _currentQueued) > 0)
                    await FlushInternalAsync(maxRetriesOverride: null, sendCt);
            }
            catch (OperationCanceledException) when (loopCt.IsCancellationRequested || sendCt.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                try { await Task.Delay(300, loopCt); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task SendBatchCoreAsync(List<SunLogPayload> batch, int? maxRetriesOverride = null, CancellationToken ct = default)
    {
        var (jsonBytes, validCount, serializeDropped) = SerializeBatchSafe(batch);
        if (serializeDropped > 0)
            Interlocked.Add(ref _droppedCount, serializeDropped);
        if (jsonBytes is null || validCount == 0)
            return;

        byte[] bodyBytes = jsonBytes;
        var isGzip = false;
        var retries = Math.Clamp(maxRetriesOverride ?? _options.MaxRetries, 0, 5);
        var sent = false;
        var httpAttempted = false;
        var requeued = false;
        try
        {
            if (_options.EnableGzip && jsonBytes.Length >= 512)
            {
                using var ms = new MemoryStream();
                await using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    await gzip.WriteAsync(jsonBytes, ct);
                }
                bodyBytes = ms.ToArray();
                isGzip = true;
            }

            for (var attempt = 0; attempt <= retries; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, _ingestUri);
                    if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                        req.Headers.TryAddWithoutValidation("X-SunLog-Key", _options.ApiKey);

                    var content = new ByteArrayContent(bodyBytes);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    if (isGzip)
                        content.Headers.ContentEncoding.Add("gzip");
                    req.Content = content;

                    httpAttempted = true;
                    using var resp = await _httpClient.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        // A 2xx alone does not tell us how many events entered the server queue.
                        // Never replay a successful POST based on aggregate or missing receipt counts.
                        await RecordAdmissionAsync(resp.Content, validCount);
                        Interlocked.Add(ref _sentCount, validCount);
                        sent = true;
                        return;
                    }

                    // Do not retry non-transient 4xx client errors (except 408 Request Timeout & 429 Too Many Requests)
                    var code = (int)resp.StatusCode;
                    if (code >= 400 && code < 500 && code != 408 && code != 429)
                        return;
                }
                catch when (!ct.IsCancellationRequested)
                {
                    // Retry with exponential backoff
                }

                if (attempt < retries)
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1) * (attempt + 1)), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !httpAttempted && Volatile.Read(ref _disposed) == 0)
        {
            // Cancelled before any HTTP request went out: safely restore events to the queue so nothing vanishes untracked
            foreach (var item in batch)
            {
                _queue.Enqueue(item);
                Interlocked.Increment(ref _currentQueued);
            }
            requeued = true;
            throw;
        }
        finally
        {
            if (!sent && !requeued)
                Interlocked.Add(ref _droppedCount, validCount);
        }
    }

    private async Task RecordAdmissionAsync(HttpContent content, int sentCount)
    {
        try
        {
            // SendAsync has already buffered this response. A missing or invalid receipt
            // must not be treated as a failed send and trigger another POST.
            using var stream = await content.ReadAsStreamAsync();
            using var receipt = await JsonDocument.ParseAsync(stream);
            var root = receipt.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && TryReadCount(root, "received", out var received)
                && received == sentCount
                && TryReadCount(root, "accepted", out var accepted)
                && accepted >= 0 && accepted <= received)
            {
                Interlocked.Add(ref _admittedCount, accepted);
                Interlocked.Add(ref _notAdmittedCount, received - accepted);
                return;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            // Legacy servers and proxies may give us no usable receipt.
        }

        Interlocked.Add(ref _unconfirmedAdmissionCount, sentCount);
    }

    private static bool TryReadCount(JsonElement root, string name, out int count)
    {
        count = 0;
        return root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out count);
    }

    private static (byte[]? JsonBytes, int ValidCount, int DroppedCount) SerializeBatchSafe(List<SunLogPayload> batch)
    {
        try
        {
            return (JsonSerializer.SerializeToUtf8Bytes(batch, JsonOptions), batch.Count, 0);
        }
        catch
        {
            var sanitized = new List<SunLogPayload>(batch.Count);
            var dropped = 0;

            foreach (var item in batch)
            {
                try
                {
                    _ = JsonSerializer.SerializeToUtf8Bytes(item, JsonOptions);
                    sanitized.Add(item);
                    continue;
                }
                catch
                {
                    // Fall through to isolate/sanitize unserializable properties on this single item
                }

                try
                {
                    var safeProps = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    if (item.Properties is not null)
                    {
                        foreach (var kv in item.Properties)
                        {
                            try
                            {
                                _ = JsonSerializer.SerializeToUtf8Bytes(kv.Value, JsonOptions);
                                safeProps[kv.Key] = kv.Value;
                            }
                            catch
                            {
                                safeProps[kv.Key] = SafeStringify(kv.Value);
                            }
                        }
                    }

                    var cleaned = new SunLogPayload
                    {
                        Id = item.Id,
                        Timestamp = item.Timestamp,
                        Level = item.Level,
                        EventType = item.EventType,
                        ServiceName = item.ServiceName,
                        Environment = item.Environment,
                        Release = item.Release,
                        TraceId = item.TraceId,
                        SpanId = item.SpanId,
                        DurationMs = double.IsFinite(item.DurationMs) ? item.DurationMs : 0,
                        UserId = item.UserId,
                        UserEmail = item.UserEmail,
                        Message = item.Message,
                        ExceptionType = item.ExceptionType,
                        StackTrace = item.StackTrace,
                        Breadcrumbs = item.Breadcrumbs,
                        Http = item.Http,
                        Tags = item.Tags,
                        Properties = safeProps
                    };

                    _ = JsonSerializer.SerializeToUtf8Bytes(cleaned, JsonOptions);
                    sanitized.Add(cleaned);
                }
                catch
                {
                    dropped++;
                }
            }

            if (sanitized.Count == 0)
                return (null, 0, dropped);

            try
            {
                return (JsonSerializer.SerializeToUtf8Bytes(sanitized, JsonOptions), sanitized.Count, dropped);
            }
            catch
            {
                return (null, 0, batch.Count);
            }
        }
    }

    private static string SafeStringify(object? value)
    {
        if (value is null) return string.Empty;
        try
        {
            return value.ToString() ?? "[Unserializable]";
        }
        catch (Exception)
        {
            return $"[Unserializable:{value.GetType().Name}]";
        }
    }

    /// <summary>
    /// Determines whether the specified severity level passes the configured <see cref="SunLogClientOptions.MinimumLevel"/>.
    /// </summary>
    /// <param name="level">Severity level name to evaluate.</param>
    /// <returns><see langword="true"/> if events at <paramref name="level"/> will be enqueued; otherwise <see langword="false"/>.</returns>
    public bool IsLevelEnabled(string level) => LevelRank(level) >= LevelRank(_options.MinimumLevel);

    private static int LevelRank(string? level) => (level ?? "info").ToLowerInvariant() switch
    {
        "trace" or "verbose" => 0,
        "debug" => 1,
        "info" or "information" => 2,
        "warn" or "warning" => 3,
        "error" => 4,
        "fatal" or "critical" => 5,
        _ => 2
    };

    private static string NormalizeLevel(string level) => (level ?? "info").Trim().ToLowerInvariant() switch
    {
        "trace" or "verbose" => "trace",
        "debug" => "debug",
        "info" or "information" => "info",
        "warn" or "warning" => "warning",
        "error" => "error",
        "fatal" or "critical" => "fatal",
        _ => "info"
    };

    /// <summary>
    /// Gracefully stops the background worker, drains buffered events within a bounded shutdown window, and releases resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 1. Signal background loop to stop waiting WITHOUT cancelling any already in-flight HTTP send
        await _loopCts.CancelAsync();
        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (TimeoutException)
        {
            // Only abort in-flight HTTP send if the remote server is genuinely unresponsive past the grace timeout
            await _shutdownCts.CancelAsync();
            try { await _workerTask; }
            catch (Exception) { }
        }
        catch (Exception)
        {
            // Worker exited cleanly or canceled
        }

        // 2. Drain any remaining events still buffered in _queue with a bounded shutdown timeout
        try
        {
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await FlushInternalAsync(maxRetriesOverride: 0, drainCts.Token);
        }
        catch (Exception) { }

        _loopCts.Dispose();
        _shutdownCts.Dispose();
        _signal.Dispose();
        _sendLock.Dispose();
        _httpClient.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Offload to thread pool to avoid sync-over-async deadlocks under single-threaded SynchronizationContexts
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }
}
