using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.Core.Storage;
using Xunit;

namespace HandsFree.Core.Tests;

public class SheetMusicQuantizerTests
{
    [Theory]
    [InlineData(QuantizationGrid.Quarter, 4, NoteDurationKind.Quarter)]
    [InlineData(QuantizationGrid.Eighth, 8, NoteDurationKind.Eighth)]
    [InlineData(QuantizationGrid.Sixteenth, 16, NoteDurationKind.Sixteenth)]
    [InlineData(QuantizationGrid.ThirtySecond, 32, NoteDurationKind.ThirtySecond)]
    public void Quantize_SupportsAllFourGrids_WithExactSlotsAndDurationKinds(
        QuantizationGrid grid,
        int expectedSlotsPer44Bar,
        NoteDurationKind expectedSingleSlotKind)
    {
        int ppqn = 480;
        long ticksPerSlot = (ppqn * 4L) / (int)grid;
        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            notes: [new SongNote(0, 0, 0, 60, 100, 0, ticksPerSlot, 0.0, 100.0, HandAssignment.Right)]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);

        Assert.Equal(grid, score.Grid);
        QuantizedMeasure bar = Assert.Single(score.Measures);
        Assert.Equal(expectedSlotsPer44Bar, bar.SlotsPerMeasure);
        QuantizedChordEvent first = bar.TrebleEvents[0];
        Assert.False(first.IsRest);
        Assert.Equal(expectedSingleSlotKind, first.DurationKind);
        Assert.Equal(1, first.SlotLength);
    }

    [Theory]
    [InlineData("c_major_scale.mid")]
    [InlineData("simple_two_hands.mid")]
    [InlineData("tempo_and_meter_changes.mid")]
    public void Quantize_SampleMidiFiles_PreservesMeasuresSignaturesAndSongNoteIndices(string fileName)
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", fileName);
        SongImportResult importResult = new MidiFileImporter().Import(path);
        Assert.True(importResult.IsSuccess);
        SongModel song = importResult.Song!;

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        Assert.Equal(song.Bars.Count, score.Measures.Count);
        Assert.True(score.TotalNoteheadCount > 0);

        var seenNoteIndices = new HashSet<int>();
        foreach (QuantizedMeasure measure in score.Measures)
        {
            Assert.NotEmpty(measure.TrebleEvents);
            Assert.NotEmpty(measure.BassEvents);
            foreach (QuantizedChordEvent evt in measure.TrebleEvents.Concat(measure.BassEvents))
            {
                foreach (QuantizedNotehead head in evt.Noteheads)
                {
                    Assert.InRange(head.SongNoteIndex, 0, song.Notes.Count - 1);
                    seenNoteIndices.Add(head.SongNoteIndex);
                }
            }
        }

        int expectedNonIgnored = song.Notes.Count(n => n.DefaultHand != HandAssignment.Ignored);
        Assert.Equal(expectedNonIgnored, seenNoteIndices.Count);
    }

    [Fact]
    public void Quantize_TempoAndMeterChangesSample_PropagatesTimeAndKeySignatures()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        Assert.True(score.Measures.Count >= 3);
        Assert.Contains(score.Measures, m => m.Numerator == 4 && m.Denominator == 4);
        Assert.Contains(score.Measures, m => m.Numerator == 3 && m.Denominator == 4);
        Assert.Contains(score.Measures, m => m.Numerator == 6 && m.Denominator == 8);
    }

    [Fact]
    public void ComputeStaffStep_MatchesUnifiedTrebleAndBassConventions()
    {
        Assert.Equal(0, SheetMusicQuantizer.ComputeStaffStep(64, StaffKind.Treble, 0, out _, out _));   // E4
        Assert.Equal(-2, SheetMusicQuantizer.ComputeStaffStep(60, StaffKind.Treble, 0, out _, out _));  // C4
        Assert.Equal(8, SheetMusicQuantizer.ComputeStaffStep(77, StaffKind.Treble, 0, out _, out _));   // F5

        Assert.Equal(0, SheetMusicQuantizer.ComputeStaffStep(43, StaffKind.Bass, 0, out _, out _));     // G2
        Assert.Equal(8, SheetMusicQuantizer.ComputeStaffStep(57, StaffKind.Bass, 0, out _, out _));     // A3
        Assert.Equal(10, SheetMusicQuantizer.ComputeStaffStep(60, StaffKind.Bass, 0, out _, out _));    // C4
    }

    [Fact]
    public void Quantize_AssignsHandsToTrebleAndBass_AndSkipsIgnoredNotes()
    {
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            notes:
            [
                new SongNote(0, 0, 0, 64, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),   // E4 -> Treble 0
                new SongNote(1, 1, 1, 43, 100, 0, 480, 0.0, 500.0, HandAssignment.Left),    // G2 -> Bass 0
                new SongNote(2, 2, 2, 72, 100, 480, 480, 500.0, 500.0, HandAssignment.Right) // C5 -> ignored via override
            ]);

        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Left, HandAssignment.Ignored];
        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, hands.AsSpan(), QuantizationGrid.Sixteenth);

        QuantizedMeasure m = Assert.Single(score.Measures);
        Assert.Equal(2, score.TotalNoteheadCount);
        QuantizedNotehead trebleHead = Assert.Single(m.TrebleEvents[0].Noteheads);
        Assert.Equal(0, trebleHead.SongNoteIndex);
        Assert.Equal(0, trebleHead.StaffStep);

        QuantizedNotehead bassHead = Assert.Single(m.BassEvents[0].Noteheads);
        Assert.Equal(1, bassHead.SongNoteIndex);
        Assert.Equal(0, bassHead.StaffStep);
    }

    [Fact]
    public void Quantize_ChordsWithSeconds_SetNeedsSecondDisplacement_AndFlipStemDirection()
    {
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            notes:
            [
                // C4 + D4 chord (steps -2 and -1 => stem Up, D4 displaced)
                new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                // B4 + F5 chord on beat 2 (steps 4 + 8 => sum >= 8 => stem Down)
                new SongNote(2, 0, 0, 71, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 77, 100, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        QuantizedMeasure m = Assert.Single(score.Measures);

        QuantizedChordEvent chord1 = m.TrebleEvents[0];
        Assert.Equal(2, chord1.Noteheads.Count);
        Assert.False(chord1.Noteheads[0].NeedsSecondDisplacement);
        Assert.True(chord1.Noteheads[1].NeedsSecondDisplacement);
        Assert.Equal(StemDirection.Up, chord1.StemDirection);

        QuantizedChordEvent chord2 = m.TrebleEvents[1];
        Assert.Equal(StemDirection.Down, chord2.StemDirection);
    }

    [Fact]
    public void Quantize_KeySignatureAndMeasureLocalAccidentals_TrackAndResetAtBarlines()
    {
        // G major (+1 sharp on F):
        // Bar 1: F#4 (None), F4 (Natural), F4 (None), F#4 (Sharp)
        // Bar 2: F#4 (None - measure-local natural reset at barline!)
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 66, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),       // F#4
                new SongNote(1, 0, 0, 65, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),     // F4
                new SongNote(2, 0, 0, 65, 100, 960, 480, 1000.0, 500.0, HandAssignment.Right),    // F4 again
                new SongNote(3, 0, 0, 66, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right),   // F#4 restore
                new SongNote(4, 0, 0, 66, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right)    // Bar 2 F#4
            ],
            keySignatures: [new KeySignatureChange(0, 0.0, 1, false)]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        Assert.Equal(2, score.Measures.Count);
        Assert.True(score.Measures[0].ShowKeySignature);
        Assert.False(score.Measures[1].ShowKeySignature);

        QuantizedMeasure bar1 = score.Measures[0];
        Assert.Equal(AccidentalKind.None, bar1.TrebleEvents[0].Noteheads[0].Accidental);
        Assert.Equal(AccidentalKind.Natural, bar1.TrebleEvents[1].Noteheads[0].Accidental);
        Assert.Equal(AccidentalKind.None, bar1.TrebleEvents[2].Noteheads[0].Accidental);
        Assert.Equal(AccidentalKind.Sharp, bar1.TrebleEvents[3].Noteheads[0].Accidental);

        QuantizedMeasure bar2 = score.Measures[1];
        Assert.Equal(AccidentalKind.None, bar2.TrebleEvents[0].Noteheads[0].Accidental);
    }

    [Fact]
    public void Quantize_ExtremeKeys_SpellBSharpAndCFlatWithoutAccidental()
    {
        // +7 sharps (C# major) has B# (= MIDI 60); -7 flats (Cb major) has Cb (= MIDI 59)
        int stepBSharp = SheetMusicQuantizer.ComputeStaffStep(60, StaffKind.Treble, 7, out int letterB, out int altB);
        Assert.Equal(6, letterB); // B
        Assert.Equal(1, altB);    // #
        Assert.Equal(-3, stepBSharp); // B3 sits one step below C4 (-2)

        int stepCFlat = SheetMusicQuantizer.ComputeStaffStep(59, StaffKind.Treble, -7, out int letterC, out int altC);
        Assert.Equal(0, letterC); // C
        Assert.Equal(-1, altC);   // b
        Assert.Equal(-2, stepCFlat); // Cb4 sits on C4 ledger line (-2)
    }

    [Fact]
    public void Quantize_BeamingRestsAndPickupBar_GroupPerBeatAndEmitWholeMeasureRest()
    {
        // Bar 1: 1-beat pickup (4/4 meter marker with 480 length) containing two 8th notes -> 1 beam group
        // Bar 2: full 4/4 bar with four 8th notes across beats 1 and 2 on Treble, and 0 notes on Bass (whole-measure rest)
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars:
            [
                new BarMarker(1, 0, 480, 0.0, 500.0, 4, 4),
                new BarMarker(2, 480, 1920, 500.0, 2500.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 77, 100, 240, 240, 250.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 100, 480, 240, 500.0, 250.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 65, 100, 720, 240, 750.0, 250.0, HandAssignment.Right),
                new SongNote(4, 0, 0, 67, 100, 960, 240, 1000.0, 250.0, HandAssignment.Right),
                new SongNote(5, 0, 0, 69, 100, 1200, 240, 1250.0, 250.0, HandAssignment.Right)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        QuantizedMeasure bar1 = score.Measures[0];
        Assert.Equal(4, bar1.SlotsPerMeasure);
        Assert.Single(bar1.TrebleBeams);
        Assert.Equal(bar1.TrebleEvents[0].StemDirection, bar1.TrebleEvents[1].StemDirection);

        QuantizedMeasure bar2 = score.Measures[1];
        Assert.Equal(2, bar2.TrebleBeams.Count); // beat 1 beamed separately from beat 2
        Assert.True(bar2.BassEvents[0].IsWholeMeasureRest);
        Assert.Equal(NoteDurationKind.Whole, bar2.BassEvents[0].DurationKind);
        // Trailing half rest on beats 3-4 of bar 2
        Assert.Contains(bar2.TrebleEvents, e => e.IsRest && e.DurationKind == NoteDurationKind.Half);
    }

    [Fact]
    public void Quantize_BarlineCrossingNote_EmitsTiesPreservingSongNoteIndex()
    {
        // Half note starting on beat 4 of Bar 1 (tick 1440..2400) crosses into Bar 2 (beat 1)
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 64, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        QuantizedMeasure bar1 = score.Measures[0];
        QuantizedMeasure bar2 = score.Measures[1];

        QuantizedChordEvent bar1Last = bar1.TrebleEvents[^1];
        QuantizedChordEvent bar2First = bar2.TrebleEvents[0];

        Assert.False(bar1Last.IsRest);
        Assert.True(bar1Last.IsTiedToNext);
        Assert.False(bar2First.IsRest);
        Assert.True(bar2First.IsTiedFromPrevious);
        Assert.Equal(0, bar1Last.Noteheads[0].SongNoteIndex);
        Assert.Equal(0, bar2First.Noteheads[0].SongNoteIndex);
    }

    [Fact]
    public void Quantize_PartialBarlineCrossingChord_OnlyCarriesCrossingPitchToNextMeasure()
    {
        // Bar 1 beat 4 chord: C4 (dur=480, ends at barline 1920) + G4 (dur=960, crosses into Bar 2).
        var song = CreateSyntheticSong(
            ppqn: 480,
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 60, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right), // C4 ends at barline
                new SongNote(1, 0, 0, 67, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right) // G4 crosses barline
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        QuantizedMeasure bar1 = score.Measures[0];
        QuantizedMeasure bar2 = score.Measures[1];

        QuantizedChordEvent bar1Last = bar1.TrebleEvents[^1];
        QuantizedChordEvent bar2First = bar2.TrebleEvents[0];

        Assert.True(bar1Last.IsTiedToNext);
        Assert.Equal(2, bar1Last.Noteheads.Count);
        Assert.Contains(bar1Last.Noteheads, h => h.MidiNoteNumber == 60 && h.SongNoteIndex == 0);
        Assert.Contains(bar1Last.Noteheads, h => h.MidiNoteNumber == 67 && h.SongNoteIndex == 1);

        Assert.True(bar2First.IsTiedFromPrevious);
        QuantizedNotehead carried = Assert.Single(bar2First.Noteheads);
        Assert.Equal(67, carried.MidiNoteNumber);
        Assert.Equal(1, carried.SongNoteIndex);

        // When Bar 2 beat 1 also re-strikes C4 (index 2), C4 in Bar 2 has a distinct SongNoteIndex (not tied from index 0).
        var songWithRestrike = CreateSyntheticSong(
            ppqn: 480,
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 60, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 67, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 60, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
            ]);

        QuantizedScore scoreRestrike = SheetMusicQuantizer.Quantize(songWithRestrike, QuantizationGrid.Sixteenth);
        QuantizedChordEvent bar2Restrike = scoreRestrike.Measures[1].TrebleEvents[0];
        Assert.Equal(2, bar2Restrike.Noteheads.Count);
        Assert.Contains(bar2Restrike.Noteheads, h => h.MidiNoteNumber == 60 && h.SongNoteIndex == 2);
        Assert.Contains(bar2Restrike.Noteheads, h => h.MidiNoteNumber == 67 && h.SongNoteIndex == 1);
    }

    [Fact]
    public void Quantize_EmptySongAndZeroLengthStaccatoNote_HandleEdgeCasesGracefully()
    {
        var emptySong = CreateSyntheticSong(480, [], []);
        QuantizedScore emptyScore = SheetMusicQuantizer.Quantize(emptySong, QuantizationGrid.Sixteenth);
        Assert.Empty(emptyScore.Measures);
        Assert.Equal(-1, emptyScore.FindMeasureIndexAtSongMs(100.0));
        Assert.Equal(0.0, emptyScore.GetMeasureFractionAtSongMs(0, 100.0));

        // Song with empty Bars list + zero-length staccato note triggers fallback bar synthesis + 1-slot minimum
        var staccatoNoBars = CreateSyntheticSong(
            ppqn: 480,
            bars: [],
            notes: [new SongNote(0, 0, 0, 60, 100, 240, 0, 250.0, 0.0, HandAssignment.Right)]);
        QuantizedScore staccatoScore = SheetMusicQuantizer.Quantize(staccatoNoBars, QuantizationGrid.Sixteenth);
        QuantizedMeasure bar = Assert.Single(staccatoScore.Measures);
        QuantizedChordEvent noteEvt = bar.TrebleEvents.First(e => !e.IsRest);
        Assert.Equal(1, noteEvt.SlotLength);
        Assert.Equal(NoteDurationKind.Sixteenth, noteEvt.DurationKind);
    }

    [Fact]
    public void QuantizedScore_FindMeasureAndFraction_ResolveCorrectly()
    {
        var song = CreateSyntheticSong(
            480,
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            notes: []);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        Assert.Equal(0, score.FindMeasureIndexAtSongMs(-50.0));
        Assert.Equal(0, score.FindMeasureIndexAtSongMs(1000.0));
        Assert.Equal(1, score.FindMeasureIndexAtSongMs(2500.0));
        Assert.Equal(1, score.FindMeasureIndexAtSongMs(9000.0));

        Assert.Equal(0.5, score.GetMeasureFractionAtSongMs(0, 1000.0), 4);
        Assert.Equal(0.25, score.GetMeasureFractionAtSongMs(1, 2500.0), 4);
    }

    [Fact]
    public void PracticeEngine_HandAssignmentVersionAndWrongNoteMarkers_UpdateAndResetProperly()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var song = CreateSyntheticSong(
            480,
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            notes: [new SongNote(0, 0, 0, 60, 100, 480, 480, 500.0, 500.0, HandAssignment.Right)]);

        engine.LoadSong(song);
        int v1 = engine.Snapshot.HandAssignmentVersion;
        Assert.True(v1 >= 1);

        engine.SetSplitPoint(65);
        int v2 = engine.Snapshot.HandAssignmentVersion;
        Assert.True(v2 > v1);

        engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        int v3 = engine.Snapshot.HandAssignmentVersion;
        Assert.True(v3 > v2);

        // PlayAlong wrong key records a WrongNoteMarker; expired missed note does NOT add a WrongNoteMarker.
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn)); // Wrong pitch C#4
        engine.Update(clock.NowTicks);

        Assert.Equal(1, engine.Snapshot.WrongNoteMarkers.Length);
        Assert.Equal(61, engine.Snapshot.WrongNoteMarkers[0].NoteNumber);

        // Advance past note 0 expiration (500ms + 150ms OK window) -> MissCount == 1, WrongNoteMarkers still 1
        clock.AdvanceMs(700.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.WrongNoteMarkers.Length);

        // Wait-mode wrong key also records a WrongNoteMarker
        engine.Stop();
        Assert.Equal(0, engine.Snapshot.WrongNoteMarkers.Length);

        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 63, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.WrongNoteMarkers.Length);
        Assert.Equal(63, engine.Snapshot.WrongNoteMarkers[0].NoteNumber);
    }

    [Fact]
    public void AppSettings_QuantizationGridAndViewMode_RoundTripAndNormalizeSafely()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"HandsFree_M6Settings_{Guid.NewGuid():N}");
        try
        {
            var store = new SettingsStore(tempDir);
            AppSettings saved = store.Save(new AppSettings
            {
                QuantizationGrid = QuantizationGrid.ThirtySecond,
                ViewMode = PracticeViewMode.SplitView
            });
            AppSettings reloaded = store.Load();
            Assert.Equal(QuantizationGrid.ThirtySecond, reloaded.QuantizationGrid);
            Assert.Equal(PracticeViewMode.SplitView, reloaded.ViewMode);
            Assert.Equal(saved, reloaded);

            // Backward-compatible partial JSON defaults
            File.WriteAllText(store.SettingsFilePath, "{\"theme\":\"Dark\"}");
            AppSettings partial = store.Load();
            Assert.Equal(QuantizationGrid.Sixteenth, partial.QuantizationGrid);
            Assert.Equal(PracticeViewMode.FallingNotes, partial.ViewMode);

            // Invalid enum values normalize back to defaults
            AppSettings invalid = new AppSettings
            {
                QuantizationGrid = (QuantizationGrid)999,
                ViewMode = (PracticeViewMode)999
            }.Normalize();
            Assert.Equal(QuantizationGrid.Sixteenth, invalid.QuantizationGrid);
            Assert.Equal(PracticeViewMode.FallingNotes, invalid.ViewMode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(9, 8, QuantizationGrid.Eighth, 9)]
    [InlineData(12, 8, QuantizationGrid.Eighth, 12)]
    [InlineData(5, 4, QuantizationGrid.Sixteenth, 20)]
    [InlineData(7, 8, QuantizationGrid.Sixteenth, 14)]
    public void Quantize_CompoundAndOddMeters_ComputesExpectedSlotsAndPreservesNotes(
        int numerator,
        int denominator,
        QuantizationGrid grid,
        int expectedSlots)
    {
        const int ppqn = 480;
        long barTicks = (long)numerator * ppqn * 4L / denominator;
        double barMs = barTicks * 500.0 / ppqn;
        long noteLen = ppqn / 2L; // eighth note

        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars: [new BarMarker(1, 0, barTicks, 0.0, barMs, numerator, denominator)],
            notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, noteLen, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 100, barTicks - noteLen, noteLen, barMs - 250.0, 250.0, HandAssignment.Right)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);
        QuantizedMeasure measure = Assert.Single(score.Measures);
        Assert.Equal(numerator, measure.Numerator);
        Assert.Equal(denominator, measure.Denominator);
        Assert.Equal(expectedSlots, measure.SlotsPerMeasure);
        Assert.Equal(2, score.TotalNoteheadCount);
    }

    [Fact]
    public void Quantize_MidPieceSharpToFlatToNaturalKeyChanges_EmitsExpectedKeySigsAndAccidentals()
    {
        const int ppqn = 480;
        const long barTicks = 1920;

        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars:
            [
                new BarMarker(1, 0, barTicks, 0.0, 2000.0, 4, 4),
                new BarMarker(2, barTicks, barTicks, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, barTicks * 2, barTicks, 4000.0, 6000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 66, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),              // F#4 in A major (+3) -> None
                new SongNote(1, 0, 0, 70, 100, barTicks, 480, 2000.0, 500.0, HandAssignment.Right),      // Bb4 in Ab major (-4) -> None
                new SongNote(2, 0, 0, 66, 100, barTicks * 2, 480, 4000.0, 500.0, HandAssignment.Right)   // F#4 in C major (0) -> Sharp
            ],
            keySignatures:
            [
                new KeySignatureChange(0, 0.0, 3, false),
                new KeySignatureChange(barTicks, 2000.0, -4, false),
                new KeySignatureChange(barTicks * 2, 4000.0, 0, false)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        Assert.Equal(3, score.Measures.Count);

        Assert.Equal((sbyte)3, score.Measures[0].KeyFifths);
        Assert.True(score.Measures[0].ShowKeySignature);
        Assert.Equal(AccidentalKind.None, score.Measures[0].TrebleEvents[0].Noteheads[0].Accidental);

        Assert.Equal((sbyte)-4, score.Measures[1].KeyFifths);
        Assert.Equal((sbyte)3, score.Measures[1].PreviousKeyFifths);
        Assert.True(score.Measures[1].ShowKeySignature);
        Assert.Equal(AccidentalKind.None, score.Measures[1].TrebleEvents[0].Noteheads[0].Accidental);

        Assert.Equal((sbyte)0, score.Measures[2].KeyFifths);
        Assert.Equal((sbyte)-4, score.Measures[2].PreviousKeyFifths);
        Assert.True(score.Measures[2].ShowKeySignature);
        Assert.Equal(AccidentalKind.Sharp, score.Measures[2].TrebleEvents[0].Noteheads[0].Accidental);
    }

    [Theory]
    [InlineData(QuantizationGrid.Quarter)]
    [InlineData(QuantizationGrid.Eighth)]
    [InlineData(QuantizationGrid.Sixteenth)]
    [InlineData(QuantizationGrid.ThirtySecond)]
    public void Quantize_ThreeBarTieAndBoundaryMidiPitches0And127_AcrossAllGrids_Succeeds(QuantizationGrid grid)
    {
        const int ppqn = 480;
        const long barTicks = 1920;

        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars:
            [
                new BarMarker(1, 0, barTicks, 0.0, 2000.0, 4, 4),
                new BarMarker(2, barTicks, barTicks, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, barTicks * 2, barTicks, 4000.0, 6000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 127, 100, 0, barTicks * 3, 0.0, 6000.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 0, 100, 0, barTicks * 3, 0.0, 6000.0, HandAssignment.Left)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);
        Assert.Equal(3, score.Measures.Count);

        Assert.False(score.Measures[0].TrebleEvents[0].IsTiedFromPrevious);
        Assert.True(score.Measures[0].TrebleEvents[0].IsTiedToNext);
        Assert.True(score.Measures[1].TrebleEvents[0].IsTiedFromPrevious);
        Assert.True(score.Measures[1].TrebleEvents[0].IsTiedToNext);
        Assert.True(score.Measures[2].TrebleEvents[0].IsTiedFromPrevious);
        Assert.False(score.Measures[2].TrebleEvents[0].IsTiedToNext);

        Assert.Equal(127, score.Measures[0].TrebleEvents[0].Noteheads[0].MidiNoteNumber);
        Assert.Equal(0, score.Measures[0].BassEvents[0].Noteheads[0].MidiNoteNumber);
    }

    [Theory]
    [InlineData(QuantizationGrid.Quarter, 2)]
    [InlineData(QuantizationGrid.Eighth, 4)]
    [InlineData(QuantizationGrid.Sixteenth, 8)]
    [InlineData(QuantizationGrid.ThirtySecond, 16)]
    public void Quantize_IncompleteLastBar_GraceCollapse_AndKeyCancellationAfterBarlineTie_HandleCorrectly(
        QuantizationGrid grid,
        int expectedIncompleteLastBarSlots)
    {
        const int ppqn = 480;
        const long fullBarTicks = 1920;
        const long halfBarTicks = 960;

        // Bar 1 (G major, +1): two grace-like overlapping notes 10 ticks apart at beat 1 (C4=60, D4=62),
        //   plus F#4 (66) starting on beat 4 (1440..2160) crossing barline into Bar 2.
        // Bar 2 (C major, 0, incomplete half-bar 960 ticks): carries tied F#4 (66) and re-articulates F#4 (66) at slot +240 ticks.
        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars:
            [
                new BarMarker(1, 0, fullBarTicks, 0.0, 2000.0, 4, 4),
                new BarMarker(2, fullBarTicks, halfBarTicks, 2000.0, 3000.0, 4, 4)
            ],
            notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 100, 10, 240, 10.0, 250.0, HandAssignment.Right),       // collapses into slot 0
                new SongNote(2, 0, 0, 66, 100, 1440, 720, 1500.0, 750.0, HandAssignment.Right),   // F#4 crosses barline
                new SongNote(3, 0, 0, 66, 100, 2400, 480, 2500.0, 500.0, HandAssignment.Right)    // re-articulated F#4 in C major
            ],
            keySignatures:
            [
                new KeySignatureChange(0, 0.0, 1, false),
                new KeySignatureChange(fullBarTicks, 2000.0, 0, false)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);
        Assert.Equal(2, score.Measures.Count);

        QuantizedMeasure bar1 = score.Measures[0];
        QuantizedMeasure bar2 = score.Measures[1];
        Assert.Equal(expectedIncompleteLastBarSlots, bar2.SlotsPerMeasure);

        // Both grace-like overlapping notes at ticks 0 and 10 collapse into the first slot without losing SongNoteIndex
        QuantizedChordEvent slot0 = bar1.TrebleEvents[0];
        Assert.False(slot0.IsRest);
        Assert.Contains(slot0.Noteheads, h => h.SongNoteIndex == 0 && h.MidiNoteNumber == 60);
        Assert.Contains(slot0.Noteheads, h => h.SongNoteIndex == 1 && h.MidiNoteNumber == 62);

        // Bar 1 beat 4 F#4 (66) is diatonic in G major (+1) -> AccidentalKind.None and tied to Bar 2
        QuantizedChordEvent bar1Last = bar1.TrebleEvents[^1];
        Assert.True(bar1Last.IsTiedToNext);
        Assert.Equal(AccidentalKind.None, bar1Last.Noteheads[0].Accidental);

        // Bar 2 cancels +1 -> 0; carried tie notehead has SongNoteIndex 2 and re-articulated F#4 has SongNoteIndex 3 with Sharp
        Assert.Equal((sbyte)0, bar2.KeyFifths);
        Assert.Equal((sbyte)1, bar2.PreviousKeyFifths);
        Assert.True(bar2.ShowKeySignature);
        QuantizedChordEvent bar2Tied = bar2.TrebleEvents[0];
        Assert.True(bar2Tied.IsTiedFromPrevious);
        Assert.Contains(bar2Tied.Noteheads, h => h.SongNoteIndex == 2 && h.MidiNoteNumber == 66);

        QuantizedChordEvent? rearticulated = bar2.TrebleEvents.FirstOrDefault(e => e.Noteheads.Any(h => h.SongNoteIndex == 3));
        Assert.NotNull(rearticulated);
        Assert.Equal(AccidentalKind.Sharp, rearticulated!.Noteheads.First(h => h.SongNoteIndex == 3).Accidental);
    }

    [Fact]
    public void ComputeStaffStep_LookupTable_MatchesReferenceAlgorithmForAll128Pitches15KeysAnd2Clefs()
    {
        int[] naturalPitchClasses = [0, 2, 4, 5, 7, 9, 11];
        int[] sharpOrderLetters = [3, 0, 4, 1, 5, 2, 6];
        int[] flatOrderLetters = [6, 2, 5, 1, 4, 0, 3];
        int[] naturalLetterForPc = [0, -1, 1, -1, 2, 3, -1, 4, -1, 5, -1, 6];

        int[] testPitches = [.. Enumerable.Range(0, 128), -5, 200];
        sbyte[] testFifths = [-10, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 10];
        StaffKind[] staffs = [StaffKind.Treble, StaffKind.Bass];

        foreach (int pitch in testPitches)
        {
            foreach (sbyte fifths in testFifths)
            {
                foreach (StaffKind staff in staffs)
                {
                    int actualStep = SheetMusicQuantizer.ComputeStaffStep(
                        pitch,
                        staff,
                        fifths,
                        out int actualLetter,
                        out int actualAlt);

                    int clampedPitch = Math.Clamp(pitch, 0, 127);
                    int clampedFifths = Math.Clamp((int)fifths, -7, 7);
                    int pc = clampedPitch % 12;
                    int midiOctave = (clampedPitch / 12) - 1;
                    int[] keyAlts = new int[7];
                    if (clampedFifths > 0)
                    {
                        for (int i = 0; i < clampedFifths; i++)
                        {
                            keyAlts[sharpOrderLetters[i]] = 1;
                        }
                    }
                    else if (clampedFifths < 0)
                    {
                        for (int i = 0; i < -clampedFifths; i++)
                        {
                            keyAlts[flatOrderLetters[i]] = -1;
                        }
                    }

                    int refLetter = 0;
                    int refAlt = 0;
                    int refOctave = midiOctave;
                    bool matched = false;
                    for (int l = 0; l < 7; l++)
                    {
                        int alt = keyAlts[l];
                        int rawPc = naturalPitchClasses[l] + alt;
                        int modPc = ((rawPc % 12) + 12) % 12;
                        if (modPc == pc)
                        {
                            refLetter = l;
                            refAlt = alt;
                            refOctave = rawPc >= 12 ? midiOctave - 1 : rawPc < 0 ? midiOctave + 1 : midiOctave;
                            matched = true;
                            break;
                        }
                    }

                    if (!matched)
                    {
                        int nl = naturalLetterForPc[pc];
                        if (nl >= 0)
                        {
                            refLetter = nl;
                            refAlt = 0;
                        }
                        else if (clampedFifths >= 0)
                        {
                            refLetter = naturalLetterForPc[(pc + 11) % 12];
                            refAlt = 1;
                        }
                        else
                        {
                            refLetter = naturalLetterForPc[(pc + 1) % 12];
                            refAlt = -1;
                        }
                    }

                    int diatonicIdx = refOctave * 7 + refLetter;
                    int refStep = staff == StaffKind.Treble ? diatonicIdx - 30 : diatonicIdx - 18;

                    Assert.Equal(refLetter, actualLetter);
                    Assert.Equal(refAlt, actualAlt);
                    Assert.Equal(refStep, actualStep);
                }
            }
        }
    }

    [Fact]
    public async Task QuantizeFromSpan_ConcurrentCallsAcrossThreads_ProduceIdenticalDeterministicScores()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;
        HandAssignment[] hands = HandSplitter.Split(song).NoteHands.ToArray();

        QuantizedScore baseline16 = SheetMusicQuantizer.QuantizeFromSpan(song, hands.AsSpan(), QuantizationGrid.Sixteenth);
        QuantizedScore baseline32 = SheetMusicQuantizer.QuantizeFromSpan(song, hands.AsSpan(), QuantizationGrid.ThirtySecond);

        Task[] workers = Enumerable.Range(0, 8)
            .Select(workerId => Task.Run(() =>
            {
                for (int iter = 0; iter < 25; iter++)
                {
                    QuantizationGrid grid = (workerId + iter) % 2 == 0
                        ? QuantizationGrid.Sixteenth
                        : QuantizationGrid.ThirtySecond;
                    QuantizedScore expected = grid == QuantizationGrid.Sixteenth ? baseline16 : baseline32;
                    QuantizedScore actual = SheetMusicQuantizer.QuantizeFromSpan(song, hands.AsSpan(), grid);

                    Assert.Equal(expected.Measures.Count, actual.Measures.Count);
                    Assert.Equal(expected.TotalNoteheadCount, actual.TotalNoteheadCount);
                    for (int m = 0; m < expected.Measures.Count; m++)
                    {
                        Assert.Equal(expected.Measures[m].TrebleEvents.Count, actual.Measures[m].TrebleEvents.Count);
                        Assert.Equal(expected.Measures[m].BassEvents.Count, actual.Measures[m].BassEvents.Count);
                        Assert.Equal(expected.Measures[m].TrebleBeams.Count, actual.Measures[m].TrebleBeams.Count);
                        Assert.Equal(expected.Measures[m].BassBeams.Count, actual.Measures[m].BassBeams.Count);
                    }
                }
            }))
            .ToArray();

        await Task.WhenAll(workers);
    }

    [Fact]
    public void Quantize_MultiSegmentTiesDuplicatePitchesHarmonicSecondsAndBeams_MatchExactStructure()
    {
        const int ppqn = 480;
        const long barTicks = 1920;
        // Slot 0: 5/16ths duration (600 ticks -> decomposes into Quarter + Sixteenth tied),
        // duplicate MIDI 60 + harmonic second MIDI 62, followed by two eighth notes beamed together.
        var song = CreateSyntheticSong(
            ppqn: ppqn,
            bars: [new BarMarker(1, 0, barTicks, 0.0, 2000.0, 4, 4)],
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 600, 0.0, 625.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 10, 240, 10.0, 250.0, HandAssignment.Right), // duplicate pitch in slot 0
                new SongNote(2, 0, 0, 62, 90, 0, 600, 0.0, 625.0, HandAssignment.Right),   // harmonic second with 60
                new SongNote(3, 0, 0, 72, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right),
                new SongNote(4, 0, 0, 74, 90, 1200, 240, 1250.0, 250.0, HandAssignment.Right)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        QuantizedMeasure m = Assert.Single(score.Measures);

        // First two events are Quarter (4 slots) tied to Sixteenth (1 slot), both carrying 2 deduplicated noteheads (60 and 62).
        Assert.Equal(NoteDurationKind.Quarter, m.TrebleEvents[0].DurationKind);
        Assert.True(m.TrebleEvents[0].IsTiedToNext);
        Assert.Equal(2, m.TrebleEvents[0].Noteheads.Count);
        Assert.False(m.TrebleEvents[0].Noteheads[0].NeedsSecondDisplacement);
        Assert.True(m.TrebleEvents[0].Noteheads[1].NeedsSecondDisplacement);

        Assert.Equal(NoteDurationKind.Sixteenth, m.TrebleEvents[1].DurationKind);
        Assert.True(m.TrebleEvents[1].IsTiedFromPrevious);
        Assert.False(m.TrebleEvents[1].IsTiedToNext);

        // Beat 3 eighths (C5, D5) share a unified beam group with StemDirection.Down.
        QuantizedBeamGroup beam = Assert.Single(m.TrebleBeams);
        Assert.Equal(StemDirection.Down, beam.StemDirection);
        Assert.Equal(beam.GroupId, m.TrebleEvents[beam.FirstEventIndex].BeamGroupId);
        Assert.Equal(beam.GroupId, m.TrebleEvents[beam.LastEventIndex].BeamGroupId);
    }

    private static SongModel CreateSyntheticSong(
        int ppqn,
        IReadOnlyList<BarMarker> bars,
        IReadOnlyList<SongNote> notes,
        IReadOnlyList<KeySignatureChange>? keySignatures = null)
    {
        long totalTicks = Math.Max(
            bars.Count > 0 ? bars[^1].StartTick + bars[^1].LengthTicks : 0L,
            notes.Count > 0 ? notes.Max(n => n.EndTick) : 0L);
        double durationMs = Math.Max(
            bars.Count > 0 ? bars[^1].EndTimeMs : 0.0,
            notes.Count > 0 ? notes.Max(n => n.EndTimeMs) : 0.0);

        return new SongModel(
            Id: "synthetic-test",
            Title: "Synthetic Test",
            FilePath: "synthetic.mid",
            MidiFormat: 1,
            Ppqn: ppqn,
            DurationMs: durationMs,
            TotalTicks: totalTicks,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", notes.Count, 0, 60.0, 40, 80, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: keySignatures ?? [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);
    }
}
