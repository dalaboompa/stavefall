using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_TwoHandSpeedTrainerTests
{
    [AvaloniaFact]
    public void T4_02_TwoHandSectionMasteryWithSpeedTrainer_ProgressesAndReloads()
    {
        using var harness1 = new E2EAppHarness("t4_02");
        var item = harness1.ImportSample("simple_two_hands.mid");

        MainWindow window = harness1.CreateWindow();
        try
        {
            Assert.True(harness1.ViewModel.Library.TrackConfigs.Count >= 2);
            harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness1.ViewModel.Practice.CountInEnabled = false;
            harness1.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness1.ViewModel.Practice.SelectedHand = PracticeHand.Right;
            harness1.ViewModel.Practice.AutoPlayInactiveHand = true;

            harness1.ViewModel.Practice.SpeedTrainerStartTempo = 70m;
            harness1.ViewModel.Practice.SpeedTrainerThreshold = 90m;
            harness1.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness1.ViewModel.Practice.LoopStartBar = 1m;
            harness1.ViewModel.Practice.LoopEndBar = 2m;
            harness1.ViewModel.Practice.ApplyLoopCommand.Execute(null);

            Assert.Equal(70, harness1.Engine.TempoPercent);
            Assert.True(harness1.Engine.Loop.IsEnabled);

            SongModel song = harness1.Engine.CurrentSong!;
            double loopStartMs = harness1.Engine.Loop.StartTimeMs;
            double loopEndMs = harness1.Engine.Loop.EndTimeMs;
            var activeRightNotes = song.Notes
                .Where((n, idx) =>
                    harness1.Engine.Snapshot.NoteHands[idx] == HandAssignment.Right &&
                    n.StartTimeMs >= loopStartMs - 0.1 &&
                    n.StartTimeMs < loopEndMs - 0.1)
                .OrderBy(n => n.StartTimeMs)
                .ToList();
            Assert.NotEmpty(activeRightNotes);

            harness1.MockOutput.ClearRecorded();
            harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Pass 1 at 70% -> clean pass steps tempo to 75% and auto-plays Left hand
            PlayLoopPassCleanly(harness1, activeRightNotes, loopStartMs, loopEndMs, 0.70);
            Assert.Equal(75, harness1.Engine.TempoPercent);
            Assert.Equal(1, harness1.ViewModel.Practice.SpeedTrainerCleanPassCount);
            Assert.NotEmpty(harness1.MockOutput.NoteOns);

            // Pass 2 at 75% -> clean pass steps tempo to 80%
            PlayLoopPassCleanly(harness1, activeRightNotes, loopStartMs, loopEndMs, 0.75);
            Assert.Equal(80, harness1.Engine.TempoPercent);
            Assert.Equal(2, harness1.ViewModel.Practice.SpeedTrainerCleanPassCount);
            Assert.Equal("100.0%", item.BestScoreText);
        }
        finally
        {
            window.Close();
        }

        // Restart and verify both loop passes persisted to RunHistoryStore & Progress
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        harness2.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);
        Assert.Equal("100.0%", harness2.ViewModel.Progress.BestScoreText);
        Assert.Equal(70, harness2.ViewModel.Progress.ChronologicalRuns[0].TempoPercent);
        Assert.Equal(75, harness2.ViewModel.Progress.ChronologicalRuns[1].TempoPercent);
    }

    private static void PlayLoopPassCleanly(
        E2EAppHarness harness,
        List<SongNote> rightNotes,
        double loopStartMs,
        double loopEndMs,
        double tempoScale)
    {
        double currentSongMs = loopStartMs;
        foreach (SongNote note in rightNotes)
        {
            double deltaSongMs = Math.Max(0.0, note.StartTimeMs - currentSongMs);
            if (deltaSongMs > 0.0)
            {
                harness.StepAndPump(deltaSongMs / tempoScale);
                currentSongMs = note.StartTimeMs;
            }

            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
        }

        double finishDelta = Math.Max(0.0, loopEndMs - currentSongMs) + 15.0;
        harness.StepAndPump(finishDelta / tempoScale);
    }
}
