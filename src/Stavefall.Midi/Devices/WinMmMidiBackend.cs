using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>
/// <see cref="IMidiDeviceBackend"/> implementation backed by the inbox Windows Multimedia (<c>winmm.dll</c>) API.
/// </summary>
public sealed class WinMmMidiBackend : IMidiDeviceBackend
{
    private const string InputPortPrefix = "winmm:in:";
    private const string OutputPortPrefix = "winmm:out:";

    private IReadOnlyList<MidiDeviceInfo>? _cachedInputs;
    private IReadOnlyList<MidiDeviceInfo>? _cachedOutputs;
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
    public IReadOnlyList<MidiPortDescriptor> GetInputPorts()
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return [];
        }

        IReadOnlyList<MidiDeviceInfo> devices = WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiInGetNumDevs(), isInput: true, ref _cachedInputs);
        return ConvertToDescriptors(devices, isInput: true);
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetOutputPorts()
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return [];
        }

        IReadOnlyList<MidiDeviceInfo> devices = WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiOutGetNumDevs(), isInput: false, ref _cachedOutputs);
        return ConvertToDescriptors(devices, isInput: false);
    }

    /// <inheritdoc />
    public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null)
    {
        if (_disposed || !TryParsePortIndex(portId, InputPortPrefix, out int deviceIndex))
        {
            return null;
        }

        return new WinMmInputPortAdapter(deviceIndex, clock);
    }

    /// <inheritdoc />
    public IMidiOutputPort? CreateOutputPort(string portId)
    {
        if (_disposed || !TryParsePortIndex(portId, OutputPortPrefix, out int deviceIndex))
        {
            return null;
        }

        return new WinMmOutputPortAdapter(deviceIndex);
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;

    private static MidiPortDescriptor[] ConvertToDescriptors(IReadOnlyList<MidiDeviceInfo> devices, bool isInput)
    {
        if (devices.Count == 0)
        {
            return [];
        }

        string prefix = isInput ? InputPortPrefix : OutputPortPrefix;
        var ports = new MidiPortDescriptor[devices.Count];
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            ports[i] = new MidiPortDescriptor(
                $"{prefix}{d.DeviceIndex}",
                d.Name,
                IsBle: false,
                MidiBackendKind.WinMm,
                d.ManufacturerId,
                d.ProductId,
                d.DriverVersion,
                d.DeviceIndex,
                SupportsMultiClient: false);
        }

        return ports;
    }

    private static bool TryParsePortIndex(string? portId, string prefix, out int deviceIndex)
    {
        deviceIndex = -1;
        if (string.IsNullOrWhiteSpace(portId) || !portId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        return int.TryParse(portId.AsSpan(prefix.Length), out deviceIndex) && deviceIndex >= 0;
    }

    private sealed class WinMmInputPortAdapter : IMidiInputPort
    {
        private readonly int _deviceIndex;
        private readonly WinMmMidiInput _inner;

        public WinMmInputPortAdapter(int deviceIndex, IPracticeClock? clock)
        {
            _deviceIndex = deviceIndex;
            _inner = new WinMmMidiInput(clock);
            _inner.MessageReceived += OnMessageReceived;
            _inner.StateChanged += OnStateChanged;
        }

        public event Action<MidiInputEvent>? MessageReceived;
        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State => _inner.State;

        public bool Open(out string? errorMessage) => _inner.Open(_deviceIndex, out errorMessage);

        public void Close() => _inner.Close();

        public void Dispose()
        {
            _inner.MessageReceived -= OnMessageReceived;
            _inner.StateChanged -= OnStateChanged;
            _inner.Dispose();
        }

        private void OnMessageReceived(MidiInputEvent evt) => MessageReceived?.Invoke(evt);
        private void OnStateChanged(MidiConnectionState state, string? msg) => StateChanged?.Invoke(state, msg);
    }

    private sealed class WinMmOutputPortAdapter : IMidiOutputPort
    {
        private readonly int _deviceIndex;
        private readonly WinMmMidiOutput _inner;

        public WinMmOutputPortAdapter(int deviceIndex)
        {
            _deviceIndex = deviceIndex;
            _inner = new WinMmMidiOutput();
            _inner.StateChanged += OnStateChanged;
        }

        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State => _inner.State;

        public bool Open(out string? errorMessage) => _inner.Open(_deviceIndex, out errorMessage);

        public void SendNoteOn(int channel, int note, int velocity) => _inner.SendNoteOn(channel, note, velocity);
        public void SendNoteOff(int channel, int note) => _inner.SendNoteOff(channel, note);
        public void SendControlChange(int channel, int controller, int value) => _inner.SendControlChange(channel, controller, value);
        public void SendAllNotesOff() => _inner.SendAllNotesOff();
        public void Close() => _inner.Close();

        public void Dispose()
        {
            _inner.StateChanged -= OnStateChanged;
            _inner.Dispose();
        }

        private void OnStateChanged(MidiConnectionState state, string? msg) => StateChanged?.Invoke(state, msg);
    }
}
