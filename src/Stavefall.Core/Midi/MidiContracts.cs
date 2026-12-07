namespace Stavefall.Core.Midi;

/// <summary>Represents the connection lifecycle state of a MIDI input or output endpoint.</summary>
public enum MidiConnectionState
{
    /// <summary>No device is currently open.</summary>
    Disconnected = 0,
    /// <summary>The device is in the process of opening.</summary>
    Connecting = 1,
    /// <summary>The device is open and ready for MIDI communication.</summary>
    Connected = 2,
    /// <summary>The device could not be opened because another application holds exclusive access.</summary>
    PortBusy = 3,
    /// <summary>An unexpected error occurred while opening or operating the device.</summary>
    Error = 4
}

/// <summary>Classifies normalized MIDI input events processed by the practice engine.</summary>
public enum MidiEventKind
{
    /// <summary>A MIDI Note On message with velocity greater than zero.</summary>
    NoteOn = 0,
    /// <summary>A MIDI Note Off message, including normalized Note On messages with velocity zero.</summary>
    NoteOff = 1,
    /// <summary>A general MIDI Control Change message.</summary>
    ControlChange = 2,
    /// <summary>A MIDI Sustain Pedal (CC 64) Control Change message.</summary>
    Sustain = 3
}

/// <summary>Specifies where playback accompaniment and metronome MIDI output should be routed.</summary>
public enum MidiOutputMode
{
    /// <summary>Send MIDI output back to the connected digital piano.</summary>
    PianoMidiOut = 0,
    /// <summary>Send MIDI output to the Windows Microsoft GS Wavetable Synth if available.</summary>
    GsWavetableSynth = 1,
    /// <summary>Disable MIDI playback output.</summary>
    None = 2,
    /// <summary>Play audio through the built-in low-latency piano synthesizer.</summary>
    BuiltInPiano = 3
}

/// <summary>Describes an enumerated Windows MIDI input or output device.</summary>
public sealed record MidiDeviceInfo(int DeviceIndex, string Name, bool IsRolandOrFp10, ushort ManufacturerId = 0, ushort ProductId = 0, uint DriverVersion = 0, int DuplicateOrdinal = 0)
{
    /// <summary>Gets a value indicating whether WinMM hardware identifiers are populated.</summary>
    public bool HasHardwareIds => ManufacturerId != 0 || ProductId != 0 || DriverVersion != 0;

    /// <summary>Gets a display label that includes a 1-based suffix when duplicate devices are present.</summary>
    public string DisambiguatedName => DuplicateOrdinal > 0 ? $"{Name} (#{DuplicateOrdinal + 1})" : Name;

    /// <summary>Determines whether this entry represents the same MIDI endpoint as <paramref name="other"/>.</summary>
    public bool MatchesIdentity(MidiDeviceInfo? other)
        => other is not null && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase)
            && DuplicateOrdinal == other.DuplicateOrdinal
            && (!(HasHardwareIds || other.HasHardwareIds) || (ManufacturerId == other.ManufacturerId && ProductId == other.ProductId && DriverVersion == other.DriverVersion));

    /// <summary>Determines whether a device name matches a Roland FP-10.</summary>
    public static bool MatchesFp10(string? name) => !string.IsNullOrWhiteSpace(name) && name.Contains("FP-10", StringComparison.OrdinalIgnoreCase);

    /// <summary>Determines whether a device name matches a Roland or FP-10 device.</summary>
    public static bool MatchesRolandOrFp10(string? name)
        => !string.IsNullOrWhiteSpace(name) && (name.Contains("FP-10", StringComparison.OrdinalIgnoreCase) || name.Contains("Roland", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Optional interface implemented by MIDI backends to update their active <see cref="MidiDeviceInfo"/> without handle reopen.</summary>
public interface IMidiDeviceIndexUpdatable
{
    /// <summary>Updates the currently connected device metadata to <paramref name="updatedDevice"/>.</summary>
    void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice);
}

/// <summary>Abstracts MIDI input device enumeration, lifecycle management, and timestamped message delivery.</summary>
public interface IMidiInput : IDisposable
{
    /// <summary>Raised on the input callback thread when a normalized MIDI message arrives.</summary>
    event Action<MidiInputEvent>? MessageReceived;
    /// <summary>Raised when <see cref="State"/> changes.</summary>
    event Action<MidiConnectionState, string?>? StateChanged;
    /// <summary>Gets the current connection state of this MIDI input.</summary>
    MidiConnectionState State
    {
        get;
    }
    /// <summary>Gets the currently selected or open MIDI input device, if any.</summary>
    MidiDeviceInfo? CurrentDevice
    {
        get;
    }
    /// <summary>Enumerates all available MIDI input devices.</summary>
    IReadOnlyList<MidiDeviceInfo> GetDevices();
    /// <summary>Opens the MIDI input device at <paramref name="deviceIndex"/> and begins listening.</summary>
    bool Open(int deviceIndex, out string? errorMessage);
    /// <summary>Stops listening and closes the currently open MIDI input device, if any.</summary>
    void Close();
}

/// <summary>Abstracts MIDI output device enumeration, lifecycle management, and short-message transmission.</summary>
public interface IMidiOutput : IDisposable
{
    /// <summary>Gets the current connection state of this MIDI output.</summary>
    MidiConnectionState State
    {
        get;
    }
    /// <summary>Gets the currently selected or open MIDI output device, if any.</summary>
    MidiDeviceInfo? CurrentDevice
    {
        get;
    }
    /// <summary>Enumerates all available MIDI output devices.</summary>
    IReadOnlyList<MidiDeviceInfo> GetDevices();
    /// <summary>Opens the MIDI output device at <paramref name="deviceIndex"/>.</summary>
    bool Open(int deviceIndex, out string? errorMessage);
    /// <summary>Sends a MIDI Note On message.</summary>
    void SendNoteOn(int channel, int note, int velocity);
    /// <summary>Sends a MIDI Note Off message.</summary>
    void SendNoteOff(int channel, int note);
    /// <summary>Sends a MIDI Control Change message.</summary>
    void SendControlChange(int channel, int controller, int value);
    /// <summary>Silences all active notes and releases sustain across all 16 MIDI channels.</summary>
    void SendAllNotesOff();
    /// <summary>Gets a value indicating whether this output targets a virtual or built-in synthesizer rather than external hardware.</summary>
    bool IsVirtualOrBuiltIn => false;
    /// <summary>Closes the currently open MIDI output device, if any.</summary>
    void Close();
}

/// <summary>Optional notification interface implemented by <see cref="IMidiOutput"/> backends that detect async errors.</summary>
public interface IMidiOutputStatusNotifier
{
    /// <summary>Raised when the MIDI output connection state changes unexpectedly.</summary>
    event Action<MidiConnectionState, string?>? StateChanged;
}
