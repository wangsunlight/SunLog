namespace SunLog.Core.Stacking;

/// <summary>
/// Compares application release versions (SemVer / dotted numeric strings, with optional leading 'v')
/// so backfilling historical logs from an older release never falsely regresses a fixed issue.
/// </summary>
public static class ReleaseVersionComparer
{
    public static bool ShouldTriggerRegression(
        string? fixedInRelease,
        string? incomingRelease,
        DateTimeOffset existingLastSeenAt,
        DateTimeOffset incomingOccurredAt)
    {
        var incoming = incomingRelease?.Trim();
        if (string.IsNullOrWhiteSpace(incoming))
            return false;

        var fixedVer = fixedInRelease?.Trim();
        if (string.IsNullOrWhiteSpace(fixedVer))
            return incomingOccurredAt > existingLastSeenAt;

        if (string.Equals(fixedVer, incoming, StringComparison.OrdinalIgnoreCase))
            return false;

        if (TryParseVersion(fixedVer, out var fixedParsed) && TryParseVersion(incoming, out var incomingParsed))
            return CompareParsed(incomingParsed, fixedParsed) > 0;

        // Non-semver release tags (e.g. git SHAs): only treat as regression if not an older backfilled event
        return incomingOccurredAt > existingLastSeenAt;
    }

    private readonly record struct ParsedVersion(long[] Numbers, string[]? PreRelease);

    private static bool TryParseVersion(string raw, out ParsedVersion parsed)
    {
        parsed = default;
        var s = raw.Trim();
        if (s.Length == 0) return false;
        if (s[0] is 'v' or 'V') s = s[1..];
        if (s.Length == 0) return false;

        // Strip build metadata (+...)
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        string? pre = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = s[(dashIdx + 1)..];
            s = s[..dashIdx];
        }

        var parts = s.Split('.');
        if (parts.Length is < 1 or > 6) return false;

        var nums = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !long.TryParse(parts[i], out var n) || n < 0)
                return false;
            nums[i] = n;
        }

        var preParts = string.IsNullOrWhiteSpace(pre)
            ? null
            : pre.Split('.', StringSplitOptions.RemoveEmptyEntries);

        parsed = new ParsedVersion(nums, preParts);
        return true;
    }

    private static int CompareParsed(ParsedVersion a, ParsedVersion b)
    {
        var maxLen = Math.Max(a.Numbers.Length, b.Numbers.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var va = i < a.Numbers.Length ? a.Numbers[i] : 0;
            var vb = i < b.Numbers.Length ? b.Numbers[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }

        // Same numeric core: stable release > pre-release (e.g. 2.0.0 > 2.0.0-rc.1)
        if (a.PreRelease is null && b.PreRelease is null) return 0;
        if (a.PreRelease is null) return 1;
        if (b.PreRelease is null) return -1;

        var minPre = Math.Min(a.PreRelease.Length, b.PreRelease.Length);
        for (var i = 0; i < minPre; i++)
        {
            var pa = a.PreRelease[i];
            var pb = b.PreRelease[i];
            var aNum = long.TryParse(pa, out var na);
            var bNum = long.TryParse(pb, out var nb);
            if (aNum && bNum)
            {
                if (na != nb) return na.CompareTo(nb);
            }
            else if (aNum != bNum)
            {
                // SemVer 2.0.0: numeric identifiers have lower precedence than non-numeric
                return aNum ? -1 : 1;
            }
            else
            {
                var cmp = StringComparer.OrdinalIgnoreCase.Compare(pa, pb);
                if (cmp != 0) return cmp;
            }
        }

        return a.PreRelease.Length.CompareTo(b.PreRelease.Length);
    }
}
