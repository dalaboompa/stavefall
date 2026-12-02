using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier4;

public sealed class Workflow_PortContentionAndHotplugTests
{
    [AvaloniaFact]
    public void T4_05_PortContentionAndHotplugRecoveryMidPractice_CompletesAndSavesHistory()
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

        using var harness = new E2EAppHarness("t4_05", withStandardDevices: true, portBusyInitially: true);
        harness.ImportFixture("port_hotplug_flow.mid", midi);

        MainWindow window = harness.CreateWindow();
        try
        {
            var retryBtn = window.FindControl<Button>("RetryMidiButton")!;
            Assert.True(harness.ViewModel.IsPortBusy);
            Assert.True(retryBtn.IsVisible);
            Assert.Contains("already in use", harness.ViewModel.PortBusyMessage, StringComparison.OrdinalIgnoreCase);

            // Start practice using QWERTY fallback while hardware port is contended
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            harness.StepAndPump(200.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness.StepAndPump();
            Assert.Equal(1, harness.Engine.Snapshot.PerfectCount);

            // Other app releases MIDI port -> user clicks Retry -> connects Roland FP-10
            harness.MockInput.ClearOpenFailure("Roland FP-10");
            retryBtn.Command!.Execute(retryBtn.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.IsPortBusy);
            Assert.False(retryBtn.IsVisible);
            Assert.True(harness.ViewModel.IsMidiInputConnected);

            // Mid-practice USB unplug + re-plug recovery
            harness.MockInput.SimulateDisconnect(MidiConnectionState.Disconnected, "Unplugged");
            harness.MockInput.SetDevices();
            harness.DeviceManager.RefreshDevices();
            Assert.False(harness.ViewModel.IsMidiInputConnected);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            harness.MockInput.SetDevices("Roland FP-10");
            harness.DeviceManager.RefreshDevices();
            Assert.True(harness.ViewModel.IsMidiInputConnected);

            // Finish Note 2 (D4 = 62 @ 1000ms) on hardware MIDI -> completes & persists
            harness.StepAndPump(800.0);
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
            harness.StepAndPump(1200.0);

            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);
            Assert.Single(harness.RunHistoryStore.GetAll());
        }
        finally
        {
            window.Close();
        }
    }
}
