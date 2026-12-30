using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App.Controls;

/// <summary>Pure Skia zero-per-frame-allocation renderer for a grand staff (Treble and Bass) with Bravura SMuFL notation.</summary>
public sealed class SheetMusicRenderer : PracticeSkiaRendererBase
{
    private const int MeasuresPerChunk = 2;
    private const int RollingPrefetchAheadChunks = 8;
    private const int RollingPrefetchTriggerChunks = 4;
    private const int MaxLoggedWorkerFailures = 3;
    private const int MaxSheetPointerSlots = 4;
    internal const int MaxRetainedChunks = 48;
    private const float CanonicalStaffSpace = 9.5f;
    private const float MinUserZoom = 0.60f;
    private const float MaxUserZoom = 2.25f;
    private const float BaseNoteNameFontSize = 10f;
    private const float MaxNoteNameFontSize = 14f;
    private const float BaseBannerFontSize = 12.5f;
    private const float MaxBannerFontSize = 21f;
    private const float BaseFingeringFontSize = 10f;
    private const float MaxFingeringFontSize = 13.5f;

    private static int s_loggedWorkerFailures;
    private static readonly int[] TrebleSharpSteps = [8, 5, 9, 6, 3, 7, 4];
    private static readonly int[] BassSharpSteps = [6, 3, 7, 4, 1, 5, 2];
    private static readonly int[] TrebleFlatSteps = [4, 7, 3, 6, 2, 5, 1];
    private static readonly int[] BassFlatSteps = [2, 5, 1, 4, 0, 3, -1];
    private static readonly int[] DiatonicNaturalPc = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] RequiredSmuflCodepoints =
    [
        0xE000, 0xE050, 0xE062, 0xE080, 0xE081, 0xE082, 0xE083, 0xE084, 0xE085, 0xE086, 0xE087, 0xE088, 0xE089,
        0xE0A2, 0xE0A3, 0xE0A4, 0xE1E7, 0xE240, 0xE241, 0xE242, 0xE243, 0xE244, 0xE245, 0xE260, 0xE261, 0xE262,
        0xE4E3, 0xE4E4, 0xE4E5, 0xE4E6, 0xE4E7, 0xE4E8
    ];

    private sealed class ScoreLayoutSnapshot(int layoutVersion, float staffSpace, MeasureLayout[] measures, RenderEvent[] events, RenderNote[] notes, RenderBeam[] beams) : IDisposable
    {
        private int _refCount = 1;
        public readonly int LayoutVersion = layoutVersion;
        public readonly float StaffSpace = staffSpace;
        public readonly MeasureLayout[] Measures = measures;
        public readonly RenderEvent[] Events = events;
        public readonly RenderNote[] Notes = notes;
        public readonly RenderBeam[] Beams = beams;

        public bool TryAddRef() => SkiaRenderCache.TryAddRef(ref _refCount);
        public void Release() => Interlocked.Decrement(ref _refCount);
        public void Dispose() => Release();
    }

    private sealed class ChunkCacheState : IDisposable
    {
        public readonly Lock Sync = new();
        public readonly ScoreLayoutSnapshot Layout;
        public readonly SheetGlyphSet Glyphs;
        public readonly CanvasTheme Theme;
        public readonly SKPicture?[] Pictures;
        public readonly int[] ClaimStates;
        public readonly long[] LastAccess;
        public readonly CancellationTokenSource Cts = new();
        public bool Disposed;
        public int ActiveWorkers;
        public int ResidentCount;
        public long AccessSequence;
        public int RollingPrefetchRunning;
        private int _refsReleased;
        private int _workersStarted;

        public ChunkCacheState(ScoreLayoutSnapshot layout, SheetGlyphSet glyphs, CanvasTheme theme, int chunkCount)
        {
            ObjectDisposedException.ThrowIf(!layout.TryAddRef(), nameof(ScoreLayoutSnapshot));
            if (!glyphs.TryAddRef())
            {
                layout.Release();
                throw new ObjectDisposedException(nameof(SheetGlyphSet));
            }
            Layout = layout;
            Glyphs = glyphs;
            Theme = theme;
            Pictures = new SKPicture?[chunkCount];
            ClaimStates = new int[chunkCount];
            LastAccess = new long[chunkCount];
        }

        public bool TryMarkWorkersStarted() => Interlocked.Exchange(ref _workersStarted, 1) == 0;
        public void BeginWorker() => Interlocked.Increment(ref ActiveWorkers);

        public void EndWorker()
        {
            if (Interlocked.Decrement(ref ActiveWorkers) == 0 && Volatile.Read(ref Disposed))
            {
                TryFinalizeRefs();
            }
        }

        public void Dispose() => DisposeAll();

        public void DisposeAll()
        {
            lock (Sync)
            {
                if (Disposed)
                {
                    return;
                }
                Disposed = true;
            }
            try
            {
                Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            lock (Sync)
            {
                SkiaRenderCache.DisposePictureArray(Pictures, clearInPlace: true);
                ResidentCount = 0;
            }
            if (Volatile.Read(ref ActiveWorkers) == 0)
            {
                TryFinalizeRefs();
            }
        }

        private void TryFinalizeRefs()
        {
            if (Interlocked.Exchange(ref _refsReleased, 1) == 0)
            {
                Cts.Dispose();
                Layout.Release();
                Glyphs.Release();
            }
        }
    }

    private readonly record struct SheetPalette(
        SKColor PaperBg, SKColor Miss, SKColor MissHalo, SKColor MissText,
        SKColor Success, SKColor PerfectHalo, SKColor GoodOkHalo, SKColor WaitSatHalo, SKColor SuccessText,
        SKColor WaitTarget, SKColor WaitTargetHalo, SKColor WaitTargetText,
        SKColor RightActive, SKColor RightActiveText, SKColor RightInactive, SKColor RightInactiveText,
        SKColor LeftActive, SKColor LeftActiveText, SKColor LeftInactive, SKColor LeftInactiveText);

    private readonly record struct CachedWrongMarker(int NoteNumber, double SongTimeMs, float DocX, float Y, float StaffBottomY, int Step);

    private readonly record struct MeasureLayout(
        int BarNumber, float StartX, float EndX, float ContentStartX, float ContentWidth,
        int SlotsPerMeasure, float BeatZeroX, double LastNoteFraction, float LastNoteX,
        double StartTimeMs, double EndTimeMs, int Numerator, int Denominator, bool ShowTimeSignature,
        sbyte KeyFifths, sbyte PreviousKeyFifths, bool KeyIsMinor, bool ShowKeySignature,
        int TrebleEventStart, int TrebleEventCount, int BassEventStart, int BassEventCount,
        int TrebleBeamStart, int TrebleBeamCount, int BassBeamStart, int BassBeamCount);

    private struct RenderEvent(
        StaffKind staff, bool isRest, NoteDurationKind durationKind, bool isDotted, bool isTiedToNext,
        StemDirection stemDirection, int minStaffStep, int maxStaffStep, int beamGroupId,
        float stemX, float stemStartY, float stemEndY, double startTimeMs, int noteStart, int noteCount)
    {
        public double StartTimeMs = startTimeMs;
        public int BeamGroupId = beamGroupId;
        public int NoteStart = noteStart;
        public int NoteCount = noteCount;
        public int TieTargetEventIndex = -1;
        public float CenterX;
        public float DotX;
        public float StemX = stemX;
        public float StemStartY = stemStartY;
        public float StemEndY = stemEndY;
        public short MinStaffStep = (short)minStaffStep;
        public short MaxStaffStep = (short)maxStaffStep;
        private readonly byte _staff = (byte)staff;
        private readonly byte _durationKind = (byte)durationKind;
        private readonly byte _stemDirection = (byte)stemDirection;
        public bool IsRest = isRest;
        public bool IsDotted = isDotted;
        public bool IsTiedToNext = isTiedToNext;

        public readonly StaffKind Staff => (StaffKind)_staff;
        public readonly NoteDurationKind DurationKind => (NoteDurationKind)_durationKind;
        public readonly StemDirection StemDirection => (StemDirection)_stemDirection;
    }

    private struct RenderNote(
        int songNoteIndex, int midiNoteNumber, byte fingering, HandAssignment hand, int staffStep,
        AccidentalKind accidental, bool needsSecondDisplacement, bool useFlatSpelling, bool isTiedFromPrevious,
        float headX, float headY, float accidentalX)
    {
        public int SongNoteIndex = songNoteIndex;
        public int TieTargetEventIndex = -1;
        public float HeadX = headX;
        public float HeadY = headY;
        public float AccidentalX = accidentalX;
        public float LabelX;
        public short MidiNoteNumber = (short)midiNoteNumber;
        public short StaffStep = (short)staffStep;
        public byte Fingering = fingering;
        private readonly byte _hand = (byte)hand;
        private readonly byte _accidental = (byte)accidental;
        public bool NeedsSecondDisplacement = needsSecondDisplacement;
        public bool IsTiedFromPrevious = isTiedFromPrevious;
        public bool IsTiedToNext;
        public bool UseFlatSpelling = useFlatSpelling;

        public readonly HandAssignment Hand => (HandAssignment)_hand;
        public readonly AccidentalKind Accidental => (AccidentalKind)_accidental;
    }

    private readonly record struct EventLayoutMetrics(
        int StartSlot, bool IsRest, bool IsWholeMeasureRest, bool HasTopZoneInk,
        float LeftExtent, float PrefixLeftExtent, float RightExtent, float TopZoneLeftExtent);

    internal readonly record struct KeySignatureRenderPlan(
        int NaturalCount, int AccidentalCount, bool NaturalsFirst,
        sbyte NaturalFifths, int NaturalStartIndex, sbyte AccidentalFifths);

    internal readonly record struct SheetMusicAccessibilitySnapshot(
        bool HasScore, string SongTitle, sbyte KeyFifths, bool KeyIsMinor,
        int TimeNumerator, int TimeDenominator, int CurrentBarNumber, int MeasureCount,
        PracticeHand ActiveHand, PracticeMode Mode, bool IsWaitingForChord,
        bool IsReadyCountdown = false, int ReadyCountdownRemainingSeconds = 0,
        bool IsWaitingForStartKey = false, int WaitStartKeyTargetCount = 0, int WaitStartKeyPitch = -1);

    private readonly record struct RenderBeam(int FirstEventIndex, int LastEventIndex, int MaxBeamCount, StemDirection StemDirection, float StartX, float StartY, float EndX, float EndY);
    private struct SheetPointerSlot(int pointerId, double lastX, double lastY)
    {
        public int PointerId = pointerId;
        public double LastX = lastX;
        public double LastY = lastY;
    }

    private enum NoteheadHalo
    {
        None,
        Glow,
        Ring,
        SlashedRing
    }

    private readonly SkiaRenderCache.CachedTextBlob[] _noteNameBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _flatNoteNameBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _wrongNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly CachedWrongMarker[] _cachedWrongMarkers = new CachedWrongMarker[PracticeRenderSnapshot.MaxWrongNoteMarkers];
    private readonly SheetPointerSlot[] _activePointers = new SheetPointerSlot[MaxSheetPointerSlots];

    private MeasureLayout[] _measureLayouts = [];
    private RenderEvent[] _renderEvents = [];
    private RenderNote[] _renderNotes = [];
    private RenderBeam[] _renderBeams = [];
    private SheetPalette _palette;

    private int _lastCursorMeasureIdx;
    private int _cachedWrongMarkerCount;
    private int _cachedTotalWrongCount = -1;
    private int _cachedWrongMarkersLayoutVersion = -1;
    private int _wrongMarkerMeasureHint;
    private int _layoutVersion;
    private int _headerPictureLayoutVersion = -1;
    private sbyte _headerPictureKeyFifths;
    private sbyte _headerWidthReferenceFifths;
    private int _purgeGrContextPending;
    private int _layoutRebuildCount;
    private int _chunkCacheRebuildCount;
    private int _activePointerCount;
    private ScoreLayoutSnapshot? _currentLayoutSnapshot;
    private SKPicture? _stickyHeaderPicture;
    private SKPictureRecorder? _uiFallbackRecorder;
    private ChunkCacheState? _chunkCache;
    private bool _scoreBlobsWarmed;
    private bool _showsWaitingPill = true;
    private CanvasTheme? _headerPictureTheme;
    private QuantizedScore? _cachedScore;
    private QuantizedScore? _cachedWrongMarkersScore;
    private ulong _scorePitchMaskLo;
    private ulong _scorePitchMaskHi;
    private float _manualScrollOffsetX;
    private float _userZoom = 1.0f;
    private float _cachedUserZoom = 1.0f;
    private float _pinchStartZoom = 1.0f;
    private double _pinchStartDistance;
    private float _cachedWidth = -1f;
    private float _cachedHeight = -1f;
    private float _cachedStaffSpace = -1f;
    private float _renderScale = 1f;
    private float _trebleTopY;
    private float _trebleBottomY;
    private float _bassTopY;
    private float _bassBottomY;
    private float _headerWidth;
    private float _totalDocWidth;
    private float _braceOriginX = 4f;
    private float _systemLineX = 12f;
    private float _clefX = 16f;
    private float _keySigStartX = 44f;
    private SheetGlyphSet? _glyphs;
    private SkiaRenderCache.SkiaPaintBundle? _uiPaints;
    private SKFont? _noteNameFont;

    /// <summary>Initializes a new instance of <see cref="SheetMusicRenderer"/>.</summary>
    public SheetMusicRenderer(Action? onInvalidate = null) : base(onInvalidate) => RebuildPaletteLocked();

    private protected override void OnThemeChangedLocked() => RebuildPaletteLocked();

    private protected override void OnShowNoteNamesChangedLocked()
    {
        if (_showNoteNames)
        {
            _scoreBlobsWarmed = false;
        }
        if (_resourcesReady && _cachedStaffSpace > 0f && _cachedScore is not null)
        {
            RebuildScoreLayout();
        }
    }

    /// <summary>Gets or sets a value indicating whether the "Waiting for chord" pill is drawn.</summary>
    public bool ShowsWaitingPill
    {
        get => GetLocked(ref _showsWaitingPill);
        set => SetLocked(ref _showsWaitingPill, value);
    }

    internal int LayoutRebuildCountForTest => GetLocked(ref _layoutRebuildCount);
    internal int ChunkCacheRebuildCountForTest => GetLocked(ref _chunkCacheRebuildCount);
    internal float UserZoomForTest => GetLocked(ref _userZoom);
    internal float ManualScrollOffsetXForTest => GetLocked(ref _manualScrollOffsetX);
    internal sbyte ActiveStickyKeyFifthsForTest => GetLocked(ref _headerPictureKeyFifths);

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

    internal int RecordedChunkCountForTest
    {
        get
        {
            ChunkCacheState? cache = GetLocked(ref _chunkCache);
            if (cache is null)
            {
                return 0;
            }
            lock (cache.Sync)
            {
                int count = 0;
                for (int i = 0; i < cache.Pictures.Length; i++)
                {
                    if (Volatile.Read(ref cache.Pictures[i]) is not null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    /// <inheritdoc />
    public override void SetEngine(PracticeEngine? engine)
    {
        bool changed;
        lock (_drawSync)
        {
            changed = !ReferenceEquals(_engine, engine);
            if (changed)
            {
                _engine = engine;
                ResetWrongMarkerCacheLocked();
            }
        }
        if (changed)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Updates the quantized grand-staff score rendered by this control and rebuilds cached layout metadata.</summary>
    public void NotifyScoreChanged(QuantizedScore? score)
    {
        lock (_drawSync)
        {
            if (ReferenceEquals(_cachedScore, score))
            {
                return;
            }
            _cachedScore = score;
            _manualScrollOffsetX = 0f;
            ResetWrongMarkerCacheLocked();
            _cachedWrongMarkersScore = null;
            _scoreBlobsWarmed = false;
            DisposeStaticPictures();
            if (_resourcesReady && _cachedStaffSpace > 0f)
            {
                RebuildScoreLayout();
            }
        }
        InvalidateVisual();
    }

    /// <summary>Releases offscreen cached <see cref="SKPicture"/> chunks and staff/header pictures when hidden or inactive.</summary>
    public void ReleaseCachedPictures()
    {
        lock (_drawSync)
        {
            DisposeStaticPictures();
            Interlocked.Exchange(ref _purgeGrContextPending, 1);
        }
    }

    internal override void ReleaseCaches() => ReleaseCachedPictures();

    /// <summary>Handles pointer-down input for panning or 2-finger pinch zoom; returns <see langword="true"/> if captured.</summary>
    public bool HandlePointerPressed(int pointerId, double x, double y, bool isTouchOrPen, bool isLeftPressed)
    {
        if (!isTouchOrPen && !isLeftPressed)
        {
            return false;
        }
        lock (_drawSync)
        {
            int existing = FindPointerSlotIndex(pointerId);
            if (existing >= 0)
            {
                _activePointers[existing].LastX = x;
                _activePointers[existing].LastY = y;
            }
            else if (_activePointerCount < MaxSheetPointerSlots)
            {
                _activePointers[_activePointerCount++] = new SheetPointerSlot(pointerId, x, y);
            }
            UpdatePinchStartLocked();
        }
        return true;
    }

    /// <summary>Handles pointer movement for horizontal pan or pinch zoom.</summary>
    public bool HandlePointerMoved(int pointerId, double x, double y)
    {
        bool shouldInvalidate = false;
        lock (_drawSync)
        {
            int slotIdx = FindPointerSlotIndex(pointerId);
            if (slotIdx < 0)
            {
                return false;
            }
            double prevX = _activePointers[slotIdx].LastX;
            _activePointers[slotIdx].LastX = x;
            _activePointers[slotIdx].LastY = y;
            if (_activePointerCount == 1)
            {
                double dx = x - prevX;
                if (Math.Abs(dx) > 0.001)
                {
                    _manualScrollOffsetX -= (float)(dx / Math.Max(0.35f, _renderScale));
                    shouldInvalidate = true;
                }
            }
            else if (_activePointerCount >= 2 && _pinchStartDistance >= 1.0)
            {
                double dist = ComputeDistance(_activePointers[0].LastX, _activePointers[0].LastY, _activePointers[1].LastX, _activePointers[1].LastY);
                shouldInvalidate = TrySetZoomLocked(_pinchStartZoom * (float)(dist / _pinchStartDistance));
            }
        }
        if (shouldInvalidate)
        {
            InvalidateVisual();
        }
        return true;
    }

    /// <summary>Handles pointer release or capture loss.</summary>
    public bool HandlePointerReleased(int pointerId)
    {
        lock (_drawSync)
        {
            int idx = FindPointerSlotIndex(pointerId);
            if (idx < 0)
            {
                return false;
            }
            int lastIdx = --_activePointerCount;
            if (idx < lastIdx)
            {
                _activePointers[idx] = _activePointers[lastIdx];
            }
            _activePointers[lastIdx] = default;
            UpdatePinchStartLocked();
            return true;
        }
    }

    /// <summary>Handles mouse wheel scroll (horizontal pan, Shift+wheel pan, or Ctrl+wheel zoom).</summary>
    public bool HandlePointerWheel(double deltaX, double deltaY, bool isCtrlDown, bool isShiftDown)
    {
        bool changed = false;
        lock (_drawSync)
        {
            if (isCtrlDown)
            {
                changed = TrySetZoomLocked(_userZoom * (deltaY >= 0 ? 1.1f : 1f / 1.1f));
            }
            else
            {
                double effectiveX = Math.Abs(deltaX) > 0.001 ? deltaX : (isShiftDown ? deltaY : 0.0);
                if (Math.Abs(effectiveX) > 0.001)
                {
                    _manualScrollOffsetX -= (float)(effectiveX * 36.0 / Math.Max(0.35f, _renderScale));
                    changed = true;
                }
            }
        }
        if (changed)
        {
            InvalidateVisual();
        }
        return changed;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        lock (_drawSync)
        {
            _activePointerCount = 0;
            DisposeStaticPictures();
            _currentLayoutSnapshot?.Release();
            _currentLayoutSnapshot = null;
            ResetWrongMarkerCacheLocked();
            _cachedWrongMarkersLayoutVersion = -1;
            _cachedWrongMarkersScore = null;
            _scoreBlobsWarmed = false;
            if (!_resourcesReady)
            {
                return;
            }
            _resourcesReady = false;
            _glyphs?.Release();
            _glyphs = null;
            SkiaRenderCache.DisposeAndNull(ref _uiFallbackRecorder);
            SkiaRenderCache.DisposeAndNull(ref _uiPaints);
            SkiaRenderCache.DisposeBlobArray(_noteNameBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatNoteNameBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_wrongNoteBlobs, clearInPlace: true);
            DisposeSharedPracticeBlobs();
            SkiaRenderCache.DisposeAndNull(ref _noteNameFont);
            _cachedWidth = _cachedHeight = _cachedStaffSpace = -1f;
            _measureLayouts = [];
            _renderEvents = [];
            _renderNotes = [];
            _renderBeams = [];
        }
    }

    internal void ResetUserPan() => SetLocked(ref _manualScrollOffsetX, 0f);

    internal bool PanByLogicalDelta(float deltaX)
    {
        if (!float.IsFinite(deltaX) || MathF.Abs(deltaX) <= 0.001f)
        {
            return false;
        }
        bool changed;
        lock (_drawSync)
        {
            float maxBound = Math.Max(4000f, _totalDocWidth);
            float next = Math.Clamp(_manualScrollOffsetX + (deltaX / Math.Max(0.35f, _renderScale)), -maxBound, maxBound);
            changed = MathF.Abs(next - _manualScrollOffsetX) > 0.001f;
            if (changed)
            {
                _manualScrollOffsetX = next;
            }
        }
        if (changed)
        {
            InvalidateVisual();
        }
        return changed;
    }

    internal bool ZoomByFactor(float factor)
    {
        if (!float.IsFinite(factor) || factor <= 0f)
        {
            return false;
        }
        bool changed;
        lock (_drawSync)
        {
            changed = TrySetZoomLocked(_userZoom * factor);
        }
        if (changed)
        {
            InvalidateVisual();
        }
        return changed;
    }

    internal bool ResetZoom()
    {
        bool changed;
        lock (_drawSync)
        {
            changed = TrySetZoomLocked(1.0f);
        }
        if (changed)
        {
            InvalidateVisual();
        }
        return changed;
    }

    internal void RequestGpuCachePurge() => Interlocked.Exchange(ref _purgeGrContextPending, 1);

    internal bool HasBravuraGlyphsLoaded()
    {
        lock (_drawSync)
        {
            EnsureResources();
            using var checkFont = new SKFont(FluentSkiaTypography.SharedBravuraTypeface, 28f);
            for (int i = 0; i < RequiredSmuflCodepoints.Length; i++)
            {
                if (checkFont.GetGlyph(RequiredSmuflCodepoints[i]) == 0)
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal int CountTiedNoteheads()
    {
        lock (_drawSync)
        {
            int c = 0;
            for (int i = 0; i < _renderNotes.Length; i++)
            {
                if (_renderNotes[i].IsTiedToNext)
                {
                    c++;
                }
            }
            return c;
        }
    }

    internal (float CursorDocX, float CameraDocX) GetCursorAndCameraDocXForTest(double songMs)
    {
        lock (_drawSync)
        {
            int hint = 0;
            int measureIdx = FindMeasureIndexAtSongMs(songMs, ref hint);
            return (ComputeDocXAtSongMs(measureIdx, songMs), ComputeCameraDocXAtSongMs(measureIdx, songMs));
        }
    }

    internal (int MidiNoteNumber, float HeadX, float AccidentalX, bool NeedsSecondDisplacement)[] GetRenderedNotePositionsForTest()
    {
        lock (_drawSync)
        {
            var result = new (int, float, float, bool)[_renderNotes.Length];
            for (int i = 0; i < _renderNotes.Length; i++)
            {
                RenderNote rn = _renderNotes[i];
                result[i] = (rn.MidiNoteNumber, rn.HeadX, rn.AccidentalX, rn.NeedsSecondDisplacement);
            }
            return result;
        }
    }

    internal (int MidiNoteNumber, float ScreenLabelX, float ScreenHeadY, bool UseFlatSpelling)[] GetRenderedNoteLabelsForTest()
    {
        lock (_drawSync)
        {
            var result = new (int, float, float, bool)[_renderNotes.Length];
            for (int i = 0; i < _renderNotes.Length; i++)
            {
                RenderNote rn = _renderNotes[i];
                result[i] = (rn.MidiNoteNumber, _headerWidth + rn.LabelX, _trebleTopY + rn.HeadY, rn.UseFlatSpelling);
            }
            return result;
        }
    }

    internal static KeySignatureRenderPlan ComputeKeySignaturePlan(sbyte prevFifths, sbyte newFifths)
    {
        int prev = Math.Clamp((int)prevFifths, -7, 7);
        int cur = Math.Clamp((int)newFifths, -7, 7);
        if (cur == 0 && prev != 0)
        {
            return new KeySignatureRenderPlan(Math.Abs(prev), 0, true, (sbyte)prev, 0, 0);
        }
        if (prev > 0 && cur > 0 && cur < prev)
        {
            return new KeySignatureRenderPlan(prev - cur, cur, false, (sbyte)prev, cur, (sbyte)cur);
        }
        if (prev < 0 && cur < 0 && cur > prev)
        {
            return new KeySignatureRenderPlan(Math.Abs(prev) - Math.Abs(cur), Math.Abs(cur), false, (sbyte)prev, Math.Abs(cur), (sbyte)cur);
        }
        if ((prev > 0 && cur < 0) || (prev < 0 && cur > 0))
        {
            return new KeySignatureRenderPlan(Math.Abs(prev), Math.Abs(cur), true, (sbyte)prev, 0, (sbyte)cur);
        }
        return new KeySignatureRenderPlan(0, Math.Abs(cur), false, 0, 0, (sbyte)cur);
    }

    internal SheetMusicAccessibilitySnapshot GetAccessibilitySnapshot()
    {
        lock (_drawSync)
        {
            QuantizedScore? score = _cachedScore;
            PracticeRenderSnapshot? snap = _engine?.Snapshot;
            int barIdx = snap is not null && _measureLayouts.Length > 0 ? Math.Clamp(snap.CurrentBarNumber - 1, 0, _measureLayouts.Length - 1) : 0;
            QuantizedMeasure? qm = score is { Measures.Count: > 0 } ? score.Measures[Math.Clamp(barIdx, 0, score.Measures.Count - 1)] : null;
            return new SheetMusicAccessibilitySnapshot(
                score is not null, score?.Title ?? string.Empty, qm?.KeyFifths ?? score?.InitialKeyFifths ?? 0, qm?.KeyIsMinor ?? false,
                qm?.Numerator ?? snap?.ActiveTimeSignatureNumerator ?? 4, qm?.Denominator ?? snap?.ActiveTimeSignatureDenominator ?? 4,
                snap?.CurrentBarNumber ?? (qm?.BarNumber ?? 1), score?.Measures.Count ?? 0,
                snap?.Hand ?? PracticeHand.Both, snap?.Mode ?? PracticeMode.PlayAlong,
                snap?.IsWaitingForChord ?? false, snap?.IsReadyCountdown ?? false, snap?.ReadyCountdownRemainingSeconds ?? 0,
                snap?.IsWaitingForStartKey ?? false, snap?.WaitStartKeyTargetCount ?? 0, snap?.WaitStartKeyPitch ?? -1);
        }
    }

    internal void DrawFrame(SKCanvas canvas, float width, float height) => DrawFrame(canvas, width, height, null);

    internal void DrawFrame(SKCanvas canvas, float width, float height, GRContext? grContext)
    {
        if (Interlocked.Exchange(ref _purgeGrContextPending, 0) != 0)
        {
            grContext?.PurgeUnlockedResources(false);
        }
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
        SKColor bg = _theme.Color(0xFF1F1F1F, 0xFFFFFFFF);
        SKColor miss = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
        SKColor ok = _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
        SKColor wait = _theme.Color(0xFFFCE100, 0xFF9D5D00);
        SKColor rhBase = _theme.Hand(_rightHandColor, isLeft: false);
        SKColor lhBase = _theme.Hand(_leftHandColor, isLeft: true);
        SKColor rhAct = _theme.IsHighContrast ? rhBase.WithAlpha(255) : SkiaRenderCache.WithAlpha(rhBase, 245);
        SKColor rhInact = _theme.IsHighContrast ? _theme.HighContrastGrayText : SkiaRenderCache.WithAlpha(rhBase, 95);
        SKColor lhAct = _theme.IsHighContrast ? lhBase.WithAlpha(255) : SkiaRenderCache.WithAlpha(lhBase, 245);
        SKColor lhInact = _theme.IsHighContrast ? _theme.HighContrastGrayText : SkiaRenderCache.WithAlpha(lhBase, 95);

        _palette = new SheetPalette(
            bg, miss, SkiaRenderCache.WithAlpha(miss, _isDarkTheme ? (byte)55 : (byte)50), ContrastColors.EnsureMinimumContrast(miss, bg, 4.5),
            ok, _theme.Color(0x4BFCE100, 0x419D5D00), SkiaRenderCache.WithAlpha(ok, _isDarkTheme ? (byte)55 : (byte)48),
            SkiaRenderCache.WithAlpha(ok, _isDarkTheme ? (byte)70 : (byte)65), ContrastColors.EnsureMinimumContrast(ok, bg, 4.5),
            wait, SkiaRenderCache.WithAlpha(wait, _isDarkTheme ? (byte)70 : (byte)65), ContrastColors.EnsureMinimumContrast(wait, bg, 4.5),
            rhAct, ContrastColors.EnsureMinimumContrast(rhAct, bg, 4.5), rhInact, ContrastColors.EnsureMinimumContrast(rhInact, bg, 4.5),
            lhAct, ContrastColors.EnsureMinimumContrast(lhAct, bg, 4.5), lhInact, ContrastColors.EnsureMinimumContrast(lhInact, bg, 4.5));
    }

    private void ResetWrongMarkerCacheLocked()
    {
        _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
        _cachedTotalWrongCount = -1;
    }

    private int FindPointerSlotIndex(int pointerId)
    {
        for (int i = 0; i < _activePointerCount; i++)
        {
            if (_activePointers[i].PointerId == pointerId)
            {
                return i;
            }
        }
        return -1;
    }

    private void UpdatePinchStartLocked()
    {
        if (_activePointerCount == 2)
        {
            _pinchStartDistance = Math.Max(1.0, ComputeDistance(_activePointers[0].LastX, _activePointers[0].LastY, _activePointers[1].LastX, _activePointers[1].LastY));
            _pinchStartZoom = _userZoom;
        }
    }

    private bool TrySetZoomLocked(float candidate)
    {
        float next = Math.Clamp(candidate, MinUserZoom, MaxUserZoom);
        if (Math.Abs(next - _userZoom) <= 0.0005f)
        {
            return false;
        }
        _userZoom = next;
        return true;
    }

    private static double ComputeDistance(double ax, double ay, double bx, double by) => Math.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)));

    private void DrawFrameCore(SKCanvas canvas, float width, float height)
    {
        EnsureResources();
        SyncTypographyAndLanguageLocked();
        EnsureLayout(width, height);
        if (!_scoreBlobsWarmed)
        {
            WarmScorePitchBlobs();
        }

        SKColor bg = _palette.PaperBg;
        _uiPaints!.FillSharp.Color = bg;
        canvas.DrawRect(0f, 0f, width, height, _uiPaints.FillSharp);

        float s = _cachedStaffSpace;
        float scale = _renderScale;
        float scaledHeight = height / scale;
        float rightMarginX = Math.Max(_headerWidth + 40f, (width / scale) - 8f);
        if (_cachedScore is null || _measureLayouts.Length == 0)
        {
            EnsureStaticPictures(s, 0, activeStickyFifths: 0);
            canvas.Save();
            if (Math.Abs(scale - 1f) > 0.0001f)
            {
                canvas.Scale(scale, scale);
            }
            DrawStickyHeaderOverlay(canvas, s, rightMarginX, scaledHeight, bg, activeStickyFifths: 0);
            if (_noSongBlob.Blob is not null)
            {
                _uiPaints.FillAa.Color = _theme.IsHighContrast ? _theme.HighContrastWindowText : _theme.Color(0xFFC5C5C5, 0xFF616161);
                canvas.DrawText(_noSongBlob.Blob, _headerWidth + ((rightMarginX - _headerWidth) * 0.5f) - _noSongBlob.MidX, ((_trebleBottomY + _bassTopY) * 0.5f) - _noSongBlob.MidY, _uiPaints.FillAa);
            }
            canvas.Restore();
            return;
        }

        PracticeRenderSnapshot? snapshot = _engine?.Snapshot;
        double currentMs = snapshot?.CurrentSongMs ?? 0.0;
        int cursorMeasureIdx = FindMeasureIndexAtSongMs(currentMs, ref _lastCursorMeasureIdx);
        float cursorDocX = ComputeDocXAtSongMs(cursorMeasureIdx, currentMs);
        float cameraDocX = ComputeCameraDocXAtSongMs(cursorMeasureIdx, currentMs);

        float viewportW = Math.Max(40f, rightMarginX - _headerWidth);
        float maxScroll = Math.Max(0f, _totalDocWidth - viewportW);
        float scrollX = Math.Clamp(Math.Clamp(cameraDocX - (viewportW * 0.28f), 0f, maxScroll) + _manualScrollOffsetX, 0f, maxScroll);
        float worldOffsetX = _headerWidth - scrollX;

        int firstVisible = FindFirstVisibleMeasure(scrollX);
        int lastVisible = FindLastVisibleMeasure(scrollX + viewportW, firstVisible);
        int totalChunks = (_measureLayouts.Length + MeasuresPerChunk - 1) / MeasuresPerChunk;
        int playheadChunk = (uint)cursorMeasureIdx < (uint)_measureLayouts.Length ? Math.Clamp(cursorMeasureIdx / MeasuresPerChunk, 0, totalChunks - 1) : 0;
        sbyte activeStickyFifths = ResolveActiveStickyKeyFifths(firstVisible, scrollX);
        EnsureStaticPictures(s, playheadChunk, activeStickyFifths);

        canvas.Save();
        if (Math.Abs(scale - 1f) > 0.0001f)
        {
            canvas.Scale(scale, scale);
        }
        canvas.Save();
        canvas.ClipRect(new SKRect(_headerWidth, 0f, rightMarginX, scaledHeight));
        DrawGrandStaffLinesSnapped(canvas, _headerWidth, rightMarginX, s, _trebleTopY);
        if (snapshot is { IsLoopEnabled: true, LoopStartBar: >= 1 })
        {
            DrawLoopHighlight(canvas, snapshot, firstVisible, lastVisible, worldOffsetX, s);
        }
        DrawVisibleMeasures(canvas, snapshot, firstVisible, lastVisible, playheadChunk, worldOffsetX, s);
        if (snapshot is not null)
        {
            DrawWrongNoteMarkers(canvas, snapshot, scrollX, viewportW, worldOffsetX, s);
        }

        float cursorScreenX = worldOffsetX + cursorDocX;
        if (cursorScreenX >= _headerWidth - 2f && cursorScreenX <= rightMarginX + 2f)
        {
            _uiPaints.StrokeSharp.Color = snapshot is { IsWaitingForChord: true } or { IsWaitingForStartKey: true }
                ? _theme.Color(0xEBFCE100, 0xEB9D5D00)
                : _theme.Color(0xE1FF99A4, 0xE1C42B1C);
            _uiPaints.StrokeSharp.StrokeWidth = 2.2f;
            float topY = _trebleTopY - (1.5f * s);
            canvas.DrawLine(cursorScreenX, topY, cursorScreenX, _bassBottomY + (1.5f * s), _uiPaints.StrokeSharp);
            canvas.DrawCircle(cursorScreenX, topY, 3.5f, _uiPaints.StrokeSharp);
        }

        if (snapshot is { MissFlashIntensity: > 0.02f, LastWrongNoteNumber: >= 0 and < 128 })
        {
            DrawFadingWrongGhost(canvas, snapshot, cursorMeasureIdx, cursorScreenX, s);
        }
        canvas.Restore();
        DrawStickyHeaderOverlay(canvas, s, -1f, scaledHeight, bg, activeStickyFifths);
        canvas.Restore();
        if (snapshot is not null)
        {
            DrawStatusPills(canvas, snapshot, width, height);
        }
    }

    private sbyte ResolveActiveStickyKeyFifths(int firstVisible, float scrollX)
    {
        if ((uint)firstVisible >= (uint)_measureLayouts.Length)
        {
            return _cachedScore?.InitialKeyFifths ?? 0;
        }
        MeasureLayout ml = _measureLayouts[firstVisible];
        if (firstVisible == 0 || !ml.ShowKeySignature)
        {
            return ml.KeyFifths;
        }
        float keyPrefixStartX = ml.StartX + (0.7f * _cachedStaffSpace);
        return scrollX >= keyPrefixStartX ? ml.KeyFifths : ml.PreviousKeyFifths;
    }

    private void DrawStickyHeaderOverlay(SKCanvas canvas, float s, float rightMarginX, float scaledHeight, SKColor bg, sbyte activeStickyFifths)
    {
        if (rightMarginX > _headerWidth)
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(_headerWidth, 0f, rightMarginX, scaledHeight));
            DrawGrandStaffLinesSnapped(canvas, _headerWidth, rightMarginX, s, _trebleTopY);
            canvas.Restore();
        }

        _uiPaints!.FillSharp.Color = bg;
        canvas.DrawRect(0f, 0f, _headerWidth, scaledHeight, _uiPaints.FillSharp);
        DrawGrandStaffLinesSnapped(canvas, _systemLineX, _headerWidth, s, _trebleTopY);
        if (_stickyHeaderPicture is not null)
        {
            canvas.Save();
            canvas.Translate(0f, _trebleTopY);
            canvas.DrawPicture(_stickyHeaderPicture);
            canvas.Restore();
        }
        else
        {
            DrawStickyHeaderAt(canvas, s, _trebleTopY, activeStickyFifths);
        }

        _uiPaints.FillSharp.Color = _theme.Color(0xFFF3F3F3, 0xFF111827);
        DrawGrandStaffVerticalBarSnapped(canvas, _systemLineX, _trebleTopY, _bassBottomY, 1.5f, _uiPaints.FillSharp);
    }

    private static void DrawGrandStaffVerticalBarSnapped(SKCanvas canvas, float logicalX, float trebleTopY, float bassBottomY, float logicalStroke, SKPaint fillPaint)
    {
        SKMatrix m = canvas.TotalMatrix;
        int strokePx = SkiaRenderCache.ComputeSnappedStrokePx(MathF.Abs(m.ScaleX), logicalStroke);
        if (m.SkewX == 0f && m.SkewY == 0f && MathF.Abs(m.ScaleY) > 1e-5f)
        {
            int linePxH = SkiaRenderCache.ComputeSnappedStrokePx(MathF.Abs(m.ScaleY), 1f);
            int halfY = linePxH >> 1;
            float devTop = MathF.Round(m.TransY + (trebleTopY * m.ScaleY)) - halfY;
            float devBot = MathF.Round(m.TransY + (bassBottomY * m.ScaleY)) + (linePxH - halfY);
            SkiaRenderCache.DrawSnappedVerticalBar(canvas, logicalX, (devTop - m.TransY) / m.ScaleY, (devBot - m.TransY) / m.ScaleY, strokePx, fillPaint);
            return;
        }
        SkiaRenderCache.DrawSnappedVerticalBar(canvas, logicalX, trebleTopY, bassBottomY, strokePx, fillPaint);
    }

    private void DrawGrandStaffLinesSnapped(SKCanvas canvas, float startX, float endX, float s, float trebleTopY)
    {
        if (endX <= startX)
        {
            return;
        }
        SKColor lineColor = _theme.Color(0xFF525252, 0xFF94A3B8);
        SKMatrix m = canvas.TotalMatrix;
        float bassTopY = trebleTopY + (11.5f * s);
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            int linePxH = SkiaRenderCache.ComputeSnappedStrokePx(MathF.Abs(m.ScaleY), 1f);
            int halfY = linePxH >> 1;
            float devStart = MathF.Round(m.TransX + (startX * m.ScaleX));
            float devW = MathF.Round(m.TransX + (endX * m.ScaleX)) - devStart;
            if (devW <= 0f)
            {
                return;
            }
            _uiPaints!.FillSharp.Color = lineColor;
            canvas.Save();
            canvas.ResetMatrix();
            for (int line = 0; line < 5; line++)
            {
                canvas.DrawRect(devStart, MathF.Round(m.TransY + ((trebleTopY + (line * s)) * m.ScaleY)) - halfY, devW, linePxH, _uiPaints.FillSharp);
                canvas.DrawRect(devStart, MathF.Round(m.TransY + ((bassTopY + (line * s)) * m.ScaleY)) - halfY, devW, linePxH, _uiPaints.FillSharp);
            }
            canvas.Restore();
            return;
        }

        _uiPaints!.StrokeSharp.Color = lineColor;
        _uiPaints.StrokeSharp.StrokeWidth = 1f;
        for (int line = 0; line < 5; line++)
        {
            canvas.DrawLine(startX, trebleTopY + (line * s), endX, trebleTopY + (line * s), _uiPaints.StrokeSharp);
            canvas.DrawLine(startX, bassTopY + (line * s), endX, bassTopY + (line * s), _uiPaints.StrokeSharp);
        }
    }

    private void DrawStickyHeaderAt(SKCanvas canvas, float s, float trebleTopY, sbyte fifths)
    {
        float trebleBottomY = trebleTopY + (4f * s);
        float bassBottomY = trebleTopY + (15.5f * s);
        _uiPaints!.FillAa.Color = _theme.Color(0xFFF3F3F3, 0xFF111827);
        SheetGlyphSet g = _glyphs!;
        if (g.Brace.Blob is not null)
        {
            canvas.Save();
            canvas.Translate(_braceOriginX, bassBottomY);
            canvas.Scale(0.85f, (bassBottomY - trebleTopY) / Math.Max(1f, 4f * s));
            canvas.DrawText(g.Brace.Blob, 0f, 0f, _uiPaints.FillAa);
            canvas.Restore();
        }
        if (g.GClef.Blob is not null)
        {
            canvas.DrawText(g.GClef.Blob, _clefX, trebleBottomY - s, _uiPaints.FillAa);
        }
        if (g.FClef.Blob is not null)
        {
            canvas.DrawText(g.FClef.Blob, _clefX, bassBottomY - (3f * s), _uiPaints.FillAa);
        }
        if (fifths != 0)
        {
            float unused = 0f;
            _ = ProcessKeySigRange(canvas, _keySigStartX, fifths, 0, Math.Min(7, Math.Abs((int)fifths)), false, s, trebleBottomY, bassBottomY, g, _uiPaints.FillAa, ref unused);
        }
    }

    private static float ProcessKeySignaturePlan(
        SKCanvas? canvas, float startX, sbyte prevFifths, sbyte newFifths, float s,
        float trebleBottomY, float bassBottomY, SheetGlyphSet g, SKPaint? fillAa, ref float maxRight)
    {
        KeySignatureRenderPlan plan = ComputeKeySignaturePlan(prevFifths, newFifths);
        float x = startX;
        for (int pass = 0; pass < 2; pass++)
        {
            bool doNaturals = pass == 0 ? plan.NaturalsFirst : !plan.NaturalsFirst;
            x += doNaturals
                ? ProcessKeySigRange(canvas, x, plan.NaturalFifths, plan.NaturalStartIndex, plan.NaturalCount, true, s, trebleBottomY, bassBottomY, g, fillAa, ref maxRight)
                : ProcessKeySigRange(canvas, x, plan.AccidentalFifths, 0, plan.AccidentalCount, false, s, trebleBottomY, bassBottomY, g, fillAa, ref maxRight);
            if (pass == 0 && plan.NaturalCount > 0 && plan.AccidentalCount > 0)
            {
                x += 0.35f * s;
            }
        }
        return x + (0.5f * s);
    }

    private static float ProcessKeySigRange(
        SKCanvas? canvas, float startX, sbyte fifths, int startIndex, int count, bool isCancellation, float s,
        float trebleBottomY, float bassBottomY, SheetGlyphSet g, SKPaint? fillAa, ref float maxRight)
    {
        if (fifths == 0 || count <= 0)
        {
            return 0f;
        }
        SkiaRenderCache.CachedTextBlob blob = isCancellation ? g.Natural : fifths > 0 ? g.Sharp : g.Flat;
        int drawn = blob.Blob is null ? 0 : Math.Max(0, Math.Min(7, startIndex + count) - startIndex);
        if (drawn == 0)
        {
            return 0f;
        }
        float stepX = Math.Max(blob.AdvanceX + (0.15f * s), 1.05f * s);
        maxRight = Math.Max(maxRight, startX + ((drawn - 1) * stepX) + Math.Max(blob.Bounds.Right, blob.Width));
        if (canvas is not null && fillAa is not null)
        {
            int[] tSteps = fifths > 0 ? TrebleSharpSteps : TrebleFlatSteps;
            int[] bSteps = fifths > 0 ? BassSharpSteps : BassFlatSteps;
            for (int i = 0; i < drawn; i++)
            {
                int idx = startIndex + i;
                float x = startX + (i * stepX);
                canvas.DrawText(blob.Blob, x, trebleBottomY - (tSteps[idx] * 0.5f * s), fillAa);
                canvas.DrawText(blob.Blob, x, bassBottomY - (bSteps[idx] * 0.5f * s), fillAa);
            }
        }
        return drawn * stepX;
    }

    private void DrawLoopHighlight(SKCanvas canvas, PracticeRenderSnapshot snapshot, int firstVisible, int lastVisible, float worldOffsetX, float s)
    {
        float topY = _trebleTopY - (1.5f * s);
        float botY = _bassBottomY + (1.5f * s);
        _uiPaints!.FillSharp.Color = _theme.Color(0x266CCB5F, 0x1C0F7B0F);
        _uiPaints.StrokeSharp.Color = _theme.Color(0xD26CCB5F, 0xD20F7B0F);
        _uiPaints.StrokeSharp.StrokeWidth = 2f;
        for (int m = firstVisible; m <= lastVisible; m++)
        {
            MeasureLayout ml = _measureLayouts[m];
            if (ml.BarNumber < snapshot.LoopStartBar || ml.BarNumber > snapshot.LoopEndBar)
            {
                continue;
            }
            float x1 = worldOffsetX + ml.StartX;
            float x2 = worldOffsetX + ml.EndX;
            canvas.DrawRect(x1, topY, x2 - x1, botY - topY, _uiPaints.FillSharp);
            if (ml.BarNumber == snapshot.LoopStartBar)
            {
                canvas.DrawLine(x1, topY, x1, botY, _uiPaints.StrokeSharp);
            }
            if (ml.BarNumber == snapshot.LoopEndBar)
            {
                canvas.DrawLine(x2, topY, x2, botY, _uiPaints.StrokeSharp);
            }
        }
    }

    private void DrawVisibleMeasures(SKCanvas canvas, PracticeRenderSnapshot? snapshot, int firstVisible, int lastVisible, int playheadChunk, float worldOffsetX, float s)
    {
        SKColor inkColor = _theme.Color(0xFFE2E8F0, 0xFF0F172A);
        ChunkCacheState? chunkCache = _chunkCache;
        if (chunkCache is not null && chunkCache.Pictures.Length > 0 && _currentLayoutSnapshot is not null)
        {
            canvas.Save();
            canvas.Translate(worldOffsetX, _trebleTopY);
            int firstChunk = Math.Clamp(firstVisible / MeasuresPerChunk, 0, chunkCache.Pictures.Length - 1);
            int lastChunk = Math.Clamp(lastVisible / MeasuresPerChunk, firstChunk, chunkCache.Pictures.Length - 1);
            for (int c = firstChunk; c <= lastChunk; c++)
            {
                Volatile.Write(ref chunkCache.LastAccess[c], Interlocked.Increment(ref chunkCache.AccessSequence));
                SKPicture? chunkPic = Volatile.Read(ref chunkCache.Pictures[c]);
                if (chunkPic is null)
                {
                    int mStart = c * MeasuresPerChunk;
                    int mEnd = Math.Min(_measureLayouts.Length - 1, mStart + MeasuresPerChunk - 1);
                    if (Interlocked.CompareExchange(ref chunkCache.ClaimStates[c], 1, 0) == 0)
                    {
                        chunkPic = RecordAndStoreChunk(chunkCache, c, mStart, mEnd, _uiPaints!, firstChunk, lastChunk, playheadChunk, fromWorker: false, _uiFallbackRecorder);
                    }
                    else if ((chunkPic = Volatile.Read(ref chunkCache.Pictures[c])) is null)
                    {
                        RecordMeasureRangeCore(canvas, chunkCache.Layout, chunkCache.Glyphs, _uiPaints!, mStart, mEnd, _theme);
                    }
                }
                if (chunkPic is not null)
                {
                    canvas.DrawPicture(chunkPic);
                }
            }
            canvas.Restore();
            if (chunkCache.Pictures.Length > MaxRetainedChunks)
            {
                TryScheduleRollingPrefetch(chunkCache, firstChunk, lastChunk, playheadChunk);
            }
        }
        else if (_currentLayoutSnapshot is not null && _glyphs is not null)
        {
            canvas.Save();
            canvas.Translate(worldOffsetX, _trebleTopY);
            RecordMeasureRangeCore(canvas, _currentLayoutSnapshot, _glyphs, _uiPaints!, firstVisible, lastVisible, _theme);
            canvas.Restore();
        }

        if (_currentLayoutSnapshot is not null && _measureLayouts.Length > 0)
        {
            _uiPaints!.FillSharp.Color = _theme.Color(0xFF64748B, 0xFF475569);
            for (int m = firstVisible; m <= lastVisible; m++)
            {
                DrawGrandStaffVerticalBarSnapped(canvas, worldOffsetX + _measureLayouts[m].EndX, _trebleTopY, _bassBottomY, m == _measureLayouts.Length - 1 ? 2.2f : 1.2f, _uiPaints.FillSharp);
            }
        }

        ReadOnlySpan<SongNote> songNotes = _engine?.CurrentSong is { } currentSong ? currentSong.NotesSpan : default;
        ReadOnlySpan<NoteGrade> grades = snapshot is not null ? snapshot.NoteGrades : default;
        ReadOnlySpan<bool> waitTargets = snapshot is not null ? snapshot.WaitTargetKeys : default;
        ReadOnlySpan<bool> waitSatisfied = snapshot is not null ? snapshot.WaitSatisfiedKeys : default;
        PracticeHand activeHand = snapshot?.Hand ?? PracticeHand.Both;
        bool isGraded = snapshot is { Mode: not PracticeMode.Listen };
        bool isWaiting = snapshot is { IsWaitingForChord: true } or { IsWaitingForStartKey: true };
        bool hasGlyphColor = false;
        double waitTimeMs = snapshot is { IsWaitingForStartKey: true } ? snapshot.WaitStartKeyTimeMs : (snapshot?.WaitChordTimeMs ?? 0.0);
        SKColor lastGlyphColor = default;

        int dynFirst = Math.Max(0, firstVisible - 1);
        int dynLast = Math.Min(_measureLayouts.Length - 1, lastVisible + 1);
        for (int m = dynFirst; m <= dynLast; m++)
        {
            MeasureLayout ml = _measureLayouts[m];
            DrawDynamicStaffEvents(canvas, ml.TrebleEventStart, ml.TrebleEventCount, worldOffsetX, _trebleTopY, s, inkColor, songNotes, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaiting, waitTimeMs, ref lastGlyphColor, ref hasGlyphColor);
            DrawDynamicStaffEvents(canvas, ml.BassEventStart, ml.BassEventCount, worldOffsetX, _trebleTopY, s, inkColor, songNotes, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaiting, waitTimeMs, ref lastGlyphColor, ref hasGlyphColor);
        }
    }

    private static SKPicture? RecordAndStoreChunk(ChunkCacheState state, int chunkIndex, int mStart, int mEnd, SkiaRenderCache.SkiaPaintBundle paints, int firstVisibleChunk, int lastVisibleChunk, int playheadChunk, bool fromWorker, SKPictureRecorder? sharedRecorder = null)
    {
        SKPicture? recorded = null;
        SKPicture? result = null;
        bool stored = false;
        bool claimResolved = false;
        try
        {
            if (sharedRecorder is not null)
            {
                recorded = RecordChunkPicture(sharedRecorder, state.Layout, state.Glyphs, paints, mStart, mEnd, state.Theme);
            }
            else
            {
                using var rec = new SKPictureRecorder();
                recorded = RecordChunkPicture(rec, state.Layout, state.Glyphs, paints, mStart, mEnd, state.Theme);
            }
            lock (state.Sync)
            {
                bool reject = state.Disposed || state.Pictures[chunkIndex] is not null || (fromWorker && (state.Cts.IsCancellationRequested || state.ResidentCount >= MaxRetainedChunks));
                if (reject)
                {
                    result = state.Disposed ? null : state.Pictures[chunkIndex];
                    if (state.Pictures[chunkIndex] is null)
                    {
                        Volatile.Write(ref state.ClaimStates[chunkIndex], 0);
                    }
                }
                else
                {
                    Volatile.Write(ref state.Pictures[chunkIndex], recorded);
                    Volatile.Write(ref state.ClaimStates[chunkIndex], 2);
                    state.ResidentCount++;
                    if (!fromWorker)
                    {
                        EvictDistantChunksLocked(state, firstVisibleChunk, lastVisibleChunk, playheadChunk);
                    }
                    result = recorded;
                    stored = true;
                }
                claimResolved = true;
            }
        }
        finally
        {
            if (!stored)
            {
                recorded?.Dispose();
            }
            if (!claimResolved)
            {
                lock (state.Sync)
                {
                    if (state.Pictures[chunkIndex] is null)
                    {
                        Volatile.Write(ref state.ClaimStates[chunkIndex], 0);
                    }
                }
            }
        }
        return result;
    }

    private void EnsureStaticPictures(float s, int startChunkHint, sbyte activeStickyFifths)
    {
        if (_stickyHeaderPicture is null
            || _headerPictureLayoutVersion != _layoutVersion
            || !ReferenceEquals(_headerPictureTheme, _theme)
            || _headerPictureKeyFifths != activeStickyFifths)
        {
            SkiaRenderCache.DisposeAndNull(ref _stickyHeaderPicture);
            _headerPictureLayoutVersion = _layoutVersion;
            _headerPictureTheme = _theme;
            _headerPictureKeyFifths = activeStickyFifths;
            using var headerRec = new SKPictureRecorder();
            DrawStickyHeaderAt(headerRec.BeginRecording(new SKRect(0f, -3f * s, _headerWidth + 4f, 18.5f * s)), s, 0f, activeStickyFifths);
            _stickyHeaderPicture = headerRec.EndRecording();
        }

        if (_measureLayouts.Length > 0 && _currentLayoutSnapshot is not null && _glyphs is not null
            && (_chunkCache is null || _chunkCache.Layout.LayoutVersion != _layoutVersion || !ReferenceEquals(_chunkCache.Theme, _theme)))
        {
            _chunkCache?.DisposeAll();
            int chunkCount = (_measureLayouts.Length + MeasuresPerChunk - 1) / MeasuresPerChunk;
            _chunkCache = new ChunkCacheState(_currentLayoutSnapshot, _glyphs, _theme, chunkCount);
            _chunkCacheRebuildCount++;
            if (chunkCount > 4 && _chunkCache.TryMarkWorkersStarted())
            {
                StartBackgroundChunkWorkers(_chunkCache, startChunkHint);
            }
        }
    }

    private static void TryScheduleRollingPrefetch(ChunkCacheState state, int firstVisibleChunk, int lastVisibleChunk, int playheadChunk)
    {
        if (Volatile.Read(ref state.Disposed) || Volatile.Read(ref state.ActiveWorkers) > 0)
        {
            return;
        }
        int totalChunks = state.Pictures.Length;
        int lookaheadStart = Math.Min(totalChunks, Math.Max(lastVisibleChunk + 1, playheadChunk + 1));
        int probeEnd = Math.Min(totalChunks - 1, lookaheadStart + RollingPrefetchTriggerChunks - 1);
        bool needsPrefetch = false;
        for (int c = lookaheadStart; c <= probeEnd; c++)
        {
            if (Volatile.Read(ref state.Pictures[c]) is null)
            {
                needsPrefetch = true;
                break;
            }
        }
        if (!needsPrefetch || Interlocked.CompareExchange(ref state.RollingPrefetchRunning, 1, 0) != 0)
        {
            return;
        }

        int batchEnd = Math.Min(totalChunks - 1, lookaheadStart + RollingPrefetchAheadChunks - 1);
        StartRollingPrefetchWorker(state, firstVisibleChunk, lastVisibleChunk, playheadChunk, lookaheadStart, batchEnd);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartRollingPrefetchWorker(ChunkCacheState state, int firstVisibleChunk, int lastVisibleChunk, int playheadChunk, int lookaheadStart, int batchEnd)
    {
        state.BeginWorker();
        _ = Task.Run(() =>
        {
            try
            {
                CancellationToken ct = state.Cts.Token;
                if (ct.IsCancellationRequested || Volatile.Read(ref state.Disposed))
                {
                    return;
                }
                using var paints = new SkiaRenderCache.SkiaPaintBundle();
                using var rec = new SKPictureRecorder();
                int mCount = state.Layout.Measures.Length;
                for (int c = lookaheadStart; c <= batchEnd; c++)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref state.Disposed))
                    {
                        break;
                    }
                    if (Volatile.Read(ref state.Pictures[c]) is not null || Volatile.Read(ref state.ClaimStates[c]) != 0)
                    {
                        continue;
                    }
                    int mStart = c * MeasuresPerChunk;
                    int mEnd = Math.Min(mCount - 1, mStart + MeasuresPerChunk - 1);
                    SKPicture recorded = RecordChunkPicture(rec, state.Layout, state.Glyphs, paints, mStart, mEnd, state.Theme);
                    bool stored = false;
                    try
                    {
                        lock (state.Sync)
                        {
                            if (!state.Disposed && !state.Cts.IsCancellationRequested && state.Pictures[c] is null)
                            {
                                if (state.ResidentCount >= MaxRetainedChunks)
                                {
                                    int evictIdx = FindFurthestEvictableChunkLocked(state, firstVisibleChunk, Math.Max(lastVisibleChunk, batchEnd), playheadChunk);
                                    if (evictIdx >= 0)
                                    {
                                        // Swap in-place so ResidentCount stays constant and <= MaxRetainedChunks at every instant.
                                        state.Pictures[evictIdx]?.Dispose();
                                        state.Pictures[evictIdx] = null;
                                        Volatile.Write(ref state.ClaimStates[evictIdx], 0);
                                        Volatile.Write(ref state.Pictures[c], recorded);
                                        Volatile.Write(ref state.ClaimStates[c], 2);
                                        Volatile.Write(ref state.LastAccess[c], Interlocked.Increment(ref state.AccessSequence));
                                        stored = true;
                                    }
                                }
                                else
                                {
                                    Volatile.Write(ref state.Pictures[c], recorded);
                                    Volatile.Write(ref state.ClaimStates[c], 2);
                                    Volatile.Write(ref state.LastAccess[c], Interlocked.Increment(ref state.AccessSequence));
                                    state.ResidentCount++;
                                    stored = true;
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (!stored)
                        {
                            recorded.Dispose();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref s_loggedWorkerFailures) <= MaxLoggedWorkerFailures)
                {
                    AppLog.Warn("SheetMusic", "Background rolling chunk prefetch failed.", ex);
                }
            }
            finally
            {
                Volatile.Write(ref state.RollingPrefetchRunning, 0);
                state.EndWorker();
            }
        });
    }

    private static int FindFurthestEvictableChunkLocked(ChunkCacheState state, int guardLoChunk, int guardHiChunk, int playheadChunk)
    {
        int bestIdx = -1;
        int bestDist = -1;
        long oldestStamp = long.MaxValue;
        int guardLo = guardLoChunk - 2;
        int guardHi = guardHiChunk + 2;
        for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
        {
            int skipLo = pass == 0 ? guardLo : guardLoChunk;
            int skipHi = pass == 0 ? guardHi : guardHiChunk;
            for (int i = 0; i < state.Pictures.Length; i++)
            {
                if ((i >= skipLo && i <= skipHi) || state.Pictures[i] is null)
                {
                    continue;
                }
                int dist = Math.Abs(i - playheadChunk);
                long stamp = Volatile.Read(ref state.LastAccess[i]);
                if (dist > bestDist || (dist == bestDist && stamp < oldestStamp))
                {
                    bestDist = dist;
                    oldestStamp = stamp;
                    bestIdx = i;
                }
            }
        }
        return bestIdx;
    }

    private static SKPicture RecordChunkPicture(SKPictureRecorder rec, ScoreLayoutSnapshot layout, SheetGlyphSet glyphs, SkiaRenderCache.SkiaPaintBundle paints, int mStart, int mEnd, CanvasTheme theme)
    {
        float s = layout.StaffSpace;
        float padY = Math.Max(220f, 24f * s);
        SKCanvas recCanvas = rec.BeginRecording(new SKRect(layout.Measures[mStart].StartX - 64f, -padY, layout.Measures[mEnd].EndX + 64f, (15.5f * s) + padY));
        RecordMeasureRangeCore(recCanvas, layout, glyphs, paints, mStart, mEnd, theme);
        return rec.EndRecording();
    }

    private static void EvictDistantChunksLocked(ChunkCacheState state, int firstVisibleChunk, int lastVisibleChunk, int playheadChunk)
    {
        if (state.Pictures.Length <= MaxRetainedChunks || state.ResidentCount <= MaxRetainedChunks)
        {
            return;
        }
        int guardLo = firstVisibleChunk - 2;
        int guardHi = lastVisibleChunk + 2;
        while (state.ResidentCount > MaxRetainedChunks)
        {
            int bestIdx = -1;
            int bestDist = -1;
            long oldestStamp = long.MaxValue;
            for (int pass = 0; pass < 2 && bestIdx < 0; pass++)
            {
                int skipLo = pass == 0 ? guardLo : firstVisibleChunk;
                int skipHi = pass == 0 ? guardHi : lastVisibleChunk;
                for (int i = 0; i < state.Pictures.Length; i++)
                {
                    if ((i >= skipLo && i <= skipHi) || state.Pictures[i] is null)
                    {
                        continue;
                    }
                    int dist = Math.Abs(i - playheadChunk);
                    long stamp = Volatile.Read(ref state.LastAccess[i]);
                    if (dist > bestDist || (dist == bestDist && stamp < oldestStamp))
                    {
                        bestDist = dist;
                        oldestStamp = stamp;
                        bestIdx = i;
                    }
                }
            }
            if (bestIdx < 0)
            {
                break;
            }
            state.Pictures[bestIdx]?.Dispose();
            state.Pictures[bestIdx] = null;
            Volatile.Write(ref state.ClaimStates[bestIdx], 0);
            state.ResidentCount--;
        }
    }

    private static void StartBackgroundChunkWorkers(ChunkCacheState state, int startChunkHint)
    {
        int chunkCount = state.Pictures.Length;
        int workerCount = Math.Clamp(Environment.ProcessorCount, 1, 2);
        int normalizedStart = chunkCount > 0 ? ((startChunkHint % chunkCount) + chunkCount) % chunkCount : 0;
        int maxSteps = Math.Min(chunkCount, MaxRetainedChunks);
        for (int w = 0; w < workerCount; w++)
        {
            int workerIndex = w;
            state.BeginWorker();
            _ = Task.Run(() =>
            {
                try
                {
                    CancellationToken ct = state.Cts.Token;
                    if (ct.IsCancellationRequested || Volatile.Read(ref state.Disposed))
                    {
                        return;
                    }
                    using var paints = new SkiaRenderCache.SkiaPaintBundle();
                    using var rec = new SKPictureRecorder();
                    int mCount = state.Layout.Measures.Length;
                    for (int step = 0; step < maxSteps; step++)
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref state.Disposed) || Volatile.Read(ref state.ResidentCount) >= MaxRetainedChunks)
                        {
                            break;
                        }
                        int c = (normalizedStart + step + workerIndex) % chunkCount;
                        if (Interlocked.CompareExchange(ref state.ClaimStates[c], 1, 0) != 0)
                        {
                            continue;
                        }
                        int mStart = c * MeasuresPerChunk;
                        _ = RecordAndStoreChunk(state, c, mStart, Math.Min(mCount - 1, mStart + MeasuresPerChunk - 1), paints, 0, 0, 0, fromWorker: true, rec);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    if (Interlocked.Increment(ref s_loggedWorkerFailures) <= MaxLoggedWorkerFailures)
                    {
                        AppLog.Warn("SheetMusic", "Background notation chunk recording failed.", ex);
                    }
                }
                finally
                {
                    state.EndWorker();
                }
            });
        }
    }

    private static void RecordMeasureRangeCore(SKCanvas canvas, ScoreLayoutSnapshot layout, SheetGlyphSet g, SkiaRenderCache.SkiaPaintBundle paints, int mStart, int mEnd, CanvasTheme theme)
    {
        float s = layout.StaffSpace;
        float relTrebleBottomY = 4f * s;
        float relBassBottomY = 15.5f * s;
        SKColor inkColor = theme.Color(0xFFE2E8F0, 0xFF0F172A);
        SKColor barNumColor = theme.Color(0xFF94A3B8, 0xFF64748B);
        SKColor restColor = theme.Color(0xFF94A3B8, 0xFF475569);
        SKColor lineColor = theme.Color(0xFF64748B, 0xFF475569);

        for (int m = mStart; m <= mEnd; m++)
        {
            MeasureLayout ml = layout.Measures[m];
            paints.FillAa.Color = barNumColor;
            SkiaRenderCache.DrawIntDigits(canvas, ml.BarNumber, ml.StartX + 4f, -0.9f * s, g.BarNumDigits, paints.FillAa);

            float cursorX = ml.StartX + (0.7f * s);
            if (m > 0 && ml.ShowKeySignature)
            {
                paints.FillAa.Color = inkColor;
                float unused = 0f;
                cursorX = ProcessKeySignaturePlan(canvas, cursorX, ml.PreviousKeyFifths, ml.KeyFifths, s, relTrebleBottomY, relBassBottomY, g, paints.FillAa, ref unused);
            }
            if (ml.ShowTimeSignature)
            {
                paints.FillAa.Color = inkColor;
                for (int staff = 0; staff < 2; staff++)
                {
                    float bottomY = staff == 0 ? relTrebleBottomY : relBassBottomY;
                    DrawTimeSigNumber(canvas, cursorX, bottomY - (3f * s), ml.Numerator, s, g.TimeSigDigits, paints.FillAa);
                    DrawTimeSigNumber(canvas, cursorX, bottomY - s, ml.Denominator, s, g.TimeSigDigits, paints.FillAa);
                }
            }

            RecordStaffStaticElementsCore(canvas, layout, g, paints, ml.TrebleEventStart, ml.TrebleEventCount, ml.TrebleBeamStart, ml.TrebleBeamCount, relTrebleBottomY, relBassBottomY, inkColor, restColor, lineColor);
            RecordStaffStaticElementsCore(canvas, layout, g, paints, ml.BassEventStart, ml.BassEventCount, ml.BassBeamStart, ml.BassBeamCount, relTrebleBottomY, relBassBottomY, inkColor, restColor, lineColor);
        }
    }

    private static void RecordStaffStaticElementsCore(SKCanvas canvas, ScoreLayoutSnapshot layout, SheetGlyphSet g, SkiaRenderCache.SkiaPaintBundle paints, int evtStart, int evtCount, int beamStart, int beamCount, float relTrebleBottomY, float relBassBottomY, SKColor inkColor, SKColor restColor, SKColor ledgerColor)
    {
        float s = layout.StaffSpace;
        RenderEvent[] events = layout.Events;
        RenderNote[] notes = layout.Notes;
        RenderBeam[] beams = layout.Beams;
        paints.StrokeAa.Color = inkColor;
        paints.StrokeAa.StrokeCap = SKStrokeCap.Butt;
        paints.StrokeAa.StrokeWidth = Math.Max(2.2f, 0.45f * s);

        static bool HasSubBeam(NoteDurationKind kind, int level) =>
            kind == NoteDurationKind.ThirtySecond || (level == 2 && kind == NoteDurationKind.Sixteenth);

        for (int b = 0; b < beamCount; b++)
        {
            RenderBeam beam = beams[beamStart + b];
            float dir = beam.StemDirection == StemDirection.Up ? 1f : -1f;
            float beamSpacing = Math.Max(3.2f, 0.72f * s);
            canvas.DrawLine(beam.StartX, beam.StartY, beam.EndX, beam.EndY, paints.StrokeAa);
            for (int level = 2; level <= beam.MaxBeamCount; level++)
            {
                float offsetY = dir * (level - 1) * beamSpacing;
                for (int e = beam.FirstEventIndex; e <= beam.LastEventIndex; e++)
                {
                    if (!HasSubBeam(events[e].DurationKind, level))
                    {
                        continue;
                    }
                    float sx = events[e].StemX;
                    if (e + 1 <= beam.LastEventIndex && HasSubBeam(events[e + 1].DurationKind, level))
                    {
                        float nx = events[e + 1].StemX;
                        canvas.DrawLine(sx, InterpolateBeamY(beam, sx) + offsetY, nx, InterpolateBeamY(beam, nx) + offsetY, paints.StrokeAa);
                    }
                    else if (e == beam.FirstEventIndex || !HasSubBeam(events[e - 1].DurationKind, level))
                    {
                        float stubX = sx + ((e == beam.LastEventIndex ? -1f : 1f) * Math.Max(5f, 1.1f * s));
                        canvas.DrawLine(sx, InterpolateBeamY(beam, sx) + offsetY, stubX, InterpolateBeamY(beam, stubX) + offsetY, paints.StrokeAa);
                    }
                }
            }
        }

        for (int i = 0; i < evtCount; i++)
        {
            RenderEvent ev = events[evtStart + i];
            float cx = ev.CenterX;
            float staffBottomY = ev.Staff == StaffKind.Treble ? relTrebleBottomY : relBassBottomY;
            if (ev.IsRest)
            {
                SkiaRenderCache.CachedTextBlob restBlob = g.Rests[Math.Clamp(BitOperations.TrailingZeroCount((uint)ev.DurationKind), 0, 5)];
                if (restBlob.Blob is not null)
                {
                    float rx = cx - (restBlob.Width * 0.5f);
                    paints.FillAa.Color = restColor;
                    canvas.DrawText(restBlob.Blob, rx, staffBottomY - ((ev.DurationKind == NoteDurationKind.Whole ? 3f : 2f) * s), paints.FillAa);
                    if (ev.IsDotted && g.Dot.Blob is not null)
                    {
                        canvas.DrawText(g.Dot.Blob, rx + restBlob.Width + (0.35f * s), staffBottomY - (2.5f * s), paints.FillAa);
                    }
                }
                continue;
            }

            float headW = g.GetNoteheadBlob(ev.DurationKind).Width;
            if (ev.MinStaffStep <= -2 || ev.MaxStaffStep >= 10)
            {
                float ledgerHalfW = Math.Max(headW * 0.72f, 0.9f * s);
                float ledgerPad = Math.Max(headW * 0.22f, 0.25f * s);
                float belowL = cx - ledgerHalfW;
                float belowR = cx + ledgerHalfW;
                float aboveL = belowL;
                float aboveR = belowR;
                for (int n = 0; n < ev.NoteCount; n++)
                {
                    RenderNote rn = notes[ev.NoteStart + n];
                    if (!rn.NeedsSecondDisplacement)
                    {
                        continue;
                    }
                    if (rn.StaffStep <= -2)
                    {
                        belowL = Math.Min(belowL, rn.HeadX - ledgerPad);
                        belowR = Math.Max(belowR, rn.HeadX + headW + ledgerPad);
                    }
                    if (rn.StaffStep >= 10)
                    {
                        aboveL = Math.Min(aboveL, rn.HeadX - ledgerPad);
                        aboveR = Math.Max(aboveR, rn.HeadX + headW + ledgerPad);
                    }
                }
                paints.StrokeSharp.Color = ledgerColor;
                paints.StrokeSharp.StrokeWidth = 1.15f;
                if (ev.MinStaffStep <= -2)
                {
                    DrawLedgerSpan(canvas, belowL, belowR, staffBottomY, s, -2, ev.MinStaffStep, -2, paints.StrokeSharp);
                }
                if (ev.MaxStaffStep >= 10)
                {
                    DrawLedgerSpan(canvas, aboveL, aboveR, staffBottomY, s, 10, ev.MaxStaffStep, 2, paints.StrokeSharp);
                }
            }

            if (ev.DurationKind != NoteDurationKind.Whole)
            {
                paints.StrokeAa.Color = inkColor;
                paints.StrokeAa.StrokeWidth = 1.25f;
                canvas.DrawLine(ev.StemX, ev.StemStartY, ev.StemX, ev.StemEndY, paints.StrokeAa);
                if (ev.BeamGroupId < 0 && ev.DurationKind is NoteDurationKind.Eighth or NoteDurationKind.Sixteenth or NoteDurationKind.ThirtySecond)
                {
                    int flagIdx = ((BitOperations.TrailingZeroCount((uint)ev.DurationKind) - 3) * 2) + (ev.StemDirection == StemDirection.Down ? 1 : 0);
                    if (g.Flags[flagIdx].Blob is not null)
                    {
                        paints.FillAa.Color = inkColor;
                        canvas.DrawText(g.Flags[flagIdx].Blob, ev.StemX, ev.StemEndY, paints.FillAa);
                    }
                }
            }
        }
    }

    private static void DrawLedgerSpan(SKCanvas canvas, float leftX, float rightX, float staffBottomY, float s, int stepStart, int stepEnd, int stepDelta, SKPaint paint)
    {
        for (int step = stepStart; stepDelta < 0 ? step >= stepEnd : step <= stepEnd; step += stepDelta)
        {
            float ly = staffBottomY - (step * 0.5f * s);
            canvas.DrawLine(leftX, ly, rightX, ly, paint);
        }
    }

    private static void DrawTimeSigNumber(SKCanvas canvas, float x, float y, int value, float s, SkiaRenderCache.CachedTextBlob[] digits, SKPaint fillAa)
    {
        int clamped = Math.Clamp(value, 0, 99);
        if (clamped >= 10)
        {
            SkiaRenderCache.CachedTextBlob b1 = digits[clamped / 10];
            SkiaRenderCache.CachedTextBlob b2 = digits[clamped % 10];
            if (b1.Blob is not null)
            {
                canvas.DrawText(b1.Blob, x, y, fillAa);
            }
            if (b2.Blob is not null)
            {
                canvas.DrawText(b2.Blob, x + Math.Max(b1.AdvanceX, 1.3f * s), y, fillAa);
            }
        }
        else if (digits[clamped].Blob is not null)
        {
            canvas.DrawText(digits[clamped].Blob, x + (0.35f * s), y, fillAa);
        }
    }

    private static bool IsNoteheadInActiveWaitChord(
        in RenderNote rn,
        in RenderEvent ev,
        ReadOnlySpan<SongNote> songNotes,
        bool isWaiting,
        PracticeHand activeHand,
        double waitTimeMs)
    {
        if (!isWaiting || rn.IsTiedFromPrevious || !HandSplitter.IsHandActive(rn.Hand, activeHand))
        {
            return false;
        }
        if ((uint)rn.SongNoteIndex < (uint)songNotes.Length)
        {
            double rawOnsetMs = songNotes[rn.SongNoteIndex].StartTimeMs;
            return rawOnsetMs >= waitTimeMs - 1.0 && rawOnsetMs <= waitTimeMs + PracticeEngine.WaitChordToleranceMs + 1.0;
        }
        return Math.Abs(ev.StartTimeMs - waitTimeMs) <= 25.0;
    }

    private void DrawDynamicStaffEvents(SKCanvas canvas, int evtStart, int evtCount, float worldOffsetX, float staffOffsetY, float s, SKColor inkColor, ReadOnlySpan<SongNote> songNotes, ReadOnlySpan<NoteGrade> grades, ReadOnlySpan<bool> waitTargets, ReadOnlySpan<bool> waitSatisfied, PracticeHand activeHand, bool isGraded, bool isWaiting, double waitTimeMs, ref SKColor lastGlyphColor, ref bool hasGlyphColor)
    {
        SheetGlyphSet g = _glyphs!;
        for (int i = 0; i < evtCount; i++)
        {
            RenderEvent ev = _renderEvents[evtStart + i];
            if (ev.IsRest)
            {
                continue;
            }
            float cx = worldOffsetX + ev.CenterX;
            SkiaRenderCache.CachedTextBlob headBlob = g.GetNoteheadBlob(ev.DurationKind);
            float headW = headBlob.Width;
            bool anyFingering = false;

            for (int n = 0; n < ev.NoteCount; n++)
            {
                RenderNote rn = _renderNotes[ev.NoteStart + n];
                float hx = worldOffsetX + rn.HeadX;
                float hy = staffOffsetY + rn.HeadY;
                NoteGrade grade = (uint)rn.SongNoteIndex < (uint)grades.Length ? grades[rn.SongNoteIndex] : NoteGrade.Pending;
                bool isWaitNote = IsNoteheadInActiveWaitChord(rn, ev, songNotes, isWaiting, activeHand, waitTimeMs);
                bool isWaitTarget = isWaitNote && (uint)rn.MidiNoteNumber < (uint)waitTargets.Length && waitTargets[rn.MidiNoteNumber];
                bool isWaitSat = isWaitNote && (uint)rn.MidiNoteNumber < (uint)waitSatisfied.Length && waitSatisfied[rn.MidiNoteNumber];

                SKColor noteColor = ResolveNoteheadColors(rn.Hand, grade, HandSplitter.IsHandActive(rn.Hand, activeHand), isGraded, isWaitTarget, isWaitSat, out NoteheadHalo halo, out SKColor haloColor, out SKColor textColor);
                anyFingering |= _showFingerings && rn.Fingering is >= 1 and <= 5;
                if (halo != NoteheadHalo.None)
                {
                    DrawNoteheadHalo(canvas, halo, hx + (headW * 0.5f), hy, Math.Max(headW * 0.72f, 0.85f * s), s, haloColor, noteColor);
                    hasGlyphColor = false;
                }
                SetGlyphColor(noteColor, ref lastGlyphColor, ref hasGlyphColor);

                if (rn.Accidental != AccidentalKind.None)
                {
                    SkiaRenderCache.CachedTextBlob accBlob = rn.Accidental == AccidentalKind.Sharp ? g.Sharp : rn.Accidental == AccidentalKind.Flat ? g.Flat : g.Natural;
                    if (accBlob.Blob is not null)
                    {
                        canvas.DrawText(accBlob.Blob, worldOffsetX + rn.AccidentalX, hy, _uiPaints!.FillAa);
                    }
                }
                if (headBlob.Blob is not null)
                {
                    canvas.DrawText(headBlob.Blob, hx, hy, _uiPaints!.FillAa);
                }
                if (ev.IsDotted && g.Dot.Blob is not null)
                {
                    float dotY = (rn.StaffStep & 1) == 0
                        ? (n + 1 < ev.NoteCount && _renderNotes[ev.NoteStart + n + 1].StaffStep == rn.StaffStep + 1
                            ? hy + (0.5f * s)
                            : hy - (0.5f * s))
                        : hy;
                    canvas.DrawText(g.Dot.Blob, worldOffsetX + ev.DotX, dotY, _uiPaints!.FillAa);
                }
                if (_showNoteNames && (uint)rn.MidiNoteNumber < 128u)
                {
                    SkiaRenderCache.CachedTextBlob nameBlob = GetOrCreatePitchBlob(rn.UseFlatSpelling ? _flatNoteNameBlobs : _noteNameBlobs, rn.MidiNoteNumber, _noteNameFont, wrongPrefix: false, useFlat: rn.UseFlatSpelling);
                    if (nameBlob.Blob is not null)
                    {
                        SetGlyphColor(textColor, ref lastGlyphColor, ref hasGlyphColor);
                        canvas.DrawText(nameBlob.Blob, worldOffsetX + rn.LabelX, hy - nameBlob.MidY, _uiPaints!.FillAa);
                    }
                }
            }

            if (_showFingerings && anyFingering && ev.NoteCount > 0)
            {
                DrawEventFingerings(canvas, ev, worldOffsetX, staffOffsetY, s, songNotes, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaiting, waitTimeMs, ref lastGlyphColor, ref hasGlyphColor);
            }
            if (ev.IsTiedToNext)
            {
                float arcDir = ev.StemDirection == StemDirection.Up ? 1f : -1f;
                float arcHeight = 1.15f * s;
                float startAngle = arcDir > 0f ? 0f : 180f;
                _uiPaints!.StrokeAa.Color = inkColor;
                _uiPaints.StrokeAa.StrokeCap = SKStrokeCap.Round;
                _uiPaints.StrokeAa.StrokeWidth = 1.35f;
                for (int n = 0; n < ev.NoteCount; n++)
                {
                    RenderNote rn = _renderNotes[ev.NoteStart + n];
                    if (rn.IsTiedToNext)
                    {
                        int targetEvtIdx = rn.TieTargetEventIndex >= 0 ? rn.TieTargetEventIndex : ev.TieTargetEventIndex;
                        float targetX = targetEvtIdx >= 0 ? worldOffsetX + _renderEvents[targetEvtIdx].CenterX : cx + (2.5f * s);
                        float x1 = worldOffsetX + rn.HeadX + (headW * 0.65f);
                        float x2 = Math.Max(x1 + (1.2f * s), targetX - (headW * 0.15f));
                        float y = staffOffsetY + rn.HeadY + (arcDir * 0.45f * s);
                        canvas.DrawArc(new SKRect(x1, y - arcHeight, x2, y + arcHeight), startAngle, 180f, useCenter: false, _uiPaints.StrokeAa);
                    }
                }
            }
        }
    }

    private void SetGlyphColor(SKColor color, ref SKColor lastColor, ref bool hasColor)
    {
        if (!hasColor || color != lastColor)
        {
            _uiPaints!.FillAa.Color = color;
            lastColor = color;
            hasColor = true;
        }
    }

    private void DrawEventFingerings(SKCanvas canvas, in RenderEvent ev, float worldOffsetX, float staffOffsetY, float s, ReadOnlySpan<SongNote> songNotes, ReadOnlySpan<NoteGrade> grades, ReadOnlySpan<bool> waitTargets, ReadOnlySpan<bool> waitSatisfied, PracticeHand activeHand, bool isGraded, bool isWaiting, double waitTimeMs, ref SKColor lastGlyphColor, ref bool hasGlyphColor)
    {
        bool isTreble = ev.Staff == StaffKind.Treble;
        float anchorY = isTreble
            ? Math.Min(staffOffsetY + _renderNotes[ev.NoteStart + ev.NoteCount - 1].HeadY - (1.15f * s), _trebleTopY - (0.85f * s))
            : Math.Max(staffOffsetY + _renderNotes[ev.NoteStart].HeadY + (1.35f * s), _bassBottomY + (1.10f * s));
        if (ev.DurationKind != NoteDurationKind.Whole)
        {
            if (isTreble && ev.StemDirection == StemDirection.Up)
            {
                anchorY = Math.Min(anchorY, staffOffsetY + ev.StemEndY - (0.80f * s));
            }
            else if (!isTreble && ev.StemDirection == StemDirection.Down)
            {
                anchorY = Math.Max(anchorY, staffOffsetY + ev.StemEndY + (1.10f * s));
            }
        }

        int stackIdx = 0;
        float stepY = 1.15f * s;
        float stackCenterX = worldOffsetX + ev.CenterX;
        for (int k = 0; k < ev.NoteCount; k++)
        {
            RenderNote rn = _renderNotes[ev.NoteStart + (isTreble ? k : ev.NoteCount - 1 - k)];
            if (rn.Fingering is < 1 or > 5 || _fingeringBlobs[rn.Fingering].Blob is null)
            {
                continue;
            }
            SkiaRenderCache.CachedTextBlob fBlob = _fingeringBlobs[rn.Fingering];
            NoteGrade grade = (uint)rn.SongNoteIndex < (uint)grades.Length ? grades[rn.SongNoteIndex] : NoteGrade.Pending;
            bool isWaitNote = IsNoteheadInActiveWaitChord(rn, ev, songNotes, isWaiting, activeHand, waitTimeMs);
            bool isWaitTarget = isWaitNote && (uint)rn.MidiNoteNumber < (uint)waitTargets.Length && waitTargets[rn.MidiNoteNumber];
            bool isWaitSat = isWaitNote && (uint)rn.MidiNoteNumber < (uint)waitSatisfied.Length && waitSatisfied[rn.MidiNoteNumber];
            _ = ResolveNoteheadColors(rn.Hand, grade, HandSplitter.IsHandActive(rn.Hand, activeHand), isGraded, isWaitTarget, isWaitSat, out _, out _, out SKColor textColor);
            SetGlyphColor(textColor, ref lastGlyphColor, ref hasGlyphColor);
            canvas.DrawText(fBlob.Blob, stackCenterX - fBlob.MidX, (isTreble ? anchorY - (stackIdx * stepY) : anchorY + (stackIdx * stepY)) - fBlob.MidY, _uiPaints!.FillAa);
            stackIdx++;
        }
    }

    private void DrawWrongNoteMarkers(SKCanvas canvas, PracticeRenderSnapshot snapshot, float scrollX, float viewportW, float worldOffsetX, float s)
    {
        if (_cachedScore is null || _measureLayouts.Length == 0 || snapshot.WrongNoteMarkers.IsEmpty)
        {
            ResetWrongMarkerCacheLocked();
            return;
        }

        ReadOnlySpan<WrongNoteMarker> markers = snapshot.WrongNoteMarkers;
        if (_cachedWrongMarkersLayoutVersion != _layoutVersion || !ReferenceEquals(_cachedWrongMarkersScore, _cachedScore))
        {
            ResetWrongMarkerCacheLocked();
            _cachedWrongMarkersLayoutVersion = _layoutVersion;
            _cachedWrongMarkersScore = _cachedScore;
        }
        else if (_cachedWrongMarkerCount > 0)
        {
            bool invalid = markers.Length < _cachedWrongMarkerCount || (_cachedWrongMarkerCount == PracticeRenderSnapshot.MaxWrongNoteMarkers && snapshot.WrongNoteCount != _cachedTotalWrongCount);
            for (int i = 0; !invalid && i < _cachedWrongMarkerCount; i++)
            {
                invalid = markers[i].NoteNumber != _cachedWrongMarkers[i].NoteNumber || Math.Abs(markers[i].SongTimeMs - _cachedWrongMarkers[i].SongTimeMs) > 1e-9;
            }
            if (invalid)
            {
                _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
            }
        }

        float relTrebleBottomY = 4f * s;
        float relBassBottomY = 15.5f * s;
        int count = Math.Min(markers.Length, _cachedWrongMarkers.Length);
        for (int i = _cachedWrongMarkerCount; i < count; i++)
        {
            WrongNoteMarker mk = markers[i];
            int mIdx = FindMeasureIndexAtSongMs(mk.SongTimeMs, ref _wrongMarkerMeasureHint);
            if ((uint)mIdx >= (uint)_measureLayouts.Length)
            {
                _cachedWrongMarkers[i] = new CachedWrongMarker(mk.NoteNumber, mk.SongTimeMs, float.NaN, 0f, 0f, 0);
                continue;
            }
            MeasureLayout ml = _measureLayouts[mIdx];
            StaffKind staff = mk.NoteNumber >= 60 ? StaffKind.Treble : StaffKind.Bass;
            int step = SheetMusicQuantizer.ComputeStaffStep(mk.NoteNumber, staff, ml.KeyFifths, ml.KeyIsMinor, out _, out _);
            float relBottom = staff == StaffKind.Treble ? relTrebleBottomY : relBassBottomY;
            _cachedWrongMarkers[i] = new CachedWrongMarker(mk.NoteNumber, mk.SongTimeMs, ComputeDocXAtSongMs(mIdx, mk.SongTimeMs), relBottom - (step * 0.5f * s), relBottom, step);
        }

        _cachedWrongMarkerCount = count;
        _cachedTotalWrongCount = snapshot.WrongNoteCount;
        SKColor markColor = _theme.Color(0xE6FF99A4, 0xE6C42B1C);
        _uiPaints!.StrokeSharp.Color = SkiaRenderCache.WithAlpha(markColor, 180);
        _uiPaints.StrokeSharp.StrokeWidth = 1.15f;
        float halfMark = Math.Max(3.5f, 0.55f * s);

        for (int i = 0; i < _cachedWrongMarkerCount; i++)
        {
            CachedWrongMarker cm = _cachedWrongMarkers[i];
            if (float.IsNaN(cm.DocX) || cm.DocX < scrollX - 12f || cm.DocX > scrollX + viewportW + 12f)
            {
                continue;
            }
            float sx = worldOffsetX + cm.DocX;
            float sy = _trebleTopY + cm.Y;
            float sb = _trebleTopY + cm.StaffBottomY;
            if (cm.Step <= -2)
            {
                DrawLedgerSpan(canvas, sx - (halfMark * 1.4f), sx + (halfMark * 1.4f), sb, s, -2, cm.Step, -2, _uiPaints.StrokeSharp);
            }
            else if (cm.Step >= 10)
            {
                DrawLedgerSpan(canvas, sx - (halfMark * 1.4f), sx + (halfMark * 1.4f), sb, s, 10, cm.Step, 2, _uiPaints.StrokeSharp);
            }
            SkiaRenderCache.DrawCrossMark(canvas, _uiPaints, sx, sy, halfMark, markColor, 2f);
        }
    }

    private void DrawFadingWrongGhost(SKCanvas canvas, PracticeRenderSnapshot snapshot, int cursorMeasureIdx, float cursorScreenX, float s)
    {
        if (_glyphs?.BlackHead.Blob is null || _cachedScore is null)
        {
            return;
        }
        int pitch = snapshot.LastWrongNoteNumber;
        StaffKind staff = pitch >= 60 ? StaffKind.Treble : StaffKind.Bass;
        bool hasMeasure = (uint)cursorMeasureIdx < (uint)_measureLayouts.Length;
        int step = SheetMusicQuantizer.ComputeStaffStep(pitch, staff, hasMeasure ? _measureLayouts[cursorMeasureIdx].KeyFifths : (sbyte)0, hasMeasure && _measureLayouts[cursorMeasureIdx].KeyIsMinor, out _, out _);
        float y = (staff == StaffKind.Treble ? _trebleBottomY : _bassBottomY) - (step * 0.5f * s);
        _uiPaints!.FillAa.Color = SkiaRenderCache.WithAlpha(_palette.Miss, (byte)Math.Clamp((int)(215 * snapshot.MissFlashIntensity), 0, 215));
        canvas.DrawText(_glyphs.BlackHead.Blob, cursorScreenX - (_glyphs.BlackHead.Width * 0.5f), y, _uiPaints.FillAa);
    }

    private void DrawStatusPills(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width, float height)
    {
        if (_showsWaitingPill)
        {
            if (snapshot.IsReadyCountdown)
            {
                SkiaRenderCache.CachedTextBlob blob = GetOrCreateReadyCountdownBlob(snapshot.ReadyCountdownRemainingSeconds);
                if (blob.Blob is not null)
                {
                    float pillH = Math.Clamp(MathF.Ceiling(blob.Bounds.Height) + 12f, 24f, Math.Max(24f, height - 16f));
                    float pillW = Math.Min(Math.Max(60f, width - 24f), blob.Width + 22f);
                    SkiaRenderCache.DrawPillWithText(
                        canvas,
                        _uiPaints!,
                        new SKRect(12f, 8f, 12f + pillW, 8f + pillH),
                        4f,
                        _theme.PillBackground(0xF42C2C2C, 0xF4FFFFFF),
                        _theme.PillBorder(0xFF60CDFF, 0xFF005FB8),
                        _theme.PillForeground(0xFFFFFFFF, 0xE4000000),
                        blob,
                        1.2f);
                }
            }
            else if (snapshot.IsWaitingForStartKey || snapshot.IsWaitingForChord)
            {
                SkiaRenderCache.CachedTextBlob blob = snapshot.IsWaitingForStartKey ? SelectWaitStartKeyBlob(snapshot) : _waitingBlob;
                if (blob.Blob is not null)
                {
                    float pillH = Math.Clamp(MathF.Ceiling(blob.Bounds.Height) + 12f, 24f, Math.Max(24f, height - 16f));
                    float pillW = Math.Min(Math.Max(60f, width - 24f), blob.Width + 22f);
                    SkiaRenderCache.DrawPillWithText(
                        canvas,
                        _uiPaints!,
                        new SKRect(12f, 8f, 12f + pillW, 8f + pillH),
                        4f,
                        _theme.PillBackground(0xF2433519, 0xF2FFF4CE),
                        _theme.PillBorder(0xFFFCE100, 0xFF9D5D00),
                        _theme.PillForeground(0xFFFCE100, 0xFF9D5D00),
                        blob,
                        1.2f);
                }
            }
        }

        if (snapshot.MissFlashIntensity > 0.02f && snapshot.LastWrongNoteNumber is >= 0 and < 128)
        {
            SkiaRenderCache.CachedTextBlob blob = GetOrCreatePitchBlob(_wrongNoteBlobs, snapshot.LastWrongNoteNumber, _bannerFont, wrongPrefix: true);
            if (blob.Blob is not null)
            {
                float pillH = Math.Clamp(MathF.Ceiling(blob.Bounds.Height) + 12f, 24f, Math.Max(24f, height - 16f));
                float pillW = Math.Min(Math.Max(60f, width - 24f), blob.Width + 20f);
                SKColor bg;
                SKColor border;
                SKColor fg;
                if (_theme.IsHighContrast)
                {
                    bg = _theme.PillBackground(0xFF442726, 0xFFFDE7E9);
                    border = _theme.PillBorder(0xFFFF99A4, 0xFFC42B1C);
                    fg = _theme.PillForeground(0xFFFF99A4, 0xFFC42B1C);
                }
                else
                {
                    byte a = (byte)Math.Clamp((int)(242 * snapshot.MissFlashIntensity), 40, 242);
                    fg = _palette.Miss;
                    bg = SkiaRenderCache.WithAlpha(_theme.Color(0xFF442726, 0xFFFDE7E9), a);
                    border = SkiaRenderCache.WithAlpha(fg, a);
                }
                SkiaRenderCache.DrawPillWithText(canvas, _uiPaints!, new SKRect(width - pillW - 12f, 8f, width - 12f, 8f + pillH), 4f, bg, border, fg, blob, 1.2f);
            }
        }
    }

    private void DrawNoteheadHalo(SKCanvas canvas, NoteheadHalo halo, float cx, float cy, float radius, float s, SKColor glowColor, SKColor markColor)
    {
        _uiPaints!.FillAa.Color = glowColor;
        canvas.DrawCircle(cx, cy, radius, _uiPaints.FillAa);
        if (halo == NoteheadHalo.Glow)
        {
            return;
        }
        SKPaint stroke = _uiPaints.StrokeAa;
        SKStrokeCap prevCap = stroke.StrokeCap;
        stroke.Color = markColor;
        stroke.StrokeWidth = Math.Max(1.4f, 0.14f * s);
        stroke.StrokeCap = SKStrokeCap.Round;
        canvas.DrawCircle(cx, cy, radius, stroke);
        if (halo == NoteheadHalo.SlashedRing)
        {
            float d = radius * 0.7071f;
            canvas.DrawLine(cx - d, cy + d, cx + d, cy - d, stroke);
        }
        stroke.StrokeCap = prevCap;
    }

    private SKColor ResolveNoteheadColors(HandAssignment hand, NoteGrade grade, bool isActiveHand, bool isGraded, bool isWaitTarget, bool isWaitSatisfied, out NoteheadHalo halo, out SKColor haloColor, out SKColor textColor)
    {
        if (isGraded && grade == NoteGrade.Miss)
        {
            halo = NoteheadHalo.SlashedRing;
            haloColor = _palette.MissHalo;
            textColor = _palette.MissText;
            return _palette.Miss;
        }
        if (isGraded && grade == NoteGrade.Perfect)
        {
            halo = NoteheadHalo.Glow;
            haloColor = _palette.PerfectHalo;
            textColor = _palette.SuccessText;
            return _palette.Success;
        }
        if ((isGraded && grade is NoteGrade.Good or NoteGrade.OK) || isWaitSatisfied)
        {
            halo = NoteheadHalo.Glow;
            haloColor = isWaitSatisfied ? _palette.WaitSatHalo : _palette.GoodOkHalo;
            textColor = _palette.SuccessText;
            return _palette.Success;
        }
        if (isWaitTarget)
        {
            halo = NoteheadHalo.Ring;
            haloColor = _palette.WaitTargetHalo;
            textColor = _palette.WaitTargetText;
            return _palette.WaitTarget;
        }
        halo = NoteheadHalo.None;
        haloColor = default;
        if (hand == HandAssignment.Left)
        {
            textColor = isActiveHand ? _palette.LeftActiveText : _palette.LeftInactiveText;
            return isActiveHand ? _palette.LeftActive : _palette.LeftInactive;
        }
        textColor = isActiveHand ? _palette.RightActiveText : _palette.RightInactiveText;
        return isActiveHand ? _palette.RightActive : _palette.RightInactive;
    }

    private static bool ComputeUseFlatSpelling(int midiNoteNumber, StaffKind staff, int staffStep, AccidentalKind accidental, sbyte keyFifths)
    {
        if (accidental is AccidentalKind.Flat or AccidentalKind.Sharp)
        {
            return accidental == AccidentalKind.Flat;
        }
        int letter = (((staffStep + (staff == StaffKind.Treble ? 30 : 18)) % 7) + 7) % 7;
        int diff = (((midiNoteNumber % 12) - DiatonicNaturalPc[letter]) + 12) % 12;
        return diff == 11 || (diff != 1 && keyFifths < 0);
    }

    private static SkiaRenderCache.CachedTextBlob GetOrCreatePitchBlob(SkiaRenderCache.CachedTextBlob[] table, int pitch, SKFont? font, bool wrongPrefix, bool useFlat = false)
    {
        if ((uint)pitch >= 128u || font is null)
        {
            return default;
        }
        ref SkiaRenderCache.CachedTextBlob entry = ref table[pitch];
        if (entry.Blob is null)
        {
            string label = wrongPrefix
                ? SkiaRenderCache.FormatWrongNoteLabel(pitch, useFlat)
                : (useFlat ? SkiaRenderCache.FlatNoteNames[pitch] : SkiaRenderCache.NoteNames[pitch]);
            entry = SkiaRenderCache.CreateTextBlob(label, font);
        }
        return entry;
    }

    private void WarmScorePitchBlobs()
    {
        if (!_resourcesReady)
        {
            return;
        }
        for (int half = 0; half < 2; half++)
        {
            ulong mask = half == 0 ? _scorePitchMaskLo : _scorePitchMaskHi;
            int offset = half * 64;
            while (mask != 0)
            {
                int p = offset + BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                if (_showNoteNames)
                {
                    _ = GetOrCreatePitchBlob(_noteNameBlobs, p, _noteNameFont, wrongPrefix: false, useFlat: false);
                    _ = GetOrCreatePitchBlob(_flatNoteNameBlobs, p, _noteNameFont, wrongPrefix: false, useFlat: true);
                }
                _ = GetOrCreatePitchBlob(_wrongNoteBlobs, p, _bannerFont, wrongPrefix: true, useFlat: false);
            }
        }
        // Pre-warm all 88 standard piano pitches so out-of-score wrong notes allocate 0 bytes on the UI thread.
        for (int p = FallingNotesRenderer.MinPianoPitch; p <= FallingNotesRenderer.MaxPianoPitch; p++)
        {
            _ = GetOrCreatePitchBlob(_wrongNoteBlobs, p, _bannerFont, wrongPrefix: true, useFlat: false);
        }
        _scoreBlobsWarmed = true;
    }

    private int FindMeasureIndexAtSongMs(double songMs, ref int hintIdx)
    {
        int count = _measureLayouts.Length;
        if (count == 0)
        {
            return -1;
        }
        if (songMs <= _measureLayouts[0].StartTimeMs)
        {
            return hintIdx = 0;
        }
        if (songMs >= _measureLayouts[count - 1].EndTimeMs)
        {
            return hintIdx = count - 1;
        }
        if ((uint)hintIdx < (uint)count)
        {
            if (_measureLayouts[hintIdx].StartTimeMs <= songMs && (hintIdx + 1 >= count || _measureLayouts[hintIdx + 1].StartTimeMs > songMs))
            {
                return hintIdx;
            }
            int next = hintIdx + 1;
            if (next < count && _measureLayouts[next].StartTimeMs <= songMs && (next + 1 >= count || _measureLayouts[next + 1].StartTimeMs > songMs))
            {
                return hintIdx = next;
            }
        }
        int lo = 0;
        int hi = count - 1;
        int best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_measureLayouts[mid].StartTimeMs <= songMs)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return hintIdx = best;
    }

    private double GetMeasureFractionAtSongMs(int measureIndex, double songMs)
    {
        if ((uint)measureIndex >= (uint)_measureLayouts.Length)
        {
            return 0.0;
        }
        MeasureLayout ml = _measureLayouts[measureIndex];
        double span = ml.EndTimeMs - ml.StartTimeMs;
        return span <= 1e-6 ? 0.0 : Math.Clamp((songMs - ml.StartTimeMs) / span, 0.0, 1.0);
    }

    private float ComputeDocXAtSongMs(int measureIndex, double songMs)
    {
        if ((uint)measureIndex >= (uint)_measureLayouts.Length)
        {
            return _headerWidth;
        }
        MeasureLayout ml = _measureLayouts[measureIndex];
        double f = GetMeasureFractionAtSongMs(measureIndex, songMs);
        float nextAnchorX = measureIndex + 1 < _measureLayouts.Length ? _measureLayouts[measureIndex + 1].BeatZeroX : ml.EndX;
        if (ml.LastNoteFraction <= 1e-6)
        {
            return ml.BeatZeroX + ((float)f * (nextAnchorX - ml.BeatZeroX));
        }
        if (f <= ml.LastNoteFraction)
        {
            return ml.BeatZeroX + ((float)(f / ml.LastNoteFraction) * (ml.LastNoteX - ml.BeatZeroX));
        }
        double tailSpan = 1.0 - ml.LastNoteFraction;
        double tailU = tailSpan <= 1e-6 ? 1.0 : Math.Clamp((f - ml.LastNoteFraction) / tailSpan, 0.0, 1.0);
        return ml.LastNoteX + ((float)tailU * (nextAnchorX - ml.LastNoteX));
    }

    private float ComputeCameraDocXAtSongMs(int measureIndex, double songMs)
    {
        if ((uint)measureIndex >= (uint)_measureLayouts.Length)
        {
            return _headerWidth;
        }
        MeasureLayout ml = _measureLayouts[measureIndex];
        float nextAnchorX = measureIndex + 1 < _measureLayouts.Length ? _measureLayouts[measureIndex + 1].BeatZeroX : ml.EndX;
        return ml.BeatZeroX + ((float)GetMeasureFractionAtSongMs(measureIndex, songMs) * (nextAnchorX - ml.BeatZeroX));
    }

    private static float InterpolateBeamY(RenderBeam beam, float x)
    {
        float span = beam.EndX - beam.StartX;
        return Math.Abs(span) < 0.01f ? beam.StartY : beam.StartY + ((beam.EndY - beam.StartY) * Math.Clamp((x - beam.StartX) / span, 0f, 1f));
    }

    private int FindFirstVisibleMeasure(float scrollLeft)
    {
        int lo = 0;
        int hi = _measureLayouts.Length - 1;
        int result = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_measureLayouts[mid].EndX >= scrollLeft)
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

    private int FindLastVisibleMeasure(float scrollRight, int firstVisible)
    {
        int last = firstVisible;
        while (last + 1 < _measureLayouts.Length && _measureLayouts[last + 1].StartX <= scrollRight)
        {
            last++;
        }
        return last;
    }

    private void EnsureResources()
    {
        if (_resourcesReady)
        {
            return;
        }
        SKTypeface ui = FluentSkiaTypography.SharedUiTypeface;
        _noteNameFont = new SKFont(ui, 10f);
        var bannerFont = new SKFont(ui, 12.5f);
        var fingeringFont = new SKFont(ui, 10f);
        _bannerFont = bannerFont;
        _fingeringFont = fingeringFont;
        ApplyUiScaleToFontsLocked();
        _uiPaints = new SkiaRenderCache.SkiaPaintBundle();
        _uiFallbackRecorder = new SKPictureRecorder();
        _glyphs = new SheetGlyphSet(CanonicalStaffSpace);
        InitSharedPracticeBlobs(bannerFont, fingeringFont, LocalizationService.Instance.CanvasNoSongSheetMusic);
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
            SkiaRenderCache.DisposeBlobArray(_noteNameBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatNoteNameBlobs, clearInPlace: true);
        }
        SkiaRenderCache.DisposeBlobArray(_wrongNoteBlobs, clearInPlace: true);
        RebuildSharedPracticeBlobsLocked(LocalizationService.Instance.CanvasNoSongSheetMusic, rebuildFingerings: uiScaleChanged);
        _scoreBlobsWarmed = false;
        MarkTypographyAndLanguageSyncedLocked();
        if (uiScaleChanged && _cachedStaffSpace > 0f && _cachedScore is not null && _showNoteNames)
        {
            RebuildScoreLayout();
        }
    }

    private void ApplyUiScaleToFontsLocked()
    {
        if (_noteNameFont is not null)
        {
            _noteNameFont.Size = FluentSkiaTypography.ScaleFontSize(BaseNoteNameFontSize, MaxNoteNameFontSize);
        }
        if (_bannerFont is not null)
        {
            _bannerFont.Size = FluentSkiaTypography.ScaleFontSize(BaseBannerFontSize, MaxBannerFontSize);
        }
        if (_fingeringFont is not null)
        {
            _fingeringFont.Size = FluentSkiaTypography.ScaleFontSize(BaseFingeringFontSize, MaxFingeringFontSize);
        }
    }

    private void EnsureLayout(float width, float height)
    {
        if (Math.Abs(width - _cachedWidth) < 0.01f && Math.Abs(height - _cachedHeight) < 0.01f && Math.Abs(_userZoom - _cachedUserZoom) < 0.0001f)
        {
            return;
        }
        _cachedWidth = width;
        _cachedHeight = height;
        _cachedUserZoom = _userZoom;
        float renderStaffSpace = height > 600f ? Math.Clamp(CanonicalStaffSpace + ((height - 600f) / 48f), CanonicalStaffSpace, 36f) : Math.Clamp(height / 24.5f, 5.0f, CanonicalStaffSpace);
        float baseScale = renderStaffSpace / CanonicalStaffSpace;
        float maxScaleForHeight = Math.Max(baseScale, height / (19.5f * CanonicalStaffSpace));
        _renderScale = Math.Clamp(baseScale * _userZoom, 0.35f, Math.Min(4.5f, maxScaleForHeight));
        float s = CanonicalStaffSpace;
        bool staffSpaceChanged = Math.Abs(s - _cachedStaffSpace) > 0.001f;
        _cachedStaffSpace = s;
        _trebleTopY = ((height / _renderScale) - (15.5f * s)) * 0.5f;
        _trebleBottomY = _trebleTopY + (4f * s);
        _bassTopY = _trebleBottomY + (7.5f * s);
        _bassBottomY = _bassTopY + (4f * s);
        if (staffSpaceChanged && _glyphs is null)
        {
            _glyphs = new SheetGlyphSet(s);
        }
        if (staffSpaceChanged || (_measureLayouts.Length == 0 && _cachedScore is not null))
        {
            RebuildScoreLayout();
        }
        UpdateHeaderMetrics(s, _headerWidthReferenceFifths);
    }

    private void UpdateHeaderMetrics(float s, sbyte fifths)
    {
        const float braceScaleX = 0.85f;
        SKRect braceBounds = _glyphs?.BraceBounds ?? default;
        float braceLeftRel = braceBounds.Left * braceScaleX;
        float braceRightRel = braceBounds.Width > 0f ? braceBounds.Right * braceScaleX : 8f;
        _systemLineX = Math.Min(20f, Math.Max(16f, (2.5f - braceLeftRel) + braceRightRel + 2.5f));
        _braceOriginX = Math.Max(2f - braceLeftRel, _systemLineX - 2.5f - braceRightRel);
        _clefX = _systemLineX + 4f;
        float clefAdvance = _glyphs is not null ? Math.Max(_glyphs.GClef.AdvanceX, 2.8f * s) : 2.8f * s;
        _keySigStartX = _clefX + clefAdvance + (0.35f * s);

        int drawn = Math.Min(7, Math.Abs((int)fifths));
        if (drawn > 0 && _glyphs is not null)
        {
            SkiaRenderCache.CachedTextBlob blob = fifths > 0 ? _glyphs.Sharp : _glyphs.Flat;
            _headerWidth = _keySigStartX + ((drawn - 1) * Math.Max(blob.AdvanceX + (0.15f * s), 1.05f * s)) + Math.Max(blob.Bounds.Right, blob.Width) + (0.5f * s);
        }
        else if (drawn > 0)
        {
            _headerWidth = _keySigStartX + (drawn * 1.25f * s) + (0.5f * s);
        }
        else
        {
            _headerWidth = _clefX + (_glyphs is not null ? Math.Max(clefAdvance, _glyphs.GClef.Bounds.Right) : clefAdvance) + (0.5f * s);
        }
    }

    private void RebuildScoreLayout()
    {
        _layoutVersion++;
        _layoutRebuildCount++;
        _lastCursorMeasureIdx = 0;
        ResetWrongMarkerCacheLocked();
        _scorePitchMaskLo = _scorePitchMaskHi = 0;
        _scoreBlobsWarmed = false;
        DisposeStaticPictures();
        _currentLayoutSnapshot?.Release();
        _currentLayoutSnapshot = null;

        QuantizedScore? score = _cachedScore;
        float s = _cachedStaffSpace;
        if (score is null || score.Measures.Count == 0 || s <= 0f || _glyphs is null)
        {
            _measureLayouts = [];
            _renderEvents = [];
            _renderNotes = [];
            _renderBeams = [];
            _totalDocWidth = 0f;
            _headerWidthReferenceFifths = 0;
            UpdateHeaderMetrics(s > 0f ? s : CanonicalStaffSpace, 0);
            return;
        }

        IReadOnlyList<QuantizedMeasure> measures = score.Measures;
        int mCount = measures.Count;
        sbyte maxFifthsRef = score.InitialKeyFifths;
        int maxAbsFifths = Math.Abs((int)maxFifthsRef);
        int totalEvents = 0;
        int totalNotes = 0;
        int totalBeams = 0;
        for (int m = 0; m < mCount; m++)
        {
            QuantizedMeasure qm = measures[m];
            int absF = Math.Abs((int)qm.KeyFifths);
            if (absF > maxAbsFifths)
            {
                maxAbsFifths = absF;
                maxFifthsRef = qm.KeyFifths;
            }
            totalEvents += qm.TrebleEvents.Count + qm.BassEvents.Count;
            totalBeams += qm.TrebleBeams.Count + qm.BassBeams.Count;
            for (int e = 0; e < qm.TrebleEvents.Count; e++)
            {
                totalNotes += qm.TrebleEvents[e].Noteheads.Count;
            }
            for (int e = 0; e < qm.BassEvents.Count; e++)
            {
                totalNotes += qm.BassEvents[e].Noteheads.Count;
            }
        }

        _headerWidthReferenceFifths = maxFifthsRef;
        UpdateHeaderMetrics(s, maxFifthsRef);
        _measureLayouts = new MeasureLayout[mCount];
        _renderEvents = new RenderEvent[totalEvents];
        _renderNotes = new RenderNote[totalNotes];
        _renderBeams = new RenderBeam[totalBeams];
        EventLayoutMetrics[] metrics = ArrayPool<EventLayoutMetrics>.Shared.Rent(Math.Max(1, totalEvents));
        try
        {
            float slotWidth = Math.Max(11f, s * 2.15f);
            float docX = 0f;
            float minEventGap = 0.4f * s;
            int evtWrite = 0;
            int noteWrite = 0;
            int beamWrite = 0;

            for (int m = 0; m < mCount; m++)
            {
                QuantizedMeasure qm = measures[m];
                int slotsPerMeasure = Math.Max(1, qm.SlotsPerMeasure);
                int trebleStart = evtWrite;
                PopulateStaffEventsRelative(qm.TrebleEvents, StaffKind.Treble, qm.KeyFifths, s, metrics, ref evtWrite, ref noteWrite);
                int trebleCount = evtWrite - trebleStart;
                int bassStart = evtWrite;
                PopulateStaffEventsRelative(qm.BassEvents, StaffKind.Bass, qm.KeyFifths, s, metrics, ref evtWrite, ref noteWrite);
                int bassCount = evtWrite - bassStart;

                float contentW = Math.Max(110f, qm.SlotsPerMeasure * slotWidth);
                ComputeRequiredStaffWidth(metrics, trebleStart, trebleCount, slotsPerMeasure, minEventGap, ref contentW);
                ComputeRequiredStaffWidth(metrics, bassStart, bassCount, slotsPerMeasure, minEventGap, ref contentW);

                float prefixRight = MeasurePrefixRight(qm, m > 0, s, _glyphs);
                float leadingPad = prefixRight > 0f ? prefixRight + (0.55f * s) : 1.2f * s;
                float barNumRight = 4f + SkiaRenderCache.MeasureIntDigitsWidth(qm.BarNumber, _glyphs.BarNumDigits);
                float maxRightRel = 0f;
                int lastNoteSlot = 0;
                for (int i = trebleStart; i < evtWrite; i++)
                {
                    EventLayoutMetrics em = metrics[i];
                    float slotOffset = (em.IsWholeMeasureRest ? 0.5f : (em.StartSlot + 0.5f) / slotsPerMeasure) * contentW;
                    if (prefixRight > 0f)
                    {
                        leadingPad = Math.Max(leadingPad, prefixRight + (0.55f * s) + em.PrefixLeftExtent - slotOffset);
                    }
                    else if (!em.IsRest)
                    {
                        leadingPad = Math.Max(leadingPad, (0.45f * s) + em.PrefixLeftExtent - slotOffset);
                    }
                    if (m > 0 && em.HasTopZoneInk && barNumRight > 0f)
                    {
                        leadingPad = Math.Max(leadingPad, barNumRight + (0.45f * s) + em.TopZoneLeftExtent - slotOffset);
                    }
                    maxRightRel = Math.Max(maxRightRel, slotOffset + em.RightExtent);
                    if (!em.IsRest && em.StartSlot > lastNoteSlot)
                    {
                        lastNoteSlot = em.StartSlot;
                    }
                }

                float contentStart = docX + leadingPad;
                float endX = contentStart + contentW + Math.Max(0.9f * s, maxRightRel + (0.6f * s) - contentW);
                for (int i = trebleStart; i < evtWrite; i++)
                {
                    EventLayoutMetrics em = metrics[i];
                    float cx = contentStart + ((em.IsWholeMeasureRest ? 0.5f : (em.StartSlot + 0.5f) / slotsPerMeasure) * contentW);
                    ref RenderEvent ev = ref _renderEvents[i];
                    ev.CenterX += cx;
                    ev.DotX += cx;
                    ev.StemX += cx;
                    for (int n = 0; n < ev.NoteCount; n++)
                    {
                        ref RenderNote rn = ref _renderNotes[ev.NoteStart + n];
                        rn.HeadX += cx;
                        rn.AccidentalX += cx;
                        rn.LabelX += cx;
                    }
                }

                BuildStaffBeams(qm.TrebleBeams, StaffKind.Treble, trebleStart, s, ref beamWrite, out int trebleBeamStart);
                BuildStaffBeams(qm.BassBeams, StaffKind.Bass, bassStart, s, ref beamWrite, out int bassBeamStart);

                lastNoteSlot = Math.Clamp(lastNoteSlot, 0, slotsPerMeasure - 1);
                float beatZeroX = contentStart + (0.5f / slotsPerMeasure * contentW);
                double lastNoteFraction = (double)lastNoteSlot / slotsPerMeasure;
                float lastNoteX = contentStart + ((lastNoteSlot + 0.5f) / slotsPerMeasure * contentW);

                _measureLayouts[m] = new MeasureLayout(
                    qm.BarNumber, docX, endX, contentStart, contentW, slotsPerMeasure, beatZeroX, lastNoteFraction, lastNoteX,
                    qm.StartTimeMs, qm.EndTimeMs, qm.Numerator, qm.Denominator, qm.ShowTimeSignature,
                    qm.KeyFifths, qm.PreviousKeyFifths, qm.KeyIsMinor, qm.ShowKeySignature,
                    trebleStart, qm.TrebleEvents.Count, bassStart, qm.BassEvents.Count,
                    trebleBeamStart, qm.TrebleBeams.Count, bassBeamStart, qm.BassBeams.Count);
                docX = endX;
            }

            for (int m = 0; m < mCount; m++)
            {
                MeasureLayout ml = _measureLayouts[m];
                ResolveStaffTieTargets(m, ml.TrebleEventStart, ml.TrebleEventCount, isTreble: true);
                ResolveStaffTieTargets(m, ml.BassEventStart, ml.BassEventCount, isTreble: false);
            }

            _totalDocWidth = docX;
            _currentLayoutSnapshot = new ScoreLayoutSnapshot(_layoutVersion, s, _measureLayouts, _renderEvents, _renderNotes, _renderBeams);
        }
        finally
        {
            ArrayPool<EventLayoutMetrics>.Shared.Return(metrics, clearArray: false);
        }
    }

    private static float MeasurePrefixRight(QuantizedMeasure qm, bool allowKeySig, float s, SheetGlyphSet g)
    {
        float cursorX = 0.7f * s;
        float maxRight = 0f;
        if (allowKeySig && qm.ShowKeySignature)
        {
            cursorX = ProcessKeySignaturePlan(null, cursorX, qm.PreviousKeyFifths, qm.KeyFifths, s, 0f, 0f, g, null, ref maxRight);
        }
        if (qm.ShowTimeSignature)
        {
            maxRight = Math.Max(maxRight, cursorX + Math.Max(MeasureTimeSigNumberWidth(qm.Numerator, s, g.TimeSigDigits), MeasureTimeSigNumberWidth(qm.Denominator, s, g.TimeSigDigits)));
        }
        return maxRight;
    }

    private static float MeasureTimeSigNumberWidth(int value, float s, SkiaRenderCache.CachedTextBlob[] digits)
    {
        int clamped = Math.Clamp(value, 0, 99);
        if (clamped >= 10)
        {
            SkiaRenderCache.CachedTextBlob b1 = digits[clamped / 10];
            SkiaRenderCache.CachedTextBlob b2 = digits[clamped % 10];
            return Math.Max(Math.Max(b1.Bounds.Right, b1.Width), Math.Max(b1.AdvanceX, 1.3f * s) + Math.Max(b2.Bounds.Right, b2.Width));
        }
        SkiaRenderCache.CachedTextBlob b = digits[clamped];
        return (0.35f * s) + Math.Max(b.Bounds.Right, b.Width);
    }

    private static void ComputeRequiredStaffWidth(EventLayoutMetrics[] metrics, int start, int count, int slotsPerMeasure, float minEventGap, ref float contentW)
    {
        for (int i = 0; i + 1 < count; i++)
        {
            EventLayoutMetrics cur = metrics[start + i];
            EventLayoutMetrics next = metrics[start + i + 1];
            if (!cur.IsWholeMeasureRest && !next.IsWholeMeasureRest && next.StartSlot > cur.StartSlot)
            {
                float req = (cur.RightExtent + minEventGap + next.LeftExtent) / ((next.StartSlot - cur.StartSlot) / (float)slotsPerMeasure);
                if (req > contentW)
                {
                    contentW = req;
                }
            }
        }
    }

    private void PopulateStaffEventsRelative(IReadOnlyList<QuantizedChordEvent> srcEvents, StaffKind staff, sbyte keyFifths, float s, EventLayoutMetrics[] metrics, ref int evtWrite, ref int noteWrite)
    {
        const float stemThickness = 1.25f;
        const int maxAccLanes = 32;
        SheetGlyphSet g = _glyphs!;
        float staffBottomY = staff == StaffKind.Treble ? 4f * s : 15.5f * s;
        float middleLineY = staffBottomY - (2f * s);
        float maxAccWidth = Math.Max(g.Sharp.Width, Math.Max(g.Flat.Width, g.Natural.Width));
        float accLanePitch = Math.Max(1.05f * s, maxAccWidth + (0.15f * s));
        float accLeadClearance = Math.Max(1.15f * s, maxAccWidth + (0.25f * s));
        float minAccVertSep = 2.4f * s;
        float labelGap = Math.Max(2.5f, 0.3f * s);
        float labelVertThreshold = _noteNameFont?.Size ?? 10f;
        Span<float> laneLastY = stackalloc float[maxAccLanes];
        Span<float> labelRightStack = stackalloc float[128];

        for (int e = 0; e < srcEvents.Count; e++)
        {
            QuantizedChordEvent qce = srcEvents[e];
            // Use the exact Bravura notehead width for each duration so WholeHead (~17px) never collides with labels/dots/seconds.
            float headW = Math.Max(s * 1.18f, g.GetNoteheadBlob(qce.DurationKind).Width);
            float headBaseX = -headW * 0.5f;
            float stemX = qce.StemDirection == StemDirection.Up ? headBaseX + headW - (stemThickness * 0.5f) : headBaseX + (stemThickness * 0.5f);
            float minNoteY = staffBottomY - (qce.MaxStaffStep * 0.5f * s);
            float maxNoteY = staffBottomY - (qce.MinStaffStep * 0.5f * s);
            float stemStartY = qce.StemDirection == StemDirection.Up ? maxNoteY : minNoteY;
            float stemEndY = qce.StemDirection == StemDirection.Up ? Math.Min(minNoteY - (3.5f * s), middleLineY) : Math.Max(maxNoteY + (3.5f * s), middleLineY);

            int noteStart = noteWrite;
            int nCount = qce.Noteheads.Count;
            bool anyAcc = false;
            float leftmostHeadX = headBaseX;
            float maxHeadRightX = headBaseX + headW;

            for (int n = 0; n < nCount; n++)
            {
                QuantizedNotehead qnh = qce.Noteheads[n];
                SetPitchBit(ref _scorePitchMaskLo, ref _scorePitchMaskHi, qnh.MidiNoteNumber);
                float hx = headBaseX + (qnh.NeedsSecondDisplacement ? (qce.StemDirection == StemDirection.Up ? headW * 0.88f : -headW * 0.88f) : 0f);
                leftmostHeadX = Math.Min(leftmostHeadX, hx);
                maxHeadRightX = Math.Max(maxHeadRightX, hx + headW);
                anyAcc |= qnh.Accidental != AccidentalKind.None;
                float accX = (qnh.NeedsSecondDisplacement && qce.StemDirection == StemDirection.Down ? headBaseX - (headW * 0.88f) : hx) - accLeadClearance;
                _renderNotes[noteWrite++] = new RenderNote(
                    qnh.SongNoteIndex, qnh.MidiNoteNumber, qnh.Fingering is byte fVal and >= 1 and <= 5 ? fVal : (byte)0,
                    qnh.Hand, qnh.StaffStep, qnh.Accidental, qnh.NeedsSecondDisplacement,
                    ComputeUseFlatSpelling(qnh.MidiNoteNumber, staff, qnh.StaffStep, qnh.Accidental, keyFifths),
                    qnh.IsTiedFromPrevious,
                    hx, staffBottomY - (qnh.StaffStep * 0.5f * s), accX);
            }

            if (anyAcc)
            {
                float minAccX = Math.Min(leftmostHeadX - accLeadClearance, leftmostHeadX - 4.0f);
                if (nCount == 1)
                {
                    _renderNotes[noteStart].AccidentalX = minAccX;
                }
                else
                {
                    laneLastY.Fill(float.NaN);
                    for (int n = nCount - 1; n >= 0; n--)
                    {
                        ref RenderNote rn = ref _renderNotes[noteStart + n];
                        if (rn.Accidental == AccidentalKind.None)
                        {
                            continue;
                        }
                        int chosenLane = maxAccLanes - 1;
                        for (int lane = 0; lane < maxAccLanes; lane++)
                        {
                            if (float.IsNaN(laneLastY[lane]) || MathF.Abs(rn.HeadY - laneLastY[lane]) >= minAccVertSep)
                            {
                                chosenLane = lane;
                                break;
                            }
                        }
                        laneLastY[chosenLane] = rn.HeadY;
                        rn.AccidentalX = minAccX - (chosenLane * accLanePitch);
                    }
                }
            }

            float leftExt;
            float prefixLeftExt;
            float rightExt;
            float topZoneLeftExt = 0f;
            float dotX = maxHeadRightX + (0.35f * s);
            bool hasTopZoneInk = false;

            if (qce.IsRest)
            {
                SkiaRenderCache.CachedTextBlob restBlob = g.Rests[Math.Clamp(BitOperations.TrailingZeroCount((uint)qce.DurationKind), 0, 5)];
                leftExt = prefixLeftExt = (restBlob.Width > 0f ? restBlob.Width : s) * 0.5f;
                rightExt = leftExt + (qce.IsDotted ? (0.35f * s) + g.Dot.Width : 0f);
            }
            else
            {
                float dotPad = qce.IsDotted ? Math.Max(0.9f * s, (0.35f * s) + g.Dot.Width + (0.28f * s)) : 0.28f * s;
                float baseLabelX = maxHeadRightX + dotPad;
                float maxLabelRightX = maxHeadRightX;

                if (_showNoteNames && _noteNameFont is not null && nCount > 0)
                {
                    Span<float> prevLabelRight = nCount <= labelRightStack.Length ? labelRightStack[..nCount] : new float[nCount];
                    for (int n = 0; n < nCount; n++)
                    {
                        ref RenderNote rn = ref _renderNotes[noteStart + n];
                        if ((uint)rn.MidiNoteNumber >= 128u)
                        {
                            rn.LabelX = prevLabelRight[n] = baseLabelX;
                            continue;
                        }
                        SkiaRenderCache.CachedTextBlob nameBlob = GetOrCreatePitchBlob(rn.UseFlatSpelling ? _flatNoteNameBlobs : _noteNameBlobs, rn.MidiNoteNumber, _noteNameFont, wrongPrefix: false, useFlat: rn.UseFlatSpelling);
                        float w = nameBlob.Width;
                        float lx = baseLabelX;
                        bool adjusted;
                        do
                        {
                            adjusted = false;
                            for (int k = 0; k < n; k++)
                            {
                                if (MathF.Abs(_renderNotes[noteStart + k].HeadY - rn.HeadY) < labelVertThreshold
                                    && lx < prevLabelRight[k] + labelGap && lx + w + labelGap > _renderNotes[noteStart + k].LabelX)
                                {
                                    lx = prevLabelRight[k] + labelGap;
                                    adjusted = true;
                                }
                            }
                        } while (adjusted);
                        rn.LabelX = lx;
                        prevLabelRight[n] = lx + w;
                        maxLabelRightX = Math.Max(maxLabelRightX, lx + w);
                    }
                }
                else
                {
                    for (int n = 0; n < nCount; n++)
                    {
                        _renderNotes[noteStart + n].LabelX = baseLabelX;
                    }
                }

                float haloRadius = Math.Max(headW * 0.72f, 0.85f * s);
                leftExt = -leftmostHeadX;
                rightExt = maxHeadRightX;

                for (int n = 0; n < nCount; n++)
                {
                    RenderNote rn = _renderNotes[noteStart + n];
                    if (rn.Accidental != AccidentalKind.None)
                    {
                        SkiaRenderCache.CachedTextBlob accBlob = rn.Accidental == AccidentalKind.Sharp ? g.Sharp : rn.Accidental == AccidentalKind.Flat ? g.Flat : g.Natural;
                        float accLeft = rn.AccidentalX + Math.Min(0f, accBlob.Bounds.Left);
                        leftExt = Math.Max(leftExt, -accLeft);
                        if (staff == StaffKind.Treble && rn.StaffStep >= 6)
                        {
                            hasTopZoneInk = true;
                            topZoneLeftExt = Math.Max(topZoneLeftExt, -accLeft);
                        }
                    }
                    if (rn.NeedsSecondDisplacement && (rn.StaffStep <= -2 || rn.StaffStep >= 10))
                    {
                        float ledgerPad = Math.Max(headW * 0.22f, 0.25f * s);
                        leftExt = Math.Max(leftExt, -(rn.HeadX - ledgerPad));
                        rightExt = Math.Max(rightExt, rn.HeadX + headW + ledgerPad);
                    }
                    if (staff == StaffKind.Treble)
                    {
                        if (rn.StaffStep >= 8)
                        {
                            hasTopZoneInk = true;
                            topZoneLeftExt = Math.Max(topZoneLeftExt, -(rn.HeadX + (headW * 0.5f) - haloRadius));
                        }
                        if (rn.Fingering is >= 1 and <= 5 && _fingeringBlobs[rn.Fingering].Blob is not null)
                        {
                            hasTopZoneInk = true;
                            topZoneLeftExt = Math.Max(topZoneLeftExt, -(rn.HeadX + (headW * 0.5f) - (_fingeringBlobs[rn.Fingering].Width * 0.5f)));
                        }
                    }
                }

                if (qce.MinStaffStep <= -2 || qce.MaxStaffStep >= 10)
                {
                    float ledgerHalfW = Math.Max(headW * 0.72f, 0.9f * s);
                    leftExt = Math.Max(leftExt, ledgerHalfW);
                    rightExt = Math.Max(rightExt, ledgerHalfW);
                }
                if (staff == StaffKind.Treble && qce.DurationKind != NoteDurationKind.Whole && qce.StemDirection == StemDirection.Up && stemEndY <= -0.35f * s)
                {
                    hasTopZoneInk = true;
                    topZoneLeftExt = Math.Max(topZoneLeftExt, -(stemX - 1f));
                }

                prefixLeftExt = Math.Max(leftExt, -(leftmostHeadX + (headW * 0.5f) - haloRadius));
                if (qce.IsDotted)
                {
                    rightExt = Math.Max(rightExt, maxHeadRightX + (0.35f * s) + g.Dot.Width);
                }
                if (qce.BeamGroupId < 0 && qce.DurationKind is NoteDurationKind.Eighth or NoteDurationKind.Sixteenth or NoteDurationKind.ThirtySecond)
                {
                    SkiaRenderCache.CachedTextBlob flagBlob = g.Flags[((BitOperations.TrailingZeroCount((uint)qce.DurationKind) - 3) * 2) + (qce.StemDirection == StemDirection.Down ? 1 : 0)];
                    if (flagBlob.Blob is not null)
                    {
                        rightExt = Math.Max(rightExt, stemX + Math.Max(flagBlob.Bounds.Right, flagBlob.Width));
                    }
                }
                if (_showNoteNames)
                {
                    rightExt = Math.Max(rightExt, maxLabelRightX);
                }
            }

            metrics[evtWrite] = new EventLayoutMetrics(qce.StartSlot, qce.IsRest, qce.IsWholeMeasureRest, hasTopZoneInk, leftExt, prefixLeftExt, rightExt, topZoneLeftExt);
            _renderEvents[evtWrite++] = new RenderEvent(
                staff, qce.IsRest, qce.DurationKind, qce.IsDotted, qce.IsTiedToNext, qce.StemDirection,
                qce.MinStaffStep, qce.MaxStaffStep, qce.BeamGroupId, stemX, stemStartY, stemEndY, qce.StartTimeMs, noteStart, nCount)
            {
                DotX = dotX
            };
        }
    }

    private void BuildStaffBeams(IReadOnlyList<QuantizedBeamGroup> srcBeams, StaffKind staff, int localEvtStart, float s, ref int beamWrite, out int beamStartOut)
    {
        float staffBottomY = staff == StaffKind.Treble ? 4f * s : 15.5f * s;
        beamStartOut = beamWrite;
        for (int b = 0; b < srcBeams.Count; b++)
        {
            QuantizedBeamGroup bg = srcBeams[b];
            int firstIdx = localEvtStart + bg.FirstEventIndex;
            int lastIdx = localEvtStart + bg.LastEventIndex;
            float x1 = _renderEvents[firstIdx].StemX;
            float x2 = _renderEvents[lastIdx].StemX;
            float y1 = _renderEvents[firstIdx].StemEndY;
            float y2 = _renderEvents[lastIdx].StemEndY;
            float maxSlope = 0.8f * s;
            if (Math.Abs(y2 - y1) > maxSlope)
            {
                float mid = (y1 + y2) * 0.5f;
                float sign = y2 >= y1 ? 1f : -1f;
                y1 = mid - (sign * maxSlope * 0.5f);
                y2 = mid + (sign * maxSlope * 0.5f);
            }
            float minStemLen = bg.MaxBeamCount >= 3 ? 3.5f * s : 2.75f * s;
            float shiftY = 0f;
            float invSpan = Math.Abs(x2 - x1) < 0.01f ? 0f : 1f / (x2 - x1);
            for (int e = firstIdx; e <= lastIdx; e++)
            {
                RenderEvent ev = _renderEvents[e];
                float beamY = y1 + ((y2 - y1) * ((ev.StemX - x1) * invSpan));
                float reqY = bg.StemDirection == StemDirection.Up
                    ? staffBottomY - (ev.MaxStaffStep * 0.5f * s) - minStemLen
                    : staffBottomY - (ev.MinStaffStep * 0.5f * s) + minStemLen;
                if ((bg.StemDirection == StemDirection.Up && beamY + shiftY > reqY) || (bg.StemDirection != StemDirection.Up && beamY + shiftY < reqY))
                {
                    shiftY = reqY - beamY;
                }
            }
            y1 += shiftY;
            y2 += shiftY;
            for (int e = firstIdx; e <= lastIdx; e++)
            {
                _renderEvents[e].StemEndY = y1 + ((y2 - y1) * ((_renderEvents[e].StemX - x1) * invSpan));
            }
            _renderBeams[beamWrite++] = new RenderBeam(firstIdx, lastIdx, bg.MaxBeamCount, bg.StemDirection, x1, y1, x2, y2);
        }
    }

    private void ResolveStaffTieTargets(int measureIndex, int start, int count, bool isTreble)
    {
        for (int i = 0; i < count; i++)
        {
            int idx = start + i;
            if (!_renderEvents[idx].IsTiedToNext)
            {
                continue;
            }
            RenderEvent srcEv = _renderEvents[idx];
            int firstMatchedEvt = -1;
            int nextStart = 0;
            int nextCount = 0;
            if (measureIndex + 1 < _measureLayouts.Length)
            {
                MeasureLayout nextMl = _measureLayouts[measureIndex + 1];
                nextStart = isTreble ? nextMl.TrebleEventStart : nextMl.BassEventStart;
                nextCount = isTreble ? nextMl.TrebleEventCount : nextMl.BassEventCount;
            }

            for (int n = 0; n < srcEv.NoteCount; n++)
            {
                ref RenderNote srcNote = ref _renderNotes[srcEv.NoteStart + n];
                int matchedEvt = FindTieTargetEventForNote(srcNote, idx + 1, start + count, nextStart, nextStart + nextCount);
                srcNote.IsTiedToNext = matchedEvt >= 0;
                srcNote.TieTargetEventIndex = matchedEvt;
                if (firstMatchedEvt < 0 && matchedEvt >= 0)
                {
                    firstMatchedEvt = matchedEvt;
                }
            }
            _renderEvents[idx].TieTargetEventIndex = firstMatchedEvt;
        }
    }

    private int FindTieTargetEventForNote(in RenderNote srcNote, int sameMeasureBegin, int sameMeasureEnd, int nextMeasureBegin, int nextMeasureEnd)
    {
        for (int cand = sameMeasureBegin; cand < sameMeasureEnd; cand++)
        {
            RenderEvent dstEv = _renderEvents[cand];
            if (dstEv.IsRest)
            {
                continue;
            }
            for (int m = 0; m < dstEv.NoteCount; m++)
            {
                RenderNote dst = _renderNotes[dstEv.NoteStart + m];
                if (dst.SongNoteIndex == srcNote.SongNoteIndex && dst.MidiNoteNumber == srcNote.MidiNoteNumber)
                {
                    return cand;
                }
            }
        }
        for (int cand = nextMeasureBegin; cand < nextMeasureEnd; cand++)
        {
            RenderEvent dstEv = _renderEvents[cand];
            if (dstEv.IsRest)
            {
                continue;
            }
            for (int m = 0; m < dstEv.NoteCount; m++)
            {
                RenderNote dst = _renderNotes[dstEv.NoteStart + m];
                if (dst.SongNoteIndex == srcNote.SongNoteIndex && dst.MidiNoteNumber == srcNote.MidiNoteNumber)
                {
                    return cand;
                }
            }
        }
        return -1;
    }

    private void DisposeStaticPictures()
    {
        SkiaRenderCache.DisposeAndNull(ref _stickyHeaderPicture);
        _chunkCache?.DisposeAll();
        _chunkCache = null;
        _headerPictureLayoutVersion = -1;
    }
}
