using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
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

    [AvaloniaFact]
    public void BravuraFontResource_LoadsAndContainsAllRequiredSmuflGlyphs()
    {
        using Stream stream = AssetLoader.Open(new Uri("avares://Stavefall.App/Assets/Fonts/Bravura.otf"));
        using SKData data = SKData.Create(stream);
        using SKTypeface? typeface = SKTypeface.FromData(data);
        Assert.NotNull(typeface);
        using var font = new SKFont(typeface, 28f);

        foreach (int codepoint in RequiredSmuflCodepoints)
        {
            ushort glyphId = font.GetGlyph(codepoint);
            Assert.True(glyphId != 0, $"Missing Bravura SMuFL glyph for U+{codepoint:X4}");
        }

        var control = new SheetMusicControl();
        Assert.True(control.HasBravuraGlyphsLoaded());
    }

    [AvaloniaTheory]
    [InlineData(QuantizationGrid.Quarter, false)]
    [InlineData(QuantizationGrid.Eighth, true)]
    [InlineData(QuantizationGrid.Sixteenth, false)]
    [InlineData(QuantizationGrid.ThirtySecond, true)]
    public void SheetMusicControl_WarmDrawFrame_AllocatesZeroManagedBytes_AndRendersDistinctPixels(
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
        var sheet = new SheetMusicControl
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

    [AvaloniaFact]
    public void SheetMusicControl_LightVsDark_AndWrongNoteHighlights_ProduceDistinctPixels()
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
        var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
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

    [AvaloniaFact]
    public void FallingNotesControl_IsKeyboardOnly_RendersZeroAlloc88KeyStrip()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        var control = new FallingNotesControl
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

    [AvaloniaFact]
    public void SwitchingViewModesMidPlayback_PreservesEngineStateTempoLoopComboAndMonotonicTime()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var window = new MainWindow { DataContext = harness.ViewModel, Width = 1280, Height = 720 };
        window.Show();

        try
        {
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

            // Switch to SheetMusic mid-playback
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[1];
            harness.Clock.AdvanceMs(200.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            double t2 = harness.Engine.Snapshot.CurrentSongMs;

            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
            Assert.Equal(85, harness.Engine.TempoPercent);
            Assert.True(harness.Engine.Loop.IsEnabled);
            Assert.True(t2 > t1);

            // Switch to SplitView and change quantization grid mid-playback
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[2];
            harness.ViewModel.Practice.SelectedQuantization = harness.ViewModel.Practice.AvailableQuantizations[1]; // 1/8
            harness.Clock.AdvanceMs(200.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            double t3 = harness.Engine.Snapshot.CurrentSongMs;

            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
            Assert.Equal(QuantizationGrid.Eighth, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
            Assert.True(t3 > t2);

            // Stop playback and confirm ShouldContinueRendering returns false when idle in SheetMusic/SplitView
            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720, "Light", PracticeViewMode.FallingNotes)]
    [InlineData(1280, 720, "Dark", PracticeViewMode.SheetMusic)]
    [InlineData(1280, 720, "Light", PracticeViewMode.SplitView)]
    [InlineData(1024, 640, "Dark", PracticeViewMode.SheetMusic)]
    [InlineData(1024, 640, "Light", PracticeViewMode.SplitView)]
    public void PracticeView_AllViewModesAndResolutions_HaveZeroOverlapClippingAndValidRenderedFrames(
        double width,
        double height,
        string theme,
        PracticeViewMode viewMode)
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.SelectedTheme = theme;
            harness.ViewModel.Practice.LoadSong(song);
            harness.ViewModel.NavigateToPractice();
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == viewMode);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);

            var sheetCanvas = practiceView!.FindControl<SheetMusicControl>("SheetMusicCanvas");
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas");
            Assert.NotNull(sheetCanvas);
            Assert.NotNull(fallingCanvas);

            if (viewMode == PracticeViewMode.FallingNotes)
            {
                Assert.False(sheetCanvas!.IsVisible);
                Assert.True(fallingCanvas!.IsVisible);
                Assert.False(fallingCanvas.IsKeyboardOnly);
                Assert.True(fallingCanvas.Bounds.Height > 200);
            }
            else if (viewMode == PracticeViewMode.SheetMusic)
            {
                Assert.True(sheetCanvas!.IsVisible);
                Assert.True(fallingCanvas!.IsVisible);
                Assert.True(fallingCanvas.IsKeyboardOnly);
                Assert.True(sheetCanvas.Bounds.Height > 150);
                Assert.Equal(88.0, fallingCanvas.Bounds.Height, 1.0);
            }
            else
            {
                Assert.True(sheetCanvas!.IsVisible);
                Assert.True(fallingCanvas!.IsVisible);
                Assert.False(fallingCanvas.IsKeyboardOnly);
                Assert.True(sheetCanvas.Bounds.Height > 100);
                Assert.True(fallingCanvas.Bounds.Height > 100);
            }

            // Verify zero clipping & zero overlap in Row 1 WrapPanel
            WrapPanel? toolbarWrapPanel = practiceView.GetVisualDescendants().OfType<WrapPanel>().FirstOrDefault();
            Assert.NotNull(toolbarWrapPanel);
            var groupRects = new List<Rect>();
            foreach (Control child in toolbarWrapPanel!.Children)
            {
                if (!child.IsVisible)
                {
                    continue;
                }

                Point? origin = child.TranslatePoint(new Point(0, 0), window);
                Assert.NotNull(origin);
                var rect = new Rect(origin!.Value, child.Bounds.Size);
                Assert.True(rect.Width > 0 && rect.Height > 0);
                Assert.True(rect.Left >= -0.5 && rect.Right <= width + 0.5 && rect.Top >= -0.5 && rect.Bottom <= height + 0.5,
                    $"Practice toolbar group clipped outside {width}x{height} in {viewMode}: {rect}");
                groupRects.Add(rect);
            }

            for (int i = 0; i < groupRects.Count; i++)
            {
                for (int j = i + 1; j < groupRects.Count; j++)
                {
                    Rect overlap = groupRects[i].Intersect(groupRects[j]);
                    Assert.False(overlap.Width > 0.5 && overlap.Height > 0.5,
                        $"Practice toolbar groups overlapped by {overlap} at {width}x{height} in {viewMode}.");
                }
            }

            // Capture real headless rendered frame and assert non-uniform pixels
            using WriteableBitmap? frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            Assert.True(FrameHasMultipleColors(frame!));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(488f, 261f)]
    [InlineData(261f, 488f)]
    public void SheetMusicControl_HeightChangeWithClampedStaffSpace_MatchesFreshRenderWithZeroDifferingPixelsAndZeroAlloc(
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
        var freshControl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        freshControl.SetEngine(engine);
        freshControl.NotifyScoreChanged(score);

        // Control B: rendered at initialHeight first (where staffSpace clamps at 9.5f), then resized to targetHeight
        var resizedControl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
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

    [AvaloniaTheory]
    [InlineData("Light", PracticeViewMode.SheetMusic, PracticeViewMode.SplitView)]
    [InlineData("Dark", PracticeViewMode.SheetMusic, PracticeViewMode.SplitView)]
    [InlineData("Light", PracticeViewMode.SplitView, PracticeViewMode.SheetMusic)]
    [InlineData("Dark", PracticeViewMode.SplitView, PracticeViewMode.SheetMusic)]
    public void MainWindow_SwitchingSheetMusicAndSplitView_MatchesDirectRenderInsideSheetMusicBounds(
        string theme,
        PracticeViewMode initialMode,
        PracticeViewMode targetMode)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        using var switchedHarness = CreateHarness();
        using var directHarness = CreateHarness();

        var switchedWindow = new MainWindow { DataContext = switchedHarness.ViewModel, Width = 1280, Height = 720 };
        var directWindow = new MainWindow { DataContext = directHarness.ViewModel, Width = 1280, Height = 720 };
        switchedWindow.Show();
        directWindow.Show();

        try
        {
            switchedHarness.ViewModel.SelectedTheme = theme;
            switchedHarness.ViewModel.Practice.LoadSong(song);
            switchedHarness.ViewModel.NavigateToPractice();
            switchedHarness.ViewModel.Practice.SelectedViewMode =
                switchedHarness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == initialMode);
            Dispatcher.UIThread.RunJobs();
            switchedWindow.UpdateLayout();
            using (WriteableBitmap? warmFrame = switchedWindow.CaptureRenderedFrame())
            {
                Assert.NotNull(warmFrame);
            }

            // Switch to targetMode
            switchedHarness.ViewModel.Practice.SelectedViewMode =
                switchedHarness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == targetMode);
            Dispatcher.UIThread.RunJobs();
            switchedWindow.UpdateLayout();
            using WriteableBitmap? switchedFrame = switchedWindow.CaptureRenderedFrame();
            Assert.NotNull(switchedFrame);

            // Direct window opened directly in targetMode
            directHarness.ViewModel.SelectedTheme = theme;
            directHarness.ViewModel.Practice.LoadSong(song);
            directHarness.ViewModel.NavigateToPractice();
            directHarness.ViewModel.Practice.SelectedViewMode =
                directHarness.ViewModel.Practice.AvailableViewModes.First(o => o.Mode == targetMode);
            Dispatcher.UIThread.RunJobs();
            directWindow.UpdateLayout();
            using WriteableBitmap? directFrame = directWindow.CaptureRenderedFrame();
            Assert.NotNull(directFrame);

            var switchedSheet = switchedWindow.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var directSheet = directWindow.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;

            Point? switchedOrigin = switchedSheet.TranslatePoint(new Point(0, 0), switchedWindow);
            Point? directOrigin = directSheet.TranslatePoint(new Point(0, 0), directWindow);
            Assert.NotNull(switchedOrigin);
            Assert.NotNull(directOrigin);
            Assert.Equal(directSheet.Bounds.Width, switchedSheet.Bounds.Width, 0.5);
            Assert.Equal(directSheet.Bounds.Height, switchedSheet.Bounds.Height, 0.5);

            var region = new Rect(
                switchedOrigin!.Value.X,
                switchedOrigin.Value.Y,
                switchedSheet.Bounds.Width,
                switchedSheet.Bounds.Height);
            int differingPixels = CountDifferingPixelsInRegion(switchedFrame!, directFrame!, region);
            Assert.Equal(0, differingPixels);
        }
        finally
        {
            switchedWindow.Close();
            directWindow.Close();
        }
    }

    [AvaloniaFact]
    public void SheetMusicControl_PartialBarlineCrossingChord_TiesOnlyCrossingNotehead()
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
        var control = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
        control.NotifyScoreChanged(partialScore);

        using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        control.DrawFrame(surface.Canvas, 800f, 320f);

        // Only G4 ties across the barline; C4 must NOT be marked tied.
        Assert.Equal(1, control.CountTiedNoteheads());
    }

    [AvaloniaFact]
    public void SheetMusicControl_DisplacedSecondChordOnLedgerLine_WidensLedgerLineOnDisplacedSide()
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

        var singleCtrl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
        singleCtrl.NotifyScoreChanged(SheetMusicQuantizer.Quantize(singleNoteSong, QuantizationGrid.Sixteenth));

        var chordCtrl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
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

    [AvaloniaFact]
    public void SheetMusicControl_StemDownChordWithSecondDisplacementAndAccidentals_PositionsAccidentalsLeftOfDisplacedHead()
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
        var control = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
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

    [AvaloniaFact]
    public void SheetMusicControl_ThreeAndFourNoteChordsWithSecondsAndAccidentals_DoNotOverlapHeads()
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

        var upCtrl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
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

        var downCtrl = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = false };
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

    [AvaloniaFact]
    public void PracticeViewModel_ViewModeAndSettingsChanges_PreservePerSongSplitPointAndGrandStaffStaves()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1280,
            Height = 720
        };
        window.Show();

        try
        {
            // 1. Import single-track C major scale (MIDI 60..72), set per-song SplitPoint = 67, launch practice
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
            Assert.NotNull(harness.ViewModel.Library.SelectedSong);
            harness.ViewModel.Library.SplitPoint = 67;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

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
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(67, harness.Engine.SplitPoint);
            Assert.Equal(67, harness.ViewModel.Library.SelectedSong!.Entry.SplitPoint);
            Assert.NotNull(harness.ViewModel.Practice.CurrentQuantizedScore);
            Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));
            Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.TrebleEvents.Any(e => !e.IsRest));

            // 3. Explicitly changing per-song Library.SplitPoint = 60 updates live engine and notation
            harness.ViewModel.Library.SplitPoint = 60;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(60, harness.Engine.SplitPoint);
            Assert.DoesNotContain(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));

            // 4. A song with Entry.SplitPoint == null inherits global Settings.DefaultSplitPoint
            harness.ViewModel.Settings.DefaultSplitPoint = 60;
            Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
            Assert.NotNull(harness.ViewModel.Library.SelectedSong);
            Assert.Null(harness.ViewModel.Library.SelectedSong!.Entry.SplitPoint);

            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(60, harness.Engine.SplitPoint);
            Assert.DoesNotContain(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));

            harness.ViewModel.Settings.DefaultSplitPoint = 67;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(67, harness.Engine.SplitPoint);
            Assert.Contains(harness.ViewModel.Practice.CurrentQuantizedScore!.Measures, m => m.BassEvents.Any(e => !e.IsRest));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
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
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(64, engine.SplitPoint);
    }

    private TestHarness CreateHarness()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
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

    private static int CountDifferingPixelsInRegion(WriteableBitmap a, WriteableBitmap b, Rect region)
    {
        using ILockedFramebuffer fbA = a.Lock();
        using ILockedFramebuffer fbB = b.Lock();

        int width = Math.Min(fbA.Size.Width, fbB.Size.Width);
        int height = Math.Min(fbA.Size.Height, fbB.Size.Height);

        int xStart = Math.Clamp((int)Math.Ceiling(region.X), 0, width);
        int yStart = Math.Clamp((int)Math.Ceiling(region.Y), 0, height);
        int xEnd = Math.Clamp((int)Math.Floor(region.Right), 0, width);
        int yEnd = Math.Clamp((int)Math.Floor(region.Bottom), 0, height);

        byte[] bufA = new byte[fbA.RowBytes * fbA.Size.Height];
        byte[] bufB = new byte[fbB.RowBytes * fbB.Size.Height];
        Marshal.Copy(fbA.Address, bufA, 0, bufA.Length);
        Marshal.Copy(fbB.Address, bufB, 0, bufB.Length);

        int diff = 0;
        for (int y = yStart; y < yEnd; y++)
        {
            int rowOffsetA = y * fbA.RowBytes;
            int rowOffsetB = y * fbB.RowBytes;
            for (int x = xStart; x < xEnd; x++)
            {
                int pxA = rowOffsetA + x * 4;
                int pxB = rowOffsetB + x * 4;
                if (BitConverter.ToUInt32(bufA, pxA) != BitConverter.ToUInt32(bufB, pxB))
                {
                    diff++;
                }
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

    private static bool FrameHasMultipleColors(WriteableBitmap bitmap)
    {
        using ILockedFramebuffer fb = bitmap.Lock();
        int byteCount = fb.RowBytes * fb.Size.Height;
        byte[] buffer = new byte[byteCount];
        Marshal.Copy(fb.Address, buffer, 0, byteCount);

        if (buffer.Length < 8)
        {
            return false;
        }

        uint first = BitConverter.ToUInt32(buffer, 0);
        for (int i = 4; i + 4 <= buffer.Length; i += 256)
        {
            if (BitConverter.ToUInt32(buffer, i) != first)
            {
                return true;
            }
        }

        return false;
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
