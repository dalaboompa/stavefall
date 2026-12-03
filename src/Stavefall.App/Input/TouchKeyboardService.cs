using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Input;

/// <summary>Provides zero-dependency Windows Touch Keyboard invocation with safe headless no-op behavior.</summary>
public static class TouchKeyboardService
{
    private const string LogCategory = "TouchKeyboard";
    private const int MaxLoggedFailures = 5;
    private static readonly Guid ClsidUiHostNoLaunch = new("4CE576FA-83DC-4F88-951C-E3E7878462C2");
    private static long _tryShowCallCount;
    private static int _loggedFailures;

    internal static long TryShowCallCount => Interlocked.Read(ref _tryShowCallCount);
    internal static event Action<TopLevel?>? TryShowInvoked;

    /// <summary>Attempts to show the Windows Touch Keyboard for the window hosting <paramref name="topLevel"/>.</summary>
    public static bool TryShow(TopLevel? topLevel)
    {
        Interlocked.Increment(ref _tryShowCallCount);
        TryShowInvoked?.Invoke(topLevel);
        if (!OperatingSystem.IsWindows() || !CanAttemptNativeInvocation(topLevel, out IntPtr hwnd))
        {
            return false;
        }

        IInputPane? inputPane = topLevel!.InputPane;
        if (inputPane is not null && (inputPane.State == InputPaneState.Open || inputPane.OccludedRect.Height > 0.0))
        {
            return true;
        }
        if (IsFloatingTouchKeyboardVisible())
        {
            return true;
        }
        return TryInvokeTipCom(hwnd) || TryLaunchTabTipExecutable();
    }

    [SupportedOSPlatform("windows")]
    private static bool IsFloatingTouchKeyboardVisible()
    {
        IntPtr tipWnd = FindWindowW("IPTip_Main_Window", null);
        return tipWnd != IntPtr.Zero
            && IsWindowVisible(tipWnd)
            && DwmGetWindowAttribute(tipWnd, 14, out uint cloaked, sizeof(uint)) == 0
            && cloaked == 0
            && GetWindowRect(tipWnd, out NativeRect rect)
            && rect.Right > rect.Left
            && rect.Bottom > rect.Top;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryInvokeTipCom(IntPtr hwnd)
    {
        object? comHost = null;
        try
        {
            if (Type.GetTypeFromCLSID(ClsidUiHostNoLaunch, throwOnError: false) is { } comType)
            {
                comHost = Activator.CreateInstance(comType);
                if (comHost is ITipInvocation tipInvocation)
                {
                    tipInvocation.Toggle(hwnd);
                    return true;
                }
            }
        }
        catch (Exception ex) when (Interlocked.Increment(ref _loggedFailures) <= MaxLoggedFailures)
        {
            AppLog.Warn(LogCategory, "Touch keyboard COM invocation failed; falling back to TabTip.exe.", ex);
        }
        catch (Exception) { }
        finally { if (comHost is not null && Marshal.IsComObject(comHost)) { Marshal.FinalReleaseComObject(comHost); } }
        return false;
    }

    internal static bool CanAttemptNativeInvocation(TopLevel? topLevel, out IntPtr hwnd)
    {
        hwnd = IntPtr.Zero;
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || topLevel is null)
        {
            return false;
        }
        IntPtr handle = topLevel.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return false;
        }
        hwnd = handle;
        return true;
    }

    private static bool TryLaunchTabTipExecutable()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
        {
            return false;
        }
        try
        {
            string commonFiles = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            string tabTipPath = string.IsNullOrWhiteSpace(commonFiles) ? string.Empty : Path.Combine(commonFiles, "microsoft shared", "ink", "TabTip.exe");
            if (string.IsNullOrEmpty(tabTipPath) || !File.Exists(tabTipPath))
            {
                return false;
            }
            using Process? process = Process.Start(new ProcessStartInfo { FileName = tabTipPath, UseShellExecute = true });
            return process is not null;
        }
        catch (Exception ex) when (Interlocked.Increment(ref _loggedFailures) <= MaxLoggedFailures)
        {
            AppLog.Warn(LogCategory, "Launching Windows Touch Keyboard (TabTip.exe) failed.", ex);
            return false;
        }
        catch (Exception) { return false; }
    }

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint dwAttribute, out uint pvAttribute, uint cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left; public int Top; public int Right; public int Bottom;
    }

    [ComImport, Guid("37C994E7-432B-4834-A2F7-DCE1F13B834B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITipInvocation
    {
        void Toggle(IntPtr hwnd);
    }
}
