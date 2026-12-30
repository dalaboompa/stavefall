using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Stavefall.Core.Diagnostics;
using Windows.Graphics;
using WinRT.Interop;

namespace Stavefall.App.Platform;

/// <summary>Win32 HWND subclassing and <see cref="AppWindow"/> sizing helper for WinUI 3 hotplug, theme, and min-size bounds.</summary>
internal sealed class Win32WindowSubclass : IDisposable
{
    internal const uint WmSysColorChange = 0x0015, WmSettingChange = 0x001A, WmGetMinMaxInfo = 0x0024, WmDeviceChange = 0x0219, WmThemeChanged = 0x031A;
    internal const nuint DbtDevnodesChanged = 0x0007, DbtDeviceArrival = 0x8000, DbtDeviceRemoveComplete = 0x8004;
    private const string LogCategory = "Win32WindowSubclass";
    private const nuint SubclassId = 0x53544631; // "STF1"
    private const int DefaultMinWidthDips = 600, DefaultMinHeightDips = 520, DefaultWidthDips = 1280, DefaultHeightDips = 672;

    private delegate nint SubclassProcDelegate(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private readonly IntPtr _hwnd;
    private readonly Action _onMidiDeviceChanged;
    private readonly Action? _onSystemThemeChanged;
    private readonly SubclassProcDelegate _procDelegate;
    private bool _installed, _disposed;

    internal Win32WindowSubclass(Window window, Action onMidiDeviceChanged, Action? onSystemThemeChanged = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        _onMidiDeviceChanged = onMidiDeviceChanged ?? throw new ArgumentNullException(nameof(onMidiDeviceChanged));
        _onSystemThemeChanged = onSystemThemeChanged;
        _hwnd = WindowNative.GetWindowHandle(window);
        _procDelegate = SubclassProc;
        if (_hwnd != IntPtr.Zero)
            _installed = SetWindowSubclass(_hwnd, _procDelegate, SubclassId, 0);
    }

    internal IntPtr Hwnd => _hwnd;
    internal static double GetWindowScale(Window window) => GetDpiScale(WindowNative.GetWindowHandle(window));

    /// <summary>Returns <see langword="true"/> when a <c>WM_SETTINGCHANGE</c> area string relates to theme, contrast, or accessibility text scaling.</summary>
    internal static bool IsThemeOrAccessibilitySettingChange(string? settingArea) =>
        string.IsNullOrEmpty(settingArea)
        || settingArea.Equals("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase)
        || settingArea.Equals("HighContrast", StringComparison.OrdinalIgnoreCase)
        || settingArea.Equals("VisualEffects", StringComparison.OrdinalIgnoreCase)
        || settingArea.Equals("Accessibility", StringComparison.OrdinalIgnoreCase)
        || settingArea.Contains("Accessibility", StringComparison.OrdinalIgnoreCase);

    internal static void ConfigureInitialWindowBounds(Window window)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
            return;
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "stavefall.ico");
        if (File.Exists(icoPath))
            appWindow.SetIcon(icoPath);

        double scale = GetDpiScale(hwnd);
        RectInt32 workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
        int desiredW = Math.Max(Math.Min((int)Math.Ceiling(DefaultMinWidthDips * scale), workArea.Width), Math.Min(workArea.Width, (int)Math.Round(DefaultWidthDips * scale)));
        int desiredH = Math.Max(Math.Min((int)Math.Ceiling(DefaultMinHeightDips * scale), workArea.Height), Math.Min(workArea.Height, (int)Math.Round(DefaultHeightDips * scale)));
        appWindow.MoveAndResize(new RectInt32(
            workArea.X + Math.Max(0, (workArea.Width - desiredW) / 2),
            workArea.Y + Math.Max(0, (workArea.Height - desiredH) / 2),
            desiredW, desiredH));
    }

    private static double GetDpiScale(IntPtr hwnd) => hwnd != IntPtr.Zero && GetDpiForWindow(hwnd) is > 0 and uint dpi ? dpi / 96.0 : 1.0;

    private nint SubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        try
        {
            if (uMsg == WmGetMinMaxInfo && lParam != 0)
            {
                double scale = GetDpiScale(hWnd);
                MinMaxInfo info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                info.PtMinTrackSize.X = Math.Max(info.PtMinTrackSize.X, (int)Math.Ceiling(DefaultMinWidthDips * scale));
                info.PtMinTrackSize.Y = Math.Max(info.PtMinTrackSize.Y, (int)Math.Ceiling(DefaultMinHeightDips * scale));
                Marshal.StructureToPtr(info, lParam, fDeleteOld: false);
                return 0;
            }
            if (uMsg == WmDeviceChange && wParam is DbtDevnodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
            {
                _onMidiDeviceChanged();
            }
            else if (uMsg is WmSysColorChange or WmThemeChanged)
            {
                _onSystemThemeChanged?.Invoke();
            }
            else if (uMsg == WmSettingChange && _onSystemThemeChanged is not null)
            {
                string? area = lParam != 0 ? Marshal.PtrToStringUni(lParam) : null;
                if (IsThemeOrAccessibilitySettingChange(area))
                {
                    _onSystemThemeChanged();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn(LogCategory, $"Ignoring managed exception inside Win32 SubclassProc (msg=0x{uMsg:X4}).", ex);
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_installed && _hwnd != IntPtr.Zero)
        {
            _ = RemoveWindowSubclass(_hwnd, _procDelegate, SubclassId);
            _installed = false;
        }
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Win32Point PtReserved, PtMaxSize, PtMaxPosition, PtMinTrackSize, PtMaxTrackSize;
    }
}
