using System.Reflection;

namespace SunLog.Server.Services;

public static class SunLogVersion
{
    public static string Current { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var asm = typeof(SunLogVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
