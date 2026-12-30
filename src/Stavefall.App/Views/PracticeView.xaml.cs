using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Windows.System;

namespace Stavefall.App.Views;

/// <summary>Practice workspace hosting timeline, transport toolbar, SMuFL sheet music, and falling-notes piano canvases.</summary>
public sealed partial class PracticeView : UserControl
{
    private const double MinSplitFraction = 0.25, MaxSplitFraction = 0.72, WrappedToolbarBreakpointPx = 1040.0;
    private PracticeViewModel? _boundVm;
    private double _splitFraction = 0.48;
    private bool _isDraggingSplit, _languageSubscribed, _isFingeringInfoBarOpen, _isOpeningAutoFingeringDialog, _skiaDisposed;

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
        TimelineControl.IsDarkTheme = NotesControl.IsDarkTheme = SheetControl.IsDarkTheme = isDark;
        TimelineControl.Contrast = NotesControl.Contrast = SheetControl.Contrast = contrast;
    }

    /// <summary>Invalidates all visible practice canvases for the current animation frame.</summary>
    public void InvalidateCanvases()
    {
        if (_skiaDisposed)
        {
            return;
        }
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
        if (_skiaDisposed)
        {
            return;
        }
        TimelineControl.ReleaseCachedImages();
        NotesControl.ReleaseCachedImages();
        SheetControl.ReleaseCachedPictures();
        SheetControl.RequestGpuCachePurge();
    }

    /// <summary>Deterministically disposes the child Skia canvas controls and detaches their events on window shutdown.</summary>
    public void DisposeSkiaControls()
    {
        if (_skiaDisposed)
        {
            return;
        }
        _skiaDisposed = true;
        TimelineControl.SeekRequested -= OnTimelineSeekRequested;
        TimelineControl.LoopRangeSelected -= OnTimelineLoopRangeSelected;
        NotesControl.PianoKeyTouched -= OnPianoKeyTouched;
        TimelineControl.Dispose();
        SheetControl.Dispose();
        NotesControl.Dispose();
    }

    /// <summary>Releases any active on-screen piano key touches.</summary>
    public void ReleaseTouchKeys() => NotesControl.ReleaseAllTouchKeys();

    private void AttachViewModel(PracticeViewModel? vm)
    {
        if (ReferenceEquals(_boundVm, vm))
        {
            return;
        }
        DetachViewModel();
        _boundVm = vm;
        if (_boundVm is null)
        {
            return;
        }
        _boundVm.VisualSettingsChanged += OnVisualSettingsChanged;
        _boundVm.SongLoaded += OnSongLoaded;
        _boundVm.ScoreChanged += OnScoreChanged;
        _boundVm.ViewModeChanged += OnViewModeChanged;
        _boundVm.EffectiveFingeringsChanged += OnEffectiveFingeringsChanged;
        _boundVm.PropertyChanged += OnViewModelPropertyChanged;

        TimelineControl.SetEngine(_boundVm.Engine);
        NotesControl.SetEngine(_boundVm.Engine);
        SheetControl.SetEngine(_boundVm.Engine);
        SyncVisualSettings(_boundVm);
        _isFingeringInfoBarOpen = _boundVm.HasFingeringInfoBar;
        SyncFingeringInfoBarSeverity(_boundVm);
        SyncViewModeLayout(_boundVm.SelectedViewMode.Mode);
        NotesControl.SetEffectiveNoteFingerings(_boundVm.Engine.EffectiveNoteFingerings);
        SheetControl.NotifyScoreChanged(_boundVm.CurrentQuantizedScore);
    }

    private void OnDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        AttachViewModel(args.NewValue as PracticeViewModel);

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as PracticeViewModel);
        if (!_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        }
        SyncAutoFingeringFlyoutFlowDirection();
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
        ViewLayoutHelpers.RefreshComboBoxItemTemplate(ModeComboBox);
        ViewLayoutHelpers.RefreshComboBoxItemTemplate(HandComboBox);
        SyncAutoFingeringFlyoutFlowDirection();
    }

    private void OnAutoFingeringFlyoutOpening(object? sender, object e) => SyncAutoFingeringFlyoutFlowDirection();

    private void SyncAutoFingeringFlyoutFlowDirection()
    {
        FlowDirection flow = LocalizationService.Instance.CurrentFlowDirection;
        AutoFingeringMenuFlyout.MenuFlyoutPresenterStyle = flow == FlowDirection.RightToLeft && Resources.TryGetValue("RtlMenuFlyoutPresenterStyle", out object? resource) && resource is Style rtlStyle
            ? rtlStyle
            : null;
        foreach (MenuFlyoutItemBase item in AutoFingeringMenuFlyout.Items)
        {
            item.FlowDirection = flow;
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
        _boundVm.EffectiveFingeringsChanged -= OnEffectiveFingeringsChanged;
        _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        _boundVm = null;
        _isFingeringInfoBarOpen = false;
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
        NotesControl.ShowNoteNames = SheetControl.ShowNoteNames = vm.ShowNoteNames;
        NotesControl.ShowFingerings = SheetControl.ShowFingerings = vm.ShowFingerings;
        NotesControl.RightHandHexColor = SheetControl.RightHandHexColor = vm.RightHandColor;
        NotesControl.LeftHandHexColor = SheetControl.LeftHandHexColor = vm.LeftHandColor;
    }

    private void OnSongLoaded(SongModel? song)
    {
        TimelineControl.NotifySongChanged(song);
        NotesControl.NotifySongChanged(song);
        if (_boundVm is not null)
        {
            NotesControl.SetEffectiveNoteFingerings(_boundVm.Engine.EffectiveNoteFingerings);
        }
        SheetControl.ResetUserPan();
    }

    private void OnEffectiveFingeringsChanged(IReadOnlyDictionary<int, byte>? fingerings)
    {
        NotesControl.SetEffectiveNoteFingerings(fingerings);
        InvalidateCanvases();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }
        if (e.PropertyName is nameof(PracticeViewModel.IsFingeringInfoBarError) or nameof(PracticeViewModel.HasFingeringInfoBar))
        {
            SyncFingeringInfoBarSeverity(_boundVm);
            if (e.PropertyName == nameof(PracticeViewModel.HasFingeringInfoBar) && !_boundVm.HasFingeringInfoBar)
            {
                _isFingeringInfoBarOpen = false;
            }
        }
        if (e.PropertyName == nameof(PracticeViewModel.FingeringNotificationVersion) && _boundVm.HasFingeringInfoBar)
        {
            bool wasAlreadyOpen = _isFingeringInfoBarOpen;
            _isFingeringInfoBarOpen = true;
            InfoBarSeverity severity = _boundVm.IsFingeringInfoBarError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
            ViewLayoutHelpers.AnnounceInfoBarUpdate(
                FingeringInfoBar,
                severity,
                _boundVm.FingeringInfoBarTitle,
                _boundVm.FingeringInfoBarMessage,
                "StavefallAutoFingering",
                wasAlreadyOpen);
        }
    }

    private void SyncFingeringInfoBarSeverity(PracticeViewModel vm) =>
        FingeringInfoBar.Severity = vm.IsFingeringInfoBarError ? InfoBarSeverity.Error : InfoBarSeverity.Success;

    internal async Task OpenAutoFingeringDialogAsync()
    {
        if (_isOpeningAutoFingeringDialog || ViewModel is not { CanRunAutoFingering: true } vm || ((App)Application.Current).MainWindow?.ViewModel.IsAnyModalOpen == true)
        {
            return;
        }
        _isOpeningAutoFingeringDialog = true;
        try
        {
            if (vm.IsPlaying && vm.TogglePlayPauseCommand.CanExecute(null))
            {
                vm.TogglePlayPauseCommand.Execute(null);
            }
            if (vm.IsAutoFingeringTipOpen)
            {
                vm.DismissAutoFingeringTip();
            }
            if (vm.CreateAutoFingeringDialogViewModel() is not { } dialogVm)
            {
                return;
            }
            var dialog = new AutoFingeringDialog(dialogVm);
            if (await UiDialogGate.Shared.ShowAsync(dialog, this, AutoFingeringSplitButton) == ContentDialogResult.Primary && !dialog.WasCanceled && dialogVm.Result is { } generated)
            {
                await vm.ApplyAutoFingeringResultAsync(generated);
            }
        }
        finally
        {
            _isOpeningAutoFingeringDialog = false;
        }
    }

    private void OnAutoFingeringQuickClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (ViewModel is { CanRunAutoFingering: true } vm)
        {
            _ = vm.QuickAutoFingeringAsync();
        }
    }

    private void OnConfigureAutoFingeringClick(object sender, RoutedEventArgs e) => _ = OpenAutoFingeringDialogAsync();

    private void OnFingeringInfoBarCloseClick(InfoBar sender, object args)
    {
        if (ViewModel is { } vm && vm.DismissFingeringInfoBarCommand.CanExecute(null))
        {
            vm.DismissFingeringInfoBarCommand.Execute(null);
        }
    }

    private void OnAutoFingeringTipActionClick(TeachingTip sender, object args)
    {
        ViewModel?.DismissAutoFingeringTip();
        _ = OpenAutoFingeringDialogAsync();
    }

    private void OnAutoFingeringTipClosed(TeachingTip sender, TeachingTipClosedEventArgs args) => ViewModel?.DismissAutoFingeringTip();

    private void OnScoreChanged(QuantizedScore? score)
    {
        SheetControl.NotifyScoreChanged(score);
        InvalidateCanvases();
    }

    private void OnViewModeChanged(PracticeViewMode mode) => SyncViewModeLayout(mode);

    private void SyncViewModeLayout(PracticeViewMode mode)
    {
        NotesControl.Visibility = Visibility.Visible;
        switch (mode)
        {
            case PracticeViewMode.SheetMusic:
                SheetControl.Visibility = Visibility.Visible;
                SplitViewDivider.Visibility = Visibility.Collapsed;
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
                ApplySplitHeights();
                PracticeCanvasStage.UpdateLayout();
                SheetControl.ShowsWaitingPill = false;
                NotesControl.IsKeyboardOnly = false;
                break;

            default:
                SheetControl.Visibility = Visibility.Collapsed;
                SheetControl.ReleaseCachedPictures();
                SplitViewDivider.Visibility = Visibility.Collapsed;
                SheetRowDef.Height = new GridLength(0);
                SplitterRowDef.Height = new GridLength(0);
                NotesRowDef.Height = new GridLength(1, GridUnitType.Star);
                PracticeCanvasStage.UpdateLayout();
                NotesControl.IsKeyboardOnly = false;
                break;
        }
        InvalidateCanvases();
        _ = DispatcherQueue?.TryEnqueue(InvalidateCanvases);
    }

    private void ApplySplitHeights()
    {
        double clamped = Math.Clamp(_splitFraction, MinSplitFraction, MaxSplitFraction);
        SheetRowDef.Height = new GridLength(clamped, GridUnitType.Star);
        SplitterRowDef.Height = new GridLength(12);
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
        _splitFraction = Math.Clamp(e.GetCurrentPoint(PracticeCanvasStage).Position.Y / PracticeCanvasStage.ActualHeight, MinSplitFraction, MaxSplitFraction);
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

    private void OnSplitDividerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        double? next = e.Key switch
        {
            VirtualKey.Up => Math.Clamp(_splitFraction - 0.05, MinSplitFraction, MaxSplitFraction),
            VirtualKey.Down => Math.Clamp(_splitFraction + 0.05, MinSplitFraction, MaxSplitFraction),
            VirtualKey.Home => MinSplitFraction,
            VirtualKey.End => MaxSplitFraction,
            _ => null
        };
        if (next is double fraction)
        {
            _splitFraction = fraction;
            ApplySplitHeights();
            InvalidateCanvases();
            e.Handled = true;
        }
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrapped = e.NewSize.Width > 1.0 && e.NewSize.Width < WrappedToolbarBreakpointPx;
        TransportDivider1.Visibility = TransportDivider2.Visibility = wrapped ? Visibility.Collapsed : Visibility.Visible;

        bool stackHeader = e.NewSize.Width > 1.0 && e.NewSize.Width < 760.0;
        PracticeHeaderRightCol.Width = stackHeader ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(PracticeHeaderMetricsPanel, stackHeader ? 1 : 0);
        Grid.SetColumn(PracticeHeaderMetricsPanel, stackHeader ? 0 : 1);
        PracticeHeaderMetricsPanel.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        OptionsDrawerScrollViewer.MaxHeight = e.NewSize.Height > 1.0 && e.NewSize.Height < 640.0
            ? 116.0
            : e.NewSize.Height > 1.0 && e.NewSize.Height < 780.0
                ? 160.0
                : double.PositiveInfinity;
    }
}
