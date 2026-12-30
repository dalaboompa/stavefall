using System.Runtime.InteropServices;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Windows.Devices.Enumeration;
using Windows.Devices.Midi;

namespace Stavefall.App.Midi;

/// <summary>
/// WinRT (<c>Windows.Devices.Midi</c>) implementation of <see cref="IMidiDeviceBackend"/>
/// providing cached non-blocking <see cref="DeviceWatcher"/> discovery, Bluetooth Low Energy (BLE)
/// MIDI support, multi-client port sharing, timeout handle disposal, and epoch-guarded output sends.
/// </summary>
public sealed class WinRtMidiBackend : IMidiDeviceBackend
{
    private const string LogCategory = "WinRtMidiBackend";
    private const string ProtocolIdProperty = "System.Devices.Aep.ProtocolId";
    private const string ContainerIdProperty = "System.Devices.ContainerId";
    private const string DeviceInstanceIdProperty = "System.Devices.DeviceInstanceId";
    private const string BleProtocolGuid = "{bb7bb05e-5972-42b5-94fc-76eaa7084d49}";
    private static readonly TimeSpan WinRtOpTimeout = TimeSpan.FromSeconds(3);
    private static readonly string[] AdditionalDeviceProperties = [ProtocolIdProperty, ContainerIdProperty, DeviceInstanceIdProperty];

    private readonly Lock _watcherLock = new();
    private WinRtDeviceWatcher? _inWatcher, _outWatcher;
    private bool _loggedEnumerationWarning;
    private volatile bool _disposed;

    /// <summary>Initializes a new <see cref="WinRtMidiBackend"/>.</summary>
    public WinRtMidiBackend(bool enableWatchers = true)
    {
        if (enableWatchers && OperatingSystem.IsWindows())
            TryStartWatchers();
    }

    /// <inheritdoc />
    public MidiBackendKind Kind => MidiBackendKind.WinRt;

    /// <inheritdoc />
    public event Action? DevicesChanged;

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetInputPorts() => EnumeratePortsSafe(isInput: true);

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetOutputPorts() => EnumeratePortsSafe(isInput: false);

    /// <inheritdoc />
    public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null)
        => _disposed || string.IsNullOrWhiteSpace(portId) || !OperatingSystem.IsWindows() ? null : new WinRtMidiInputPort(portId, clock ?? StopwatchClock.Shared);

    /// <inheritdoc />
    public IMidiOutputPort? CreateOutputPort(string portId)
        => _disposed || string.IsNullOrWhiteSpace(portId) || !OperatingSystem.IsWindows() ? null : new WinRtMidiOutputPort(portId);

    /// <summary>Determines whether a WinRT device identifier, name, or protocol GUID represents a Bluetooth LE MIDI device.</summary>
    public static bool IsBleMidiDevice(string? deviceId, string? deviceName, string? protocolId = null)
        => (!string.IsNullOrWhiteSpace(protocolId) && string.Equals(protocolId.Trim(), BleProtocolGuid, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(deviceId) && (deviceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                || deviceId.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                || deviceId.Contains(BleProtocolGuid, StringComparison.OrdinalIgnoreCase)))
            || (!string.IsNullOrWhiteSpace(deviceName) && (deviceName.Contains("BLE", StringComparison.OrdinalIgnoreCase)
                || deviceName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Converts a WinRT <see cref="IMidiMessage"/> into a normalized <see cref="MidiInputEvent"/> when relevant.</summary>
    public static bool TryConvertWinRtMessage(IMidiMessage? message, long timestampTicks, out MidiInputEvent midiEvent)
    {
        switch (message)
        {
            case MidiNoteOnMessage noteOn:
                byte ch = (byte)(noteOn.Channel & 0x0F), note = (byte)(noteOn.Note & 0x7F), vel = (byte)(noteOn.Velocity & 0x7F);
                midiEvent = vel == 0
                    ? new MidiInputEvent(timestampTicks, (byte)(0x80 | ch), note, 0, MidiEventKind.NoteOff)
                    : new MidiInputEvent(timestampTicks, (byte)(0x90 | ch), note, vel, MidiEventKind.NoteOn);
                return true;
            case MidiNoteOffMessage noteOff:
                midiEvent = new MidiInputEvent(timestampTicks, (byte)(0x80 | (noteOff.Channel & 0x0F)), (byte)(noteOff.Note & 0x7F), 0, MidiEventKind.NoteOff);
                return true;
            case MidiControlChangeMessage cc:
                byte cCh = (byte)(cc.Channel & 0x0F), controller = (byte)(cc.Controller & 0x7F), value = (byte)(cc.ControlValue & 0x7F);
                if (controller == MidiInputEvent.SustainControllerNumber)
                {
                    midiEvent = new MidiInputEvent(timestampTicks, (byte)(0xB0 | cCh), controller, value, MidiEventKind.Sustain);
                    return true;
                }
                if (controller is MidiInputEvent.AllSoundOffControllerNumber or MidiInputEvent.AllNotesOffControllerNumber)
                {
                    midiEvent = new MidiInputEvent(timestampTicks, (byte)(0xB0 | cCh), controller, value, MidiEventKind.ControlChange);
                    return true;
                }
                break;
        }
        midiEvent = default;
        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_watcherLock)
            StopWatchersLocked();
    }

    internal static IMidiInputPort CreateTestableInputPortForTest(
        string portId, Func<CancellationToken, Task<IDisposable?>> openFactory, TimeSpan? opTimeout = null) =>
        new TestableWinRtInputPort(portId, openFactory, opTimeout ?? WinRtOpTimeout);

    internal static IMidiOutputPort CreateTestableOutputPortForTest(
        string portId, Func<CancellationToken, Task<IMidiOutPort?>> openFactory, TimeSpan? opTimeout = null) =>
        new WinRtMidiOutputPort(portId, openFactory, opTimeout ?? WinRtOpTimeout);

    private MidiPortDescriptor[] EnumeratePortsSafe(bool isInput)
    {
        if (_disposed || !OperatingSystem.IsWindows())
            return [];

        // AUD-P0-04: serve cached DeviceWatcher snapshot in O(1) without ever blocking the caller on FindAllAsync().
        WinRtDeviceWatcher? watcher;
        lock (_watcherLock)
            watcher = isInput ? _inWatcher : _outWatcher;
        if (watcher is not null)
            return watcher.GetCachedPorts();

        try
        {
            string selector = isInput ? MidiInPort.GetDeviceSelector() : MidiOutPort.GetDeviceSelector();
            using var timeoutCts = new CancellationTokenSource(WinRtOpTimeout);
            CancellationToken timeoutToken = timeoutCts.Token;
            DeviceInformationCollection? devices = Task.Run(() => DeviceInformation.FindAllAsync(selector, AdditionalDeviceProperties).AsTask(timeoutToken))
                .WaitAsync(WinRtOpTimeout).GetAwaiter().GetResult();
            if (devices is null || devices.Count == 0)
                return [];

            var list = new List<MidiPortDescriptor>(devices.Count);
            for (int i = 0; i < devices.Count; i++)
            {
                DeviceInformation dev = devices[i];
                if (string.IsNullOrWhiteSpace(dev.Id))
                    continue;
                list.Add(BuildDescriptor(dev, isInput, i));
            }
            return list.Count == 0 ? [] : list.ToArray();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or OperationCanceledException or PlatformNotSupportedException)
        {
            if (!_loggedEnumerationWarning)
            {
                _loggedEnumerationWarning = true;
                AppLog.Warn(LogCategory, "WinRT MIDI enumeration unavailable on this host; falling back cleanly.", ex);
            }
            return [];
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Unexpected WinRT MIDI enumeration error.", ex);
            return [];
        }
    }

    private static MidiPortDescriptor BuildDescriptor(DeviceInformation dev, bool isInput, int fallbackIndex)
    {
        string name = string.IsNullOrWhiteSpace(dev.Name) ? $"WinRT MIDI {(isInput ? "Input" : "Output")} {fallbackIndex}" : dev.Name.Trim();
        string? protocolId = dev.Properties.TryGetValue(ProtocolIdProperty, out object? protoObj) ? protoObj?.ToString() : null;
        return new MidiPortDescriptor(dev.Id, name, IsBleMidiDevice(dev.Id, name, protocolId), MidiBackendKind.WinRt, SupportsMultiClient: true);
    }

    private void TryStartWatchers()
    {
        lock (_watcherLock)
        {
            if (_disposed || _inWatcher is not null || _outWatcher is not null)
                return;
            try
            {
                _inWatcher = new WinRtDeviceWatcher(MidiInPort.GetDeviceSelector(), isInput: true, OnWatcherChanged);
                _outWatcher = new WinRtDeviceWatcher(MidiOutPort.GetDeviceSelector(), isInput: false, OnWatcherChanged);
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, "Could not start WinRT MIDI DeviceWatchers.", ex);
                StopWatchersLocked();
            }
        }
    }

    private void StopWatchersLocked()
    {
        _inWatcher?.Dispose();
        _outWatcher?.Dispose();
        _inWatcher = _outWatcher = null;
    }

    private void OnWatcherChanged()
    {
        if (!_disposed)
            DevicesChanged?.Invoke();
    }

    private sealed class WinRtDeviceWatcher : IDisposable
    {
        private readonly DeviceWatcher _watcher;
        private readonly bool _isInput;
        private readonly Action _onChanged;
        private readonly Lock _cacheLock = new();
        private readonly Dictionary<string, MidiPortDescriptor> _portsById = new(StringComparer.OrdinalIgnoreCase);
        private MidiPortDescriptor[] _snapshot = [];
        private volatile bool _enumerationDone;
        private volatile bool _disposed;
        private int _hasPendingInitialDevices;

        public WinRtDeviceWatcher(string selector, bool isInput, Action onChanged)
        {
            _isInput = isInput;
            _onChanged = onChanged;
            _watcher = DeviceInformation.CreateWatcher(selector, AdditionalDeviceProperties);
            _watcher.Added += OnAdded;
            _watcher.Removed += OnRemoved;
            _watcher.Updated += OnUpdated;
            _watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher.Start();
        }

        public MidiPortDescriptor[] GetCachedPorts() => Volatile.Read(ref _snapshot);

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _watcher.Added -= OnAdded;
            _watcher.Removed -= OnRemoved;
            _watcher.Updated -= OnUpdated;
            _watcher.EnumerationCompleted -= OnEnumerationCompleted;
            try
            {
                if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                    _watcher.Stop();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                AppLog.Warn(LogCategory, "Ignoring WinRT DeviceWatcher stop failure.", ex);
            }
        }

        private void OnEnumerationCompleted(DeviceWatcher sender, object args)
        {
            if (_disposed)
                return;
            _enumerationDone = true;
            if (Interlocked.Exchange(ref _hasPendingInitialDevices, 0) != 0)
                _onChanged();
        }

        private void OnAdded(DeviceWatcher sender, DeviceInformation args)
        {
            if (_disposed || string.IsNullOrWhiteSpace(args.Id))
                return;
            lock (_cacheLock)
            {
                _portsById[args.Id] = BuildDescriptor(args, _isInput, _portsById.Count);
                RebuildSnapshotLocked();
            }
            if (_enumerationDone)
                _onChanged();
            else
                Volatile.Write(ref _hasPendingInitialDevices, 1);
        }

        private void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed || string.IsNullOrWhiteSpace(args.Id))
                return;
            bool changed = false;
            lock (_cacheLock)
            {
                if (_portsById.TryGetValue(args.Id, out MidiPortDescriptor? existing)
                    && args.Properties.TryGetValue(ProtocolIdProperty, out object? protoObj))
                {
                    bool nextBle = IsBleMidiDevice(existing.Id, existing.Name, protoObj?.ToString());
                    if (nextBle != existing.IsBle)
                    {
                        _portsById[args.Id] = existing with
                        {
                            IsBle = nextBle
                        };
                        RebuildSnapshotLocked();
                        changed = true;
                    }
                }
            }
            if (_enumerationDone && changed)
                _onChanged();
        }

        private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed || string.IsNullOrWhiteSpace(args.Id))
                return;
            bool removed;
            lock (_cacheLock)
            {
                removed = _portsById.Remove(args.Id);
                if (removed)
                    RebuildSnapshotLocked();
            }
            if (_enumerationDone && removed)
                _onChanged();
        }

        private void RebuildSnapshotLocked()
        {
            if (_portsById.Count == 0)
            {
                Volatile.Write(ref _snapshot, []);
                return;
            }
            var arr = new MidiPortDescriptor[_portsById.Count];
            int idx = 0;
            foreach (MidiPortDescriptor desc in _portsById.Values)
                arr[idx++] = desc;
            Volatile.Write(ref _snapshot, arr);
        }
    }

    private abstract class WinRtPortBase<TPort>(string portId, string directionLabel, TimeSpan? opTimeout = null) : IDisposable where TPort : class, IDisposable
    {
        private const int HResultAccessDenied = unchecked((int)0x80070005), HResultSharingViolation = unchecked((int)0x80070020);
        private readonly TimeSpan _opTimeout = opTimeout ?? WinRtOpTimeout;
        protected readonly Lock Sync = new();
        protected readonly string PortId = portId;
        protected TPort? ActivePort;
        protected long OpenEpoch;
        protected MidiConnectionState PortState = MidiConnectionState.Disconnected;
        protected volatile bool Disposed;

        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State
        {
            get
            {
                lock (Sync)
                    return PortState;
            }
        }

        protected abstract Task<TPort?> OpenNativeAsync(CancellationToken cancellationToken);
        protected virtual void AttachPortLocked(TPort port)
        {
        }
        protected virtual void DetachPort(TPort port)
        {
        }
        protected virtual void OnBeforeClose()
        {
        }
        protected void RaiseStateChanged(MidiConnectionState state, string? message) => StateChanged?.Invoke(state, message);

        public bool Open(out string? errorMessage)
        {
            Close();
            lock (Sync)
            {
                if (Disposed)
                {
                    errorMessage = $"WinRT MIDI {directionLabel} port has been disposed.";
                    return false;
                }
                PortState = MidiConnectionState.Connecting;
            }

            using var timeoutCts = new CancellationTokenSource(_opTimeout);
            CancellationToken timeoutToken = timeoutCts.Token;
            Task<TPort?> openTask = Task.Run(() => OpenNativeAsync(timeoutToken));
            try
            {
                TPort? port = openTask.WaitAsync(_opTimeout).GetAwaiter().GetResult();
                if (port is null)
                {
                    // AUD-P0-04 / AM-09: FromIdAsync()==null occurs for vendor/WinMM driver quirks too;
                    // map to Error (not PortBusy) so AggregatedMidiEndpointBase cleanly falls back to WinMM.
                    return FailOpen(MidiConnectionState.Error, $"WinRT MIDI {directionLabel} port could not be opened (unavailable or busy).", out errorMessage);
                }

                bool disposedDuringOpen;
                lock (Sync)
                {
                    disposedDuringOpen = Disposed;
                    if (!disposedDuringOpen)
                    {
                        OpenEpoch++;
                        ActivePort = port;
                        PortState = MidiConnectionState.Connected;
                        AttachPortLocked(port);
                    }
                }
                if (disposedDuringOpen)
                {
                    port.Dispose();
                    errorMessage = $"WinRT MIDI {directionLabel} port was disposed while opening.";
                    return false;
                }

                errorMessage = null;
                StateChanged?.Invoke(MidiConnectionState.Connected, null);
                return true;
            }
            catch (TimeoutException)
            {
                timeoutCts.Cancel();
                AttachLateDisposeContinuation(openTask);
                return FailOpen(MidiConnectionState.Error, $"Timed out opening WinRT MIDI {directionLabel} port.", out errorMessage);
            }
            catch (OperationCanceledException)
            {
                AttachLateDisposeContinuation(openTask);
                return FailOpen(MidiConnectionState.Error, $"Timed out opening WinRT MIDI {directionLabel} port.", out errorMessage);
            }
            catch (COMException ex) when (ex.HResult is HResultAccessDenied or HResultSharingViolation)
            {
                return FailOpen(MidiConnectionState.PortBusy, $"WinRT MIDI {directionLabel} port is busy or denied access (0x{ex.HResult:X8}).", out errorMessage);
            }
            catch (Exception ex)
            {
                return FailOpen(MidiConnectionState.Error, $"Could not open WinRT MIDI {directionLabel} port: {ex.Message}", out errorMessage);
            }
        }

        public void Close()
        {
            OnBeforeClose();
            TPort? toDispose;
            bool wasActive;
            lock (Sync)
            {
                OpenEpoch++;
                (toDispose, ActivePort) = (ActivePort, null);
                wasActive = PortState != MidiConnectionState.Disconnected;
                PortState = MidiConnectionState.Disconnected;
            }
            if (toDispose is not null)
            {
                DetachPort(toDispose);
                toDispose.Dispose();
            }
            if (wasActive)
                StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }

        public void Dispose()
        {
            lock (Sync)
            {
                if (Disposed)
                    return;
                Disposed = true;
            }
            Close();
            GC.SuppressFinalize(this);
        }

        private bool FailOpen(MidiConnectionState state, string msg, out string? errorMessage)
        {
            lock (Sync)
                PortState = state;
            errorMessage = msg;
            StateChanged?.Invoke(state, msg);
            return false;
        }

        private static void AttachLateDisposeContinuation(Task<TPort?> openTask)
        {
            _ = openTask.ContinueWith(
                static t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        try
                        {
                            t.Result?.Dispose();
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn(LogCategory, "Failed to dispose late-opened WinRT MIDI port after timeout.", ex);
                        }
                    }
                    else if (t.IsFaulted)
                    {
                        _ = t.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed class WinRtMidiInputPort(string portId, IPracticeClock clock) : WinRtPortBase<MidiInPort>(portId, "input"), IMidiInputPort
    {
        public event Action<MidiInputEvent>? MessageReceived;
        protected override Task<MidiInPort?> OpenNativeAsync(CancellationToken cancellationToken) => MidiInPort.FromIdAsync(PortId).AsTask(cancellationToken);
        protected override void AttachPortLocked(MidiInPort port) => port.MessageReceived += OnWinRtMessageReceived;
        protected override void DetachPort(MidiInPort port) => port.MessageReceived -= OnWinRtMessageReceived;

        private void OnWinRtMessageReceived(MidiInPort sender, MidiMessageReceivedEventArgs args)
        {
            if (!Disposed && TryConvertWinRtMessage(args.Message, clock.NowTicks, out MidiInputEvent evt))
                MessageReceived?.Invoke(evt);
        }
    }

    private sealed class TestableWinRtInputPort(string portId, Func<CancellationToken, Task<IDisposable?>> openFactory, TimeSpan opTimeout)
        : WinRtPortBase<IDisposable>(portId, "input", opTimeout), IMidiInputPort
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

        protected override Task<IDisposable?> OpenNativeAsync(CancellationToken cancellationToken) => openFactory(cancellationToken);
    }

    private sealed class WinRtMidiOutputPort(
        string portId, Func<CancellationToken, Task<IMidiOutPort?>>? openFactory = null, TimeSpan? opTimeout = null)
        : WinRtPortBase<IMidiOutPort>(portId, "output", opTimeout), IMidiOutputPort
    {
        private ushort _dirtyChannelsMask;

        protected override Task<IMidiOutPort?> OpenNativeAsync(CancellationToken cancellationToken) =>
            openFactory is not null ? openFactory(cancellationToken) : MidiOutPort.FromIdAsync(PortId).AsTask(cancellationToken);

        protected override void AttachPortLocked(IMidiOutPort port) => _dirtyChannelsMask = 0;

        protected override void OnBeforeClose()
        {
            SendAllNotesOff();
            lock (Sync)
                _dirtyChannelsMask = 0;
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
            byte ch = (byte)Math.Clamp(channel, 0, 15), n = (byte)Math.Clamp(note, 0, 127), vel = (byte)Math.Clamp(velocity, 0, 127);
            if (vel == 0)
                SendNoteOff(ch, n);
            else
                SendMessageCore(ch, new MidiNoteOnMessage(ch, n, vel), markDirty: true);
        }

        public void SendNoteOff(int channel, int note)
            => SendMessageCore((byte)Math.Clamp(channel, 0, 15), new MidiNoteOffMessage((byte)Math.Clamp(channel, 0, 15), (byte)Math.Clamp(note, 0, 127), 0), markDirty: false);

        public void SendControlChange(int channel, int controller, int value)
        {
            byte ch = (byte)Math.Clamp(channel, 0, 15);
            SendMessageCore(ch, new MidiControlChangeMessage(ch, (byte)Math.Clamp(controller, 0, 127), (byte)Math.Clamp(value, 0, 127)), markDirty: true);
        }

        public void SendAllNotesOff()
        {
            IMidiOutPort? port;
            long epoch;
            ushort mask;
            lock (Sync)
            {
                if (Disposed || ActivePort is null || _dirtyChannelsMask == 0)
                    return;
                (port, epoch, mask, _dirtyChannelsMask) = (ActivePort, OpenEpoch, _dirtyChannelsMask, 0);
            }

            try
            {
                for (int ch = 0; ch < 16; ch++)
                {
                    if ((mask & (1 << ch)) == 0)
                        continue;
                    byte c = (byte)ch;
                    port.SendMessage(new MidiControlChangeMessage(c, MidiInputEvent.SustainControllerNumber, 0));
                    port.SendMessage(new MidiControlChangeMessage(c, MidiInputEvent.AllNotesOffControllerNumber, 0));
                    port.SendMessage(new MidiControlChangeMessage(c, MidiInputEvent.AllSoundOffControllerNumber, 0));
                }
            }
            catch (Exception ex)
            {
                HandleSendFailure(port, epoch, ex);
            }
        }

        private void SendMessageCore(byte channel, IMidiMessage message, bool markDirty)
        {
            IMidiOutPort? port;
            long epoch;
            lock (Sync)
            {
                if (Disposed || ActivePort is null)
                    return;
                (port, epoch) = (ActivePort, OpenEpoch);
                if (markDirty)
                    _dirtyChannelsMask |= (ushort)(1 << channel);
            }
            try
            {
                port.SendMessage(message);
            }
            catch (Exception ex)
            {
                HandleSendFailure(port, epoch, ex);
            }
        }

        private void HandleSendFailure(IMidiOutPort failedPort, long failedEpoch, Exception ex)
        {
            IMidiOutPort? toDispose = null;
            bool shouldNotify = false;
            lock (Sync)
            {
                if (Disposed || OpenEpoch != failedEpoch || !ReferenceEquals(ActivePort, failedPort))
                    return;
                OpenEpoch++;
                (toDispose, ActivePort, _dirtyChannelsMask, PortState) = (ActivePort, null, 0, MidiConnectionState.Error);
                shouldNotify = true;
            }
            toDispose?.Dispose();
            if (shouldNotify)
                RaiseStateChanged(MidiConnectionState.Error, $"WinRT MIDI output failed: {ex.Message}");
        }
    }
}
