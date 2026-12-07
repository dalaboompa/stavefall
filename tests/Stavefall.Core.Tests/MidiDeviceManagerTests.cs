using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public class MidiDeviceManagerTests : IDisposable
{
    private readonly string _tempDir;

    public MidiDeviceManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_DeviceMgrTests_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SelectPreferredDevice_PrioritizesSavedThenFirstEligibleNeutralDevice()
    {
        var devices = new List<MidiDeviceInfo>
        {
            new(0, "Yamaha USB MIDI", false),
            new(1, "Roland Digital Piano", true),
            new(2, "Roland FP-10", true)
        };

        // The user's saved choice always wins when it is plugged in.
        MidiDeviceInfo? saved = MidiDeviceManager.SelectPreferredDevice(devices, "roland fp-10");
        Assert.Equal("Roland FP-10", saved?.Name);

        // Without a saved device, selection is neutral: the first eligible physical device connects (no Roland/FP-10 bias).
        Assert.Equal("Yamaha USB MIDI", MidiDeviceManager.SelectPreferredDevice(devices, savedDeviceName: null)?.Name);

        // When a saved device is unplugged and multiple candidates exist, never switch silently.
        Assert.Null(MidiDeviceManager.SelectPreferredDevice(devices, "Unplugged Piano"));

        // First launch with multiple non-Roland keyboards: the first eligible device connects.
        var genericOnly = new List<MidiDeviceInfo>
        {
            new(0, "Digital Piano-1", false),
            new(1, "Digital Piano-2", false)
        };
        Assert.Equal("Digital Piano-1", MidiDeviceManager.SelectPreferredDevice(genericOnly, savedDeviceName: null)?.Name);
        Assert.Null(MidiDeviceManager.SelectPreferredDevice(genericOnly, "Unplugged Piano"));

        // Saved device unplugged and exactly one candidate: use it.
        var singleYamaha = new List<MidiDeviceInfo> { new(0, "Yamaha USB MIDI", false) };
        Assert.Equal("Yamaha USB MIDI", MidiDeviceManager.SelectPreferredDevice(singleYamaha, "Unplugged Piano")?.Name);
    }

    [Theory]
    [InlineData("loopMIDI Port", true)]
    [InlineData("LoopBe Internal MIDI", true)]
    [InlineData("In From MIDI Yoke:  1", true)]
    [InlineData("Maple Midi Out: Port 1", true)]
    [InlineData("Microsoft GS Wavetable Synth", true)]
    [InlineData("VirtualMIDISynth #1", true)]
    [InlineData("Default App Loopback (A)", true)]
    [InlineData("", true)]
    [InlineData("Yamaha P-125", false)]
    [InlineData("Roland FP-10", false)]
    [InlineData("Kawai ES120 BLE MIDI", false)]
    public void IsVirtualOrLoopbackPort_DetectsVirtualDriversCaseInsensitively(string name, bool expectedVirtual)
    {
        Assert.Equal(expectedVirtual, MidiDeviceManager.IsVirtualOrLoopbackPort(name));
    }

    [Fact]
    public void SelectPreferredDevice_GenericFallback_SkipsSoftwareSynthAndLoopbackPorts()
    {
        var outputs = new List<MidiDeviceInfo>
        {
            new(0, "Microsoft GS Wavetable Synth", false),
            new(1, "Default App Loopback (A)", false),
            new(2, "CASIO USB-MIDI", false)
        };

        Assert.Equal("CASIO USB-MIDI", MidiDeviceManager.SelectPreferredDevice(outputs, savedDeviceName: null, excludeGsWavetable: true)?.Name);
        Assert.Equal("CASIO USB-MIDI", MidiDeviceManager.SelectPreferredDevice(outputs, "Unplugged Piano", excludeGsWavetable: true)?.Name);
        Assert.Null(MidiDeviceManager.SelectPreferredDevice([outputs[0], outputs[1]], savedDeviceName: null));
    }

    [Fact]
    public void Constructor_FirstLaunchWithNonRolandKeyboard_AutoConnectsAndPersistsIt()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Yamaha P-125", false));

        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Microsoft GS Wavetable Synth", false));
        output.Devices.Add(new MidiDeviceInfo(1, "Yamaha P-125", false));

        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        using var manager = new MidiDeviceManager(input, output, store);

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Yamaha P-125", manager.CurrentInputDevice?.Name);
        Assert.Equal("Yamaha P-125", manager.CurrentOutputDevice?.Name);
        Assert.Equal("Yamaha P-125", store.Load().LastInputDeviceName);
    }

    [Fact]
    public void Constructor_SavedDeviceUnplugged_UsesStandInWithoutOverwritingSavedChoice()
    {
        var store = new SettingsStore(_tempDir);
        store.Save(store.Load() with
        {
            LastInputDeviceName = "Kawai ES120"
        });

        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Yamaha P-125", false));
        using var manager = new MidiDeviceManager(input, new FakeMidiOutput(), store);

        Assert.Equal("Yamaha P-125", manager.CurrentInputDevice?.Name);
        Assert.Equal("Kawai ES120", store.Load().LastInputDeviceName);
    }

    [Fact]
    public void Constructor_SelectsFirstPhysicalDeviceNeutrallyAndPersistsLastUsedDevices()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "loopMIDI Port", false));
        input.Devices.Add(new MidiDeviceInfo(1, "USB MIDI Interface", false));
        input.Devices.Add(new MidiDeviceInfo(2, "FP-10", true));

        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Microsoft GS Wavetable Synth", false));
        output.Devices.Add(new MidiDeviceInfo(1, "USB MIDI Interface", false));
        output.Devices.Add(new MidiDeviceInfo(2, "FP-10", true));

        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        using var manager = new MidiDeviceManager(input, output, store);

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("USB MIDI Interface", manager.CurrentInputDevice?.Name);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal("USB MIDI Interface", manager.CurrentOutputDevice?.Name);

        AppSettings persisted = store.Load();
        Assert.Equal("USB MIDI Interface", persisted.LastInputDeviceName);
        Assert.Equal("USB MIDI Interface", persisted.LastOutputDeviceName);
        Assert.Equal(MidiOutputMode.PianoMidiOut, persisted.OutputMode);
    }

    [Fact]
    public void SetOutputMode_HandlesPianoGsWavetableAndNoneCleanly()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Microsoft GS Wavetable Synth", false));
        output.Devices.Add(new MidiDeviceInfo(1, "Roland FP-10", true));

        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        using var manager = new MidiDeviceManager(input, output, store);

        // Starts in PianoMidiOut -> selects Roland FP-10, excluding GS Synth.
        Assert.Equal("Roland FP-10", manager.CurrentOutputDevice?.Name);

        manager.SetOutputMode(MidiOutputMode.GsWavetableSynth);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, manager.OutputMode);
        Assert.Equal("Microsoft GS Wavetable Synth", manager.CurrentOutputDevice?.Name);
        Assert.Null(manager.WarningMessage);

        manager.SetOutputMode(MidiOutputMode.None);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.True(output.SendAllNotesOffCount > 0);
        Assert.Equal(MidiOutputMode.None, store.Load().OutputMode);

        // Missing GS Synth sets a warning without throwing.
        output.Devices.RemoveAll(d => d.Name.Contains("GS Wavetable", StringComparison.OrdinalIgnoreCase));
        manager.SetOutputMode(MidiOutputMode.GsWavetableSynth);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.False(string.IsNullOrWhiteSpace(manager.WarningMessage));

        // BuiltInPiano closes external MIDI out without opening physical hardware ports.
        manager.SetOutputMode(MidiOutputMode.PianoMidiOut);
        Assert.Equal("Roland FP-10", manager.CurrentOutputDevice?.Name);
        int notesOffBeforeBuiltIn = output.SendAllNotesOffCount;
        manager.SetOutputMode(MidiOutputMode.BuiltInPiano);
        Assert.Equal(MidiOutputMode.BuiltInPiano, manager.OutputMode);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
        Assert.Null(manager.CurrentOutputDevice);
        Assert.Null(manager.WarningMessage);
        Assert.True(output.SendAllNotesOffCount > notesOffBeforeBuiltIn);
    }

    [Fact]
    public void PortBusy_PreservedAcrossRefreshAndRecoversOnRetry()
    {
        var input = new FakeMidiInput { NextOpenPortBusy = true };
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(input, output, store);

        Assert.Equal(MidiConnectionState.PortBusy, manager.InputState);
        Assert.Contains("already in use", manager.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Refresh while still attached must preserve PortBusy rather than overwriting it.
        int opensBeforeRefresh = input.OpenCallCount;
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.PortBusy, manager.InputState);
        Assert.Equal(opensBeforeRefresh, input.OpenCallCount);

        // Retry once the competing app releases the port.
        input.NextOpenPortBusy = false;
        Assert.True(manager.RetryConnection());
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);
    }

    [Fact]
    public void Hotplug_UnplugAndReplugAtShiftedIndex_ReconnectsCleanly()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(input, output, store);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        // Unplug FP-10 while sustain was pressed -> disconnects and clears sustain state.
        input.Emit(new MidiInputEvent(100, 0xB0, 64, 127, MidiEventKind.Sustain));
        Assert.True(manager.InputQueue.IsSustainPressed);

        input.Devices.Clear();
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.False(manager.InputQueue.IsSustainPressed);

        // Another USB MIDI device plugs in at index 0, shifting FP-10 to index 1.
        input.Devices.Add(new MidiDeviceInfo(0, "Virtual MIDI Loop", false));
        input.Devices.Add(new MidiDeviceInfo(1, "Roland FP-10", true));
        manager.RefreshDevices();

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(1, manager.CurrentInputDevice?.DeviceIndex);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);

        // Unrelated device removed, shifting FP-10 back to index 0 -> remains connected without reopening!
        int opensBefore = input.OpenCallCount;
        input.Devices.RemoveAt(0);
        input.Devices[0] = new MidiDeviceInfo(0, "Roland FP-10", true);
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(opensBefore, input.OpenCallCount);
    }

    [Fact]
    public async Task NotifyDeviceChanged_DebouncesBurstsAndDisposeLeavesZeroOpenHandles()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var store = new SettingsStore(_tempDir);

        var manager = new MidiDeviceManager(
            input,
            output,
            store,
            debounceDelay: TimeSpan.FromMilliseconds(40));

        var firstRefreshCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int deviceChangedEvents = 0;
        manager.DevicesChanged += () =>
        {
            Interlocked.Increment(ref deviceChangedEvents);
            firstRefreshCompleted.TrySetResult(true);
        };

        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));

        // Burst of 5 PnP notifications should coalesce into a single refresh.
        for (int i = 0; i < 5; i++)
        {
            manager.NotifyDeviceChanged();
        }

        Task completed = await Task.WhenAny(firstRefreshCompleted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(firstRefreshCompleted.Task, completed);

        // Brief settle window to ensure no duplicate coalesced refresh fires.
        await Task.Delay(80);

        Assert.Equal(1, Volatile.Read(ref deviceChangedEvents));
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        manager.Dispose();

        Assert.True(input.IsDisposed);
        Assert.True(output.IsDisposed);
        Assert.Equal(0, input.OpenHandleBalance);
        Assert.Equal(0, output.OpenHandleBalance);
        Assert.True(output.SendAllNotesOffCount > 0);
    }

    [Fact]
    public void SelectOutputDevice_WhenAlreadyConnected_SendsAllNotesOffAndClosesPreviousBeforeOpeningNext()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        output.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        output.Devices.Add(new MidiDeviceInfo(2, "USB Audio MIDI", false));
        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var manager = new MidiDeviceManager(input, output, store);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal("Roland FP-10", manager.CurrentOutputDevice?.Name);
        Assert.Equal(1, output.OpenHandleBalance);

        int notesOffBeforeSwitch = output.SendAllNotesOffCount;
        Assert.True(manager.SelectOutputDevice(2, out string? switchErr));
        Assert.Null(switchErr);
        Assert.True(output.SendAllNotesOffCount > notesOffBeforeSwitch);
        Assert.Equal(1, output.OpenHandleBalance);
        Assert.Equal("USB Audio MIDI", manager.CurrentOutputDevice?.Name);

        int notesOffBeforeInvalid = output.SendAllNotesOffCount;
        Assert.False(manager.SelectOutputDevice(99, out string? invalidErr));
        Assert.False(string.IsNullOrWhiteSpace(invalidErr));
        Assert.True(output.SendAllNotesOffCount > notesOffBeforeInvalid);
        Assert.Equal(0, output.OpenHandleBalance);
        Assert.NotEqual(MidiConnectionState.Connected, manager.OutputState);
    }

    [Fact]
    public async Task BackgroundPolling_DetectsHotplugAndDisposesConcurrentlyWithoutThrowing()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        var connectedEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var manager = new MidiDeviceManager(
            input,
            output,
            store,
            debounceDelay: TimeSpan.FromMilliseconds(5),
            enableBackgroundPolling: true);

        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Connected)
            {
                connectedEvent.TrySetResult(true);
            }
        };

        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));

        Task completed = await Task.WhenAny(connectedEvent.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(connectedEvent.Task, completed);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        // Concurrent RefreshDevices + Dispose race must not throw or leak handles.
        var raceErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        Task refresher = Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                try
                {
                    manager.RefreshDevices();
                }
                catch (Exception ex)
                {
                    raceErrors.Enqueue(ex);
                }
            }
        });

        manager.Dispose();
        manager.Dispose();
        await refresher;

        Assert.Empty(raceErrors);
        Assert.Equal(0, input.OpenHandleBalance);
        Assert.Equal(0, output.OpenHandleBalance);
    }

    [Fact]
    public void DisconnectInput_SuppressesAutoReconnectAcrossRefreshDevicesUntilRetryOrSelect()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(input, output, store);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        manager.DisconnectInput();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Equal(0, input.OpenHandleBalance);

        // RefreshDevices must NOT auto-reconnect while manually disconnected.
        int opensBeforeRefresh = input.OpenCallCount;
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Equal(opensBeforeRefresh, input.OpenCallCount);

        // RetryConnection re-enables auto-connect.
        Assert.True(manager.RetryConnection());
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);
    }

    [Fact]
    public void EnsureInitialDevicesRefreshed_ReloadsSettingsBeforePersisting_DoesNotOverwriteUpdatedUserSettings()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));

        var store = new SettingsStore(_tempDir);
        AppSettings initialSettings = store.Save(new AppSettings
        {
            Theme = "System",
            FallSpeed = 1.0,
            OutputMode = MidiOutputMode.PianoMidiOut
        });

        using var manager = new MidiDeviceManager(
            input,
            output,
            store,
            initialSettings: initialSettings,
            deferInitialRefresh: true);

        Assert.False(manager.HasPerformedInitialRefresh);

        // User updates settings before the deferred background device refresh runs.
        store.Save(initialSettings with
        {
            Theme = "Dark",
            FallSpeed = 2.0
        });

        manager.EnsureInitialDevicesRefreshed();

        Assert.True(manager.HasPerformedInitialRefresh);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Roland FP-10", manager.CurrentInputDevice?.Name);

        AppSettings persisted = store.Load();
        Assert.Equal("Dark", persisted.Theme);
        Assert.Equal(2.0, persisted.FallSpeed);
        Assert.Equal("Roland FP-10", persisted.LastInputDeviceName);
        Assert.Equal("Roland FP-10", persisted.LastOutputDeviceName);
    }

    [Fact]
    public async Task ConcurrentSettingsUpdate_AndEnsureInitialDevicesRefreshed_PreserveAllUpdatesAcross200Iterations()
    {
        const int iterations = 200;

        for (int i = 0; i < iterations; i++)
        {
            string iterDir = Path.Combine(_tempDir, $"iter_{i}");
            var store = new SettingsStore(iterDir);
            AppSettings initial = store.Save(new AppSettings
            {
                Theme = "System",
                FallSpeed = 1.0,
                OutputMode = MidiOutputMode.PianoMidiOut,
                LastInputDeviceName = null,
                LastOutputDeviceName = null
            });

            var input = new FakeMidiInput();
            input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            var output = new FakeMidiOutput();
            output.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));

            using var manager = new MidiDeviceManager(
                input,
                output,
                store,
                initialSettings: initial,
                deferInitialRefresh: true);

            using var barrier = new Barrier(2);
            Task uiUpdateTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                store.Update(s => s with { Theme = "Dark", FallSpeed = 2.5 });
            });
            Task deviceRefreshTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                manager.EnsureInitialDevicesRefreshed();
            });

            await Task.WhenAll(uiUpdateTask, deviceRefreshTask);

            AppSettings persisted = store.Load();
            Assert.Equal("Dark", persisted.Theme);
            Assert.Equal(2.5, persisted.FallSpeed);
            Assert.Equal("Roland FP-10", persisted.LastInputDeviceName);
            Assert.Equal("Roland FP-10", persisted.LastOutputDeviceName);
        }
    }
}
