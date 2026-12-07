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
    string Id,
    string Name,
    bool IsBle,
    MidiBackendKind BackendKind,
    ushort ManufacturerId = 0,
    ushort ProductId = 0,
    uint DriverVersion = 0,
    int NativeIndex = -1,
    bool SupportsMultiClient = false)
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

/// <summary>
/// Pure-managed abstraction over a Windows MIDI provider (such as WinMM or WinRT <c>Windows.Devices.Midi</c>)
/// enabling multi-backend aggregation and BLE MIDI support without native dependencies in <c>Stavefall.Midi</c>.
/// </summary>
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
public sealed record AggregatedMidiPort(
    int DeviceIndex,
    MidiPortDescriptor PrimaryPort,
    MidiPortDescriptor? FallbackPort,
    MidiDeviceInfo DeviceInfo);

/// <summary>Aggregates and deduplicates MIDI endpoints across multiple <see cref="IMidiDeviceBackend"/> providers.</summary>
public static class MidiPortAggregator
{
    private const int WinMmMaxNameChars = 31;

    /// <summary>
    /// Aggregates ports from one or more backends, preferring higher-priority transports (e.g. WinRT over WinMM
    /// for BLE and multi-client sharing) and deduplicating shared physical hardware endpoints cleanly.
    /// </summary>
    public static IReadOnlyList<AggregatedMidiPort> AggregateAndDeduplicate(IEnumerable<MidiPortDescriptor> ports)
    {
        ArgumentNullException.ThrowIfNull(ports);

        var perBackendBuckets = new Dictionary<MidiBackendKind, List<MidiPortDescriptor>>();
        foreach (MidiPortDescriptor port in ports)
        {
            if (port is null || string.IsNullOrWhiteSpace(port.Id))
            {
                continue;
            }

            if (!perBackendBuckets.TryGetValue(port.BackendKind, out List<MidiPortDescriptor>? bucket))
            {
                bucket = [];
                perBackendBuckets[port.BackendKind] = bucket;
            }

            bucket.Add(port);
        }

        if (perBackendBuckets.Count == 0)
        {
            return [];
        }

        // Process backends in preference order: WinRt -> Other -> Virtual -> WinMm.
        MidiBackendKind[] orderedKinds = [MidiBackendKind.WinRt, MidiBackendKind.Other, MidiBackendKind.Virtual, MidiBackendKind.WinMm];
        var entries = new List<MergedEntry>();

        for (int k = 0; k < orderedKinds.Length; k++)
        {
            if (!perBackendBuckets.TryGetValue(orderedKinds[k], out List<MidiPortDescriptor>? bucket))
            {
                continue;
            }

            var ordinalCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < bucket.Count; i++)
            {
                MidiPortDescriptor port = bucket[i];
                string canonName = CanonicalizeName(port.Name);
                int backendOrdinal = ordinalCounts.TryGetValue(canonName, out int prev) ? prev : 0;
                ordinalCounts[canonName] = backendOrdinal + 1;

                int existingIdx = FindMatchingMergedEntry(entries, port, canonName, backendOrdinal);
                if (existingIdx >= 0)
                {
                    MergedEntry existing = entries[existingIdx];
                    existing.Fallback ??= port;
                    if (!existing.Primary.HasHardwareIds && port.HasHardwareIds)
                    {
                        existing.Primary = existing.Primary with
                        {
                            ManufacturerId = port.ManufacturerId,
                            ProductId = port.ProductId,
                            DriverVersion = port.DriverVersion
                        };
                    }
                    if (!existing.Primary.IsBle && port.IsBle)
                    {
                        existing.Primary = existing.Primary with
                        {
                            IsBle = true
                        };
                    }
                }
                else
                {
                    entries.Add(new MergedEntry(port, canonName, backendOrdinal));
                }
            }
        }

        var result = new AggregatedMidiPort[entries.Count];
        var globalOrdinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            MidiPortDescriptor primary = entries[i].Primary;
            string name = string.IsNullOrWhiteSpace(primary.Name) ? $"MIDI Device {i}" : primary.Name.Trim();
            string identityKey = $"{name}\0{primary.ManufacturerId}\0{primary.ProductId}\0{primary.DriverVersion}";
            int dupOrdinal = globalOrdinals.TryGetValue(identityKey, out int existingCount) ? existingCount : 0;
            globalOrdinals[identityKey] = dupOrdinal + 1;

            var info = new MidiDeviceInfo(
                i,
                name,
                MidiDeviceInfo.MatchesRolandOrFp10(name),
                primary.ManufacturerId,
                primary.ProductId,
                primary.DriverVersion,
                dupOrdinal);

            result[i] = new AggregatedMidiPort(i, primary, entries[i].Fallback, info);
        }

        return Array.AsReadOnly(result);
    }

    private static int FindMatchingMergedEntry(
        List<MergedEntry> entries,
        MidiPortDescriptor candidate,
        string candidateCanonName,
        int candidateOrdinal)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            MergedEntry entry = entries[i];
            if (entry.BackendOrdinal != candidateOrdinal || entry.Primary.BackendKind == candidate.BackendKind)
            {
                continue;
            }

            if (string.Equals(entry.CanonicalName, candidateCanonName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }

            // WinMM truncates device names at 31 chars (MAXPNAMELEN - 1).
            if (candidate.BackendKind == MidiBackendKind.WinMm
                && candidateCanonName.Length == WinMmMaxNameChars
                && entry.CanonicalName.StartsWith(candidateCanonName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }

            if (entry.Primary.BackendKind == MidiBackendKind.WinMm
                && entry.CanonicalName.Length == WinMmMaxNameChars
                && candidateCanonName.StartsWith(entry.CanonicalName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string CanonicalizeName(string? name) => string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();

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

/// <summary>
/// <see cref="IMidiInput"/> implementation aggregating one or more <see cref="IMidiDeviceBackend"/> providers.
/// </summary>
public sealed class BackendAggregatedMidiInput : IMidiInput, IMidiDeviceIndexUpdatable
{
    private const string LogCategory = "BackendAggregatedMidiInput";

    private readonly IReadOnlyList<IMidiDeviceBackend> _backends;
    private readonly IPracticeClock _clock;
    private readonly Lock _sync = new();

    private IReadOnlyList<AggregatedMidiPort> _lastPorts = [];
    private IMidiInputPort? _activePort;
    private AggregatedMidiPort? _currentAggregatedPort;
    private MidiDeviceInfo? _currentDevice;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="BackendAggregatedMidiInput"/> over <paramref name="backends"/>.</summary>
    public BackendAggregatedMidiInput(IReadOnlyList<IMidiDeviceBackend> backends, IPracticeClock? clock = null)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
        _clock = clock ?? StopwatchClock.Shared;
    }

    /// <inheritdoc />
    public event Action<MidiInputEvent>? MessageReceived;

    /// <inheritdoc />
    public event Action<MidiConnectionState, string?>? StateChanged;

    /// <inheritdoc />
    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <inheritdoc />
    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
            {
                return _currentDevice;
            }
        }
    }

    /// <summary>Gets the metadata of the currently open aggregated port, including BLE and backend kind.</summary>
    public AggregatedMidiPort? CurrentPort
    {
        get
        {
            lock (_sync)
            {
                return _currentAggregatedPort;
            }
        }
    }

    /// <summary>Enumerates aggregated and deduplicated input ports across all backends.</summary>
    public IReadOnlyList<AggregatedMidiPort> GetAggregatedPorts()
    {
        var allPorts = new List<MidiPortDescriptor>();
        for (int i = 0; i < _backends.Count; i++)
        {
            try
            {
                IReadOnlyList<MidiPortDescriptor> backendPorts = _backends[i].GetInputPorts();
                for (int j = 0; j < backendPorts.Count; j++)
                {
                    allPorts.Add(backendPorts[j]);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, $"Backend {_backends[i].Kind} failed during input enumeration.", ex);
            }
        }

        IReadOnlyList<AggregatedMidiPort> aggregated = MidiPortAggregator.AggregateAndDeduplicate(allPorts);
        lock (_sync)
        {
            _lastPorts = aggregated;
        }
        return aggregated;
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        IReadOnlyList<AggregatedMidiPort> aggregated = GetAggregatedPorts();
        if (aggregated.Count == 0)
        {
            return [];
        }

        var devices = new MidiDeviceInfo[aggregated.Count];
        for (int i = 0; i < aggregated.Count; i++)
        {
            devices[i] = aggregated[i].DeviceInfo;
        }
        return Array.AsReadOnly(devices);
    }

    /// <inheritdoc />
    public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
    {
        ArgumentNullException.ThrowIfNull(updatedDevice);
        lock (_sync)
        {
            if (!_disposed && _state == MidiConnectionState.Connected && _currentDevice is not null)
            {
                _currentDevice = updatedDevice;
            }
        }
    }

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        Close();

        lock (_sync)
        {
            if (_disposed)
            {
                errorMessage = "MIDI input has been disposed.";
                return false;
            }
        }

        if (deviceIndex < 0)
        {
            errorMessage = $"Invalid MIDI input device index ({deviceIndex}).";
            SetStateAndNotify(MidiConnectionState.Error, null, null, errorMessage);
            return false;
        }

        IReadOnlyList<AggregatedMidiPort> ports = GetAggregatedPorts();
        AggregatedMidiPort? target = null;
        for (int i = 0; i < ports.Count; i++)
        {
            if (ports[i].DeviceIndex == deviceIndex)
            {
                target = ports[i];
                break;
            }
        }

        if (target is null)
        {
            errorMessage = $"MIDI input device at index {deviceIndex} is no longer available.";
            SetStateAndNotify(MidiConnectionState.Error, null, null, errorMessage);
            return false;
        }

        if (TryOpenPortDescriptor(target.PrimaryPort, out IMidiInputPort? openedPort, out MidiConnectionState openState, out errorMessage))
        {
            PublishOpenedPort(openedPort!, target, errorMessage);
            return true;
        }

        if (openState != MidiConnectionState.PortBusy && target.FallbackPort is { } fallback
            && TryOpenPortDescriptor(fallback, out IMidiInputPort? fallbackOpened, out MidiConnectionState fallbackState, out string? fallbackErr))
        {
            PublishOpenedPort(fallbackOpened!, target, fallbackErr);
            errorMessage = fallbackErr;
            return true;
        }

        SetStateAndNotify(openState, openState == MidiConnectionState.PortBusy ? target.DeviceInfo : null, null, errorMessage);
        return false;
    }

    /// <inheritdoc />
    public void Close()
    {
        IMidiInputPort? portToClose;
        bool wasConnectedOrBusy;
        lock (_sync)
        {
            portToClose = _activePort;
            _activePort = null;
            wasConnectedOrBusy = _state != MidiConnectionState.Disconnected || _currentDevice is not null;
            _state = MidiConnectionState.Disconnected;
            _currentDevice = null;
            _currentAggregatedPort = null;
        }

        if (portToClose is not null)
        {
            portToClose.MessageReceived -= OnPortMessageReceived;
            portToClose.StateChanged -= OnPortStateChanged;
            portToClose.Dispose();
        }

        if (wasConnectedOrBusy)
        {
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        Close();
    }

    private bool TryOpenPortDescriptor(
        MidiPortDescriptor descriptor,
        out IMidiInputPort? openedPort,
        out MidiConnectionState failureState,
        out string? errorMessage)
    {
        IMidiDeviceBackend? backend = FindBackend(descriptor.BackendKind);
        if (backend is null)
        {
            openedPort = null;
            failureState = MidiConnectionState.Error;
            errorMessage = $"MIDI backend {descriptor.BackendKind} is unavailable.";
            return false;
        }

        IMidiInputPort? candidate = backend.CreateInputPort(descriptor.Id, _clock);
        if (candidate is null)
        {
            openedPort = null;
            failureState = MidiConnectionState.Error;
            errorMessage = $"Could not create MIDI input port '{descriptor.Name}'.";
            return false;
        }

        if (candidate.Open(out errorMessage))
        {
            openedPort = candidate;
            failureState = MidiConnectionState.Connected;
            return true;
        }

        failureState = candidate.State == MidiConnectionState.PortBusy ? MidiConnectionState.PortBusy : MidiConnectionState.Error;
        candidate.Dispose();
        openedPort = null;
        return false;
    }

    private void PublishOpenedPort(IMidiInputPort port, AggregatedMidiPort target, string? message)
    {
        bool disposed;
        lock (_sync)
        {
            disposed = _disposed;
            if (!disposed)
            {
                _activePort = port;
                _currentAggregatedPort = target;
                _currentDevice = target.DeviceInfo;
                _state = MidiConnectionState.Connected;
                port.MessageReceived += OnPortMessageReceived;
                port.StateChanged += OnPortStateChanged;
            }
        }

        if (disposed)
        {
            port.Dispose();
            return;
        }

        StateChanged?.Invoke(MidiConnectionState.Connected, message ?? $"Connected to {target.DeviceInfo.Name}.");
    }

    private void SetStateAndNotify(MidiConnectionState state, MidiDeviceInfo? device, AggregatedMidiPort? port, string? message)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _state = state;
            _currentDevice = device;
            _currentAggregatedPort = port;
        }

        StateChanged?.Invoke(state, message);
    }

    private IMidiDeviceBackend? FindBackend(MidiBackendKind kind)
    {
        for (int i = 0; i < _backends.Count; i++)
        {
            if (_backends[i].Kind == kind)
            {
                return _backends[i];
            }
        }
        return null;
    }

    private void OnPortMessageReceived(MidiInputEvent midiEvent) => MessageReceived?.Invoke(midiEvent);

    private void OnPortStateChanged(MidiConnectionState state, string? message)
    {
        if (state is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
        {
            return;
        }

        IMidiInputPort? portToDispose = null;
        bool shouldNotify = false;
        lock (_sync)
        {
            if (!_disposed && _activePort is not null)
            {
                portToDispose = _activePort;
                _activePort = null;
                _currentAggregatedPort = null;
                _currentDevice = null;
                _state = state;
                shouldNotify = true;
            }
        }

        if (portToDispose is not null)
        {
            portToDispose.MessageReceived -= OnPortMessageReceived;
            portToDispose.StateChanged -= OnPortStateChanged;
            portToDispose.Dispose();
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke(state, message);
        }
    }
}

/// <summary>
/// <see cref="IMidiOutput"/> implementation aggregating one or more <see cref="IMidiDeviceBackend"/> providers.
/// </summary>
public sealed class BackendAggregatedMidiOutput : IMidiOutput, IMidiOutputStatusNotifier, IMidiDeviceIndexUpdatable
{
    private const string LogCategory = "BackendAggregatedMidiOutput";

    private readonly IReadOnlyList<IMidiDeviceBackend> _backends;
    private readonly Lock _sync = new();

    private IMidiOutputPort? _activePort;
    private AggregatedMidiPort? _currentAggregatedPort;
    private MidiDeviceInfo? _currentDevice;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="BackendAggregatedMidiOutput"/> over <paramref name="backends"/>.</summary>
    public BackendAggregatedMidiOutput(IReadOnlyList<IMidiDeviceBackend> backends)
    {
        _backends = backends ?? throw new ArgumentNullException(nameof(backends));
    }

    /// <inheritdoc />
    public event Action<MidiConnectionState, string?>? StateChanged;

    /// <inheritdoc />
    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    /// <inheritdoc />
    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
            {
                return _currentDevice;
            }
        }
    }

    /// <summary>Gets the metadata of the currently open aggregated output port.</summary>
    public AggregatedMidiPort? CurrentPort
    {
        get
        {
            lock (_sync)
            {
                return _currentAggregatedPort;
            }
        }
    }

    /// <summary>Enumerates aggregated and deduplicated output ports across all backends.</summary>
    public IReadOnlyList<AggregatedMidiPort> GetAggregatedPorts()
    {
        var allPorts = new List<MidiPortDescriptor>();
        for (int i = 0; i < _backends.Count; i++)
        {
            try
            {
                IReadOnlyList<MidiPortDescriptor> backendPorts = _backends[i].GetOutputPorts();
                for (int j = 0; j < backendPorts.Count; j++)
                {
                    allPorts.Add(backendPorts[j]);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, $"Backend {_backends[i].Kind} failed during output enumeration.", ex);
            }
        }

        return MidiPortAggregator.AggregateAndDeduplicate(allPorts);
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        IReadOnlyList<AggregatedMidiPort> aggregated = GetAggregatedPorts();
        if (aggregated.Count == 0)
        {
            return [];
        }

        var devices = new MidiDeviceInfo[aggregated.Count];
        for (int i = 0; i < aggregated.Count; i++)
        {
            devices[i] = aggregated[i].DeviceInfo;
        }
        return Array.AsReadOnly(devices);
    }

    /// <inheritdoc />
    public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
    {
        ArgumentNullException.ThrowIfNull(updatedDevice);
        lock (_sync)
        {
            if (!_disposed && _state == MidiConnectionState.Connected && _currentDevice is not null)
            {
                _currentDevice = updatedDevice;
            }
        }
    }

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        Close();

        lock (_sync)
        {
            if (_disposed)
            {
                errorMessage = "MIDI output has been disposed.";
                return false;
            }
        }

        if (deviceIndex < 0)
        {
            errorMessage = $"Invalid MIDI output device index ({deviceIndex}).";
            SetState(MidiConnectionState.Error, null, null);
            return false;
        }

        IReadOnlyList<AggregatedMidiPort> ports = GetAggregatedPorts();
        AggregatedMidiPort? target = null;
        for (int i = 0; i < ports.Count; i++)
        {
            if (ports[i].DeviceIndex == deviceIndex)
            {
                target = ports[i];
                break;
            }
        }

        if (target is null)
        {
            errorMessage = $"MIDI output device at index {deviceIndex} is no longer available.";
            SetState(MidiConnectionState.Error, null, null);
            return false;
        }

        if (TryOpenPortDescriptor(target.PrimaryPort, out IMidiOutputPort? openedPort, out MidiConnectionState openState, out errorMessage))
        {
            PublishOpenedPort(openedPort!, target);
            return true;
        }

        if (openState != MidiConnectionState.PortBusy && target.FallbackPort is { } fallback
            && TryOpenPortDescriptor(fallback, out IMidiOutputPort? fallbackPort, out _, out string? fallbackErr))
        {
            PublishOpenedPort(fallbackPort!, target);
            errorMessage = fallbackErr;
            return true;
        }

        SetState(openState, openState == MidiConnectionState.PortBusy ? target.DeviceInfo : null, null);
        return false;
    }

    /// <inheritdoc />
    public void SendNoteOn(int channel, int note, int velocity)
    {
        IMidiOutputPort? port = GetActivePort();
        port?.SendNoteOn(channel, note, velocity);
    }

    /// <inheritdoc />
    public void SendNoteOff(int channel, int note)
    {
        IMidiOutputPort? port = GetActivePort();
        port?.SendNoteOff(channel, note);
    }

    /// <inheritdoc />
    public void SendControlChange(int channel, int controller, int value)
    {
        IMidiOutputPort? port = GetActivePort();
        port?.SendControlChange(channel, controller, value);
    }

    /// <inheritdoc />
    public void SendAllNotesOff()
    {
        IMidiOutputPort? port = GetActivePort();
        port?.SendAllNotesOff();
    }

    /// <inheritdoc />
    public void Close()
    {
        IMidiOutputPort? portToClose;
        lock (_sync)
        {
            portToClose = _activePort;
            _activePort = null;
            _currentAggregatedPort = null;
            _currentDevice = null;
            _state = MidiConnectionState.Disconnected;
        }

        if (portToClose is not null)
        {
            portToClose.StateChanged -= OnPortStateChanged;
            portToClose.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        Close();
    }

    private IMidiOutputPort? GetActivePort()
    {
        lock (_sync)
        {
            return _disposed ? null : _activePort;
        }
    }

    private bool TryOpenPortDescriptor(
        MidiPortDescriptor descriptor,
        out IMidiOutputPort? openedPort,
        out MidiConnectionState failureState,
        out string? errorMessage)
    {
        IMidiDeviceBackend? backend = FindBackend(descriptor.BackendKind);
        if (backend is null)
        {
            openedPort = null;
            failureState = MidiConnectionState.Error;
            errorMessage = $"MIDI backend {descriptor.BackendKind} is unavailable.";
            return false;
        }

        IMidiOutputPort? candidate = backend.CreateOutputPort(descriptor.Id);
        if (candidate is null)
        {
            openedPort = null;
            failureState = MidiConnectionState.Error;
            errorMessage = $"Could not create MIDI output port '{descriptor.Name}'.";
            return false;
        }

        if (candidate.Open(out errorMessage))
        {
            openedPort = candidate;
            failureState = MidiConnectionState.Connected;
            return true;
        }

        failureState = candidate.State == MidiConnectionState.PortBusy ? MidiConnectionState.PortBusy : MidiConnectionState.Error;
        candidate.Dispose();
        openedPort = null;
        return false;
    }

    private void PublishOpenedPort(IMidiOutputPort port, AggregatedMidiPort target)
    {
        bool disposed;
        lock (_sync)
        {
            disposed = _disposed;
            if (!disposed)
            {
                _activePort = port;
                _currentAggregatedPort = target;
                _currentDevice = target.DeviceInfo;
                _state = MidiConnectionState.Connected;
                port.StateChanged += OnPortStateChanged;
            }
        }

        if (disposed)
        {
            port.Dispose();
        }
    }

    private void SetState(MidiConnectionState state, MidiDeviceInfo? device, AggregatedMidiPort? port)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _state = state;
            _currentDevice = device;
            _currentAggregatedPort = port;
        }
    }

    private IMidiDeviceBackend? FindBackend(MidiBackendKind kind)
    {
        for (int i = 0; i < _backends.Count; i++)
        {
            if (_backends[i].Kind == kind)
            {
                return _backends[i];
            }
        }
        return null;
    }

    private void OnPortStateChanged(MidiConnectionState state, string? message)
    {
        if (state is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
        {
            return;
        }

        IMidiOutputPort? portToDispose = null;
        bool shouldNotify = false;
        lock (_sync)
        {
            if (!_disposed && _activePort is not null)
            {
                portToDispose = _activePort;
                _activePort = null;
                _currentAggregatedPort = null;
                _currentDevice = null;
                _state = state;
                shouldNotify = true;
            }
        }

        if (portToDispose is not null)
        {
            portToDispose.StateChanged -= OnPortStateChanged;
            portToDispose.Dispose();
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke(state, message);
        }
    }
}
