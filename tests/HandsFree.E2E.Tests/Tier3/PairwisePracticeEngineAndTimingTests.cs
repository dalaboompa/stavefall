using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier3;

public sealed class PairwisePracticeEngineAndTimingTests
{
    [AvaloniaFact]
    public void T3_01_TempoChangeMidi_SectionLoop_SpeedTrainer_AndLatencyOffset()
    {
        using var harness = new E2EAppHarness("t3_01");
        harness.ViewModel.Settings.LatencyOffsetMs = 30m;
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        SongModel song = harness.Engine.CurrentSong!;
        Assert.True(song.TempoChanges.Count >= 2);
        Assert.True(song.Bars.Count >= 3);

        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SpeedTrainerStartTempo = 50m;
        harness.ViewModel.Practice.SpeedTrainerThreshold = 90m;
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        harness.ViewModel.Practice.LoopStartBar = 2m;
        harness.ViewModel.Practice.LoopEndBar = 3m;
        harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);

        Assert.Equal(50, harness.Engine.TempoPercent);
        Assert.Equal(30.0, harness.Engine.GradingWindows.LatencyOffsetMs);

        BarMarker bar2 = song.Bars[1];
        BarMarker bar3 = song.Bars[2];
        double loopStartSongMs = bar2.StartTimeMs;
        double loopEndSongMs = bar3.EndTimeMs;

        var loopNotes = song.Notes
            .Where(n => n.StartTimeMs >= loopStartSongMs - 0.1 && n.StartTimeMs < loopEndSongMs - 0.1)
            .OrderBy(n => n.StartTimeMs)
            .ToList();
        Assert.NotEmpty(loopNotes);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Play every note in Bars 2..3 delayed by +30ms real time; at 50% tempo, +30ms real = +15ms song time,
        // and latency compensation shifts input time by -30ms real -> within Perfect (±50ms).
        double currentSongMs = loopStartSongMs;
        foreach (SongNote note in loopNotes)
        {
            double targetSongMs = note.StartTimeMs;
            double deltaSongMs = Math.Max(0.0, targetSongMs - currentSongMs);
            if (deltaSongMs > 0.0)
            {
                harness.Clock.AdvanceMs(deltaSongMs / 0.5); // 50% tempo
                harness.Engine.Update(harness.Clock.NowTicks);
                currentSongMs = targetSongMs;
            }

            // Inject +30ms real-time latency
            harness.Clock.AdvanceMs(30.0);
            currentSongMs += 30.0 * 0.5;
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 100, MidiEventKind.NoteOn));
            harness.Engine.Update(harness.Clock.NowTicks);
        }

        // Advance past loop end to trigger wrap + Speed Trainer advancement
        double remainingSongMs = Math.Max(0.0, loopEndSongMs - currentSongMs) + 20.0;
        harness.Clock.AdvanceMs(remainingSongMs / 0.5);
        harness.Engine.Update(harness.Clock.NowTicks);
        harness.ViewModel.Practice.SyncFromSnapshot();

        Assert.Equal(55, harness.Engine.TempoPercent);
        Assert.Equal(1, harness.ViewModel.Practice.SpeedTrainerCleanPassCount);
        Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, loopStartSongMs, loopStartSongMs + 150.0);
    }

    [AvaloniaFact]
    public void T3_02_TrackToHandOverride_InactiveHandAutoPlay_AndWaitMode()
    {
        using var harness = new E2EAppHarness("t3_02");
        harness.ImportSample("simple_two_hands.mid");

        // Override track 0 -> Left, track 1 -> Right
        Assert.True(harness.ViewModel.Library.TrackConfigs.Count >= 2);
        harness.ViewModel.Library.TrackConfigs[0].SelectedHand = HandAssignment.Left;
        harness.ViewModel.Library.TrackConfigs[1].SelectedHand = HandAssignment.Right;

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
        harness.ViewModel.Practice.SelectedHand = PracticeHand.Right;
        harness.ViewModel.Practice.AutoPlayInactiveHand = true;

        SongModel song = harness.Engine.CurrentSong!;
        var rightNotes = song.Notes
            .Where((_, idx) => harness.Engine.Snapshot.NoteHands[idx] == HandAssignment.Right)
            .OrderBy(n => n.StartTimeMs)
            .ToList();
        var leftNotes = song.Notes
            .Where((_, idx) => harness.Engine.Snapshot.NoteHands[idx] == HandAssignment.Left)
            .ToList();
        Assert.NotEmpty(rightNotes);
        Assert.NotEmpty(leftNotes);

        harness.MockOutput.ClearRecorded();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Step across entire piece, satisfying any Wait chords (which must ONLY contain Right-hand notes)
        // while Left-hand notes auto-play via MockOutput.
        for (int step = 0; step < 600 && harness.Engine.Snapshot.State != PracticeState.Completed; step++)
        {
            harness.Clock.AdvanceMs(25.0);
            harness.Engine.Update(harness.Clock.NowTicks);

            if (harness.Engine.Snapshot.State == PracticeState.WaitingForChord)
            {
                for (int pitch = 0; pitch < PracticeRenderSnapshot.MidiKeyCount; pitch++)
                {
                    if (harness.Engine.Snapshot.WaitTargetKeys[pitch] && !harness.Engine.Snapshot.WaitSatisfiedKeys[pitch])
                    {
                        Assert.Contains(rightNotes, n => n.NoteNumber == pitch);
                        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)pitch, 90, MidiEventKind.NoteOn));
                        harness.Engine.Update(harness.Clock.NowTicks);
                        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, (byte)pitch, 0, MidiEventKind.NoteOff));
                    }
                }
            }
        }

        Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
        Assert.True(harness.MockOutput.NoteOns.Count >= leftNotes.Count);
        foreach (var leftNote in leftNotes)
        {
            Assert.Contains(harness.MockOutput.NoteOns, o => o.Note == leftNote.NoteNumber);
        }
    }

    [AvaloniaFact]
    public void T3_05_DrumChannel10Exclusion_MultiTrack_AndAutoPlayInactiveHand()
    {
        using var harness = new E2EAppHarness("t3_05");
        harness.ImportFixture("mixed_drum_melody.mid", MidiFixtureBuilder.BuildType1MixedDrumAndMelody());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        SongModel song = harness.Engine.CurrentSong!;
        Assert.True(song.ExcludedDrumNoteCount >= 3);
        Assert.DoesNotContain(song.Notes, n => n.Channel == 9);

        // Assign track 0 -> Right, track 1 -> Left, then practice Right with AutoPlayInactiveHand
        harness.Engine.SetTrackAssignments(new Dictionary<int, HandAssignment>
        {
            [0] = HandAssignment.Right,
            [1] = HandAssignment.Left
        });
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.MetronomeEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedHand = PracticeHand.Right;
        harness.ViewModel.Practice.AutoPlayInactiveHand = true;

        harness.MockOutput.ClearRecorded();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Advance through entire piece; inactive track 1 melodic note (67) must play, drum notes (36, 38, 42) must NOT play
        for (int i = 0; i < 60; i++)
        {
            harness.Clock.AdvanceMs(40.0);
            harness.Engine.Update(harness.Clock.NowTicks);
        }

        Assert.Contains(harness.MockOutput.NoteOns, n => n.Note == 67);
        Assert.DoesNotContain(harness.MockOutput.NoteOns, n => n.Channel == 9);
        Assert.DoesNotContain(harness.MockOutput.NoteOns, n => n.Note is 36 or 38 or 42);
    }

    [AvaloniaFact]
    public void T3_07_OneBarCountIn_Metronome_Tempo75Percent_AndSectionLoop()
    {
        using var harness = new E2EAppHarness("t3_07");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        SongModel song = harness.Engine.CurrentSong!;
        BarMarker bar2 = song.Bars[1]; // Use Bar 2 loop
        int expectedCountInBeats = bar2.Numerator;

        harness.ViewModel.Practice.SetTempo(75);
        harness.ViewModel.Practice.CountInEnabled = true;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.LoopStartBar = 2m;
        harness.ViewModel.Practice.LoopEndBar = 2m;
        harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);

        int countInEvents = 0;
        harness.Engine.MetronomeBeat += beat =>
        {
            if (beat.IsCountIn)
            {
                countInEvents++;
            }
        };

        harness.MockOutput.ClearRecorded();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.CountingIn, harness.Engine.Snapshot.State);
        Assert.Equal(expectedCountInBeats, harness.Engine.Snapshot.CountInTotalBeats);

        // Step past the 1-bar count-in at 75% tempo
        for (int i = 0; i < 120 && harness.Engine.Snapshot.State == PracticeState.CountingIn; i++)
        {
            harness.Clock.AdvanceMs(50.0);
            harness.Engine.Update(harness.Clock.NowTicks);
        }

        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.Equal(expectedCountInBeats, countInEvents);

        // Continue into and past the loop boundary: must wrap back inside Bar 2 without re-entering CountingIn
        int countInAfterStart = countInEvents;
        for (int i = 0; i < 120; i++)
        {
            harness.Clock.AdvanceMs(50.0);
            harness.Engine.Update(harness.Clock.NowTicks);
            Assert.NotEqual(PracticeState.CountingIn, harness.Engine.Snapshot.State);
        }

        Assert.Equal(countInAfterStart, countInEvents);
        Assert.Contains(harness.MockOutput.NoteOns, n => n.Channel == 9);
    }

    [AvaloniaFact]
    public void T3_08_WaitMode_SustainCc64_AndLiveKeyHighlights()
    {
        using var harness = new E2EAppHarness("t3_08");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect canvasRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            for (int i = 0; i < 40 && harness.Engine.Snapshot.State != PracticeState.WaitingForChord; i++)
            {
                harness.StepAndPump(25.0);
            }

            Assert.Equal(PracticeState.WaitingForChord, harness.Engine.Snapshot.State);
            using WriteableBitmap waitingFrame = HeadlessUiProbe.CaptureFrame(window);

            // Press CC64 sustain + target keys
            harness.MockInput.EmitEvent(new MidiInputEvent(
                harness.Clock.NowTicks,
                0xB0,
                MidiInputEvent.SustainControllerNumber,
                127,
                MidiEventKind.Sustain));

            var targetPitches = new List<int>();
            for (int p = 0; p < PracticeRenderSnapshot.MidiKeyCount; p++)
            {
                if (harness.Engine.Snapshot.WaitTargetKeys[p])
                {
                    targetPitches.Add(p);
                }
            }
            Assert.NotEmpty(targetPitches);

            // Press first target key and verify live highlight + sustain renders
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)targetPitches[0], 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[targetPitches[0]]);

            using WriteableBitmap sustainAndKeyFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(waitingFrame, sustainAndKeyFrame, canvasRect) > 10);

            // Complete remaining target keys -> advances out of WaitingForChord
            for (int i = 1; i < targetPitches.Count; i++)
            {
                harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)targetPitches[i], 95, MidiEventKind.NoteOn));
            }
            harness.StepAndPump();
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_19_CustomTimingWindows_LatencyOffset_AndPostRunSummary()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)), // 1 bar = 2000ms
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)), // 200ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (384, MidiFixtureBuilder.NoteOn(0, 62, 100)), // 800ms
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (384, MidiFixtureBuilder.NoteOn(0, 64, 100)), // 1400ms
                (192, MidiFixtureBuilder.NoteOff(0, 64)),
                (384, MidiFixtureBuilder.TrackName("End"))));   // 2000ms

        using var harness = new E2EAppHarness("t3_19");
        harness.ViewModel.Settings.PerfectMs = 20m;
        harness.ViewModel.Settings.GoodMs = 45m;
        harness.ViewModel.Settings.OkMs = 80m;
        harness.ViewModel.Settings.LatencyOffsetMs = 15m;

        harness.ImportFixture("custom_windows.mid", midi);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Note 1 (60 @ 200ms): hit at 230ms -> compensated 215ms (+15ms -> Perfect <= 20ms)
        harness.Clock.SetMs(230.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);

        // Note 2 (62 @ 800ms): hit at 855ms -> compensated 840ms (+40ms -> Good <= 45ms)
        harness.Clock.SetMs(855.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);

        // Note 3 (64 @ 1400ms): hit at 1510ms -> compensated 1495ms (+95ms -> Miss > custom OkMs=80ms!)
        harness.Clock.SetMs(1510.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);

        // Complete song
        harness.Clock.SetMs(2200.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
        Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal(1, harness.ViewModel.PostRunSummary.PerfectCount);
        Assert.Equal(1, harness.ViewModel.PostRunSummary.GoodCount);
        Assert.Equal(1, harness.ViewModel.PostRunSummary.MissCount);
        Assert.Single(harness.RunHistoryStore.GetAll());
    }

    [AvaloniaFact]
    public void T3_20_SeekBackwardMidRun_ResetsGradingAndUpdatesSummary()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)), // 1 bar = 1000ms
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)), // 200ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.NoteOn(0, 62, 100)), // 1000ms
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (768, MidiFixtureBuilder.TrackName("End"))));   // 2000ms

        using var harness = new E2EAppHarness("t3_20");
        harness.ImportFixture("seek_reset.mid", midi);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Play a wrong note and miss Note 1 (60 @ 200ms)
        harness.Clock.AdvanceMs(500.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);
        Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);
        Assert.True(harness.Engine.Snapshot.MissCount >= 1);

        // Seek backward to 0ms relocates playhead to start cleanly, then Restart resets grading counters
        harness.ViewModel.Practice.SeekToMs(0.0);
        Assert.Equal(0.0, harness.Engine.Snapshot.CurrentSongMs, 1.0);

        harness.ViewModel.Practice.RestartCommand.Execute(null);
        Assert.Equal(0, harness.Engine.Snapshot.WrongNoteCount);
        Assert.Equal(0, harness.Engine.Snapshot.MissCount);
        Assert.Equal(0, harness.Engine.Snapshot.PerfectCount);

        // Now complete cleanly -> 100.0% in PostRunSummary
        harness.Clock.AdvanceMs(200.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);

        harness.Clock.AdvanceMs(800.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
        harness.Engine.Update(harness.Clock.NowTicks);

        harness.Clock.AdvanceMs(1200.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
        Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);
        Assert.Equal(0, harness.ViewModel.PostRunSummary.WrongNoteCount);
        Assert.Equal(0, harness.ViewModel.PostRunSummary.MissCount);
    }
}
