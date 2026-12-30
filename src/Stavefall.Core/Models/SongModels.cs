using System.Runtime.InteropServices;

namespace Stavefall.Core.Models;

/// <summary>Identifies which hand (or ignored status) a track or note is assigned to.</summary>
public enum HandAssignment
{
    /// <summary>Assigned to the right hand.</summary>
    Right = 0,
    /// <summary>Assigned to the left hand.</summary>
    Left = 1,
    /// <summary>Excluded from active hand practice.</summary>
    Ignored = 2
}

/// <summary>Represents a single playable MIDI note event pair with resolved metric timing.</summary>
public sealed record SongNote(int Index, int TrackIndex, int Channel, int NoteNumber, int Velocity, long StartTick, long DurationTicks, double StartTimeMs, double DurationMs, HandAssignment DefaultHand)
{
    /// <summary>Gets the end tick of the note.</summary>
    public long EndTick => StartTick + DurationTicks;
    /// <summary>Gets the end time in milliseconds.</summary>
    public double EndTimeMs => StartTimeMs + DurationMs;
}

/// <summary>Metadata summary and default hand assignment for a track chunk in a MIDI or MusicXML file.</summary>
public sealed record SongTrack(int TrackIndex, string Name, int NoteCount, int DrumNoteCount, double AveragePitch, int MinPitch, int MaxPitch, HandAssignment DefaultHand)
{
    /// <summary>Gets a value indicating whether <see cref="DefaultHand"/> was derived from an explicit clef or grand-staff assignment (such as single-staff MusicXML) and should not be pitch-split automatically.</summary>
    public bool HasExplicitClefHand
    {
        get; init;
    }
}

/// <summary>Represents a single musical measure boundary in both ticks and milliseconds.</summary>
public sealed record BarMarker(int BarNumber, long StartTick, long LengthTicks, double StartTimeMs, double EndTimeMs, int Numerator, int Denominator);

/// <summary>Represents a tempo setting active from <see cref="Tick"/> onward.</summary>
public sealed record TempoChange(long Tick, double TimeMs, long MicrosecondsPerQuarterNote, double BeatsPerMinute);

/// <summary>Represents a time signature active from <see cref="Tick"/> onward.</summary>
public sealed record TimeSignatureChange(long Tick, double TimeMs, int Numerator, int Denominator);

/// <summary>Represents a key signature active from <see cref="Tick"/> onward.</summary>
public sealed record KeySignatureChange(long Tick, double TimeMs, sbyte Fifths, bool IsMinor);

/// <summary>Represents a MIDI Control Change event (such as CC 64 sustain pedal) with resolved metric timing.</summary>
public sealed record SongControlChange(long Tick, double TimeMs, int Channel, byte Controller, byte Value);

/// <summary>Result wrapper returned by MIDI import operations without throwing on invalid user files.</summary>
public sealed record SongImportResult(bool IsSuccess, SongModel? Song, string? ErrorMessage, string? WarningMessage)
{
    /// <summary>Creates a successful import result with an optional non-fatal warning.</summary>
    public static SongImportResult Success(SongModel song, string? warningMessage = null) => new(true, song, null, warningMessage);
    /// <summary>Creates a failed import result with a user-facing error message.</summary>
    public static SongImportResult Failure(string errorMessage, string? warningMessage = null) => new(false, null, errorMessage, warningMessage);
}

/// <summary>Immutable parsed representation of an imported Standard MIDI File.</summary>
public sealed record SongModel(
    string Id, string Title, string FilePath, int MidiFormat, int Ppqn, double DurationMs, long TotalTicks, int ExcludedDrumNoteCount,
    IReadOnlyList<SongTrack> Tracks, IReadOnlyList<SongNote> Notes, IReadOnlyList<TempoChange> TempoChanges,
    IReadOnlyList<TimeSignatureChange> TimeSignatures, IReadOnlyList<KeySignatureChange> KeySignatures, IReadOnlyList<BarMarker> Bars)
{
    internal ReadOnlySpan<SongTrack> TracksSpan => _tracks.Span;
    internal ReadOnlySpan<SongNote> NotesSpan => _notes.Span;
    internal ReadOnlySpan<TempoChange> TempoChangesSpan => _tempoChanges.Span;
    internal ReadOnlySpan<TimeSignatureChange> TimeSignaturesSpan => _timeSignatures.Span;
    internal ReadOnlySpan<KeySignatureChange> KeySignaturesSpan => _keySignatures.Span;
    internal ReadOnlySpan<BarMarker> BarsSpan => _bars.Span;
    internal ReadOnlySpan<SongControlChange> ControlChangesSpan => _controlChanges.Span;

    private readonly CachedSpanList<SongTrack> _tracks = new(Tracks);
    private readonly CachedSpanList<SongNote> _notes = new(Notes);
    private readonly CachedSpanList<TempoChange> _tempoChanges = new(TempoChanges);
    private readonly CachedSpanList<TimeSignatureChange> _timeSignatures = new(TimeSignatures);
    private readonly CachedSpanList<KeySignatureChange> _keySignatures = new(KeySignatures);
    private readonly CachedSpanList<BarMarker> _bars = new(Bars);
    private readonly CachedSpanList<SongControlChange> _controlChanges = new([]);

    /// <summary>Ordered list of tracks found in the MIDI file.</summary>
    public IReadOnlyList<SongTrack> Tracks
    {
        get => _tracks.List; init => _tracks = new(value);
    }
    /// <summary>All playable notes sorted by start tick, track index, and pitch.</summary>
    public IReadOnlyList<SongNote> Notes
    {
        get => _notes.List; init => _notes = new(value);
    }
    /// <summary>Piecewise tempo map sorted ascending by tick, starting at tick 0.</summary>
    public IReadOnlyList<TempoChange> TempoChanges
    {
        get => _tempoChanges.List; init => _tempoChanges = new(value);
    }
    /// <summary>Piecewise time signature changes sorted ascending by tick, starting at tick 0.</summary>
    public IReadOnlyList<TimeSignatureChange> TimeSignatures
    {
        get => _timeSignatures.List; init => _timeSignatures = new(value);
    }
    /// <summary>Deduplicated key signature changes sorted ascending by tick, starting at tick 0.</summary>
    public IReadOnlyList<KeySignatureChange> KeySignatures
    {
        get => _keySignatures.List; init => _keySignatures = new(value);
    }
    /// <summary>Measure boundaries covering from tick 0 through <see cref="TotalTicks"/>.</summary>
    public IReadOnlyList<BarMarker> Bars
    {
        get => _bars.List; init => _bars = new(value);
    }
    /// <summary>Chronologically ordered MIDI Control Change events (such as CC 64 sustain pedal) in the song.</summary>
    public IReadOnlyList<SongControlChange> ControlChanges
    {
        get => _controlChanges.List; init => _controlChanges = new(value ?? []);
    }
    /// <summary>Optional per-note piano fingerings (<c>1..5</c>) keyed by zero-based index in <see cref="Notes"/>.</summary>
    public IReadOnlyDictionary<int, byte>? NoteFingerings
    {
        get; init;
    }

    /// <inheritdoc />
    public bool Equals(SongModel? other)
        => ReferenceEquals(this, other) || (other is not null
            && EqualityComparer<string>.Default.Equals(Id, other.Id) && EqualityComparer<string>.Default.Equals(Title, other.Title)
            && EqualityComparer<string>.Default.Equals(FilePath, other.FilePath) && MidiFormat == other.MidiFormat && Ppqn == other.Ppqn
            && EqualityComparer<double>.Default.Equals(DurationMs, other.DurationMs) && TotalTicks == other.TotalTicks && ExcludedDrumNoteCount == other.ExcludedDrumNoteCount
            && EqualityComparer<IReadOnlyList<SongTrack>>.Default.Equals(_tracks.List, other._tracks.List)
            && EqualityComparer<IReadOnlyList<SongNote>>.Default.Equals(_notes.List, other._notes.List)
            && EqualityComparer<IReadOnlyList<TempoChange>>.Default.Equals(_tempoChanges.List, other._tempoChanges.List)
            && EqualityComparer<IReadOnlyList<TimeSignatureChange>>.Default.Equals(_timeSignatures.List, other._timeSignatures.List)
            && EqualityComparer<IReadOnlyList<KeySignatureChange>>.Default.Equals(_keySignatures.List, other._keySignatures.List)
            && EqualityComparer<IReadOnlyList<BarMarker>>.Default.Equals(_bars.List, other._bars.List)
            && EqualityComparer<IReadOnlyList<SongControlChange>>.Default.Equals(_controlChanges.List, other._controlChanges.List)
            && EqualityComparer<IReadOnlyDictionary<int, byte>?>.Default.Equals(NoteFingerings, other.NoteFingerings));

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(
            HashCode.Combine(Id, Title, FilePath, MidiFormat, Ppqn, DurationMs, TotalTicks, ExcludedDrumNoteCount),
            HashCode.Combine(_tracks.List, _notes.List, _tempoChanges.List, _timeSignatures.List, _keySignatures.List, _bars.List, _controlChanges.List, NoteFingerings));

    /// <summary>Converts an absolute MIDI tick position to milliseconds using binary search over <see cref="TempoChanges"/>.</summary>
    public double TickToTimeMs(long tick) => SongTimelineBuilder.TickToTimeMs(tick, Ppqn, TempoChangesSpan);

    private readonly struct CachedSpanList<T>(IReadOnlyList<T> list)
    {
        public readonly IReadOnlyList<T> List = list;
        public readonly T[] Array = list switch { null => [], T[] arr => arr, List<T> => [], _ => [.. list] };
        public ReadOnlySpan<T> Span => List is List<T> concrete ? CollectionsMarshal.AsSpan(concrete) : Array;
    }
}
