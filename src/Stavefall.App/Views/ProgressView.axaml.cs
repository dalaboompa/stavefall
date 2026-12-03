using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Views;

/// <summary>Progress workspace view displaying per-song KPI summaries, accuracy chart, and run history.</summary>
public partial class ProgressView : UserControl
{
    private ProgressViewModel? _boundVm;
    private ScrollViewer? _historyScrollViewer;
    private bool _handlersAttached, _isScrollViewerSubscribed, _isNarrowLayout, _isCompactHeightScroll, _isHistoryNarrow;
    private double _lastScrollbarInset = -1;

    static ProgressView() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="ProgressView"/>.</summary>
    public ProgressView()
    {
        InitializeComponent();
        AttachHandlers();
    }

    /// <summary>Synchronizes theme state into <see cref="AccuracyChart"/> and triggers redraw.</summary>
    public void ApplyTheme(bool isDarkTheme, ContrastColors? contrast = null)
    {
        AccuracyChart.IsDarkTheme = isDarkTheme;
        AccuracyChart.Contrast = contrast;
    }
    /// <summary>Invalidates the Skia accuracy chart control.</summary>
    public void InvalidateChart() => AccuracyChart.InvalidateVisual();
    /// <summary>Releases offscreen Skia chart image caches when the Progress workspace becomes inactive.</summary>
    public void ReleaseOffscreenCaches() => AccuracyChart.ReleaseCachedImages();

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHandlers();
        if (Bounds.Width > 0 || Bounds.Height > 0)
        {
            UpdateResponsiveLayout(Bounds.Width, Bounds.Height);
        }
        if (ProgressHistoryListBox.Bounds.Width > 0)
        {
            UpdateHistoryRowWidths(ProgressHistoryListBox.Bounds.Width);
        }
        if (_historyScrollViewer is not null && !_isScrollViewerSubscribed)
        {
            _historyScrollViewer.PropertyChanged += OnHistoryScrollViewerPropertyChanged;
            _isScrollViewerSubscribed = true;
            UpdateHistoryHeaderInset();
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHandlers();
        if (_historyScrollViewer is not null && _isScrollViewerSubscribed)
        {
            _historyScrollViewer.PropertyChanged -= OnHistoryScrollViewerPropertyChanged;
            _isScrollViewerSubscribed = false;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachHandlers()
    {
        if (_handlersAttached)
        {
            return;
        }
        _handlersAttached = true;
        ProgressHistoryListBox.TemplateApplied += OnHistoryListBoxTemplateApplied;
        ProgressHistoryListBox.SizeChanged += OnHistoryListBoxSizeChanged;
        ProgressHistoryListBox.ContainerPrepared += OnHistoryContainerPrepared;
        SizeChanged += OnProgressSizeChanged;
    }

    private void DetachHandlers()
    {
        if (!_handlersAttached)
        {
            return;
        }
        _handlersAttached = false;
        ProgressHistoryListBox.TemplateApplied -= OnHistoryListBoxTemplateApplied;
        ProgressHistoryListBox.SizeChanged -= OnHistoryListBoxSizeChanged;
        ProgressHistoryListBox.ContainerPrepared -= OnHistoryContainerPrepared;
        SizeChanged -= OnProgressSizeChanged;
    }

    private void OnProgressSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateResponsiveLayout(e.NewSize.Width, e.NewSize.Height);

    private void OnHistoryListBoxSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateHistoryRowWidths(e.NewSize.Width);

    private void OnHistoryContainerPrepared(object? sender, ContainerPreparedEventArgs e) => ApplyHistoryRowColumns(e.Container);

    private void UpdateHistoryRowWidths(double width)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }
        bool narrow = width < 700.0;
        if (narrow == _isHistoryNarrow)
        {
            return;
        }
        _isHistoryNarrow = narrow;
        foreach (Control container in ProgressHistoryListBox.GetRealizedContainers())
        {
            ApplyHistoryRowColumns(container);
        }
    }

    private void ApplyHistoryRowColumns(Control container, bool allowDefer = true)
    {
        if (container.FindDescendantOfType<Grid>() is { } grid)
        {
            double expectedFirst = _isHistoryNarrow ? 76.0 : 104.0;
            if (grid.ColumnDefinitions.Count != 8 || Math.Abs(grid.ColumnDefinitions[0].Width.Value - expectedFirst) > 0.5)
            {
                grid.ColumnDefinitions = new ColumnDefinitions(_isHistoryNarrow ? "76,*,46,36,50,40,46,1.6*" : "104,*,62,42,68,46,50,2*");
            }
        }
        else if (allowDefer)
        {
            Dispatcher.UIThread.Post(() => ApplyHistoryRowColumns(container, allowDefer: false), DispatcherPriority.Loaded);
        }
    }

    private void UpdateResponsiveLayout(double width, double height)
    {
        if (double.IsFinite(width) && width > 0)
        {
            bool isNarrow = width < 760.0;
            if (isNarrow != _isNarrowLayout)
            {
                _isNarrowLayout = isNarrow;
                ProgressRootGrid.Margin = isNarrow ? new Thickness(12, 8, 12, 8) : new Thickness(20, 16, 20, 16);
                ProgressRootGrid.RowSpacing = isNarrow ? 8 : 12;

                ProgressHeaderGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "*" : "*,Auto");
                ProgressHeaderGrid.RowDefinitions = new RowDefinitions(isNarrow ? "Auto,Auto" : "Auto");
                ProgressHeaderGrid.RowSpacing = isNarrow ? 8 : 0;
                Grid.SetRow(ProgressFilterControlsStack, isNarrow ? 1 : 0);
                Grid.SetColumn(ProgressFilterControlsStack, isNarrow ? 0 : 1);
                ProgressFilterControlsStack.HorizontalAlignment = isNarrow ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;
                ProgressSongFilterComboBox.Width = isNarrow ? 188 : 230;

                ProgressKpiGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "*,*,*" : "*,*,*,*,*");
                ProgressKpiGrid.RowDefinitions = new RowDefinitions(isNarrow ? "Auto,Auto" : "Auto");
                ProgressKpiGrid.RowSpacing = isNarrow ? 8 : 0;
                Border[] cards = [ProgressKpiCard0, ProgressKpiCard1, ProgressKpiCard2, ProgressKpiCard3, ProgressKpiCard4];
                for (int i = 0; i < cards.Length; i++)
                {
                    Grid.SetRow(cards[i], isNarrow && i >= 3 ? 1 : 0);
                    Grid.SetColumn(cards[i], isNarrow && i >= 3 ? i - 3 : i);
                }

                ProgressHistoryHeaderGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "76,*,46,36,50,40,46,1.6*" : "104,*,62,42,68,46,50,2*");
            }
        }

        if (double.IsFinite(height) && height > 0)
        {
            bool compact = height < (_isNarrowLayout ? 608.0 : 528.0);
            if (compact != _isCompactHeightScroll)
            {
                _isCompactHeightScroll = compact;
                ProgressPageScrollViewer.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            }
        }
    }

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged -= OnChartDataChanged;
        }
        _boundVm = DataContext as ProgressViewModel;
        if (_boundVm is not null)
        {
            _boundVm.ChartDataChanged += OnChartDataChanged;
            OnChartDataChanged();
        }
        else
        {
            AccuracyChart.SetRuns([], null);
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { StorageProvider: { } provider } topLevel || topLevel.DataContext is not MainViewModel vm)
        {
            return;
        }
        try
        {
            IStorageFile? file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export practice history",
                SuggestedFileName = $"Stavefall practice history {DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv",
                DefaultExtension = "csv",
                FileTypeChoices = [new FilePickerFileType("CSV (comma separated)") { Patterns = ["*.csv"] }],
                ShowOverwritePrompt = true,
            });
            if (file is null)
            {
                return;
            }
            int runs;
            await using (Stream stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek)
                {
                    stream.SetLength(0);
                }
                // UTF-8 with a byte order mark, so spreadsheet apps read song titles with accents correctly.
                await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                runs = vm.WriteHistoryCsv(writer);
            }

            ShowExportStatus($"Exported {runs.ToString(CultureInfo.CurrentCulture)} practice runs to {file.Name}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Progress", "CSV export failed.", ex);
            ShowExportStatus("Could not export the history. Choose another folder and try again.");
        }
    }

    private void ShowExportStatus(string text)
    {
        ProgressExportStatusTextBlock.Text = text;
        ProgressExportStatusTextBlock.IsVisible = true;
    }

    private void OnChartDataChanged()
    {
        if (_boundVm is not null)
        {
            AccuracyChart.SetRuns(_boundVm.ChronologicalRuns, _boundVm.BestScoreValue);
        }
    }

    private void OnHistoryListBoxTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (_historyScrollViewer is not null && _isScrollViewerSubscribed)
        {
            _historyScrollViewer.PropertyChanged -= OnHistoryScrollViewerPropertyChanged;
            _isScrollViewerSubscribed = false;
        }
        _historyScrollViewer = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer") ?? ProgressHistoryListBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_historyScrollViewer is not null)
        {
            _historyScrollViewer.PropertyChanged += OnHistoryScrollViewerPropertyChanged;
            _isScrollViewerSubscribed = true;
            UpdateHistoryHeaderInset();
        }
    }

    private void OnHistoryScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty || e.Property == ScrollViewer.ViewportProperty)
        {
            UpdateHistoryHeaderInset();
        }
    }

    private void UpdateHistoryHeaderInset()
    {
        double inset = _historyScrollViewer is { Bounds.Width: > 0 } ? Math.Max(0, _historyScrollViewer.Bounds.Width - _historyScrollViewer.Viewport.Width) : 0;
        if (Math.Abs(inset - _lastScrollbarInset) > 0.5)
        {
            _lastScrollbarInset = inset;
            ProgressHistoryHeaderGrid.Margin = new Thickness(16, 2, 16 + inset, 6);
        }
    }
}
