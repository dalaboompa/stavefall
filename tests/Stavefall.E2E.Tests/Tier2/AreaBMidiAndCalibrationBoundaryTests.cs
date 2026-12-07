using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaBMidiAndCalibrationBoundaryTests
{
    private static uint PackShortMidi(byte status, byte data1, byte data2)
        => (uint)(status | (data1 << 8) | (data2 << 16));

    [Fact]
    public void T2_B_01_PortBusy_PreservesBusyStateAcrossRefreshClearsOnUnplugAndRetriesWhenFreed()
    {
        using var temp = new IsolatedTempDir("t2_b_01");
        var settingsStore = new SettingsStore(temp.RootPath);
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices("Roland FP-10");
        output.SetDevices("Roland FP-10");
        input.SetOpenFailure("Roland FP-10", MidiConnectionState.PortBusy,
            "MIDI input device 'Roland FP-10' is already in use by another application.");
        output.SetOpenFailure("Roland FP-10", MidiConnectionState.PortBusy,
            "MIDI output device 'Roland FP-10' is already in use by another application.");

        using var manager = new MidiDeviceManager(input, output, settingsStore);

        Assert.Equal(MidiConnectionState.PortBusy, manager.InputState);
        Assert.Equal(MidiConnectionState.PortBusy, manager.OutputState);
        Assert.Contains("already in use", manager.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Refresh while device remains attached and busy must preserve PortBusy without retrying Open.
        int opensBeforeRefresh = input.OpenCount;
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.PortBusy, manager.InputState);
        Assert.Equal(opensBeforeRefresh, input.OpenCount);

        // Unplugging the busy device clears PortBusy.
        input.SetDevices([]);
        output.SetDevices([]);
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);

        // Replug while still busy -> PortBusy again; freeing port allows RetryConnection() to succeed.
        input.SetDevices("Roland FP-10");
        output.SetDevices("Roland FP-10");
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.PortBusy, manager.InputState);

        input.ClearOpenFailure("Roland FP-10");
        output.ClearOpenFailure("Roland FP-10");
        Assert.True(manager.RetryConnection());
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);
    }

    [Fact]
    public async Task T2_B_02_HotplugDisconnect_ClearsQueueSurvivesIndexShiftCoalescesBounceAndRespectsManualDisconnect()
    {
        using var temp = new IsolatedTempDir("t2_b_02");
        var settingsStore = new SettingsStore(temp.RootPath);
        var clock = new FakePracticeClock();

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices("Roland FP-10");
        output.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(40));

        // 1. Emit active note + sustain pedal into queue, then verify WinMM DeviceIndex shift does not drop connection.
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0x90, 60, 100)));
        Assert.True(input.EmitRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 127)));
        Assert.Equal(2, manager.InputQueue.Count);
        Assert.True(manager.InputQueue.IsSustainPressed);

        int closesBeforeShift = input.CloseCount;
        input.SetDeviceInfos(
            new MidiDeviceInfo(0, "Virtual Loopback MIDI", false),
            new MidiDeviceInfo(1, "Roland FP-10", true));
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(closesBeforeShift, input.CloseCount);

        // 2. Disconnect mid-session clears InputQueue and sustain state.
        input.SetDeviceInfos(new MidiDeviceInfo(0, "Virtual Loopback MIDI", false));
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.True(manager.InputQueue.IsEmpty);
        Assert.False(manager.InputQueue.IsSustainPressed);

        // 3. Rapid NotifyDeviceChanged() bounce coalesces and auto-reconnects when FP-10 returns.
        int devicesChangedEvents = 0;
        var reconnectedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.DevicesChanged += () => Interlocked.Increment(ref devicesChangedEvents);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Connected && manager.CurrentInputDevice?.Name == "Roland FP-10")
            {
                reconnectedSignal.TrySetResult(true);
            }
        };

        for (int i = 0; i < 6; i++)
        {
            if (i % 2 == 0)
            {
                input.SetDevices("Virtual Loopback MIDI");
            }
            else
            {
                input.SetDevices("Virtual Loopback MIDI", "Roland FP-10");
            }

            manager.NotifyDeviceChanged();
        }

        Task completed = await Task.WhenAny(reconnectedSignal.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(reconnectedSignal.Task, completed);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);
        Assert.InRange(devicesChangedEvents, 1, 2);

        // 4. Manual DisconnectInput() suppresses auto-reconnect on RefreshDevices() until RetryConnection().
        manager.DisconnectInput();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);

        Assert.True(manager.RetryConnection());
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
    }

    [Fact]
    public void T2_B_03_ZeroDevicesAndMissingGsWavetableSynth_ProducesFriendlyWarningWithoutThrowing()
    {
        using var temp = new IsolatedTempDir("t2_b_03");
        var settingsStore = new SettingsStore(temp.RootPath);

        using var input = new MockMidiInput();
        using var output = new MockMidiOutput();
        input.SetDevices([]);
        output.SetDevices([]);

        using var manager = new MidiDeviceManager(input, output, settingsStore);

        Assert.Empty(manager.InputDevices);
        Assert.Empty(manager.OutputDevices);
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.Null(manager.WarningMessage);

        // Switching to GsWavetableSynth when absent must not throw and must explain clearly in WarningMessage.
        manager.SetOutputMode(MidiOutputMode.GsWavetableSynth);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, manager.OutputMode);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.False(string.IsNullOrWhiteSpace(manager.WarningMessage));
        Assert.Contains("GS Wavetable", manager.WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void T2_B_04_SustainThresholdBoundary_63vs64AcrossEventKindsAndQueueClearModes()
    {
        var clock = new FakePracticeClock();

        // Raw CC64 values via TryFromRawMessage (MidiEventKind.Sustain).
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 0), out MidiInputEvent raw0));
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 63), out MidiInputEvent raw63));
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 64), out MidiInputEvent raw64));
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, PackShortMidi(0xB0, 64, 127), out MidiInputEvent raw127));

        Assert.Equal(MidiEventKind.Sustain, raw0.Kind);
        Assert.False(raw0.IsSustainPressed);
        Assert.False(raw63.IsSustainPressed);
        Assert.True(raw64.IsSustainPressed);
        Assert.True(raw127.IsSustainPressed);

        // Direct MidiEventKind.ControlChange with controller 64 must obey identical threshold.
        var cc63 = new MidiInputEvent(clock.NowTicks, 0xB0, 64, 63, MidiEventKind.ControlChange);
        var cc64 = new MidiInputEvent(clock.NowTicks, 0xB0, 64, 64, MidiEventKind.ControlChange);
        Assert.True(cc63.IsSustain);
        Assert.False(cc63.IsSustainPressed);
        Assert.True(cc64.IsSustain);
        Assert.True(cc64.IsSustainPressed);

        var queue = new MidiInputQueue();
        queue.Enqueue(raw63);
        Assert.False(queue.IsSustainPressed);

        queue.Enqueue(cc64);
        Assert.True(queue.IsSustainPressed);

        // Clear(resetSustainState: false) empties queue but preserves sustain state.
        queue.Clear(resetSustainState: false);
        Assert.True(queue.IsEmpty);
        Assert.True(queue.IsSustainPressed);

        // Clear(resetSustainState: true) empties queue and clears sustain state.
        queue.Enqueue(raw127);
        queue.Clear(resetSustainState: true);
        Assert.True(queue.IsEmpty);
        Assert.False(queue.IsSustainPressed);
    }

    [Fact]
    public void T2_B_05_KeyboardMidiMapper_HandlesRepeatStormInvalidNamesOctaveShiftClampingAndReentrantReleaseAll()
    {
        var clock = new FakePracticeClock();
        var mapper = new KeyboardMidiMapper(clock);
        var emitted = new List<MidiInputEvent>();
        bool triggeredNestedRelease = false;

        mapper.MessageGenerated += evt =>
        {
            emitted.Add(evt);
            if (!triggeredNestedRelease && evt.IsNoteOff && evt.NoteNumber == 48)
            {
                triggeredNestedRelease = true;
                // Re-entrant ReleaseAll() inside MessageGenerated must not re-emit duplicate NoteOffs.
                IReadOnlyList<MidiInputEvent> nested = mapper.ReleaseAll();
                Assert.Empty(nested);
            }
        };

        // 1. OS key-repeat storm: repeated HandleKeyDown returns null and generates zero duplicates.
        MidiInputEvent? firstDown = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(firstDown);
        for (int i = 0; i < 10; i++)
        {
            Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.Z));
        }
        Assert.Equal(1, mapper.HeldNoteCount);
        Assert.Single(emitted);

        // 2. Unmapped and numeric-ordinal names must be rejected (e.g., "4" must NOT parse as enum ordinal C).
        Assert.False(KeyboardMidiMapper.TryParseKeyName(null, out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("   ", out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("Space", out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("F1", out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("1", out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("4", out _));
        Assert.False(KeyboardMidiMapper.TryParseKeyName("8", out _));

        // 3. Octave shift while key held: HandleKeyUp releases original pitch (48), not shifted pitch (60).
        int shifted = mapper.ShiftOctave(1);
        Assert.Equal(1, shifted);
        MidiInputEvent? released = mapper.HandleKeyUp(MidiKeyboardKey.Z);
        Assert.NotNull(released);
        Assert.True(released!.Value.IsNoteOff);
        Assert.Equal(48, released.Value.NoteNumber);
        Assert.Equal(0, mapper.HeldNoteCount);

        // 4. [0, 127] range clamping at extreme octave shifts.
        mapper.SetOctaveShift(KeyboardMidiMapper.MaxOctaveShift);
        Assert.False(mapper.TryGetMidiNote(MidiKeyboardKey.P, out int overMax));
        Assert.Equal(-1, overMax);
        Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.P));

        var lowMapper = new KeyboardMidiMapper(clock, baseOctave: -1);
        lowMapper.SetOctaveShift(KeyboardMidiMapper.MinOctaveShift);
        Assert.False(lowMapper.TryGetMidiNote(MidiKeyboardKey.Z, out int underMin));
        Assert.Equal(-1, underMin);
        Assert.Null(lowMapper.HandleKeyDown(MidiKeyboardKey.Z));

        // 5. Re-entrancy-safe ReleaseAll clears held notes + sustain before invoking MessageGenerated.
        emitted.Clear();
        triggeredNestedRelease = false;
        mapper.SetOctaveShift(0);
        Assert.NotNull(mapper.HandleKeyDown(MidiKeyboardKey.Z));
        Assert.NotNull(mapper.SetSustainHold(true));
        emitted.Clear();

        IReadOnlyList<MidiInputEvent> releaseEvents = mapper.ReleaseAll(releaseSustain: true);
        Assert.Equal(2, releaseEvents.Count);
        Assert.True(triggeredNestedRelease);
        Assert.Equal(0, mapper.HeldNoteCount);
        Assert.False(mapper.IsSustainPressed);
        Assert.Equal(2, emitted.Count);
    }

    [Fact]
    public void T2_B_06_LatencyCalibrator_EnforcesInsufficientTapsBounceGuardMadOutlierIdleCompleteAndReset()
    {
        var clock = new FakePracticeClock();
        var calibrator = new LatencyCalibrator(clock);

        // 1. Complete() when Idle fails safely without leaving Idle.
        LatencyCalibrationResult idleResult = calibrator.Complete();
        Assert.False(idleResult.IsSuccess);
        Assert.Equal(CalibrationState.Idle, calibrator.State);
        Assert.Equal(0.0, idleResult.OffsetMs);

        // 2. Insufficient taps (< minRequiredTaps) fails cleanly.
        const double beatMs = 600.0; // 100 BPM -> match window = 270 ms
        calibrator.Start(bpm: 100.0, leadInBeats: 4, targetBeats: 8, minRequiredTaps: 4);
        for (int i = 0; i < 3; i++)
        {
            clock.SetMs((4 + i) * beatMs + 15.0);
            Assert.True(calibrator.RecordTap());
        }

        LatencyCalibrationResult tooFew = calibrator.Complete();
        Assert.False(tooFew.IsSuccess);
        Assert.Equal(3, tooFew.MatchedTapCount);
        Assert.Equal(0.0, tooFew.OffsetMs);
        Assert.False(string.IsNullOrWhiteSpace(tooFew.FailureReason));

        // 3. Bounce guard (80 ms) + MAD outlier rejection (+240 ms outlier among +20 ms valid taps).
        Assert.Equal(0.0, calibrator.Reset());
        Assert.Equal(CalibrationState.Idle, calibrator.State);
        Assert.Equal(0, calibrator.MatchedTapCount);
        Assert.Equal(0, calibrator.UnmatchedTapCount);

        clock.SetMs(0.0);
        calibrator.Start(bpm: 100.0, leadInBeats: 4, targetBeats: 8, minRequiredTaps: 4);

        // Beat 0: +20 ms accepted, then +70 ms (50 ms delta < 80 ms bounce guard) rejected.
        clock.SetMs(4 * beatMs + 20.0);
        Assert.True(calibrator.RecordTap());
        clock.SetMs(4 * beatMs + 70.0);
        Assert.False(calibrator.RecordTap());
        Assert.Equal(1, calibrator.UnmatchedTapCount);

        // Beats 1..6 at +20 ms.
        for (int beat = 1; beat <= 6; beat++)
        {
            clock.SetMs((4 + beat) * beatMs + 20.0);
            Assert.True(calibrator.RecordTap());
        }

        // Beat 7: wild +240 ms outlier (inside 270 ms match window, so matched then rejected by MAD).
        clock.SetMs((4 + 7) * beatMs + 240.0);
        Assert.True(calibrator.RecordTap());

        LatencyCalibrationResult madResult = calibrator.Complete();
        Assert.True(madResult.IsSuccess);
        Assert.Equal(8, madResult.MatchedTapCount);
        Assert.Equal(1, madResult.RejectedOutlierCount);
        Assert.Equal(7, madResult.KeptTapCount);
        Assert.Equal(20.0, madResult.OffsetMs, precision: 1);

        Assert.Equal(0.0, calibrator.Reset());
        Assert.Equal(CalibrationState.Idle, calibrator.State);
    }

    [Fact]
    public void T2_E_06_SettingsStore_RecoversCorruptAndNullJsonAndNormalizesOutOfRangeFields()
    {
        using var temp = new IsolatedTempDir("t2_e_06");
        var store = new SettingsStore(temp.RootPath);

        // 1. Corrupt JSON recovery with .corrupt.*.bak backup.
        File.WriteAllText(store.SettingsFilePath, "{ not valid json !!!");
        AppSettings fromCorrupt = store.Load();
        Assert.Equal(AppSettings.DefaultTheme, fromCorrupt.Theme);
        Assert.Equal(50, fromCorrupt.PerfectMs);
        string[] corruptBackups = Directory.GetFiles(temp.RootPath, "settings.json.corrupt.*.bak");
        Assert.Single(corruptBackups);

        // 2. JSON literal "null" recovery with .corrupt.*.bak backup.
        File.WriteAllText(store.SettingsFilePath, "null");
        AppSettings fromNull = store.Load();
        Assert.Equal(MidiOutputMode.BuiltInPiano, fromNull.OutputMode);
        Assert.Equal(2, Directory.GetFiles(temp.RootPath, "settings.json.corrupt.*.bak").Length);

        // 3. Normalization of NaN/Inf, inverted/negative timing windows, colors, and theme.
        AppSettings normalized = store.Save(new AppSettings
        {
            LatencyOffsetMs = double.NaN,
            FallSpeed = double.PositiveInfinity,
            PerfectMs = 120,
            GoodMs = 80,
            OkMs = -5,
            SplitPoint = 200,
            Theme = "NeonRainbow",
            RightHandColor = "not-a-hex",
            LeftHandColor = "#12ab34"
        });

        Assert.Equal(0.0, normalized.LatencyOffsetMs);
        Assert.Equal(1.0, normalized.FallSpeed);
        Assert.Equal(120, normalized.PerfectMs);
        Assert.Equal(120, normalized.GoodMs);
        Assert.Equal(120, normalized.OkMs);
        Assert.True(normalized.PerfectMs <= normalized.GoodMs && normalized.GoodMs <= normalized.OkMs);
        Assert.Equal(127, normalized.SplitPoint);
        Assert.Equal(AppSettings.DefaultTheme, normalized.Theme);
        Assert.Equal(AppSettings.DefaultRightHandColor, normalized.RightHandColor);
        Assert.Equal("#12AB34", normalized.LeftHandColor);

        AppSettings lowerTheme = new AppSettings
        {
            Theme = "dark",
            FallSpeed = 0.01,
            LatencyOffsetMs = -9999.0,
            PerfectMs = -10,
            GoodMs = 0,
            OkMs = 10
        }.Normalize();

        Assert.Equal("Dark", lowerTheme.Theme);
        Assert.Equal(0.25, lowerTheme.FallSpeed);
        Assert.Equal(-500.0, lowerTheme.LatencyOffsetMs);
        Assert.Equal(1, lowerTheme.PerfectMs);
        Assert.Equal(1, lowerTheme.GoodMs);
        Assert.Equal(10, lowerTheme.OkMs);
    }
}
