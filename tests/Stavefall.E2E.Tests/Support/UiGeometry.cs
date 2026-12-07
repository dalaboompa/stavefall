namespace Stavefall.E2E.Tests.Support;

internal readonly record struct UiPoint(double X, double Y);

internal readonly record struct UiSize(double Width, double Height);

internal readonly record struct UiRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public UiRect Intersect(UiRect other)
    {
        double left = Math.Max(Left, other.Left);
        double top = Math.Max(Top, other.Top);
        double right = Math.Min(Right, other.Right);
        double bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top
            ? new UiRect(left, top, right - left, bottom - top)
            : default;
    }
}
