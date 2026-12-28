using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App.Controls;

/// <summary>WinUI 3 Skia canvas control displaying practice accuracy history over time.</summary>
public sealed class AccuracyChartControl : SkiaCanvasHost, IDisposable
{
    private readonly AccuracyChartRenderer _renderer;
    private readonly Lock _uiaSync = new();
    private AccuracyChartAccessibilitySnapshot _uiaSnapshot;

    /// <summary>Initializes a new instance of <see cref="AccuracyChartControl"/>.</summary>
    public AccuracyChartControl()
    {
        _renderer = new AccuracyChartRenderer(InvalidateVisual);
        IsTabStop = false;
    }

    /// <summary>Gets or sets a value indicating whether the chart renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => _renderer.IsDarkTheme;
        set => _renderer.IsDarkTheme = value;
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => _renderer.Contrast;
        set => _renderer.Contrast = value;
    }

    /// <summary>Updates the chart series from chronological practice runs and optional best-score benchmark.</summary>
    public void SetRuns(IReadOnlyList<PracticeRunResult> chronologicalRuns, double? bestScore)
    {
        _renderer.SetRuns(chronologicalRuns, bestScore);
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
    public void ReleaseCachedImages() => _renderer.ReleaseCachedImages();

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        _renderer.DrawFrame(canvas, logicalWidth, logicalHeight);

    /// <inheritdoc />
    protected override void OnHostCleanup() => _renderer.ReleaseCachedImages();

    /// <inheritdoc />
    public void Dispose()
    {
        DisposeHost();
        _renderer.Dispose();
    }
}

/// <summary>WinUI 3 Skia canvas overview timeline control with mouse, touch, and pen seek and loop-selection gestures.</summary>
public sealed class TopTimelineControl : SkiaCanvasHost, IDisposable
{
    private readonly TopTimelineRenderer _renderer;
    private readonly Lock _uiaSync = new();
    private PracticeEngine? _uiaEngine;
    private SongModel? _uiaSong;
    private DispatcherQueueTimer? _holdTimer;

    /// <summary>Initializes a new instance of <see cref="TopTimelineControl"/>.</summary>
    public TopTimelineControl()
    {
        _renderer = new TopTimelineRenderer(InvalidateVisual, StartHoldTimer, StopHoldTimer);
        IsTabStop = false;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        PointerCanceled += OnPointerCanceled;
    }

    /// <summary>Raised when the user clicks or drags on the timeline to seek to a song position in milliseconds.</summary>
    public event Action<double>? SeekRequested
    {
        add => _renderer.SeekRequested += value;
        remove => _renderer.SeekRequested -= value;
    }

    /// <summary>Raised when the user selects a bar range <c>(startBar, endBar)</c>.</summary>
    public event Action<int, int>? LoopRangeSelected
    {
        add => _renderer.LoopRangeSelected += value;
        remove => _renderer.LoopRangeSelected -= value;
    }

    /// <summary>Gets or sets a value indicating whether the timeline renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => _renderer.IsDarkTheme;
        set => _renderer.IsDarkTheme = value;
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => _renderer.Contrast;
        set => _renderer.Contrast = value;
    }

    /// <summary>Binds the timeline to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine)
    {
        lock (_uiaSync)
        {
            _uiaEngine = engine;
            _uiaSong = engine?.CurrentSong;
        }
        _renderer.SetEngine(engine);
    }

    /// <summary>Pre-computes note density buckets and bar label text blobs whenever a new song is loaded.</summary>
    public void NotifySongChanged(SongModel? song)
    {
        lock (_uiaSync)
        {
            _uiaSong = song;
        }
        _renderer.NotifySongChanged(song);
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
            HasSong: song is not null,
            SongTitle: song?.Title ?? string.Empty,
            CurrentSongMs: snap?.CurrentSongMs ?? 0.0,
            DurationMs: song?.DurationMs ?? snap?.SongDurationMs ?? 0.0,
            TempoPercent: snap?.TempoPercent ?? 100,
            CurrentBarNumber: snap?.CurrentBarNumber ?? 1,
            TotalBars: song?.Bars.Count ?? 0,
            IsLoopEnabled: snap?.IsLoopEnabled ?? false,
            LoopStartBar: snap?.LoopStartBar ?? 0,
            LoopEndBar: snap?.LoopEndBar ?? 0);
    }

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new TopTimelineAutomationPeer(this);

    /// <summary>Releases offscreen cached bitmap images when hidden or inactive.</summary>
    public void ReleaseCachedImages() => _renderer.ReleaseCachedImages();

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        _renderer.DrawFrame(canvas, logicalWidth, logicalHeight);

    /// <inheritdoc />
    protected override void OnHostCleanup()
    {
        StopHoldTimer();
        _renderer.HandlePointerCaptureLost();
        _renderer.ReleaseCachedImages();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        PointerPressed -= OnPointerPressed;
        PointerMoved -= OnPointerMoved;
        PointerReleased -= OnPointerReleased;
        PointerCaptureLost -= OnPointerCaptureLost;
        PointerCanceled -= OnPointerCanceled;
        StopHoldTimer();
        DisposeHost();
        _renderer.Dispose();
    }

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

    private void OnHoldTimerTick(DispatcherQueueTimer sender, object args)
    {
        StopHoldTimer();
        _renderer.HandleTouchHoldElapsed(ActualWidth);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        bool isShiftDown = (WinUiKeyMapper.ReadCurrentModifiers() & AppKeyModifiers.Shift) != 0;
        if (_renderer.HandlePointerPressed(
            e.Pointer.PointerId,
            pt.Position.X,
            pt.Position.Y,
            ActualWidth,
            isTouchOrPen,
            pt.Properties.IsLeftButtonPressed,
            pt.Properties.IsRightButtonPressed,
            isShiftDown))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        if (_renderer.HandlePointerMoved(e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth, isTouchOrPen))
        {
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        if (_renderer.HandlePointerReleased(e.Pointer.PointerId, pt.Position.X, ActualWidth, isTouchOrPen))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e) => _renderer.HandlePointerCaptureLost();

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e) => _renderer.HandlePointerCaptureLost();
}

/// <summary>WinUI 3 Skia canvas control rendering falling MIDI notes and the interactive 88-key piano keyboard.</summary>
public sealed class FallingNotesControl : SkiaCanvasHost, IDisposable
{
    /// <summary>Identifies the <see cref="ShowFingerings"/> dependency property.</summary>
    public static readonly DependencyProperty ShowFingeringsProperty = DependencyProperty.Register(
        nameof(ShowFingerings),
        typeof(bool),
        typeof(FallingNotesControl),
        new PropertyMetadata(true, OnShowFingeringsChanged));

    private readonly FallingNotesRenderer _renderer;
    private long _visibilityCallbackToken;

    /// <summary>Initializes a new instance of <see cref="FallingNotesControl"/>.</summary>
    public FallingNotesControl()
    {
        _renderer = new FallingNotesRenderer(InvalidateVisual);
        IsTabStop = false;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        PointerCanceled += OnPointerCanceled;
        IsEnabledChanged += OnControlIsEnabledChanged;
        _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
    }

    /// <summary>Raised when an on-screen piano key is touched/pressed or released (<c>pitch, isPressed</c>).</summary>
    public event Action<int, bool>? PianoKeyTouched
    {
        add => _renderer.PianoKeyTouched += value;
        remove => _renderer.PianoKeyTouched -= value;
    }

    /// <summary>Gets or sets the fall speed (zoom) multiplier clamped to <c>[0.25, 4.0]</c>.</summary>
    public double FallSpeed
    {
        get => _renderer.FallSpeed;
        set => _renderer.FallSpeed = value;
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn on piano keys and falling note blocks.</summary>
    public bool ShowNoteNames
    {
        get => _renderer.ShowNoteNames;
        set => _renderer.ShowNoteNames = value;
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn on falling note blocks.</summary>
    public bool ShowFingerings
    {
        get => (bool)GetValue(ShowFingeringsProperty);
        set => SetValue(ShowFingeringsProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the control renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => _renderer.IsDarkTheme;
        set => _renderer.IsDarkTheme = value;
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => _renderer.Contrast;
        set => _renderer.Contrast = value;
    }

    /// <summary>Gets or sets a value indicating whether only the 88-key piano keyboard is rendered.</summary>
    public bool IsKeyboardOnly
    {
        get => _renderer.IsKeyboardOnly;
        set => _renderer.IsKeyboardOnly = value;
    }

    /// <summary>Gets or sets the hex color used for right-hand falling notes and highlights.</summary>
    public string RightHandHexColor
    {
        get => _renderer.RightHandHexColor;
        set => _renderer.RightHandHexColor = value;
    }

    /// <summary>Gets or sets the hex color used for left-hand falling notes and highlights.</summary>
    public string LeftHandHexColor
    {
        get => _renderer.LeftHandHexColor;
        set => _renderer.LeftHandHexColor = value;
    }

    /// <summary>Binds the control to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine) => _renderer.SetEngine(engine);

    /// <summary>Pre-caches song-level bar number labels and note duration bounds whenever a new song is loaded.</summary>
    public void NotifySongChanged(SongModel? song) => _renderer.NotifySongChanged(song);

    /// <summary>
    /// Sets the explicit effective per-note piano fingerings (<c>1..5</c> keyed by zero-based note index) for the
    /// current song, overriding <see cref="SongModel.NoteFingerings"/>. Passing <see langword="null"/> or an empty
    /// dictionary clears all fingerings for the current song even when <see cref="SongModel.NoteFingerings"/> is
    /// populated; loading a different song resets the effective map to the new song's <see cref="SongModel.NoteFingerings"/>.
    /// </summary>
    public void SetEffectiveNoteFingerings(IReadOnlyDictionary<int, byte>? fingerings) =>
        _renderer.SetEffectiveNoteFingerings(fingerings);

    /// <summary>Releases offscreen cached keyboard bitmap images when hidden or inactive.</summary>
    public void ReleaseCachedImages() => _renderer.ReleaseCachedImages();

    /// <summary>Releases all currently pressed touch/mouse/pen piano keys.</summary>
    public void ReleaseAllTouchKeys() => _renderer.ReleaseAllTouchKeys();

    internal FallingNotesRenderer.FallingNotesAccessibilitySnapshot GetAccessibilitySnapshot() =>
        _renderer.GetAccessibilitySnapshot();

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new FallingNotesAutomationPeer(this);

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        _renderer.DrawFrame(canvas, logicalWidth, logicalHeight);

    /// <inheritdoc />
    protected override void OnHostCleanup()
    {
        _renderer.ReleaseAllTouchKeys();
        _renderer.ReleaseCachedImages();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        PointerPressed -= OnPointerPressed;
        PointerMoved -= OnPointerMoved;
        PointerReleased -= OnPointerReleased;
        PointerCaptureLost -= OnPointerCaptureLost;
        PointerCanceled -= OnPointerCanceled;
        IsEnabledChanged -= OnControlIsEnabledChanged;
        if (_visibilityCallbackToken != 0)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
        DisposeHost();
        _renderer.Dispose();
    }

    private static void OnShowFingeringsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FallingNotesControl control && e.NewValue is bool showFingerings)
        {
            control._renderer.ShowFingerings = showFingerings;
            control.InvalidateVisual();
        }
    }

    private void OnControlIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled)
        {
            _renderer.ReleaseAllTouchKeys();
        }
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        if (Visibility != Visibility.Visible)
        {
            _renderer.ReleaseAllTouchKeys();
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsEnabled || Visibility != Visibility.Visible)
        {
            return;
        }
        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        if (_renderer.HandlePointerPressed(
            e.Pointer.PointerId,
            pt.Position.X,
            pt.Position.Y,
            ActualWidth,
            ActualHeight,
            isTouchOrPen,
            pt.Properties.IsLeftButtonPressed))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (_renderer.HandlePointerMoved(e.Pointer.PointerId, pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight))
        {
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_renderer.HandlePointerReleased(e.Pointer.PointerId))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _renderer.HandlePointerCaptureLost(e.Pointer.PointerId);

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e) =>
        _renderer.HandlePointerCaptureLost(e.Pointer.PointerId);
}

/// <summary>WinUI 3 Skia canvas control rendering grand-staff SMuFL (Bravura) sheet music with pan and pinch-zoom.</summary>
public sealed class SheetMusicControl : SkiaCanvasHost, IDisposable
{
    /// <summary>Identifies the <see cref="ShowFingerings"/> dependency property.</summary>
    public static readonly DependencyProperty ShowFingeringsProperty = DependencyProperty.Register(
        nameof(ShowFingerings),
        typeof(bool),
        typeof(SheetMusicControl),
        new PropertyMetadata(true, OnShowFingeringsChanged));

    private readonly SheetMusicRenderer _renderer;

    /// <summary>Initializes a new instance of <see cref="SheetMusicControl"/>.</summary>
    public SheetMusicControl()
    {
        _renderer = new SheetMusicRenderer(InvalidateVisual);
        IsTabStop = false;
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
        PointerCanceled += OnPointerCanceled;
        PointerWheelChanged += OnPointerWheelChanged;
    }

    /// <summary>Gets or sets a value indicating whether the score renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get => _renderer.IsDarkTheme;
        set => _renderer.IsDarkTheme = value;
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get => _renderer.Contrast;
        set => _renderer.Contrast = value;
    }

    /// <summary>Gets or sets a value indicating whether the "Waiting for chord" pill is drawn.</summary>
    public bool ShowsWaitingPill
    {
        get => _renderer.ShowsWaitingPill;
        set => _renderer.ShowsWaitingPill = value;
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn beside noteheads.</summary>
    public bool ShowNoteNames
    {
        get => _renderer.ShowNoteNames;
        set => _renderer.ShowNoteNames = value;
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn for notes with fingering annotations.</summary>
    public bool ShowFingerings
    {
        get => (bool)GetValue(ShowFingeringsProperty);
        set => SetValue(ShowFingeringsProperty, value);
    }

    /// <summary>Gets or sets the hex color used for right-hand notes.</summary>
    public string RightHandHexColor
    {
        get => _renderer.RightHandHexColor;
        set => _renderer.RightHandHexColor = value;
    }

    /// <summary>Gets or sets the hex color used for left-hand notes.</summary>
    public string LeftHandHexColor
    {
        get => _renderer.LeftHandHexColor;
        set => _renderer.LeftHandHexColor = value;
    }

    /// <summary>Binds the control to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine) => _renderer.SetEngine(engine);

    /// <summary>Updates the quantized grand-staff score rendered by this control.</summary>
    public void NotifyScoreChanged(QuantizedScore? score) => _renderer.NotifyScoreChanged(score);

    /// <summary>Releases offscreen cached <see cref="SKPicture"/> chunks when hidden or inactive.</summary>
    public void ReleaseCachedPictures() => _renderer.ReleaseCachedPictures();

    /// <summary>Resets any manual horizontal scroll offset back to the live playhead.</summary>
    public void ResetUserPan() => _renderer.ResetUserPan();

    /// <summary>Schedules a GPU cache purge on the next render frame.</summary>
    public void RequestGpuCachePurge() => _renderer.RequestGpuCachePurge();

    internal SheetMusicRenderer.SheetMusicAccessibilitySnapshot GetAccessibilitySnapshot() =>
        _renderer.GetAccessibilitySnapshot();

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new SheetMusicAutomationPeer(this);

    /// <inheritdoc />
    protected override void OnDrawSkiaFrame(SKCanvas canvas, float logicalWidth, float logicalHeight, GRContext? grContext) =>
        _renderer.DrawFrame(canvas, logicalWidth, logicalHeight, grContext);

    /// <inheritdoc />
    protected override void OnHostCleanup() => _renderer.ReleaseCachedPictures();

    /// <inheritdoc />
    public void Dispose()
    {
        PointerPressed -= OnPointerPressed;
        PointerMoved -= OnPointerMoved;
        PointerReleased -= OnPointerReleased;
        PointerCaptureLost -= OnPointerCaptureLost;
        PointerCanceled -= OnPointerCanceled;
        PointerWheelChanged -= OnPointerWheelChanged;
        DisposeHost();
        _renderer.Dispose();
    }

    private static void OnShowFingeringsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SheetMusicControl control && e.NewValue is bool showFingerings)
        {
            control._renderer.ShowFingerings = showFingerings;
            control.InvalidateVisual();
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        bool isTouchOrPen = e.Pointer.PointerDeviceType is PointerDeviceType.Touch or PointerDeviceType.Pen;
        if (_renderer.HandlePointerPressed(
            unchecked((int)e.Pointer.PointerId),
            pt.Position.X,
            pt.Position.Y,
            isTouchOrPen,
            pt.Properties.IsLeftButtonPressed))
        {
            CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        if (_renderer.HandlePointerMoved(unchecked((int)e.Pointer.PointerId), pt.Position.X, pt.Position.Y))
        {
            e.Handled = true;
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId)))
        {
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e) =>
        _renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId));

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e) =>
        _renderer.HandlePointerReleased(unchecked((int)e.Pointer.PointerId));

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(this);
        double delta = pt.Properties.MouseWheelDelta / 120.0;
        double dx = pt.Properties.IsHorizontalMouseWheel ? delta : 0.0;
        double dy = pt.Properties.IsHorizontalMouseWheel ? 0.0 : delta;
        AppKeyModifiers mods = WinUiKeyMapper.ReadCurrentModifiers();
        if (_renderer.HandlePointerWheel(
            dx,
            dy,
            (mods & AppKeyModifiers.Control) != 0,
            (mods & AppKeyModifiers.Shift) != 0))
        {
            e.Handled = true;
        }
    }
}
