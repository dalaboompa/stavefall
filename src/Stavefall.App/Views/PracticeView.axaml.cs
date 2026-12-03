using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Stavefall.App.Input;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.App.Views;

/// <summary>Practice workspace view hosting the top timeline, practice toolbar, HUD, and Skia canvases.</summary>
public partial class PracticeView : UserControl
{
    private PracticeViewModel? _boundVm;
    private FrameSignature _sig;
    // Toolbar lines are 40 px touch targets plus spacing (about 43 px); below ShortViewHeight the toolbar shows three of them.
    private const double ThreeToolbarLinesHeight = 129.0, ShortViewHeight = 600.0;
    private bool _handlersAttached, _isNarrowLayout, _isCompactToolbarScroll, _relaxCanvasMinHeights;
    private double _lastAppliedSheetMusicKbHeight = double.NaN, _lastAppliedSheetMusicSplitterMinHeight = double.NaN;

    static PracticeView() => UiaAccessibilityHelper.EnsureInitialized();

    /// <summary>Initializes a new instance of <see cref="PracticeView"/>.</summary>
    public PracticeView()
    {
        InitializeComponent();
        AttachHandlers();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        AttachHandlers();
        if (Bounds.Width > 0 || Bounds.Height > 0)
        {
            UpdateResponsiveLayout(Bounds.Width, Bounds.Height);
        }
        UpdateCanvasMinHeightConstraint();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachHandlers();
        base.OnDetachedFromVisualTree(e);
    }

    internal void DisposeResources()
    {
        DetachHandlers();
        DetachViewModel();
        FallingNotesCanvas.Dispose();
        SheetMusicCanvas.Dispose();
        TimelineControl.Dispose();
    }

    private void AttachHandlers()
    {
        if (_handlersAttached)
        {
            return;
        }
        _handlersAttached = true;
        TimelineControl.SeekRequested += OnTimelineSeekRequested;
        TimelineControl.LoopRangeSelected += OnTimelineLoopRangeSelected;
        FallingNotesCanvas.PianoKeyTouched += OnFallingNotesPianoKeyTouched;
        SizeChanged += OnPracticeSizeChanged;
        PracticeCanvasHostBorder.SizeChanged += OnCanvasHostSizeChanged;
    }

    private void DetachHandlers()
    {
        if (!_handlersAttached)
        {
            return;
        }
        _handlersAttached = false;
        TimelineControl.SeekRequested -= OnTimelineSeekRequested;
        TimelineControl.LoopRangeSelected -= OnTimelineLoopRangeSelected;
        FallingNotesCanvas.PianoKeyTouched -= OnFallingNotesPianoKeyTouched;
        SizeChanged -= OnPracticeSizeChanged;
        PracticeCanvasHostBorder.SizeChanged -= OnCanvasHostSizeChanged;
    }

    private void OnPracticeSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
    private void OnCanvasHostSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateCanvasMinHeightConstraint();

    private void UpdateCanvasMinHeightConstraint()
    {
        if (_boundVm is null)
        {
            return;
        }
        PracticeViewMode mode = _boundVm.SelectedViewMode.Mode;
        bool shouldRelax = ShouldRelaxCanvasMinHeights(mode);
        bool needsReapply = shouldRelax != _relaxCanvasMinHeights;
        if (mode == PracticeViewMode.SheetMusic)
        {
            (double kbH, double splitMinH) = ResolveSheetMusicHeights(shouldRelax, GetCanvasHostInnerHeight());
            if (!double.Equals(kbH, _lastAppliedSheetMusicKbHeight) || !double.Equals(splitMinH, _lastAppliedSheetMusicSplitterMinHeight))
            {
                needsReapply = true;
            }
        }
        if (needsReapply)
        {
            _relaxCanvasMinHeights = shouldRelax;
            ApplyViewMode(mode);
        }
    }

    private double GetCanvasHostInnerHeight() =>
        double.IsFinite(PracticeCanvasHostBorder.Bounds.Height) && PracticeCanvasHostBorder.Bounds.Height > 2.0
            ? PracticeCanvasHostBorder.Bounds.Height - 2.0 : 0.0;

    private static (double KbHeight, double SplitterMinHeight) ResolveSheetMusicHeights(bool relax, double hostInnerH) =>
        (relax && hostInnerH >= 0.0 && hostInnerH < 120.0 ? Math.Floor(Math.Max(0.0, hostInnerH - 6.0) * 0.45) : 88.0,
         relax && hostInnerH < 12.0 ? 0.0 : 6.0);

    private bool ShouldRelaxCanvasMinHeights(PracticeViewMode mode)
    {
        double hostH = PracticeCanvasHostBorder.Bounds.Height;
        if (!double.IsFinite(hostH) || hostH <= 0.0)
        {
            return false;
        }
        double req = mode switch
        {
            PracticeViewMode.SplitView => _isNarrowLayout ? 282.0 : 350.0,
            PracticeViewMode.SheetMusic => 246.0,
            _ => 192.0
        };
        return Math.Max(0.0, hostH - 2.0) < req - 0.5;
    }

    private void UpdateResponsiveLayout(double width, double height)
    {
        if (double.IsFinite(width) && width > 0)
        {
            bool isNarrow = width < 760.0;
            if (isNarrow != _isNarrowLayout)
            {
                _isNarrowLayout = isNarrow;
                PracticeRootGrid.Margin = new Thickness(4, 3, 4, 3);
                PracticeTimelineHeaderGrid.ColumnDefinitions = new ColumnDefinitions(isNarrow ? "124,*,Auto,104" : "172,*,Auto,128");
                if (_boundVm is not null)
                {
                    ApplyViewMode(_boundVm.SelectedViewMode.Mode);
                }
            }
        }

        if (double.IsFinite(width) && width > 0 && double.IsFinite(height) && height > 0)
        {
            bool isCompactScroll = width < 760.0 && height < 480.0;
            if (isCompactScroll || height < ShortViewHeight)
            {
                // Tiny windows: a share of the height. Short windows: three toolbar lines (essentials, then options), so
                // the sheet music and falling notes keep their minimum heights with every option shown.
                double maxToolbarH = isCompactScroll ? Math.Clamp(height * 0.28, 64.0, 114.0) : ThreeToolbarLinesHeight;
                if (!_isCompactToolbarScroll || Math.Abs(PracticeToolbarScrollViewer.MaxHeight - maxToolbarH) > 0.5)
                {
                    _isCompactToolbarScroll = true;
                    PracticeToolbarScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    PracticeToolbarScrollViewer.MaxHeight = maxToolbarH;
                }
            }
            else if (_isCompactToolbarScroll)
            {
                _isCompactToolbarScroll = false;
                PracticeToolbarScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                PracticeToolbarScrollViewer.MaxHeight = double.PositiveInfinity;
                PracticeToolbarScrollViewer.Offset = Vector.Zero;
            }
        }
    }

    /// <summary>Synchronizes theme state into the Skia controls and triggers visual invalidation.</summary>
    public void ApplyTheme(bool isDarkTheme, ContrastColors? contrast = null)
    {
        FallingNotesCanvas.IsDarkTheme = SheetMusicCanvas.IsDarkTheme = TimelineControl.IsDarkTheme = isDarkTheme;
        FallingNotesCanvas.Contrast = SheetMusicCanvas.Contrast = TimelineControl.Contrast = contrast;
        InvalidateSkiaFrames(force: true);
    }

    /// <summary>Requests a redraw of visible Skia controls whose displayed state changed.</summary>
    public void InvalidateSkiaFrames() => InvalidateSkiaFrames(force: false);
    internal void RequestGpuCachePurge() => SheetMusicCanvas.RequestGpuCachePurge();
    /// <summary>Releases offscreen Skia surface/picture caches when the Practice workspace becomes inactive.</summary>
    public void ReleaseOffscreenCaches()
    {
        FallingNotesCanvas.ReleaseCachedImages();
        TimelineControl.ReleaseCachedImages();
        SheetMusicCanvas.ReleaseCachedPictures();
    }
    /// <summary>Releases any active touch-pressed piano keys on the falling-notes keyboard.</summary>
    public void ReleaseTouchKeys() => FallingNotesCanvas.ReleaseAllTouchKeys();

    private void InvalidateSkiaFrames(bool force) => _sig.Invalidate(this, _boundVm, force);

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _sig.ResetForce();
        DetachViewModel();
        _boundVm = DataContext as PracticeViewModel;
        PracticeEngine? engine = _boundVm?.Engine;
        FallingNotesCanvas.SetEngine(engine);
        SheetMusicCanvas.SetEngine(engine);
        TimelineControl.SetEngine(engine);
        SheetMusicCanvas.NotifyScoreChanged(_boundVm?.CurrentQuantizedScore);
        if (_boundVm is null)
        {
            return;
        }
        ApplyViewMode(_boundVm.SelectedViewMode.Mode);
        ApplyVisualSettings(_boundVm);
        _boundVm.VisualSettingsChanged += OnVisualSettingsChanged;
        _boundVm.SongLoaded += OnSongLoaded;
        _boundVm.ScoreChanged += OnScoreChanged;
        _boundVm.ViewModeChanged += OnViewModeChanged;
    }

    private void DetachViewModel()
    {
        if (_boundVm is null)
        {
            return;
        }
        _boundVm.VisualSettingsChanged -= OnVisualSettingsChanged;
        _boundVm.SongLoaded -= OnSongLoaded;
        _boundVm.ScoreChanged -= OnScoreChanged;
        _boundVm.ViewModeChanged -= OnViewModeChanged;
        _boundVm = null;
    }

    private void OnVisualSettingsChanged()
    {
        if (_boundVm is not null)
        {
            ApplyVisualSettings(_boundVm);
        }
    }
    private void OnSongLoaded(SongModel? song)
    {
        FallingNotesCanvas.NotifySongChanged(song);
        TimelineControl.NotifySongChanged(song);
        _sig.MarkSongDirty();
    }
    private void OnScoreChanged(QuantizedScore? score)
    {
        SheetMusicCanvas.NotifyScoreChanged(score);
        _sig.MarkSheetDirty();
        InvalidateSkiaFrames(force: true);
    }
    private void OnViewModeChanged(PracticeViewMode mode)
    {
        ApplyViewMode(mode);
        _sig.MarkCanvasesDirty();
        InvalidateSkiaFrames(force: true);
    }

    private void ApplyViewMode(PracticeViewMode mode)
    {
        RowDefinitions rows = PracticeCanvasGrid.RowDefinitions;
        if (rows.Count < 3)
        {
            return;
        }
        bool relax = ShouldRelaxCanvasMinHeights(mode);
        _relaxCanvasMinHeights = relax;
        double hostInnerH = GetCanvasHostInnerHeight();
        double splitMin = relax && hostInnerH < 12.0 ? 0.0 : 6.0;

        if (mode == PracticeViewMode.SheetMusic)
        {
            (double kbH, double smSplitMin) = ResolveSheetMusicHeights(relax, hostInnerH);
            SetRow(rows[0], GridLength.Star, relax ? 0 : 152);
            SetRow(rows[1], new GridLength(6, GridUnitType.Pixel), smSplitMin);
            SetRow(rows[2], new GridLength(kbH, GridUnitType.Pixel), relax ? 0 : 88);
            _lastAppliedSheetMusicKbHeight = kbH;
            _lastAppliedSheetMusicSplitterMinHeight = smSplitMin;
            SetCanvasVisibility(sheet: true, divider: true, keyboardOnly: true);
        }
        else if (mode == PracticeViewMode.SplitView)
        {
            _lastAppliedSheetMusicKbHeight = _lastAppliedSheetMusicSplitterMinHeight = double.NaN;
            SetRow(rows[0], new GridLength(44, GridUnitType.Star), relax ? 0 : (_isNarrowLayout ? 120 : 152));
            SetRow(rows[1], new GridLength(6, GridUnitType.Pixel), splitMin);
            SetRow(rows[2], new GridLength(56, GridUnitType.Star), relax ? 0 : (_isNarrowLayout ? 156 : 192));
            SetCanvasVisibility(sheet: true, divider: true, keyboardOnly: false);
        }
        else
        {
            _lastAppliedSheetMusicKbHeight = _lastAppliedSheetMusicSplitterMinHeight = double.NaN;
            SetRow(rows[0], new GridLength(0, GridUnitType.Pixel), 0);
            SetRow(rows[1], new GridLength(0, GridUnitType.Pixel), 0);
            SetRow(rows[2], GridLength.Star, relax ? 0 : 192);
            SheetMusicCanvas.ReleaseCachedPictures();
            SetCanvasVisibility(sheet: false, divider: false, keyboardOnly: false);
        }
    }

    private static void SetRow(RowDefinition row, GridLength height, double minHeight)
    {
        row.Height = height;
        row.MinHeight = minHeight;
    }
    private void SetCanvasVisibility(bool sheet, bool divider, bool keyboardOnly)
    {
        SheetMusicCanvas.IsVisible = sheet;
        SplitViewDivider.IsVisible = divider;
        FallingNotesCanvas.IsVisible = true;
        FallingNotesCanvas.IsKeyboardOnly = keyboardOnly;
        // One "Waiting for chord" pill: on the falling notes when they are shown, otherwise on the sheet.
        SheetMusicCanvas.ShowsWaitingPill = keyboardOnly;
    }

    private void ApplyVisualSettings(PracticeViewModel vm)
    {
        FallingNotesCanvas.FallSpeed = vm.FallSpeed;
        FallingNotesCanvas.ShowNoteNames = SheetMusicCanvas.ShowNoteNames = vm.ShowNoteNames;
        FallingNotesCanvas.RightHandHexColor = SheetMusicCanvas.RightHandHexColor = vm.RightHandColor;
        FallingNotesCanvas.LeftHandHexColor = SheetMusicCanvas.LeftHandHexColor = vm.LeftHandColor;
        InvalidateSkiaFrames(force: true);
    }

    private void OnFallingNotesPianoKeyTouched(int pitch, bool isPressed) => _boundVm?.HandleVirtualPianoKey(pitch, isPressed);
    private void OnTimelineSeekRequested(double targetMs)
    {
        SheetMusicCanvas.ResetUserPan();
        _boundVm?.SeekToMs(targetMs);
        InvalidateSkiaFrames(force: true);
    }
    private void OnTimelineLoopRangeSelected(int startBar, int endBar)
    {
        _boundVm?.SetLoopFromTimeline(startBar, endBar);
        InvalidateSkiaFrames(force: true);
    }

    private static float ComputeTimelineCursorX(SongModel? song, double songMs, float width) =>
        song is null || song.DurationMs <= 0.0 || !float.IsFinite(width) || width <= 1f ? -1f
        : Math.Clamp((float)(songMs / song.DurationMs * width), Math.Min(6f, width * 0.5f), width - Math.Min(6f, width * 0.5f));

    private struct FrameSignature
    {
        private bool _hasSignature, _fallingDirty, _sheetDirty, _timelineDirty;
        private SongModel? _tlSong, _smSong, _fnSong;
        private float _tlW, _tlH, _tlCursorX, _smW, _smH, _smMissFlash, _fnW, _fnH, _fnMetroFlash;
        private double _tlLoopStartMs, _tlLoopEndMs, _smSongMs, _smWaitMs, _fnSongMs;
        private bool _tlLoopEnabled, _smLoopEnabled, _smWaiting, _smMissFlashActive, _fnKeyboardOnly, _fnSustain, _fnCountingIn, _fnWaiting, _fnKeyFlash, _fnMetroActive, _fnMetroDownbeat;
        private PracticeState _smState, _fnState;
        private PracticeMode _smMode, _fnMode;
        private PracticeHand _smHand, _fnHand;
        private int _smHandVer, _smLoopStart, _smLoopEnd, _smWaitRem, _smGradeSum, _smWrongCnt, _smLastWrong, _fnCountBeat, _fnCountTot, _fnWaitRem, _fnHandVer, _fnGradeSum;
        private ulong _fnInLo, _fnInHi, _fnPbLo, _fnPbHi, _fnWtLo, _fnWtHi, _fnWsLo, _fnWsHi;

        public void ResetForce()
        {
            _hasSignature = false;
            _fallingDirty = _sheetDirty = _timelineDirty = true;
        }
        public void MarkSongDirty()
        {
            _fallingDirty = _timelineDirty = true;
        }
        public void MarkSheetDirty() => _sheetDirty = true;
        public void MarkCanvasesDirty()
        {
            _fallingDirty = _sheetDirty = true;
        }

        public void Invalidate(PracticeView view, PracticeViewModel? vm, bool force)
        {
            if (force || vm is null || !_hasSignature)
            {
                if (view.FallingNotesCanvas.IsVisible)
                {
                    view.FallingNotesCanvas.InvalidateVisual();
                }
                if (view.SheetMusicCanvas.IsVisible)
                {
                    view.SheetMusicCanvas.InvalidateVisual();
                }
                view.TimelineControl.InvalidateVisual();
                _fallingDirty = _sheetDirty = _timelineDirty = false;
                if (vm is null)
                {
                    _hasSignature = false;
                    return;
                }
                _hasSignature = true;
                UpdateTimeline(view, vm.Engine.Snapshot, vm.Engine.CurrentSong, captureOnly: true);
                UpdateSheet(view, vm.Engine.Snapshot, vm.Engine.CurrentSong, vm.Engine.Snapshot.PerfectCount + vm.Engine.Snapshot.GoodCount + vm.Engine.Snapshot.OkCount + vm.Engine.Snapshot.MissCount, captureOnly: true);
                UpdateFalling(view, vm.Engine.Snapshot, vm.Engine.CurrentSong, vm.Engine.Snapshot.PerfectCount + vm.Engine.Snapshot.GoodCount + vm.Engine.Snapshot.OkCount + vm.Engine.Snapshot.MissCount, captureOnly: true);
                return;
            }

            PracticeRenderSnapshot snap = vm.Engine.Snapshot;
            SongModel? song = vm.Engine.CurrentSong;
            int gradeSum = snap.PerfectCount + snap.GoodCount + snap.OkCount + snap.MissCount;
            UpdateTimeline(view, snap, song, captureOnly: false);
            if (view.SheetMusicCanvas.IsVisible)
            {
                UpdateSheet(view, snap, song, gradeSum, captureOnly: false);
            }
            if (view.FallingNotesCanvas.IsVisible)
            {
                UpdateFalling(view, snap, song, gradeSum, captureOnly: false);
            }
        }

        private void UpdateTimeline(PracticeView v, PracticeRenderSnapshot snap, SongModel? song, bool captureOnly)
        {
            float w = (float)v.TimelineControl.Bounds.Width, h = (float)v.TimelineControl.Bounds.Height, cx = ComputeTimelineCursorX(song, snap.CurrentSongMs, w);
            if (!captureOnly && !_timelineDirty && ReferenceEquals(song, _tlSong) && Math.Abs(w - _tlW) <= 0.5f && Math.Abs(h - _tlH) <= 0.5f
                && snap.IsLoopEnabled == _tlLoopEnabled && (!snap.IsLoopEnabled || (Math.Abs(snap.LoopStartMs - _tlLoopStartMs) <= 1e-6 && Math.Abs(snap.LoopEndMs - _tlLoopEndMs) <= 1e-6))
                && Math.Abs(cx - _tlCursorX) < 0.2f)
            {
                return;
            }
            if (!captureOnly)
            {
                v.TimelineControl.InvalidateVisual();
            }
            _timelineDirty = false;
            _tlSong = song;
            _tlW = w;
            _tlH = h;
            _tlCursorX = cx;
            _tlLoopEnabled = snap.IsLoopEnabled;
            _tlLoopStartMs = snap.LoopStartMs;
            _tlLoopEndMs = snap.LoopEndMs;
        }

        private void UpdateSheet(PracticeView v, PracticeRenderSnapshot snap, SongModel? song, int gradeSum, bool captureOnly)
        {
            float w = (float)v.SheetMusicCanvas.Bounds.Width, h = (float)v.SheetMusicCanvas.Bounds.Height;
            bool missActive = snap.MissFlashIntensity > 0.02f;
            if (!captureOnly && !_sheetDirty && ReferenceEquals(song, _smSong) && Math.Abs(w - _smW) <= 0.5f && Math.Abs(h - _smH) <= 0.5f
                && Math.Abs(snap.CurrentSongMs - _smSongMs) <= 1e-6 && snap.State == _smState && snap.Mode == _smMode && snap.Hand == _smHand
                && snap.HandAssignmentVersion == _smHandVer && snap.IsLoopEnabled == _smLoopEnabled && snap.LoopStartBar == _smLoopStart && snap.LoopEndBar == _smLoopEnd
                && snap.IsWaitingForChord == _smWaiting && snap.WaitRemainingPitchCount == _smWaitRem && Math.Abs(snap.WaitChordTimeMs - _smWaitMs) <= 1e-6
                && gradeSum == _smGradeSum && snap.WrongNoteCount == _smWrongCnt && snap.LastWrongNoteNumber == _smLastWrong
                && !missActive && !_smMissFlashActive)
            {
                return;
            }
            if (!captureOnly)
            {
                v.SheetMusicCanvas.InvalidateVisual();
            }
            _sheetDirty = false;
            _smSong = song;
            _smW = w;
            _smH = h;
            _smSongMs = snap.CurrentSongMs;
            _smState = snap.State;
            _smMode = snap.Mode;
            _smHand = snap.Hand;
            _smHandVer = snap.HandAssignmentVersion;
            _smLoopEnabled = snap.IsLoopEnabled;
            _smLoopStart = snap.LoopStartBar;
            _smLoopEnd = snap.LoopEndBar;
            _smWaiting = snap.IsWaitingForChord;
            _smWaitRem = snap.WaitRemainingPitchCount;
            _smWaitMs = snap.WaitChordTimeMs;
            _smGradeSum = gradeSum;
            _smWrongCnt = snap.WrongNoteCount;
            _smLastWrong = snap.LastWrongNoteNumber;
            _smMissFlashActive = missActive;
            _smMissFlash = snap.MissFlashIntensity;
        }

        private void UpdateFalling(PracticeView v, PracticeRenderSnapshot snap, SongModel? song, int gradeSum, bool captureOnly)
        {
            float w = (float)v.FallingNotesCanvas.Bounds.Width, h = (float)v.FallingNotesCanvas.Bounds.Height;
            bool kbOnly = v.FallingNotesCanvas.IsKeyboardOnly;
            PackKeyMasks(snap, out ulong inLo, out ulong inHi, out ulong pbLo, out ulong pbHi, out ulong wtLo, out ulong wtHi, out ulong wsLo, out ulong wsHi, out bool anyKeyFlash);
            bool metroActive = (snap.MetronomeEnabled || snap.IsCountingIn) && snap.MetronomeFlashIntensity > 0.001f;
            if (!captureOnly && !_fallingDirty && ReferenceEquals(song, _fnSong) && kbOnly == _fnKeyboardOnly && Math.Abs(w - _fnW) <= 0.5f && Math.Abs(h - _fnH) <= 0.5f
                && (kbOnly || (Math.Abs(snap.CurrentSongMs - _fnSongMs) <= 1e-6 && snap.IsCountingIn == _fnCountingIn && snap.CountInBeatIndex == _fnCountBeat
                    && snap.CountInTotalBeats == _fnCountTot && snap.IsWaitingForChord == _fnWaiting && snap.WaitRemainingPitchCount == _fnWaitRem
                    && snap.Hand == _fnHand && snap.Mode == _fnMode && snap.HandAssignmentVersion == _fnHandVer && gradeSum == _fnGradeSum))
                && snap.State == _fnState && snap.IsSustainPressed == _fnSustain && inLo == _fnInLo && inHi == _fnInHi && pbLo == _fnPbLo && pbHi == _fnPbHi
                && wtLo == _fnWtLo && wtHi == _fnWtHi && wsLo == _fnWsLo && wsHi == _fnWsHi && !anyKeyFlash && !_fnKeyFlash && !metroActive && !_fnMetroActive)
            {
                return;
            }
            if (!captureOnly)
            {
                v.FallingNotesCanvas.InvalidateVisual();
            }
            _fallingDirty = false;
            _fnSong = song;
            _fnKeyboardOnly = kbOnly;
            _fnW = w;
            _fnH = h;
            _fnSongMs = snap.CurrentSongMs;
            _fnState = snap.State;
            _fnSustain = snap.IsSustainPressed;
            _fnCountingIn = snap.IsCountingIn;
            _fnCountBeat = snap.CountInBeatIndex;
            _fnCountTot = snap.CountInTotalBeats;
            _fnWaiting = snap.IsWaitingForChord;
            _fnWaitRem = snap.WaitRemainingPitchCount;
            _fnHand = snap.Hand;
            _fnMode = snap.Mode;
            _fnHandVer = snap.HandAssignmentVersion;
            _fnGradeSum = gradeSum;
            _fnInLo = inLo;
            _fnInHi = inHi;
            _fnPbLo = pbLo;
            _fnPbHi = pbHi;
            _fnWtLo = wtLo;
            _fnWtHi = wtHi;
            _fnWsLo = wsLo;
            _fnWsHi = wsHi;
            _fnKeyFlash = anyKeyFlash;
            _fnMetroActive = metroActive;
            _fnMetroFlash = snap.MetronomeFlashIntensity;
            _fnMetroDownbeat = snap.IsMetronomeDownbeat;
        }

        private static void PackKeyMasks(PracticeRenderSnapshot snap, out ulong inLo, out ulong inHi, out ulong pbLo, out ulong pbHi, out ulong wtLo, out ulong wtHi, out ulong wsLo, out ulong wsHi, out bool anyKeyFlash)
        {
            inLo = inHi = pbLo = pbHi = wtLo = wtHi = wsLo = wsHi = 0;
            anyKeyFlash = false;
            PackHalf(snap, 0, 64, out inLo, out pbLo, out wtLo, out wsLo, ref anyKeyFlash);
            PackHalf(snap, 64, PracticeRenderSnapshot.MidiKeyCount, out inHi, out pbHi, out wtHi, out wsHi, ref anyKeyFlash);
        }

        private static void PackHalf(PracticeRenderSnapshot s, int start, int end, out ulong inM, out ulong pbM, out ulong wtM, out ulong wsM, ref bool anyFlash)
        {
            inM = pbM = wtM = wsM = 0;
            ReadOnlySpan<bool> aIn = s.ActiveInputKeys, aPb = s.ActivePlaybackKeys, wT = s.WaitTargetKeys, wS = s.WaitSatisfiedKeys;
            ReadOnlySpan<float> kf = s.KeyHitFlash;
            for (int i = start; i < end; i++)
            {
                ulong bit = 1UL << (i - start);
                if (aIn[i])
                {
                    inM |= bit;
                }
                if (aPb[i])
                {
                    pbM |= bit;
                }
                if (wT[i])
                {
                    wtM |= bit;
                }
                if (wS[i])
                {
                    wsM |= bit;
                }
                if (kf[i] > 0.01f)
                {
                    anyFlash = true;
                }
            }
        }
    }
}
