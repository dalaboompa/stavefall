using System.IO;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;

namespace Stavefall.App.Views;

/// <summary>Progress workspace displaying KPI summary cards, accuracy trend chart, mistake hotspots, and virtualized run history.</summary>
public sealed partial class ProgressView : UserControl
{
    private const double HeaderCompactBreakpointPx = 1040.0;
    private const double CompactBreakpointPx = 820.0;
    private const double NarrowBreakpointPx = 640.0;
    private ProgressViewModel? _boundVm;
    private int _layoutTier = -1;
    private bool? _isHeaderCompact;
    private bool _isExporting, _skiaDisposed;

    /// <summary>Initializes a new instance of <see cref="ProgressView"/>.</summary>
    public ProgressView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnViewLoaded;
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
    public void ReleaseOffscreenCaches()
    {
        if (!_skiaDisposed)
        {
            ChartControl.ReleaseCachedImages();
        }
    }

    /// <summary>Requests a fresh paint of the accuracy chart canvas.</summary>
    public void InvalidateChart()
    {
        if (!_skiaDisposed)
        {
            ChartControl.InvalidateVisual();
        }
    }

    /// <summary>Deterministically disposes the child Skia accuracy chart control on window shutdown.</summary>
    public void DisposeSkiaControls()
    {
        if (_skiaDisposed)
        {
            return;
        }
        _skiaDisposed = true;
        ChartControl.Dispose();
    }

    private void AttachViewModel(ProgressViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged -= OnChartDataChanged;
        }
        _boundVm = vm;
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged += OnChartDataChanged;
            SyncChart(_boundVm);
        }
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e) => AttachViewModel(DataContext as ProgressViewModel);

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        AttachViewModel(args.NewValue as ProgressViewModel);

    private void OnViewUnloaded(object sender, RoutedEventArgs e) => AttachViewModel(null);

    private void OnChartDataChanged()
    {
        if (_boundVm is not null)
        {
            SyncChart(_boundVm);
        }
    }

    private void SyncChart(ProgressViewModel vm) => ChartControl.SetRuns(vm.ChronologicalRuns, vm.BestScoreValue);

    private void OnPracticeHotspotBarClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int barNumber } && _boundVm is { } vm && vm.PracticeHotspotBarCommand.CanExecute(barNumber))
        {
            vm.PracticeHotspotBarCommand.Execute(barNumber);
        }
    }

    private async void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        if (_isExporting || ((App)Application.Current).MainWindow is not { } window)
        {
            return;
        }
        _isExporting = true;
        ExportCsvButton.IsEnabled = false;
        try
        {
            PickFileResult? file = await ViewLayoutHelpers
                .CreateSavePicker(
                    window,
                    $"stavefall-history-{DateTime.Now:yyyyMMdd}",
                    LocalizationService.GetString("Progress_ExportCsvFileType"),
                    ".csv")
                .PickSaveFileAsync();
            if (file is null || string.IsNullOrWhiteSpace(file.Path))
            {
                return;
            }

            string destinationPath = file.Path;
            int exported = await Task.Run(() => ViewLayoutHelpers.WriteFileAtomically(destinationPath, tempPath =>
            {
                using var writer = new StreamWriter(tempPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                int rows = window.ViewModel.WriteHistoryCsv(writer);
                writer.Flush();
                return rows;
            }));

            if (!IsLoaded)
            {
                return;
            }
            string fileName = Path.GetFileName(destinationPath);
            ViewLayoutHelpers.ShowInfoBar(
                ExportInfoBar,
                InfoBarSeverity.Success,
                exported == 1
                    ? LocalizationService.Format("Progress_ExportCsvSuccessSingleFormat", fileName)
                    : LocalizationService.Format("Progress_ExportCsvSuccessFormat", exported, fileName));
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                ViewLayoutHelpers.ShowInfoBar(
                    ExportInfoBar,
                    InfoBarSeverity.Error,
                    LocalizationService.Format("Progress_ExportCsvErrorFormat", ex.Message));
            }
        }
        finally
        {
            _isExporting = false;
            if (IsLoaded)
            {
                ExportCsvButton.IsEnabled = true;
            }
        }
    }

    private void OnExportInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args) => ExportInfoBar.Visibility = Visibility.Collapsed;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 1.0)
        {
            return;
        }
        bool compactHeader = e.NewSize.Width < HeaderCompactBreakpointPx;
        if (compactHeader != _isHeaderCompact)
        {
            _isHeaderCompact = compactHeader;
            ProgressHeaderRightCol.Width = compactHeader ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(ProgressHeaderActions, compactHeader ? 1 : 0);
            Grid.SetColumn(ProgressHeaderActions, compactHeader ? 0 : 1);
            ProgressHeaderActions.HorizontalAlignment = compactHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }

        int tier = e.NewSize.Width < NarrowBreakpointPx ? 0 : e.NewSize.Width < CompactBreakpointPx ? 1 : 2;
        if (tier == _layoutTier)
        {
            return;
        }
        _layoutTier = tier;

        var star = new GridLength(1, GridUnitType.Star);
        var zero = new GridLength(0);

        if (tier == 2)
        {
            KpiCol2.Width = KpiCol3.Width = KpiCol4.Width = star;
            Grid.SetRow(KpiLatestRunCard, 0);
            Grid.SetColumn(KpiLatestRunCard, 2);
            Grid.SetRow(KpiAverageCard, 0);
            Grid.SetColumn(KpiAverageCard, 3);
            Grid.SetRow(KpiBestComboCard, 0);
            Grid.SetColumn(KpiBestComboCard, 4);
        }
        else if (tier == 1)
        {
            KpiCol2.Width = star;
            KpiCol3.Width = KpiCol4.Width = zero;
            Grid.SetRow(KpiLatestRunCard, 0);
            Grid.SetColumn(KpiLatestRunCard, 2);
            Grid.SetRow(KpiAverageCard, 1);
            Grid.SetColumn(KpiAverageCard, 0);
            Grid.SetRow(KpiBestComboCard, 1);
            Grid.SetColumn(KpiBestComboCard, 1);
        }
        else
        {
            KpiCol2.Width = KpiCol3.Width = KpiCol4.Width = zero;
            Grid.SetRow(KpiLatestRunCard, 1);
            Grid.SetColumn(KpiLatestRunCard, 0);
            Grid.SetRow(KpiAverageCard, 1);
            Grid.SetColumn(KpiAverageCard, 1);
            Grid.SetRow(KpiBestComboCard, 2);
            Grid.SetColumn(KpiBestComboCard, 0);
        }
    }
}
