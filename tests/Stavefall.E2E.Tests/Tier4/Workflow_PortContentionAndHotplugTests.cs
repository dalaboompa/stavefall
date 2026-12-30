using System.Xml.Linq;
using Stavefall.App.Input;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_PortContentionAndHotplugTests
{
    [Fact]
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

        // Verify WinUI 3 MainWindow wires the header Retry MIDI button to IsMidiErrorOrBusy + RetryMidiConnectionCommand
        XDocument mainWindowXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XElement? retryBtn = mainWindowXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Button" &&
                                 string.Equals(e.Attribute("AutomationProperties.AutomationId")?.Value, "HeaderRetryMidiButton", StringComparison.Ordinal));
        Assert.NotNull(retryBtn);
        Assert.Contains("IsMidiErrorOrBusy", retryBtn!.Attribute("Visibility")?.Value ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("RetryMidiConnectionCommand", retryBtn.Attribute("Command")?.Value ?? string.Empty, StringComparison.Ordinal);

        using var harness = new E2EAppHarness("t4_05", withStandardDevices: true, portBusyInitially: true);
        harness.ImportFixture("port_hotplug_flow.mid", midi);

        Assert.True(harness.ViewModel.IsPortBusy);
        Assert.True(harness.ViewModel.IsMidiErrorOrBusy);
        Assert.Contains("already in use", harness.ViewModel.PortBusyMessage, StringComparison.OrdinalIgnoreCase);

        // Start practice using QWERTY fallback while hardware port is contended
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        harness.StepAndPump(200.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Q, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Q));
        harness.ViewModel.HandleKeyUp(AppKey.Q, isTextInputFocused: false, AppPhysicalKey.Q);
        harness.StepAndPump();
        Assert.Equal(1, harness.Engine.Snapshot.PerfectCount);

        // Other app releases MIDI port -> user clicks Retry -> connects Roland FP-10
        harness.MockInput.ClearOpenFailure("Roland FP-10");
        harness.ViewModel.RetryMidiConnectionCommand.Execute(null);
        Assert.False(harness.ViewModel.IsPortBusy);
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
}
