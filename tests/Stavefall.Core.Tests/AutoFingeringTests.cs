using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class AutoFingeringTests
{
    [Fact]
    public void PianoPlayerKeyboard_KeyPositions_AreStrictlyMonotonicAcrossAllMidiNotesAndMatchUpstreamC4()
    {
        double prev = double.NegativeInfinity;
        for (int midi = 0; midi <= 127; midi++)
        {
            double pos = PianoPlayerKeyboard.GetKeyPositionCm(midi);
            Assert.True(pos > prev, $"Expected MIDI {midi} ({pos}) > MIDI {midi - 1} ({prev}).");
            prev = pos;
        }

        // Exact upstream models.py keypos(C4): 16.5 * 4 + 0.5 * (16.5 / 7.0)
        double expectedC4 = (16.5 * 4.0) + (0.5 * (16.5 / 7.0));
        Assert.Equal(expectedC4, PianoPlayerKeyboard.GetKeyPositionCm(60), precision: 10);

        // Octave boundary B3 (59) -> C4 (60) must advance by exactly 1 white key width.
        Assert.Equal(
            PianoPlayerKeyboard.WhiteKeyWidthCm,
            PianoPlayerKeyboard.GetKeyPositionCm(60) - PianoPlayerKeyboard.GetKeyPositionCm(59),
            precision: 10);

        // Exact chromatic black-key pattern.
        bool[] expectedBlack = [false, true, false, true, false, false, true, false, true, false, true, false];
        for (int pc = 0; pc < 12; pc++)
        {
            Assert.Equal(expectedBlack[pc], PianoPlayerKeyboard.IsBlackKey(60 + pc));
        }
    }

    [Fact]
    public void HandSizeMetadata_MatchesUpstreamSizeFactorsAndMonotonicSpans()
    {
        (HandSize Size, double ExpectedFactor)[] expected =
        [
            (HandSize.XXS, 0.33),
            (HandSize.XS, 0.46),
            (HandSize.S, 0.64),
            (HandSize.M, 0.82),
            (HandSize.L, 1.0),
            (HandSize.XL, 1.1),
            (HandSize.XXL, 1.2)
        ];

        Assert.Equal(expected.Length, HandSizeMetadata.AllSizes.Count);
        double prevSpan = 0.0;
        for (int i = 0; i < expected.Length; i++)
        {
            (HandSize size, double factor) = expected[i];
            Assert.Equal(size, HandSizeMetadata.AllSizes[i]);
            Assert.Equal(factor, HandSizeMetadata.GetSizeFactor(size), precision: 10);
            double maxSpan = HandSizeMetadata.GetMaxSpanCm(size);
            double relaxedSpan = HandSizeMetadata.GetRelaxedSpanCm(size);
            Assert.Equal(21.0 * factor, maxSpan, precision: 10);
            Assert.Equal(12.6 * factor, relaxedSpan, precision: 10);
            Assert.True(maxSpan > prevSpan);
            prevSpan = maxSpan;
        }
    }

    [Fact]
    public void AutoFingeringOptions_Normalize_ClampsAndSanitizesAllFields()
    {
        var raw = new AutoFingeringOptions
        {
            HandSize = (HandSize)99,
            Depth = 3,
            HandScope = (AutoFingeringHandScope)99,
            ExistingPolicy = (ExistingFingeringPolicy)99,
            StartBar = 8,
            EndBar = 3,
            ChordNoteStaggerBeats = double.NaN
        };

        AutoFingeringOptions normalized = raw.Normalize();

        Assert.Equal(HandSize.M, normalized.HandSize);
        Assert.Equal(AutoFingeringOptions.MinManualDepth, normalized.Depth);
        Assert.Equal(AutoFingeringHandScope.BothHands, normalized.HandScope);
        Assert.Equal(ExistingFingeringPolicy.KeepAsAnchors, normalized.ExistingPolicy);
        Assert.Equal(3, normalized.StartBar);
        Assert.Equal(8, normalized.EndBar);
        Assert.Equal(AutoFingeringOptions.DefaultChordNoteStaggerBeats, normalized.ChordNoteStaggerBeats);

        Assert.Equal(0, (new AutoFingeringOptions { Depth = -5 }).Normalize().Depth);
        Assert.Equal(9, (new AutoFingeringOptions { Depth = 15 }).Normalize().Depth);
        Assert.Equal(0.0, (new AutoFingeringOptions { ChordNoteStaggerBeats = -1.0 }).Normalize().ChordNoteStaggerBeats);
    }

    // Golden reference arrays below were generated directly from upstream marcomusy/pianoplayer v3.0.2 (pianoplayer/hand.py).
    [Theory]
    [InlineData(HandSize.M, new byte[] { 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 4, 5, 5 })]
    [InlineData(HandSize.XXS, new byte[] { 1, 3, 1, 3, 1, 3, 1, 2, 3, 1, 3, 1, 3, 5, 5 })]
    [InlineData(HandSize.S, new byte[] { 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 4, 5, 5 })]
    [InlineData(HandSize.L, new byte[] { 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 4, 5, 5 })]
    [InlineData(HandSize.XXL, new byte[] { 1, 2, 3, 1, 2, 3, 1, 2, 3, 1, 2, 3, 4, 5, 5 })]
    public void GoldenParity_CMajorTwoOctaveScaleRightHand_MatchesUpstreamPythonExactly(HandSize handSize, byte[] expected)
    {
        int[] pitches = [60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79, 81, 83, 84];
        SongModel song = BuildScaleSong(pitches, HandAssignment.Right, stepTicks: 240);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions { HandSize = handSize, Depth = 0 });

        Assert.Equal(expected, ExtractFingeringArray(result, pitches.Length));
        Assert.Equal(pitches.Length, result.RightHandCount);
        Assert.Equal(0, result.LeftHandCount);
    }

    [Fact]
    public void GoldenParity_CMajorScaleLeftHandAnchorPostureMemoryFSharpMajorAndArpeggio_MatchUpstreamPythonExactly()
    {
        // C major 2-octave LH (M, auto)
        int[] cMajLh = [48, 50, 52, 53, 55, 57, 59, 60, 62, 64, 65, 67, 69, 71, 72];
        byte[] expectedCMajLh = [5, 4, 3, 2, 1, 3, 2, 1, 3, 2, 1, 3, 2, 1, 1];
        AutoFingeringResult lhRes = PianoPlayerAutoFingerer.Generate(BuildScaleSong(cMajLh, HandAssignment.Left, stepTicks: 240));
        Assert.Equal(expectedCMajLh, ExtractFingeringArray(lhRes, cMajLh.Length));

        // C major RH with anchor at index 3 = finger 4
        int[] cMajRh = [60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79, 81, 83, 84];
        byte[] expectedAnchored = [1, 2, 3, 4, 1, 2, 3, 4, 5, 1, 2, 3, 4, 5, 5];
        SongModel anchoredSong = BuildScaleSong(cMajRh, HandAssignment.Right, stepTicks: 240) with
        {
            NoteFingerings = new Dictionary<int, byte> { [3] = 4 }
        };
        AutoFingeringResult anchorRes = PianoPlayerAutoFingerer.Generate(
            anchoredSong,
            new AutoFingeringOptions { ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors });
        Assert.Equal(expectedAnchored, ExtractFingeringArray(anchorRes, cMajRh.Length));
        Assert.Equal(1, anchorRes.AnchoredNoteCount);

        // C major RH with PreservePostureMemory = true
        byte[] expectedMemory = [1, 2, 3, 4, 5, 1, 2, 3, 4, 1, 2, 3, 4, 5, 5];
        AutoFingeringResult memRes = PianoPlayerAutoFingerer.Generate(
            BuildScaleSong(cMajRh, HandAssignment.Right, stepTicks: 240),
            new AutoFingeringOptions { PreservePostureMemory = true });
        Assert.Equal(expectedMemory, ExtractFingeringArray(memRes, cMajRh.Length));

        // F# major scale up & down (black-key bias validation) RH & LH
        int[] fsMajRh = [66, 68, 70, 71, 73, 75, 77, 78, 77, 75, 73, 71, 70, 68, 66];
        byte[] expectedFsRh = [1, 2, 3, 1, 2, 3, 4, 5, 4, 3, 2, 1, 3, 2, 2];
        byte[] expectedFsLh = [4, 3, 2, 1, 3, 2, 1, 2, 1, 2, 3, 1, 2, 3, 3];
        Assert.Equal(expectedFsRh, ExtractFingeringArray(PianoPlayerAutoFingerer.Generate(BuildScaleSong(fsMajRh, HandAssignment.Right, stepTicks: 240)), fsMajRh.Length));
        Assert.Equal(expectedFsLh, ExtractFingeringArray(PianoPlayerAutoFingerer.Generate(BuildScaleSong(fsMajRh.Select(static p => p - 12).ToArray(), HandAssignment.Left, stepTicks: 240)), fsMajRh.Length));

        // C major 2-octave arpeggio RH
        int[] arpeggio = [60, 64, 67, 72, 76, 79, 84, 79, 76, 72, 67, 64, 60];
        byte[] expectedArp = [1, 2, 1, 3, 1, 2, 5, 2, 1, 3, 2, 1, 1];
        Assert.Equal(expectedArp, ExtractFingeringArray(PianoPlayerAutoFingerer.Generate(BuildScaleSong(arpeggio, HandAssignment.Right, stepTicks: 240)), arpeggio.Length));
    }

    [Fact]
    public void GoldenParity_BachInvention4OpeningRightHand_MatchesUpstreamPythonExactly()
    {
        // BWV 775 bars 1-2 RH (3/8 time, 16th notes = 0.25 quarter-note beats = 120 ticks at PPQN 480).
        int[] pitches = [62, 64, 65, 67, 69, 70, 61, 70, 69, 67, 65, 64];
        byte[] expected = [2, 1, 2, 3, 4, 5, 1, 5, 4, 3, 2, 2];
        SongModel song = BuildScaleSong(pitches, HandAssignment.Right, stepTicks: 120, barLengthTicks: 720, numerator: 3, denominator: 8);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(song);

        Assert.Equal(expected, ExtractFingeringArray(result, pitches.Length));
    }

    [Fact]
    public void GoldenParity_ChordProgressionWithUpstreamQuirkFlag_MatchesUpstreamPythonExactly()
    {
        int[][] chordsRh = [[60, 64, 67], [60, 65, 69], [59, 62, 65, 67], [60, 64, 67, 72]];
        byte[] expectedRh = [1, 3, 5, 2, 3, 4, 1, 2, 4, 5, 1, 3, 5, 4];
        byte[] expectedLh = [5, 3, 1, 5, 2, 1, 5, 3, 2, 1, 5, 3, 1, 2];

        SongModel rhSong = BuildChordProgressionSong(chordsRh, HandAssignment.Right);
        SongModel lhSong = BuildChordProgressionSong(chordsRh.Select(static c => c.Select(static p => p - 12).ToArray()).ToArray(), HandAssignment.Left);

        var opts = new AutoFingeringOptions { UseUpstreamChordStretchQuirk = true };

        AutoFingeringResult rhRes = PianoPlayerAutoFingerer.Generate(rhSong, opts);
        AutoFingeringResult lhRes = PianoPlayerAutoFingerer.Generate(lhSong, opts);

        Assert.Equal(expectedRh, ExtractFingeringArray(rhRes, rhSong.Notes.Count));
        Assert.Equal(expectedLh, ExtractFingeringArray(lhRes, lhSong.Notes.Count));
    }

    [Theory]
    [InlineData(5, new byte[] { 1, 2, 1, 2, 1, 2 })]
    [InlineData(6, new byte[] { 2, 1, 2, 1, 2, 1 })]
    [InlineData(7, null)]
    [InlineData(8, null)]
    [InlineData(9, null)]
    public void ManualDepths5Through9_ProduceValidFingeringsForEveryNoteWithoutTailZeroOrMidPhraseRepeat(int depth, byte[]? upstreamPrefix)
    {
        int[] pitches = [60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79, 81, 83, 84];
        SongModel song = BuildScaleSong(pitches, HandAssignment.Right, stepTicks: 240);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(song, new AutoFingeringOptions { Depth = depth });

        Assert.Equal(depth, result.Depth);
        Assert.Equal(pitches.Length, result.Fingerings.Count);
        byte[] actual = ExtractFingeringArray(result, pitches.Length);
        Assert.All(actual, static f => Assert.InRange(f, (byte)1, (byte)5));

        if (upstreamPrefix is not null)
        {
            Assert.Equal(upstreamPrefix, actual[..upstreamPrefix.Length]);
        }

        // Manual depths 5..8 must never force a mid-phrase same-finger repeat across distinct consecutive pitches.
        if (depth < 9)
        {
            for (int i = 1; i < actual.Length; i++)
            {
                Assert.NotEqual(actual[i - 1], actual[i]);
            }
        }
    }

    [Fact]
    public void ChordStretchScalingFix_DefaultRejectsWideChordForSmallHandThatLargeHandAllows()
    {
        // Interval C4 (60) -> G4 (67) = 4 * WhiteKeyWidthCm = 9.4286 cm.
        // For finger pair (2, 3), threshold = 6.0 cm:
        //   Fixed (0.8 / hf): XXS (0.33) -> 9.43 * 0.8 / 0.33 = 22.86 > 6 (SKIP); XXL (1.2) -> 9.43 * 0.8 / 1.2 = 6.29 > 6.
        //   For finger pair (1, 2), threshold = 12.0 cm:
        //   Fixed (0.8 / hf): XXS (0.33) -> 22.86 > 12 (SKIP); XXL (1.2) -> 6.29 <= 12 (ALLOW).
        var na = new PianoPlayerHandOptimizer.WorkingNote
        {
            MidiPitch = 60,
            X = PianoPlayerKeyboard.GetKeyPositionCm(60),
            IsChord = true,
            ChordId = 1
        };
        var nb = new PianoPlayerHandOptimizer.WorkingNote
        {
            MidiPitch = 67,
            X = PianoPlayerKeyboard.GetKeyPositionCm(67),
            IsChord = true,
            ChordId = 1
        };

        double xxsHf = HandSizeMetadata.GetSizeFactor(HandSize.XXS);
        double xxlHf = HandSizeMetadata.GetSizeFactor(HandSize.XXL);

        Assert.True(PianoPlayerHandOptimizer.ShouldSkip(1, 2, in na, in nb, xxsHf, isLeft: false, useUpstreamChordStretchQuirk: false));
        Assert.False(PianoPlayerHandOptimizer.ShouldSkip(1, 2, in na, in nb, xxlHf, isLeft: false, useUpstreamChordStretchQuirk: false));

        // Upstream quirk is inverted (smaller hand allowed, larger hand rejected):
        Assert.False(PianoPlayerHandOptimizer.ShouldSkip(1, 2, in na, in nb, xxsHf, isLeft: false, useUpstreamChordStretchQuirk: true));
        Assert.True(PianoPlayerHandOptimizer.ShouldSkip(1, 2, in na, in nb, xxlHf, isLeft: false, useUpstreamChordStretchQuirk: true));
    }

    [Theory]
    [InlineData(new int[] { 60, 64 })]
    [InlineData(new int[] { 60, 64, 67 })]
    [InlineData(new int[] { 60, 64, 67, 71 })]
    [InlineData(new int[] { 60, 62, 64, 67, 72 })]
    public void ChordsOf2To5Notes_AssignDistinctPitchMonotonicFingersWithoutDropping4Or5NoteChords(int[] chordPitches)
    {
        // Deliberately supply pitches in descending order to verify ascending pitch sort inside chord groups.
        int[] reversed = chordPitches.Reverse().ToArray();
        SongModel rhSong = BuildChordProgressionSong([reversed], HandAssignment.Right);
        SongModel lhSong = BuildChordProgressionSong([reversed.Select(static p => p - 12).ToArray()], HandAssignment.Left);

        AutoFingeringResult rhRes = PianoPlayerAutoFingerer.Generate(rhSong);
        AutoFingeringResult lhRes = PianoPlayerAutoFingerer.Generate(lhSong);

        Assert.Equal(chordPitches.Length, rhRes.Fingerings.Count);
        Assert.Equal(chordPitches.Length, lhRes.Fingerings.Count);

        byte[] rhSortedByPitch = rhSong.Notes.OrderBy(static n => n.NoteNumber).Select(n => rhRes.Fingerings[n.Index]).ToArray();
        byte[] lhSortedByPitch = lhSong.Notes.OrderBy(static n => n.NoteNumber).Select(n => lhRes.Fingerings[n.Index]).ToArray();

        Assert.Equal(chordPitches.Length, rhSortedByPitch.Distinct().Count());
        Assert.Equal(chordPitches.Length, lhSortedByPitch.Distinct().Count());
        for (int i = 1; i < chordPitches.Length; i++)
        {
            Assert.True(rhSortedByPitch[i] > rhSortedByPitch[i - 1], $"RH chord fingers must ascend with pitch: [{string.Join(',', rhSortedByPitch)}]");
            Assert.True(lhSortedByPitch[i] < lhSortedByPitch[i - 1], $"LH chord fingers must descend with pitch: [{string.Join(',', lhSortedByPitch)}]");
        }
    }

    [Fact]
    public void SixNoteChordAndDuplicateUnisons_DegradeGracefullyWithValidFingers()
    {
        // 6 distinct pitches + a duplicate unison C4 at identical tick.
        int[] notesPitches = [60, 60, 62, 64, 65, 67, 69];
        var notes = new SongNote[notesPitches.Length];
        for (int i = 0; i < notesPitches.Length; i++)
        {
            notes[i] = new SongNote(i, 0, 0, notesPitches[i], 80, 0, i == 0 ? 240 : 480, 0.0, 500.0, HandAssignment.Right);
        }
        var song = new SongModel(
            "six-chord",
            "Six Chord",
            "six.mid",
            1,
            480,
            1000.0,
            1920,
            0,
            [new SongTrack(0, "RH", notes.Length, 0, 64, 60, 69, HandAssignment.Right)],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(song);

        Assert.Equal(notes.Length, result.Fingerings.Count);
        Assert.All(result.Fingerings.Values, static f => Assert.InRange(f, (byte)1, (byte)5));
        // Duplicate unison C4 notes must share the same finger.
        Assert.Equal(result.Fingerings[0], result.Fingerings[1]);
    }

    [Fact]
    public void HandScopesPoliciesAndBarRange_RespectTargetingAndPreserveOutOfScopeFingerings()
    {
        // 3 bars of 4/4 (1920 ticks each): 2 RH notes + 2 LH notes per bar = 12 notes total.
        var notes = new List<SongNote>();
        int idx = 0;
        for (int bar = 0; bar < 3; bar++)
        {
            long barStart = bar * 1920L;
            notes.Add(new SongNote(idx++, 0, 0, 60 + (bar * 2), 80, barStart, 960, bar * 2000.0, 1000.0, HandAssignment.Right));
            notes.Add(new SongNote(idx++, 1, 1, 48 + (bar * 2), 80, barStart, 960, bar * 2000.0, 1000.0, HandAssignment.Left));
            notes.Add(new SongNote(idx++, 0, 0, 62 + (bar * 2), 80, barStart + 960, 960, bar * 2000.0 + 1000.0, 1000.0, HandAssignment.Right));
            notes.Add(new SongNote(idx++, 1, 1, 50 + (bar * 2), 80, barStart + 960, 960, bar * 2000.0 + 1000.0, 1000.0, HandAssignment.Left));
        }

        // Seed existing fingerings on bar 1 RH note 0 (=5), bar 2 RH note 4 (=5), and bar 1 LH note 1 (=1).
        var initialFingerings = new Dictionary<int, byte>
        {
            [0] = 5,
            [1] = 1,
            [4] = 5
        };

        var song = new SongModel(
            "range-test",
            "Range Test",
            "range.mid",
            1,
            480,
            6000.0,
            5760,
            0,
            [
                new SongTrack(0, "RH", 6, 0, 63, 60, 66, HandAssignment.Right),
                new SongTrack(1, "LH", 6, 0, 51, 48, 54, HandAssignment.Left)
            ],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, 3840, 1920, 4000.0, 6000.0, 4, 4)
            ])
        {
            NoteFingerings = initialFingerings
        };

        // 1. RightOnly + Bar 2 only + KeepAsAnchors:
        //    - Bar 1 RH [0]=5 and LH [1]=1 preserved (out of scope)
        //    - Bar 2 RH [4]=5 anchored, [6] generated
        //    - Bar 2 LH [5],[7] untouched (not in output)
        AutoFingeringResult rightBar2Keep = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions
            {
                HandScope = AutoFingeringHandScope.RightOnly,
                ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
                StartBar = 2,
                EndBar = 2
            });

        Assert.Equal(2, rightBar2Keep.RightHandCount);
        Assert.Equal(0, rightBar2Keep.LeftHandCount);
        Assert.Equal(2, rightBar2Keep.AnnotatedNoteCount);
        Assert.Equal(1, rightBar2Keep.AnchoredNoteCount);
        Assert.Equal((byte)5, rightBar2Keep.Fingerings[0]);
        Assert.Equal((byte)1, rightBar2Keep.Fingerings[1]);
        Assert.Equal((byte)5, rightBar2Keep.Fingerings[4]);
        Assert.True(rightBar2Keep.Fingerings.ContainsKey(6));
        Assert.False(rightBar2Keep.Fingerings.ContainsKey(5));
        Assert.False(rightBar2Keep.Fingerings.ContainsKey(8));

        // 2. RightOnly + Bar 2 only + ReplaceAll:
        //    - Out-of-range [0]=5 and non-targeted hand [1]=1 preserved
        //    - Bar 2 RH [4] recomputed fresh (AnchoredNoteCount == 0)
        AutoFingeringResult rightBar2Replace = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions
            {
                HandScope = AutoFingeringHandScope.RightOnly,
                ExistingPolicy = ExistingFingeringPolicy.ReplaceAll,
                StartBar = 2,
                EndBar = 2
            });

        Assert.Equal(0, rightBar2Replace.AnchoredNoteCount);
        Assert.Equal((byte)5, rightBar2Replace.Fingerings[0]);
        Assert.Equal((byte)1, rightBar2Replace.Fingerings[1]);
        Assert.InRange(rightBar2Replace.Fingerings[4], (byte)1, (byte)5);
        Assert.InRange(rightBar2Replace.Fingerings[6], (byte)1, (byte)5);

        // 3. LeftOnly across whole song:
        AutoFingeringResult leftOnly = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions
            {
                HandScope = AutoFingeringHandScope.LeftOnly,
                ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors
            });

        Assert.Equal(0, leftOnly.RightHandCount);
        Assert.Equal(6, leftOnly.LeftHandCount);
        Assert.Equal((byte)5, leftOnly.Fingerings[0]); // RH preserved
        Assert.Equal((byte)1, leftOnly.Fingerings[1]); // LH anchored
        Assert.Equal(1, leftOnly.AnchoredNoteCount);
    }

    [Fact]
    public void Generate_ReportsMonotonicProgressAndRespectsCancellationToken()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;
        HandSplitResult split = HandSplitter.Split(song);

        var reports = new List<AutoFingeringProgress>();
        var progress = new SyncProgress(reports.Add);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(
            song,
            split.NoteHands,
            new AutoFingeringOptions { HandSize = HandSize.M, Depth = 5 },
            progress);

        Assert.NotEmpty(reports);
        int prevProcessed = 0;
        foreach (AutoFingeringProgress p in reports)
        {
            Assert.True(p.ProcessedNotes > prevProcessed);
            Assert.InRange(p.ProgressFraction, 0.0, 1.0);
            Assert.True(p.CurrentBarNumber >= 1);
            prevProcessed = p.ProcessedNotes;
        }
        Assert.Equal(reports[^1].TotalNotes, reports[^1].ProcessedNotes);
        Assert.Equal(1.0, reports[^1].ProgressFraction, precision: 6);
        Assert.Equal(result.AnnotatedNoteCount, reports[^1].TotalNotes);
        Assert.Equal(result.AnnotatedNoteCount, reports.Count);

        // Pre-cancelled token throws OperationCanceledException immediately.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            PianoPlayerAutoFingerer.Generate(song, split.NoteHands, cancellationToken: preCancelled.Token));

        // Mid-run cancellation triggered from progress callback aborts cleanly.
        using var midRunCts = new CancellationTokenSource();
        var cancelProgress = new SyncProgress(p =>
        {
            if (p.ProcessedNotes >= 2)
            {
                midRunCts.Cancel();
            }
        });
        Assert.Throws<OperationCanceledException>(() =>
            PianoPlayerAutoFingerer.Generate(song, split.NoteHands, new AutoFingeringOptions { Depth = 5 }, cancelProgress, midRunCts.Token));
    }

    [Fact]
    public void Generate_HandlesEmptySingleNoteAndIgnoredNotesCleanly()
    {
        var emptySong = new SongModel("empty", "Empty", "empty.mid", 1, 480, 0.0, 0, 0, [], [], [], [], [], []);
        AutoFingeringResult emptyResult = PianoPlayerAutoFingerer.Generate(emptySong);
        Assert.Empty(emptyResult.Fingerings);
        Assert.Equal(0, emptyResult.AnnotatedNoteCount);

        var singleNoteSong = BuildScaleSong([60], HandAssignment.Right, stepTicks: 480);
        AutoFingeringResult singleResult = PianoPlayerAutoFingerer.Generate(singleNoteSong);
        Assert.Single(singleResult.Fingerings);
        Assert.InRange(singleResult.Fingerings[0], (byte)1, (byte)5);

        // Ignored notes produce no fingerings.
        AutoFingeringResult ignoredResult = PianoPlayerAutoFingerer.Generate(singleNoteSong, [HandAssignment.Ignored]);
        Assert.Empty(ignoredResult.Fingerings);
        Assert.Equal(0, ignoredResult.AnnotatedNoteCount);
    }

    [Fact]
    public void ExistingFingeringsOverride_SupportsMultiStepPartialRunsAndClearedMusicXmlWithoutResurrection()
    {
        // Two-hand, 2-bar song (4 notes per bar: 2 RH + 2 LH = 8 notes).
        var notes = new SongNote[]
        {
            new(0, 0, 0, 60, 80, 0, 960, 0.0, 1000.0, HandAssignment.Right),
            new(1, 1, 1, 48, 80, 0, 960, 0.0, 1000.0, HandAssignment.Left),
            new(2, 0, 0, 64, 80, 960, 960, 1000.0, 1000.0, HandAssignment.Right),
            new(3, 1, 1, 52, 80, 960, 960, 1000.0, 1000.0, HandAssignment.Left),
            new(4, 0, 0, 67, 80, 1920, 960, 2000.0, 1000.0, HandAssignment.Right),
            new(5, 1, 1, 55, 80, 1920, 960, 2000.0, 1000.0, HandAssignment.Left),
            new(6, 0, 0, 72, 80, 2880, 960, 3000.0, 1000.0, HandAssignment.Right),
            new(7, 1, 1, 60, 80, 2880, 960, 3000.0, 1000.0, HandAssignment.Left)
        };
        var midiSong = new SongModel(
            "multi-step",
            "Multi Step",
            "multi.mid",
            1,
            480,
            4000.0,
            3840,
            0,
            [
                new SongTrack(0, "RH", 4, 0, 65.75, 60, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 4, 0, 53.75, 48, 60, HandAssignment.Left)
            ],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);

        // 1. RightOnly then LeftOnly passing step1.Fingerings preserves RH fingerings.
        AutoFingeringResult step1 = PianoPlayerAutoFingerer.Generate(
            midiSong,
            new AutoFingeringOptions { HandScope = AutoFingeringHandScope.RightOnly });
        Assert.Equal(4, step1.Fingerings.Count);

        AutoFingeringResult step2 = PianoPlayerAutoFingerer.Generate(
            midiSong,
            new AutoFingeringOptions
            {
                HandScope = AutoFingeringHandScope.LeftOnly,
                ExistingFingerings = step1.Fingerings
            });
        Assert.Equal(8, step2.Fingerings.Count);
        foreach (KeyValuePair<int, byte> kvp in step1.Fingerings)
        {
            Assert.Equal(kvp.Value, step2.Fingerings[kvp.Key]);
        }

        // 2. Bar 1 then Bar 2 preserves Bar 1 generated fingerings.
        AutoFingeringResult bar1 = PianoPlayerAutoFingerer.Generate(
            midiSong,
            new AutoFingeringOptions { StartBar = 1, EndBar = 1 });
        AutoFingeringResult bar1And2 = PianoPlayerAutoFingerer.Generate(
            midiSong,
            new AutoFingeringOptions { StartBar = 2, EndBar = 2, ExistingFingerings = bar1.Fingerings });
        Assert.Equal(8, bar1And2.Fingerings.Count);
        foreach (KeyValuePair<int, byte> kvp in bar1.Fingerings)
        {
            Assert.Equal(kvp.Value, bar1And2.Fingerings[kvp.Key]);
        }

        // 3. Cleared MusicXML song (ExistingFingerings = empty dict) never resurrects cleared LH fingerings or old anchors.
        SongModel musicXmlSong = midiSong with
        {
            NoteFingerings = new Dictionary<int, byte> { [0] = 5, [1] = 1, [3] = 2 }
        };
        AutoFingeringResult afterClear = PianoPlayerAutoFingerer.Generate(
            musicXmlSong,
            new AutoFingeringOptions
            {
                HandScope = AutoFingeringHandScope.RightOnly,
                ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
                ExistingFingerings = new Dictionary<int, byte>(0)
            });

        Assert.Equal(4, afterClear.Fingerings.Count);
        Assert.Equal(0, afterClear.AnchoredNoteCount);
        Assert.False(afterClear.Fingerings.ContainsKey(1));
        Assert.False(afterClear.Fingerings.ContainsKey(3));
    }

    [Fact]
    public void LargeChordHeavyScoreAndNonContiguousChords_ScaleLinearlyAndPreserveConsistency()
    {
        // 3,000 4-note chords = 12,000 chord notes in one hand. With O(N*chordSize) consistency checks this runs rapidly.
        const int chordCount = 3000;
        int[][] chords = new int[chordCount][];
        int[] patternA = [60, 64, 67, 71];
        int[] patternB = [62, 65, 69, 72];
        for (int i = 0; i < chordCount; i++)
        {
            chords[i] = (i & 1) == 0 ? patternA : patternB;
        }
        SongModel song = BuildChordProgressionSong(chords, HandAssignment.Right);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(song, new AutoFingeringOptions { Depth = 5 });
        sw.Stop();

        Assert.Equal(chordCount * 4, result.Fingerings.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Expected linear-time chord optimization under 10s, took {sw.Elapsed.TotalSeconds:F2}s.");

        // Spot-check chord distinctness and ascending monotonicity across beginning, middle, and end.
        int[] sampleChords = [0, 1, chordCount / 2, chordCount - 1];
        foreach (int c in sampleChords)
        {
            int baseIdx = c * 4;
            byte f0 = result.Fingerings[baseIdx];
            byte f1 = result.Fingerings[baseIdx + 1];
            byte f2 = result.Fingerings[baseIdx + 2];
            byte f3 = result.Fingerings[baseIdx + 3];
            Assert.True(f0 < f1 && f1 < f2 && f2 < f3, $"Chord {c} must have strictly ascending fingers: [{f0},{f1},{f2},{f3}]");
        }

        // Verify non-contiguous ChordId input directly to PianoPlayerHandOptimizer still enforces distinct fingers.
        PianoPlayerNoteInput[] nonContiguous =
        [
            new(0, 60, PianoPlayerKeyboard.GetKeyPositionCm(60), false, 0.0, 1.0, 1, IsChord: true, ChordId: 1, ChordMemberIndex: 0, NotesInChord: 2, AnchoredFinger: 1),
            new(1, 64, PianoPlayerKeyboard.GetKeyPositionCm(64), false, 0.5, 0.5, 1, IsChord: false, ChordId: 0, ChordMemberIndex: 0, NotesInChord: 1, AnchoredFinger: 0),
            new(2, 67, PianoPlayerKeyboard.GetKeyPositionCm(67), false, 0.05, 1.0, 1, IsChord: true, ChordId: 1, ChordMemberIndex: 1, NotesInChord: 2, AnchoredFinger: 0)
        ];
        var optimizer = new PianoPlayerHandOptimizer(HandAssignment.Right, HandSize.M, depth: 5);
        PianoPlayerNoteOutput[] outputs = optimizer.Generate(nonContiguous);
        Assert.Equal((byte)1, outputs[0].Finger);
        Assert.InRange(outputs[2].Finger, (byte)2, (byte)5);
        Assert.NotEqual(outputs[0].Finger, outputs[2].Finger);
    }

    [Fact]
    public void Generate_ThrottlesProgressReportsOnLargeScoresWhilePreservingMonotonicEndpointsAndHandTransitions()
    {
        // 2,000-note two-hand song (1,000 RH + 1,000 LH).
        const int pairs = 1000;
        var notes = new SongNote[pairs * 2];
        for (int i = 0; i < pairs; i++)
        {
            long tick = i * 240L;
            notes[i * 2] = new SongNote(i * 2, 0, 0, 60 + (i % 8), 80, tick, 240, tick, 240, HandAssignment.Right);
            notes[(i * 2) + 1] = new SongNote((i * 2) + 1, 1, 1, 48 + (i % 8), 80, tick, 240, tick, 240, HandAssignment.Left);
        }

        long totalTicks = pairs * 240L;
        int barCount = (int)((totalTicks + 1919) / 1920);
        var bars = new BarMarker[barCount];
        for (int b = 0; b < barCount; b++)
        {
            bars[b] = new BarMarker(b + 1, b * 1920L, 1920L, b * 1920.0, (b + 1) * 1920.0, 4, 4);
        }

        var song = new SongModel(
            "large-progress",
            "Large Progress",
            "large.mid",
            1,
            480,
            totalTicks,
            totalTicks,
            0,
            [
                new SongTrack(0, "RH", pairs, 0, 64, 60, 67, HandAssignment.Right),
                new SongTrack(1, "LH", pairs, 0, 52, 48, 55, HandAssignment.Left)
            ],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            bars);

        var reports = new List<AutoFingeringProgress>();
        var progress = new SyncProgress(reports.Add);

        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions { Depth = 5 },
            progress);

        Assert.Equal(pairs * 2, result.AnnotatedNoteCount);
        Assert.InRange(reports.Count, 50, 220);
        Assert.Equal(1, reports[0].ProcessedNotes);
        Assert.Contains(reports, static p => p.CurrentHand == HandAssignment.Right);
        Assert.Contains(reports, static p => p.CurrentHand == HandAssignment.Left);
        Assert.Equal(pairs * 2, reports[^1].ProcessedNotes);
        Assert.Equal(1.0, reports[^1].ProgressFraction, precision: 6);

        int prev = 0;
        foreach (AutoFingeringProgress p in reports)
        {
            Assert.True(p.ProcessedNotes > prev);
            prev = p.ProcessedNotes;
        }
    }

    [Fact]
    public void AutoFingeringResult_PopulatesAppliedOptionsMetadata_AndCountsChangedNotesAccurately()
    {
        SongModel song = BuildScaleSong([60, 62, 64, 65, 67, 69, 71, 72], HandAssignment.Right, stepTicks: 480);
        AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(
            song,
            new AutoFingeringOptions
            {
                HandSize = HandSize.L,
                Depth = 7,
                HandScope = AutoFingeringHandScope.RightOnly,
                ExistingPolicy = ExistingFingeringPolicy.ReplaceAll,
                StartBar = 1,
                EndBar = 2
            });

        Assert.Equal(HandSize.L, result.HandSize);
        Assert.Equal(7, result.Depth);
        Assert.Equal(AutoFingeringHandScope.RightOnly, result.HandScope);
        Assert.Equal(ExistingFingeringPolicy.ReplaceAll, result.ExistingPolicy);
        Assert.Equal(1, result.StartBar);
        Assert.Equal(2, result.EndBar);

        var before = new Dictionary<int, byte> { [0] = 1, [1] = 2, [2] = 3, [3] = 4 };
        var same = new Dictionary<int, byte> { [0] = 1, [1] = 2, [2] = 3, [3] = 4 };
        var modified = new Dictionary<int, byte> { [0] = 1, [1] = 3, [2] = 3, [4] = 5 };

        Assert.Equal(0, AutoFingeringResult.CountChangedNotes(before, same));
        Assert.Equal(4, AutoFingeringResult.CountChangedNotes(null, before));
        Assert.Equal(4, AutoFingeringResult.CountChangedNotes(before, null));
        // Note 1 changed (2->3), Note 3 removed, Note 4 added => 3 changes.
        Assert.Equal(3, AutoFingeringResult.CountChangedNotes(before, modified));
    }

    private static byte[] ExtractFingeringArray(AutoFingeringResult result, int count)
    {
        var arr = new byte[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = result.Fingerings.TryGetValue(i, out byte f) ? f : (byte)0;
        }
        return arr;
    }

    private static SongModel BuildScaleSong(
        int[] pitches,
        HandAssignment hand,
        long stepTicks,
        long barLengthTicks = 1920,
        int numerator = 4,
        int denominator = 4)
    {
        var notes = new SongNote[pitches.Length];
        for (int i = 0; i < pitches.Length; i++)
        {
            long startTick = i * stepTicks;
            notes[i] = new SongNote(i, 0, 0, pitches[i], 80, startTick, stepTicks, startTick, stepTicks, hand);
        }

        long totalTicks = Math.Max(barLengthTicks, pitches.Length * stepTicks);
        int barCount = (int)((totalTicks + barLengthTicks - 1) / barLengthTicks);
        var bars = new BarMarker[barCount];
        for (int b = 0; b < barCount; b++)
        {
            long start = b * barLengthTicks;
            bars[b] = new BarMarker(b + 1, start, barLengthTicks, start, start + barLengthTicks, numerator, denominator);
        }

        return new SongModel(
            "scale",
            "Scale",
            "scale.mid",
            1,
            480,
            totalTicks,
            totalTicks,
            0,
            [new SongTrack(0, "Track 1", notes.Length, 0, pitches.Average(), pitches.Min(), pitches.Max(), hand)],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, numerator, denominator)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            bars);
    }

    private static SongModel BuildChordProgressionSong(int[][] chords, HandAssignment hand)
    {
        var notes = new List<SongNote>();
        int idx = 0;
        for (int c = 0; c < chords.Length; c++)
        {
            long startTick = c * 480L;
            foreach (int pitch in chords[c])
            {
                notes.Add(new SongNote(idx++, 0, 0, pitch, 80, startTick, 480, startTick, 480, hand));
            }
        }

        long totalTicks = Math.Max(1920L, chords.Length * 480L);
        return new SongModel(
            "chords",
            "Chords",
            "chords.mid",
            1,
            480,
            totalTicks,
            totalTicks,
            0,
            [new SongTrack(0, "Track 1", notes.Count, 0, 64, 48, 72, hand)],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, totalTicks, 0.0, totalTicks, 4, 4)]);
    }

    private sealed class SyncProgress(Action<AutoFingeringProgress> callback) : IProgress<AutoFingeringProgress>
    {
        public void Report(AutoFingeringProgress value) => callback(value);
    }
}
