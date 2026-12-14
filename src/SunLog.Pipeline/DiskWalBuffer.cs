using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

namespace SunLog.Pipeline;

/// <summary>
/// Fault-tolerant disk Write-Ahead Log (WAL) ensuring zero whole-batch loss across process crashes,
/// corrupt individual lines, or temporary downstream database outages.
/// </summary>
public sealed class DiskWalBuffer
{
    private readonly string _directory;
    private readonly bool _enabled;

    public DiskWalBuffer(string directory, bool enabled)
    {
        _directory = directory;
        _enabled = enabled;
        if (_enabled)
        {
            try { Directory.CreateDirectory(_directory); }
            catch { /* Handled gracefully during WriteSegmentAsync so boot never crashes on unwritable WAL path */ }
        }
    }

    public async Task<string?> WriteSegmentAsync(IReadOnlyList<LogEvent> batch, string? scopeTag = null, CancellationToken ct = default)
    {
        if (!_enabled || batch.Count == 0) return null;
        Directory.CreateDirectory(_directory);
        var scopePrefix = string.IsNullOrWhiteSpace(scopeTag) ? string.Empty : $"s_{scopeTag}-";
        var path = Path.Combine(_directory, $"wal-{scopePrefix}{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.jsonl");
        var written = 0;
        {
            await using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, useAsync: true);
            await using var sw = new StreamWriter(fs, Encoding.UTF8);

            foreach (var ev in batch)
            {
                try
                {
                    var line = JsonSerializer.Serialize(ev, SunLogJson.Default);
                    await sw.WriteLineAsync(line.AsMemory(), ct);
                    written++;
                }
                catch
                {
                    // Isolate poison event serialization failure; never fail the entire WAL segment.
                }
            }

            await sw.FlushAsync(ct);
        }

        if (written == 0)
        {
            // Streams are now closed & released, so deleting the 0-byte segment succeeds on Windows too.
            CommitSegment(path);
            return null;
        }
        return path;
    }

    public void CommitSegment(string? segmentPath)
    {
        if (string.IsNullOrWhiteSpace(segmentPath)) return;
        try
        {
            if (File.Exists(segmentPath))
                File.Delete(segmentPath);
        }
        catch
        {
            // Ignore transient lock; segment will be cleaned up on next pass.
        }
    }

    public async Task<List<(string Path, List<LogEvent> Events)>> ReadPendingSegmentsAsync(string? scopeTag = null, CancellationToken ct = default)
    {
        var results = new List<(string, List<LogEvent>)>();
        await foreach (var seg in EnumeratePendingSegmentsAsync(scopeTag, ct))
            results.Add(seg);
        return results;
    }

    public async IAsyncEnumerable<(string Path, List<LogEvent> Events)> EnumeratePendingSegmentsAsync(
        string? scopeTag = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!_enabled || !Directory.Exists(_directory))
            yield break;

        var files = Directory.GetFiles(_directory, "wal-*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(file);
            if (fileName.StartsWith("wal-s_", StringComparison.Ordinal))
            {
                var rest = fileName["wal-s_".Length..];
                var dashIdx = rest.IndexOf('-');
                var fileScope = dashIdx > 0 ? rest[..dashIdx] : null;
                // Strictly isolate WAL segments across distinct databases sharing the same WAL directory:
                // NEVER import or delete segments belonging to another database scope!
                if (string.IsNullOrWhiteSpace(scopeTag) || !string.Equals(fileScope, scopeTag, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            var events = new List<LogEvent>();
            var readFailed = false;
            try
            {
                using var sr = new StreamReader(file, Encoding.UTF8);
                while (await sr.ReadLineAsync(ct) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var ev = JsonSerializer.Deserialize<LogEvent>(line, SunLogJson.Default);
                        if (ev is not null) events.Add(ev);
                    }
                    catch
                    {
                        // Skip only the corrupted/truncated JSON line; preserve all remaining healthy events in the segment!
                    }
                }
            }
            catch
            {
                // Transient sharing violation / unreadable segment: do NOT delete!
                readFailed = true;
            }

            if (events.Count > 0)
                yield return (file, events);
            else if (!readFailed)
                CommitSegment(file);
        }
    }
}
