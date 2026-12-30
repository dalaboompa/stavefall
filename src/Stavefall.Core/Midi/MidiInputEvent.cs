namespace Stavefall.Core.Midi;

/// <summary>Immutable, allocation-free representation of a timestamped MIDI input event.</summary>
public readonly record struct MidiInputEvent(long TimestampTicks, byte Status, byte Data1, byte Data2, MidiEventKind Kind)
{
    /// <summary>MIDI controller number for the damper/sustain pedal (CC 64).</summary>
    public const byte SustainControllerNumber = 64;
    /// <summary>MIDI controller number for the sostenuto pedal (CC 66).</summary>
    public const byte SostenutoControllerNumber = 66;
    /// <summary>MIDI controller number for the soft / una corda pedal (CC 67).</summary>
    public const byte SoftPedalControllerNumber = 67;
    /// <summary>MIDI controller number for All Sound Off (CC 120).</summary>
    public const byte AllSoundOffControllerNumber = 120;
    /// <summary>MIDI controller number for All Notes Off (CC 123).</summary>
    public const byte AllNotesOffControllerNumber = 123;

    /// <summary>Gets the zero-based MIDI channel (0–15).</summary>
    public int Channel => Status & 0x0F;
    /// <summary>Gets the upper nibble of the MIDI status byte.</summary>
    public byte StatusType => (byte)(Status & 0xF0);
    /// <summary>Gets the 7-bit MIDI note number (0–127).</summary>
    public int NoteNumber => Data1 & 0x7F;
    /// <summary>Gets the 7-bit MIDI velocity (0–127).</summary>
    public int Velocity => Data2 & 0x7F;
    /// <summary>Gets the 7-bit MIDI controller number (0–127).</summary>
    public int Controller => Data1 & 0x7F;
    /// <summary>Gets the 7-bit MIDI controller value (0–127).</summary>
    public int ControllerValue => Data2 & 0x7F;
    /// <summary>Gets a value indicating whether this event represents a Note On with velocity &gt; 0.</summary>
    public bool IsNoteOn => Kind == MidiEventKind.NoteOn && (Data2 & 0x7F) > 0;
    /// <summary>Gets a value indicating whether this event represents a Note Off (including Note On with velocity 0).</summary>
    public bool IsNoteOff => Kind == MidiEventKind.NoteOff || (Kind == MidiEventKind.NoteOn && (Data2 & 0x7F) == 0);
    /// <summary>Gets a value indicating whether this event is a sustain pedal event (CC 64).</summary>
    public bool IsSustain => Kind == MidiEventKind.Sustain || (Kind == MidiEventKind.ControlChange && (Data1 & 0x7F) == SustainControllerNumber);
    /// <summary>Gets a value indicating whether this event is a sustain pedal press (CC 64 value &gt;= 64).</summary>
    public bool IsSustainPressed => IsSustain && (Data2 & 0x7F) >= 64;
    /// <summary>Gets a value indicating whether this event represents a half-pedal damper position (CC 64 value 1–63).</summary>
    public bool IsHalfPedal => IsSustain && (Data2 & 0x7F) is > 0 and < 64;
    /// <summary>Gets a value indicating whether this event represents a half-pedal damper position (CC 64 value 1–63).</summary>
    public bool IsSustainHalfPedal => IsHalfPedal;
    /// <summary>Gets a value indicating whether the sustain pedal is engaged at half-pedal or full depth (CC 64 value &gt; 0).</summary>
    public bool IsSustainEngagedOrHalfPedal => IsSustain && (Data2 & 0x7F) > 0;
    /// <summary>Gets the 7-bit sustain controller value (0–127) when <see cref="IsSustain"/> is <see langword="true"/>.</summary>
    public byte SustainValue => IsSustain ? (byte)(Data2 & 0x7F) : (byte)0;
    /// <summary>Gets a value indicating whether this event is a sostenuto pedal event (CC 66).</summary>
    public bool IsSostenuto => Kind == MidiEventKind.ControlChange && (Data1 & 0x7F) == SostenutoControllerNumber;
    /// <summary>Gets a value indicating whether this event is a soft / una corda pedal event (CC 67).</summary>
    public bool IsSoftPedal => Kind == MidiEventKind.ControlChange && (Data1 & 0x7F) == SoftPedalControllerNumber;
    /// <summary>Gets a value indicating whether this event is All Sound Off (CC 120).</summary>
    public bool IsAllSoundOff => Kind == MidiEventKind.ControlChange && (Data1 & 0x7F) == AllSoundOffControllerNumber;
    /// <summary>Gets a value indicating whether this event is All Notes Off (CC 123).</summary>
    public bool IsAllNotesOff => Kind == MidiEventKind.ControlChange && (Data1 & 0x7F) == AllNotesOffControllerNumber;
    /// <summary>Gets a value indicating whether this event is All Sound Off (CC 120) or All Notes Off (CC 123).</summary>
    public bool IsAllNotesOrSoundOff => IsAllSoundOff || IsAllNotesOff;

    /// <summary>Normalizes a <see cref="MidiEventKind.NoteOn"/> event with velocity 0 into <see cref="MidiEventKind.NoteOff"/>.</summary>
    public MidiInputEvent Normalize()
        => Kind == MidiEventKind.NoteOn && (Data2 & 0x7F) == 0
            ? new MidiInputEvent(TimestampTicks, (byte)(0x80 | (Status & 0x0F)), Data1, 0, MidiEventKind.NoteOff)
            : this;

    /// <summary>Attempts to parse a 32-bit packed WinMM short MIDI message into a normalized <see cref="MidiInputEvent"/>.</summary>
    public static bool TryFromRawMessage(long timestampTicks, uint rawMessage, out MidiInputEvent midiEvent)
    {
        byte status = (byte)(rawMessage & 0xFF), d1 = (byte)((rawMessage >> 8) & 0x7F), d2 = (byte)((rawMessage >> 16) & 0x7F);
        MidiInputEvent? parsed = (status is >= 0x80 and < 0xF0 ? (byte)(status & 0xF0) : (byte)0) switch
        {
            0x80 => new MidiInputEvent(timestampTicks, status, d1, d2, MidiEventKind.NoteOff),
            0x90 => d2 == 0 ? new MidiInputEvent(timestampTicks, (byte)(0x80 | (status & 0x0F)), d1, 0, MidiEventKind.NoteOff) : new MidiInputEvent(timestampTicks, status, d1, d2, MidiEventKind.NoteOn),
            0xB0 when d1 == SustainControllerNumber => new MidiInputEvent(timestampTicks, status, d1, d2, MidiEventKind.Sustain),
            0xB0 when d1 is AllSoundOffControllerNumber or AllNotesOffControllerNumber => new MidiInputEvent(timestampTicks, status, d1, d2, MidiEventKind.ControlChange),
            _ => null
        };
        midiEvent = parsed ?? default;
        return parsed.HasValue;
    }
}
