using System.Diagnostics;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class LiveLoopBenchmarks
{
    internal static LiveLoopReport Run(string syntheticMidiPath, string scratchRoot)
    {
        Console.WriteLine("[Suite 7] Live UI Loop (live_loop: StepFrame + Dispatcher + SplitView 3-Control Composite)...");
        BenchmarkAvaloniaHost.EnsureSetup();

        string runDir = Path.Combine(scratchRoot, $"live_loop_{Guid.NewGuid():N}");
        string libraryDir = Path.Combine(runDir, "Library");
        string historyDir = Path.Combine(runDir, "History");
        Directory.CreateDirectory(libraryDir);
        Directory.CreateDirectory(historyDir);

        try
        {
            var settingsStore = new SettingsStore(runDir);
            AppSettings settings = new AppSettings
            {
                ViewMode = PracticeViewMode.SplitView,
                OutputMode = MidiOutputMode.None,
                ShowNoteNames = true
            }.Normalize();
            settingsStore.Save(settings);
            settingsStore.Flush();

            var libraryService = new LibraryService(libraryDir);
            SongImportResult importRes = libraryService.ImportFile(syntheticMidiPath);
            if (!importRes.IsSuccess || importRes.Song is null)
            {
                throw new InvalidOperationException($"Failed to import '{syntheticMidiPath}' for live_loop: {importRes.ErrorMessage}");
            }

            libraryService.Flush();
            SongModel song = importRes.Song;

            var historyStore = new RunHistoryStore(historyDir, libraryService);
            var clock = new BenchmarkPracticeClock();
            var midiInput = new BenchmarkMidiInput();
            var midiOutput = new BenchmarkMidiOutput();
            using var deviceManager = new MidiDeviceManager(
                midiInput,
                midiOutput,
                settingsStore,
                enableBackgroundPolling: false,
                ownsDevices: false,
                initialSettings: settings);

            using var vm = new MainViewModel(
                libraryService,
                settingsStore,
                historyStore,
                deviceManager,
                engine: null,
                clock: clock,
                keyboardMapper: null,
                clickPlayer: NullMetronomeClickPlayer.Instance);

            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
            vm.Practice.SelectedMode = PracticeMode.PlayAlong;
            vm.Practice.MetronomeEnabled = true;
            vm.Practice.CountInEnabled = false;
            vm.Practice.LoadSong(song);
            vm.NavigateToPractice();
            if (!vm.Practice.IsPlaying)
            {
                vm.Practice.TogglePlayPause();
            }

            var timeline = new TopTimelineControl { IsDarkTheme = true };
            timeline.SetEngine(vm.Engine);

            var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
            sheet.SetEngine(vm.Engine);
            sheet.NotifyScoreChanged(vm.Practice.CurrentQuantizedScore);

            var falling = new FallingNotesControl { ShowNoteNames = true, FallSpeed = 1.0, IsDarkTheme = true };
            falling.SetEngine(vm.Engine);

            using var surface720 = SKSurface.Create(new SKImageInfo(1280, 720, SKColorType.Bgra8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Failed to create 1280x720 SKSurface.");
            using var surface1080 = SKSurface.Create(new SKImageInfo(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Premul))
                ?? throw new InvalidOperationException("Failed to create 1920x1080 SKSurface.");

            // Warmup + let MC-2 background chunk workers finish before measuring steady state.
            for (int i = 0; i < 60; i++)
            {
                clock.AdvanceMs(16.6667);
                vm.StepFrame(clock.NowTicks);
                Dispatcher.UIThread.RunJobs();
                DrawSplitComposite720(surface720.Canvas, timeline, sheet, falling);
                DrawSplitComposite1080(surface1080.Canvas, timeline, sheet, falling);
            }

            Thread.Sleep(350);

            for (int i = 0; i < 150; i++)
            {
                clock.AdvanceMs(16.6667);
                vm.StepFrame(clock.NowTicks);
                Dispatcher.UIThread.RunJobs();
                DrawSplitComposite720(surface720.Canvas, timeline, sheet, falling);
                DrawSplitComposite1080(surface1080.Canvas, timeline, sheet, falling);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Dispatcher.UIThread.RunJobs();

            const int frames = 240;
            var stepTimesUs = new double[frames];
            var pumpTimesUs = new double[frames];
            var comp720TimesUs = new double[frames];
            var comp1080TimesUs = new double[frames];

            long stepAllocTotal = 0;
            long stepAllocMax = 0;
            long pumpAllocTotal = 0;
            long pumpAllocMax = 0;
            long comp720AllocTotal = 0;
            long comp720AllocMax = 0;
            long comp1080AllocTotal = 0;
            long comp1080AllocMax = 0;

            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);

            for (int i = 0; i < frames; i++)
            {
                clock.AdvanceMs(16.6667);
                long nowTicks = clock.NowTicks;

                long a0 = GC.GetAllocatedBytesForCurrentThread();
                long t0 = Stopwatch.GetTimestamp();
                vm.StepFrame(nowTicks);
                long t1 = Stopwatch.GetTimestamp();
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                long stepAlloc = Math.Max(0L, a1 - a0);
                stepTimesUs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
                stepAllocTotal += stepAlloc;
                if (stepAlloc > stepAllocMax)
                    stepAllocMax = stepAlloc;

                a0 = GC.GetAllocatedBytesForCurrentThread();
                t0 = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.RunJobs();
                t1 = Stopwatch.GetTimestamp();
                a1 = GC.GetAllocatedBytesForCurrentThread();
                long pumpAlloc = Math.Max(0L, a1 - a0);
                pumpTimesUs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
                pumpAllocTotal += pumpAlloc;
                if (pumpAlloc > pumpAllocMax)
                    pumpAllocMax = pumpAlloc;

                a0 = GC.GetAllocatedBytesForCurrentThread();
                t0 = Stopwatch.GetTimestamp();
                DrawSplitComposite720(surface720.Canvas, timeline, sheet, falling);
                t1 = Stopwatch.GetTimestamp();
                a1 = GC.GetAllocatedBytesForCurrentThread();
                long c720Alloc = Math.Max(0L, a1 - a0);
                comp720TimesUs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
                comp720AllocTotal += c720Alloc;
                if (c720Alloc > comp720AllocMax)
                    comp720AllocMax = c720Alloc;

                a0 = GC.GetAllocatedBytesForCurrentThread();
                t0 = Stopwatch.GetTimestamp();
                DrawSplitComposite1080(surface1080.Canvas, timeline, sheet, falling);
                t1 = Stopwatch.GetTimestamp();
                a1 = GC.GetAllocatedBytesForCurrentThread();
                long c1080Alloc = Math.Max(0L, a1 - a0);
                comp1080TimesUs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMicroseconds;
                comp1080AllocTotal += c1080Alloc;
                if (c1080Alloc > comp1080AllocMax)
                    comp1080AllocMax = c1080Alloc;
            }

            int gen0 = GC.CollectionCount(0) - gen0Before;
            int gen1 = GC.CollectionCount(1) - gen1Before;
            int gen2 = GC.CollectionCount(2) - gen2Before;

            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }

            FrameOperationStats stepStats = BuildStats(stepTimesUs, stepAllocTotal, stepAllocMax, frames, gen0, gen1, gen2);
            FrameOperationStats pumpStats = BuildStats(pumpTimesUs, pumpAllocTotal, pumpAllocMax, frames, 0, 0, 0);
            FrameOperationStats comp720Stats = BuildStats(comp720TimesUs, comp720AllocTotal, comp720AllocMax, frames, 0, 0, 0);
            FrameOperationStats comp1080Stats = BuildStats(comp1080TimesUs, comp1080AllocTotal, comp1080AllocMax, frames, 0, 0, 0);

            double maxFps720 = Math.Round(1_000_000.0 / Math.Max(1.0, stepStats.P50Us + pumpStats.P50Us + comp720Stats.P50Us), 1);
            double maxFps1080 = Math.Round(1_000_000.0 / Math.Max(1.0, stepStats.P50Us + pumpStats.P50Us + comp1080Stats.P50Us), 1);

            Console.WriteLine(
                $"  - StepFrame: p50={stepStats.P50Us:F1} us, alloc={stepStats.AllocBytesPerFrame:F1} B/frame | " +
                $"720p SplitView: p50={comp720Stats.P50Us:F1} us ({maxFps720:F1} FPS max) | " +
                $"1080p SplitView: p50={comp1080Stats.P50Us:F1} us ({maxFps1080:F1} FPS max)");

            return new LiveLoopReport
            {
                Workload = Path.GetFileNameWithoutExtension(syntheticMidiPath),
                FrameCount = frames,
                StepFrame = stepStats,
                DispatcherPump = pumpStats,
                Composite720p = comp720Stats,
                Composite1080p = comp1080Stats,
                TheoreticalMaxFps720p = maxFps720,
                TheoreticalMaxFps1080p = maxFps1080
            };
        }
        finally
        {
            TryDeleteDirectory(runDir);
        }
    }

    private static void DrawSplitComposite720(
        SKCanvas canvas,
        TopTimelineControl timeline,
        SheetMusicControl sheet,
        FallingNotesControl falling)
    {
        timeline.DrawFrame(canvas, 1280f, 44f);
        canvas.Save();
        canvas.Translate(0f, 44f);
        sheet.DrawFrame(canvas, 1280f, 320f);
        canvas.Restore();

        canvas.Save();
        canvas.Translate(0f, 364f);
        falling.DrawFrame(canvas, 1280f, 356f);
        canvas.Restore();
    }

    private static void DrawSplitComposite1080(
        SKCanvas canvas,
        TopTimelineControl timeline,
        SheetMusicControl sheet,
        FallingNotesControl falling)
    {
        timeline.DrawFrame(canvas, 1920f, 44f);
        canvas.Save();
        canvas.Translate(0f, 44f);
        sheet.DrawFrame(canvas, 1920f, 518f);
        canvas.Restore();

        canvas.Save();
        canvas.Translate(0f, 562f);
        falling.DrawFrame(canvas, 1920f, 518f);
        canvas.Restore();
    }

    private static FrameOperationStats BuildStats(
        double[] timesUs,
        long totalAlloc,
        long maxAlloc,
        int frames,
        int gen0,
        int gen1,
        int gen2)
    {
        return new FrameOperationStats
        {
            P50Us = Math.Round(BenchmarkStats.Percentile(timesUs, 0.50), 2),
            P95Us = Math.Round(BenchmarkStats.Percentile(timesUs, 0.95), 2),
            MaxUs = Math.Round(timesUs.Max(), 2),
            AllocBytesPerFrame = Math.Round((double)totalAlloc / frames, 3),
            MaxSingleFrameAllocBytes = maxAlloc,
            GcGen0 = gen0,
            GcGen1 = gen1,
            GcGen2 = gen2
        };
    }

    private static ViewModeOption FindViewMode(PracticeViewModel practice, PracticeViewMode mode)
    {
        for (int i = 0; i < practice.AvailableViewModes.Count; i++)
        {
            if (practice.AvailableViewModes[i].Mode == mode)
            {
                return practice.AvailableViewModes[i];
            }
        }

        return practice.AvailableViewModes[0];
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
