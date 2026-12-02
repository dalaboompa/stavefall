using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using Xunit;

namespace HandsFree.Core.Tests;

public sealed class HandSplitterTests
{
    [Fact]
    public void Split_SimpleTwoHandsSample_AssignsRightAndLeftByTrackMedian()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        HandSplitResult result = HandSplitter.Split(song);

        Assert.False(result.UsesPitchSplit);
        Assert.Equal(HandAssignment.Right, result.TrackHands[0]);
        Assert.Equal(HandAssignment.Left, result.TrackHands[1]);
        Assert.Equal(song.Notes.Count, result.NoteHands.Count);

        for (int i = 0; i < song.Notes.Count; i++)
        {
            HandAssignment expected = song.Notes[i].TrackIndex == 0 ? HandAssignment.Right : HandAssignment.Left;
            Assert.Equal(expected, result.NoteHands[i]);
        }
    }

    [Fact]
    public void Split_TwoTracks_UsesExactMedianPitchRatherThanMeanPitch()
    {
        // Track 0 pitches: [40, 60, 61] -> median = 60, mean = 53.67
        // Track 1 pitches: [59, 59, 80] -> median = 59, mean = 66.00
        // Median assigns Track 0 = Right (60 > 59), Track 1 = Left.
        SongModel song = BuildSyntheticSong(
            tracks:
            [
                new SongTrack(0, "T0", 3, 0, 53.67, 40, 61, HandAssignment.Left),
                new SongTrack(1, "T1", 3, 0, 66.0, 59, 80, HandAssignment.Right)
            ],
            notes:
            [
                MakeNote(0, 0, 0, 40, 0),
                MakeNote(1, 0, 0, 60, 480),
                MakeNote(2, 0, 0, 61, 960),
                MakeNote(3, 1, 0, 59, 0),
                MakeNote(4, 1, 0, 59, 480),
                MakeNote(5, 1, 0, 80, 960)
            ]);

        HandSplitResult result = HandSplitter.Split(song);

        Assert.Equal(HandAssignment.Right, result.TrackHands[0]);
        Assert.Equal(HandAssignment.Left, result.TrackHands[1]);
    }

    [Fact]
    public void Split_TwoTracksEqualMedianPitch_BreaksTieWithLowerTrackIndexAsRight()
    {
        SongModel song = BuildSyntheticSong(
            tracks:
            [
                new SongTrack(0, "Track A", 2, 0, 60, 60, 60, HandAssignment.Right),
                new SongTrack(1, "Track B", 2, 0, 60, 60, 60, HandAssignment.Left)
            ],
            notes:
            [
                MakeNote(0, 0, 0, 55, 0),
                MakeNote(1, 0, 0, 65, 480), // median 60
                MakeNote(2, 1, 0, 58, 0),
                MakeNote(3, 1, 0, 62, 480)  // median 60
            ]);

        HandSplitResult result = HandSplitter.Split(song);

        Assert.Equal(HandAssignment.Right, result.TrackHands[0]);
        Assert.Equal(HandAssignment.Left, result.TrackHands[1]);
    }

    [Fact]
    public void Split_MoreThanTwoMelodicTracks_DefaultsAtMiddleCAndAppliesOverrides()
    {
        SongModel song = BuildSyntheticSong(
            tracks:
            [
                new SongTrack(0, "Conductor", 0, 0, 0, 0, 0, HandAssignment.Ignored),
                new SongTrack(1, "Melody", 2, 0, 72, 70, 74, HandAssignment.Right),
                new SongTrack(2, "Harmony", 2, 0, 59, 58, 60, HandAssignment.Left), // median 59 < 60
                new SongTrack(3, "Bass", 2, 0, 40, 36, 44, HandAssignment.Left)
            ],
            notes:
            [
                MakeNote(0, 1, 0, 70, 0),
                MakeNote(1, 1, 0, 74, 480),
                MakeNote(2, 2, 0, 58, 0),
                MakeNote(3, 2, 0, 60, 480),
                MakeNote(4, 3, 0, 36, 0),
                MakeNote(5, 3, 0, 44, 480)
            ]);

        HandSplitResult defaults = HandSplitter.Split(song);
        Assert.Equal(HandAssignment.Ignored, defaults.TrackHands[0]);
        Assert.Equal(HandAssignment.Right, defaults.TrackHands[1]);
        Assert.Equal(HandAssignment.Left, defaults.TrackHands[2]);
        Assert.Equal(HandAssignment.Left, defaults.TrackHands[3]);

        var overrides = new Dictionary<int, HandAssignment>
        {
            [2] = HandAssignment.Right,
            [3] = HandAssignment.Ignored
        };
        HandSplitResult overridden = HandSplitter.Split(song, overrides);
        Assert.Equal(HandAssignment.Right, overridden.TrackHands[2]);
        Assert.Equal(HandAssignment.Ignored, overridden.TrackHands[3]);
        Assert.Equal(HandAssignment.Right, overridden.NoteHands[2]);
        Assert.Equal(HandAssignment.Ignored, overridden.NoteHands[4]);
    }

    [Fact]
    public void Split_SingleMelodicTrack_SplitsByPitchAndClampsSplitPoint()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        HandSplitResult defaultSplit = HandSplitter.Split(song);
        Assert.True(defaultSplit.UsesPitchSplit);
        Assert.Equal(60, defaultSplit.EffectiveSplitPoint);

        for (int i = 0; i < song.Notes.Count; i++)
        {
            HandAssignment expected = song.Notes[i].NoteNumber >= 60 ? HandAssignment.Right : HandAssignment.Left;
            Assert.Equal(expected, defaultSplit.NoteHands[i]);
        }

        // Custom split point at 65 (F4) and out-of-range clamp check
        HandSplitResult customSplit = HandSplitter.Split(song, splitPoint: 65);
        Assert.Equal(65, customSplit.EffectiveSplitPoint);
        Assert.Equal(HandAssignment.Left, customSplit.NoteHands[0]); // C4 = 60 < 65
        Assert.Equal(HandAssignment.Right, customSplit.NoteHands[3]); // F4 = 65 >= 65

        HandSplitResult clampedHigh = HandSplitter.Split(song, splitPoint: 999);
        Assert.Equal(127, clampedHigh.EffectiveSplitPoint);
        Assert.All(clampedHigh.NoteHands, h => Assert.Equal(HandAssignment.Left, h));

        HandSplitResult overridden = HandSplitter.Split(
            song,
            new Dictionary<int, HandAssignment> { [0] = HandAssignment.Left });
        Assert.False(overridden.UsesPitchSplit);
        Assert.All(overridden.NoteHands, h => Assert.Equal(HandAssignment.Left, h));
    }

    [Fact]
    public void Split_Channel10NotesAndZeroMelodicTracks_AreAlwaysIgnored()
    {
        SongModel song = BuildSyntheticSong(
            tracks:
            [
                new SongTrack(0, "Mixed", 1, 1, 60, 60, 60, HandAssignment.Right),
                new SongTrack(1, "DrumsOnly", 0, 1, 0, 0, 0, HandAssignment.Ignored)
            ],
            notes:
            [
                MakeNote(0, 0, channel: 0, noteNumber: 60, startTick: 0),
                MakeNote(1, 0, channel: 9, noteNumber: 36, startTick: 0),
                MakeNote(2, 1, channel: 9, noteNumber: 38, startTick: 480)
            ]);

        HandSplitResult result = HandSplitter.Split(
            song,
            new Dictionary<int, HandAssignment> { [1] = HandAssignment.Right });

        Assert.Equal(HandAssignment.Right, result.NoteHands[0]);
        Assert.Equal(HandAssignment.Ignored, result.NoteHands[1]);
        Assert.Equal(HandAssignment.Ignored, result.NoteHands[2]);
    }

    [Theory]
    [InlineData(HandAssignment.Right, PracticeHand.Both, true)]
    [InlineData(HandAssignment.Left, PracticeHand.Both, true)]
    [InlineData(HandAssignment.Ignored, PracticeHand.Both, false)]
    [InlineData(HandAssignment.Right, PracticeHand.Right, true)]
    [InlineData(HandAssignment.Left, PracticeHand.Right, false)]
    [InlineData(HandAssignment.Left, PracticeHand.Left, true)]
    [InlineData(HandAssignment.Right, PracticeHand.Left, false)]
    public void IsHandActive_MatchesExpectedMatrix(
        HandAssignment noteHand,
        PracticeHand practiceHand,
        bool expected)
    {
        Assert.Equal(expected, HandSplitter.IsHandActive(noteHand, practiceHand));
    }

    [Theory]
    [InlineData(HandAssignment.Ignored, PracticeMode.Listen, PracticeHand.Both, true, false)]
    [InlineData(HandAssignment.Right, PracticeMode.Listen, PracticeHand.Both, false, true)]
    [InlineData(HandAssignment.Left, PracticeMode.Listen, PracticeHand.Right, false, false)]
    [InlineData(HandAssignment.Left, PracticeMode.Listen, PracticeHand.Right, true, true)]
    [InlineData(HandAssignment.Right, PracticeMode.PlayAlong, PracticeHand.Right, true, false)]
    [InlineData(HandAssignment.Left, PracticeMode.PlayAlong, PracticeHand.Right, true, true)]
    [InlineData(HandAssignment.Left, PracticeMode.PlayAlong, PracticeHand.Right, false, false)]
    [InlineData(HandAssignment.Right, PracticeMode.Wait, PracticeHand.Left, true, true)]
    [InlineData(HandAssignment.Left, PracticeMode.Wait, PracticeHand.Left, true, false)]
    public void ShouldAutoPlay_MatchesExpectedMatrix(
        HandAssignment noteHand,
        PracticeMode mode,
        PracticeHand practiceHand,
        bool autoPlayInactiveHand,
        bool expected)
    {
        Assert.Equal(
            expected,
            HandSplitter.ShouldAutoPlay(noteHand, mode, practiceHand, autoPlayInactiveHand));
    }

    [Fact]
    public void Split_NonContiguousTracksCustomListAndDuplicatePitches_MatchesExactMedian()
    {
        // Custom non-array/non-List IReadOnlyList + non-contiguous TrackIndex (2 and 5) exercises fallback path.
        var tracks = new SongTrack[]
        {
            new(2, "HighTrack", 4, 0, 65, 50, 80, HandAssignment.Right),
            new(5, "LowTrack", 4, 0, 64, 52, 76, HandAssignment.Left)
        };
        var notesList = new List<SongNote>
        {
            MakeNote(0, 2, 0, 50, 0),
            MakeNote(1, 2, 0, 62, 120),
            MakeNote(2, 2, 0, 66, 240), // even count median = (62 + 66) / 2 = 64.0
            MakeNote(3, 2, 0, 80, 360),
            MakeNote(4, 5, 0, 52, 0),
            MakeNote(5, 5, 0, 60, 120),
            MakeNote(6, 5, 0, 66, 240), // even count median = (60 + 66) / 2 = 63.0
            MakeNote(7, 5, 0, 76, 360)
        };

        SongModel songList = BuildSyntheticSong(tracks, notesList);
        SongModel songReadOnly = BuildSyntheticSong(tracks, notesList.AsReadOnly());

        var invalidOverride = new Dictionary<int, HandAssignment> { [2] = (HandAssignment)999 };
        HandSplitResult resList = HandSplitter.Split(songList, invalidOverride);
        HandSplitResult resReadOnly = HandSplitter.Split(songReadOnly, invalidOverride);

        Assert.Equal(HandAssignment.Right, resList.TrackHands[2]);
        Assert.Equal(HandAssignment.Left, resList.TrackHands[5]);
        Assert.Equal(resList.NoteHands, resReadOnly.NoteHands);
    }

    [Fact]
    public void ComputeAssignments_FastPathPerNoteAllocationIsZero()
    {
        SongModel small = BuildTwoTrackBenchmarkSong(noteCountPerTrack: 10);
        SongModel large = BuildTwoTrackBenchmarkSong(noteCountPerTrack: 2000);

        var smallDest = new HandAssignment[small.Notes.Count];
        var largeDest = new HandAssignment[large.Notes.Count];

        // Warmup ArrayPool and JIT
        _ = HandSplitter.ComputeAssignments(small, smallDest, null, 60, out _);
        _ = HandSplitter.ComputeAssignments(large, largeDest, null, 60, out _);

        long beforeSmall = GC.GetAllocatedBytesForCurrentThread();
        _ = HandSplitter.ComputeAssignments(small, smallDest, null, 60, out _);
        long allocSmall = GC.GetAllocatedBytesForCurrentThread() - beforeSmall;

        long beforeLarge = GC.GetAllocatedBytesForCurrentThread();
        _ = HandSplitter.ComputeAssignments(large, largeDest, null, 60, out _);
        long allocLarge = GC.GetAllocatedBytesForCurrentThread() - beforeLarge;

        // Only the returned Dictionary<int, HandAssignment> is allocated; per-note allocation is 0.
        Assert.Equal(allocSmall, allocLarge);
    }

    private static SongModel BuildTwoTrackBenchmarkSong(int noteCountPerTrack)
    {
        int total = noteCountPerTrack * 2;
        var notes = new SongNote[total];
        for (int i = 0; i < noteCountPerTrack; i++)
        {
            notes[i * 2] = MakeNote(i * 2, 0, 0, 60 + (i % 12), i * 240L);
            notes[i * 2 + 1] = MakeNote(i * 2 + 1, 1, 0, 48 + (i % 12), i * 240L);
        }

        return BuildSyntheticSong(
            [
                new SongTrack(0, "RH", noteCountPerTrack, 0, 65, 60, 71, HandAssignment.Right),
                new SongTrack(1, "LH", noteCountPerTrack, 0, 53, 48, 59, HandAssignment.Left)
            ],
            notes);
    }

    private static SongNote MakeNote(int index, int trackIndex, int channel, int noteNumber, long startTick)
        => new(index, trackIndex, channel, noteNumber, 90, startTick, 480, startTick * 500.0 / 480.0, 500.0, HandAssignment.Right);

    private static SongModel BuildSyntheticSong(IReadOnlyList<SongTrack> tracks, IReadOnlyList<SongNote> notes)
        => new(
            Id: "synthetic",
            Title: "Synthetic",
            FilePath: "synthetic.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: tracks,
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
}
