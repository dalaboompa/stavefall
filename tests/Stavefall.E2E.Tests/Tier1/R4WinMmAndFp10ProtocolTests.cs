using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

[Collection("MemoryAndPackagingSerial")]
public sealed class R4WinMmAndFp10ProtocolTests
{
    private static uint PackShortMidi(byte status, byte data1, byte data2)
        => (uint)(status | (data1 << 8) | (data2 << 16));

    [AvaloniaFact]
    public void T1_R4_01_P1_2_MidiOutputSendFailure_PropagatesErrorWarningAndEngagesPcmMetronomeFallback()
    {
        using var harness = R4MainHarness.Create("t1_r4_01", initialDevices: ["Roland FP-10"]);
        harness.ImportSample("c_major_scale.mid");

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(MidiConnectionState.Connected, harness.DeviceManager.OutputState);
        Assert.False(harness.ViewModel.HasOutputWarning);

        // Positive control: normal connected MIDI output routes metronome clicks via Ch 9 and keeps PCM fallback silent.
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        for (int i = 0; i < 6; i++)
        {
            harness.StepAndPump(120.0);
        }

        Assert.Equal(0, harness.ClickPlayer.PlayCount);
        Assert.Contains(harness.Output.NoteOns, n => n.Channel == 9);
        Assert.Equal(MidiConnectionState.Connected, harness.DeviceManager.OutputState);
        Assert.False(harness.ViewModel.HasOutputWarning);

        // Fault path: arm MMRESULT send failure (MMSYSERR_NODRIVER = 6) with Error state and unplug/loss of output port.
        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.Output.ClearRecorded();
        harness.Output.SetDevices();
        harness.Output.ArmSendFailure(
            mmResult: 6u,
            stateOnFailure: MidiConnectionState.Error,
            errorMessage: "MIDI output 'Roland FP-10' failed (MMSYSERR_NODRIVER); using PCM metronome fallback.",
            afterSuccessCount: 0);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        for (int i = 0; i < 6; i++)
        {
            harness.StepAndPump(120.0);
        }

        Assert.True(harness.Output.FailedSendCount >= 1);
        Assert.Equal(6u, harness.Output.LastFailedMmResult);
        Assert.Equal(MidiConnectionState.Error, harness.DeviceManager.OutputState);
        Assert.False(string.IsNullOrWhiteSpace(harness.DeviceManager.WarningMessage));
        Assert.True(harness.ViewModel.HasOutputWarning);
        Assert.Contains("fallback", harness.ViewModel.OutputWarningText, StringComparison.OrdinalIgnoreCase);
        Assert.True(harness.ClickPlayer.PlayCount >= 1);

        if (OperatingSystem.IsWindows())
        {
            using var wavePlayer = new WinMmWaveClickPlayer();
            wavePlayer.PlayClick(isDownbeat: true);
        }
    }

    [AvaloniaFact]
    public void T1_R4_02_P1_3_HotplugIndexShift_UpdatesInputOutputIndicesAndComboBoxSelectionsWithoutReopening()
    {
        MidiDeviceInfo initialFp10 = FaultyMidiMocks.CreateRolandFp10Info(deviceIndex: 0, name: "Roland FP-10");
        using var harness = R4MainHarness.Create(
            "t1_r4_02",
            initialInputInfos: [initialFp10],
            initialOutputInfos: [initialFp10]);

        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            ComboBox? headerInputCombo = window.FindControl<ComboBox>("InputDeviceComboBox");
            SettingsView? settingsView = window.FindControl<SettingsView>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            ComboBox? settingsInputCombo = settingsView!.FindControl<ComboBox>("SettingsInputDeviceComboBox");
            ComboBox? settingsOutputCombo = settingsView.FindControl<ComboBox>("SettingsOutputDeviceComboBox");
            Assert.NotNull(headerInputCombo);
            Assert.NotNull(settingsInputCombo);
            Assert.NotNull(settingsOutputCombo);

            Assert.Equal(0, harness.DeviceManager.CurrentInputDevice?.DeviceIndex);
            Assert.Equal(0, harness.DeviceManager.CurrentOutputDevice?.DeviceIndex);
            Assert.Equal(0, (headerInputCombo!.SelectedItem as MidiDeviceOption)?.DeviceIndex);
            Assert.Equal(0, (settingsInputCombo!.SelectedItem as MidiDeviceOption)?.DeviceIndex);
            Assert.Equal(0, (settingsOutputCombo!.SelectedItem as MidiDeviceOption)?.DeviceIndex);

            int opensInBefore = harness.Input.OpenCount;
            int opensOutBefore = harness.Output.OpenCount;
            int closesInBefore = harness.Input.CloseCount;
            int closesOutBefore = harness.Output.CloseCount;

            var loopback = new MidiDeviceInfo(0, "Virtual Loopback MIDI", false, 0x1234, 0x0001, 0x0100);
            MidiDeviceInfo shiftedFp10 = FaultyMidiMocks.CreateRolandFp10Info(deviceIndex: 1, name: "Roland FP-10");
            harness.Input.ShiftDevices(loopback, shiftedFp10);
            harness.Output.SetDeviceInfos(loopback, shiftedFp10);

            harness.DeviceManager.RefreshDevices();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(MidiConnectionState.Connected, harness.DeviceManager.InputState);
            Assert.Equal(MidiConnectionState.Connected, harness.DeviceManager.OutputState);
            Assert.Equal(1, harness.DeviceManager.CurrentInputDevice?.DeviceIndex);
            Assert.Equal(1, harness.DeviceManager.CurrentOutputDevice?.DeviceIndex);
            Assert.Equal(1, harness.InputAdapter.CurrentDevice?.DeviceIndex);
            Assert.Equal(1, harness.OutputAdapter.CurrentDevice?.DeviceIndex);
            Assert.Equal(opensInBefore, harness.Input.OpenCount);
            Assert.Equal(opensOutBefore, harness.Output.OpenCount);
            Assert.Equal(closesInBefore, harness.Input.CloseCount);
            Assert.Equal(closesOutBefore, harness.Output.CloseCount);

            Assert.Equal(1, (headerInputCombo.SelectedItem as MidiDeviceOption)?.DeviceIndex);
            Assert.Equal(1, (settingsInputCombo.SelectedItem as MidiDeviceOption)?.DeviceIndex);
            Assert.Equal(1, (settingsOutputCombo.SelectedItem as MidiDeviceOption)?.DeviceIndex);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void T1_R4_03_P2_10_RolandFp10DualAndTwinPiano_GradesOnceHoldsActiveKeyUntilBothRelease()
    {
        using var temp = new IsolatedTempDir("t1_r4_03");
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(temp.RootPath);

        using var input = new SlowFaultyMidiInput();
        using var output = new FaultyMidiOutput();
        input.SetDevices("Roland FP-10");
        output.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        // Two C4 (60) quarter notes: Note 1 at 200ms (delta 192 ticks @ 120 BPM/480ppqn -> 200ms), Note 2 at 800ms.
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 90)),   // tick 192 = 200 ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),      // tick 384 = 400 ms
                (384, MidiFixtureBuilder.NoteOn(0, 60, 90)),   // tick 768 = 800 ms
                (192, MidiFixtureBuilder.NoteOff(0, 60)),      // tick 960 = 1000 ms
                (960, MidiFixtureBuilder.TrackName("Pad"))));

        string midiPath = temp.WriteBytes("dual_twin_test.mid", midiBytes);
        SongImportResult import = new MidiFileImporter().Import(midiPath);
        Assert.True(import.IsSuccess, import.ErrorMessage);

        var engine = new PracticeEngine(clock, manager.InputQueue, null, settingsStore.Load());
        engine.LoadSong(import.Song!);
        engine.SetCountInEnabled(false);
        engine.SetMode(PracticeMode.PlayAlong);

        // Positive control: single-channel note grades cleanly and releases immediately on Ch 0 NoteOff.
        engine.Play();
        clock.AdvanceMs(200.0);
        input.EmitNoteOn(clock.NowTicks, 60, 90, channel: 0);
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        input.EmitNoteOff(clock.NowTicks, 60, channel: 0);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);

        // Dual layer: simultaneous NoteOn on Ch 0 + Ch 1 within <= 30ms; Ch 0 releases first while Ch 1 holds.
        engine.Stop();
        clock.AdvanceMs(50.0);
        engine.Play();

        clock.AdvanceMs(200.0);
        input.EmitNoteOn(clock.NowTicks, 60, 90, channel: 0);
        clock.AdvanceMs(2.0);
        input.EmitNoteOn(clock.NowTicks, 60, 88, channel: 1);
        engine.Update(clock.NowTicks);

        Assert.Equal(1, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // Premature Ch 0 NoteOff must NOT release key while Ch 1 remains held.
        input.EmitNoteOff(clock.NowTicks, 60, channel: 0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // Releasing Ch 1 clears active key.
        input.EmitNoteOff(clock.NowTicks, 60, channel: 1);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);

        // Twin Piano (> 30ms independent strike): restart, hold Ch 0 on Note 1 (200ms), then strike Ch 1 at 800ms (> 30ms later).
        engine.Stop();
        clock.AdvanceMs(50.0);
        engine.Play();

        clock.AdvanceMs(200.0);
        input.EmitNoteOn(clock.NowTicks, 60, 90, channel: 0);
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.PerfectCount);

        clock.AdvanceMs(600.0); // 800ms song time, > 30ms DualLayerDuplicateWindowMs while Ch 0 still held
        input.EmitNoteOn(clock.NowTicks, 60, 90, channel: 1);
        engine.Update(clock.NowTicks);

        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        input.EmitNoteOff(clock.NowTicks, 60, channel: 0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        input.EmitNoteOff(clock.NowTicks, 60, channel: 1);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);

        // Wait mode Dual layer: Ch 0 + Ch 1 within 2ms satisfies Wait chord without counting Ch 1 as Wrong Note.
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        clock.AdvanceMs(50.0);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        clock.AdvanceMs(10.0);
        input.EmitNoteOn(clock.NowTicks, 60, 90, channel: 0);
        clock.AdvanceMs(2.0);
        input.EmitNoteOn(clock.NowTicks, 60, 88, channel: 1);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
    }

    [AvaloniaFact]
    public void T1_R4_04_P2_12_IdenticalNameDevices_DisambiguatesHardwareIdsAndOrdinalsAcrossShiftAndUnplug()
    {
        // Part A: Identical Name with distinct wMid/wPid.
        (MidiDeviceInfo id1, MidiDeviceInfo id2) = FaultyMidiMocks.CreateIdenticalNameDeviceInfos(
            name: "USB MIDI Interface",
            firstIndex: 0,
            secondIndex: 1,
            manufacturerId: 0x0582,
            firstProductId: 0x0101,
            secondProductId: 0x0102);

        using var harness = R4MainHarness.Create(
            "t1_r4_04a",
            initialInputInfos: [id1, id2],
            initialOutputInfos: [id1, id2]);

        Assert.True(harness.DeviceManager.SelectInputDevice(1, out string? err));
        Assert.Null(err);
        Assert.Equal((ushort)0x0102, harness.DeviceManager.CurrentInputDevice?.ProductId);

        var loopback = new MidiDeviceInfo(0, "Virtual Loopback MIDI", false, 0x1111, 0x0001, 0x0100);
        MidiDeviceInfo shiftedId1 = id1 with
        {
            DeviceIndex = 1
        };
        MidiDeviceInfo shiftedId2 = id2 with
        {
            DeviceIndex = 2
        };
        harness.Input.ShiftDevices(loopback, shiftedId1, shiftedId2);
        harness.DeviceManager.RefreshDevices();

        Assert.Equal(MidiConnectionState.Connected, harness.DeviceManager.InputState);
        Assert.Equal(2, harness.DeviceManager.CurrentInputDevice?.DeviceIndex);
        Assert.Equal((ushort)0x0102, harness.DeviceManager.CurrentInputDevice?.ProductId);

        // Unplugging 0x0102 while 0x0101 remains must disconnect rather than hijacking 0x0101.
        harness.Input.ShiftDevices(loopback, shiftedId1);
        harness.DeviceManager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, harness.DeviceManager.InputState);
        Assert.Null(harness.DeviceManager.CurrentInputDevice);

        // Part B: Identical hardware IDs -> DuplicateOrdinal "(#2)" UI display & unplug protection.
        (MidiDeviceInfo dup1, MidiDeviceInfo dup2) = FaultyMidiMocks.CreateIdenticalHardwareDuplicatePair(
            name: "USB MIDI Interface",
            firstIndex: 0,
            secondIndex: 1);

        using var dupHarness = R4MainHarness.Create(
            "t1_r4_04b",
            initialInputInfos: [dup1, dup2],
            initialOutputInfos: [dup1, dup2]);

        MainWindow window = dupHarness.CreateWindow();
        try
        {
            dupHarness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            SettingsView? settingsView = window.FindControl<SettingsView>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            ComboBox? settingsInputCombo = settingsView!.FindControl<ComboBox>("SettingsInputDeviceComboBox");
            Assert.NotNull(settingsInputCombo);
            Assert.Equal(2, dupHarness.ViewModel.InputDeviceOptions.Count);
            Assert.Equal("USB MIDI Interface", dupHarness.ViewModel.InputDeviceOptions[0].DisplayName);
            Assert.Equal("USB MIDI Interface (#2)", dupHarness.ViewModel.InputDeviceOptions[1].DisplayName);

            Assert.True(dupHarness.DeviceManager.SelectInputDevice(1, out string? dupErr));
            Assert.Null(dupErr);
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("USB MIDI Interface (#2)", dupHarness.ViewModel.InputBadgeText, StringComparison.Ordinal);
            Assert.Equal(1, (settingsInputCombo!.SelectedItem as MidiDeviceOption)?.DeviceIndex);

            // Unplugging #2 while #1 stays connected must NOT silently hijack #1.
            dupHarness.Input.ShiftDevices(dup1);
            dupHarness.DeviceManager.RefreshDevices();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(MidiConnectionState.Disconnected, dupHarness.DeviceManager.InputState);
            Assert.Null(dupHarness.DeviceManager.CurrentInputDevice);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R4_05_P2_13_MidSessionUnplug_DoesNotFalselyClaimKeyboardFallbackWhenDisabled()
    {
        using var harness = R4MainHarness.Create("t1_r4_05", initialDevices: ["Roland FP-10"]);

        Assert.True(harness.ViewModel.IsMidiInputConnected);
        Assert.False(harness.ViewModel.IsKeyboardPianoEnabled);

        harness.Input.SetDevices();
        harness.Input.SimulateMimClose(raiseOffThread: false);
        harness.DeviceManager.RefreshDevices();
        Dispatcher.UIThread.RunJobs();

        Assert.False(harness.ViewModel.IsMidiInputConnected);
        Assert.False(harness.ViewModel.IsKeyboardPianoEnabled);
        Assert.Equal("No MIDI piano connected.", harness.DeviceManager.StatusMessage);
        Assert.DoesNotContain("keyboard fallback", harness.ViewModel.StatusText, StringComparison.OrdinalIgnoreCase);

        // Positive control: explicitly enabling keyboard fallback displays the suffix, and disabling removes it.
        harness.ViewModel.ToggleKeyboardPianoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(harness.ViewModel.IsKeyboardPianoEnabled);
        Assert.Contains("computer keyboard fallback active", harness.ViewModel.StatusText, StringComparison.OrdinalIgnoreCase);

        harness.ViewModel.ToggleKeyboardPianoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(harness.ViewModel.IsKeyboardPianoEnabled);
        Assert.DoesNotContain("keyboard fallback", harness.ViewModel.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T1_R4_06_P3_3_Cc123Cc120PerChannelClear_HalfPedal1To63_AndSyncChurnZero()
    {
        using var harness = R4MainHarness.Create("t1_r4_06", initialDevices: ["Roland FP-10"]);
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        // 1. CC 123 (All Notes Off) & CC 120 (All Sound Off) clear active input keys per-channel.
        harness.Clock.AdvanceMs(10.0);
        harness.Input.EmitNoteOn(harness.Clock.NowTicks, 60, 90, channel: 0);
        harness.Input.EmitNoteOn(harness.Clock.NowTicks, 60, 90, channel: 1);
        harness.Input.EmitNoteOn(harness.Clock.NowTicks, 64, 90, channel: 0);
        harness.StepAndPump(5.0);

        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[64]);

        harness.Input.EmitControlChange(harness.Clock.NowTicks, MidiInputEvent.AllNotesOffControllerNumber, 0, channel: 0);
        harness.StepAndPump(5.0);
        Assert.False(harness.Engine.Snapshot.ActiveInputKeys[64]);
        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]); // Ch 1 still holds 60

        harness.Input.EmitControlChange(harness.Clock.NowTicks, MidiInputEvent.AllSoundOffControllerNumber, 0, channel: 1);
        harness.StepAndPump(5.0);
        Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);

        // 2. CC 64 half-pedal (1..63) vs engaged sustain (>= 64).
        harness.Input.EmitSustain(harness.Clock.NowTicks, 42, channel: 0);
        Assert.False(harness.DeviceManager.InputQueue.IsSustainPressed);
        Assert.Equal(42, harness.DeviceManager.InputQueue.SustainPedalValue);
        Assert.True(harness.DeviceManager.InputQueue.IsHalfPedalActive);
        harness.StepAndPump(5.0);
        Assert.False(harness.Engine.Snapshot.IsSustainPressed);
        Assert.Equal(42, harness.Engine.Snapshot.SustainPedalValue);
        Assert.True(harness.Engine.Snapshot.IsHalfPedalActive);

        harness.Input.EmitSustain(harness.Clock.NowTicks, 63, channel: 0);
        harness.StepAndPump(5.0);
        Assert.False(harness.Engine.Snapshot.IsSustainPressed);
        Assert.True(harness.Engine.Snapshot.IsHalfPedalActive);

        harness.Input.EmitSustain(harness.Clock.NowTicks, 64, channel: 0);
        harness.StepAndPump(5.0);
        Assert.True(harness.Engine.Snapshot.IsSustainPressed);
        Assert.False(harness.Engine.Snapshot.IsHalfPedalActive);

        // 3. Non-64/120/123 idle CCs (ModWheel CC 1, Volume CC 7, ResetAll CC 121) must be filtered.
        Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, PackShortMidi(0xB0, 1, 64)));
        Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, PackShortMidi(0xB0, 7, 100)));
        Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, PackShortMidi(0xB0, 121, 0)));

        // 4. SyncDeviceState / SyncFromDevices produces zero CollectionChanged churn when devices are unchanged.
        int collectionChanges = 0;
        NotifyCollectionChangedEventHandler onChanged = (_, _) => Interlocked.Increment(ref collectionChanges);
        harness.ViewModel.InputDeviceOptions.CollectionChanged += onChanged;
        harness.ViewModel.Settings.InputDeviceOptions.CollectionChanged += onChanged;
        harness.ViewModel.Settings.OutputDeviceOptions.CollectionChanged += onChanged;

        for (int i = 0; i < 10; i++)
        {
            harness.DeviceManager.RefreshDevices();
            harness.ViewModel.Settings.SyncFromDevices();
            Dispatcher.UIThread.RunJobs();
        }

        Assert.Equal(0, collectionChanges);
    }

    private sealed class FaultyMidiInputAdapter : IMidiInput, IMidiDeviceIndexUpdatable
    {
        private readonly SlowFaultyMidiInput _inner;
        private MidiDeviceInfo? _overriddenDevice;

        public FaultyMidiInputAdapter(SlowFaultyMidiInput inner)
        {
            _inner = inner;
            _inner.StateChanged += OnInnerStateChanged;
        }

        public event Action<MidiInputEvent>? MessageReceived
        {
            add => _inner.MessageReceived += value;
            remove => _inner.MessageReceived -= value;
        }

        public event Action<MidiConnectionState, string?>? StateChanged
        {
            add => _inner.StateChanged += value;
            remove => _inner.StateChanged -= value;
        }

        public MidiConnectionState State => _inner.State;

        public MidiDeviceInfo? CurrentDevice => _overriddenDevice ?? _inner.CurrentDevice;

        public IReadOnlyList<MidiDeviceInfo> GetDevices() => _inner.GetDevices();

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            _overriddenDevice = null;
            return _inner.Open(deviceIndex, out errorMessage);
        }

        public void Close()
        {
            _overriddenDevice = null;
            _inner.Close();
        }

        public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
            => _overriddenDevice = updatedDevice;

        public void Dispose()
        {
            _inner.StateChanged -= OnInnerStateChanged;
            _overriddenDevice = null;
            _inner.Dispose();
        }

        private void OnInnerStateChanged(MidiConnectionState state, string? message)
        {
            if (state is MidiConnectionState.Disconnected or MidiConnectionState.Error)
            {
                _overriddenDevice = null;
            }
        }
    }

    private sealed class FaultyMidiOutputAdapter : IMidiOutput, IMidiOutputStatusNotifier, IMidiDeviceIndexUpdatable
    {
        private readonly FaultyMidiOutput _inner;
        private MidiDeviceInfo? _overriddenDevice;

        public FaultyMidiOutputAdapter(FaultyMidiOutput inner)
        {
            _inner = inner;
            _inner.StateChanged += OnInnerStateChanged;
        }

        public event Action<MidiConnectionState, string?>? StateChanged
        {
            add => _inner.StateChanged += value;
            remove => _inner.StateChanged -= value;
        }

        public MidiConnectionState State => _inner.State;

        public MidiDeviceInfo? CurrentDevice => _overriddenDevice ?? _inner.CurrentDevice;

        public IReadOnlyList<MidiDeviceInfo> GetDevices() => _inner.GetDevices();

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            _overriddenDevice = null;
            return _inner.Open(deviceIndex, out errorMessage);
        }

        public void SendNoteOn(int channel, int note, int velocity) => _inner.SendNoteOn(channel, note, velocity);
        public void SendNoteOff(int channel, int note) => _inner.SendNoteOff(channel, note);
        public void SendControlChange(int channel, int controller, int value) => _inner.SendControlChange(channel, controller, value);
        public void SendAllNotesOff() => _inner.SendAllNotesOff();

        public void Close()
        {
            _overriddenDevice = null;
            _inner.Close();
        }

        public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
            => _overriddenDevice = updatedDevice;

        public void Dispose()
        {
            _inner.StateChanged -= OnInnerStateChanged;
            _overriddenDevice = null;
            _inner.Dispose();
        }

        private void OnInnerStateChanged(MidiConnectionState state, string? message)
        {
            if (state is MidiConnectionState.Disconnected or MidiConnectionState.Error)
            {
                _overriddenDevice = null;
            }
        }
    }

    private sealed class R4MainHarness : IDisposable
    {
        private R4MainHarness(
            IsolatedTempDir tempDir,
            FakePracticeClock clock,
            SlowFaultyMidiInput input,
            FaultyMidiOutput output,
            FaultyMidiInputAdapter inputAdapter,
            FaultyMidiOutputAdapter outputAdapter,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            RecordingMetronomeClickPlayer clickPlayer,
            MainViewModel viewModel)
        {
            TempDir = tempDir;
            Clock = clock;
            Input = input;
            Output = output;
            InputAdapter = inputAdapter;
            OutputAdapter = outputAdapter;
            DeviceManager = deviceManager;
            Engine = engine;
            ClickPlayer = clickPlayer;
            ViewModel = viewModel;
        }

        public IsolatedTempDir TempDir
        {
            get;
        }
        public FakePracticeClock Clock
        {
            get;
        }
        public SlowFaultyMidiInput Input
        {
            get;
        }
        public FaultyMidiOutput Output
        {
            get;
        }
        public FaultyMidiInputAdapter InputAdapter
        {
            get;
        }
        public FaultyMidiOutputAdapter OutputAdapter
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

        public static R4MainHarness Create(
            string prefix,
            string[]? initialDevices = null,
            MidiDeviceInfo[]? initialInputInfos = null,
            MidiDeviceInfo[]? initialOutputInfos = null)
        {
            var tempDir = new IsolatedTempDir(prefix);
            var clock = new FakePracticeClock();
            var settingsStore = new SettingsStore(tempDir.GetPath("Settings"));
            var libraryService = new LibraryService(tempDir.GetPath("Library"));
            var historyStore = new RunHistoryStore(tempDir.GetPath("History"), libraryService);

            var input = new SlowFaultyMidiInput();
            var output = new FaultyMidiOutput();

            if (initialInputInfos is not null)
            {
                input.SetDeviceInfos(initialInputInfos);
            }
            else if (initialDevices is not null)
            {
                input.SetDevices(initialDevices);
            }

            if (initialOutputInfos is not null)
            {
                output.SetDeviceInfos(initialOutputInfos);
            }
            else if (initialDevices is not null)
            {
                output.SetDevices(initialDevices);
            }

            var inputAdapter = new FaultyMidiInputAdapter(input);
            var outputAdapter = new FaultyMidiOutputAdapter(output);

            var deviceManager = new MidiDeviceManager(
                inputAdapter,
                outputAdapter,
                settingsStore,
                debounceDelay: TimeSpan.FromMilliseconds(10),
                enableBackgroundPolling: false,
                ownsDevices: false);

            var engine = new PracticeEngine(
                clock: clock,
                inputQueue: deviceManager.InputQueue,
                midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
                settings: settingsStore.Load(),
                runHistoryStore: historyStore,
                libraryService: libraryService);

            var clickPlayer = new RecordingMetronomeClickPlayer();
            var vm = new MainViewModel(
                libraryService,
                settingsStore,
                historyStore,
                deviceManager,
                engine,
                clock,
                new KeyboardMidiMapper(clock),
                clickPlayer);

            return new R4MainHarness(
                tempDir,
                clock,
                input,
                output,
                inputAdapter,
                outputAdapter,
                deviceManager,
                engine,
                clickPlayer,
                vm);
        }

        public MainWindow CreateWindow(double width = 1280, double height = 720)
        {
            var window = new MainWindow
            {
                DataContext = ViewModel,
                Width = width,
                Height = height
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            return window;
        }

        public void ImportSample(string sampleFileName)
        {
            int count = ViewModel.Library.ImportFiles([E2ERepoPaths.GetSamplePath(sampleFileName)]);
            Assert.Equal(1, count);
            ViewModel.Library.SelectedSong = ViewModel.Library.Songs[^1];
        }

        public void StepAndPump(double advanceMs = 0.0)
        {
            if (advanceMs > 0.0)
            {
                Clock.AdvanceMs(advanceMs);
            }

            ViewModel.StepFrame(Clock.NowTicks);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            ClickPlayer.Dispose();
            DeviceManager.Dispose();
            OutputAdapter.Dispose();
            InputAdapter.Dispose();
            TempDir.Dispose();
        }
    }
}
