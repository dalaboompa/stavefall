using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Stavefall.E2E.Tests.Support;

internal readonly record struct AvaloniaPeerInfo(
    AutomationControlType ControlType,
    string AutomationId,
    string Name,
    string ClassName,
    Rect BoundingRectangle,
    bool IsEnabled,
    bool IsKeyboardFocusable);

internal readonly record struct WinUiaNodeInfo(
    int ControlTypeId,
    string AutomationId,
    string Name,
    string ClassName,
    bool IsEnabled,
    bool IsOffscreen,
    Rect BoundingRectangle);

internal static class UiaAutomationProbe
{
    public const int ButtonControlTypeId = 50000;
    public const int ComboBoxControlTypeId = 50003;
    public const int EditControlTypeId = 50004;
    public const int TextControlTypeId = 50020;

    public static string GetPeerName(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(control);
        return peer.GetName() ?? string.Empty;
    }

    public static IReadOnlyList<AvaloniaPeerInfo> GetAllPeers(Control root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var result = new List<AvaloniaPeerInfo>();
        var visited = new HashSet<AutomationPeer>();
        var queue = new Queue<AutomationPeer>();

        AutomationPeer rootPeer = ControlAutomationPeer.CreatePeerForElement(root);
        queue.Enqueue(rootPeer);
        visited.Add(rootPeer);

        while (queue.Count > 0)
        {
            AutomationPeer peer = queue.Dequeue();
            result.Add(ToPeerInfo(peer));

            IReadOnlyList<AutomationPeer>? children = peer.GetChildren();
            if (children is null)
            {
                continue;
            }

            foreach (AutomationPeer child in children)
            {
                if (child is not null && visited.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return result;
    }

    public static IReadOnlyList<AvaloniaPeerInfo> GetEditPeers(Control root)
        => GetAllPeers(root)
            .Where(p => p.ControlType == AutomationControlType.Edit)
            .ToArray();

    public static IReadOnlyList<AvaloniaPeerInfo> GetComboBoxPeers(Control root)
        => GetAllPeers(root)
            .Where(p => p.ControlType == AutomationControlType.ComboBox)
            .ToArray();

    public static AvaloniaPeerInfo? FindControlPeer(Control root, string automationId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrEmpty(automationId);

        foreach (AvaloniaPeerInfo peer in GetAllPeers(root))
        {
            if (string.Equals(peer.AutomationId, automationId, StringComparison.Ordinal))
            {
                return peer;
            }
        }

        return null;
    }

    public static AvaloniaPeerInfo? FindNumericUpDownEditPeer(NumericUpDown nud)
    {
        ArgumentNullException.ThrowIfNull(nud);

        TextBox? partTextBox = nud.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(tb => string.Equals(tb.Name, "PART_TextBox", StringComparison.Ordinal));

        if (partTextBox is not null)
        {
            return ToPeerInfo(ControlAutomationPeer.CreatePeerForElement(partTextBox));
        }

        foreach (AvaloniaPeerInfo peer in GetAllPeers(nud))
        {
            if (peer.ControlType == AutomationControlType.Edit)
            {
                return peer;
            }
        }

        return null;
    }

    public static IReadOnlyList<WinUiaNodeInfo> FindEditNodes(IntPtr hwnd)
        => FindNodesByControlType(hwnd, EditControlTypeId);

    public static IReadOnlyList<WinUiaNodeInfo> FindEditElements(IntPtr hwnd)
        => FindEditNodes(hwnd);

    public static IReadOnlyList<WinUiaNodeInfo> FindComboBoxNodes(IntPtr hwnd)
        => FindNodesByControlType(hwnd, ComboBoxControlTypeId);

    public static IReadOnlyList<WinUiaNodeInfo> FindComboBoxElements(IntPtr hwnd)
        => FindComboBoxNodes(hwnd);

    public static IReadOnlyList<WinUiaNodeInfo> FindNodesByControlType(IntPtr hwnd, int controlTypeId)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return [];
        }

        return Win32UiaInterop.FindNodesByControlType(hwnd, controlTypeId);
    }

    public static IReadOnlyList<WinUiaNodeInfo> FindAllNodes(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return [];
        }

        return Win32UiaInterop.FindAllNodes(hwnd);
    }

    public static WinUiaNodeInfo? TryFindByAutomationId(IntPtr hwnd, string automationId)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || string.IsNullOrEmpty(automationId))
        {
            return null;
        }

        return Win32UiaInterop.TryFindByAutomationId(hwnd, automationId);
    }

    public static string? GetTextByAutomationId(IntPtr hwnd, string automationId)
    {
        WinUiaNodeInfo? node = TryFindByAutomationId(hwnd, automationId);
        return node?.Name;
    }

    public static bool TryInvokeByAutomationId(IntPtr hwnd, string automationId)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || string.IsNullOrEmpty(automationId))
        {
            return false;
        }

        return Win32UiaInterop.TryInvokeByAutomationId(hwnd, automationId);
    }

    public static bool TrySetValueByAutomationId(IntPtr hwnd, string automationId, string value)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || string.IsNullOrEmpty(automationId))
        {
            return false;
        }

        return Win32UiaInterop.TrySetValueByAutomationId(hwnd, automationId, value);
    }

    public static Rect GetWindowRectDips(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return default;
        }

        return Win32UiaInterop.GetWindowRectDips(hwnd);
    }

    public static Rect GetPrimaryWorkingAreaDips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return default;
        }

        return Win32UiaInterop.GetPrimaryWorkingAreaDips();
    }

    public static Rect GetWindowWorkingAreaDips(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return default;
        }

        return Win32UiaInterop.GetWindowWorkingAreaDips(hwnd);
    }

    private static AvaloniaPeerInfo ToPeerInfo(AutomationPeer peer)
    {
        return new AvaloniaPeerInfo(
            ControlType: peer.GetAutomationControlType(),
            AutomationId: peer.GetAutomationId() ?? string.Empty,
            Name: peer.GetName() ?? string.Empty,
            ClassName: peer.GetClassName() ?? string.Empty,
            BoundingRectangle: peer.GetBoundingRectangle(),
            IsEnabled: peer.IsEnabled(),
            IsKeyboardFocusable: peer.IsKeyboardFocusable());
    }

    [SupportedOSPlatform("windows")]
    private static class Win32UiaInterop
    {
        private const int TreeScopeDescendants = 4;
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_AutomationIdPropertyId = 30011;
        private const int UIA_InvokePatternId = 10000;
        private const int UIA_ValuePatternId = 10002;
        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

        public static IReadOnlyList<WinUiaNodeInfo> FindNodesByControlType(IntPtr hwnd, int controlTypeId)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElementArray? array = null;
            try
            {
                uia = CreateAutomation();
                root = uia.ElementFromHandle(hwnd);
                if (root is null)
                {
                    return [];
                }

                condition = uia.CreatePropertyCondition(UIA_ControlTypePropertyId, controlTypeId);
                array = root.FindAll(TreeScopeDescendants, condition);
                return ReadElementArray(array);
            }
            finally
            {
                ReleaseCom(array);
                ReleaseCom(condition);
                ReleaseCom(root);
                ReleaseCom(uia);
            }
        }

        public static IReadOnlyList<WinUiaNodeInfo> FindAllNodes(IntPtr hwnd)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElementArray? array = null;
            try
            {
                uia = CreateAutomation();
                root = uia.ElementFromHandle(hwnd);
                if (root is null)
                {
                    return [];
                }

                condition = uia.CreateTrueCondition();
                array = root.FindAll(TreeScopeDescendants, condition);
                return ReadElementArray(array);
            }
            finally
            {
                ReleaseCom(array);
                ReleaseCom(condition);
                ReleaseCom(root);
                ReleaseCom(uia);
            }
        }

        public static WinUiaNodeInfo? TryFindByAutomationId(IntPtr hwnd, string automationId)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElement? element = null;
            try
            {
                uia = CreateAutomation();
                root = uia.ElementFromHandle(hwnd);
                if (root is null)
                {
                    return null;
                }

                condition = uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, automationId);
                element = root.FindFirst(TreeScopeDescendants, condition);
                return element is null ? null : ReadNodeInfo(element);
            }
            finally
            {
                ReleaseCom(element);
                ReleaseCom(condition);
                ReleaseCom(root);
                ReleaseCom(uia);
            }
        }

        public static bool TryInvokeByAutomationId(IntPtr hwnd, string automationId)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElement? element = null;
            object? patternObj = null;
            try
            {
                uia = CreateAutomation();
                root = uia.ElementFromHandle(hwnd);
                if (root is null)
                {
                    return false;
                }

                condition = uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, automationId);
                element = root.FindFirst(TreeScopeDescendants, condition);
                if (element is null || !element.CurrentIsEnabled)
                {
                    return false;
                }

                patternObj = element.GetCurrentPattern(UIA_InvokePatternId);
                if (patternObj is IUIAutomationInvokePattern invokePattern)
                {
                    invokePattern.Invoke();
                    return true;
                }

                return false;
            }
            finally
            {
                ReleaseCom(patternObj);
                ReleaseCom(element);
                ReleaseCom(condition);
                ReleaseCom(root);
                ReleaseCom(uia);
            }
        }

        public static bool TrySetValueByAutomationId(IntPtr hwnd, string automationId, string value)
        {
            IUIAutomation? uia = null;
            IUIAutomationElement? root = null;
            IUIAutomationCondition? condition = null;
            IUIAutomationElement? element = null;
            object? patternObj = null;
            try
            {
                uia = CreateAutomation();
                root = uia.ElementFromHandle(hwnd);
                if (root is null)
                {
                    return false;
                }

                condition = uia.CreatePropertyCondition(UIA_AutomationIdPropertyId, automationId);
                element = root.FindFirst(TreeScopeDescendants, condition);
                if (element is null || !element.CurrentIsEnabled)
                {
                    return false;
                }

                patternObj = element.GetCurrentPattern(UIA_ValuePatternId);
                if (patternObj is IUIAutomationValuePattern valuePattern)
                {
                    valuePattern.SetValue(value);
                    return true;
                }

                return false;
            }
            finally
            {
                ReleaseCom(patternObj);
                ReleaseCom(element);
                ReleaseCom(condition);
                ReleaseCom(root);
                ReleaseCom(uia);
            }
        }

        public static Rect GetWindowRectDips(IntPtr hwnd)
        {
            IntPtr previousDpiContext = TrySetPerMonitorV2DpiAwarenessContext();
            try
            {
                if (!GetWindowRect(hwnd, out RECT rect))
                {
                    return default;
                }

                double scale = GetScaleForWindow(hwnd);
                return new Rect(
                    rect.left / scale,
                    rect.top / scale,
                    Math.Max(0, rect.right - rect.left) / scale,
                    Math.Max(0, rect.bottom - rect.top) / scale);
            }
            finally
            {
                RestoreDpiAwarenessContext(previousDpiContext);
            }
        }

        public static Rect GetPrimaryWorkingAreaDips()
        {
            IntPtr previousDpiContext = TrySetPerMonitorV2DpiAwarenessContext();
            try
            {
                IntPtr monitor = MonitorFromPoint(new POINT(0, 0), MONITOR_DEFAULTTOPRIMARY);
                return GetMonitorWorkAreaDips(monitor, IntPtr.Zero);
            }
            finally
            {
                RestoreDpiAwarenessContext(previousDpiContext);
            }
        }

        public static Rect GetWindowWorkingAreaDips(IntPtr hwnd)
        {
            IntPtr previousDpiContext = TrySetPerMonitorV2DpiAwarenessContext();
            try
            {
                IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                return GetMonitorWorkAreaDips(monitor, hwnd);
            }
            finally
            {
                RestoreDpiAwarenessContext(previousDpiContext);
            }
        }

        private static IntPtr TrySetPerMonitorV2DpiAwarenessContext()
        {
            try
            {
                return SetThreadDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static void RestoreDpiAwarenessContext(IntPtr previousContext)
        {
            if (previousContext != IntPtr.Zero)
            {
                try
                {
                    SetThreadDpiAwarenessContext(previousContext);
                }
                catch
                {
                    // Best-effort restore when SetThreadDpiAwarenessContext is unavailable.
                }
            }
        }

        private static Rect GetMonitorWorkAreaDips(IntPtr monitor, IntPtr hwndFallback)
        {
            if (monitor == IntPtr.Zero)
            {
                return default;
            }

            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfoW(monitor, ref info))
            {
                return default;
            }

            double scale = GetScaleForMonitor(monitor, hwndFallback);
            RECT work = info.rcWork;
            return new Rect(
                work.left / scale,
                work.top / scale,
                Math.Max(0, work.right - work.left) / scale,
                Math.Max(0, work.bottom - work.top) / scale);
        }

        private static double GetScaleForWindow(IntPtr hwnd)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                return dpi > 0 ? dpi / 96.0 : 1.0;
            }
            catch
            {
                return 1.0;
            }
        }

        private static double GetScaleForMonitor(IntPtr monitor, IntPtr hwndFallback)
        {
            try
            {
                if (GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    return dpiX / 96.0;
                }
            }
            catch
            {
                // Fallback to window/desktop DPI if shcore is unavailable.
            }

            IntPtr targetHwnd = hwndFallback != IntPtr.Zero ? hwndFallback : GetDesktopWindow();
            return targetHwnd != IntPtr.Zero ? GetScaleForWindow(targetHwnd) : 1.0;
        }

        private static IUIAutomation CreateAutomation()
        {
            return (IUIAutomation)new CUIAutomationClass();
        }

        private static List<WinUiaNodeInfo> ReadElementArray(IUIAutomationElementArray? array)
        {
            if (array is null)
            {
                return [];
            }

            int length = array.Length;
            var result = new List<WinUiaNodeInfo>(length);
            for (int i = 0; i < length; i++)
            {
                IUIAutomationElement? elem = null;
                try
                {
                    elem = array.GetElement(i);
                    if (elem is not null)
                    {
                        result.Add(ReadNodeInfo(elem));
                    }
                }
                finally
                {
                    ReleaseCom(elem);
                }
            }

            return result;
        }

        private static WinUiaNodeInfo ReadNodeInfo(IUIAutomationElement element)
        {
            RECT bounds = element.CurrentBoundingRectangle;
            return new WinUiaNodeInfo(
                ControlTypeId: element.CurrentControlType,
                AutomationId: element.CurrentAutomationId ?? string.Empty,
                Name: element.CurrentName ?? string.Empty,
                ClassName: element.CurrentClassName ?? string.Empty,
                IsEnabled: element.CurrentIsEnabled,
                IsOffscreen: element.CurrentIsOffscreen,
                BoundingRectangle: new Rect(
                    bounds.left,
                    bounds.top,
                    Math.Max(0, bounds.right - bounds.left),
                    Math.Max(0, bounds.bottom - bounds.top)));
        }

        private static void ReleaseCom(object? comObj)
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                Marshal.ReleaseComObject(comObj);
            }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("shcore.dll", ExactSpelling = true)]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;

            public POINT(int x, int y)
            {
                this.x = x;
                this.y = y;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [ComImport]
        [Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
        [ClassInterface(ClassInterfaceType.None)]
        private class CUIAutomationClass
        {
        }

        [ComImport]
        [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2); // slot 3
            int CompareRuntimeIds([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId1, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId2); // slot 4
            IUIAutomationElement GetRootElement(); // slot 5
            IUIAutomationElement? ElementFromHandle(IntPtr hwnd); // slot 6
            IUIAutomationElement? ElementFromPoint(POINT pt); // slot 7
            IUIAutomationElement? GetFocusedElement(); // slot 8
            IUIAutomationElement GetRootElementBuildCache(IntPtr cacheRequest); // slot 9
            IUIAutomationElement? ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cacheRequest); // slot 10
            IUIAutomationElement? ElementFromPointBuildCache(POINT pt, IntPtr cacheRequest); // slot 11
            IUIAutomationElement? GetFocusedElementBuildCache(IntPtr cacheRequest); // slot 12
            IUIAutomationTreeWalker CreateTreeWalker(IUIAutomationCondition pCondition); // slot 13
            IUIAutomationTreeWalker ControlViewWalker
            {
                get;
            } // slot 14
            IUIAutomationTreeWalker ContentViewWalker
            {
                get;
            } // slot 15
            IUIAutomationTreeWalker RawViewWalker
            {
                get;
            } // slot 16
            IUIAutomationCondition RawViewCondition
            {
                get;
            } // slot 17
            IUIAutomationCondition ControlViewCondition
            {
                get;
            } // slot 18
            IUIAutomationCondition ContentViewCondition
            {
                get;
            } // slot 19
            IntPtr CreateCacheRequest(); // slot 20
            IUIAutomationCondition CreateTrueCondition(); // slot 21
            IUIAutomationCondition CreateFalseCondition(); // slot 22
            IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value); // slot 23
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus(); // slot 3
            [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
            int[] GetRuntimeId(); // slot 4
            IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition); // slot 5
            IUIAutomationElementArray? FindAll(int scope, IUIAutomationCondition condition); // slot 6
            IUIAutomationElement? FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest); // slot 7
            IUIAutomationElementArray? FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest); // slot 8
            IUIAutomationElement BuildUpdatedCache(IntPtr cacheRequest); // slot 9
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCurrentPropertyValue(int propertyId); // slot 10
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCurrentPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue); // slot 11
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCachedPropertyValue(int propertyId); // slot 12
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCachedPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue); // slot 13
            IntPtr GetCurrentPatternAs(int patternId, ref Guid riid); // slot 14
            IntPtr GetCachedPatternAs(int patternId, ref Guid riid); // slot 15
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPattern(int patternId); // slot 16
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCachedPattern(int patternId); // slot 17
            IUIAutomationElement? GetCachedParent(); // slot 18
            IUIAutomationElementArray? GetCachedChildren(); // slot 19
            int CurrentProcessId
            {
                get;
            } // slot 20
            int CurrentControlType
            {
                get;
            } // slot 21
            string CurrentLocalizedControlType
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 22
            string CurrentName
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 23
            string CurrentAcceleratorKey
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 24
            string CurrentAccessKey
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 25
            bool CurrentHasKeyboardFocus
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 26
            bool CurrentIsKeyboardFocusable
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 27
            bool CurrentIsEnabled
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 28
            string CurrentAutomationId
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 29
            string CurrentClassName
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 30
            string CurrentHelpText
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 31
            int CurrentCulture
            {
                get;
            } // slot 32
            bool CurrentIsControlElement
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 33
            bool CurrentIsContentElement
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 34
            bool CurrentIsPassword
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 35
            IntPtr CurrentNativeWindowHandle
            {
                get;
            } // slot 36
            string CurrentItemType
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 37
            bool CurrentIsOffscreen
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 38
            int CurrentOrientation
            {
                get;
            } // slot 39
            string CurrentFrameworkId
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 40
            bool CurrentIsRequiredForForm
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 41
            string CurrentItemStatus
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 42
            RECT CurrentBoundingRectangle
            {
                get;
            } // slot 43
        }

        [ComImport]
        [Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationCondition
        {
        }

        [ComImport]
        [Guid("14314595-B4BC-4055-95F2-58F2E42C9855")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElementArray
        {
            int Length
            {
                get;
            } // slot 3
            IUIAutomationElement? GetElement(int index); // slot 4
        }

        [ComImport]
        [Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTreeWalker
        {
            IUIAutomationElement? GetParentElement(IUIAutomationElement element); // slot 3
            IUIAutomationElement? GetFirstChildElement(IUIAutomationElement element); // slot 4
            IUIAutomationElement? GetLastChildElement(IUIAutomationElement element); // slot 5
            IUIAutomationElement? GetNextSiblingElement(IUIAutomationElement element); // slot 6
            IUIAutomationElement? GetPreviousSiblingElement(IUIAutomationElement element); // slot 7
            IUIAutomationElement? NormalizeElement(IUIAutomationElement element); // slot 8
        }

        [ComImport]
        [Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            void Invoke(); // slot 3
        }

        [ComImport]
        [Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationValuePattern
        {
            void SetValue([MarshalAs(UnmanagedType.BStr)] string val); // slot 3
            string CurrentValue
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            } // slot 4
            bool CurrentIsReadOnly
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 5
        }

        [ComImport]
        [Guid("A8EFA66A-0FDA-421A-9194-38021F3578EA")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationSelectionItemPattern
        {
            void Select(); // slot 3
            void AddToSelection(); // slot 4
            void RemoveFromSelection(); // slot 5
            bool CurrentIsSelected
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            } // slot 6
        }
    }
}
