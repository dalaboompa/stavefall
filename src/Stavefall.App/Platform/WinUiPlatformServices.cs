using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Windows.UI.ViewManagement;

namespace Stavefall.App.Platform;

/// <summary>Resolves physical non-virtualized storage paths when running inside an MSIX package.</summary>
internal static class PackagedStoragePaths
{
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;

    internal static bool TryGetCurrentPackageFamilyName(out string? familyName)
    {
        familyName = null;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            uint length = 0;
            int rc = GetCurrentPackageFamilyName(ref length, null);
            if (rc != ErrorInsufficientBuffer || length == 0)
            {
                return false;
            }

            char[] buffer = new char[length];
            rc = GetCurrentPackageFamilyName(ref length, buffer);
            if (rc != ErrorSuccess || length == 0)
            {
                return false;
            }

            int charCount = (int)length;
            while (charCount > 0 && buffer[charCount - 1] == '\0')
            {
                charCount--;
            }
            if (charCount <= 0)
            {
                return false;
            }

            familyName = new string(buffer, 0, charCount);
            return !string.IsNullOrWhiteSpace(familyName);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    internal static string? ResolveOpenLogFolderPath(
        string? fallbackLogDirectory,
        Func<string?>? packageFamilyNameProvider = null,
        string? localAppDataOverride = null,
        Func<string, bool>? directoryExistsOverride = null)
    {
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
                string packagedLogs = Path.Combine(
                    localAppData,
                    "Packages",
                    familyName.Trim(),
                    "LocalCache",
                    "Local",
                    "Stavefall",
                    "logs");

                Func<string, bool> exists = directoryExistsOverride ?? Directory.Exists;
                if (exists(packagedLogs))
                {
                    return packagedLogs;
                }
            }
        }

        return fallbackLogDirectory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint packageFamilyNameLength, char[]? packageFamilyName);
}

/// <summary>WinUI 3 <see cref="IUiDispatcher"/> backed by <see cref="DispatcherQueue"/>.</summary>
internal sealed class WinUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue;

    internal WinUiDispatcher(DispatcherQueue queue) => _queue = queue ?? throw new ArgumentNullException(nameof(queue));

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

/// <summary>
/// WinUI 3 <see cref="IAppThemeService"/> bridging <see cref="FrameworkElement.RequestedTheme"/>,
/// <see cref="UISettings"/> (<c>TextScaleFactorChanged</c>, <c>ColorValuesChanged</c>), and
/// <see cref="AccessibilitySettings"/> (<c>HighContrastChanged</c>).
/// </summary>
internal sealed class WinUiThemeService : IAppThemeService, IDisposable
{
    private readonly WinUiDispatcher _dispatcher;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private FrameworkElement? _rootElement;
    private bool _subscribedTextScale;
    private bool _subscribedColorValues;
    private bool _subscribedHighContrast;
    private bool _disposed;

    internal WinUiThemeService(WinUiDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        try
        {
            _uiSettings.TextScaleFactorChanged += OnTextScaleFactorChanged;
            _subscribedTextScale = true;
        }
        catch { }
        try
        {
            _uiSettings.ColorValuesChanged += OnColorValuesChanged;
            _subscribedColorValues = true;
        }
        catch { }
        try
        {
            // In WinUI 3 desktop apps without a CoreWindow, HighContrastChanged can throw E_NOTFOUND (0x80070490).
            // Fall back cleanly to UISettings.ColorValuesChanged and Win32 WM_SYSCOLORCHANGE / WM_SETTINGCHANGE.
            _accessibilitySettings.HighContrastChanged += OnHighContrastChanged;
            _subscribedHighContrast = true;
        }
        catch { }
    }

    /// <summary>Re-reads system contrast and text scale after Win32 <c>WM_SETTINGCHANGE</c> / <c>WM_SYSCOLORCHANGE</c>.</summary>
    internal void RefreshFromSystemNotification()
    {
        if (_disposed)
        {
            return;
        }
        double factor = SystemTextScaleFactor;
        ContrastColors? contrast = ReadCurrentContrast();
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SystemTextScaleChanged?.Invoke(factor);
                SystemContrastChanged?.Invoke(contrast);
                SystemColorsChanged?.Invoke();
            }
        });
    }

    internal event Action<double>? SystemTextScaleChanged;
    internal event Action<ContrastColors?>? SystemContrastChanged;
    internal event Action? SystemColorsChanged;

    public bool IsDesktopSessionActive => true;

    public double SystemTextScaleFactor => Math.Clamp(_uiSettings.TextScaleFactor, 1.0, 2.25);

    internal ContrastColors? ReadCurrentContrast() => ContrastColors.FromHighContrastFlag(_accessibilitySettings.HighContrast);

    internal void AttachRootElement(FrameworkElement rootElement) => _rootElement = rootElement;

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

        if (_rootElement is { } root)
        {
            if (root.RequestedTheme != requested)
            {
                root.RequestedTheme = requested;
            }
            if (contrast is not null)
            {
                return contrast.IsDark;
            }
            return requested switch
            {
                ElementTheme.Dark => true,
                ElementTheme.Light => false,
                _ => root.ActualTheme == ElementTheme.Dark || IsSystemDark()
            };
        }

        if (contrast is not null)
        {
            return contrast.IsDark;
        }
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

    private void OnTextScaleFactorChanged(UISettings sender, object args)
    {
        if (_disposed)
        {
            return;
        }
        double factor = SystemTextScaleFactor;
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SystemTextScaleChanged?.Invoke(factor);
            }
        });
    }

    private void OnHighContrastChanged(AccessibilitySettings sender, object args)
    {
        if (_disposed)
        {
            return;
        }
        ContrastColors? contrast = ReadCurrentContrast();
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SystemContrastChanged?.Invoke(contrast);
            }
        });
    }

    private void OnColorValuesChanged(UISettings sender, object args)
    {
        if (_disposed)
        {
            return;
        }
        ContrastColors? contrast = ReadCurrentContrast();
        _dispatcher.Post(() =>
        {
            if (!_disposed)
            {
                SystemContrastChanged?.Invoke(contrast);
                SystemColorsChanged?.Invoke();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_subscribedTextScale)
        {
            _uiSettings.TextScaleFactorChanged -= OnTextScaleFactorChanged;
            _subscribedTextScale = false;
        }
        if (_subscribedColorValues)
        {
            _uiSettings.ColorValuesChanged -= OnColorValuesChanged;
            _subscribedColorValues = false;
        }
        if (_subscribedHighContrast)
        {
            _accessibilitySettings.HighContrastChanged -= OnHighContrastChanged;
            _subscribedHighContrast = false;
        }
        _rootElement = null;
    }
}
