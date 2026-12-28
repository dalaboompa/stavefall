using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI;

namespace Stavefall.App;

/// <summary>Main application window hosting the Fluent 2 navigation shell, MIDI bar, VSync render loop, and overlays.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WinUI Window lifetime is managed by the Closed event, which deterministically disposes _windowSubclass and view models.")]
public sealed partial class MainWindow : Window
{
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
        ApplyThemeAndContrast();
        UpdateTitleBarInsets();
        UpdateContentBorderForFlowDirection();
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
        if (_closed)
        {
            return;
        }
        StepAndRenderFrame();
        UpdateRenderLoopState();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        RootLayoutGrid.Loaded -= OnRootLoaded;
        if (RootLayoutGrid.XamlRoot is { } xamlRoot && !ReferenceEquals(_subscribedXamlRoot, xamlRoot))
        {
            _subscribedXamlRoot = xamlRoot;
            _subscribedXamlRoot.Changed += OnXamlRootChanged;
        }
        ApplyThemeAndContrast();
        UpdateTitleBarInsets();
        UpdateContentBorderForFlowDirection();
        DisableSplitViewPaneTransitions();
        _ = RootNavView.Focus(FocusState.Pointer);

#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordWindowLoaded();
        BenchmarkHook.OnWindowOpened(this);
#endif

        if (!_deferredStartupDone)
        {
            _deferredStartupDone = true;
            _ = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_closed)
                {
                    _viewModel.CompleteDeferredStartupOnUiThread();
                    if (!string.IsNullOrWhiteSpace(_initialOpenFilePath))
                    {
                        _ = _viewModel.OpenExternalSongFileAsync(_initialOpenFilePath);
                    }
                    UpdateRenderLoopState();
                }
            });
        }
    }

    private void OnWin32MidiDeviceChanged()
    {
        if (_closed)
        {
            return;
        }
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed)
            {
                _viewModel.NotifyMidiDeviceChanged();
            }
        });
    }

    private void OnWakeRequested()
    {
        if (_closed)
        {
            return;
        }
        if (_dispatcherQueue.HasThreadAccess)
        {
            StepAndRenderFrame();
            UpdateRenderLoopState();
            return;
        }
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed)
            {
                StepAndRenderFrame();
                UpdateRenderLoopState();
            }
        });
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        if (_closed || _isMinimized)
        {
            DetachRenderLoop();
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
            DetachRenderLoop();
        }
    }

    private void StepAndRenderFrame()
    {
        _viewModel.StepFrame(_viewModel.Clock.NowTicks);
        if (_viewModel.IsPracticeActive && !_isMinimized)
        {
            PracticeViewControl.InvalidateCanvases();
        }
    }

    private void UpdateRenderLoopState()
    {
        if (_closed)
        {
            DetachRenderLoop();
            _minimizedPlaybackTimer.Stop();
            return;
        }

        bool shouldRun = _viewModel.ShouldContinueRendering();
        if (_isMinimized)
        {
            DetachRenderLoop();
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
        if (shouldRun)
        {
            AttachRenderLoop();
        }
        else
        {
            DetachRenderLoop();
        }
    }

    private void AttachRenderLoop()
    {
        if (!_renderLoopAttached)
        {
            _renderLoopAttached = true;
            CompositionTarget.Rendering += OnCompositionRendering;
        }
    }

    private void DetachRenderLoop()
    {
        if (_renderLoopAttached)
        {
            _renderLoopAttached = false;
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
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Title):
                Title = _viewModel.Title;
                break;

            case nameof(MainViewModel.IsCalibrationOpen):
            case nameof(MainViewModel.IsPostRunSummaryOpen):
            case nameof(MainViewModel.IsHelpOverlayOpen):
                if (_viewModel.IsAnyModalOpen)
                {
                    PracticeViewControl.ReleaseTouchKeys();
                    FocusActiveModalOverlay();
                }
                UpdateRenderLoopState();
                break;
        }
    }

    private void OnActiveTabChanged()
    {
        if (_closed)
        {
            return;
        }

        SyncNavigationSelection();
        if (!_viewModel.IsPracticeActive)
        {
            PracticeViewControl.ReleaseTouchKeys();
        }
        if (_viewModel.IsProgressActive)
        {
            ProgressViewControl.InvalidateChart();
        }
        UpdateRenderLoopState();

        // Defer offscreen cache disposal past the navigation frame so WinUI's selection indicator
        // slides smoothly without a synchronous cache-teardown stall.
        _ = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed)
            {
                return;
            }
            if (!_viewModel.IsPracticeActive)
            {
                PracticeViewControl.ReleaseOffscreenCaches();
            }
            if (!_viewModel.IsProgressActive)
            {
                ProgressViewControl.ReleaseOffscreenCaches();
            }
        });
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
        if (_closed || _viewModel.IsAnyModalOpen)
        {
            return;
        }
        if (_viewModel.IsPracticeActive && _viewModel.Practice.HasLoadedSong)
        {
            _ = PracticeViewControl.OpenAutoFingeringDialogAsync();
        }
        else if (_viewModel.IsLibraryActive && _viewModel.Library.HasSelectedSong)
        {
            _ = LibraryViewControl.OpenAutoFingeringDialogAsync();
        }
    }

    private void SyncNavigationSelection()
    {
        NavigationViewItem target = _viewModel.IsPracticeActive
            ? NavPracticeItem
            : _viewModel.IsProgressActive
                ? NavProgressItem
                : _viewModel.IsSettingsActive
                    ? NavSettingsItem
                    : NavLibraryItem;

        if (!ReferenceEquals(RootNavView.SelectedItem, target))
        {
            RootNavView.SelectedItem = target;
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is not string tag)
        {
            return;
        }
        switch (tag)
        {
            case "Library":
                if (!_viewModel.IsLibraryActive)
                {
                    _viewModel.NavigateToLibraryCommand.Execute(null);
                }
                break;
            case "Practice":
                if (!_viewModel.IsPracticeActive)
                {
                    _viewModel.NavigateToPracticeCommand.Execute(null);
                }
                break;
            case "Progress":
                if (!_viewModel.IsProgressActive)
                {
                    _viewModel.NavigateToProgressCommand.Execute(null);
                }
                break;
            case "Settings":
                if (!_viewModel.IsSettingsActive)
                {
                    _viewModel.NavigateToSettingsCommand.Execute(null);
                }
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

    private void OnRootActualThemeChanged(FrameworkElement sender, object args) => ApplyThemeAndContrast();

    private void OnSystemTextScaleChanged(double scaleFactor) => _viewModel.OnSystemTextScaleChanged(scaleFactor);

    private void OnSystemContrastChanged(ContrastColors? contrast)
    {
        _activeContrast = contrast;
        ApplyThemeAndContrast();
    }

    private void OnSystemColorsChanged() => ApplyThemeAndContrast();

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
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (contrast is not null)
        {
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            return;
        }

        if (isDark)
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(0xE4, 0x00, 0x00, 0x00);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x0E, 0x00, 0x00, 0x00);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(0x9E, 0x00, 0x00, 0x00);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x08, 0x00, 0x00, 0x00);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(0x70, 0x00, 0x00, 0x00);
        }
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

        double captionHeightDips = AppWindow.TitleBar.Height > 0
            ? Math.Round(AppWindow.TitleBar.Height / scale)
            : 48.0;
        if (captionHeightDips >= 32.0)
        {
            TitleBarRow.Height = new GridLength(captionHeightDips);
            double badgeHeight = captionHeightDips < 40.0 ? 28.0 : 32.0;
            InputBadgeBorder.Height = badgeHeight;
            InputBadgeBorder.MinHeight = badgeHeight;
        }

        double rightInsetDips = AppWindow.TitleBar.RightInset > 0
            ? (AppWindow.TitleBar.RightInset / scale) + 8.0
            : 146.0;
        double leftInsetDips = AppWindow.TitleBar.LeftInset > 0
            ? (AppWindow.TitleBar.LeftInset / scale) + 6.0
            : 0.0;

        if (LocalizationService.Instance.IsRightToLeft)
        {
            // Under FlowDirection.RightToLeft, Grid.Column="0" (AppTitleBar) moves to physical top-right under
            // the OS caption buttons (RightInset), while TitleBarActionsPanel moves to physical top-left.
            AppTitleBar.Padding = new Thickness(Math.Round(rightInsetDips) + 8.0, 0, 12, 0);
            TitleBarActionsPanel.Margin = new Thickness(0, 0, Math.Round(leftInsetDips > 0.0 ? leftInsetDips : 14.0), 0);
        }
        else
        {
            AppTitleBar.Padding = new Thickness(14.0 + Math.Round(leftInsetDips), 0, 12, 0);
            TitleBarActionsPanel.Margin = new Thickness(0, 0, Math.Round(rightInsetDips), 0);
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarInsets();

    private void UpdateContentBorderForFlowDirection()
    {
        if (_closed)
        {
            return;
        }
        bool isRtl = LocalizationService.Instance.IsRightToLeft;
        NavContentBorder.CornerRadius = isRtl ? new CornerRadius(0, 8, 0, 0) : new CornerRadius(8, 0, 0, 0);
        NavContentBorder.BorderThickness = isRtl ? new Thickness(0, 1, 1, 0) : new Thickness(1, 1, 0, 0);
    }

    private void DisableSplitViewPaneTransitions()
    {
        // WinUI 3 SplitView's default CompactInline VisualTransitions snap the pane column width immediately while
        // translating ContentRoot by +/-168 DIP over 200ms, causing a visible gap/clipping glitch during collapse and
        // expand. Clearing DisplayModeStates transitions makes inline pane toggling resize content atomically.
        ClearVisualStateTransitions(RootNavView, "PaneOverlayGroup");
        SplitView? splitView = FindVisualDescendant<SplitView>(RootNavView);
        if (splitView is not null)
        {
            _ = splitView.ApplyTemplate();
            ClearVisualStateTransitions(splitView, "DisplayModeStates");
        }
    }

    private static void ClearVisualStateTransitions(FrameworkElement control, string groupName)
    {
        if (VisualTreeHelper.GetChildrenCount(control) <= 0)
        {
            return;
        }
        if (VisualTreeHelper.GetChild(control, 0) is not FrameworkElement templateRoot)
        {
            return;
        }
        foreach (VisualStateGroup group in VisualStateManager.GetVisualStateGroups(templateRoot))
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
            if (child is T match)
            {
                return match;
            }
            T? nested = FindVisualDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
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
        UpdateTitleBarInsets();
        UpdateContentBorderForFlowDirection();
        DataTemplate? outputTemplate = HeaderOutputModeComboBox.ItemTemplate;
        if (outputTemplate is not null)
        {
            HeaderOutputModeComboBox.ItemTemplate = null;
            HeaderOutputModeComboBox.ItemTemplate = outputTemplate;
        }
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInsets();

    private void OnStatusNoticeCloseClick(InfoBar sender, object args)
        => _viewModel.DismissStatusNoticeCommand.Execute(null);

    private void FocusActiveModalOverlay()
    {
        (FrameworkElement Overlay, string PrimaryButtonName)? modal = _viewModel.IsCalibrationOpen
            ? (CalibrationOverlay, "StartCalibrationButton")
            : _viewModel.IsPostRunSummaryOpen
                ? (PostRunSummaryOverlay, "SummaryPracticeAgainButton")
                : _viewModel.IsHelpOverlayOpen
                    ? (HelpOverlay, "CloseHelpOverlayButton")
                    : null;
        if (modal is not { } activeModal)
        {
            return;
        }
        _ = _dispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && activeModal.Overlay.Visibility == Visibility.Visible)
            {
                Control? focusTarget = activeModal.Overlay.FindName(activeModal.PrimaryButtonName) as Control
                    ?? activeModal.Overlay as Control;
                _ = focusTarget?.Focus(FocusState.Pointer);
            }
        });
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        AppKey key = WinUiKeyMapper.ToAppKey(e.Key);
        if (key == AppKey.None)
        {
            return;
        }
        AppKeyModifiers mods = WinUiKeyMapper.ReadCurrentModifiers();
        AppPhysicalKey physical = WinUiKeyMapper.ToPhysicalKey(e);
        object? focused = RootLayoutGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;
        bool isTextInput = WinUiKeyMapper.IsTextInputFocused(focused);
        bool isInteractive = WinUiKeyMapper.IsInteractiveControlFocused(focused);

        if (_viewModel.IsAnyModalOpen && !IsModalScrollExcludedControlFocused(focused) && TryScrollActiveModalOverlay(key, mods))
        {
            e.Handled = true;
            return;
        }

        bool isCalibrationCancelOrSaveFocused = IsCalibrationCancelOrSaveFocused(focused);
        if (_viewModel.HandleKeyDown(key, mods, isTextInput, physical, isInteractive, isCalibrationCancelOrSaveFocused))
        {
            e.Handled = true;
            UpdateRenderLoopState();
        }
    }

    private bool TryScrollActiveModalOverlay(AppKey key, AppKeyModifiers mods)
    {
        ScrollViewer? scrollViewer = _viewModel.IsHelpOverlayOpen
            ? HelpOverlay.FindName("HelpOverlayScrollViewer") as ScrollViewer
            : _viewModel.IsCalibrationOpen
                ? CalibrationOverlay.FindName("CalibrationScrollViewer") as ScrollViewer
                : _viewModel.IsPostRunSummaryOpen
                    ? PostRunSummaryOverlay.FindName("SummaryScrollViewer") as ScrollViewer
                    : null;

        if (scrollViewer is null)
        {
            return false;
        }
        if (!KeyboardInputRouter.TryComputeModalScrollOffset(
            key, mods, scrollViewer.VerticalOffset, scrollViewer.ViewportHeight, scrollViewer.ScrollableHeight, out double targetOffset))
        {
            return false;
        }

        _ = scrollViewer.ChangeView(horizontalOffset: null, verticalOffset: targetOffset, zoomFactor: null);
        return true;
    }

    private static bool IsModalScrollExcludedControlFocused(object? focused)
    {
        for (DependencyObject? cur = focused as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TextBox or NumberBox or Slider or ComboBox or ComboBoxItem)
            {
                return true;
            }
        }
        return false;
    }

    private bool IsCalibrationCancelOrSaveFocused(object? focused)
    {
        if (!_viewModel.IsCalibrationOpen || focused is not DependencyObject focusedObj)
        {
            return false;
        }
        DependencyObject? cancelBtn = CalibrationOverlay.FindName("CancelCalibrationButton") as DependencyObject;
        DependencyObject? saveBtn = CalibrationOverlay.FindName("SaveCalibrationButton") as DependencyObject;
        for (DependencyObject? cur = focusedObj; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, cancelBtn) || ReferenceEquals(cur, saveBtn))
            {
                return true;
            }
        }
        return false;
    }

    private void OnRootKeyUp(object sender, KeyRoutedEventArgs e)
    {
        AppKey key = WinUiKeyMapper.ToAppKey(e.Key);
        if (key == AppKey.None)
        {
            return;
        }
        AppPhysicalKey physical = WinUiKeyMapper.ToPhysicalKey(e);
        object? focused = RootLayoutGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;
        bool isTextInput = WinUiKeyMapper.IsTextInputFocused(focused);

        if (_viewModel.HandleKeyUp(key, isTextInput, physical))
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
            PracticeViewControl.InvalidateCanvases();
        }
        UpdateRenderLoopState();
    }

    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Import MIDI or MusicXML to Stavefall Library";
            e.DragUIOverride.IsCaptionVisible = true;
            e.Handled = true;
        }
    }

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        try
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            string[] paths = items.OfType<StorageFile>()
                .Select(static f => f.Path)
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (paths.Length > 0)
            {
                _viewModel.NavigateToLibraryCommand.Execute(null);
                await _viewModel.Library.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            _viewModel.Library.ReportImportError($"Could not import dropped file(s): {ex.Message}");
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_closed)
        {
            return;
        }
        _closed = true;
        DetachRenderLoop();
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
        PracticeViewControl.ReleaseOffscreenCaches();
        ProgressViewControl.ReleaseOffscreenCaches();

        _windowSubclass.Dispose();
        AppDiagnostics.SetPersistenceFlushCallback(null);
        _viewModel.Dispose();
        _themeService.Dispose();
        AppDiagnostics.Flush();
    }
}
