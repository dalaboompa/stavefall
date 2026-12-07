using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App.Views;

/// <summary>Practice workspace hosting timeline, transport toolbar, SMuFL sheet music, and falling-notes piano canvases.</summary>
public sealed partial class PracticeView : UserControl
{
    private const double MinSplitFraction = 0.25;
    private const double MaxSplitFraction = 0.72;
    private const double WrappedToolbarBreakpointPx = 1040.0;
    private PracticeViewModel? _boundVm;
    private double _splitFraction = 0.48;
    private bool _isDraggingSplit;
    private bool _languageSubscribed;

    /// <summary>Initializes a new instance of <see cref="PracticeView"/>.</summary>
    public PracticeView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnViewLoaded;
        SizeChanged += OnViewSizeChanged;
        Unloaded += OnViewUnloaded;

        TimelineControl.SeekRequested += OnTimelineSeekRequested;
        TimelineControl.LoopRangeSelected += OnTimelineLoopRangeSelected;
        NotesControl.PianoKeyTouched += OnPianoKeyTouched;
    }

    private PracticeViewModel? ViewModel => DataContext as PracticeViewModel;

    /// <summary>Applies the active theme polarity and Windows contrast palette to all three Skia canvases.</summary>
    public void ApplyTheme(bool isDark, ContrastColors? contrast)
    {
        TimelineControl.IsDarkTheme = isDark;
        TimelineControl.Contrast = contrast;
        NotesControl.IsDarkTheme = isDark;
        NotesControl.Contrast = contrast;
        SheetControl.IsDarkTheme = isDark;
        SheetControl.Contrast = contrast;
    }

    /// <summary>Invalidates all visible practice canvases for the current animation frame.</summary>
    public void InvalidateCanvases()
    {
        TimelineControl.InvalidateVisual();
        if (SheetControl.Visibility == Visibility.Visible)
        {
            SheetControl.InvalidateVisual();
        }
        if (NotesControl.Visibility == Visibility.Visible)
        {
            NotesControl.InvalidateVisual();
        }
    }

    /// <summary>Releases cached offscreen bitmaps and SKPictures when leaving the Practice tab or minimizing.</summary>
    public void ReleaseOffscreenCaches()
    {
        TimelineControl.ReleaseCachedImages();
        NotesControl.ReleaseCachedImages();
        SheetControl.ReleaseCachedPictures();
        SheetControl.RequestGpuCachePurge();
    }

    /// <summary>Releases any active on-screen piano key touches.</summary>
    public void ReleaseTouchKeys() => NotesControl.ReleaseAllTouchKeys();

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        DetachViewModel();
        _boundVm = args.NewValue as PracticeViewModel;
        if (_boundVm is null)
        {
            return;
        }
        _boundVm.VisualSettingsChanged += OnVisualSettingsChanged;
        _boundVm.SongLoaded += OnSongLoaded;
        _boundVm.ScoreChanged += OnScoreChanged;
        _boundVm.ViewModeChanged += OnViewModeChanged;

        TimelineControl.SetEngine(_boundVm.Engine);
        NotesControl.SetEngine(_boundVm.Engine);
        SheetControl.SetEngine(_boundVm.Engine);
        SyncVisualSettings(_boundVm);
        SyncViewModeLayout(_boundVm.SelectedViewMode.Mode);
        SheetControl.NotifyScoreChanged(_boundVm.CurrentQuantizedScore);
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (!_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        }
    }

    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        if (_languageSubscribed)
        {
            _languageSubscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
        }
        NotesControl.ReleaseAllTouchKeys();
        DetachViewModel();
    }

    private void OnLocalizationLanguageChanged()
    {
        RefreshComboBoxItemTemplate(ModeComboBox);
        RefreshComboBoxItemTemplate(HandComboBox);
    }

    private static void RefreshComboBoxItemTemplate(ComboBox combo)
    {
        DataTemplate? template = combo.ItemTemplate;
        if (template is not null)
        {
            combo.ItemTemplate = null;
            combo.ItemTemplate = template;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is null)
        {
            return;
        }
        _boundVm.VisualSettingsChanged -= OnVisualSettingsChanged;
        _boundVm.SongLoaded -= OnSongLoaded;
        _boundVm.ScoreChanged -= OnScoreChanged;
        _boundVm.ViewModeChanged -= OnViewModeChanged;
        _boundVm = null;
    }

    private void OnVisualSettingsChanged()
    {
        if (_boundVm is not null)
        {
            SyncVisualSettings(_boundVm);
        }
    }

    private void SyncVisualSettings(PracticeViewModel vm)
    {
        NotesControl.FallSpeed = vm.FallSpeed;
        NotesControl.ShowNoteNames = vm.ShowNoteNames;
        NotesControl.RightHandHexColor = vm.RightHandColor;
        NotesControl.LeftHandHexColor = vm.LeftHandColor;

        SheetControl.ShowNoteNames = vm.ShowNoteNames;
        SheetControl.RightHandHexColor = vm.RightHandColor;
        SheetControl.LeftHandHexColor = vm.LeftHandColor;
    }

    private void OnSongLoaded(SongModel? song)
    {
        TimelineControl.NotifySongChanged(song);
        NotesControl.NotifySongChanged(song);
        SheetControl.ResetUserPan();
    }

    private void OnScoreChanged(QuantizedScore? score) => SheetControl.NotifyScoreChanged(score);

    private void OnViewModeChanged(PracticeViewMode mode) => SyncViewModeLayout(mode);

    private void SyncViewModeLayout(PracticeViewMode mode)
    {
        switch (mode)
        {
            case PracticeViewMode.SheetMusic:
                SheetControl.Visibility = Visibility.Visible;
                SplitViewDivider.Visibility = Visibility.Collapsed;
                NotesControl.Visibility = Visibility.Visible;
                SheetRowDef.Height = new GridLength(1, GridUnitType.Star);
                SplitterRowDef.Height = new GridLength(0);
                NotesRowDef.Height = new GridLength(112);
                PracticeCanvasStage.UpdateLayout();
                SheetControl.ShowsWaitingPill = true;
                NotesControl.IsKeyboardOnly = true;
                break;

            case PracticeViewMode.SplitView:
                SheetControl.Visibility = Visibility.Visible;
                SplitViewDivider.Visibility = Visibility.Visible;
                NotesControl.Visibility = Visibility.Visible;
                ApplySplitHeights();
                PracticeCanvasStage.UpdateLayout();
                SheetControl.ShowsWaitingPill = false;
                NotesControl.IsKeyboardOnly = false;
                break;

            default:
                SheetControl.Visibility = Visibility.Collapsed;
                SheetControl.ReleaseCachedPictures();
                SplitViewDivider.Visibility = Visibility.Collapsed;
                NotesControl.Visibility = Visibility.Visible;
                SheetRowDef.Height = new GridLength(0);
                SplitterRowDef.Height = new GridLength(0);
                NotesRowDef.Height = new GridLength(1, GridUnitType.Star);
                PracticeCanvasStage.UpdateLayout();
                NotesControl.IsKeyboardOnly = false;
                break;
        }

        InvalidateCanvases();
        if (DispatcherQueue is { } queue)
        {
            _ = queue.TryEnqueue(InvalidateCanvases);
        }
    }

    private void ApplySplitHeights()
    {
        double clamped = Math.Clamp(_splitFraction, MinSplitFraction, MaxSplitFraction);
        SheetRowDef.Height = new GridLength(clamped, GridUnitType.Star);
        SplitterRowDef.Height = new GridLength(8);
        NotesRowDef.Height = new GridLength(1.0 - clamped, GridUnitType.Star);
    }

    private void OnTimelineSeekRequested(double songMs) => ViewModel?.SeekToMs(songMs);

    private void OnTimelineLoopRangeSelected(int startBar, int endBar) => ViewModel?.SetLoopFromTimeline(startBar, endBar);

    private void OnPianoKeyTouched(int pitch, bool isPressed) => ViewModel?.HandleVirtualPianoKey(pitch, isPressed);

    private void OnSplitDividerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSplit = true;
        SplitViewDivider.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnSplitDividerPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSplit || PracticeCanvasStage.ActualHeight <= 40.0)
        {
            return;
        }
        double y = e.GetCurrentPoint(PracticeCanvasStage).Position.Y;
        _splitFraction = Math.Clamp(y / PracticeCanvasStage.ActualHeight, MinSplitFraction, MaxSplitFraction);
        ApplySplitHeights();
        e.Handled = true;
    }

    private void OnSplitDividerPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingSplit)
        {
            _isDraggingSplit = false;
            SplitViewDivider.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnSplitDividerPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _isDraggingSplit = false;

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrapped = e.NewSize.Width > 1.0 && e.NewSize.Width < WrappedToolbarBreakpointPx;
        Visibility dividerVis = wrapped ? Visibility.Collapsed : Visibility.Visible;
        TransportDivider1.Visibility = dividerVis;
        TransportDivider2.Visibility = dividerVis;

        // Keep the Practice stage generous on compact/narrow screens even when the Options drawer is open.
        OptionsDrawerScrollViewer.MaxHeight = wrapped || (e.NewSize.Height > 1.0 && e.NewSize.Height < 700.0)
            ? 88.0
            : double.PositiveInfinity;
    }
}
