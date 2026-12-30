using Stavefall.App.Audio;
using Stavefall.App.Midi;
using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Core.Tests;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Windows.Devices.Midi;
using Xunit;

namespace Stavefall.App.Tests;

public sealed class AudioFallbackAndMidiTests : IDisposable
{
    private readonly string _tempDir;

    public AudioFallbackAndMidiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_AudioMidiTests_{Guid.NewGuid():N}");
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
    public void WasapiAudioOutput_NullSinkLifecycle_StartsRendersAndStopsWithoutThrowing()
    {
        var mixer = new AudioMixer();
        using var audioOut = new WasapiAudioOutput(mixer, forceNullSink: true);
        using var midiOut = new BuiltInPianoMidiOutput(mixer, audioOut);

        Assert.True(midiOut.IsVirtualOrBuiltIn);
        Assert.Equal(MidiConnectionState.Disconnected, midiOut.State);
        Assert.True(midiOut.Open(0, out string? openErr), openErr);
        Assert.Equal(MidiConnectionState.Connected, midiOut.State);
        Assert.True(audioOut.IsRunning);
        Assert.Equal(AudioOutputBackendKind.NullSink, audioOut.ActiveBackend);

        midiOut.SendNoteOn(0, 60, 100);
        float[] frameBuffer = new float[480 * 2];
        audioOut.RenderFrames(frameBuffer, 480);

        Assert.Contains(frameBuffer, static s => MathF.Abs(s) > 1e-4f);
        Assert.All(frameBuffer, static s => Assert.InRange(s, -1.0f, 1.0f));

        // NotifyDefaultDeviceChanged under NullSink is safe and never throws.
        audioOut.NotifyDefaultDeviceChanged();

        midiOut.SendAllNotesOff();
        midiOut.Close();
        Assert.Equal(MidiConnectionState.Disconnected, midiOut.State);

        audioOut.Stop();
        Assert.False(audioOut.IsRunning);
        Assert.Equal(AudioOutputBackendKind.None, audioOut.ActiveBackend);
    }

    [Fact]
    public void WasapiAudioOutput_LiveOrFallbackLifecycle_NeverThrowsOnStartStopAndDeviceChange()
    {
        var mixer = new AudioMixer();
        using var audioOut = new WasapiAudioOutput(mixer);

        Assert.True(audioOut.Start());
        Assert.True(audioOut.IsRunning);
        Assert.NotEqual(AudioOutputBackendKind.None, audioOut.ActiveBackend);

        audioOut.NotifyDefaultDeviceChanged();
        Thread.Sleep(60);
        Assert.True(audioOut.IsRunning);

        audioOut.Stop();
        Assert.False(audioOut.IsRunning);
        Assert.Equal(AudioOutputBackendKind.None, audioOut.ActiveBackend);
    }

    [Fact]
    public void AudioMixer_AndMixerMetronomeClickPlayer_CoexistOnSingleStreamWithZeroSteadyAllocations()
    {
        var mixer = new AudioMixer(sampleRate: 48000);
        using var audioOut = new WasapiAudioOutput(mixer, forceNullSink: true);
        using var clickPlayer = new MixerMetronomeClickPlayer(mixer, audioOut);
        using var pianoOut = new BuiltInPianoMidiOutput(mixer, audioOut);

        Assert.True(pianoOut.Open(0, out _));
        pianoOut.SendNoteOn(0, 64, 95);
        clickPlayer.PlayClick(isDownbeat: true);
        Assert.True(mixer.IsMetronomeClickActive);

        // Channel 9 percussion from PracticeEngine/MetronomeScheduler routes to metronome click, not piano voice pool.
        int voicesBeforeClick = mixer.Synth.ActiveVoiceCount;
        pianoOut.SendNoteOn(9, 76, 110);
        Assert.Equal(voicesBeforeClick, mixer.Synth.ActiveVoiceCount);

        float[] mixBuf = new float[480 * 2];
        mixer.Mix(mixBuf, 480);
        Assert.Contains(mixBuf, static s => MathF.Abs(s) > 1e-3f);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            mixer.Mix(mixBuf, 480);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void MidiPortAggregator_DeduplicatesWinRtAndWinMmWhileSurfacingBleAndDuplicates()
    {
        // WinMM truncates names at 31 chars ("Digital Piano Pro USB-MIDI Port"), whereas WinRT has full name.
        var ports = new MidiPortDescriptor[]
        {
            new("winrt-usb-1", "Digital Piano Pro USB-MIDI Port A", IsBle: false, MidiBackendKind.WinRt, SupportsMultiClient: true),
            new("winrt-ble-1", "Kawai ES120 BLE", IsBle: true, MidiBackendKind.WinRt, SupportsMultiClient: true),
            new("winrt-usb-2", "Digital Piano Pro USB-MIDI Port A", IsBle: false, MidiBackendKind.WinRt, SupportsMultiClient: true),
            new("winmm:in:0", "Digital Piano Pro USB-MIDI Port", IsBle: false, MidiBackendKind.WinMm, ManufacturerId: 0x12, ProductId: 0x34, DriverVersion: 1, NativeIndex: 0),
            new("winmm:in:1", "Legacy Synth WinMM Only", IsBle: false, MidiBackendKind.WinMm, ManufacturerId: 0x56, ProductId: 0x78, DriverVersion: 2, NativeIndex: 1)
        };

        IReadOnlyList<AggregatedMidiPort> aggregated = MidiPortAggregator.AggregateAndDeduplicate(ports);

        // Expect 4 logical devices: 2x Digital Piano Pro (1st deduplicated with WinMM), 1x BLE, 1x Legacy WinMM-only.
        Assert.Equal(4, aggregated.Count);

        AggregatedMidiPort first = aggregated[0];
        Assert.Equal(MidiBackendKind.WinRt, first.PrimaryPort.BackendKind);
        Assert.Equal("winmm:in:0", first.FallbackPort?.Id);
        Assert.Equal((ushort)0x12, first.DeviceInfo.ManufacturerId);
        Assert.Equal((ushort)0x34, first.DeviceInfo.ProductId);
        Assert.Equal(0, first.DeviceInfo.DuplicateOrdinal);

        AggregatedMidiPort ble = aggregated[1];
        Assert.True(ble.PrimaryPort.IsBle);
        Assert.Equal("Kawai ES120 BLE", ble.DeviceInfo.Name);

        AggregatedMidiPort secondSameName = aggregated[2];
        Assert.Equal(1, secondSameName.DeviceInfo.DuplicateOrdinal); // AUD-P2-06: duplicate display names always disambiguate with (#2).
        Assert.Equal("Digital Piano Pro USB-MIDI Port A (#2)", secondSameName.DeviceInfo.DisambiguatedName);

        AggregatedMidiPort legacy = aggregated[3];
        Assert.Equal(MidiBackendKind.WinMm, legacy.PrimaryPort.BackendKind);
        Assert.Equal("Legacy Synth WinMM Only", legacy.DeviceInfo.Name);
    }

    [Fact]
    public void WinRtMidiBackend_BleDetectionAndMessageConversion_WorkDeterministically()
    {
        Assert.True(WinRtMidiBackend.IsBleMidiDevice(@"\\?\BTHLEDevice#{03b80e5a-ede8-4b33-a751-6ce34ec4c700}", "MIDI Keyboard"));
        Assert.True(WinRtMidiBackend.IsBleMidiDevice(@"\\?\SWD#MIDISRV#1234", "FP-10", "{bb7bb05e-5972-42b5-94fc-76eaa7084d49}"));
        Assert.True(WinRtMidiBackend.IsBleMidiDevice(@"\\?\SWD#MIDISRV#1234", "Casio PX-S1100 BLE"));
        Assert.False(WinRtMidiBackend.IsBleMidiDevice(@"\\?\SWD#MMDEVAPI#USB_AUDIO", "Yamaha P-125"));

        Assert.True(WinRtMidiBackend.TryConvertWinRtMessage(new MidiNoteOnMessage(0, 60, 100), 1000, out MidiInputEvent onEvt));
        Assert.Equal(MidiEventKind.NoteOn, onEvt.Kind);
        Assert.Equal(60, onEvt.NoteNumber);
        Assert.Equal(100, onEvt.Velocity);

        Assert.True(WinRtMidiBackend.TryConvertWinRtMessage(new MidiNoteOnMessage(0, 60, 0), 1100, out MidiInputEvent zeroOffEvt));
        Assert.Equal(MidiEventKind.NoteOff, zeroOffEvt.Kind);

        Assert.True(WinRtMidiBackend.TryConvertWinRtMessage(new MidiNoteOffMessage(1, 64, 0), 1200, out MidiInputEvent offEvt));
        Assert.Equal(MidiEventKind.NoteOff, offEvt.Kind);
        Assert.Equal(1, offEvt.Channel);

        Assert.True(WinRtMidiBackend.TryConvertWinRtMessage(new MidiControlChangeMessage(0, 64, 127), 1300, out MidiInputEvent sustainEvt));
        Assert.Equal(MidiEventKind.Sustain, sustainEvt.Kind);
        Assert.True(sustainEvt.IsSustainPressed);

        Assert.False(WinRtMidiBackend.TryConvertWinRtMessage(new MidiControlChangeMessage(0, 1, 64), 1400, out _));
    }

    [Fact]
    public void MidiDeviceManager_AggregatedWinRtBleBackend_ConnectsAndRoutesMessages()
    {
        var winRtBackend = new FakeMidiDeviceBackend(MidiBackendKind.WinRt);
        var winMmBackend = new FakeMidiDeviceBackend(MidiBackendKind.WinMm);

        winRtBackend.InputPorts.Add(new MidiPortDescriptor("ble-1", "Roland FP-10 BLE", IsBle: true, MidiBackendKind.WinRt, SupportsMultiClient: true));
        winRtBackend.OutputPorts.Add(new MidiPortDescriptor("ble-out-1", "Roland FP-10 BLE", IsBle: true, MidiBackendKind.WinRt, SupportsMultiClient: true));
        winMmBackend.InputPorts.Add(new MidiPortDescriptor("winmm:in:0", "loopMIDI Port", IsBle: false, MidiBackendKind.WinMm));

        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var manager = new MidiDeviceManager([winRtBackend, winMmBackend], store);

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal("Roland FP-10 BLE", manager.CurrentInputDevice?.Name);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal("Roland FP-10 BLE", manager.CurrentOutputDevice?.Name);

        winRtBackend.LastCreatedInputPort!.Emit(new MidiInputEvent(500, 0x90, 60, 110, MidiEventKind.NoteOn));
        Assert.True(manager.InputQueue.TryDequeue(out MidiInputEvent received));
        Assert.Equal(60, received.NoteNumber);
    }

    [Fact]
    public async Task MidiDeviceManager_StagedHotplugRetries_RetriesThroughStagesAndCancelsOnConnectOrSupersede()
    {
        // Verify default production schedule matches 250ms -> 1000ms -> 2500ms.
        Assert.Equal(
            [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(1000), TimeSpan.FromMilliseconds(2500)],
            MidiDeviceManager.DefaultHotplugRetryDelays);

        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(
            input,
            output,
            store,
            hotplugRetryDelays: [TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1000)]);

        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);

        var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Connected)
            {
                connectedTcs.TrySetResult(true);
            }
        };

        // Trigger hotplug while USB driver hasn't surfaced device yet (stage 1 at 25ms sees empty).
        manager.NotifyDeviceChanged();
        DateTime stage1Deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (manager.HotplugExecutedStageCountForTest < 1 && DateTime.UtcNow < stage1Deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(1, manager.HotplugExecutedStageCountForTest);
        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);

        // Device finishes enumerating before stage 2 (500ms). Stage 2 connects and cancels stage 3!
        input.Devices.Add(new MidiDeviceInfo(0, "Yamaha P-125", false));
        Task completed = await Task.WhenAny(connectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(connectedTcs.Task, completed);

        // Wait well past stage 3 (1000ms total; 500ms after stage 2) to prove stage 3 was cancelled once stage 2 connected.
        await Task.Delay(700);
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(2, manager.HotplugExecutedStageCountForTest);

        // Superseding NotifyDeviceChanged cancels previous generation cleanly.
        long genBefore = manager.HotplugGenerationForTest;
        manager.NotifyDeviceChanged();
        manager.NotifyDeviceChanged();
        Assert.Equal(genBefore + 2, manager.HotplugGenerationForTest);
    }

    private sealed class FakeMidiDeviceBackend(MidiBackendKind kind) : IMidiDeviceBackend
    {
        public MidiBackendKind Kind => kind;
        public List<MidiPortDescriptor> InputPorts { get; } = [];
        public List<MidiPortDescriptor> OutputPorts { get; } = [];
        public FakeInputPort? LastCreatedInputPort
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

        public IReadOnlyList<MidiPortDescriptor> GetInputPorts() => InputPorts.ToArray();
        public IReadOnlyList<MidiPortDescriptor> GetOutputPorts() => OutputPorts.ToArray();

        public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null)
        {
            LastCreatedInputPort = new FakeInputPort();
            return LastCreatedInputPort;
        }

        public IMidiOutputPort? CreateOutputPort(string portId) => new FakeOutputPort();

        public void Dispose()
        {
        }
    }

    private sealed class FakeInputPort : IMidiInputPort
    {
        public event Action<MidiInputEvent>? MessageReceived;
        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;

        public bool Open(out string? errorMessage)
        {
            State = MidiConnectionState.Connected;
            errorMessage = null;
            StateChanged?.Invoke(State, null);
            return true;
        }

        public void Emit(MidiInputEvent evt) => MessageReceived?.Invoke(evt);

        public void Close()
        {
            State = MidiConnectionState.Disconnected;
            StateChanged?.Invoke(State, null);
        }

        public void Dispose() => Close();
    }

    private sealed class FakeOutputPort : IMidiOutputPort
    {
        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;

        public bool Open(out string? errorMessage)
        {
            State = MidiConnectionState.Connected;
            errorMessage = null;
            StateChanged?.Invoke(State, null);
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
        }
        public void SendNoteOff(int channel, int note)
        {
        }
        public void SendControlChange(int channel, int controller, int value)
        {
        }
        public void SendAllNotesOff()
        {
        }

        public void Close()
        {
            State = MidiConnectionState.Disconnected;
            StateChanged?.Invoke(State, null);
        }

        public void Dispose() => Close();
    }
}
