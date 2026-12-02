using System.Diagnostics;
using HandsFree.App.Controls;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using SkiaSharp;

namespace HandsFree.Benchmarks.Benchmarks;

internal static class ResizeThrashBenchmarks
{
    internal static ResizeThrashReport Run(string syntheticMidiPath)
    {
        Console.WriteLine("[Suite 9] 1px Resize Thrash (resize_thrash: SheetMusic clamped/unclamped + Skia controls)...");
        BenchmarkAvaloniaHost.EnsureSetup();

        SongModel song = new MidiFileImporter().Import(syntheticMidiPath).Song
            ?? throw new InvalidOperationException("Failed to import synthetic dense MIDI.");

        var clock = new BenchmarkPracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var falling = new FallingNotesControl { ShowNoteNames = true, FallSpeed = 1.0, IsDarkTheme = true };
        falling.SetEngine(engine);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(engine);

        var accuracy = new AccuracyChartControl { IsDarkTheme = true };
        accuracy.SetRuns(CreateSyntheticRunHistory(100), 98.5);

        using var surface = SKSurface.Create(new SKImageInfo(1920, 1200, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Failed to create 1920x1200 SKSurface.");
        SKCanvas canvas = surface.Canvas;

        // Warm SheetMusicControl at 1280x720 and 1920x1080 and wait for MC-2 background recording
        sheet.DrawFrame(canvas, 1280f, 720f);
        sheet.DrawFrame(canvas, 1920f, 1080f);
        Thread.Sleep(350);
        sheet.DrawFrame(canvas, 1280f, 720f);

        ResizeSweepStats sheet720 = MeasureSheetSweep(
            sheet, canvas, clock, engine,
            regime: "clamped_720p", width: 1280, startHeight: 721, steps: 20);
        ResizeSweepStats sheet1080 = MeasureSheetSweep(
            sheet, canvas, clock, engine,
            regime: "clamped_1080p", width: 1920, startHeight: 1081, steps: 20);

        // Unclamped SplitView height regime (< 232.75 DIPs)
        sheet.DrawFrame(canvas, 1280f, 160f);
        Thread.Sleep(350);
        sheet.DrawFrame(canvas, 1280f, 160f);
        ResizeSweepStats sheetSplit = MeasureSheetSweep(
            sheet, canvas, clock, engine,
            regime: "unclamped_split_view", width: 1280, startHeight: 161, steps: 20);

        // Other 3 Skia controls
        falling.DrawFrame(canvas, 1280f, 300f);
        ResizeSweepStats fallingSweep = MeasureSweep(
            "FallingNotesControl", "height_1px", "1280", "300..319", 20,
            i =>
            {
                clock.AdvanceMs(16.6667);
                engine.Update(clock.NowTicks);
                falling.DrawFrame(canvas, 1280f, 300f + i);
            });

        timeline.DrawFrame(canvas, 1280f, 44f);
        ResizeSweepStats timelineSweep = MeasureSweep(
            "TopTimelineControl", "width_1px", "1280..1299", "44", 20,
            i =>
            {
                clock.AdvanceMs(16.6667);
                engine.Update(clock.NowTicks);
                timeline.DrawFrame(canvas, 1280f + i, 44f);
            });

        accuracy.DrawFrame(canvas, 900f, 200f);
        ResizeSweepStats accuracySweep = MeasureSweep(
            "AccuracyChartControl", "height_1px", "900", "200..219", 20,
            i => accuracy.DrawFrame(canvas, 900f, 200f + i));

        Console.WriteLine(
            $"  - SheetMusic 720p: p95={sheet720.P95Us:F1} us, alloc/step={sheet720.AllocBytesPerStep:F1} B, " +
            $"layout_rebuilds={sheet720.LayoutRebuilds}, chunk_rebuilds={sheet720.ChunkCacheRebuilds}");
        Console.WriteLine(
            $"  - SheetMusic SplitView (161..180): p95={sheetSplit.P95Us:F1} us, alloc/step={sheetSplit.AllocBytesPerStep:F1} B, " +
            $"layout_rebuilds={sheetSplit.LayoutRebuilds}, chunk_rebuilds={sheetSplit.ChunkCacheRebuilds}");

        return new ResizeThrashReport
        {
            Workload = Path.GetFileNameWithoutExtension(syntheticMidiPath),
            SheetMusicClamped720p = sheet720,
            SheetMusicClamped1080p = sheet1080,
            SheetMusicUnclampedSplitView = sheetSplit,
            FallingNotes1Px = fallingSweep,
            TopTimeline1Px = timelineSweep,
            AccuracyChart1Px = accuracySweep
        };
    }

    private static ResizeSweepStats MeasureSheetSweep(
        SheetMusicControl sheet,
        SKCanvas canvas,
        BenchmarkPracticeClock clock,
        PracticeEngine engine,
        string regime,
        int width,
        int startHeight,
        int steps)
    {
        int layoutBefore = sheet.LayoutRebuildCountForTest;
        int chunkBefore = sheet.ChunkCacheRebuildCountForTest;

        ResizeSweepStats stats = MeasureSweep(
            "SheetMusicControl",
            regime,
            width.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"{startHeight}..{startHeight + steps - 1}",
            steps,
            i =>
            {
                clock.AdvanceMs(16.6667);
                engine.Update(clock.NowTicks);
                sheet.DrawFrame(canvas, width, startHeight + i);
            });

        return stats with
        {
            LayoutRebuilds = sheet.LayoutRebuildCountForTest - layoutBefore,
            ChunkCacheRebuilds = sheet.ChunkCacheRebuildCountForTest - chunkBefore
        };
    }

    private static ResizeSweepStats MeasureSweep(
        string control,
        string regime,
        string widthRange,
        string heightRange,
        int steps,
        Action<int> stepAction)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        var timesUs = new double[steps];
        long totalAlloc = 0;
        long maxAlloc = 0;

        for (int i = 0; i < steps; i++)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            stepAction(i);
            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();

            long alloc = Math.Max(0L, a1 - a0);
            timesUs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
            totalAlloc += alloc;
            if (alloc > maxAlloc)
            {
                maxAlloc = alloc;
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);

        return new ResizeSweepStats
        {
            Control = control,
            Regime = regime,
            WidthRange = widthRange,
            HeightRange = heightRange,
            Steps = steps,
            P50Us = Math.Round(BenchmarkStats.Percentile(timesUs, 0.50), 2),
            P95Us = Math.Round(BenchmarkStats.Percentile(timesUs, 0.95), 2),
            MaxUs = Math.Round(timesUs.Max(), 2),
            AllocBytesPerStep = Math.Round((double)totalAlloc / steps, 2),
            MaxSingleStepAllocBytes = maxAlloc,
            HeapDeltaBytes = Math.Max(0L, heapAfter - heapBefore),
            LayoutRebuilds = 0,
            ChunkCacheRebuilds = 0
        };
    }

    private static List<PracticeRunResult> CreateSyntheticRunHistory(int count)
    {
        var list = new List<PracticeRunResult>(count);
        DateTime baseUtc = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var mistakes = new Dictionary<int, int> { [4] = 2, [12] = 1 };

        for (int i = 0; i < count; i++)
        {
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
                AccuracyPercent: Math.Min(98.5, 65.0 + (i * 0.34)),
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
}
