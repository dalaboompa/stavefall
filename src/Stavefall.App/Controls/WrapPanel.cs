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

    private const double LayoutRoundingEpsilon = 0.75;
    private readonly List<UIElement> _rowScratch = new(16);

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

    private static double CleanSpacing(double value) => double.IsFinite(value) && value > 0.0 ? value : 0.0;

    private static double CleanMaxWidth(double value) => double.IsNaN(value) || double.IsInfinity(value) ? double.MaxValue : Math.Max(0.0, value);

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = CleanMaxWidth(availableSize.Width);
        double hSpace = CleanSpacing(HorizontalSpacing), vSpace = CleanSpacing(VerticalSpacing);
        double lineWidth = 0.0, lineHeight = 0.0, totalWidth = 0.0, totalHeight = 0.0;
        bool hasItems = false;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }
            child.Measure(new Size(maxWidth, double.IsNaN(availableSize.Height) ? double.PositiveInfinity : availableSize.Height));
            Size desired = child.DesiredSize;
            double nextWidth = hasItems ? lineWidth + hSpace + desired.Width : desired.Width;

            if (hasItems && nextWidth - maxWidth > LayoutRoundingEpsilon)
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
                hasItems = true;
            }
        }

        if (hasItems)
        {
            totalWidth = Math.Max(totalWidth, lineWidth);
            totalHeight += lineHeight;
        }

        return new Size(Math.Min(Math.Ceiling(totalWidth), maxWidth), Math.Ceiling(totalHeight));
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = CleanMaxWidth(finalSize.Width);
        double containerWidth = double.IsFinite(finalSize.Width) ? Math.Max(0.0, finalSize.Width) : 0.0;
        double hSpace = CleanSpacing(HorizontalSpacing), vSpace = CleanSpacing(VerticalSpacing);
        double y = 0.0, lineWidth = 0.0, lineHeight = 0.0;

        _rowScratch.Clear();
        try
        {
            foreach (UIElement child in Children)
            {
                if (child.Visibility == Visibility.Collapsed)
                {
                    continue;
                }
                Size desired = child.DesiredSize;
                double nextWidth = _rowScratch.Count > 0 ? lineWidth + hSpace + desired.Width : desired.Width;

                if (_rowScratch.Count > 0 && nextWidth - maxWidth > LayoutRoundingEpsilon)
                {
                    ArrangeRow(y, lineWidth, lineHeight, containerWidth, hSpace);
                    y += lineHeight + vSpace;
                    _rowScratch.Clear();
                    _rowScratch.Add(child);
                    lineWidth = desired.Width;
                    lineHeight = desired.Height;
                }
                else
                {
                    _rowScratch.Add(child);
                    lineWidth = nextWidth;
                    lineHeight = Math.Max(lineHeight, desired.Height);
                }
            }

            if (_rowScratch.Count > 0)
            {
                ArrangeRow(y, lineWidth, lineHeight, containerWidth, hSpace);
                y += lineHeight;
            }
        }
        finally
        {
            _rowScratch.Clear();
        }

        double finalH = double.IsFinite(finalSize.Height) ? Math.Max(finalSize.Height, y) : y;
        return new Size(containerWidth, finalH);
    }

    private void ArrangeRow(double y, double rowWidth, double rowHeight, double containerWidth, double hSpace)
    {
        double x = HorizontalAlignment switch
        {
            HorizontalAlignment.Right => Math.Max(0.0, containerWidth - rowWidth),
            HorizontalAlignment.Center => Math.Max(0.0, (containerWidth - rowWidth) * 0.5),
            _ => 0.0
        };

        for (int i = 0; i < _rowScratch.Count; i++)
        {
            UIElement item = _rowScratch[i];
            Size desired = item.DesiredSize;
            item.Arrange(new Rect(x, y + Math.Max(0.0, (rowHeight - desired.Height) * 0.5), desired.Width, desired.Height));
            x += desired.Width + hSpace;
        }
    }
}
