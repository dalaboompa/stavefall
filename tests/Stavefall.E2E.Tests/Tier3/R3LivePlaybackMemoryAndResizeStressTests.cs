using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

[Collection("MemoryAndPackagingSerial")]
public sealed class R3LivePlaybackMemoryAndResizeStressTests
{
    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T3_R3_01_P0_5_LiveAppExe_IdleAndActiveSplitViewPlayback_StartupCpuMemoryAndCleanClose()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t3_r3_01");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox);
        string dataDir = sandbox.GetPath("data");
        string seededMidiPath = sandbox.WriteBytes("seeded_repertoire.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 60, notesPerBar: 16, tracks: 2));

        LiveProcessProbe.SeedDataDirectory(
            dataDir,
            new AppSettings
            {
                ViewMode = PracticeViewMode.SplitView,
                OutputMode = MidiOutputMode.None,
                // New users start in Wait mode, which holds at the first chord; these tests measure a song that plays on.
                PracticeMode = PracticeMode.PlayAlong,
                PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
                PlayModeCountdownSeconds = 0
            },
            seededMidiPath);

        // Warmup launch+close so OS file cache & JIT/R2R pages are warmed before measured run.
        using (LiveProcessSession warmupSession = LiveProcessProbe.Launch(exePath, dataDir))
        {
            Thread.Sleep(2500);
            (bool warmClean, int warmExit) = warmupSession.CloseCleanly();
            Assert.True(warmClean, "Warmup Stavefall.App.exe did not close cleanly.");
            Assert.Equal(0, warmExit);
        }

        double[] warmStartupMs = new double[5];
        for (int i = 0; i < 4; i++)
        {
            using LiveProcessSession probeSession = LiveProcessProbe.Launch(exePath, dataDir);
            warmStartupMs[i] = probeSession.StartupMs;
            Thread.Sleep(2500);
            (bool probeClean, int probeExit) = probeSession.CloseCleanly();
            Assert.True(probeClean, $"Live Stavefall.App.exe warmup-probe {i + 1} did not close cleanly.");
            Assert.Equal(0, probeExit);
        }

        LiveProcessSession? session = null;
        try
        {
            session = LiveProcessProbe.Launch(exePath, dataDir);
            warmStartupMs[4] = session.StartupMs;
            Array.Sort(warmStartupMs);
            double medianStartupMs = warmStartupMs[2];
            Assert.True(
                medianStartupMs < 3500.0,
                $"Live WinUI 3 Stavefall.App.exe warm startup median took {medianStartupMs:F1} ms (budget < 3500 ms; samples=[{string.Join(", ", warmStartupMs.Select(v => $"{v:F1}"))}]).");

            // Allow deferred startup (initial device refresh + song hydration) to settle before measuring idle CPU & memory.
            Thread.Sleep(3000);
            LiveProcessSample idleSample = session.SampleMetrics(cpuWindowMs: 5000);
            Assert.True(
                idleSample.CpuPercentOfOneCore < 5.0,
                $"Idle CPU too high: {idleSample.CpuPercentOfOneCore:F2}% of 1 core (budget < 5%).");
            Assert.True(
                idleSample.CpuPercentSystem < 1.0,
                $"System idle CPU too high: {idleSample.CpuPercentSystem:F2}% (budget < 1%).");

            // WinUI 3 + Windows App SDK + SkiaSharp self-contained WorkingSet/PrivateMemory guardrail.
            const long maxMemoryBytes = 350L * 1024 * 1024;
            Assert.True(
                idleSample.WorkingSetBytes <= maxMemoryBytes,
                $"Idle WorkingSet64 {idleSample.WorkingSetBytes / (1024.0 * 1024.0):F2} MB > 350 MB.");

            // Navigate into SplitView Practice and start active playback.
            Assert.True(session.NavigateToPracticeAndStartPlayback(), "Failed to navigate to Practice and start playback via UIA.");
            Assert.True(session.WaitForActivePlayback(), "Playback time readout did not advance past 00:00.");

            LiveProcessSample activeSample = session.SampleMetrics(cpuWindowMs: 2000);
            (bool cleanClose, int exitCode) = session.CloseCleanly();

            Assert.True(cleanClose, "Live Stavefall.App.exe failed to exit cleanly on WM_CLOSE.");
            Assert.Equal(0, exitCode);
            Assert.True(
                activeSample.WorkingSetBytes <= maxMemoryBytes,
                $"Active SplitView playback WorkingSet64 {activeSample.WorkingSetBytes / (1024.0 * 1024.0):F2} MB > 350 MB.");
            Assert.True(
                activeSample.PrivateMemoryBytes <= maxMemoryBytes,
                $"Active SplitView playback PrivateMemorySize64 {activeSample.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB > 350 MB.");
        }
        finally
        {
            session?.Dispose();
        }
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T3_R3_02_P0_5_HeadlessLiveSplitViewLoop_ZeroAllocStepFrameUpdateAndFramePacing()
    {
        using var harness = new E2EAppHarness("t3_r3_02");
        harness.ImportFixture("dense_120.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(120, 24, 2));

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        renderers.SyncFromViewModel();
        harness.StepAndPump(150.0);

        long updateAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(50.0);
                harness.Engine.Update(harness.Clock.NowTicks);
                harness.Clock.AdvanceMs(5.0);
                harness.Engine.Update(harness.Clock.NowTicks);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    harness.Clock.AdvanceMs(8.0);
                    harness.Engine.Update(harness.Clock.NowTicks);
                }
            });
        Assert.Equal(0L, updateAlloc);

        long stepAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(5.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                harness.Clock.AdvanceMs(5.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 15; i++)
                {
                    harness.Clock.AdvanceMs(2.0);
                    harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                }
            });
        Assert.Equal(0L, stepAlloc);

        // Warmup offscreen surfaces before measuring 60-frame SplitView render loop heap growth.
        using SKSurface fallingSurface = PerformanceProbe.CreateOffscreenSurface(1280, 360);
        using SKSurface sheetSurface = PerformanceProbe.CreateOffscreenSurface(1280, 320);
        using SKSurface timelineSurface = PerformanceProbe.CreateOffscreenSurface(1280, 44);
        _ = PerformanceProbe.RenderOnSurface(renderers.FallingNotes.DrawFrame, fallingSurface, 1280, 360);
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), sheetSurface, 1280, 320);
        _ = PerformanceProbe.RenderOnSurface(renderers.TopTimeline.DrawFrame, timelineSurface, 1280, 44);

        long loopDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            for (int frame = 0; frame < 60; frame++)
            {
                harness.StepAndPump(16.0);
                _ = PerformanceProbe.RenderOnSurface(renderers.FallingNotes.DrawFrame, fallingSurface, 1280, 360);
                _ = PerformanceProbe.RenderOnSurface((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), sheetSurface, 1280, 320);
                _ = PerformanceProbe.RenderOnSurface(renderers.TopTimeline.DrawFrame, timelineSurface, 1280, 44);
            }
        });
        Assert.True(
            loopDelta < 2L * 1024 * 1024,
            $"Expected 60-frame SplitView loop heap delta < 2 MB, got {loopDelta} bytes.");

        // Offscreen renderer pacing & allocation budget during active playback.
        QuantizedScore score = Assert.IsType<QuantizedScore>(harness.ViewModel.Practice.CurrentQuantizedScore);
        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(harness.Engine);
        using var sheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(harness.Engine);
        sheet.NotifyScoreChanged(score);
        using var timeline = new TopTimelineRenderer { IsDarkTheme = true };
        timeline.SetEngine(harness.Engine);

        const double budgetUs = 16_600.0;
        RenderBenchmarkResult fallingBench = PerformanceProbe.BenchmarkRender(
            falling.DrawFrame,
            1280,
            360,
            warmupRuns: 5,
            sampleRuns: 30,
            beforeFrame: () =>
            {
                harness.Clock.AdvanceMs(16.0);
                harness.Engine.Update(harness.Clock.NowTicks);
            });
        Assert.True(fallingBench.AllFramesNonUniform);
        Assert.True(fallingBench.LatencyStats.P95Us < budgetUs, $"FallingNotes p95={fallingBench.LatencyStats.P95Us:F0} us exceeded {budgetUs} us.");

        RenderBenchmarkResult sheetBench = PerformanceProbe.BenchmarkRender(
            (c, w, h) => sheet.DrawFrame(c, w, h),
            1280,
            320,
            warmupRuns: 5,
            sampleRuns: 30,
            beforeFrame: () =>
            {
                harness.Clock.AdvanceMs(16.0);
                harness.Engine.Update(harness.Clock.NowTicks);
            });
        Assert.True(sheetBench.AllFramesNonUniform);
        Assert.True(sheetBench.LatencyStats.P95Us < budgetUs, $"SheetMusic p95={sheetBench.LatencyStats.P95Us:F0} us exceeded {budgetUs} us.");

        RenderBenchmarkResult timelineBench = PerformanceProbe.BenchmarkRender(
            timeline.DrawFrame,
            1280,
            44,
            warmupRuns: 5,
            sampleRuns: 30,
            beforeFrame: () =>
            {
                harness.Clock.AdvanceMs(16.0);
                harness.Engine.Update(harness.Clock.NowTicks);
            });
        Assert.True(timelineBench.AllFramesNonUniform);
        Assert.True(timelineBench.LatencyStats.P95Us < budgetUs, $"TopTimeline p95={timelineBench.LatencyStats.P95Us:F0} us exceeded {budgetUs} us.");
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T3_R3_03_P1_5_MC2_SheetMusicControl_1PxHeightResizeThrash_AliciaDearlyBelovedAnd240Bar()
    {
        var importer = new MidiFileImporter();

        using (var denseStream = new MemoryStream(MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 240, notesPerBar: 24, tracks: 2), writable: false))
        {
            SongModel dense240 = Assert.IsType<SongModel>(importer.Import(denseStream, "Dense 240-Bar").Song);
            await VerifySheetMusic1PxResizeThrashAsync(dense240, "Dense-240-Bar");
        }

        string aliciaPath = E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.AliciaFileName);
        if (File.Exists(aliciaPath))
        {
            SongImportResult aliciaResult = importer.Import(aliciaPath);
            Assert.True(aliciaResult.IsSuccess, aliciaResult.ErrorMessage);
            await VerifySheetMusic1PxResizeThrashAsync(Assert.IsType<SongModel>(aliciaResult.Song), "Alicia.mid");
        }

        string dearlyBelovedPath = E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.DearlyBelovedFileName);
        if (File.Exists(dearlyBelovedPath))
        {
            SongImportResult dbResult = importer.Import(dearlyBelovedPath);
            Assert.True(dbResult.IsSuccess, dbResult.ErrorMessage);
            await VerifySheetMusic1PxResizeThrashAsync(Assert.IsType<SongModel>(dbResult.Song), "DearlyBeloved.mid");
        }
    }

    [Fact]
    public async Task T3_R3_04_P0_8_MC5_P2_5_PairwiseActiveLoopRunCompletionClockJumpUnderUiHitches()
    {
        using var tempDir = new IsolatedTempDir("t3_r3_04");
        string libraryDir = tempDir.GetPath("Library");
        string historyDir = tempDir.GetPath("History");
        var libraryService = new LibraryService(libraryDir);
        var historyStore = new RunHistoryStore(historyDir, libraryService);

        string fixturePath = tempDir.WriteBytes("pairwise_loop.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 4, notesPerBar: 8, tracks: 2));
        SongImportResult imported = libraryService.ImportFile(fixturePath);
        Assert.True(imported.IsSuccess, imported.ErrorMessage);
        SongModel song = Assert.IsType<SongModel>(imported.Song);
        libraryService.Flush();

        using var faultyOutput = new FaultyMidiOutput
        {
            OpenDelay = TimeSpan.FromMilliseconds(10)
        };
        faultyOutput.SetDevices("Pairwise Synth");
        Assert.True(faultyOutput.Open(0, out _));

        using var clickPlayer = new RecordingMetronomeClickPlayer();

        // 1. Live StopwatchOutputScheduler + asyncPersistence=true + 1-bar loop under simulated 45 ms UI hitches.
        using (var scheduler = new StopwatchOutputScheduler(
            StopwatchClock.Shared,
            faultyOutput,
            beat => clickPlayer.PlayClick(beat.IsDownbeat),
            lookaheadMs: 120.0,
            startBackgroundThread: true,
            timerResolutionProvider: OperatingSystem.IsWindows()
                ? WinMmTimerResolutionProvider.Instance
                : NullTimerResolutionProvider.Instance))
        {
            using var liveEngine = new PracticeEngine(
                StopwatchClock.Shared,
                midiOutput: faultyOutput,
                runHistoryStore: historyStore,
                libraryService: libraryService,
                asyncPersistence: true);

            liveEngine.LoadSong(song);
            liveEngine.SetLoopBars(1, 1);
            liveEngine.SetMode(PracticeMode.PlayAlong);
            liveEngine.SetCountInEnabled(false);
            liveEngine.SetMetronomeEnabled(true);
            liveEngine.SetOutputScheduler(scheduler);
            liveEngine.Play();

            liveEngine.Update(StopwatchClock.Shared.NowTicks);

            int hitchesWithScheduledOutput = 0;
            for (int i = 0; i < 12; i++)
            {
                int notesBeforeHitch = faultyOutput.NoteOns.Count;
                Thread.Sleep(45);
                if (faultyOutput.NoteOns.Count > notesBeforeHitch)
                {
                    hitchesWithScheduledOutput++;
                }

                liveEngine.Update(StopwatchClock.Shared.NowTicks);
            }

            Assert.True(hitchesWithScheduledOutput > 0, "Expected StopwatchOutputScheduler to keep firing notes during 45 ms UI hitches.");
            Assert.True(clickPlayer.PlayCount >= 1, "Expected scheduled metronome clicks to fire during active loop.");

            PracticeRunResult? completed = liveEngine.CompleteRun();
            Assert.NotNull(completed);
            await liveEngine.FlushPersistenceAsync();
        }

        // 2. Pairwise clock-jump / OS sleep burst guard (P2-5) with async persistence enabled (MC-5).
        var fakeClock = new FakePracticeClock();
        using var jumpEngine = new PracticeEngine(
            fakeClock,
            runHistoryStore: historyStore,
            libraryService: libraryService,
            asyncPersistence: false);
        jumpEngine.SetAsyncPersistence(true);
        jumpEngine.LoadSong(song);
        jumpEngine.SetLoopBars(1, 1);
        jumpEngine.SetMode(PracticeMode.PlayAlong);
        jumpEngine.SetCountInEnabled(false);
        jumpEngine.Play();

        int wrapsObserved = 0;
        jumpEngine.LoopPassCompleted += _ => wrapsObserved++;

        fakeClock.AdvanceMs(50.0);
        jumpEngine.Update(fakeClock.NowTicks);
        int runsBeforeJump = historyStore.GetAll().Count;

        fakeClock.AdvanceMs(10_000.0);
        jumpEngine.Update(fakeClock.NowTicks);
        await jumpEngine.FlushPersistenceAsync();

        Assert.InRange(wrapsObserved, 0, 1);
        int runsAfterJump = historyStore.GetAll().Count;
        Assert.InRange(runsAfterJump - runsBeforeJump, 0, 1);

        // 3. Verify disk durability & consistency across RunHistoryStore and LibraryService with 0 .tmp leftovers.
        IReadOnlyList<PracticeRunResult> reloadedRuns = new RunHistoryStore(historyDir).GetAll();
        Assert.True(reloadedRuns.Count >= 1);
        LibraryEntry? reloadedEntry = new LibraryService(libraryDir).GetById(song.Id);
        Assert.NotNull(reloadedEntry);
        Assert.NotNull(reloadedEntry!.BestScore);
        Assert.Equal(reloadedRuns.Max(r => r.AccuracyPercent), reloadedEntry.BestScore!.Value, 3);
        Assert.Empty(Directory.GetFiles(libraryDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(historyDir, "*.tmp"));
    }

    private static async Task VerifySheetMusic1PxResizeThrashAsync(SongModel song, string label)
    {
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        using var sheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using SKSurface surface = PerformanceProbe.CreateOffscreenSurface(1920, 1200);

        // Warm up caches at 1280x720 and 1920x1080 and let background SKPicture workers finish.
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => sheet.DrawFrame(c, w, h), surface, 1280, 720);
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => sheet.DrawFrame(c, w, h), surface, 1920, 1080);
        await Task.Delay(350);
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => sheet.DrawFrame(c, w, h), surface, 1280, 720);

        const long maxPerStepAllocBytes = 4096L;
        const double maxPerStepUs = 16_600.0;

        long heapDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            for (int h = 721; h <= 740; h++)
            {
                (double elapsedUs, long allocBytes) = PerformanceProbe.RenderOnSurface(
                    (canvas, width, height) => sheet.DrawFrame(canvas, width, height),
                    surface,
                    1280,
                    h);
                Assert.True(
                    elapsedUs < maxPerStepUs,
                    $"[{label}] SheetMusicRenderer 1px resize 1280x{h} took {elapsedUs / 1000.0:F2} ms (budget < 16.6 ms).");
                Assert.True(
                    allocBytes <= maxPerStepAllocBytes,
                    $"[{label}] SheetMusicRenderer 1px resize 1280x{h} allocated {allocBytes} B (budget <= {maxPerStepAllocBytes} B).");
            }

            for (int h = 1081; h <= 1100; h++)
            {
                (double elapsedUs, long allocBytes) = PerformanceProbe.RenderOnSurface(
                    (canvas, width, height) => sheet.DrawFrame(canvas, width, height),
                    surface,
                    1920,
                    h);
                Assert.True(
                    elapsedUs < maxPerStepUs,
                    $"[{label}] SheetMusicRenderer 1px resize 1920x{h} took {elapsedUs / 1000.0:F2} ms (budget < 16.6 ms).");
                Assert.True(
                    allocBytes <= maxPerStepAllocBytes,
                    $"[{label}] SheetMusicRenderer 1px resize 1920x{h} allocated {allocBytes} B (budget <= {maxPerStepAllocBytes} B).");
            }
        });

        Assert.True(
            heapDelta < 512L * 1024,
            $"[{label}] SheetMusicRenderer 40x clamped 1px height-resize thrash retained {heapDelta} B (budget < 512 KB).");

        // Unclamped SplitView height regime (< 232.75 DIPs, where staffSpace = height / 24.5f is not clamped to 9.5f):
        // Warm up at 1280x160 first, then sweep 161..180 with the exact same strict allocation, heap delta, and frame budget.
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => sheet.DrawFrame(c, w, h), surface, 1280, 160);
        await Task.Delay(350);
        _ = PerformanceProbe.RenderOnSurface((c, w, h) => sheet.DrawFrame(c, w, h), surface, 1280, 160);

        long splitViewHeapDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            for (int h = 161; h <= 180; h++)
            {
                (double elapsedUs, long allocBytes) = PerformanceProbe.RenderOnSurface(
                    (canvas, width, height) => sheet.DrawFrame(canvas, width, height),
                    surface,
                    1280,
                    h);
                Assert.True(
                    elapsedUs < maxPerStepUs,
                    $"[{label}] SheetMusicRenderer SplitView 1px resize 1280x{h} took {elapsedUs / 1000.0:F2} ms (budget < 16.6 ms).");
                Assert.True(
                    allocBytes <= maxPerStepAllocBytes,
                    $"[{label}] SheetMusicRenderer SplitView 1px resize 1280x{h} allocated {allocBytes} B (budget <= {maxPerStepAllocBytes} B).");
            }
        });

        Assert.True(
            splitViewHeapDelta < 512L * 1024,
            $"[{label}] SheetMusicRenderer 20x SplitView 1px height-resize thrash retained {splitViewHeapDelta} B (budget < 512 KB).");
    }
}
