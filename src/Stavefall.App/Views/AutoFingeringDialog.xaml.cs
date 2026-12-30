using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Stavefall.App.ViewModels;
using Stavefall.Core.Fingering;

namespace Stavefall.App.Views;

/// <summary>Native WinUI 3 <see cref="ContentDialog"/> for configuring and running PianoPlayer Auto Fingering asynchronously.</summary>
public sealed partial class AutoFingeringDialog : ContentDialog
{
    private const double CompactRadioBreakpointPx = 360.0;
    private const double CompactBarRangeBreakpointPx = 340.0;

    private CancellationTokenSource? _activeCts;
    private bool _isBarRangeStacked;
    private bool _hasScrollClearancePadding;

    /// <summary>Initializes a new instance of <see cref="AutoFingeringDialog"/>.</summary>
    public AutoFingeringDialog(AutoFingeringDialogViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        Opened += OnDialogOpened;
        Closed += OnDialogClosed;
    }

    /// <summary>Gets the strongly-typed view model driving this dialog.</summary>
    public AutoFingeringDialogViewModel ViewModel
    {
        get;
    }

    /// <summary>Gets a value indicating whether the user canceled an in-progress generation.</summary>
    public bool WasCanceled
    {
        get;
        private set;
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        UpdateResponsiveLayout(DialogContentPanel.ActualWidth);
        UpdateScrollPadding();
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        CancelRunningGeneration();
        Opened -= OnDialogOpened;
        Closed -= OnDialogClosed;
        PrimaryButtonClick -= OnPrimaryButtonClick;
        CloseButtonClick -= OnCloseButtonClick;
        Closing -= OnDialogClosing;
        DialogScrollViewer.SizeChanged -= OnDialogScrollViewerSizeChanged;
        DialogContentPanel.SizeChanged -= OnContentPanelSizeChanged;
        Bindings.StopTracking();
    }

    private void OnDialogScrollViewerSizeChanged(object sender, SizeChangedEventArgs e) => UpdateScrollPadding();

    private void OnContentPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
        UpdateScrollPadding();
    }

    private void UpdateScrollPadding()
    {
        bool needsClearance = DialogScrollViewer.ScrollableHeight > 0.5;
        if (needsClearance != _hasScrollClearancePadding)
        {
            _hasScrollClearancePadding = needsClearance;
            DialogContentPanel.Padding = needsClearance ? new Thickness(0, 4, 12, 0) : new Thickness(0, 4, 0, 0);
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (!double.IsFinite(width) || width <= 1.0)
        {
            return;
        }
        int rangeColumns = width < CompactRadioBreakpointPx ? 1 : 2;
        if (MeasureRangeRadioButtons.MaxColumns != rangeColumns)
        {
            MeasureRangeRadioButtons.MaxColumns = rangeColumns;
        }
        bool stackBarRange = width < CompactBarRangeBreakpointPx;
        if (stackBarRange != _isBarRangeStacked)
        {
            _isBarRangeStacked = stackBarRange;
            BarRangeGrid.ColumnSpacing = stackBarRange ? 0.0 : 12.0;
            RangeToCol.Width = stackBarRange ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetRow(RangeToPanel, stackBarRange ? 1 : 0);
            Grid.SetColumn(RangeToPanel, stackBarRange ? 0 : 1);
        }
    }

    private void CommitPendingNumberBoxEdits()
    {
        if (!ViewModel.IsBarRangeEnabled)
        {
            return;
        }
        if (TryParseNumberBoxText(RangeStartNumberBox, out double startBar))
        {
            double clamped = Math.Clamp(Math.Round(startBar), 1.0, ViewModel.MaxBarNumberDouble);
            RangeStartNumberBox.Value = clamped;
            ViewModel.StartBar = clamped;
        }
        if (TryParseNumberBoxText(RangeEndNumberBox, out double endBar))
        {
            double clamped = Math.Clamp(Math.Round(endBar), 1.0, ViewModel.MaxBarNumberDouble);
            RangeEndNumberBox.Value = clamped;
            ViewModel.EndBar = clamped;
        }
    }

    private static bool TryParseNumberBoxText(NumberBox box, out double parsed)
    {
        string raw = (FindVisualDescendant<TextBox>(box)?.Text ?? box.Text)?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            parsed = double.NaN;
            return false;
        }
        return double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out parsed)
            || double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out parsed);
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }
            if (FindVisualDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        CommitPendingNumberBoxEdits();
        ContentDialogButtonClickDeferral deferral = args.GetDeferral();
        WasCanceled = false;
        using var cts = new CancellationTokenSource();
        Volatile.Write(ref _activeCts, cts);
        try
        {
            AutoFingeringResult? result = await ViewModel.ExecuteAsync(cts.Token);
            if (result is null && !WasCanceled)
            {
                args.Cancel = true;
            }
        }
        catch (OperationCanceledException)
        {
            WasCanceled = true;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _activeCts, null, cts);
            deferral.Complete();
        }
    }

    private void OnCloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) => CancelRunningGeneration();

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (args.Result != ContentDialogResult.Primary)
        {
            CancelRunningGeneration();
        }
    }

    private void CancelRunningGeneration()
    {
        if (Volatile.Read(ref _activeCts) is not { } cts)
        {
            return;
        }
        WasCanceled = true;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
