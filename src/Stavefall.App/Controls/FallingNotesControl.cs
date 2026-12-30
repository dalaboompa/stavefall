using System.Numerics;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;

namespace Stavefall.App.Controls;

/// <summary>Zero-per-frame-allocation Skia renderer for falling MIDI note blocks, bar grid, flashes, overlays, and 88-key piano.</summary>
public sealed class FallingNotesRenderer : PracticeSkiaRendererBase
{
    /// <summary>Lowest MIDI pitch on a standard 88-key piano (A0 = 21).</summary>
    public const int MinPianoPitch = 21;

    /// <summary>Highest MIDI pitch on a standard 88-key piano (C8 = 108).</summary>
    public const int MaxPianoPitch = 108;

    /// <summary>Minimum supported fall speed multiplier.</summary>
    public const double MinFallSpeed = 0.25;

    /// <summary>Maximum supported fall speed multiplier.</summary>
    public const double MaxFallSpeed = 4.0;

    internal const float LabelFontSize = 12f;
    internal const float CompactLabelFontSize = 10f;
    internal const double LongNoteThresholdMs = 4000.0;
    private const float BaseBannerFontSize = 13f;
    private const float MaxBannerFontSize = 22f;
    private const float MaxLabelFontSize = 16f;
    private const float MaxCompactLabelFontSize = 13f;
    private const float MaxBarFontSize = 18f;
    private const float MaxFingeringFontSize = 15f;
    private const double BaseLookaheadMs = 2500.0;
    private const int MaxCachedCountInBeats = 16;
    private const int MaxTouchSlots = 16;

    private readonly record struct KeyGeometry(float X, float Width, float Height, int WhiteIndex, bool IsBlack, bool IsValid);
    private struct ActiveTouchSlot(uint pointerId, int pitch)
    {
        public uint PointerId = pointerId;
        public int Pitch = pitch;
    }
    private readonly record struct BlockColorPair(SKColor Fill, SKColor Ink);

    private readonly record struct FallingBlockPalette(
        SKColor CanvasBg, SKColor MissBorder, SKColor PerfectBorder, SKColor GoodOkBorder,
        SKColor DefaultBorderActive, SKColor DefaultBorderInactive,
        BlockColorPair MissActive, BlockColorPair MissInactive,
        BlockColorPair RhWhiteActive, BlockColorPair RhWhiteInactive, BlockColorPair RhBlackActive, BlockColorPair RhBlackInactive,
        BlockColorPair LhWhiteActive, BlockColorPair LhWhiteInactive, BlockColorPair LhBlackActive, BlockColorPair LhBlackInactive);

    private readonly SkiaRenderCache.SkiaSurfaceCache _kbCache = new();
    private readonly SkiaRenderCache.SkiaSurfaceCache _kbLabeledCache = new();
    private readonly SkiaRenderCache.SurfaceRecorder _recordKeyboard;
    private readonly SkiaRenderCache.SurfaceRecorder _recordKeyboardWithLabels;
    private readonly KeyGeometry[] _keys = new KeyGeometry[128];
    private readonly ActiveTouchSlot[] _touchSlots = new ActiveTouchSlot[MaxTouchSlots];
    private readonly byte[] _touchedKeyRefCounts = new byte[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _whiteKeyBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _blockNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _compactNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _compactPitchClassBlobs = new SkiaRenderCache.CachedTextBlob[12];
    private readonly SkiaRenderCache.CachedTextBlob[] _flatBlockNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _flatCompactNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _flatCompactPitchClassBlobs = new SkiaRenderCache.CachedTextBlob[12];
    private readonly SkiaRenderCache.CachedTextBlob[,] _countInBlobs = new SkiaRenderCache.CachedTextBlob[MaxCachedCountInBeats + 1, MaxCachedCountInBeats + 1];

    private int _activeTouchCount;
    private int _totalTouchedKeyCount;
    private int _syncedFingeringVersion = -1;
    private SkiaRenderCache.CachedTextBlob[] _barDigitBlobs = [];
    private SkiaRenderCache.CachedTextBlob _sustainActiveBlob;
    private SkiaRenderCache.CachedTextBlob _sustainHalfBlob;
    private SkiaRenderCache.CachedTextBlob _sustainIdleBlob;
    private FallingBlockPalette _palette;

    private SongModel? _cachedSong;
    private byte[] _effectiveNoteFingerings = [];
    private bool _hasPendingEffectiveFingerings;
    private IReadOnlyDictionary<int, byte>? _pendingEffectiveFingerings;
    private ulong _songPitchMaskLo;
    private ulong _songPitchMaskHi;
    private bool _songHasFlatKeys;
    private bool _songBlobsWarmed;
    private bool _isKeyboardOnly;
    private double _maxNormalNoteDurationMs = 500.0;
    private int[] _longNoteIndices = [];
    private int _longNoteCount;
    private int _lastScannedNoteCount;
    private double _fallSpeed = 1.0;
    private float _cachedWidth = -1f;
    private float _cachedHeight = -1f;
    private float _cachedHitLineY;
    private float _cachedWhiteKeyWidth;
    private SKFont? _keyFont;
    private SKFont? _compactFont;
    private SKFont? _blockFont;
    private SKFont? _barFont;
    private LabelTierWidths _labelTiers = new(float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue);
    private SkiaRenderCache.SkiaPaintBundle? _paints;
    private SKPath? _leftArrowPath;
    private SKPath? _rightArrowPath;

    /// <summary>Initializes a new instance of <see cref="FallingNotesRenderer"/>.</summary>
    public FallingNotesRenderer(Action? onInvalidate = null) : base(onInvalidate)
    {
        _recordKeyboard = DrawRestingKeyboardPlain;
        _recordKeyboardWithLabels = DrawRestingKeyboardWithLabels;
        RebuildPaletteLocked();
    }

    private protected override void OnThemeChangedLocked() => RebuildPaletteLocked();

    private protected override void OnContrastChangedLocked()
    {
        _kbCache.Invalidate();
        _kbLabeledCache.Invalidate();
        RebuildPaletteLocked();
    }

    private protected override void OnShowNoteNamesChangedLocked()
    {
        if (_showNoteNames)
        {
            _songBlobsWarmed = false;
        }
    }

    /// <summary>Raised when an on-screen piano key is touched/pressed or released (<c>pitch, isPressed</c>).</summary>
    public event Action<int, bool>? PianoKeyTouched;

    /// <summary>Gets or sets the fall speed (zoom) multiplier clamped to <c>[0.25, 4.0]</c>.</summary>
    public double FallSpeed
    {
        get => GetLocked(ref _fallSpeed);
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

    /// <summary>Gets or sets a value indicating whether only the 88-key piano keyboard is rendered.</summary>
    public bool IsKeyboardOnly
    {
        get => GetLocked(ref _isKeyboardOnly);
        set
        {
            if (GetLocked(ref _isKeyboardOnly) == value)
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

    /// <inheritdoc />
    public override void SetEngine(PracticeEngine? engine)
    {
        bool changed;
        lock (_drawSync)
        {
            bool engineChanged = !ReferenceEquals(_engine, engine);
            _engine = engine;
            bool songChanged = SyncSongLocked(engine?.CurrentSong);
            changed = engineChanged || songChanged;
            if (engineChanged && !songChanged && !_hasPendingEffectiveFingerings && _cachedSong is not null && ReferenceEquals(_cachedSong, engine?.CurrentSong))
            {
                byte[] next = BakeNoteFingerings(_cachedSong, ResolveDefaultNoteFingeringsLocked(_cachedSong));
                _syncedFingeringVersion = engine!.FingeringVersion;
                if (!_effectiveNoteFingerings.AsSpan().SequenceEqual(next))
                {
                    _effectiveNoteFingerings = next;
                    changed = true;
                }
            }
        }
        if (changed)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Pre-caches song-level note duration bounds whenever a new song is loaded.</summary>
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

    /// <summary>
    /// Sets the explicit effective per-note piano fingerings (<c>1..5</c> keyed by zero-based note index) for the
    /// current song, overriding <see cref="SongModel.NoteFingerings"/>. Passing <see langword="null"/> or an empty
    /// dictionary clears all fingerings for the current song even when <see cref="SongModel.NoteFingerings"/> is
    /// populated; loading a different song resets the effective map to the new song's effective fingerings.
    /// </summary>
    public void SetEffectiveNoteFingerings(IReadOnlyDictionary<int, byte>? fingerings)
    {
        bool changed;
        lock (_drawSync)
        {
            SongModel? engineSong = _engine?.CurrentSong;
            bool songSynced = engineSong is not null && !ReferenceEquals(engineSong, _cachedSong) && SyncSongLocked(engineSong);

            if (_cachedSong is null)
            {
                bool empty = fingerings is null || fingerings.Count == 0;
                changed = !empty || songSynced || !_hasPendingEffectiveFingerings || _pendingEffectiveFingerings is not null || _effectiveNoteFingerings.Length > 0;
                _hasPendingEffectiveFingerings = true;
                _pendingEffectiveFingerings = empty ? null : CopyValidFingerings(fingerings!);
                _effectiveNoteFingerings = [];
                _syncedFingeringVersion = -1;
            }
            else
            {
                _hasPendingEffectiveFingerings = false;
                _pendingEffectiveFingerings = null;
                byte[] next = BakeNoteFingerings(_cachedSong, fingerings);
                changed = songSynced || !_effectiveNoteFingerings.AsSpan().SequenceEqual(next);
                _effectiveNoteFingerings = next;
                _syncedFingeringVersion = _engine is not null && ReferenceEquals(_cachedSong, _engine.CurrentSong) ? _engine.FingeringVersion : -1;
            }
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
            _kbLabeledCache.Invalidate();
        }
    }

    internal override void ReleaseCaches() => ReleaseCachedImages();

    /// <summary>Handles a pointer press on the piano keyboard region. Returns <see langword="true"/> when a key was captured.</summary>
    public bool HandlePointerPressed(uint pointerId, double x, double y, double width, double height, bool isTouchOrPen, bool isPrimaryButtonPressed)
    {
        if (!isTouchOrPen && !isPrimaryButtonPressed)
        {
            return false;
        }
        int pitch = HitTestPianoKey(x, y, width, height);
        if (pitch < 0)
        {
            return false;
        }
        AssignTouchSlot(pointerId, pitch);
        InvalidateVisual();
        return true;
    }

    /// <summary>Handles pointer movement for an active key capture (glissando across keys).</summary>
    public bool HandlePointerMoved(uint pointerId, double x, double y, double width, double height)
    {
        int slotIdx;
        lock (_drawSync)
        {
            slotIdx = FindTouchSlotIndex(pointerId);
        }
        if (slotIdx < 0)
        {
            return false;
        }

        int newPitch = HitTestPianoKey(x, y, width, height);
        int releasedPitch = -1;
        int pressedPitch = -1;
        bool changed;
        lock (_drawSync)
        {
            slotIdx = FindTouchSlotIndex(pointerId);
            changed = slotIdx >= 0 && RetargetTouchSlotLocked(slotIdx, newPitch, ref releasedPitch, ref pressedPitch);
        }
        if (slotIdx < 0)
        {
            return false;
        }
        if (changed)
        {
            RaiseTouchTransitions(releasedPitch, pressedPitch);
            InvalidateVisual();
        }
        return true;
    }

    /// <summary>Handles pointer release for an active key capture.</summary>
    public bool HandlePointerReleased(uint pointerId)
    {
        if (!ReleaseTouchSlot(pointerId))
        {
            return false;
        }
        InvalidateVisual();
        return true;
    }

    /// <summary>Handles pointer capture loss.</summary>
    public bool HandlePointerCaptureLost(uint pointerId) => HandlePointerReleased(pointerId);

    /// <inheritdoc />
    public override void Dispose()
    {
        ReleaseAllTouchKeys();
        lock (_drawSync)
        {
            _kbCache.Invalidate();
            _kbLabeledCache.Invalidate();
            _songBlobsWarmed = false;
            if (!_resourcesReady)
            {
                return;
            }
            _resourcesReady = false;
            SkiaRenderCache.DisposeBlobArray(_barDigitBlobs);
            _barDigitBlobs = [];
            SkiaRenderCache.DisposeBlobArray(_whiteKeyBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_blockNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactPitchClassBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatBlockNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatCompactNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatCompactPitchClassBlobs, clearInPlace: true);
            for (int t = 0; t <= MaxCachedCountInBeats; t++)
            {
                for (int b = 0; b <= MaxCachedCountInBeats; b++)
                {
                    SkiaRenderCache.DisposeBlob(ref _countInBlobs[t, b]);
                }
            }
            DisposeSharedPracticeBlobs();
            SkiaRenderCache.DisposeBlob(ref _sustainActiveBlob);
            SkiaRenderCache.DisposeBlob(ref _sustainHalfBlob);
            SkiaRenderCache.DisposeBlob(ref _sustainIdleBlob);
            SkiaRenderCache.DisposeAndNull(ref _keyFont);
            SkiaRenderCache.DisposeAndNull(ref _compactFont);
            SkiaRenderCache.DisposeAndNull(ref _blockFont);
            SkiaRenderCache.DisposeAndNull(ref _barFont);
            SkiaRenderCache.DisposeAndNull(ref _paints);
            SkiaRenderCache.DisposeAndNull(ref _leftArrowPath);
            SkiaRenderCache.DisposeAndNull(ref _rightArrowPath);
        }
    }

    internal int HitTestPianoKey(double px, double py, double boundsWidth, double boundsHeight)
    {
        float width = (float)boundsWidth;
        float height = (float)boundsHeight;
        if (!float.IsFinite(width) || !float.IsFinite(height) || width <= 1f || height <= 1f || px < 0.0 || px > width || py < 0.0 || py > height)
        {
            return -1;
        }
        lock (_drawSync)
        {
            EnsureLayout(width, height);
            float yInKb = (float)py - _cachedHitLineY;
            if ((!_isKeyboardOnly && py < _cachedHitLineY) || yInKb < 0f)
            {
                return -1;
            }
            float x = (float)px;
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

    internal void AssignTouchSlot(uint pointerId, int pitch)
    {
        int releasedPitch = -1;
        int pressedPitch = -1;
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
                _touchSlots[_activeTouchCount++] = new ActiveTouchSlot(pointerId, pitch);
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

    internal bool ReleaseTouchSlot(uint pointerId)
    {
        int releasedPitch = -1;
        lock (_drawSync)
        {
            int idx = FindTouchSlotIndex(pointerId);
            if (idx < 0)
            {
                return false;
            }
            int oldPitch = _touchSlots[idx].Pitch;
            int lastIdx = --_activeTouchCount;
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
        ulong releasedLo = 0;
        ulong releasedHi = 0;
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
                        SetPitchBit(ref releasedLo, ref releasedHi, p);
                    }
                }
            }
        }
        if (!hadTouches)
        {
            return;
        }
        EmitMaskReleases(releasedLo, 0);
        EmitMaskReleases(releasedHi, 64);
        InvalidateVisual();
    }

    internal int LastDrawScannedNoteCountForTest => GetLocked(ref _lastScannedNoteCount);
    internal int LongNoteBucketCountForTest => GetLocked(ref _longNoteCount);

    internal float BannerFontSizeForTest
    {
        get
        {
            lock (_drawSync)
            {
                EnsureResources();
                SyncTypographyAndLanguageLocked();
                return _bannerFont?.Size ?? BaseBannerFontSize;
            }
        }
    }

    internal float GetCachedBlockNoteLabelWidth(int pitch)
    {
        lock (_drawSync)
        {
            EnsureResources();
            SyncTypographyAndLanguageLocked();
            return GetOrCreateNoteBlob(_blockNoteBlobs, pitch, _blockFont, useFlat: false).Width;
        }
    }

    internal readonly record struct FallingNotesAccessibilitySnapshot(
        bool HasSong, string SongTitle, PracticeMode Mode, PracticeHand Hand, int CurrentBarNumber,
        bool IsKeyboardOnly, bool IsWaitingForChord, int WaitRemainingPitchCount, bool IsSustainPressed,
        bool IsCountingIn, int CountInBeatIndex, int CountInTotalBeats, int TempoPercent,
        bool IsReadyCountdown = false, int ReadyCountdownRemainingSeconds = 0,
        bool IsWaitingForStartKey = false, int WaitStartKeyTargetCount = 0, int WaitStartKeyPitch = -1);

    internal FallingNotesAccessibilitySnapshot GetAccessibilitySnapshot()
    {
        lock (_drawSync)
        {
            PracticeRenderSnapshot? snap = _engine?.Snapshot;
            SongModel? song = _engine?.CurrentSong ?? _cachedSong;
            return new FallingNotesAccessibilitySnapshot(
                song is not null, song?.Title ?? string.Empty, snap?.Mode ?? PracticeMode.PlayAlong, snap?.Hand ?? PracticeHand.Both,
                snap?.CurrentBarNumber ?? 1, _isKeyboardOnly, snap?.IsWaitingForChord ?? false, snap?.WaitRemainingPitchCount ?? 0,
                snap?.IsSustainPressed ?? false, snap?.IsCountingIn ?? false, snap?.CountInBeatIndex ?? 0, snap?.CountInTotalBeats ?? 0,
                snap?.TempoPercent ?? 100, snap?.IsReadyCountdown ?? false, snap?.ReadyCountdownRemainingSeconds ?? 0,
                snap?.IsWaitingForStartKey ?? false, snap?.WaitStartKeyTargetCount ?? 0, snap?.WaitStartKeyPitch ?? -1);
        }
    }

    internal static LabelTierWidths MeasureLabelTiersForTest(SKFont full, SKFont compact) => LabelTierWidths.Measure(full, compact);
    internal static float GetPrecomputedPitchWidthForTest(int midiPitch, bool compact) => LabelTierWidths.GetPrecomputedPitchWidth(midiPitch, compact);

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

    private void RebuildPaletteLocked()
    {
        SKColor bg = _theme.Color(0xFF1B1B1B, 0xFFF4F5F7);
        SKColor missBorder = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
        SKColor rhBase = _theme.Hand(_rightHandColor, isLeft: false);
        SKColor lhBase = _theme.Hand(_leftHandColor, isLeft: true);

        BlockColorPair MakePair(SKColor fill, byte inkAlpha) => new(fill, SkiaRenderCache.SelectContrastingInk(fill, bg, inkAlpha));

        if (_theme.IsHighContrast)
        {
            // Bypass Darken() and translucent alpha mutations in Windows High Contrast themes:
            // active blocks stay solid opaque system colours; inactive-hand blocks render hollow on Window fill.
            SKColor hcText = _theme.HighContrastWindowText;
            SKColor hcRh = rhBase.WithAlpha(255);
            SKColor hcLh = lhBase.WithAlpha(255);
            SKColor hcMiss = missBorder.WithAlpha(255);
            BlockColorPair inactiveHollow = new(bg.WithAlpha(255), hcText);

            _palette = new FallingBlockPalette(
                bg.WithAlpha(255),
                hcMiss,
                _theme.HighContrastHotLight,
                _theme.HighContrastHighlight,
                hcText,
                _theme.HighContrastGrayText,
                MakePair(hcMiss, 255),
                inactiveHollow,
                MakePair(hcRh, 255),
                inactiveHollow,
                MakePair(hcRh, 255),
                inactiveHollow,
                MakePair(hcLh, 255),
                inactiveHollow,
                MakePair(hcLh, 255),
                inactiveHollow);
            return;
        }

        SKColor borderBase = _theme.Color(0xFFFFFFFF, 0xFF000000);
        static SKColor Darken(SKColor c, byte alpha) => new((byte)Math.Max(0, c.Red - 22), (byte)Math.Max(0, c.Green - 22), (byte)Math.Max(0, c.Blue - 22), alpha);

        _palette = new FallingBlockPalette(
            bg, missBorder, _theme.Color(0xFFFCE100, 0xFF9D5D00), _theme.Color(0xFF6CCB5F, 0xFF0F7B0F),
            SkiaRenderCache.WithAlpha(borderBase, _isDarkTheme ? (byte)95 : (byte)70),
            SkiaRenderCache.WithAlpha(borderBase, _isDarkTheme ? (byte)45 : (byte)35),
            MakePair(SkiaRenderCache.WithAlpha(missBorder, 235), 255), MakePair(SkiaRenderCache.WithAlpha(missBorder, 90), 210),
            MakePair(SkiaRenderCache.WithAlpha(rhBase, 235), 255), MakePair(SkiaRenderCache.WithAlpha(rhBase, 90), 210),
            MakePair(Darken(rhBase, 235), 255), MakePair(Darken(rhBase, 90), 210),
            MakePair(SkiaRenderCache.WithAlpha(lhBase, 235), 255), MakePair(SkiaRenderCache.WithAlpha(lhBase, 90), 210),
            MakePair(Darken(lhBase, 235), 255), MakePair(Darken(lhBase, 90), 210));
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

    private int FindTouchSlotIndex(uint pointerId)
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
        if (releasedPitch >= 0)
        {
            PianoKeyTouched?.Invoke(releasedPitch, false);
        }
        if (pressedPitch >= 0)
        {
            PianoKeyTouched?.Invoke(pressedPitch, true);
        }
    }

    private bool SyncSongLocked(SongModel? song)
    {
        if (ReferenceEquals(_cachedSong, song))
        {
            return false;
        }
        bool hadSong = _cachedSong is not null;
        _cachedSong = song;
        _songPitchMaskLo = _songPitchMaskHi = 0;
        _songHasFlatKeys = false;
        _songBlobsWarmed = false;
        _longNoteCount = 0;
        if (song is null)
        {
            _maxNormalNoteDurationMs = 500.0;
            _effectiveNoteFingerings = [];
            _hasPendingEffectiveFingerings = false;
            _pendingEffectiveFingerings = null;
            _syncedFingeringVersion = -1;
            return true;
        }

        IReadOnlyDictionary<int, byte>? fingeringSource = !hadSong && _hasPendingEffectiveFingerings ? _pendingEffectiveFingerings : ResolveDefaultNoteFingeringsLocked(song);
        _hasPendingEffectiveFingerings = false;
        _pendingEffectiveFingerings = null;
        _effectiveNoteFingerings = BakeNoteFingerings(song, fingeringSource);
        _syncedFingeringVersion = _engine is not null && ReferenceEquals(song, _engine.CurrentSong) ? _engine.FingeringVersion : -1;

        ReadOnlySpan<KeySignatureChange> keySigs = song.KeySignaturesSpan;
        for (int k = 0; k < keySigs.Length; k++)
        {
            if (keySigs[k].Fifths < 0)
            {
                _songHasFlatKeys = true;
                break;
            }
        }

        double maxNormalDur = 100.0;
        int longCount = 0;
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        for (int i = 0; i < notes.Length; i++)
        {
            double dur = notes[i].DurationMs;
            if (dur > LongNoteThresholdMs)
            {
                longCount++;
            }
            else if (dur > maxNormalDur)
            {
                maxNormalDur = dur;
            }
            SetPitchBit(ref _songPitchMaskLo, ref _songPitchMaskHi, notes[i].NoteNumber);
        }
        _maxNormalNoteDurationMs = maxNormalDur;
        if (longCount > 0)
        {
            if (_longNoteIndices.Length < longCount)
            {
                _longNoteIndices = new int[longCount];
            }
            int write = 0;
            for (int i = 0; i < notes.Length; i++)
            {
                if (notes[i].DurationMs > LongNoteThresholdMs)
                {
                    _longNoteIndices[write++] = i;
                }
            }
            _longNoteCount = write;
        }
        return true;
    }

    private void DrawFrameCore(SKCanvas canvas, float width, float height)
    {
        EnsureResources();
        SyncTypographyAndLanguageLocked();
        EnsureLayout(width, height);
        SongModel? song = _engine?.CurrentSong;
        if (!ReferenceEquals(song, _cachedSong))
        {
            SyncSongLocked(song);
        }
        else if (_engine is not null && song is not null && _engine.FingeringVersion != _syncedFingeringVersion)
        {
            _syncedFingeringVersion = _engine.FingeringVersion;
            _effectiveNoteFingerings = BakeNoteFingerings(song, _engine.EffectiveNoteFingerings);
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
        p.FillSharp.Color = _palette.CanvasBg;
        canvas.DrawRect(0f, 0f, width, height, p.FillSharp);

        if (!_isKeyboardOnly)
        {
            if (!_theme.IsHighContrast)
            {
                // Subtle vertical black-key lane guides help pianists track the 2-group / 3-group keyboard pattern.
                p.FillSharp.Color = _theme.Color(0xFF171717, 0xFFEBEEF3);
                for (int pitch = MinPianoPitch; pitch <= MaxPianoPitch; pitch++)
                {
                    KeyGeometry k = _keys[pitch];
                    if (k.IsValid && k.IsBlack)
                    {
                        canvas.DrawRect(k.X, 0f, k.Width, hitLineY, p.FillSharp);
                    }
                }
            }

            p.FillSharp.Color = _theme.Color(0xFF2A2A2A, 0xFFE2E5EC);
            for (int pitch = MinPianoPitch; pitch <= MaxPianoPitch; pitch++)
            {
                if (pitch % 12 == 0 && _keys[pitch].IsValid)
                {
                    SkiaRenderCache.DrawSnappedVerticalBar(canvas, _keys[pitch].X, 0f, hitLineY, laneStrokePx, p.FillSharp);
                }
            }

            double currentMs = snapshot?.CurrentSongMs ?? 0.0;
            double lookaheadMs = BaseLookaheadMs / _fallSpeed;
            float pixelsPerMs = hitLineY / (float)lookaheadMs;
            canvas.Save();
            canvas.ClipRect(new SKRect(0f, 0f, width, hitLineY));
            if (song is not null)
            {
                DrawBarLinesAndNumbers(canvas, song, snapshot, width, hitLineY, currentMs, lookaheadMs, pixelsPerMs);
                if (snapshot is not null)
                {
                    DrawFallingNoteBlocks(canvas, song, snapshot, width, hitLineY, currentMs, lookaheadMs, pixelsPerMs);
                }
            }
            else if (_noSongBlob.Blob is not null)
            {
                p.FillAa.Color = _theme.IsHighContrast ? _theme.HighContrastWindowText : _theme.Color(0xFFC5C5C5, 0xFF616161);
                canvas.DrawText(_noSongBlob.Blob, (width * 0.5f) - _noSongBlob.MidX, (hitLineY * 0.5f) - _noSongBlob.MidY, p.FillAa);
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
            byte alpha = (byte)(snapshot.IsMetronomeDownbeat ? 180 + (75 * metroPulse) : 160 + (95 * metroPulse));
            p.FillSharp.Color = SkiaRenderCache.WithAlpha(snapshot.IsMetronomeDownbeat ? _palette.PerfectBorder : _theme.Color(0xFF60CDFF, 0xFF005FB8), alpha);
            hitStrokeLogical = 2.5f + (2.0f * metroPulse);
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
                    _ = GetOrCreateNoteBlob(_blockNoteBlobs, p, _blockFont, useFlat: false);
                    _ = GetOrCreateNoteBlob(_whiteKeyBlobs, p, _keyFont, useFlat: false);
                    if (_songHasFlatKeys)
                    {
                        _ = GetOrCreateNoteBlob(_flatBlockNoteBlobs, p, _blockFont, useFlat: true);
                    }
                }
                else if (_showNoteNames)
                {
                    _ = GetOrCreateNoteBlob(_blockNoteBlobs, p, _blockFont, useFlat: false);
                    _ = GetOrCreateNoteBlob(_compactNoteBlobs, p, _compactFont, useFlat: false);
                    _ = GetOrCreatePitchClassBlob(p % 12, useFlat: false);
                    if (_songHasFlatKeys)
                    {
                        _ = GetOrCreateNoteBlob(_flatBlockNoteBlobs, p, _blockFont, useFlat: true);
                        _ = GetOrCreateNoteBlob(_flatCompactNoteBlobs, p, _compactFont, useFlat: true);
                        _ = GetOrCreatePitchClassBlob(p % 12, useFlat: true);
                    }
                }
            }
        }
        _songBlobsWarmed = true;
    }

    private void DrawBarLinesAndNumbers(SKCanvas canvas, SongModel song, PracticeRenderSnapshot? snapshot, float width, float hitLineY, double currentMs, double lookaheadMs, float pixelsPerMs)
    {
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        bool loopActive = snapshot is { IsLoopEnabled: true, LoopStartBar: >= 1 } && snapshot.LoopEndMs > snapshot.LoopStartMs;
        if (loopActive && snapshot is not null)
        {
            float loopBottomY = hitLineY - (float)((snapshot.LoopStartMs - currentMs) * pixelsPerMs);
            float loopTopY = hitLineY - (float)((snapshot.LoopEndMs - currentMs) * pixelsPerMs);
            float clampedTop = Math.Clamp(loopTopY, 0f, hitLineY);
            float clampedBottom = Math.Clamp(loopBottomY, 0f, hitLineY);
            if (clampedBottom > clampedTop)
            {
                if (!_theme.IsHighContrast)
                {
                    p.FillSharp.Color = _theme.Color(0x166CCB5F, 0x120F7B0F);
                    canvas.DrawRect(0f, clampedTop, width, clampedBottom - clampedTop, p.FillSharp);
                }
                p.StrokeSharp.Color = _palette.GoodOkBorder;
                p.StrokeSharp.StrokeWidth = 2f;
                if (loopBottomY is >= 0f && loopBottomY <= hitLineY)
                {
                    canvas.DrawLine(0f, loopBottomY, width, loopBottomY, p.StrokeSharp);
                }
                if (loopTopY is >= 0f && loopTopY <= hitLineY)
                {
                    canvas.DrawLine(0f, loopTopY, width, loopTopY, p.StrokeSharp);
                }
            }
        }

        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        if (bars.IsEmpty)
        {
            return;
        }
        SKColor barLineColor = _theme.Color(0xFF363636, 0xFFD0D5DF);
        SKColor barTextColor = _theme.IsHighContrast ? _theme.HighContrastWindowText : _theme.Color(0xFF9E9E9E, 0xFF616161);
        p.StrokeSharp.Color = barLineColor;
        p.StrokeSharp.StrokeWidth = 1f;

        double maxVisibleMs = currentMs + lookaheadMs;
        for (int i = FindFirstBarIndex(bars, currentMs - 50.0); i < bars.Length && bars[i].StartTimeMs <= maxVisibleMs; i++)
        {
            float y = hitLineY - (float)((bars[i].StartTimeMs - currentMs) * pixelsPerMs);
            if (y is >= 0f && y <= hitLineY)
            {
                bool isLoopEdgeBar = loopActive && snapshot is not null && (bars[i].BarNumber == snapshot.LoopStartBar || bars[i].BarNumber == snapshot.LoopEndBar);
                p.StrokeSharp.Color = isLoopEdgeBar ? _palette.GoodOkBorder : barLineColor;
                p.StrokeSharp.StrokeWidth = isLoopEdgeBar ? 1.5f : 1f;
                canvas.DrawLine(0f, y, width, y, p.StrokeSharp);
                p.FillAa.Color = isLoopEdgeBar ? _palette.GoodOkBorder : barTextColor;
                SkiaRenderCache.DrawIntDigits(canvas, bars[i].BarNumber, 8f, y - 4f, _barDigitBlobs, p.FillAa);
            }
        }
    }

    private void DrawFallingNoteBlocks(SKCanvas canvas, SongModel song, PracticeRenderSnapshot snapshot, float width, float hitLineY, double currentMs, double lookaheadMs, float pixelsPerMs)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (notes.IsEmpty)
        {
            _lastScannedNoteCount = 0;
            return;
        }
        ReadOnlySpan<HandAssignment> noteHands = snapshot.NoteHands;
        ReadOnlySpan<NoteGrade> noteGrades = snapshot.NoteGrades;
        ReadOnlySpan<byte> noteFingerings = _showFingerings ? _effectiveNoteFingerings : default;
        ReadOnlySpan<KeySignatureChange> keySigs = song.KeySignaturesSpan;
        PracticeHand activeHandFilter = snapshot.Hand;
        bool isGradedMode = snapshot.Mode != PracticeMode.Listen;
        double maxStartMs = currentMs + lookaheadMs;
        double minHeightTailMs = pixelsPerMs > 1e-6f ? (6.0 / pixelsPerMs) + 10.0 : 100.0;
        double lowerBoundMs = currentMs - _maxNormalNoteDurationMs - Math.Max(100.0, minHeightTailMs);
        int firstNormalIdx = FindFirstNoteIndexAtOrAfterMs(notes, lowerBoundMs);
        float edgeBlockW = Math.Clamp(Math.Max(28f, _cachedWhiteKeyWidth * 1.8f), 24f, Math.Max(28f, width * 0.12f));
        int scanned = 0;

        // Two-pass z-order: Pass 0 renders white-key (and out-of-range) blocks; Pass 1 renders black-key blocks on top
        // matching the physical piano keyboard so simultaneous black notes are never occluded by adjacent white blocks.
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantBlackPass = pass == 1;
            int longKeyCursor = 0;
            for (int li = 0; li < _longNoteCount; li++)
            {
                int i = _longNoteIndices[li];
                SongNote note = notes[i];
                if (note.StartTimeMs > maxStartMs)
                {
                    break;
                }
                if (pass == 0)
                {
                    scanned++;
                }
                DrawSingleFallingNoteBlock(
                    canvas, note, i, wantBlackPass, noteHands, noteGrades, noteFingerings, keySigs,
                    ref longKeyCursor, activeHandFilter, isGradedMode, width, hitLineY, currentMs, pixelsPerMs, edgeBlockW);
            }

            int normalKeyCursor = 0;
            for (int i = firstNormalIdx; i < notes.Length; i++)
            {
                SongNote note = notes[i];
                if (note.StartTimeMs > maxStartMs)
                {
                    break;
                }
                if (note.DurationMs > LongNoteThresholdMs)
                {
                    continue;
                }
                if (pass == 0)
                {
                    scanned++;
                }
                DrawSingleFallingNoteBlock(
                    canvas, note, i, wantBlackPass, noteHands, noteGrades, noteFingerings, keySigs,
                    ref normalKeyCursor, activeHandFilter, isGradedMode, width, hitLineY, currentMs, pixelsPerMs, edgeBlockW);
            }
        }

        _lastScannedNoteCount = scanned;
    }

    private void DrawSingleFallingNoteBlock(
        SKCanvas canvas,
        in SongNote note,
        int noteIndex,
        bool wantBlackPass,
        ReadOnlySpan<HandAssignment> noteHands,
        ReadOnlySpan<NoteGrade> noteGrades,
        ReadOnlySpan<byte> noteFingerings,
        ReadOnlySpan<KeySignatureChange> keySigs,
        ref int keyCursor,
        PracticeHand activeHandFilter,
        bool isGradedMode,
        float width,
        float hitLineY,
        double currentMs,
        float pixelsPerMs,
        float edgeBlockW)
    {
        if ((uint)note.NoteNumber >= 128u)
        {
            return;
        }
        bool isBelow = note.NoteNumber < MinPianoPitch;
        bool isAbove = note.NoteNumber > MaxPianoPitch;
        bool isOutOfRange = isBelow || isAbove;
        KeyGeometry key = _keys[note.NoteNumber];
        bool isBlackBlock = !isOutOfRange && key.IsBlack;
        if (isBlackBlock != wantBlackPass)
        {
            return;
        }

        HandAssignment hand = (uint)noteIndex < (uint)noteHands.Length ? noteHands[noteIndex] : note.DefaultHand;
        if ((!isOutOfRange && !key.IsValid) || hand == HandAssignment.Ignored)
        {
            return;
        }

        float bottomY = hitLineY - (float)((note.StartTimeMs - currentMs) * pixelsPerMs);
        float blockH = Math.Max(6f, (float)(Math.Max(note.DurationMs, 30.0) * pixelsPerMs));
        float topY = bottomY - blockH;
        if (bottomY < 0f || topY > hitLineY)
        {
            return;
        }

        bool useFlatSpelling = false;
        if (_songHasFlatKeys && !keySigs.IsEmpty)
        {
            while (keyCursor + 1 < keySigs.Length && keySigs[keyCursor + 1].Tick <= note.StartTick)
            {
                keyCursor++;
            }
            useFlatSpelling = keySigs[keyCursor].Tick <= note.StartTick && keySigs[keyCursor].Fifths < 0;
        }

        float blockX = isBelow ? 4f : isAbove ? Math.Max(4f, width - edgeBlockW - 4f) : key.X + 1f;
        float blockW = isOutOfRange ? edgeBlockW : Math.Max(3f, key.Width - 2f);
        bool isActiveHand = HandSplitter.IsHandActive(hand, activeHandFilter);
        NoteGrade grade = (uint)noteIndex < (uint)noteGrades.Length ? noteGrades[noteIndex] : NoteGrade.Pending;
        bool isBlackPitch = isOutOfRange ? SkiaRenderCache.IsBlackKeyTable[note.NoteNumber] : key.IsBlack;
        ResolveBlockStyle(hand, grade, isActiveHand, isGradedMode, isBlackPitch, out BlockColorPair pair, out SKColor borderColor);

        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        var rect = new SKRect(blockX, topY, blockX + blockW, bottomY);
        p.FillAa.Color = pair.Fill;
        canvas.DrawRoundRect(rect, 4f, 4f, p.FillAa);
        p.StrokeAa.Color = borderColor;
        float borderStroke = grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK
            ? 1.8f
            : (_theme.IsHighContrast ? (isBlackPitch || !isActiveHand ? 1.6f : 1.2f) : 1.0f);
        p.StrokeAa.StrokeWidth = borderStroke;
        canvas.DrawRoundRect(rect, 4f, 4f, p.StrokeAa);

        float visibleBottomY = Math.Min(bottomY, hitLineY);
        float visibleH = visibleBottomY - topY;

        // In High Contrast themes where system colors may narrow hue separation, keep a left-edge bar on Left-Hand blocks.
        if (_theme.IsHighContrast && hand == HandAssignment.Left && !isOutOfRange && blockW >= 8f && blockH >= 10f)
        {
            p.FillSharp.Color = pair.Ink;
            canvas.DrawRect(blockX + 1.5f, topY + 2.5f, 2f, Math.Max(2f, blockH - 5f), p.FillSharp);
        }

        bool showMissMark = isGradedMode && grade == NoteGrade.Miss && !isOutOfRange && blockW >= 6f && visibleH >= 8f;
        float missMarkSide = Math.Min(blockW, Math.Min(visibleH, 18f));
        if (showMissMark)
        {
            SkiaRenderCache.DrawCrossMark(canvas, p, blockX + (blockW * 0.5f), visibleBottomY - (missMarkSide * 0.5f), missMarkSide * 0.28f, pair.Ink, 1.6f);
        }

        if (isOutOfRange)
        {
            float midY = topY + (blockH * 0.5f);
            if (blockH >= 10f)
            {
                DrawEdgeArrow(canvas, isBelow ? blockX + 4f : blockX + blockW - 4f, midY, isBelow, pair.Ink);
            }
            if (blockH >= 14f)
            {
                SkiaRenderCache.CachedTextBlob blob = GetOrCreateNoteBlob(useFlatSpelling ? _flatBlockNoteBlobs : _blockNoteBlobs, note.NoteNumber, _blockFont, useFlatSpelling);
                if (blob.Blob is not null && blob.Width <= blockW - 10f)
                {
                    p.FillAa.Color = pair.Ink;
                    canvas.DrawText(blob.Blob, (isBelow ? blockX + 8f : blockX + 2f) + ((blockW - 10f) * 0.5f) - blob.MidX, midY - blob.MidY, p.FillAa);
                }
            }
        }
        else
        {
            byte finger = (uint)noteIndex < (uint)noteFingerings.Length ? noteFingerings[noteIndex] : (byte)0;
            DrawBlockFingeringAndLabel(canvas, note.NoteNumber, finger, useFlatSpelling, pair.Ink, blockX, topY, blockW, blockH, visibleBottomY, showMissMark, missMarkSide);
        }
    }

    private void ResolveBlockStyle(HandAssignment hand, NoteGrade grade, bool isActiveHand, bool isGradedMode, bool isBlack, out BlockColorPair pair, out SKColor borderColor)
    {
        if (isGradedMode && grade == NoteGrade.Miss)
        {
            pair = isActiveHand ? _palette.MissActive : _palette.MissInactive;
            borderColor = _palette.MissBorder;
        }
        else if (isGradedMode && grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK)
        {
            pair = hand == HandAssignment.Left
                ? (isActiveHand ? _palette.LhWhiteActive : _palette.LhWhiteInactive)
                : (isActiveHand ? _palette.RhWhiteActive : _palette.RhWhiteInactive);
            borderColor = grade == NoteGrade.Perfect ? _palette.PerfectBorder : _palette.GoodOkBorder;
        }
        else
        {
            pair = hand == HandAssignment.Left
                ? (isBlack ? (isActiveHand ? _palette.LhBlackActive : _palette.LhBlackInactive) : (isActiveHand ? _palette.LhWhiteActive : _palette.LhWhiteInactive))
                : (isBlack ? (isActiveHand ? _palette.RhBlackActive : _palette.RhBlackInactive) : (isActiveHand ? _palette.RhWhiteActive : _palette.RhWhiteInactive));
            borderColor = isActiveHand ? _palette.DefaultBorderActive : _palette.DefaultBorderInactive;
        }
    }

    private void DrawBlockFingeringAndLabel(SKCanvas canvas, int pitch, byte finger, bool useFlatSpelling, SKColor ink, float blockX, float topY, float blockW, float blockH, float visibleBottomY, bool showMissMark, float missMarkSide)
    {
        SkiaRenderCache.CachedTextBlob fingerBlob = finger is >= 1 and <= 5 ? _fingeringBlobs[finger] : default;
        if (fingerBlob.Blob is null || blockW < Math.Max(8f, fingerBlob.Width + 2f))
        {
            if (_showNoteNames && blockH >= 12f && blockW >= 8f && (!showMissMark || blockH >= (missMarkSide * 2f) + 12f))
            {
                SkiaRenderCache.CachedTextBlob blob = SelectBlockLabelBlob(pitch, blockW, blockH, useFlatSpelling);
                if (blob.Blob is not null)
                {
                    _paints!.FillAa.Color = ink;
                    canvas.DrawText(blob.Blob, blockX + (blockW * 0.5f) - blob.MidX, topY + (blockH * 0.5f) - blob.MidY, _paints.FillAa);
                }
            }
            return;
        }

        float usableBottomY = showMissMark ? visibleBottomY - missMarkSide : topY + blockH;
        float usableH = usableBottomY - topY;
        if (usableH < 12f)
        {
            return;
        }
        float centerX = blockX + (blockW * 0.5f);
        if (_showNoteNames && usableH >= 28f && SelectBlockLabelBlob(pitch, blockW, usableH * 0.5f, useFlatSpelling) is { Blob: not null } nameBlob)
        {
            bool drawBadge = blockW >= 18f && usableH >= 36f;
            float pad = drawBadge ? Math.Clamp(usableH * 0.26f, 9.5f, 12f) : 7.5f;
            DrawFingeringGlyph(canvas, fingerBlob, centerX, topY + pad, ink, drawBadge);
            _paints!.FillAa.Color = ink;
            canvas.DrawText(nameBlob.Blob, centerX - nameBlob.MidX, usableBottomY - pad - nameBlob.MidY, _paints.FillAa);
            return;
        }
        DrawFingeringGlyph(canvas, fingerBlob, centerX, topY + (usableH * 0.5f), ink, blockW >= 18f && usableH >= 19f);
    }

    private void DrawFingeringGlyph(SKCanvas canvas, in SkiaRenderCache.CachedTextBlob fingerBlob, float centerX, float centerY, SKColor ink, bool drawBadge)
    {
        SkiaRenderCache.SkiaPaintBundle p = _paints!;
        if (drawBadge)
        {
            p.FillAa.Color = ink;
            canvas.DrawCircle(centerX, centerY, 7.0f, p.FillAa);
            p.FillAa.Color = ink.Red > 127 ? new SKColor(0x00, 0x00, 0x00, ink.Alpha) : new SKColor(0xFF, 0xFF, 0xFF, ink.Alpha);
        }
        else
        {
            p.FillAa.Color = ink;
        }
        canvas.DrawText(fingerBlob.Blob, MathF.Round(centerX - fingerBlob.MidX), MathF.Round(centerY - fingerBlob.MidY), p.FillAa);
    }

    private IReadOnlyDictionary<int, byte>? ResolveDefaultNoteFingeringsLocked(SongModel song) =>
        ReferenceEquals(song, _engine?.CurrentSong) ? _engine.EffectiveNoteFingerings : song.NoteFingerings;

    private static byte[] BakeNoteFingerings(SongModel song, IReadOnlyDictionary<int, byte>? source)
    {
        int count = song.NotesSpan.Length;
        if (source is null || source.Count == 0 || count == 0)
        {
            return [];
        }
        byte[]? baked = null;
        for (int i = 0; i < count; i++)
        {
            if (source.TryGetValue(i, out byte finger) && finger is >= 1 and <= 5)
            {
                baked ??= new byte[count];
                baked[i] = finger;
            }
        }
        return baked ?? [];
    }

    private static Dictionary<int, byte> CopyValidFingerings(IReadOnlyDictionary<int, byte> source)
    {
        var copy = new Dictionary<int, byte>(source.Count);
        foreach (KeyValuePair<int, byte> kvp in source)
        {
            if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
            {
                copy[kvp.Key] = kvp.Value;
            }
        }
        return copy;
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
            SKColor baseC = grade == NoteGrade.Miss ? _palette.MissBorder : grade == NoteGrade.Perfect ? _palette.PerfectBorder : _palette.GoodOkBorder;
            _paints!.FillAa.Color = SkiaRenderCache.WithAlpha(baseC, (byte)((grade == NoteGrade.Perfect ? 165 : 155) * intensity));
            float glowH = (18f * intensity) + 4f;
            canvas.DrawRect(_keys[pitch].X, hitLineY - glowH, _keys[pitch].Width, glowH, _paints.FillAa);
            if (grade == NoteGrade.Miss)
            {
                float half = Math.Clamp(_keys[pitch].Width * 0.3f, 2.5f, 5f);
                SkiaRenderCache.DrawCrossMark(canvas, _paints, _keys[pitch].X + (_keys[pitch].Width * 0.5f), hitLineY - 26f - half, half, SkiaRenderCache.WithAlpha(baseC, (byte)Math.Clamp((int)(255 * intensity), 0, 255)), 1.8f);
            }
        }
    }

    private void DrawKeyboard(SKCanvas canvas, PracticeRenderSnapshot? snapshot, float width, float hitLineY, float totalHeight)
    {
        float kbH = Math.Max(1f, totalHeight - hitLineY);
        bool bakeLabels = _showNoteNames && kbH >= 20f;
        SkiaRenderCache.SkiaSurfaceCache activeCache = bakeLabels ? _kbLabeledCache : _kbCache;
        bool cacheHit = activeCache.TryDraw(canvas, 0f, hitLineY, width, kbH, _isDarkTheme, _isKeyboardOnly ? 1 : 0, _theme, out float scaleX, out float scaleY, scaleCanvas: false, bakeLabels ? _recordKeyboardWithLabels : _recordKeyboard);

        if (cacheHit && snapshot is null && _totalTouchedKeyCount == 0)
        {
            return;
        }

        Span<bool> dirtyWhite = stackalloc bool[128];
        Span<uint> activeSurfaceArgb = stackalloc uint[128];
        ReadOnlySpan<float> keyFlash = snapshot is not null ? snapshot.KeyHitFlash : default;
        SKColor whiteBorder = _theme.Color(0xFF3C3C3C, 0xFFC4CAD4);
        SKColor blackBorder = _theme.Color(0xFF3E3E42, 0xFF27272A);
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
            bool hasFlash = !keyFlash.IsEmpty && keyFlash[p] > 0.02f;
            bool isActive = hasFlash || IsPitchActive(p, snapshot);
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

        if (!cacheHit || hasDirtyWhite)
        {
            DrawWhiteKeyBorders(canvas, cacheHit ? dirtyWhite : default, width, hitLineY, kbH, strokePxX, strokePxY, whiteBorder);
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

        if (_showNoteNames && kbH >= 20f && (!cacheHit || hasDirtyWhite))
        {
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                KeyGeometry k = _keys[p];
                if (k.IsValid && !k.IsBlack && (!cacheHit || dirtyWhite[p]))
                {
                    SKColor labelColor = dirtyWhite[p]
                        ? SkiaRenderCache.SelectContrastingInk(new SKColor(activeSurfaceArgb[p]), new SKColor(activeSurfaceArgb[p]))
                        : restingInk;
                    DrawWhiteKeyLabel(canvas, k, p, hitLineY, kbH, labelColor);
                }
            }
        }

        if (snapshot is not null)
        {
            DrawOutOfRangeEdgeIndicators(canvas, snapshot, width, hitLineY, kbH);
        }
    }

    private static float ComputeWhiteDividerX(int dividerIdx, float devLeft, float devW, float whiteW, float scaleX, int strokePxX) =>
        dividerIdx <= 0 ? devLeft : dividerIdx >= 52 ? devLeft + Math.Max(0f, devW - strokePxX) : devLeft + Math.Clamp(MathF.Round(dividerIdx * whiteW * scaleX) - (strokePxX >> 1), 0f, Math.Max(0f, devW - strokePxX));

    private SKColor DrawWhiteKeyCell(SKCanvas canvas, KeyGeometry k, int pitch, float width, float hitLineY, float kbH, int strokePxX, bool hasFlash, PracticeRenderSnapshot? snapshot)
    {
        SKColor keyFill = ResolveKeyFillColor(pitch, isBlack: false, snapshot);
        SKMatrix m = canvas.TotalMatrix;
        bool snapped = m.SkewX == 0f && m.SkewY == 0f;
        SKRect rect;
        if (snapped)
        {
            float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
            float devLeft = MathF.Round(m.TransX);
            float devTop = MathF.Round(m.TransY + (hitLineY * m.ScaleY));
            float devW = MathF.Round(width * m.ScaleX);
            float devH = MathF.Round(kbH * m.ScaleY);
            float cellLeft = ComputeWhiteDividerX(k.WhiteIndex, devLeft, devW, whiteW, m.ScaleX, strokePxX);
            float cellRight = k.WhiteIndex == 51 ? devLeft + devW : ComputeWhiteDividerX(k.WhiteIndex + 1, devLeft, devW, whiteW, m.ScaleX, strokePxX) + strokePxX;
            rect = new SKRect(cellLeft, devTop, Math.Max(cellLeft + 1f, cellRight), devTop + Math.Max(1f, devH));
            canvas.Save();
            canvas.ResetMatrix();
        }
        else
        {
            rect = new SKRect(k.X, hitLineY, k.X + k.Width, hitLineY + kbH);
        }

        _paints!.FillSharp.Color = keyFill;
        canvas.DrawRect(rect, _paints.FillSharp);
        SKColor result = keyFill;
        if (hasFlash && snapshot is not null)
        {
            SKColor flash = ResolveKeyFlashOverlay(snapshot, pitch, _theme);
            _paints.FillSharp.Color = flash;
            canvas.DrawRect(rect, _paints.FillSharp);
            result = SkiaRenderCache.AlphaBlendOver(flash, keyFill);
        }
        if (snapped)
        {
            canvas.Restore();
        }
        return result;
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
        if (blob.Blob is not null)
        {
            _paints!.FillAa.Color = color;
            canvas.DrawText(blob.Blob, k.X + (k.Width * 0.5f) - blob.MidX, hitLineY + kbH - 8f, _paints.FillAa);
        }
    }

    private void DrawKeyStateMarkers(SKCanvas canvas, PracticeRenderSnapshot snapshot, float hitLineY, float kbH)
    {
        bool isGraded = snapshot.Mode != PracticeMode.Listen;
        ReadOnlySpan<bool> pressed = snapshot.ActiveInputKeys;
        ReadOnlySpan<bool> targets = snapshot.WaitTargetKeys;
        ReadOnlySpan<bool> satisfied = snapshot.WaitSatisfiedKeys;
        ReadOnlySpan<NoteGrade> grades = snapshot.KeyLastGrade;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            bool isWrong = isGraded && pressed[p] && grades[p] == NoteGrade.Miss;
            bool isTarget = targets[p] && !satisfied[p];
            bool isSatisfied = satisfied[p];
            if ((!isWrong && !isTarget && !isSatisfied) || !TryGetKeyMarkerGeometry(p, hitLineY, kbH, out float cx, out float cy, out float r))
            {
                continue;
            }
            SKColor keyFill = ResolveKeyFillColor(p, _keys[p].IsBlack, snapshot);
            SKColor ink = SkiaRenderCache.SelectContrastingInk(keyFill, keyFill);
            if (isWrong)
            {
                SkiaRenderCache.DrawCrossMark(canvas, _paints!, cx, cy, r * 0.85f, ink, 1.8f);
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

    private bool TryGetKeyMarkerGeometry(int pitch, float hitLineY, float kbH, out float cx, out float cy, out float r)
    {
        KeyGeometry k = _keys[pitch];
        float zoneTop = hitLineY + (kbH * 0.62f) + 2f;
        float zoneH = hitLineY + kbH - (_showNoteNames && kbH >= 20f ? 20f : 4f) - zoneTop;
        if (!k.IsValid || (!k.IsBlack && zoneH < 6f))
        {
            cx = cy = r = 0f;
            return false;
        }
        r = k.IsBlack ? Math.Clamp(k.Width * 0.28f, 2f, 5f) : Math.Clamp(Math.Min(k.Width * 0.26f, zoneH * 0.4f), 2.5f, 6f);
        cx = k.X + (k.Width * 0.5f);
        cy = k.IsBlack ? hitLineY + k.Height - r - 4f : zoneTop + (zoneH * 0.5f);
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
            return TryGetKeyMarkerGeometry(pitch, _cachedHitLineY, Math.Max(1f, _cachedHeight - _cachedHitLineY), out cx, out cy, out r);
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

    private bool IsPitchActive(int pitch, PracticeRenderSnapshot? snapshot) =>
        _touchedKeyRefCounts[pitch] > 0
        || (snapshot is not null && (snapshot.ActiveInputKeys[pitch] || snapshot.WaitTargetKeys[pitch] || snapshot.WaitSatisfiedKeys[pitch] || snapshot.ActivePlaybackKeys[pitch]));

    private void DrawOutOfRangeEdgeIndicators(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY, float kbH)
    {
        DrawOutOfRangeEdgeSide(canvas, snapshot, width, hitLineY, kbH, 0, MinPianoPitch - 1, isLeftEdge: true);
        DrawOutOfRangeEdgeSide(canvas, snapshot, width, hitLineY, kbH, MaxPianoPitch + 1, 127, isLeftEdge: false);
    }

    private void DrawOutOfRangeEdgeSide(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY, float kbH, int startPitch, int endPitch, bool isLeftEdge)
    {
        ReadOnlySpan<float> keyFlash = snapshot.KeyHitFlash;
        const float pillH = 20f;
        const float pillGap = 4f;
        float rowY = hitLineY + 6f;
        float maxBottom = hitLineY + kbH - 4f;
        SKColor border = SkiaRenderCache.WithAlpha(_theme.Color(0xFFFFFFFF, 0xFF000000), _isDarkTheme ? (byte)160 : (byte)130);

        for (int p = startPitch; p <= endPitch && rowY + pillH <= maxBottom; p++)
        {
            if (keyFlash[p] <= 0.02f && !snapshot.ActiveInputKeys[p] && !snapshot.WaitTargetKeys[p] && !snapshot.WaitSatisfiedKeys[p] && !snapshot.ActivePlaybackKeys[p])
            {
                continue;
            }
            SkiaRenderCache.CachedTextBlob blob = GetOrCreateNoteBlob(_whiteKeyBlobs, p, _keyFont, useFlat: false);
            float pillW = Math.Max(36f, blob.Width + 20f);
            float pillX = isLeftEdge ? 6f : Math.Max(6f, width - pillW - 6f);
            SKColor fill = ResolveKeyFillColor(p, isBlack: false, snapshot);
            SkiaRenderCache.DrawPill(canvas, _paints!, new SKRect(pillX, rowY, pillX + pillW, rowY + pillH), 4f, fill, border);

            SKColor ink = SkiaRenderCache.SelectContrastingInk(fill, fill);
            float midY = rowY + (pillH * 0.5f);
            DrawEdgeArrow(canvas, isLeftEdge ? pillX + 6f : pillX + pillW - 6f, midY, isLeftEdge, ink);
            if (blob.Blob is not null)
            {
                _paints!.FillAa.Color = ink;
                canvas.DrawText(blob.Blob, (isLeftEdge ? pillX + 10f : pillX + 2f) + ((pillW - 12f) * 0.5f) - blob.MidX, midY - blob.MidY, _paints.FillAa);
            }
            rowY += pillH + pillGap;
        }
    }

    private void DrawEdgeArrow(SKCanvas canvas, float tipX, float centerY, bool pointsLeft, SKColor ink)
    {
        if ((pointsLeft ? _leftArrowPath : _rightArrowPath) is not { } arrow)
        {
            return;
        }
        _paints!.FillAa.Color = ink;
        canvas.Save();
        canvas.Translate(tipX, centerY);
        canvas.DrawPath(arrow, _paints.FillAa);
        canvas.Restore();
    }

    private void DrawRestingKeyboardPlain(SKCanvas canvas, float width, float keyboardHeight, int pxW, int pxH, float scaleX, float scaleY) =>
        DrawRestingKeyboardKeys(canvas, width, keyboardHeight, pxW, pxH, scaleX, scaleY, includeLabels: false);

    private void DrawRestingKeyboardWithLabels(SKCanvas canvas, float width, float keyboardHeight, int pxW, int pxH, float scaleX, float scaleY) =>
        DrawRestingKeyboardKeys(canvas, width, keyboardHeight, pxW, pxH, scaleX, scaleY, includeLabels: true);

    private void DrawRestingKeyboardKeys(SKCanvas canvas, float width, float keyboardHeight, int pxW, int pxH, float scaleX, float scaleY, bool includeLabels)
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
            if (k.IsValid && k.IsBlack)
            {
                var rect = new SKRect(k.X, 0f, k.X + k.Width, k.Height);
                canvas.DrawRoundRect(rect, 2f, 2f, _paints.FillAa);
                canvas.DrawRoundRect(rect, 2f, 2f, _paints.StrokeSharp);
            }
        }
        if (includeLabels && keyboardHeight >= 20f)
        {
            SKColor restingInk = _theme.Color(0xFF475569, 0xFF475569);
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                KeyGeometry k = _keys[p];
                if (k.IsValid && !k.IsBlack)
                {
                    DrawWhiteKeyLabel(canvas, k, p, 0f, keyboardHeight, restingInk);
                }
            }
        }
        canvas.Restore();
    }

    private void DrawKeyboardBordersPx(SKCanvas canvas, float devLeft, float devTop, float devW, float devH, float width, float scaleX, int strokePxX, int strokePxY, SKColor border)
    {
        _paints!.FillSharp.Color = border;
        float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
        canvas.DrawRect(devLeft, devTop, devW, strokePxY, _paints.FillSharp);
        canvas.DrawRect(devLeft, devTop + Math.Max(0f, devH - strokePxY), devW, strokePxY, _paints.FillSharp);
        for (int i = 0; i <= 52; i++)
        {
            canvas.DrawRect(ComputeWhiteDividerX(i, devLeft, devW, whiteW, scaleX, strokePxX), devTop, strokePxX, devH, _paints.FillSharp);
        }
    }

    private void DrawWhiteKeyBorders(SKCanvas canvas, ReadOnlySpan<bool> dirtyWhite, float width, float hitLineY, float kbH, int strokePxX, int strokePxY, SKColor whiteBorder)
    {
        float whiteW = _cachedWhiteKeyWidth > 0f ? _cachedWhiteKeyWidth : width / 52f;
        SKMatrix m = canvas.TotalMatrix;
        bool full = dirtyWhite.IsEmpty;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            float devLeft = MathF.Round(m.TransX);
            float devTop = MathF.Round(m.TransY + (hitLineY * m.ScaleY));
            float devW = MathF.Round(width * m.ScaleX);
            float devH = MathF.Round(kbH * m.ScaleY);
            canvas.Save();
            canvas.ResetMatrix();
            if (full)
            {
                DrawKeyboardBordersPx(canvas, devLeft, devTop, devW, devH, width, m.ScaleX, strokePxX, strokePxY, whiteBorder);
            }
            else
            {
                _paints!.FillSharp.Color = whiteBorder;
                for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
                {
                    if (!dirtyWhite[p])
                    {
                        continue;
                    }
                    int idx = _keys[p].WhiteIndex;
                    float leftX = ComputeWhiteDividerX(idx, devLeft, devW, whiteW, m.ScaleX, strokePxX);
                    float rightX = ComputeWhiteDividerX(idx + 1, devLeft, devW, whiteW, m.ScaleX, strokePxX);
                    float spanW = Math.Max(1f, rightX + strokePxX - leftX);
                    canvas.DrawRect(leftX, devTop, strokePxX, devH, _paints.FillSharp);
                    canvas.DrawRect(rightX, devTop, strokePxX, devH, _paints.FillSharp);
                    canvas.DrawRect(leftX, devTop, spanW, strokePxY, _paints.FillSharp);
                    canvas.DrawRect(leftX, devTop + Math.Max(0f, devH - strokePxY), spanW, strokePxY, _paints.FillSharp);
                }
            }
            canvas.Restore();
            return;
        }

        _paints!.StrokeSharp.Color = whiteBorder;
        _paints.StrokeSharp.StrokeWidth = 1f;
        if (full)
        {
            for (int i = 1; i < 52; i++)
            {
                float x = i * whiteW;
                canvas.DrawLine(x, hitLineY, x, hitLineY + kbH, _paints.StrokeSharp);
            }
        }
        else
        {
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                if (dirtyWhite[p])
                {
                    KeyGeometry k = _keys[p];
                    canvas.DrawRect(k.X, hitLineY, k.Width, kbH, _paints.StrokeSharp);
                }
            }
        }
    }

    private static SkiaRenderCache.CachedTextBlob GetOrCreateNoteBlob(SkiaRenderCache.CachedTextBlob[] table, int pitch, SKFont? font, bool useFlat)
    {
        if ((uint)pitch >= (uint)table.Length || font is null)
        {
            return default;
        }
        ref SkiaRenderCache.CachedTextBlob entry = ref table[pitch];
        if (entry.Blob is null)
        {
            entry = SkiaRenderCache.CreateTextBlob(useFlat ? SkiaRenderCache.FlatNoteNames[pitch] : SkiaRenderCache.NoteNames[pitch], font);
        }
        return entry;
    }

    private SkiaRenderCache.CachedTextBlob GetOrCreatePitchClassBlob(int pc, bool useFlat)
    {
        SkiaRenderCache.CachedTextBlob[] table = useFlat ? _flatCompactPitchClassBlobs : _compactPitchClassBlobs;
        if ((uint)pc >= (uint)table.Length || _compactFont is null)
        {
            return default;
        }
        ref SkiaRenderCache.CachedTextBlob entry = ref table[pc];
        if (entry.Blob is null)
        {
            entry = SkiaRenderCache.CreateTextBlob(useFlat ? SkiaRenderCache.FlatPitchClassNames[pc] : SkiaRenderCache.PitchClassNames[pc], _compactFont);
        }
        return entry;
    }

    private SkiaRenderCache.CachedTextBlob SelectWhiteKeyLabelBlob(int pitch, float keyWidth) =>
        _labelTiers.FullNatural <= keyWidth - 3f
            ? GetOrCreateNoteBlob(_whiteKeyBlobs, pitch, _keyFont, useFlat: false)
            : _labelTiers.CompactNatural <= keyWidth - 2f
                ? GetOrCreateNoteBlob(_compactNoteBlobs, pitch, _compactFont, useFlat: false)
                : _labelTiers.PitchClassNatural <= keyWidth - 1.5f ? GetOrCreatePitchClassBlob(pitch % 12, useFlat: false) : default;

    private SkiaRenderCache.CachedTextBlob SelectBlockLabelBlob(int pitch, float blockW, float blockH, bool useFlat)
    {
        bool isSharp = SkiaRenderCache.IsBlackKeyTable[pitch];
        SkiaRenderCache.CachedTextBlob[] fullTable = useFlat ? _flatBlockNoteBlobs : _blockNoteBlobs;
        SkiaRenderCache.CachedTextBlob[] compactTable = useFlat ? _flatCompactNoteBlobs : _compactNoteBlobs;
        if (blockH >= 18f && (isSharp ? _labelTiers.FullSharp : _labelTiers.FullNatural) <= blockW - 2f)
        {
            return GetOrCreateNoteBlob(fullTable, pitch, _blockFont, useFlat);
        }
        if (blockH < 13f)
        {
            return default;
        }
        if ((isSharp ? _labelTiers.CompactSharp : _labelTiers.CompactNatural) <= blockW - 2f)
        {
            return GetOrCreateNoteBlob(compactTable, pitch, _compactFont, useFlat);
        }
        return (isSharp ? _labelTiers.PitchClassSharp : _labelTiers.PitchClassNatural) <= blockW - 1.5f ? GetOrCreatePitchClassBlob(pitch % 12, useFlat) : default;
    }

    internal readonly record struct LabelTierWidths(float FullNatural, float FullSharp, float CompactNatural, float CompactSharp, float PitchClassNatural, float PitchClassSharp)
    {
        private const int MinPrecomputedPitch = 12;
        private const int MaxPrecomputedPitch = 127;

        private static readonly float[] SharedFullPitchWidths = BuildPitchWidthTable(LabelFontSize);
        private static readonly float[] SharedCompactPitchWidths = BuildPitchWidthTable(CompactLabelFontSize);
        private static readonly float[] SharedCompactPitchClassWidths = BuildPitchClassWidthTable(CompactLabelFontSize);
        private static readonly LabelTierWidths SharedDefault = MeasureFromTables(SharedFullPitchWidths, SharedCompactPitchWidths, SharedCompactPitchClassWidths);

        public static float GetPrecomputedPitchWidth(int midiPitch, bool compact) =>
            (uint)midiPitch >= 128u ? 0f : compact ? SharedCompactPitchWidths[midiPitch] : SharedFullPitchWidths[midiPitch];

        public static LabelTierWidths Measure(SKFont full, SKFont compact)
        {
            if (ReferenceEquals(full.Typeface, FluentSkiaTypography.SharedUiTypeface)
                && ReferenceEquals(compact.Typeface, FluentSkiaTypography.SharedUiTypeface)
                && Math.Abs(full.Size - LabelFontSize) < 0.001f
                && Math.Abs(compact.Size - CompactLabelFontSize) < 0.001f)
            {
                return SharedDefault;
            }
            float fn = 0f;
            float fs = 0f;
            float cn = 0f;
            float cs = 0f;
            float pn = 0f;
            float ps = 0f;
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                string name = SkiaRenderCache.NoteNames[p];
                string pitchClass = SkiaRenderCache.PitchClassNames[p % 12];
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

        private static LabelTierWidths MeasureFromTables(float[] fullWidths, float[] compactWidths, float[] pitchClassWidths)
        {
            float fn = 0f;
            float fs = 0f;
            float cn = 0f;
            float cs = 0f;
            float pn = 0f;
            float ps = 0f;
            for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
            {
                int pc = p % 12;
                if (SkiaRenderCache.IsBlackKeyTable[p])
                {
                    fs = Math.Max(fs, fullWidths[p]);
                    cs = Math.Max(cs, compactWidths[p]);
                    ps = Math.Max(ps, pitchClassWidths[pc]);
                }
                else
                {
                    fn = Math.Max(fn, fullWidths[p]);
                    cn = Math.Max(cn, compactWidths[p]);
                    pn = Math.Max(pn, pitchClassWidths[pc]);
                }
            }
            return new LabelTierWidths(fn, fs, cn, cs, pn, ps);
        }

        private static float[] BuildPitchWidthTable(float fontSize)
        {
            var widths = new float[128];
            using var font = new SKFont(FluentSkiaTypography.SharedUiTypeface, fontSize);
            for (int p = MinPrecomputedPitch; p <= MaxPrecomputedPitch; p++)
            {
                widths[p] = Width(SkiaRenderCache.NoteNames[p], font);
            }
            return widths;
        }

        private static float[] BuildPitchClassWidthTable(float fontSize)
        {
            var widths = new float[12];
            using var font = new SKFont(FluentSkiaTypography.SharedUiTypeface, fontSize);
            for (int pc = 0; pc < 12; pc++)
            {
                widths[pc] = Width(SkiaRenderCache.PitchClassNames[pc], font);
            }
            return widths;
        }

        private static float Width(string text, SKFont font)
        {
            int glyphCount = font.CountGlyphs(text);
            if (glyphCount <= 0)
            {
                _ = font.MeasureText(text, out SKRect fallbackBounds);
                return fallbackBounds.Width;
            }
            Span<ushort> glyphs = glyphCount <= 32 ? stackalloc ushort[glyphCount] : new ushort[glyphCount];
            font.GetGlyphs(text, glyphs);
            float advance = font.MeasureText(glyphs, out SKRect tight);
            return tight.Width > 0f ? tight.Width : advance;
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
                    return _theme.WrongKeyFill(isBlack, 0xFFFF99A4, 0xFFC42B1C);
                }
                if (g is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK)
                {
                    return _palette.GoodOkBorder;
                }
            }
            return _theme.Color(0xFF60CDFF, 0xFF005FB8);
        }
        if (snapshot is not null)
        {
            if (snapshot.WaitTargetKeys[pitch] && !snapshot.WaitSatisfiedKeys[pitch])
            {
                return _palette.PerfectBorder;
            }
            if (snapshot.WaitSatisfiedKeys[pitch])
            {
                return _palette.GoodOkBorder;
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
        if (theme.IsHighContrast)
        {
            return SKColors.Transparent;
        }
        byte alpha = (byte)Math.Clamp((int)(120 * snapshot.KeyHitFlash[pitch]), 0, 120);
        return SkiaRenderCache.WithAlpha(snapshot.KeyLastGrade[pitch] == NoteGrade.Miss ? theme.Color(0xFFFF99A4, 0xFFC42B1C) : theme.Color(0xFF6CCB5F, 0xFF0F7B0F), alpha);
    }

    private void DrawStatusOverlays(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float hitLineY)
    {
        if (snapshot.MetronomeEnabled || snapshot.IsCountingIn)
        {
            float intensity = snapshot.MetronomeFlashIntensity;
            byte alpha = _theme.IsHighContrast
                ? (byte)255
                : (byte)(snapshot.IsMetronomeDownbeat ? 120 + (135 * intensity) : 110 + (145 * intensity));
            SKColor c = snapshot.IsMetronomeDownbeat ? _palette.PerfectBorder : _theme.Color(0xFF60CDFF, 0xFF005FB8);
            _paints!.FillAa.Color = SkiaRenderCache.WithAlpha(c, alpha);
            float barH = 14f + (4f * intensity);
            float barY = 22f - (barH * 0.5f);
            canvas.DrawRoundRect(new SKRect(14f, barY, 19f, barY + barH), 2f, 2f, _paints.FillAa);
        }

        if (hitLineY >= 38f)
        {
            bool fullSustain = snapshot.IsSustainPressed;
            bool halfSustain = !fullSustain && snapshot.IsHalfPedalActive;
            SkiaRenderCache.CachedTextBlob sustainBlob = fullSustain
                ? _sustainActiveBlob
                : halfSustain ? _sustainHalfBlob : _sustainIdleBlob;
            if (sustainBlob.Blob is not null)
            {
                float pillH = Math.Clamp(MathF.Ceiling(sustainBlob.Bounds.Height) + 12f, 24f, Math.Max(24f, hitLineY - 14f));
                float pillW = Math.Min(Math.Max(40f, width - 24f), sustainBlob.Width + 18f);
                SKColor fg = fullSustain
                    ? _theme.PillForeground(0xFFFCE100, 0xFF9D5D00)
                    : halfSustain
                        ? _theme.PillForeground(0xFF60CDFF, 0xFF005FB8)
                        : _theme.PillForeground(0xFFC5C5C5, 0xFF52525B);
                SKColor border = fullSustain
                    ? _theme.PillBorder(0xFFFCE100, 0xFF9D5D00)
                    : halfSustain
                        ? _theme.PillBorder(0xFF60CDFF, 0xFF005FB8)
                        : _theme.PillBorder(0xFF464646, 0xFFC8CDD5);
                SKColor bg = fullSustain || halfSustain
                    ? _theme.PillBackground(0xF2433519, 0xF2FFF4CE)
                    : _theme.PillBackground(0xD22C2C2C, 0xDCF3F3F3);
                SkiaRenderCache.DrawPillWithText(canvas, _paints!, new SKRect(width - pillW - 12f, 10f, width - 12f, 10f + pillH), 4f, bg, border, fg, sustainBlob);
            }
        }

        if ((snapshot.IsCountingIn || snapshot.IsReadyCountdown) && hitLineY >= 48f)
        {
            SkiaRenderCache.CachedTextBlob blob = snapshot.IsCountingIn
                ? GetOrCreateCountInBlob(snapshot.CountInTotalBeats, snapshot.CountInBeatIndex)
                : GetOrCreateReadyCountdownBlob(snapshot.ReadyCountdownRemainingSeconds);
            if (blob.Blob is not null)
            {
                float pillH = Math.Clamp(MathF.Ceiling(blob.Bounds.Height) + 22f, 44f, Math.Max(44f, hitLineY - 16f));
                float pillW = Math.Min(Math.Max(60f, width - 24f), blob.Width + 40f);
                float px = (width * 0.5f) - (pillW * 0.5f);
                float py = Math.Clamp((hitLineY * 0.45f) - (pillH * 0.5f), 6f, Math.Max(6f, hitLineY - pillH - 6f));
                SkiaRenderCache.DrawPillWithText(
                    canvas,
                    _paints!,
                    new SKRect(px, py, px + pillW, py + pillH),
                    6f,
                    _theme.PillBackground(0xF42C2C2C, 0xF4FFFFFF),
                    _theme.PillBorder(0xFF60CDFF, 0xFF005FB8),
                    _theme.PillForeground(0xFFFFFFFF, 0xE4000000),
                    blob);
            }
        }
        else if ((snapshot.IsWaitingForStartKey || snapshot.IsWaitingForChord) && hitLineY >= 40f)
        {
            SkiaRenderCache.CachedTextBlob blob = snapshot.IsWaitingForStartKey ? SelectWaitStartKeyBlob(snapshot) : _waitingBlob;
            if (blob.Blob is not null)
            {
                float leftX = snapshot.MetronomeEnabled || snapshot.IsCountingIn ? 28f : 12f;
                float pillH = Math.Clamp(MathF.Ceiling(blob.Bounds.Height) + 12f, 24f, Math.Max(24f, hitLineY - 14f));
                float maxW = Math.Max(60f, width - leftX - 12f);
                float pillW = Math.Min(maxW, blob.Width + 22f);
                SkiaRenderCache.DrawPillWithText(
                    canvas,
                    _paints!,
                    new SKRect(leftX, 10f, leftX + pillW, 10f + pillH),
                    4f,
                    _theme.PillBackground(0xF2433519, 0xF2FFF4CE),
                    _theme.PillBorder(0xFFFCE100, 0xFF9D5D00),
                    _theme.PillForeground(0xFFFCE100, 0xFF9D5D00),
                    blob);
            }
        }
    }

    private SkiaRenderCache.CachedTextBlob GetOrCreateCountInBlob(int totalBeats, int beatIndex)
    {
        int total = Math.Clamp(totalBeats, 0, MaxCachedCountInBeats);
        int beat = Math.Clamp(beatIndex, 0, MaxCachedCountInBeats);
        ref SkiaRenderCache.CachedTextBlob entry = ref _countInBlobs[total, beat];
        if (entry.Blob is null && _bannerFont is not null)
        {
            entry = SkiaRenderCache.CreateTextBlob(SkiaRenderCache.FormatCountIn(beat, total), _bannerFont);
        }
        return entry;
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
        float blackW = whiteW * 0.60f;
        float blackH = kbH * 0.62f;

        Array.Clear(_keys);
        int whiteIdx = 0;
        for (int p = MinPianoPitch; p <= MaxPianoPitch; p++)
        {
            _keys[p] = SkiaRenderCache.IsBlackKeyTable[p]
                ? new KeyGeometry((whiteIdx * whiteW) - (blackW * 0.5f), blackW, blackH, 0, IsBlack: true, IsValid: true)
                : new KeyGeometry(whiteIdx * whiteW, whiteW, kbH, whiteIdx++, IsBlack: false, IsValid: true);
        }
    }

    private void EnsureResources()
    {
        if (_resourcesReady)
        {
            return;
        }
        SKTypeface tf = FluentSkiaTypography.SharedUiTypeface;
        _keyFont = new SKFont(tf, LabelFontSize);
        _compactFont = new SKFont(tf, CompactLabelFontSize);
        _blockFont = new SKFont(tf, LabelFontSize);
        _barFont = new SKFont(tf, LabelFontSize);
        var bannerFont = new SKFont(tf, 13f);
        var fingeringFont = new SKFont(tf, LabelFontSize)
        {
            Embolden = true,
            Hinting = SKFontHinting.Full
        };
        _bannerFont = bannerFont;
        _fingeringFont = fingeringFont;
        ApplyUiScaleToFontsLocked();
        _labelTiers = LabelTierWidths.Measure(_keyFont, _compactFont);
        _paints = new SkiaRenderCache.SkiaPaintBundle();
        _leftArrowPath = BuildArrowPath(4f);
        _rightArrowPath = BuildArrowPath(-4f);
        _barDigitBlobs = SkiaRenderCache.CreateDigitBlobs(_barFont);
        InitSharedPracticeBlobs(bannerFont, fingeringFont, LocalizationService.Instance.CanvasNoSongFallingNotes);
        RebuildSustainBlobsLocked();
        _resourcesReady = true;
        MarkTypographyAndLanguageSyncedLocked();
    }

    private void SyncTypographyAndLanguageLocked()
    {
        if (!NeedsTypographyOrLanguageRefreshLocked(out bool uiScaleChanged, out _))
        {
            return;
        }
        if (uiScaleChanged)
        {
            ApplyUiScaleToFontsLocked();
            if (_keyFont is not null && _compactFont is not null)
            {
                _labelTiers = LabelTierWidths.Measure(_keyFont, _compactFont);
            }
            SkiaRenderCache.DisposeBlobArray(_barDigitBlobs);
            _barDigitBlobs = _barFont is not null ? SkiaRenderCache.CreateDigitBlobs(_barFont) : [];
            SkiaRenderCache.DisposeBlobArray(_whiteKeyBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_blockNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_compactPitchClassBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatBlockNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatCompactNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatCompactPitchClassBlobs, clearInPlace: true);
            _kbLabeledCache.InvalidateImageOnly();
            _songBlobsWarmed = false;
        }

        for (int t = 0; t <= MaxCachedCountInBeats; t++)
        {
            for (int b = 0; b <= MaxCachedCountInBeats; b++)
            {
                SkiaRenderCache.DisposeBlob(ref _countInBlobs[t, b]);
            }
        }
        RebuildSharedPracticeBlobsLocked(LocalizationService.Instance.CanvasNoSongFallingNotes, rebuildFingerings: uiScaleChanged);
        RebuildSustainBlobsLocked();
        MarkTypographyAndLanguageSyncedLocked();
    }

    private void ApplyUiScaleToFontsLocked()
    {
        if (_keyFont is not null)
        {
            _keyFont.Size = FluentSkiaTypography.ScaleFontSize(LabelFontSize, MaxLabelFontSize);
        }
        if (_compactFont is not null)
        {
            _compactFont.Size = FluentSkiaTypography.ScaleFontSize(CompactLabelFontSize, MaxCompactLabelFontSize);
        }
        if (_blockFont is not null)
        {
            _blockFont.Size = FluentSkiaTypography.ScaleFontSize(LabelFontSize, MaxLabelFontSize);
        }
        if (_barFont is not null)
        {
            _barFont.Size = FluentSkiaTypography.ScaleFontSize(LabelFontSize, MaxBarFontSize);
        }
        if (_bannerFont is not null)
        {
            _bannerFont.Size = FluentSkiaTypography.ScaleFontSize(BaseBannerFontSize, MaxBannerFontSize);
        }
        if (_fingeringFont is not null)
        {
            _fingeringFont.Size = FluentSkiaTypography.ScaleFontSize(LabelFontSize, MaxFingeringFontSize);
        }
    }

    private void RebuildSustainBlobsLocked()
    {
        SkiaRenderCache.DisposeBlob(ref _sustainActiveBlob);
        SkiaRenderCache.DisposeBlob(ref _sustainHalfBlob);
        SkiaRenderCache.DisposeBlob(ref _sustainIdleBlob);
        if (_bannerFont is not null)
        {
            _sustainActiveBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasSustainActive, _bannerFont);
            _sustainHalfBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasSustain, _bannerFont);
        }
        if (_barFont is not null)
        {
            _sustainIdleBlob = SkiaRenderCache.CreateTextBlob(LocalizationService.Instance.CanvasSustainOff, _barFont);
        }
    }

    private static SKPath BuildArrowPath(float dir)
    {
        using var builder = new SKPathBuilder();
        builder.MoveTo(0f, 0f);
        builder.LineTo(dir, -3.5f);
        builder.LineTo(dir, 3.5f);
        builder.Close();
        return builder.Detach();
    }

    private static int FindFirstBarIndex(ReadOnlySpan<BarMarker> bars, double targetMs)
    {
        int lo = 0;
        int hi = bars.Length - 1;
        int result = bars.Length;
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
        int lo = 0;
        int hi = notes.Length - 1;
        int result = notes.Length;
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
}
