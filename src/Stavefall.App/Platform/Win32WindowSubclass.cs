using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using WinRT.Interop;

namespace Stavefall.App.Platform;

/// <summary>
/// Win32 HWND subclassing and <see cref="AppWindow"/> sizing helper for WinUI 3: handles <c>WM_DEVICECHANGE</c>
/// (USB MIDI hotplug), enforces DPI-scaled minimum window bounds via <c>WM_GETMINMAXINFO</c>, and clamps initial
/// window placement into the monitor's work area.
/// </summary>
internal sealed class Win32WindowSubclass : IDisposable
{
    internal const uint WmSysColorChange = 0x0015;
    internal const uint WmSettingChange = 0x001A;
    internal const uint WmGetMinMaxInfo = 0x0024;
    internal const uint WmDeviceChange = 0x0219;
    internal const uint WmThemeChanged = 0x031A;
    internal const nuint DbtDevnodesChanged = 0x0007;
    internal const nuint DbtDeviceArrival = 0x8000;
    internal const nuint DbtDeviceRemoveComplete = 0x8004;

    private const nuint SubclassId = 0x53544631; // "STF1"
    private const int DefaultMinWidthDips = 600;
    private const int DefaultMinHeightDips = 520;
    private const int DefaultWidthDips = 1280;
    private const int DefaultHeightDips = 672;

    private delegate nint SubclassProcDelegate(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    private readonly IntPtr _hwnd;
    private readonly Action _onMidiDeviceChanged;
    private readonly Action? _onSystemThemeChanged;
    private readonly SubclassProcDelegate _procDelegate;
    private bool _installed;
    private bool _disposed;

    internal Win32WindowSubclass(Window window, Action onMidiDeviceChanged, Action? onSystemThemeChanged = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        _onMidiDeviceChanged = onMidiDeviceChanged ?? throw new ArgumentNullException(nameof(onMidiDeviceChanged));
        _onSystemThemeChanged = onSystemThemeChanged;
        _hwnd = WindowNative.GetWindowHandle(window);
        _procDelegate = SubclassProc;
        if (_hwnd != IntPtr.Zero)
        {
            _installed = SetWindowSubclass(_hwnd, _procDelegate, SubclassId, 0);
        }
    }

    internal IntPtr Hwnd => _hwnd;

    internal static double GetWindowScale(Window window)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
        {
            return 1.0;
        }
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    internal static void ConfigureInitialWindowBounds(Window window)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        AppWindow appWindow = AppWindow.GetFromWindowId(windowId);

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "stavefall.ico");
        if (File.Exists(icoPath))
        {
            appWindow.SetIcon(icoPath);
        }

        uint dpi = GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        DisplayArea displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        RectInt32 workArea = displayArea.WorkArea;

        int desiredW = Math.Min(workArea.Width, (int)Math.Round(DefaultWidthDips * scale));
        int desiredH = Math.Min(workArea.Height, (int)Math.Round(DefaultHeightDips * scale));
        int minW = (int)Math.Ceiling(DefaultMinWidthDips * scale);
        int minH = (int)Math.Ceiling(DefaultMinHeightDips * scale);
        desiredW = Math.Max(Math.Min(minW, workArea.Width), desiredW);
        desiredH = Math.Max(Math.Min(minH, workArea.Height), desiredH);

        int x = workArea.X + Math.Max(0, (workArea.Width - desiredW) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - desiredH) / 2);
        appWindow.MoveAndResize(new RectInt32(x, y, desiredW, desiredH));
    }

    private nint SubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WmGetMinMaxInfo && lParam != 0)
        {
            uint dpi = GetDpiForWindow(hWnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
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
        else if (uMsg is WmSysColorChange or WmSettingChange or WmThemeChanged)
        {
            _onSystemThemeChanged?.Invoke();
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_installed && _hwnd != IntPtr.Zero)
        {
            _ = RemoveWindowSubclass(_hwnd, _procDelegate, SubclassId);
            _installed = false;
        }
    }

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProcDelegate pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Win32Point PtReserved;
        public Win32Point PtMaxSize;
        public Win32Point PtMaxPosition;
        public Win32Point PtMinTrackSize;
        public Win32Point PtMaxTrackSize;
    }
}
