using System.Globalization;
using Stavefall.App.Theming;

namespace Stavefall.App.ViewModels;

/// <summary>UI-thread marshalling abstraction decoupled from any specific desktop UI framework.</summary>
public interface IUiDispatcher
{
    /// <summary>Gets a value indicating whether a live UI event loop is running.</summary>
    bool IsActive
    {
        get;
    }

    /// <summary>Gets a value indicating whether the calling thread is the UI thread.</summary>
    bool HasThreadAccess
    {
        get;
    }

    /// <summary>Posts <paramref name="action"/> to execute asynchronously on the UI thread.</summary>
    void Post(Action action);

    /// <summary>Posts <paramref name="action"/> with <paramref name="state"/> to execute asynchronously on the UI thread.</summary>
    void Post<T>(Action<T> action, T state);
}

/// <summary>Synchronous fallback dispatcher used in headless unit tests when no desktop UI loop is active.</summary>
public sealed class ImmediateUiDispatcher : IUiDispatcher
{
    /// <summary>Gets the shared singleton instance.</summary>
    public static ImmediateUiDispatcher Instance { get; } = new();

    private ImmediateUiDispatcher()
    {
    }

    /// <inheritdoc />
    public bool IsActive => false;

    /// <inheritdoc />
    public bool HasThreadAccess => true;

    /// <inheritdoc />
    public void Post(Action action) => action();

    /// <inheritdoc />
    public void Post<T>(Action<T> action, T state) => action(state);
}

/// <summary>Platform theme and text-scaling bridge decoupled from any specific desktop UI framework.</summary>
public interface IAppThemeService
{
    /// <summary>Gets a value indicating whether the process is running inside an interactive desktop host.</summary>
    bool IsDesktopSessionActive
    {
        get;
    }

    /// <summary>Gets the OS accessibility text scale factor (1.0 = 100%).</summary>
    double SystemTextScaleFactor
    {
        get;
    }

    /// <summary>Applies the requested theme setting and optional Windows contrast palette, returning whether the resolved theme is dark.</summary>
    bool ApplyTheme(string themeSetting, ContrastColors? contrast);
}

/// <summary>Default no-op theme service used when running ViewModels outside a desktop UI host.</summary>
public sealed class NullAppThemeService : IAppThemeService
{
    /// <summary>Gets the shared singleton instance.</summary>
    public static NullAppThemeService Instance { get; } = new();

    private NullAppThemeService()
    {
    }

    /// <inheritdoc />
    public bool IsDesktopSessionActive => false;

    /// <inheritdoc />
    public double SystemTextScaleFactor => 1.0;

    /// <inheritdoc />
    public bool ApplyTheme(string themeSetting, ContrastColors? contrast) =>
        contrast is not null ? contrast.IsDark : string.Equals(themeSetting, "Dark", StringComparison.Ordinal);
}

/// <summary>Process-wide registry for UI platform abstractions injected at desktop startup.</summary>
public static class UiPlatformServices
{
    private static IUiDispatcher s_dispatcher = ImmediateUiDispatcher.Instance;
    private static IAppThemeService s_themeService = NullAppThemeService.Instance;

    /// <summary>Gets or sets the active UI dispatcher.</summary>
    public static IUiDispatcher Dispatcher
    {
        get => Volatile.Read(ref s_dispatcher);
        set => Volatile.Write(ref s_dispatcher, value ?? ImmediateUiDispatcher.Instance);
    }

    /// <summary>Gets or sets the active platform theme and text-scale service.</summary>
    public static IAppThemeService ThemeService
    {
        get => Volatile.Read(ref s_themeService);
        set => Volatile.Write(ref s_themeService, value ?? NullAppThemeService.Instance);
    }

    /// <summary>Resolves the effective interface scale multiplier from a user text-size setting (<c>0</c> = follow Windows).</summary>
    public static double ResolveUiScale(int textScalePercent) =>
        textScalePercent > 0
            ? Math.Clamp(textScalePercent / 100.0, 1.0, 2.25)
            : Math.Clamp(ThemeService.SystemTextScaleFactor, 1.0, 2.25);
}

/// <summary>Framework-independent <c>#RRGGBB</c> / <c>#AARRGGBB</c> hex color parser.</summary>
public static class HexColorParser
{
    /// <summary>Tries to parse a <c>#RRGGBB</c> or <c>#AARRGGBB</c> hex color string into normalized uppercase text and packed <c>0xAARRGGBB</c>.</summary>
    public static bool TryParse(string? candidate, out string normalizedHex, out uint argb)
    {
        normalizedHex = string.Empty;
        argb = 0;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }
        string trimmed = candidate.Trim();
        if (trimmed[0] != '#' || (trimmed.Length != 7 && trimmed.Length != 9))
        {
            return false;
        }
        ReadOnlySpan<char> digits = trimmed.AsSpan(1);
        if (!uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint raw))
        {
            return false;
        }
        argb = trimmed.Length == 7 ? (0xFF000000u | raw) : raw;
        normalizedHex = trimmed.ToUpperInvariant();
        return true;
    }

    /// <summary>Parses a known-valid <c>#RRGGBB</c> or <c>#AARRGGBB</c> string into packed <c>0xAARRGGBB</c>.</summary>
    public static uint ParseOrDefault(string? candidate, uint fallbackArgb = 0xFF2563EBu) =>
        TryParse(candidate, out _, out uint argb) ? argb : fallbackArgb;
}
