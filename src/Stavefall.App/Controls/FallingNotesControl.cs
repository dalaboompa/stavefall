using System.Globalization;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Zero-per-frame-allocation Skia control rendering falling MIDI note blocks, bar grid, flashes, overlays, and 88-key piano.</summary>
public sealed class FallingNotesControl : Control, IDisposable
{
    /// <summary>Lowest MIDI pitch on a standard 88-key piano (A0 = 21).</summary>
    public const int MinPianoPitch = 21;

    /// <summary>Highest MIDI pitch on a standard 88-key piano (C8 = 108).</summary>
    public const int MaxPianoPitch = 108;

    /// <summary>Minimum supported fall speed multiplier.</summary>
    public const double MinFallSpeed = 0.25;

    /// <summary>Maximum supported fall speed multiplier.</summary>
    public const double MaxFallSpeed = 4.0;

    private const double BaseLookaheadMs = 2500.0;
    private const int MaxCachedCountInBeats = 16, MaxTouchSlots = 16;

    private static readonly string[,] CountInStrings = CreateCountInStrings();

    private struct KeyGeometry
    {
        public float X, Width, Height;
        public int WhiteIndex;
        public bool IsBlack, IsValid;
    }

    private struct ActiveTouchSlot
    {
        public int PointerId, Pitch;
    }

    private readonly SkiaRenderCache.SkiaDrawOperation _drawOp;
    private readonly SkiaRenderCache.SkiaSurfaceCache _kbCache = new();
    private readonly SkiaRenderCache.SurfaceRecorder _recordKeyboard;
    private readonly Lock _drawSync = new();
    private readonly KeyGeometry[] _keys = new KeyGeometry[128];
    private readonly ActiveTouchSlot[] _touchSlots = new ActiveTouchSlot[MaxTouchSlots];
    private readonly byte[] _touchedKeyRefCounts = new byte[128];
    private readonly List<Visual> _trackedAncestors = new(8);
    private readonly SkiaRenderCache.CachedTextBlob[] _whiteKeyBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _blockNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _compactNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _compactPitchClassBlobs = new SkiaRenderCache.CachedTextBlob[12];
    private readonly SkiaRenderCache.CachedTextBlob[,] _countInBlobs = new SkiaRenderCache.CachedTextBlob[MaxCachedCountInBeats + 1, MaxCachedCountInBeats + 1];

    private EventHandler<AvaloniaPropertyChangedEventArgs>? _ancestorPropHandler;
    private int _activeTouchCount, _totalTouchedKeyCount;
    private SkiaRenderCache.CachedTextBlob[] _barLabelBlobs = [];
    private SkiaRenderCache.CachedTextBlob _waitingBlob, _sustainActiveBlob, _sustainIdleBlob, _noSongBlob;

    private PracticeEngine? _engine;
    private SongModel? _cachedSong;
    private ulong _songPitchMaskLo, _songPitchMaskHi;
    private bool _songBlobsWarmed, _showNoteNames = true, _isDarkTheme, _isKeyboardOnly, _resourcesReady;
    private double _maxNoteDurationMs = 500.0, _fallSpeed = 1.0;
    private SKColor _rightHandColor = new(0x25, 0x63, 0xEB), _leftHandColor = new(0x16, 0xA3, 0x4A);
    private CanvasTheme _theme = CanvasTheme.Light;
    private ContrastColors? _contrast;
    private float _cachedWidth = -1f, _cachedHeight = -1f, _cachedHitLineY, _cachedWhiteKeyWidth;
    internal const float LabelFontSize = 12f, CompactLabelFontSize = 10f;
    private SKFont? _keyFont, _compactFont, _blockFont, _barFont, _bannerFont;
    private LabelTierWidths _labelTiers = new(float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue);
    private SkiaRenderCache.SkiaPaintBundle? _paints;
    private SKPath? _edgeArrowPath;

    /// <summary>Initializes a new instance of <see cref="FallingNotesControl"/>.</summary>
    public FallingNotesControl()
    {
        _drawOp = new SkiaRenderCache.SkiaDrawOperation(DrawFrame);
        _recordKeyboard = DrawRestingKeyboardKeys;
        ClipToBounds = true;
    }

    /// <summary>Raised when an on-screen piano key is touched/pressed or released (<c>pitch, isPressed</c>).</summary>
    public event Action<int, bool>? PianoKeyTouched;

    /// <summary>Gets or sets the fall speed (zoom) multiplier clamped to <c>[0.25, 4.0]</c>.</summary>
    public double FallSpeed
    {
        get
        {
            lock (_drawSync)
            {
                return _fallSpeed;
            }
        }
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, MinFallSpeed, MaxFallSpeed) : 1.0;
            bool changed;
            lock (_drawSync)
            {
                changed = Math.Abs(_fallSpeed - clamped) > 1e-6;
                if (changed)
                {
                    _fallSpeed = clamped;
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn on piano keys and falling note blocks.</summary>
    public bool ShowNoteNames
    {
        get
        {
            lock (_drawSync)
            {
                return _showNoteNames;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _showNoteNames != value;
                if (changed)
                {
                    _showNoteNames = value;
                    if (value)
                    {
                        _songBlobsWarmed = false;
                    }
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the control renders using dark theme colors.</summary>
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
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether only the 88-key piano keyboard is rendered.</summary>
    public bool IsKeyboardOnly
    {
        get
        {
            lock (_drawSync)
            {
                return _isKeyboardOnly;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _isKeyboardOnly != value;
            }
            if (!changed)
            {
                return;
            }
            ReleaseAllTouchKeys();
            lock (_drawSync)
            {
                _isKeyboardOnly = value;
                _cachedWidth = -1f;
            }
            InvalidateVisual();
        }
    }

    /// <summary>Gets or sets the hex color used for right-hand falling notes and highlights.</summary>
    public string RightHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _rightHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _rightHandColor, value, this);
    }

    /// <summary>Gets or sets the hex color used for left-hand falling notes and highlights.</summary>
    public string LeftHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _leftHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _leftHandColor, value, this);
    }

    /// <summary>Binds the control to a <see cref="PracticeEngine"/> instance.</summary>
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

    /// <summary>Pre-caches song-level bar number labels and note duration bounds whenever a new song is loaded.</summary>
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

    /// <summary>Releases offscreen cached keyboard bitmap images when the control is hidden or inactive.</summary>
    public void ReleaseCachedImages()
    {
        lock (_drawSync)
        {
            _kbCache.Invalidate();
        }
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        _drawOp.UpdateBounds(new Rect(0, 0, Bounds.Width, Bounds.Height));
        context.Custom(_drawOp);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseAllTouchKeys();
        DisposeResources();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == IsVisibleProperty && !IsVisible) || (change.Property == IsEnabledProperty && !IsEnabled) || (change.Property == IsEffectivelyEnabledProperty && !IsEffectivelyEnabled))
        {
            ReleaseAllTouchKeys();
        }
    }

    /// <inheritdoc />
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEffectivelyVisible || !IsEffectivelyEnabled)
        {
            return;
        }
        PointerPoint pt = e.GetCurrentPoint(this);
        if (pt.Pointer.Type != PointerType.Touch && !pt.Properties.IsLeftButtonPressed)
        {
            return;
        }
        int pitch = HitTestPianoKey(pt.Position);
        if (pitch < 0)
        {
            return;
        }
        e.Pointer.Capture(this);
        AssignTouchSlot(e.Pointer.Id, pitch);
        InvalidateVisual();
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        int slotIdx;
        lock (_drawSync)
        {
            slotIdx = FindTouchSlotIndex(e.Pointer.Id);
        }
        if (slotIdx < 0)
        {
            return;
        }

        int newPitch = HitTestPianoKey(e.GetPosition(this)), releasedPitch = -1, pressedPitch = -1;
        bool changed;
        lock (_drawSync)
        {
            slotIdx = FindTouchSlotIndex(e.Pointer.Id);
            changed = slotIdx >= 0 && RetargetTouchSlotLocked(slotIdx, newPitch, ref releasedPitch, ref pressedPitch);
        }
        if (slotIdx < 0)
        {
            return;
        }
        if (changed)
        {
            RaiseTouchTransitions(releasedPitch, pressedPitch);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    /// <inheritdoc />
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (ReleaseTouchSlot(e.Pointer.Id))
        {
            if (Equals(e.Pointer.Captured, this))
            {
                e.Pointer.Capture(null);
            }
            InvalidateVisual();
            e.Handled = true;
        }
    }

    /// <inheritdoc />
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (ReleaseTouchSlot(e.Pointer.Id))
        {
            InvalidateVisual();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ReleaseAllTouchKeys();
        DisposeResources();
    }

    internal int HitTestPianoKey(Point p)
    {
        float width = (float)Bounds.Width, height = (float)Bounds.Height;
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 1f || height <= 1f || p.X < 0.0 || p.X > width || p.Y < 0.0 || p.Y > height)
        {
            return -1;
        }
        lock (_drawSync)
        {
            EnsureLayout(width, height);
            float yInKb = (float)p.Y - _cachedHitLineY;
            if ((!_isKeyboardOnly && p.Y < _cachedHitLineY) || yInKb < 0f)
            {
                return -1;
            }
            float x = (float)p.X;
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantBlack = pass == 0;
                for (int pitch = MinPianoPitch; pitch <= MaxPianoPitch; pitch++)
                {
                    KeyGeometry k = _keys[pitch];
                    if (k.IsValid && k.IsBlack == wantBlack && x >= k.X && x <= k.X + k.Width && yInKb <= k.Height)
                    {
                        return pitch;
                    }
                }
            }
        }

        return -1;
    }

    internal void AssignTouchSlot(int pointerId, int pitch)
    {
        int releasedPitch = -1, pressedPitch = -1;
        bool changed;
        lock (_drawSync)
        {
            int existing = FindTouchSlotIndex(pointerId);
            if (existing >= 0)
            {
                changed = RetargetTouchSlotLocked(existing, pitch, ref releasedPitch, ref pressedPitch);
            }
            else if (_activeTouchCount >= MaxTouchSlots)
            {
                changed = false;
            }
            else
            {
                _touchSlots[_activeTouchCount++] = new ActiveTouchSlot { PointerId = pointerId, Pitch = pitch };
                if (pitch is >= MinPianoPitch and <= MaxPianoPitch && AdjustTouchedPitchLocked(pitch, +1))
                {
                    pressedPitch = pitch;
                }
                changed = true;
            }
        }

        if (changed)
        {
            RaiseTouchTransitions(releasedPitch, pressedPitch);
        }
    }

    internal bool ReleaseTouchSlot(int pointerId)
    {
        int releasedPitch = -1;
        lock (_drawSync)
        {
            int idx = FindTouchSlotIndex(pointerId);
            if (idx < 0)
            {
                return false;
            }
            int oldPitch = _touchSlots[idx].Pitch, lastIdx = --_activeTouchCount;
            if (idx < lastIdx)
            {
                _touchSlots[idx] = _touchSlots[lastIdx];
            }
            _touchSlots[lastIdx] = default;
            if (oldPitch is >= MinPianoPitch and <= MaxPianoPitch && AdjustTouchedPitchLocked(oldPitch, -1))
            {
                releasedPitch = oldPitch;
            }
        }

        RaiseTouchTransitions(releasedPitch, pressedPitch: -1);
        return true;
    }

    internal (int ActiveTouchSlots, int TotalTouchedKeys) GetTouchStateForTest()
    {
        lock (_drawSync)
        {
            return (_activeTouchCount, _totalTouchedKeyCount);
        }
    }

    internal void ReleaseAllTouchKeys()
    {
        bool hadTouches;
        ulong releasedLo = 0, releasedHi = 0;
        lock (_drawSync)
        {
            hadTouches = _activeTouchCount != 0 || _totalTouchedKeyCount != 0;
            if (hadTouches)
            {
                Array.Clear(_touchSlots, 0, _activeTouchCount);
                _activeTouchCount = _totalTouchedKeyCount = 0;
                for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
                {
                    if (_touchedKeyRefCounts[p] > 0)
                    {
                        _touchedKeyRefCounts[p] = 0;
                        if (p < 64)
                        {
                            releasedLo |= 1UL << p;
                        }
                        else
                        {
                            releasedHi |= 1UL << (p - 64);
                        }
                    }
                }
            }
        }

        UnregisterTouchVisibilityHooks();
        if (!hadTouches)
        {
            return;
        }
        EmitMaskReleases(releasedLo, 0);
        EmitMaskReleases(releasedHi, 64);
        InvalidateVisual();
    }

    internal float GetCachedBlockNoteLabelWidth(int pitch)
    {
        lock (_drawSync)
        {
            EnsureResources();
            return GetOrCreateNoteBlob(_blockNoteBlobs, pitch, _blockFont).Width;
        }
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

    private void EmitMaskReleases(ulong mask, int offset)
    {
        while (mask != 0)
        {
            int p = offset + BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            PianoKeyTouched?.Invoke(p, false);
        }
    }

    private int FindTouchSlotIndex(int pointerId)
    {
        for (int i = 0; i < _activeTouchCount; i++)
        {
            if (_touchSlots[i].PointerId == pointerId)
            {
                return i;
            }
        }
        return -1;
    }

    private bool RetargetTouchSlotLocked(int slotIdx, int newPitch, ref int releasedPitch, ref int pressedPitch)
    {
        int oldPitch = _touchSlots[slotIdx].Pitch;
        if (oldPitch == newPitch)
        {
            return false;
        }
        _touchSlots[slotIdx].Pitch = newPitch;
        if (oldPitch is >= MinPianoPitch and <= MaxPianoPitch && AdjustTouchedPitchLocked(oldPitch, -1))
        {
            releasedPitch = oldPitch;
        }
        if (newPitch is >= MinPianoPitch and <= MaxPianoPitch && AdjustTouchedPitchLocked(newPitch, +1))
        {
            pressedPitch = newPitch;
        }
        return true;
    }

    private bool AdjustTouchedPitchLocked(int pitch, int delta)
    {
        byte prev = _touchedKeyRefCounts[pitch];
        if (delta > 0)
        {
            if (prev >= byte.MaxValue)
            {
                return false;
            }
            _touchedKeyRefCounts[pitch] = (byte)(prev + 1);
            if (prev != 0)
            {
                return false;
            }
            _totalTouchedKeyCount++;
            return true;
        }

        if (prev == 0)
        {
            return false;
        }
        byte next = (byte)(prev - 1);
        _touchedKeyRefCounts[pitch] = next;
        if (next != 0)
        {
            return false;
        }
        _totalTouchedKeyCount = Math.Max(0, _totalTouchedKeyCount - 1);
        return true;
    }

    private void RaiseTouchTransitions(int releasedPitch, int pressedPitch)
    {
        bool anyTouchActive;
        lock (_drawSync)
        {
            anyTouchActive = _totalTouchedKeyCount > 0 || _activeTouchCount > 0;
        }
        if (pressedPitch >= 0 && anyTouchActive)
        {
            RegisterTouchVisibilityHooks();
        }
        else if (!anyTouchActive)
        {
            UnregisterTouchVisibilityHooks();
        }
        if (releasedPitch >= 0)
        {
            PianoKeyTouched?.Invoke(releasedPitch, false);
        }
        if (pressedPitch >= 0)
        {
            PianoKeyTouched?.Invoke(pressedPitch, true);
        }
    }

    private void RegisterTouchVisibilityHooks()
    {
        if (_trackedAncestors.Count > 0)
        {
            return;
        }
        _ancestorPropHandler ??= OnAncestorPropertyChanged;
        for (Visual? v = this.GetVisualParent(); v is not null; v = v.GetVisualParent())
        {
            v.PropertyChanged += _ancestorPropHandler;
            _trackedAncestors.Add(v);
        }
    }

    private void UnregisterTouchVisibilityHooks()
    {
        if (_trackedAncestors.Count == 0 || _ancestorPropHandler is null)
        {
            return;
        }
        for (int i = 0; i < _trackedAncestors.Count; i++)
        {
            _trackedAncestors[i].PropertyChanged -= _ancestorPropHandler;
        }
        _trackedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && e.NewValue is false)
        {
            ReleaseAllTouchKeys();
        }
    }

    private bool SyncSongLocked(SongModel? song)
    {
        if (ReferenceEquals(_cachedSong, song))
        {
            return false;
        }
        _cachedSong = song;
        DisposeBarLabelBlobs();
        _songPitchMaskLo = _songPitchMaskHi = 0;
        _songBlobsWarmed = false;
        if (song is null)
        {
            _maxNoteDurationMs = 500.0;
            return true;
        }

        double maxDur = 100.0;
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        for (int i = 0; i < notes.Length; i++)
        {
            if (notes[i].DurationMs > maxDur)
            {
                maxDur = notes[i].DurationMs;
            }
            int p = notes[i].NoteNumber;
            if ((uint)p < 64u)
            {
                _songPitchMaskLo |= 1UL << p;
            }
            else if ((uint)p < 128u)
            {
                _songPitchMaskHi |= 1UL << (p - 64);
            }
        }

        _maxNoteDurationMs = maxDur;
        RebuildBarLabelBlobsIfReady();
        return true;
    }

    private void DrawFrameCore(SKCanvas canvas, float width, float height)
    {
        EnsureResources();
        EnsureLayout(width, height);
        SongModel? song = _engine?.CurrentSong;
        if (!ReferenceEquals(song, _cachedSong))
        {
            SyncSongLocked(song);
        }
        if (!_songBlobsWarmed)
        {
            WarmSongBlobsIfReady();
        }

        float hitLineY = _cachedHitLineY;
        PracticeRenderSnapshot? snapshot = _engine?.Snapshot;
        SkiaRenderCache.ExtractCanvasScale(canvas, out float scaleX, out float scaleY);
        int laneStrokePx = SkiaRenderCache.ComputeSnappedStrokePx(scaleX, 1f);

        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        SKColor canvasBg = _theme.Color(0xFF1B1B1B, 0xFFF4F5F7);
        p.FillSharp.Color = canvasBg;
        canvas.DrawRect(0f, 0f, width, height, p.FillSharp);

        if (!_isKeyboardOnly)
        {
            p.FillSharp.Color = _theme.Color(0xFF2A2A2A, 0xFFE2E5EC);
            for (int pitch = MinPianoPitch; pitch <= MaxPianoPitch; pitch++)
            {
                if (pitch % 12 == 0 && _keys[pitch].IsValid)
                {
                    SkiaRenderCache.DrawSnappedVerticalBar(canvas, _keys[pitch].X, 0f, hitLineY, laneStrokePx, p.FillSharp);
                }
            }

            double currentMs = snapshot?.CurrentSongMs ?? 0.0, lookaheadMs = BaseLookaheadMs / _fallSpeed;
            float pixelsPerMs = hitLineY / (float)lookaheadMs;
            canvas.Save();
            canvas.ClipRect(new SKRect(0f, 0f, width, hitLineY));
            if (song is not null)
            {
                DrawBarLinesAndNumbers(canvas, song, width, hitLineY, currentMs, lookaheadMs, pixelsPerMs);
                if (snapshot is not null)
                {
                    DrawFallingNoteBlocks(canvas, song, snapshot, canvasBg, width, hitLineY, currentMs, lookaheadMs, pixelsPerMs);
                }
            }
            else if (_noSongBlob.Blob is not null)
            {
                p.FillAa.Color = _theme.Color(0xFFC5C5C5, 0xFF616161);
                canvas.DrawText(_noSongBlob.Blob, width * 0.5f - _noSongBlob.MidX, hitLineY * 0.5f - _noSongBlob.MidY, p.FillAa);
            }

            if (snapshot is not null)
            {
                DrawHitFlashesAboveHitLine(canvas, snapshot, hitLineY);
            }
            canvas.Restore();
        }

        float metroPulse = snapshot is not null && (snapshot.MetronomeEnabled || snapshot.IsCountingIn) ? snapshot.MetronomeFlashIntensity : 0f;
        float hitStrokeLogical = 2f;
        if (metroPulse > 0.05f && snapshot is not null)
        {
            byte alpha = (byte)(snapshot.IsMetronomeDownbeat ? 180 + 75 * metroPulse : 160 + 95 * metroPulse);
            p.FillSharp.Color = SkiaRenderCache.WithAlpha(snapshot.IsMetronomeDownbeat ? _theme.Color(0xFFFCE100, 0xFF9D5D00) : _theme.Color(0xFF60CDFF, 0xFF005FB8), alpha);
            hitStrokeLogical = 2.5f + 2.0f * metroPulse;
        }
        else
        {
            p.FillSharp.Color = _theme.Color(0xFF464646, 0xFFB4BCC8);
        }

        SkiaRenderCache.DrawSnappedHorizontalBar(canvas, 0f, width, hitLineY, SkiaRenderCache.ComputeSnappedStrokePx(scaleY, hitStrokeLogical), p.FillSharp);
        DrawKeyboard(canvas, snapshot, width, hitLineY, height);
        if (!_isKeyboardOnly && snapshot is not null)
        {
            DrawStatusOverlays(canvas, snapshot, width, hitLineY);
        }
    }

    private void WarmSongBlobsIfReady()
    {
        if (!_resourcesReady)
        {
            return;
        }
        for (int half = 0; half < 2; half++)
        {
            ulong mask = half == 0 ? _songPitchMaskLo : _songPitchMaskHi;
            int offset = half * 64;
            while (mask != 0)
            {
                int p = offset + BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                if (p < MinPianoPitch || p > MaxPianoPitch)
                {
                    _ = GetOrCreateNoteBlob(_blockNoteBlobs, p, _blockFont);
                    _ = GetOrCreateNoteBlob(_whiteKeyBlobs, p, _keyFont);
                }
                else if (_showNoteNames)
                {
                    _ = GetOrCreateNoteBlob(_blockNoteBlobs, p, _blockFont);
                    _ = GetOrCreateNoteBlob(_compactNoteBlobs, p, _compactFont);
                    _ = GetOrCreatePitchClassBlob(p % 12);
                }
            }
        }

        _songBlobsWarmed = true;
    }

    private void DrawBarLinesAndNumbers(SKCanvas canvas, SongModel song, float width, float hitLineY, double currentMs, double lookaheadMs, float pixelsPerMs)
    {
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        if (bars.IsEmpty)
        {
            return;
        }
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        p.StrokeSharp.Color = _theme.Color(0xFF363636, 0xFFD0D5DF);
        p.StrokeSharp.StrokeWidth = 1f;
        p.FillAa.Color = _theme.Color(0xFF9E9E9E, 0xFF616161);

        double maxVisibleMs = currentMs + lookaheadMs;
        for (int i = FindFirstBarIndex(bars, currentMs - 50.0); i < bars.Length; i++)
        {
            if (bars[i].StartTimeMs > maxVisibleMs)
            {
                break;
            }
            float y = hitLineY - (float)((bars[i].StartTimeMs - currentMs) * pixelsPerMs);
            if (y < 0f || y > hitLineY)
            {
                continue;
            }
            canvas.DrawLine(0f, y, width, y, p.StrokeSharp);
            if ((uint)i < (uint)_barLabelBlobs.Length && _barLabelBlobs[i].Blob is not null)
            {
                canvas.DrawText(_barLabelBlobs[i].Blob, 8f, y - 4f, p.FillAa);
            }
        }
    }

    private void DrawFallingNoteBlocks(SKCanvas canvas, SongModel song, PracticeRenderSnapshot snapshot, SKColor canvasBg, float width, float hitLineY, double currentMs, double lookaheadMs, float pixelsPerMs)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (notes.IsEmpty)
        {
            return;
        }
        ReadOnlySpan<HandAssignment> noteHands = snapshot.NoteHands;
        ReadOnlySpan<NoteGrade> noteGrades = snapshot.NoteGrades;
        PracticeHand activeHandFilter = snapshot.Hand;
        bool isGradedMode = snapshot.Mode != PracticeMode.Listen;
        double maxStartMs = currentMs + lookaheadMs;
        float edgeBlockW = Math.Clamp(Math.Max(28f, _cachedWhiteKeyWidth * 1.8f), 24f, Math.Max(28f, width * 0.12f));
        SkiaRenderCache.SkiaPaintBundle p = _paints!;

        for (int i = FindFirstNoteIndexAtOrAfterMs(notes, currentMs - _maxNoteDurationMs - 100.0); i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if (note.StartTimeMs > maxStartMs)
            {
                break;
            }
            if ((uint)note.NoteNumber >= 128u)
            {
                continue;
            }
            bool isBelow = note.NoteNumber < MinPianoPitch, isAbove = note.NoteNumber > MaxPianoPitch, isOutOfRange = isBelow || isAbove;
            KeyGeometry key = _keys[note.NoteNumber];
            if (!isOutOfRange && !key.IsValid)
            {
                continue;
            }
            HandAssignment hand = (uint)i < (uint)noteHands.Length ? noteHands[i] : note.DefaultHand;
            if (hand == HandAssignment.Ignored)
            {
                continue;
            }

            float bottomY = hitLineY - (float)((note.StartTimeMs - currentMs) * pixelsPerMs);
            float blockH = Math.Max(6f, (float)(Math.Max(note.DurationMs, 30.0) * pixelsPerMs)), topY = bottomY - blockH;
            if (bottomY < 0f || topY > hitLineY)
            {
                continue;
            }

            float blockX = isBelow ? 4f : isAbove ? Math.Max(4f, width - edgeBlockW - 4f) : key.X + 1f;
            float blockW = isOutOfRange ? edgeBlockW : Math.Max(3f, key.Width - 2f);
            SKColor baseColor = _theme.Hand(hand == HandAssignment.Left ? _leftHandColor : _rightHandColor, hand == HandAssignment.Left);
            bool isActiveHand = HandSplitter.IsHandActive(hand, activeHandFilter);
            byte alpha = isActiveHand ? (byte)235 : (byte)90;
            NoteGrade grade = (uint)i < (uint)noteGrades.Length ? noteGrades[i] : NoteGrade.Pending;

            SKColor fillColor, borderColor;
            if (isGradedMode && grade == NoteGrade.Miss)
            {
                borderColor = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
                fillColor = SkiaRenderCache.WithAlpha(borderColor, alpha);
            }
            else if (isGradedMode && grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK)
            {
                fillColor = SkiaRenderCache.WithAlpha(baseColor, alpha);
                borderColor = grade == NoteGrade.Perfect ? _theme.Color(0xFFFCE100, 0xFF9D5D00) : _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
            }
            else
            {
                bool isBlack = isOutOfRange ? SkiaRenderCache.IsBlackKeyTable[note.NoteNumber] : key.IsBlack;
                fillColor = isBlack
                    ? new SKColor((byte)Math.Max(0, baseColor.Red - 22), (byte)Math.Max(0, baseColor.Green - 22), (byte)Math.Max(0, baseColor.Blue - 22), alpha)
                    : SkiaRenderCache.WithAlpha(baseColor, alpha);
                borderColor = SkiaRenderCache.WithAlpha(_theme.Color(0xFFFFFFFF, 0xFF000000), _isDarkTheme ? (byte)(isActiveHand ? 95 : 45) : (byte)(isActiveHand ? 70 : 35));
            }

            var rect = new SKRect(blockX, topY, blockX + blockW, bottomY);
            p.FillAa.Color = fillColor;
            canvas.DrawRoundRect(rect, 4f, 4f, p.FillAa);
            p.StrokeAa.Color = borderColor;
            p.StrokeAa.StrokeWidth = grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK ? 1.8f : 1.0f;
            canvas.DrawRoundRect(rect, 4f, 4f, p.StrokeAa);

            // A cross marks missed blocks so a miss never depends on telling red from green.
            // A note is graded a miss after its start has passed the hit line, so the mark sits at the bottom of the visible part.
            float visibleBottomY = Math.Min(bottomY, hitLineY), visibleH = visibleBottomY - topY;
            bool showMissMark = isGradedMode && grade == NoteGrade.Miss && !isOutOfRange && blockW >= 6f && visibleH >= 8f;
            float missMarkSide = Math.Min(blockW, Math.Min(visibleH, 18f));
            if (showMissMark)
            {
                DrawCrossMark(canvas, blockX + blockW * 0.5f, visibleBottomY - missMarkSide * 0.5f, missMarkSide * 0.28f, SkiaRenderCache.SelectContrastingInk(fillColor, canvasBg, isActiveHand ? (byte)255 : (byte)210), 1.6f);
            }

            if (isOutOfRange)
            {
                SKColor ink = SkiaRenderCache.SelectContrastingInk(fillColor, canvasBg, isActiveHand ? (byte)255 : (byte)210);
                float midY = topY + blockH * 0.5f;
                if (blockH >= 10f)
                {
                    DrawEdgeArrow(canvas, isBelow ? blockX + 4f : blockX + blockW - 4f, midY, isBelow, ink);
                }
                if (blockH >= 14f)
                {
                    SkiaRenderCache.CachedTextBlob blob = GetOrCreateNoteBlob(_blockNoteBlobs, note.NoteNumber, _blockFont);
                    if (blob.Blob is not null && blob.Width <= blockW - 10f)
                    {
                        p.FillAa.Color = ink;
                        canvas.DrawText(blob.Blob, (isBelow ? blockX + 8f : blockX + 2f) + (blockW - 10f) * 0.5f - blob.MidX, midY - blob.MidY, p.FillAa);
                    }
                }
            }
            else if (_showNoteNames && blockH >= 12f && blockW >= 8f && (!showMissMark || blockH >= missMarkSide * 2f + 12f))
            {
                SkiaRenderCache.CachedTextBlob blob = SelectBlockLabelBlob(note.NoteNumber, blockW, blockH);
                if (blob.Blob is not null)
                {
                    p.FillAa.Color = SkiaRenderCache.SelectContrastingInk(fillColor, canvasBg, isActiveHand ? (byte)255 : (byte)210);
                    canvas.DrawText(blob.Blob, blockX + blockW * 0.5f - blob.MidX, topY + blockH * 0.5f - blob.MidY, p.FillAa);
                }
            }
        }
    }

    private void DrawHitFlashesAboveHitLine(SKCanvas canvas, PracticeRenderSnapshot snapshot, float hitLineY)
    {
        ReadOnlySpan<float> keyFlashes = snapshot.KeyHitFlash;
        ReadOnlySpan<NoteGrade> keyGrades = snapshot.KeyLastGrade;
        for (int pitch = MinPianoPitch; pitch <= MaxPianoPitch; pitch++)
        {
            float intensity = keyFlashes[pitch];
            if (intensity <= 0.01f || !_keys[pitch].IsValid)
            {
                continue;
            }
            NoteGrade grade = keyGrades[pitch];
            SKColor baseC = grade == NoteGrade.Miss ? _theme.Color(0xFFFF99A4, 0xFFC42B1C)
                : grade == NoteGrade.Perfect ? _theme.Color(0xFFFCE100, 0xFF9D5D00)
                : _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
            _paints!.FillAa.Color = SkiaRenderCache.WithAlpha(baseC, (byte)((grade == NoteGrade.Perfect ? 165 : 155) * intensity));
            float glowH = 18f * intensity + 4f;
            canvas.DrawRect(_keys[pitch].X, hitLineY - glowH, _keys[pitch].Width, glowH, _paints.FillAa);
            if (grade == NoteGrade.Miss)
            {
                float half = Math.Clamp(_keys[pitch].Width * 0.3f, 2.5f, 5f);
                DrawCrossMark(canvas, _keys[pitch].X + _keys[pitch].Width * 0.5f, hitLineY - 26f - half, half, SkiaRenderCache.WithAlpha(baseC, (byte)Math.Clamp((int)(255 * intensity), 0, 255)), 1.8f);
            }
        }
    }

    private void DrawKeyboard(SKCanvas canvas, PracticeRenderSnapshot? snapshot, float width, float hitLineY, float totalHeight)
    {
        float kbH = Math.Max(1f, totalHeight - hitLineY);
        bool cacheHit = _kbCache.TryDraw(canvas, 0f, hitLineY, width, kbH, _isDarkTheme, _isKeyboardOnly ? 1 : 0, _theme, out float scaleX, out float scaleY, scaleCanvas: false, _recordKeyboard);

        if (cacheHit && snapshot is null && _totalTouchedKeyCount == 0)
        {
            if (_showNoteNames && kbH >= 20f)
            {
                SKColor restingColor = _theme.Color(0xFF475569, 0xFF475569);
                for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
                {
                    if (_keys[p].IsValid && !_keys[p].IsBlack)
                    {
                        DrawWhiteKeyLabel(canvas, _keys[p], p, hitLineY, kbH, restingColor);
                    }
                }
            }

            return;
        }

        Span<bool> dirtyWhite = stackalloc bool[128];
        Span<uint> activeSurfaceArgb = stackalloc uint[128];
        ReadOnlySpan<float> keyFlash = snapshot is not null ? snapshot.KeyHitFlash : default;
        SKColor whiteBorder = _theme.Color(0xFF3C3C3C, 0xFFC4CAD4), blackBorder = _theme.Color(0xFF3E3E42, 0xFF27272A);
        SKColor restingInk = _theme.Color(0xFF475569, 0xFF475569);
        int strokePxX = SkiaRenderCache.ComputeSnappedStrokePx(scaleX, 1f);
        int strokePxY = SkiaRenderCache.ComputeSnappedStrokePx(scaleY, 1f);
        bool hasDirtyWhite = false;

        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            KeyGeometry k = _keys[p];
            if (!k.IsValid || k.IsBlack)
            {
                continue;
            }
            bool hasFlash = !keyFlash.IsEmpty && keyFlash[p] > 0.02f, isActive = hasFlash || IsPitchActive(p, snapshot);
            if (!cacheHit || isActive)
            {
                SKColor surface = DrawWhiteKeyCell(canvas, k, p, width, hitLineY, kbH, strokePxX, hasFlash, snapshot);
                if (isActive)
                {
                    dirtyWhite[p] = true;
                    hasDirtyWhite = true;
                    activeSurfaceArgb[p] = (uint)surface;
                }
            }
        }

        if (!cacheHit)
        {
            DrawSnappedWhiteKeyDividers(canvas, width, hitLineY, kbH, strokePxX, strokePxY, whiteBorder);
        }
        else if (hasDirtyWhite)
        {
            DrawDirtyWhiteKeyBorders(canvas, dirtyWhite, width, hitLineY, kbH, strokePxX, strokePxY, whiteBorder);
        }

        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            KeyGeometry k = _keys[p];
            if (!k.IsValid || !k.IsBlack)
            {
                continue;
            }
            bool hasFlash = !keyFlash.IsEmpty && keyFlash[p] > 0.02f;
            if (!cacheHit || hasFlash || dirtyWhite[p - 1] || dirtyWhite[p + 1] || IsPitchActive(p, snapshot))
            {
                DrawBlackKeyCell(canvas, k, p, hitLineY, blackBorder, hasFlash, snapshot);
            }
        }

        if (snapshot is not null)
        {
            DrawKeyStateMarkers(canvas, snapshot, hitLineY, kbH);
        }

        if (_showNoteNames && kbH >= 20f)
        {
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                KeyGeometry k = _keys[p];
                if (!k.IsValid || k.IsBlack)
                {
                    continue;
                }
                SKColor labelColor = dirtyWhite[p]
                    ? SkiaRenderCache.SelectContrastingInk(new SKColor(activeSurfaceArgb[p]), new SKColor(activeSurfaceArgb[p]))
                    : restingInk;
                DrawWhiteKeyLabel(canvas, k, p, hitLineY, kbH, labelColor);
            }
        }

        if (snapshot is not null)
        {
            DrawOutOfRangeEdgeIndicators(canvas, snapshot, width, hitLineY, kbH);
        }
    }

    private SKColor DrawWhiteKeyCell(SKCanvas canvas, KeyGeometry k, int pitch, float width, float hitLineY, float kbH, int strokePxX, bool hasFlash, PracticeRenderSnapshot? snapshot)
    {
        SKColor keyFill = ResolveKeyFillColor(pitch, isBlack: false, snapshot);
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
            int halfStrokeX = strokePxX >> 1;
            float devLeft = MathF.Round(m.TransX), devTop = MathF.Round(m.TransY + hitLineY * m.ScaleY);
            float devW = MathF.Round(width * m.ScaleX), devH = MathF.Round(kbH * m.ScaleY);
            float maxDivX = Math.Max(0f, devW - strokePxX);
            float cellLeft = k.WhiteIndex == 0 ? devLeft : devLeft + Math.Clamp(MathF.Round(k.WhiteIndex * whiteW * m.ScaleX) - halfStrokeX, 0f, maxDivX);
            float cellRight = k.WhiteIndex == 51 ? devLeft + devW : devLeft + Math.Clamp(MathF.Round((k.WhiteIndex + 1) * whiteW * m.ScaleX) - halfStrokeX, 0f, maxDivX) + strokePxX;
            var devRect = new SKRect(cellLeft, devTop, Math.Max(cellLeft + 1f, cellRight), devTop + Math.Max(1f, devH));

            canvas.Save();
            canvas.ResetMatrix();
            _paints!.FillSharp.Color = keyFill;
            canvas.DrawRect(devRect, _paints.FillSharp);
            if (hasFlash && snapshot is not null)
            {
                SKColor flash = ResolveKeyFlashOverlay(snapshot, pitch, _theme);
                _paints.FillSharp.Color = flash;
                canvas.DrawRect(devRect, _paints.FillSharp);
                canvas.Restore();
                return SkiaRenderCache.AlphaBlendOver(flash, keyFill);
            }

            canvas.Restore();
            return keyFill;
        }

        var rect = new SKRect(k.X, hitLineY, k.X + k.Width, hitLineY + kbH);
        _paints!.FillSharp.Color = keyFill;
        canvas.DrawRect(rect, _paints.FillSharp);
        if (hasFlash && snapshot is not null)
        {
            SKColor flash = ResolveKeyFlashOverlay(snapshot, pitch, _theme);
            _paints.FillSharp.Color = flash;
            canvas.DrawRect(rect, _paints.FillSharp);
            return SkiaRenderCache.AlphaBlendOver(flash, keyFill);
        }

        return keyFill;
    }

    private void DrawBlackKeyCell(SKCanvas canvas, KeyGeometry k, int pitch, float hitLineY, SKColor border, bool hasFlash, PracticeRenderSnapshot? snapshot)
    {
        var rect = new SKRect(k.X, hitLineY, k.X + k.Width, hitLineY + k.Height);
        _paints!.FillAa.Color = ResolveKeyFillColor(pitch, isBlack: true, snapshot);
        canvas.DrawRoundRect(rect, 2f, 2f, _paints.FillAa);
        if (hasFlash && snapshot is not null)
        {
            _paints.FillAa.Color = ResolveKeyFlashOverlay(snapshot, pitch, _theme);
            canvas.DrawRoundRect(rect, 2f, 2f, _paints.FillAa);
        }

        _paints.StrokeSharp.Color = border;
        _paints.StrokeSharp.StrokeWidth = 1f;
        canvas.DrawRoundRect(rect, 2f, 2f, _paints.StrokeSharp);
    }

    private void DrawWhiteKeyLabel(SKCanvas canvas, KeyGeometry k, int pitch, float hitLineY, float kbH, SKColor color)
    {
        SkiaRenderCache.CachedTextBlob blob = SelectWhiteKeyLabelBlob(pitch, k.Width);
        if (blob.Blob is null)
        {
            return;
        }
        _paints!.FillAa.Color = color;
        canvas.DrawText(blob.Blob, k.X + k.Width * 0.5f - blob.MidX, hitLineY + kbH - 8f, _paints.FillAa);
    }

    /// <summary>
    /// Draws shape cues that repeat what the key colours say, so the feedback also reads without colour vision:
    /// a ring on a key to play next, a dot on a key already held for the chord, and a cross on a wrong key.
    /// </summary>
    private void DrawKeyStateMarkers(SKCanvas canvas, PracticeRenderSnapshot snapshot, float hitLineY, float kbH)
    {
        bool isGraded = snapshot.Mode != PracticeMode.Listen;
        ReadOnlySpan<bool> pressed = snapshot.ActiveInputKeys, targets = snapshot.WaitTargetKeys, satisfied = snapshot.WaitSatisfiedKeys;
        ReadOnlySpan<NoteGrade> grades = snapshot.KeyLastGrade;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            bool isWrong = isGraded && pressed[p] && grades[p] == NoteGrade.Miss, isTarget = targets[p] && !satisfied[p], isSatisfied = satisfied[p];
            if (!isWrong && !isTarget && !isSatisfied)
            {
                continue;
            }
            if (!TryGetKeyMarkerGeometry(p, hitLineY, kbH, out float cx, out float cy, out float r))
            {
                continue;
            }
            SKColor keyFill = ResolveKeyFillColor(p, _keys[p].IsBlack, snapshot);
            SKColor ink = SkiaRenderCache.SelectContrastingInk(keyFill, keyFill);
            if (isWrong)
            {
                DrawCrossMark(canvas, cx, cy, r * 0.85f, ink, 1.8f);
            }
            else if (isTarget)
            {
                _paints!.StrokeAa.Color = ink;
                _paints.StrokeAa.StrokeWidth = 1.6f;
                canvas.DrawCircle(cx, cy, r, _paints.StrokeAa);
            }
            else
            {
                _paints!.FillAa.Color = ink;
                canvas.DrawCircle(cx, cy, r * 0.8f, _paints.FillAa);
            }
        }
    }

    /// <summary>Places a key-state marker below the black keys on a white key, or near the tip of a black key.</summary>
    private bool TryGetKeyMarkerGeometry(int pitch, float hitLineY, float kbH, out float cx, out float cy, out float r)
    {
        KeyGeometry k = _keys[pitch];
        float zoneTop = hitLineY + kbH * 0.62f + 2f, zoneH = hitLineY + kbH - (_showNoteNames && kbH >= 20f ? 20f : 4f) - zoneTop;
        if (!k.IsValid || (!k.IsBlack && zoneH < 6f))
        {
            cx = cy = r = 0f;
            return false;
        }
        r = k.IsBlack ? Math.Clamp(k.Width * 0.28f, 2f, 5f) : Math.Clamp(Math.Min(k.Width * 0.26f, zoneH * 0.4f), 2.5f, 6f);
        cx = k.X + k.Width * 0.5f;
        cy = k.IsBlack ? hitLineY + k.Height - r - 4f : zoneTop + zoneH * 0.5f;
        return true;
    }

    internal bool TryGetKeyMarkerCenterForTest(int pitch, out float cx, out float cy, out float r)
    {
        lock (_drawSync)
        {
            if ((uint)pitch >= 128u || _cachedHeight <= 0f)
            {
                cx = cy = r = 0f;
                return false;
            }
            float kbH = Math.Max(1f, _cachedHeight - _cachedHitLineY);
            return TryGetKeyMarkerGeometry(pitch, _cachedHitLineY, kbH, out cx, out cy, out r);
        }
    }

    internal (float X, float Width, float HitLineY) GetKeyColumnForTest(int pitch)
    {
        lock (_drawSync)
        {
            KeyGeometry k = _keys[pitch];
            return (k.X, k.Width, _cachedHitLineY);
        }
    }

    private void DrawCrossMark(SKCanvas canvas, float cx, float cy, float half, SKColor color, float strokeWidth)
    {
        SKPaint stroke = _paints!.StrokeAa;
        stroke.Color = color;
        stroke.StrokeWidth = strokeWidth;
        stroke.StrokeCap = SKStrokeCap.Round;
        canvas.DrawLine(cx - half, cy - half, cx + half, cy + half, stroke);
        canvas.DrawLine(cx - half, cy + half, cx + half, cy - half, stroke);
        stroke.StrokeCap = SKStrokeCap.Butt;
    }

    private bool IsPitchActive(int pitch, PracticeRenderSnapshot? snapshot)
        => _touchedKeyRefCounts[pitch] > 0 || (snapshot is not null && (snapshot.ActiveInputKeys[pitch] || snapshot.WaitTargetKeys[pitch] || snapshot.WaitSatisfiedKeys[pitch] || snapshot.ActivePlaybackKeys[pitch]));

    private void DrawOutOfRangeEdgeIndicators(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY, float kbH)
    {
        DrawOutOfRangeEdgeSide(canvas, snapshot, width, hitLineY, kbH, 0, MinPianoPitch - 1, isLeftEdge: true);
        DrawOutOfRangeEdgeSide(canvas, snapshot, width, hitLineY, kbH, MaxPianoPitch + 1, 127, isLeftEdge: false);
    }

    private void DrawOutOfRangeEdgeSide(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY, float kbH, int startPitch, int endPitch, bool isLeftEdge)
    {
        ReadOnlySpan<float> keyFlash = snapshot.KeyHitFlash;
        const float pillH = 20f, pillGap = 4f;
        float rowY = hitLineY + 6f, maxBottom = hitLineY + kbH - 4f;
        SKColor border = SkiaRenderCache.WithAlpha(_theme.Color(0xFFFFFFFF, 0xFF000000), _isDarkTheme ? (byte)160 : (byte)130);

        for (int p = startPitch; p <= endPitch; p++)
        {
            if (keyFlash[p] <= 0.02f && !snapshot.ActiveInputKeys[p] && !snapshot.WaitTargetKeys[p] && !snapshot.WaitSatisfiedKeys[p] && !snapshot.ActivePlaybackKeys[p])
            {
                continue;
            }
            if (rowY + pillH > maxBottom)
            {
                break;
            }

            SkiaRenderCache.CachedTextBlob blob = GetOrCreateNoteBlob(_whiteKeyBlobs, p, _keyFont);
            float pillW = Math.Max(36f, blob.Width + 20f), pillX = isLeftEdge ? 6f : Math.Max(6f, width - pillW - 6f);
            SKColor fill = ResolveKeyFillColor(p, isBlack: false, snapshot);
            DrawPill(canvas, new SKRect(pillX, rowY, pillX + pillW, rowY + pillH), 4f, fill, border);

            SKColor ink = SkiaRenderCache.SelectContrastingInk(fill, fill);
            float midY = rowY + pillH * 0.5f;
            DrawEdgeArrow(canvas, isLeftEdge ? pillX + 6f : pillX + pillW - 6f, midY, isLeftEdge, ink);
            if (blob.Blob is not null)
            {
                _paints!.FillAa.Color = ink;
                canvas.DrawText(blob.Blob, (isLeftEdge ? pillX + 10f : pillX + 2f) + (pillW - 12f) * 0.5f - blob.MidX, midY - blob.MidY, _paints.FillAa);
            }

            rowY += pillH + pillGap;
        }
    }

    private void DrawEdgeArrow(SKCanvas canvas, float tipX, float centerY, bool pointsLeft, SKColor ink)
    {
        if (_edgeArrowPath is null)
        {
            return;
        }
        float dir = pointsLeft ? 4f : -4f;
        _edgeArrowPath.Rewind();
        _edgeArrowPath.MoveTo(tipX, centerY);
        _edgeArrowPath.LineTo(tipX + dir, centerY - 3.5f);
        _edgeArrowPath.LineTo(tipX + dir, centerY + 3.5f);
        _edgeArrowPath.Close();
        _paints!.FillAa.Color = ink;
        canvas.DrawPath(_edgeArrowPath, _paints.FillAa);
    }

    private void DrawRestingKeyboardKeys(SKCanvas canvas, float width, float keyboardHeight, int pxW, int pxH, float scaleX, float scaleY)
    {
        _paints!.FillSharp.Color = _theme.Color(0xFFECEFF3, 0xFFFFFFFF);
        canvas.DrawRect(0f, 0f, pxW, pxH, _paints.FillSharp);
        DrawKeyboardBordersPx(canvas, 0f, 0f, pxW, pxH, width, scaleX, SkiaRenderCache.ComputeSnappedStrokePx(scaleX, 1f), SkiaRenderCache.ComputeSnappedStrokePx(scaleY, 1f), _theme.Color(0xFF3C3C3C, 0xFFC4CAD4));

        canvas.Save();
        canvas.Scale(scaleX, scaleY);
        _paints.FillAa.Color = _theme.Color(0xFF262629, 0xFF18181B);
        _paints.StrokeSharp.Color = _theme.Color(0xFF3E3E42, 0xFF27272A);
        _paints.StrokeSharp.StrokeWidth = 1f;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            KeyGeometry k = _keys[p];
            if (!k.IsValid || !k.IsBlack)
            {
                continue;
            }
            var rect = new SKRect(k.X, 0f, k.X + k.Width, k.Height);
            canvas.DrawRoundRect(rect, 2f, 2f, _paints.FillAa);
            canvas.DrawRoundRect(rect, 2f, 2f, _paints.StrokeSharp);
        }

        canvas.Restore();
    }

    private void DrawKeyboardBordersPx(SKCanvas canvas, float devLeft, float devTop, float devW, float devH, float width, float scaleX, int strokePxX, int strokePxY, SKColor border)
    {
        _paints!.FillSharp.Color = border;
        float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
        int halfStrokeX = strokePxX >> 1;
        canvas.DrawRect(devLeft, devTop, strokePxX, devH, _paints.FillSharp);
        canvas.DrawRect(devLeft + Math.Max(0f, devW - strokePxX), devTop, strokePxX, devH, _paints.FillSharp);
        canvas.DrawRect(devLeft, devTop, devW, strokePxY, _paints.FillSharp);
        canvas.DrawRect(devLeft, devTop + Math.Max(0f, devH - strokePxY), devW, strokePxY, _paints.FillSharp);
        for (int i = 1; i < 52; i++)
        {
            canvas.DrawRect(devLeft + Math.Clamp(MathF.Round(i * whiteW * scaleX) - halfStrokeX, 0f, Math.Max(0f, devW - strokePxX)), devTop, strokePxX, devH, _paints.FillSharp);
        }
    }

    private void DrawSnappedWhiteKeyDividers(SKCanvas canvas, float width, float hitLineY, float kbH, int strokePxX, int strokePxY, SKColor whiteBorder)
    {
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            canvas.Save();
            canvas.ResetMatrix();
            DrawKeyboardBordersPx(canvas, MathF.Round(m.TransX), MathF.Round(m.TransY + hitLineY * m.ScaleY), MathF.Round(width * m.ScaleX), MathF.Round(kbH * m.ScaleY), width, m.ScaleX, strokePxX, strokePxY, whiteBorder);
            canvas.Restore();
            return;
        }

        _paints!.StrokeSharp.Color = whiteBorder;
        _paints.StrokeSharp.StrokeWidth = 1f;
        float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
        for (int i = 1; i < 52; i++)
        {
            float x = i * whiteW;
            canvas.DrawLine(x, hitLineY, x, hitLineY + kbH, _paints.StrokeSharp);
        }
    }

    private void DrawDirtyWhiteKeyBorders(SKCanvas canvas, ReadOnlySpan<bool> dirtyWhite, float width, float hitLineY, float kbH, int strokePxX, int strokePxY, SKColor whiteBorder)
    {
        float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
        SKMatrix m = canvas.TotalMatrix;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            float devLeft = MathF.Round(m.TransX), devTop = MathF.Round(m.TransY + hitLineY * m.ScaleY);
            float devW = MathF.Round(width * m.ScaleX), devH = MathF.Round(kbH * m.ScaleY);
            float maxDivX = Math.Max(0f, devW - strokePxX);
            int halfStrokeX = strokePxX >> 1;

            canvas.Save();
            canvas.ResetMatrix();
            _paints!.FillSharp.Color = whiteBorder;
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                if (!dirtyWhite[p])
                {
                    continue;
                }
                int idx = _keys[p].WhiteIndex;
                float leftX = idx == 0 ? devLeft : devLeft + Math.Clamp(MathF.Round(idx * whiteW * m.ScaleX) - halfStrokeX, 0f, maxDivX);
                float rightDivX = idx == 51 ? devLeft + Math.Max(0f, devW - strokePxX) : devLeft + Math.Clamp(MathF.Round((idx + 1) * whiteW * m.ScaleX) - halfStrokeX, 0f, maxDivX);
                float spanW = Math.Max(1f, rightDivX + strokePxX - leftX);
                canvas.DrawRect(leftX, devTop, strokePxX, devH, _paints.FillSharp);
                canvas.DrawRect(rightDivX, devTop, strokePxX, devH, _paints.FillSharp);
                canvas.DrawRect(leftX, devTop, spanW, strokePxY, _paints.FillSharp);
                canvas.DrawRect(leftX, devTop + Math.Max(0f, devH - strokePxY), spanW, strokePxY, _paints.FillSharp);
            }

            canvas.Restore();
            return;
        }

        _paints!.StrokeSharp.Color = whiteBorder;
        _paints.StrokeSharp.StrokeWidth = 1f;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            if (!dirtyWhite[p])
            {
                continue;
            }
            KeyGeometry k = _keys[p];
            canvas.DrawLine(k.X, hitLineY, k.X, hitLineY + kbH, _paints.StrokeSharp);
            canvas.DrawLine(k.X + k.Width, hitLineY, k.X + k.Width, hitLineY + kbH, _paints.StrokeSharp);
            canvas.DrawLine(k.X, hitLineY, k.X + k.Width, hitLineY, _paints.StrokeSharp);
            canvas.DrawLine(k.X, hitLineY + kbH, k.X + k.Width, hitLineY + kbH, _paints.StrokeSharp);
        }
    }

    private static SkiaRenderCache.CachedTextBlob GetOrCreateNoteBlob(SkiaRenderCache.CachedTextBlob[] table, int pitch, SKFont? font)
    {
        if ((uint)pitch >= (uint)table.Length || font is null)
        {
            return default;
        }
        ref SkiaRenderCache.CachedTextBlob entry = ref table[pitch];
        if (entry.Blob is null)
        {
            entry = SkiaRenderCache.CreateTextBlob(SkiaRenderCache.NoteNames[pitch], font);
        }
        return entry;
    }

    private SkiaRenderCache.CachedTextBlob GetOrCreatePitchClassBlob(int pc)
    {
        if ((uint)pc >= (uint)_compactPitchClassBlobs.Length || _compactFont is null)
        {
            return default;
        }
        ref SkiaRenderCache.CachedTextBlob entry = ref _compactPitchClassBlobs[pc];
        if (entry.Blob is null)
        {
            entry = SkiaRenderCache.CreateTextBlob(SkiaRenderCache.PitchClassNames[pc], _compactFont);
        }
        return entry;
    }

    // The tier (full 12 px name, compact 10 px name, or pitch class alone) is chosen from the widest label of its kind,
    // so every key or block of the same width shows the same size instead of a mix that depends on each name's glyphs.
    private SkiaRenderCache.CachedTextBlob SelectWhiteKeyLabelBlob(int pitch, float keyWidth)
    {
        if (_labelTiers.FullNatural <= keyWidth - 3f)
        {
            return GetOrCreateNoteBlob(_whiteKeyBlobs, pitch, _keyFont);
        }
        if (_labelTiers.CompactNatural <= keyWidth - 2f)
        {
            return GetOrCreateNoteBlob(_compactNoteBlobs, pitch, _compactFont);
        }
        return _labelTiers.PitchClassNatural <= keyWidth - 1.5f ? GetOrCreatePitchClassBlob(pitch % 12) : default;
    }

    private SkiaRenderCache.CachedTextBlob SelectBlockLabelBlob(int pitch, float blockW, float blockH)
    {
        bool isSharp = SkiaRenderCache.IsBlackKeyTable[pitch];
        if (blockH >= 18f && (isSharp ? _labelTiers.FullSharp : _labelTiers.FullNatural) <= blockW - 2f)
        {
            return GetOrCreateNoteBlob(_blockNoteBlobs, pitch, _blockFont);
        }
        if (blockH < 13f)
        {
            return default;
        }
        if ((isSharp ? _labelTiers.CompactSharp : _labelTiers.CompactNatural) <= blockW - 2f)
        {
            return GetOrCreateNoteBlob(_compactNoteBlobs, pitch, _compactFont);
        }
        return (isSharp ? _labelTiers.PitchClassSharp : _labelTiers.PitchClassNatural) <= blockW - 1.5f ? GetOrCreatePitchClassBlob(pitch % 12) : default;
    }

    private readonly record struct LabelTierWidths(float FullNatural, float FullSharp, float CompactNatural, float CompactSharp, float PitchClassNatural, float PitchClassSharp)
    {
        public static LabelTierWidths Measure(SKFont full, SKFont compact)
        {
            float fn = 0f, fs = 0f, cn = 0f, cs = 0f, pn = 0f, ps = 0f;
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                string name = SkiaRenderCache.NoteNames[p], pitchClass = SkiaRenderCache.PitchClassNames[p % 12];
                if (SkiaRenderCache.IsBlackKeyTable[p])
                {
                    fs = Math.Max(fs, Width(name, full));
                    cs = Math.Max(cs, Width(name, compact));
                    ps = Math.Max(ps, Width(pitchClass, compact));
                }
                else
                {
                    fn = Math.Max(fn, Width(name, full));
                    cn = Math.Max(cn, Width(name, compact));
                    pn = Math.Max(pn, Width(pitchClass, compact));
                }
            }

            return new LabelTierWidths(fn, fs, cn, cs, pn, ps);
        }

        // Same measure as the cached blobs the labels are drawn from (tight bounds).
        private static float Width(string text, SKFont font)
        {
            SkiaRenderCache.CachedTextBlob blob = SkiaRenderCache.CreateTextBlob(text, font);
            blob.Blob?.Dispose();
            return blob.Width;
        }
    }

    private SKColor ResolveKeyFillColor(int pitch, bool isBlack, PracticeRenderSnapshot? snapshot)
    {
        bool isTouchActive = (uint)pitch < (uint)_touchedKeyRefCounts.Length && _touchedKeyRefCounts[pitch] > 0;
        if (isTouchActive || (snapshot is not null && snapshot.ActiveInputKeys[pitch]))
        {
            if (snapshot is not null && snapshot.ActiveInputKeys[pitch] && snapshot.Mode != PracticeMode.Listen)
            {
                NoteGrade g = snapshot.KeyLastGrade[pitch];
                if (g == NoteGrade.Miss)
                {
                    return _theme.Color(0xFFFF99A4, 0xFFC42B1C);
                }
                if (g is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK)
                {
                    return _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
                }
            }

            return _theme.Color(0xFF60CDFF, 0xFF005FB8);
        }

        if (snapshot is not null)
        {
            if (snapshot.WaitTargetKeys[pitch] && !snapshot.WaitSatisfiedKeys[pitch])
            {
                return _theme.Color(0xFFFCE100, 0xFF9D5D00);
            }
            if (snapshot.WaitSatisfiedKeys[pitch])
            {
                return _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
            }
            if (snapshot.ActivePlaybackKeys[pitch])
            {
                return _theme.Color(isBlack ? 0xFF0078D4 : 0xFF60CDFF, isBlack ? 0xFF005FB8 : 0xFF99C8F2);
            }
        }

        return isBlack ? _theme.Color(0xFF262629, 0xFF18181B) : _theme.Color(0xFFECEFF3, 0xFFFFFFFF);
    }

    private static SKColor ResolveKeyFlashOverlay(PracticeRenderSnapshot snapshot, int pitch, CanvasTheme theme)
    {
        byte alpha = (byte)Math.Clamp((int)(120 * snapshot.KeyHitFlash[pitch]), 0, 120);
        return SkiaRenderCache.WithAlpha(snapshot.KeyLastGrade[pitch] == NoteGrade.Miss ? theme.Color(0xFFFF99A4, 0xFFC42B1C) : theme.Color(0xFF6CCB5F, 0xFF0F7B0F), alpha);
    }

    private void DrawStatusOverlays(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY)
    {
        if (snapshot.MetronomeEnabled || snapshot.IsCountingIn)
        {
            float intensity = snapshot.MetronomeFlashIntensity;
            byte alpha = (byte)(snapshot.IsMetronomeDownbeat ? 120 + 135 * intensity : 110 + 145 * intensity);
            SKColor c = snapshot.IsMetronomeDownbeat ? _theme.Color(0xFFFCE100, 0xFF9D5D00) : _theme.Color(0xFF60CDFF, 0xFF005FB8);
            _paints!.FillAa.Color = SkiaRenderCache.WithAlpha(c, alpha);
            canvas.DrawCircle(20f, 20f, 7f + 3.5f * intensity, _paints.FillAa);
        }

        if (hitLineY >= 38f)
        {
            SkiaRenderCache.CachedTextBlob sustainBlob = snapshot.IsSustainPressed ? _sustainActiveBlob : _sustainIdleBlob;
            if (sustainBlob.Blob is not null)
            {
                float pillW = sustainBlob.Width + 20f;
                SKColor fg = snapshot.IsSustainPressed ? _theme.Color(0xFFFCE100, 0xFF9D5D00) : _theme.Color(0xFFC5C5C5, 0xFF52525B);
                SKColor border = snapshot.IsSustainPressed ? fg : _theme.Color(0xFF464646, 0xFFC8CDD5);
                SKColor bg = snapshot.IsSustainPressed ? _theme.Color(0xF2433519, 0xF2FFF4CE) : _theme.Color(0xD22C2C2C, 0xDCF3F3F3);
                DrawPillWithText(canvas, new SKRect(width - pillW - 12f, 10f, width - 12f, 34f), 12f, bg, border, fg, sustainBlob);
            }
        }

        if (snapshot.IsCountingIn && hitLineY >= 48f)
        {
            int total = Math.Clamp(snapshot.CountInTotalBeats, 0, MaxCachedCountInBeats), beat = Math.Clamp(snapshot.CountInBeatIndex, 0, MaxCachedCountInBeats);
            ref SkiaRenderCache.CachedTextBlob blob = ref _countInBlobs[total, beat];
            if (blob.Blob is null && _bannerFont is not null)
            {
                blob = SkiaRenderCache.CreateTextBlob(CountInStrings[total, beat], _bannerFont);
            }
            if (blob.Blob is not null)
            {
                float pillW = blob.Width + 40f, px = width * 0.5f - pillW * 0.5f, py = hitLineY * 0.45f - 22f;
                DrawPillWithText(canvas, new SKRect(px, py, px + pillW, py + 44f), 8f, _theme.Color(0xF42C2C2C, 0xF4FFFFFF), _theme.Color(0xFF60CDFF, 0xFF005FB8), _theme.Color(0xFFFFFFFF, 0xE4000000), blob);
            }
        }
        else if (snapshot.IsWaitingForChord && hitLineY >= 40f && _waitingBlob.Blob is not null)
        {
            float pillW = _waitingBlob.Width + 28f, px = width * 0.5f - pillW * 0.5f;
            SKColor amber = _theme.Color(0xFFFCE100, 0xFF9D5D00);
            DrawPillWithText(canvas, new SKRect(px, 10f, px + pillW, 38f), 14f, _theme.Color(0xF2433519, 0xF2FFF4CE), amber, amber, _waitingBlob);
        }
    }

    private void DrawPill(SKCanvas canvas, SKRect rect, float radius, SKColor bg, SKColor border)
    {
        _paints!.FillAa.Color = bg;
        canvas.DrawRoundRect(rect, radius, radius, _paints.FillAa);
        _paints.StrokeAa.Color = border;
        _paints.StrokeAa.StrokeWidth = 1.25f;
        canvas.DrawRoundRect(rect, radius, radius, _paints.StrokeAa);
    }

    private void DrawPillWithText(SKCanvas canvas, SKRect rect, float radius, SKColor bg, SKColor border, SKColor fg, SkiaRenderCache.CachedTextBlob blob)
    {
        DrawPill(canvas, rect, radius, bg, border);
        _paints!.FillAa.Color = fg;
        canvas.DrawText(blob.Blob, rect.MidX - blob.MidX, rect.MidY - blob.MidY, _paints.FillAa);
    }

    private void EnsureLayout(float width, float height)
    {
        if (Math.Abs(width - _cachedWidth) < 0.01f && Math.Abs(height - _cachedHeight) < 0.01f)
        {
            return;
        }
        _cachedWidth = width;
        _cachedHeight = height;
        float maxKbH = Math.Max(1f, height - Math.Min(40f, height * 0.35f));
        float kbH = _isKeyboardOnly ? Math.Max(1f, height) : Math.Min(Math.Clamp(height * 0.22f, 88f, 140f), maxKbH);
        _cachedHitLineY = _isKeyboardOnly ? 0f : Math.Max(0f, height - kbH);
        float whiteW = width / 52f;
        _cachedWhiteKeyWidth = whiteW;
        float blackW = whiteW * 0.60f, blackH = kbH * 0.62f;

        Array.Clear(_keys);
        int whiteIdx = 0;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            _keys[p] = SkiaRenderCache.IsBlackKeyTable[p]
                ? new KeyGeometry { X = whiteIdx * whiteW - blackW * 0.5f, Width = blackW, Height = blackH, IsBlack = true, IsValid = true }
                : new KeyGeometry { X = whiteIdx * whiteW, Width = whiteW, Height = kbH, WhiteIndex = whiteIdx++, IsBlack = false, IsValid = true };
        }
    }

    private void EnsureResources()
    {
        if (_resourcesReady)
        {
            return;
        }
        SKTypeface tf = FluentSkiaTypography.SharedUiTypeface;
        // Labels use the Fluent caption size (12 px). Narrow keys and short blocks fall back to Caption 2 (10 px),
        // the smallest size in the Fluent type ramp; nothing on the canvases is drawn smaller.
        _keyFont = new SKFont(tf, LabelFontSize);
        _compactFont = new SKFont(tf, CompactLabelFontSize);
        _blockFont = new SKFont(tf, LabelFontSize);
        _barFont = new SKFont(tf, LabelFontSize);
        _bannerFont = new SKFont(tf, 13f);
        _labelTiers = LabelTierWidths.Measure(_keyFont, _compactFont);
        _paints = new SkiaRenderCache.SkiaPaintBundle();
        _edgeArrowPath = new SKPath();
        _waitingBlob = SkiaRenderCache.CreateTextBlob("Waiting for chord...", _bannerFont);
        _sustainActiveBlob = SkiaRenderCache.CreateTextBlob("SUSTAIN (CC64)", _bannerFont);
        _sustainIdleBlob = SkiaRenderCache.CreateTextBlob("Sustain Off", _barFont);
        _noSongBlob = SkiaRenderCache.CreateTextBlob("Select a song from the Library to start practicing", _bannerFont);
        _resourcesReady = true;
        RebuildBarLabelBlobsIfReady();
    }

    private void RebuildBarLabelBlobsIfReady()
    {
        if (!_resourcesReady || _barFont is null || _cachedSong is null)
        {
            return;
        }
        ReadOnlySpan<BarMarker> bars = _cachedSong.BarsSpan;
        _barLabelBlobs = new SkiaRenderCache.CachedTextBlob[bars.Length];
        for (int i = 0; i < bars.Length; i++)
        {
            _barLabelBlobs[i] = SkiaRenderCache.CreateTextBlob(bars[i].BarNumber.ToString(CultureInfo.InvariantCulture), _barFont);
        }
    }

    private void DisposeBarLabelBlobs()
    {
        SkiaRenderCache.DisposeBlobArray(_barLabelBlobs);
        _barLabelBlobs = [];
    }

    private void DisposeResources()
    {
        lock (_drawSync)
        {
            _kbCache.Invalidate();
            _songBlobsWarmed = false;
            if (!_resourcesReady)
            {
                return;
            }
            _resourcesReady = false;
            DisposeBarLabelBlobs();
            SkiaRenderCache.DisposeBlobArray(_whiteKeyBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_blockNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactPitchClassBlobs, clearInPlace: true);
            for (int t = 0; t <= MaxCachedCountInBeats; t++)
            {
                for (int b = 0; b <= MaxCachedCountInBeats; b++)
                {
                    SkiaRenderCache.DisposeBlob(ref _countInBlobs[t, b]);
                }
            }
            SkiaRenderCache.DisposeBlob(ref _waitingBlob);
            SkiaRenderCache.DisposeBlob(ref _sustainActiveBlob);
            SkiaRenderCache.DisposeBlob(ref _sustainIdleBlob);
            SkiaRenderCache.DisposeBlob(ref _noSongBlob);
            SkiaRenderCache.DisposeAndNull(ref _keyFont);
            SkiaRenderCache.DisposeAndNull(ref _compactFont);
            SkiaRenderCache.DisposeAndNull(ref _blockFont);
            SkiaRenderCache.DisposeAndNull(ref _barFont);
            SkiaRenderCache.DisposeAndNull(ref _bannerFont);
            SkiaRenderCache.DisposeAndNull(ref _paints);
            SkiaRenderCache.DisposeAndNull(ref _edgeArrowPath);
        }
    }

    private static int FindFirstBarIndex(ReadOnlySpan<BarMarker> bars, double targetMs)
    {
        int lo = 0, hi = bars.Length - 1, result = bars.Length;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (bars[mid].EndTimeMs >= targetMs)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }

    private static int FindFirstNoteIndexAtOrAfterMs(ReadOnlySpan<SongNote> notes, double targetMs)
    {
        int lo = 0, hi = notes.Length - 1, result = notes.Length;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (notes[mid].StartTimeMs >= targetMs)
            {
                result = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }

    private static string[,] CreateCountInStrings()
    {
        var table = new string[MaxCachedCountInBeats + 1, MaxCachedCountInBeats + 1];
        for (int total = 0; total <= MaxCachedCountInBeats; total++)
        {
            for (int beat = 0; beat <= MaxCachedCountInBeats; beat++)
            {
                table[total, beat] = total > 0 ? $"Count-In: {beat} / {total}" : "Count-In";
            }
        }

        return table;
    }
}
