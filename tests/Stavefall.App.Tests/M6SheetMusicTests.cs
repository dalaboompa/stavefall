using System.Buffers.Binary;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class M6SheetMusicTests : IDisposable
{
    private static readonly int[] RequiredSmuflCodepoints =
    [
        0xE000, // brace
        0xE050, // gClef
        0xE062, // fClef
        0xE080, 0xE081, 0xE082, 0xE083, 0xE084, 0xE085, 0xE086, 0xE087, 0xE088, 0xE089,
        0xE0A2, 0xE0A3, 0xE0A4,
        0xE1E7,
        0xE240, 0xE241, 0xE242, 0xE243, 0xE244, 0xE245,
        0xE260, 0xE261, 0xE262,
        0xE4E3, 0xE4E4, 0xE4E5, 0xE4E6, 0xE4E7, 0xE4E8
    ];

    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M6SheetMusicTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m6", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _settingsDir = Path.Combine(_scratchRoot, "Settings");
        _historyDir = Path.Combine(_scratchRoot, "History");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_historyDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public void BravuraFontResource_LoadsAndContainsAllRequiredSmuflGlyphs()
    {
        string bravuraPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "Bravura.otf");
        Assert.True(File.Exists(bravuraPath), $"Expected Bravura.otf at {bravuraPath}.");
        using SKTypeface? typeface = SKTypeface.FromFile(bravuraPath);
        Assert.NotNull(typeface);
        using var font = new SKFont(typeface, 28f);

        foreach (int codepoint in RequiredSmuflCodepoints)
        {
            ushort glyphId = font.GetGlyph(codepoint);
            Assert.True(glyphId != 0, $"Missing Bravura SMuFL glyph for U+{codepoint:X4}");
        }

        using var control = new SheetMusicRenderer();
        Assert.True(control.HasBravuraGlyphsLoaded());
    }

    [Theory]
    [InlineData(QuantizationGrid.Quarter, false)]
    [InlineData(QuantizationGrid.Eighth, true)]
    [InlineData(QuantizationGrid.Sixteenth, false)]
    [InlineData(QuantizationGrid.ThirtySecond, true)]
    public void SheetMusicRenderer_WarmDrawFrame_AllocatesZeroManagedBytes_AndRendersDistinctPixels(
        QuantizationGrid grid,
        bool isDarkTheme)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 2);
        engine.Play();

        clock.AdvanceMs(350.0);
        // Play one wrong note to populate WrongNoteMarkers + MissFlashIntensity
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, grid);
        var sheet = new SheetMusicRenderer
        {
            IsDarkTheme = isDarkTheme,
            ShowNoteNames = true
        };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 412, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // Warm-up frames (allocate cached Skia blobs/layouts once)
        sheet.DrawFrame(canvas, 1280f, 412f);
        clock.AdvanceMs(400.0);
        engine.Update(clock.NowTicks);
        sheet.DrawFrame(canvas, 1280f, 412f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 1280f, 412f);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();
        Assert.NotNull(pix);
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    [Fact]
    public void SheetMusicRenderer_LightVsDark_AndWrongNoteHighlights_ProduceDistinctPixels()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var lightSurface = SKSurface.Create(new SKImageInfo(1280, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var darkSurface = SKSurface.Create(new SKImageInfo(1280, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var wrongSurface = SKSurface.Create(new SKImageInfo(1280, 400, SKColorType.Bgra8888, SKAlphaType.Premul));

        sheet.DrawFrame(lightSurface.Canvas, 1280f, 400f);

        sheet.IsDarkTheme = true;
        sheet.DrawFrame(darkSurface.Canvas, 1280f, 400f);

        sheet.IsDarkTheme = false;
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        sheet.DrawFrame(wrongSurface.Canvas, 1280f, 400f);

        using SKImage lightImg = lightSurface.Snapshot();
        using SKImage darkImg = darkSurface.Snapshot();
        using SKImage wrongImg = wrongSurface.Snapshot();
        using SKPixmap lightPix = lightImg.PeekPixels();
        using SKPixmap darkPix = darkImg.PeekPixels();
        using SKPixmap wrongPix = wrongImg.PeekPixels();

        Assert.True(CountDifferingPixels(lightPix, darkPix) > 5000);
        Assert.True(CountDifferingPixels(lightPix, wrongPix) > 20);
    }

    [Fact]
    public void FallingNotesRenderer_IsKeyboardOnly_RendersZeroAlloc88KeyStrip()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        var control = new FallingNotesRenderer
        {
            IsKeyboardOnly = true,
            ShowNoteNames = true
        };
        control.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 88, SKColorType.Bgra8888, SKAlphaType.Premul));
        control.DrawFrame(surface.Canvas, 1280f, 88f);
        control.DrawFrame(surface.Canvas, 1280f, 88f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(surface.Canvas, 1280f, 88f);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    [Fact]
    public void SwitchingViewModesMidPlayback_PreservesEngineStateTempoLoopComboAndMonotonicTime()
    {
        using var harness = CreateHarness(new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        harness.ViewModel.Practice.LoadSong(song);
        harness.ViewModel.NavigateToPractice();
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SetTempo(85);
        harness.ViewModel.Practice.LoopStartBar = 1m;
        harness.ViewModel.Practice.LoopEndBar = 2m;
        harness.ViewModel.Practice.IsLoopEnabled = true;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        harness.Clock.AdvanceMs(250.0);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        double t1 = harness.Engine.Snapshot.CurrentSongMs;
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[1];
        harness.Clock.AdvanceMs(200.0);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        double t2 = harness.Engine.Snapshot.CurrentSongMs;

        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.Equal(85, harness.Engine.TempoPercent);
        Assert.True(harness.Engine.Loop.IsEnabled);
        Assert.True(t2 > t1);

        harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[2];
        harness.ViewModel.Practice.SelectedQuantization = harness.ViewModel.Practice.AvailableQuantizations[1];
        harness.Clock.AdvanceMs(200.0);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        double t3 = harness.Engine.Snapshot.CurrentSongMs;

        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.Equal(QuantizationGrid.Eighth, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
        Assert.True(t3 > t2);

        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }

    [Theory]
    [InlineData(1280, 720, false, PracticeViewMode.FallingNotes)]
    [InlineData(1280, 720, true, PracticeViewMode.SheetMusic)]
    [InlineData(1280, 720, false, PracticeViewMode.SplitView)]
    [InlineData(1024, 640, true, PracticeViewMode.SheetMusic)]
    [InlineData(1024, 640, false, PracticeViewMode.SplitView)]
    public void PracticeRenderers_AllViewModesAndResolutions_RenderNonUniformFrames(
        int width,
        int height,
        bool isDark,
        PracticeViewMode viewMode)
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        harness.ViewModel.Practice.LoadSong(song);
        harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == viewMode);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = isDark, ShowNoteNames = true };
        using var notes = new FallingNotesRenderer { IsDarkTheme = isDark, ShowNoteNames = true, IsKeyboardOnly = viewMode == PracticeViewMode.SheetMusic };
        sheet.SetEngine(harness.Engine);
        sheet.NotifyScoreChanged(harness.ViewModel.Practice.CurrentQuantizedScore);
        notes.SetEngine(harness.Engine);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        if (viewMode != PracticeViewMode.FallingNotes)
        {
            Assert.NotNull(harness.ViewModel.Practice.CurrentQuantizedScore);
            sheet.DrawFrame(surface.Canvas, width, viewMode == PracticeViewMode.SheetMusic ? height - 112f : height * 0.48f);
            using SKImage img = surface.Snapshot();
            using SKPixmap pix = img.PeekPixels();
            Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
        }

        notes.DrawFrame(surface.Canvas, width, viewMode == PracticeViewMode.SheetMusic ? 112f : height * 0.52f);
        using SKImage nImg = surface.Snapshot();
        using SKPixmap nPix = nImg.PeekPixels();
        Assert.True(HasNonUniformPixels(nPix.GetPixelSpan()));
    }

    [Theory]
    [InlineData(488f, 261f)]
    [InlineData(261f, 488f)]
    public void SheetMusicRenderer_HeightChangeWithClampedStaffSpace_MatchesFreshRenderWithZeroDifferingPixelsAndZeroAlloc(
        float initialHeight,
        float targetHeight)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 2);
        engine.Play();
        clock.AdvanceMs(350.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        // Control A: fresh control rendered directly at targetHeight
        var freshControl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        freshControl.SetEngine(engine);
        freshControl.NotifyScoreChanged(score);

        // Control B: rendered at initialHeight first (where staffSpace clamps at 9.5f), then resized to targetHeight
        var resizedControl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        resizedControl.SetEngine(engine);
        resizedControl.NotifyScoreChanged(score);

        const float width = 1280f;
        using var initialSurface = SKSurface.Create(new SKImageInfo((int)width, (int)initialHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var freshSurface = SKSurface.Create(new SKImageInfo((int)width, (int)targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var resizedSurface = SKSurface.Create(new SKImageInfo((int)width, (int)targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));

        resizedControl.DrawFrame(initialSurface.Canvas, width, initialHeight);
        resizedControl.DrawFrame(resizedSurface.Canvas, width, targetHeight);
        freshControl.DrawFrame(freshSurface.Canvas, width, targetHeight);

        using SKImage freshImg = freshSurface.Snapshot();
        using SKImage resizedImg = resizedSurface.Snapshot();
        using SKPixmap freshPix = freshImg.PeekPixels();
        using SKPixmap resizedPix = resizedImg.PeekPixels();

        Assert.Equal(0, CountDifferingPixels(freshPix, resizedPix));

        // Steady-state frame at the new height must allocate 0 managed bytes
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        resizedControl.DrawFrame(resizedSurface.Canvas, width, targetHeight);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);
    }

    [Theory]
    [InlineData(false, 488f, 261f)]
    [InlineData(true, 488f, 261f)]
    [InlineData(false, 261f, 488f)]
    [InlineData(true, 261f, 488f)]
    public void SheetMusicRenderer_SwitchingSheetAndSplitHeights_MatchesDirectRenderPixels(
        bool isDark,
        float initialHeight,
        float targetHeight)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        using var harness = CreateHarness();
        harness.ViewModel.Practice.LoadSong(song);
        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, harness.Engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        using var switched = new SheetMusicRenderer { IsDarkTheme = isDark, ShowNoteNames = true };
        using var direct = new SheetMusicRenderer { IsDarkTheme = isDark, ShowNoteNames = true };
        switched.SetEngine(harness.Engine);
        direct.SetEngine(harness.Engine);
        switched.NotifyScoreChanged(score);
        direct.NotifyScoreChanged(score);

        using var initSurf = SKSurface.Create(new SKImageInfo(1280, (int)initialHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var switchedSurf = SKSurface.Create(new SKImageInfo(1280, (int)targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var directSurf = SKSurface.Create(new SKImageInfo(1280, (int)targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));

        switched.DrawFrame(initSurf.Canvas, 1280f, initialHeight);
        switched.DrawFrame(switchedSurf.Canvas, 1280f, targetHeight);
        direct.DrawFrame(directSurf.Canvas, 1280f, targetHeight);

        using SKImage imgA = switchedSurf.Snapshot();
        using SKImage imgB = directSurf.Snapshot();
        Assert.Equal(0, CountDifferingPixels(imgA.PeekPixels(), imgB.PeekPixels()));
    }

    [Fact]
    public void SheetMusicRenderer_PartialBarlineCrossingChord_TiesOnlyCrossingNotehead()
    {
        var song = new SongModel(
            Id: "partial-tie-test",
            Title: "Partial Tie",
            FilePath: "partial-tie.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 2, 0, 63.5, 60, 67, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right), // C4 ends at barline
                new SongNote(1, 0, 0, 67, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right) // G4 crosses barline
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);

        QuantizedScore partialScore = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        var control = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        control.NotifyScoreChanged(partialScore);

        using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        control.DrawFrame(surface.Canvas, 800f, 320f);

        // Only G4 ties across the barline; C4 must NOT be marked tied.
        Assert.Equal(1, control.CountTiedNoteheads());
    }

    [Fact]
    public void SheetMusicRenderer_DisplacedSecondChordOnLedgerLine_WidensLedgerLineOnDisplacedSide()
    {
        SongModel singleNoteSong = CreateLedgerTestSong(
        [
            new SongNote(0, 0, 0, 55, 100, 0, 480, 0.0, 500.0, HandAssignment.Right) // G3 (step -5)
        ]);
        SongModel secondChordSong = CreateLedgerTestSong(
        [
            new SongNote(0, 0, 0, 55, 100, 0, 480, 0.0, 500.0, HandAssignment.Right), // G3 (step -5)
            new SongNote(1, 0, 0, 57, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)  // A3 (step -4, displaced right)
        ]);

        var singleCtrl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        singleCtrl.NotifyScoreChanged(SheetMusicQuantizer.Quantize(singleNoteSong, QuantizationGrid.Sixteenth));

        var chordCtrl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        chordCtrl.NotifyScoreChanged(SheetMusicQuantizer.Quantize(secondChordSong, QuantizationGrid.Sixteenth));

        const int w = 640;
        const int h = 320;
        using var singleSurface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var chordSurface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));

        singleCtrl.DrawFrame(singleSurface.Canvas, w, h);
        chordCtrl.DrawFrame(chordSurface.Canvas, w, h);

        using SKImage singleImg = singleSurface.Snapshot();
        using SKImage chordImg = chordSurface.Snapshot();
        using SKPixmap singlePix = singleImg.PeekPixels();
        using SKPixmap chordPix = chordImg.PeekPixels();

        // At height 320: s = 9.5, trebleTopY = (320 - 15.5*9.5)*0.5 = 86.375, trebleBottomY = 124.375.
        // C4 ledger line (step -2) sits at y = 124.375 + 9.5 = 133.875 (rows 133..135), with NO noteheads on step -2.
        (int singleMinX, int singleMaxX) = FindDarkPixelHorizontalSpan(singlePix, startX: 75, endX: 160, yMin: 133, yMax: 135);
        (int chordMinX, int chordMaxX) = FindDarkPixelHorizontalSpan(chordPix, startX: 75, endX: 160, yMin: 133, yMax: 135);

        Assert.True(singleMinX > 0 && chordMinX > 0);
        // Non-displaced left side stays unchanged; displaced right side widens noticeably.
        Assert.Equal(singleMinX, chordMinX);
        Assert.True(chordMaxX >= singleMaxX + 6, $"Expected displaced ledger right edge ({chordMaxX}) to widen beyond single-note ({singleMaxX}).");
    }

    [Fact]
    public void SheetMusicRenderer_StemDownChordWithSecondDisplacementAndAccidentals_PositionsAccidentalsLeftOfDisplacedHead()
    {
        // High treble harmonic second [C#6 (85), D#6 (87)] forces StemDirection.Down with NeedsSecondDisplacement on D#6.
        SongModel song = new(
            Id: "stem-down-second-accidental",
            Title: "Stem Down Second Accidental",
            FilePath: "stem-down-second.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 2, 0, 86.0, 85, 87, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 85, 100, 0, 480, 0.0, 500.0, HandAssignment.Right), // C#6
                new SongNote(1, 0, 0, 87, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)  // D#6
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        var control = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        control.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        control.DrawFrame(surface.Canvas, 800f, 320f);

        var positions = control.GetRenderedNotePositionsForTest();
        Assert.Equal(2, positions.Length);
        float leftmostHeadX = positions.Min(p => p.HeadX);
        Assert.Contains(positions, p => p.MidiNoteNumber == 87 && p.NeedsSecondDisplacement);
        foreach (var pos in positions)
        {
            Assert.True(
                pos.AccidentalX <= leftmostHeadX - 4.0f,
                $"Accidental for MIDI {pos.MidiNoteNumber} (AccidentalX={pos.AccidentalX:F2}) overlaps leftmost notehead (leftmostHeadX={leftmostHeadX:F2}).");
        }
    }

    [Fact]
    public void SheetMusicRenderer_ThreeAndFourNoteChordsWithSecondsAndAccidentals_DoNotOverlapHeads()
    {
        // 1. 3-note StemUp chord with second + accidentals: [C#4 (61), D#4 (63), F#4 (66)]
        SongModel stemUpSong = new(
            Id: "stem-up-3note-acc",
            Title: "Stem Up 3-Note",
            FilePath: "stem-up-3.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 3, 0, 63.3, 61, 66, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 61, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 63, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 66, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var upCtrl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        upCtrl.NotifyScoreChanged(SheetMusicQuantizer.Quantize(stemUpSong, QuantizationGrid.Sixteenth));
        using (var upSurface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul)))
        {
            upCtrl.DrawFrame(upSurface.Canvas, 800f, 320f);
        }

        var upPositions = upCtrl.GetRenderedNotePositionsForTest();
        Assert.Equal(3, upPositions.Length);
        float upLeftmostHeadX = upPositions.Min(p => p.HeadX);
        Assert.Contains(upPositions, p => p.MidiNoteNumber == 63 && p.NeedsSecondDisplacement);
        foreach (var pos in upPositions)
        {
            Assert.True(
                pos.AccidentalX < upLeftmostHeadX - 3.0f,
                $"StemUp MIDI {pos.MidiNoteNumber} accidental ({pos.AccidentalX:F2}) collided with leftmost head ({upLeftmostHeadX:F2}).");
        }

        // 2. 4-note StemDown chord with seconds + accidentals: [C#6 (85), D#6 (87), F#6 (90), G#6 (92)]
        SongModel stemDownSong = new(
            Id: "stem-down-4note-acc",
            Title: "Stem Down 4-Note",
            FilePath: "stem-down-4.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 4, 0, 88.5, 85, 92, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 85, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 87, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 90, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 92, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var downCtrl = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        downCtrl.NotifyScoreChanged(SheetMusicQuantizer.Quantize(stemDownSong, QuantizationGrid.Sixteenth));
        using (var downSurface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul)))
        {
            downCtrl.DrawFrame(downSurface.Canvas, 800f, 320f);
        }

        var downPositions = downCtrl.GetRenderedNotePositionsForTest();
        Assert.Equal(4, downPositions.Length);
        float downLeftmostHeadX = downPositions.Min(p => p.HeadX);
        Assert.Contains(downPositions, p => p.NeedsSecondDisplacement);
        foreach (var pos in downPositions)
        {
            Assert.True(
                pos.AccidentalX < downLeftmostHeadX - 3.0f,
                $"StemDown MIDI {pos.MidiNoteNumber} accidental ({pos.AccidentalX:F2}) collided with leftmost head ({downLeftmostHeadX:F2}).");
        }
    }

    [Fact]
    public void PracticeViewModel_ViewModeAndSettingsChanges_PreservePerSongSplitPointAndGrandStaffStaves()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        // 1. Import single-track C major scale (MIDI 60..72), set per-song SplitPoint = 67, launch practice
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        Assert.NotNull(harness.ViewModel.Library.SelectedSong);
        harness.ViewModel.Library.SplitPoint = 67;
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        Assert.Equal(67, harness.Engine.SplitPoint);
        Assert.Contains(harness.Engine.Snapshot.NoteHands.ToArray(), h => h == HandAssignment.Left);

        // 2. Switch ViewMode, Quantization, ShowNoteNames, FallSpeed, Theme, and global DefaultSplitPoint
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == PracticeViewMode.SheetMusic);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.SelectedQuantization =
            harness.ViewModel.Practice.AvailableQuantizations.First(o => o.Grid == QuantizationGrid.Eighth);
        harness.ViewModel.Practice.ShowNoteNames = false;
        harness.ViewModel.Practice.FallSpeed = 1.5;
        harness.ViewModel.SelectedTheme = "Dark";
        harness.ViewModel.Settings.DefaultSplitPoint = 64;

        Assert.Equal(67, harness.Engine.SplitPoint);
        Assert.Equal(67, harness.ViewModel.Library.SelectedSong!.Entry.SplitPoint);
        Assert.NotNull(harness.ViewModel.Practice.CurrentQuantizedScore);
        Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));
        Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.TrebleEvents.Any(e => !e.IsRest));

        // 3. Explicitly changing per-song Library.SplitPoint = 60 updates live engine and notation
        harness.ViewModel.Library.SplitPoint = 60;

        Assert.Equal(60, harness.Engine.SplitPoint);
        Assert.DoesNotContain(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));

        // 4. A song with Entry.SplitPoint == null inherits global Settings.DefaultSplitPoint
        harness.ViewModel.Settings.DefaultSplitPoint = 60;
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        Assert.NotNull(harness.ViewModel.Library.SelectedSong);
        Assert.Null(harness.ViewModel.Library.SelectedSong!.Entry.SplitPoint);

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.Equal(60, harness.Engine.SplitPoint);
        Assert.DoesNotContain(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));

        harness.ViewModel.Settings.DefaultSplitPoint = 67;
        Assert.Equal(67, harness.Engine.SplitPoint);
        Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));
    }

    [Fact]
    public void MainViewModel_InjectedEngineWithoutSong_SyncsDefaultSplitPoint_AndPreservesCustomGradingWindows()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        settingsStore.Save(new AppSettings { SplitPoint = 64 });
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        using var fakeInput = new FakeMidiInput();
        using var fakeOutput = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        var customSettings = new AppSettings
        {
            SplitPoint = 60,
            LatencyOffsetMs = -42.0,
            PerfectMs = 35,
            GoodMs = 80,
            OkMs = 120
        };
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: null,
            settings: customSettings,
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        using var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            new NullClickPlayer());

        Assert.Equal(64, engine.SplitPoint);
        Assert.Equal(-42.0, engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(35.0, engine.GradingWindows.PerfectMs);

        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, vm.Library.ImportFiles([samplePath]));
        vm.Library.PracticeSelectedSongCommand.Execute(null);

        Assert.Equal(64, engine.SplitPoint);
    }

    private TestHarness CreateHarness(AppSettings? initialSettings = null)
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        if (initialSettings is not null)
        {
            settingsStore.Save(initialSettings);
        }
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
            settings: settingsStore.Load(),
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            new NullClickPlayer());

        return new TestHarness(clock, fakeInput, fakeOutput, deviceManager, engine, vm);
    }

    private static bool HasNonUniformPixels(ReadOnlySpan<byte> bgraBytes)
    {
        if (bgraBytes.Length < 8)
        {
            return false;
        }

        uint first = BinaryPrimitives.ReadUInt32LittleEndian(bgraBytes.Slice(0, 4));
        for (int i = 4; i + 4 <= bgraBytes.Length; i += 64)
        {
            uint pixel = BinaryPrimitives.ReadUInt32LittleEndian(bgraBytes.Slice(i, 4));
            if (pixel != first)
            {
                return true;
            }
        }

        return false;
    }

    private static int CountDifferingPixels(SKPixmap a, SKPixmap b)
    {
        ReadOnlySpan<byte> spanA = a.GetPixelSpan();
        ReadOnlySpan<byte> spanB = b.GetPixelSpan();
        int len = Math.Min(spanA.Length, spanB.Length);
        int diff = 0;
        for (int i = 0; i + 4 <= len; i += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(spanA.Slice(i, 4)) !=
                BinaryPrimitives.ReadUInt32LittleEndian(spanB.Slice(i, 4)))
            {
                diff++;
            }
        }

        return diff;
    }

    private static (int MinX, int MaxX) FindDarkPixelHorizontalSpan(SKPixmap pix, int startX, int endX, int yMin, int yMax)
    {
        int minX = int.MaxValue;
        int maxX = int.MinValue;
        ReadOnlySpan<byte> span = pix.GetPixelSpan();
        int rowBytes = pix.RowBytes;

        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = startX; x <= endX; x++)
            {
                int idx = y * rowBytes + x * 4;
                byte b = span[idx];
                byte g = span[idx + 1];
                byte r = span[idx + 2];
                if (r < 200 || g < 200 || b < 200)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                }
            }
        }

        return minX <= maxX ? (minX, maxX) : (-1, -1);
    }

    private static SongModel CreateLedgerTestSong(IReadOnlyList<SongNote> notes)
    {
        return new SongModel(
            Id: "ledger-test",
            Title: "Ledger Test",
            FilePath: "ledger.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", notes.Count, 0, 56.0, 55, 57, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
    }

    private sealed class NullClickPlayer : IMetronomeClickPlayer
    {
        public void PlayClick(bool isDownbeat)
        {
        }
        public void Dispose()
        {
        }
    }

    private sealed class TestHarness : IDisposable
    {
        public TestHarness(
            FakePracticeClock clock,
            FakeMidiInput fakeInput,
            FakeMidiOutput fakeOutput,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            MainViewModel viewModel)
        {
            Clock = clock;
            FakeInput = fakeInput;
            FakeOutput = fakeOutput;
            DeviceManager = deviceManager;
            Engine = engine;
            ViewModel = viewModel;
        }

        public FakePracticeClock Clock
        {
            get;
        }
        public FakeMidiInput FakeInput
        {
            get;
        }
        public FakeMidiOutput FakeOutput
        {
            get;
        }
        public MidiDeviceManager DeviceManager
        {
            get;
        }
        public PracticeEngine Engine
        {
            get;
        }
        public MainViewModel ViewModel
        {
            get;
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
