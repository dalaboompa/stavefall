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
    private DeviceWatcher? _inWatcher;
    private DeviceWatcher? _outWatcher;
    private bool _inEnumerationDone;
    private bool _outEnumerationDone;
    private bool _loggedEnumerationWarning;
    private volatile bool _disposed;

    /// <summary>Initializes a new <see cref="WinRtMidiBackend"/>.</summary>
    /// <param name="enableWatchers">Whether to start WinRT <see cref="DeviceWatcher"/> monitors for hotplug notifications.</param>
    public WinRtMidiBackend(bool enableWatchers = true)
    {
        if (enableWatchers && OperatingSystem.IsWindows())
        {
            TryStartWatchers();
        }
    }

    /// <inheritdoc />
    public MidiBackendKind Kind => MidiBackendKind.WinRt;

    /// <inheritdoc />
    public event Action? DevicesChanged;

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetInputPorts()
        => EnumeratePortsSafe(isInput: true);

    /// <inheritdoc />
    public IReadOnlyList<MidiPortDescriptor> GetOutputPorts()
        => EnumeratePortsSafe(isInput: false);

    /// <inheritdoc />
    public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(portId) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        return new WinRtMidiInputPort(portId, clock ?? StopwatchClock.Shared);
    }

    /// <inheritdoc />
    public IMidiOutputPort? CreateOutputPort(string portId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(portId) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        return new WinRtMidiOutputPort(portId);
    }

    /// <summary>
    /// Determines whether a WinRT device identifier, name, or protocol GUID represents a Bluetooth LE MIDI device.
    /// </summary>
    public static bool IsBleMidiDevice(string? deviceId, string? deviceName, string? protocolId = null)
    {
        if (!string.IsNullOrWhiteSpace(protocolId)
            && string.Equals(protocolId.Trim(), BleProtocolGuid, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(deviceId)
            && (deviceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase)
                || deviceId.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
                || deviceId.Contains(BleProtocolGuid, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(deviceName)
            && (deviceName.Contains("BLE", StringComparison.OrdinalIgnoreCase)
                || deviceName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Converts a WinRT <see cref="IMidiMessage"/> into a normalized <see cref="MidiInputEvent"/> when relevant.</summary>
    public static bool TryConvertWinRtMessage(IMidiMessage? message, long timestampTicks, out MidiInputEvent midiEvent)
    {
        switch (message)
        {
            case MidiNoteOnMessage noteOn:
            {
                byte ch = (byte)(noteOn.Channel & 0x0F);
                byte note = (byte)(noteOn.Note & 0x7F);
                byte vel = (byte)(noteOn.Velocity & 0x7F);
                midiEvent = vel == 0
                    ? new MidiInputEvent(timestampTicks, (byte)(0x80 | ch), note, 0, MidiEventKind.NoteOff)
                    : new MidiInputEvent(timestampTicks, (byte)(0x90 | ch), note, vel, MidiEventKind.NoteOn);
                return true;
            }
            case MidiNoteOffMessage noteOff:
            {
                byte ch = (byte)(noteOff.Channel & 0x0F);
                byte note = (byte)(noteOff.Note & 0x7F);
                midiEvent = new MidiInputEvent(timestampTicks, (byte)(0x80 | ch), note, 0, MidiEventKind.NoteOff);
                return true;
            }
            case MidiControlChangeMessage cc:
            {
                byte ch = (byte)(cc.Channel & 0x0F);
                byte controller = (byte)(cc.Controller & 0x7F);
                byte value = (byte)(cc.ControlValue & 0x7F);
                if (controller == MidiInputEvent.SustainControllerNumber)
                {
                    midiEvent = new MidiInputEvent(timestampTicks, (byte)(0xB0 | ch), controller, value, MidiEventKind.Sustain);
                    return true;
                }
                if (controller is MidiInputEvent.AllSoundOffControllerNumber or MidiInputEvent.AllNotesOffControllerNumber)
                {
                    midiEvent = new MidiInputEvent(timestampTicks, (byte)(0xB0 | ch), controller, value, MidiEventKind.ControlChange);
                    return true;
                }
                break;
            }
        }

        midiEvent = default;
        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        StopWatchers();
    }

    private MidiPortDescriptor[] EnumeratePortsSafe(bool isInput)
    {
        if (_disposed || !OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            string selector = isInput ? MidiInPort.GetDeviceSelector() : MidiOutPort.GetDeviceSelector();
            DeviceInformationCollection? devices = Task.Run(() => DeviceInformation.FindAllAsync(selector, AdditionalDeviceProperties).AsTask())
                .WaitAsync(WinRtOpTimeout)
                .GetAwaiter()
                .GetResult();

            if (devices is null || devices.Count == 0)
            {
                return [];
            }

            var list = new List<MidiPortDescriptor>(devices.Count);
            for (int i = 0; i < devices.Count; i++)
            {
                DeviceInformation dev = devices[i];
                if (string.IsNullOrWhiteSpace(dev.Id))
                {
                    continue;
                }

                string name = string.IsNullOrWhiteSpace(dev.Name)
                    ? $"WinRT MIDI {(isInput ? "Input" : "Output")} {i}"
                    : dev.Name.Trim();

                string? protocolId = dev.Properties.TryGetValue(ProtocolIdProperty, out object? protoObj)
                    ? protoObj?.ToString()
                    : null;

                bool isBle = IsBleMidiDevice(dev.Id, name, protocolId);
                list.Add(new MidiPortDescriptor(
                    dev.Id,
                    name,
                    isBle,
                    MidiBackendKind.WinRt,
                    SupportsMultiClient: true));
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
            {
                return;
            }

            try
            {
                _inWatcher = DeviceInformation.CreateWatcher(MidiInPort.GetDeviceSelector());
                _inWatcher.Added += OnInWatcherChanged;
                _inWatcher.Removed += OnInWatcherRemovedOrUpdated;
                _inWatcher.Updated += OnInWatcherRemovedOrUpdated;
                _inWatcher.EnumerationCompleted += OnInEnumerationCompleted;
                _inWatcher.Start();

                _outWatcher = DeviceInformation.CreateWatcher(MidiOutPort.GetDeviceSelector());
                _outWatcher.Added += OnOutWatcherChanged;
                _outWatcher.Removed += OnOutWatcherRemovedOrUpdated;
                _outWatcher.Updated += OnOutWatcherRemovedOrUpdated;
                _outWatcher.EnumerationCompleted += OnOutEnumerationCompleted;
                _outWatcher.Start();
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, "Could not start WinRT MIDI DeviceWatchers.", ex);
                StopWatchersLocked();
            }
        }
    }

    private void StopWatchers()
    {
        lock (_watcherLock)
        {
            StopWatchersLocked();
        }
    }

    private void StopWatchersLocked()
    {
        if (_inWatcher is not null)
        {
            _inWatcher.Added -= OnInWatcherChanged;
            _inWatcher.Removed -= OnInWatcherRemovedOrUpdated;
            _inWatcher.Updated -= OnInWatcherRemovedOrUpdated;
            _inWatcher.EnumerationCompleted -= OnInEnumerationCompleted;
            TryStopWatcher(_inWatcher);
            _inWatcher = null;
        }

        if (_outWatcher is not null)
        {
            _outWatcher.Added -= OnOutWatcherChanged;
            _outWatcher.Removed -= OnOutWatcherRemovedOrUpdated;
            _outWatcher.Updated -= OnOutWatcherRemovedOrUpdated;
            _outWatcher.EnumerationCompleted -= OnOutEnumerationCompleted;
            TryStopWatcher(_outWatcher);
            _outWatcher = null;
        }
    }

    private static void TryStopWatcher(DeviceWatcher watcher)
    {
        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            {
                watcher.Stop();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            AppLog.Warn(LogCategory, "Ignoring WinRT DeviceWatcher stop failure.", ex);
        }
    }

    private void OnInEnumerationCompleted(DeviceWatcher sender, object args) => _inEnumerationDone = true;
    private void OnOutEnumerationCompleted(DeviceWatcher sender, object args) => _outEnumerationDone = true;

    private void OnInWatcherChanged(DeviceWatcher sender, DeviceInformation args)
    {
        if (_inEnumerationDone && !_disposed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private void OnInWatcherRemovedOrUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (_inEnumerationDone && !_disposed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private void OnOutWatcherChanged(DeviceWatcher sender, DeviceInformation args)
    {
        if (_outEnumerationDone && !_disposed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private void OnOutWatcherRemovedOrUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (_outEnumerationDone && !_disposed)
        {
            DevicesChanged?.Invoke();
        }
    }

    private sealed class WinRtMidiInputPort : IMidiInputPort
    {
        private const int HResultAccessDenied = unchecked((int)0x80070005);
        private const int HResultSharingViolation = unchecked((int)0x80070020);

        private readonly string _portId;
        private readonly IPracticeClock _clock;
        private readonly Lock _sync = new();
        private MidiInPort? _port;
        private MidiConnectionState _state = MidiConnectionState.Disconnected;
        private bool _disposed;

        public WinRtMidiInputPort(string portId, IPracticeClock clock)
        {
            _portId = portId;
            _clock = clock;
        }

        public event Action<MidiInputEvent>? MessageReceived;
        public event Action<MidiConnectionState, string?>? StateChanged;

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

        public bool Open(out string? errorMessage)
        {
            Close();

            lock (_sync)
            {
                if (_disposed)
                {
                    errorMessage = "WinRT MIDI input port has been disposed.";
                    return false;
                }
                _state = MidiConnectionState.Connecting;
            }

            try
            {
                MidiInPort? port = Task.Run(() => MidiInPort.FromIdAsync(_portId).AsTask())
                    .WaitAsync(WinRtOpTimeout)
                    .GetAwaiter()
                    .GetResult();

                if (port is null)
                {
                    lock (_sync)
                    {
                        _state = MidiConnectionState.PortBusy;
                    }
                    errorMessage = "WinRT MIDI input port could not be opened (unavailable or busy).";
                    StateChanged?.Invoke(MidiConnectionState.PortBusy, errorMessage);
                    return false;
                }

                bool disposedDuringOpen;
                lock (_sync)
                {
                    disposedDuringOpen = _disposed;
                    if (!disposedDuringOpen)
                    {
                        _port = port;
                        _state = MidiConnectionState.Connected;
                        port.MessageReceived += OnWinRtMessageReceived;
                    }
                }

                if (disposedDuringOpen)
                {
                    port.Dispose();
                    errorMessage = "WinRT MIDI input port was disposed while opening.";
                    return false;
                }

                errorMessage = null;
                StateChanged?.Invoke(MidiConnectionState.Connected, null);
                return true;
            }
            catch (COMException ex) when (ex.HResult is HResultAccessDenied or HResultSharingViolation)
            {
                lock (_sync)
                {
                    _state = MidiConnectionState.PortBusy;
                }
                errorMessage = $"WinRT MIDI input port is busy or denied access (0x{ex.HResult:X8}).";
                StateChanged?.Invoke(MidiConnectionState.PortBusy, errorMessage);
                return false;
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _state = MidiConnectionState.Error;
                }
                errorMessage = $"Could not open WinRT MIDI input port: {ex.Message}";
                StateChanged?.Invoke(MidiConnectionState.Error, errorMessage);
                return false;
            }
        }

        public void Close()
        {
            MidiInPort? toDispose;
            bool wasActive;
            lock (_sync)
            {
                toDispose = _port;
                _port = null;
                wasActive = _state != MidiConnectionState.Disconnected;
                _state = MidiConnectionState.Disconnected;
            }

            if (toDispose is not null)
            {
                toDispose.MessageReceived -= OnWinRtMessageReceived;
                toDispose.Dispose();
            }

            if (wasActive)
            {
                StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
            }
        }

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

        private void OnWinRtMessageReceived(MidiInPort sender, MidiMessageReceivedEventArgs args)
        {
            if (_disposed)
            {
                return;
            }

            long ticks = _clock.NowTicks;
            if (TryConvertWinRtMessage(args.Message, ticks, out MidiInputEvent evt))
            {
                MessageReceived?.Invoke(evt);
            }
        }
    }

    private sealed class WinRtMidiOutputPort : IMidiOutputPort
    {
        private const int HResultAccessDenied = unchecked((int)0x80070005);
        private const int HResultSharingViolation = unchecked((int)0x80070020);

        private readonly string _portId;
        private readonly Lock _sync = new();
        private IMidiOutPort? _port;
        private ushort _dirtyChannelsMask;
        private MidiConnectionState _state = MidiConnectionState.Disconnected;
        private bool _disposed;

        public WinRtMidiOutputPort(string portId) => _portId = portId;

        public event Action<MidiConnectionState, string?>? StateChanged;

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

        public bool Open(out string? errorMessage)
        {
            Close();

            lock (_sync)
            {
                if (_disposed)
                {
                    errorMessage = "WinRT MIDI output port has been disposed.";
                    return false;
                }
                _state = MidiConnectionState.Connecting;
            }

            try
            {
                IMidiOutPort? port = Task.Run(() => MidiOutPort.FromIdAsync(_portId).AsTask())
                    .WaitAsync(WinRtOpTimeout)
                    .GetAwaiter()
                    .GetResult();

                if (port is null)
                {
                    lock (_sync)
                    {
                        _state = MidiConnectionState.PortBusy;
                    }
                    errorMessage = "WinRT MIDI output port could not be opened (unavailable or busy).";
                    StateChanged?.Invoke(MidiConnectionState.PortBusy, errorMessage);
                    return false;
                }

                bool disposedDuringOpen;
                lock (_sync)
                {
                    disposedDuringOpen = _disposed;
                    if (!disposedDuringOpen)
                    {
                        _port = port;
                        _dirtyChannelsMask = 0;
                        _state = MidiConnectionState.Connected;
                    }
                }

                if (disposedDuringOpen)
                {
                    port.Dispose();
                    errorMessage = "WinRT MIDI output port was disposed while opening.";
                    return false;
                }

                errorMessage = null;
                StateChanged?.Invoke(MidiConnectionState.Connected, null);
                return true;
            }
            catch (COMException ex) when (ex.HResult is HResultAccessDenied or HResultSharingViolation)
            {
                lock (_sync)
                {
                    _state = MidiConnectionState.PortBusy;
                }
                errorMessage = $"WinRT MIDI output port is busy or denied access (0x{ex.HResult:X8}).";
                StateChanged?.Invoke(MidiConnectionState.PortBusy, errorMessage);
                return false;
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _state = MidiConnectionState.Error;
                }
                errorMessage = $"Could not open WinRT MIDI output port: {ex.Message}";
                StateChanged?.Invoke(MidiConnectionState.Error, errorMessage);
                return false;
            }
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
            byte ch = (byte)Math.Clamp(channel, 0, 15);
            byte n = (byte)Math.Clamp(note, 0, 127);
            byte vel = (byte)Math.Clamp(velocity, 0, 127);
            if (vel == 0)
            {
                SendNoteOff(ch, n);
                return;
            }
            SendMessageCore(ch, new MidiNoteOnMessage(ch, n, vel), markDirty: true);
        }

        public void SendNoteOff(int channel, int note)
        {
            byte ch = (byte)Math.Clamp(channel, 0, 15);
            byte n = (byte)Math.Clamp(note, 0, 127);
            SendMessageCore(ch, new MidiNoteOffMessage(ch, n, 0), markDirty: false);
        }

        public void SendControlChange(int channel, int controller, int value)
        {
            byte ch = (byte)Math.Clamp(channel, 0, 15);
            byte cc = (byte)Math.Clamp(controller, 0, 127);
            byte val = (byte)Math.Clamp(value, 0, 127);
            SendMessageCore(ch, new MidiControlChangeMessage(ch, cc, val), markDirty: true);
        }

        public void SendAllNotesOff()
        {
            IMidiOutPort? port;
            ushort mask;
            lock (_sync)
            {
                if (_disposed || _port is null || _dirtyChannelsMask == 0)
                {
                    return;
                }
                port = _port;
                mask = _dirtyChannelsMask;
                _dirtyChannelsMask = 0;
            }

            try
            {
                for (int ch = 0; ch < 16; ch++)
                {
                    if ((mask & (1 << ch)) == 0)
                    {
                        continue;
                    }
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

        public void Close()
        {
            SendAllNotesOff();
            IMidiOutPort? toDispose;
            bool wasActive;
            lock (_sync)
            {
                toDispose = _port;
                _port = null;
                _dirtyChannelsMask = 0;
                wasActive = _state != MidiConnectionState.Disconnected;
                _state = MidiConnectionState.Disconnected;
            }

            toDispose?.Dispose();
            if (wasActive)
            {
                StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
            }
        }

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

        private void SendMessageCore(byte channel, IMidiMessage message, bool markDirty)
        {
            IMidiOutPort? port;
            lock (_sync)
            {
                if (_disposed || _port is null)
                {
                    return;
                }
                port = _port;
                if (markDirty)
                {
                    _dirtyChannelsMask |= (ushort)(1 << channel);
                }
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
            lock (_sync)
            {
                toDispose = _port;
                _port = null;
                _dirtyChannelsMask = 0;
                _state = MidiConnectionState.Error;
            }

            toDispose?.Dispose();
            StateChanged?.Invoke(MidiConnectionState.Error, $"WinRT MIDI output failed: {ex.Message}");
        }
    }
}
