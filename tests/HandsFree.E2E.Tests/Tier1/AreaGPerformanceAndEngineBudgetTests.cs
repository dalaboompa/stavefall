using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier1;

[Collection("MemoryAndPackagingSerial")]
public sealed class AreaGPerformanceAndEngineBudgetTests
{
    [AvaloniaFact]
    public async Task T1_G_01_AllFourControls_OffscreenRenderAndStepFrame_ZeroEngineAllocAndValidPixels()
    {
        using var harness = new E2EAppHarness("t1_g_01");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        SongModel song = Assert.IsType<SongModel>(harness.Engine.CurrentSong);
        QuantizedScore score = Assert.IsType<QuantizedScore>(harness.ViewModel.Practice.CurrentQuantizedScore);

        long stepFrameAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(50.0);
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
        Assert.Equal(0L, stepFrameAlloc);

        long engineAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.Clock.AdvanceMs(50.0);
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
        Assert.Equal(0L, engineAlloc);

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(harness.Engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(harness.Engine);
        sheet.NotifyScoreChanged(score);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(harness.Engine);

        var chart = new AccuracyChartControl { IsDarkTheme = true };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 84.0, 32, 24, 3, 2, 3, 1, 10, new Dictionary<int, int>()),
                new PracticeRunResult("r2", song.Id, song.Title, baseUtc.AddMinutes(5), PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 91.5, 32, 28, 2, 1, 1, 0, 18, new Dictionary<int, int>()),
                new PracticeRunResult("r3", song.Id, song.Title, baseUtc.AddMinutes(10), PracticeMode.Wait, PracticeHand.Both, false, null, null, 100, 96.0, 32, 30, 1, 1, 0, 0, 30, new Dictionary<int, int>())
            ],
            96.0);

        OffscreenRenderResult fallingRes = await PerformanceProbe.RenderControlOffscreenAsync(falling, 1280, 400);
        OffscreenRenderResult sheetRes = await PerformanceProbe.RenderControlOffscreenAsync(sheet, 1280, 320);
        OffscreenRenderResult timelineRes = await PerformanceProbe.RenderControlOffscreenAsync(timeline, 1280, 44);
        OffscreenRenderResult chartRes = await PerformanceProbe.RenderControlOffscreenAsync(chart, 900, 220);

        Assert.True(fallingRes.HasNonUniformPixels && fallingRes.NonZeroAlphaPixelCount > 100);
        Assert.True(sheetRes.HasNonUniformPixels && sheetRes.NonZeroAlphaPixelCount > 100);
        Assert.True(timelineRes.HasNonUniformPixels && timelineRes.NonZeroAlphaPixelCount > 100);
        Assert.True(chartRes.HasNonUniformPixels && chartRes.NonZeroAlphaPixelCount > 100);
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T1_G_02_AllFourControls_DenseRepertoire_P95FrameBudgetUnder16Point6Ms()
    {
        byte[] denseBytes = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2);
        using var stream = new MemoryStream(denseBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Dense 120-Bar Repertoire");
        Assert.True(import.IsSuccess, import.ErrorMessage);
        SongModel denseSong = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(denseSong);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.SetMetronomeEnabled(true);
        engine.SetLoopBars(1, 8);
        engine.Play();
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(denseSong, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = false };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var timeline = new TopTimelineControl { IsDarkTheme = false };
        timeline.SetEngine(engine);

        var chart = new AccuracyChartControl { IsDarkTheme = false };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var runs = Enumerable.Range(0, 50)
            .Select(i => new PracticeRunResult(
                $"r-{i}", denseSong.Id, denseSong.Title, baseUtc.AddMinutes(i),
                PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                70.0 + (i % 30), 2880, 2000 + i * 10, 200, 100, 50, 2, 120, new Dictionary<int, int>()))
            .ToArray();
        chart.SetRuns(runs, 99.0);

        const double budgetUs = 16_600.0; // 16.6 ms = 60 FPS frame budget

        foreach ((int w, int h) in new[] { (1280, 720), (1920, 1080) })
        {
            RenderBenchmarkResult fallingRes = await PerformanceProbe.BenchmarkControlRenderAsync(
                falling,
                w,
                h / 2,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(fallingRes.AllFramesNonUniform, $"FallingNotesControl {w}x{h / 2} produced uniform frames.");
            Assert.True(fallingRes.MinNonZeroAlphaPixelCount > 100, $"FallingNotesControl {w}x{h / 2} non-zero alpha count too low: {fallingRes.MinNonZeroAlphaPixelCount}.");
            Assert.True(fallingRes.DistinctPixelHashCount >= 2, $"FallingNotesControl {w}x{h / 2} pixel hash did not progress across clock advances.");
            Assert.True(fallingRes.LatencyStats.P95Us < budgetUs, $"FallingNotesControl {w}x{h / 2} p95={fallingRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");

            RenderBenchmarkResult sheetRes = await PerformanceProbe.BenchmarkControlRenderAsync(
                sheet,
                w,
                h / 2,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(sheetRes.AllFramesNonUniform, $"SheetMusicControl {w}x{h / 2} produced uniform frames.");
            Assert.True(sheetRes.MinNonZeroAlphaPixelCount > 100, $"SheetMusicControl {w}x{h / 2} non-zero alpha count too low: {sheetRes.MinNonZeroAlphaPixelCount}.");
            Assert.True(sheetRes.DistinctPixelHashCount >= 2, $"SheetMusicControl {w}x{h / 2} pixel hash did not progress across clock advances.");
            Assert.True(sheetRes.LatencyStats.P95Us < budgetUs, $"SheetMusicControl {w}x{h / 2} p95={sheetRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");

            RenderBenchmarkResult timelineRes = await PerformanceProbe.BenchmarkControlRenderAsync(
                timeline,
                w,
                44,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(timelineRes.AllFramesNonUniform, $"TopTimelineControl {w}x44 produced uniform frames.");
            Assert.True(timelineRes.MinNonZeroAlphaPixelCount > 100, $"TopTimelineControl {w}x44 non-zero alpha count too low: {timelineRes.MinNonZeroAlphaPixelCount}.");
            Assert.True(timelineRes.DistinctPixelHashCount >= 2, $"TopTimelineControl {w}x44 pixel hash did not progress across clock advances.");
            Assert.True(timelineRes.LatencyStats.P95Us < budgetUs, $"TopTimelineControl {w}x44 p95={timelineRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");
        }

        RenderBenchmarkResult chartRes = await PerformanceProbe.BenchmarkControlRenderAsync(
            chart,
            1200,
            260,
            warmupRuns: 5,
            sampleRuns: 40);
        Assert.True(chartRes.AllFramesNonUniform, "AccuracyChartControl produced uniform frames.");
        Assert.True(chartRes.MinNonZeroAlphaPixelCount > 100, $"AccuracyChartControl non-zero alpha count too low: {chartRes.MinNonZeroAlphaPixelCount}.");
        Assert.True(chartRes.LatencyStats.P95Us < budgetUs, $"AccuracyChartControl p95={chartRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");
    }

    [Fact]
    public void T1_G_03_DenseSyntheticMidi_ImportSplitAndQuantize_FunctionalIntegrity()
    {
        var importer = new MidiFileImporter();

        byte[] denseTwoTrack = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2);
        using var denseStream = new MemoryStream(denseTwoTrack, writable: false);
        SongImportResult denseResult = importer.Import(denseStream, "Dense 120-Bar");
        Assert.True(denseResult.IsSuccess, denseResult.ErrorMessage);
        SongModel denseSong = Assert.IsType<SongModel>(denseResult.Song);

        Assert.Equal(1, denseSong.MidiFormat);
        Assert.Equal(2, denseSong.Tracks.Count);
        Assert.Equal(120 * 24, denseSong.Notes.Count);
        Assert.Equal(120, denseSong.Bars.Count);
        Assert.Equal(3, denseSong.TempoChanges.Count);
        Assert.Equal(3, denseSong.TimeSignatures.Count);
        Assert.Equal(3, denseSong.KeySignatures.Count);
        Assert.Equal(0, denseSong.ExcludedDrumNoteCount);

        long prevTick = -1;
        for (int i = 0; i < denseSong.Notes.Count; i++)
        {
            Assert.True(denseSong.Notes[i].StartTick >= prevTick);
            prevTick = denseSong.Notes[i].StartTick;
        }

        HandSplitResult twoTrackSplit = HandSplitter.Split(denseSong);
        Assert.False(twoTrackSplit.UsesPitchSplit);
        Assert.Equal(denseSong.Notes.Count, twoTrackSplit.NoteHands.Count);
        Assert.Equal(HandAssignment.Right, twoTrackSplit.TrackHands[0]);
        Assert.Equal(HandAssignment.Left, twoTrackSplit.TrackHands[1]);

        foreach (QuantizationGrid grid in Enum.GetValues<QuantizationGrid>())
        {
            QuantizedScore score = SheetMusicQuantizer.Quantize(denseSong, twoTrackSplit.NoteHands, grid);
            Assert.Equal(grid, score.Grid);
            Assert.Equal(120, score.Measures.Count);
            Assert.True(score.TotalNoteheadCount > 0);
        }

        byte[] largeSingleTrack = MidiFixtureBuilder.BuildLargeSingleTrackMidi(noteCount: 5000);
        using var singleStream = new MemoryStream(largeSingleTrack, writable: false);
        SongImportResult singleResult = importer.Import(singleStream, "Large Single-Track 5000");
        Assert.True(singleResult.IsSuccess, singleResult.ErrorMessage);
        SongModel singleSong = Assert.IsType<SongModel>(singleResult.Song);
        Assert.Equal(5000, singleSong.Notes.Count);

        HandSplitResult singleSplit = HandSplitter.Split(singleSong, splitPoint: 60);
        Assert.True(singleSplit.UsesPitchSplit);
        Assert.Contains(singleSplit.NoteHands, h => h == HandAssignment.Right);
        Assert.Contains(singleSplit.NoteHands, h => h == HandAssignment.Left);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T1_G_04_DenseSyntheticMidi_ImportSplitAndQuantize_ThroughputTarget()
    {
        var importer = new MidiFileImporter();
        byte[] denseTwoTrack = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2);
        byte[] largeSingleTrack = MidiFixtureBuilder.BuildLargeSingleTrackMidi(noteCount: 5000);

        LatencyStats importStats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 2,
            sampleRuns: 10,
            () =>
            {
                using var ms = new MemoryStream(denseTwoTrack, writable: false);
                SongImportResult res = importer.Import(ms, "Dense Perf");
                Assert.True(res.IsSuccess);
            });
        Assert.True(importStats.P95Us < 150_000.0, $"Dense 2,880-note import p95={importStats.P95Us / 1000.0:F2}ms exceeded 150ms.");

        LatencyStats singleImportStats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 2,
            sampleRuns: 10,
            () =>
            {
                using var ms = new MemoryStream(largeSingleTrack, writable: false);
                SongImportResult res = importer.Import(ms, "Large Single Perf");
                Assert.True(res.IsSuccess);
            });
        Assert.True(singleImportStats.P95Us < 200_000.0, $"5,000-note import p95={singleImportStats.P95Us / 1000.0:F2}ms exceeded 200ms.");

        using var songStream = new MemoryStream(denseTwoTrack, writable: false);
        SongModel song = Assert.IsType<SongModel>(importer.Import(songStream, "Dense Perf").Song);

        LatencyStats splitStats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 3,
            sampleRuns: 20,
            () => _ = HandSplitter.Split(song));
        Assert.True(splitStats.P95Us < 15_000.0, $"HandSplitter.Split p95={splitStats.P95Us / 1000.0:F2}ms exceeded 15ms.");

        HandSplitResult split = HandSplitter.Split(song);
        LatencyStats quant16Stats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 2,
            sampleRuns: 10,
            () => _ = SheetMusicQuantizer.Quantize(song, split.NoteHands, QuantizationGrid.Sixteenth));
        Assert.True(quant16Stats.P95Us < 100_000.0, $"Quantize 1/16 p95={quant16Stats.P95Us / 1000.0:F2}ms exceeded 100ms.");

        LatencyStats quant32Stats = PerformanceProbe.MeasureLatencyMicroseconds(
            warmupRuns: 2,
            sampleRuns: 10,
            () => _ = SheetMusicQuantizer.Quantize(song, split.NoteHands, QuantizationGrid.ThirtySecond));
        Assert.True(quant32Stats.P95Us < 150_000.0, $"Quantize 1/32 p95={quant32Stats.P95Us / 1000.0:F2}ms exceeded 150ms.");
    }

    [AvaloniaFact]
    public void T1_G_05_InProcessLoadedPiece_MemoryFootprintAndIdleConvergence_Under200Mb()
    {
        using var harness = new E2EAppHarness("t1_g_05");
        harness.ImportSample("simple_two_hands.mid");
        harness.ImportFixture("dense_repertoire.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(120, 24, 2));

        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            harness.StepAndPump(50.0);
            using var frame = HeadlessUiProbe.CaptureFrame(window);
            Assert.NotNull(frame);

            Assert.False(harness.ViewModel.ShouldContinueRendering());

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long managedHeapBytes = GC.GetTotalMemory(forceFullCollection: true);
            const long maxBytes = 200L * 1024 * 1024;
            Assert.True(
                managedHeapBytes < maxBytes,
                $"Expected managed heap with dense piece loaded < 200 MB ({maxBytes}), got {managedHeapBytes / (1024.0 * 1024.0):F2} MB.");
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_G_06_PublishedApp_StartupReadiness_IdleCpu_AndMemoryTarget()
    {
        string zipPath = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "HandsFree-win-x64.zip");
        Assert.True(File.Exists(zipPath), $"Expected published archive at '{zipPath}'.");

        using var sandbox = new IsolatedTempDir("t1_g_06_proc");
        string appDir = sandbox.GetPath("app");
        string dataDir = sandbox.GetPath("data");
        string exePath = PackagingProbe.ExtractExeFromZip(zipPath, appDir);

        // Warmup run (primes OS file cache and single-file self-extraction cache if any)
        ProcessRunMetrics warmup = PerformanceProbe.LaunchAndMeasurePublishedApp(
            exePath,
            dataDir,
            settleMs: 500,
            cpuSampleMs: 500);
        Assert.True(warmup.CleanClose, $"Warmup run did not close cleanly (ExitCode={warmup.ExitCode}).");
        Assert.Equal(0, warmup.ExitCode);

        double[] warmStartupMs = new double[3];
        for (int i = 0; i < 3; i++)
        {
            ProcessRunMetrics run = PerformanceProbe.LaunchAndMeasurePublishedApp(
                exePath,
                dataDir,
                settleMs: 3000,
                cpuSampleMs: 5000);
            Assert.True(run.CleanClose, $"Published app did not close cleanly on run {i + 1}.");
            Assert.Equal(0, run.ExitCode);
            Assert.True(run.SettledCpuPercentOfOneCore < 5.0, $"Idle CPU too high: {run.SettledCpuPercentOfOneCore:F2}% of 1 core.");
            Assert.True(run.SettledCpuPercentSystem < 1.0, $"System idle CPU too high: {run.SettledCpuPercentSystem:F2}%.");
            const long maxProcBytes = 200L * 1024 * 1024;
            Assert.True(
                run.PrivateMemoryBytes < maxProcBytes,
                $"PrivateMemorySize64 {run.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");
            Assert.True(
                run.WorkingSetBytes < maxProcBytes,
                $"WorkingSet64 {run.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");

            warmStartupMs[i] = run.StartupMs;
        }

        Array.Sort(warmStartupMs);
        double medianStartupMs = warmStartupMs[1];
        Assert.True(medianStartupMs < 2000.0, $"Warm startup median {medianStartupMs:F1} ms exceeded 2000 ms target.");
    }
}
