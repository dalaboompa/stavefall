using Stavefall.Core.Midi;

namespace Stavefall.E2E.Tests.Support;

internal sealed class MockMidiOutput : IMidiOutput
{
    public readonly record struct RecordedNoteOn(int Channel, int Note, int Velocity);
    public readonly record struct RecordedNoteOff(int Channel, int Note);
    public readonly record struct RecordedControlChange(int Channel, int Controller, int Value);

    private readonly object _sync = new();
    private readonly Dictionary<string, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByName =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<RecordedNoteOn> _noteOns = [];
    private readonly List<RecordedNoteOff> _noteOffs = [];
    private readonly List<RecordedControlChange> _controlChanges = [];

    private List<MidiDeviceInfo> _devices = [];
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private bool _disposed;
    private int _allNotesOffCount;
    private int _openCount;
    private int _closeCount;

    public const string GsWavetableSynthName = "Microsoft GS Wavetable Synth";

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

    public int AllNotesOffCount
    {
        get
        {
            lock (_sync)
                return _allNotesOffCount;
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

    public IReadOnlyList<RecordedNoteOn> NoteOns
    {
        get
        {
            lock (_sync)
                return [.. _noteOns];
        }
    }

    public IReadOnlyList<RecordedNoteOff> NoteOffs
    {
        get
        {
            lock (_sync)
                return [.. _noteOffs];
        }
    }

    public IReadOnlyList<RecordedControlChange> ControlChanges
    {
        get
        {
            lock (_sync)
                return [.. _controlChanges];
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

    public void SetStandardDevices(bool includeFp10 = true, bool includeGeneric = true, bool includeGsSynth = true)
    {
        var names = new List<string>();
        if (includeGeneric)
        {
            names.Add("Generic USB MIDI Out");
        }

        if (includeFp10)
        {
            names.Add("Roland FP-10");
        }

        if (includeGsSynth)
        {
            names.Add(GsWavetableSynthName);
        }

        SetDevices([.. names]);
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

    public void ClearRecorded()
    {
        lock (_sync)
        {
            _noteOns.Clear();
            _noteOffs.Clear();
            _controlChanges.Clear();
            _allNotesOffCount = 0;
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
        lock (_sync)
        {
            _openCount++;

            if (_disposed)
            {
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                errorMessage = "MockMidiOutput has been disposed.";
                return false;
            }

            MidiDeviceInfo? target = _devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
            if (target is null)
            {
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                errorMessage = $"MIDI output device index {deviceIndex} was not found.";
                return false;
            }

            if (_openFailuresByName.TryGetValue(target.Name, out var failure))
            {
                _state = failure.State;
                _currentDevice = target;
                errorMessage = failure.ErrorMessage ?? (failure.State == MidiConnectionState.PortBusy
                    ? $"MIDI output device '{target.Name}' is already in use by another application."
                    : $"Failed to open MIDI output device '{target.Name}'.");
                return false;
            }

            _currentDevice = target;
            _state = MidiConnectionState.Connected;
            errorMessage = null;
            return true;
        }
    }

    public void SendNoteOn(int channel, int note, int velocity)
    {
        lock (_sync)
        {
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            _noteOns.Add(new RecordedNoteOn(
                Math.Clamp(channel, 0, 15),
                Math.Clamp(note, 0, 127),
                Math.Clamp(velocity, 0, 127)));
        }
    }

    public void SendNoteOff(int channel, int note)
    {
        lock (_sync)
        {
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            _noteOffs.Add(new RecordedNoteOff(
                Math.Clamp(channel, 0, 15),
                Math.Clamp(note, 0, 127)));
        }
    }

    public void SendControlChange(int channel, int controller, int value)
    {
        lock (_sync)
        {
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            _controlChanges.Add(new RecordedControlChange(
                Math.Clamp(channel, 0, 15),
                Math.Clamp(controller, 0, 127),
                Math.Clamp(value, 0, 127)));
        }
    }

    public void SendAllNotesOff()
    {
        lock (_sync)
        {
            _allNotesOffCount++;
        }
    }

    public void Close()
    {
        lock (_sync)
        {
            _closeCount++;
            _state = MidiConnectionState.Disconnected;
            _currentDevice = null;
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
