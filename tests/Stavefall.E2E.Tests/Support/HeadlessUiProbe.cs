using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App.Controls;
using Stavefall.App.Views;
using Xunit;

namespace Stavefall.E2E.Tests.Support;

internal static class HeadlessUiProbe
{
    public static Rect GetControlRectInWindow(Control control, Window window)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(origin);
        return new Rect(origin!.Value, control.Bounds.Size);
    }

    /// <summary>Returns the part of <paramref name="control"/> inside every ancestor ScrollViewer's viewport, or null if none is.</summary>
    public static Rect? GetVisibleRectInWindow(Control control, Window window)
    {
        Rect rect = GetControlRectInWindow(control, window);
        foreach (ScrollContentPresenter presenter in control.GetVisualAncestors().OfType<ScrollContentPresenter>())
        {
            rect = rect.Intersect(GetControlRectInWindow(presenter, window));
            if (rect.Width <= 0.5 || rect.Height <= 0.5)
            {
                return null;
            }
        }

        return rect;
    }

    public static void AssertNoOverlapOrClipping(
        Window window,
        IReadOnlyList<Control> controls,
        double windowWidth,
        double windowHeight)
    {
        var rects = new List<(string Name, Rect Bounds)>();
        foreach (Control control in controls)
        {
            if (!control.IsVisible)
            {
                continue;
            }

            Rect rect = GetControlRectInWindow(control, window);
            string label = string.IsNullOrWhiteSpace(control.Name) ? control.GetType().Name : control.Name!;
            Assert.True(rect.Width > 0 && rect.Height > 0, $"{label} had zero bounds at {windowWidth}x{windowHeight}.");

            // A control scrolled out of a ScrollViewer is reachable by scrolling and is not drawn over anything; a control
            // partly scrolled out only occupies its visible part.
            if (GetVisibleRectInWindow(control, window) is not Rect visible)
            {
                continue;
            }

            rect = visible;
            Assert.True(
                rect.Left >= -0.5 && rect.Right <= windowWidth + 0.5 &&
                rect.Top >= -0.5 && rect.Bottom <= windowHeight + 0.5,
                $"{label} clipped outside {windowWidth}x{windowHeight}: {rect}.");
            rects.Add((label, rect));
        }

        for (int i = 0; i < rects.Count; i++)
        {
            for (int j = i + 1; j < rects.Count; j++)
            {
                Rect overlap = rects[i].Bounds.Intersect(rects[j].Bounds);
                Assert.False(
                    overlap.Width > 0.5 && overlap.Height > 0.5,
                    $"Controls {rects[i].Name} ({rects[i].Bounds}) and {rects[j].Name} ({rects[j].Bounds}) overlapped by {overlap} at {windowWidth}x{windowHeight}.");
            }
        }
    }

    public static void AssertControlBoundsFitWindow(
        Window window,
        string containerName,
        IReadOnlyList<string> controlNames,
        double windowWidth,
        double windowHeight)
    {
        Control? container = window.FindControl<Control>(containerName);
        Assert.NotNull(container);

        var nonCardControls = new List<Control>();
        foreach (string name in controlNames)
        {
            Control? control = container!.FindControl<Control>(name);
            Assert.NotNull(control);
            if (!control!.IsVisible)
            {
                continue;
            }

            Rect rect = GetControlRectInWindow(control, window);
            Assert.True(rect.Width > 0 && rect.Height > 0, $"{containerName}.{name} had zero bounds at {windowWidth}x{windowHeight}.");
            Assert.True(
                rect.Left >= -0.5 && rect.Right <= windowWidth + 0.5 &&
                rect.Top >= -0.5 && rect.Bottom <= windowHeight + 0.5,
                $"{containerName}.{name} clipped outside {windowWidth}x{windowHeight}: {rect}.");

            if (!name.EndsWith("Card", StringComparison.Ordinal))
            {
                nonCardControls.Add(control);
            }
        }

        AssertNoOverlapOrClipping(window, nonCardControls, windowWidth, windowHeight);
    }

    public static void AssertTextNotClipped(TextBlock textBlock, double tolerance = 1.0)
    {
        Assert.True(textBlock.Bounds.Width > 0, $"TextBlock '{textBlock.Name ?? textBlock.Text}' had zero width.");
        Assert.True(
            textBlock.TextLayout.WidthIncludingTrailingWhitespace <= textBlock.Bounds.Width + tolerance,
            $"TextBlock '{textBlock.Text}' overflowed horizontally ({textBlock.TextLayout.WidthIncludingTrailingWhitespace:F1} > {textBlock.Bounds.Width:F1}).");
        Assert.True(
            textBlock.TextLayout.Height <= textBlock.Bounds.Height + tolerance,
            $"TextBlock '{textBlock.Text}' clipped vertically ({textBlock.TextLayout.Height:F1} > {textBlock.Bounds.Height:F1}).");
    }

    public static int GetWhiteKeyIndexForPitch(int midiPitch)
    {
        int whiteIndex = 0;
        for (int p = FallingNotesControl.MinPianoPitch; p <= FallingNotesControl.MaxPianoPitch; p++)
        {
            int pc = p % 12;
            bool isBlack = pc is 1 or 3 or 6 or 8 or 10;
            if (p == midiPitch)
            {
                return isBlack ? -1 : whiteIndex;
            }

            if (!isBlack)
            {
                whiteIndex++;
            }
        }

        return -1;
    }

    public static Rect GetWhiteKeyRect(FallingNotesControl fallingNotesCanvas, Window window, int whiteKeyIndex)
    {
        Rect canvasRect = GetControlRectInWindow(fallingNotesCanvas, window);
        double width = canvasRect.Width;
        double height = canvasRect.Height;
        double keyboardHeight = fallingNotesCanvas.IsKeyboardOnly
            ? Math.Max(1.0, height)
            : Math.Clamp(height * 0.22, 88.0, 140.0);
        double hitLineY = fallingNotesCanvas.IsKeyboardOnly
            ? 0.0
            : Math.Max(40.0, height - keyboardHeight);
        double whiteW = width / 52.0;

        // Sample the lower 30% of the key (below black keys so neighboring black keys never overlap).
        double topY = canvasRect.Y + hitLineY + keyboardHeight * 0.68;
        double rectHeight = Math.Max(4.0, keyboardHeight * 0.28);
        double x = canvasRect.X + whiteKeyIndex * whiteW + 1.0;
        double rectWidth = Math.Max(2.0, whiteW - 2.0);
        return new Rect(x, topY, rectWidth, rectHeight);
    }

    public static Rect GetUpperFallingAreaRect(FallingNotesControl fallingNotesCanvas, Window window)
    {
        Rect canvasRect = GetControlRectInWindow(fallingNotesCanvas, window);
        double height = canvasRect.Height;
        double keyboardHeight = fallingNotesCanvas.IsKeyboardOnly
            ? Math.Max(1.0, height)
            : Math.Clamp(height * 0.22, 88.0, 140.0);
        double hitLineY = fallingNotesCanvas.IsKeyboardOnly
            ? 0.0
            : Math.Max(40.0, height - keyboardHeight);

        return new Rect(
            canvasRect.X + 2.0,
            canvasRect.Y + 2.0,
            Math.Max(4.0, canvasRect.Width - 4.0),
            Math.Max(4.0, hitLineY - 6.0));
    }

    public static WriteableBitmap CaptureFrame(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        window.FindControl<PracticeView>("PracticeWorkspace")?.InvalidateSkiaFrames();
        window.FindControl<ProgressView>("ProgressWorkspace")?.InvalidateChart();
        Dispatcher.UIThread.RunJobs();
        using (WriteableBitmap? flush = window.CaptureRenderedFrame())
        {
            // First tick flushes pending Avalonia layout/RequestAnimationFrame Skia invalidations.
        }
        window.FindControl<PracticeView>("PracticeWorkspace")?.InvalidateSkiaFrames();
        window.FindControl<ProgressView>("ProgressWorkspace")?.InvalidateChart();
        Dispatcher.UIThread.RunJobs();
        WriteableBitmap? bitmap = window.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        return bitmap!;
    }

    public static bool HasNonUniformPixels(WriteableBitmap bitmap, Rect? region = null)
    {
        using ILockedFramebuffer fb = bitmap.Lock();
        int width = fb.Size.Width;
        int height = fb.Size.Height;
        byte[] buffer = new byte[fb.RowBytes * height];
        Marshal.Copy(fb.Address, buffer, 0, buffer.Length);

        int xStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.X), 0, width);
        int yStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Y), 0, height);
        int xEnd = region is null ? width : Math.Clamp((int)Math.Floor(region.Value.Right), 0, width);
        int yEnd = region is null ? height : Math.Clamp((int)Math.Floor(region.Value.Bottom), 0, height);

        if (xEnd <= xStart || yEnd <= yStart)
        {
            return false;
        }

        uint first = BitConverter.ToUInt32(buffer, yStart * fb.RowBytes + xStart * 4);
        for (int y = yStart; y < yEnd; y++)
        {
            int rowOffset = y * fb.RowBytes;
            for (int x = xStart; x < xEnd; x++)
            {
                if (BitConverter.ToUInt32(buffer, rowOffset + x * 4) != first)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static int CountDifferingPixels(WriteableBitmap a, WriteableBitmap b, Rect? region = null)
    {
        using ILockedFramebuffer fbA = a.Lock();
        using ILockedFramebuffer fbB = b.Lock();

        int width = Math.Min(fbA.Size.Width, fbB.Size.Width);
        int height = Math.Min(fbA.Size.Height, fbB.Size.Height);

        int xStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.X), 0, width);
        int yStart = region is null ? 0 : Math.Clamp((int)Math.Ceiling(region.Value.Y), 0, height);
        int xEnd = region is null ? width : Math.Clamp((int)Math.Floor(region.Value.Right), 0, width);
        int yEnd = region is null ? height : Math.Clamp((int)Math.Floor(region.Value.Bottom), 0, height);

        if (xEnd <= xStart || yEnd <= yStart)
        {
            return 0;
        }

        byte[] bufA = new byte[fbA.RowBytes * fbA.Size.Height];
        byte[] bufB = new byte[fbB.RowBytes * fbB.Size.Height];
        Marshal.Copy(fbA.Address, bufA, 0, bufA.Length);
        Marshal.Copy(fbB.Address, bufB, 0, bufB.Length);

        int diff = 0;
        for (int y = yStart; y < yEnd; y++)
        {
            int rowOffsetA = y * fbA.RowBytes;
            int rowOffsetB = y * fbB.RowBytes;
            for (int x = xStart; x < xEnd; x++)
            {
                if (BitConverter.ToUInt32(bufA, rowOffsetA + x * 4) !=
                    BitConverter.ToUInt32(bufB, rowOffsetB + x * 4))
                {
                    diff++;
                }
            }
        }

        return diff;
    }

    public static void PressKey(
        Window window,
        Key key,
        RawInputModifiers modifiers = RawInputModifiers.None,
        PhysicalKey physicalKey = PhysicalKey.None,
        string? keySymbol = null)
    {
        window.KeyPress(key, modifiers, physicalKey, keySymbol);
        Dispatcher.UIThread.RunJobs();
    }

    public static void ReleaseKey(
        Window window,
        Key key,
        RawInputModifiers modifiers = RawInputModifiers.None,
        PhysicalKey physicalKey = PhysicalKey.None,
        string? keySymbol = null)
    {
        window.KeyRelease(key, modifiers, physicalKey, keySymbol);
        Dispatcher.UIThread.RunJobs();
    }

    public static void PressAndReleaseKey(
        Window window,
        Key key,
        RawInputModifiers modifiers = RawInputModifiers.None,
        PhysicalKey physicalKey = PhysicalKey.None,
        string? keySymbol = null)
    {
        window.KeyPress(key, modifiers, physicalKey, keySymbol);
        window.KeyRelease(key, modifiers, physicalKey, keySymbol);
        Dispatcher.UIThread.RunJobs();
    }

    public static void DragTimelineSeek(
        Window window,
        TopTimelineControl timeline,
        double startNormX,
        double endNormX)
    {
        Rect rect = GetControlRectInWindow(timeline, window);
        double y = rect.Y + rect.Height * 0.5;
        var startPt = new Point(rect.X + rect.Width * startNormX, y);
        var endPt = new Point(rect.X + rect.Width * endNormX, y);

        window.MouseDown(startPt, MouseButton.Left);
        window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
        window.MouseUp(endPt, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    public static void ClickTimelineSeek(Window window, TopTimelineControl timeline, double normalizedX)
        => DragTimelineSeek(window, timeline, normalizedX, normalizedX);

    public static void DragTimelineLoop(
        Window window,
        TopTimelineControl timeline,
        double startNormX,
        double endNormX,
        bool useRightButton = false)
    {
        Rect rect = GetControlRectInWindow(timeline, window);
        double y = rect.Y + rect.Height * 0.5;
        var startPt = new Point(rect.X + rect.Width * startNormX, y);
        var endPt = new Point(rect.X + rect.Width * endNormX, y);

        MouseButton button = useRightButton ? MouseButton.Right : MouseButton.Left;
        RawInputModifiers modifiers = useRightButton ? RawInputModifiers.None : RawInputModifiers.Shift;
        RawInputModifiers moveModifiers = modifiers | (useRightButton ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton);

        window.MouseDown(startPt, button, modifiers);
        window.MouseMove(endPt, moveModifiers);
        window.MouseUp(endPt, button, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    public static async Task DropFilesAsync(Window window, Control targetControl, params string[] filePaths)
    {
        var dataTransfer = new DataTransfer();
        foreach (string filePath in filePaths)
        {
            IStorageFile? storageFile = await window.StorageProvider.TryGetFileFromPathAsync(filePath);
            Assert.NotNull(storageFile);
            dataTransfer.Add(DataTransferItem.CreateFile(storageFile!));
        }

        Rect targetRect = GetControlRectInWindow(targetControl, window);
        var dropPoint = new Point(targetRect.X + targetRect.Width * 0.5, targetRect.Y + targetRect.Height * 0.5);

        window.DragDrop(dropPoint, RawDragEventType.DragEnter, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
        window.DragDrop(dropPoint, RawDragEventType.DragOver, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
        window.DragDrop(dropPoint, RawDragEventType.Drop, dataTransfer, DragDropEffects.Copy, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
