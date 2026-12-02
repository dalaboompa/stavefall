using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HandsFree.E2E.Tests.Support;

internal readonly record struct TouchTargetMetrics(
    string Name,
    string ControlType,
    Rect VisualBoundsInWindow,
    Rect EffectiveHitBoundsInWindow,
    bool MeetsMin40x40,
    bool MeetsMin44x44);

internal sealed class TouchUiProbe : IDisposable
{
    private static readonly Type TouchDeviceType = typeof(TouchDevice);

    private static readonly ConstructorInfo TouchDeviceCtor =
        TouchDeviceType.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            Type.EmptyTypes,
            null)
        ?? throw new MissingMethodException(nameof(TouchDevice), ".ctor()");

    private static readonly ConstructorInfo RawTouchCtor =
        typeof(RawTouchEventArgs).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            [
                typeof(IInputDevice),
                typeof(ulong),
                typeof(IInputRoot),
                typeof(RawPointerEventType),
                typeof(Point),
                typeof(RawInputModifiers),
                typeof(long)
            ],
            null)
        ?? throw new MissingMethodException(nameof(RawTouchEventArgs), ".ctor(...)");

    private static readonly ConcurrentDictionary<Type, PropertyInfo> InputPropertyCache = new();

    private readonly object _touchDevice;
    private ulong _timestamp = 100;
    private long _nextPointerId = 1;
    private bool _disposed;

    public TouchUiProbe()
    {
        _touchDevice = TouchDeviceCtor.Invoke(null);
    }

    public long AllocatePointerId() => _nextPointerId++;

    public void TouchBegin(
        Window window,
        Point windowPoint,
        long pointerId = 1,
        RawInputModifiers modifiers = RawInputModifiers.None)
        => DispatchRawTouch(window, RawPointerEventType.TouchBegin, windowPoint, pointerId, modifiers);

    public void TouchUpdate(
        Window window,
        Point windowPoint,
        long pointerId = 1,
        RawInputModifiers modifiers = RawInputModifiers.None)
        => DispatchRawTouch(window, RawPointerEventType.TouchUpdate, windowPoint, pointerId, modifiers);

    public void TouchEnd(
        Window window,
        Point windowPoint,
        long pointerId = 1,
        RawInputModifiers modifiers = RawInputModifiers.None)
        => DispatchRawTouch(window, RawPointerEventType.TouchEnd, windowPoint, pointerId, modifiers);

    public void TouchCancel(
        Window window,
        Point windowPoint,
        long pointerId = 1,
        RawInputModifiers modifiers = RawInputModifiers.None)
        => DispatchRawTouch(window, RawPointerEventType.TouchCancel, windowPoint, pointerId, modifiers);

    public void TapAt(Window window, Point windowPoint, int holdMs = 0)
    {
        ArgumentNullException.ThrowIfNull(window);

        long id = AllocatePointerId();
        TouchBegin(window, windowPoint, id);
        if (holdMs > 0)
        {
            Thread.Sleep(holdMs);
        }

        TouchEnd(window, windowPoint, id);
        Dispatcher.UIThread.RunJobs();
    }

    public void TapControl(Window window, Control control, Point? normalizedOffset = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(control);

        Point pt = ToWindowPoint(window, control, normalizedOffset ?? new Point(0.5, 0.5));
        TapAt(window, pt);
    }

    public void DragControl(
        Window window,
        Control control,
        Point normalizedStart,
        Point normalizedEnd,
        int steps = 8)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);

        Point p0 = ToWindowPoint(window, control, normalizedStart);
        Point p1 = ToWindowPoint(window, control, normalizedEnd);
        long id = AllocatePointerId();

        TouchBegin(window, p0, id);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            var pt = new Point(
                p0.X + (p1.X - p0.X) * t,
                p0.Y + (p1.Y - p0.Y) * t);
            TouchUpdate(window, pt, id);
        }

        TouchEnd(window, p1, id);
        Dispatcher.UIThread.RunJobs();
    }

    public void SwipeControl(Window window, Control control, Vector normalizedDelta, int steps = 6)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(control);

        var start = new Point(
            Math.Clamp(0.5 - normalizedDelta.X * 0.5, 0.0, 1.0),
            Math.Clamp(0.5 - normalizedDelta.Y * 0.5, 0.0, 1.0));
        var end = new Point(
            Math.Clamp(0.5 + normalizedDelta.X * 0.5, 0.0, 1.0),
            Math.Clamp(0.5 + normalizedDelta.Y * 0.5, 0.0, 1.0));
        DragControl(window, control, start, end, steps);
    }

    public void PinchControl(
        Window window,
        Control control,
        double startHalfSpanPx = 24.0,
        double endHalfSpanPx = 72.0,
        int steps = 6)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentOutOfRangeException.ThrowIfLessThan(steps, 1);

        Point center = ToWindowPoint(window, control, new Point(0.5, 0.5));
        long id1 = AllocatePointerId();
        long id2 = AllocatePointerId();

        TouchBegin(window, new Point(center.X - startHalfSpanPx, center.Y), id1);
        TouchBegin(window, new Point(center.X + startHalfSpanPx, center.Y), id2);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            double span = startHalfSpanPx + (endHalfSpanPx - startHalfSpanPx) * t;
            TouchUpdate(window, new Point(center.X - span, center.Y), id1);
            TouchUpdate(window, new Point(center.X + span, center.Y), id2);
        }

        TouchEnd(window, new Point(center.X - endHalfSpanPx, center.Y), id1);
        TouchEnd(window, new Point(center.X + endHalfSpanPx, center.Y), id2);
        Dispatcher.UIThread.RunJobs();
    }

    public static Point ToWindowPoint(Window window, Control control, Point normalized)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(control);

        Rect rect = TryGetControlRectInWindow(control, window)
            ?? throw new InvalidOperationException(
                $"Control '{control.Name ?? control.GetType().Name}' is not attached to the window visual tree.");

        return new Point(
            rect.X + rect.Width * Math.Clamp(normalized.X, 0.0, 1.0),
            rect.Y + rect.Height * Math.Clamp(normalized.Y, 0.0, 1.0));
    }

    public static TouchTargetMetrics MeasureTouchTarget(Control control, Window window)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(window);

        Rect visualRect = TryGetControlRectInWindow(control, window) ?? default;
        Rect effectiveRect = visualRect;
        string name = string.IsNullOrWhiteSpace(control.Name) ? control.GetType().Name : control.Name!;

        return new TouchTargetMetrics(
            Name: name,
            ControlType: control.GetType().Name,
            VisualBoundsInWindow: visualRect,
            EffectiveHitBoundsInWindow: effectiveRect,
            MeetsMin40x40: effectiveRect.Width >= 39.5 && effectiveRect.Height >= 39.5,
            MeetsMin44x44: effectiveRect.Width >= 43.5 && effectiveRect.Height >= 43.5);
    }

    public static IReadOnlyList<TouchTargetMetrics> CollectInteractiveTargets(Control root, Window window)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(window);

        var results = new List<TouchTargetMetrics>();
        foreach (Control control in root.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible || !control.IsEffectivelyEnabled)
            {
                continue;
            }

            if (control is Button or ComboBox or TextBox or NumericUpDown or CheckBox or Slider)
            {
                if (TryGetControlRectInWindow(control, window) is not null)
                {
                    results.Add(MeasureTouchTarget(control, window));
                }
            }
        }

        return results;
    }

    private static Rect? TryGetControlRectInWindow(Control control, Window window)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), window);
        return origin.HasValue ? new Rect(origin.Value, control.Bounds.Size) : null;
    }

    private void DispatchRawTouch(
        Window window,
        RawPointerEventType type,
        Point windowPoint,
        long pointerId,
        RawInputModifiers modifiers)
    {
        ArgumentNullException.ThrowIfNull(window);
        ObjectDisposedException.ThrowIf(_disposed, this);

        object impl = window.PlatformImpl
            ?? throw new InvalidOperationException("Window.PlatformImpl is null; call window.Show() first.");

        PropertyInfo inputProp = InputPropertyCache.GetOrAdd(
            impl.GetType(),
            static t => t.GetProperty("Input", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException(t.FullName, "Input"));

        if (inputProp.GetValue(impl) is not Action<RawInputEventArgs> inputHandler)
        {
            throw new InvalidOperationException("Window PlatformImpl.Input handler is not attached.");
        }

        _timestamp += 10;
        var args = (RawInputEventArgs)RawTouchCtor.Invoke(
            [_touchDevice, _timestamp, (IInputRoot)window, type, windowPoint, modifiers, pointerId]);
        inputHandler(args);
        Dispatcher.UIThread.RunJobs();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            (_touchDevice as IDisposable)?.Dispose();
        }
    }
}
