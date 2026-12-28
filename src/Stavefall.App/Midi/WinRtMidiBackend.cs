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
/// providing Bluetooth Low Energy (BLE) MIDI discovery, multi-client port sharing, and
/// <see cref="DeviceWatcher"/> hotplug notifications.
/// </summary>
public sealed class WinRtMidiBackend : IMidiDeviceBackend
{
    private const string LogCategory = "WinRtMidiBackend";
    private const string ProtocolIdProperty = "System.Devices.Aep.ProtocolId";
    private const string BleProtocolGuid = "{bb7bb05e-5972-42b5-94fc-76eaa7084d49}";
    private static readonly TimeSpan WinRtOpTimeout = TimeSpan.FromSeconds(3);
    private static readonly string[] AdditionalDeviceProperties = [ProtocolIdProperty];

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

    private MidiPortDescriptor[] EnumeratePortsSafe(bool isInput)
    {
        if (_disposed || !OperatingSystem.IsWindows())
            return [];
        try
        {
            string selector = isInput ? MidiInPort.GetDeviceSelector() : MidiOutPort.GetDeviceSelector();
            DeviceInformationCollection? devices = Task.Run(() => DeviceInformation.FindAllAsync(selector, AdditionalDeviceProperties).AsTask())
                .WaitAsync(WinRtOpTimeout).GetAwaiter().GetResult();
            if (devices is null || devices.Count == 0)
                return [];

            var list = new List<MidiPortDescriptor>(devices.Count);
            for (int i = 0; i < devices.Count; i++)
            {
                DeviceInformation dev = devices[i];
                if (string.IsNullOrWhiteSpace(dev.Id))
                    continue;
                string name = string.IsNullOrWhiteSpace(dev.Name) ? $"WinRT MIDI {(isInput ? "Input" : "Output")} {i}" : dev.Name.Trim();
                string? protocolId = dev.Properties.TryGetValue(ProtocolIdProperty, out object? protoObj) ? protoObj?.ToString() : null;
                list.Add(new MidiPortDescriptor(dev.Id, name, IsBleMidiDevice(dev.Id, name, protocolId), MidiBackendKind.WinRt, SupportsMultiClient: true));
            }
            return list.Count == 0 ? [] : list.ToArray();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or PlatformNotSupportedException)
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

    private void TryStartWatchers()
    {
        lock (_watcherLock)
        {
            if (_disposed || _inWatcher is not null || _outWatcher is not null)
                return;
            try
            {
                _inWatcher = new WinRtDeviceWatcher(MidiInPort.GetDeviceSelector(), OnWatcherChanged);
                _outWatcher = new WinRtDeviceWatcher(MidiOutPort.GetDeviceSelector(), OnWatcherChanged);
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
        private readonly Action _onChanged;
        private bool _enumerationDone;

        public WinRtDeviceWatcher(string selector, Action onChanged)
        {
            _onChanged = onChanged;
            _watcher = DeviceInformation.CreateWatcher(selector);
            _watcher.Added += OnAdded;
            _watcher.Removed += OnUpdatedOrRemoved;
            _watcher.Updated += OnUpdatedOrRemoved;
            _watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher.Start();
        }

        public void Dispose()
        {
            _watcher.Added -= OnAdded;
            _watcher.Removed -= OnUpdatedOrRemoved;
            _watcher.Updated -= OnUpdatedOrRemoved;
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

        private void OnEnumerationCompleted(DeviceWatcher sender, object args) => _enumerationDone = true;
        private void OnAdded(DeviceWatcher sender, DeviceInformation args)
        {
            if (_enumerationDone)
                _onChanged();
        }
        private void OnUpdatedOrRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_enumerationDone)
                _onChanged();
        }
    }

    private abstract class WinRtPortBase<TPort>(string portId, string directionLabel) : IDisposable where TPort : class, IDisposable
    {
        private const int HResultAccessDenied = unchecked((int)0x80070005), HResultSharingViolation = unchecked((int)0x80070020);
        protected readonly Lock Sync = new();
        protected readonly string PortId = portId;
        protected TPort? ActivePort;
        protected MidiConnectionState PortState = MidiConnectionState.Disconnected;
        protected bool Disposed;

        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State
        {
            get
            {
                lock (Sync)
                    return PortState;
            }
        }

        protected abstract Task<TPort?> OpenNativeAsync();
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

            try
            {
                TPort? port = Task.Run(OpenNativeAsync).WaitAsync(WinRtOpTimeout).GetAwaiter().GetResult();
                if (port is null)
                    return FailOpen(MidiConnectionState.PortBusy, $"WinRT MIDI {directionLabel} port could not be opened (unavailable or busy).", out errorMessage);

                bool disposedDuringOpen;
                lock (Sync)
                {
                    disposedDuringOpen = Disposed;
                    if (!disposedDuringOpen)
                    {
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
        }

        private bool FailOpen(MidiConnectionState state, string msg, out string? errorMessage)
        {
            lock (Sync)
                PortState = state;
            errorMessage = msg;
            StateChanged?.Invoke(state, msg);
            return false;
        }
    }

    private sealed class WinRtMidiInputPort(string portId, IPracticeClock clock) : WinRtPortBase<MidiInPort>(portId, "input"), IMidiInputPort
    {
        public event Action<MidiInputEvent>? MessageReceived;
        protected override Task<MidiInPort?> OpenNativeAsync() => MidiInPort.FromIdAsync(PortId).AsTask();
        protected override void AttachPortLocked(MidiInPort port) => port.MessageReceived += OnWinRtMessageReceived;
        protected override void DetachPort(MidiInPort port) => port.MessageReceived -= OnWinRtMessageReceived;

        private void OnWinRtMessageReceived(MidiInPort sender, MidiMessageReceivedEventArgs args)
        {
            if (!Disposed && TryConvertWinRtMessage(args.Message, clock.NowTicks, out MidiInputEvent evt))
                MessageReceived?.Invoke(evt);
        }
    }

    private sealed class WinRtMidiOutputPort(string portId) : WinRtPortBase<IMidiOutPort>(portId, "output"), IMidiOutputPort
    {
        private ushort _dirtyChannelsMask;

        protected override Task<IMidiOutPort?> OpenNativeAsync() => MidiOutPort.FromIdAsync(PortId).AsTask();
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
            ushort mask;
            lock (Sync)
            {
                if (Disposed || ActivePort is null || _dirtyChannelsMask == 0)
                    return;
                (port, mask, _dirtyChannelsMask) = (ActivePort, _dirtyChannelsMask, 0);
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
                HandleSendFailure(ex);
            }
        }

        private void SendMessageCore(byte channel, IMidiMessage message, bool markDirty)
        {
            IMidiOutPort? port;
            lock (Sync)
            {
                if (Disposed || ActivePort is null)
                    return;
                port = ActivePort;
                if (markDirty)
                    _dirtyChannelsMask |= (ushort)(1 << channel);
            }
            try
            {
                port.SendMessage(message);
            }
            catch (Exception ex)
            {
                HandleSendFailure(ex);
            }
        }

        private void HandleSendFailure(Exception ex)
        {
            IMidiOutPort? toDispose;
            lock (Sync)
            {
                (toDispose, ActivePort, _dirtyChannelsMask, PortState) = (ActivePort, null, 0, MidiConnectionState.Error);
            }
            toDispose?.Dispose();
            RaiseStateChanged(MidiConnectionState.Error, $"WinRT MIDI output failed: {ex.Message}");
        }
    }
}
