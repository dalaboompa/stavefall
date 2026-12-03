using Stavefall.Core.Midi;

namespace Stavefall.E2E.Tests.Support;

internal sealed class MockMidiInput : IMidiInput
{
    private readonly object _sync = new();
    private readonly Dictionary<string, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByName =
        new(StringComparer.OrdinalIgnoreCase);

    private List<MidiDeviceInfo> _devices = [];
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private bool _disposed;
    private int _openCount;
    private int _closeCount;

    public event Action<MidiInputEvent>? MessageReceived;
    public event Action<MidiConnectionState, string?>? StateChanged;

    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
                return _currentDevice;
        }
    }

    public int OpenCount
    {
        get
        {
            lock (_sync)
                return _openCount;
        }
    }

    public int CloseCount
    {
        get
        {
            lock (_sync)
                return _closeCount;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_sync)
                return _disposed;
        }
    }

    public void SetDeviceInfos(params MidiDeviceInfo[] devices)
    {
        lock (_sync)
        {
            _devices = [.. devices];
        }
    }

    public void SetDevices(params string[] deviceNames)
    {
        var list = new List<MidiDeviceInfo>(deviceNames.Length);
        for (int i = 0; i < deviceNames.Length; i++)
        {
            string name = deviceNames[i];
            list.Add(new MidiDeviceInfo(i, name, MidiDeviceInfo.MatchesRolandOrFp10(name)));
        }

        lock (_sync)
        {
            _devices = list;
        }
    }

    public void SetOpenFailure(string deviceName, MidiConnectionState failureState, string? errorMessage = null)
    {
        if (failureState is not (MidiConnectionState.PortBusy or MidiConnectionState.Error))
        {
            throw new ArgumentOutOfRangeException(nameof(failureState), "Failure state must be PortBusy or Error.");
        }

        lock (_sync)
        {
            _openFailuresByName[deviceName] = (failureState, errorMessage);
        }
    }

    public void ClearOpenFailure(string deviceName)
    {
        lock (_sync)
        {
            _openFailuresByName.Remove(deviceName);
        }
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        lock (_sync)
        {
            return [.. _devices];
        }
    }

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        MidiConnectionState nextState;
        string? statusMessage;

        lock (_sync)
        {
            _openCount++;

            if (_disposed)
            {
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                errorMessage = "MockMidiInput has been disposed.";
                nextState = _state;
                statusMessage = errorMessage;
            }
            else
            {
                MidiDeviceInfo? target = _devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
                if (target is null)
                {
                    _state = MidiConnectionState.Error;
                    _currentDevice = null;
                    errorMessage = $"MIDI input device index {deviceIndex} was not found.";
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else if (_openFailuresByName.TryGetValue(target.Name, out var failure))
                {
                    _state = failure.State;
                    _currentDevice = target;
                    errorMessage = failure.ErrorMessage ?? (failure.State == MidiConnectionState.PortBusy
                        ? $"MIDI input device '{target.Name}' is already in use by another application."
                        : $"Failed to open MIDI input device '{target.Name}'.");
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else
                {
                    _currentDevice = target;
                    _state = MidiConnectionState.Connected;
                    errorMessage = null;
                    nextState = _state;
                    statusMessage = null;
                }
            }
        }

        StateChanged?.Invoke(nextState, statusMessage);
        return nextState == MidiConnectionState.Connected;
    }

    public void EmitEvent(MidiInputEvent midiEvent)
    {
        MessageReceived?.Invoke(midiEvent);
    }

    public bool EmitRawMessage(long timestampTicks, uint rawMessage)
    {
        if (!MidiInputEvent.TryFromRawMessage(timestampTicks, rawMessage, out MidiInputEvent parsed))
        {
            return false;
        }

        MessageReceived?.Invoke(parsed);
        return true;
    }

    public void SimulateDisconnect(
        MidiConnectionState state = MidiConnectionState.Disconnected,
        string? message = null)
    {
        lock (_sync)
        {
            _currentDevice = null;
            _state = state;
        }

        StateChanged?.Invoke(state, message);
    }

    public void Close()
    {
        bool shouldNotify = false;
        lock (_sync)
        {
            _closeCount++;
            if (_state != MidiConnectionState.Disconnected || _currentDevice is not null)
            {
                _state = MidiConnectionState.Disconnected;
                _currentDevice = null;
                shouldNotify = true;
            }
        }

        if (shouldNotify)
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
}
