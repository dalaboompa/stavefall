using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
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

namespace HandsFree.E2E.Tests.Tier4;

[Collection("MemoryAndPackagingSerial")]
public sealed class Workflow_EndToEndPerformanceSessionTests
{
    [AvaloniaFact]
    public async Task T4_08_FullUserSession_ImportDensePiece_PlayWaitLoopSplitView_PersistHistory_RestartAndIdle()
    {
        using var harness1 = new E2EAppHarness("t4_08");
        string dropPath = harness1.TempDir.WriteBytes(
            Path.Combine("drop", "dense_session.mid"),
            MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 24, notesPerBar: 16, tracks: 2));

        MainWindow window = harness1.CreateWindow();
        try
        {
            // 1. Drag-and-drop dense synthetic multi-movement MIDI into LibraryWorkspace
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
            await HeadlessUiProbe.DropFilesAsync(window, libraryView, dropPath);
            Assert.Single(harness1.ViewModel.Library.Songs);

            // 2. Practice in SplitView & upgrade quantization grid 1/16 -> 1/32
            harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness1.ViewModel.Practice.SelectedViewMode =
                harness1.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
            harness1.ViewModel.Practice.SelectedQuantization =
                harness1.ViewModel.Practice.AvailableQuantizations.First(q => q.Grid == QuantizationGrid.ThirtySecond);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            QuantizedScore? score = harness1.ViewModel.Practice.CurrentQuantizedScore;
            Assert.NotNull(score);
            Assert.Equal(QuantizationGrid.ThirtySecond, score!.Grid);
            Assert.Equal(24, score.Measures.Count);

            // 3. Configure Metronome + CountIn + SectionLoop (Bars 1..2) + SpeedTrainer
            harness1.ViewModel.Practice.MetronomeEnabled = true;
            harness1.ViewModel.Practice.CountInEnabled = true;
            harness1.ViewModel.Practice.SpeedTrainerStartTempo = 80m;
            harness1.ViewModel.Practice.SpeedTrainerThreshold = 85m;
            harness1.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness1.ViewModel.Practice.LoopStartBar = 1m;
            harness1.ViewModel.Practice.LoopEndBar = 2m;
            harness1.ViewModel.Practice.ApplyLoopCommand.Execute(null);

            SongModel song = Assert.IsType<SongModel>(harness1.Engine.CurrentSong);
            double loopEndMs = harness1.Engine.Loop.EndTimeMs;
            List<SongNote> loopNotes = song.Notes
                .Where(n => n.StartTimeMs < loopEndMs - 0.1)
                .OrderBy(n => n.StartTimeMs)
                .ToList();

            int metronomeBeatCount = 0;
            harness1.Engine.MetronomeBeat += _ => metronomeBeatCount++;

            harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            Assert.Equal(PracticeState.CountingIn, harness1.Engine.Snapshot.State);

            for (int i = 0; i < 120 && harness1.Engine.Snapshot.State == PracticeState.CountingIn; i++)
            {
                harness1.StepAndPump(40.0);
            }
            Assert.Equal(PracticeState.Playing, harness1.Engine.Snapshot.State);
            Assert.True(metronomeBeatCount >= 4);
            Assert.Contains(harness1.MockOutput.NoteOns, n => n.Channel == 9);

            // Play loop pass cleanly via MockMidiInput -> SpeedTrainer increments tempo 80 -> 85%
            double tempoScale = harness1.Engine.TempoPercent / 100.0;
            double curSongMs = harness1.Engine.Snapshot.CurrentSongMs;
            foreach (SongNote note in loopNotes)
            {
                if (note.StartTimeMs > curSongMs)
                {
                    harness1.StepAndPump((note.StartTimeMs - curSongMs) / tempoScale);
                    curSongMs = harness1.Engine.Snapshot.CurrentSongMs;
                }

                harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 95, MidiEventKind.NoteOn));
                harness1.StepAndPump();
                harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x80, (byte)note.NoteNumber, 0, MidiEventKind.NoteOff));
                harness1.StepAndPump();
            }

            harness1.StepAndPump((Math.Max(0.0, loopEndMs - harness1.Engine.Snapshot.CurrentSongMs) + 25.0) / tempoScale);
            Assert.Equal(85, harness1.Engine.TempoPercent);
            Assert.Equal(1, harness1.ViewModel.Practice.SpeedTrainerCleanPassCount);

            // 4. Briefly test Wait mode on loop bar 1, then clear loop and complete final bar -> PostRunSummaryOverlay
            harness1.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
            for (int i = 0; i < 50 && harness1.Engine.Snapshot.State != PracticeState.WaitingForChord; i++)
            {
                harness1.StepAndPump(30.0);
            }

            harness1.ViewModel.Practice.ClearLoopCommand.Execute(null);
            harness1.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            double tailStartMs = Math.Max(0.0, song.DurationMs - 1200.0);
            harness1.ViewModel.Practice.SeekToMs(tailStartMs);
            harness1.StepAndPump(1500.0);

            Assert.Equal(PracticeState.Completed, harness1.Engine.Snapshot.State);
            Assert.True(harness1.ViewModel.IsPostRunSummaryOpen);

            // 5. Navigate via PostRunSummary to ProgressWorkspace & verify AccuracyChartControl Light/Dark
            harness1.ViewModel.PostRunSummary.ViewProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            var chart = progressView.FindControl<AccuracyChartControl>("AccuracyChart")!;
            Rect chartRect = HeadlessUiProbe.GetControlRectInWindow(chart, window);

            harness1.ViewModel.SelectedTheme = "Light";
            using (WriteableBitmap lightChart = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightChart, chartRect));
            }

            harness1.ViewModel.SelectedTheme = "Dark";
            using (WriteableBitmap darkChart = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkChart, chartRect));
            }
        }
        finally
        {
            window.Close();
        }

        // 6. Restart & verify persistence, idle convergence, and < 200 MB managed footprint
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        Assert.Single(harness2.ViewModel.Library.Songs);
        Assert.Equal(PracticeViewMode.SplitView, harness2.ViewModel.Practice.SelectedViewMode.Mode);
        Assert.Equal(QuantizationGrid.ThirtySecond, harness2.ViewModel.Practice.SelectedQuantization.Grid);
        harness2.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.True(harness2.ViewModel.Progress.ChronologicalRuns.Count >= 2);
        Assert.False(harness2.ViewModel.ShouldContinueRendering());

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long heapBytes = GC.GetTotalMemory(forceFullCollection: true);
        Assert.True(heapBytes < 200L * 1024 * 1024, $"Managed heap exceeded 200 MB: {heapBytes / (1024.0 * 1024.0):F2} MB.");
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T4_09_PublishedApp_RealProcess_StartupIdleCpuAndMemory_Lifecycle()
    {
        string zipPath = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "HandsFree-win-x64.zip");
        Assert.True(File.Exists(zipPath), $"Expected published archive at '{zipPath}'.");

        const long maxProcBytes = 200L * 1024 * 1024;

        // Cold-extract first launch (no warmup): exercises initial single-file launch in a fresh directory.
        using var coldSandbox = new IsolatedTempDir("t4_09_cold");
        string coldAppDir = coldSandbox.GetPath("app");
        string coldDataDir = coldSandbox.GetPath("data");
        string coldExePath = PackagingProbe.ExtractExeFromZip(zipPath, coldAppDir);

        ProcessRunMetrics coldRun = PerformanceProbe.LaunchAndMeasurePublishedApp(
            coldExePath,
            coldDataDir,
            settleMs: 3000,
            cpuSampleMs: 5000);

        Assert.True(coldRun.CleanClose, $"Cold-extract run did not close cleanly via CloseMainWindow() ({coldRun.CloseDiagnostic}).");
        Assert.Equal(0, coldRun.ExitCode);
        Assert.True(coldRun.StartupMs < 2000.0, $"Cold-extract startup {coldRun.StartupMs:F1} ms exceeded 2000 ms target.");
        Assert.True(
            coldRun.SettledCpuPercentOfOneCore < 5.0,
            $"Cold-extract settled idle CPU={coldRun.SettledCpuPercentOfOneCore:F2}% of 1 core (>= 5%).");
        Assert.True(
            coldRun.SettledCpuPercentSystem < 1.0,
            $"Cold-extract settled system idle CPU={coldRun.SettledCpuPercentSystem:F2}% (>= 1%).");
        Assert.True(
            coldRun.PrivateMemoryBytes < maxProcBytes,
            $"Cold-extract PrivateMemorySize64={coldRun.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");
        Assert.True(
            coldRun.WorkingSetBytes < maxProcBytes,
            $"Cold-extract WorkingSet64={coldRun.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");

        // Second extraction + restart lifecycle reusing the cold-launch data directory.
        using var restartSandbox = new IsolatedTempDir("t4_09_restart");
        string restartAppDir = restartSandbox.GetPath("app");
        string restartExePath = PackagingProbe.ExtractExeFromZip(zipPath, restartAppDir);

        ProcessRunMetrics restartRun = PerformanceProbe.LaunchAndMeasurePublishedApp(
            restartExePath,
            coldDataDir,
            settleMs: 3000,
            cpuSampleMs: 5000);

        Assert.True(restartRun.CleanClose, $"Restart run did not close cleanly via CloseMainWindow() ({restartRun.CloseDiagnostic}).");
        Assert.Equal(0, restartRun.ExitCode);
        Assert.True(restartRun.StartupMs < 2000.0, $"Restart startup {restartRun.StartupMs:F1} ms exceeded 2000 ms target.");
        Assert.True(
            restartRun.SettledCpuPercentOfOneCore < 5.0,
            $"Restart settled idle CPU={restartRun.SettledCpuPercentOfOneCore:F2}% of 1 core (>= 5%).");
        Assert.True(
            restartRun.SettledCpuPercentSystem < 1.0,
            $"Restart settled system idle CPU={restartRun.SettledCpuPercentSystem:F2}% (>= 1%).");
        Assert.True(
            restartRun.PrivateMemoryBytes < maxProcBytes,
            $"Restart PrivateMemorySize64={restartRun.PrivateMemoryBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");
        Assert.True(
            restartRun.WorkingSetBytes < maxProcBytes,
            $"Restart WorkingSet64={restartRun.WorkingSetBytes / (1024.0 * 1024.0):F2} MB >= 200 MB.");
    }
}
