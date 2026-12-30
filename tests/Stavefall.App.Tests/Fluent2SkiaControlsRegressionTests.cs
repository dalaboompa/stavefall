using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class Fluent2SkiaControlsRegressionTests
{
    [Fact]
    public void TopTimelineRenderer_PointerCaptureLost_CancelsInProgressSeekAndLoopDrag()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        using var timeline = new TopTimelineRenderer();
        timeline.SetEngine(engine);

        int loopCount = 0;
        timeline.LoopRangeSelected += (_, _) => loopCount++;
        int seekCount = 0;
        timeline.SeekRequested += _ => seekCount++;

        // 1. Loop drag interrupted by capture loss -> LoopRangeSelected never fires
        Assert.True(timeline.HandlePointerPressed(1u, 100, 30, 800, isTouchOrPen: false, isLeftPressed: true, isRightPressed: false, isShiftDown: true));
        timeline.HandlePointerCaptureLost();
        Assert.False(timeline.HandlePointerMoved(1u, 400, 30, 800, isTouchOrPen: false));
        Assert.False(timeline.HandlePointerReleased(1u, 400, 800, isTouchOrPen: false));
        Assert.Equal(0, loopCount);

        // 2. Seek drag interrupted by capture loss -> only initial press seek fires
        Assert.True(timeline.HandlePointerPressed(1u, 100, 30, 800, isTouchOrPen: false, isLeftPressed: true, isRightPressed: false, isShiftDown: false));
        Assert.Equal(1, seekCount);
        timeline.HandlePointerCaptureLost();
        Assert.False(timeline.HandlePointerMoved(1u, 450, 30, 800, isTouchOrPen: false));
        Assert.False(timeline.HandlePointerReleased(1u, 450, 800, isTouchOrPen: false));
        Assert.Equal(1, seekCount);
    }

    [Fact]
    public void TopTimelineRenderer_DisposeOrCaptureLoss_ResetsDragState()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        using var timeline = new TopTimelineRenderer();
        timeline.SetEngine(engine);

        int loopCount = 0;
        timeline.LoopRangeSelected += (_, _) => loopCount++;
        int seekCount = 0;
        timeline.SeekRequested += _ => seekCount++;

        Assert.True(timeline.HandlePointerPressed(1u, 100, 30, 800, isTouchOrPen: false, isLeftPressed: true, isRightPressed: false, isShiftDown: true));
        timeline.HandlePointerCaptureLost();
        timeline.ReleaseCachedImages();

        Assert.False(timeline.HandlePointerMoved(1u, 400, 30, 800, isTouchOrPen: false));
        Assert.False(timeline.HandlePointerReleased(1u, 400, 800, isTouchOrPen: false));

        Assert.Equal(0, loopCount);
        Assert.Equal(0, seekCount);
    }

    [Fact]
    public void AccuracyChartRenderer_SinglePoint100Percent_CentersDateLabel_DrawsBestLine_AndAllocatesZeroBytes()
    {
        using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var singleRun = new PracticeRunResult(
            "r-single", "s-1", "Accuracy Chart Song", baseUtc,
            PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
            100.0, 10, 10, 0, 0, 0, 0, 10, new Dictionary<int, int>());

        const int width = 900;
        const int height = 220;
        const float plotLeft = 48f;
        float plotRight = width - 18f;
        float plotWidth = plotRight - plotLeft;

        using var lightSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var darkSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(lightSurface);
        Assert.NotNull(darkSurface);

        chart.SetRuns([singleRun], 100.0);
        chart.DrawFrame(lightSurface!.Canvas, width, height);

        long lightBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(lightSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - lightBefore);

        chart.IsDarkTheme = true;
        chart.DrawFrame(darkSurface!.Canvas, width, height);
        long darkBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(darkSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - darkBefore);

        using SKImage lightSnap = lightSurface.Snapshot();
        using SKPixmap pixmap = lightSnap.PeekPixels();
        SKColor lightBg = new(0xF6, 0xF7, 0xF9);

        // 1. Single-point bottom date label centroid is centered around plotLeft + plotWidth * 0.5f
        double sumX = 0;
        int datePixels = 0;
        for (int y = 200; y <= 216; y++)
        {
            for (int x = (int)plotLeft; x <= (int)plotRight; x++)
            {
                SKColor c = pixmap.GetPixelColor(x, y);
                if (c.Red != lightBg.Red || c.Green != lightBg.Green || c.Blue != lightBg.Blue)
                {
                    sumX += x;
                    datePixels++;
                }
            }
        }

        Assert.True(datePixels > 10, "Expected rendered single-point date label pixels.");
        double centroidX = sumX / datePixels;
        double expectedCenterX = plotLeft + plotWidth * 0.5;
        Assert.InRange(centroidX, expectedCenterX - 25.0, expectedCenterX + 25.0);

        // 2. Green dashed benchmark line renders along y=20 without Skia text overlap above y=18
        int bestLineGreenPixels = 0;
        int topMarginGreenPixels = 0;
        for (int y = 2; y <= 22; y++)
        {
            for (int x = (int)plotLeft; x < (int)plotRight; x++)
            {
                SKColor c = pixmap.GetPixelColor(x, y);
                bool isGreen = c.Green > c.Red + 20 && c.Green > c.Blue + 20;
                if (!isGreen)
                {
                    continue;
                }

                if (y >= 19)
                {
                    bestLineGreenPixels++;
                }
                else
                {
                    topMarginGreenPixels++;
                }
            }
        }

        Assert.True(bestLineGreenPixels > 50, $"Expected green benchmark line pixels at y=20, found {bestLineGreenPixels}.");
        Assert.Equal(0, topMarginGreenPixels);
    }

    [Fact]
    public void FallingNotesRenderer_LightAndDarkCountIn_LightMetronome_AndLuminanceInkContrast_RenderWithZeroAlloc()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);
        engine.SetMetronomeEnabled(true);
        engine.Play();
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);

        const int width = 1280;
        const int height = 520;
        float keyboardHeight = Math.Clamp(height * 0.22f, 88f, 140f);
        float hitLineY = Math.Max(40f, height - keyboardHeight);

        using var control = new FallingNotesRenderer
        {
            ShowNoteNames = true,
            FallSpeed = 1.0,
            IsDarkTheme = false
        };
        control.SetEngine(engine);

        using var lightSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var darkSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(lightSurface);
        Assert.NotNull(darkSurface);

        // 1. Count-In Light vs Dark + zero steady-state allocations
        control.IsDarkTheme = false;
        control.DrawFrame(lightSurface!.Canvas, width, height);
        long lightBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(lightSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - lightBefore);

        control.IsDarkTheme = true;
        control.DrawFrame(darkSurface!.Canvas, width, height);
        long darkBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(darkSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - darkBefore);

        using (SKImage lightImg = lightSurface.Snapshot())
        using (SKPixmap lightPix = lightImg.PeekPixels())
        using (SKImage darkImg = darkSurface.Snapshot())
        using (SKPixmap darkPix = darkImg.PeekPixels())
        {
            int pillInteriorX = width / 2;
            int pillInteriorY = (int)MathF.Round(hitLineY * 0.45f - 18f);
            SKColor lightPillColor = lightPix.GetPixelColor(pillInteriorX, pillInteriorY);
            SKColor darkPillColor = darkPix.GetPixelColor(pillInteriorX, pillInteriorY);

            Assert.True(lightPillColor.Red >= 230 && lightPillColor.Green >= 230 && lightPillColor.Blue >= 230,
                $"Expected bright Light Count-In fill, got {lightPillColor}.");
            Assert.True(darkPillColor.Red <= 60 && darkPillColor.Green <= 60 && darkPillColor.Blue <= 60,
                $"Expected dark Dark Count-In fill (#2C2C2C), got {darkPillColor}.");

            // Check top border of Count-In pill (py = hitLineY * 0.45f - 22f)
            int borderY = (int)MathF.Round(hitLineY * 0.45f - 22f);
            bool foundLightBorder = false;
            bool foundDarkBorder = false;
            for (int y = borderY - 2; y <= borderY + 2; y++)
            {
                SKColor lc = lightPix.GetPixelColor(pillInteriorX, y);
                if (lc.Blue > 150 && lc.Red < 40)
                {
                    foundLightBorder = true;
                }

                SKColor dc = darkPix.GetPixelColor(pillInteriorX, y);
                if (dc.Blue > 200 && dc.Green > 150)
                {
                    foundDarkBorder = true;
                }
            }

            Assert.True(foundLightBorder, "Expected #005FB8 Count-In border in Light theme.");
            Assert.True(foundDarkBorder, "Expected #60CDFF Count-In border in Dark theme.");
        }

        // 2. Light-mode Metronome pulse bar (#005FB8) on non-downbeat beat
        var metroClock = new FakePracticeClock();
        var metroEngine = new PracticeEngine(metroClock);
        metroEngine.LoadSong(song);
        metroEngine.SetMode(PracticeMode.Listen);
        metroEngine.SetCountInEnabled(false);
        metroEngine.SetMetronomeEnabled(true);
        metroEngine.Play();
        // Beat 2 at 120 BPM = 500ms -> non-downbeat beat with strong MetronomeFlashIntensity
        metroClock.AdvanceMs(510.0);
        metroEngine.Update(metroClock.NowTicks);
        Assert.False(metroEngine.Snapshot.IsMetronomeDownbeat);
        Assert.True(metroEngine.Snapshot.MetronomeFlashIntensity > 0.5f);

        control.SetEngine(metroEngine);
        control.IsDarkTheme = false;
        control.DrawFrame(lightSurface.Canvas, width, height);
        using (SKImage metroImg = lightSurface.Snapshot())
        using (SKPixmap metroPix = metroImg.PeekPixels())
        {
            SKColor barColor = metroPix.GetPixelColor(16, 22);
            Assert.True(barColor.Blue > 150 && barColor.Red < 30,
                $"Expected Fluent #005FB8 Light metronome pulse bar at (16,22), got {barColor}.");
        }

        // 3. Luminance-aware ink contrast on bright yellow (#FCE100) vs dark navy (#1E3A8A) C4 block
        var singleNoteClock = new FakePracticeClock();
        var singleNoteEngine = new PracticeEngine(singleNoteClock);
        var c4Song = new SongModel(
            Id: "ink-test",
            Title: "Ink Contrast Test",
            FilePath: "ink-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 480, 960, 500.0, 1000.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
        singleNoteEngine.LoadSong(c4Song);
        singleNoteEngine.SetMode(PracticeMode.Listen);
        singleNoteEngine.Play();
        singleNoteEngine.Update(singleNoteClock.NowTicks);

        using var inkControl = new FallingNotesRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            FallSpeed = 1.0,
            RightHandHexColor = "#FCE100"
        };
        inkControl.SetEngine(singleNoteEngine);

        using var noNamesSurface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(noNamesSurface);

        // Warm up yellow block with & without note names
        inkControl.ShowNoteNames = false;
        inkControl.DrawFrame(noNamesSurface!.Canvas, width, height);
        inkControl.ShowNoteNames = true;
        inkControl.DrawFrame(lightSurface.Canvas, width, height);

        long inkBefore = GC.GetAllocatedBytesForCurrentThread();
        inkControl.DrawFrame(lightSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - inkBefore);

        float whiteW = width / 52f;
        int c4XStart = (int)Math.Floor(23 * whiteW) + 2;
        int c4XEnd = (int)Math.Ceiling(24 * whiteW) - 2;

        using (SKImage withNamesImg = lightSurface.Snapshot())
        using (SKImage noNamesImg = noNamesSurface.Snapshot())
        using (SKPixmap withPix = withNamesImg.PeekPixels())
        using (SKPixmap withoutPix = noNamesImg.PeekPixels())
        {
            int diffCount = 0;
            int darkInkPixels = 0;
            for (int y = 0; y < (int)hitLineY; y++)
            {
                for (int x = c4XStart; x <= c4XEnd; x++)
                {
                    SKColor wc = withPix.GetPixelColor(x, y);
                    SKColor nc = withoutPix.GetPixelColor(x, y);
                    if (wc != nc)
                    {
                        diffCount++;
                        if (wc.Red < 60 && wc.Green < 60 && wc.Blue < 60)
                        {
                            darkInkPixels++;
                        }
                    }
                }
            }

            Assert.True(diffCount > 10, $"Expected C4 note label pixels on #FCE100 block, found {diffCount}.");
            Assert.True(darkInkPixels > 0, "Expected dark contrasting ink pixels on bright #FCE100 block.");
        }

        // Now switch to dark navy #1E3A8A and verify bright contrasting ink
        inkControl.RightHandHexColor = "#1E3A8A";
        inkControl.ShowNoteNames = false;
        inkControl.DrawFrame(noNamesSurface.Canvas, width, height);
        inkControl.ShowNoteNames = true;
        inkControl.DrawFrame(lightSurface.Canvas, width, height);

        using (SKImage withNamesImg = lightSurface.Snapshot())
        using (SKImage noNamesImg = noNamesSurface.Snapshot())
        using (SKPixmap withPix = withNamesImg.PeekPixels())
        using (SKPixmap withoutPix = noNamesImg.PeekPixels())
        {
            int diffCount = 0;
            int brightInkPixels = 0;
            for (int y = 0; y < (int)hitLineY; y++)
            {
                for (int x = c4XStart; x <= c4XEnd; x++)
                {
                    SKColor wc = withPix.GetPixelColor(x, y);
                    SKColor nc = withoutPix.GetPixelColor(x, y);
                    if (wc != nc)
                    {
                        diffCount++;
                        if (wc.Red > 195 && wc.Green > 195 && wc.Blue > 195)
                        {
                            brightInkPixels++;
                        }
                    }
                }
            }

            Assert.True(diffCount > 10, $"Expected C4 note label pixels on #1E3A8A block, found {diffCount}.");
            Assert.True(brightInkPixels > 0, "Expected bright contrasting ink pixels on dark #1E3A8A block.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllFourSkiaControls_LightAndDarkThemes_PreserveZeroPerFrameAllocations(bool isDarkTheme)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 2);
        engine.SetMetronomeEnabled(true);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(300.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        using var falling = new FallingNotesRenderer { IsDarkTheme = isDarkTheme, ShowNoteNames = true, FallSpeed = 1.25 };
        falling.SetEngine(engine);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = isDarkTheme, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = isDarkTheme };
        timeline.SetEngine(engine);

        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        using var chart = new AccuracyChartRenderer { IsDarkTheme = isDarkTheme };
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 2, 100, 88.0, 10, 8, 1, 0, 1, 0, 8, new Dictionary<int, int>()),
                new PracticeRunResult("r2", song.Id, song.Title, baseUtc.AddMinutes(5), PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 2, 100, 96.5, 10, 9, 1, 0, 0, 0, 9, new Dictionary<int, int>())
            ],
            96.5);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface!.Canvas;

        // Warm up all 4 controls
        falling.DrawFrame(canvas, 1280f, 520f);
        falling.DrawFrame(canvas, 1280f, 520f);
        sheet.DrawFrame(canvas, 1280f, 260f);
        sheet.DrawFrame(canvas, 1280f, 260f);
        timeline.DrawFrame(canvas, 1280f, 38f);
        timeline.DrawFrame(canvas, 1280f, 38f);
        chart.DrawFrame(canvas, 900f, 220f);
        chart.DrawFrame(canvas, 900f, 220f);

        long fallingBefore = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(canvas, 1280f, 520f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fallingBefore);

        long sheetBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 1280f, 260f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sheetBefore);

        long timelineBefore = GC.GetAllocatedBytesForCurrentThread();
        timeline.DrawFrame(canvas, 1280f, 38f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - timelineBefore);

        long chartBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 900f, 220f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - chartBefore);
    }
}
