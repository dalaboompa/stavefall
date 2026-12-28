using Stavefall.Core.Midi;
using Stavefall.Core.Timing;

namespace Stavefall.Midi.Devices;

/// <summary>UI-independent computer keyboard keys mapped to a two-octave piano layout.</summary>
public enum MidiKeyboardKey
{
    /// <summary>Lower row C.</summary>
    Z,
    /// <summary>Lower row C#.</summary>
    S,
    /// <summary>Lower row D.</summary>
    X,
    /// <summary>Lower row D#.</summary>
    D,
    /// <summary>Lower row E.</summary>
    C,
    /// <summary>Lower row F.</summary>
    V,
    /// <summary>Lower row F#.</summary>
    G,
    /// <summary>Lower row G.</summary>
    B,
    /// <summary>Lower row G#.</summary>
    H,
    /// <summary>Lower row A.</summary>
    N,
    /// <summary>Lower row A#.</summary>
    J,
    /// <summary>Lower row B.</summary>
    M,
    /// <summary>Lower row C (+1 octave).</summary>
    Comma,
    /// <summary>Lower row C# (+1 octave).</summary>
    L,
    /// <summary>Lower row D (+1 octave).</summary>
    Period,
    /// <summary>Lower row D# (+1 octave).</summary>
    Semicolon,
    /// <summary>Lower row E (+1 octave).</summary>
    Slash,
    /// <summary>Upper row C (+1 octave).</summary>
    Q,
    /// <summary>Upper row C# (+1 octave).</summary>
    D2,
    /// <summary>Upper row D (+1 octave).</summary>
    W,
    /// <summary>Upper row D# (+1 octave).</summary>
    D3,
    /// <summary>Upper row E (+1 octave).</summary>
    E,
    /// <summary>Upper row F (+1 octave).</summary>
    R,
    /// <summary>Upper row F# (+1 octave).</summary>
    D5,
    /// <summary>Upper row G (+1 octave).</summary>
    T,
    /// <summary>Upper row G# (+1 octave).</summary>
    D6,
    /// <summary>Upper row A (+1 octave).</summary>
    Y,
    /// <summary>Upper row A# (+1 octave).</summary>
    D7,
    /// <summary>Upper row B (+1 octave).</summary>
    U,
    /// <summary>Upper row C (+2 octaves).</summary>
    I,
    /// <summary>Upper row C# (+2 octaves).</summary>
    D9,
    /// <summary>Upper row D (+2 octaves).</summary>
    O,
    /// <summary>Upper row D# (+2 octaves).</summary>
    D0,
    /// <summary>Upper row E (+2 octaves).</summary>
    P
}

/// <summary>Maps QWERTY keyboard events onto a two-octave MIDI piano layout with octave shifting, CC 64 sustain, and stuck-note protection.</summary>
public sealed class KeyboardMidiMapper(IPracticeClock? clock = null, int baseOctave = KeyboardMidiMapper.DefaultBaseOctave, byte defaultVelocity = KeyboardMidiMapper.DefaultMidiVelocity)
{
    /// <summary>Default base octave (3 corresponds to C3 = MIDI note 48).</summary>
    public const int DefaultBaseOctave = 3;
    /// <summary>Default velocity emitted for computer-keyboard Note On events.</summary>
    public const byte DefaultMidiVelocity = 96;
    /// <summary>Minimum supported octave shift relative to <see cref="BaseOctave"/>.</summary>
    public const int MinOctaveShift = -4;
    /// <summary>Maximum supported octave shift relative to <see cref="BaseOctave"/>.</summary>
    public const int MaxOctaveShift = 6;

    private const string SingleKeyChars = "ZSXDCVGBHNJM,L.;/Q2W3ER5T6Y7UI9O0P";
    private readonly IPracticeClock _clock = clock ?? StopwatchClock.Shared;
    private readonly Dictionary<MidiKeyboardKey, byte> _heldNotes = new();
    private readonly byte[] _pitchRefCounts = new byte[128];
    private byte _defaultVelocity = Math.Clamp(defaultVelocity, (byte)1, (byte)127);
    private int _octaveShift;

    /// <summary>Raised whenever a MIDI input event is generated from a keyboard action.</summary>
    public event Action<MidiInputEvent>? MessageGenerated;
    /// <summary>Gets the configured base octave.</summary>
    public int BaseOctave { get; } = Math.Clamp(baseOctave, -1, 9);
    /// <summary>Gets the current octave shift relative to <see cref="BaseOctave"/>.</summary>
    public int OctaveShift => _octaveShift;
    /// <summary>Gets or sets the Note On velocity (1–127) used for simulated key presses.</summary>
    public byte DefaultVelocity
    {
        get => _defaultVelocity;
        set => _defaultVelocity = Math.Clamp(value, (byte)1, (byte)127);
    }
    /// <summary>Gets a value indicating whether virtual sustain (CC 64) is currently active.</summary>
    public bool IsSustainPressed
    {
        get;
        private set;
    }
    /// <summary>Gets the number of currently held keyboard piano keys.</summary>
    public int HeldNoteCount => _heldNotes.Count;

    /// <summary>Attempts to parse a UI key name or literal symbol into a <see cref="MidiKeyboardKey"/>.</summary>
    public static bool TryParseKeyName(string? keyName, out MidiKeyboardKey key)
    {
        ReadOnlySpan<char> span = keyName.AsSpan().Trim();
        int idx = span.Length == 1
            ? SingleKeyChars.IndexOf(char.ToUpperInvariant(span[0]))
            : (span.Length == 2 && span[0] is 'D' or 'd' && char.IsAsciiDigit(span[1]) ? SingleKeyChars.IndexOf(span[1]) : -1);
        if (idx >= 0)
        {
            key = (MidiKeyboardKey)idx;
            return true;
        }
        MidiKeyboardKey? named = span.Length <= 2 ? null : TryParseNamedKey(span);
        key = named ?? default;
        return named.HasValue;
    }

    private static MidiKeyboardKey? TryParseNamedKey(ReadOnlySpan<char> span) =>
        span.Equals("OEM1", StringComparison.OrdinalIgnoreCase) || span.Equals("Semicolon", StringComparison.OrdinalIgnoreCase) || span.Equals("OemSemicolon", StringComparison.OrdinalIgnoreCase) ? MidiKeyboardKey.Semicolon
        : span.Equals("OEM2", StringComparison.OrdinalIgnoreCase) || span.Equals("Slash", StringComparison.OrdinalIgnoreCase) || span.Equals("OemQuestion", StringComparison.OrdinalIgnoreCase) ? MidiKeyboardKey.Slash
        : span.Equals("Comma", StringComparison.OrdinalIgnoreCase) || span.Equals("OemComma", StringComparison.OrdinalIgnoreCase) ? MidiKeyboardKey.Comma
        : span.Equals("Period", StringComparison.OrdinalIgnoreCase) || span.Equals("OemPeriod", StringComparison.OrdinalIgnoreCase) ? MidiKeyboardKey.Period
        : null;

    /// <summary>Computes the MIDI note number (0–127) currently mapped to <paramref name="key"/>, if within MIDI range.</summary>
    public bool TryGetMidiNote(MidiKeyboardKey key, out int midiNote)
    {
        int offset = (uint)key <= (uint)MidiKeyboardKey.Slash ? (int)key : ((uint)key <= (uint)MidiKeyboardKey.P ? (int)key - 5 : -1);
        int computed = offset >= 0 ? ((BaseOctave + 1 + _octaveShift) * 12) + offset : -1;
        midiNote = (uint)computed <= 127u ? computed : -1;
        return midiNote >= 0;
    }

    /// <summary>Processes a key-down event, suppressing auto-repeat and emitting a timestamped Note On if valid.</summary>
    public MidiInputEvent? HandleKeyDown(MidiKeyboardKey key)
    {
        if (_heldNotes.ContainsKey(key) || !TryGetMidiNote(key, out int midiNote))
            return null;
        byte noteByte = (byte)midiNote;
        _heldNotes[key] = noteByte;
        _pitchRefCounts[noteByte]++;
        return Emit(new MidiInputEvent(_clock.NowTicks, 0x90, noteByte, _defaultVelocity, MidiEventKind.NoteOn));
    }

    /// <summary>Processes a key-up event, emitting Note Off only when the last key holding that pitch is released.</summary>
    public MidiInputEvent? HandleKeyUp(MidiKeyboardKey key) =>
        _heldNotes.Remove(key, out byte heldNote) && --_pitchRefCounts[heldNote] == 0
            ? Emit(new MidiInputEvent(_clock.NowTicks, 0x80, heldNote, 0, MidiEventKind.NoteOff)) : null;

    /// <summary>Adjusts <see cref="OctaveShift"/> by <paramref name="delta"/> octaves, clamped to the supported range.</summary>
    public int ShiftOctave(int delta) => SetOctaveShift(_octaveShift + delta);
    /// <summary>Sets <see cref="OctaveShift"/> directly, clamped to [<see cref="MinOctaveShift"/>, <see cref="MaxOctaveShift"/>].</summary>
    public int SetOctaveShift(int octaveShift) => _octaveShift = Math.Clamp(octaveShift, MinOctaveShift, MaxOctaveShift);

    /// <summary>Updates the virtual sustain pedal (CC 64) state if changed and emits a sustain event.</summary>
    public MidiInputEvent? SetSustainHold(bool pressed)
    {
        if (IsSustainPressed == pressed)
            return null;
        IsSustainPressed = pressed;
        return Emit(new MidiInputEvent(_clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, pressed ? (byte)127 : (byte)0, MidiEventKind.Sustain));
    }

    /// <summary>Toggles the virtual sustain pedal (CC 64) state and emits the resulting sustain event.</summary>
    public MidiInputEvent ToggleSustain() => SetSustainHold(!IsSustainPressed)!.Value;

    /// <summary>Releases all currently held notes (and optionally sustain) before invoking subscribers.</summary>
    public IReadOnlyList<MidiInputEvent> ReleaseAll(bool releaseSustain = true)
    {
        bool shouldReleaseSustain = releaseSustain && IsSustainPressed;
        if (_heldNotes.Count == 0 && !shouldReleaseSustain)
            return [];

        var emitted = new List<MidiInputEvent>(_heldNotes.Count + (shouldReleaseSustain ? 1 : 0));
        long ticks = _clock.NowTicks;
        foreach (byte heldNote in _heldNotes.Values)
            if (--_pitchRefCounts[heldNote] == 0)
                emitted.Add(new MidiInputEvent(ticks, 0x80, heldNote, 0, MidiEventKind.NoteOff));
        _heldNotes.Clear();
        Array.Clear(_pitchRefCounts);
        if (shouldReleaseSustain)
        {
            IsSustainPressed = false;
            emitted.Add(new MidiInputEvent(ticks, 0xB0, MidiInputEvent.SustainControllerNumber, 0, MidiEventKind.Sustain));
        }
        if (MessageGenerated is { } handler)
            for (int i = 0; i < emitted.Count; i++)
                handler(emitted[i]);
        return emitted;
    }

    private MidiInputEvent Emit(MidiInputEvent midiEvent)
    {
        MessageGenerated?.Invoke(midiEvent);
        return midiEvent;
    }
}
