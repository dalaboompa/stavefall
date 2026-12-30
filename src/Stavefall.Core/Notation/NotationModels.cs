using Stavefall.Core.Models;

namespace Stavefall.Core.Notation;

/// <summary>Identifies one of the two staves in a grand staff.</summary>
public enum StaffKind
{
    /// <summary>Treble (G-clef) staff typically assigned to right-hand notes.</summary>
    Treble = 0,
    /// <summary>Bass (F-clef) staff typically assigned to left-hand notes.</summary>
    Bass = 1
}

/// <summary>Standard rhythmic note or rest value before optional augmentation dot.</summary>
public enum NoteDurationKind
{
    /// <summary>Whole note / whole rest.</summary>
    Whole = 1,
    /// <summary>Half note / half rest.</summary>
    Half = 2,
    /// <summary>Quarter note / quarter rest.</summary>
    Quarter = 4,
    /// <summary>Eighth note / eighth rest.</summary>
    Eighth = 8,
    /// <summary>Sixteenth note / sixteenth rest.</summary>
    Sixteenth = 16,
    /// <summary>Thirty-second note / thirty-second rest.</summary>
    ThirtySecond = 32
}

/// <summary>Explicit accidental symbol rendered before a notehead relative to the active key signature and measure state.</summary>
public enum AccidentalKind
{
    /// <summary>No explicit accidental needed.</summary>
    None = 0,
    /// <summary>Natural accidental (<c>♮</c>).</summary>
    Natural = 1,
    /// <summary>Sharp accidental (<c>♯</c>).</summary>
    Sharp = 2,
    /// <summary>Flat accidental (<c>♭</c>).</summary>
    Flat = 3
}

/// <summary>Vertical stem orientation for a note or beamed group.</summary>
public enum StemDirection
{
    /// <summary>Stem extends upward from the right side of the notehead.</summary>
    Up = 0,
    /// <summary>Stem extends downward from the left side of the notehead.</summary>
    Down = 1
}

/// <summary>Rhythmic subdivision grid used by <see cref="SheetMusicQuantizer"/> to snap note onsets and durations.</summary>
public enum QuantizationGrid
{
    /// <summary>Quarter-note grid (4 subdivisions per 4/4 measure).</summary>
    Quarter = 4,
    /// <summary>Eighth-note grid (8 subdivisions per 4/4 measure).</summary>
    Eighth = 8,
    /// <summary>Sixteenth-note grid (16 subdivisions per 4/4 measure; default).</summary>
    Sixteenth = 16,
    /// <summary>Thirty-second-note grid (32 subdivisions per 4/4 measure).</summary>
    ThirtySecond = 32
}

/// <summary>Represents a single quantized notehead inside a <see cref="QuantizedChordEvent"/>.</summary>
public sealed record QuantizedNotehead(int SongNoteIndex, int MidiNoteNumber, HandAssignment Hand, int StaffStep, AccidentalKind Accidental, bool NeedsSecondDisplacement)
{
    /// <summary>Gets a value indicating whether this notehead is tied from the preceding chord event.</summary>
    public bool IsTiedFromPrevious
    {
        get; init;
    }
    /// <summary>Gets a value indicating whether this notehead is tied forward to the following chord event.</summary>
    public bool IsTiedToNext
    {
        get; init;
    }
    /// <summary>Gets the optional piano fingering (<c>1..5</c>) for this notehead, if available.</summary>
    public byte? Fingering
    {
        get; init;
    }
}

/// <summary>Describes a contiguous beat-grouped beam connecting two or more flagged rhythmic events on a staff.</summary>
public sealed record QuantizedBeamGroup(int GroupId, int MaxBeamCount, StemDirection StemDirection, int FirstEventIndex, int LastEventIndex);

/// <summary>Represents a single rhythmic chord event or rest on a staff within a <see cref="QuantizedMeasure"/>.</summary>
public sealed record QuantizedChordEvent(
    bool IsRest, bool IsWholeMeasureRest, int StartSlot, int SlotLength, double StartTimeMs, double EndTimeMs,
    NoteDurationKind DurationKind, bool IsDotted, bool IsTiedFromPrevious, bool IsTiedToNext,
    StemDirection StemDirection, int MinStaffStep, int MaxStaffStep, int BeamGroupId, IReadOnlyList<QuantizedNotehead> Noteheads)
{
    /// <summary>Gets the actual note count of an enclosing tuplet (for example, <c>3</c> for a triplet), or <c>0</c> for normal binary rhythm.</summary>
    public int TupletActual
    {
        get; init;
    }
    /// <summary>Gets the normal note count replaced by an enclosing tuplet (for example, <c>2</c> for an eighth-note triplet in the time of two eighths), or <c>0</c> for normal binary rhythm.</summary>
    public int TupletNormal
    {
        get; init;
    }
    /// <summary>Gets the per-staff tuplet group identifier, or <c>-1</c> when this event is not part of a tuplet.</summary>
    public int TupletGroupId { get; init; } = -1;
}

/// <summary>Represents a single quantized measure containing Treble and Bass events, beams, meter, and key metadata.</summary>
public sealed record QuantizedMeasure(
    int BarNumber, long StartTick, long LengthTicks, double StartTimeMs, double EndTimeMs,
    int Numerator, int Denominator, bool ShowTimeSignature, sbyte KeyFifths, sbyte PreviousKeyFifths,
    bool KeyIsMinor, bool ShowKeySignature, int SlotsPerMeasure, double TicksPerSlot,
    IReadOnlyList<QuantizedChordEvent> TrebleEvents, IReadOnlyList<QuantizedChordEvent> BassEvents,
    IReadOnlyList<QuantizedBeamGroup> TrebleBeams, IReadOnlyList<QuantizedBeamGroup> BassBeams);

/// <summary>Complete quantized grand-staff representation of a <see cref="SongModel"/> at a chosen <see cref="QuantizationGrid"/>.</summary>
public sealed record QuantizedScore(string SongId, string Title, QuantizationGrid Grid, double DurationMs, IReadOnlyList<QuantizedMeasure> Measures, int TotalNoteheadCount)
{
    /// <summary>Gets the initial key signature fifths count (<c>-7..+7</c>) of the first measure, or <c>0</c> if empty.</summary>
    public sbyte InitialKeyFifths => Measures.Count > 0 ? Measures[0].KeyFifths : (sbyte)0;

    /// <summary>Finds the zero-based measure index containing <paramref name="songMs"/> using binary search.</summary>
    public int FindMeasureIndexAtSongMs(double songMs)
    {
        int count = Measures.Count;
        if (count == 0 || songMs <= Measures[0].StartTimeMs)
        {
            return count == 0 ? -1 : 0;
        }
        if (songMs >= Measures[count - 1].EndTimeMs)
        {
            return count - 1;
        }
        int lo = 0, hi = count - 1, best = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Measures[mid].StartTimeMs <= songMs)
            {
                (best, lo) = (mid, mid + 1);
            }
            else
            {
                hi = mid - 1;
            }
        }
        return best;
    }

    /// <summary>Computes the clamped <c>[0.0, 1.0]</c> progress fraction of <paramref name="songMs"/> within the measure.</summary>
    public double GetMeasureFractionAtSongMs(int measureIndex, double songMs)
        => (uint)measureIndex < (uint)Measures.Count && Measures[measureIndex] is var m && m.EndTimeMs - m.StartTimeMs is double span && span > 1e-6
            ? Math.Clamp((songMs - m.StartTimeMs) / span, 0.0, 1.0) : 0.0;
}
