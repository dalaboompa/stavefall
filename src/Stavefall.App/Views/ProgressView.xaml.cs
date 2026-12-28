using System.IO;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Windows.Storage;

namespace Stavefall.App.Views;

/// <summary>Progress workspace displaying KPI summary cards, accuracy trend chart, and run history.</summary>
public sealed partial class ProgressView : UserControl
{
    private const double CompactBreakpointPx = 820.0;
    private ProgressViewModel? _boundVm;
    private bool _isCompactLayout;

    /// <summary>Initializes a new instance of <see cref="ProgressView"/>.</summary>
    public ProgressView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnViewSizeChanged;
        Unloaded += OnViewUnloaded;
    }

    /// <summary>Applies the active theme polarity and Windows contrast palette to the accuracy chart.</summary>
    public void ApplyTheme(bool isDark, ContrastColors? contrast)
    {
        ChartControl.IsDarkTheme = isDark;
        ChartControl.Contrast = contrast;
    }

    /// <summary>Releases cached offscreen chart bitmaps when hidden.</summary>
    public void ReleaseOffscreenCaches() => ChartControl.ReleaseCachedImages();

    /// <summary>Requests a fresh paint of the accuracy chart canvas.</summary>
    public void InvalidateChart() => ChartControl.InvalidateVisual();

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged -= OnChartDataChanged;
        }
        _boundVm = args.NewValue as ProgressViewModel;
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged += OnChartDataChanged;
            SyncChart(_boundVm);
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged -= OnChartDataChanged;
            _boundVm = null;
        }
    }

    private void OnChartDataChanged()
    {
        if (_boundVm is not null)
        {
            SyncChart(_boundVm);
        }
    }

    private void SyncChart(ProgressViewModel vm) => ChartControl.SetRuns(vm.ChronologicalRuns, vm.BestScoreValue);

    private async void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        if (((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        try
        {
            StorageFile? file = await ViewLayoutHelpers
                .CreateSavePicker(window, $"stavefall-history-{DateTime.Now:yyyyMMdd}", "CSV file", ".csv")
                .PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            int exported = await Task.Run(() =>
            {
                using var writer = new StreamWriter(file.Path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                return window.ViewModel.WriteHistoryCsv(writer);
            });
            ViewLayoutHelpers.ShowInfoBar(
                ExportInfoBar,
                InfoBarSeverity.Success,
                exported == 1 ? $"Exported 1 practice run to {file.Name}." : $"Exported {exported} practice runs to {file.Name}.");
        }
        catch (Exception ex)
        {
            ViewLayoutHelpers.ShowInfoBar(ExportInfoBar, InfoBarSeverity.Error, $"Could not export practice history CSV: {ex.Message}");
        }
    }

    private void OnExportInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args) => ExportInfoBar.Visibility = Visibility.Collapsed;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width > 1.0 && e.NewSize.Width < CompactBreakpointPx;
        if (compact == _isCompactLayout)
        {
            return;
        }
        _isCompactLayout = compact;

        ProgressHeaderRightCol.Width = compact ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(ProgressHeaderActions, compact ? 1 : 0);
        Grid.SetColumn(ProgressHeaderActions, compact ? 0 : 1);

        GridLength kpiTail = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        KpiCol3.Width = kpiTail;
        KpiCol4.Width = kpiTail;
        Grid.SetRow(KpiAverageCard, compact ? 1 : 0);
        Grid.SetColumn(KpiAverageCard, compact ? 0 : 3);
        Grid.SetRow(KpiBestComboCard, compact ? 1 : 0);
        Grid.SetColumn(KpiBestComboCard, compact ? 1 : 4);
    }
}
