using Stavefall.Core.Midi;

namespace Stavefall.App.Audio;

/// <summary>
/// <see cref="IMidiOutput"/> adapter that routes MIDI notes, CC64 sustain pedal events,
/// and optional percussion metronome clicks directly into <see cref="BuiltInPianoSynth"/>
/// and <see cref="AudioMixer"/>.
/// </summary>
public sealed class BuiltInPianoMidiOutput : IMidiOutput, IMidiOutputStatusNotifier
{
    /// <summary>Display name of the virtual built-in piano endpoint.</summary>
    public const string BuiltInDeviceName = "Built-in Piano Synth";

    private const int PercussionChannel = 9;
    private const int MetronomeAccentNote = 76;

    private readonly Lock _sync = new();
    private readonly BuiltInPianoSynth _synth;
    private readonly AudioMixer? _mixer;
    private readonly WasapiAudioOutput? _audioOutput;
    private readonly bool _ownsAudioOutput;
    private readonly MidiDeviceInfo _deviceInfo = new(0, BuiltInDeviceName, false);
    private readonly IReadOnlyList<MidiDeviceInfo> _devices;

    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="BuiltInPianoMidiOutput"/> backed by <paramref name="synth"/>.</summary>
    /// <param name="synth">Piano synthesizer receiving note and control-change events.</param>
    /// <param name="mixer">Optional shared audio mixer for routing channel-9 metronome clicks.</param>
    /// <param name="audioOutput">Optional audio output started automatically when opened.</param>
    /// <param name="ownsAudioOutput">Whether disposing this instance also disposes <paramref name="audioOutput"/>.</param>
    public BuiltInPianoMidiOutput(
        BuiltInPianoSynth synth,
        AudioMixer? mixer = null,
        WasapiAudioOutput? audioOutput = null,
        bool ownsAudioOutput = false)
    {
        _synth = synth ?? throw new ArgumentNullException(nameof(synth));
        _mixer = mixer;
        _audioOutput = audioOutput;
        _ownsAudioOutput = ownsAudioOutput;
        _devices = [_deviceInfo];
    }

    /// <summary>Initializes a new <see cref="BuiltInPianoMidiOutput"/> backed by <paramref name="mixer"/>.</summary>
    /// <param name="mixer">Shared audio mixer providing both piano synthesis and metronome mixing.</param>
    /// <param name="audioOutput">Optional audio output started automatically when opened.</param>
    /// <param name="ownsAudioOutput">Whether disposing this instance also disposes <paramref name="audioOutput"/>.</param>
    public BuiltInPianoMidiOutput(
        AudioMixer mixer,
        WasapiAudioOutput? audioOutput = null,
        bool ownsAudioOutput = false)
        : this(
            (mixer ?? throw new ArgumentNullException(nameof(mixer))).Synth,
            mixer,
            audioOutput,
            ownsAudioOutput)
    {
    }

    /// <inheritdoc />
    public event Action<MidiConnectionState, string?>? StateChanged;

    /// <summary>Gets a value indicating that this output targets the built-in software piano rather than external MIDI hardware.</summary>
    public bool IsVirtualOrBuiltIn => true;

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

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices() => _devices;

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        MidiConnectionState nextState;
        string? notifyMessage;

        lock (_sync)
        {
            if (_disposed)
            {
                errorMessage = "Built-in piano output has been disposed.";
                return false;
            }

            if (deviceIndex != 0)
            {
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                errorMessage = $"Built-in piano device index {deviceIndex} is invalid.";
                nextState = MidiConnectionState.Error;
                notifyMessage = errorMessage;
            }
            else
            {
                _audioOutput?.Start();
                _state = MidiConnectionState.Connected;
                _currentDevice = _deviceInfo;
                errorMessage = null;
                nextState = MidiConnectionState.Connected;
                notifyMessage = null;
            }
        }

        StateChanged?.Invoke(nextState, notifyMessage);
        return nextState == MidiConnectionState.Connected;
    }

    /// <inheritdoc />
    public void SendNoteOn(int channel, int note, int velocity)
    {
        if (!IsConnected())
        {
            return;
        }

        if (channel == PercussionChannel)
        {
            if (velocity > 0)
            {
                _mixer?.TriggerMetronomeClick(note == MetronomeAccentNote);
            }
            return;
        }

        _synth.NoteOn(channel, note, velocity);
    }

    /// <inheritdoc />
    public void SendNoteOff(int channel, int note)
    {
        if (!IsConnected() || channel == PercussionChannel)
        {
            return;
        }

        _synth.NoteOff(channel, note);
    }

    /// <inheritdoc />
    public void SendControlChange(int channel, int controller, int value)
    {
        if (!IsConnected())
        {
            return;
        }

        _synth.ControlChange(channel, controller, value);
    }

    /// <inheritdoc />
    public void SendAllNotesOff() => _synth.SendAllNotesOff();

    /// <inheritdoc />
    public void Close()
    {
        bool notify;
        lock (_sync)
        {
            _synth.SendAllNotesOff();
            notify = _state != MidiConnectionState.Disconnected || _currentDevice is not null;
            _state = MidiConnectionState.Disconnected;
            _currentDevice = null;
        }

        if (notify)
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
        if (_ownsAudioOutput)
        {
            _audioOutput?.Dispose();
        }
    }

    private bool IsConnected()
    {
        lock (_sync)
        {
            return !_disposed && _state == MidiConnectionState.Connected;
        }
    }
}
