using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Stavefall.E2E.Tests.Support;

internal readonly record struct WinUiaNodeInfo(
    int ControlTypeId,
    string AutomationId,
    string Name,
    string ClassName,
    bool IsEnabled,
    bool IsOffscreen,
    UiRect BoundingRectangle);

internal static class UiaAutomationProbe
{
    public const int ButtonControlTypeId = 50000;
    public const int CheckBoxControlTypeId = 50002;
    public const int ComboBoxControlTypeId = 50003;
    public const int EditControlTypeId = 50004;
    public const int ListItemControlTypeId = 50007;
    public const int TextControlTypeId = 50020;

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

    public static UiRect GetWindowRectDips(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return default;
        }

        return Win32UiaInterop.GetWindowRectDips(hwnd);
    }

    public static UiRect GetPrimaryWorkingAreaDips()
    {
        if (!OperatingSystem.IsWindows())
        {
            return default;
        }

        return Win32UiaInterop.GetPrimaryWorkingAreaDips();
    }

    public static UiRect GetWindowWorkingAreaDips(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return default;
        }

        return Win32UiaInterop.GetWindowWorkingAreaDips(hwnd);
    }

    public static IntPtr FindVisibleStavefallWindow(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        return Win32UiaInterop.FindVisibleStavefallWindow(processId);
    }

    [SupportedOSPlatform("windows")]
    private static class Win32UiaInterop
    {
        private const int TreeScopeDescendants = 4;
        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_AutomationIdPropertyId = 30011;
        private const int UIA_InvokePatternId = 10000;
        private const int UIA_ValuePatternId = 10002;
        private const int UIA_SelectionItemPatternId = 10010;
        private const int UIA_TogglePatternId = 10015;
        private const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private static readonly IntPtr DpiAwarenessContextPerMonitorAwareV2 = new(-4);

        public static IntPtr FindVisibleStavefallWindow(int processId)
        {
            IntPtr matched = IntPtr.Zero;
            _ = EnumWindows((hWnd, lParam) =>
            {
                _ = GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == (uint)processId && IsWindowVisible(hWnd))
                {
                    string title = GetWindowTitle(hWnd);
                    if (!string.IsNullOrWhiteSpace(title) &&
                        title.StartsWith("Stavefall", StringComparison.Ordinal) &&
                        !title.Contains(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        matched = hWnd;
                        return false;
                    }
                }

                return true;
            }, IntPtr.Zero);
            return matched;
        }

        private static string GetWindowTitle(IntPtr hwnd)
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0)
            {
                return string.Empty;
            }

            char[] buffer = new char[len + 1];
            int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
            return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
        }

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
            object? invokeObj = null;
            object? selectObj = null;
            object? toggleObj = null;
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

                invokeObj = element.GetCurrentPattern(UIA_InvokePatternId);
                if (invokeObj is IUIAutomationInvokePattern invokePattern)
                {
                    invokePattern.Invoke();
                    return true;
                }

                selectObj = element.GetCurrentPattern(UIA_SelectionItemPatternId);
                if (selectObj is IUIAutomationSelectionItemPattern selectPattern)
                {
                    selectPattern.Select();
                    return true;
                }

                toggleObj = element.GetCurrentPattern(UIA_TogglePatternId);
                if (toggleObj is IUIAutomationTogglePattern togglePattern)
                {
                    togglePattern.Toggle();
                    return true;
                }

                return false;
            }
            finally
            {
                ReleaseCom(toggleObj);
                ReleaseCom(selectObj);
                ReleaseCom(invokeObj);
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

        public static UiRect GetWindowRectDips(IntPtr hwnd)
        {
            IntPtr previousDpiContext = TrySetPerMonitorV2DpiAwarenessContext();
            try
            {
                if (!GetWindowRect(hwnd, out RECT rect))
                {
                    return default;
                }

                double scale = GetScaleForWindow(hwnd);
                return new UiRect(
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

        public static UiRect GetPrimaryWorkingAreaDips()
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

        public static UiRect GetWindowWorkingAreaDips(IntPtr hwnd)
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
                    // Best-effort restore.
                }
            }
        }

        private static UiRect GetMonitorWorkAreaDips(IntPtr monitor, IntPtr hwndFallback)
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
            return new UiRect(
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
                // Fallback below.
            }

            IntPtr targetHwnd = hwndFallback != IntPtr.Zero ? hwndFallback : GetDesktopWindow();
            return targetHwnd != IntPtr.Zero ? GetScaleForWindow(targetHwnd) : 1.0;
        }

        private static IUIAutomation CreateAutomation() => (IUIAutomation)new CUIAutomationClass();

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
                BoundingRectangle: new UiRect(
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

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);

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
        private struct POINT(int x, int y)
        {
            public int x = x;
            public int y = y;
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
            int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2);
            int CompareRuntimeIds([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId1, [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] runtimeId2);
            IUIAutomationElement GetRootElement();
            IUIAutomationElement? ElementFromHandle(IntPtr hwnd);
            IUIAutomationElement? ElementFromPoint(POINT pt);
            IUIAutomationElement? GetFocusedElement();
            IUIAutomationElement GetRootElementBuildCache(IntPtr cacheRequest);
            IUIAutomationElement? ElementFromHandleBuildCache(IntPtr hwnd, IntPtr cacheRequest);
            IUIAutomationElement? ElementFromPointBuildCache(POINT pt, IntPtr cacheRequest);
            IUIAutomationElement? GetFocusedElementBuildCache(IntPtr cacheRequest);
            IUIAutomationTreeWalker CreateTreeWalker(IUIAutomationCondition pCondition);
            IUIAutomationTreeWalker ControlViewWalker
            {
                get;
            }
            IUIAutomationTreeWalker ContentViewWalker
            {
                get;
            }
            IUIAutomationTreeWalker RawViewWalker
            {
                get;
            }
            IUIAutomationCondition RawViewCondition
            {
                get;
            }
            IUIAutomationCondition ControlViewCondition
            {
                get;
            }
            IUIAutomationCondition ContentViewCondition
            {
                get;
            }
            IntPtr CreateCacheRequest();
            IUIAutomationCondition CreateTrueCondition();
            IUIAutomationCondition CreateFalseCondition();
            IUIAutomationCondition CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value);
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void SetFocus();
            [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
            int[] GetRuntimeId();
            IUIAutomationElement? FindFirst(int scope, IUIAutomationCondition condition);
            IUIAutomationElementArray? FindAll(int scope, IUIAutomationCondition condition);
            IUIAutomationElement? FindFirstBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest);
            IUIAutomationElementArray? FindAllBuildCache(int scope, IUIAutomationCondition condition, IntPtr cacheRequest);
            IUIAutomationElement BuildUpdatedCache(IntPtr cacheRequest);
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCurrentPropertyValue(int propertyId);
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCurrentPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue);
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCachedPropertyValue(int propertyId);
            [return: MarshalAs(UnmanagedType.Struct)]
            object? GetCachedPropertyValueEx(int propertyId, [MarshalAs(UnmanagedType.Bool)] bool ignoreDefaultValue);
            IntPtr GetCurrentPatternAs(int patternId, ref Guid riid);
            IntPtr GetCachedPatternAs(int patternId, ref Guid riid);
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCurrentPattern(int patternId);
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object? GetCachedPattern(int patternId);
            IUIAutomationElement? GetCachedParent();
            IUIAutomationElementArray? GetCachedChildren();
            int CurrentProcessId
            {
                get;
            }
            int CurrentControlType
            {
                get;
            }
            string CurrentLocalizedControlType
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            string CurrentName
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            string CurrentAcceleratorKey
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            string CurrentAccessKey
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            bool CurrentHasKeyboardFocus
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            bool CurrentIsKeyboardFocusable
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            bool CurrentIsEnabled
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            string CurrentAutomationId
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            string CurrentClassName
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            string CurrentHelpText
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            int CurrentCulture
            {
                get;
            }
            bool CurrentIsControlElement
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            bool CurrentIsContentElement
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            bool CurrentIsPassword
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            IntPtr CurrentNativeWindowHandle
            {
                get;
            }
            string CurrentItemType
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            bool CurrentIsOffscreen
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            int CurrentOrientation
            {
                get;
            }
            string CurrentFrameworkId
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            bool CurrentIsRequiredForForm
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
            string CurrentItemStatus
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            RECT CurrentBoundingRectangle
            {
                get;
            }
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
            }
            IUIAutomationElement? GetElement(int index);
        }

        [ComImport]
        [Guid("4042C624-389C-4AFC-A630-9DF854A541FC")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTreeWalker
        {
            IUIAutomationElement? GetParentElement(IUIAutomationElement element);
            IUIAutomationElement? GetFirstChildElement(IUIAutomationElement element);
            IUIAutomationElement? GetLastChildElement(IUIAutomationElement element);
            IUIAutomationElement? GetNextSiblingElement(IUIAutomationElement element);
            IUIAutomationElement? GetPreviousSiblingElement(IUIAutomationElement element);
            IUIAutomationElement? NormalizeElement(IUIAutomationElement element);
        }

        [ComImport]
        [Guid("FB377FBE-8EA6-46D5-9C73-6499642D3059")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationInvokePattern
        {
            void Invoke();
        }

        [ComImport]
        [Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationValuePattern
        {
            void SetValue([MarshalAs(UnmanagedType.BStr)] string val);
            string CurrentValue
            {
                [return: MarshalAs(UnmanagedType.BStr)]
                get;
            }
            bool CurrentIsReadOnly
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
        }

        [ComImport]
        [Guid("A8EFA66A-0FDA-421A-9194-38021F3578EA")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationSelectionItemPattern
        {
            void Select();
            void AddToSelection();
            void RemoveFromSelection();
            bool CurrentIsSelected
            {
                [return: MarshalAs(UnmanagedType.Bool)]
                get;
            }
        }

        [ComImport]
        [Guid("94CF8058-9B8D-4AB9-8BFD-4CD0A33C8C70")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTogglePattern
        {
            void Toggle();
            int CurrentToggleState
            {
                get;
            }
        }
    }
}
