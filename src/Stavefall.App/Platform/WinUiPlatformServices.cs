using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Windows.UI.ViewManagement;

namespace Stavefall.App.Platform;

/// <summary>Resolves physical non-virtualized storage paths when running inside an MSIX package.</summary>
internal static class PackagedStoragePaths
{
    private const string DataDirEnvVar = "STAVEFALL_DATA_DIR";
    private const int ErrorSuccess = 0, ErrorInsufficientBuffer = 122;

    internal static bool TryGetCurrentPackageFamilyName(out string? familyName)
    {
        familyName = null;
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            uint length = 0;
            if (GetCurrentPackageFamilyName(ref length, null) != ErrorInsufficientBuffer || length == 0)
                return false;
            char[] buffer = new char[length];
            if (GetCurrentPackageFamilyName(ref length, buffer) != ErrorSuccess || length == 0)
                return false;
            int charCount = (int)length;
            while (charCount > 0 && buffer[charCount - 1] == '\0')
                charCount--;
            if (charCount <= 0)
                return false;
            familyName = new string(buffer, 0, charCount);
            return !string.IsNullOrWhiteSpace(familyName);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    internal static string? ResolveOpenLogFolderPath(
        string? fallbackLogDirectory,
        Func<string?>? packageFamilyNameProvider = null,
        string? localAppDataOverride = null,
        Func<string, bool>? directoryExistsOverride = null,
        string? dataDirEnvOverride = null)
    {
        // AUD-P2-03: honor explicit STAVEFALL_DATA_DIR override instead of redirecting to MSIX LocalCache.
        string? explicitDataDir = dataDirEnvOverride ?? Environment.GetEnvironmentVariable(DataDirEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitDataDir))
        {
            return fallbackLogDirectory;
        }

        string? familyName = packageFamilyNameProvider is not null
            ? packageFamilyNameProvider()
            : (TryGetCurrentPackageFamilyName(out string? detected) ? detected : null);

        if (!string.IsNullOrWhiteSpace(familyName))
        {
            string localAppData = string.IsNullOrWhiteSpace(localAppDataOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : localAppDataOverride;
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string packagedLogs = Path.Combine(localAppData, "Packages", familyName.Trim(), "LocalCache", "Local", "Stavefall", "logs");
                if ((directoryExistsOverride ?? Directory.Exists)(packagedLogs))
                    return packagedLogs;
            }
        }
        return fallbackLogDirectory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetCurrentPackageFamilyName(ref uint packageFamilyNameLength, char[]? packageFamilyName);
}

/// <summary>WinUI 3 <see cref="IUiDispatcher"/> backed by <see cref="DispatcherQueue"/>.</summary>
internal sealed class WinUiDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    private readonly DispatcherQueue _queue = queue ?? throw new ArgumentNullException(nameof(queue));
    public bool IsActive => true;
    public bool HasThreadAccess => _queue.HasThreadAccess;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _ = _queue.TryEnqueue(() => action());
    }

    public void Post<T>(Action<T> action, T state)
    {
        ArgumentNullException.ThrowIfNull(action);
        _ = _queue.TryEnqueue(() => action(state));
    }
}

/// <summary>WinUI 3 <see cref="IAppThemeService"/> bridging RequestedTheme, UISettings, and Microsoft.UI.System.ThemeSettings.</summary>
internal sealed class WinUiThemeService : IAppThemeService, IDisposable
{
    private const uint SpiGetHighContrast = 0x0042;
    private const uint HcfHighContrastOn = 0x00000001;

    private readonly WinUiDispatcher _dispatcher;
    private readonly UISettings _uiSettings = new();
    private readonly bool _subscribedTextScale, _subscribedColorValues;
    private ThemeSettings? _themeSettings;
    private bool _subscribedThemeSettings;
    private FrameworkElement? _rootElement;
    private bool _disposed;

    internal WinUiThemeService(WinUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _subscribedTextScale = TrySubscribe(() => _uiSettings.TextScaleFactorChanged += OnTextScaleFactorChanged);
        _subscribedColorValues = TrySubscribe(() => _uiSettings.ColorValuesChanged += OnColorValuesChanged);
    }

    internal event Action<double>? SystemTextScaleChanged;
    internal event Action<ContrastColors?>? SystemContrastChanged;
    internal event Action? SystemColorsChanged;
    public bool IsDesktopSessionActive => true;
    public double SystemTextScaleFactor => Math.Clamp(_uiSettings.TextScaleFactor, 1.0, 2.25);

    internal void AttachRootElement(FrameworkElement rootElement) => _rootElement = rootElement;

    /// <summary>Attaches a WinUI 3 <see cref="ThemeSettings"/> observer for <paramref name="windowId"/> to track Windows High Contrast changes.</summary>
    internal void AttachWindow(WindowId windowId)
    {
        if (_disposed || _themeSettings is not null || windowId.Value == 0)
            return;
        _subscribedThemeSettings = TrySubscribe(() =>
        {
            ThemeSettings settings = ThemeSettings.CreateForWindowId(windowId);
            settings.Changed += OnThemeSettingsChanged;
            _themeSettings = settings;
        });
    }

    internal ContrastColors? ReadCurrentContrast()
    {
        bool isHighContrast = _themeSettings is { } ts ? ts.HighContrast : IsSystemHighContrastEnabled();
        return ContrastColors.FromHighContrastFlag(isHighContrast);
    }

    /// <summary>Re-reads system contrast and text scale after Win32 <c>WM_SETTINGCHANGE</c> / <c>WM_SYSCOLORCHANGE</c>.</summary>
    internal void RefreshFromSystemNotification()
    {
        if (_disposed)
            return;
        double factor = SystemTextScaleFactor;
        ContrastColors? contrast = ReadCurrentContrast();
        PostIfAlive(() =>
        {
            SystemTextScaleChanged?.Invoke(factor);
            SystemContrastChanged?.Invoke(contrast);
            SystemColorsChanged?.Invoke();
        });
    }

    public bool ApplyTheme(string themeSetting, ContrastColors? contrast)
    {
        ElementTheme requested = contrast is not null
            ? ElementTheme.Default
            : themeSetting switch
            {
                "Light" => ElementTheme.Light,
                "Dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        if (_rootElement is { } root && root.RequestedTheme != requested)
            root.RequestedTheme = requested;
        if (contrast is not null)
            return contrast.IsDark;
        // AUD-P2-04: when RequestedTheme changes to Default ("System"), root.ActualTheme is not synchronously
        // updated yet, so resolve polarity directly from Windows system color values.
        return requested switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => IsSystemDark()
        };
    }

    internal bool IsSystemDark()
    {
        Windows.UI.Color bg = _uiSettings.GetColorValue(UIColorType.Background);
        return ((0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B)) < 128.0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_subscribedTextScale)
            _uiSettings.TextScaleFactorChanged -= OnTextScaleFactorChanged;
        if (_subscribedColorValues)
            _uiSettings.ColorValuesChanged -= OnColorValuesChanged;
        if (_subscribedThemeSettings && _themeSettings is not null)
            _themeSettings.Changed -= OnThemeSettingsChanged;
        _themeSettings = null;
        _rootElement = null;
    }

    private static bool IsSystemHighContrastEnabled()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var info = new HighContrastInfo { CbSize = (uint)Marshal.SizeOf<HighContrastInfo>() };
        return SystemParametersInfoW(SpiGetHighContrast, info.CbSize, ref info, 0) && (info.DwFlags & HcfHighContrastOn) != 0;
    }

    private static bool TrySubscribe(Action subscribe)
    {
        try
        {
            subscribe();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void PostIfAlive(Action callback) => _dispatcher.Post(() =>
    {
        if (!_disposed)
            callback();
    });

    private void OnTextScaleFactorChanged(UISettings sender, object args)
    {
        if (!_disposed)
        {
            double factor = SystemTextScaleFactor;
            PostIfAlive(() => SystemTextScaleChanged?.Invoke(factor));
        }
    }

    private void OnThemeSettingsChanged(ThemeSettings sender, object args)
    {
        if (!_disposed)
        {
            ContrastColors? contrast = ContrastColors.FromHighContrastFlag(sender.HighContrast);
            PostIfAlive(() => SystemContrastChanged?.Invoke(contrast));
        }
    }

    private void OnColorValuesChanged(UISettings sender, object args)
    {
        if (!_disposed)
        {
            ContrastColors? contrast = ReadCurrentContrast();
            PostIfAlive(() =>
            {
                SystemContrastChanged?.Invoke(contrast);
                SystemColorsChanged?.Invoke();
            });
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo
    {
        public uint CbSize;
        public uint DwFlags;
        public IntPtr LpszDefaultScheme;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref HighContrastInfo pvParam, uint fWinIni);
}
