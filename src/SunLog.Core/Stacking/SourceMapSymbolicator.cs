using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SunLog.Core.Models;

namespace SunLog.Core.Stacking;

public sealed record SourceMapArtifactInfo(
    string ProjectId,
    string Release,
    string FileName,
    long SizeBytes,
    DateTimeOffset UploadedAt
);

/// <summary>
/// Zero-dependency SourceMap v3 (Base64 VLQ) storage and frontend stack-frame symbolicator.
/// Resolves minified JS bundle frames (e.g. CheckoutView-a9c2f1.js:184:29) back to original
/// TypeScript/Vue source file, line, column, symbol name, and surrounding source snippet.
/// </summary>
public sealed class SourceMapSymbolicator
{
    private const int MaxCachedMaps = 128;
    private static readonly int[] Base64Lookup = BuildBase64Lookup();

    private readonly string _rootDir;
    private readonly string _rootFullPath;
    private readonly ConcurrentDictionary<string, ParsedSourceMap?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _cacheOrder = new();

    public SourceMapSymbolicator(string rootDirectory = "data/sourcemaps")
    {
        _rootDir = string.IsNullOrWhiteSpace(rootDirectory) ? "data/sourcemaps" : rootDirectory;
        _rootFullPath = Path.GetFullPath(_rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
    }

    public async Task<SourceMapArtifactInfo> SaveAsync(
        string projectId,
        string release,
        string bundleFileName,
        string mapJsonContent,
        CancellationToken ct = default)
    {
        // Validate valid SourceMap v3 JSON upfront
        var parsed = ParseSourceMap(mapJsonContent)
            ?? throw new FormatException("Invalid SourceMap v3 JSON (missing 'version: 3' or 'mappings').");

        var safeProj = SanitizeSegment(projectId);
        var encodedRel = EncodeReleaseDirectory(release);
        var safeFile = SanitizeFileName(bundleFileName);
        if (!safeFile.EndsWith(".map", StringComparison.OrdinalIgnoreCase))
            safeFile += ".map";

        var dir = ResolveSafePath(_rootDir, safeProj, encodedRel);
        Directory.CreateDirectory(dir);
        await WriteFileAtomicAsync(ResolveSafePath(dir, ".release"), release, ct);
        var fullPath = ResolveSafePath(dir, safeFile);

        await WriteFileAtomicAsync(fullPath, mapJsonContent, ct);
        PutCache(fullPath, parsed);

        var fi = new FileInfo(fullPath);
        return new SourceMapArtifactInfo(projectId, release, safeFile, fi.Length, fi.LastWriteTimeUtc);
    }

    public void DeleteProjectMaps(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        try
        {
            var projDir = ResolveSafePath(_rootDir, SanitizeSegment(projectId));
            if (Directory.Exists(projDir))
                Directory.Delete(projDir, recursive: true);

            var prefix = projDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var key in _cache.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    _cache.TryRemove(key, out _);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    public List<SourceMapArtifactInfo> ListArtifacts(string? projectId = null)
    {
        var results = new List<SourceMapArtifactInfo>();
        if (!Directory.Exists(_rootDir)) return results;

        var projDirs = string.IsNullOrWhiteSpace(projectId)
            ? Directory.GetDirectories(_rootDir)
            : [Path.Combine(_rootDir, SanitizeSegment(projectId))];

        foreach (var pDir in projDirs)
        {
            if (!Directory.Exists(pDir)) continue;
            var pid = Path.GetFileName(pDir);
            foreach (var rDir in Directory.GetDirectories(pDir))
            {
                var relMetaPath = Path.Combine(rDir, ".release");
                var rel = File.Exists(relMetaPath)
                    ? File.ReadAllText(relMetaPath, Encoding.UTF8).Trim()
                    : Path.GetFileName(rDir);
                foreach (var file in Directory.GetFiles(rDir, "*.map"))
                {
                    var fi = new FileInfo(file);
                    results.Add(new SourceMapArtifactInfo(pid, rel, fi.Name, fi.Length, fi.LastWriteTimeUtc));
                }
            }
        }

        return results.OrderByDescending(x => x.UploadedAt).ToList();
    }

    public LogEvent SymbolicateEvent(LogEvent ev)
    {
        if (ev.StackFrames.Count == 0) return ev;

        var changed = false;
        var resolved = new List<StackFrameInfo>(ev.StackFrames.Count);
        foreach (var frame in ev.StackFrames)
        {
            var mapped = TrySymbolicateFrame(ev.ProjectId, ev.Release, frame);
            if (mapped is not null)
            {
                resolved.Add(mapped);
                changed = true;
            }
            else
            {
                resolved.Add(frame);
            }
        }

        return changed ? ev with { StackFrames = resolved } : ev;
    }

    public StackFrameInfo? TrySymbolicateFrame(string projectId, string release, StackFrameInfo frame)
    {
        if (string.IsNullOrWhiteSpace(frame.FileName) || !frame.LineNumber.HasValue)
            return null;

        var baseName = ExtractBundleFileName(frame.FileName);
        if (string.IsNullOrWhiteSpace(baseName)) return null;

        var safeFile = SanitizeFileName(baseName.EndsWith(".map", StringComparison.OrdinalIgnoreCase) ? baseName : baseName + ".map");
        var path = ResolveSafePath(_rootDir, SanitizeSegment(projectId), EncodeReleaseDirectory(release), safeFile);
        if (!File.Exists(path)) return null;

        if (!_cache.TryGetValue(path, out var map))
        {
            string raw;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                raw = sr.ReadToEnd();
            }
            catch (IOException)
            {
                // Transient sharing/read contention: never poison cache with null
                return null;
            }
            catch
            {
                return null;
            }

            map = ParseSourceMap(raw);
            PutCache(path, map);
        }

        if (map is null) return null;

        var genLine = Math.Max(0, frame.LineNumber.Value - 1);
        var genCol = Math.Max(0, (frame.ColumnNumber ?? 1) - 1);
        var seg = map.FindMapping(genLine, genCol);
        if (seg is null) return null;

        var origSource = seg.SourceIndex >= 0 && seg.SourceIndex < map.Sources.Count
            ? map.Sources[seg.SourceIndex]
            : null;
        var origName = seg.NameIndex.HasValue && seg.NameIndex.Value >= 0 && seg.NameIndex.Value < map.Names.Count
            ? map.Names[seg.NameIndex.Value]
            : null;

        string? context = null;
        if (seg.SourceIndex >= 0 && seg.SourceIndex < map.SourcesContent.Count && !string.IsNullOrEmpty(map.SourcesContent[seg.SourceIndex]))
        {
            context = ExtractCodeWindow(map.SourcesContent[seg.SourceIndex]!, seg.OriginalLine + 1);
        }

        return frame with
        {
            Function = !string.IsNullOrWhiteSpace(origName) ? origName : frame.Function,
            OriginalFileName = origSource,
            OriginalLineNumber = seg.OriginalLine + 1,
            OriginalColumnNumber = seg.OriginalColumn + 1,
            SourceContext = context
        };
    }

    public static ParsedSourceMap? ParseSourceMap(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("version", out var ver) || ver.GetInt32() != 3)
                return null;
            if (!root.TryGetProperty("mappings", out var mapEl) || mapEl.ValueKind != JsonValueKind.String)
                return null;

            var sources = root.TryGetProperty("sources", out var sEl) && sEl.ValueKind == JsonValueKind.Array
                ? sEl.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
                : [];
            var names = root.TryGetProperty("names", out var nEl) && nEl.ValueKind == JsonValueKind.Array
                ? nEl.EnumerateArray().Select(e => e.GetString() ?? "").ToList()
                : [];
            var contents = root.TryGetProperty("sourcesContent", out var cEl) && cEl.ValueKind == JsonValueKind.Array
                ? cEl.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToList()
                : [];

            var mappingsStr = mapEl.GetString() ?? string.Empty;
            var lines = DecodeMappings(mappingsStr);
            return new ParsedSourceMap(sources, names, contents, lines);
        }
        catch
        {
            return null;
        }
    }

    private static List<List<MappingSegment>> DecodeMappings(string mappings)
    {
        var lines = new List<List<MappingSegment>>();
        var currentLine = new List<MappingSegment>();
        lines.Add(currentLine);

        int prevGenCol = 0, prevSource = 0, prevOrigLine = 0, prevOrigCol = 0, prevName = 0;
        var idx = 0;
        var len = mappings.Length;

        while (idx < len)
        {
            var ch = mappings[idx];
            if (ch == ';')
            {
                currentLine = new List<MappingSegment>();
                lines.Add(currentLine);
                prevGenCol = 0;
                idx++;
                continue;
            }
            if (ch == ',')
            {
                idx++;
                continue;
            }

            prevGenCol += DecodeVlq(mappings, ref idx);
            if (idx < len && mappings[idx] != ',' && mappings[idx] != ';')
            {
                prevSource += DecodeVlq(mappings, ref idx);
                prevOrigLine += DecodeVlq(mappings, ref idx);
                prevOrigCol += DecodeVlq(mappings, ref idx);

                int? nameIdx = null;
                if (idx < len && mappings[idx] != ',' && mappings[idx] != ';')
                {
                    prevName += DecodeVlq(mappings, ref idx);
                    nameIdx = prevName;
                }

                currentLine.Add(new MappingSegment(prevGenCol, prevSource, prevOrigLine, prevOrigCol, nameIdx));
            }
            else
            {
                // SourceMap v3 1-field segment explicitly marks an unmapped generated region;
                // recording SourceIndex = -1 prevents misattributing unmapped code to an earlier segment.
                currentLine.Add(new MappingSegment(prevGenCol, -1, -1, -1, null));
            }
        }

        // Ensure segments on every generated line are ordered by generated column for accurate lookup
        foreach (var lineSegs in lines)
        {
            if (lineSegs.Count > 1)
                lineSegs.Sort(static (a, b) => a.GeneratedColumn.CompareTo(b.GeneratedColumn));
        }

        return lines;
    }

    private static int DecodeVlq(string input, ref int index)
    {
        uint result = 0;
        var shift = 0;
        bool continuation;

        do
        {
            if (index >= input.Length) break;
            var c = input[index++];
            var digit = c < 128 ? Base64Lookup[c] : -1;
            if (digit < 0) break;

            continuation = (digit & 32) != 0;
            digit &= 31;
            if (shift < 32)
                result |= (uint)digit << shift;
            shift += 5;
        } while (continuation);

        var negate = (result & 1) == 1;
        var value = (int)(result >> 1);
        return negate ? -value : value;
    }

    private static string? ExtractCodeWindow(string sourceContent, int targetLineOneBased)
    {
        var lines = sourceContent.Replace("\r\n", "\n").Split('\n');
        if (targetLineOneBased < 1 || targetLineOneBased > lines.Length)
            return null;
        var start = Math.Max(1, targetLineOneBased - 2);
        var end = Math.Min(lines.Length, targetLineOneBased + 2);
        var sb = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            var marker = i == targetLineOneBased ? ">" : " ";
            sb.Append($"{marker} {i,4} | {lines[i - 1]}");
            if (i < end) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string ExtractBundleFileName(string urlOrPath)
    {
        var clean = urlOrPath.Split('?', '#')[0];
        var slash = clean.LastIndexOfAny(['/', '\\']);
        return slash >= 0 ? clean[(slash + 1)..] : clean;
    }

    private void PutCache(string path, ParsedSourceMap? map)
    {
        if (_cache.TryAdd(path, map))
        {
            _cacheOrder.Enqueue(path);
            while (_cache.Count > MaxCachedMaps && _cacheOrder.TryDequeue(out var oldest))
                _cache.TryRemove(oldest, out _);
        }
        else
        {
            _cache[path] = map;
        }
    }

    private static async Task WriteFileAtomicAsync(string targetPath, string content, CancellationToken ct)
    {
        var tmpPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, content, Encoding.UTF8, ct);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
                try { File.Delete(tmpPath); } catch { }
        }
    }

    private string ResolveSafePath(params string[] segments)
    {
        var combined = Path.GetFullPath(Path.Combine(segments));
        if (!combined.StartsWith(_rootFullPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid SourceMap path outside configured root directory.");
        return combined;
    }

    private static string EncodeReleaseDirectory(string release)
    {
        var normalized = string.IsNullOrWhiteSpace(release) ? "default" : release.Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant()[..12];
        var safePrefix = SanitizeSegment(normalized);
        if (safePrefix.Length > 40) safePrefix = safePrefix[..40];
        return $"{safePrefix}--{hash}";
    }

    private static string SanitizeSegment(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        var cleaned = sb.ToString().Replace("..", "_").Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "default" : cleaned;
    }

    private static string SanitizeFileName(string name)
    {
        var baseName = Path.GetFileName(name);
        return SanitizeSegment(baseName);
    }

    private static int[] BuildBase64Lookup()
    {
        var table = new int[128];
        Array.Fill(table, -1);
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        for (var i = 0; i < chars.Length; i++) table[chars[i]] = i;
        return table;
    }

    public sealed record MappingSegment(int GeneratedColumn, int SourceIndex, int OriginalLine, int OriginalColumn, int? NameIndex);

    public sealed class ParsedSourceMap(
        List<string> sources,
        List<string> names,
        List<string?> sourcesContent,
        List<List<MappingSegment>> lines)
    {
        public List<string> Sources { get; } = sources;
        public List<string> Names { get; } = names;
        public List<string?> SourcesContent { get; } = sourcesContent;

        public MappingSegment? FindMapping(int generatedLineZeroBased, int generatedColZeroBased)
        {
            if (generatedLineZeroBased < 0 || generatedLineZeroBased >= lines.Count) return null;
            var segs = lines[generatedLineZeroBased];
            if (segs.Count == 0) return null;

            MappingSegment? best = null;
            foreach (var seg in segs)
            {
                if (seg.GeneratedColumn <= generatedColZeroBased) best = seg;
                else break;
            }
            return best is not null && best.SourceIndex >= 0 ? best : null;
        }
    }
}
