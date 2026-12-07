using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Stavefall.App.Controls;

/// <summary>Lightweight horizontal wrapping panel for Fluent 2 toolbars, chip lists, and action groups.</summary>
public sealed partial class WrapPanel : Panel
{
    /// <summary>Identifies the <see cref="HorizontalSpacing"/> dependency property.</summary>
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(8.0, OnLayoutPropertyChanged));

    /// <summary>Identifies the <see cref="VerticalSpacing"/> dependency property.</summary>
    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(6.0, OnLayoutPropertyChanged));

    /// <summary>Gets or sets the horizontal gap between items on the same row.</summary>
    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    /// <summary>Gets or sets the vertical gap between wrapped rows.</summary>
    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    private const double LayoutEpsilon = 0.5;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double hSpace = Math.Max(0.0, HorizontalSpacing);
        double vSpace = Math.Max(0.0, VerticalSpacing);

        double lineWidth = 0.0;
        double lineHeight = 0.0;
        double totalWidth = 0.0;
        double totalHeight = 0.0;
        bool hasItemsOnLine = false;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }
            child.Measure(new Size(availableSize.Width, availableSize.Height));
            Size desired = child.DesiredSize;
            double nextWidth = hasItemsOnLine ? lineWidth + hSpace + desired.Width : desired.Width;

            if (hasItemsOnLine && nextWidth > maxWidth + LayoutEpsilon)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vSpace;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
                hasItemsOnLine = true;
            }
        }

        if (hasItemsOnLine)
        {
            totalWidth = Math.Max(totalWidth, lineWidth);
            totalHeight += lineHeight;
        }

        return new Size(Math.Min(Math.Ceiling(totalWidth), maxWidth), Math.Ceiling(totalHeight));
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = finalSize.Width;
        double hSpace = Math.Max(0.0, HorizontalSpacing);
        double vSpace = Math.Max(0.0, VerticalSpacing);

        var lineItems = new List<UIElement>(16);
        double y = 0.0;
        double lineWidth = 0.0;
        double lineHeight = 0.0;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }
            Size desired = child.DesiredSize;
            double nextWidth = lineItems.Count > 0 ? lineWidth + hSpace + desired.Width : desired.Width;

            if (lineItems.Count > 0 && nextWidth > maxWidth + LayoutEpsilon)
            {
                ArrangeRow(lineItems, y, lineHeight, hSpace);
                y += lineHeight + vSpace;
                lineItems.Clear();
                lineItems.Add(child);
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineItems.Add(child);
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        if (lineItems.Count > 0)
        {
            ArrangeRow(lineItems, y, lineHeight, hSpace);
            y += lineHeight;
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, y));
    }

    private static void ArrangeRow(List<UIElement> items, double y, double rowHeight, double hSpace)
    {
        double x = 0.0;
        for (int i = 0; i < items.Count; i++)
        {
            UIElement item = items[i];
            Size desired = item.DesiredSize;
            double itemY = y + Math.Max(0.0, (rowHeight - desired.Height) * 0.5);
            item.Arrange(new Rect(x, itemY, desired.Width, desired.Height));
            x += desired.Width + hSpace;
        }
    }
}
