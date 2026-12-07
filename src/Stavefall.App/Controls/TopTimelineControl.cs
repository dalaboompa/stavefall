using System.Diagnostics;
using System.Globalization;
using SkiaSharp;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Pure Skia zero-per-frame-allocation overview timeline renderer displaying note density, bars, loop highlight, and playhead.</summary>
public sealed class TopTimelineRenderer : IDisposable
{
    internal const int TouchHoldThresholdMs = 400;
    private const int DensityBucketCount = 256;
    private const double TouchMoveSlopPx = 8.0;

    private readonly Action? _onInvalidate;
    private readonly Action? _onStartHoldTimer;
    private readonly Action? _onStopHoldTimer;
    private readonly SkiaRenderCache.SkiaSurfaceCache _surfaceCache = new();
    private readonly SkiaRenderCache.SurfaceRecorder _recordFg;
    private readonly Lock _drawSync = new();
    private readonly float[] _densityBuckets = new float[DensityBucketCount];

    private PracticeEngine? _engine;
    private SongModel? _cachedSong;
    private bool _isDarkTheme, _isSeeking, _isSelectingLoop, _isPendingTouchGesture, _resourcesReady;
    private CanvasTheme _theme = CanvasTheme.Light;
    private ContrastColors? _contrast;
    private int _loopDragAnchorBar = 1, _loopDragCurrentBar = 1;
    private uint? _activeTouchPointerId;
    private double _touchPressOriginX, _touchPressOriginY;
    private long _touchStartTimestamp;

    private SkiaRenderCache.CachedTextBlob[] _barLabelBlobs = [];
    private SKFont? _labelFont;
    private SkiaRenderCache.SkiaPaintBundle? _paints;
    private SKPaint? _cursorPaint;

    /// <summary>Initializes a new instance of <see cref="TopTimelineRenderer"/>.</summary>
    public TopTimelineRenderer(Action? onInvalidate = null, Action? onStartHoldTimer = null, Action? onStopHoldTimer = null)
    {
        _onInvalidate = onInvalidate;
        _onStartHoldTimer = onStartHoldTimer;
        _onStopHoldTimer = onStopHoldTimer;
        _recordFg = RecordStaticForeground;
    }

    private void InvalidateVisual() => _onInvalidate?.Invoke();

    /// <summary>Raised when the user clicks or drags on the timeline to seek to a song position in milliseconds.</summary>
    public event Action<double>? SeekRequested;

    /// <summary>Raised when the user selects a bar range <c>(startBar, endBar)</c> via Shift+drag or right-drag.</summary>
    public event Action<int, int>? LoopRangeSelected;

    /// <summary>Gets or sets a value indicating whether the timeline renders using dark theme colors.</summary>
    public bool IsDarkTheme
    {
        get
        {
            lock (_drawSync)
            {
                return _isDarkTheme;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _isDarkTheme != value;
                if (changed)
                {
                    _isDarkTheme = value;
                    _theme = CanvasTheme.For(value, _contrast);
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets the Windows contrast theme colours, or <see langword="null"/> to use the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get
        {
            lock (_drawSync)
            {
                return _contrast;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = !Equals(_contrast, value);
                if (changed)
                {
                    _contrast = value;
                    _theme = CanvasTheme.For(_isDarkTheme, value);
                    _surfaceCache.Invalidate();
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Binds the timeline to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine)
    {
        bool changed;
        lock (_drawSync)
        {
            changed = !ReferenceEquals(_engine, engine);
            _engine = engine;
            changed |= SyncSongLocked(engine?.CurrentSong);
        }
        if (changed)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Pre-computes note density buckets and bar label text blobs whenever a new song is loaded.</summary>
    public void NotifySongChanged(SongModel? song)
    {
        bool changed;
        lock (_drawSync)
        {
            changed = SyncSongLocked(song);
        }
        if (changed)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Releases offscreen cached bitmap images when the control is hidden or inactive.</summary>
    public void ReleaseCachedImages()
    {
        lock (_drawSync)
        {
            _surfaceCache.Invalidate();
        }
    }

    /// <summary>Handles pointer-down input for mouse, touch, and pen; returns <see langword="true"/> when capture should be acquired.</summary>
    public bool HandlePointerPressed(uint pointerId, double x, double y, double width, bool isTouchOrPen, bool isLeftPressed, bool isRightPressed, bool isShiftDown)
    {
        SongModel? song;
        double seekMs = -1.0;
        bool shouldInvalidate = false;
        bool startTimer = false;
        bool stopTimer = false;
        bool capture = false;

        lock (_drawSync)
        {
            song = _engine?.CurrentSong;
            if (song is not { DurationMs: > 0.0 } || width <= 1.0)
            {
                return false;
            }

            if (isRightPressed || isShiftDown)
            {
                stopTimer = true;
                ResetGestureStateLocked();
                _isSelectingLoop = true;
                _loopDragAnchorBar = _loopDragCurrentBar = MapPositionXToBarNumber(song, x, width);
                shouldInvalidate = true;
                capture = true;
            }
            else if (isTouchOrPen)
            {
                if (_activeTouchPointerId.HasValue)
                {
                    return false;
                }
                _activeTouchPointerId = pointerId;
                _isPendingTouchGesture = true;
                _isSeeking = _isSelectingLoop = false;
                _touchPressOriginX = x;
                _touchPressOriginY = y;
                _touchStartTimestamp = Stopwatch.GetTimestamp();
                _loopDragAnchorBar = _loopDragCurrentBar = MapPositionXToBarNumber(song, x, width);
                startTimer = true;
                capture = true;
            }
            else if (isLeftPressed)
            {
                stopTimer = true;
                ResetGestureStateLocked();
                _isSeeking = true;
                seekMs = MapPositionXToSongMs(song, x, width);
                capture = true;
            }
        }

        if (stopTimer)
        {
            _onStopHoldTimer?.Invoke();
        }
        if (startTimer)
        {
            _onStartHoldTimer?.Invoke();
        }
        if (seekMs >= 0.0)
        {
            SeekRequested?.Invoke(seekMs);
        }
        if (shouldInvalidate)
        {
            InvalidateVisual();
        }
        return capture;
    }

    /// <summary>Handles pointer movement during an active seek or loop-selection drag.</summary>
    public bool HandlePointerMoved(uint pointerId, double x, double y, double width, bool isTouchOrPen)
    {
        double seekMs = -1.0;
        bool shouldInvalidate = false;
        bool stopTimer = false;
        bool handled = false;

        lock (_drawSync)
        {
            if (IsIgnoredTouchPointerLocked(pointerId, isTouchOrPen) || _engine?.CurrentSong is not { DurationMs: > 0.0 } song || width <= 1.0)
            {
                return false;
            }

            if (_isPendingTouchGesture)
            {
                if (Stopwatch.GetElapsedTime(_touchStartTimestamp).TotalMilliseconds >= TouchHoldThresholdMs)
                {
                    stopTimer = true;
                    _isPendingTouchGesture = false;
                    _isSelectingLoop = true;
                    _loopDragCurrentBar = MapPositionXToBarNumber(song, x, width);
                    shouldInvalidate = true;
                }
                else if (Math.Pow(x - _touchPressOriginX, 2) + Math.Pow(y - _touchPressOriginY, 2) > TouchMoveSlopPx * TouchMoveSlopPx)
                {
                    stopTimer = true;
                    _isPendingTouchGesture = false;
                    _isSeeking = true;
                    seekMs = MapPositionXToSongMs(song, x, width);
                }
                handled = true;
            }
            else if (_isSelectingLoop)
            {
                int bar = MapPositionXToBarNumber(song, x, width);
                if (bar != _loopDragCurrentBar)
                {
                    _loopDragCurrentBar = bar;
                    shouldInvalidate = true;
                }
                handled = true;
            }
            else if (_isSeeking)
            {
                seekMs = MapPositionXToSongMs(song, x, width);
                handled = true;
            }
        }

        if (stopTimer)
        {
            _onStopHoldTimer?.Invoke();
        }
        if (seekMs >= 0.0)
        {
            SeekRequested?.Invoke(seekMs);
        }
        if (shouldInvalidate)
        {
            InvalidateVisual();
        }
        return handled;
    }

    /// <summary>Completes a seek or loop-selection gesture on pointer release.</summary>
    public bool HandlePointerReleased(uint pointerId, double x, double width, bool isTouchOrPen)
    {
        double seekMs = -1.0;
        int loopStart = -1, loopEnd = -1;
        bool shouldInvalidate = false;

        lock (_drawSync)
        {
            if (IsIgnoredTouchPointerLocked(pointerId, isTouchOrPen))
            {
                return false;
            }

            bool wasPending = _isPendingTouchGesture, wasSelecting = _isSelectingLoop, wasSeeking = _isSeeking;
            if (!wasPending && !wasSelecting && !wasSeeking)
            {
                return false;
            }

            int anchorBar = _loopDragAnchorBar;
            long touchStart = _touchStartTimestamp;
            SongModel? song = _engine?.CurrentSong;
            ResetGestureStateLocked();

            if (wasPending)
            {
                if (song is { DurationMs: > 0.0 } && width > 1.0)
                {
                    if (Stopwatch.GetElapsedTime(touchStart).TotalMilliseconds >= TouchHoldThresholdMs && song.BarsSpan.Length > 0)
                    {
                        int endBar = MapPositionXToBarNumber(song, x, width);
                        loopStart = Math.Min(anchorBar, endBar);
                        loopEnd = Math.Max(anchorBar, endBar);
                    }
                    else
                    {
                        seekMs = MapPositionXToSongMs(song, x, width);
                    }
                }
                shouldInvalidate = true;
            }
            else if (wasSelecting)
            {
                if (song is { BarsSpan.Length: > 0 } && width > 1.0)
                {
                    int endBar = MapPositionXToBarNumber(song, x, width);
                    loopStart = Math.Min(anchorBar, endBar);
                    loopEnd = Math.Max(anchorBar, endBar);
                }
                shouldInvalidate = true;
            }
        }

        _onStopHoldTimer?.Invoke();
        if (loopStart > 0 && loopEnd > 0)
        {
            LoopRangeSelected?.Invoke(loopStart, loopEnd);
        }
        else if (seekMs >= 0.0)
        {
            SeekRequested?.Invoke(seekMs);
        }
        if (shouldInvalidate)
        {
            InvalidateVisual();
        }
        return true;
    }

    /// <summary>Cancels any active gesture when pointer capture is lost.</summary>
    public void HandlePointerCaptureLost()
    {
        bool hadState;
        lock (_drawSync)
        {
            hadState = _isSeeking || _isSelectingLoop || _isPendingTouchGesture || _activeTouchPointerId.HasValue;
            ResetGestureStateLocked();
        }
        _onStopHoldTimer?.Invoke();
        if (hadState)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Promotes a pending touch/pen hold gesture into loop-selection mode after <see cref="TouchHoldThresholdMs"/>.</summary>
    public void HandleTouchHoldElapsed(double width)
    {
        bool promoted = false;
        lock (_drawSync)
        {
            if (_isPendingTouchGesture && _engine?.CurrentSong is not null && width > 1.0)
            {
                _isPendingTouchGesture = false;
                _isSelectingLoop = true;
                promoted = true;
            }
        }
        if (promoted)
        {
            InvalidateVisual();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _onStopHoldTimer?.Invoke();
        lock (_drawSync)
        {
            ResetGestureStateLocked();
        }
        DisposeResources();
    }

    internal void DrawFrame(SKCanvas canvas, float width, float height)
    {
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 1f || height <= 1f)
        {
            return;
        }
        lock (_drawSync)
        {
            DrawFrameCore(canvas, width, height);
        }
    }

    private bool SyncSongLocked(SongModel? song)
    {
        if (ReferenceEquals(_cachedSong, song))
        {
            return false;
        }
        _cachedSong = song;
        Array.Clear(_densityBuckets);
        DisposeBarLabels();
        _surfaceCache.InvalidateImageOnly();

        if (song is { DurationMs: > 0.0 })
        {
            double durationMs = song.DurationMs;
            ReadOnlySpan<SongNote> notes = song.NotesSpan;
            float maxCount = 1f;
            for (int i = 0; i < notes.Length; i++)
            {
                int bucket = (int)(Math.Clamp(notes[i].StartTimeMs / durationMs, 0.0, 0.999999) * DensityBucketCount);
                if (++_densityBuckets[bucket] > maxCount)
                {
                    maxCount = _densityBuckets[bucket];
                }
            }

            for (int i = 0; i < DensityBucketCount; i++)
            {
                _densityBuckets[i] /= maxCount;
            }
            RebuildBarLabelsIfReady();
        }

        return true;
    }

    private void DrawFrameCore(SKCanvas canvas, float width, float height)
    {
        EnsureResources();
        SongModel? song = _engine?.CurrentSong;
        if (!ReferenceEquals(song, _cachedSong))
        {
            SyncSongLocked(song);
        }

        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        p.FillAa.Color = _theme.Color(0xFF242424, 0xFFF6F7F9);
        canvas.DrawRoundRect(new SKRect(0f, 0f, width, height), 4f, 4f, p.FillAa);
        p.StrokeAa.Color = _theme.Color(0xFF3A3A3A, 0xFFD8DCE3);
        p.StrokeAa.StrokeWidth = 1f;
        canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, width - 0.5f, height - 0.5f), 4f, 4f, p.StrokeAa);

        if (song is not { DurationMs: > 0.0 })
        {
            return;
        }
        double durationMs = song.DurationMs;
        PracticeRenderSnapshot? snapshot = _engine?.Snapshot;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;

        if (_isSelectingLoop && bars.Length > 0)
        {
            int sBar = Math.Min(_loopDragAnchorBar, _loopDragCurrentBar), eBar = Math.Max(_loopDragAnchorBar, _loopDragCurrentBar);
            DrawLoopHighlight(canvas, width, height, durationMs, bars[Math.Clamp(sBar - 1, 0, bars.Length - 1)].StartTimeMs, bars[Math.Clamp(eBar - 1, 0, bars.Length - 1)].EndTimeMs, isPreview: true);
        }
        else if (snapshot is { IsLoopEnabled: true } && snapshot.LoopEndMs > snapshot.LoopStartMs)
        {
            DrawLoopHighlight(canvas, width, height, durationMs, snapshot.LoopStartMs, snapshot.LoopEndMs, isPreview: false);
        }

        if (!_surfaceCache.TryDraw(canvas, 0f, 0f, width, height, _isDarkTheme, 0, song, out float scaleX, out _, scaleCanvas: true, _recordFg))
        {
            DrawStaticForeground(canvas, song, width, height, durationMs, scaleX);
        }

        float margin = Math.Min(6f, width * 0.5f);
        float cursorX = Math.Clamp((float)((snapshot?.CurrentSongMs ?? 0.0) / durationMs * width), margin, width - margin);
        _cursorPaint!.Color = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
        canvas.DrawLine(cursorX, 0f, cursorX, height, _cursorPaint);
        canvas.DrawCircle(cursorX, 5f, 3.5f, _cursorPaint);
    }

    private void RecordStaticForeground(SKCanvas canvas, float width, float height, int pxW, int pxH, float scaleX, float scaleY)
    {
        if (_cachedSong is { DurationMs: > 0.0 } song)
        {
            DrawStaticForeground(canvas, song, width, height, song.DurationMs, scaleX);
        }
    }

    private void DrawStaticForeground(SKCanvas canvas, SongModel song, float width, float height, double durationMs, float scaleX)
    {
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        p.FillSharp.Color = _theme.Color(0x8C60CDFF, 0x78005FB8);
        float bucketW = width / DensityBucketCount, maxBarH = Math.Max(4f, height - 18f);
        for (int i = 0; i < DensityBucketCount; i++)
        {
            if (_densityBuckets[i] <= 0.001f)
            {
                continue;
            }
            float bh = Math.Max(2f, _densityBuckets[i] * maxBarH);
            canvas.DrawRect(i * bucketW, height - bh - 2f, Math.Max(1f, bucketW - 0.5f), bh, p.FillSharp);
        }

        p.FillSharp.Color = _theme.Color(0xFF444444, 0xFFC6CCD6);
        p.FillAa.Color = _theme.Color(0xFFC5C5C5, 0xFF52525B);
        int tickPxW = SkiaRenderCache.ComputeSnappedStrokePx(scaleX, 1f);
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        float lastLabelEndX = -100f;
        for (int i = 0; i < bars.Length; i++)
        {
            float bx = (float)(bars[i].StartTimeMs / durationMs * width);
            SkiaRenderCache.DrawSnappedVerticalBar(canvas, bx, 0f, 10f, tickPxW, p.FillSharp);
            if ((uint)i < (uint)_barLabelBlobs.Length && _barLabelBlobs[i].Blob is not null)
            {
                float lw = _barLabelBlobs[i].Width;
                float labelX = bx < 8f ? Math.Max(bx + 3f, 12f) : bx + 3f;
                if (labelX >= lastLabelEndX + 8f && labelX + lw < width - 4f)
                {
                    canvas.DrawText(_barLabelBlobs[i].Blob, labelX, 12.5f, p.FillAa);
                    lastLabelEndX = labelX + lw;
                }
            }
        }
    }

    private void DrawLoopHighlight(SKCanvas canvas, float width, float height, double durationMs, double startMs, double endMs, bool isPreview)
    {
        float x1 = Math.Clamp((float)(startMs / durationMs * width), 0f, width), x2 = Math.Clamp((float)(endMs / durationMs * width), x1, width);
        if (x2 - x1 < 2f)
        {
            x1 = Math.Max(0f, x2 - 2f);
        }
        SKColor edge = isPreview ? _theme.Color(0xFFFCE100, 0xFF9D5D00) : _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        p.FillSharp.Color = SkiaRenderCache.WithAlpha(edge, isPreview ? (byte)(_isDarkTheme ? 64 : 56) : (byte)(_isDarkTheme ? 56 : 48));
        canvas.DrawRect(x1, 0f, x2 - x1, height, p.FillSharp);
        p.StrokeSharp.Color = edge;
        p.StrokeSharp.StrokeWidth = 2f;
        canvas.DrawLine(x1, 0f, x1, height, p.StrokeSharp);
        canvas.DrawLine(x2, 0f, x2, height, p.StrokeSharp);
    }

    private static double MapPositionXToSongMs(SongModel song, double x, double width) => Math.Clamp(x / width, 0.0, 1.0) * song.DurationMs;

    private static int MapPositionXToBarNumber(SongModel song, double x, double width)
    {
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        return bars.IsEmpty ? 1 : MetronomeScheduler.FindBarAtSongMs(bars, MapPositionXToSongMs(song, x, width)).BarNumber;
    }

    private bool IsIgnoredTouchPointerLocked(uint pointerId, bool isTouchOrPen)
        => isTouchOrPen && _activeTouchPointerId.HasValue && pointerId != _activeTouchPointerId.Value;

    private void ResetGestureStateLocked()
    {
        _isSeeking = _isSelectingLoop = _isPendingTouchGesture = false;
        _activeTouchPointerId = null;
    }

    private void EnsureResources()
    {
        if (_resourcesReady)
        {
            return;
        }
        _labelFont = new SKFont(FluentSkiaTypography.SharedUiTypeface, 12f);
        _paints = new SkiaRenderCache.SkiaPaintBundle();
        _cursorPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.StrokeAndFill, StrokeWidth = 2f };
        _resourcesReady = true;
        RebuildBarLabelsIfReady();
    }

    private void RebuildBarLabelsIfReady()
    {
        if (!_resourcesReady || _labelFont is null || _cachedSong is null)
        {
            return;
        }
        ReadOnlySpan<BarMarker> bars = _cachedSong.BarsSpan;
        _barLabelBlobs = new SkiaRenderCache.CachedTextBlob[bars.Length];
        for (int i = 0; i < bars.Length; i++)
        {
            _barLabelBlobs[i] = SkiaRenderCache.CreateTextBlob(bars[i].BarNumber.ToString(CultureInfo.InvariantCulture), _labelFont);
        }
    }

    private void DisposeBarLabels()
    {
        SkiaRenderCache.DisposeBlobArray(_barLabelBlobs);
        _barLabelBlobs = [];
    }

    private void DisposeResources()
    {
        lock (_drawSync)
        {
            _surfaceCache.Invalidate();
            if (!_resourcesReady)
            {
                return;
            }
            _resourcesReady = false;
            DisposeBarLabels();
            SkiaRenderCache.DisposeAndNull(ref _labelFont);
            SkiaRenderCache.DisposeAndNull(ref _paints);
            SkiaRenderCache.DisposeAndNull(ref _cursorPaint);
        }
    }
}
