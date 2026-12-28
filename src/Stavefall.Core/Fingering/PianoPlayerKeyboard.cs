namespace Stavefall.Core.Fingering;

/// <summary>
/// Physical piano keyboard geometry matching <c>marcomusy/pianoplayer</c> v3.0.2 (<c>models.py</c>),
/// with monotonic MIDI-pitch mapping across all 128 MIDI notes (<c>0..127</c>).
/// </summary>
public static class PianoPlayerKeyboard
{
    /// <summary>Standard physical width of one octave on a piano keyboard in centimeters.</summary>
    public const double OctaveWidthCm = 16.5;

    /// <summary>Physical center-to-center spacing of one white key in centimeters (<c>16.5 / 7.0</c>).</summary>
    public const double WhiteKeyWidthCm = OctaveWidthCm / 7.0;

    // Chromatic pitch-class key-center offsets in white-key widths (matching pianoplayer/models.py `_kb_layout`):
    // C=0.5, C#=1.0, D=1.5, D#=2.0, E=2.5, F=3.5, F#=4.0, G=4.5, G#=5.0, A=5.5, A#=6.0, B=6.5.
    private static readonly double[] PitchClassWhiteKeyOffsets =
    [
        0.5, 1.0, 1.5, 2.0, 2.5, 3.5, 4.0, 4.5, 5.0, 5.5, 6.0, 6.5
    ];

    /// <summary>
    /// Returns the horizontal physical position of <paramref name="midiNoteNumber"/> in centimeters.
    /// Uses <c>octave = (midi / 12) - 1</c> and the exact chromatic key-center table from <c>pianoplayer/models.py</c>,
    /// remaining strictly monotonic across every octave boundary for MIDI <c>0..127</c>.
    /// </summary>
    public static double GetKeyPositionCm(int midiNoteNumber)
    {
        int clamped = Math.Clamp(midiNoteNumber, 0, 127);
        int octave = (clamped / 12) - 1;
        int pitchClass = clamped % 12;
        return (OctaveWidthCm * octave) + (PitchClassWhiteKeyOffsets[pitchClass] * WhiteKeyWidthCm);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="midiNoteNumber"/> corresponds to a black key (C#, D#, F#, G#, or A#).</summary>
    public static bool IsBlackKey(int midiNoteNumber)
    {
        int pitchClass = ((midiNoteNumber % 12) + 12) % 12;
        return pitchClass is 1 or 3 or 6 or 8 or 10;
    }
}
