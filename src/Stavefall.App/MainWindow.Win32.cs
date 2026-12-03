using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Styling;

namespace Stavefall.App;

internal static class Win32WindowHelper
{
    internal const uint WmDeviceChange = 0x0219;
    internal const nuint DbtDevnodesChanged = 0x0007;
    internal const nuint DbtDeviceArrival = 0x8000;
    internal const nuint DbtDeviceRemoveComplete = 0x8004;
    private const int DwmwaUseImmersiveDarkMode = 20, DwmwaUseImmersiveDarkModeBefore20H1 = 19, GwlStyle = -16, GwlExStyle = -20;
    private const uint MonitorDefaultToNearest = 2, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
    private const double MaxDefaultOuterWidthDips = 1280.0, MaxDefaultOuterHeightDips = 672.0;

    internal static void ApplyImmersiveDarkMode(Window window, bool isDark)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not IntPtr hwnd || hwnd == IntPtr.Zero)
        {
            return;
        }
        int useDark = isDark ? 1 : 0;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
        }
    }

    internal static void TrimWorkingSet()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
    }

    internal static void PreClampDefaultFrameBeforeShow(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not IntPtr hwnd || hwnd == IntPtr.Zero)
        {
            return;
        }
        uint dpi = GetDpiForWindow(hwnd), effectiveDpi = dpi > 0 ? dpi : 96;
        double scale = effectiveDpi / 96.0;
        var probeRect = new Win32Rect { Left = 0, Top = 0, Right = 1280, Bottom = 720 };
        if (!AdjustWindowRectExForDpi(ref probeRect, GetWindowLongW(hwnd, GwlStyle), false, GetWindowLongW(hwnd, GwlExStyle), effectiveDpi))
        {
            return;
        }

        int framePxW = Math.Max(0, (probeRect.Right - probeRect.Left) - 1280);
        int framePxH = Math.Max(0, (probeRect.Bottom - probeRect.Top) - 720);
        GetWorkArea(hwnd, scale, out double workW, out double workH, out _);
        int maxOuterPxW = Math.Max(1, (int)Math.Floor(Math.Min(MaxDefaultOuterWidthDips, workW) * scale));
        int maxOuterPxH = Math.Max(1, (int)Math.Floor(Math.Min(MaxDefaultOuterHeightDips, workH) * scale));

        if (double.IsFinite(window.Width) && (int)Math.Round(window.Width * scale) + framePxW > maxOuterPxW)
        {
            double targetW = Math.Max(window.MinWidth, Math.Floor((maxOuterPxW - framePxW) / scale));
            if (targetW < window.Width)
            {
                window.Width = targetW;
            }
        }
        if (double.IsFinite(window.Height) && (int)Math.Round(window.Height * scale) + framePxH > maxOuterPxH)
        {
            double targetH = Math.Max(window.MinHeight, Math.Floor((maxOuterPxH - framePxH) / scale));
            if (targetH < window.Height)
            {
                window.Height = targetH;
            }
        }
    }

    internal static void ClampInitialFrameToWorkingArea(Window window, IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out Win32Rect outerPx) || !GetClientRect(hwnd, out Win32Rect clientPx))
        {
            return;
        }
        uint dpi = GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int outerPxW = Math.Max(0, outerPx.Right - outerPx.Left), outerPxH = Math.Max(0, outerPx.Bottom - outerPx.Top);
        int framePxW = Math.Max(0, outerPxW - Math.Max(0, clientPx.Right - clientPx.Left));
        int framePxH = Math.Max(0, outerPxH - Math.Max(0, clientPx.Bottom - clientPx.Top));
        bool hasWorkArea = GetWorkArea(hwnd, scale, out double workW, out double workH, out Win32Rect workPx);
        int maxOuterPxW = Math.Max(1, (int)Math.Floor(Math.Min(MaxDefaultOuterWidthDips, workW) * scale));
        int maxOuterPxH = Math.Max(1, (int)Math.Floor(Math.Min(MaxDefaultOuterHeightDips, workH) * scale));

        if (outerPxW > maxOuterPxW && double.IsFinite(window.Width))
        {
            double targetW = Math.Max(window.MinWidth, Math.Floor(Math.Max((int)Math.Ceiling(window.MinWidth * scale), maxOuterPxW - framePxW) / scale));
            if (targetW < window.Width)
            {
                window.Width = targetW;
            }
        }
        if (outerPxH > maxOuterPxH && double.IsFinite(window.Height))
        {
            double targetH = Math.Max(window.MinHeight, Math.Floor(Math.Max((int)Math.Ceiling(window.MinHeight * scale), maxOuterPxH - framePxH) / scale));
            if (targetH < window.Height)
            {
                window.Height = targetH;
            }
        }

        double curW = double.IsFinite(window.Width) ? window.Width : MaxDefaultOuterWidthDips;
        double curH = double.IsFinite(window.Height) ? window.Height : MaxDefaultOuterHeightDips;
        int targetOuterPxW = Math.Min(maxOuterPxW, (int)Math.Round(curW * scale) + framePxW);
        int targetOuterPxH = Math.Min(maxOuterPxH, (int)Math.Round(curH * scale) + framePxH);
        int posX = outerPx.Left, posY = outerPx.Top;
        if (hasWorkArea)
        {
            if (posX + targetOuterPxW > workPx.Right)
            {
                posX = Math.Max(workPx.Left, workPx.Right - targetOuterPxW);
            }
            if (posY + targetOuterPxH > workPx.Bottom)
            {
                posY = Math.Max(workPx.Top, workPx.Bottom - targetOuterPxH);
            }
            posX = Math.Max(workPx.Left, posX);
            posY = Math.Max(workPx.Top, posY);
        }

        bool needsResize = outerPxW > maxOuterPxW || outerPxH > maxOuterPxH;
        if (needsResize || (hasWorkArea && (posX != outerPx.Left || posY != outerPx.Top)))
        {
            SetWindowPos(hwnd, IntPtr.Zero, posX, posY, needsResize ? targetOuterPxW : outerPxW, needsResize ? targetOuterPxH : outerPxH, SwpNoZOrder | SwpNoActivate);
        }
    }

    private static bool GetWorkArea(IntPtr hwnd, double scale, out double workW, out double workH, out Win32Rect workPx)
    {
        workW = MaxDefaultOuterWidthDips;
        workH = MaxDefaultOuterHeightDips;
        workPx = default;
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }
        var info = new Win32MonitorInfo { CbSize = Marshal.SizeOf<Win32MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info))
        {
            return false;
        }
        workPx = info.RcWork;
        workW = Math.Max(0, workPx.Right - workPx.Left) / scale;
        workH = Math.Max(0, workPx.Bottom - workPx.Top) / scale;
        return true;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
    [DllImport("user32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);
    [DllImport("user32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref Win32MonitorInfo lpmi);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetWindowLongW(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool AdjustWindowRectExForDpi(ref Win32Rect lpRect, uint dwStyle, [MarshalAs(UnmanagedType.Bool)] bool bMenu, uint dwExStyle, uint dpi);
    [DllImport("user32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Win32MonitorInfo
    {
        public int CbSize; public Win32Rect RcMonitor, RcWork; public uint DwFlags;
    }
}
