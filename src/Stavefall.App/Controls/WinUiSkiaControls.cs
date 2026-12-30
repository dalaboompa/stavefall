using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Windows.System;

namespace Stavefall.App.Controls;

/// <summary>Shared WinUI 3 wrapper base for Skia-rendered controls forwarding theme, contrast, localization invalidation, and lifecycle cleanup.</summary>
public abstract class SkiaCanvasControl<TRenderer> : SkiaCanvasHost, IDisposable where TRenderer : SkiaRendererBase
{
    private protected readonly TRenderer Renderer;
    private bool _languageSubscribed;
    private bool _disposed;

    private protected SkiaCanvasControl(Func<Action, TRenderer> createRenderer, bool isTabStop = true)
    {
        Renderer = createRenderer(InvalidateVisual);
        IsTabStop = isTabStop;
        UseSystemFocusVisuals = true;
        Loaded += OnCanvasControlLoaded;
        Unloaded += OnCanvasControlUnloaded;
    }

    /// <summary>Gets or sets a value indicating whether the control renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => Renderer.IsDarkTheme;
        set => Renderer.IsDarkTheme = value;
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => Renderer.Contrast;
        set => Renderer.Contrast = value;
    }

    /// <inheritdoc />
    protected override void OnHostCleanup() => Renderer.ReleaseCaches();

    /// <inheritdoc />
    public virtual void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Loaded -= OnCanvasControlLoaded;
        Unloaded -= OnCanvasControlUnloaded;
        UnsubscribeLanguageChanged();
        DisposeHost();
        Renderer.Dispose();
        GC.SuppressFinalize(this);
    }

    private protected bool IsTextInputFocused(object? originalSource) =>
        IsTextInputElement(originalSource)
        || (XamlRoot is { } root && IsTextInputElement(FocusManager.GetFocusedElement(root)));

    internal static bool IsTextInputElement(object? element) =>
        element is TextBox or PasswordBox or RichEditBox or NumberBox or AutoSuggestBox;

    private void OnCanvasControlLoaded(object sender, RoutedEventArgs e)
    {
        if (!_disposed && !_languageSubscribed)
        {
            _languageSubscribed = true;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        }
    }

    private void OnCanvasControlUnloaded(object sender, RoutedEventArgs e) => UnsubscribeLanguageChanged();

    private void UnsubscribeLanguageChanged()
    {
        if (_languageSubscribed)
        {
            _languageSubscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        }
    }

    private void OnLanguageChanged()
    {
        if (!_disposed)
        {
            InvalidateVisual();
        }
    }
}

/// <summary>Shared WinUI 3 wrapper base for practice Skia controls exposing hand colors, note-name display, and engine binding.</summary>
public abstract class PracticeSkiaCanvasControl<TRenderer> : SkiaCanvasControl<TRenderer> where TRenderer : PracticeSkiaRendererBase
{
    private protected PracticeSkiaCanvasControl(Func<Action, TRenderer> createRenderer) : base(createRenderer, isTabStop: true)
    {
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn on notes.</summary>
    public bool ShowNoteNames
    {
        get => Renderer.ShowNoteNames;
        set => Renderer.ShowNoteNames = value;
    }

    /// <summary>Gets or sets the hex color used for right-hand notes.</summary>
    public string RightHandHexColor
    {
        get => Renderer.RightHandHexColor;
        set => Renderer.RightHandHexColor = value;
    }

    /// <summary>Gets or sets the hex color used for left-hand notes.</summary>
    public string LeftHandHexColor
    {
        get => Renderer.LeftHandHexColor;
        set => Renderer.LeftHandHexColor = value;
    }

    /// <summary>Binds the control to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine) => Renderer.SetEngine(engine);

    private protected static void SyncShowFingerings(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PracticeSkiaCanvasControl<TRenderer> control && e.NewValue is bool show)
        {
            control.Renderer.ShowFingerings = show;
            control.InvalidateVisual();
        }
    }
}

/// <summary>WinUI 3 Skia canvas control displaying practice accuracy history over time.</summary>
public sealed class AccuracyChartControl : SkiaCanvasControl<AccuracyChartRenderer>
{
    private readonly Lock _uiaSync = new();
    private AccuracyChartAccessibilitySnapshot _uiaSnapshot;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartControl"/>.</summary>
    public AccuracyChartControl() : base(inv => new AccuracyChartRenderer(inv), isTabStop: true)
    {
    }

    /// <summary>Updates the chart series from chronological practice runs and optional best-score benchmark.</summary>
    public void SetRuns(IReadOnlyList<PracticeRunResult> chronologicalRuns, double? bestScore)
    {
        Renderer.SetRuns(chronologicalRuns, bestScore);
        int count = chronologicalRuns.Count;
        double? latest = null;
        double? average = null;
        string latestTitle = string.Empty;
        if (count > 0)
        {
            double sum = 0.0;
            for (int i = 0; i < count; i++)
            {
                sum += Math.Clamp(chronologicalRuns[i].AccuracyPercent, 0.0, 100.0);
            }
            latest = Math.Clamp(chronologicalRuns[count - 1].AccuracyPercent, 0.0, 100.0);
            average = sum / count;
            latestTitle = chronologicalRuns[count - 1].SongTitle;
        }
        double? clampedBest = bestScore.HasValue ? Math.Clamp(bestScore.Value, 0.0, 100.0) : null;
        lock (_uiaSync)
        {
            _uiaSnapshot = new AccuracyChartAccessibilitySnapshot(count, latest, average, clampedBest, latestTitle);
        }
    }

    internal AccuracyChartAccessibilitySnapshot GetAccessibilitySnapshot()
    {
        lock (_uiaSync)
        {
            return _uiaSnapshot;
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new AccuracyChartAutomationPeer(this);

    /// <summary>Releases offscreen cached chart bitmap images when hidden or inactive.</summary>
    public void ReleaseCachedImages() => Renderer.ReleaseCachedImages();

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        Renderer.DrawFrame(canvas, logicalWidth, logicalHeight);
}

/// <summary>WinUI 3 Skia canvas overview timeline control with keyboard, mouse, touch, and pen seek and loop-selection gestures.</summary>
public sealed class TopTimelineControl : SkiaCanvasControl<TopTimelineRenderer>
{
    private const double KeyboardSmallSeekStepMs = 1000.0;
    private const double KeyboardLargeSeekStepMs = 5000.0;

    private readonly Lock _uiaSync = new();
    private PracticeEngine? _uiaEngine;
    private SongModel? _uiaSong;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _holdTimer;
    private Action<double>? _seekRequested;

    /// <summary>Initializes a new instance of <see cref="TopTimelineControl"/>.</summary>
    public TopTimelineControl() : base(inv => new TopTimelineRenderer(inv), isTabStop: true)
    {
        Renderer.SetHoldTimerCallbacks(StartHoldTimer, StopHoldTimer);
        Renderer.SeekRequested += OnRendererSeekRequested;
    }

    /// <summary>Raised when the user clicks, drags, uses keyboard arrows, or invokes UI Automation to seek to a song position in milliseconds.</summary>
    public event Action<double>? SeekRequested
    {
        add => _seekRequested += value;
        remove => _seekRequested -= value;
    }

    /// <summary>Raised when the user selects a bar range <c>(startBar, endBar)</c>.</summary>
    public event Action<int, int>? LoopRangeSelected
    {
        add => Renderer.LoopRangeSelected += value;
        remove => Renderer.LoopRangeSelected -= value;
    }

    /// <summary>Binds the timeline to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine)
    {
        lock (_uiaSync)
        {
            _uiaEngine = engine;
            _uiaSong = engine?.CurrentSong;
        }
        Renderer.SetEngine(engine);
    }

    /// <summary>Pre-computes note density buckets whenever a new song is loaded.</summary>
    public void NotifySongChanged(SongModel? song)
    {
        lock (_uiaSync)
        {
            _uiaSong = song;
        }
        Renderer.NotifySongChanged(song);
    }

    internal TopTimelineAccessibilitySnapshot GetAccessibilitySnapshot()
    {
        PracticeEngine? engine;
        SongModel? song;
        lock (_uiaSync)
        {
            engine = _uiaEngine;
            song = engine?.CurrentSong ?? _uiaSong;
        }
        PracticeRenderSnapshot? snap = engine?.Snapshot;
        return new TopTimelineAccessibilitySnapshot(
            song is not null, song?.Title ?? string.Empty, snap?.CurrentSongMs ?? 0.0,
            song?.DurationMs ?? snap?.SongDurationMs ?? 0.0, snap?.TempoPercent ?? 100,
            snap?.CurrentBarNumber ?? 1, song?.Bars.Count ?? 0, snap?.IsLoopEnabled ?? false,
            snap?.LoopStartBar ?? 0, snap?.LoopEndBar ?? 0);
    }

    internal void RequestSeekMs(double songMs)
    {
        double durationMs = GetAccessibilitySnapshot().DurationMs;
        if (!double.IsFinite(songMs) || durationMs <= 0.0)
        {
            return;
        }
        _seekRequested?.Invoke(Math.Clamp(songMs, 0.0, durationMs));
        InvalidateVisual();
    }

    internal static bool TryComputeKeyboardSeekMs(VirtualKey key, bool isShiftDown, double currentMs, double durationMs, out double targetMs)
    {
        targetMs = currentMs;
        if (!double.IsFinite(durationMs) || durationMs <= 0.0)
        {
            return false;
        }
        double step = isShiftDown ? KeyboardLargeSeekStepMs : KeyboardSmallSeekStepMs;
        switch (key)
        {
            case VirtualKey.Left:
                targetMs = Math.Clamp(currentMs - step, 0.0, durationMs);
                return true;
            case VirtualKey.Right:
                targetMs = Math.Clamp(currentMs + step, 0.0, durationMs);
                return true;
            case VirtualKey.PageDown:
                targetMs = Math.Clamp(currentMs - KeyboardLargeSeekStepMs, 0.0, durationMs);
                return true;
            case VirtualKey.PageUp:
                targetMs = Math.Clamp(currentMs + KeyboardLargeSeekStepMs, 0.0, durationMs);
                return true;
            case VirtualKey.Home:
                targetMs = 0.0;
                return true;
            case VirtualKey.End:
                targetMs = durationMs;
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new TopTimelineAutomationPeer(this);

    /// <summary>Releases offscreen cached bitmap images when hidden or inactive.</summary>
    public void ReleaseCachedImages() => Renderer.ReleaseCachedImages();

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        Renderer.DrawFrame(canvas, logicalWidth, logicalHeight);

    /// <inheritdoc />
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (IsTextInputFocused(e.OriginalSource))
        {
            base.OnKeyDown(e);
            return;
        }
        TopTimelineAccessibilitySnapshot s = GetAccessibilitySnapshot();
        if (s.HasSong
            && TryComputeKeyboardSeekMs(
                e.Key,
                (WinUiKeyMapper.ReadCurrentModifiers() & AppKeyModifiers.Shift) != 0,
                s.CurrentSongMs,
                s.DurationMs,
                out double targetMs))
        {
            RequestSeekMs(targetMs);
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <inheritdoc />
    protected override void OnHostCleanup()
    {
        StopHoldTimer();
        Renderer.HandlePointerCaptureLost();
        base.OnHostCleanup();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        Renderer.SeekRequested -= OnRendererSeekRequested;
        StopHoldTimer();
        base.Dispose();
    }

    private void OnRendererSeekRequested(double songMs) => _seekRequested?.Invoke(songMs);

    private void StartHoldTimer()
    {
        if (DispatcherQueue is null)
        {
            return;
        }
        StopHoldTimer();
        _holdTimer = DispatcherQueue.CreateTimer();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(TopTimelineRenderer.TouchHoldThresholdMs);
        _holdTimer.IsRepeating = false;
        _holdTimer.Tick += OnHoldTimerTick;
        _holdTimer.Start();
    }

    private void StopHoldTimer()
    {
        if (_holdTimer is null)
        {
            return;
        }
        _holdTimer.Stop();
        _holdTimer.Tick -= OnHoldTimerTick;
        _holdTimer = null;
    }

    private void OnHoldTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        StopHoldTimer();
        Renderer.HandleTouchHoldElapsed(ActualWidth);
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerPressed(
            e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth,
            e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen,
            pt.Properties.IsLeftButtonPressed, pt.Properties.IsRightButtonPressed,
            (WinUiKeyMapper.ReadCurrentModifiers() & AppKeyModifiers.Shift) != 0))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerMoved(e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth, e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen))
        {
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerReleased(e.Pointer.PointerId, pt.Position.X, ActualWidth, e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e) => Renderer.HandlePointerCaptureLost();

    /// <inheritdoc />
    protected override void OnPointerCanceled(PointerRoutedEventArgs e) => Renderer.HandlePointerCaptureLost();
}

/// <summary>WinUI 3 Skia canvas control rendering falling MIDI notes and the interactive 88-key piano keyboard.</summary>
public sealed class FallingNotesControl : PracticeSkiaCanvasControl<FallingNotesRenderer>
{
    /// <summary>Identifies the <see cref="ShowFingerings"/> dependency property.</summary>
    public static readonly DependencyProperty ShowFingeringsProperty = DependencyProperty.Register(
        nameof(ShowFingerings), typeof(bool), typeof(FallingNotesControl), new PropertyMetadata(true, SyncShowFingerings));

    private long _visibilityCallbackToken;

    /// <summary>Initializes a new instance of <see cref="FallingNotesControl"/>.</summary>
    public FallingNotesControl() : base(inv => new FallingNotesRenderer(inv))
    {
        IsEnabledChanged += OnControlIsEnabledChanged;
        _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    /// <summary>Raised when an on-screen piano key is touched/pressed or released (<c>pitch, isPressed</c>).</summary>
    public event Action<int, bool>? PianoKeyTouched
    {
        add => Renderer.PianoKeyTouched += value;
        remove => Renderer.PianoKeyTouched -= value;
    }

    /// <summary>Gets or sets the fall speed (zoom) multiplier clamped to <c>[0.25, 4.0]</c>.</summary>
    public double FallSpeed
    {
        get => Renderer.FallSpeed;
        set => Renderer.FallSpeed = value;
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn on falling note blocks.</summary>
    public bool ShowFingerings
    {
        get => (bool)GetValue(ShowFingeringsProperty);
        set => SetValue(ShowFingeringsProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether only the 88-key piano keyboard is rendered.</summary>
    public bool IsKeyboardOnly
    {
        get => Renderer.IsKeyboardOnly;
        set => Renderer.IsKeyboardOnly = value;
    }

    /// <summary>Pre-caches song-level note duration bounds whenever a new song is loaded.</summary>
    public void NotifySongChanged(SongModel? song) => Renderer.NotifySongChanged(song);

    /// <summary>Sets the explicit effective per-note piano fingerings (<c>1..5</c>) for the current song.</summary>
    public void SetEffectiveNoteFingerings(IReadOnlyDictionary<int, byte>? fingerings) => Renderer.SetEffectiveNoteFingerings(fingerings);

    /// <summary>Releases offscreen cached keyboard bitmap images when hidden or inactive.</summary>
    public void ReleaseCachedImages() => Renderer.ReleaseCachedImages();

    /// <summary>Releases all currently pressed touch/mouse/pen piano keys.</summary>
    public void ReleaseAllTouchKeys() => Renderer.ReleaseAllTouchKeys();

    internal FallingNotesRenderer.FallingNotesAccessibilitySnapshot GetAccessibilitySnapshot() => Renderer.GetAccessibilitySnapshot();

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new FallingNotesAutomationPeer(this);

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        Renderer.DrawFrame(canvas, logicalWidth, logicalHeight);

    /// <inheritdoc />
    protected override void OnHostCleanup()
    {
        Renderer.ReleaseAllTouchKeys();
        base.OnHostCleanup();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        IsEnabledChanged -= OnControlIsEnabledChanged;
        if (_visibilityCallbackToken != 0)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
        base.Dispose();
    }

    private void OnControlIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled)
        {
            Renderer.ReleaseAllTouchKeys();
        }
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility != Visibility.Visible)
        {
            Renderer.ReleaseAllTouchKeys();
        }
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        if (!IsEnabled || Visibility != Visibility.Visible)
        {
            return;
        }
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerPressed(e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight, e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen, pt.Properties.IsLeftButtonPressed))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerMoved(e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight))
        {
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (Renderer.HandlePointerReleased(e.Pointer.PointerId))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e) => Renderer.HandlePointerCaptureLost(e.Pointer.PointerId);

    /// <inheritdoc />
    protected override void OnPointerCanceled(PointerRoutedEventArgs e) => Renderer.HandlePointerCaptureLost(e.Pointer.PointerId);
}

/// <summary>WinUI 3 Skia canvas control rendering grand-staff SMuFL (Bravura) sheet music with keyboard, pointer pan, and pinch-zoom.</summary>
public sealed class SheetMusicControl : PracticeSkiaCanvasControl<SheetMusicRenderer>
{
    private const float KeyboardPanStepDip = 60f;
    private const float KeyboardLargePanStepDip = 180f;

    /// <summary>Identifies the <see cref="ShowFingerings"/> dependency property.</summary>
    public static readonly DependencyProperty ShowFingeringsProperty = DependencyProperty.Register(
        nameof(ShowFingerings), typeof(bool), typeof(SheetMusicControl), new PropertyMetadata(true, SyncShowFingerings));

    /// <summary>Initializes a new instance of <see cref="SheetMusicControl"/>.</summary>
    public SheetMusicControl() : base(inv => new SheetMusicRenderer(inv))
    {
    }

    /// <summary>Gets or sets a value indicating whether the "Waiting for chord" pill is drawn.</summary>
    public bool ShowsWaitingPill
    {
        get => Renderer.ShowsWaitingPill;
        set => Renderer.ShowsWaitingPill = value;
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn for notes with fingering annotations.</summary>
    public bool ShowFingerings
    {
        get => (bool)GetValue(ShowFingeringsProperty);
        set => SetValue(ShowFingeringsProperty, value);
    }

    /// <summary>Updates the quantized grand-staff score rendered by this control.</summary>
    public void NotifyScoreChanged(QuantizedScore? score) => Renderer.NotifyScoreChanged(score);

    /// <summary>Releases offscreen cached <see cref="SKPicture"/> chunks when hidden or inactive.</summary>
    public void ReleaseCachedPictures() => Renderer.ReleaseCachedPictures();

    /// <summary>Resets any manual horizontal scroll offset back to the live playhead.</summary>
    public void ResetUserPan() => Renderer.ResetUserPan();

    /// <summary>Schedules a passive GPU cache purge on the next visible GPU frame; no-op in software canvas mode.</summary>
    public void RequestGpuCachePurge()
    {
        if (IsHardwareAccelerated)
        {
            Renderer.RequestGpuCachePurge();
        }
    }

    internal SheetMusicRenderer.SheetMusicAccessibilitySnapshot GetAccessibilitySnapshot() => Renderer.GetAccessibilitySnapshot();

    internal static bool TryHandleKeyboardNavigation(SheetMusicRenderer renderer, VirtualKey key, bool isCtrlDown, bool isShiftDown)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        if (isCtrlDown)
        {
            switch (key)
            {
                case VirtualKey.Add:
                case (VirtualKey)187:
                    return renderer.ZoomByFactor(1.1f);
                case VirtualKey.Subtract:
                case (VirtualKey)189:
                    return renderer.ZoomByFactor(1f / 1.1f);
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    return renderer.ResetZoom();
            }
        }

        float panStep = isShiftDown ? KeyboardLargePanStepDip : KeyboardPanStepDip;
        switch (key)
        {
            case VirtualKey.Left:
                return renderer.PanByLogicalDelta(-panStep);
            case VirtualKey.Right:
                return renderer.PanByLogicalDelta(panStep);
            case VirtualKey.Home:
                renderer.ResetUserPan();
                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new SheetMusicAutomationPeer(this);

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        Renderer.DrawFrame(canvas, logicalWidth, logicalHeight, grContext);

    /// <inheritdoc />
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (IsTextInputFocused(e.OriginalSource))
        {
            base.OnKeyDown(e);
            return;
        }
        AppKeyModifiers mods = WinUiKeyMapper.ReadCurrentModifiers();
        if (TryHandleKeyboardNavigation(
            Renderer,
            e.Key,
            (mods & AppKeyModifiers.Control) != 0,
            (mods & AppKeyModifiers.Shift) != 0))
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerPressed(unchecked((int)e.Pointer.PointerId), pt.Position.X, pt.Position.Y, e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen, pt.Properties.IsLeftButtonPressed))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (Renderer.HandlePointerMoved(unchecked((int)e.Pointer.PointerId), pt.Position.X, pt.Position.Y))
        {
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (Renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId)))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e) => Renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId));

    /// <inheritdoc />
    protected override void OnPointerCanceled(PointerRoutedEventArgs e) => Renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId));

    /// <inheritdoc />
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        double delta = pt.Properties.MouseWheelDelta / 120.0;
        bool horiz = pt.Properties.IsHorizontalMouseWheel;
        AppKeyModifiers mods = WinUiKeyMapper.ReadCurrentModifiers();
        if (Renderer.HandlePointerWheel(horiz ? delta : 0.0, horiz ? 0.0 : delta, (mods & AppKeyModifiers.Control) != 0, (mods & AppKeyModifiers.Shift) != 0))
        {
            e.Handled = true;
        }
    }
}
