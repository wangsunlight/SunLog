using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;

namespace SunLog.Pipeline;

/// <summary>
/// High-throughput, fault-isolated, idempotent ingestion pipeline backed by Bounded ConcurrentQueue
/// + Disk WAL (full event &amp; stack recovery) + Micro-Batching + Deep PII Scrubbing + Smart Stacking
/// + Live Tail Broadcast + Atomic Cooldown Alerting + Per-Project Retention Purge.
/// </summary>
public sealed class SunLogIngestionPipeline : BackgroundService
{
    private const int RecentDedupCapacity = 50_000;

    private readonly ISunLogMetadataStore _metadataStore;
    private readonly ISunLogEventStore _eventStore;
    private readonly SunLogPipelineOptions _options;
    private readonly StackFingerprintEngine _fingerprintEngine;
    private readonly PiiScrubber _piiScrubber;
    private readonly LiveTailHub _liveTailHub;
    private readonly AlertEngine _alertEngine;
    private readonly DiskWalBuffer _wal;
    private readonly ILogger<SunLogIngestionPipeline> _logger;
    private readonly ConcurrentQueue<LogEvent> _queue = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _flushLock = new(1, 1);

    // Fast in-memory bounded deduplication ring (complements DB-level INSERT OR IGNORE idempotency)
    private readonly ConcurrentDictionary<string, byte> _recentEventIds = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _recentEventOrder = new();

    private long _queuedCount;
    private long _totalIngested;
    private long _totalDropped;
    private long _totalDuplicatesSkipped;
    private long _totalPoisonQuarantined;

    public long QueuedCount => Volatile.Read(ref _queuedCount);
    public long TotalIngested => Volatile.Read(ref _totalIngested);
    public long TotalDropped => Volatile.Read(ref _totalDropped);
    public long TotalDuplicatesSkipped => Volatile.Read(ref _totalDuplicatesSkipped);
    public long TotalPoisonQuarantined => Volatile.Read(ref _totalPoisonQuarantined);

    public SunLogIngestionPipeline(
        ISunLogMetadataStore metadataStore,
        ISunLogEventStore eventStore,
        SunLogPipelineOptions options,
        StackFingerprintEngine fingerprintEngine,
        PiiScrubber piiScrubber,
        LiveTailHub liveTailHub,
        AlertEngine alertEngine,
        ILogger<SunLogIngestionPipeline> logger)
    {
        _metadataStore = metadataStore;
        _eventStore = eventStore;
        _options = options;
        _fingerprintEngine = fingerprintEngine;
        _piiScrubber = piiScrubber;
        _liveTailHub = liveTailHub;
        _alertEngine = alertEngine;
        _logger = logger;
        _wal = new DiskWalBuffer(options.WalDirectory, options.EnableDiskWal);
    }

    public int EnqueueBatch(IEnumerable<LogEvent> events)
    {
        var capacity = Math.Max(1000, _options.ChannelCapacity);
        var accepted = 0;

        foreach (var raw in events)
        {
            if (raw is null) continue;
            if (!ShouldAcceptBySampling(raw))
                continue;

            if (Volatile.Read(ref _queuedCount) >= capacity)
            {
                Interlocked.Increment(ref _totalDropped);
                continue;
            }

            _queue.Enqueue(raw);
            Interlocked.Increment(ref _queuedCount);
            accepted++;
        }

        if (accepted > 0 && _signal.CurrentCount == 0)
        {
            try { _signal.Release(); }
            catch (SemaphoreFullException) { }
        }

        return accepted;
    }

    /// <summary>
    /// Atomically drains all queued events and commits them to storage.
    /// </summary>
    public async Task FlushNowAsync(CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct);
        try
        {
            var maxBatch = Math.Max(1, _options.BatchSize);
            var batch = new List<LogEvent>(Math.Min(maxBatch, 1024));

            while (true)
            {
                batch.Clear();
                while (batch.Count < maxBatch && _queue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref _queuedCount);
                    batch.Add(item);
                }

                if (batch.Count == 0)
                    break;

                await ProcessBatchCoreAsync(batch, ct);
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>
    /// Replays all pending WAL segments on disk, rebuilding BOTH events AND issue stacks/alerts idempotently.
    /// </summary>
    public async Task<int> ReplayPendingWalAsync(CancellationToken ct = default)
    {
        var totalReplayed = 0;
        var pending = await _wal.ReadPendingSegmentsAsync(ct);
        foreach (var (path, events) in pending)
        {
            try
            {
                var (prepared, stackUpdates) = PrepareEventsFaultTolerantly(events, alreadyScrubbed: false);
                var committed = await CommitPreparedBatchIdempotentlyAsync(prepared, stackUpdates, ct);
                _wal.CommitSegment(path);
                totalReplayed += committed;
                _logger.LogInformation("Replayed {Count}/{Total} events (with issue stacks) from WAL segment {Path}", committed, events.Count, Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to replay WAL segment {Path}; keeping segment for retry", path);
            }
        }
        return totalReplayed;
    }

    /// <summary>
    /// Purges expired events independently per project honoring each project's own RetentionDays setting.
    /// </summary>
    public async Task<long> RunRetentionPurgeNowAsync(CancellationToken ct = default)
    {
        long totalDeleted = 0;
        try
        {
            var projects = await _metadataStore.GetProjectsAsync(ct);
            var now = DateTimeOffset.UtcNow;

            foreach (var project in projects)
            {
                var days = Math.Clamp(project.RetentionDays, 1, 3650);
                var cutoff = now.AddDays(-days);
                var deleted = await _eventStore.PurgeOlderThanAsync(cutoff, project.Id, ct);
                totalDeleted += deleted;
                if (deleted > 0)
                    _logger.LogInformation("Purged {Deleted} expired events for project {ProjectId} (retention={Days}d)", deleted, project.Id, days);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Per-project retention purge encountered an error");
        }
        return totalDeleted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ReplayPendingWalAsync(stoppingToken);

        var flushInterval = TimeSpan.FromMilliseconds(Math.Clamp(_options.FlushIntervalMs, 50, 5000));
        var lastPurge = DateTimeOffset.UtcNow;
        var lastWalReplay = DateTimeOffset.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(flushInterval, stoppingToken);

                if (Volatile.Read(ref _queuedCount) > 0 && Volatile.Read(ref _queuedCount) < _options.BatchSize)
                {
                    await Task.Delay(Math.Min(120, _options.FlushIntervalMs), stoppingToken);
                }

                if (Volatile.Read(ref _queuedCount) > 0)
                    await FlushNowAsync(stoppingToken);

                var now = DateTimeOffset.UtcNow;
                if ((now - lastWalReplay).TotalSeconds >= 45)
                {
                    lastWalReplay = now;
                    await ReplayPendingWalAsync(stoppingToken);
                }

                if ((now - lastPurge).TotalHours >= 1)
                {
                    lastPurge = now;
                    await RunRetentionPurgeNowAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in SunLog ingestion pipeline loop");
                await Task.Delay(400, stoppingToken);
            }
        }

        try
        {
            await FlushNowAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error draining pipeline on shutdown");
        }
    }

    private async Task ProcessBatchCoreAsync(List<LogEvent> rawBatch, CancellationToken ct)
    {
        if (rawBatch.Count == 0) return;

        var (prepared, stackUpdates) = PrepareEventsFaultTolerantly(rawBatch, alreadyScrubbed: false);
        if (prepared.Count == 0) return;

        var walPath = await _wal.WriteSegmentAsync(prepared, ct);
        try
        {
            var newlyInserted = await CommitPreparedBatchIdempotentlyAsync(prepared, stackUpdates, ct);
            _wal.CommitSegment(walPath);
            if (newlyInserted > 0)
                Interlocked.Add(ref _totalIngested, newlyInserted);
        }
        catch (Exception ex)
        {
            // Keep WAL segment on disk if storage is temporarily unavailable; ReplayPendingWalAsync recovers it!
            _logger.LogError(ex, "Batch commit failed; retained WAL segment {Path} for recovery", walPath);
        }
    }

    private (List<LogEvent> Prepared, Dictionary<string, StackOccurrenceUpdate> StackUpdatesByEventId) PrepareEventsFaultTolerantly(
        IReadOnlyList<LogEvent> rawBatch,
        bool alreadyScrubbed)
    {
        var prepared = new List<LogEvent>(rawBatch.Count);
        var stackUpdates = new Dictionary<string, StackOccurrenceUpdate>(StringComparer.Ordinal);
        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in rawBatch)
        {
            try
            {
                if (raw is null || string.IsNullOrWhiteSpace(raw.ProjectId))
                {
                    Interlocked.Increment(ref _totalPoisonQuarantined);
                    continue;
                }

                // Scope ID cleanly to prevent duplicate IDs within the same batch
                var id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N") : raw.Id.Trim();
                if (!seenInBatch.Add(id))
                {
                    Interlocked.Increment(ref _totalDuplicatesSkipped);
                    continue;
                }

                // Fast memory-ring duplicate check (prevents redundant DB work on rapid retries)
                var dedupKey = $"{raw.ProjectId}:{id}";
                if (_recentEventIds.ContainsKey(dedupKey))
                {
                    Interlocked.Increment(ref _totalDuplicatesSkipped);
                    continue;
                }

                var ev = raw with { Id = id };
                if (!alreadyScrubbed && _options.EnablePiiScrubbing)
                    ev = _piiScrubber.Scrub(ev);

                var isIssueCandidate = ev.Level >= LogEventLevel.Error
                    || ev.EventType is LogEventType.Error or LogEventType.Frontend
                    || !string.IsNullOrWhiteSpace(ev.ExceptionType);

                if (isIssueCandidate)
                {
                    var fp = _fingerprintEngine.Compute(ev);
                    ev = ev with
                    {
                        StackHash = string.IsNullOrWhiteSpace(ev.StackHash) ? fp.StackHash : ev.StackHash,
                        StackFrames = ev.StackFrames.Count > 0 ? ev.StackFrames : fp.ParsedFrames
                    };

                    stackUpdates[ev.Id] = new StackOccurrenceUpdate(
                        ProjectId: ev.ProjectId,
                        StackHash: ev.StackHash,
                        Title: fp.Title,
                        ExceptionType: ev.ExceptionType,
                        Culprit: fp.Culprit,
                        ServiceName: ev.ServiceName,
                        Environment: ev.Environment,
                        Level: ev.Level,
                        Release: ev.Release,
                        OccurredAt: ev.Timestamp,
                        SampleEventId: ev.Id,
                        UserId: ev.UserId);
                }

                prepared.Add(ev);
            }
            catch (Exception ex)
            {
                // Isolate single poison event so healthy events in the same batch are NEVER lost
                Interlocked.Increment(ref _totalPoisonQuarantined);
                _logger.LogWarning(ex, "Quarantined malformed event {EventId} without dropping batch", raw?.Id);
            }
        }

        return (prepared, stackUpdates);
    }

    private async Task<int> CommitPreparedBatchIdempotentlyAsync(
        IReadOnlyList<LogEvent> prepared,
        Dictionary<string, StackOccurrenceUpdate> stackUpdatesByEventId,
        CancellationToken ct)
    {
        if (prepared.Count == 0) return 0;

        HashSet<string> insertedIds;
        try
        {
            insertedIds = await _eventStore.WriteBatchIdempotentAsync(prepared, ct);
        }
        catch (Exception batchEx)
        {
            // Fault-isolation fallback: write events individually so 1 poison DB record never loses healthy events,
            // BUT if EVERY event fails (downstream DB outage), rethrow so the WAL segment is preserved for retry!
            _logger.LogWarning(batchEx, "Batch write failed for {Count} events; falling back to per-event isolated writes", prepared.Count);
            insertedIds = new HashSet<string>(StringComparer.Ordinal);
            var failedEvents = new List<LogEvent>();
            Exception? lastSingleEx = null;

            foreach (var single in prepared)
            {
                try
                {
                    var one = await _eventStore.WriteBatchIdempotentAsync([single], ct);
                    foreach (var id in one) insertedIds.Add(id);
                }
                catch (Exception singleEx)
                {
                    lastSingleEx = singleEx;
                    failedEvents.Add(single);
                }
            }

            if (failedEvents.Count == prepared.Count)
            {
                // All writes failed -> storage outage, NOT poison data! Retain WAL segment cleanly.
                throw new InvalidOperationException(
                    $"Storage unavailable during batch write ({prepared.Count} events retained in WAL).",
                    lastSingleEx ?? batchEx);
            }

            foreach (var bad in failedEvents)
            {
                Interlocked.Increment(ref _totalPoisonQuarantined);
                _logger.LogWarning(lastSingleEx, "Quarantined single poison event {EventId} during fallback write", bad.Id);
            }
        }

        if (insertedIds.Count < prepared.Count)
            Interlocked.Add(ref _totalDuplicatesSkipped, prepared.Count - insertedIds.Count);

        var newlyInsertedEvents = new List<LogEvent>(insertedIds.Count);
        var upserts = new List<StackUpsertResult>();

        foreach (var ev in prepared)
        {
            if (!insertedIds.Contains(ev.Id))
                continue;

            RememberDedupKey($"{ev.ProjectId}:{ev.Id}");
            newlyInsertedEvents.Add(ev);

            if (stackUpdatesByEventId.TryGetValue(ev.Id, out var upd))
            {
                try
                {
                    var res = await _metadataStore.UpsertStackOccurrenceAsync(upd, ct);
                    upserts.Add(res);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to upsert issue stack for event {EventId}", ev.Id);
                }
            }
        }

        if (upserts.Count > 0)
            await _alertEngine.EvaluateAsync(upserts, ct);

        if (newlyInsertedEvents.Count > 0)
            _liveTailHub.Publish(newlyInsertedEvents);

        return newlyInsertedEvents.Count;
    }

    private void RememberDedupKey(string dedupKey)
    {
        if (_recentEventIds.TryAdd(dedupKey, 0))
        {
            _recentEventOrder.Enqueue(dedupKey);
            while (_recentEventOrder.Count > RecentDedupCapacity && _recentEventOrder.TryDequeue(out var oldest))
                _recentEventIds.TryRemove(oldest, out _);
        }
    }

    private bool ShouldAcceptBySampling(LogEvent ev)
    {
        if (ev.Level >= LogEventLevel.Warning || ev.EventType is LogEventType.Error or LogEventType.Frontend || ev.DurationMs >= 1000)
            return true;

        var rate = Math.Clamp(_options.InfoSampleRate, 0.0, 1.0);
        if (rate >= 0.999) return true;
        if (rate <= 0.0) return false;
        return Random.Shared.NextDouble() <= rate;
    }
}
