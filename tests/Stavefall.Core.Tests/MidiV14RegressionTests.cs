using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Stavefall.Midi.Interop;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class MidiV14RegressionTests : IDisposable
{
    private readonly string _tempDir;

    public MidiV14RegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_MidiV14Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void AUD_P0_06_MidiInputQueue_CoalescesContinuousHalfPedalFlood_AndNeverEvictsNoteOffs()
    {
        var queue = new MidiInputQueue(maxCapacity: 8);

        // 1. Continuous half-pedal ramp (1..63 repeated 5,000 times) coalesces in-place into 1 slot with 0 drops.
        for (int i = 0; i < 5000; i++)
        {
            byte depth = (byte)(1 + (i % 63));
            queue.Enqueue(new MidiInputEvent(i, 0xB0, MidiInputEvent.SustainControllerNumber, depth, MidiEventKind.Sustain));
        }

        Assert.Equal(1, queue.Count);
        Assert.Equal(0, queue.DroppedCount);
        Assert.True(queue.IsHalfPedalActive);
        Assert.False(queue.IsSustainPressed);
        Assert.Equal(1 + (4999 % 63), queue.SustainPedalValue);

        // 2. Full press -> release edge transition preserves both entries (does not collapse cross-zone transitions).
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(10, 0xB0, 64, 127, MidiEventKind.Sustain));
        queue.Enqueue(new MidiInputEvent(20, 0xB0, 64, 0, MidiEventKind.Sustain));
        Assert.Equal(2, queue.Count);

        // 3. Alternating 0 / 127 CC64 overflow flood must NEVER evict queued NoteOff events!
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(1, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(2, 0x80, 64, 0, MidiEventKind.NoteOff));
        for (int i = 0; i < 500; i++)
        {
            byte val = (i % 2 == 0) ? (byte)127 : (byte)0;
            queue.Enqueue(new MidiInputEvent(100 + i, 0xB0, 64, val, MidiEventKind.Sustain));
        }

        var drained = new List<MidiInputEvent>(16);
        queue.DrainTo(drained);
        Assert.Contains(drained, static e => e.IsNoteOff && e.NoteNumber == 60);
        Assert.Contains(drained, static e => e.IsNoteOff && e.NoteNumber == 64);

        // 4. Steady-state CC64 coalescing allocates zero bytes.
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(1, 0xB0, 64, 20, MidiEventKind.Sustain));
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            queue.Enqueue(new MidiInputEvent(10 + i, 0xB0, 64, (byte)(1 + (i % 63)), MidiEventKind.Sustain));
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public async Task AUD_P0_05_WinMmMidiInput_ToleratesTransientMimError_AndResetsOnValidData()
    {
        using var input = new WinMmMidiInput(new FakePracticeClock());
        var stateTransitions = new ConcurrentQueue<MidiConnectionState>();
        var errorTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        input.StateChanged += (state, _) =>
        {
            stateTransitions.Enqueue(state);
            if (state == MidiConnectionState.Error)
            {
                errorTcs.TrySetResult(true);
            }
        };

        IntPtr h = (IntPtr)0x5555;
        input.SetSimulatedOpenStateForTest(h, new MidiDeviceInfo(0, "DIN Cable Piano", false));

        // 1. Consecutive errors below threshold do NOT tear down the port.
        for (int i = 0; i < WinMmMidiInput.ConsecutiveErrorThreshold - 1; i++)
        {
            input.SimulateNativeCallbackForTest(h, WinMmInterop.MIM_ERROR, (UIntPtr)0x000000F1u, UIntPtr.Zero);
        }
        await Task.Delay(50);
        Assert.Equal(MidiConnectionState.Connected, input.State);
        Assert.Empty(stateTransitions);

        // 2. A valid MIM_DATA message resets the consecutive error counter!
        int receivedNotes = 0;
        input.MessageReceived += _ => Interlocked.Increment(ref receivedNotes);
        input.SimulateNativeCallbackForTest(h, WinMmInterop.MIM_DATA, (UIntPtr)0x00643C90u, UIntPtr.Zero);
        Assert.Equal(1, Volatile.Read(ref receivedNotes));

        for (int i = 0; i < WinMmMidiInput.ConsecutiveErrorThreshold - 1; i++)
        {
            input.SimulateNativeCallbackForTest(h, WinMmInterop.MIM_ERROR, (UIntPtr)0x000000F1u, UIntPtr.Zero);
        }
        await Task.Delay(50);
        Assert.Equal(MidiConnectionState.Connected, input.State);
        Assert.Empty(stateTransitions);

        // 3. One more consecutive MIM_ERROR reaches the threshold and disconnects to Error.
        input.SimulateNativeCallbackForTest(h, WinMmInterop.MIM_ERROR, (UIntPtr)0x000000F1u, UIntPtr.Zero);
        Task done = await Task.WhenAny(errorTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(errorTcs.Task, done);
        Assert.Equal(MidiConnectionState.Error, input.State);

        input.SetSimulatedOpenStateForTest(IntPtr.Zero, new MidiDeviceInfo(0, "DIN Cable Piano", false));
    }

    [Fact]
    public void AUD_P2_06_DuplicateMidiDeviceNames_DisambiguateWithNumberTwo_AndSurviveSiblingUnplug()
    {
        // 1. MidiPortAggregator assigns DuplicateOrdinal by display Name even when hardware IDs differ.
        var ports = new MidiPortDescriptor[]
        {
            new("winmm:in:0", "USB MIDI Controller", IsBle: false, MidiBackendKind.WinMm, ManufacturerId: 1, ProductId: 0x10, DriverVersion: 1, NativeIndex: 0),
            new("winmm:in:1", "USB MIDI Controller", IsBle: false, MidiBackendKind.WinMm, ManufacturerId: 1, ProductId: 0x20, DriverVersion: 1, NativeIndex: 1)
        };
        IReadOnlyList<AggregatedMidiPort> aggregated = MidiPortAggregator.AggregateAndDeduplicate(ports);
        Assert.Equal(2, aggregated.Count);
        Assert.Equal("USB MIDI Controller", aggregated[0].DeviceInfo.DisambiguatedName);
        Assert.Equal("USB MIDI Controller (#2)", aggregated[1].DeviceInfo.DisambiguatedName);

        // 2. WinMmDeviceListHelper.NormalizeDeviceOrdinals disambiguates identical names regardless of HW IDs.
        var dev1 = new MidiDeviceInfo(0, "USB MIDI Controller", false, ManufacturerId: 1, ProductId: 0x10, DriverVersion: 1);
        var dev2 = new MidiDeviceInfo(1, "USB MIDI Controller", false, ManufacturerId: 1, ProductId: 0x20, DriverVersion: 1);
        IReadOnlyList<MidiDeviceInfo> normalized = WinMmDeviceListHelper.NormalizeDeviceOrdinals([dev1, dev2]);
        Assert.Equal(0, normalized[0].DuplicateOrdinal);
        Assert.Equal(1, normalized[1].DuplicateOrdinal);
        Assert.Equal("USB MIDI Controller (#2)", normalized[1].DisambiguatedName);

        // 3. Selecting #2 and then unplugging sibling #1 keeps #2 connected via unique hardware ID match.
        var input = new FakeMidiInput();
        input.Devices.Add(dev1);
        input.Devices.Add(dev2);
        var store = new SettingsStore(Path.Combine(_tempDir, "dup"));
        using var manager = new MidiDeviceManager(input, new FakeMidiOutput(), store);

        Assert.True(manager.SelectInputDevice(1, out _));
        Assert.Equal((ushort)0x20, manager.CurrentInputDevice?.ProductId);
        int opensBefore = input.OpenCallCount;

        // Unplug #1; #2 shifts to index 0 and its display ordinal becomes 0, yet its HW IDs still uniquely match.
        input.Devices.Clear();
        input.Devices.Add(dev2 with
        {
            DeviceIndex = 0
        });
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(0, manager.CurrentInputDevice?.DeviceIndex);
        Assert.Equal((ushort)0x20, manager.CurrentInputDevice?.ProductId);
        Assert.Equal(opensBefore, input.OpenCallCount);
    }

    [Fact]
    public async Task AUD_P0_04_MidiDeviceManager_AsyncHelpers_OperateNonBlockingAndSerializeCleanly()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        input.Devices.Add(new MidiDeviceInfo(1, "Yamaha P-125", false));
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var store = new SettingsStore(Path.Combine(_tempDir, "async"));
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var manager = new MidiDeviceManager(input, output, store);

        await manager.RefreshDevicesAsync();
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        (bool inOk, string? inErr) = await manager.SelectInputAsync(1);
        Assert.True(inOk);
        Assert.Null(inErr);
        Assert.Equal("Yamaha P-125", manager.CurrentInputDevice?.Name);

        (bool outOk, string? outErr) = await manager.SelectOutputAsync(0);
        Assert.True(outOk);
        Assert.Null(outErr);
        Assert.Equal("Roland FP-10", manager.CurrentOutputDevice?.Name);

        await manager.DisconnectInputAsync();
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);

        bool retried = await manager.RetryConnectionAsync();
        Assert.True(retried);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        await manager.SetOutputModeAsync(MidiOutputMode.None);
        Assert.Equal(MidiOutputMode.None, manager.OutputMode);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);
    }

    [Fact]
    public void AUD_P0_05_MidiDeviceManager_DisconnectSwitchUnplugAndPanic_SilenceOutputsAndClearSustain()
    {
        var input = new FakeMidiInput();
        input.Devices.Add(new MidiDeviceInfo(0, "Piano A", false));
        input.Devices.Add(new MidiDeviceInfo(1, "Piano B", false));
        var output = new FakeMidiOutput();
        output.Devices.Add(new MidiDeviceInfo(0, "External Synth", false));
        var store = new SettingsStore(Path.Combine(_tempDir, "silence"));
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var manager = new MidiDeviceManager(input, output, store);
        int silenceEvents = 0;
        manager.OutputSilenceRequested += () => Interlocked.Increment(ref silenceEvents);

        // 1. Input switch sends CC64=0 + AllNotesOff and clears sustain queue.
        input.Emit(new MidiInputEvent(10, 0xB0, 64, 127, MidiEventKind.Sustain));
        Assert.True(manager.InputQueue.IsSustainPressed);
        int allOffBefore = output.SendAllNotesOffCount;
        int ccBefore = output.SentMessages.Count;

        Assert.True(manager.SelectInputDevice(1, out _));
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.True(output.SendAllNotesOffCount > allOffBefore);
        Assert.Contains(output.SentMessages.Skip(ccBefore), static m => m.Kind == "CC" && m.Data1 == 64 && m.Data2 == 0);
        Assert.True(Volatile.Read(ref silenceEvents) >= 1);

        // 2. Manual DisconnectInput sends CC64=0 + AllNotesOff and raises OutputSilenceRequested.
        input.Emit(new MidiInputEvent(20, 0xB0, 64, 127, MidiEventKind.Sustain));
        allOffBefore = output.SendAllNotesOffCount;
        int silenceBefore = Volatile.Read(ref silenceEvents);
        manager.DisconnectInput();
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.True(output.SendAllNotesOffCount > allOffBefore);
        Assert.True(Volatile.Read(ref silenceEvents) > silenceBefore);

        // 3. Reconnect then unplug during RefreshDevices silences output cleanly.
        Assert.True(manager.RetryConnection());
        input.Emit(new MidiInputEvent(30, 0xB0, 64, 127, MidiEventKind.Sustain));
        allOffBefore = output.SendAllNotesOffCount;
        silenceBefore = Volatile.Read(ref silenceEvents);
        input.Devices.Clear();
        manager.RefreshDevices();
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.True(output.SendAllNotesOffCount > allOffBefore);
        Assert.True(Volatile.Read(ref silenceEvents) > silenceBefore);

        // 4. Explicit SendAllNotesOffPanic silences primary + additional software synth output.
        using var synthOut = new FakeMidiOutput();
        input.Emit(new MidiInputEvent(40, 0xB0, 64, 127, MidiEventKind.Sustain));
        allOffBefore = output.SendAllNotesOffCount;
        manager.SendAllNotesOffPanic(synthOut);
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.True(output.SendAllNotesOffCount > allOffBefore);
        Assert.Equal(1, synthOut.SendAllNotesOffCount);
        Assert.Contains(synthOut.SentMessages, static m => m.Kind == "CC" && m.Data1 == 64 && m.Data2 == 0);
    }

    [Fact]
    public async Task AUD_P2_06_MidiDeviceManager_HotplugStages2And3_ContinueUntilPhysicalOutputEnumerates()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        var store = new SettingsStore(Path.Combine(_tempDir, "hotplug_out"));
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var manager = new MidiDeviceManager(
            input,
            output,
            store,
            hotplugRetryDelays: [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(180), TimeSpan.FromMilliseconds(450)]);

        var inputConnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputConnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Connected)
            {
                inputConnectedTcs.TrySetResult(true);
            }
            if (manager.OutputState == MidiConnectionState.Connected)
            {
                outputConnectedTcs.TrySetResult(true);
            }
        };

        // Stage 1: ONLY input enumerates (output still initializing in USB/BLE driver).
        input.Devices.Add(new MidiDeviceInfo(0, "USB Piano", false));
        manager.NotifyDeviceChanged();

        Task stage1InputDone = await Task.WhenAny(inputConnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(inputConnectedTcs.Task, stage1InputDone);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(MidiConnectionState.Disconnected, manager.OutputState);

        // Now physical MIDI output finishes enumerating before stage 2: stage 2 MUST NOT have been cancelled!
        output.Devices.Add(new MidiDeviceInfo(0, "USB Piano", false));
        Task done = await Task.WhenAny(outputConnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(outputConnectedTcs.Task, done);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal("USB Piano", manager.CurrentOutputDevice?.Name);
    }

    [Fact]
    public void AUD_P0_04_AggregatedMidiEndpoint_FallsBackToWinMmOnWinRtError_AndPromotesWinMmPortBusy()
    {
        using var winRt = new StubBackend(MidiBackendKind.WinRt, openState: MidiConnectionState.Error, openSucceeds: false);
        using var winMm = new StubBackend(MidiBackendKind.WinMm, openState: MidiConnectionState.Connected, openSucceeds: true);
        winRt.Ports.Add(new MidiPortDescriptor("winrt:in:0", "Vendor USB Piano", false, MidiBackendKind.WinRt));
        winMm.Ports.Add(new MidiPortDescriptor("winmm:in:0", "Vendor USB Piano", false, MidiBackendKind.WinMm));

        using var aggregated = new BackendAggregatedMidiInput([winRt, winMm], new FakePracticeClock());
        Assert.True(aggregated.Open(0, out string? err), err);
        Assert.Equal(MidiConnectionState.Connected, aggregated.State);
        Assert.Equal(1, winRt.OpenAttempts);
        Assert.Equal(1, winMm.OpenAttempts);

        // If WinMM fallback reports genuine PortBusy (MMSYSERR_ALLOCATED), aggregated state surfaces PortBusy.
        using var winRtFail = new StubBackend(MidiBackendKind.WinRt, openState: MidiConnectionState.Error, openSucceeds: false);
        using var winMmBusy = new StubBackend(MidiBackendKind.WinMm, openState: MidiConnectionState.PortBusy, openSucceeds: false);
        winRtFail.Ports.Add(new MidiPortDescriptor("winrt:in:0", "Vendor USB Piano", false, MidiBackendKind.WinRt));
        winMmBusy.Ports.Add(new MidiPortDescriptor("winmm:in:0", "Vendor USB Piano", false, MidiBackendKind.WinMm));

        using var busyAgg = new BackendAggregatedMidiInput([winRtFail, winMmBusy], new FakePracticeClock());
        Assert.False(busyAgg.Open(0, out _));
        Assert.Equal(MidiConnectionState.PortBusy, busyAgg.State);
    }

    [Fact]
    public void AUD_P2_03_WinMmInterop_AllDllImportsEnforceSystem32SearchPath()
    {
        MethodInfo[] pInvokes = typeof(WinMmInterop)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(static m => m.GetCustomAttribute<DllImportAttribute>() is not null)
            .ToArray();

        Assert.NotEmpty(pInvokes);
        foreach (MethodInfo method in pInvokes)
        {
            DefaultDllImportSearchPathsAttribute? attr = method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
            Assert.NotNull(attr);
            Assert.Equal(DllImportSearchPath.System32, attr!.Paths);
        }
    }

    private sealed class StubBackend(MidiBackendKind kind, MidiConnectionState openState, bool openSucceeds) : IMidiDeviceBackend
    {
        public MidiBackendKind Kind => kind;
        public List<MidiPortDescriptor> Ports { get; } = [];
        public int OpenAttempts
        {
            get; private set;
        }
        public event Action? DevicesChanged
        {
            add
            {
            }
            remove
            {
            }
        }
        public IReadOnlyList<MidiPortDescriptor> GetInputPorts() => Ports.ToArray();
        public IReadOnlyList<MidiPortDescriptor> GetOutputPorts() => [];
        public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null) => new StubInputPort(this, openState, openSucceeds);
        public IMidiOutputPort? CreateOutputPort(string portId) => null;
        public void Dispose()
        {
        }

        private sealed class StubInputPort(StubBackend owner, MidiConnectionState stateOnFail, bool succeeds) : IMidiInputPort
        {
            public event Action<MidiInputEvent>? MessageReceived
            {
                add
                {
                }
                remove
                {
                }
            }
            public event Action<MidiConnectionState, string?>? StateChanged;
            public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;

            public bool Open(out string? errorMessage)
            {
                owner.OpenAttempts++;
                if (succeeds)
                {
                    State = MidiConnectionState.Connected;
                    errorMessage = null;
                    StateChanged?.Invoke(State, null);
                    return true;
                }
                State = stateOnFail;
                errorMessage = $"{owner.Kind} open failed ({stateOnFail}).";
                StateChanged?.Invoke(State, errorMessage);
                return false;
            }

            public void Close() => State = MidiConnectionState.Disconnected;
            public void Dispose() => Close();
        }
    }
}
