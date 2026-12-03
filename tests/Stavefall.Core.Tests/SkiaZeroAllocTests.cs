using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public class SkiaZeroAllocTests
{
    [AvaloniaFact]
    public void FallingNotesControl_And_TopTimelineControl_WarmDrawFrame_AllocateZeroManagedBytes()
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
        engine.SetCountInEnabled(true);
        engine.Play();

        // Advance slightly into count-in, then press a live note and sustain
        clock.AdvanceMs(200.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);

        var fallingControl = new FallingNotesControl
        {
            ShowNoteNames = true,
            FallSpeed = 1.25,
            IsDarkTheme = true
        };
        fallingControl.SetEngine(engine);

        var timelineControl = new TopTimelineControl
        {
            IsDarkTheme = true
        };
        timelineControl.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 560, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // Warm-up frames allocate cached Skia paints, fonts, and SKTextBlobs once
        fallingControl.DrawFrame(canvas, 1280f, 520f);
        timelineControl.DrawFrame(canvas, 1280f, 44f);

        // Also warm up active playback state (falling notes visible + bar lines + note names)
        clock.AdvanceMs(2500.0);
        engine.Update(clock.NowTicks);
        fallingControl.DrawFrame(canvas, 1280f, 520f);
        timelineControl.DrawFrame(canvas, 1280f, 44f);

        long fallingBefore = GC.GetAllocatedBytesForCurrentThread();
        fallingControl.DrawFrame(canvas, 1280f, 520f);
        long fallingAlloc = GC.GetAllocatedBytesForCurrentThread() - fallingBefore;

        long timelineBefore = GC.GetAllocatedBytesForCurrentThread();
        timelineControl.DrawFrame(canvas, 1280f, 44f);
        long timelineAlloc = GC.GetAllocatedBytesForCurrentThread() - timelineBefore;

        Assert.Equal(0L, fallingAlloc);
        Assert.Equal(0L, timelineAlloc);

        // Verify Skia pixels actually rendered non-uniform content
        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels();
        Assert.NotNull(pixmap);
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        Assert.True(HasNonUniformPixels(bytes));
    }

    [AvaloniaFact]
    public void FallingNotesControl_NoteNamesOnWhiteKeyBlocks_RenderAt1280x720_WithZeroAllocation()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var song = new SongModel(
            Id: "label-test",
            Title: "Label Test",
            FilePath: "label-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 480, 576, 500.0, 600.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(clock.NowTicks);

        var control = new FallingNotesControl
        {
            ShowNoteNames = true,
            FallSpeed = 1.0,
            IsDarkTheme = true
        };
        control.SetEngine(engine);

        const float width = 1280f;
        const float height = 520f;
        float whiteBlockInnerWidth = (width / 52f) - 4f; // blockW - 2f

        for (int pitch = FallingNotesControl.MinPianoPitch; pitch <= FallingNotesControl.MaxPianoPitch; pitch++)
        {
            int pc = pitch % 12;
            bool isBlack = pc is 1 or 3 or 6 or 8 or 10;
            if (!isBlack)
            {
                float cachedWidth = control.GetCachedBlockNoteLabelWidth(pitch);
                Assert.True(cachedWidth > 0f && cachedWidth <= whiteBlockInnerWidth,
                    $"White-key pitch {pitch} cached label width {cachedWidth:F2} exceeded inner block width {whiteBlockInnerWidth:F2}.");
            }
        }

        using var withNamesSurface = SKSurface.Create(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var withoutNamesSurface = SKSurface.Create(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(withNamesSurface);
        Assert.NotNull(withoutNamesSurface);

        // Warm up both paths
        control.DrawFrame(withNamesSurface.Canvas, width, height);
        control.ShowNoteNames = false;
        control.DrawFrame(withoutNamesSurface.Canvas, width, height);
        control.ShowNoteNames = true;

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(withNamesSurface.Canvas, width, height);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);

        using SKImage withNamesImage = withNamesSurface.Snapshot();
        using SKImage withoutNamesImage = withoutNamesSurface.Snapshot();
        using SKPixmap withNamesPixels = withNamesImage.PeekPixels();
        using SKPixmap withoutNamesPixels = withoutNamesImage.PeekPixels();

        // MIDI 60 (C4) is white key index 23 (A0=0, B0=1, C1..B3 = 3*7 = 21, C4 = 23)
        float whiteKeyWidth = width / 52f;
        int c4XStart = (int)Math.Floor(23 * whiteKeyWidth) + 2;
        int c4XEnd = (int)Math.Ceiling(24 * whiteKeyWidth) - 2;
        float hitLineY = height - Math.Clamp(height * 0.22f, 88f, 140f);

        int differingPixels = 0;
        for (int y = 0; y < (int)hitLineY; y++)
        {
            for (int x = c4XStart; x <= c4XEnd; x++)
            {
                if (withNamesPixels.GetPixelColor(x, y) != withoutNamesPixels.GetPixelColor(x, y))
                {
                    differingPixels++;
                }
            }
        }

        Assert.True(differingPixels > 10, $"Expected note label pixels inside C4 falling block, found only {differingPixels} differing pixels.");
    }

    [Fact]
    public void WinMmWaveClickPlayer_CreateClickWavBuffer_ProducesValidPcmWaveHeader()
    {
        byte[] wav = WinMmWaveClickPlayer.CreateClickWavBuffer(1200.0, 35, 0.5);
        Assert.True(wav.Length > 44);
        Assert.Equal((byte)'R', wav[0]);
        Assert.Equal((byte)'I', wav[1]);
        Assert.Equal((byte)'F', wav[2]);
        Assert.Equal((byte)'F', wav[3]);
        Assert.Equal((byte)'W', wav[8]);
        Assert.Equal((byte)'A', wav[9]);
        Assert.Equal((byte)'V', wav[10]);
        Assert.Equal((byte)'E', wav[11]);

        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24, 4));
        short bitsPerSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34, 2));
        Assert.Equal(44100, sampleRate);
        Assert.Equal((short)16, bitsPerSample);
    }

    [AvaloniaFact]
    public void AccuracyChartControl_WarmDrawFrame_AllocatesZeroManagedBytes_AndRendersLightAndDark()
    {
        var chart = new AccuracyChartControl { IsDarkTheme = false };
        using var surface = SKSurface.Create(new SKImageInfo(1200, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // 1. Warm up empty state (0 points)
        chart.SetRuns([], null);
        chart.DrawFrame(canvas, 1200f, 200f);

        long emptyBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 1200f, 200f);
        long emptyAlloc = GC.GetAllocatedBytesForCurrentThread() - emptyBefore;
        Assert.Equal(0L, emptyAlloc);

        // 2. Single-point state (verifies no division by zero)
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var oneRun = new PracticeRunResult(
            "run-1", "song-1", "Test Song", baseUtc,
            PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
            88.5, 10, 7, 2, 0, 1, 0, 7, new Dictionary<int, int> { [2] = 1 });
        chart.SetRuns([oneRun], 88.5);
        chart.DrawFrame(canvas, 1200f, 200f);

        long singleBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 1200f, 200f);
        long singleAlloc = GC.GetAllocatedBytesForCurrentThread() - singleBefore;
        Assert.Equal(0L, singleAlloc);

        // 3. Multi-point state across Light & Dark themes
        var runs = new List<PracticeRunResult>
        {
            oneRun,
            oneRun with { Id = "run-2", CompletedUtc = baseUtc.AddMinutes(5), AccuracyPercent = 92.0 },
            oneRun with { Id = "run-3", CompletedUtc = baseUtc.AddMinutes(10), AccuracyPercent = 96.5 }
        };
        chart.SetRuns(runs, 96.5);
        chart.DrawFrame(canvas, 1200f, 200f);
        chart.IsDarkTheme = true;
        chart.DrawFrame(canvas, 1200f, 200f);

        long multiBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 1200f, 200f);
        long multiAlloc = GC.GetAllocatedBytesForCurrentThread() - multiBefore;
        Assert.Equal(0L, multiAlloc);

        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels();
        Assert.NotNull(pixmap);
        Assert.True(HasNonUniformPixels(pixmap.GetPixelSpan()));
    }

    [AvaloniaTheory]
    [InlineData(0f, 0f)]
    [InlineData(1f, 1f)]
    [InlineData(2f, 2f)]
    [InlineData(10f, 10f)]
    [InlineData(50f, 50f)]
    public void AllSkiaControls_DegenerateAndTinyBounds_DrawFrameWithoutThrowing(float width, float height)
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { IsDarkTheme = true, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var falling = new FallingNotesControl { IsDarkTheme = true, ShowNoteNames = true };
        falling.SetEngine(engine);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(engine);

        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        var chart = new AccuracyChartControl { IsDarkTheme = true };
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 92.0, 10, 9, 0, 1, 0, 0, 9, new Dictionary<int, int>())
            ],
            92.0);

        using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        sheet.DrawFrame(surface.Canvas, width, height);
        falling.DrawFrame(surface.Canvas, width, height);
        timeline.DrawFrame(surface.Canvas, width, height);
        chart.DrawFrame(surface.Canvas, width, height);
    }

    [AvaloniaFact]
    public void AccuracyChartControl_ZeroOneAndHundredRuns_RenderDistinctPixelsWithZeroSteadyStateAlloc()
    {
        var chart = new AccuracyChartControl { IsDarkTheme = false };
        using var surface = SKSurface.Create(new SKImageInfo(900, 220, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // 0 runs
        chart.SetRuns([], null);
        chart.DrawFrame(canvas, 900f, 220f);

        // 1 run
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var single = new PracticeRunResult(
            "r-0", "s-1", "Chart Song", baseUtc,
            PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
            84.0, 10, 8, 1, 0, 1, 0, 8, new Dictionary<int, int>());
        chart.SetRuns([single], 84.0);
        chart.DrawFrame(canvas, 900f, 220f);

        // 100 runs across Light & Dark
        var hundredRuns = new List<PracticeRunResult>(100);
        for (int i = 0; i < 100; i++)
        {
            hundredRuns.Add(single with
            {
                Id = $"r-{i}",
                CompletedUtc = baseUtc.AddMinutes(i),
                AccuracyPercent = 50.0 + (i % 51)
            });
        }

        chart.SetRuns(hundredRuns, 100.0);
        chart.DrawFrame(canvas, 900f, 220f);
        chart.IsDarkTheme = true;
        chart.DrawFrame(canvas, 900f, 220f);

        long before = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 900f, 220f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    [AvaloniaFact]
    public void TopTimelineControl_BackwardsAndOutOfBoundsLoopDrag_NormalizesBarsAndClampsSeek()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        Assert.True(song.Bars.Count >= 3);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        var timeline = new TopTimelineControl();
        timeline.SetEngine(engine);

        int? selectedStart = null;
        int? selectedEnd = null;
        timeline.LoopRangeSelected += (startBar, endBar) =>
        {
            selectedStart = startBar;
            selectedEnd = endBar;
        };

        var seeks = new List<double>();
        timeline.SeekRequested += ms => seeks.Add(ms);

        var window = new Window
        {
            Width = 800,
            Height = 60,
            Content = timeline
        };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 1. Backwards out-of-bounds Shift+left-drag (x=700 -> x=-120) must normalize startBar <= endBar and clamp to bar 1..Count
            window.MouseDown(new Point(700, 30), MouseButton.Left, RawInputModifiers.Shift);
            window.MouseMove(new Point(-120, 30), RawInputModifiers.Shift);
            window.MouseUp(new Point(-120, 30), MouseButton.Left, RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(selectedStart);
            Assert.NotNull(selectedEnd);
            Assert.Equal(1, selectedStart!.Value);
            Assert.True(selectedStart.Value <= selectedEnd!.Value);
            Assert.InRange(selectedEnd.Value, 1, song.Bars.Count);

            // 2. Forward out-of-bounds right-drag (x=1 -> x=1200) clamps to [1, Bars.Count]
            selectedStart = null;
            selectedEnd = null;
            window.MouseDown(new Point(1, 30), MouseButton.Right, RawInputModifiers.None);
            window.MouseMove(new Point(1200, 30), RawInputModifiers.None);
            window.MouseUp(new Point(1200, 30), MouseButton.Right, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(1, selectedStart);
            Assert.Equal(song.Bars.Count, selectedEnd);

            // 3. Left-click/drag out of bounds clamps SeekRequested to [0, DurationMs]
            window.MouseDown(new Point(10, 30), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(new Point(-50, 30), RawInputModifiers.None);
            window.MouseMove(new Point(1200, 30), RawInputModifiers.None);
            window.MouseUp(new Point(1200, 30), MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(seeks.Count >= 3);
            Assert.Contains(seeks, ms => Math.Abs(ms - 0.0) < 1e-3);
            Assert.Equal(song.DurationMs, seeks[^1], precision: 3);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SheetMusicControl_ActivePlayback_BeamsTiesLedgersAccidentalsWrongMarkers_WarmDrawFrame_AllocatesZeroManagedBytes(bool isDarkTheme)
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var song = new SongModel(
            Id: "sheet-zero-alloc",
            Title: "Sheet Zero Alloc",
            FilePath: "sheet-zero-alloc.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 6000.0,
            TotalTicks: 5760,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 72.0, 61, 84, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 0, 40.0, 36, 50, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 61, 100, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 63, 100, 240, 240, 250.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 65, 100, 480, 120, 500.0, 125.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 81, 100, 600, 120, 625.0, 125.0, HandAssignment.Right),
                new SongNote(4, 0, 0, 84, 100, 720, 240, 750.0, 250.0, HandAssignment.Right),
                new SongNote(5, 0, 0, 74, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right),
                new SongNote(6, 0, 0, 67, 100, 2400, 480, 2500.0, 500.0, HandAssignment.Right),
                new SongNote(7, 0, 0, 69, 100, 3840, 480, 4000.0, 500.0, HandAssignment.Right),
                new SongNote(8, 1, 0, 40, 95, 0, 480, 0.0, 500.0, HandAssignment.Left),
                new SongNote(9, 1, 0, 36, 95, 480, 480, 500.0, 500.0, HandAssignment.Left),
                new SongNote(10, 1, 0, 43, 95, 1920, 480, 2000.0, 500.0, HandAssignment.Left),
                new SongNote(11, 1, 0, 50, 95, 3840, 480, 4000.0, 500.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 2, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 2000.0, 4, 4),
                new BarMarker(3, 3840, 1920, 4000.0, 2000.0, 4, 4)
            ]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 2);
        engine.Play();

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var sheet = new SheetMusicControl
        {
            IsDarkTheme = isDarkTheme,
            ShowNoteNames = true
        };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // Warm up across multiple playback positions and wrong-note markers
        clock.AdvanceMs(300.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 22, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        sheet.DrawFrame(canvas, 1280f, 360f);
        Assert.True(sheet.CountTiedNoteheads() >= 1);

        clock.AdvanceMs(1400.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 86, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        sheet.DrawFrame(canvas, 1280f, 360f);
        Assert.True(engine.Snapshot.WrongNoteMarkers.Length >= 2);

        clock.AdvanceMs(16.0);
        engine.Update(clock.NowTicks);

        long before = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 1280f, 360f);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, alloc);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();
        Assert.NotNull(pix);
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SheetMusicControl_WaitModeHalos_LightAndDark_WarmDrawFrame_AllocatesZeroManagedBytes(bool isDarkTheme)
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var song = new SongModel(
            Id: "wait-halo-test",
            Title: "Wait Halo Test",
            FilePath: "wait-halo-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 62.0, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(50.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);

        // Satisfy 1 of 2 notes in the chord while keeping WaitTargetKeys active on the remaining note
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);
        Assert.True(engine.Snapshot.WaitSatisfiedKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);
        Assert.False(engine.Snapshot.WaitSatisfiedKeys[64]);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var sheet = new SheetMusicControl
        {
            IsDarkTheme = isDarkTheme,
            ShowNoteNames = true
        };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        sheet.DrawFrame(canvas, 1280f, 360f);
        sheet.DrawFrame(canvas, 1280f, 360f);

        long before = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 1280f, 360f);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, alloc);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();
        Assert.NotNull(pix);
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    [AvaloniaFact]
    public void AllFourSkiaControls_SongSwitchResizeThemeDetachReattach_DisposesAndRebuildsWithZeroSteadyStateAlloc()
    {
        string sample1 = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        string sample2 = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        var importer = new MidiFileImporter();
        SongModel song1 = importer.Import(sample1).Song!;
        SongModel song2 = importer.Import(sample2).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song1);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score1 = SheetMusicQuantizer.QuantizeFromSpan(song1, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var run1 = new PracticeRunResult(
            "r1", song1.Id, song1.Title, baseUtc,
            PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
            88.0, 20, 17, 2, 0, 1, 0, 12, new Dictionary<int, int>());
        var run2 = run1 with
        {
            Id = "r2",
            SongId = song2.Id,
            SongTitle = song2.Title,
            CompletedUtc = baseUtc.AddMinutes(5),
            AccuracyPercent = 94.5
        };

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = false };
        var timeline = new TopTimelineControl { IsDarkTheme = false };
        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = false };
        var chart = new AccuracyChartControl { IsDarkTheme = false };

        falling.SetEngine(engine);
        timeline.SetEngine(engine);
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score1);
        chart.SetRuns([run1], 88.0);

        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("44,240,240,180")
        };
        Grid.SetRow(timeline, 0);
        Grid.SetRow(sheet, 1);
        Grid.SetRow(falling, 2);
        Grid.SetRow(chart, 3);
        grid.Children.Add(timeline);
        grid.Children.Add(sheet);
        grid.Children.Add(falling);
        grid.Children.Add(chart);

        var window = new Window
        {
            Width = 1280,
            Height = 720,
            Content = grid
        };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Resize 1280x720 -> 1920x1080
            window.Width = 1920;
            window.Height = 1080;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Toggle theme & switch song/score/runs
            falling.IsDarkTheme = true;
            timeline.IsDarkTheme = true;
            sheet.IsDarkTheme = true;
            chart.IsDarkTheme = true;

            engine.LoadSong(song2);
            engine.Play();
            clock.AdvanceMs(250.0);
            engine.Update(clock.NowTicks);
            QuantizedScore score2 = SheetMusicQuantizer.QuantizeFromSpan(song2, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
            falling.NotifySongChanged(song2);
            timeline.NotifySongChanged(song2);
            sheet.NotifyScoreChanged(score2);
            chart.SetRuns([run1, run2], 94.5);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Detach from visual tree (disposes native Skia resources) then re-attach
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            window.Content = grid;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using var surface = SKSurface.Create(new SKImageInfo(1920, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            SKCanvas canvas = surface.Canvas;

            // Warm up after re-attach
            falling.DrawFrame(canvas, 1920f, 360f);
            timeline.DrawFrame(canvas, 1920f, 44f);
            sheet.DrawFrame(canvas, 1920f, 360f);
            chart.DrawFrame(canvas, 1920f, 220f);

            long fBefore = GC.GetAllocatedBytesForCurrentThread();
            falling.DrawFrame(canvas, 1920f, 360f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fBefore);

            long tBefore = GC.GetAllocatedBytesForCurrentThread();
            timeline.DrawFrame(canvas, 1920f, 44f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - tBefore);

            long sBefore = GC.GetAllocatedBytesForCurrentThread();
            sheet.DrawFrame(canvas, 1920f, 360f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sBefore);

            long cBefore = GC.GetAllocatedBytesForCurrentThread();
            chart.DrawFrame(canvas, 1920f, 220f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - cBefore);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SheetMusicControl_WrongNoteRingBufferCollision_InvalidatesCleanlyWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var song = new SongModel(
            Id: "ring-collision-test",
            Title: "Ring Collision Test",
            FilePath: "ring-collision-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 100, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(550.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);
        double chordTimeMs = engine.Snapshot.CurrentSongMs;

        // Fill all 128 wrong-note ring buffer slots with [0]=21, [1]=108, [2..127]=21 at stationary Wait time
        for (int i = 0; i < PracticeRenderSnapshot.MaxWrongNoteMarkers; i++)
        {
            byte pitch = i == 1 ? (byte)108 : (byte)21;
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, pitch, 100, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, pitch, 0, MidiEventKind.NoteOff));
            engine.Update(clock.NowTicks);
        }

        ReadOnlySpan<WrongNoteMarker> beforeWrap = engine.Snapshot.WrongNoteMarkers;
        Assert.Equal(PracticeRenderSnapshot.MaxWrongNoteMarkers, beforeWrap.Length);
        Assert.Equal(21, beforeWrap[0].NoteNumber);
        Assert.Equal(108, beforeWrap[1].NoteNumber);
        Assert.Equal(21, beforeWrap[^1].NoteNumber);
        Assert.Equal(chordTimeMs, engine.Snapshot.CurrentSongMs, precision: 6);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var cachedSheet = new SheetMusicControl
        {
            IsDarkTheme = false,
            ShowNoteNames = true
        };
        cachedSheet.SetEngine(engine);
        cachedSheet.NotifyScoreChanged(score);

        using var cachedSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var freshSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(cachedSurface);
        Assert.NotNull(freshSurface);

        // Cache the initial 128 markers (including [1]=108)
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        // Push 2 more wrong notes (21, chordTimeMs): evicts 108 while [0] and [127] remain (21, chordTimeMs)
        for (int i = 0; i < 2; i++)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 21, 100, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 21, 0, MidiEventKind.NoteOff));
            engine.Update(clock.NowTicks);
        }

        ReadOnlySpan<WrongNoteMarker> afterWrap = engine.Snapshot.WrongNoteMarkers;
        Assert.Equal(PracticeRenderSnapshot.MaxWrongNoteMarkers, afterWrap.Length);
        Assert.Equal(PracticeRenderSnapshot.MaxWrongNoteMarkers + 2, engine.Snapshot.WrongNoteCount);
        Assert.Equal(21, afterWrap[0].NoteNumber);
        Assert.Equal(21, afterWrap[^1].NoteNumber);
        for (int i = 0; i < afterWrap.Length; i++)
        {
            Assert.NotEqual(108, afterWrap[i].NoteNumber);
        }

        // Render both cached and fresh SheetMusicControl with the post-wrap snapshot
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        var freshSheet = new SheetMusicControl
        {
            IsDarkTheme = false,
            ShowNoteNames = true
        };
        freshSheet.SetEngine(engine);
        freshSheet.NotifyScoreChanged(score);
        freshSheet.DrawFrame(freshSurface.Canvas, 1280f, 360f);

        using SKImage cachedImg = cachedSurface.Snapshot();
        using SKImage freshImg = freshSurface.Snapshot();
        using SKPixmap cachedPix = cachedImg.PeekPixels();
        using SKPixmap freshPix = freshImg.PeekPixels();
        Assert.NotNull(cachedPix);
        Assert.NotNull(freshPix);

        int diffPixels = 0;
        for (int y = 0; y < 360; y++)
        {
            for (int x = 0; x < 1280; x++)
            {
                if (cachedPix.GetPixelColor(x, y) != freshPix.GetPixelColor(x, y))
                {
                    diffPixels++;
                }
            }
        }

        Assert.Equal(0, diffPixels);

        // Steady-state warm DrawFrame after ring-buffer wrap must allocate 0 managed bytes
        for (int i = 0; i < 2; i++)
        {
            cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++)
        {
            cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);
        }

        long afterAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        Assert.Equal(0L, afterAlloc);
    }

    [AvaloniaFact]
    public void SheetMusicControl_BackwardSeekFullTruncationSameCount_InvalidatesCleanlyWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        SongModel song = CreateWrongNoteSeekTestSong();

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(1000.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 10);
        Assert.Equal(10, engine.Snapshot.WrongNoteCount);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var cachedSheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        cachedSheet.SetEngine(engine);
        cachedSheet.NotifyScoreChanged(score);

        using var cachedSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(cachedSurface);
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        // Seek backward before all cached markers (full truncation), then record the exact same count (10) before next DrawFrame
        engine.SeekToMs(200.0);
        clock.AdvanceMs(100.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 108, count: 10);
        Assert.Equal(10, engine.Snapshot.WrongNoteCount);
        Assert.Equal(10, engine.Snapshot.WrongNoteMarkers.Length);

        AssertSheetMatchesFreshAndZeroAlloc(cachedSheet, cachedSurface, engine, score);
    }

    [AvaloniaFact]
    public void SheetMusicControl_BackwardSeekPartialTruncationSameCount_InvalidatesCleanlyWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        SongModel song = CreateWrongNoteSeekTestSong();

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(300.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 5);
        clock.AdvanceMs(700.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 5);
        Assert.Equal(10, engine.Snapshot.WrongNoteCount);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var cachedSheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        cachedSheet.SetEngine(engine);
        cachedSheet.NotifyScoreChanged(score);

        using var cachedSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(cachedSurface);
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        // Seek backward to keep first 5 markers and truncate latter 5, then refill back to 10 before next DrawFrame
        engine.SeekToMs(500.0);
        clock.AdvanceMs(100.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 108, count: 5);
        Assert.Equal(10, engine.Snapshot.WrongNoteCount);
        Assert.Equal(10, engine.Snapshot.WrongNoteMarkers.Length);

        AssertSheetMatchesFreshAndZeroAlloc(cachedSheet, cachedSurface, engine, score);
    }

    [AvaloniaFact]
    public void SheetMusicControl_BackwardSeekOver128SameTotalCount_InvalidatesCleanlyWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        SongModel song = CreateWrongNoteSeekTestSong();

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(300.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 120);
        clock.AdvanceMs(700.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 10);
        Assert.Equal(130, engine.Snapshot.WrongNoteCount);
        Assert.Equal(PracticeRenderSnapshot.MaxWrongNoteMarkers, engine.Snapshot.WrongNoteMarkers.Length);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var cachedSheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        cachedSheet.SetEngine(engine);
        cachedSheet.NotifyScoreChanged(score);

        using var cachedSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(cachedSurface);
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        // Seek backward to truncate the 10 markers at 1000ms (count=120), then record 10 new markers (total=130) before next DrawFrame
        engine.SeekToMs(500.0);
        clock.AdvanceMs(100.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 108, count: 10);
        Assert.Equal(130, engine.Snapshot.WrongNoteCount);
        Assert.Equal(PracticeRenderSnapshot.MaxWrongNoteMarkers, engine.Snapshot.WrongNoteMarkers.Length);

        AssertSheetMatchesFreshAndZeroAlloc(cachedSheet, cachedSurface, engine, score);
    }

    [AvaloniaFact]
    public void SheetMusicControl_StopPlayResetSameWrongNoteCount_InvalidatesCleanlyWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        SongModel song = CreateWrongNoteSeekTestSong();

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(1000.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 21, count: 5);
        Assert.Equal(5, engine.Snapshot.WrongNoteCount);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var cachedSheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        cachedSheet.SetEngine(engine);
        cachedSheet.NotifyScoreChanged(score);

        using var cachedSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(cachedSurface);
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        // Stop + Play clears wrong markers, then record 5 new wrong notes before next DrawFrame
        engine.Stop();
        engine.Play();
        clock.AdvanceMs(300.0);
        EnqueueWrongNotes(queue, clock, engine, pitch: 108, count: 5);
        Assert.Equal(5, engine.Snapshot.WrongNoteCount);
        Assert.Equal(5, engine.Snapshot.WrongNoteMarkers.Length);

        AssertSheetMatchesFreshAndZeroAlloc(cachedSheet, cachedSurface, engine, score);
    }

    private static SongModel CreateWrongNoteSeekTestSong() =>
        new(
            Id: "wrong-note-seek-reset-test",
            Title: "Wrong Note Seek Reset Test",
            FilePath: "wrong-note-seek-reset-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 3840, 2000.0, 4000.0, 4, 4)
            ]);

    private static void EnqueueWrongNotes(
        MidiInputQueue queue,
        FakePracticeClock clock,
        PracticeEngine engine,
        byte pitch,
        int count)
    {
        for (int i = 0; i < count; i++)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, pitch, 100, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, pitch, 0, MidiEventKind.NoteOff));
            engine.Update(clock.NowTicks);
        }
    }

    private static void AssertSheetMatchesFreshAndZeroAlloc(
        SheetMusicControl cachedSheet,
        SKSurface cachedSurface,
        PracticeEngine engine,
        QuantizedScore score)
    {
        cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);

        using var freshSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(freshSurface);
        var freshSheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        freshSheet.SetEngine(engine);
        freshSheet.NotifyScoreChanged(score);
        freshSheet.DrawFrame(freshSurface.Canvas, 1280f, 360f);

        using SKImage cachedImg = cachedSurface.Snapshot();
        using SKImage freshImg = freshSurface.Snapshot();
        using SKPixmap cachedPix = cachedImg.PeekPixels();
        using SKPixmap freshPix = freshImg.PeekPixels();
        Assert.NotNull(cachedPix);
        Assert.NotNull(freshPix);

        int diffPixels = 0;
        for (int y = 0; y < 360; y++)
        {
            for (int x = 0; x < 1280; x++)
            {
                if (cachedPix.GetPixelColor(x, y) != freshPix.GetPixelColor(x, y))
                {
                    diffPixels++;
                }
            }
        }

        Assert.Equal(0, diffPixels);

        // Perform 2 additional post-seek warmup frames (3 post-seek frames total including first-frame parity above)
        // and settle GC before measuring consecutive steady-state frames.
        for (int i = 0; i < 2; i++)
        {
            cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++)
        {
            cachedSheet.DrawFrame(cachedSurface.Canvas, 1280f, 360f);
        }

        long afterAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        Assert.Equal(0L, afterAlloc);
    }

    [AvaloniaFact]
    public void AllSkiaControls_DrawFrame_GuardsNonFiniteAndNonPositiveViewports_AndRecoversCleanly()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        PracticeRunResult[] runs =
        [
            new("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                84.0, 20, 16, 2, 0, 2, 0, 10, new Dictionary<int, int>()),
            new("r2", song.Id, song.Title, baseUtc.AddMinutes(5), PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                95.0, 20, 19, 1, 0, 0, 0, 18, new Dictionary<int, int>())
        ];

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = false };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var timeline = new TopTimelineControl { IsDarkTheme = false };
        timeline.SetEngine(engine);

        var chart = new AccuracyChartControl { IsDarkTheme = false };
        chart.SetRuns(runs, 95.0);

        float[] invalidValues = [float.NaN, float.PositiveInfinity, 0f, -1f];

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        void VerifyControl(string controlName, Action<float, float> draw)
        {
            foreach (float invalid in invalidValues)
            {
                AssertGuardedNoOp(canvas, surface, controlName, invalid, 360f, draw);
                AssertGuardedNoOp(canvas, surface, controlName, 1280f, invalid, draw);
                AssertGuardedNoOp(canvas, surface, controlName, invalid, invalid, draw);
            }

            // Sub-2px positive dimensions (1f < dim < 2f) must never throw ArgumentException from edge clamps.
            draw(1.5f, 32f);
            draw(32f, 1.5f);

            canvas.Clear(SKColors.Transparent);
            draw(1280f, 360f);
            using SKImage img = surface.Snapshot();
            using SKPixmap pix = img.PeekPixels();
            Assert.NotNull(pix);
            Assert.True(
                HasNonUniformPixels(pix.GetPixelSpan()),
                $"{controlName} failed to render non-uniform pixels at (1280, 360) after invalid viewport calls.");
        }

        VerifyControl(nameof(FallingNotesControl), (w, h) => falling.DrawFrame(canvas, w, h));
        VerifyControl(nameof(SheetMusicControl), (w, h) => sheet.DrawFrame(canvas, w, h));
        VerifyControl(nameof(TopTimelineControl), (w, h) => timeline.DrawFrame(canvas, w, h));
        VerifyControl(nameof(AccuracyChartControl), (w, h) => chart.DrawFrame(canvas, w, h));
    }

    [AvaloniaFact]
    public void TopTimelineControl_ShortTrailingLoopBarAtStandardWidth_DrawsWithoutExceptionAndZeroSteadyStateAlloc()
    {
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);

        var song = new SongModel(
            Id: "trailing-loop-bar",
            Title: "Trailing Loop Bar",
            FilePath: "trailing-loop-bar.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1922,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 100, 1920, 2, 1999.0, 1.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 1999.0, 4, 4),
                new BarMarker(2, 1920, 2, 1999.0, 2000.0, 4, 4)
            ]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(2, 2);
        engine.Play();
        clock.AdvanceMs(1999.5);
        engine.Update(clock.NowTicks);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;

        // Warm-up frames allocate cached paints/textures once
        timeline.DrawFrame(canvas, 1280f, 32f);
        timeline.DrawFrame(canvas, 1280f, 32f);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++)
        {
            timeline.DrawFrame(canvas, 1280f, 32f);
        }

        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();
        Assert.NotNull(pix);
        Assert.True(HasNonUniformPixels(pix.GetPixelSpan()));
    }

    private static void AssertGuardedNoOp(
        SKCanvas canvas,
        SKSurface surface,
        string controlName,
        float width,
        float height,
        Action<float, float> draw)
    {
        canvas.Clear(SKColors.Transparent);
        draw(width, height);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();
        Assert.NotNull(pix);
        ReadOnlySpan<byte> bytes = pix.GetPixelSpan();
        Assert.False(
            HasNonUniformPixels(bytes),
            $"{controlName}.DrawFrame({width}, {height}) modified canvas instead of returning early.");
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4)));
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
}
