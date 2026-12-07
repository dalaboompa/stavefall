using System.IO;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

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
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"stavefall-history-{DateTime.Now:yyyyMMdd}"
            };
            picker.FileTypeChoices.Add("CSV file", [".csv"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            int exported = await Task.Run(() =>
            {
                using var writer = new StreamWriter(file.Path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                return window.ViewModel.WriteHistoryCsv(writer);
            });

            ExportInfoBar.Severity = InfoBarSeverity.Success;
            ExportInfoBar.Message = exported == 1
                ? $"Exported 1 practice run to {file.Name}."
                : $"Exported {exported} practice runs to {file.Name}.";
            ExportInfoBar.Visibility = Visibility.Visible;
            ExportInfoBar.IsOpen = true;
        }
        catch (Exception ex)
        {
            ExportInfoBar.Severity = InfoBarSeverity.Error;
            ExportInfoBar.Message = $"Could not export practice history CSV: {ex.Message}";
            ExportInfoBar.Visibility = Visibility.Visible;
            ExportInfoBar.IsOpen = true;
        }
    }

    private void OnExportInfoBarClosed(InfoBar sender, InfoBarClosedEventArgs args)
        => ExportInfoBar.Visibility = Visibility.Collapsed;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width > 1.0 && e.NewSize.Width < CompactBreakpointPx;
        if (compact == _isCompactLayout)
        {
            return;
        }
        _isCompactLayout = compact;

        if (compact)
        {
            ProgressHeaderRightCol.Width = new GridLength(0);
            Grid.SetRow(ProgressHeaderActions, 1);
            Grid.SetColumn(ProgressHeaderActions, 0);

            KpiCol3.Width = new GridLength(0);
            KpiCol4.Width = new GridLength(0);
            Grid.SetRow(KpiAverageCard, 1);
            Grid.SetColumn(KpiAverageCard, 0);
            Grid.SetRow(KpiBestComboCard, 1);
            Grid.SetColumn(KpiBestComboCard, 1);
        }
        else
        {
            ProgressHeaderRightCol.Width = GridLength.Auto;
            Grid.SetRow(ProgressHeaderActions, 0);
            Grid.SetColumn(ProgressHeaderActions, 1);

            KpiCol3.Width = new GridLength(1, GridUnitType.Star);
            KpiCol4.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(KpiAverageCard, 0);
            Grid.SetColumn(KpiAverageCard, 3);
            Grid.SetRow(KpiBestComboCard, 0);
            Grid.SetColumn(KpiBestComboCard, 4);
        }
    }
}
