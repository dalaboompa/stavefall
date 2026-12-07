using Stavefall.App.Controls;

namespace Stavefall.E2E.Tests.Support;

internal sealed class TouchUiProbe
{
    public static void TapWhiteKey(FallingNotesRenderer renderer, uint pointerId, int whiteKeyIndex, double width, double height, bool isTouchOrPen = true)
    {
        double keyboardHeight = renderer.IsKeyboardOnly ? Math.Max(1.0, height) : Math.Clamp(height * 0.22, 88.0, 140.0);
        double hitLineY = renderer.IsKeyboardOnly ? 0.0 : Math.Max(40.0, height - keyboardHeight);
        double whiteW = width / 52.0;
        double x = (whiteKeyIndex + 0.5) * whiteW;
        double y = hitLineY + keyboardHeight * 0.80;
        renderer.HandlePointerPressed(pointerId, x, y, width, height, isTouchOrPen, isPrimaryButtonPressed: !isTouchOrPen);
    }

    public static void MoveToWhiteKey(FallingNotesRenderer renderer, uint pointerId, int whiteKeyIndex, double width, double height)
    {
        double keyboardHeight = renderer.IsKeyboardOnly ? Math.Max(1.0, height) : Math.Clamp(height * 0.22, 88.0, 140.0);
        double hitLineY = renderer.IsKeyboardOnly ? 0.0 : Math.Max(40.0, height - keyboardHeight);
        double whiteW = width / 52.0;
        double x = (whiteKeyIndex + 0.5) * whiteW;
        double y = hitLineY + keyboardHeight * 0.80;
        renderer.HandlePointerMoved(pointerId, x, y, width, height);
    }

    public static void ReleaseKey(FallingNotesRenderer renderer, uint pointerId)
    {
        renderer.HandlePointerReleased(pointerId);
    }

    public static void DragTimelineSeek(TopTimelineRenderer renderer, uint pointerId, double startNormX, double endNormX, double width, bool isTouchOrPen = false)
    {
        double x0 = Math.Clamp(startNormX, 0.0, 1.0) * width;
        double x1 = Math.Clamp(endNormX, 0.0, 1.0) * width;
        renderer.HandlePointerPressed(pointerId, x0, 16.0, width, isTouchOrPen, isLeftPressed: !isTouchOrPen, isRightPressed: false, isShiftDown: false);
        renderer.HandlePointerMoved(pointerId, x1, 16.0, width, isTouchOrPen);
        renderer.HandlePointerReleased(pointerId, x1, width, isTouchOrPen);
    }

    public static void DragTimelineLoop(TopTimelineRenderer renderer, uint pointerId, double startNormX, double endNormX, double width, bool useRightButton = false)
    {
        double x0 = Math.Clamp(startNormX, 0.0, 1.0) * width;
        double x1 = Math.Clamp(endNormX, 0.0, 1.0) * width;
        renderer.HandlePointerPressed(pointerId, x0, 16.0, width, isTouchOrPen: false, isLeftPressed: !useRightButton, isRightPressed: useRightButton, isShiftDown: !useRightButton);
        renderer.HandlePointerMoved(pointerId, x1, 16.0, width, isTouchOrPen: false);
        renderer.HandlePointerReleased(pointerId, x1, width, isTouchOrPen: false);
    }

    public static void TouchHoldDragLoop(TopTimelineRenderer renderer, uint pointerId, double startNormX, double endNormX, double width)
    {
        double x0 = Math.Clamp(startNormX, 0.0, 1.0) * width;
        double x1 = Math.Clamp(endNormX, 0.0, 1.0) * width;
        renderer.HandlePointerPressed(pointerId, x0, 16.0, width, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false);
        renderer.HandleTouchHoldElapsed(width);
        renderer.HandlePointerMoved(pointerId, x1, 16.0, width, isTouchOrPen: true);
        renderer.HandlePointerReleased(pointerId, x1, width, isTouchOrPen: true);
    }
}
