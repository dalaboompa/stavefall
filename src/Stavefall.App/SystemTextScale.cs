using System.Security;
using Microsoft.Win32;

namespace Stavefall.App;

/// <summary>Reads the Windows text size setting (Settings &gt; Accessibility &gt; Text size).</summary>
internal static class SystemTextScale
{
    private const double MinFactor = 1.0, MaxFactor = 2.25;

    /// <summary>
    /// Gets or sets the factor used when the user follows the Windows setting. <see cref="Program.Main"/> reads it once
    /// at start-up; tests and other platforms keep <c>1.0</c>.
    /// </summary>
    public static double Current { get; set; } = 1.0;

    /// <summary>Returns the Windows text scale factor (1.0 to 2.25), or 1.0 when it cannot be read.</summary>
    public static double ReadWindowsFactor()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1.0;
        }
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
            return key?.GetValue("TextScaleFactor") is int percent ? Math.Clamp(percent / 100.0, MinFactor, MaxFactor) : 1.0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return 1.0;
        }
    }

    /// <summary>Resolves a saved text size (<c>0</c> = follow Windows) to a scale factor.</summary>
    public static double Resolve(int textScalePercent)
        => Math.Clamp(textScalePercent == 0 ? Current : textScalePercent / 100.0, MinFactor, MaxFactor);
}
