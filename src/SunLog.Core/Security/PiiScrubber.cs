using System.Collections;
using System.Text.Json;
using System.Text.RegularExpressions;
using SunLog.Core.Models;

namespace SunLog.Core.Security;

/// <summary>
/// Deep pre-storage PII and secret scrubber ensuring API keys, JWTs, passwords, query tokens,
/// PEM private keys, and credentials never leak into storage or external AI LLM requests.
/// Covers Message, StackTrace, StackFrames, Breadcrumbs, Tags, Http, and recursive JsonElement Properties.
/// </summary>
public sealed partial class PiiScrubber
{
    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "cookie", "set-cookie", "password", "passwd", "pwd",
        "secret", "token", "access_token", "refresh_token", "id_token", "api_key", "apikey",
        "x-api-key", "x-sunlog-key", "x-seq-apikey", "x-sunlog-admin-token",
        "credit_card", "card_number", "cvv", "private_key", "client_secret", "connectionstring"
    };

    public LogEvent Scrub(LogEvent ev)
    {
        var scrubbedMessage = ScrubText(ev.Message);
        var scrubbedStack = ev.StackTrace is null ? null : ScrubText(ev.StackTrace);
        var scrubbedExType = ev.ExceptionType is null ? null : ScrubText(ev.ExceptionType);

        // Scrub StackFrames (including SourceMap source snippets & file paths)
        var cleanFrames = ev.StackFrames.Count == 0
            ? ev.StackFrames
            : ev.StackFrames.Select(f => f with
            {
                Function = ScrubText(f.Function),
                FileName = f.FileName is null ? null : ScrubText(f.FileName),
                OriginalFileName = f.OriginalFileName is null ? null : ScrubText(f.OriginalFileName),
                SourceContext = f.SourceContext is null ? null : ScrubText(f.SourceContext)
            }).ToList();

        // Scrub Breadcrumbs (messages + data map)
        var cleanBreadcrumbs = ev.Breadcrumbs.Count == 0
            ? ev.Breadcrumbs
            : ev.Breadcrumbs.Select(b =>
            {
                Dictionary<string, string>? cleanData = null;
                if (b.Data is not null)
                {
                    cleanData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kvp in b.Data)
                        cleanData[kvp.Key] = IsSensitiveKey(kvp.Key) ? "[REDACTED]" : ScrubText(kvp.Value);
                }

                return b with
                {
                    Message = ScrubText(b.Message),
                    Data = cleanData
                };
            }).ToList();

        // Scrub Tags
        var cleanTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in ev.Tags)
            cleanTags[kvp.Key] = IsSensitiveKey(kvp.Key) ? "[REDACTED]" : ScrubText(kvp.Value);

        // Scrub HTTP context
        HttpContextInfo? scrubbedHttp = null;
        if (ev.Http is not null)
        {
            Dictionary<string, string>? cleanHeaders = null;
            if (ev.Http.Headers is not null)
            {
                cleanHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in ev.Http.Headers)
                    cleanHeaders[kvp.Key] = IsSensitiveKey(kvp.Key) ? "[REDACTED]" : ScrubText(kvp.Value);
            }

            scrubbedHttp = ev.Http with
            {
                Url = ev.Http.Url is null ? null : ScrubText(ev.Http.Url),
                RequestBody = ev.Http.RequestBody is null ? null : ScrubText(ev.Http.RequestBody),
                UserAgent = ev.Http.UserAgent is null ? null : ScrubText(ev.Http.UserAgent),
                Headers = cleanHeaders
            };
        }

        // Recursively scrub Properties (including System.Text.Json JsonElement objects/arrays/strings)
        var cleanProps = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in ev.Properties)
        {
            cleanProps[kvp.Key] = IsSensitiveKey(kvp.Key)
                ? "[REDACTED]"
                : ScrubObjectRecursive(kvp.Value, depth: 0);
        }

        return ev with
        {
            Message = scrubbedMessage,
            ExceptionType = scrubbedExType,
            StackTrace = scrubbedStack,
            StackFrames = cleanFrames,
            Breadcrumbs = cleanBreadcrumbs,
            Tags = cleanTags,
            Http = scrubbedHttp,
            Properties = cleanProps
        };
    }

    private static object? ScrubObjectRecursive(object? value, int depth)
    {
        if (value is null) return null;
        if (depth > 8) return value is string s ? ScrubText(s) : "[TRUNCATED]";

        switch (value)
        {
            case string str:
                return ScrubText(str);

            case JsonElement el:
                return ScrubJsonElement(el, depth);

            case IDictionary<string, object?> dict:
            {
                var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in dict)
                    copy[kvp.Key] = IsSensitiveKey(kvp.Key) ? "[REDACTED]" : ScrubObjectRecursive(kvp.Value, depth + 1);
                return copy;
            }

            case IDictionary<string, string> strDict:
            {
                var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in strDict)
                    copy[kvp.Key] = IsSensitiveKey(kvp.Key) ? "[REDACTED]" : ScrubText(kvp.Value);
                return copy;
            }

            case IDictionary nonGenericDict:
            {
                var copy = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry entry in nonGenericDict)
                {
                    var key = entry.Key?.ToString() ?? string.Empty;
                    copy[key] = IsSensitiveKey(key) ? "[REDACTED]" : ScrubObjectRecursive(entry.Value, depth + 1);
                }
                return copy;
            }

            case IEnumerable enumerable:
            {
                var list = new List<object?>();
                foreach (var item in enumerable)
                    list.Add(ScrubObjectRecursive(item, depth + 1));
                return list;
            }

            default:
                return value;
        }
    }

    private static object? ScrubJsonElement(JsonElement el, int depth)
    {
        if (depth > 8) return "[TRUNCATED]";

        return el.ValueKind switch
        {
            JsonValueKind.String => ScrubText(el.GetString()),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Object => ScrubJsonObject(el, depth + 1),
            JsonValueKind.Array => el.EnumerateArray().Select(item => ScrubJsonElement(item, depth + 1)).ToList(),
            _ => ScrubText(el.GetRawText())
        };
    }

    private static Dictionary<string, object?> ScrubJsonObject(JsonElement el, int nextDepth)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in el.EnumerateObject())
        {
            dict[p.Name] = IsSensitiveKey(p.Name) ? "[REDACTED]" : ScrubJsonElement(p.Value, nextDepth);
        }
        return dict;
    }

    public static string ScrubText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return input ?? string.Empty;
        var s = PemPrivateKeyRegex().Replace(input, "[REDACTED:PRIVATE_KEY]");
        s = BearerRegex().Replace(s, "Bearer [REDACTED]");
        s = BasicAuthRegex().Replace(s, "Basic [REDACTED]");
        s = ApiKeyRegex().Replace(s, "[REDACTED:KEY]");
        s = JwtRegex().Replace(s, "[REDACTED:JWT]");
        s = JsonSecretFieldRegex().Replace(s, "\"$1\":\"[REDACTED]\"");
        s = DbConnPasswordRegex().Replace(s, "$1[REDACTED]@");
        s = AdoNetPasswordRegex().Replace(s, "$1[REDACTED]");
        s = QueryParamSecretRegex().Replace(s, "$1[REDACTED]");
        return s;
    }

    private static bool IsSensitiveKey(string key)
        => SensitiveKeys.Contains(key)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("passwd", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("token", StringComparison.OrdinalIgnoreCase)
        || key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
        || key.Contains("api_key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        || key.Contains("privatekey", StringComparison.OrdinalIgnoreCase)
        || key.Contains("private_key", StringComparison.OrdinalIgnoreCase)
        || key.Contains("client_secret", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]{12,}=*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"Basic\s+[A-Za-z0-9+/]{12,}={0,2}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex(@"\b(?:sk[-_](?:proj[-_]|ant[-_]|live[-_]|test[-_])?[A-Za-z0-9\-_]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|sl_[A-Za-z0-9_\-]{20,})\b", RegexOptions.Compiled)]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9\-_]{10,}\.eyJ[A-Za-z0-9\-_]{10,}\.[A-Za-z0-9\-_]{10,}\b", RegexOptions.Compiled)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"""([^""]*(?:password|passwd|secret|token|apiKey|api_key|authorization|cookie|private_key)[^""]*)""\s*:\s*""[^""]+""", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex JsonSecretFieldRegex();

    [GeneratedRegex(@"((?:postgres|postgresql|mysql|mongodb(?:\+srv)?|redis|mssql)://[^:\s""']+:)(?:[^@\s""']+)@", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DbConnPasswordRegex();

    [GeneratedRegex(@"(\b(?:Password|Pwd)\s*=\s*)[^;\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AdoNetPasswordRegex();

    [GeneratedRegex(@"((?:[?&])(?:token|access_token|refresh_token|api_?key|secret|password|pwd|auth)=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex QueryParamSecretRegex();
}
