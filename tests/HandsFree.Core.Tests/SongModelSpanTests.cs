using HandsFree.Core.Models;
using Xunit;

namespace HandsFree.Core.Tests;

public sealed class SongModelSpanTests
{
    [Fact]
    public void TickToTimeMs_HandlesZeroEmptySingleAndPiecewiseTempoBinarySearch()
    {
        var noTempoSong = CreateSongWithLists(
            ppqn: 480,
            tempos: Array.Empty<TempoChange>(),
            useArrayBacking: true);

        Assert.Equal(0.0, noTempoSong.TickToTimeMs(0));
        Assert.Equal(0.0, noTempoSong.TickToTimeMs(-100));
        Assert.Equal(500.0, noTempoSong.TickToTimeMs(480), precision: 6);

        var singleTempoSong = CreateSongWithLists(
            ppqn: 480,
            tempos: new[] { new TempoChange(0, 0.0, 250_000, 240.0) },
            useArrayBacking: true);
        Assert.Equal(250.0, singleTempoSong.TickToTimeMs(480), precision: 6);

        var piecewiseSong = CreateSongWithLists(
            ppqn: 480,
            tempos: new[]
            {
                new TempoChange(0, 0.0, 500_000, 120.0),
                new TempoChange(960, 1000.0, 250_000, 240.0),
                new TempoChange(1920, 1500.0, 1_000_000, 60.0)
            },
            useArrayBacking: false);

        Assert.Equal(500.0, piecewiseSong.TickToTimeMs(480), precision: 6);
        Assert.Equal(1000.0, piecewiseSong.TickToTimeMs(960), precision: 6);
        Assert.Equal(1250.0, piecewiseSong.TickToTimeMs(1440), precision: 6);
        Assert.Equal(1500.0, piecewiseSong.TickToTimeMs(1920), precision: 6);
        Assert.Equal(2500.0, piecewiseSong.TickToTimeMs(2400), precision: 6);
    }

    [Fact]
    public void InternalSpanProperties_ResolveForListArrayAndCustomReadOnlyList()
    {
        var listSong = CreateSongWithLists(ppqn: 480, tempos: new List<TempoChange> { new(0, 0.0, 500_000, 120.0) }, useArrayBacking: false);
        Assert.Equal(1, listSong.TracksSpan.Length);
        Assert.Equal(1, listSong.NotesSpan.Length);
        Assert.Equal(1, listSong.TempoChangesSpan.Length);
        Assert.Equal(1, listSong.TimeSignaturesSpan.Length);
        Assert.Equal(1, listSong.KeySignaturesSpan.Length);
        Assert.Equal(1, listSong.BarsSpan.Length);

        var arraySong = CreateSongWithLists(ppqn: 480, tempos: new[] { new TempoChange(0, 0.0, 500_000, 120.0) }, useArrayBacking: true);
        Assert.Equal(1, arraySong.TracksSpan.Length);
        Assert.Equal(1, arraySong.NotesSpan.Length);
        Assert.Equal(1, arraySong.TempoChangesSpan.Length);
        Assert.Equal(1, arraySong.TimeSignaturesSpan.Length);
        Assert.Equal(1, arraySong.KeySignaturesSpan.Length);
        Assert.Equal(1, arraySong.BarsSpan.Length);

        // Custom IReadOnlyList<T> exercises CopyToArray fallback path
        var customTempoSong = listSong with
        {
            TempoChanges = new ReadOnlyWrapper<TempoChange>([new TempoChange(0, 0.0, 500_000, 120.0)])
        };
        Assert.Equal(1, customTempoSong.TempoChangesSpan.Length);
        Assert.Equal(500.0, customTempoSong.TickToTimeMs(480), precision: 6);
    }

    [Fact]
    public void BUG23_TickToTimeMs_WhenSingleTempoStartsAfterTickZero_NeverReturnsNegativeTime()
    {
        SongModel song = CreateSongWithLists(
            ppqn: 480,
            tempos: [new TempoChange(1920, 500.0, 500_000, 120.0)],
            useArrayBacking: true);

        double at480 = song.TickToTimeMs(480);

        Assert.True(at480 >= 0.0, $"Expected non-negative ms for tick 480 before first tempo at 1920, got {at480}.");
        Assert.Equal(500.0, at480, precision: 6);
    }

    private static SongModel CreateSongWithLists(int ppqn, IReadOnlyList<TempoChange> tempos, bool useArrayBacking)
    {
        IReadOnlyList<SongTrack> tracks = useArrayBacking
            ? new[] { new SongTrack(0, "T0", 1, 0, 60.0, 60, 60, HandAssignment.Right) }
            : new List<SongTrack> { new(0, "T0", 1, 0, 60.0, 60, 60, HandAssignment.Right) };
        IReadOnlyList<SongNote> notes = useArrayBacking
            ? new[] { new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right) }
            : new List<SongNote> { new(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right) };
        IReadOnlyList<TimeSignatureChange> timeSigs = useArrayBacking
            ? new[] { new TimeSignatureChange(0, 0.0, 4, 4) }
            : new List<TimeSignatureChange> { new(0, 0.0, 4, 4) };
        IReadOnlyList<KeySignatureChange> keySigs = useArrayBacking
            ? new[] { new KeySignatureChange(0, 0.0, 0, false) }
            : new List<KeySignatureChange> { new(0, 0.0, 0, false) };
        IReadOnlyList<BarMarker> bars = useArrayBacking
            ? new[] { new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4) }
            : new List<BarMarker> { new(1, 0, 1920, 0.0, 2000.0, 4, 4) };

        return new SongModel(
            Id: "span-test",
            Title: "Span Test",
            FilePath: "span.mid",
            MidiFormat: 0,
            Ppqn: ppqn,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: tracks,
            Notes: notes,
            TempoChanges: tempos,
            TimeSignatures: timeSigs,
            KeySignatures: keySigs,
            Bars: bars);
    }

    private sealed class ReadOnlyWrapper<T>(T[] items) : IReadOnlyList<T>
    {
        public T this[int index] => items[index];
        public int Count => items.Length;
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)items).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
    }
}
