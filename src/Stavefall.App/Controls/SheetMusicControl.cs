using System.Buffers;
using System.Globalization;
using System.Numerics;
using SkiaSharp;
using Stavefall.App.Theming;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App.Controls;

/// <summary>Pure Skia zero-per-frame-allocation renderer for a grand staff (Treble and Bass) with Bravura SMuFL notation.</summary>
public sealed class SheetMusicRenderer : IDisposable
{
    private const int MeasuresPerChunk = 2, MaxLoggedWorkerFailures = 3, MaxSheetPointerSlots = 4, MaxCachedCountdownSeconds = 10;
    internal const int MaxRetainedChunks = 48;
    private const float CanonicalStaffSpace = 9.5f, MinUserZoom = 0.60f, MaxUserZoom = 2.25f;

    private static int s_loggedWorkerFailures;
    private static readonly string[] ReadyCountdownStrings = CreateReadyCountdownStrings();
    private static readonly string[] WaitStartKeyStrings = CreateWaitStartKeyStrings();
    private static readonly int[] TrebleSharpSteps = [8, 5, 9, 6, 3, 7, 4], BassSharpSteps = [6, 3, 7, 4, 1, 5, 2];
    private static readonly int[] TrebleFlatSteps = [4, 7, 3, 6, 2, 5, 1], BassFlatSteps = [2, 5, 1, 4, 0, 3, -1];
    private static readonly int[] RequiredSmuflCodepoints =
    [
        0xE000, 0xE050, 0xE062, 0xE080, 0xE081, 0xE082, 0xE083, 0xE084, 0xE085, 0xE086, 0xE087, 0xE088, 0xE089,
        0xE0A2, 0xE0A3, 0xE0A4, 0xE1E7, 0xE240, 0xE241, 0xE242, 0xE243, 0xE244, 0xE245, 0xE260, 0xE261, 0xE262,
        0xE4E3, 0xE4E4, 0xE4E5, 0xE4E6, 0xE4E7, 0xE4E8
    ];

    private sealed class ScoreLayoutSnapshot : IDisposable
    {
        private int _refCount = 1;
        public required int LayoutVersion
        {
            get; init;
        }
        public required float StaffSpace
        {
            get; init;
        }
        public required MeasureLayout[] Measures
        {
            get; init;
        }
        public required RenderEvent[] Events
        {
            get; init;
        }
        public required RenderNote[] Notes
        {
            get; init;
        }
        public required RenderBeam[] Beams
        {
            get; init;
        }
        public required SkiaRenderCache.CachedTextBlob[] BarNumBlobs
        {
            get; init;
        }

        public bool TryAddRef()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _refCount);
                if (cur <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                SkiaRenderCache.DisposeBlobArray(BarNumBlobs);
            }
        }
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
        public int ActiveWorkers, ResidentCount;
        public long AccessSequence;
        private int _refsReleased, _workersStarted;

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
            catch (ObjectDisposedException) { }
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

    private readonly record struct CachedWrongMarker(int NoteNumber, double SongTimeMs, float DocX, float Y, float StaffBottomY, int Step);

    private readonly record struct MeasureLayout(
        int BarNumber, float StartX, float EndX, float ContentStartX, float ContentWidth,
        int SlotsPerMeasure, float BeatZeroX, double LastNoteFraction, float LastNoteX,
        double StartTimeMs, double EndTimeMs, int Numerator, int Denominator, bool ShowTimeSignature,
        sbyte KeyFifths, sbyte PreviousKeyFifths, bool ShowKeySignature,
        int TrebleEventStart, int TrebleEventCount, int BassEventStart, int BassEventCount,
        int TrebleBeamStart, int TrebleBeamCount, int BassBeamStart, int BassBeamCount);

    private struct RenderEvent
    {
        public StaffKind Staff;
        public bool IsRest, IsDotted, IsTiedToNext;
        public NoteDurationKind DurationKind;
        public StemDirection StemDirection;
        public int MinStaffStep, MaxStaffStep, BeamGroupId, NoteStart, NoteCount, TieTargetEventIndex;
        public float CenterX, StemX, StemStartY, StemEndY;
        public double StartTimeMs;
    }

    private struct RenderNote
    {
        public int SongNoteIndex, MidiNoteNumber, StaffStep;
        public byte Fingering;
        public HandAssignment Hand;
        public AccidentalKind Accidental;
        public bool NeedsSecondDisplacement, IsTiedToNext;
        public float HeadX, HeadY, AccidentalX, LabelX;
    }

    private readonly record struct EventLayoutMetrics(
        int StartSlot,
        bool IsRest,
        bool IsWholeMeasureRest,
        bool HasTopZoneInk,
        float LeftExtent,
        float PrefixLeftExtent,
        float RightExtent,
        float TopZoneLeftExtent);

    internal readonly record struct KeySignatureRenderPlan(
        int NaturalCount,
        int AccidentalCount,
        bool NaturalsFirst,
        sbyte NaturalFifths,
        int NaturalStartIndex,
        sbyte AccidentalFifths);

    internal readonly record struct SheetMusicAccessibilitySnapshot(
        bool HasScore,
        string SongTitle,
        sbyte KeyFifths,
        bool KeyIsMinor,
        int TimeNumerator,
        int TimeDenominator,
        int CurrentBarNumber,
        int MeasureCount,
        PracticeHand ActiveHand,
        PracticeMode Mode,
        bool IsWaitingForChord,
        bool IsReadyCountdown = false,
        int ReadyCountdownRemainingSeconds = 0,
        bool IsWaitingForStartKey = false,
        int WaitStartKeyTargetCount = 0,
        int WaitStartKeyPitch = -1);

    private readonly record struct RenderBeam(int FirstEventIndex, int LastEventIndex, int MaxBeamCount, StemDirection StemDirection, float StartX, float StartY, float EndX, float EndY);
    private struct SheetPointerSlot
    {
        public int PointerId; public double LastX, LastY;
    }

    private readonly Action? _onInvalidate;
    private readonly Lock _drawSync = new();
    private readonly SkiaRenderCache.CachedTextBlob[] _noteNameBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _flatNoteNameBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _wrongNoteBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly SkiaRenderCache.CachedTextBlob[] _fingeringBlobs = new SkiaRenderCache.CachedTextBlob[6];
    private readonly SkiaRenderCache.CachedTextBlob[] _readyCountdownBlobs = new SkiaRenderCache.CachedTextBlob[MaxCachedCountdownSeconds + 1];
    private readonly SkiaRenderCache.CachedTextBlob[] _waitStartKeyBlobs = new SkiaRenderCache.CachedTextBlob[128];
    private readonly CachedWrongMarker[] _cachedWrongMarkers = new CachedWrongMarker[PracticeRenderSnapshot.MaxWrongNoteMarkers];
    private readonly SheetPointerSlot[] _activePointers = new SheetPointerSlot[MaxSheetPointerSlots];

    private SkiaRenderCache.CachedTextBlob _noSongBlob, _waitingBlob, _waitStartChordBlob, _waitStartGenericBlob;
    private MeasureLayout[] _measureLayouts = [];
    private RenderEvent[] _renderEvents = [];
    private RenderNote[] _renderNotes = [];
    private RenderBeam[] _renderBeams = [];

    private int _lastCursorMeasureIdx, _cachedWrongMarkerCount, _cachedTotalWrongCount = -1, _cachedWrongMarkersLayoutVersion = -1, _wrongMarkerMeasureHint, _layoutVersion;
    private int _headerPictureLayoutVersion = -1, _purgeGrContextPending, _layoutRebuildCount, _chunkCacheRebuildCount, _activePointerCount;
    private ScoreLayoutSnapshot? _currentLayoutSnapshot;
    private SKPicture? _stickyHeaderPicture;
    private ChunkCacheState? _chunkCache;
    private bool _scoreBlobsWarmed, _isDarkTheme, _showNoteNames = true, _showFingerings = true, _showsWaitingPill = true, _resourcesReady;
    private CanvasTheme _theme = CanvasTheme.Light;
    private CanvasTheme? _headerPictureTheme;
    private ContrastColors? _contrast;
    private PracticeEngine? _engine;
    private QuantizedScore? _cachedScore, _cachedWrongMarkersScore;
    private IReadOnlyDictionary<int, byte>? _testNoteFingerings;
    private ulong _scorePitchMaskLo, _scorePitchMaskHi;
    private SKColor _rightHandColor = new(0x25, 0x63, 0xEB), _leftHandColor = new(0x16, 0xA3, 0x4A);
    private float _manualScrollOffsetX, _userZoom = 1.0f, _cachedUserZoom = 1.0f, _pinchStartZoom = 1.0f;
    private double _pinchStartDistance;
    private float _cachedWidth = -1f, _cachedHeight = -1f, _cachedStaffSpace = -1f, _renderScale = 1f;
    private float _trebleTopY, _trebleBottomY, _bassTopY, _bassBottomY, _headerWidth, _totalDocWidth;
    private float _braceOriginX = 4f, _systemLineX = 12f, _clefX = 16f, _keySigStartX = 44f;
    private SheetGlyphSet? _glyphs;
    private SkiaRenderCache.SkiaPaintBundle? _uiPaints;
    private SKFont? _noteNameFont, _fingeringFont, _bannerFont;

    /// <summary>Initializes a new instance of <see cref="SheetMusicRenderer"/>.</summary>
    public SheetMusicRenderer(Action? onInvalidate = null) => _onInvalidate = onInvalidate;

    private void InvalidateVisual() => _onInvalidate?.Invoke();

    internal void PurgeGpuContextIfPending(GRContext? gr)
    {
        if (Interlocked.Exchange(ref _purgeGrContextPending, 0) != 0)
        {
            gr?.PurgeUnlockedResources(false);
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

    /// <summary>
    /// Gets or sets a value indicating whether the "Waiting for chord" pill is drawn. Split view turns it off because the
    /// falling-notes area below already shows it.
    /// </summary>
    public bool ShowsWaitingPill
    {
        get
        {
            lock (_drawSync)
            {
                return _showsWaitingPill;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _showsWaitingPill != value;
                _showsWaitingPill = value;
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether pitch names are drawn beside noteheads.</summary>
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
                        _scoreBlobsWarmed = false;
                    }
                    if (_resourcesReady && _cachedStaffSpace > 0f && _cachedScore is not null)
                    {
                        RebuildScoreLayout();
                    }
                }
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether finger numbers (1–5) are drawn for notes with fingering annotations.</summary>
    public bool ShowFingerings
    {
        get
        {
            lock (_drawSync)
            {
                return _showFingerings;
            }
        }
        set
        {
            bool changed;
            lock (_drawSync)
            {
                changed = _showFingerings != value;
                _showFingerings = value;
            }
            if (changed)
            {
                InvalidateVisual();
            }
        }
    }

    /// <summary>Gets or sets the hex color used for right-hand notes.</summary>
    public string RightHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _rightHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _rightHandColor, value, _onInvalidate);
    }

    /// <summary>Gets or sets the hex color used for left-hand notes.</summary>
    public string LeftHandHexColor
    {
        get => SkiaRenderCache.GetHexColorLocked(_drawSync, ref _leftHandColor);
        set => SkiaRenderCache.SetHexColorLocked(_drawSync, ref _leftHandColor, value, _onInvalidate);
    }

    internal int LayoutRebuildCountForTest
    {
        get
        {
            lock (_drawSync)
            {
                return _layoutRebuildCount;
            }
        }
    }
    internal int ChunkCacheRebuildCountForTest
    {
        get
        {
            lock (_drawSync)
            {
                return _chunkCacheRebuildCount;
            }
        }
    }
    internal float UserZoomForTest
    {
        get
        {
            lock (_drawSync)
            {
                return _userZoom;
            }
        }
    }
    internal float ManualScrollOffsetXForTest
    {
        get
        {
            lock (_drawSync)
            {
                return _manualScrollOffsetX;
            }
        }
    }

    internal int RecordedChunkCountForTest
    {
        get
        {
            ChunkCacheState? cache;
            lock (_drawSync)
            {
                cache = _chunkCache;
            }
            if (cache is null)
            {
                return 0;
            }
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

    /// <summary>Binds the control to a <see cref="PracticeEngine"/> instance.</summary>
    public void SetEngine(PracticeEngine? engine)
    {
        bool changed;
        lock (_drawSync)
        {
            changed = !ReferenceEquals(_engine, engine);
            if (changed)
            {
                _engine = engine;
                _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
                _cachedTotalWrongCount = -1;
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
            _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
            _cachedTotalWrongCount = -1;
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
                _activePointers[_activePointerCount++] = new SheetPointerSlot { PointerId = pointerId, LastX = x, LastY = y };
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
    public bool HandlePointerReleased(int pointerId) => RemovePointerSlot(pointerId);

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
    public void Dispose() => DisposeResources();

    internal void ResetUserPan()
    {
        lock (_drawSync)
        {
            _manualScrollOffsetX = 0f;
        }
        InvalidateVisual();
    }
    internal void RequestGpuCachePurge()
    {
        Interlocked.Exchange(ref _purgeGrContextPending, 1);
        InvalidateVisual();
    }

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

    internal void SetNoteFingeringsForTest(IReadOnlyDictionary<int, byte>? fingerings)
    {
        lock (_drawSync)
        {
            _testNoteFingerings = fingerings;
            if (_resourcesReady && _cachedStaffSpace > 0f && _cachedScore is not null)
            {
                RebuildScoreLayout();
            }
        }
        InvalidateVisual();
    }

    internal static KeySignatureRenderPlan ComputeKeySignaturePlan(sbyte prevFifths, sbyte newFifths)
    {
        int prev = Math.Clamp((int)prevFifths, -7, 7);
        int cur = Math.Clamp((int)newFifths, -7, 7);
        if (cur == 0 && prev != 0)
        {
            return new KeySignatureRenderPlan(Math.Abs(prev), 0, NaturalsFirst: true, (sbyte)prev, 0, 0);
        }
        if (prev > 0 && cur > 0 && cur < prev)
        {
            return new KeySignatureRenderPlan(prev - cur, cur, NaturalsFirst: false, (sbyte)prev, cur, (sbyte)cur);
        }
        if (prev < 0 && cur < 0 && cur > prev)
        {
            return new KeySignatureRenderPlan(Math.Abs(prev) - Math.Abs(cur), Math.Abs(cur), NaturalsFirst: false, (sbyte)prev, Math.Abs(cur), (sbyte)cur);
        }
        if ((prev > 0 && cur < 0) || (prev < 0 && cur > 0))
        {
            return new KeySignatureRenderPlan(Math.Abs(prev), Math.Abs(cur), NaturalsFirst: true, (sbyte)prev, 0, (sbyte)cur);
        }
        return new KeySignatureRenderPlan(0, Math.Abs(cur), NaturalsFirst: false, 0, 0, (sbyte)cur);
    }

    internal SheetMusicAccessibilitySnapshot GetAccessibilitySnapshot()
    {
        lock (_drawSync)
        {
            QuantizedScore? score = _cachedScore;
            PracticeRenderSnapshot? snapshot = _engine?.Snapshot;
            int barIdx = snapshot is not null && _measureLayouts.Length > 0
                ? Math.Clamp(snapshot.CurrentBarNumber - 1, 0, _measureLayouts.Length - 1)
                : 0;
            bool hasMeasures = score is { Measures.Count: > 0 };
            QuantizedMeasure? qm = hasMeasures ? score!.Measures[Math.Clamp(barIdx, 0, score.Measures.Count - 1)] : null;
            return new SheetMusicAccessibilitySnapshot(
                HasScore: score is not null,
                SongTitle: score?.Title ?? string.Empty,
                KeyFifths: qm?.KeyFifths ?? score?.InitialKeyFifths ?? 0,
                KeyIsMinor: qm?.KeyIsMinor ?? false,
                TimeNumerator: qm?.Numerator ?? snapshot?.ActiveTimeSignatureNumerator ?? 4,
                TimeDenominator: qm?.Denominator ?? snapshot?.ActiveTimeSignatureDenominator ?? 4,
                CurrentBarNumber: snapshot?.CurrentBarNumber ?? (qm?.BarNumber ?? 1),
                MeasureCount: score?.Measures.Count ?? 0,
                ActiveHand: snapshot?.Hand ?? PracticeHand.Both,
                Mode: snapshot?.Mode ?? PracticeMode.PlayAlong,
                IsWaitingForChord: snapshot?.IsWaitingForChord ?? false,
                IsReadyCountdown: snapshot?.IsReadyCountdown ?? false,
                ReadyCountdownRemainingSeconds: snapshot?.ReadyCountdownRemainingSeconds ?? 0,
                IsWaitingForStartKey: snapshot?.IsWaitingForStartKey ?? false,
                WaitStartKeyTargetCount: snapshot?.WaitStartKeyTargetCount ?? 0,
                WaitStartKeyPitch: snapshot?.WaitStartKeyPitch ?? -1);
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

    private bool RemovePointerSlot(int pointerId)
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

    private void UpdatePinchStartLocked()
    {
        if (_activePointerCount == 2)
        {
            _pinchStartDistance = Math.Max(
                1.0,
                ComputeDistance(
                    _activePointers[0].LastX,
                    _activePointers[0].LastY,
                    _activePointers[1].LastX,
                    _activePointers[1].LastY));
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

    private static double ComputeDistance(double ax, double ay, double bx, double by) => Math.Sqrt(Math.Pow(ax - bx, 2) + Math.Pow(ay - by, 2));

    private void DrawFrameCore(SKCanvas canvas, float width, float height)
    {
        EnsureResources();
        EnsureLayout(width, height);
        if (!_scoreBlobsWarmed)
        {
            WarmScorePitchBlobs();
        }

        SKColor bg = _theme.Color(0xFF1F1F1F, 0xFFFFFFFF);
        _uiPaints!.FillSharp.Color = bg;
        canvas.DrawRect(0f, 0f, width, height, _uiPaints.FillSharp);

        float s = _cachedStaffSpace, scale = _renderScale, scaledHeight = height / scale, rightMarginX = Math.Max(_headerWidth + 40f, width / scale - 8f);
        if (_cachedScore is null || _measureLayouts.Length == 0)
        {
            EnsureStaticPictures(s, 0);
            canvas.Save();
            if (Math.Abs(scale - 1f) > 0.0001f)
            {
                canvas.Scale(scale, scale);
            }
            DrawStickyHeaderOverlay(canvas, s, rightMarginX, scaledHeight, bg);
            if (_noSongBlob.Blob is not null)
            {
                _uiPaints.FillAa.Color = _theme.Color(0xFFC5C5C5, 0xFF616161);
                canvas.DrawText(_noSongBlob.Blob, _headerWidth + (rightMarginX - _headerWidth) * 0.5f - _noSongBlob.MidX, (_trebleBottomY + _bassTopY) * 0.5f - _noSongBlob.MidY, _uiPaints.FillAa);
            }

            canvas.Restore();
            return;
        }

        PracticeRenderSnapshot? snapshot = _engine?.Snapshot;
        double currentMs = snapshot?.CurrentSongMs ?? 0.0;
        int cursorMeasureIdx = FindMeasureIndexAtSongMs(currentMs, ref _lastCursorMeasureIdx);
        float cursorDocX = ComputeDocXAtSongMs(cursorMeasureIdx, currentMs);
        float cameraDocX = ComputeCameraDocXAtSongMs(cursorMeasureIdx, currentMs);

        float viewportW = Math.Max(40f, rightMarginX - _headerWidth), maxScroll = Math.Max(0f, _totalDocWidth - viewportW);
        float scrollX = Math.Clamp(Math.Clamp(cameraDocX - viewportW * 0.28f, 0f, maxScroll) + _manualScrollOffsetX, 0f, maxScroll);
        float worldOffsetX = _headerWidth - scrollX;

        int firstVisible = FindFirstVisibleMeasure(scrollX), lastVisible = FindLastVisibleMeasure(scrollX + viewportW, firstVisible);
        int totalChunks = _measureLayouts.Length > 0 ? (_measureLayouts.Length + MeasuresPerChunk - 1) / MeasuresPerChunk : 0;
        int playheadChunk = totalChunks > 0 && (uint)cursorMeasureIdx < (uint)_measureLayouts.Length
            ? Math.Clamp(cursorMeasureIdx / MeasuresPerChunk, 0, totalChunks - 1)
            : 0;
        EnsureStaticPictures(s, playheadChunk);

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
        DrawVisibleMeasures(canvas, snapshot, firstVisible, lastVisible, playheadChunk, worldOffsetX, s, bg);
        if (snapshot is not null)
        {
            DrawWrongNoteMarkers(canvas, snapshot, scrollX, viewportW, worldOffsetX, s);
        }

        float cursorScreenX = worldOffsetX + cursorDocX;
        if (cursorScreenX >= _headerWidth - 2f && cursorScreenX <= rightMarginX + 2f)
        {
            _uiPaints.StrokeSharp.Color = snapshot is { IsWaitingForChord: true } || snapshot is { IsWaitingForStartKey: true }
                ? _theme.Color(0xEBFCE100, 0xEB9D5D00)
                : _theme.Color(0xE1FF99A4, 0xE1C42B1C);
            _uiPaints.StrokeSharp.StrokeWidth = 2.2f;
            float topY = _trebleTopY - 1.5f * s;
            canvas.DrawLine(cursorScreenX, topY, cursorScreenX, _bassBottomY + 1.5f * s, _uiPaints.StrokeSharp);
            canvas.DrawCircle(cursorScreenX, topY, 3.5f, _uiPaints.StrokeSharp);
        }

        if (snapshot is { MissFlashIntensity: > 0.02f, LastWrongNoteNumber: >= 0 and < 128 })
        {
            DrawFadingWrongGhost(canvas, snapshot, cursorMeasureIdx, cursorScreenX, s);
        }
        canvas.Restore();
        DrawStickyHeaderOverlay(canvas, s, -1f, scaledHeight, bg);
        canvas.Restore();
        if (snapshot is not null)
        {
            DrawStatusPills(canvas, snapshot, width);
        }
    }

    private void DrawStickyHeaderOverlay(SKCanvas canvas, float s, float rightMarginX, float scaledHeight, SKColor bg)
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
            DrawStickyHeaderAt(canvas, s, _trebleTopY);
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
            float devTop = MathF.Round(m.TransY + trebleTopY * m.ScaleY) - halfY;
            float devBot = MathF.Round(m.TransY + bassBottomY * m.ScaleY) + (linePxH - halfY);
            float snappedLogicalTop = (devTop - m.TransY) / m.ScaleY;
            float snappedLogicalBot = (devBot - m.TransY) / m.ScaleY;
            SkiaRenderCache.DrawSnappedVerticalBar(canvas, logicalX, snappedLogicalTop, snappedLogicalBot, strokePx, fillPaint);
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
        float bassTopY = trebleTopY + 11.5f * s;
        if (m.SkewX == 0f && m.SkewY == 0f)
        {
            int linePxH = SkiaRenderCache.ComputeSnappedStrokePx(MathF.Abs(m.ScaleY), 1f), halfY = linePxH >> 1;
            float devStart = MathF.Round(m.TransX + startX * m.ScaleX), devW = MathF.Round(m.TransX + endX * m.ScaleX) - devStart;
            if (devW <= 0f)
            {
                return;
            }
            _uiPaints!.FillSharp.Color = lineColor;
            canvas.Save();
            canvas.ResetMatrix();
            for (int line = 0; line < 5; line++)
            {
                canvas.DrawRect(devStart, MathF.Round(m.TransY + (trebleTopY + line * s) * m.ScaleY) - halfY, devW, linePxH, _uiPaints.FillSharp);
                canvas.DrawRect(devStart, MathF.Round(m.TransY + (bassTopY + line * s) * m.ScaleY) - halfY, devW, linePxH, _uiPaints.FillSharp);
            }

            canvas.Restore();
            return;
        }

        _uiPaints!.StrokeSharp.Color = lineColor;
        _uiPaints.StrokeSharp.StrokeWidth = 1f;
        for (int line = 0; line < 5; line++)
        {
            canvas.DrawLine(startX, trebleTopY + line * s, endX, trebleTopY + line * s, _uiPaints.StrokeSharp);
            canvas.DrawLine(startX, bassTopY + line * s, endX, bassTopY + line * s, _uiPaints.StrokeSharp);
        }
    }

    private void DrawStickyHeaderAt(SKCanvas canvas, float s, float trebleTopY)
    {
        float trebleBottomY = trebleTopY + 4f * s, bassBottomY = trebleTopY + 15.5f * s;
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
            canvas.DrawText(g.FClef.Blob, _clefX, bassBottomY - 3f * s, _uiPaints.FillAa);
        }
        sbyte fifths = _cachedScore?.InitialKeyFifths ?? 0;
        if (fifths != 0)
        {
            DrawKeySignatureGlyphs(canvas, _keySigStartX, fifths, false, s, trebleBottomY, bassBottomY, g, _uiPaints.FillAa);
        }
    }

    private static void DrawKeySignatureGlyphs(SKCanvas canvas, float startX, sbyte fifths, bool isCancellation, float s, float trebleBottomY, float bassBottomY, SheetGlyphSet g, SKPaint fillAa) =>
        _ = DrawKeySignatureGlyphRange(canvas, startX, fifths, 0, Math.Min(7, Math.Abs((int)fifths)), isCancellation, s, trebleBottomY, bassBottomY, g, fillAa);

    private static float DrawKeySignatureGlyphRange(SKCanvas canvas, float startX, sbyte fifths, int startIndex, int count, bool isCancellation, float s, float trebleBottomY, float bassBottomY, SheetGlyphSet g, SKPaint fillAa)
    {
        if (fifths == 0 || count <= 0)
        {
            return 0f;
        }
        SkiaRenderCache.CachedTextBlob blob = isCancellation ? g.Natural : fifths > 0 ? g.Sharp : g.Flat;
        if (blob.Blob is null)
        {
            return 0f;
        }
        int endIndex = Math.Min(7, startIndex + count);
        int drawn = Math.Max(0, endIndex - startIndex);
        if (drawn == 0)
        {
            return 0f;
        }
        int[] tSteps = fifths > 0 ? TrebleSharpSteps : TrebleFlatSteps, bSteps = fifths > 0 ? BassSharpSteps : BassFlatSteps;
        float stepX = Math.Max(blob.AdvanceX + 0.15f * s, 1.05f * s);
        for (int i = 0; i < drawn; i++)
        {
            int stepIdx = startIndex + i;
            float x = startX + i * stepX;
            canvas.DrawText(blob.Blob, x, trebleBottomY - tSteps[stepIdx] * 0.5f * s, fillAa);
            canvas.DrawText(blob.Blob, x, bassBottomY - bSteps[stepIdx] * 0.5f * s, fillAa);
        }
        return drawn * stepX;
    }

    private void DrawLoopHighlight(SKCanvas canvas, PracticeRenderSnapshot snapshot, int firstVisible, int lastVisible, float worldOffsetX, float s)
    {
        float topY = _trebleTopY - 1.5f * s, botY = _bassBottomY + 1.5f * s;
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
            float x1 = worldOffsetX + ml.StartX, x2 = worldOffsetX + ml.EndX;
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

    private void DrawVisibleMeasures(SKCanvas canvas, PracticeRenderSnapshot? snapshot, int firstVisible, int lastVisible, int playheadChunk, float worldOffsetX, float s, SKColor bg)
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
                    int mStart = c * MeasuresPerChunk, mEnd = Math.Min(_measureLayouts.Length - 1, mStart + MeasuresPerChunk - 1);
                    if (Interlocked.CompareExchange(ref chunkCache.ClaimStates[c], 1, 0) == 0)
                    {
                        SKPicture? recorded = null;
                        bool stored = false, claimResolved = false;
                        try
                        {
                            using var rec = new SKPictureRecorder();
                            recorded = RecordChunkPicture(rec, chunkCache.Layout, chunkCache.Glyphs, _uiPaints!, mStart, mEnd, _theme);
                            lock (chunkCache.Sync)
                            {
                                if (chunkCache.Disposed || chunkCache.Pictures[c] is not null)
                                {
                                    chunkPic = chunkCache.Disposed ? null : chunkCache.Pictures[c];
                                    if (chunkCache.Pictures[c] is null)
                                    {
                                        Volatile.Write(ref chunkCache.ClaimStates[c], 0);
                                    }
                                }
                                else
                                {
                                    Volatile.Write(ref chunkCache.Pictures[c], recorded);
                                    Volatile.Write(ref chunkCache.ClaimStates[c], 2);
                                    chunkCache.ResidentCount++;
                                    EvictDistantChunksLocked(chunkCache, firstChunk, lastChunk, playheadChunk);
                                    chunkPic = recorded;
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
                                lock (chunkCache.Sync)
                                {
                                    if (chunkCache.Pictures[c] is null)
                                    {
                                        Volatile.Write(ref chunkCache.ClaimStates[c], 0);
                                    }
                                }
                            }
                        }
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
                MeasureLayout ml = _measureLayouts[m];
                float barStroke = m == _measureLayouts.Length - 1 ? 2.2f : 1.2f;
                DrawGrandStaffVerticalBarSnapped(canvas, worldOffsetX + ml.EndX, _trebleTopY, _bassBottomY, barStroke, _uiPaints.FillSharp);
            }
        }

        ReadOnlySpan<NoteGrade> grades = snapshot is not null ? snapshot.NoteGrades : default;
        ReadOnlySpan<bool> waitTargets = snapshot is not null ? snapshot.WaitTargetKeys : default, waitSatisfied = snapshot is not null ? snapshot.WaitSatisfiedKeys : default;
        PracticeHand activeHand = snapshot?.Hand ?? PracticeHand.Both;
        bool isGraded = snapshot is { Mode: not PracticeMode.Listen }, isWaiting = snapshot is { IsWaitingForChord: true } || snapshot is { IsWaitingForStartKey: true }, hasGlyphColor = false;
        double waitTimeMs = snapshot is { IsWaitingForStartKey: true } ? snapshot.WaitStartKeyTimeMs : (snapshot?.WaitChordTimeMs ?? 0.0);
        SKColor lastGlyphColor = default;

        int dynFirst = Math.Max(0, firstVisible - 1);
        int dynLast = Math.Min(_measureLayouts.Length - 1, lastVisible + 1);
        for (int m = dynFirst; m <= dynLast; m++)
        {
            MeasureLayout ml = _measureLayouts[m];
            DrawDynamicStaffEvents(canvas, ml.TrebleEventStart, ml.TrebleEventCount, ml.KeyFifths, worldOffsetX, _trebleTopY, s, inkColor, bg, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaiting, waitTimeMs, ref lastGlyphColor, ref hasGlyphColor);
            DrawDynamicStaffEvents(canvas, ml.BassEventStart, ml.BassEventCount, ml.KeyFifths, worldOffsetX, _trebleTopY, s, inkColor, bg, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaiting, waitTimeMs, ref lastGlyphColor, ref hasGlyphColor);
        }
    }

    private void EnsureStaticPictures(float s, int startChunkHint)
    {
        if (_stickyHeaderPicture is null || _headerPictureLayoutVersion != _layoutVersion || !ReferenceEquals(_headerPictureTheme, _theme))
        {
            SkiaRenderCache.DisposeAndNull(ref _stickyHeaderPicture);
            _headerPictureLayoutVersion = _layoutVersion;
            _headerPictureTheme = _theme;
            using var headerRec = new SKPictureRecorder();
            DrawStickyHeaderAt(headerRec.BeginRecording(new SKRect(0f, -3f * s, _headerWidth + 4f, 18.5f * s)), s, 0f);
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

    private static SKPicture RecordChunkPicture(SKPictureRecorder rec, ScoreLayoutSnapshot layout, SheetGlyphSet glyphs, SkiaRenderCache.SkiaPaintBundle paints, int mStart, int mEnd, CanvasTheme theme)
    {
        float s = layout.StaffSpace, padY = Math.Max(220f, 24f * s);
        SKCanvas recCanvas = rec.BeginRecording(new SKRect(layout.Measures[mStart].StartX - 64f, -padY, layout.Measures[mEnd].EndX + 64f, 15.5f * s + padY));
        RecordMeasureRangeCore(recCanvas, layout, glyphs, paints, mStart, mEnd, theme);
        return rec.EndRecording();
    }

    private static void EvictDistantChunksLocked(ChunkCacheState state, int firstVisibleChunk, int lastVisibleChunk, int playheadChunk)
    {
        if (state.Pictures.Length <= MaxRetainedChunks || state.ResidentCount <= MaxRetainedChunks)
        {
            return;
        }
        int guardLo = firstVisibleChunk - 2, guardHi = lastVisibleChunk + 2;
        while (state.ResidentCount > MaxRetainedChunks)
        {
            int bestIdx = -1, bestDist = -1;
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
        int chunkCount = state.Pictures.Length, workerCount = Math.Clamp(Environment.ProcessorCount, 1, 2);
        int normalizedStart = chunkCount > 0 ? ((startChunkHint % chunkCount) + chunkCount) % chunkCount : 0, maxSteps = Math.Min(chunkCount, MaxRetainedChunks);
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
                        SKPicture? recorded = null;
                        bool stored = false, claimResolved = false;
                        try
                        {
                            int mStart = c * MeasuresPerChunk, mEnd = Math.Min(mCount - 1, mStart + MeasuresPerChunk - 1);
                            recorded = RecordChunkPicture(rec, state.Layout, state.Glyphs, paints, mStart, mEnd, state.Theme);
                            lock (state.Sync)
                            {
                                if (state.Disposed || ct.IsCancellationRequested || state.Pictures[c] is not null || state.ResidentCount >= MaxRetainedChunks)
                                {
                                    if (state.Pictures[c] is null)
                                    {
                                        Volatile.Write(ref state.ClaimStates[c], 0);
                                    }
                                }
                                else
                                {
                                    Volatile.Write(ref state.Pictures[c], recorded);
                                    Volatile.Write(ref state.ClaimStates[c], 2);
                                    state.ResidentCount++;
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
                                    if (state.Pictures[c] is null)
                                    {
                                        Volatile.Write(ref state.ClaimStates[c], 0);
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex) { if (Interlocked.Increment(ref s_loggedWorkerFailures) <= MaxLoggedWorkerFailures) { AppLog.Warn("SheetMusic", "Background notation chunk recording failed.", ex); } }
                finally { state.EndWorker(); }
            });
        }
    }

    private static void RecordMeasureRangeCore(SKCanvas canvas, ScoreLayoutSnapshot layout, SheetGlyphSet g, SkiaRenderCache.SkiaPaintBundle paints, int mStart, int mEnd, CanvasTheme theme)
    {
        float s = layout.StaffSpace, relTrebleBottomY = 4f * s, relBassBottomY = 15.5f * s;
        SKColor inkColor = theme.Color(0xFFE2E8F0, 0xFF0F172A);
        SKColor barNumColor = theme.Color(0xFF94A3B8, 0xFF64748B);
        SKColor restColor = theme.Color(0xFF94A3B8, 0xFF475569);
        SKColor lineColor = theme.Color(0xFF64748B, 0xFF475569);

        for (int m = mStart; m <= mEnd; m++)
        {
            MeasureLayout ml = layout.Measures[m];

            if ((uint)m < (uint)layout.BarNumBlobs.Length && layout.BarNumBlobs[m].Blob is not null)
            {
                paints.FillAa.Color = barNumColor;
                canvas.DrawText(layout.BarNumBlobs[m].Blob, ml.StartX + 4f, -0.9f * s, paints.FillAa);
            }

            float cursorX = ml.StartX + 0.7f * s;
            if (m > 0 && ml.ShowKeySignature)
            {
                KeySignatureRenderPlan plan = ComputeKeySignaturePlan(ml.PreviousKeyFifths, ml.KeyFifths);
                paints.FillAa.Color = inkColor;
                if (plan.NaturalsFirst)
                {
                    cursorX += DrawKeySignatureGlyphRange(canvas, cursorX, plan.NaturalFifths, plan.NaturalStartIndex, plan.NaturalCount, isCancellation: true, s, relTrebleBottomY, relBassBottomY, g, paints.FillAa);
                    if (plan.NaturalCount > 0 && plan.AccidentalCount > 0)
                    {
                        cursorX += 0.35f * s;
                    }
                    cursorX += DrawKeySignatureGlyphRange(canvas, cursorX, plan.AccidentalFifths, 0, plan.AccidentalCount, isCancellation: false, s, relTrebleBottomY, relBassBottomY, g, paints.FillAa);
                }
                else
                {
                    cursorX += DrawKeySignatureGlyphRange(canvas, cursorX, plan.AccidentalFifths, 0, plan.AccidentalCount, isCancellation: false, s, relTrebleBottomY, relBassBottomY, g, paints.FillAa);
                    if (plan.AccidentalCount > 0 && plan.NaturalCount > 0)
                    {
                        cursorX += 0.35f * s;
                    }
                    cursorX += DrawKeySignatureGlyphRange(canvas, cursorX, plan.NaturalFifths, plan.NaturalStartIndex, plan.NaturalCount, isCancellation: true, s, relTrebleBottomY, relBassBottomY, g, paints.FillAa);
                }
                cursorX += 0.5f * s;
            }

            if (ml.ShowTimeSignature)
            {
                paints.FillAa.Color = inkColor;
                for (int staff = 0; staff < 2; staff++)
                {
                    float bottomY = staff == 0 ? relTrebleBottomY : relBassBottomY;
                    DrawTimeSigNumber(canvas, cursorX, bottomY - 3f * s, ml.Numerator, s, g.TimeSigDigits, paints.FillAa);
                    DrawTimeSigNumber(canvas, cursorX, bottomY - 1f * s, ml.Denominator, s, g.TimeSigDigits, paints.FillAa);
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

        for (int b = 0; b < beamCount; b++)
        {
            RenderBeam beam = beams[beamStart + b];
            float dir = beam.StemDirection == StemDirection.Up ? 1f : -1f, beamSpacing = Math.Max(3.2f, 0.72f * s);
            canvas.DrawLine(beam.StartX, beam.StartY, beam.EndX, beam.EndY, paints.StrokeAa);
            for (int level = 2; level <= beam.MaxBeamCount; level++)
            {
                NoteDurationKind minKind = level == 2 ? NoteDurationKind.Sixteenth : NoteDurationKind.ThirtySecond;
                float offsetY = dir * (level - 1) * beamSpacing;
                for (int e = beam.FirstEventIndex; e <= beam.LastEventIndex; e++)
                {
                    RenderEvent ev = events[e];
                    if (ev.DurationKind != minKind && !(level == 2 && ev.DurationKind == NoteDurationKind.ThirtySecond))
                    {
                        continue;
                    }
                    if (e + 1 <= beam.LastEventIndex && (events[e + 1].DurationKind == minKind || (level == 2 && events[e + 1].DurationKind == NoteDurationKind.ThirtySecond)))
                    {
                        canvas.DrawLine(ev.StemX, InterpolateBeamY(beam, ev.StemX) + offsetY, events[e + 1].StemX, InterpolateBeamY(beam, events[e + 1].StemX) + offsetY, paints.StrokeAa);
                    }
                    else if (e == beam.FirstEventIndex || !(events[e - 1].DurationKind == minKind || (level == 2 && events[e - 1].DurationKind == NoteDurationKind.ThirtySecond)))
                    {
                        float sx = ev.StemX, stubX = e == beam.LastEventIndex ? sx - Math.Max(5f, 1.1f * s) : sx + Math.Max(5f, 1.1f * s);
                        canvas.DrawLine(sx, InterpolateBeamY(beam, sx) + offsetY, stubX, InterpolateBeamY(beam, stubX) + offsetY, paints.StrokeAa);
                    }
                }
            }
        }

        for (int i = 0; i < evtCount; i++)
        {
            RenderEvent ev = events[evtStart + i];
            float cx = ev.CenterX;
            if (ev.IsRest)
            {
                SkiaRenderCache.CachedTextBlob restBlob = g.Rests[Math.Clamp(BitOperations.TrailingZeroCount((uint)ev.DurationKind), 0, 5)];
                if (restBlob.Blob is not null)
                {
                    float bottomY = ev.Staff == StaffKind.Treble ? relTrebleBottomY : relBassBottomY, rx = cx - restBlob.Width * 0.5f;
                    paints.FillAa.Color = restColor;
                    canvas.DrawText(restBlob.Blob, rx, ev.DurationKind == NoteDurationKind.Whole ? bottomY - 3f * s : bottomY - 2f * s, paints.FillAa);
                    if (ev.IsDotted && g.Dot.Blob is not null)
                    {
                        canvas.DrawText(g.Dot.Blob, rx + restBlob.Width + 0.35f * s, bottomY - 2.5f * s, paints.FillAa);
                    }
                }

                continue;
            }

            float staffBottomY = ev.Staff == StaffKind.Treble ? relTrebleBottomY : relBassBottomY, headW = g.GetNoteheadBlob(ev.DurationKind).Width;
            if (ev.MinStaffStep <= -2 || ev.MaxStaffStep >= 10)
            {
                float ledgerHalfW = Math.Max(headW * 0.72f, 0.9f * s), ledgerPad = Math.Max(headW * 0.22f, 0.25f * s);
                float belowL = cx - ledgerHalfW, belowR = cx + ledgerHalfW, aboveL = belowL, aboveR = belowR;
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
            float ly = staffBottomY - step * 0.5f * s;
            canvas.DrawLine(leftX, ly, rightX, ly, paint);
        }
    }

    private static void DrawTimeSigNumber(SKCanvas canvas, float x, float y, int value, float s, SkiaRenderCache.CachedTextBlob[] digits, SKPaint fillAa)
    {
        int clamped = Math.Clamp(value, 0, 99);
        if (clamped >= 10)
        {
            SkiaRenderCache.CachedTextBlob b1 = digits[clamped / 10], b2 = digits[clamped % 10];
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
            canvas.DrawText(digits[clamped].Blob, x + 0.35f * s, y, fillAa);
        }
    }

    private void DrawDynamicStaffEvents(SKCanvas canvas, int evtStart, int evtCount, sbyte keyFifths, float worldOffsetX, float staffOffsetY, float s, SKColor inkColor, SKColor paperBg, ReadOnlySpan<NoteGrade> grades, ReadOnlySpan<bool> waitTargets, ReadOnlySpan<bool> waitSatisfied, PracticeHand activeHand, bool isGraded, bool isWaiting, double waitTimeMs, ref SKColor lastGlyphColor, ref bool hasGlyphColor)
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
            bool isWaitWindow = isWaiting && Math.Abs(ev.StartTimeMs - waitTimeMs) <= 25.0;
            bool anyFingering = false;

            for (int n = 0; n < ev.NoteCount; n++)
            {
                RenderNote rn = _renderNotes[ev.NoteStart + n];
                float hx = worldOffsetX + rn.HeadX, hy = staffOffsetY + rn.HeadY;
                NoteGrade grade = (uint)rn.SongNoteIndex < (uint)grades.Length ? grades[rn.SongNoteIndex] : NoteGrade.Pending;
                bool isWaitTarget = isWaitWindow && (uint)rn.MidiNoteNumber < (uint)waitTargets.Length && waitTargets[rn.MidiNoteNumber];
                bool isWaitSat = isWaitWindow && (uint)rn.MidiNoteNumber < (uint)waitSatisfied.Length && waitSatisfied[rn.MidiNoteNumber];

                SKColor noteColor = ResolveNoteheadColor(rn.Hand, grade, HandSplitter.IsHandActive(rn.Hand, activeHand), isGraded, isWaitTarget, isWaitSat, out NoteheadHalo halo, out SKColor haloColor);
                if (_showFingerings && rn.Fingering is >= 1 and <= 5)
                {
                    anyFingering = true;
                }
                if (halo != NoteheadHalo.None)
                {
                    DrawNoteheadHalo(canvas, halo, hx + headW * 0.5f, hy, Math.Max(headW * 0.72f, 0.85f * s), s, haloColor, noteColor);
                    hasGlyphColor = false;
                }
                if (!hasGlyphColor || noteColor != lastGlyphColor)
                {
                    _uiPaints!.FillAa.Color = noteColor;
                    lastGlyphColor = noteColor;
                    hasGlyphColor = true;
                }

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
                    canvas.DrawText(g.Dot.Blob, hx + headW + 0.35f * s, (rn.StaffStep & 1) == 0 ? hy - 0.5f * s : hy, _uiPaints!.FillAa);
                }
                if (_showNoteNames && (uint)rn.MidiNoteNumber < 128u)
                {
                    bool useFlat = (rn.Accidental == AccidentalKind.Flat) || (rn.Accidental == AccidentalKind.None && keyFifths < 0);
                    SkiaRenderCache.CachedTextBlob nameBlob = GetOrCreatePitchBlob(useFlat ? _flatNoteNameBlobs : _noteNameBlobs, rn.MidiNoteNumber, _noteNameFont, wrongPrefix: false, useFlat: useFlat);
                    if (nameBlob.Blob is not null)
                    {
                        _uiPaints!.FillAa.Color = ContrastColors.EnsureMinimumContrast(noteColor, paperBg, 4.5);
                        hasGlyphColor = false;
                        canvas.DrawText(nameBlob.Blob, worldOffsetX + rn.LabelX, hy - nameBlob.MidY, _uiPaints.FillAa);
                    }
                }
            }

            if (_showFingerings && anyFingering && ev.NoteCount > 0)
            {
                DrawEventFingerings(canvas, ev, worldOffsetX, staffOffsetY, s, headW, paperBg, grades, waitTargets, waitSatisfied, activeHand, isGraded, isWaitWindow, ref hasGlyphColor);
            }

            if (ev.IsTiedToNext)
            {
                float targetX = ev.TieTargetEventIndex >= 0 ? worldOffsetX + _renderEvents[ev.TieTargetEventIndex].CenterX : cx + 2.5f * s;
                float arcDir = ev.StemDirection == StemDirection.Up ? 1f : -1f, arcHeight = 1.15f * s;
                float startAngle = arcDir > 0f ? 0f : 180f;
                _uiPaints!.StrokeAa.Color = inkColor;
                _uiPaints.StrokeAa.StrokeCap = SKStrokeCap.Round;
                _uiPaints.StrokeAa.StrokeWidth = 1.35f;
                for (int n = 0; n < ev.NoteCount; n++)
                {
                    RenderNote rn = _renderNotes[ev.NoteStart + n];
                    if (!rn.IsTiedToNext)
                    {
                        continue;
                    }
                    float x1 = worldOffsetX + rn.HeadX + headW * 0.65f, x2 = Math.Max(x1 + 1.2f * s, targetX - headW * 0.15f), y = staffOffsetY + rn.HeadY + arcDir * 0.45f * s;
                    canvas.DrawArc(new SKRect(x1, y - arcHeight, x2, y + arcHeight), startAngle, 180f, useCenter: false, _uiPaints.StrokeAa);
                }
            }
        }
    }

    private void DrawEventFingerings(
        SKCanvas canvas,
        in RenderEvent ev,
        float worldOffsetX,
        float staffOffsetY,
        float s,
        float headW,
        SKColor paperBg,
        ReadOnlySpan<NoteGrade> grades,
        ReadOnlySpan<bool> waitTargets,
        ReadOnlySpan<bool> waitSatisfied,
        PracticeHand activeHand,
        bool isGraded,
        bool isWaitWindow,
        ref bool hasGlyphColor)
    {
        bool isTreble = ev.Staff == StaffKind.Treble;
        float anchorY;
        if (isTreble)
        {
            float topHeadY = staffOffsetY + _renderNotes[ev.NoteStart + ev.NoteCount - 1].HeadY;
            anchorY = Math.Min(topHeadY - 1.15f * s, _trebleTopY - 0.85f * s);
            if (ev.DurationKind != NoteDurationKind.Whole && ev.StemDirection == StemDirection.Up)
            {
                anchorY = Math.Min(anchorY, staffOffsetY + ev.StemEndY - 0.80f * s);
            }
        }
        else
        {
            float bottomHeadY = staffOffsetY + _renderNotes[ev.NoteStart].HeadY;
            anchorY = Math.Max(bottomHeadY + 1.35f * s, _bassBottomY + 1.10f * s);
            if (ev.DurationKind != NoteDurationKind.Whole && ev.StemDirection == StemDirection.Down)
            {
                anchorY = Math.Max(anchorY, staffOffsetY + ev.StemEndY + 1.10f * s);
            }
        }

        int stackIdx = 0;
        float stepY = 1.15f * s;
        for (int k = 0; k < ev.NoteCount; k++)
        {
            int n = isTreble ? k : (ev.NoteCount - 1 - k);
            RenderNote rn = _renderNotes[ev.NoteStart + n];
            if (rn.Fingering is < 1 or > 5)
            {
                continue;
            }
            SkiaRenderCache.CachedTextBlob fBlob = _fingeringBlobs[rn.Fingering];
            if (fBlob.Blob is null)
            {
                continue;
            }

            NoteGrade grade = (uint)rn.SongNoteIndex < (uint)grades.Length ? grades[rn.SongNoteIndex] : NoteGrade.Pending;
            bool isWaitTarget = isWaitWindow && (uint)rn.MidiNoteNumber < (uint)waitTargets.Length && waitTargets[rn.MidiNoteNumber];
            bool isWaitSat = isWaitWindow && (uint)rn.MidiNoteNumber < (uint)waitSatisfied.Length && waitSatisfied[rn.MidiNoteNumber];
            SKColor noteColor = ResolveNoteheadColor(rn.Hand, grade, HandSplitter.IsHandActive(rn.Hand, activeHand), isGraded, isWaitTarget, isWaitSat, out _, out _);

            _uiPaints!.FillAa.Color = ContrastColors.EnsureMinimumContrast(noteColor, paperBg, 4.5);
            hasGlyphColor = false;
            float fx = worldOffsetX + rn.HeadX + headW * 0.5f - fBlob.MidX;
            float fy = (isTreble ? anchorY - stackIdx * stepY : anchorY + stackIdx * stepY) - fBlob.MidY;
            canvas.DrawText(fBlob.Blob, fx, fy, _uiPaints.FillAa);
            stackIdx++;
        }
    }

    private byte ResolveNoteheadFingering(QuantizedNotehead qnh)
    {
        if (qnh.Fingering is byte propVal && propVal is >= 1 and <= 5)
        {
            return propVal;
        }
        if (_testNoteFingerings is not null && _testNoteFingerings.TryGetValue(qnh.SongNoteIndex, out byte testVal) && testVal is >= 1 and <= 5)
        {
            return testVal;
        }
        return 0;
    }

    private void DrawWrongNoteMarkers(SKCanvas canvas, PracticeRenderSnapshot snapshot, float scrollX, float viewportW, float worldOffsetX, float s)
    {
        if (_cachedScore is null || _measureLayouts.Length == 0 || snapshot.WrongNoteMarkers.IsEmpty)
        {
            _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
            _cachedTotalWrongCount = -1;
            return;
        }

        ReadOnlySpan<WrongNoteMarker> markers = snapshot.WrongNoteMarkers;
        if (_cachedWrongMarkersLayoutVersion != _layoutVersion || !ReferenceEquals(_cachedWrongMarkersScore, _cachedScore))
        {
            _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
            _cachedTotalWrongCount = -1;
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

        float relTrebleBottomY = 4f * s, relBassBottomY = 15.5f * s;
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
            int step = SheetMusicQuantizer.ComputeStaffStep(mk.NoteNumber, staff, ml.KeyFifths, out _, out _);
            float relBottom = staff == StaffKind.Treble ? relTrebleBottomY : relBassBottomY;
            _cachedWrongMarkers[i] = new CachedWrongMarker(mk.NoteNumber, mk.SongTimeMs, ComputeDocXAtSongMs(mIdx, mk.SongTimeMs), relBottom - step * 0.5f * s, relBottom, step);
        }

        _cachedWrongMarkerCount = count;
        _cachedTotalWrongCount = snapshot.WrongNoteCount;
        SKColor markColor = _theme.Color(0xE6FF99A4, 0xE6C42B1C);
        _uiPaints!.StrokeAa.Color = markColor;
        _uiPaints.StrokeAa.StrokeCap = SKStrokeCap.Round;
        _uiPaints.StrokeAa.StrokeWidth = 2f;
        _uiPaints.StrokeSharp.Color = SkiaRenderCache.WithAlpha(markColor, 180);
        _uiPaints.StrokeSharp.StrokeWidth = 1.15f;
        float halfMark = Math.Max(3.5f, 0.55f * s);

        for (int i = 0; i < _cachedWrongMarkerCount; i++)
        {
            CachedWrongMarker cm = _cachedWrongMarkers[i];
            if (float.IsNaN(cm.DocX) || cm.DocX < scrollX - 12f || cm.DocX > scrollX + viewportW + 12f)
            {
                continue;
            }
            float sx = worldOffsetX + cm.DocX, sy = _trebleTopY + cm.Y, sb = _trebleTopY + cm.StaffBottomY;
            if (cm.Step <= -2)
            {
                DrawLedgerSpan(canvas, sx - halfMark * 1.4f, sx + halfMark * 1.4f, sb, s, -2, cm.Step, -2, _uiPaints.StrokeSharp);
            }
            else if (cm.Step >= 10)
            {
                DrawLedgerSpan(canvas, sx - halfMark * 1.4f, sx + halfMark * 1.4f, sb, s, 10, cm.Step, 2, _uiPaints.StrokeSharp);
            }
            canvas.DrawLine(sx - halfMark, sy - halfMark, sx + halfMark, sy + halfMark, _uiPaints.StrokeAa);
            canvas.DrawLine(sx - halfMark, sy + halfMark, sx + halfMark, sy - halfMark, _uiPaints.StrokeAa);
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
        int step = SheetMusicQuantizer.ComputeStaffStep(pitch, staff, (uint)cursorMeasureIdx < (uint)_measureLayouts.Length ? _measureLayouts[cursorMeasureIdx].KeyFifths : (sbyte)0, out _, out _);
        float y = (staff == StaffKind.Treble ? _trebleBottomY : _bassBottomY) - step * 0.5f * s;
        _uiPaints!.FillAa.Color = SkiaRenderCache.WithAlpha(_theme.Color(0xFFFF99A4, 0xFFC42B1C), (byte)Math.Clamp((int)(215 * snapshot.MissFlashIntensity), 0, 215));
        canvas.DrawText(_glyphs.BlackHead.Blob, cursorScreenX - _glyphs.BlackHead.Width * 0.5f, y, _uiPaints.FillAa);
    }

    private void DrawStatusPills(SKCanvas canvas, PracticeRenderSnapshot snapshot, float width)
    {
        if (snapshot.IsReadyCountdown && _showsWaitingPill)
        {
            int sec = Math.Clamp(snapshot.ReadyCountdownRemainingSeconds, 0, MaxCachedCountdownSeconds);
            ref SkiaRenderCache.CachedTextBlob blob = ref _readyCountdownBlobs[sec];
            if (blob.Blob is null && _bannerFont is not null)
            {
                blob = SkiaRenderCache.CreateTextBlob(ReadyCountdownStrings[sec], _bannerFont);
            }
            if (blob.Blob is not null)
            {
                float pillW = blob.Width + 22f;
                SKColor accent = _theme.Color(0xFF60CDFF, 0xFF005FB8);
                DrawStatusPill(canvas, new SKRect(12f, 8f, 12f + pillW, 32f), 4f, _theme.Color(0xF42C2C2C, 0xF4FFFFFF), accent, _theme.Color(0xFFFFFFFF, 0xE4000000), blob);
            }
        }
        else if (snapshot.IsWaitingForStartKey && _showsWaitingPill)
        {
            SkiaRenderCache.CachedTextBlob blob = SelectWaitStartKeyBlob(snapshot);
            if (blob.Blob is not null)
            {
                float pillW = blob.Width + 22f;
                SKColor amber = _theme.Color(0xFFFCE100, 0xFF9D5D00);
                DrawStatusPill(canvas, new SKRect(12f, 8f, 12f + pillW, 32f), 4f, _theme.Color(0xF2433519, 0xF2FFF4CE), amber, amber, blob);
            }
        }
        else if (snapshot.IsWaitingForChord && _showsWaitingPill && _waitingBlob.Blob is not null)
        {
            float pillW = _waitingBlob.Width + 22f;
            SKColor amber = _theme.Color(0xFFFCE100, 0xFF9D5D00);
            DrawStatusPill(canvas, new SKRect(12f, 8f, 12f + pillW, 32f), 4f, _theme.Color(0xF2433519, 0xF2FFF4CE), amber, amber, _waitingBlob);
        }

        if (snapshot.MissFlashIntensity > 0.02f && snapshot.LastWrongNoteNumber is >= 0 and < 128)
        {
            SkiaRenderCache.CachedTextBlob blob = GetOrCreatePitchBlob(_wrongNoteBlobs, snapshot.LastWrongNoteNumber, _bannerFont, wrongPrefix: true);
            if (blob.Blob is not null)
            {
                float pillW = blob.Width + 20f;
                byte a = (byte)Math.Clamp((int)(242 * snapshot.MissFlashIntensity), 40, 242);
                SKColor fg = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
                DrawStatusPill(canvas, new SKRect(width - pillW - 12f, 8f, width - 12f, 32f), 4f, SkiaRenderCache.WithAlpha(_theme.Color(0xFF442726, 0xFFFDE7E9), a), SkiaRenderCache.WithAlpha(fg, a), fg, blob);
            }
        }
    }

    private void DrawStatusPill(SKCanvas canvas, SKRect rect, float radius, SKColor bg, SKColor border, SKColor fg, SkiaRenderCache.CachedTextBlob blob)
    {
        _uiPaints!.FillAa.Color = bg;
        canvas.DrawRoundRect(rect, radius, radius, _uiPaints.FillAa);
        _uiPaints.StrokeAa.Color = border;
        _uiPaints.StrokeAa.StrokeCap = SKStrokeCap.Butt;
        _uiPaints.StrokeAa.StrokeWidth = 1.2f;
        canvas.DrawRoundRect(rect, radius, radius, _uiPaints.StrokeAa);
        _uiPaints.FillAa.Color = fg;
        canvas.DrawText(blob.Blob, rect.MidX - blob.MidX, rect.MidY - blob.MidY, _uiPaints.FillAa);
    }

    /// <summary>
    /// Halo shapes behind a notehead. Shape repeats the colour meaning so it reads without colour vision:
    /// a plain glow for a played note, a ring for the note to play now, and a slashed ring for a missed note.
    /// </summary>
    private enum NoteheadHalo
    {
        None, Glow, Ring, SlashedRing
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
        SKStrokeCap previousCap = stroke.StrokeCap;
        stroke.Color = markColor;
        stroke.StrokeWidth = Math.Max(1.4f, 0.14f * s);
        stroke.StrokeCap = SKStrokeCap.Round;
        canvas.DrawCircle(cx, cy, radius, stroke);
        if (halo == NoteheadHalo.SlashedRing)
        {
            float d = radius * 0.7071f;
            canvas.DrawLine(cx - d, cy + d, cx + d, cy - d, stroke);
        }

        stroke.StrokeCap = previousCap;
    }

    private SKColor ResolveNoteheadColor(HandAssignment hand, NoteGrade grade, bool isActiveHand, bool isGraded, bool isWaitTarget, bool isWaitSatisfied, out NoteheadHalo halo, out SKColor haloColor)
    {
        if (isGraded && grade == NoteGrade.Miss)
        {
            halo = NoteheadHalo.SlashedRing;
            SKColor c = _theme.Color(0xFFFF99A4, 0xFFC42B1C);
            haloColor = SkiaRenderCache.WithAlpha(c, _isDarkTheme ? (byte)55 : (byte)50);
            return c;
        }

        if (isGraded && grade == NoteGrade.Perfect)
        {
            halo = NoteheadHalo.Glow;
            haloColor = _theme.Color(0x4BFCE100, 0x419D5D00);
            return _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
        }

        if ((isGraded && grade is NoteGrade.Good or NoteGrade.OK) || isWaitSatisfied)
        {
            halo = NoteheadHalo.Glow;
            SKColor c = _theme.Color(0xFF6CCB5F, 0xFF0F7B0F);
            haloColor = SkiaRenderCache.WithAlpha(c, isWaitSatisfied ? (byte)(_isDarkTheme ? 70 : 65) : (byte)(_isDarkTheme ? 55 : 48));
            return c;
        }

        if (isWaitTarget)
        {
            halo = NoteheadHalo.Ring;
            SKColor c = _theme.Color(0xFFFCE100, 0xFF9D5D00);
            haloColor = SkiaRenderCache.WithAlpha(c, _isDarkTheme ? (byte)70 : (byte)65);
            return c;
        }

        halo = NoteheadHalo.None;
        haloColor = default;
        return SkiaRenderCache.WithAlpha(_theme.Hand(hand == HandAssignment.Left ? _leftHandColor : _rightHandColor, hand == HandAssignment.Left), isActiveHand ? (byte)245 : (byte)95);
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
                ? (useFlat ? SkiaRenderCache.WrongFlatNoteLabels[pitch] : SkiaRenderCache.WrongNoteLabels[pitch])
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

        int lo = 0, hi = count - 1, best = 0;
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
        float nextAnchorX = measureIndex + 1 < _measureLayouts.Length
            ? _measureLayouts[measureIndex + 1].BeatZeroX
            : ml.EndX;

        if (ml.LastNoteFraction <= 1e-6)
        {
            return ml.BeatZeroX + (float)f * (nextAnchorX - ml.BeatZeroX);
        }
        if (f <= ml.LastNoteFraction)
        {
            double u = f / ml.LastNoteFraction;
            return ml.BeatZeroX + (float)u * (ml.LastNoteX - ml.BeatZeroX);
        }

        double tailSpan = 1.0 - ml.LastNoteFraction;
        double tailU = tailSpan <= 1e-6 ? 1.0 : Math.Clamp((f - ml.LastNoteFraction) / tailSpan, 0.0, 1.0);
        return ml.LastNoteX + (float)tailU * (nextAnchorX - ml.LastNoteX);
    }

    private float ComputeCameraDocXAtSongMs(int measureIndex, double songMs)
    {
        if ((uint)measureIndex >= (uint)_measureLayouts.Length)
        {
            return _headerWidth;
        }
        MeasureLayout ml = _measureLayouts[measureIndex];
        double f = GetMeasureFractionAtSongMs(measureIndex, songMs);
        float nextAnchorX = measureIndex + 1 < _measureLayouts.Length
            ? _measureLayouts[measureIndex + 1].BeatZeroX
            : ml.EndX;
        return ml.BeatZeroX + (float)f * (nextAnchorX - ml.BeatZeroX);
    }

    private static float InterpolateBeamY(RenderBeam beam, float x)
    {
        float span = beam.EndX - beam.StartX;
        return Math.Abs(span) < 0.01f ? beam.StartY : beam.StartY + (beam.EndY - beam.StartY) * Math.Clamp((x - beam.StartX) / span, 0f, 1f);
    }

    private int FindFirstVisibleMeasure(float scrollLeft)
    {
        int lo = 0, hi = _measureLayouts.Length - 1, result = 0;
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
        _fingeringFont = new SKFont(ui, 10f);
        _bannerFont = new SKFont(ui, 12.5f);
        _uiPaints = new SkiaRenderCache.SkiaPaintBundle();
        _glyphs = new SheetGlyphSet(CanonicalStaffSpace);
        for (int f = 1; f <= 5; f++)
        {
            _fingeringBlobs[f] = SkiaRenderCache.CreateTextBlob(f.ToString(CultureInfo.InvariantCulture), _fingeringFont, 8);
        }
        _noSongBlob = SkiaRenderCache.CreateTextBlob("Select a song from the Library to view sheet music", _bannerFont);
        _waitingBlob = SkiaRenderCache.CreateTextBlob("Waiting for chord", _bannerFont);
        _waitStartChordBlob = SkiaRenderCache.CreateTextBlob("Press the highlighted keys to start", _bannerFont);
        _waitStartGenericBlob = SkiaRenderCache.CreateTextBlob("Press the highlighted key to start", _bannerFont);
        _resourcesReady = true;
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
        float renderStaffSpace = height > 600f ? Math.Clamp(CanonicalStaffSpace + (height - 600f) / 48f, CanonicalStaffSpace, 36f) : Math.Clamp(height / 24.5f, 5.0f, CanonicalStaffSpace);
        _renderScale = Math.Clamp((renderStaffSpace / CanonicalStaffSpace) * _userZoom, 0.35f, 4.5f);
        float s = CanonicalStaffSpace;
        bool staffSpaceChanged = Math.Abs(s - _cachedStaffSpace) > 0.001f;
        _cachedStaffSpace = s;

        _trebleTopY = ((height / _renderScale) - 15.5f * s) * 0.5f;
        _trebleBottomY = _trebleTopY + 4f * s;
        _bassTopY = _trebleBottomY + 7.5f * s;
        _bassBottomY = _bassTopY + 4f * s;
        if (staffSpaceChanged && _glyphs is null)
        {
            _glyphs = new SheetGlyphSet(s);
        }
        if (staffSpaceChanged || (_measureLayouts.Length == 0 && _cachedScore is not null))
        {
            RebuildScoreLayout();
        }
        UpdateHeaderMetrics(s, _cachedScore?.InitialKeyFifths ?? 0);
    }

    private void UpdateHeaderMetrics(float s, sbyte fifths)
    {
        const float braceScaleX = 0.85f;
        SKRect braceBounds = _glyphs?.BraceBounds ?? default;
        float braceLeftRel = braceBounds.Left * braceScaleX;
        float braceRightRel = braceBounds.Width > 0f ? braceBounds.Right * braceScaleX : 8f;
        float minBraceOriginX = 2.5f - braceLeftRel;
        float desiredSystemLineX = Math.Max(16f, minBraceOriginX + braceRightRel + 2.5f);
        float systemLineX = Math.Min(20f, desiredSystemLineX);
        float braceOriginX = Math.Max(2f - braceLeftRel, systemLineX - 2.5f - braceRightRel);
        float clefX = systemLineX + 4f;
        float clefAdvance = _glyphs is not null ? Math.Max(_glyphs.GClef.AdvanceX, 2.8f * s) : 2.8f * s;
        float keySigStartX = clefX + clefAdvance + 0.35f * s;

        float headerWidth;
        int drawn = Math.Min(7, Math.Abs((int)fifths));
        if (drawn > 0 && _glyphs is not null)
        {
            SkiaRenderCache.CachedTextBlob blob = fifths > 0 ? _glyphs.Sharp : _glyphs.Flat;
            float stepX = Math.Max(blob.AdvanceX + 0.15f * s, 1.05f * s);
            float glyphRightExtent = Math.Max(blob.Bounds.Right, blob.Width);
            headerWidth = keySigStartX + (drawn - 1) * stepX + glyphRightExtent + 0.5f * s;
        }
        else if (drawn > 0)
        {
            headerWidth = keySigStartX + drawn * 1.25f * s + 0.5f * s;
        }
        else
        {
            float clefRightExtent = _glyphs is not null ? Math.Max(clefAdvance, _glyphs.GClef.Bounds.Right) : clefAdvance;
            headerWidth = clefX + clefRightExtent + 0.5f * s;
        }

        _braceOriginX = braceOriginX;
        _systemLineX = systemLineX;
        _clefX = clefX;
        _keySigStartX = keySigStartX;
        _headerWidth = headerWidth;
    }

    private void RebuildScoreLayout()
    {
        _layoutVersion++;
        _layoutRebuildCount++;
        _lastCursorMeasureIdx = _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
        _cachedTotalWrongCount = -1;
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
            UpdateHeaderMetrics(s > 0f ? s : CanonicalStaffSpace, 0);
            return;
        }

        UpdateHeaderMetrics(s, score.InitialKeyFifths);
        IReadOnlyList<QuantizedMeasure> measures = score.Measures;
        int mCount = measures.Count, totalEvents = 0, totalNotes = 0, totalBeams = 0;
        var barNumBlobs = new SkiaRenderCache.CachedTextBlob[mCount];

        for (int m = 0; m < mCount; m++)
        {
            QuantizedMeasure qm = measures[m];
            barNumBlobs[m] = SkiaRenderCache.CreateTextBlob(qm.BarNumber.ToString(CultureInfo.InvariantCulture), _glyphs.BarNumFont);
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

        _measureLayouts = new MeasureLayout[mCount];
        _renderEvents = new RenderEvent[totalEvents];
        _renderNotes = new RenderNote[totalNotes];
        _renderBeams = new RenderBeam[totalBeams];
        EventLayoutMetrics[] metrics = ArrayPool<EventLayoutMetrics>.Shared.Rent(Math.Max(1, totalEvents));
        try
        {
            float headW = Math.Max(s * 1.18f, _glyphs.BlackHead.Width), slotWidth = Math.Max(11f, s * 2.15f), docX = 0f;
            float minEventGap = 0.4f * s;
            int evtWrite = 0, noteWrite = 0, beamWrite = 0;

            for (int m = 0; m < mCount; m++)
            {
                QuantizedMeasure qm = measures[m];
                int slotsPerMeasure = Math.Max(1, qm.SlotsPerMeasure);
                int trebleStart = evtWrite;
                PopulateStaffEventsRelative(qm.TrebleEvents, StaffKind.Treble, qm.KeyFifths, s, headW, metrics, ref evtWrite, ref noteWrite);
                int trebleCount = evtWrite - trebleStart;
                int bassStart = evtWrite;
                PopulateStaffEventsRelative(qm.BassEvents, StaffKind.Bass, qm.KeyFifths, s, headW, metrics, ref evtWrite, ref noteWrite);
                int bassCount = evtWrite - bassStart;

                float contentW = Math.Max(110f, qm.SlotsPerMeasure * slotWidth);
                ComputeRequiredStaffWidth(metrics, trebleStart, trebleCount, slotsPerMeasure, minEventGap, ref contentW);
                ComputeRequiredStaffWidth(metrics, bassStart, bassCount, slotsPerMeasure, minEventGap, ref contentW);

                float prefixRight = MeasurePrefixRight(qm, m > 0, s, _glyphs);
                float leadingPad = prefixRight > 0f ? prefixRight + 0.55f * s : 1.2f * s;
                float barNumRight = (uint)m < (uint)barNumBlobs.Length && barNumBlobs[m].Blob is not null ? 4f + barNumBlobs[m].Width : 0f;
                UpdateLeadingPadForEvents(metrics, trebleStart, trebleCount, slotsPerMeasure, contentW, prefixRight, s, m > 0, barNumRight, ref leadingPad);
                UpdateLeadingPadForEvents(metrics, bassStart, bassCount, slotsPerMeasure, contentW, prefixRight, s, m > 0, barNumRight, ref leadingPad);

                float contentStart = docX + leadingPad;
                float maxRightRel = 0f;
                UpdateMaxRightRel(metrics, trebleStart, trebleCount, slotsPerMeasure, contentW, ref maxRightRel);
                UpdateMaxRightRel(metrics, bassStart, bassCount, slotsPerMeasure, contentW, ref maxRightRel);
                float trailingPad = Math.Max(0.9f * s, (maxRightRel + 0.6f * s) - contentW);
                float endX = contentStart + contentW + trailingPad;

                ApplyMeasureEventPositions(metrics, trebleStart, trebleCount, slotsPerMeasure, contentStart, contentW);
                ApplyMeasureEventPositions(metrics, bassStart, bassCount, slotsPerMeasure, contentStart, contentW);

                BuildStaffBeams(qm.TrebleBeams, StaffKind.Treble, trebleStart, s, ref beamWrite, out int trebleBeamStart);
                BuildStaffBeams(qm.BassBeams, StaffKind.Bass, bassStart, s, ref beamWrite, out int bassBeamStart);

                int lastNoteSlot = 0;
                for (int i = trebleStart; i < trebleStart + trebleCount; i++)
                {
                    if (!metrics[i].IsRest && metrics[i].StartSlot > lastNoteSlot)
                    {
                        lastNoteSlot = metrics[i].StartSlot;
                    }
                }
                for (int i = bassStart; i < bassStart + bassCount; i++)
                {
                    if (!metrics[i].IsRest && metrics[i].StartSlot > lastNoteSlot)
                    {
                        lastNoteSlot = metrics[i].StartSlot;
                    }
                }
                lastNoteSlot = Math.Clamp(lastNoteSlot, 0, slotsPerMeasure - 1);
                float beatZeroX = contentStart + (0.5f / slotsPerMeasure) * contentW;
                double lastNoteFraction = (double)lastNoteSlot / slotsPerMeasure;
                float lastNoteX = contentStart + ((lastNoteSlot + 0.5f) / slotsPerMeasure) * contentW;

                _measureLayouts[m] = new MeasureLayout(
                    qm.BarNumber, docX, endX, contentStart, contentW,
                    slotsPerMeasure, beatZeroX, lastNoteFraction, lastNoteX,
                    qm.StartTimeMs, qm.EndTimeMs, qm.Numerator, qm.Denominator, qm.ShowTimeSignature,
                    qm.KeyFifths, qm.PreviousKeyFifths, qm.ShowKeySignature, trebleStart, qm.TrebleEvents.Count, bassStart, qm.BassEvents.Count,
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
            _currentLayoutSnapshot = new ScoreLayoutSnapshot { LayoutVersion = _layoutVersion, StaffSpace = s, Measures = _measureLayouts, Events = _renderEvents, Notes = _renderNotes, Beams = _renderBeams, BarNumBlobs = barNumBlobs };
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
            KeySignatureRenderPlan plan = ComputeKeySignaturePlan(qm.PreviousKeyFifths, qm.KeyFifths);
            if (plan.NaturalsFirst)
            {
                cursorX += MeasureKeySignatureRangeWidth(cursorX, plan.NaturalFifths, plan.NaturalStartIndex, plan.NaturalCount, isCancellation: true, s, g, ref maxRight);
                if (plan.NaturalCount > 0 && plan.AccidentalCount > 0)
                {
                    cursorX += 0.35f * s;
                }
                cursorX += MeasureKeySignatureRangeWidth(cursorX, plan.AccidentalFifths, 0, plan.AccidentalCount, isCancellation: false, s, g, ref maxRight);
            }
            else
            {
                cursorX += MeasureKeySignatureRangeWidth(cursorX, plan.AccidentalFifths, 0, plan.AccidentalCount, isCancellation: false, s, g, ref maxRight);
                if (plan.AccidentalCount > 0 && plan.NaturalCount > 0)
                {
                    cursorX += 0.35f * s;
                }
                cursorX += MeasureKeySignatureRangeWidth(cursorX, plan.NaturalFifths, plan.NaturalStartIndex, plan.NaturalCount, isCancellation: true, s, g, ref maxRight);
            }
            cursorX += 0.5f * s;
        }

        if (qm.ShowTimeSignature)
        {
            float numW = MeasureTimeSigNumberWidth(qm.Numerator, s, g.TimeSigDigits);
            float denW = MeasureTimeSigNumberWidth(qm.Denominator, s, g.TimeSigDigits);
            maxRight = Math.Max(maxRight, cursorX + Math.Max(numW, denW));
        }

        return maxRight;
    }

    private static float MeasureKeySignatureRangeWidth(float startX, sbyte fifths, int startIndex, int count, bool isCancellation, float s, SheetGlyphSet g, ref float maxRight)
    {
        if (fifths == 0 || count <= 0)
        {
            return 0f;
        }
        SkiaRenderCache.CachedTextBlob blob = isCancellation ? g.Natural : fifths > 0 ? g.Sharp : g.Flat;
        if (blob.Blob is null)
        {
            return 0f;
        }
        int endIndex = Math.Min(7, startIndex + count);
        int drawn = Math.Max(0, endIndex - startIndex);
        if (drawn == 0)
        {
            return 0f;
        }
        float stepX = Math.Max(blob.AdvanceX + 0.15f * s, 1.05f * s);
        float glyphRight = Math.Max(blob.Bounds.Right, blob.Width);
        maxRight = Math.Max(maxRight, startX + (drawn - 1) * stepX + glyphRight);
        return drawn * stepX;
    }

    private static float MeasureTimeSigNumberWidth(int value, float s, SkiaRenderCache.CachedTextBlob[] digits)
    {
        int clamped = Math.Clamp(value, 0, 99);
        if (clamped >= 10)
        {
            SkiaRenderCache.CachedTextBlob b1 = digits[clamped / 10], b2 = digits[clamped % 10];
            float w1 = Math.Max(b1.Bounds.Right, b1.Width);
            float w2 = Math.Max(b1.AdvanceX, 1.3f * s) + Math.Max(b2.Bounds.Right, b2.Width);
            return Math.Max(w1, w2);
        }

        SkiaRenderCache.CachedTextBlob b = digits[clamped];
        return 0.35f * s + Math.Max(b.Bounds.Right, b.Width);
    }

    private static void ComputeRequiredStaffWidth(EventLayoutMetrics[] metrics, int start, int count, int slotsPerMeasure, float minEventGap, ref float contentW)
    {
        for (int i = 0; i + 1 < count; i++)
        {
            EventLayoutMetrics cur = metrics[start + i];
            EventLayoutMetrics next = metrics[start + i + 1];
            if (cur.IsWholeMeasureRest || next.IsWholeMeasureRest || next.StartSlot <= cur.StartSlot)
            {
                continue;
            }
            float du = (next.StartSlot - cur.StartSlot) / (float)slotsPerMeasure;
            float req = (cur.RightExtent + minEventGap + next.LeftExtent) / du;
            if (req > contentW)
            {
                contentW = req;
            }
        }
    }

    private static void UpdateLeadingPadForEvents(EventLayoutMetrics[] metrics, int start, int count, int slotsPerMeasure, float contentW, float prefixRight, float s, bool checkBarNum, float barNumRight, ref float leadingPad)
    {
        for (int i = 0; i < count; i++)
        {
            EventLayoutMetrics em = metrics[start + i];
            float u = em.IsWholeMeasureRest ? 0.5f : (em.StartSlot + 0.5f) / slotsPerMeasure;
            float slotOffset = u * contentW;
            if (prefixRight > 0f)
            {
                leadingPad = Math.Max(leadingPad, prefixRight + 0.55f * s + em.PrefixLeftExtent - slotOffset);
            }
            else if (!em.IsRest)
            {
                leadingPad = Math.Max(leadingPad, 0.45f * s + em.PrefixLeftExtent - slotOffset);
            }

            if (checkBarNum && em.HasTopZoneInk && barNumRight > 0f)
            {
                leadingPad = Math.Max(leadingPad, barNumRight + 0.45f * s + em.TopZoneLeftExtent - slotOffset);
            }
        }
    }

    private static void UpdateMaxRightRel(EventLayoutMetrics[] metrics, int start, int count, int slotsPerMeasure, float contentW, ref float maxRightRel)
    {
        for (int i = 0; i < count; i++)
        {
            EventLayoutMetrics em = metrics[start + i];
            float u = em.IsWholeMeasureRest ? 0.5f : (em.StartSlot + 0.5f) / slotsPerMeasure;
            maxRightRel = Math.Max(maxRightRel, u * contentW + em.RightExtent);
        }
    }

    private void ApplyMeasureEventPositions(EventLayoutMetrics[] metrics, int start, int count, int slotsPerMeasure, float contentStart, float contentW)
    {
        for (int i = 0; i < count; i++)
        {
            EventLayoutMetrics em = metrics[start + i];
            float cx = em.IsWholeMeasureRest ? contentStart + contentW * 0.5f : contentStart + ((em.StartSlot + 0.5f) / slotsPerMeasure) * contentW;
            ref RenderEvent ev = ref _renderEvents[start + i];
            ev.CenterX += cx;
            ev.StemX += cx;
            for (int n = 0; n < ev.NoteCount; n++)
            {
                ref RenderNote rn = ref _renderNotes[ev.NoteStart + n];
                rn.HeadX += cx;
                rn.AccidentalX += cx;
                rn.LabelX += cx;
            }
        }
    }

    private void PopulateStaffEventsRelative(IReadOnlyList<QuantizedChordEvent> srcEvents, StaffKind staff, sbyte keyFifths, float s, float headW, EventLayoutMetrics[] metrics, ref int evtWrite, ref int noteWrite)
    {
        const float stemThickness = 1.25f;
        const int maxAccLanes = 32;
        SheetGlyphSet g = _glyphs!;
        float staffBottomY = staff == StaffKind.Treble ? 4f * s : 15.5f * s, middleLineY = staffBottomY - 2f * s;
        float accLanePitch = Math.Max(1.05f * s, Math.Max(g.Sharp.Width, Math.Max(g.Flat.Width, g.Natural.Width)) + 0.15f * s);
        float minAccVertSep = 2.4f * s;
        float labelGap = Math.Max(2.5f, 0.3f * s);
        float labelVertThreshold = _noteNameFont?.Size ?? 10f;
        Span<float> laneLastY = stackalloc float[maxAccLanes];
        Span<float> labelRightStack = stackalloc float[128];

        for (int e = 0; e < srcEvents.Count; e++)
        {
            QuantizedChordEvent qce = srcEvents[e];
            float headBaseX = -headW * 0.5f;
            float stemX = qce.StemDirection == StemDirection.Up ? headBaseX + headW - stemThickness * 0.5f : headBaseX + stemThickness * 0.5f;
            float minNoteY = staffBottomY - qce.MaxStaffStep * 0.5f * s, maxNoteY = staffBottomY - qce.MinStaffStep * 0.5f * s;
            float stemStartY = qce.StemDirection == StemDirection.Up ? maxNoteY : minNoteY;
            float stemEndY = qce.StemDirection == StemDirection.Up ? Math.Min(minNoteY - 3.5f * s, middleLineY) : Math.Max(maxNoteY + 3.5f * s, middleLineY);

            int noteStart = noteWrite, nCount = qce.Noteheads.Count;
            bool anyAcc = false;
            float leftmostHeadX = headBaseX, maxHeadRightX = headBaseX + headW;

            for (int n = 0; n < nCount; n++)
            {
                QuantizedNotehead qnh = qce.Noteheads[n];
                if ((uint)qnh.MidiNoteNumber < 64u)
                {
                    _scorePitchMaskLo |= 1UL << qnh.MidiNoteNumber;
                }
                else if ((uint)qnh.MidiNoteNumber < 128u)
                {
                    _scorePitchMaskHi |= 1UL << (qnh.MidiNoteNumber - 64);
                }
                float hx = headBaseX + (qnh.NeedsSecondDisplacement ? (qce.StemDirection == StemDirection.Up ? headW * 0.88f : -headW * 0.88f) : 0f);
                if (hx < leftmostHeadX)
                {
                    leftmostHeadX = hx;
                }
                if (hx + headW > maxHeadRightX)
                {
                    maxHeadRightX = hx + headW;
                }
                if (qnh.Accidental != AccidentalKind.None)
                {
                    anyAcc = true;
                }
                float accX = qnh.NeedsSecondDisplacement && qce.StemDirection == StemDirection.Down ? headBaseX - headW * 0.88f - 1.15f * s : hx - 1.15f * s;
                byte fingering = ResolveNoteheadFingering(qnh);
                _renderNotes[noteWrite++] = new RenderNote
                {
                    SongNoteIndex = qnh.SongNoteIndex,
                    MidiNoteNumber = qnh.MidiNoteNumber,
                    Fingering = fingering,
                    Hand = qnh.Hand,
                    StaffStep = qnh.StaffStep,
                    Accidental = qnh.Accidental,
                    NeedsSecondDisplacement = qnh.NeedsSecondDisplacement,
                    HeadX = hx,
                    HeadY = staffBottomY - qnh.StaffStep * 0.5f * s,
                    AccidentalX = accX
                };
            }

            if (anyAcc)
            {
                float minAccX = Math.Min(leftmostHeadX - 1.15f * s, leftmostHeadX - 4.0f);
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
                        rn.AccidentalX = minAccX - chosenLane * accLanePitch;
                    }
                }
            }

            float leftExt, prefixLeftExt, rightExt, topZoneLeftExt = 0f;
            bool hasTopZoneInk = false;

            if (qce.IsRest)
            {
                SkiaRenderCache.CachedTextBlob restBlob = g.Rests[Math.Clamp(BitOperations.TrailingZeroCount((uint)qce.DurationKind), 0, 5)];
                float restW = restBlob.Width > 0f ? restBlob.Width : s;
                leftExt = restW * 0.5f;
                prefixLeftExt = leftExt;
                rightExt = restW * 0.5f + (qce.IsDotted ? 0.35f * s + g.Dot.Width : 0f);
            }
            else
            {
                float dotPad = qce.IsDotted ? Math.Max(0.9f * s, 0.35f * s + g.Dot.Width + 0.28f * s) : 0.28f * s;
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
                            rn.LabelX = baseLabelX;
                            prevLabelRight[n] = baseLabelX;
                            continue;
                        }
                        bool useFlat = (rn.Accidental == AccidentalKind.Flat) || (rn.Accidental == AccidentalKind.None && keyFifths < 0);
                        SkiaRenderCache.CachedTextBlob nameBlob = GetOrCreatePitchBlob(useFlat ? _flatNoteNameBlobs : _noteNameBlobs, rn.MidiNoteNumber, _noteNameFont, wrongPrefix: false, useFlat: useFlat);
                        float w = nameBlob.Width;
                        float lx = baseLabelX;
                        bool adjusted;
                        do
                        {
                            adjusted = false;
                            for (int k = 0; k < n; k++)
                            {
                                if (MathF.Abs(_renderNotes[noteStart + k].HeadY - rn.HeadY) < labelVertThreshold)
                                {
                                    float pkLeft = _renderNotes[noteStart + k].LabelX;
                                    float pkRight = prevLabelRight[k];
                                    if (lx < pkRight + labelGap && lx + w + labelGap > pkLeft)
                                    {
                                        lx = pkRight + labelGap;
                                        adjusted = true;
                                    }
                                }
                            }
                        } while (adjusted);

                        rn.LabelX = lx;
                        prevLabelRight[n] = lx + w;
                        if (lx + w > maxLabelRightX)
                        {
                            maxLabelRightX = lx + w;
                        }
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
                            topZoneLeftExt = Math.Max(topZoneLeftExt, -(rn.HeadX + headW * 0.5f - haloRadius));
                        }
                        if (rn.Fingering is >= 1 and <= 5 && _fingeringBlobs[rn.Fingering].Blob is not null)
                        {
                            hasTopZoneInk = true;
                            float fHalf = _fingeringBlobs[rn.Fingering].Width * 0.5f;
                            topZoneLeftExt = Math.Max(topZoneLeftExt, -(rn.HeadX + headW * 0.5f - fHalf));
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

                prefixLeftExt = Math.Max(leftExt, -(leftmostHeadX + headW * 0.5f - haloRadius));
                if (qce.IsDotted)
                {
                    rightExt = Math.Max(rightExt, maxHeadRightX + 0.35f * s + g.Dot.Width);
                }
                if (qce.BeamGroupId < 0 && qce.DurationKind is NoteDurationKind.Eighth or NoteDurationKind.Sixteenth or NoteDurationKind.ThirtySecond)
                {
                    int flagIdx = ((BitOperations.TrailingZeroCount((uint)qce.DurationKind) - 3) * 2) + (qce.StemDirection == StemDirection.Down ? 1 : 0);
                    SkiaRenderCache.CachedTextBlob flagBlob = g.Flags[flagIdx];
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
            _renderEvents[evtWrite++] = new RenderEvent
            {
                Staff = staff,
                IsRest = qce.IsRest,
                DurationKind = qce.DurationKind,
                IsDotted = qce.IsDotted,
                IsTiedToNext = qce.IsTiedToNext,
                StemDirection = qce.StemDirection,
                MinStaffStep = qce.MinStaffStep,
                MaxStaffStep = qce.MaxStaffStep,
                BeamGroupId = qce.BeamGroupId,
                CenterX = 0f,
                StemX = stemX,
                StemStartY = stemStartY,
                StemEndY = stemEndY,
                StartTimeMs = qce.StartTimeMs,
                NoteStart = noteStart,
                NoteCount = nCount,
                TieTargetEventIndex = -1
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
            int firstIdx = localEvtStart + bg.FirstEventIndex, lastIdx = localEvtStart + bg.LastEventIndex;
            float x1 = _renderEvents[firstIdx].StemX, x2 = _renderEvents[lastIdx].StemX, y1 = _renderEvents[firstIdx].StemEndY, y2 = _renderEvents[lastIdx].StemEndY, maxSlope = 0.8f * s;
            if (Math.Abs(y2 - y1) > maxSlope)
            {
                float mid = (y1 + y2) * 0.5f, sign = y2 >= y1 ? 1f : -1f;
                y1 = mid - sign * maxSlope * 0.5f;
                y2 = mid + sign * maxSlope * 0.5f;
            }

            float minStemLen = 2.75f * s, shiftY = 0f;
            for (int e = firstIdx; e <= lastIdx; e++)
            {
                RenderEvent ev = _renderEvents[e];
                float beamY = y1 + (y2 - y1) * (Math.Abs(x2 - x1) < 0.01f ? 0f : (ev.StemX - x1) / (x2 - x1));
                float reqY = bg.StemDirection == StemDirection.Up ? staffBottomY - ev.MaxStaffStep * 0.5f * s - minStemLen : staffBottomY - ev.MinStaffStep * 0.5f * s + minStemLen;
                if ((bg.StemDirection == StemDirection.Up && beamY + shiftY > reqY) || (bg.StemDirection != StemDirection.Up && beamY + shiftY < reqY))
                {
                    shiftY = reqY - beamY;
                }
            }

            y1 += shiftY;
            y2 += shiftY;
            for (int e = firstIdx; e <= lastIdx; e++)
            {
                _renderEvents[e].StemEndY = y1 + (y2 - y1) * (Math.Abs(x2 - x1) < 0.01f ? 0f : (_renderEvents[e].StemX - x1) / (x2 - x1));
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
            int targetIdx = -1;
            if (i + 1 < count && !_renderEvents[idx + 1].IsRest)
            {
                targetIdx = idx + 1;
            }
            else if (measureIndex + 1 < _measureLayouts.Length)
            {
                MeasureLayout nextMl = _measureLayouts[measureIndex + 1];
                int nStart = isTreble ? nextMl.TrebleEventStart : nextMl.BassEventStart, nCount = isTreble ? nextMl.TrebleEventCount : nextMl.BassEventCount;
                if (nCount > 0 && !_renderEvents[nStart].IsRest)
                {
                    targetIdx = nStart;
                }
            }

            _renderEvents[idx].TieTargetEventIndex = targetIdx;
            if (targetIdx < 0)
            {
                continue;
            }
            RenderEvent srcEv = _renderEvents[idx], dstEv = _renderEvents[targetIdx];
            for (int n = 0; n < srcEv.NoteCount; n++)
            {
                ref RenderNote srcNote = ref _renderNotes[srcEv.NoteStart + n];
                bool matches = false;
                for (int m = 0; m < dstEv.NoteCount && !matches; m++)
                {
                    RenderNote dst = _renderNotes[dstEv.NoteStart + m];
                    matches = dst.MidiNoteNumber == srcNote.MidiNoteNumber && dst.SongNoteIndex == srcNote.SongNoteIndex;
                }
                srcNote.IsTiedToNext = matches;
            }
        }
    }

    private void DisposeStaticPictures()
    {
        SkiaRenderCache.DisposeAndNull(ref _stickyHeaderPicture);
        _chunkCache?.DisposeAll();
        _chunkCache = null;
        _headerPictureLayoutVersion = -1;
    }

    private void DisposeResources()
    {
        lock (_drawSync)
        {
            _activePointerCount = 0;
            DisposeStaticPictures();
            _currentLayoutSnapshot?.Release();
            _currentLayoutSnapshot = null;
            _cachedWrongMarkerCount = _wrongMarkerMeasureHint = 0;
            _cachedTotalWrongCount = -1;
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
            SkiaRenderCache.DisposeAndNull(ref _uiPaints);
            SkiaRenderCache.DisposeBlobArray(_noteNameBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_flatNoteNameBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_wrongNoteBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_fingeringBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_readyCountdownBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlobArray(_waitStartKeyBlobs, clearInPlace: true);
            SkiaRenderCache.DisposeBlob(ref _noSongBlob);
            SkiaRenderCache.DisposeBlob(ref _waitingBlob);
            SkiaRenderCache.DisposeBlob(ref _waitStartChordBlob);
            SkiaRenderCache.DisposeBlob(ref _waitStartGenericBlob);
            SkiaRenderCache.DisposeAndNull(ref _noteNameFont);
            SkiaRenderCache.DisposeAndNull(ref _fingeringFont);
            SkiaRenderCache.DisposeAndNull(ref _bannerFont);
            _cachedWidth = _cachedHeight = _cachedStaffSpace = -1f;
            _measureLayouts = [];
            _renderEvents = [];
            _renderNotes = [];
            _renderBeams = [];
        }
    }

    private SkiaRenderCache.CachedTextBlob SelectWaitStartKeyBlob(PracticeRenderSnapshot snapshot)
    {
        if (snapshot.WaitStartKeyTargetCount == 1 && snapshot.WaitStartKeyPitch is >= 0 and < 128)
        {
            ref SkiaRenderCache.CachedTextBlob entry = ref _waitStartKeyBlobs[snapshot.WaitStartKeyPitch];
            if (entry.Blob is null && _bannerFont is not null)
            {
                entry = SkiaRenderCache.CreateTextBlob(WaitStartKeyStrings[snapshot.WaitStartKeyPitch], _bannerFont);
            }
            return entry;
        }
        return snapshot.WaitStartKeyTargetCount > 1 ? _waitStartChordBlob : _waitStartGenericBlob;
    }

    private static string[] CreateReadyCountdownStrings()
    {
        var table = new string[MaxCachedCountdownSeconds + 1];
        for (int sec = 0; sec <= MaxCachedCountdownSeconds; sec++)
        {
            table[sec] = $"Starting in {sec}...";
        }
        return table;
    }

    private static string[] CreateWaitStartKeyStrings()
    {
        var table = new string[128];
        for (int p = 0; p < 128; p++)
        {
            table[p] = $"Press {SkiaRenderCache.NoteNames[p]} to start";
        }
        return table;
    }
}
