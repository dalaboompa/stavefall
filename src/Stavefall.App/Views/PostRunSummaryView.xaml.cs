using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Stavefall.App.Views;

/// <summary>Post-run accuracy, grade breakdown, and top mistake-bar modal overlay.</summary>
public sealed partial class PostRunSummaryView : UserControl
{
    private const double CompactGradeGridBreakpointPx = 560.0;
    private bool _isCompactGradeGrid;

    /// <summary>Initializes a new instance of <see cref="PostRunSummaryView"/>.</summary>
    public PostRunSummaryView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnViewSizeChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (SummaryDialogCard.Shadow is ThemeShadow shadow && !shadow.Receivers.Contains(SmokeBackdropGrid))
        {
            shadow.Receivers.Add(SmokeBackdropGrid);
        }
        UpdateGradeGridLayout(ActualWidth);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (SummaryDialogCard.Shadow is ThemeShadow shadow)
        {
            _ = shadow.Receivers.Remove(SmokeBackdropGrid);
        }
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateGradeGridLayout(e.NewSize.Width);

    private void UpdateGradeGridLayout(double width)
    {
        bool compact = width > 1.0 && width < CompactGradeGridBreakpointPx;
        if (compact == _isCompactGradeGrid)
        {
            return;
        }
        _isCompactGradeGrid = compact;

        GridLength tail = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        GradeCol2.Width = tail;
        GradeCol3.Width = tail;
        GradeCol4.Width = tail;

        Grid.SetRow(GradeOkTile, compact ? 1 : 0);
        Grid.SetColumn(GradeOkTile, compact ? 0 : 2);
        Grid.SetRow(GradeMissedTile, compact ? 1 : 0);
        Grid.SetColumn(GradeMissedTile, compact ? 1 : 3);
        Grid.SetRow(GradeWrongTile, compact ? 2 : 0);
        Grid.SetColumn(GradeWrongTile, compact ? 0 : 4);
    }
}
