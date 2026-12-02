using Stavefall.Core.Midi;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public class KeyboardMidiMapperTests
{
    [Fact]
    public void HandleKeyDownAndUp_MapsTwoOctavesAndSuppressesAutoRepeat()
    {
        var clock = new FakePracticeClock { NowTicks = 10_000 };
        var mapper = new KeyboardMidiMapper(clock);

        var generated = new List<MidiInputEvent>();
        mapper.MessageGenerated += generated.Add;

        // Lower row Z -> C3 (48)
        MidiInputEvent? firstDown = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(firstDown);
        Assert.Equal(MidiEventKind.NoteOn, firstDown.Value.Kind);
        Assert.Equal(48, firstDown.Value.NoteNumber);
        Assert.Equal(KeyboardMidiMapper.DefaultMidiVelocity, firstDown.Value.Velocity);

        // OS key auto-repeat while Z is held must be suppressed.
        Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.Z));
        Assert.Equal(1, mapper.HeldNoteCount);

        // Upper row Q -> C4 (60), I -> C5 (72), P -> E5 (76)
        MidiInputEvent? qDown = mapper.HandleKeyDown(MidiKeyboardKey.Q);
        MidiInputEvent? pDown = mapper.HandleKeyDown(MidiKeyboardKey.P);
        Assert.Equal(60, qDown!.Value.NoteNumber);
        Assert.Equal(76, pDown!.Value.NoteNumber);

        // Release Z -> NoteOff for 48
        clock.AdvanceMs(50);
        MidiInputEvent? zUp = mapper.HandleKeyUp(MidiKeyboardKey.Z);
        Assert.NotNull(zUp);
        Assert.Equal(MidiEventKind.NoteOff, zUp.Value.Kind);
        Assert.Equal(48, zUp.Value.NoteNumber);

        // Releasing unheld key returns null.
        Assert.Null(mapper.HandleKeyUp(MidiKeyboardKey.Z));
        Assert.Equal(4, generated.Count);
    }

    [Fact]
    public void ShiftOctave_WhileKeyHeld_ReleasesOriginalPitchWithZeroStuckNotes()
    {
        var clock = new FakePracticeClock();
        var mapper = new KeyboardMidiMapper(clock);

        MidiInputEvent? noteOn = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.Equal(48, noteOn!.Value.NoteNumber);

        // Shift up by 1 octave while Z is held.
        Assert.Equal(1, mapper.ShiftOctave(1));

        // Pressing X now uses new octave (D4 = 62).
        MidiInputEvent? shiftedOn = mapper.HandleKeyDown(MidiKeyboardKey.X);
        Assert.Equal(62, shiftedOn!.Value.NoteNumber);

        // Releasing Z must still emit NoteOff for 48, matching the original NoteOn!
        MidiInputEvent? zOff = mapper.HandleKeyUp(MidiKeyboardKey.Z);
        Assert.Equal(MidiEventKind.NoteOff, zOff!.Value.Kind);
        Assert.Equal(48, zOff.Value.NoteNumber);

        MidiInputEvent? xOff = mapper.HandleKeyUp(MidiKeyboardKey.X);
        Assert.Equal(62, xOff!.Value.NoteNumber);
        Assert.Equal(0, mapper.HeldNoteCount);
    }

    [Fact]
    public void OctaveShift_ClampsOutOfRangeNotesCleanly()
    {
        var mapper = new KeyboardMidiMapper(new FakePracticeClock());

        // Shift to +6 => base C9 = 120; P (+28) = 148 (> 127) must be ignored cleanly.
        Assert.Equal(6, mapper.SetOctaveShift(10));
        Assert.NotNull(mapper.HandleKeyDown(MidiKeyboardKey.Z)); // 120 valid
        Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.P));    // 148 out of MIDI range

        mapper.ReleaseAll();
        Assert.Equal(-4, mapper.SetOctaveShift(-10));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.Z, out int lowestNote));
        Assert.Equal(0, lowestNote);
    }

    [Fact]
    public void SustainAndReleaseAll_EmitCc64AndClearAllHeldNotes()
    {
        var mapper = new KeyboardMidiMapper(new FakePracticeClock());

        // Redundant false when already false emits nothing.
        Assert.Null(mapper.SetSustainHold(false));

        MidiInputEvent? sustainOn = mapper.SetSustainHold(true);
        Assert.NotNull(sustainOn);
        Assert.True(sustainOn.Value.IsSustainPressed);
        Assert.Equal(127, sustainOn.Value.ControllerValue);

        // Redundant true emits nothing.
        Assert.Null(mapper.SetSustainHold(true));

        mapper.HandleKeyDown(MidiKeyboardKey.Z);
        mapper.HandleKeyDown(MidiKeyboardKey.C);
        mapper.HandleKeyDown(MidiKeyboardKey.B);

        IReadOnlyList<MidiInputEvent> released = mapper.ReleaseAll();
        Assert.Equal(4, released.Count);
        Assert.Equal(3, released.Count(static e => e.Kind == MidiEventKind.NoteOff));
        Assert.Single(released, static e => e.IsSustain && !e.IsSustainPressed);
        Assert.Equal(0, mapper.HeldNoteCount);
        Assert.False(mapper.IsSustainPressed);

        MidiInputEvent toggled = mapper.ToggleSustain();
        Assert.True(toggled.IsSustainPressed);
        Assert.True(mapper.IsSustainPressed);
    }

    [Theory]
    [InlineData("Z", MidiKeyboardKey.Z)]
    [InlineData("OemComma", MidiKeyboardKey.Comma)]
    [InlineData(",", MidiKeyboardKey.Comma)]
    [InlineData(".", MidiKeyboardKey.Period)]
    [InlineData("OemPeriod", MidiKeyboardKey.Period)]
    [InlineData(";", MidiKeyboardKey.Semicolon)]
    [InlineData("Oem1", MidiKeyboardKey.Semicolon)]
    [InlineData("/", MidiKeyboardKey.Slash)]
    [InlineData("Oem2", MidiKeyboardKey.Slash)]
    [InlineData("D2", MidiKeyboardKey.D2)]
    [InlineData("2", MidiKeyboardKey.D2)]
    [InlineData("0", MidiKeyboardKey.D0)]
    public void TryParseKeyName_ParsesCommonAvaloniaWin32AndPunctuationKeyNames(string name, MidiKeyboardKey expected)
    {
        Assert.True(KeyboardMidiMapper.TryParseKeyName(name, out MidiKeyboardKey parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("99")]
    [InlineData("Space")]
    public void TryParseKeyName_UnmappedOrNumericOrdinalNames_ReturnFalse(string? name)
    {
        Assert.False(KeyboardMidiMapper.TryParseKeyName(name, out _));
    }

    [Fact]
    public void ReleaseAll_WhenSubscriberMutatesHeldKeysReentrantly_DoesNotThrowAndPreservesNewKey()
    {
        var mapper = new KeyboardMidiMapper(new FakePracticeClock());
        mapper.HandleKeyDown(MidiKeyboardKey.Z);
        mapper.HandleKeyDown(MidiKeyboardKey.X);
        mapper.SetSustainHold(true);

        var observed = new List<MidiInputEvent>();
        bool triggeredReentrantDown = false;
        mapper.MessageGenerated += evt =>
        {
            observed.Add(evt);
            if (!triggeredReentrantDown && evt.Kind == MidiEventKind.NoteOff)
            {
                triggeredReentrantDown = true;
                mapper.HandleKeyDown(MidiKeyboardKey.C);
            }
        };

        IReadOnlyList<MidiInputEvent> released = mapper.ReleaseAll();

        Assert.Equal(3, released.Count);
        Assert.Equal(2, released.Count(static e => e.Kind == MidiEventKind.NoteOff));
        Assert.Single(released, static e => e.IsSustain && !e.IsSustainPressed);
        Assert.False(mapper.IsSustainPressed);
        Assert.Equal(1, mapper.HeldNoteCount);
        Assert.Contains(observed, static e => e.Kind == MidiEventKind.NoteOn && e.NoteNumber == 52);

        MidiInputEvent? cOff = mapper.HandleKeyUp(MidiKeyboardKey.C);
        Assert.NotNull(cOff);
        Assert.Equal(52, cOff.Value.NoteNumber);
        Assert.Equal(0, mapper.HeldNoteCount);
    }

    [Fact]
    public void ExtremeOctaveShift_UpperAndLowerBoundaries_ReturnsNullAbove127AndClampsVelocity()
    {
        var mapper = new KeyboardMidiMapper(new FakePracticeClock())
        {
            DefaultVelocity = 255
        };

        // Clamped velocity is 127 (and 0 clamps to 1).
        MidiInputEvent? normalDown = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(normalDown);
        Assert.Equal(127, normalDown.Value.Velocity);
        mapper.ReleaseAll();

        mapper.DefaultVelocity = 0;
        MidiInputEvent? minVelDown = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(minVelDown);
        Assert.Equal(1, minVelDown.Value.Velocity);
        mapper.ReleaseAll();

        // Max octave shift (+6): Z -> 120 (valid), Q -> 132 (> 127 -> null), P -> 148 (> 127 -> null).
        Assert.Equal(6, mapper.SetOctaveShift(100));
        Assert.True(mapper.TryGetMidiNote(MidiKeyboardKey.Z, out int zMax));
        Assert.Equal(120, zMax);
        Assert.False(mapper.TryGetMidiNote(MidiKeyboardKey.Q, out _));
        Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.Q));
        Assert.Null(mapper.HandleKeyDown(MidiKeyboardKey.P));

        // Min octave shift (-4): Z -> 0 (valid), P -> 28 (valid).
        Assert.Equal(-4, mapper.SetOctaveShift(-100));
        MidiInputEvent? minDown = mapper.HandleKeyDown(MidiKeyboardKey.Z);
        Assert.NotNull(minDown);
        Assert.Equal(0, minDown.Value.NoteNumber);
        MidiInputEvent? pMinDown = mapper.HandleKeyDown(MidiKeyboardKey.P);
        Assert.NotNull(pMinDown);
        Assert.Equal(28, pMinDown.Value.NoteNumber);
    }
}
