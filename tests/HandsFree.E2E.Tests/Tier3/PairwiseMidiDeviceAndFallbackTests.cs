using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier3;

public sealed class PairwiseMidiDeviceAndFallbackTests
{
    [AvaloniaFact]
    public void T3_03_HotplugReconnectDuringPlayAlong_AndProgressJsonReload()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)), // 200ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.NoteOn(0, 62, 100)), // 1000ms
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (768, MidiFixtureBuilder.TrackName("End"))));

        using var harness1 = new E2EAppHarness("t3_03");
        harness1.ImportFixture("hotplug_run.mid", midi);
        harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness1.ViewModel.Practice.CountInEnabled = false;
        harness1.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Hit Note 1 (60 @ 200ms)
        harness1.Clock.AdvanceMs(200.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness1.Engine.Update(harness1.Clock.NowTicks);
        Assert.Equal(1, harness1.Engine.Snapshot.PerfectCount);

        // Simulate USB unplug mid-song
        harness1.MockInput.SimulateDisconnect(MidiConnectionState.Disconnected, "Device removed");
        harness1.MockInput.SetDevices();
        harness1.DeviceManager.RefreshDevices();
        Assert.False(harness1.ViewModel.IsMidiInputConnected);
        Assert.Equal(PracticeState.Playing, harness1.Engine.Snapshot.State);

        // Re-plug Roland FP-10 before Note 2 (1000ms)
        harness1.MockInput.SetDevices("Roland FP-10");
        harness1.DeviceManager.RefreshDevices();
        Assert.True(harness1.ViewModel.IsMidiInputConnected);

        harness1.Clock.AdvanceMs(800.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
        harness1.Engine.Update(harness1.Clock.NowTicks);

        harness1.Clock.AdvanceMs(1200.0);
        harness1.Engine.Update(harness1.Clock.NowTicks);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(PracticeState.Completed, harness1.Engine.Snapshot.State);

        // Restart app and confirm Progress JSON reloads completed run
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        harness2.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.Equal("1", harness2.ViewModel.Progress.TotalRunsText);
        Assert.Equal("100.0%", harness2.ViewModel.Progress.BestScoreText);
        Assert.Single(harness2.ViewModel.Progress.RunHistoryItems);
    }

    [AvaloniaFact]
    public void T3_09_QwertyFallback_CalibrationDialog_AndPlayAlongGrading()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)), // C4 @ 200ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.TrackName("End"))));   // 1000ms

        using var harness = new E2EAppHarness("t3_09", withStandardDevices: false, includeGsSynth: false);
        Assert.True(harness.ViewModel.IsKeyboardPianoEnabled);
        harness.ImportFixture("qwerty_cal.mid", midi);

        MainWindow window = harness.CreateWindow();
        try
        {
            // 1. Run CalibrationDialog using Spacebar taps (+25ms latency)
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            double calStart = harness.Clock.TicksToMilliseconds(harness.Clock.NowTicks);

            for (int beat = 0; beat < 6; beat++)
            {
                harness.Clock.SetMs(calStart + beat * 500.0);
                harness.ViewModel.Calibration.StepCalibration();
                if (beat >= 2)
                {
                    harness.Clock.SetMs(calStart + beat * 500.0 + 25.0);
                    HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                }
            }
            harness.Clock.SetMs(calStart + 6 * 500.0);
            harness.ViewModel.Calibration.StepCalibration();
            Assert.True(harness.ViewModel.Calibration.CanSave);
            Assert.Equal(25.0, harness.ViewModel.Calibration.ResultOffsetMs);
            harness.ViewModel.Calibration.SaveAndApplyCommand.Execute(null);
            Assert.Equal(25.0, harness.Engine.GradingWindows.LatencyOffsetMs);

            // 2. PlayAlong using QWERTY key 'Q' (= C4 / MIDI 60 at default octave 3)
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            harness.StepAndPump(225.0); // 200ms + 25ms latency -> compensated 200ms (Perfect)
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.StepAndPump();
            Assert.Equal(1, harness.Engine.Snapshot.PerfectCount);

            harness.StepAndPump(1000.0);
            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_10_OutputModeSwitchingMidPlayback_AndMetronomeAudioRouting()
    {
        using var harness = new E2EAppHarness("t3_10");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // 1. PianoMidiOut: sends Ch 9 MIDI clicks + melody; PCM fallback silent
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        harness.MockOutput.ClearRecorded();
        harness.ClickPlayer.Reset();
        harness.Clock.AdvanceMs(600.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        Assert.Contains(harness.MockOutput.NoteOns, n => n.Channel == 9);
        Assert.Equal(0, harness.ClickPlayer.PlayCount);

        // 2. Switch mid-playback to GsWavetableSynth: switches device & continues MIDI clicks
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
        Assert.Equal(MockMidiOutput.GsWavetableSynthName, harness.DeviceManager.CurrentOutputDevice?.Name);
        harness.MockOutput.ClearRecorded();
        harness.Clock.AdvanceMs(600.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        Assert.Contains(harness.MockOutput.NoteOns, n => n.Channel == 9);
        Assert.Equal(0, harness.ClickPlayer.PlayCount);

        // 3. Switch mid-playback to None: invokes PCM WAV click player and stops sending MIDI output
        int allNotesOffBeforeNone = harness.MockOutput.AllNotesOffCount;
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.None;
        int allNotesOff = harness.MockOutput.AllNotesOffCount;
        harness.MockOutput.ClearRecorded();
        harness.Clock.AdvanceMs(600.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        Assert.True(harness.ClickPlayer.PlayCount > 0);
        Assert.Empty(harness.MockOutput.NoteOns);
        Assert.True(allNotesOff > allNotesOffBeforeNone);
    }

    [AvaloniaFact]
    public void T3_11_PortBusy_WithQwertyFallbackContinuity_AndRetryRecovery()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)), // C4 @ 200ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.NoteOn(0, 62, 100)), // D4 @ 1000ms
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (768, MidiFixtureBuilder.TrackName("End"))));

        using var harness = new E2EAppHarness("t3_11", withStandardDevices: true, portBusyInitially: true);
        Assert.True(harness.ViewModel.IsPortBusy);
        Assert.Contains("already in use", harness.ViewModel.PortBusyMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(harness.ViewModel.IsKeyboardPianoEnabled);

        harness.ImportFixture("port_busy_qwerty.mid", midi);
        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // While port is busy, QWERTY fallback plays & grades Note 1 (C4 = Key.Q)
            harness.StepAndPump(200.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.StepAndPump();
            Assert.Equal(1, harness.Engine.Snapshot.PerfectCount);

            // Free the MIDI port and retry connection -> recovers cleanly mid-run
            harness.MockInput.ClearOpenFailure("Roland FP-10");
            harness.ViewModel.RetryMidiConnectionCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPortBusy);
            Assert.True(harness.ViewModel.IsMidiInputConnected);

            // Hardware MIDI Note 2 (D4 = 62 @ 1000ms) grades cleanly
            harness.StepAndPump(800.0);
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
            harness.StepAndPump(1200.0);

            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.Equal(2, harness.Engine.Snapshot.PerfectCount);
            Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);
        }
        finally
        {
            window.Close();
        }
    }
}
