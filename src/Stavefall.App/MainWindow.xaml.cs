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
using Stavefall.App.Views;
using Windows.ApplicationModel.DataTransfer;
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
        if (!_closed)
        {
            StepAndRenderFrame();
            UpdateRenderLoopState();
        }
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
            EnqueueIfOpen(() =>
            {
                _viewModel.CompleteDeferredStartupOnUiThread();
                if (!string.IsNullOrWhiteSpace(_initialOpenFilePath))
                {
                    _ = _viewModel.OpenExternalSongFileAsync(_initialOpenFilePath);
                }
                UpdateRenderLoopState();
            }, DispatcherQueuePriority.Low);
        }
    }

    private void OnWin32MidiDeviceChanged() => EnqueueIfOpen(_viewModel.NotifyMidiDeviceChanged);

    private void OnWakeRequested()
    {
        if (_closed)
        {
            return;
        }
        if (_dispatcherQueue.HasThreadAccess)
        {
            PulseRenderLoop();
            return;
        }
        EnqueueIfOpen(PulseRenderLoop);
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
        if (_viewModel.IsPracticeActive && !_isMinimized)
        {
            PracticeViewControl.InvalidateCanvases();
        }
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
        else if (e.PropertyName is nameof(MainViewModel.IsCalibrationOpen) or nameof(MainViewModel.IsPostRunSummaryOpen) or nameof(MainViewModel.IsHelpOverlayOpen))
        {
            if (_viewModel.IsAnyModalOpen)
            {
                PracticeViewControl.ReleaseTouchKeys();
                FocusActiveModalOverlay();
            }
            UpdateRenderLoopState();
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
        if (_closed || _viewModel.IsAnyModalOpen)
        {
            return;
        }
        if (_viewModel.IsPracticeActive && _viewModel.Practice.CanRunAutoFingering)
        {
            _ = PracticeViewControl.OpenAutoFingeringDialogAsync();
        }
        else if (_viewModel.IsLibraryActive && _viewModel.Library.HasSelectedSong)
        {
            _ = LibraryViewControl.OpenAutoFingeringDialogAsync();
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
    private void OnRootActualThemeChanged(FrameworkElement sender, object args) => ApplyThemeAndContrast();
    private void OnSystemTextScaleChanged(double scaleFactor) => _viewModel.OnSystemTextScaleChanged(scaleFactor);
    private void OnSystemColorsChanged() => ApplyThemeAndContrast();

    private void OnSystemContrastChanged(ContrastColors? contrast)
    {
        _activeContrast = contrast;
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
            InputBadgeBorder.Height = InputBadgeBorder.MinHeight = captionH < 40.0 ? 28.0 : 32.0;
        }

        double rightInset = AppWindow.TitleBar.RightInset > 0 ? (AppWindow.TitleBar.RightInset / scale) + 8.0 : 146.0;
        double leftInset = AppWindow.TitleBar.LeftInset > 0 ? (AppWindow.TitleBar.LeftInset / scale) + 6.0 : 0.0;
        bool rtl = LocalizationService.Instance.IsRightToLeft;
        AppTitleBar.Padding = new Thickness(rtl ? Math.Round(rightInset) + 8.0 : 14.0 + Math.Round(leftInset), 0, 12, 0);
        TitleBarActionsPanel.Margin = new Thickness(0, 0, Math.Round(rtl ? (leftInset > 0.0 ? leftInset : 14.0) : rightInset), 0);
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateTitleBarInsets();
    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarInsets();
    private void OnStatusNoticeCloseClick(InfoBar sender, object args) => _viewModel.DismissStatusNoticeCommand.Execute(null);

    private void UpdateContentBorderForFlowDirection()
    {
        if (_closed)
        {
            return;
        }
        bool rtl = LocalizationService.Instance.IsRightToLeft;
        NavContentBorder.CornerRadius = rtl ? new CornerRadius(0, 8, 0, 0) : new CornerRadius(8, 0, 0, 0);
        NavContentBorder.BorderThickness = rtl ? new Thickness(0, 1, 1, 0) : new Thickness(1, 1, 0, 0);
    }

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
        UpdateTitleBarInsets();
        UpdateContentBorderForFlowDirection();
        ViewLayoutHelpers.RefreshComboBoxItemTemplate(HeaderOutputModeComboBox);
    }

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
        EnqueueIfOpen(() =>
        {
            if (activeModal.Overlay.Visibility == Visibility.Visible)
            {
                Control? focusTarget = activeModal.Overlay.FindName(activeModal.PrimaryButtonName) as Control ?? activeModal.Overlay as Control;
                _ = focusTarget?.Focus(FocusState.Pointer);
            }
        }, DispatcherQueuePriority.Low);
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
            IsCalibrationCancelOrSaveFocused(focused)))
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

    private void OnRootKeyUp(object sender, KeyRoutedEventArgs e)
    {
        AppKey key = WinUiKeyMapper.ToAppKey(e.Key);
        if (key == AppKey.None)
        {
            return;
        }
        object? focused = RootLayoutGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;
        if (_viewModel.HandleKeyUp(key, WinUiKeyMapper.IsTextInputFocused(focused), WinUiKeyMapper.ToPhysicalKey(e)))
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
        => ViewLayoutHelpers.HandleSongDragOver(e, "Import MIDI or MusicXML to Stavefall Library");

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }
        e.Handled = true;
        try
        {
            string[] paths = await ViewLayoutHelpers.ExtractDroppedPathsAsync(e);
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
        PracticeViewControl.ReleaseOffscreenCaches();
        ProgressViewControl.ReleaseOffscreenCaches();

        _windowSubclass.Dispose();
        AppDiagnostics.SetPersistenceFlushCallback(null);
        _viewModel.Dispose();
        _themeService.Dispose();
        AppDiagnostics.Flush();
    }
}
