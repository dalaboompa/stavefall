using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Stavefall.App.Controls;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace Stavefall.App;

/// <summary>Main application window hosting the Fluent 2 navigation shell, MIDI bar, VSync render loop, and overlays.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WinUI Window lifetime is managed by the Closed event, which deterministically disposes _windowSubclass and view models.")]
public sealed partial class MainWindow : Window
{
    private const string LogCategory = "MainWindow";

    private readonly MainViewModel _viewModel;
    private readonly WinUiThemeService _themeService;
    private readonly Win32WindowSubclass _windowSubclass;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _minimizedPlaybackTimer;
    private readonly string? _initialOpenFilePath;
    private bool _renderLoopAttached;
    private bool _isMinimized;
    private bool _deferredStartupDone;
    private bool _closed;
    private bool _wasAnyModalOpen;
    private bool _suppressActualThemeChanged;
    private double _lastAppliedXamlScale = 1.0;
    private PracticeState _lastRenderedPracticeState = PracticeState.Stopped;
    private int _lastRenderedReadyCountdownSeconds = -1;
    private Control? _focusBeforeModal;
    private ContrastColors? _activeContrast;
    private XamlRoot? _subscribedXamlRoot;

    /// <summary>Initializes a new instance of <see cref="MainWindow"/>.</summary>
    internal MainWindow(MainViewModel viewModel, WinUiThemeService themeService, string? initialOpenFilePath = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _initialOpenFilePath = initialOpenFilePath;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        InitializeComponent();

        Title = _viewModel.Title;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        Win32WindowSubclass.ConfigureInitialWindowBounds(this);
        _windowSubclass = new Win32WindowSubclass(this, OnWin32MidiDeviceChanged, () => _themeService.RefreshFromSystemNotification());

        _themeService.AttachRootElement(WindowCaptureHost);
        _themeService.AttachWindow(AppWindow.Id);
        RootLayoutGrid.FlowDirection = LocalizationService.Instance.CurrentFlowDirection;
        RootLayoutGrid.DataContext = _viewModel;
        RootNavView.SelectedItem = NavLibraryItem;

        _minimizedPlaybackTimer = _dispatcherQueue.CreateTimer();
        _minimizedPlaybackTimer.Interval = TimeSpan.FromMilliseconds(50);
        _minimizedPlaybackTimer.IsRepeating = true;
        _minimizedPlaybackTimer.Tick += OnMinimizedPlaybackTimerTick;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.WakeRequested += OnWakeRequested;
        _viewModel.ThemeChanged += OnViewModelThemeChanged;
        _viewModel.ActiveTabChanged += OnActiveTabChanged;
        _viewModel.LibrarySongPracticeStarted += OnLibrarySongPracticeStarted;
        _viewModel.AutoFingeringDialogRequested += OnAutoFingeringDialogRequested;
        _themeService.SystemTextScaleChanged += OnSystemTextScaleChanged;
        _themeService.SystemContrastChanged += OnSystemContrastChanged;
        _themeService.SystemColorsChanged += OnSystemColorsChanged;
        LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;

        AppWindow.Changed += OnAppWindowChanged;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
        RootLayoutGrid.Loaded += OnRootLoaded;
        RootLayoutGrid.SizeChanged += OnRootSizeChanged;

        _activeContrast = _themeService.ReadCurrentContrast();
        _viewModel.ApplyContrastColors(_activeContrast);
        ApplyThemeAndContrast();
        ApplyUiScale();
        UpdateTitleBarInsets();
    }

    /// <summary>Gets the root <see cref="MainViewModel"/> for this window.</summary>
    public MainViewModel ViewModel => _viewModel;

    /// <summary>Schedules a callback on the next WinUI composition frame.</summary>
    internal static void RequestNextFrame(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            CompositionTarget.Rendering -= handler;
            callback();
        };
        CompositionTarget.Rendering += handler;
    }

    /// <summary>Steps one frame and ensures the VSync render loop is attached if work remains.</summary>
    internal void PulseRenderLoop()
    {
        if (!_closed)
        {
            StepAndRenderFrame();
            UpdateRenderLoopState();
        }
    }

    /// <summary>Brings the existing main window to foreground and optionally imports and opens a redirected song file.</summary>
    internal void HandleRedirectedActivation(string? filePath)
    {
        EnqueueIfOpen(() =>
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } overlapped)
            {
                overlapped.Restore();
            }
            AppWindow.Show();
            Activate();
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                _ = OpenExternalSongFileSafeAsync(filePath);
            }
        });
    }

    private void EnqueueIfOpen(Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal)
    {
        if (!_closed)
        {
            _ = _dispatcherQueue.TryEnqueue(priority, () =>
            {
                if (!_closed)
                {
                    action();
                }
            });
        }
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootLayoutGrid.Loaded -= OnRootLoaded;
        Program.ConfigureSkiaCachesOnce();
        if (RootLayoutGrid.XamlRoot is { } xamlRoot && !ReferenceEquals(_subscribedXamlRoot, xamlRoot))
        {
            _subscribedXamlRoot = xamlRoot;
            _subscribedXamlRoot.Changed += OnXamlRootChanged;
        }
        RootLayoutGrid.FlowDirection = LocalizationService.Instance.CurrentFlowDirection;
        ApplyThemeAndContrast();
        ApplyUiScale();
        UpdateTitleBarInsets();
        DisableSplitViewPaneTransitions();
        _ = RootNavView.Focus(FocusState.Programmatic);

#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordWindowLoaded();
        BenchmarkHook.OnWindowOpened(this);
#endif

        if (!_deferredStartupDone)
        {
            _deferredStartupDone = true;
            EnqueueIfOpen(() =>
            {
                _viewModel.CompleteDeferredStartupOnUiThread();
                if (!string.IsNullOrWhiteSpace(_initialOpenFilePath))
                {
                    _ = OpenExternalSongFileSafeAsync(_initialOpenFilePath);
                }
                UpdateRenderLoopState();
            }, DispatcherQueuePriority.Low);
        }
    }

    private async Task OpenExternalSongFileSafeAsync(string filePath)
    {
        try
        {
            await _viewModel.OpenExternalSongFileAsync(filePath);
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Opening external song file '{AppLog.RedactSensitivePaths(filePath)}' failed.", ex);
            if (!_closed)
            {
                _viewModel.Library.ReportImportError(LocalizationService.Format("Library_ImportErrorDropFormat", ex.Message));
            }
        }
    }

    private void OnWin32MidiDeviceChanged() => EnqueueIfOpen(_viewModel.NotifyMidiDeviceChanged);

    // AUD-P0-01: ALWAYS enqueue asynchronously so WakeRequested fired inside StepFrame/PracticeEngine.Update never re-enters StepFrame synchronously.
    private void OnWakeRequested()
    {
        if (!_closed)
        {
            EnqueueIfOpen(PulseRenderLoop);
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        if (_closed || _isMinimized)
        {
            SetRenderLoopAttached(false);
            return;
        }
#if STAVEFALL_BENCHMARK_HOOK
        if (BenchmarkHook.TrackAnimationFrames)
        {
            BenchmarkHook.IncrementAnimationFrameCount();
        }
#endif
        StepAndRenderFrame();
        if (!_viewModel.ShouldContinueRendering())
        {
            SetRenderLoopAttached(false);
        }
    }

    private void StepAndRenderFrame()
    {
        _viewModel.StepFrame(_viewModel.Clock.NowTicks);
        if (!_viewModel.IsPracticeActive || _isMinimized || _viewModel.IsAnyModalOpen || UiDialogGate.Shared.IsDialogOpen)
        {
            return;
        }

        PracticeRenderSnapshot snap = _viewModel.Engine.Snapshot;
        if (snap.State == PracticeState.ReadyCountdown
            && _lastRenderedPracticeState == PracticeState.ReadyCountdown
            && snap.ReadyCountdownRemainingSeconds == _lastRenderedReadyCountdownSeconds
            && _viewModel.DeviceManager.InputQueue.IsEmpty
            && !_viewModel.HasPassiveKeyActivity)
        {
            return;
        }

        _lastRenderedPracticeState = snap.State;
        _lastRenderedReadyCountdownSeconds = snap.ReadyCountdownRemainingSeconds;
        PracticeViewControl.InvalidateCanvases();
    }

    private void UpdateRenderLoopState()
    {
        bool shouldRun = !_closed && _viewModel.ShouldContinueRendering();
        if (_closed || _isMinimized)
        {
            SetRenderLoopAttached(false);
            if (shouldRun && !_minimizedPlaybackTimer.IsRunning)
            {
                _minimizedPlaybackTimer.Start();
            }
            else if (!shouldRun && _minimizedPlaybackTimer.IsRunning)
            {
                _minimizedPlaybackTimer.Stop();
            }
            return;
        }

        if (_minimizedPlaybackTimer.IsRunning)
        {
            _minimizedPlaybackTimer.Stop();
        }
        SetRenderLoopAttached(shouldRun);
    }

    private void SetRenderLoopAttached(bool attached)
    {
        if (_renderLoopAttached == attached)
        {
            return;
        }
        _renderLoopAttached = attached;
        if (attached)
        {
            CompositionTarget.Rendering += OnCompositionRendering;
        }
        else
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
    }

    private void OnMinimizedPlaybackTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_closed)
        {
            sender.Stop();
            return;
        }
        _viewModel.StepFrame(_viewModel.Clock.NowTicks);
        if (!_viewModel.ShouldContinueRendering())
        {
            sender.Stop();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Title))
        {
            Title = _viewModel.Title;
        }
        else if (e.PropertyName == nameof(MainViewModel.UiScale))
        {
            ApplyUiScale();
        }
        else if (e.PropertyName is nameof(MainViewModel.IsCalibrationOpen) or nameof(MainViewModel.IsPostRunSummaryOpen) or nameof(MainViewModel.IsHelpOverlayOpen))
        {
            bool anyOpen = _viewModel.IsAnyModalOpen;
            if (anyOpen)
            {
                if (!_wasAnyModalOpen && RootLayoutGrid.XamlRoot is { } xamlRoot
                    && FocusManager.GetFocusedElement(xamlRoot) is Control focusedControl
                    && !IsInsideModalOverlay(focusedControl))
                {
                    _focusBeforeModal = focusedControl;
                }
                PracticeViewControl.ReleaseTouchKeys();
                FocusActiveModalOverlay();
            }
            else if (_wasAnyModalOpen)
            {
                RestoreFocusAfterModalClose();
                if (_viewModel.IsPracticeActive && !_isMinimized)
                {
                    _lastRenderedPracticeState = (PracticeState)(-1);
                    PracticeViewControl.InvalidateCanvases();
                }
            }
            _wasAnyModalOpen = anyOpen;
            UpdateRenderLoopState();
        }
    }

    private void ApplyUiScale()
    {
        if (_closed)
        {
            return;
        }
        double scale = Math.Clamp(_viewModel.UiScale, 0.75, 2.25);
        // When following Windows text size (Percent == 0), WinUI's IsTextScaleFactorEnabled already scales XAML text; avoid double-scaling XAML while keeping Skia in sync.
        bool isExplicitOverride = (_viewModel.Settings.SelectedTextSize?.Percent ?? 0) > 0;
        double xamlScale = isExplicitOverride ? scale : 1.0;

        ApplyFontSizeResources(RootLayoutGrid.Resources, xamlScale);
        if (Application.Current?.Resources is { } appResources)
        {
            ApplyFontSizeResources(appResources, xamlScale);
        }

        if (RootLayoutGrid.IsLoaded && Math.Abs(xamlScale - _lastAppliedXamlScale) > 1e-4)
        {
            _lastAppliedXamlScale = xamlScale;
            RefreshLiveThemeResources();
        }
        else
        {
            _lastAppliedXamlScale = xamlScale;
        }

        double systemScale = _themeService.SystemTextScaleFactor;
        double skiaScale = isExplicitOverride ? scale * systemScale : scale;
        FluentSkiaTypography.UiScale = Math.Clamp(skiaScale, FluentSkiaTypography.MinUiScale, FluentSkiaTypography.MaxUiScale);

        if (_viewModel.IsPracticeActive && !_isMinimized)
        {
            PracticeViewControl.InvalidateCanvases();
        }
        else if (_viewModel.IsProgressActive && !_isMinimized)
        {
            ProgressViewControl.InvalidateChart();
        }
    }

    private static void ApplyFontSizeResources(ResourceDictionary res, double scale)
    {
        res["AppFontSizeCaption"] = Math.Round(12.0 * scale, 1);
        res["AppFontSizeBody"] = Math.Round(14.0 * scale, 1);
        res["AppFontSizeBodyLarge"] = Math.Round(16.0 * scale, 1);
        res["AppFontSizeSubtitle"] = Math.Round(20.0 * scale, 1);
        res["AppFontSizeTitle"] = Math.Round(24.0 * scale, 1);
        res["AppFontSizeDisplay"] = Math.Round(36.0 * scale, 1);
        res["ControlContentThemeFontSize"] = Math.Round(14.0 * scale, 1);
        res["CaptionTextBlockFontSize"] = Math.Round(12.0 * scale, 1);
        res["BodyTextBlockFontSize"] = Math.Round(14.0 * scale, 1);
        res["SubtitleTextBlockFontSize"] = Math.Round(20.0 * scale, 1);
        res["TitleTextBlockFontSize"] = Math.Round(24.0 * scale, 1);
        res["DisplayTextBlockFontSize"] = Math.Round(36.0 * scale, 1);
    }

    private void RefreshLiveThemeResources()
    {
        if (_suppressActualThemeChanged)
        {
            return;
        }
        _suppressActualThemeChanged = true;
        try
        {
            ElementTheme current = RootLayoutGrid.RequestedTheme;
            RootLayoutGrid.RequestedTheme = current == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            RootLayoutGrid.RequestedTheme = current;
        }
        finally
        {
            _suppressActualThemeChanged = false;
        }
    }

    private void OnActiveTabChanged()
    {
        if (_closed)
        {
            return;
        }

        NavigationViewItem target = _viewModel.IsPracticeActive
            ? NavPracticeItem
            : _viewModel.IsProgressActive
                ? NavProgressItem
                : _viewModel.IsSettingsActive ? NavSettingsItem : NavLibraryItem;
        if (!ReferenceEquals(RootNavView.SelectedItem, target))
        {
            RootNavView.SelectedItem = target;
        }

        if (!_viewModel.IsPracticeActive)
        {
            PracticeViewControl.ReleaseTouchKeys();
        }
        else
        {
            _lastRenderedPracticeState = (PracticeState)(-1);
        }
        if (_viewModel.IsProgressActive)
        {
            ProgressViewControl.InvalidateChart();
        }
        UpdateRenderLoopState();

        EnqueueIfOpen(() =>
        {
            if (!_viewModel.IsPracticeActive)
            {
                PracticeViewControl.ReleaseOffscreenCaches();
            }
            if (!_viewModel.IsProgressActive)
            {
                ProgressViewControl.ReleaseOffscreenCaches();
            }
        }, DispatcherQueuePriority.Low);
    }

    private void OnLibrarySongPracticeStarted()
    {
        if (!_closed && RootNavView.IsPaneOpen)
        {
            RootNavView.IsPaneOpen = false;
        }
    }

    private void OnAutoFingeringDialogRequested()
    {
        if (_closed || _viewModel.IsAnyModalOpen || UiDialogGate.Shared.IsDialogOpen)
        {
            return;
        }
        if (_viewModel.IsPracticeActive && _viewModel.Practice.CanRunAutoFingering)
        {
            _ = RunDialogActionSafeAsync(PracticeViewControl.OpenAutoFingeringDialogAsync);
        }
        else if (_viewModel.IsLibraryActive && _viewModel.Library.HasSelectedSong)
        {
            _ = RunDialogActionSafeAsync(LibraryViewControl.OpenAutoFingeringDialogAsync);
        }
    }

    private static async Task RunDialogActionSafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Auto Fingering dialog request failed.", ex);
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        switch (args.SelectedItemContainer?.Tag as string)
        {
            case "Library" when !_viewModel.IsLibraryActive:
                _viewModel.NavigateToLibraryCommand.Execute(null);
                break;
            case "Practice" when !_viewModel.IsPracticeActive:
                _viewModel.NavigateToPracticeCommand.Execute(null);
                break;
            case "Progress" when !_viewModel.IsProgressActive:
                _viewModel.NavigateToProgressCommand.Execute(null);
                break;
            case "Settings" when !_viewModel.IsSettingsActive:
                _viewModel.NavigateToSettingsCommand.Execute(null);
                break;
        }
    }

    private void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (string.Equals(args.InvokedItemContainer?.Tag as string, "Help", StringComparison.Ordinal))
        {
            _viewModel.ToggleHelpOverlayCommand.Execute(null);
        }
    }

    private void OnViewModelThemeChanged() => ApplyThemeAndContrast();
    private void OnRootActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!_suppressActualThemeChanged)
        {
            ApplyThemeAndContrast();
        }
    }

    private void OnSystemTextScaleChanged(double scaleFactor)
    {
        _viewModel.OnSystemTextScaleChanged(scaleFactor);
        ApplyUiScale();
    }

    private void OnSystemColorsChanged() => ApplyThemeAndContrast();

    private void OnSystemContrastChanged(ContrastColors? contrast)
    {
        _activeContrast = contrast;
        _viewModel.ApplyContrastColors(contrast);
        ApplyThemeAndContrast();
    }

    private void ApplyThemeAndContrast()
    {
        bool isDark = _themeService.ApplyTheme(_viewModel.SelectedTheme, _activeContrast);
        _viewModel.SyncEffectiveDarkTheme(isDark);
        SyncTitleBarCaptionColors(isDark, _activeContrast);
        PracticeViewControl.ApplyTheme(isDark, _activeContrast);
        ProgressViewControl.ApplyTheme(isDark, _activeContrast);
        SettingsViewControl.ApplyContrastNotice(_activeContrast is not null);
    }

    private void SyncTitleBarCaptionColors(bool isDark, ContrastColors? contrast)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }
        AppWindowTitleBar tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (contrast is not null)
        {
            tb.ButtonForegroundColor = tb.ButtonHoverForegroundColor = tb.ButtonHoverBackgroundColor =
                tb.ButtonPressedForegroundColor = tb.ButtonPressedBackgroundColor = tb.ButtonInactiveForegroundColor = null;
            return;
        }

        byte c = isDark ? (byte)0xFF : (byte)0x00;
        tb.ButtonForegroundColor = Color.FromArgb(isDark ? (byte)0xFF : (byte)0xE4, c, c, c);
        tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
        tb.ButtonHoverBackgroundColor = Color.FromArgb(isDark ? (byte)0x16 : (byte)0x0E, c, c, c);
        tb.ButtonPressedForegroundColor = Color.FromArgb(isDark ? (byte)0xC8 : (byte)0x9E, c, c, c);
        tb.ButtonPressedBackgroundColor = Color.FromArgb(isDark ? (byte)0x10 : (byte)0x08, c, c, c);
        tb.ButtonInactiveForegroundColor = Color.FromArgb(isDark ? (byte)0x88 : (byte)0x70, c, c, c);
    }

    private void UpdateTitleBarInsets()
    {
        if (_closed || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }
        double scale = RootLayoutGrid.XamlRoot?.RasterizationScale ?? Win32WindowSubclass.GetWindowScale(this);
        if (!double.IsFinite(scale) || scale <= 0.1)
        {
            scale = 1.0;
        }

        double captionH = AppWindow.TitleBar.Height > 0 ? Math.Round(AppWindow.TitleBar.Height / scale) : 48.0;
        if (captionH >= 32.0)
        {
            TitleBarRow.Height = new GridLength(captionH);
            InputBadgeBorder.Height = double.NaN;
            InputBadgeBorder.MinHeight = captionH < 40.0 ? 28.0 : 32.0;
        }

        // AUD-P1-07: detect native RTL Windows caption buttons (LeftInset > 0 && RightInset == 0) so we do not apply the LTR 146px right fallback.
        int rawLeft = AppWindow.TitleBar.LeftInset;
        int rawRight = AppWindow.TitleBar.RightInset;
        bool nativeRtlTitleBar = rawLeft > 0 && rawRight == 0;
        double rightInset = rawRight > 0 ? (rawRight / scale) + 8.0 : (nativeRtlTitleBar ? 0.0 : 146.0);
        double leftInset = rawLeft > 0 ? (rawLeft / scale) + 8.0 : 0.0;
        bool rtl = LocalizationService.Instance.IsRightToLeft;
        if (rtl)
        {
            AppTitleBar.Padding = new Thickness(rightInset > 0.0 ? Math.Round(rightInset) + 8.0 : 14.0, 0, 12, 0);
            TitleBarActionsPanel.Margin = new Thickness(0, 0, Math.Round(leftInset > 0.0 ? leftInset : 14.0), 0);
        }
        else
        {
            AppTitleBar.Padding = new Thickness(14.0 + Math.Round(leftInset), 0, 12, 0);
            TitleBarActionsPanel.Margin = new Thickness(0, 0, Math.Round(rightInset > 0.0 ? rightInset : 14.0), 0);
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarInsets();
    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInsets();
    private void OnStatusNoticeCloseClick(InfoBar sender, object args) => _viewModel.DismissStatusNoticeCommand.Execute(null);
    private void OnOutputWarningCloseClick(InfoBar sender, object args) => _viewModel.DismissOutputWarningCommand.Execute(null);

    private void DisableSplitViewPaneTransitions()
    {
        ClearVisualStateTransitions(RootNavView, "PaneOverlayGroup");
        if (FindVisualDescendant<SplitView>(RootNavView) is { } splitView)
        {
            _ = splitView.ApplyTemplate();
            ClearVisualStateTransitions(splitView, "DisplayModeStates");
        }
    }

    private static void ClearVisualStateTransitions(FrameworkElement control, string groupName)
    {
        if (VisualTreeHelper.GetChildrenCount(control) <= 0 || VisualTreeHelper.GetChild(control, 0) is not FrameworkElement root)
        {
            return;
        }
        foreach (VisualStateGroup group in VisualStateManager.GetVisualStateGroups(root))
        {
            if (string.Equals(group.Name, groupName, StringComparison.Ordinal))
            {
                group.Transitions.Clear();
            }
        }
    }

    private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match || (child is not null && FindVisualDescendant<T>(child) is { } nested && (match = nested) is not null))
            {
                return match;
            }
        }
        return null;
    }

    private void OnLocalizationLanguageChanged()
    {
        if (_closed)
        {
            return;
        }
        Title = _viewModel.Title;
        RootLayoutGrid.FlowDirection = LocalizationService.Instance.CurrentFlowDirection;
        UpdateTitleBarInsets();
        ViewLayoutHelpers.RefreshComboBoxItemTemplate(HeaderOutputModeComboBox);
    }

    // AUD-P1-05 / MS-06: HelpOverlay has highest visual Z-order so check it FIRST and focus via Programmatic/Keyboard (never Pointer).
    private void FocusActiveModalOverlay()
    {
        (FrameworkElement Overlay, string PrimaryButtonName)? modal = _viewModel.IsHelpOverlayOpen
            ? (HelpOverlay, "CloseHelpOverlayButton")
            : _viewModel.IsCalibrationOpen
                ? (CalibrationOverlay, "StartCalibrationButton")
                : _viewModel.IsPostRunSummaryOpen
                    ? (PostRunSummaryOverlay, "SummaryPracticeAgainButton")
                    : null;
        if (modal is not { } activeModal)
        {
            return;
        }
        EnqueueIfOpen(() =>
        {
            if (activeModal.Overlay.Visibility == Visibility.Visible)
            {
                Control? focusTarget = activeModal.Overlay.FindName(activeModal.PrimaryButtonName) as Control ?? activeModal.Overlay as Control;
                _ = focusTarget?.Focus(FocusState.Programmatic);
            }
        }, DispatcherQueuePriority.Low);
    }

    private void RestoreFocusAfterModalClose()
    {
        Control? target = _focusBeforeModal;
        _focusBeforeModal = null;
        EnqueueIfOpen(() =>
        {
            if (_viewModel.IsAnyModalOpen)
            {
                return;
            }
            bool restored = target is { IsLoaded: true, IsEnabled: true } && target.Focus(FocusState.Programmatic);
            if (!restored && RootNavView is { IsLoaded: true, IsEnabled: true })
            {
                _ = RootNavView.Focus(FocusState.Programmatic);
            }
        }, DispatcherQueuePriority.Low);
    }

    private bool IsInsideModalOverlay(DependencyObject element) =>
        HasVisualAncestor(element, d => ReferenceEquals(d, HelpOverlay) || ReferenceEquals(d, CalibrationOverlay) || ReferenceEquals(d, PostRunSummaryOverlay));

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // AUD-P1-06 / MS-04: resolve physical scan code BEFORE early-returning on AppKey.None so German Ö, French !, UK #, and CJK IME ProcessKey work.
        AppKey key = WinUiKeyMapper.ToAppKey(e.Key);
        AppPhysicalKey physical = WinUiKeyMapper.ToPhysicalKey(e);
        if (key == AppKey.None && physical == AppPhysicalKey.None)
        {
            return;
        }
        AppKeyModifiers mods = WinUiKeyMapper.ReadCurrentModifiers();
        object? focused = RootLayoutGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;

        if (_viewModel.IsAnyModalOpen && !IsModalScrollExcludedControlFocused(focused) && TryScrollActiveModalOverlay(key, mods))
        {
            e.Handled = true;
            return;
        }

        if (_viewModel.HandleKeyDown(
            key,
            mods,
            WinUiKeyMapper.IsTextInputFocused(focused),
            physical,
            WinUiKeyMapper.IsInteractiveControlFocused(focused),
            IsCalibrationCancelOrSaveFocused(focused),
            WinUiKeyMapper.IsSliderFocused(focused)))
        {
            e.Handled = true;
            UpdateRenderLoopState();
        }
    }

    private bool TryScrollActiveModalOverlay(AppKey key, AppKeyModifiers mods)
    {
        ScrollViewer? sv = _viewModel.IsHelpOverlayOpen
            ? HelpOverlay.FindName("HelpOverlayScrollViewer") as ScrollViewer
            : _viewModel.IsCalibrationOpen
                ? CalibrationOverlay.FindName("CalibrationScrollViewer") as ScrollViewer
                : _viewModel.IsPostRunSummaryOpen ? PostRunSummaryOverlay.FindName("SummaryScrollViewer") as ScrollViewer : null;

        if (sv is null
            || !KeyboardInputRouter.TryComputeModalScrollOffset(key, mods, sv.VerticalOffset, sv.ViewportHeight, sv.ScrollableHeight, out double targetOffset))
        {
            return false;
        }
        _ = sv.ChangeView(horizontalOffset: null, verticalOffset: targetOffset, zoomFactor: null);
        return true;
    }

    private static bool HasVisualAncestor(object? focused, Func<DependencyObject, bool> predicate)
    {
        for (DependencyObject? cur = focused as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (predicate(cur))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsModalScrollExcludedControlFocused(object? focused)
        => HasVisualAncestor(focused, static d => d is TextBox or NumberBox or Slider or ComboBox or ComboBoxItem);

    private bool IsCalibrationCancelOrSaveFocused(object? focused)
    {
        if (!_viewModel.IsCalibrationOpen)
        {
            return false;
        }
        DependencyObject? cancelBtn = CalibrationOverlay.FindName("CancelCalibrationButton") as DependencyObject;
        DependencyObject? saveBtn = CalibrationOverlay.FindName("SaveCalibrationButton") as DependencyObject;
        return HasVisualAncestor(focused, d => ReferenceEquals(d, cancelBtn) || ReferenceEquals(d, saveBtn));
    }

    // Compatible with PreviewKeyUp="OnRootKeyUp" on RootLayoutGrid.
    private void OnRootKeyUp(object sender, KeyRoutedEventArgs e)
    {
        AppKey key = WinUiKeyMapper.ToAppKey(e.Key);
        AppPhysicalKey physical = WinUiKeyMapper.ToPhysicalKey(e);
        if (key == AppKey.None && physical == AppPhysicalKey.None)
        {
            return;
        }
        object? focused = RootLayoutGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;
        if (_viewModel.HandleKeyUp(key, WinUiKeyMapper.IsTextInputFocused(focused), physical))
        {
            e.Handled = true;
            UpdateRenderLoopState();
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _viewModel.ReleaseKeyboardNotes();
            PracticeViewControl.ReleaseTouchKeys();
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange || args.DidPresenterChange)
        {
            UpdateTitleBarInsets();
        }
        if (!args.DidPresenterChange && !args.DidVisibilityChange)
        {
            return;
        }
        bool minimized = sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } || !sender.IsVisible;
        if (minimized == _isMinimized)
        {
            return;
        }
        _isMinimized = minimized;
        if (minimized)
        {
            _viewModel.ReleaseKeyboardNotes();
            PracticeViewControl.ReleaseTouchKeys();
            PracticeViewControl.ReleaseOffscreenCaches();
            ProgressViewControl.ReleaseOffscreenCaches();
        }
        else if (_viewModel.IsPracticeActive)
        {
            _lastRenderedPracticeState = (PracticeState)(-1);
            PracticeViewControl.InvalidateCanvases();
        }
        UpdateRenderLoopState();
    }

    private void OnRootDragOver(object sender, DragEventArgs e)
        => ViewLayoutHelpers.HandleSongDragOver(e, LocalizationService.GetString("Library_DragDropCaption"));

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        DragOperationDeferral deferral = e.GetDeferral();
        try
        {
            string[] paths = await ViewLayoutHelpers.ExtractDroppedPathsAsync(e);
            if (!_closed && paths.Length > 0)
            {
                _viewModel.NavigateToLibraryCommand.Execute(null);
                await _viewModel.Library.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _viewModel.Library.ReportImportError(LocalizationService.Format("Library_ImportErrorDropFormat", ex.Message));
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        _focusBeforeModal = null;
        SetRenderLoopAttached(false);
        _minimizedPlaybackTimer.Stop();
        _minimizedPlaybackTimer.Tick -= OnMinimizedPlaybackTimerTick;

        AppWindow.Changed -= OnAppWindowChanged;
        Activated -= OnWindowActivated;
        Closed -= OnWindowClosed;
        RootLayoutGrid.SizeChanged -= OnRootSizeChanged;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= OnXamlRootChanged;
            _subscribedXamlRoot = null;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.WakeRequested -= OnWakeRequested;
        _viewModel.ThemeChanged -= OnViewModelThemeChanged;
        _viewModel.ActiveTabChanged -= OnActiveTabChanged;
        _viewModel.LibrarySongPracticeStarted -= OnLibrarySongPracticeStarted;
        _viewModel.AutoFingeringDialogRequested -= OnAutoFingeringDialogRequested;
        _themeService.SystemTextScaleChanged -= OnSystemTextScaleChanged;
        _themeService.SystemContrastChanged -= OnSystemContrastChanged;
        _themeService.SystemColorsChanged -= OnSystemColorsChanged;
        LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;

        PracticeViewControl.ReleaseTouchKeys();
        PracticeViewControl.DisposeSkiaControls();
        ProgressViewControl.DisposeSkiaControls();

        _windowSubclass.Dispose();
        AppDiagnostics.SetPersistenceFlushCallback(null);
        _viewModel.Dispose();
        _themeService.Dispose();
        AppDiagnostics.Flush();
    }
}
