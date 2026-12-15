using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;

namespace SunLog.Pipeline;

/// <summary>
/// High-throughput, fault-isolated, idempotent ingestion pipeline backed by Bounded ConcurrentQueue
/// + Disk WAL (full event &amp; stack recovery) + Micro-Batching + Smart Stacking
/// + Live Tail Broadcast + Atomic Cooldown Alerting + Per-Project Retention Purge.
/// </summary>
public sealed class SunLogIngestionPipeline : BackgroundService
{
    private const int RecentDedupCapacity = 50_000;
    private const int MaxPartialWalRetries = 3;

    private readonly ISunLogMetadataStore _metadataStore;
    private readonly ISunLogEventStore _eventStore;
    private readonly SunLogPipelineOptions _options;
    private readonly StackFingerprintEngine _fingerprintEngine;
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
    // Tracks error events whose event row succeeded but stack upsert failed so retries/WAL replays recover them
    private readonly ConcurrentDictionary<string, byte> _pendingStackEventIds = new(StringComparer.Ordinal);
    // Tracks deleted projects so buffered/queued/WAL events are discarded instead of resurrecting zombie data
    private readonly ConcurrentDictionary<string, byte> _deletedProjects = new(StringComparer.OrdinalIgnoreCase);
    // Tracks repeated partial-failure retries per WAL segment to quarantine permanent poison rows without infinite replay
    private sealed class DailyCounter
    {
        public int DayKey;
        public long Count;
    }

    private readonly ConcurrentDictionary<string, int> _walPartialRetryCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DailyCounter> _dailyQuotaCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scopeLock = new(1, 1);
    private string? _storageScopeTag;

    private long _queuedCount;
    private long _totalIngested;
    private long _totalDropped;
    private long _totalDuplicatesSkipped;
    private long _totalPoisonQuarantined;
    private long _totalQuotaDropped;

    public long QueuedCount => Volatile.Read(ref _queuedCount);
    public long TotalIngested => Volatile.Read(ref _totalIngested);
    public long TotalDropped => Volatile.Read(ref _totalDropped);
    public long TotalDuplicatesSkipped => Volatile.Read(ref _totalDuplicatesSkipped);
    public long TotalPoisonQuarantined => Volatile.Read(ref _totalPoisonQuarantined);
    public long TotalQuotaDropped => Volatile.Read(ref _totalQuotaDropped);

    public SunLogIngestionPipeline(
        ISunLogMetadataStore metadataStore,
        ISunLogEventStore eventStore,
        SunLogPipelineOptions options,
        StackFingerprintEngine fingerprintEngine,
        LiveTailHub liveTailHub,
        AlertEngine alertEngine,
        ILogger<SunLogIngestionPipeline> logger)
    {
        _metadataStore = metadataStore;
        _eventStore = eventStore;
        _options = options;
        _fingerprintEngine = fingerprintEngine;
        _liveTailHub = liveTailHub;
        _alertEngine = alertEngine;
        _logger = logger;
        _wal = new DiskWalBuffer(options.WalDirectory, options.EnableDiskWal);
    }

    public void MarkProjectDeleted(string projectId)
    {
        if (!string.IsNullOrWhiteSpace(projectId))
            _deletedProjects[projectId.Trim()] = 0;
    }

    /// <summary>
    /// Runs a critical project-lifecycle mutation serialized against pipeline flushes so
    /// in-flight queued batches can never write events back after a project is deleted.
    /// </summary>
    public async Task ExecuteWithFlushLockAsync(Func<Task> action, CancellationToken ct = default)
    {
        await _flushLock.WaitAsync(ct);
        try
        {
            await action();
        }
        finally
        {
            _flushLock.Release();
        }
    }

    public int EnqueueBatch(IEnumerable<LogEvent> events)
        => EnqueueBatchCore(events, dailyQuota: 0).Accepted;

    public (int Accepted, int QuotaRejected) EnqueueBatchWithQuota(IEnumerable<LogEvent> events, long dailyQuota)
        => EnqueueBatchCore(events, dailyQuota);

    private static int CurrentUtcDayKey()
    {
        var utc = DateTime.UtcNow;
        return utc.Year * 10000 + utc.Month * 100 + utc.Day;
    }

    private bool TryRecordProjectDailyQuota(string projectId, long dailyQuota)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return true;
        var counter = _dailyQuotaCounters.GetOrAdd(projectId.Trim(), _ => new DailyCounter { DayKey = CurrentUtcDayKey() });
        var today = CurrentUtcDayKey();
        lock (counter)
        {
            if (counter.DayKey != today)
            {
                counter.DayKey = today;
                counter.Count = 0;
            }
            if (dailyQuota > 0 && counter.Count >= dailyQuota)
                return false;
            counter.Count++;
            return true;
        }
    }

    private (int Accepted, int QuotaRejected) EnqueueBatchCore(IEnumerable<LogEvent> events, long dailyQuota)
    {
        var capacity = Math.Max(1000, _options.ChannelCapacity);
        var accepted = 0;
        var quotaRejected = 0;

        foreach (var raw in events)
        {
            if (raw is null) continue;
            if (!string.IsNullOrWhiteSpace(raw.ProjectId) && _deletedProjects.ContainsKey(raw.ProjectId))
                continue;
            if (!ShouldAcceptBySampling(raw))
                continue;

            if (Volatile.Read(ref _queuedCount) >= capacity)
            {
                Interlocked.Increment(ref _totalDropped);
                continue;
            }

            if (!TryRecordProjectDailyQuota(raw.ProjectId, dailyQuota))
            {
                Interlocked.Increment(ref _totalQuotaDropped);
                quotaRejected++;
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

        return (accepted, quotaRejected);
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
    /// Resolves and persists a stable per-database WAL scope tag so switching databases on a shared
    /// WAL directory never cross-contaminates or deletes another database's pending WAL segments.
    /// </summary>
    public async Task<string?> ResolveStorageScopeTagAsync(CancellationToken ct = default)
    {
        if (_storageScopeTag is not null) return _storageScopeTag;
        await _scopeLock.WaitAsync(ct);
        try
        {
            if (_storageScopeTag is not null) return _storageScopeTag;
            var metaScope = await _metadataStore.GetSettingAsync("wal_storage_scope_id", ct);
            if (string.IsNullOrWhiteSpace(metaScope))
            {
                var generated = Guid.NewGuid().ToString("N")[..16];
                await _metadataStore.TrySetSettingIfAbsentAsync("wal_storage_scope_id", generated, ct);
                metaScope = await _metadataStore.GetSettingAsync("wal_storage_scope_id", ct) ?? generated;
            }

            // Include the event store's non-secret target fingerprint so distinct databases of the SAME provider
            // sharing one metadata store and WAL directory never replay or delete each other's WAL segments.
            var composite = $"{metaScope}:{_metadataStore.ProviderName}:{_eventStore.TargetFingerprint}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(composite))).ToLowerInvariant();
            _storageScopeTag = hash[..12];
            return _storageScopeTag;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to resolve WAL storage scope tag yet");
            return null;
        }
        finally
        {
            _scopeLock.Release();
        }
    }

    /// <summary>
    /// Streams and replays pending WAL segments on disk one segment at a time under _flushLock,
    /// rebuilding BOTH events AND issue stacks/alerts idempotently without racing against project deletion.
    /// </summary>
    public async Task<int> ReplayPendingWalAsync(CancellationToken ct = default)
    {
        var totalReplayed = 0;
        var scopeTag = await ResolveStorageScopeTagAsync(ct);
        await foreach (var (path, events) in _wal.EnumeratePendingSegmentsAsync(scopeTag, ct))
        {
            await _flushLock.WaitAsync(ct);
            try
            {
                var (prepared, stackUpdates) = PrepareEventsFaultTolerantly(events, skipMemoryDedup: true);
                var (committed, failedEventCount, hasFailures) = await CommitPreparedBatchIdempotentlyAsync(prepared, stackUpdates, ct);
                totalReplayed += committed;
                if (committed > 0)
                    Interlocked.Add(ref _totalIngested, committed);

                if (!hasFailures)
                {
                    _walPartialRetryCounts.TryRemove(path, out _);
                    _wal.CommitSegment(path);
                    _logger.LogInformation("Replayed {Count}/{Total} events (with issue stacks) from WAL segment {Path}", committed, events.Count, Path.GetFileName(path));
                }
                else if (failedEventCount < prepared.Count)
                {
                    // DB accepted at least part of the segment (either partial event write or persistent stack-upsert failure).
                    // Retry up to MaxPartialWalRetries before quarantining so permanent poison rows/stacks never loop forever.
                    var attempts = _walPartialRetryCounts.AddOrUpdate(path, 1, (_, c) => c + 1);
                    if (attempts >= MaxPartialWalRetries)
                    {
                        _walPartialRetryCounts.TryRemove(path, out _);
                        var quarantined = Math.Max(1, failedEventCount);
                        Interlocked.Add(ref _totalPoisonQuarantined, quarantined);
                        _wal.CommitSegment(path);
                        _logger.LogError(
                            "Quarantined {Failed} unrecoverable poison event/stack failure(s) in WAL segment {Path} after {Attempts} partial retries",
                            quarantined, Path.GetFileName(path), attempts);
                    }
                    else
                    {
                        _logger.LogWarning("Partial replay ({Count}/{Total}, retry {Attempt}/{Max}) for WAL segment {Path}; retaining segment", committed, events.Count, attempts, MaxPartialWalRetries, Path.GetFileName(path));
                    }
                }
                else
                {
                    _logger.LogWarning("Partial replay ({Count}/{Total}) for WAL segment {Path}; retaining segment for retry", committed, events.Count, Path.GetFileName(path));
                }
            }
            catch (Exception ex)
            {
                // Full storage outage: never count toward poison quarantine; retain WAL indefinitely until DB recovers
                _logger.LogWarning(ex, "Failed to replay WAL segment {Path}; keeping segment for retry", path);
            }
            finally
            {
                _flushLock.Release();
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
                await _metadataStore.PurgeStackEventsOlderThanAsync(cutoff, project.Id, ct);
                totalDeleted += deleted;
                if (deleted > 0)
                    _logger.LogInformation("Purged {Deleted} expired events for project {ProjectId} (retention={Days}d)", deleted, project.Id, days);
            }

            await _metadataStore.PurgeAlertDeliveriesOlderThanAsync(now.AddDays(-30), ct);
            await _metadataStore.PurgeAuditLogsOlderThanAsync(now.AddDays(-90), ct);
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
                try { await Task.Delay(400, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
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

        var (prepared, stackUpdates) = PrepareEventsFaultTolerantly(rawBatch, skipMemoryDedup: false);
        if (prepared.Count == 0) return;

        var scopeTag = await ResolveStorageScopeTagAsync(ct);
        string? walPath = null;
        try
        {
            walPath = await _wal.WriteSegmentAsync(prepared, scopeTag, ct);
        }
        catch (Exception walEx)
        {
            // Never silently discard dequeued logs when WAL disk write fails: attempt direct DB write
            // and accurately increment TotalDropped for any event that also fails storage persistence!
            _logger.LogError(walEx, "Failed to write WAL segment for {Count} events; attempting direct storage commit", prepared.Count);
        }

        try
        {
            var (newlyInserted, failedEventCount, hasFailures) = await CommitPreparedBatchIdempotentlyAsync(prepared, stackUpdates, ct);
            if (newlyInserted > 0)
                Interlocked.Add(ref _totalIngested, newlyInserted);

            if (walPath is not null)
            {
                if (!hasFailures)
                {
                    _wal.CommitSegment(walPath);
                }
                else
                {
                    _logger.LogWarning("Batch commit had recoverable partial/stack failures; retained WAL segment {Path} for recovery", walPath);
                }
            }
            else if (failedEventCount > 0)
            {
                Interlocked.Add(ref _totalDropped, failedEventCount);
                _logger.LogError("Dropped {Count} events because both WAL write and storage persistence failed", failedEventCount);
            }
        }
        catch (Exception ex)
        {
            if (walPath is not null)
            {
                // Keep WAL segment on disk if storage is temporarily unavailable; ReplayPendingWalAsync recovers it!
                _logger.LogError(ex, "Batch commit failed; retained WAL segment {Path} for recovery", walPath);
            }
            else
            {
                Interlocked.Add(ref _totalDropped, prepared.Count);
                _logger.LogError(ex, "Batch commit failed and WAL was unavailable; dropped {Count} events", prepared.Count);
            }
        }
    }

    private (List<LogEvent> Prepared, Dictionary<string, StackOccurrenceUpdate> StackUpdatesByEventId) PrepareEventsFaultTolerantly(
        IReadOnlyList<LogEvent> rawBatch,
        bool skipMemoryDedup)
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

                if (_deletedProjects.ContainsKey(raw.ProjectId))
                    continue;

                // Scope ID cleanly to prevent duplicate IDs within the same batch
                var id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("N") : raw.Id.Trim();
                if (!seenInBatch.Add(id))
                {
                    Interlocked.Increment(ref _totalDuplicatesSkipped);
                    continue;
                }

                // Fast memory-ring duplicate check (only events whose event + stack writes BOTH succeeded are remembered)
                var dedupKey = $"{raw.ProjectId}:{id}";
                if (!skipMemoryDedup && _recentEventIds.ContainsKey(dedupKey) && !_pendingStackEventIds.ContainsKey(id))
                {
                    Interlocked.Increment(ref _totalDuplicatesSkipped);
                    continue;
                }

                var ev = raw with { Id = id };

                if (IsIssueCandidate(ev))
                {
                    var (enriched, stackUpdate) = BuildStackUpdate(ev);
                    ev = enriched;
                    stackUpdates[ev.Id] = stackUpdate;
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

    private static bool IsIssueCandidate(LogEvent ev)
        => ev.Level >= LogEventLevel.Error
        || ev.EventType is LogEventType.Error or LogEventType.Frontend
        || !string.IsNullOrWhiteSpace(ev.ExceptionType);

    private (LogEvent Enriched, StackOccurrenceUpdate Update) BuildStackUpdate(LogEvent ev)
    {
        var fp = _fingerprintEngine.Compute(ev);
        var enriched = ev with
        {
            StackHash = string.IsNullOrWhiteSpace(ev.StackHash) ? fp.StackHash : ev.StackHash,
            StackFrames = ev.StackFrames.Count > 0 ? ev.StackFrames : fp.ParsedFrames
        };

        var upd = new StackOccurrenceUpdate(
            ProjectId: enriched.ProjectId,
            StackHash: enriched.StackHash,
            Title: fp.Title,
            ExceptionType: enriched.ExceptionType,
            Culprit: fp.Culprit,
            ServiceName: enriched.ServiceName,
            Environment: enriched.Environment,
            Level: enriched.Level,
            OccurredAt: enriched.Timestamp,
            SampleEventId: enriched.Id,
            UserId: enriched.UserId);

        return (enriched, upd);
    }

    private async Task<(int NewlyInserted, int FailedEventCount, bool HasRecoverableFailures)> CommitPreparedBatchIdempotentlyAsync(
        IReadOnlyList<LogEvent> prepared,
        Dictionary<string, StackOccurrenceUpdate> stackUpdatesByEventId,
        CancellationToken ct)
    {
        if (prepared.Count == 0) return (0, 0, false);

        // Filter out events targeting deleted projects so buffered/WAL events never resurrect zombie data
        var existingProjectCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var activePrepared = new List<LogEvent>(prepared.Count);
        foreach (var ev in prepared)
        {
            if (_deletedProjects.ContainsKey(ev.ProjectId))
                continue;

            if (!existingProjectCache.TryGetValue(ev.ProjectId, out var exists))
            {
                exists = await _metadataStore.GetProjectByIdAsync(ev.ProjectId, ct) is not null;
                existingProjectCache[ev.ProjectId] = exists;
            }

            if (exists)
                activePrepared.Add(ev);
        }

        if (activePrepared.Count == 0)
            return (0, 0, false);

        HashSet<string> insertedIds;
        var failedEventIds = new HashSet<string>(StringComparer.Ordinal);
        var hasRecoverableFailures = false;

        try
        {
            insertedIds = await _eventStore.WriteBatchIdempotentAsync(activePrepared, ct);
        }
        catch (Exception batchEx)
        {
            // Fault-isolation fallback: persist healthy events individually, AND retain WAL if ANY event failed
            // so partial transient DB failures never lose data.
            _logger.LogWarning(batchEx, "Batch write failed for {Count} events; falling back to per-event isolated writes", activePrepared.Count);
            insertedIds = new HashSet<string>(StringComparer.Ordinal);
            Exception? lastSingleEx = null;

            foreach (var single in activePrepared)
            {
                try
                {
                    var one = await _eventStore.WriteBatchIdempotentAsync([single], ct);
                    foreach (var id in one) insertedIds.Add(id);
                }
                catch (Exception singleEx)
                {
                    lastSingleEx = singleEx;
                    failedEventIds.Add(single.Id);
                }
            }

            if (failedEventIds.Count == activePrepared.Count)
            {
                // All writes failed -> storage outage! Retain WAL segment cleanly (or count dropped if WAL unavailable).
                throw new InvalidOperationException(
                    $"Storage unavailable during batch write ({activePrepared.Count} events retained in WAL).",
                    lastSingleEx ?? batchEx);
            }

            if (failedEventIds.Count > 0)
            {
                hasRecoverableFailures = true;
                _logger.LogWarning(lastSingleEx, "Partial batch write failure ({Failed}/{Total}); retaining WAL segment for recovery", failedEventIds.Count, activePrepared.Count);
            }
        }

        var attemptedNonFailed = activePrepared.Count - failedEventIds.Count;
        if (insertedIds.Count < attemptedNonFailed)
            Interlocked.Add(ref _totalDuplicatesSkipped, attemptedNonFailed - insertedIds.Count);

        var newlyInsertedEvents = new List<LogEvent>(insertedIds.Count);
        var upserts = new List<StackUpsertResult>();
        var batchedStackCandidates = _metadataStore.SupportsBatchedStackUpsert
            ? new List<(LogEvent Event, StackOccurrenceUpdate Update)>()
            : null;

        foreach (var ev in activePrepared)
        {
            if (failedEventIds.Contains(ev.Id))
                continue;

            var wasNewlyInserted = insertedIds.Contains(ev.Id);
            var hasStackUpdate = stackUpdatesByEventId.TryGetValue(ev.Id, out var upd);

            if (wasNewlyInserted)
                newlyInsertedEvents.Add(ev);

            if (hasStackUpdate)
            {
                StackOccurrenceUpdate? effectiveUpdate = upd;

                // When the event row already existed (WAL replay after restart or duplicate re-ingest),
                // resolve against the canonical stored event so mutated duplicate IDs can NEVER spawn a second stack!
                if (!wasNewlyInserted)
                {
                    try
                    {
                        var stored = await _eventStore.GetEventAsync(ev.Id, ct);
                        if (stored is null || !IsIssueCandidate(stored))
                        {
                            RememberDedupKey($"{ev.ProjectId}:{ev.Id}");
                            continue;
                        }
                        (_, effectiveUpdate) = BuildStackUpdate(stored);
                    }
                    catch (Exception ex)
                    {
                        _pendingStackEventIds[ev.Id] = 0;
                        hasRecoverableFailures = true;
                        _logger.LogWarning(ex, "Failed to read canonical event {EventId} for stack recovery; retaining WAL", ev.Id);
                        continue;
                    }
                }

                if (batchedStackCandidates is not null)
                {
                    batchedStackCandidates.Add((ev, effectiveUpdate!));
                }
                else
                {
                    try
                    {
                        // Atomically claims event_id in sunlog_stack_events inside the stack transaction:
                        // - Missing stack occurrence after crash/restart -> claimed & recovered accurately!
                        // - Already-aggregated duplicate or mutated duplicate ID -> returns null (no double-count, no 2nd stack!)
                        var res = await _metadataStore.UpsertStackOccurrenceAsync(effectiveUpdate!, ct);
                        if (res is not null)
                            upserts.Add(res);
                        _pendingStackEventIds.TryRemove(ev.Id, out _);
                        RememberDedupKey($"{ev.ProjectId}:{ev.Id}");
                    }
                    catch (Exception ex)
                    {
                        // Do NOT remember dedup key and DO retain WAL so retry / restart WAL replay recovers the missing occurrence!
                        _pendingStackEventIds[ev.Id] = 0;
                        hasRecoverableFailures = true;
                        _logger.LogWarning(ex, "Failed to upsert issue stack for event {EventId}; marked pending recovery & retaining WAL", ev.Id);
                    }
                }
            }
            else if (wasNewlyInserted)
            {
                RememberDedupKey($"{ev.ProjectId}:{ev.Id}");
            }
        }

        if (batchedStackCandidates is { Count: > 0 })
        {
            try
            {
                var batchResults = await _metadataStore.UpsertStackOccurrencesBatchAsync(
                    batchedStackCandidates.Select(x => x.Update).ToList(), ct);
                foreach (var res in batchResults)
                {
                    if (res is not null)
                        upserts.Add(res);
                }
                foreach (var (ev, _) in batchedStackCandidates)
                {
                    _pendingStackEventIds.TryRemove(ev.Id, out _);
                    RememberDedupKey($"{ev.ProjectId}:{ev.Id}");
                }
            }
            catch (Exception ex)
            {
                foreach (var (ev, _) in batchedStackCandidates)
                    _pendingStackEventIds[ev.Id] = 0;
                hasRecoverableFailures = true;
                _logger.LogWarning(ex, "Failed to batch-upsert {Count} issue stack occurrences; retaining WAL for recovery", batchedStackCandidates.Count);
            }
        }

        if (upserts.Count > 0)
            await _alertEngine.EvaluateAsync(upserts, ct);

        if (newlyInsertedEvents.Count > 0)
            _liveTailHub.Publish(newlyInsertedEvents);

        return (newlyInsertedEvents.Count, failedEventIds.Count, hasRecoverableFailures);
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
