using System.Diagnostics;
using Avalonia;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Timing;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class RenderAndEngineBenchmarks
{
    internal static RenderAndEngineReport Run(string syntheticMidiPath)
    {
        Console.WriteLine("[Suite 5] Engine & SkiaSharp Frame Timing + Allocations...");
        BenchmarkAvaloniaHost.EnsureSetup();

        SongModel song = new MidiFileImporter().Import(syntheticMidiPath).Song
            ?? throw new InvalidOperationException("Failed to import synthetic dense MIDI.");
        HandSplitResult split = HandSplitter.Split(song);
        var noteHands = new HandAssignment[split.NoteHands.Count];
        for (int i = 0; i < noteHands.Length; i++)
        {
            noteHands[i] = split.NoteHands[i];
        }

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, noteHands.AsSpan(), QuantizationGrid.Sixteenth);

        // 1. PracticeEngine.Update steady-state benchmark
        FrameOperationStats engineStats = MeasureEngineUpdate(song);
        Console.WriteLine(
            $"  - PracticeEngine.Update: p50={engineStats.P50Us:F2} us, p95={engineStats.P95Us:F2} us, " +
            $"max={engineStats.MaxUs:F2} us, alloc/frame={engineStats.AllocBytesPerFrame:F2} B");

        // 2. Skia controls at 1280x720 and 1920x1080
        ResolutionRenderReport res720 = MeasureResolution(song, score, 1280, 720);
        ResolutionRenderReport res1080 = MeasureResolution(song, score, 1920, 1080);

        return new RenderAndEngineReport
        {
            Workload = Path.GetFileNameWithoutExtension(syntheticMidiPath),
            EngineUpdate = engineStats,
            Resolution1280x720 = res720,
            Resolution1920x1080 = res1080
        };
    }

    private static FrameOperationStats MeasureEngineUpdate(SongModel song)
    {
        var clock = new BenchmarkPracticeClock();
        var queue = new MidiInputQueue();
        var engine = CreateConfiguredEngine(song, clock, queue);

        const int warmupFrames = 200;
        const int measuredFrames = 1500;

        for (int w = 0; w < warmupFrames; w++)
        {
            clock.AdvanceMs(16.6667);
            engine.Update(clock.NowTicks);
        }

        // Seed active key press + wrong-note markers outside measured loop
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 61, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 95, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var frameTimesUs = new double[measuredFrames];
        long maxSingleAlloc = 0;
        long totalAlloc = 0;

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < measuredFrames; i++)
        {
            clock.AdvanceMs(16.6667);
            long ticks = clock.NowTicks;

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            engine.Update(ticks);
            long t1 = Stopwatch.GetTimestamp();
            long alloc1 = GC.GetAllocatedBytesForCurrentThread();

            double us = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
            long allocDelta = Math.Max(0L, alloc1 - alloc0);

            frameTimesUs[i] = us;
            totalAlloc += allocDelta;
            if (allocDelta > maxSingleAlloc)
            {
                maxSingleAlloc = allocDelta;
            }
        }

        return new FrameOperationStats
        {
            P50Us = Math.Round(BenchmarkStats.Percentile(frameTimesUs, 0.50), 2),
            P95Us = Math.Round(BenchmarkStats.Percentile(frameTimesUs, 0.95), 2),
            MaxUs = Math.Round(frameTimesUs.Max(), 2),
            AllocBytesPerFrame = Math.Round((double)totalAlloc / measuredFrames, 3),
            MaxSingleFrameAllocBytes = maxSingleAlloc,
            GcGen0 = GC.CollectionCount(0) - gen0Before,
            GcGen1 = GC.CollectionCount(1) - gen1Before,
            GcGen2 = GC.CollectionCount(2) - gen2Before
        };
    }

    private static ResolutionRenderReport MeasureResolution(SongModel song, QuantizedScore score, int width, int height)
    {
        Console.WriteLine($"  - Measuring Skia controls at {width}x{height}...");

        var clock = new BenchmarkPracticeClock();
        var queue = new MidiInputQueue();
        var engine = CreateConfiguredEngine(song, clock, queue);

        // Advance into dense musical content (~3s) and seed active input + sustain + wrong notes
        for (int i = 0; i < 180; i++)
        {
            clock.AdvanceMs(16.6667);
            engine.Update(clock.NowTicks);
        }

        int[] wrongPitches = [61, 63, 66, 68, 70];
        for (int i = 0; i < wrongPitches.Length; i++)
        {
            byte pitch = (byte)wrongPitches[i];
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, pitch, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, pitch, 0, MidiEventKind.NoteOff));
        }
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);

        var fallingControl = new FallingNotesControl
        {
            ShowNoteNames = true,
            FallSpeed = 1.0,
            IsDarkTheme = true
        };
        fallingControl.SetEngine(engine);

        var sheetControl = new SheetMusicControl
        {
            ShowNoteNames = true,
            IsDarkTheme = true
        };
        sheetControl.SetEngine(engine);

        var timelineControl = new TopTimelineControl
        {
            IsDarkTheme = true
        };
        timelineControl.SetEngine(engine);

        var runs = CreateSyntheticRunHistory(100);
        var accuracyControl = new AccuracyChartControl
        {
            IsDarkTheme = true
        };
        accuracyControl.SetRuns(runs, 98.5);

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"Failed to create {width}x{height} SKSurface.");
        SKCanvas canvas = surface.Canvas;

        // Measure cold NotifyScoreChanged + first DrawFrame on SheetMusicControl separately
        long coldAlloc0 = GC.GetAllocatedBytesForCurrentThread();
        long coldT0 = Stopwatch.GetTimestamp();
        sheetControl.NotifyScoreChanged(score);
        sheetControl.DrawFrame(canvas, width, height);
        long coldT1 = Stopwatch.GetTimestamp();
        long coldAlloc1 = GC.GetAllocatedBytesForCurrentThread();
        double coldFirstFrameMs = Stopwatch.GetElapsedTime(coldT0, coldT1).TotalMilliseconds;
        long coldFirstFrameAlloc = Math.Max(0L, coldAlloc1 - coldAlloc0);

        FrameOperationStats fallingStats = MeasureControlDraw(
            "FallingNotes",
            width,
            height,
            canvas,
            clock,
            engine,
            (c, w, h) => fallingControl.DrawFrame(c, w, h));

        FrameOperationStats sheetStats = MeasureControlDraw(
            "SheetMusic",
            width,
            height,
            canvas,
            clock,
            engine,
            (c, w, h) => sheetControl.DrawFrame(c, w, h),
            coldFirstFrameMs,
            coldFirstFrameAlloc);

        FrameOperationStats timelineStats = MeasureControlDraw(
            "TopTimeline",
            width,
            height,
            canvas,
            clock,
            engine,
            (c, w, h) => timelineControl.DrawFrame(c, w, h));

        FrameOperationStats accuracyStats = MeasureControlDraw(
            "AccuracyChart",
            width,
            height,
            canvas,
            clock,
            engine,
            (c, w, h) => accuracyControl.DrawFrame(c, w, h));

        return new ResolutionRenderReport
        {
            FrameFallingNotes = fallingStats,
            FrameSheetMusic = sheetStats,
            FrameTimeline = timelineStats,
            FrameAccuracy = accuracyStats
        };
    }

    private static FrameOperationStats MeasureControlDraw(
        string name,
        int width,
        int height,
        SKCanvas canvas,
        BenchmarkPracticeClock clock,
        PracticeEngine engine,
        Action<SKCanvas, float, float> drawAction,
        double? coldFirstFrameMs = null,
        long? coldFirstFrameAllocBytes = null)
    {
        const int warmupFrames = 30;
        const int measuredFrames = 300;
        float w = width;
        float h = height;

        for (int i = 0; i < warmupFrames; i++)
        {
            clock.AdvanceMs(16.6667);
            engine.Update(clock.NowTicks);
            drawAction(canvas, w, h);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var frameTimesUs = new double[measuredFrames];
        long totalAlloc = 0;
        long maxSingleAlloc = 0;

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < measuredFrames; i++)
        {
            clock.AdvanceMs(16.6667);
            engine.Update(clock.NowTicks);

            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            drawAction(canvas, w, h);
            long t1 = Stopwatch.GetTimestamp();
            long alloc1 = GC.GetAllocatedBytesForCurrentThread();

            double us = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
            long allocDelta = Math.Max(0L, alloc1 - alloc0);

            frameTimesUs[i] = us;
            totalAlloc += allocDelta;
            if (allocDelta > maxSingleAlloc)
            {
                maxSingleAlloc = allocDelta;
            }
        }

        var stats = new FrameOperationStats
        {
            P50Us = Math.Round(BenchmarkStats.Percentile(frameTimesUs, 0.50), 2),
            P95Us = Math.Round(BenchmarkStats.Percentile(frameTimesUs, 0.95), 2),
            MaxUs = Math.Round(frameTimesUs.Max(), 2),
            AllocBytesPerFrame = Math.Round((double)totalAlloc / measuredFrames, 3),
            MaxSingleFrameAllocBytes = maxSingleAlloc,
            GcGen0 = GC.CollectionCount(0) - gen0Before,
            GcGen1 = GC.CollectionCount(1) - gen1Before,
            GcGen2 = GC.CollectionCount(2) - gen2Before,
            ColdFirstFrameMs = coldFirstFrameMs.HasValue ? Math.Round(coldFirstFrameMs.Value, 2) : null,
            ColdFirstFrameAllocBytes = coldFirstFrameAllocBytes
        };

        string coldInfo = coldFirstFrameMs.HasValue
            ? $" (cold first={coldFirstFrameMs.Value:F2}ms, {coldFirstFrameAllocBytes / 1024.0:F1}KB)"
            : string.Empty;
        Console.WriteLine(
            $"    {name} ({width}x{height}): p50={stats.P50Us:F1} us, p95={stats.P95Us:F1} us, " +
            $"max={stats.MaxUs:F1} us, alloc/frame={stats.AllocBytesPerFrame:F1} B{coldInfo}");

        return stats;
    }

    private static PracticeEngine CreateConfiguredEngine(SongModel song, BenchmarkPracticeClock clock, MidiInputQueue queue)
    {
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 32);
        engine.SetMetronomeEnabled(true);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(clock.NowTicks);
        return engine;
    }

    private static List<PracticeRunResult> CreateSyntheticRunHistory(int count)
    {
        var list = new List<PracticeRunResult>(count);
        DateTime baseUtc = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var mistakes = new Dictionary<int, int> { [4] = 2, [12] = 1 };

        for (int i = 0; i < count; i++)
        {
            double acc = Math.Min(98.5, 65.0 + (i * 0.34));
            list.Add(new PracticeRunResult(
                Id: $"run-{i + 1}",
                SongId: "synthetic-dense",
                SongTitle: "Synthetic Dense 240 Bars",
                CompletedUtc: baseUtc.AddHours(i),
                Mode: PracticeMode.PlayAlong,
                Hand: PracticeHand.Both,
                IsLoop: false,
                LoopStartBar: null,
                LoopEndBar: null,
                TempoPercent: 100,
                AccuracyPercent: acc,
                TotalExpectedNotes: 500,
                PerfectCount: 400,
                GoodCount: 60,
                OkCount: 25,
                MissCount: 15,
                WrongNoteCount: 5,
                MaxCombo: 120,
                BarMistakeCounts: mistakes));
        }

        return list;
    }

    private sealed class BenchmarkPracticeClock : IPracticeClock
    {
        private const long TicksPerMillisecond = 10_000L;
        private long _nowTicks = 1_000_000L;

        public long NowTicks => _nowTicks;

        public void AdvanceMs(double ms)
        {
            _nowTicks += (long)Math.Round(ms * TicksPerMillisecond);
        }

        public double TicksToMilliseconds(long deltaTicks)
            => (double)deltaTicks / TicksPerMillisecond;

        public long MillisecondsToTicks(double milliseconds)
            => (long)Math.Round(milliseconds * TicksPerMillisecond);
    }
}
