using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Timing;

namespace Stavefall.Midi.Devices;

/// <summary>Identifies the underlying Windows MIDI transport backend for an endpoint.</summary>
public enum MidiBackendKind
{
    /// <summary>Legacy Windows Multimedia (<c>winmm.dll</c>) MIDI API.</summary>
    WinMm = 0,
    /// <summary>Modern WinRT (<c>Windows.Devices.Midi</c>) supporting BLE MIDI and multi-client sharing.</summary>
    WinRt = 1,
    /// <summary>Virtual or software-synthesized MIDI endpoint.</summary>
    Virtual = 2,
    /// <summary>Custom or test-injected MIDI backend.</summary>
    Other = 3
}

/// <summary>Describes an enumerated MIDI port exposed by an <see cref="IMidiDeviceBackend"/>.</summary>
public sealed record MidiPortDescriptor(
    string Id, string Name, bool IsBle, MidiBackendKind BackendKind,
    ushort ManufacturerId = 0, ushort ProductId = 0, uint DriverVersion = 0,
    int NativeIndex = -1, bool SupportsMultiClient = false)
{
    /// <summary>Gets a value indicating whether WinMM hardware identifiers are populated on this descriptor.</summary>
    public bool HasHardwareIds => ManufacturerId != 0 || ProductId != 0 || DriverVersion != 0;
}

/// <summary>Represents a single openable MIDI input port created by an <see cref="IMidiDeviceBackend"/>.</summary>
public interface IMidiInputPort : IDisposable
{
    /// <summary>Raised when a normalized MIDI input event arrives.</summary>
    event Action<MidiInputEvent>? MessageReceived;
    /// <summary>Raised when the port's connection state changes.</summary>
    event Action<MidiConnectionState, string?>? StateChanged;
    /// <summary>Gets the current connection state of this port.</summary>
    MidiConnectionState State
    {
        get;
    }
    /// <summary>Opens the input port and begins delivering MIDI messages.</summary>
    bool Open(out string? errorMessage);
    /// <summary>Stops listening and closes the input port.</summary>
    void Close();
}

/// <summary>Represents a single openable MIDI output port created by an <see cref="IMidiDeviceBackend"/>.</summary>
public interface IMidiOutputPort : IDisposable
{
    /// <summary>Raised when the output port's connection state changes unexpectedly.</summary>
    event Action<MidiConnectionState, string?>? StateChanged;
    /// <summary>Gets the current connection state of this port.</summary>
    MidiConnectionState State
    {
        get;
    }
    /// <summary>Opens the output port for message transmission.</summary>
    bool Open(out string? errorMessage);
    /// <summary>Sends a MIDI Note On message.</summary>
    void SendNoteOn(int channel, int note, int velocity);
    /// <summary>Sends a MIDI Note Off message.</summary>
    void SendNoteOff(int channel, int note);
    /// <summary>Sends a MIDI Control Change message.</summary>
    void SendControlChange(int channel, int controller, int value);
    /// <summary>Silences all active notes and clears sustain across dirty or all channels.</summary>
    void SendAllNotesOff();
    /// <summary>Closes the output port.</summary>
    void Close();
}

/// <summary>Pure-managed abstraction over a Windows MIDI provider enabling multi-backend aggregation and BLE MIDI support.</summary>
public interface IMidiDeviceBackend : IDisposable
{
    /// <summary>Gets the backend kind represented by this provider.</summary>
    MidiBackendKind Kind
    {
        get;
    }
    /// <summary>Raised when the backend detects that its available MIDI ports may have changed.</summary>
    event Action? DevicesChanged;
    /// <summary>Enumerates all currently visible MIDI input ports from this backend.</summary>
    IReadOnlyList<MidiPortDescriptor> GetInputPorts();
    /// <summary>Enumerates all currently visible MIDI output ports from this backend.</summary>
    IReadOnlyList<MidiPortDescriptor> GetOutputPorts();
    /// <summary>Creates a port handle for the input port identified by <paramref name="portId"/>.</summary>
    IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null);
    /// <summary>Creates a port handle for the output port identified by <paramref name="portId"/>.</summary>
    IMidiOutputPort? CreateOutputPort(string portId);
}

/// <summary>Represents a deduplicated logical MIDI port backed by a primary backend and optional fallback backend.</summary>
public sealed record AggregatedMidiPort(int DeviceIndex, MidiPortDescriptor PrimaryPort, MidiPortDescriptor? FallbackPort, MidiDeviceInfo DeviceInfo);

/// <summary>Aggregates and deduplicates MIDI endpoints across multiple <see cref="IMidiDeviceBackend"/> providers.</summary>
public static class MidiPortAggregator
{
    private const int WinMmMaxNameChars = 31;
    private static readonly MidiBackendKind[] OrderedKinds = [MidiBackendKind.WinRt, MidiBackendKind.Other, MidiBackendKind.Virtual, MidiBackendKind.WinMm];

    /// <summary>Aggregates and deduplicates ports across backends, preferring WinRT over WinMM for BLE and multi-client sharing.</summary>
    public static IReadOnlyList<AggregatedMidiPort> AggregateAndDeduplicate(IEnumerable<MidiPortDescriptor> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);
        var buckets = new Dictionary<MidiBackendKind, List<MidiPortDescriptor>>();
        foreach (MidiPortDescriptor port in ports)
        {
            if (port is null || string.IsNullOrWhiteSpace(port.Id))
                continue;
            if (!buckets.TryGetValue(port.BackendKind, out List<MidiPortDescriptor>? bucket))
                buckets[port.BackendKind] = bucket = [];
            bucket.Add(port);
        }
        if (buckets.Count == 0)
            return [];

        var entries = new List<MergedEntry>();
        foreach (MidiBackendKind kind in OrderedKinds)
        {
            if (!buckets.TryGetValue(kind, out List<MidiPortDescriptor>? bucket))
                continue;
            var ordinalCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (MidiPortDescriptor port in bucket)
            {
                string canonName = string.IsNullOrWhiteSpace(port.Name) ? string.Empty : port.Name.Trim();
                int ord = ordinalCounts.TryGetValue(canonName, out int prev) ? prev : 0;
                ordinalCounts[canonName] = ord + 1;

                int existingIdx = FindMatchingMergedEntry(entries, port, canonName, ord);
                if (existingIdx >= 0)
                {
                    MergedEntry existing = entries[existingIdx];
                    existing.Fallback ??= port;
                    if (!existing.Primary.HasHardwareIds && port.HasHardwareIds)
                        existing.Primary = existing.Primary with
                        {
                            ManufacturerId = port.ManufacturerId,
                            ProductId = port.ProductId,
                            DriverVersion = port.DriverVersion
                        };
                    if (!existing.Primary.IsBle && port.IsBle)
                        existing.Primary = existing.Primary with
                        {
                            IsBle = true
                        };
                }
                else
                    entries.Add(new MergedEntry(port, canonName, ord));
            }
        }

        var result = new AggregatedMidiPort[entries.Count];
        var globalOrdinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            MidiPortDescriptor p = entries[i].Primary;
            string name = string.IsNullOrWhiteSpace(p.Name) ? $"MIDI Device {i}" : p.Name.Trim();
            int dupOrdinal = globalOrdinals.TryGetValue(name, out int existingCount) ? existingCount : 0;
            globalOrdinals[name] = dupOrdinal + 1;
            result[i] = new AggregatedMidiPort(i, p, entries[i].Fallback,
                new MidiDeviceInfo(i, name, MidiDeviceInfo.MatchesRolandOrFp10(name), p.ManufacturerId, p.ProductId, p.DriverVersion, dupOrdinal));
        }
        return Array.AsReadOnly(result);
    }

    private static int FindMatchingMergedEntry(List<MergedEntry> entries, MidiPortDescriptor candidate, string candName, int candOrdinal)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            MergedEntry e = entries[i];
            if (e.BackendOrdinal != candOrdinal || e.Primary.BackendKind == candidate.BackendKind)
                continue;
            if (string.Equals(e.CanonicalName, candName, StringComparison.OrdinalIgnoreCase)
                || (candidate.BackendKind == MidiBackendKind.WinMm && candName.Length == WinMmMaxNameChars && e.CanonicalName.StartsWith(candName, StringComparison.OrdinalIgnoreCase))
                || (e.Primary.BackendKind == MidiBackendKind.WinMm && e.CanonicalName.Length == WinMmMaxNameChars && candName.StartsWith(e.CanonicalName, StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return -1;
    }

    private sealed class MergedEntry(MidiPortDescriptor primary, string canonicalName, int backendOrdinal)
    {
        public MidiPortDescriptor Primary { get; set; } = primary;
        public MidiPortDescriptor? Fallback
        {
            get; set;
        }
        public string CanonicalName { get; } = canonicalName;
        public int BackendOrdinal { get; } = backendOrdinal;
    }
}

/// <summary>Shared aggregation, open-with-fallback, state-tracking, and lifecycle base for aggregated MIDI endpoints.</summary>
public abstract class AggregatedMidiEndpointBase<TPort> : IMidiDeviceIndexUpdatable, IDisposable where TPort : class, IDisposable
{
    private readonly IReadOnlyList<IMidiDeviceBackend> _backends;
    private readonly string _logCategory, _direction;
    private readonly bool _notifyOnLifecycle;
    private readonly Lock _sync = new();
    private TPort? _activePort;
    private AggregatedMidiPort? _currentAggregatedPort;
    private MidiDeviceInfo? _currentDevice;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private bool _disposed;

    private protected AggregatedMidiEndpointBase(IReadOnlyList<IMidiDeviceBackend> backends, string logCategory, string direction, bool notifyOnLifecycle)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _logCategory = logCategory;
        _direction = direction;
        _notifyOnLifecycle = notifyOnLifecycle;
    }

    /// <summary>Raised when the endpoint connection state changes.</summary>
    public event Action<MidiConnectionState, string?>? StateChanged;
    /// <summary>Gets the current connection state of this endpoint.</summary>
    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    /// <summary>Gets the currently selected or open MIDI device, if any.</summary>
    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
                return _currentDevice;
        }
    }

    /// <summary>Gets the metadata of the currently open aggregated port.</summary>
    public AggregatedMidiPort? CurrentPort
    {
        get
        {
            lock (_sync)
                return _currentAggregatedPort;
        }
    }

    /// <summary>Enumerates aggregated and deduplicated ports across all backends.</summary>
    public IReadOnlyList<AggregatedMidiPort> GetAggregatedPorts()
    {
        var allPorts = new List<MidiPortDescriptor>();
        for (int i = 0; i < _backends.Count; i++)
        {
            try
            {
                allPorts.AddRange(EnumerateBackendPorts(_backends[i]));
            }
            catch (Exception ex)
            {
                AppLog.Warn(_logCategory, $"Backend {_backends[i].Kind} failed during {_direction} enumeration.", ex);
            }
        }
        return MidiPortAggregator.AggregateAndDeduplicate(allPorts);
    }

    /// <summary>Enumerates all available MIDI devices across all backends.</summary>
    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        IReadOnlyList<AggregatedMidiPort> aggregated = GetAggregatedPorts();
        if (aggregated.Count == 0)
            return [];
        var devices = new MidiDeviceInfo[aggregated.Count];
        for (int i = 0; i < aggregated.Count; i++)
            devices[i] = aggregated[i].DeviceInfo;
        return Array.AsReadOnly(devices);
    }

    /// <inheritdoc />
    public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
    {
        ArgumentNullException.ThrowIfNull(updatedDevice);
        lock (_sync)
        {
            if (!_disposed && _state == MidiConnectionState.Connected && _currentDevice is not null)
                _currentDevice = updatedDevice;
        }
    }

    /// <summary>Opens the MIDI device at <paramref name="deviceIndex"/>, trying primary then fallback backend.</summary>
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        Close();
        bool disposed;
        lock (_sync)
            disposed = _disposed;
        if (disposed)
        {
            errorMessage = $"MIDI {_direction} has been disposed.";
            return false;
        }
        if (deviceIndex < 0)
        {
            errorMessage = $"Invalid MIDI {_direction} device index ({deviceIndex}).";
            SetStateAndMaybeNotify(MidiConnectionState.Error, null, null, errorMessage);
            return false;
        }

        AggregatedMidiPort? target = GetAggregatedPorts().FirstOrDefault(p => p.DeviceIndex == deviceIndex);
        if (target is null)
        {
            errorMessage = $"MIDI {_direction} device at index {deviceIndex} is no longer available.";
            SetStateAndMaybeNotify(MidiConnectionState.Error, null, null, errorMessage);
            return false;
        }

        if (TryOpenPortDescriptor(target.PrimaryPort, out TPort? openedPort, out MidiConnectionState openState, out errorMessage))
        {
            PublishOpenedPort(openedPort!, target, errorMessage);
            return true;
        }
        if ((openState != MidiConnectionState.PortBusy || target.PrimaryPort.BackendKind == MidiBackendKind.WinRt)
            && target.FallbackPort is { } fallback)
        {
            if (TryOpenPortDescriptor(fallback, out TPort? fallbackPort, out MidiConnectionState fallbackState, out string? fallbackErr))
            {
                PublishOpenedPort(fallbackPort!, target, fallbackErr);
                errorMessage = fallbackErr;
                return true;
            }
            if (fallbackState == MidiConnectionState.PortBusy)
            {
                openState = MidiConnectionState.PortBusy;
                errorMessage = fallbackErr;
            }
        }

        SetStateAndMaybeNotify(openState, openState == MidiConnectionState.PortBusy ? target.DeviceInfo : null, null, errorMessage);
        return false;
    }

    /// <summary>Closes the currently open MIDI port, if any.</summary>
    public void Close()
    {
        TPort? portToClose;
        bool wasActive;
        lock (_sync)
        {
            (portToClose, _activePort) = (_activePort, null);
            wasActive = _state != MidiConnectionState.Disconnected || _currentDevice is not null;
            _state = MidiConnectionState.Disconnected;
            _currentDevice = null;
            _currentAggregatedPort = null;
        }
        if (portToClose is not null)
        {
            DetachPortEvents(portToClose);
            portToClose.Dispose();
        }
        if (_notifyOnLifecycle && wasActive)
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Close();
        GC.SuppressFinalize(this);
    }

    private protected TPort? GetActivePort()
    {
        lock (_sync)
            return _disposed ? null : _activePort;
    }
    private protected abstract IReadOnlyList<MidiPortDescriptor> EnumerateBackendPorts(IMidiDeviceBackend backend);
    private protected abstract TPort? CreateBackendPort(IMidiDeviceBackend backend, string portId);
    private protected abstract bool OpenPort(TPort port, out string? errorMessage);
    private protected abstract MidiConnectionState GetPortState(TPort port);
    private protected abstract void AttachPortEvents(TPort port);
    private protected abstract void DetachPortEvents(TPort port);

    private protected void OnPortStateChanged(MidiConnectionState state, string? message)
    {
        if (state is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
            return;
        TPort? portToDispose = null;
        bool shouldNotify = false;
        lock (_sync)
        {
            if (!_disposed && _activePort is not null)
            {
                (portToDispose, _activePort, _currentAggregatedPort, _currentDevice, _state) = (_activePort, null, null, null, state);
                shouldNotify = true;
            }
        }
        if (portToDispose is not null)
        {
            DetachPortEvents(portToDispose);
            portToDispose.Dispose();
        }
        if (shouldNotify)
            StateChanged?.Invoke(state, message);
    }

    private bool TryOpenPortDescriptor(MidiPortDescriptor desc, out TPort? openedPort, out MidiConnectionState failureState, out string? errorMessage)
    {
        openedPort = null;
        failureState = MidiConnectionState.Error;
        IMidiDeviceBackend? backend = _backends.FirstOrDefault(b => b.Kind == desc.BackendKind);
        if (backend is null)
        {
            errorMessage = $"MIDI backend {desc.BackendKind} is unavailable.";
            return false;
        }
        TPort? candidate = CreateBackendPort(backend, desc.Id);
        if (candidate is null)
        {
            errorMessage = $"Could not create MIDI {_direction} port '{desc.Name}'.";
            return false;
        }
        if (OpenPort(candidate, out errorMessage))
        {
            openedPort = candidate;
            failureState = MidiConnectionState.Connected;
            return true;
        }
        failureState = GetPortState(candidate) == MidiConnectionState.PortBusy ? MidiConnectionState.PortBusy : MidiConnectionState.Error;
        candidate.Dispose();
        return false;
    }

    private void PublishOpenedPort(TPort port, AggregatedMidiPort target, string? message)
    {
        bool disposed;
        lock (_sync)
        {
            disposed = _disposed;
            if (!disposed)
            {
                (_activePort, _currentAggregatedPort, _currentDevice, _state) = (port, target, target.DeviceInfo, MidiConnectionState.Connected);
                AttachPortEvents(port);
            }
        }
        if (disposed)
        {
            port.Dispose();
            return;
        }
        if (_notifyOnLifecycle)
            StateChanged?.Invoke(MidiConnectionState.Connected, message ?? $"Connected to {target.DeviceInfo.Name}.");
    }

    private void SetStateAndMaybeNotify(MidiConnectionState state, MidiDeviceInfo? device, AggregatedMidiPort? port, string? message)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            (_state, _currentDevice, _currentAggregatedPort) = (state, device, port);
        }
        if (_notifyOnLifecycle)
            StateChanged?.Invoke(state, message);
    }
}

/// <summary><see cref="IMidiInput"/> implementation aggregating one or more <see cref="IMidiDeviceBackend"/> providers.</summary>
public sealed class BackendAggregatedMidiInput(IReadOnlyList<IMidiDeviceBackend> backends, IPracticeClock? clock = null)
    : AggregatedMidiEndpointBase<IMidiInputPort>(backends, nameof(BackendAggregatedMidiInput), "input", notifyOnLifecycle: true), IMidiInput
{
    private readonly IPracticeClock _clock = clock ?? StopwatchClock.Shared;

    /// <inheritdoc />
    public event Action<MidiInputEvent>? MessageReceived;

    private protected override IReadOnlyList<MidiPortDescriptor> EnumerateBackendPorts(IMidiDeviceBackend backend) => backend.GetInputPorts();
    private protected override IMidiInputPort? CreateBackendPort(IMidiDeviceBackend backend, string portId) => backend.CreateInputPort(portId, _clock);
    private protected override bool OpenPort(IMidiInputPort port, out string? errorMessage) => port.Open(out errorMessage);
    private protected override MidiConnectionState GetPortState(IMidiInputPort port) => port.State;
    private protected override void AttachPortEvents(IMidiInputPort port)
    {
        port.MessageReceived += OnPortMessageReceived;
        port.StateChanged += OnPortStateChanged;
    }
    private protected override void DetachPortEvents(IMidiInputPort port)
    {
        port.MessageReceived -= OnPortMessageReceived;
        port.StateChanged -= OnPortStateChanged;
    }
    private void OnPortMessageReceived(MidiInputEvent midiEvent) => MessageReceived?.Invoke(midiEvent);
}

/// <summary><see cref="IMidiOutput"/> implementation aggregating one or more <see cref="IMidiDeviceBackend"/> providers.</summary>
public sealed class BackendAggregatedMidiOutput(IReadOnlyList<IMidiDeviceBackend> backends)
    : AggregatedMidiEndpointBase<IMidiOutputPort>(backends, nameof(BackendAggregatedMidiOutput), "output", notifyOnLifecycle: false), IMidiOutput, IMidiOutputStatusNotifier
{
    /// <inheritdoc />
    public void SendNoteOn(int channel, int note, int velocity) => GetActivePort()?.SendNoteOn(channel, note, velocity);
    /// <inheritdoc />
    public void SendNoteOff(int channel, int note) => GetActivePort()?.SendNoteOff(channel, note);
    /// <inheritdoc />
    public void SendControlChange(int channel, int controller, int value) => GetActivePort()?.SendControlChange(channel, controller, value);
    /// <inheritdoc />
    public void SendAllNotesOff() => GetActivePort()?.SendAllNotesOff();
    private protected override IReadOnlyList<MidiPortDescriptor> EnumerateBackendPorts(IMidiDeviceBackend backend) => backend.GetOutputPorts();
    private protected override IMidiOutputPort? CreateBackendPort(IMidiDeviceBackend backend, string portId) => backend.CreateOutputPort(portId);
    private protected override bool OpenPort(IMidiOutputPort port, out string? errorMessage) => port.Open(out errorMessage);
    private protected override MidiConnectionState GetPortState(IMidiOutputPort port) => port.State;
    private protected override void AttachPortEvents(IMidiOutputPort port) => port.StateChanged += OnPortStateChanged;
    private protected override void DetachPortEvents(IMidiOutputPort port) => port.StateChanged -= OnPortStateChanged;
}
