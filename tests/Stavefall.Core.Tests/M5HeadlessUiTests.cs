using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class M5HeadlessUiTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M5HeadlessUiTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m5_ui", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _settingsDir = Path.Combine(_scratchRoot, "Settings");
        _historyDir = Path.Combine(_scratchRoot, "History");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_historyDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public void PostRunSummary_OpensOnlyOnGradedCompletion_NotOnLoopWrapOrListen_AndNavigates()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            string songId = ImportTwoBarTestSongIntoLibrary(harness);
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // 1. Loop wrap must NOT open PostRunSummaryView, but DOES record history & refresh Progress
            harness.ViewModel.Practice.IsLoopEnabled = true;
            harness.ViewModel.Practice.LoopStartBar = 1m;
            harness.ViewModel.Practice.LoopEndBar = 1m;
            harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Play note 60 at 200ms (Bar 1) cleanly and advance past Bar 1 end (1000ms)
            harness.Clock.AdvanceMs(200.0);
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            harness.Clock.AdvanceMs(850.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();

            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
            Assert.Single(harness.RunHistoryStore.GetAll());

            // 2. Listen mode natural completion must NOT open PostRunSummaryView
            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.ViewModel.Practice.ClearLoopCommand.Execute(null);
            harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.Clock.AdvanceMs(2500.0);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);

            // 3. PlayAlong natural completion opens PostRunSummaryView with exact metrics & top mistake bars
            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Hit Bar 1 note (60 at 200ms), play wrong note 61 in Bar 2 (at 1100ms), miss Bar 2 note (62 at 1200ms)
            harness.Clock.AdvanceMs(200.0);
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);

            harness.Clock.AdvanceMs(900.0); // 1100ms (Bar 2)
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);

            harness.Clock.AdvanceMs(1400.0); // 2500ms -> song completed
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal(1, harness.ViewModel.PostRunSummary.PerfectCount);
            Assert.Equal(1, harness.ViewModel.PostRunSummary.MissCount);
            Assert.Equal(1, harness.ViewModel.PostRunSummary.WrongNoteCount);
            Assert.Equal(1, harness.ViewModel.PostRunSummary.MaxCombo);
            Assert.Equal("33.3%", harness.ViewModel.PostRunSummary.AccuracyText);
            Assert.True(harness.ViewModel.PostRunSummary.HasMistakeBars);
            Assert.Equal(2, harness.ViewModel.PostRunSummary.TopMistakeBars[0].BarNumber);
            Assert.Equal(2, harness.ViewModel.PostRunSummary.TopMistakeBars[0].MistakeCount);

            // Action 1: Practice Again closes summary & restarts song; complete cleanly -> 100.0% & no mistake bars
            harness.ViewModel.PostRunSummary.PracticeAgainCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.True(harness.ViewModel.IsPracticeActive);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            harness.Clock.AdvanceMs(200.0);
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            harness.Clock.AdvanceMs(1000.0); // 1200ms
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            harness.Clock.AdvanceMs(1300.0); // 2500ms -> completed cleanly
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);
            Assert.Equal(2, harness.ViewModel.PostRunSummary.MaxCombo);
            Assert.False(harness.ViewModel.PostRunSummary.HasMistakeBars);

            // Action 2: Esc dismisses summary when open
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);

            // Action 3: View Progress navigates to Progress filtered to that song
            harness.ViewModel.IsPostRunSummaryOpen = true;
            harness.ViewModel.PostRunSummary.ViewProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.True(harness.ViewModel.IsProgressActive);
            Assert.Equal(songId, harness.ViewModel.Progress.SelectedSongFilter?.SongId);

            // Action 4: Back to Library returns to Library
            harness.ViewModel.IsPostRunSummaryOpen = true;
            harness.ViewModel.PostRunSummary.BackToLibraryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.True(harness.ViewModel.IsLibraryActive);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ProgressView_PersistsAcrossRestart_FiltersSongs_AndRendersLightAndDarkFrames()
    {
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        string songAId;
        string songBId;

        using (var harness1 = CreateHarness())
        {
            string pathA = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            string pathB = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.Equal(2, harness1.ViewModel.Library.ImportFiles([pathA, pathB]));

            songAId = harness1.ViewModel.Library.Songs[0].Id;
            songBId = harness1.ViewModel.Library.Songs[1].Id;

            harness1.RunHistoryStore.RecordRun(new PracticeRunResult(
                "r1", songAId, "C Major Scale", baseUtc,
                PracticeMode.PlayAlong, PracticeHand.Right, false, 1, 4, 90,
                78.0, 10, 7, 1, 0, 2, 1, 5, new Dictionary<int, int> { [2] = 2 }));
            harness1.RunHistoryStore.RecordRun(new PracticeRunResult(
                "r2", songAId, "C Major Scale", baseUtc.AddMinutes(10),
                PracticeMode.Wait, PracticeHand.Right, true, 1, 2, 100,
                94.5, 10, 9, 1, 0, 0, 0, 10, new Dictionary<int, int>()));
            harness1.RunHistoryStore.RecordRun(new PracticeRunResult(
                "r3", songBId, "Simple Two Hands", baseUtc.AddMinutes(20),
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
                86.0, 12, 9, 2, 0, 1, 0, 8, new Dictionary<int, int> { [3] = 1 }));
        }

        // Restart into a brand-new MainViewModel pointing at the same directories
        using var harness2 = CreateHarness();
        var window = new MainWindow { DataContext = harness2.ViewModel };
        window.Show();

        try
        {
            harness2.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(harness2.ViewModel.IsProgressActive);
            Assert.Equal("3", harness2.ViewModel.Progress.TotalRunsText);
            Assert.Equal("94.5%", harness2.ViewModel.Progress.BestScoreText);
            // History list is newest-first
            Assert.Equal("r3", harness2.ViewModel.Progress.RunHistoryItems[0].Run.Id);
            Assert.Equal("r1", harness2.ViewModel.Progress.RunHistoryItems[2].Run.Id);
            // Chronological chart data is oldest-first
            Assert.Equal("r1", harness2.ViewModel.Progress.ChronologicalRuns[0].Id);
            Assert.Equal("r3", harness2.ViewModel.Progress.ChronologicalRuns[2].Id);

            // Filter by Song A
            harness2.ViewModel.Progress.SelectSong(songAId);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(songAId, harness2.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);
            Assert.Equal("94.5%", harness2.ViewModel.Progress.BestScoreText);
            Assert.Equal(2, harness2.ViewModel.Progress.RunHistoryItems.Count);

            // Refresh() with no explicit target preserves the active song filter
            harness2.ViewModel.Progress.Refresh();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(songAId, harness2.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);

            // SelectSong(null) resets back to All Songs; NavigateToProgressForSong -> NavigateToProgress behaves consistently
            harness2.ViewModel.Progress.SelectSong(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(harness2.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("All Songs", harness2.ViewModel.Progress.SelectedSongFilter?.DisplayName);
            Assert.Equal("3", harness2.ViewModel.Progress.TotalRunsText);
            Assert.Equal(3, harness2.ViewModel.Progress.RunHistoryItems.Count);

            harness2.ViewModel.NavigateToProgressForSong(songAId);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(songAId, harness2.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);

            harness2.ViewModel.NavigateToProgress();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(harness2.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("All Songs", harness2.ViewModel.Progress.SelectedSongFilter?.DisplayName);
            Assert.Equal("3", harness2.ViewModel.Progress.TotalRunsText);
            Assert.Equal(3, harness2.ViewModel.Progress.RunHistoryItems.Count);

            // Render Light & Dark 1280x720 frames and verify zero text clipping in Run History rows
            harness2.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var progressView = window.FindControl<UserControl>("ProgressWorkspace");
            Assert.NotNull(progressView);
            var historyListBox = progressView!.FindControl<ListBox>("ProgressHistoryListBox");
            Assert.NotNull(historyListBox);
            foreach (ProgressRunItemViewModel item in harness2.ViewModel.Progress.RunHistoryItems)
            {
                TextBlock? detailsBlock = historyListBox!.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .FirstOrDefault(tb => string.Equals(tb.Text, item.DetailsText, StringComparison.Ordinal));
                Assert.NotNull(detailsBlock);
                Assert.True(
                    detailsBlock!.TextLayout.WidthIncludingTrailingWhitespace <= detailsBlock.Bounds.Width + 0.5,
                    $"Progress Run History DetailsText clipped: '{detailsBlock.Text}' " +
                    $"({detailsBlock.TextLayout.WidthIncludingTrailingWhitespace:F1} > {detailsBlock.Bounds.Width:F1}).");
            }
            using WriteableBitmap? lightFrame = window.CaptureRenderedFrame();
            Assert.NotNull(lightFrame);
            Assert.True(FrameHasMultipleColors(lightFrame));

            harness2.ViewModel.SelectedTheme = "Dark";
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap? darkFrame = window.CaptureRenderedFrame();
            Assert.NotNull(darkFrame);
            Assert.True(FrameHasMultipleColors(darkFrame));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsView_AllPropertiesPersistWithoutClobbering_Propagate_AndResetToDefaults()
    {
        using (var harness1 = CreateHarness(withOutputDevices: true))
        {
            harness1.FakeInput.Devices.Add(new MidiDeviceInfo(1, "Secondary MIDI Keyboard", false));
            harness1.FakeOutput.Devices.Add(new MidiDeviceInfo(2, "Studio Synth Out", false));
            harness1.DeviceManager.RefreshDevices();

            harness1.ViewModel.NavigateToSettingsCommand.Execute(null);

            SettingsViewModel s = harness1.ViewModel.Settings;
            s.SelectedInputDevice = s.InputDeviceOptions.First(o => o.DeviceIndex == 1);
            s.SelectedOutputDevice = s.OutputDeviceOptions.First(o => o.DeviceIndex == 2);
            s.LatencyOffsetMs = 32.5m;
            s.PerfectMs = 40m;
            s.GoodMs = 95m;
            s.OkMs = 140m;
            s.RightHandColor = "#EF4444";
            s.LeftHandColor = "#0D9488";
            s.SelectedTheme = "Dark";
            s.FallSpeed = 1.75;
            s.ShowNoteNames = false;
            s.DefaultSplitPoint = 64;

            // Now toggle Practice FallSpeed/ShowNoteNames and OutputMode: NONE of the other settings may be clobbered!
            harness1.ViewModel.Practice.FallSpeed = 2.0;
            harness1.ViewModel.Practice.ShowNoteNames = true;
            harness1.ViewModel.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;

            // Verify immediate propagation into Engine & Practice & Library
            Assert.Equal(32.5, harness1.Engine.GradingWindows.LatencyOffsetMs);
            Assert.Equal(40.0, harness1.Engine.GradingWindows.PerfectMs);
            Assert.Equal(95.0, harness1.Engine.GradingWindows.GoodMs);
            Assert.Equal(140.0, harness1.Engine.GradingWindows.OkMs);
            Assert.Equal("#EF4444", harness1.ViewModel.Practice.RightHandColor);
            Assert.Equal("#0D9488", harness1.ViewModel.Practice.LeftHandColor);
            Assert.True(harness1.ViewModel.IsDarkTheme);
        }

        // Fresh restart verifies full persistence
        using var harness2 = CreateHarness(withOutputDevices: true);
        Assert.Equal(32.5, harness2.Engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(40.0, harness2.Engine.GradingWindows.PerfectMs);
        Assert.Equal(95.0, harness2.Engine.GradingWindows.GoodMs);
        Assert.Equal(140.0, harness2.Engine.GradingWindows.OkMs);
        Assert.Equal("#EF4444", harness2.ViewModel.Settings.RightHandColor);
        Assert.Equal("#0D9488", harness2.ViewModel.Settings.LeftHandColor);
        Assert.Equal("Dark", harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(2.0, harness2.ViewModel.Settings.FallSpeed);
        Assert.True(harness2.ViewModel.Settings.ShowNoteNames);
        Assert.Equal(64, harness2.ViewModel.Settings.DefaultSplitPoint);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, harness2.ViewModel.Settings.SelectedOutputMode);

        // Reset to defaults restores all settings
        var defaults = new AppSettings().Normalize();
        harness2.ViewModel.Settings.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(defaults.LatencyOffsetMs, harness2.Engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(defaults.PerfectMs, harness2.Engine.GradingWindows.PerfectMs);
        Assert.Equal(AppSettings.DefaultRightHandColor, harness2.ViewModel.Settings.RightHandColor);
        Assert.Equal(AppSettings.DefaultLeftHandColor, harness2.ViewModel.Settings.LeftHandColor);
        Assert.Equal(AppSettings.DefaultTheme, harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(defaults.FallSpeed, harness2.ViewModel.Settings.FallSpeed);
        Assert.Equal(defaults.SplitPoint, harness2.ViewModel.Settings.DefaultSplitPoint);
        Assert.Equal(MidiOutputMode.PianoMidiOut, harness2.ViewModel.SelectedOutputMode);
    }

    [AvaloniaFact]
    public void CalibrationDialog_MidiAndKeyboardTaps_ComputeOffset_RejectInsufficient_AndApply()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            ImportTwoBarTestSongIntoLibrary(harness);
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            // Opening calibration stops active playback
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.IsCalibrationOpen);
            Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);

            // Run 1: MIDI taps at 120 BPM (500ms/beat), 4 lead-in + 4 target beats, +25.0ms offset
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.None; // exercise clickPlayer fallback
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 4, targetBeats: 4, minRequiredTaps: 4);
            long startTicks = harness.Clock.NowTicks;

            for (int beat = 0; beat < 8; beat++)
            {
                long beatTicks = startTicks + harness.Clock.MillisecondsToTicks(beat * 500.0);
                harness.Clock.NowTicks = beatTicks;
                harness.ViewModel.Calibration.StepCalibration();

                if (beat >= 4)
                {
                    long tapTicks = beatTicks + harness.Clock.MillisecondsToTicks(25.0);
                    harness.Clock.NowTicks = tapTicks;
                    harness.FakeInput.Emit(new MidiInputEvent(tapTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
                    harness.ViewModel.Calibration.StepCalibration();
                }
            }

            // Advance past match window to complete
            harness.Clock.NowTicks = startTicks + harness.Clock.MillisecondsToTicks(8 * 500.0);
            harness.ViewModel.Calibration.StepCalibration();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(8, harness.ViewModel.Calibration.BeatCueCount);
            Assert.True(harness.ClickPlayer.PlayCount >= 8);
            Assert.True(harness.ViewModel.Calibration.IsResultSuccess);
            Assert.True(harness.ViewModel.Calibration.CanSave);
            Assert.Equal(25.0, harness.ViewModel.Calibration.ResultOffsetMs);

            harness.ViewModel.Calibration.SaveAndApplyCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(harness.ViewModel.IsCalibrationOpen);
            Assert.Equal(25.0, harness.SettingsStore.Load().LatencyOffsetMs);
            Assert.Equal(25.0, harness.Engine.GradingWindows.LatencyOffsetMs);
            // InputQueue must be cleared on close so calibration MIDI taps don't leak into PracticeEngine
            Assert.True(harness.DeviceManager.InputQueue.IsEmpty);

            // Run 2: Keyboard Space taps with insufficient count (<4) fails gracefully
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            long run2Start = harness.Clock.NowTicks;
            harness.Clock.NowTicks = run2Start + harness.Clock.MillisecondsToTicks(2 * 500.0 + 10.0);
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            harness.Clock.NowTicks = run2Start + harness.Clock.MillisecondsToTicks(7 * 500.0);
            harness.ViewModel.Calibration.StepCalibration();
            Dispatcher.UIThread.RunJobs();

            Assert.True(harness.ViewModel.Calibration.IsCompleted);
            Assert.False(harness.ViewModel.Calibration.IsResultSuccess);
            Assert.False(harness.ViewModel.Calibration.CanSave);
            Assert.Contains("Not enough taps", harness.ViewModel.Calibration.ResultDetailsText);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SpeedTrainerUi_AutoEnablesLoop_StepsTempo_AndRefreshesLibraryStatsLive()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        ImportTwoBarTestSongIntoLibrary(harness);

        LibrarySongItemViewModel libraryItem = harness.ViewModel.Library.Songs[0];
        Assert.Equal("—", libraryItem.BestScoreText);
        Assert.Equal("Not practiced yet", libraryItem.LastPracticedText);

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.False(harness.ViewModel.Practice.IsLoopEnabled);

        harness.ViewModel.Practice.SpeedTrainerStartTempo = 50m;
        harness.ViewModel.Practice.SpeedTrainerThreshold = 90m;
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;

        // Auto-enables loop and sets tempo to 50%
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.Equal(50, harness.ViewModel.Practice.TempoPercent);
        Assert.Equal("50%", harness.ViewModel.Practice.TempoText);

        // Configure Bar 1..1 loop for fast pass
        harness.ViewModel.Practice.LoopStartBar = 1m;
        harness.ViewModel.Practice.LoopEndBar = 1m;
        harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Note 60 is at 200ms song time -> at 50% tempo, 400ms real time
        harness.Clock.AdvanceMs(400.0);
        harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);

        // Loop end is 1000ms song time -> at 50% tempo, 2000ms total real time
        harness.Clock.AdvanceMs(1700.0);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);

        Assert.Equal(55, harness.ViewModel.Practice.TempoPercent);
        Assert.Equal("55%", harness.ViewModel.Practice.TempoText);
        Assert.Equal(1, harness.ViewModel.Practice.SpeedTrainerCleanPassCount);
        Assert.Contains("Clean: 1", harness.ViewModel.Practice.SpeedTrainerStatusText);

        // Library row updated live immediately after the graded loop pass
        Assert.Equal("100.0%", libraryItem.BestScoreText);
        Assert.NotEqual("Not practiced yet", libraryItem.LastPracticedText);
    }

    [AvaloniaTheory]
    [InlineData(1280, 720, "Light")]
    [InlineData(1280, 720, "Dark")]
    [InlineData(1024, 640, "Light")]
    [InlineData(1024, 640, "Dark")]
    public void AllWorkspacesAndOverlays_RenderCleanly_WithZeroOverlapAndZeroClipping(
        double width,
        double height,
        string theme)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        harness.FakeInput.Devices.Clear();
        harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10 Digital Piano USB MIDI Interface", true));
        harness.FakeInput.NextOpenPortBusy = true;
        harness.DeviceManager.RefreshDevices();
        harness.DeviceManager.SetOutputMode(MidiOutputMode.GsWavetableSynth);

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.SelectedTheme = theme;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 1. Header bar checks (all 4 nav buttons + device/output/theme/help controls)
            string[] headerControlNames =
            [
                "NavLibraryButton",
                "NavPracticeButton",
                "NavProgressButton",
                "NavSettingsButton",
                "InputDeviceComboBox",
                "InputBadgeBorder",
                "RetryMidiButton",
                "OutputModeComboBox",
                "OutputWarningBorder",
                "PcPianoToggleButton",
                "ThemeComboBox",
                "HelpButton"
            ];

            var rects = new List<(string Name, Rect Bounds)>();
            foreach (string name in headerControlNames)
            {
                Control? control = window.FindControl<Control>(name);
                Assert.NotNull(control);
                if (!control!.IsVisible)
                {
                    continue;
                }

                Point? origin = control.TranslatePoint(new Point(0, 0), window);
                Assert.NotNull(origin);
                var rect = new Rect(origin!.Value, control.Bounds.Size);
                Assert.True(rect.Width > 0 && rect.Height > 0, $"{name} had zero bounds at {width}x{height}.");
                Assert.True(rect.Left >= -0.5 && rect.Right <= width + 0.5,
                    $"{name} clipped outside [0, {width}]: {rect}.");
                rects.Add((name, rect));
            }

            for (int i = 0; i < rects.Count; i++)
            {
                for (int j = i + 1; j < rects.Count; j++)
                {
                    Rect overlap = rects[i].Bounds.Intersect(rects[j].Bounds);
                    Assert.False(overlap.Width > 0.5 && overlap.Height > 0.5,
                        $"Header controls {rects[i].Name} and {rects[j].Name} overlapped by {overlap} at {width}x{height}.");
                }
            }

            // Verify M4 Polish #1: OutputModeComboBox width >= 168 so "GsWavetableSynth" never clips
            var outputCombo = window.FindControl<ComboBox>("OutputModeComboBox");
            Assert.NotNull(outputCombo);
            Assert.True(outputCombo!.Bounds.Width >= 168.0);

            // Verify M4 Polish #2: ShortcutsHelpOverlay PC piano col 0 does not wrap onto 2 lines
            harness.ViewModel.IsHelpOverlayOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay");
            var pcGrid = helpOverlay!.FindControl<Grid>("PcPianoShortcutsGrid");
            Assert.NotNull(pcGrid);
            foreach (TextBlock keyBlock in pcGrid!.GetVisualDescendants().OfType<TextBlock>().Where(tb => Grid.GetColumn(tb) == 0))
            {
                Assert.True(keyBlock.TextLayout.WidthIncludingTrailingWhitespace <= keyBlock.Bounds.Width + 1.0,
                    $"Key column '{keyBlock.Text}' overflowed ({keyBlock.TextLayout.WidthIncludingTrailingWhitespace:F1} > {keyBlock.Bounds.Width:F1}).");
            }
            harness.ViewModel.IsHelpOverlayOpen = false;

            // Verify M4 Polish #3: LibraryViewModel resets IsBannerWarning = false on missing-file errors
            string sampleA = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            string sampleB = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.Equal(2, harness.ViewModel.Library.ImportFiles([sampleA, sampleB]));
            LibrarySongItemViewModel firstItem = harness.ViewModel.Library.Songs[0];
            LibrarySongItemViewModel secondItem = harness.ViewModel.Library.Songs[1];
            File.Delete(harness.LibraryService.GetSongFilePath(firstItem.Entry));

            harness.ViewModel.Library.SelectedSong = secondItem;
            harness.ViewModel.Library.IsBannerWarning = true;
            harness.ViewModel.Library.SelectedSong = firstItem;
            Assert.True(harness.ViewModel.Library.IsBannerError);
            Assert.False(harness.ViewModel.Library.IsBannerWarning);

            harness.ViewModel.Library.IsBannerWarning = true;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Assert.True(harness.ViewModel.Library.IsBannerError);
            Assert.False(harness.ViewModel.Library.IsBannerWarning);

            // Capture and verify Practice (with Speed Trainer), Progress, Settings, Calibration, and PostRunSummary frames & bounds
            harness.ViewModel.Library.SelectedSong = secondItem;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertControlBoundsFitWindow(window, "PracticeWorkspace",
                ["PlayPauseButton", "SpeedTrainerCheckBox", "SpeedTrainerStartInput", "SpeedTrainerThresholdInput", "SpeedTrainerStatusTextBlock"],
                width, height);
            using (WriteableBitmap? practiceBmp = window.CaptureRenderedFrame())
            {
                Assert.NotNull(practiceBmp);
                Assert.True(FrameHasMultipleColors(practiceBmp));
            }

            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertControlBoundsFitWindow(window, "ProgressWorkspace",
                ["ProgressSongFilterComboBox", "ProgressRefreshButton", "ProgressTotalRunsTextBlock", "ProgressBestScoreTextBlock", "AccuracyChart"],
                width, height);
            using (WriteableBitmap? progressBmp = window.CaptureRenderedFrame())
            {
                Assert.NotNull(progressBmp);
                Assert.True(FrameHasMultipleColors(progressBmp));
            }

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            harness.ViewModel.Settings.LatencyOffsetMs = -500.0m;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertControlBoundsFitWindow(window, "SettingsWorkspace",
                ["ResetDefaultsButton", "SettingsInputDeviceComboBox", "SettingsOutputModeComboBox", "SettingsOutputDeviceComboBox", "LatencyOffsetInput", "ResetLatencyButton", "LaunchCalibrationButton", "PerfectMsInput", "GoodMsInput", "OkMsInput", "SettingsThemeComboBox", "RightHandColorTextBox", "LeftHandColorTextBox"],
                width, height);
            var settingsWs = window.FindControl<UserControl>("SettingsWorkspace");
            var latencyInput = settingsWs!.FindControl<NumericUpDown>("LatencyOffsetInput");
            Assert.NotNull(latencyInput);
            Assert.True(latencyInput!.Bounds.Width >= 136.0,
                $"LatencyOffsetInput width {latencyInput.Bounds.Width:F1} too narrow for -500.0.");
            TextBox? latencyTextBox = latencyInput.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            Assert.NotNull(latencyTextBox);
            var latencyPresenter = latencyTextBox!.GetVisualDescendants()
                .OfType<Avalonia.Controls.Presenters.TextPresenter>()
                .FirstOrDefault();
            Assert.NotNull(latencyPresenter);
            Assert.True(
                latencyPresenter!.TextLayout.WidthIncludingTrailingWhitespace <= latencyPresenter.Bounds.Width + 0.5,
                $"LatencyOffsetInput clipped '-500.0' at {width}x{height} ({theme}): " +
                $"{latencyPresenter.TextLayout.WidthIncludingTrailingWhitespace:F1} > {latencyPresenter.Bounds.Width:F1}.");
            using (WriteableBitmap? settingsBmp = window.CaptureRenderedFrame())
            {
                Assert.NotNull(settingsBmp);
                Assert.True(FrameHasMultipleColors(settingsBmp));
            }

            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertControlBoundsFitWindow(window, "CalibrationOverlay",
                ["CalibrationCard", "CancelCalibrationButton", "CalibrationBpmInput", "StartCalibrationButton", "TapBeatButton", "SaveCalibrationButton"],
                width, height);
            using (WriteableBitmap? calBmp = window.CaptureRenderedFrame())
            {
                Assert.NotNull(calBmp);
                Assert.True(FrameHasMultipleColors(calBmp));
            }
            harness.ViewModel.Calibration.CancelCommand.Execute(null);

            harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                "sum-1", "s1", "Test Song", DateTime.UtcNow,
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 2, 100,
                91.5, 10, 8, 1, 0, 1, 1, 8, new Dictionary<int, int> { [2] = 2 }));
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertControlBoundsFitWindow(window, "PostRunSummaryOverlay",
                ["PostRunSummaryCard", "SummaryDismissButton", "SummaryAccuracyTextBlock", "SummaryMaxComboTextBlock", "SummaryBackToLibraryButton", "SummaryViewProgressButton", "SummaryPracticeAgainButton"],
                width, height);
            using (WriteableBitmap? sumBmp = window.CaptureRenderedFrame())
            {
                Assert.NotNull(sumBmp);
                Assert.True(FrameHasMultipleColors(sumBmp));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void KeyboardInputRouter_SuppressesNumericUpDown_OpenComboBox_Modals_AndNonPracticeTabs()
    {
        Assert.True(KeyboardInputRouter.IsTextInputFocused(new NumericUpDown()));
        var openCombo = new ComboBox { IsDropDownOpen = true };
        Assert.True(KeyboardInputRouter.IsTextInputFocused(openCombo));
        Assert.False(KeyboardInputRouter.IsTextInputFocused(new ComboBox { IsDropDownOpen = false }));

        // Non-Practice tabs let Space/W/Z pass through unhandled, while ?/F1 toggles Help
        KeyboardRouteResult nonPracticeSpace = KeyboardInputRouter.RouteKeyDown(
            Key.Space, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: false, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.None, nonPracticeSpace.Action);
        Assert.False(nonPracticeSpace.Handled);

        KeyboardRouteResult nonPracticeHelp = KeyboardInputRouter.RouteKeyDown(
            Key.F1, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: false, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.ToggleHelpOverlay, nonPracticeHelp.Action);

        // Calibration modal: Space -> CalibrationTap, Esc -> DismissModal, W -> swallowed
        KeyboardRouteResult calTap = KeyboardInputRouter.RouteKeyDown(
            Key.Space, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: true, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.CalibrationTap, calTap.Action);
        Assert.True(calTap.Handled);

        KeyboardRouteResult calEsc = KeyboardInputRouter.RouteKeyDown(
            Key.Escape, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: true, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.DismissModal, calEsc.Action);

        KeyboardRouteResult calSwallowed = KeyboardInputRouter.RouteKeyDown(
            Key.W, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: true, isPostRunSummaryOpen: false);
        Assert.Equal(KeyboardShortcutAction.None, calSwallowed.Action);
        Assert.True(calSwallowed.Handled);

        // PostRunSummary modal: Esc -> DismissModal, W -> swallowed
        KeyboardRouteResult sumEsc = KeyboardInputRouter.RouteKeyDown(
            Key.Escape, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: true);
        Assert.Equal(KeyboardShortcutAction.DismissModal, sumEsc.Action);

        KeyboardRouteResult sumSwallowed = KeyboardInputRouter.RouteKeyDown(
            Key.W, KeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: true);
        Assert.Equal(KeyboardShortcutAction.None, sumSwallowed.Action);
        Assert.True(sumSwallowed.Handled);
    }

    [AvaloniaTheory]
    [InlineData(1280, 720, "Light")]
    [InlineData(1280, 720, "Dark")]
    [InlineData(1024, 640, "Light")]
    [InlineData(1024, 640, "Dark")]
    public void ModeComboBox_PlayAlong_HasZeroTextClipping_AtAllResolutionsAndThemes(
        double width,
        double height,
        string theme)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        ImportTwoBarTestSongIntoLibrary(harness);

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.SelectedTheme = theme;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);

            var modeCombo = practiceView!.FindControl<ComboBox>("ModeComboBox");
            Assert.NotNull(modeCombo);
            TextBlock? modeTextBlock = modeCombo!.GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Text, nameof(PracticeMode.PlayAlong), StringComparison.Ordinal));
            Assert.NotNull(modeTextBlock);
            Assert.True(modeTextBlock!.Bounds.Width > 0, "ModeComboBox TextBlock had zero width.");
            Assert.True(
                modeTextBlock.TextLayout.WidthIncludingTrailingWhitespace <= modeTextBlock.Bounds.Width + 0.01,
                $"ModeComboBox 'PlayAlong' clipped at {width}x{height} ({theme}): " +
                $"{modeTextBlock.TextLayout.WidthIncludingTrailingWhitespace:F2} > {modeTextBlock.Bounds.Width:F2}");

            // Verify PracticeView Row 1 WrapPanel items have zero overlap and zero clipping
            WrapPanel? toolbarWrapPanel = practiceView.GetVisualDescendants().OfType<WrapPanel>().FirstOrDefault();
            Assert.NotNull(toolbarWrapPanel);
            var groupRects = new List<Rect>();
            foreach (Control child in toolbarWrapPanel!.Children)
            {
                if (!child.IsVisible)
                {
                    continue;
                }

                Point? origin = child.TranslatePoint(new Point(0, 0), window);
                Assert.NotNull(origin);
                var rect = new Rect(origin!.Value, child.Bounds.Size);
                Assert.True(rect.Width > 0 && rect.Height > 0);
                Assert.True(rect.Left >= -0.5 && rect.Right <= width + 0.5 && rect.Top >= -0.5 && rect.Bottom <= height + 0.5,
                    $"Practice toolbar group clipped outside {width}x{height}: {rect}");
                groupRects.Add(rect);
            }

            for (int i = 0; i < groupRects.Count; i++)
            {
                for (int j = i + 1; j < groupRects.Count; j++)
                {
                    Rect overlap = groupRects[i].Intersect(groupRects[j]);
                    Assert.False(overlap.Width > 0.5 && overlap.Height > 0.5,
                        $"Practice toolbar groups overlapped by {overlap} at {width}x{height}.");
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsView_TwoWayNumericUpDownClamping_SyncsOkMsAndGoodMsBackToUiControls()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);

            var perfectNud = settingsView!.FindControl<NumericUpDown>("PerfectMsInput");
            var goodNud = settingsView.FindControl<NumericUpDown>("GoodMsInput");
            var okNud = settingsView.FindControl<NumericUpDown>("OkMsInput");
            var latencyNud = settingsView.FindControl<NumericUpDown>("LatencyOffsetInput");
            var rightHexBox = settingsView.FindControl<TextBox>("RightHandColorTextBox");

            Assert.NotNull(perfectNud);
            Assert.NotNull(goodNud);
            Assert.NotNull(okNud);
            Assert.NotNull(latencyNud);
            Assert.NotNull(rightHexBox);

            // Raise PerfectMs to 160 -> GoodMs and OkMs clamp up to 160
            perfectNud!.Value = 160m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(160m, goodNud!.Value);
            Assert.Equal(160m, okNud!.Value);

            // Attempt to lower OkMs and GoodMs below PerfectMs via TwoWay UI bindings -> must push 160 back to UI
            okNud.Value = 40m;
            goodNud.Value = 40m;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(160m, okNud.Value);
            Assert.Equal(160m, goodNud.Value);
            Assert.Equal(160m, harness.ViewModel.Settings.OkMs);
            Assert.Equal(160m, harness.ViewModel.Settings.GoodMs);
            AppSettings stored = harness.SettingsStore.Load();
            Assert.Equal(160, stored.OkMs);
            Assert.Equal(160, stored.GoodMs);

            // Verify out-of-range LatencyOffsetInput clamps back to UI control
            latencyNud!.Value = 999m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(500m, latencyNud.Value);
            Assert.Equal(500m, harness.ViewModel.Settings.LatencyOffsetMs);
            Assert.Equal(500.0, harness.SettingsStore.Load().LatencyOffsetMs);

            // Verify RightHandColorTextBox hex normalization round-trip
            rightHexBox!.Text = " #abcdef ";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("#ABCDEF", rightHexBox.Text);
            Assert.Equal("#ABCDEF", harness.ViewModel.Settings.RightHandColor);
            Assert.Equal("#ABCDEF", harness.SettingsStore.Load().RightHandColor);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720, "Light")]
    [InlineData(1280, 720, "Dark")]
    [InlineData(1024, 640, "Light")]
    [InlineData(1024, 640, "Dark")]
    public void DeviceComboBoxes_LongUsbMidiDeviceName_TruncatesWithoutOverflowingBounds(
        double width,
        double height,
        string theme)
    {
        const string longInputName = "Roland FP-10 Digital Piano USB MIDI Interface";
        const string longOutputName = "Roland FP-10 Digital Piano USB MIDI Output Port";

        using var harness = CreateHarness(withOutputDevices: false);
        harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, longInputName, true));
        harness.FakeOutput.Devices.Add(new MidiDeviceInfo(0, longOutputName, true));
        harness.DeviceManager.RefreshDevices();

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.SelectedTheme = theme;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var headerCombo = window.FindControl<ComboBox>("InputDeviceComboBox");
            Assert.NotNull(headerCombo);
            AssertComboBoxDeviceTextTruncatedWithinBounds(headerCombo!, longInputName, width, height, theme);

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);

            var settingsInputCombo = settingsView!.FindControl<ComboBox>("SettingsInputDeviceComboBox");
            var settingsOutputCombo = settingsView.FindControl<ComboBox>("SettingsOutputDeviceComboBox");
            Assert.NotNull(settingsInputCombo);
            Assert.NotNull(settingsOutputCombo);

            AssertComboBoxDeviceTextTruncatedWithinBounds(settingsInputCombo!, longInputName, width, height, theme);
            AssertComboBoxDeviceTextTruncatedWithinBounds(settingsOutputCombo!, longOutputName, width, height, theme);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertComboBoxDeviceTextTruncatedWithinBounds(
        ComboBox comboBox,
        string expectedDeviceName,
        double width,
        double height,
        string theme)
    {
        TextBlock? textBlock = comboBox.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(tb => string.Equals(tb.Text, expectedDeviceName, StringComparison.Ordinal));
        Assert.NotNull(textBlock);
        Assert.Equal(TextTrimming.CharacterEllipsis, textBlock!.TextTrimming);
        Assert.True(textBlock.Bounds.Width > 0, $"{comboBox.Name} TextBlock had zero width at {width}x{height} ({theme}).");
        Assert.True(
            textBlock.Bounds.Width <= comboBox.Bounds.Width + 0.5,
            $"{comboBox.Name} TextBlock exceeded ComboBox width ({textBlock.Bounds.Width:F1} > {comboBox.Bounds.Width:F1}) at {width}x{height}.");
        Assert.True(
            textBlock.TextLayout.WidthIncludingTrailingWhitespace <= textBlock.Bounds.Width + 0.5,
            $"{comboBox.Name} device text overflowed bounds ({textBlock.TextLayout.WidthIncludingTrailingWhitespace:F1} > {textBlock.Bounds.Width:F1}) at {width}x{height}.");
    }

    private static void AssertControlBoundsFitWindow(
        Window window,
        string containerName,
        IReadOnlyList<string> controlNames,
        double windowWidth,
        double windowHeight)
    {
        Control? container = window.FindControl<Control>(containerName);
        Assert.NotNull(container);

        var rects = new List<(string Name, Rect Bounds)>();
        foreach (string name in controlNames)
        {
            Control? control = container!.FindControl<Control>(name);
            Assert.NotNull(control);
            if (!control!.IsVisible)
            {
                continue;
            }

            Point? origin = control.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(origin);
            var rect = new Rect(origin!.Value, control.Bounds.Size);
            Assert.True(rect.Width > 0 && rect.Height > 0, $"{containerName}.{name} had zero bounds at {windowWidth}x{windowHeight}.");
            Assert.True(rect.Left >= -0.5 && rect.Right <= windowWidth + 0.5 && rect.Top >= -0.5 && rect.Bottom <= windowHeight + 0.5,
                $"{containerName}.{name} clipped outside {windowWidth}x{windowHeight}: {rect}.");

            if (!name.EndsWith("Card", StringComparison.Ordinal))
            {
                rects.Add((name, rect));
            }
        }

        for (int i = 0; i < rects.Count; i++)
        {
            for (int j = i + 1; j < rects.Count; j++)
            {
                Rect overlap = rects[i].Bounds.Intersect(rects[j].Bounds);
                Assert.False(overlap.Width > 0.5 && overlap.Height > 0.5,
                    $"{containerName} controls {rects[i].Name} and {rects[j].Name} overlapped by {overlap} at {windowWidth}x{windowHeight}.");
            }
        }
    }

    private string ImportTwoBarTestSongIntoLibrary(TestHarness harness)
    {
        string midiPath = Path.Combine(_scratchRoot, "M5 Two-Bar Test.mid");
        byte[] trackPayload =
        [
            // Delta 0: Tempo 120 BPM (500,000 us/quarter = 0x07A120)
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            // Delta 0: Time Signature 2/4 (1 bar = 960 ticks = 1000ms at PPQN 480)
            0x00, 0xFF, 0x58, 0x04, 0x02, 0x02, 0x18, 0x08,
            // Delta 192 (0x81 0x40 = 200ms): Note On Ch0 C4 (60), vel 100
            0x81, 0x40, 0x90, 60, 100,
            // Delta 192 (0x81 0x40 = 400ms): Note Off Ch0 C4 (60)
            0x81, 0x40, 0x80, 60, 0,
            // Delta 768 (0x86 0x00 = 1200ms): Note On Ch0 D4 (62), vel 100
            0x86, 0x00, 0x90, 62, 100,
            // Delta 192 (0x81 0x40 = 1400ms): Note Off Ch0 D4 (62)
            0x81, 0x40, 0x80, 62, 0,
            // Delta 576 (0x84 0x40 = 2000ms): End of Track
            0x84, 0x40, 0xFF, 0x2F, 0x00
        ];

        byte[] smf = new byte[14 + 8 + trackPayload.Length];
        // MThd, len=6, format=0, ntrks=1, division=480 (0x01E0)
        smf[0] = (byte)'M';
        smf[1] = (byte)'T';
        smf[2] = (byte)'h';
        smf[3] = (byte)'d';
        smf[7] = 6;
        smf[11] = 1;
        smf[12] = 0x01;
        smf[13] = 0xE0;
        // MTrk, len=trackPayload.Length
        smf[14] = (byte)'M';
        smf[15] = (byte)'T';
        smf[16] = (byte)'r';
        smf[17] = (byte)'k';
        int len = trackPayload.Length;
        smf[18] = (byte)((len >> 24) & 0xFF);
        smf[19] = (byte)((len >> 16) & 0xFF);
        smf[20] = (byte)((len >> 8) & 0xFF);
        smf[21] = (byte)(len & 0xFF);
        trackPayload.CopyTo(smf, 22);

        File.WriteAllBytes(midiPath, smf);
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([midiPath]));
        return harness.LibraryService.GetAll()[0].Id;
    }

    private TestHarness CreateHarness(bool withOutputDevices = false)
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        if (withOutputDevices)
        {
            fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        }

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        TestSettings.UseFullToolbarPlayAlong(settingsStore);
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
            settings: settingsStore.Load(),
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        var keyboardMapper = new KeyboardMidiMapper(clock);
        var clickPlayer = new RecordingMetronomeClickPlayer();

        var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            keyboardMapper,
            clickPlayer);

        return new TestHarness(clock, settingsStore, libraryService, runHistoryStore, fakeInput, fakeOutput, deviceManager, engine, clickPlayer, vm);
    }

    [AvaloniaFact]
    public void LibraryViewModel_ImportFiles_RejectsNonMidiDirectoryAndWhitespacePathsCleanly()
    {
        using var harness = CreateHarness();
        string nonMidiPath = Path.Combine(_scratchRoot, "notes.txt");
        File.WriteAllText(nonMidiPath, "not midi");
        string dirPath = Path.Combine(_scratchRoot, "subdir");
        Directory.CreateDirectory(dirPath);

        // Whitespace-only paths should be ignored cleanly without throwing
        int whitespaceOnlyCount = harness.ViewModel.Library.ImportFiles(["", "   ", "\t"]);
        Assert.Equal(0, whitespaceOnlyCount);
        Assert.False(harness.ViewModel.Library.HasBanner);

        // Mixed non-MIDI .txt, directory path, and whitespace paths surface an error banner cleanly
        int invalidCount = harness.ViewModel.Library.ImportFiles(["", "   ", nonMidiPath, dirPath]);
        Assert.Equal(0, invalidCount);
        Assert.True(harness.ViewModel.Library.HasBanner);
        Assert.True(harness.ViewModel.Library.IsBannerError);
        Assert.False(harness.ViewModel.Library.IsBannerWarning);
        Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.Library.BannerMessage));
        Assert.Empty(harness.ViewModel.Library.Songs);
    }

    [AvaloniaFact]
    public void ProgressViewModel_WhenSongDeletedFromLibrary_StillDisplaysAndFiltersItsRuns()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        string deletedSongId = harness.ViewModel.Library.Songs[0].Id;

        DateTime baseUtc = new(2026, 11, 25, 14, 0, 0, DateTimeKind.Utc);
        harness.RunHistoryStore.RecordRun(new PracticeRunResult(
            "del-r1", deletedSongId, "Deleted C Major", baseUtc,
            PracticeMode.PlayAlong, PracticeHand.Right, false, null, null, 100,
            82.0, 8, 6, 1, 0, 1, 0, 6, new Dictionary<int, int>()));
        harness.RunHistoryStore.RecordRun(new PracticeRunResult(
            "del-r2", deletedSongId, "Deleted C Major", baseUtc.AddMinutes(5),
            PracticeMode.Wait, PracticeHand.Right, false, null, null, 100,
            96.0, 8, 8, 0, 0, 0, 0, 8, new Dictionary<int, int>()));

        // Remove song from LibraryService after runs were recorded
        Assert.True(harness.LibraryService.Remove(deletedSongId, deleteFile: true));
        harness.ViewModel.Library.RefreshSongs();
        Assert.Empty(harness.ViewModel.Library.Songs);

        harness.ViewModel.Progress.Refresh();
        Assert.Contains(harness.ViewModel.Progress.SongFilters, f => f.SongId == deletedSongId);

        harness.ViewModel.Progress.SelectSong(deletedSongId);
        Assert.True(harness.ViewModel.Progress.HasRuns);
        Assert.Equal("2", harness.ViewModel.Progress.TotalRunsText);
        Assert.Equal("96.0%", harness.ViewModel.Progress.BestScoreText);
        Assert.Equal(2, harness.ViewModel.Progress.RunHistoryItems.Count);
        Assert.Equal(2, harness.ViewModel.Progress.ChronologicalRuns.Count);
        Assert.Equal("del-r2", harness.ViewModel.Progress.RunHistoryItems[0].Run.Id);
    }

    private static bool FrameHasMultipleColors(WriteableBitmap bitmap)
    {
        using ILockedFramebuffer fb = bitmap.Lock();
        int byteCount = fb.RowBytes * fb.Size.Height;
        byte[] buffer = new byte[byteCount];
        Marshal.Copy(fb.Address, buffer, 0, byteCount);

        if (buffer.Length < 8)
        {
            return false;
        }

        uint first = BitConverter.ToUInt32(buffer, 0);
        for (int i = 4; i + 4 <= buffer.Length; i += 256)
        {
            if (BitConverter.ToUInt32(buffer, i) != first)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class RecordingMetronomeClickPlayer : IMetronomeClickPlayer
    {
        public int PlayCount
        {
            get; private set;
        }

        public void PlayClick(bool isDownbeat) => PlayCount++;

        public void Dispose()
        {
        }
    }

    private sealed class TestHarness : IDisposable
    {
        public TestHarness(
            FakePracticeClock clock,
            SettingsStore settingsStore,
            LibraryService libraryService,
            RunHistoryStore runHistoryStore,
            FakeMidiInput fakeInput,
            FakeMidiOutput fakeOutput,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            RecordingMetronomeClickPlayer clickPlayer,
            MainViewModel viewModel)
        {
            Clock = clock;
            SettingsStore = settingsStore;
            LibraryService = libraryService;
            RunHistoryStore = runHistoryStore;
            FakeInput = fakeInput;
            FakeOutput = fakeOutput;
            DeviceManager = deviceManager;
            Engine = engine;
            ClickPlayer = clickPlayer;
            ViewModel = viewModel;
        }

        public FakePracticeClock Clock
        {
            get;
        }
        public SettingsStore SettingsStore
        {
            get;
        }
        public LibraryService LibraryService
        {
            get;
        }
        public RunHistoryStore RunHistoryStore
        {
            get;
        }
        public FakeMidiInput FakeInput
        {
            get;
        }
        public FakeMidiOutput FakeOutput
        {
            get;
        }
        public MidiDeviceManager DeviceManager
        {
            get;
        }
        public PracticeEngine Engine
        {
            get;
        }
        public RecordingMetronomeClickPlayer ClickPlayer
        {
            get;
        }
        public MainViewModel ViewModel
        {
            get;
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
