using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class NoteGraderTests
{
    [Theory]
    [InlineData(0.0, NoteGrade.Perfect)]
    [InlineData(50.0, NoteGrade.Perfect)]
    [InlineData(-50.0, NoteGrade.Perfect)]
    [InlineData(50.01, NoteGrade.Good)]
    [InlineData(100.0, NoteGrade.Good)]
    [InlineData(-100.0, NoteGrade.Good)]
    [InlineData(100.01, NoteGrade.OK)]
    [InlineData(150.0, NoteGrade.OK)]
    [InlineData(-150.0, NoteGrade.OK)]
    [InlineData(150.01, NoteGrade.Miss)]
    [InlineData(-150.01, NoteGrade.Miss)]
    public void EvaluateDelta_MatchesExactWindowBoundaries(double deltaMs, NoteGrade expected)
    {
        var grader = new NoteGrader(new GradingWindows(PerfectMs: 50, GoodMs: 100, OkMs: 150, LatencyOffsetMs: 0.0));
        Assert.Equal(expected, grader.EvaluateDelta(deltaMs));
    }

    [Fact]
    public void ProcessNoteOn_AppliesPositiveAndNegativeLatencyOffsets()
    {
        SongModel song = CreateTestSong([60, 62]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];

        // Positive offset +40ms: input arriving 40ms late yields 0ms delta (Perfect).
        var lateGrader = new NoteGrader(new GradingWindows(50, 100, 150, LatencyOffsetMs: 40.0));
        lateGrader.Reset(song.Notes.Count, song.Bars.Count);
        int searchIdx = 0;

        bool hit1 = lateGrader.ProcessNoteOn(
            song, hands, PracticeHand.Both, noteNumber: 60,
            inputRealMs: 40.0, anchorSongMs: 0.0, tempoScale: 1.0,
            isLoopEnabled: false, loopStartTick: 0, loopEndTick: 0,
            currentBarNumber: 1, ref searchIdx, out _, out NoteGrade grade1);

        Assert.True(hit1);
        Assert.Equal(NoteGrade.Perfect, grade1);

        // Negative offset -30ms: input arriving 30ms early yields 0ms delta (Perfect).
        var earlyGrader = new NoteGrader(new GradingWindows(50, 100, 150, LatencyOffsetMs: -30.0));
        earlyGrader.Reset(song.Notes.Count, song.Bars.Count);
        searchIdx = 0;

        bool hit2 = earlyGrader.ProcessNoteOn(
            song, hands, PracticeHand.Both, noteNumber: 62,
            inputRealMs: 970.0, anchorSongMs: 0.0, tempoScale: 1.0,
            isLoopEnabled: false, loopStartTick: 0, loopEndTick: 0,
            currentBarNumber: 1, ref searchIdx, out _, out NoteGrade grade2);

        Assert.True(hit2);
        Assert.Equal(NoteGrade.Perfect, grade2);
    }

    [Theory]
    [InlineData(0.5, 45.0, NoteGrade.Perfect)]
    [InlineData(0.5, 85.0, NoteGrade.Good)]
    [InlineData(0.5, 130.0, NoteGrade.OK)]
    [InlineData(1.5, 45.0, NoteGrade.Perfect)]
    [InlineData(1.5, 85.0, NoteGrade.Good)]
    [InlineData(1.5, 130.0, NoteGrade.OK)]
    public void ProcessNoteOn_IsTempoInvariantInRealMilliseconds(
        double tempoScale,
        double realErrorMs,
        NoteGrade expectedGrade)
    {
        // Note 1 is at 1000 song ms -> 1000 / tempoScale real ms.
        SongModel song = CreateTestSong([60, 62]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        var grader = new NoteGrader();
        grader.Reset(song.Notes.Count, song.Bars.Count);
        int searchIdx = 0;

        double targetRealMs = 1000.0 / tempoScale;
        bool matched = grader.ProcessNoteOn(
            song, hands, PracticeHand.Both, noteNumber: 62,
            inputRealMs: targetRealMs + realErrorMs, anchorSongMs: 0.0, tempoScale: tempoScale,
            isLoopEnabled: false, loopStartTick: 0, loopEndTick: 0,
            currentBarNumber: 1, ref searchIdx, out int idx, out NoteGrade grade);

        Assert.True(matched);
        Assert.Equal(1, idx);
        Assert.Equal(expectedGrade, grade);
    }

    [Fact]
    public void ProcessNoteOn_MatchesNearestUnhitRepeatedPitchAndTracksWrongNotesAndBarMistakes()
    {
        // Two C4 notes close together: 0 ms and 200 ms.
        SongModel song = new(
            Id: "repeat",
            Title: "Repeat",
            FilePath: "repeat.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 60, 60, 60, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 80, 0, 120, 0.0, 125.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 192, 120, 200.0, 125.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        var grader = new NoteGrader();
        grader.Reset(song.Notes.Count, song.Bars.Count);
        int searchIdx = 0;

        // Input at 180ms is 20ms from note 1 (200ms) and 180ms from note 0 (0ms) -> matches note 1!
        bool matchedSecond = grader.ProcessNoteOn(
            song, hands, PracticeHand.Both, 60, 180.0, 0.0, 1.0,
            false, 0, 0, 1, ref searchIdx, out int idx2, out NoteGrade grade2);

        Assert.True(matchedSecond);
        Assert.Equal(1, idx2);
        Assert.Equal(NoteGrade.Perfect, grade2);
        Assert.Equal(1, grader.Combo);

        // Wrong note in bar 2 resets combo and records bar mistake.
        bool wrongHit = grader.ProcessNoteOn(
            song, hands, PracticeHand.Both, 65, 2100.0, 0.0, 1.0,
            false, 0, 0, 2, ref searchIdx, out int idxWrong, out _);

        Assert.False(wrongHit);
        Assert.Equal(-1, idxWrong);
        Assert.Equal(1, grader.WrongNoteCount);
        Assert.Equal(0, grader.Combo);
        Assert.Equal(1, grader.MaxCombo);

        // Expire note 0 in bar 1 as Miss
        bool expired = grader.TryExpireNextMissedNote(
            song, hands, PracticeHand.Both, 2500.0, 0.0, 1.0,
            false, 0, 0, ref searchIdx, out int expIdx, out int expPitch);
        Assert.True(expired);
        Assert.Equal(0, expIdx);
        Assert.Equal(60, expPitch);

        PracticeRunResult result = grader.BuildResult(song, PracticeMode.PlayAlong, PracticeHand.Both, SectionLoop.Disabled, 100, DateTime.UtcNow);
        IReadOnlyList<BarMistake> topMistakes = result.GetTopMistakeBars();
        Assert.Equal(2, topMistakes.Count);
        Assert.Equal(new BarMistake(1, 1), topMistakes[0]);
        Assert.Equal(new BarMistake(2, 1), topMistakes[1]);
    }

    [Fact]
    public void TryExpireNextMissedNote_RespectsLatencyOffsetBeforeExpiring()
    {
        SongModel song = CreateTestSong([60]);
        HandAssignment[] hands = [HandAssignment.Right];
        var grader = new NoteGrader(new GradingWindows(50, 100, 150, LatencyOffsetMs: 60.0));
        grader.Reset(1, 1);
        int searchIdx = 0;

        // At nowRealMs = 200ms with LatencyOffsetMs = +60ms: (200 - 60) - 0 = 140 <= 150 -> NOT expired yet!
        Assert.False(grader.TryExpireNextMissedNote(
            song, hands, PracticeHand.Both, 200.0, 0.0, 1.0,
            false, 0, 0, ref searchIdx, out _, out _));

        // At nowRealMs = 211ms: (211 - 60) - 0 = 151 > 150 -> expires as Miss!
        Assert.True(grader.TryExpireNextMissedNote(
            song, hands, PracticeHand.Both, 211.0, 0.0, 1.0,
            false, 0, 0, ref searchIdx, out int expIdx, out _));
        Assert.Equal(0, expIdx);
    }

    [Fact]
    public void ComputeAccuracyPercent_ZeroTargetNotesIsZeroAndWrongNotesPenalizeKeyMashing()
    {
        double zeroTarget = NoteGrader.ComputeAccuracyPercent(0, 0, 0, 0, wrongNoteCount: 10);
        Assert.Equal(0.0, zeroTarget);
        Assert.False(double.IsNaN(zeroTarget));
        Assert.False(double.IsInfinity(zeroTarget));

        double clean = NoteGrader.ComputeAccuracyPercent(10, 0, 0, 0, wrongNoteCount: 0);
        Assert.Equal(100.0, clean);

        double mashed = NoteGrader.ComputeAccuracyPercent(10, 0, 0, 0, wrongNoteCount: 10);
        Assert.Equal(50.0, mashed);
    }

    [Fact]
    public void Reset_ClearsPreviousGradesWrongNotesAndBarMistakes()
    {
        SongModel song = CreateTestSong([60, 62]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        var grader = new NoteGrader();
        grader.Reset(song.Notes.Count, song.Bars.Count);
        int searchIdx = 0;

        Assert.True(grader.ProcessNoteOn(
            song, hands, PracticeHand.Both, 60, 0.0, 0.0, 1.0,
            false, 0, 0, 1, ref searchIdx, out _, out _));
        grader.RecordWrongNote(1);

        Assert.Equal(1, grader.PerfectCount);
        Assert.Equal(1, grader.WrongNoteCount);
        Assert.Equal(1, grader.MaxCombo);

        grader.Reset(song.Notes.Count, song.Bars.Count);
        Assert.Equal(0, grader.PerfectCount);
        Assert.Equal(0, grader.WrongNoteCount);
        Assert.Equal(0, grader.Combo);
        Assert.Equal(0, grader.MaxCombo);
        Assert.Equal(NoteGrade.Pending, grader.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, grader.NoteGrades[1]);
    }

    [Fact]
    public void ProcessNoteOn_EarliestPendingWithinOkMsWins_WithoutRepeatedNoteStealing()
    {
        // Beat 1 C4 at 0ms, Beat 2 C4 at 100ms (both within OkMs=150ms when input arrives at 60ms).
        SongModel song = new(
            Id: "no-steal",
            Title: "No Stealing",
            FilePath: "no-steal.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 60, 60, 60, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 80, 0, 96, 0.0, 100.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 96, 96, 100.0, 100.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        var grader = new NoteGrader();
        grader.Reset(2, 1);
        int searchIdx = 0;

        // Input at 60ms is 60ms late for note 0 (Good) and 40ms early for note 1 -> MUST match earliest pending note 0!
        Assert.True(grader.ProcessNoteOn(song, hands, PracticeHand.Both, 60, 60.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out int idx0, out NoteGrade g0));
        Assert.Equal(0, idx0);
        Assert.Equal(NoteGrade.Good, g0);

        // Second press at 110ms matches note 1 cleanly as Perfect.
        Assert.True(grader.ProcessNoteOn(song, hands, PracticeHand.Both, 60, 110.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out int idx1, out NoteGrade g1));
        Assert.Equal(1, idx1);
        Assert.Equal(NoteGrade.Perfect, g1);
        Assert.Equal(0, grader.MissCount);
        Assert.Equal(0, grader.WrongNoteCount);
    }

    [Fact]
    public void ProcessNoteOn_SlightlyLatePressForSamePitch_DoesNotDoublePenalizeMissAndWrongNote()
    {
        SongModel song = CreateTestSong([60, 64]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        var grader = new NoteGrader();
        grader.Reset(2, 1);
        int searchIdx = 0;

        // Note 0 (60 @ 0ms) expires at 160ms (> OkMs=150ms) -> MissCount=1, BarMistake[1]=1.
        Assert.True(grader.TryExpireNextMissedNote(song, hands, PracticeHand.Both, 160.0, 0.0, 1.0, false, 0, 0, ref searchIdx, out int expIdx, out _));
        Assert.Equal(0, expIdx);

        // Slightly late NoteOn(60) at 165ms is absorbed once by the missed note -> NO extra WrongNoteCount or BarMistake.
        Assert.False(grader.ProcessNoteOn(song, hands, PracticeHand.Both, 60, 165.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _));
        Assert.Equal(1, grader.MissCount);
        Assert.Equal(0, grader.WrongNoteCount);

        // A second mashing press of 60 at 175ms for the same missed note IS penalized as a wrong note.
        Assert.False(grader.ProcessNoteOn(song, hands, PracticeHand.Both, 60, 175.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _));
        Assert.Equal(1, grader.WrongNoteCount);

        PracticeRunResult result = grader.BuildResult(song, PracticeMode.PlayAlong, PracticeHand.Both, SectionLoop.Disabled, 100, DateTime.UtcNow);
        Assert.Equal(2, result.BarMistakeCounts[1]);
    }

    [Fact]
    public void ProcessNoteOn_PlayAlongCoOnsetUnisonAcrossHands_SatisfiesBothWithoutPhantomMiss()
    {
        // Invariant: When two active-hand notes share the same MIDI pitch within PlayAlongUnisonToleranceMs (20ms),
        // a single matching NoteOn grades the primary note and absorbs/grades the co-onset unison duplicate with
        // the same NoteGrade (incrementing hit counts for both notes while advancing Combo once per physical press).
        SongModel song = new(
            Id: "unison-test",
            Title: "Unison Test",
            FilePath: "unison.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 60, 60, 60, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 60, 80, 10, 480, 10.0, 500.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Left];
        var grader = new NoteGrader();
        grader.Reset(2, 1);
        int searchIdx = 0;

        Assert.True(grader.ProcessNoteOn(song, hands, PracticeHand.Both, 60, 5.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out int matchedIdx, out NoteGrade grade));
        Assert.Equal(0, matchedIdx);
        Assert.Equal(NoteGrade.Perfect, grade);
        Assert.Equal(NoteGrade.Perfect, grader.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, grader.NoteGrades[1]);
        Assert.Equal(2, grader.PerfectCount);
        Assert.Equal(0, grader.MissCount);
        Assert.Equal(1, grader.Combo);
        Assert.Equal(100.0, grader.AccuracyPercent, precision: 2);
        Assert.False(grader.TryExpireNextMissedNote(song, hands, PracticeHand.Both, 1000.0, 0.0, 1.0, false, 0, 0, ref searchIdx, out _, out _));
    }

    private static SongModel CreateTestSong(int[] pitches)
    {
        var notes = new List<SongNote>(pitches.Length);
        for (int i = 0; i < pitches.Length; i++)
        {
            long tick = i * 960L;
            notes.Add(new SongNote(i, 0, 0, pitches[i], 80, tick, 480, i * 1000.0, 500.0, HandAssignment.Right));
        }

        return new SongModel(
            Id: "grader-test",
            Title: "Grader Test",
            FilePath: "grader.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: pitches.Length * 1000.0,
            TotalTicks: pitches.Length * 960L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", pitches.Length, 0, 60, 60, 62, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
    }
}
