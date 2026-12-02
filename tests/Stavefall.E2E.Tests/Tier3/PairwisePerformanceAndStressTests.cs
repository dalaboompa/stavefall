using System.Reflection.PortableExecutable;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

[Collection("MemoryAndPackagingSerial")]
public sealed class PairwisePerformanceAndStressTests
{
    [AvaloniaFact]
    public void T3_23_DenseSplitView_PlayAlongAndWait_Metronome_Loop_SpeedTrainer_ZeroStepAlloc()
    {
        using var harness = new E2EAppHarness("t3_23");
        byte[] denseBytes = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 60, notesPerBar: 24, tracks: 2);
        harness.ImportFixture("dense_t3_23.mid", denseBytes);

        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.MetronomeEnabled = true;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);

            harness.ViewModel.Practice.SpeedTrainerStartTempo = 85m;
            harness.ViewModel.Practice.SpeedTrainerThreshold = 70m;
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.LoopStartBar = 1m;
            harness.ViewModel.Practice.LoopEndBar = 2m;
            harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);
            Rect fallingRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);

            using WriteableBitmap initialFrame = HeadlessUiProbe.CaptureFrame(window);

            SongModel song = Assert.IsType<SongModel>(harness.Engine.CurrentSong);
            double loopEndMs = harness.Engine.Loop.EndTimeMs;
            List<SongNote> loopNotes = song.Notes
                .Where(n => n.StartTimeMs < loopEndMs - 0.1)
                .OrderBy(n => n.StartTimeMs)
                .ToList();
            Assert.NotEmpty(loopNotes);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Inject 1 intentional wrong note + chord hits across Bar 1..2
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 22, 90, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);

            // Warm up PlayAlong StepFrame path, then verify 0L steady-state allocations
            double tempoScale = harness.Engine.TempoPercent / 100.0;
            long alloc = PerformanceProbe.MeasureSteadyStateAllocations(
                warmup: () =>
                {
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
            Assert.Equal(0L, alloc);

            // Play remaining notes in loop pass -> SpeedTrainer increments tempo from 85% to 90%
            double curSongMs = harness.Engine.Snapshot.CurrentSongMs;
            foreach (SongNote note in loopNotes)
            {
                if (note.StartTimeMs > curSongMs)
                {
                    harness.StepAndPump((note.StartTimeMs - curSongMs) / tempoScale);
                    curSongMs = harness.Engine.Snapshot.CurrentSongMs;
                }

                harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 95, MidiEventKind.NoteOn));
                harness.StepAndPump();
                harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, (byte)note.NoteNumber, 0, MidiEventKind.NoteOff));
                harness.StepAndPump();
            }

            // Release the intentional wrong note (pitch 22) as well so no keys remain stuck
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 22, 0, MidiEventKind.NoteOff));
            harness.StepAndPump();

            double toLoopEnd = Math.Max(0.0, loopEndMs - harness.Engine.Snapshot.CurrentSongMs) + 20.0;
            harness.StepAndPump(toLoopEnd / tempoScale);
            Assert.True(harness.Engine.TempoPercent >= 90);
            Assert.True(harness.ViewModel.Practice.SpeedTrainerCleanPassCount >= 1);

            using (WriteableBitmap activeFrame = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.CountDifferingPixels(initialFrame, activeFrame, sheetRect) > 10);
                Assert.True(HeadlessUiProbe.CountDifferingPixels(initialFrame, activeFrame, fallingRect) > 10);
            }

            // Switch into Wait mode, seek deterministically to loop start, advance to first note, and verify zero-alloc StepFrame
            harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
            harness.ViewModel.Practice.SeekToMs(harness.Engine.Loop.StartTimeMs);
            for (int step = 0; step < 50 && harness.Engine.Snapshot.State != PracticeState.WaitingForChord; step++)
            {
                harness.StepAndPump(20.0);
            }

            Assert.Equal(PracticeState.WaitingForChord, harness.Engine.Snapshot.State);

            long waitStepAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
                warmup: () =>
                {
                    harness.Clock.AdvanceMs(5.0);
                    harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                },
                measuredIteration: () =>
                {
                    for (int i = 0; i < 10; i++)
                    {
                        harness.Clock.AdvanceMs(5.0);
                        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
                    }
                });
            Assert.Equal(0L, waitStepAlloc);

            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.StepAndPump(500.0);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T3_24_DenseSplitView_ActivePlayWithWrongNoteMarkers_P95FrameBudgetUnder16Point6Ms()
    {
        byte[] denseBytes = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 120, notesPerBar: 24, tracks: 2);
        using var stream = new MemoryStream(denseBytes, writable: false);
        SongModel song = Assert.IsType<SongModel>(new MidiFileImporter().Import(stream, "Dense SplitView Budget").Song);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetMetronomeEnabled(true);
        engine.SetLoopBars(1, 16);
        engine.Play();

        clock.AdvanceMs(300.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 22, 95, MidiEventKind.NoteOn)); // wrong note marker
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 95, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        const double budgetUs = 16_600.0;

        RenderBenchmarkResult fallingRes = await PerformanceProbe.BenchmarkControlRenderAsync(
            falling,
            1280,
            360,
            warmupRuns: 5,
            sampleRuns: 50,
            beforeFrame: () =>
            {
                clock.AdvanceMs(16.0);
                engine.Update(clock.NowTicks);
            });
        Assert.True(fallingRes.AllFramesNonUniform, "SplitView FallingNotes produced uniform frames.");
        Assert.True(fallingRes.MinNonZeroAlphaPixelCount > 100, $"SplitView FallingNotes non-zero alpha count too low: {fallingRes.MinNonZeroAlphaPixelCount}.");
        Assert.True(fallingRes.DistinctPixelHashCount >= 2, "SplitView FallingNotes pixel hash did not progress across clock advances.");
        Assert.True(fallingRes.LatencyStats.P95Us < budgetUs, $"SplitView FallingNotes p95={fallingRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");

        RenderBenchmarkResult sheetRes = await PerformanceProbe.BenchmarkControlRenderAsync(
            sheet,
            1280,
            300,
            warmupRuns: 5,
            sampleRuns: 50,
            beforeFrame: () =>
            {
                clock.AdvanceMs(16.0);
                engine.Update(clock.NowTicks);
            });
        Assert.True(sheetRes.AllFramesNonUniform, "SplitView SheetMusic produced uniform frames.");
        Assert.True(sheetRes.MinNonZeroAlphaPixelCount > 100, $"SplitView SheetMusic non-zero alpha count too low: {sheetRes.MinNonZeroAlphaPixelCount}.");
        Assert.True(sheetRes.DistinctPixelHashCount >= 2, "SplitView SheetMusic pixel hash did not progress across clock advances.");
        Assert.True(sheetRes.LatencyStats.P95Us < budgetUs, $"SplitView SheetMusic p95={sheetRes.LatencyStats.P95Us:F0}us exceeded {budgetUs}us.");
    }

    [AvaloniaFact]
    public void T3_25_AccuracyChart_200RunsStress_LightDarkThemeSwitch10x_BoundedMemoryAndNoClipping()
    {
        using var harness = new E2EAppHarness("t3_25");
        DateTime baseUtc = new(2026, 11, 25, 8, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 200; i++)
        {
            string songId = $"song-{i % 4}";
            string title = $"Etude #{(i % 4) + 1}";
            var run = new PracticeRunResult(
                Id: $"stress-{i:D3}",
                SongId: songId,
                SongTitle: title,
                CompletedUtc: baseUtc.AddMinutes(i * 3),
                Mode: (i % 2 == 0) ? PracticeMode.PlayAlong : PracticeMode.Wait,
                Hand: PracticeHand.Both,
                IsLoop: i % 5 == 0,
                LoopStartBar: i % 5 == 0 ? 1 : null,
                LoopEndBar: i % 5 == 0 ? 4 : null,
                TempoPercent: 80 + (i % 6) * 5,
                AccuracyPercent: 65.0 + (i % 36),
                TotalExpectedNotes: 120,
                PerfectCount: 80 + (i % 30),
                GoodCount: 10,
                OkCount: 5,
                MissCount: 2,
                WrongNoteCount: i % 4,
                MaxCombo: 40 + (i % 50),
                BarMistakeCounts: new Dictionary<int, int> { [1] = i % 3 });
            bool recorded = false;
            for (int attempt = 0; attempt < 10 && !recorded; attempt++)
            {
                if (attempt > 0)
                {
                    Thread.Sleep(5);
                }

                harness.RunHistoryStore.RecordRun(run);
                if (harness.RunHistoryStore.GetAll().Count >= i + 1)
                {
                    recorded = true;
                }
            }

            Assert.True(recorded, $"Failed to persist run {i} after retries.");
        }

        harness.ViewModel.Progress.Refresh();
        Assert.Equal("200", harness.ViewModel.Progress.TotalRunsText);

        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            var chart = progressView.FindControl<AccuracyChartControl>("AccuracyChart")!;
            Rect chartRect = HeadlessUiProbe.GetControlRectInWindow(chart, window);

            harness.ViewModel.SelectedTheme = "Light";
            using WriteableBitmap lightFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightFrame, chartRect));

            harness.ViewModel.SelectedTheme = "Dark";
            using WriteableBitmap darkFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkFrame, chartRect));
            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame, chartRect) > 100);

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "ProgressWorkspace",
                ["ProgressSongFilterComboBox", "ProgressRefreshButton", "AccuracyChart", "ProgressHistoryListBox"],
                1280,
                720);

            // Warmup filter & chart rendering before measuring heap delta
            harness.ViewModel.Progress.SelectSong("song-1");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("song-1", harness.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("50", harness.ViewModel.Progress.TotalRunsText);
            using (var w1 = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.Equal(1280, w1.PixelSize.Width);
            }

            harness.ViewModel.Progress.SelectSong(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(harness.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("200", harness.ViewModel.Progress.TotalRunsText);
            using (var w2 = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.Equal(1280, w2.PixelSize.Width);
            }

            long offscreenChartDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    chart.IsDarkTheme = (i % 2) == 1;
                    harness.ViewModel.Progress.SelectSong(i % 2 == 0 ? "song-1" : null);
                    OffscreenRenderResult chartFrame = PerformanceProbe
                        .RenderControlOffscreenAsync(chart, 1200, 220)
                        .GetAwaiter()
                        .GetResult();
                    Assert.True(chartFrame.HasNonUniformPixels);
                }
            });
            Assert.True(
                offscreenChartDelta < 1L * 1024 * 1024,
                $"Expected zero leak in AccuracyChartControl + ProgressViewModel across 200-run stress (< 1 MB), got {offscreenChartDelta} bytes.");

            long heapDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    chart.IsDarkTheme = (i % 2) == 1;
                    harness.ViewModel.Progress.SelectSong(i % 2 == 0 ? "song-1" : null);
                    Dispatcher.UIThread.RunJobs();
                    using var f = HeadlessUiProbe.CaptureFrame(window);
                    Assert.Equal(1280, f.PixelSize.Width);
                }

                Dispatcher.UIThread.RunJobs();
            });

            Assert.True(
                heapDelta < 8L * 1024 * 1024,
                $"Expected bounded heap growth across 200-run chart stress & 10x filter/frame captures (< 8 MB), got {heapDelta} bytes.");
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    [Trait("Category", "PublishedArtifacts")]
    public void T3_26_WinX64AndWinArm64_ProjectAssetsAndDistBundle_CrossParity()
    {
        string appAssetsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "obj", "project.assets.json");
        string coreAssetsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.Core", "obj", "project.assets.json");
        string midiAssetsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.Midi", "obj", "project.assets.json");

        IReadOnlyList<ProjectAssetPackage> corePkgs = PackagingProbe.GetProjectAssetsPackages(coreAssetsPath);
        IReadOnlyList<ProjectAssetPackage> midiPkgs = PackagingProbe.GetProjectAssetsPackages(midiAssetsPath);
        IReadOnlyList<ProjectAssetPackage> appPkgs = PackagingProbe.GetProjectAssetsPackages(appAssetsPath);

        Assert.All(corePkgs, pkg => Assert.False(pkg.HasNativeAssets, $"Stavefall.Core package '{pkg.Id}' must remain native-free."));
        Assert.All(midiPkgs, pkg => Assert.False(pkg.HasNativeAssets, $"Stavefall.Midi package '{pkg.Id}' must remain native-free."));

        foreach (ProjectAssetPackage pkg in appPkgs.Where(p => p.HasNativeAssets))
        {
            if (pkg.NativeRids.Any(r => string.Equals(r, "win-x64", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.Contains("win-arm64", pkg.NativeRids, StringComparer.OrdinalIgnoreCase);
            }
        }

        string x64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-arm64.zip");
        PublishedArchiveInspection x64 = PackagingProbe.InspectPublishedArchive(x64Zip);
        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);

        Assert.Equal(1, x64.ZipFileEntryCount);
        Assert.Empty(x64.LooseUnexpectedEntries);
        Assert.Empty(x64.BenchmarkPackagesInDeps);
        Assert.Equal(1, arm64.ZipFileEntryCount);
        Assert.Empty(arm64.LooseUnexpectedEntries);
        Assert.Empty(arm64.BenchmarkPackagesInDeps);
        Assert.Equal(x64.BundleFileCount, arm64.BundleFileCount);
        Assert.Equal(x64.DryWetMidiPackagesInDeps, arm64.DryWetMidiPackagesInDeps);
        Assert.Equal(Machine.Amd64, x64.HostMachine);
        Assert.Equal(Machine.Arm64, arm64.HostMachine);
        Assert.Equal(x64.NativeBinaries.Count, arm64.NativeBinaries.Count);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T3_27_WinX64AndWinArm64_ReadyToRunCrossParityTarget()
    {
        string x64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-arm64.zip");

        PublishedArchiveInspection x64 = PackagingProbe.InspectPublishedArchive(x64Zip);
        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);

        Assert.True(x64.ExeSizeBytes < PackagingProbe.MaxSingleFileBytes);
        Assert.True(arm64.ExeSizeBytes < PackagingProbe.MaxSingleFileBytes);

        Assert.Equal(3, x64.KeyManagedAssemblies.Count);
        Assert.All(x64.KeyManagedAssemblies, asm =>
        {
            Assert.True(asm.IsReadyToRun, $"win-x64 assembly '{asm.RelativePath}' must be ReadyToRun.");
            Assert.Equal(Machine.Amd64, asm.Machine);
        });

        Assert.Equal(3, arm64.KeyManagedAssemblies.Count);
        Assert.All(arm64.KeyManagedAssemblies, asm =>
        {
            Assert.True(asm.IsReadyToRun, $"win-arm64 assembly '{asm.RelativePath}' must be ReadyToRun.");
            Assert.Equal(Machine.Arm64, asm.Machine);
        });
    }
}
