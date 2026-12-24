using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SunLog.Core.Models;

namespace SunLog.Core.Stacking;

/// <summary>
/// Exceptionless/Sentry-grade Smart Stacking engine supporting both .NET and Frontend JS/TS stack traces.
/// Strips dynamic parameters, GUIDs, memory addresses, and async state-machine compiler suffixes
/// so duplicate errors collapse into one clean actionable Issue.
/// </summary>
public sealed partial class StackFingerprintEngine
{
    private static readonly string[] SystemFramePrefixes =
    [
        "System.",
        "Microsoft.AspNetCore.",
        "Microsoft.Extensions.",
        "Microsoft.EntityFrameworkCore.",
        "lambda_method",
        "node_modules/",
        "webpack://",
        "chunk-"
    ];

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Retained as an instance method for DI registration and backwards-compatible service usage.")]
    public FingerprintResult Compute(LogEvent ev)
    {
        var frames = ev.StackFrames.Count > 0
            ? ev.StackFrames
            : ParseStackTrace(ev.StackTrace);

        var appFrames = frames.Where(f => f.InApp).Take(3).ToList();
        if (appFrames.Count == 0)
            appFrames = frames.Take(3).ToList();

        var exType = string.IsNullOrWhiteSpace(ev.ExceptionType)
            ? (ev.EventType == LogEventType.Frontend ? "FrontendError" : ev.Level.ToString())
            : ev.ExceptionType.Trim();

        var normalizedMsg = NormalizeMessage(ev.Message);
        var culprit = appFrames.Count > 0
            ? NormalizeFunctionName(appFrames[0].Function)
            : (!string.IsNullOrWhiteSpace(ev.Http?.Url) ? $"{ev.Http.Method ?? "GET"} {NormalizeUrl(ev.Http.Url)}" : ev.ServiceName);

        var serviceKey = string.IsNullOrWhiteSpace(ev.ServiceName) ? "default" : ev.ServiceName.Trim().ToLowerInvariant();
        var envKey = string.IsNullOrWhiteSpace(ev.Environment) ? "production" : ev.Environment.Trim().ToLowerInvariant();

        var signatureBuilder = new StringBuilder(256);
        signatureBuilder.Append(ev.ProjectId).Append('|')
            .Append(serviceKey).Append('|')
            .Append(envKey).Append('|')
            .Append(exType).Append('|');

        if (appFrames.Count > 0)
        {
            foreach (var frame in appFrames)
            {
                signatureBuilder.Append(NormalizeFunctionName(frame.Function)).Append(';');
            }
        }
        else
        {
            signatureBuilder.Append(normalizedMsg);
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(signatureBuilder.ToString()));
        var hash = Convert.ToHexStringLower(hashBytes)[..24];

        var shortMsg = ev.Message.Length > 120 ? ev.Message[..120] + "…" : ev.Message;
        var title = string.IsNullOrWhiteSpace(ev.ExceptionType)
            ? (string.IsNullOrWhiteSpace(shortMsg) ? $"{ev.ServiceName} {ev.Level}" : shortMsg)
            : $"{ShortExceptionName(exType)}: {shortMsg}";

        return new FingerprintResult(hash, title, culprit, frames);
    }

    public static List<StackFrameInfo> ParseStackTrace(string? rawStack)
    {
        var frames = new List<StackFrameInfo>();
        if (string.IsNullOrWhiteSpace(rawStack))
            return frames;

        var lines = rawStack.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (frames.Count >= 40) break;

            // V8 / Chrome JS stack line: "at [async] handleCheckout (https://app.com/assets/cart.js:84:15)"
            var jsMatch = JsFrameRegex().Match(line);
            if (!jsMatch.Success)
                jsMatch = FirefoxSafariFrameRegex().Match(line);
            if (jsMatch.Success)
            {
                var fn = jsMatch.Groups["fn"].Success && !string.IsNullOrWhiteSpace(jsMatch.Groups["fn"].Value)
                    ? jsMatch.Groups["fn"].Value.Trim()
                    : "<anonymous>";
                var file = jsMatch.Groups["file"].Value.Trim();
                int? lineNo = int.TryParse(jsMatch.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;
                int? colNo = int.TryParse(jsMatch.Groups["col"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : null;
                frames.Add(new StackFrameInfo
                {
                    Function = fn,
                    FileName = file,
                    LineNumber = lineNo,
                    ColumnNumber = colNo,
                    InApp = !IsSystemFrame(fn, file)
                });
                continue;
            }

            // .NET stack line: "at Namespace.Type.Method(Args) in C:\path\File.cs:line 42"
            var dotnetMatch = DotNetFrameRegex().Match(line);
            if (dotnetMatch.Success)
            {
                var fn = NormalizeFunctionName(dotnetMatch.Groups["fn"].Value.Trim());
                var file = dotnetMatch.Groups["file"].Success ? dotnetMatch.Groups["file"].Value.Trim() : null;
                int? lineNo = dotnetMatch.Groups["line"].Success && int.TryParse(dotnetMatch.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;
                frames.Add(new StackFrameInfo
                {
                    Function = fn,
                    FileName = file,
                    LineNumber = lineNo,
                    InApp = !IsSystemFrame(fn, file)
                });
            }
        }

        return frames;
    }

    public static string NormalizeMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var s = UrlQueryStringRegex().Replace(message, "$1");
        s = GuidRegex().Replace(s, "<guid>");
        s = IsoTimestampRegex().Replace(s, "<ts>");
        s = HexAddressRegex().Replace(s, "<hex>");
        s = IpAddressRegex().Replace(s, "<ip>");
        s = LongNumberRegex().Replace(s, "<num>");
        s = MultiSpaceRegex().Replace(s, " ");
        return s.Trim();
    }

    public static string NormalizeFunctionName(string rawFn)
    {
        if (string.IsNullOrWhiteSpace(rawFn)) return string.Empty;
        // Convert C# async state machine "OrderService.<CreateAsync>d__14.MoveNext()" -> "OrderService.CreateAsync"
        var s = AsyncStateMachineRegex().Replace(rawFn, "$1.$2");
        // Strip generic arity/compiler display class noise
        s = CompilerDisplayClassRegex().Replace(s, ".<lambda>");
        return s.Trim();
    }

    private static string NormalizeUrl(string url)
    {
        var qIdx = url.IndexOf('?');
        var clean = qIdx >= 0 ? url[..qIdx] : url;
        return LongNumberRegex().Replace(GuidRegex().Replace(clean, ":id"), ":id");
    }

    private static string ShortExceptionName(string full)
    {
        var idx = full.LastIndexOf('.');
        return idx >= 0 && idx < full.Length - 1 ? full[(idx + 1)..] : full;
    }

    private static bool IsSystemFrame(string fn, string? file)
    {
        foreach (var prefix in SystemFramePrefixes)
        {
            if (fn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
            if (file is not null && file.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"^(?:at|在)\s+(?<fn>.+?)(?:\s+(?:in|位置)\s+(?<file>.+?):(?:line|行号)\s+(?<line>\d+))?$", RegexOptions.Compiled)]
    private static partial Regex DotNetFrameRegex();

    [GeneratedRegex(@"^at\s+(?:async\s+)?(?:(?<fn>[^()]+?)\s+\((?<file>[^\s()]+):(?<line>\d+):(?<col>\d+)\)|(?<file>[^\s()]+):(?<line>\d+):(?<col>\d+))$", RegexOptions.Compiled)]
    private static partial Regex JsFrameRegex();

    [GeneratedRegex(@"^(?<fn>[^@\s]*)@(?<file>[^\s]+):(?<line>\d+):(?<col>\d+)$", RegexOptions.Compiled)]
    private static partial Regex FirefoxSafariFrameRegex();

    [GeneratedRegex(@"(https?://[^\s?#]+|/[\w./:-]+)\?[^\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlQueryStringRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled)]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.Compiled)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]{4,}\b", RegexOptions.Compiled)]
    private static partial Regex HexAddressRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled)]
    private static partial Regex IpAddressRegex();

    [GeneratedRegex(@"\b\d{2,}\b", RegexOptions.Compiled)]
    private static partial Regex LongNumberRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"([\w\.]+)\+<([^>]+)>d__\d+\.MoveNext\(\)", RegexOptions.Compiled)]
    private static partial Regex AsyncStateMachineRegex();

    [GeneratedRegex(@"\+<>c__DisplayClass\d+_\d+\.<[^>]+>b__\d+", RegexOptions.Compiled)]
    private static partial Regex CompilerDisplayClassRegex();
}
