using System.Reflection;

namespace Stavefall.App.Diagnostics;

internal static class AppVersionInfo
{
    private static readonly Assembly AppAssembly = typeof(AppVersionInfo).Assembly;

    internal static string InformationalVersion { get; } = ResolveInformationalVersion();
    internal static string FileVersion { get; } = AppAssembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version ?? "<unknown>";

    private static string ResolveInformationalVersion()
    {
        string? info = AppAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info))
        {
            return AppAssembly.GetName().Version?.ToString() ?? "<unknown>";
        }
        int plus = info.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? info[..plus] : info;
    }
}
