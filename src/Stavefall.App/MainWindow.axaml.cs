using System.ComponentModel;
using System.Runtime;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App;

/// <summary>Primary desktop window hosting the Stavefall UI, Win32 hotplug hook, keyboard routing, and idle-aware loop.</summary>
public partial class MainWindow : Window
{
    private const double CompactNavBreakpointDips = 900.0;

    private readonly Action<TimeSpan> _onAnimationFrameCallback;
    private readonly Action _backgroundWakeCallback, _deferredStartupCallback, _deferredCompactCallback;
    private MainViewModel? _boundVm;
    private LibraryView? _libraryWorkspace;
    private ProgressView? _progressWorkspace;
    private SettingsView? _settingsWorkspace;
    private Win32Properties.CustomWndProcHookCallback? _wndProcCallback;
    private DispatcherTimer? _minimizedLookaheadTimer, _postSongCompactTimer;
    private WeakReference<Control>? _preModalFocus;
    private string? _preModalFocusName;
    private UserControl? _activeModalOverlay;
    private bool _workspacesSuspendedForModal, _wasAnyModalOpen, _framePending, _isClosed, _hasAppliedClamp, _isCompactNav, _compactionScheduled, _skiaPurgedSinceLastCompaction, _rearmPostSongCompact;
    private IInputPane? _subscribedInputPane;

    static MainWindow() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="MainWindow"/>.</summary>
    public MainWindow()
    {
        InitializeComponent();
        _onAnimationFrameCallback = OnAnimationFrame;
        _backgroundWakeCallback = HandleBackgroundWakeOnUiThread;
        _deferredStartupCallback = CompleteDeferredStartupCallback;
        _deferredCompactCallback = RunDeferredCompactCallback;
        Activated += OnWindowActivated;
        Deactivated += OnWindowDeactivated;
        GotFocus += OnWindowGotFocus;
        LayoutUpdated += OnWindowLayoutUpdated;
        Loaded += OnWindowLoaded;
        SizeChanged += OnWindowSizeChanged;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        Win32WindowHelper.PreClampDefaultFrameBeforeShow(this);
    }

    internal int DeferredCompactionCount
    {
        get; private set;
    }

    /// <inheritdoc />
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _isClosed = false;
        IdleAwareRenderTimer.PulseIfBound(700);
        AttachViewModel(DataContext as MainViewModel);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        if (Application.Current?.PlatformSettings is { } platformSettings)
        {
            platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
        }
        SyncContrastTheme();
        if (OperatingSystem.IsWindows() && _wndProcCallback is null)
        {
            _wndProcCallback = OnWin32WndProc;
            Win32Properties.AddWndProcHookCallback(this, _wndProcCallback);
        }
        if (_boundVm is not null)
        {
            _boundVm.SyncEffectiveTheme(ActualThemeVariant);
            ApplyThemeToViews(_boundVm.IsDarkTheme);
            if (_boundVm.ShouldContinueRendering())
            {
                ScheduleRenderFrame();
            }
        }
        if (!_hasAppliedClamp && OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is IntPtr hwnd && hwnd != IntPtr.Zero)
        {
            _hasAppliedClamp = true;
            Win32WindowHelper.ClampInitialFrameToWorkingArea(this, hwnd);
        }
        ApplyUiScale(Bounds.Width > 0 ? Bounds.Width : Width, Bounds.Height > 0 ? Bounds.Height : Height);
        ApplyNativeWindowChrome();
        SyncModalFocusState();
        if (FocusManager?.GetFocusedElement() is null)
        {
            Activate();
            Focus();
        }
#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.OnWindowOpened(this);
#endif
        if (_boundVm is not null)
        {
            Dispatcher.UIThread.Post(_deferredStartupCallback, DispatcherPriority.Background);
        }
    }

    private void CompleteDeferredStartupCallback()
    {
        if (!_isClosed)
        {
            IdleAwareRenderTimer.PulseIfBound(450);
            _boundVm?.CompleteDeferredStartupOnUiThread();
            ScheduleDeferredCompact();
        }
    }

    private void RunDeferredCompactCallback()
    {
        _compactionScheduled = false;
        _skiaPurgedSinceLastCompaction = false;
        if (_isClosed)
        {
            return;
        }
        SKGraphics.PurgeAllCaches();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime && (DeferredCompactionCount == 0 || Environment.WorkingSet >= 128L * 1024 * 1024))
        {
            Win32WindowHelper.TrimWorkingSet();
        }
        DeferredCompactionCount++;
    }

    private void PurgeSkiaAndCompactGc()
    {
        if (!_skiaPurgedSinceLastCompaction)
        {
            SKGraphics.PurgeAllCaches();
        }
        ScheduleDeferredCompact();
        _skiaPurgedSinceLastCompaction = _compactionScheduled;
    }
    private void ScheduleDeferredCompact()
    {
        if (!_isClosed && !_compactionScheduled && Application.Current is not null)
        {
            _compactionScheduled = true;
            Dispatcher.UIThread.Post(_deferredCompactCallback, DispatcherPriority.Background);
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_isClosed)
        {
            return;
        }
        IdleAwareRenderTimer.PulseIfBound();
        if (change.Property == ActualTransparencyLevelProperty)
        {
            ApplyNativeWindowChrome();
        }
        else if (change.Property == WindowStateProperty)
        {
            SyncMinimizedLookaheadTimer();
        }
    }

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (!_isClosed)
        {
            AttachViewModel(DataContext as MainViewModel);
        }
    }

    private void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        ApplyNativeWindowChrome();
        if (FocusManager?.GetFocusedElement() is null)
        {
            Focus();
        }
#if STAVEFALL_BENCHMARK_HOOK
        BenchmarkHook.RecordWindowLoaded();
#endif
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (!_isClosed)
        {
            IdleAwareRenderTimer.PulseIfBound();
        }
    }
    private void OnWindowLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_isClosed)
        {
            IdleAwareRenderTimer.PulseIfBound();
        }
    }
    private void OnWindowPointerActivity(object? sender, PointerEventArgs e)
    {
        if (!_isClosed)
        {
            IdleAwareRenderTimer.PulseIfBound();
        }
    }
    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        _boundVm?.ReleaseKeyboardNotes();
        PracticeWorkspace.ReleaseTouchKeys();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        UnsubscribeInputPane();
        StopMinimizedLookaheadTimer();
        if (_postSongCompactTimer is not null)
        {
            _postSongCompactTimer.Stop();
            _postSongCompactTimer.Tick -= OnPostSongCompactTick;
            _postSongCompactTimer = null;
        }
        Activated -= OnWindowActivated;
        LayoutUpdated -= OnWindowLayoutUpdated;
        Loaded -= OnWindowLoaded;
        SizeChanged -= OnWindowSizeChanged;
        Deactivated -= OnWindowDeactivated;
        GotFocus -= OnWindowGotFocus;
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        if (Application.Current?.PlatformSettings is { } platformSettings)
        {
            platformSettings.ColorValuesChanged -= OnPlatformColorValuesChanged;
        }
        if (OperatingSystem.IsWindows() && _wndProcCallback is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(this, _wndProcCallback);
            _wndProcCallback = null;
        }
        IDisposable? disposableVm = _boundVm ?? DataContext as IDisposable;
        DetachViewModel();
        disposableVm?.Dispose();
        UnloadContent(PostRunSummaryOverlay);
        UnloadContent(CalibrationOverlay);
        UnloadContent(HelpOverlay);
        PracticeWorkspace.DataContext = null;
        PracticeWorkspace.DisposeResources();
        UnloadWorkspaces();
        UiaPeerCleanupHelper.ReleaseDetachedPeers(this, PracticeWorkspace);
        SKGraphics.PurgeAllCaches();
        base.OnClosed(e);
    }

    private void AttachViewModel(MainViewModel? vm)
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
        _boundVm.WakeRequested += OnViewModelWakeRequested;
        _boundVm.ThemeChanged += OnViewModelThemeChanged;
        _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        _boundVm.Practice.ViewModeChanged += OnPracticeViewModeChanged;
        _boundVm.Practice.ScoreChanged += OnPracticeScoreChanged;
        _boundVm.SyncEffectiveTheme(ActualThemeVariant);
        ApplyThemeToViews(_boundVm.IsDarkTheme);
        ApplyNativeWindowChrome();
        SyncLazyContentLifecycle();
        SyncModalFocusState();
    }

    private void DetachViewModel()
    {
        if (_boundVm is null)
        {
            return;
        }
        _boundVm.WakeRequested -= OnViewModelWakeRequested;
        _boundVm.ThemeChanged -= OnViewModelThemeChanged;
        _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        _boundVm.Practice.ViewModeChanged -= OnPracticeViewModeChanged;
        _boundVm.Practice.ScoreChanged -= OnPracticeScoreChanged;
        _boundVm = null;
        _activeModalOverlay = null;
        _wasAnyModalOpen = false;
    }

    private void OnWindowGotFocus(object? sender, GotFocusEventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (_subscribedInputPane is null && KeyboardInputRouter.IsTextInputFocused(e.Source as IInputElement))
        {
            SubscribeInputPane();
        }
    }
    private void OnPracticeScoreChanged(QuantizedScore? _)
    {
        ScheduleDeferredCompact();
        ArmPostSongCompact();
    }

    private void ArmPostSongCompact()
    {
        if (_isClosed || Application.Current is null)
        {
            return;
        }
        _rearmPostSongCompact = true;
        if (_postSongCompactTimer is null)
        {
            _postSongCompactTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1500), DispatcherPriority.Normal, OnPostSongCompactTick);
        }
        _postSongCompactTimer.Stop();
        _postSongCompactTimer.Start();
    }

    private void OnPostSongCompactTick(object? sender, EventArgs e)
    {
        _postSongCompactTimer?.Stop();
        RunDeferredCompactCallback();
        if (_rearmPostSongCompact && !_isClosed && _postSongCompactTimer is not null)
        {
            _rearmPostSongCompact = false;
            _postSongCompactTimer.Start();
        }
    }

    private void ApplyThemeToViews(bool isDark)
    {
        ContrastColors? contrast = _boundVm?.ActiveContrast;
        PracticeWorkspace.ApplyTheme(isDark, contrast);
        _progressWorkspace?.ApplyTheme(isDark, contrast);
    }

    /// <summary>Reads the platform contrast preference and hands the system colours to the view model.</summary>
    private void SyncContrastTheme()
    {
        if (_boundVm is null || Application.Current?.PlatformSettings is not { } settings)
        {
            return;
        }
        _boundVm.ApplyContrastColors(ContrastColors.FromPlatform(settings.GetColorValues()));
    }

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues e)
    {
        if (!_isClosed)
        {
            _boundVm?.ApplyContrastColors(ContrastColors.FromPlatform(e));
        }
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (_boundVm is not null)
        {
            _boundVm.SyncEffectiveTheme(ActualThemeVariant);
            ApplyThemeToViews(_boundVm.IsDarkTheme);
        }
        ApplyNativeWindowChrome();
    }

    private void OnViewModelThemeChanged()
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (_boundVm is not null)
        {
            ApplyThemeToViews(_boundVm.IsDarkTheme);
        }
        ApplyNativeWindowChrome();
    }
    private void OnPracticeViewModeChanged(PracticeViewMode mode)
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (mode == PracticeViewMode.FallingNotes)
        {
            SKGraphics.PurgeAllCaches();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosed || _boundVm is null)
        {
            return;
        }
        IdleAwareRenderTimer.PulseIfBound();
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsHelpOverlayOpen):
                HandleOverlayPropertyChanged(HelpOverlay, _boundVm.IsHelpOverlayOpen, static () => new ShortcutsHelpOverlay());
                break;
            case nameof(MainViewModel.IsCalibrationOpen):
                HandleOverlayPropertyChanged(CalibrationOverlay, _boundVm.IsCalibrationOpen, static () => new CalibrationDialog());
                break;
            case nameof(MainViewModel.IsPostRunSummaryOpen):
                HandleOverlayPropertyChanged(PostRunSummaryOverlay, _boundVm.IsPostRunSummaryOpen, static () => new PostRunSummaryView());
                break;
            case nameof(MainViewModel.IsAnyModalOpen):
                SyncModalFocusState();
                break;
            case nameof(MainViewModel.UiScale):
                ApplyUiScale(Bounds.Width, Bounds.Height);
                break;
            case nameof(MainViewModel.IsLibraryActive):
                SyncWorkspaceLifecycle(ref _libraryWorkspace, _boundVm.IsLibraryActive, _boundVm.Library, "LibraryWorkspace", 0);
                break;
            case nameof(MainViewModel.IsProgressActive):
                SyncWorkspaceLifecycle(ref _progressWorkspace, _boundVm.IsProgressActive, _boundVm.Progress, "ProgressWorkspace", -1);
                break;
            case nameof(MainViewModel.IsSettingsActive):
                SyncWorkspaceLifecycle(ref _settingsWorkspace, _boundVm.IsSettingsActive, _boundVm.Settings, "SettingsWorkspace", -1);
                break;
            case nameof(MainViewModel.IsPracticeActive):
                if (!_boundVm.IsPracticeActive)
                {
                    PracticeWorkspace.ReleaseOffscreenCaches();
                    PurgeSkiaAndCompactGc();
                }
                else
                {
                    PracticeWorkspace.RequestGpuCachePurge();
                    ScheduleDeferredCompact();
                    ArmPostSongCompact();
                }
                break;
        }
    }

    private void SyncLazyContentLifecycle()
    {
        if (_boundVm is null)
        {
            return;
        }
        _workspacesSuspendedForModal = _boundVm.IsAnyModalOpen;
        if (_workspacesSuspendedForModal)
        {
            SuspendWorkspacesForModal();
        }
        else
        {
            ResumeWorkspacesAfterModal();
        }
        SyncOverlayLifecycle(PostRunSummaryOverlay, _boundVm.IsPostRunSummaryOpen, static () => new PostRunSummaryView());
        SyncOverlayLifecycle(CalibrationOverlay, _boundVm.IsCalibrationOpen, static () => new CalibrationDialog());
        SyncOverlayLifecycle(HelpOverlay, _boundVm.IsHelpOverlayOpen, static () => new ShortcutsHelpOverlay());
    }

    private void HandleOverlayPropertyChanged(UserControl host, bool isActive, Func<UserControl> factory)
    {
        if (_boundVm is null)
        {
            return;
        }
        if (isActive)
        {
            if (!_wasAnyModalOpen)
            {
                CapturePreModalFocusIfNeeded();
            }
            if (!_workspacesSuspendedForModal)
            {
                _workspacesSuspendedForModal = true;
                SuspendWorkspacesForModal();
            }
            PracticeWorkspace.ReleaseOffscreenCaches();
            PurgeSkiaAndCompactGc();
            SyncOverlayLifecycle(host, true, factory);
        }
        else
        {
            SyncOverlayLifecycle(host, false, factory);
            if (!_boundVm.IsAnyModalOpen && _workspacesSuspendedForModal)
            {
                _workspacesSuspendedForModal = false;
                ResumeWorkspacesAfterModal();
            }
            UiaPeerCleanupHelper.ReleaseDetachedPeers(this, host);
            PurgeSkiaAndCompactGc();
        }
        SyncModalFocusState();
    }

    private void SuspendWorkspacesForModal()
    {
        bool changed = false;
        if (_libraryWorkspace is not null && WorkspaceHostGrid.Children.Remove(_libraryWorkspace))
        {
            changed = true;
        }
        if (_progressWorkspace is not null)
        {
            _progressWorkspace.ReleaseOffscreenCaches();
            if (WorkspaceHostGrid.Children.Remove(_progressWorkspace))
            {
                changed = true;
            }
        }
        if (_settingsWorkspace is not null && WorkspaceHostGrid.Children.Remove(_settingsWorkspace))
        {
            changed = true;
        }
        if (changed)
        {
            RebuildMainNameScope();
        }
    }

    private void ResumeWorkspacesAfterModal()
    {
        if (_boundVm is null)
        {
            return;
        }
        bool changed = SyncWorkspace(ref _libraryWorkspace, _boundVm.IsLibraryActive, _boundVm.Library, "LibraryWorkspace", 0, purge: false);
        changed |= SyncWorkspace(ref _progressWorkspace, _boundVm.IsProgressActive, _boundVm.Progress, "ProgressWorkspace", -1, purge: false);
        changed |= SyncWorkspace(ref _settingsWorkspace, _boundVm.IsSettingsActive, _boundVm.Settings, "SettingsWorkspace", -1, purge: false);
        if (changed)
        {
            RebuildMainNameScope();
        }
    }

    private void SyncWorkspaceLifecycle<TView>(ref TView? slot, bool isActive, object dataContext, string name, int insertIndex) where TView : UserControl, new()
    {
        if (SyncWorkspace(ref slot, isActive, dataContext, name, insertIndex, purge: true))
        {
            RebuildMainNameScope();
            ScheduleDeferredCompact();
        }
    }

    private bool SyncWorkspace<TView>(ref TView? slot, bool isActive, object dataContext, string name, int insertIndex, bool purge) where TView : UserControl, new()
    {
        if (_boundVm is null)
        {
            return false;
        }
        if (isActive)
        {
            if (_workspacesSuspendedForModal)
            {
                return false;
            }
            if (slot is null)
            {
                slot = new TView { Name = name, DataContext = dataContext };
                if (slot is ProgressView pv)
                {
                    pv.ApplyTheme(_boundVm.IsDarkTheme);
                }
                if (insertIndex >= 0)
                {
                    WorkspaceHostGrid.Children.Insert(insertIndex, slot);
                }
                else
                {
                    WorkspaceHostGrid.Children.Add(slot);
                }
                return true;
            }
            if (!WorkspaceHostGrid.Children.Contains(slot))
            {
                if (slot is ProgressView pv)
                {
                    pv.ApplyTheme(_boundVm.IsDarkTheme);
                }
                if (insertIndex >= 0)
                {
                    WorkspaceHostGrid.Children.Insert(insertIndex, slot);
                }
                else
                {
                    WorkspaceHostGrid.Children.Add(slot);
                }
                return true;
            }
        }
        else if (slot is not null)
        {
            TView unloaded = slot;
            if (unloaded is ProgressView pv)
            {
                pv.ReleaseOffscreenCaches();
            }
            WorkspaceHostGrid.Children.Remove(unloaded);
            unloaded.DataContext = null;
            slot = null;
            UiaPeerCleanupHelper.ReleaseDetachedPeers(this, unloaded);
            if (purge)
            {
                PurgeSkiaAndCompactGc();
            }
            return true;
        }
        return false;
    }

    private void UnloadWorkspaces()
    {
        bool changed = UnloadSingleWorkspace(ref _libraryWorkspace);
        changed |= UnloadSingleWorkspace(ref _progressWorkspace);
        changed |= UnloadSingleWorkspace(ref _settingsWorkspace);
        if (changed)
        {
            RebuildMainNameScope();
        }
    }

    private bool UnloadSingleWorkspace<TView>(ref TView? slot) where TView : UserControl
    {
        if (slot is null)
        {
            return false;
        }
        TView unloaded = slot;
        if (unloaded is ProgressView pv)
        {
            pv.ReleaseOffscreenCaches();
        }
        WorkspaceHostGrid.Children.Remove(unloaded);
        unloaded.DataContext = null;
        slot = null;
        UiaPeerCleanupHelper.ReleaseDetachedPeers(this, unloaded);
        return true;
    }

    private void RebuildMainNameScope()
    {
        var scope = new NameScope();
        Control[] named =
        [
            AppZoomHost, MainShellGrid, NavigationPane, NavLibraryButton, NavPracticeButton, NavProgressButton, NavSettingsButton,
            HelpButton, HeaderBar, InputDeviceComboBox, InputBadgeBorder, InputBadgeTextBlock, RetryMidiButton,
            OutputModeComboBox, OutputWarningBorder, PcPianoToggleButton, ThemeComboBox, WorkspaceHostGrid,
            PracticeWorkspace, PostRunSummaryOverlay, CalibrationOverlay, HelpOverlay
        ];
        foreach (Control c in named)
        {
            if (!string.IsNullOrEmpty(c.Name))
            {
                scope.Register(c.Name, c);
            }
        }
        RegisterIfActive(scope, _libraryWorkspace, "LibraryWorkspace");
        RegisterIfActive(scope, _progressWorkspace, "ProgressWorkspace");
        RegisterIfActive(scope, _settingsWorkspace, "SettingsWorkspace");
        scope.Complete();
        NameScope.SetNameScope(this, scope);
    }

    private void RegisterIfActive(NameScope scope, UserControl? view, string name)
    {
        if (view is not null && WorkspaceHostGrid.Children.Contains(view))
        {
            scope.Register(name, view);
        }
    }

    private static void SyncOverlayLifecycle(UserControl host, bool isActive, Func<UserControl> factory)
    {
        if (isActive)
        {
            EnsureContentLoaded(host, factory);
        }
        else
        {
            UnloadContent(host);
        }
    }

    private static void EnsureContentLoaded(UserControl host, Func<UserControl> factory)
    {
        if (host.Content is not null)
        {
            return;
        }
        UserControl view = factory();
        if (NameScope.GetNameScope(view) is { } scope)
        {
            NameScope.SetNameScope(host, scope);
        }
        host.Content = view;
    }

    private static void UnloadContent(UserControl host)
    {
        if (host.Content is null)
        {
            return;
        }
        host.Content = null;
        NameScope.SetNameScope(host, new NameScope());
    }

    private void ApplyNativeWindowChrome()
    {
        if (_isClosed)
        {
            return;
        }
        bool hasBackdrop = ActualTransparencyLevel == WindowTransparencyLevel.Mica || ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur;
        Classes.Set("mica", hasBackdrop);
        Win32WindowHelper.ApplyImmersiveDarkMode(this, _boundVm?.IsDarkTheme ?? (ActualThemeVariant == ThemeVariant.Dark));
    }

    private void SyncModalFocusState()
    {
        if (_isClosed || _boundVm is null)
        {
            return;
        }
        UserControl? topmost = GetTopmostOpenModal();
        if (_boundVm.IsAnyModalOpen)
        {
            if (!_wasAnyModalOpen)
            {
                CapturePreModalFocusIfNeeded();
            }
            _wasAnyModalOpen = true;
            if (!ReferenceEquals(_activeModalOverlay, topmost))
            {
                _activeModalOverlay = topmost;
                if (topmost is not null)
                {
                    FocusModalTarget(topmost);
                }
            }
        }
        else if (_wasAnyModalOpen)
        {
            _wasAnyModalOpen = false;
            _activeModalOverlay = null;
            RestorePreModalFocus();
        }
    }

    private void CapturePreModalFocusIfNeeded()
    {
        if (_preModalFocus is null && FocusManager?.GetFocusedElement() is Control focused && !IsInsideModalOverlay(focused))
        {
            _preModalFocus = new WeakReference<Control>(focused);
            _preModalFocusName = focused.Name;
        }
    }

    private UserControl? GetTopmostOpenModal() => _boundVm is null ? null
        : _boundVm.IsHelpOverlayOpen ? HelpOverlay
        : _boundVm.IsCalibrationOpen ? CalibrationOverlay
        : _boundVm.IsPostRunSummaryOpen ? PostRunSummaryOverlay : null;

    private bool IsInsideModalOverlay(Control c) =>
        ReferenceEquals(c, HelpOverlay) || ReferenceEquals(c, CalibrationOverlay) || ReferenceEquals(c, PostRunSummaryOverlay)
        || HelpOverlay.IsVisualAncestorOf(c) || CalibrationOverlay.IsVisualAncestorOf(c) || PostRunSummaryOverlay.IsVisualAncestorOf(c);

    private Button? ResolveInitialModalFocusTarget(UserControl modal)
    {
        if (ReferenceEquals(modal, HelpOverlay))
        {
            return HelpOverlay.FindControl<Button>("GotItHelpOverlayButton")
                ?? HelpOverlay.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("accent") && b.IsVisible && b.IsEffectivelyEnabled)
                ?? HelpOverlay.FindControl<Button>("CloseHelpOverlayButton");
        }
        if (ReferenceEquals(modal, CalibrationOverlay))
        {
            return CalibrationOverlay.FindControl<Button>("StartCalibrationButton") ?? CalibrationOverlay.FindControl<Button>("CancelCalibrationButton");
        }
        if (ReferenceEquals(modal, PostRunSummaryOverlay))
        {
            return PostRunSummaryOverlay.FindControl<Button>("SummaryPracticeAgainButton") ?? PostRunSummaryOverlay.FindControl<Button>("SummaryDismissButton");
        }
        return null;
    }

    private void FocusModalTarget(UserControl modal)
    {
        if (ResolveInitialModalFocusTarget(modal) is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } target)
        {
            target.Focus();
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosed || _boundVm is null || !ReferenceEquals(GetTopmostOpenModal(), modal))
            {
                return;
            }
            if (ResolveInitialModalFocusTarget(modal) is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } deferred
                && !Equals(FocusManager?.GetFocusedElement(), deferred))
            {
                deferred.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void RestorePreModalFocus()
    {
        if (TryFocusPreModalControl())
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosed || (_boundVm?.IsAnyModalOpen ?? false))
            {
                return;
            }
            if (!TryFocusPreModalControl())
            {
                Focus();
            }
            _preModalFocus = null;
            _preModalFocusName = null;
        }, DispatcherPriority.Input);
    }

    private bool TryFocusPreModalControl()
    {
        Control? target = _preModalFocus is not null && _preModalFocus.TryGetTarget(out Control? prev) && prev.IsEffectivelyVisible && prev.IsEffectivelyEnabled
            ? prev
            : !string.IsNullOrEmpty(_preModalFocusName)
                ? WorkspaceHostGrid.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => string.Equals(c.Name, _preModalFocusName, StringComparison.Ordinal) && c.IsEffectivelyVisible && c.IsEffectivelyEnabled)
                : null;
        if (target is null)
        {
            return false;
        }
        target.Focus();
        _preModalFocus = null;
        _preModalFocusName = null;
        return true;
    }

    private void OnViewModelWakeRequested()
    {
        if (_isClosed)
        {
            return;
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            ScheduleRenderFrame();
        }
        else
        {
            Dispatcher.UIThread.Post(_backgroundWakeCallback, DispatcherPriority.Send);
        }
    }

    private void HandleBackgroundWakeOnUiThread()
    {
        if (!_isClosed && _boundVm is not null)
        {
            IdleAwareRenderTimer.PulseIfBound();
            if (!_framePending)
            {
                StepActiveFrame();
            }
            ContinueOrStopRenderLoop();
        }
    }
    private void ScheduleRenderFrame()
    {
        if (!_framePending && !_isClosed && _boundVm is not null)
        {
            IdleAwareRenderTimer.PulseIfBound();
            _framePending = true;
            RequestAnimationFrame(_onAnimationFrameCallback);
        }
    }

    private void OnAnimationFrame(TimeSpan _)
    {
#if STAVEFALL_BENCHMARK_HOOK
        if (BenchmarkHook.TrackAnimationFrames) { BenchmarkHook.IncrementAnimationFrameCount(); }
#endif
        _framePending = false;
        if (_isClosed || _boundVm is null)
        {
            return;
        }
        StepActiveFrame();
        ContinueOrStopRenderLoop();
    }

    private void StepActiveFrame()
    {
        _boundVm!.StepFrame(_boundVm.Clock.NowTicks);
        if (_boundVm.IsPracticeActive)
        {
            PracticeWorkspace.InvalidateSkiaFrames();
        }
    }
    private void ContinueOrStopRenderLoop()
    {
        if (_boundVm!.ShouldContinueRendering())
        {
            ScheduleRenderFrame();
            SyncMinimizedLookaheadTimer();
        }
        else
        {
            StopMinimizedLookaheadTimer();
        }
    }

    private void SyncMinimizedLookaheadTimer()
    {
        if (_isClosed || _boundVm is null || WindowState != WindowState.Minimized || !_boundVm.TryGetNextWakeTicks(_boundVm.Clock.NowTicks, out long nextWake))
        {
            StopMinimizedLookaheadTimer();
            return;
        }
        double intervalMs = Math.Clamp(_boundVm.Clock.TicksToMilliseconds(Math.Max(0L, nextWake - _boundVm.Clock.NowTicks)), 8.0, 40.0);
        if (_minimizedLookaheadTimer is null)
        {
            _minimizedLookaheadTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(intervalMs), DispatcherPriority.Send, OnMinimizedLookaheadTick);
            _minimizedLookaheadTimer.Start();
        }
        else
        {
            _minimizedLookaheadTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
            if (!_minimizedLookaheadTimer.IsEnabled)
            {
                _minimizedLookaheadTimer.Start();
            }
        }
    }

    private void StopMinimizedLookaheadTimer()
    {
        if (_minimizedLookaheadTimer is { IsEnabled: true })
        {
            _minimizedLookaheadTimer.Stop();
        }
    }
    private void OnMinimizedLookaheadTick(object? sender, EventArgs e)
    {
        if (_isClosed || _boundVm is null || WindowState != WindowState.Minimized)
        {
            StopMinimizedLookaheadTimer();
            return;
        }
        _boundVm.StepFrame(_boundVm.Clock.NowTicks);
        SyncMinimizedLookaheadTimer();
    }
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (_boundVm is not null && _boundVm.HandleKeyDown(e.Key, e.KeyModifiers, KeyboardInputRouter.IsTextInputFocused(FocusManager?.GetFocusedElement()), e.PhysicalKey))
        {
            e.Handled = true;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        IdleAwareRenderTimer.PulseIfBound();
        if (_boundVm is null)
        {
            return;
        }
        IInputElement? focused = FocusManager?.GetFocusedElement();
        if (_boundVm.HandleKeyUp(e.Key, KeyboardInputRouter.IsTextInputFocused(focused), e.PhysicalKey)
            || (_boundVm.IsCalibrationOpen && _boundVm.Calibration.IsActive && e.Key is Key.Space or Key.Enter && focused is not Button { IsPressed: true }))
        {
            e.Handled = true;
        }
    }

    private IntPtr OnWin32WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is 0x000F or 0x0085 or 0x0005 or 0x0006 or 0x0007 or 0x0200 or 0x0201 or 0x0202 or 0x0204 or 0x0205 or 0x020A or 0x0100 or 0x0101 or 0x0104 or 0x0105 or 0x02E0 or (>= 0x0245 and <= 0x0257))
        {
            IdleAwareRenderTimer.PulseIfBound();
        }
        if (msg == Win32WindowHelper.WmDeviceChange && unchecked((nuint)wParam.ToInt64()) is Win32WindowHelper.DbtDevnodesChanged or Win32WindowHelper.DbtDeviceArrival or Win32WindowHelper.DbtDeviceRemoveComplete)
        {
            _boundVm?.NotifyMidiDeviceChanged();
        }
        return IntPtr.Zero;
    }

    private void SubscribeInputPane()
    {
        IInputPane? inputPane = InputPane;
        if (ReferenceEquals(_subscribedInputPane, inputPane))
        {
            return;
        }
        UnsubscribeInputPane();
        _subscribedInputPane = inputPane;
        if (_subscribedInputPane is not null)
        {
            _subscribedInputPane.StateChanged += OnMainInputPaneStateChanged;
        }
    }

    private void UnsubscribeInputPane()
    {
        if (_subscribedInputPane is not null)
        {
            _subscribedInputPane.StateChanged -= OnMainInputPaneStateChanged;
            _subscribedInputPane = null;
        }
    }

    private void OnMainInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (!_isClosed && (e.NewState == InputPaneState.Open || e.EndRect.Height > 0.0))
        {
            Dispatcher.UIThread.Post(() => { if (!_isClosed && FocusManager?.GetFocusedElement() is Control focused) { focused.BringIntoView(); } }, DispatcherPriority.Loaded);
        }
    }

    private void OnTouchFlyoutPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch && sender is Control target)
        {
            FlyoutBase.ShowAttachedFlyout(target);
            e.Handled = true;
        }
    }
    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!_isClosed)
        {
            IdleAwareRenderTimer.PulseIfBound();
            ApplyUiScale(e.NewSize.Width, e.NewSize.Height);
        }
    }

    /// <summary>Gets the interface scale in effect: the Text size setting, lowered when the window is too small for it.</summary>
    internal double EffectiveUiScale { get; private set; } = 1.0;

    /// <summary>
    /// Applies the Text size setting by scaling the whole interface. The scale never shrinks the logical layout below the
    /// window's own minimum size, so every page keeps the space it was designed for; at 100 % no transform is set.
    /// </summary>
    private void ApplyUiScale(double width, double height)
    {
        if (!double.IsFinite(width) || width <= 0 || !double.IsFinite(height) || height <= 0)
        {
            return;
        }
        double requested = _boundVm?.UiScale ?? 1.0;
        double effective = Math.Max(1.0, Math.Min(requested, Math.Min(width / MinWidth, height / MinHeight)));
        effective = Math.Round(effective, 2);
        if (Math.Abs(effective - EffectiveUiScale) >= 0.01 || (AppZoomHost.LayoutTransform is null) != (effective == 1.0))
        {
            EffectiveUiScale = effective;
            AppZoomHost.LayoutTransform = effective == 1.0 ? null : new ScaleTransform(effective, effective);
        }

        UpdateCompactNavLayout(width / EffectiveUiScale);
    }

    private void UpdateCompactNavLayout(double width)
    {
        if (!double.IsFinite(width) || width <= 0)
        {
            return;
        }
        bool isCompact = width < CompactNavBreakpointDips;
        if (isCompact == _isCompactNav && MainShellGrid.Classes.Contains("compact-nav") == isCompact)
        {
            return;
        }
        _isCompactNav = isCompact;
        MainShellGrid.Classes.Set("compact-nav", isCompact);
        if (MainShellGrid.ColumnDefinitions.Count > 0)
        {
            MainShellGrid.ColumnDefinitions[0].Width = new GridLength(isCompact ? 56 : 176);
        }
    }
}
