using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier4;

public sealed class Workflow_OnboardingAndCalibrationTests
{
    [AvaloniaFact]
    public void T4_01_FirstTimeOnboardingAndCalibration_WaitModeToSummaryAndProgress()
    {
        string songId;
        using var harness1 = new E2EAppHarness("t4_01");
        Assert.True(harness1.ViewModel.IsMidiInputConnected);
        Assert.Equal("Roland FP-10", harness1.DeviceManager.CurrentInputDevice?.Name);

        var imported = harness1.ImportSample("c_major_scale.mid");
        songId = imported.Id;
        Assert.Equal("Not practiced yet", imported.LastPracticedText);
        Assert.Equal("—", imported.BestScoreText);

        MainWindow window = harness1.CreateWindow();
        try
        {
            // Step 1: Beginner runs Latency Calibration (+20ms offset)
            harness1.ViewModel.OpenCalibrationCommand.Execute(null);
            harness1.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            double calStart = harness1.Clock.TicksToMilliseconds(harness1.Clock.NowTicks);
            for (int beat = 0; beat < 6; beat++)
            {
                harness1.Clock.SetMs(calStart + beat * 500.0);
                harness1.ViewModel.Calibration.StepCalibration();
                if (beat >= 2)
                {
                    harness1.Clock.SetMs(calStart + beat * 500.0 + 20.0);
                    harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
                    harness1.ViewModel.Calibration.StepCalibration();
                }
            }
            harness1.Clock.SetMs(calStart + 6 * 500.0);
            harness1.ViewModel.Calibration.StepCalibration();
            Assert.True(harness1.ViewModel.Calibration.CanSave);
            harness1.ViewModel.Calibration.SaveAndApplyCommand.Execute(null);
            Assert.Equal(20.0, harness1.Engine.GradingWindows.LatencyOffsetMs);

            // Step 2: Practice c_major_scale.mid in Wait mode and complete all 15 notes
            harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness1.ViewModel.Practice.CountInEnabled = false;
            harness1.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
            harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            for (int step = 0; step < 500 && harness1.Engine.Snapshot.State != PracticeState.Completed; step++)
            {
                harness1.StepAndPump(25.0);
                if (harness1.Engine.Snapshot.State == PracticeState.WaitingForChord)
                {
                    for (int pitch = 0; pitch < PracticeRenderSnapshot.MidiKeyCount; pitch++)
                    {
                        if (harness1.Engine.Snapshot.WaitTargetKeys[pitch] && !harness1.Engine.Snapshot.WaitSatisfiedKeys[pitch])
                        {
                            harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, (byte)pitch, 95, MidiEventKind.NoteOn));
                            harness1.StepAndPump();
                            harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x80, (byte)pitch, 0, MidiEventKind.NoteOff));
                        }
                    }
                }
            }

            Assert.Equal(PracticeState.Completed, harness1.Engine.Snapshot.State);
            Assert.True(harness1.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal("100.0%", harness1.ViewModel.PostRunSummary.AccuracyText);
            Assert.False(harness1.ViewModel.PostRunSummary.HasMistakeBars);

            // Step 3: Navigate to Progress via PostRunSummary and verify live Library stats
            harness1.ViewModel.PostRunSummary.ViewProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness1.ViewModel.IsProgressActive);
            Assert.Equal(songId, harness1.ViewModel.Progress.SelectedSongFilter?.SongId);
            Assert.Equal("1", harness1.ViewModel.Progress.TotalRunsText);
            Assert.Equal("100.0%", harness1.ViewModel.Progress.BestScoreText);
            Assert.Equal("100.0%", imported.BestScoreText);
            Assert.NotEqual("Not practiced yet", imported.LastPracticedText);
        }
        finally
        {
            window.Close();
        }

        // Step 4: Restart and confirm calibration offset + run history persist
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        Assert.Equal(20.0, harness2.Engine.GradingWindows.LatencyOffsetMs);
        harness2.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.Equal("1", harness2.ViewModel.Progress.TotalRunsText);
        Assert.Equal("100.0%", harness2.ViewModel.Progress.BestScoreText);
    }
}
