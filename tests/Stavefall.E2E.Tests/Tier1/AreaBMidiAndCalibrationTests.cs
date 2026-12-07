using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaBMidiAndCalibrationTests
{
    private static uint PackShortMidi(byte status, byte data1, byte data2)
        => (uint)(status | (data1 << 8) | (data2 << 16));

    [Fact]
    public void T1_B_01_DeviceEnumerationAndAutoSelect_PrioritizesSavedDeviceThenNeutralFirstPhysical()
    {
        using var temp = new IsolatedTempDir("t1_b_01");
        var settingsStore = new SettingsStore(temp.RootPath);
        settingsStore.Save(new AppSettings
        {
            OutputMode = MidiOutputMode.PianoMidiOut,
            LastInputDeviceName = "Generic USB MIDI",
            LastOutputDeviceName = "Generic USB MIDI"
        });

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices("Generic USB MIDI", "Roland Digital Piano", "Roland FP-10");
        output.SetDevices("Microsoft GS Wavetable Synth", "Generic USB MIDI", "Roland Digital Piano", "Roland FP-10");

        using var manager = new MidiDeviceManager(input, output, settingsStore);

        Assert.Equal(3, manager.InputDevices.Count);
        Assert.Equal(4, manager.OutputDevices.Count);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.NotNull(manager.CurrentInputDevice);
        Assert.NotNull(manager.CurrentOutputDevice);
        Assert.Equal("Generic USB MIDI", manager.CurrentInputDevice!.Name);
        Assert.Equal("Generic USB MIDI", manager.CurrentOutputDevice!.Name);
        Assert.Contains("Generic USB MIDI", manager.StatusMessage, StringComparison.Ordinal);

        // Without a saved device, neutral selection picks the single eligible physical device
        // and filters out virtual/loopback/synth ports regardless of manufacturer name.
        using var freshTemp = new IsolatedTempDir("t1_b_01_fresh");
        using var freshInput = new MockMidiInput();
        using var freshOutput = new MockMidiOutput();
        freshInput.SetDevices("loopMIDI Port", "Studio USB Keyboard");
        freshOutput.SetDevices("Microsoft GS Wavetable Synth", "Studio USB Keyboard");
        var freshStore = new SettingsStore(freshTemp.RootPath);
        freshStore.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        using var freshManager = new MidiDeviceManager(freshInput, freshOutput, freshStore);
        Assert.Equal("Studio USB Keyboard", freshManager.CurrentInputDevice?.Name);
        Assert.Equal("Studio USB Keyboard", freshManager.CurrentOutputDevice?.Name);

        // With multiple physical devices and no saved device, selection stays neutral (user chooses rather than biasing toward Roland/FP-10).
        MidiDeviceInfo[] candidates =
        [
            new MidiDeviceInfo(0, "Microsoft GS Wavetable Synth", false),
            new MidiDeviceInfo(1, "Generic USB MIDI", false),
            new MidiDeviceInfo(2, "Roland FP-10", true)
        ];

        MidiDeviceInfo? preferredSaved = MidiDeviceManager.SelectPreferredDevice(candidates, savedDeviceName: "Generic USB MIDI", excludeGsWavetable: true);
        Assert.Equal("Generic USB MIDI", preferredSaved?.Name);

        // Without a saved device, neutral selection picks the first eligible physical device (skips MS GS Wavetable, no Roland bias).
        MidiDeviceInfo? preferredNeutral = MidiDeviceManager.SelectPreferredDevice(candidates, savedDeviceName: null, excludeGsWavetable: true);
        Assert.Equal("Generic USB MIDI", preferredNeutral?.Name);

        // When a saved device is unplugged and multiple physical devices exist, selection returns null rather than guessing.
        MidiDeviceInfo? preferredMissingSaved = MidiDeviceManager.SelectPreferredDevice(candidates, savedDeviceName: "Disconnected Piano", excludeGsWavetable: true);
        Assert.Null(preferredMissingSaved);
    }

    [Fact]
    public void T1_B_02_SelectNonRolandDevice_PersistsAndAutoSelectsOnManagerRestart()
    {
        using var temp = new IsolatedTempDir("t1_b_02");
        var settingsStore = new SettingsStore(temp.RootPath);

        using (var input = new MockMidiInput())
        using (var output = new MockMidiOutput())
        {
            input.SetDevices("Synth A", "Synth B");
            output.SetDevices("Synth A", "Synth B");

            using var manager = new MidiDeviceManager(input, output, settingsStore);
            Assert.True(manager.SelectInputDevice(1, out string? inErr));
            Assert.Null(inErr);
            Assert.True(manager.SelectOutputDevice(1, out string? outErr));
            Assert.Null(outErr);
        }

        AppSettings persisted = settingsStore.Load();
        Assert.Equal("Synth B", persisted.LastInputDeviceName);
        Assert.Equal("Synth B", persisted.LastOutputDeviceName);

        using (var restartedInput = new MockMidiInput())
        using (var restartedOutput = new MockMidiOutput())
        {
            restartedInput.SetDevices("Synth A", "Synth B");
            restartedOutput.SetDevices("Synth A", "Synth B");

            using var restartedManager = new MidiDeviceManager(restartedInput, restartedOutput, new SettingsStore(temp.RootPath));
            Assert.Equal(MidiConnectionState.Connected, restartedManager.InputState);
            Assert.Equal(MidiConnectionState.Connected, restartedManager.OutputState);
            Assert.Equal("Synth B", restartedManager.CurrentInputDevice?.Name);
            Assert.Equal("Synth B", restartedManager.CurrentOutputDevice?.Name);
        }
    }

    [Fact]
    public void T1_B_03_MidiInputEventParsingAndQueue_NormalizesNoteOnZeroTracksSustainAndFiltersSystemRealtime()
    {
        using var temp = new IsolatedTempDir("t1_b_03");
        var settingsStore = new SettingsStore(temp.RootPath);
        var clock = new FakePracticeClock();

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices("Roland FP-10");
        output.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(input, output, settingsStore);

        // Filtered system messages must be ignored cleanly.
        Assert.False(MidiInputEvent.TryFromRawMessage(clock.NowTicks, PackShortMidi(0xF0, 0x7E, 0x7F), out _)); // SysEx
        Assert.False(MidiInputEvent.TryFromRawMessage(clock.NowTicks, 0x000000FEu, out _)); // Active Sensing
        Assert.False(MidiInputEvent.TryFromRawMessage(clock.NowTicks, 0x000000F8u, out _)); // MIDI Clock
        Assert.False(input.EmitRawMessage(clock.NowTicks, 0x000000F0u));
        Assert.False(input.EmitRawMessage(clock.NowTicks, 0x000000FEu));
        Assert.False(input.EmitRawMessage(clock.NowTicks, 0x000000F8u));
        Assert.True(manager.InputQueue.IsEmpty);

        // NoteOn(vel=90) -> NoteOn(vel=0) -> CC64=127 -> CC64=0.
        clock.AdvanceMs(10);
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0x90, 60, 90)));
        clock.AdvanceMs(50);
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0x90, 60, 0)));
        clock.AdvanceMs(10);
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 127)));
        Assert.True(manager.InputQueue.IsSustainPressed);
        clock.AdvanceMs(20);
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 0)));
        Assert.False(manager.InputQueue.IsSustainPressed);

        var drained = new List<MidiInputEvent>(8);
        int count = manager.InputQueue.DrainTo(drained);
        Assert.Equal(4, count);

        Assert.True(drained[0].IsNoteOn);
        Assert.False(drained[0].IsNoteOff);
        Assert.Equal(60, drained[0].NoteNumber);
        Assert.Equal(90, drained[0].Velocity);

        Assert.Equal(MidiEventKind.NoteOff, drained[1].Kind);
        Assert.True(drained[1].IsNoteOff);
        Assert.False(drained[1].IsNoteOn);
        Assert.Equal(60, drained[1].NoteNumber);

        Assert.True(drained[2].IsSustain);
        Assert.True(drained[2].IsSustainPressed);

        Assert.True(drained[3].IsSustain);
        Assert.False(drained[3].IsSustainPressed);
    }

    [Fact]
    public void T1_B_04_SetOutputMode_SwitchesAcrossBuiltInPianoMidiOutGsSynthAndNoneAndPersists()
    {
        using var temp = new IsolatedTempDir("t1_b_04");
        var settingsStore = new SettingsStore(temp.RootPath);

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices("USB Piano");
        output.SetDevices("USB Piano", MockMidiOutput.GsWavetableSynthName);

        using var manager = new MidiDeviceManager(input, output, settingsStore);

        // 1. Default BuiltInPiano leaves external MIDI output disconnected until selected.
        Assert.Equal(MidiOutputMode.BuiltInPiano, manager.OutputMode);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);

        // 2. Switch to PianoMidiOut -> opens physical MIDI output.
        manager.SetOutputMode(MidiOutputMode.PianoMidiOut);
        Assert.Equal(MidiOutputMode.PianoMidiOut, manager.OutputMode);
        Assert.Equal("USB Piano", manager.CurrentOutputDevice?.Name);
        output.SendNoteOn(0, 60, 100);
        Assert.Single(output.NoteOns);

        // 3. Switch to Microsoft GS Wavetable Synth.
        manager.SetOutputMode(MidiOutputMode.GsWavetableSynth);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, manager.OutputMode);
        Assert.Equal(MockMidiOutput.GsWavetableSynthName, manager.CurrentOutputDevice?.Name);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Null(manager.WarningMessage);
        Assert.True(output.AllNotesOffCount >= 1);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, settingsStore.Load().OutputMode);

        // 4. Switch to None -> SendAllNotesOff + Close + persist.
        int allOffBeforeNone = output.AllNotesOffCount;
        manager.SetOutputMode(MidiOutputMode.None);
        Assert.Equal(MidiOutputMode.None, manager.OutputMode);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.Null(manager.CurrentOutputDevice);
        Assert.True(output.AllNotesOffCount > allOffBeforeNone);
        Assert.Equal(MidiOutputMode.None, settingsStore.Load().OutputMode);

        // Sending while disconnected produces no output calls.
        int noteCountBefore = output.NoteOns.Count;
        output.SendNoteOn(0, 64, 90);
        Assert.Equal(noteCountBefore, output.NoteOns.Count);
    }

    [Fact]
    public void T1_B_05_KeyboardMidiMapper_CoversTwoOctavesKeyNamesSustainAndClockTimestamps()
    {
        var clock = new FakePracticeClock(initialTicks: 100_000);
        var mapper = new KeyboardMidiMapper(clock);
        var generated = new List<MidiInputEvent>();
        mapper.MessageGenerated += generated.Add;

        // Verify 2-octave bounds (C3=48 .. E5=76) and overlap (Comma == Q == C4=60).
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.Z, out int c3));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.Comma, out int c4Lower));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.Q, out int c4Upper));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.I, out int c5));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.P, out int e5));
        Assert.Equal(48, c3);
        Assert.Equal(60, c4Lower);
        Assert.Equal(60, c4Upper);
        Assert.Equal(72, c5);
        Assert.Equal(76, e5);

        // Standard key names and literal punctuation.
        Assert.True(KeyboardMidiMapper.TryParseKeyName("Z", out MidiKeyboardKey parsedZ) && parsedZ == MidiKeyboardKey.Z);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("OemComma", out MidiKeyboardKey parsedComma) && parsedComma == MidiKeyboardKey.Comma);
        Assert.True(KeyboardMidiMapper.TryParseKeyName(",", out MidiKeyboardKey parsedLitComma) && parsedLitComma == MidiKeyboardKey.Comma);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("OemPeriod", out MidiKeyboardKey parsedPeriod) && parsedPeriod == MidiKeyboardKey.Period);
        Assert.True(KeyboardMidiMapper.TryParseKeyName(".", out MidiKeyboardKey parsedLitPeriod) && parsedLitPeriod == MidiKeyboardKey.Period);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("Oem1", out MidiKeyboardKey parsedOem1) && parsedOem1 == MidiKeyboardKey.Semicolon);
        Assert.True(KeyboardMidiMapper.TryParseKeyName(";", out MidiKeyboardKey parsedLitSemi) && parsedLitSemi == MidiKeyboardKey.Semicolon);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("OemQuestion", out MidiKeyboardKey parsedSlash) && parsedSlash == MidiKeyboardKey.Slash);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("/", out MidiKeyboardKey parsedLitSlash) && parsedLitSlash == MidiKeyboardKey.Slash);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("D2", out MidiKeyboardKey parsedD2) && parsedD2 == MidiKeyboardKey.D2);
        Assert.True(KeyboardMidiMapper.TryParseKeyName("2", out MidiKeyboardKey parsedTwo) && parsedTwo == MidiKeyboardKey.D2);

        // KeyDown/KeyUp + clock timestamping.
        clock.AdvanceMs(25.0);
        long expectedDownTicks = clock.NowTicks;
        MidiInputEvent? down = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(down);
        Assert.True(down!.Value.IsNoteOn);
        Assert.Equal(48, down.Value.NoteNumber);
        Assert.Equal(expectedDownTicks, down.Value.TimestampTicks);
        Assert.Equal(1, mapper.HeldNoteCount);

        clock.AdvanceMs(120.0);
        long expectedUpTicks = clock.NowTicks;
        MidiInputEvent? up = mapper.HandleKeyUp(MidiKeyboardKey.Z);
        Assert.NotNull(up);
        Assert.True(up!.Value.IsNoteOff);
        Assert.Equal(48, up.Value.NoteNumber);
        Assert.Equal(expectedUpTicks, up.Value.TimestampTicks);
        Assert.Equal(0, mapper.HeldNoteCount);

        // Sustain hold and toggle.
        clock.AdvanceMs(10.0);
        MidiInputEvent? sustainOn = mapper.SetSustainHold(true);
        Assert.NotNull(sustainOn);
        Assert.True(sustainOn!.Value.IsSustainPressed);
        Assert.True(mapper.IsSustainPressed);

        // Calling SetSustainHold(true) again is a no-op.
        Assert.Null(mapper.SetSustainHold(true));

        MidiInputEvent sustainToggledOff = mapper.ToggleSustain();
        Assert.True(sustainToggledOff.IsSustain);
        Assert.False(sustainToggledOff.IsSustainPressed);
        Assert.False(mapper.IsSustainPressed);

        Assert.Equal(4, generated.Count);
    }

    [Fact]
    public void T1_B_06_LatencyCalibrator_MeasuresLateTapsAndPersistsAcrossSettingsRestart()
    {
        using var temp = new IsolatedTempDir("t1_b_06");
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);

        const double bpm = 100.0; // 600 ms/beat
        const double beatIntervalMs = 60_000.0 / bpm;
        const int leadInBeats = 4;
        const int targetBeats = 8;

        calibrator.Start(bpm: bpm, leadInBeats: leadInBeats, targetBeats: targetBeats, minRequiredTaps: 4);
        Assert.Equal(CalibrationState.LeadIn, calibrator.State);

        // Advance through 4 lead-in beats.
        clock.AdvanceMs(leadInBeats * beatIntervalMs);
        CalibrationProgress listeningProgress = calibrator.Update();
        Assert.Equal(CalibrationState.Listening, listeningProgress.State);
        Assert.False(listeningProgress.IsLeadIn);

        // Simulate 8 target taps each +32.0 ms late.
        for (int beat = 0; beat < targetBeats; beat++)
        {
            double beatTimeMs = (leadInBeats + beat) * beatIntervalMs + 32.0;
            clock.SetMs(beatTimeMs);
            Assert.True(calibrator.RecordTap());
        }

        LatencyCalibrationResult result = calibrator.Complete();
        Assert.True(result.IsSuccess);
        Assert.Null(result.FailureReason);
        Assert.Equal(8, result.MatchedTapCount);
        Assert.Equal(8, result.KeptTapCount);
        Assert.Equal(0, result.RejectedOutlierCount);
        Assert.Equal(32.0, result.OffsetMs, precision: 1);

        var store1 = new SettingsStore(temp.RootPath);
        AppSettings saved = store1.Save(store1.Load() with
        {
            LatencyOffsetMs = result.OffsetMs
        });
        Assert.Equal(32.0, saved.LatencyOffsetMs, precision: 1);

        var store2 = new SettingsStore(temp.RootPath);
        AppSettings reloaded = store2.Load();
        Assert.Equal(32.0, reloaded.LatencyOffsetMs, precision: 1);
    }

    [Fact]
    public void E2E_M2_WinMmDevices_EnumerationDoesNotThrowAndNegativeIndexFailsGracefully()
    {
        Assert.Contains("WinMM", MidiBackendInfo.BackendName, StringComparison.OrdinalIgnoreCase);

        using var winIn = new WinMmMidiInput();
        using var winOut = new WinMmMidiOutput();

        IReadOnlyList<MidiDeviceInfo> inDevices = winIn.GetDevices();
        IReadOnlyList<MidiDeviceInfo> outDevices = winOut.GetDevices();

        Assert.NotNull(inDevices);
        Assert.NotNull(outDevices);

        Assert.False(winIn.Open(-1, out string? inErr));
        Assert.Equal(MidiConnectionState.Error, winIn.State);
        Assert.False(string.IsNullOrWhiteSpace(inErr));

        Assert.False(winOut.Open(-1, out string? outErr));
        Assert.Equal(MidiConnectionState.Error, winOut.State);
        Assert.False(string.IsNullOrWhiteSpace(outErr));

        // Sending while closed must be a safe no-op.
        winOut.SendNoteOn(0, 60, 80);
        winOut.SendNoteOff(0, 60);
        winOut.SendControlChange(0, 64, 127);
        winOut.SendAllNotesOff();
    }
}
