using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

[Collection("MemoryAndPackagingSerial")]
public sealed class AreaGPerformanceAndEngineBudgetTests
{
    [Fact]
    public void T1_G_01_AllFourRenderers_OffscreenRenderAndStepFrame_ZeroEngineAllocAndValidPixels()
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

        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(harness.Engine);

        using var sheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(harness.Engine);
        sheet.NotifyScoreChanged(score);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = true };
        timeline.SetEngine(harness.Engine);

        using var chart = new AccuracyChartRenderer { IsDarkTheme = true };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, baseUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 84.0, 32, 24, 3, 2, 3, 1, 10, new Dictionary<int, int>()),
                new PracticeRunResult("r2", song.Id, song.Title, baseUtc.AddMinutes(5), PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 91.5, 32, 28, 2, 1, 1, 0, 18, new Dictionary<int, int>()),
                new PracticeRunResult("r3", song.Id, song.Title, baseUtc.AddMinutes(10), PracticeMode.Wait, PracticeHand.Both, false, null, null, 100, 96.0, 32, 30, 1, 1, 0, 0, 30, new Dictionary<int, int>())
            ],
            96.0);

        OffscreenRenderResult fallingRes = PerformanceProbe.RenderOffscreen(falling.DrawFrame, 1280, 400);
        OffscreenRenderResult sheetRes = PerformanceProbe.RenderOffscreen(sheet.DrawFrame, 1280, 320);
        OffscreenRenderResult timelineRes = PerformanceProbe.RenderOffscreen(timeline.DrawFrame, 1280, 44);
        OffscreenRenderResult chartRes = PerformanceProbe.RenderOffscreen(chart.DrawFrame, 900, 220);

        Assert.True(fallingRes.HasNonUniformPixels && fallingRes.NonZeroAlphaPixelCount > 100);
        Assert.True(sheetRes.HasNonUniformPixels && sheetRes.NonZeroAlphaPixelCount > 100);
        Assert.True(timelineRes.HasNonUniformPixels && timelineRes.NonZeroAlphaPixelCount > 100);
        Assert.True(chartRes.HasNonUniformPixels && chartRes.NonZeroAlphaPixelCount > 100);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T1_G_02_AllFourRenderers_DenseRepertoire_P95FrameBudgetUnder16Point6Ms()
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

        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        using var sheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = false };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = false };
        timeline.SetEngine(engine);

        using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
        DateTime baseUtc = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var runs = Enumerable.Range(0, 50)
            .Select(i => new PracticeRunResult(
                $"r-{i}", denseSong.Id, denseSong.Title, baseUtc.AddMinutes(i),
                PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                70.0 + (i % 30), 2880, 2000 + i * 10, 200, 100, 50, 2, 120, new Dictionary<int, int>()))
            .ToArray();
        chart.SetRuns(runs, 99.0);

        const double budgetUs = 16_600.0;

        foreach ((int w, int h) in new[] { (1280, 720), (1920, 1080) })
        {
            RenderBenchmarkResult fallingRes = PerformanceProbe.BenchmarkRender(
                falling.DrawFrame,
                w,
                h / 2,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(fallingRes.AllFramesNonUniform);
            Assert.True(fallingRes.MinNonZeroAlphaPixelCount > 100);
            Assert.True(fallingRes.DistinctPixelHashCount >= 2);
            Assert.True(fallingRes.LatencyStats.P95Us < budgetUs, $"FallingNotesRenderer {w}x{h / 2} p95={fallingRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");

            RenderBenchmarkResult sheetRes = PerformanceProbe.BenchmarkRender(
                sheet.DrawFrame,
                w,
                h / 2,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(sheetRes.AllFramesNonUniform);
            Assert.True(sheetRes.MinNonZeroAlphaPixelCount > 100);
            Assert.True(sheetRes.DistinctPixelHashCount >= 2);
            Assert.True(sheetRes.LatencyStats.P95Us < budgetUs, $"SheetMusicRenderer {w}x{h / 2} p95={sheetRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");

            RenderBenchmarkResult timelineRes = PerformanceProbe.BenchmarkRender(
                timeline.DrawFrame,
                w,
                44,
                warmupRuns: 5,
                sampleRuns: 40,
                beforeFrame: () =>
                {
                    clock.AdvanceMs(16.0);
                    engine.Update(clock.NowTicks);
                });
            Assert.True(timelineRes.AllFramesNonUniform);
            Assert.True(timelineRes.MinNonZeroAlphaPixelCount > 100);
            Assert.True(timelineRes.DistinctPixelHashCount >= 2);
            Assert.True(timelineRes.LatencyStats.P95Us < budgetUs, $"TopTimelineRenderer {w}x44 p95={timelineRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");
        }

        RenderBenchmarkResult chartRes = PerformanceProbe.BenchmarkRender(
            chart.DrawFrame,
            1200,
            260,
            warmupRuns: 5,
            sampleRuns: 40);
        Assert.True(chartRes.AllFramesNonUniform);
        Assert.True(chartRes.MinNonZeroAlphaPixelCount > 100);
        Assert.True(chartRes.LatencyStats.P95Us < budgetUs, $"AccuracyChartRenderer p95={chartRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");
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

    [Fact]
    public void T1_G_05_InProcessLoadedPiece_MemoryFootprintAndIdleConvergence_Under200Mb()
    {
        using var harness = new E2EAppHarness("t1_g_05");
        harness.ImportSample("simple_two_hands.mid");
        harness.ImportFixture("dense_repertoire.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(120, 24, 2));

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);

        harness.StepAndPump(50.0);
        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, 1280, 320);
        using SKBitmap fallingFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1280, 360);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame));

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

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_G_06_PublishedApp_StartupReadiness_IdleCpu_AndMemoryTarget()
    {
        string zipPath = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        Assert.True(File.Exists(zipPath), $"Expected published archive at '{zipPath}'.");

        using var sandbox = new IsolatedTempDir("t1_g_06_proc");
        string appDir = sandbox.GetPath("app");
        string dataDir = sandbox.GetPath("data");
        string exePath = PackagingProbe.ExtractExeFromZip(zipPath, appDir);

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
                settleMs: 2500,
                cpuSampleMs: 3000);
            Assert.True(run.CleanClose, $"Published app did not close cleanly on run {i + 1}.");
            Assert.Equal(0, run.ExitCode);
            Assert.True(run.SettledCpuPercentOfOneCore < 5.0, $"Idle CPU too high: {run.SettledCpuPercentOfOneCore:F2}% of 1 core.");
            Assert.True(run.SettledCpuPercentSystem < 1.5, $"System idle CPU too high: {run.SettledCpuPercentSystem:F2}%.");
            const long maxProcBytes = 350L * 1024 * 1024;
            Assert.True(
                run.WorkingSetBytes < maxProcBytes,
                $"WorkingSet64 {run.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 350 MB.");

            warmStartupMs[i] = run.StartupMs;
        }

        Array.Sort(warmStartupMs);
        double medianStartupMs = warmStartupMs[1];
        Assert.True(medianStartupMs < 3500.0, $"Warm startup median {medianStartupMs:F1} ms exceeded 3500 ms WinUI 3 target.");
    }
}
