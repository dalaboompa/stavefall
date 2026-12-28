using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary><see cref="IMidiDeviceBackend"/> implementation backed by the inbox Windows Multimedia (<c>winmm.dll</c>) API.</summary>
public sealed class WinMmMidiBackend : IMidiDeviceBackend
{
    private const string InputPortPrefix = "winmm:in:", OutputPortPrefix = "winmm:out:";
    private IReadOnlyList<MidiDeviceInfo>? _cachedInputs, _cachedOutputs;
    private volatile bool _disposed;

    /// <inheritdoc />
    public MidiBackendKind Kind => MidiBackendKind.WinMm;

    /// <inheritdoc />
    public event Action? DevicesChanged
    {
        add
        {
        }
        remove
        {
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetInputPorts() =>
        _disposed || !OperatingSystem.IsWindows() ? []
        : ConvertToDescriptors(WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiInGetNumDevs(), isInput: true, ref _cachedInputs), InputPortPrefix);

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetOutputPorts() =>
        _disposed || !OperatingSystem.IsWindows() ? []
        : ConvertToDescriptors(WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiOutGetNumDevs(), isInput: false, ref _cachedOutputs), OutputPortPrefix);

    /// <inheritdoc />
    public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null) =>
        !_disposed && TryParsePortIndex(portId, InputPortPrefix, out int idx) ? new WinMmInputPortAdapter(idx, clock) : null;

    /// <inheritdoc />
    public IMidiOutputPort? CreateOutputPort(string portId) =>
        !_disposed && TryParsePortIndex(portId, OutputPortPrefix, out int idx) ? new WinMmOutputPortAdapter(idx) : null;

    /// <inheritdoc />
    public void Dispose() => _disposed = true;

    private static MidiPortDescriptor[] ConvertToDescriptors(IReadOnlyList<MidiDeviceInfo> devices, string prefix)
    {
        if (devices.Count == 0)
            return [];
        var ports = new MidiPortDescriptor[devices.Count];
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            ports[i] = new MidiPortDescriptor($"{prefix}{d.DeviceIndex}", d.Name, IsBle: false, MidiBackendKind.WinMm, d.ManufacturerId, d.ProductId, d.DriverVersion, d.DeviceIndex, SupportsMultiClient: false);
        }
        return ports;
    }

    private static bool TryParsePortIndex(string? portId, string prefix, out int deviceIndex)
    {
        deviceIndex = -1;
        return !string.IsNullOrWhiteSpace(portId) && portId.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(portId.AsSpan(prefix.Length), out deviceIndex) && deviceIndex >= 0;
    }

    private sealed class WinMmInputPortAdapter(int deviceIndex, IPracticeClock? clock) : IMidiInputPort
    {
        private readonly WinMmMidiInput _inner = new(clock);
        public event Action<MidiInputEvent>? MessageReceived { add => _inner.MessageReceived += value; remove => _inner.MessageReceived -= value; }
        public event Action<MidiConnectionState, string?>? StateChanged { add => _inner.StateChanged += value; remove => _inner.StateChanged -= value; }
        public MidiConnectionState State => _inner.State;
        public bool Open(out string? errorMessage) => _inner.Open(deviceIndex, out errorMessage);
        public void Close() => _inner.Close();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class WinMmOutputPortAdapter(int deviceIndex) : IMidiOutputPort
    {
        private readonly WinMmMidiOutput _inner = new();
        public event Action<MidiConnectionState, string?>? StateChanged { add => _inner.StateChanged += value; remove => _inner.StateChanged -= value; }
        public MidiConnectionState State => _inner.State;
        public bool Open(out string? errorMessage) => _inner.Open(deviceIndex, out errorMessage);
        public void SendNoteOn(int channel, int note, int velocity) => _inner.SendNoteOn(channel, note, velocity);
        public void SendNoteOff(int channel, int note) => _inner.SendNoteOff(channel, note);
        public void SendControlChange(int channel, int controller, int value) => _inner.SendControlChange(channel, controller, value);
        public void SendAllNotesOff() => _inner.SendAllNotesOff();
        public void Close() => _inner.Close();
        public void Dispose() => _inner.Dispose();
    }
}
