using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests.Properties;

/// <summary>
/// Property-based regression tests turning every Core, MIDI, Storage, and Tooling historical bug
/// fixed across v1.0.0–v1.2.0 (<c>B-01..B-08, B-19..B-30, B-33..B-39, B-41..B-44, B-55</c>)
/// into universal randomized invariants with shrinking (Goal #4).
/// </summary>
public sealed class HistoricalBugPropertyTests : IDisposable
{
    private readonly string _scratchRoot;

    public HistoricalBugPropertyTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_core_props",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void B01_MidiFileImporter_TrackIndexBoundsAndDefaultHandsAlwaysValid()
    {
        var importer = new MidiFileImporter();
        PropertyTest.ForAll(
            StavefallGenerators.ValidSmfBytes(minTracks: 1, maxTracks: 10, maxNotesPerTrack: 12),
            smf =>
            {
                using var ms = new MemoryStream(smf);
                SongImportResult res = importer.Import(ms, "b01.mid");
                if (!res.IsSuccess || res.Song is null)
                {
                    return;
                }

                SongModel song = res.Song;
                foreach (SongNote note in song.Notes)
                {
                    Assert.InRange(note.TrackIndex, 0, song.Tracks.Count - 1);
                    Assert.True(Enum.IsDefined(note.DefaultHand));
                }

                HandSplitResult split = HandSplitter.Split(song);
                Assert.Equal(song.Notes.Count, split.NoteHands.Count);
            },
            trials: 150,
            label: "B-01 Track index bounds");
    }

    [Fact]
    public void B02_SongModel_TickToTimeMs_NeverNegativeAndIntegratesInitial120BpmPrefix()
    {
        PropertyTest.ForAll(
            StavefallGenerators.TempoMapWithPpqn(allowEmpty: false, allowDelayedFirst: true),
            Gen.Long(-1000, 50_000),
            (tempoSpec, tick) =>
            {
                (int ppqn, TempoChange[] tempos) = tempoSpec;
                var song = new SongModel(
                    "b02",
                    "B02",
                    "b02.mid",
                    0,
                    ppqn,
                    10_000.0,
                    50_000L,
                    0,
                    [],
                    [],
                    tempos,
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    []);

                double ms = song.TickToTimeMs(tick);
                Assert.True(double.IsFinite(ms) && ms >= 0.0);
                if (tick > 0 && tick < tempos[0].Tick)
                {
                    Assert.Equal(tick * 500.0 / ppqn, ms, precision: 6);
                }
            },
            trials: 200,
            label: "B-02 TickToTimeMs initial 120 BPM prefix");
    }

    [Fact]
    public void B03_MidiFileImporter_Utf8Latin1FallbackEofNoteSynthesisAndCc64Preserved()
    {
        var importer = new MidiFileImporter();
        PropertyTest.ForAll(
            Gen.Bool(),
            Gen.Int(36, 96),
            Gen.Int(1, 127),
            (useLatin1, pitch, sustainVal) =>
            {
                using var ms = new MemoryStream();
                byte[] name = useLatin1
                    ? [0x46, 0xFC, 0x72, 0x20, 0x45, 0x6C, 0x69, 0x73, 0x65] // "Für Elise" in Latin-1
                    : Encoding.UTF8.GetBytes("Für Elise UTF8");

                using var trk = new MemoryStream();
                trk.Write([0x00, 0xFF, 0x03, (byte)name.Length]);
                trk.Write(name);
                // CC64 sustain event
                trk.Write([0x00, 0xB0, 64, (byte)sustainVal]);
                // Unclosed NoteOn at tick 0, then EOT at tick 120
                trk.Write([0x00, 0x90, (byte)pitch, 90]);
                trk.Write([0x78, 0xFF, 0x2F, 0x00]);
                byte[] tb = trk.ToArray();

                ms.Write("MThd"u8);
                ms.Write([0, 0, 0, 6, 0, 0, 0, 1, 0x01, 0xE0]);
                ms.Write("MTrk"u8);
                ms.Write([(byte)(tb.Length >> 24), (byte)(tb.Length >> 16), (byte)(tb.Length >> 8), (byte)tb.Length]);
                ms.Write(tb);

                SongImportResult res = importer.Import(new MemoryStream(ms.ToArray()), string.Empty);
                Assert.True(res.IsSuccess);
                SongModel song = res.Song!;
                Assert.DoesNotContain('\uFFFD', song.Tracks[0].Name);
                Assert.StartsWith("Für Elise", song.Tracks[0].Name, StringComparison.Ordinal);
                Assert.Single(song.Notes);
                Assert.True(song.Notes[0].DurationTicks >= 1);
                Assert.Single(song.ControlChanges);
                Assert.Equal(64, song.ControlChanges[0].Controller);
                Assert.Equal(sustainVal, song.ControlChanges[0].Value);
            },
            trials: 120,
            label: "B-03 Latin-1 / EOF synthesis / CC64");
    }

    [Fact]
    public void B04_MidiFileImporter_ArbitraryAndMutatedStreamsNeverThrowAndRespectLimits()
    {
        var limits = new MidiImportLimits
        {
            MaxFileSizeBytes = 16_384,
            MaxTrackCount = 16,
            MaxTrackEventCount = 2000,
            MaxNoteCount = 500
        };
        var importer = new MidiFileImporter(limits);

        PropertyTest.ForAll(
            StavefallGenerators.FuzzSmfBytes(),
            bytes =>
            {
                using var ms = new MemoryStream(bytes);
                SongImportResult res = importer.Import(ms, "fuzz.mid");
                if (res.IsSuccess && res.Song is not null)
                {
                    Assert.True(res.Song.Notes.Count <= limits.MaxNoteCount);
                    Assert.True(res.Song.Tracks.Count <= limits.MaxTrackCount);
                    Assert.True(res.Song.Bars.Count <= 100_000);
                    for (int i = 1; i < res.Song.Notes.Count; i++)
                    {
                        Assert.True(res.Song.Notes[i].StartTick >= res.Song.Notes[i - 1].StartTick);
                        Assert.True(res.Song.Notes[i].DurationTicks >= 0);
                    }
                }
            },
            trials: 250,
            label: "B-04 Fuzz SMF resilience");
    }

    [Fact]
    public void B05_SheetMusicQuantizer_PerNoteheadTieFlagsPreserveGranularityInChords()
    {
        PropertyTest.ForAll(
            Gen.Int(60, 72),
            Gen.Int(2, 12),
            (basePitch, interval) =>
            {
                int highPitch = Math.Min(96, basePitch + interval);
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b05",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, basePitch, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, highPitch, 80, 0, 2400, 0.0, 2500.0, HandAssignment.Right)
                    ]);
                QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
                QuantizedChordEvent bar1First = score.Measures[0].TrebleEvents[0];
                Assert.True(bar1First.IsTiedToNext);
                Assert.Equal(bar1First.IsTiedToNext, bar1First.Noteheads.Any(static h => h.IsTiedToNext));
                QuantizedNotehead shortHead = bar1First.Noteheads.First(h => h.MidiNoteNumber == basePitch);
                QuantizedNotehead longHead = bar1First.Noteheads.First(h => h.MidiNoteNumber == highPitch);
                Assert.False(shortHead.IsTiedToNext);
                Assert.True(longHead.IsTiedToNext);
            },
            trials: 100,
            label: "B-05 Per-notehead tie granularity");
    }

    [Fact]
    public void B06_SheetMusicQuantizer_ExtremeDurationTicksNeverOverflowToOneSlot()
    {
        PropertyTest.ForAll(
            Gen.Long(1_000_000L, long.MaxValue / 4),
            Gen.EnumValue<QuantizationGrid>(),
            (hugeDur, grid) =>
            {
                var song = new SongModel(
                    "b06",
                    "B06",
                    "b06.mid",
                    0,
                    480,
                    4000.0,
                    3840L,
                    0,
                    [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
                    [new SongNote(0, 0, 0, 60, 80, 0, hugeDur, 0.0, 4000.0, HandAssignment.Right)],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    [
                        new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                        new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
                    ]);

                QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);
                QuantizedChordEvent bar1 = score.Measures[0].TrebleEvents[0];
                Assert.True(bar1.IsTiedToNext);
                Assert.Equal(score.Measures[0].SlotsPerMeasure, bar1.SlotLength);
            },
            trials: 120,
            label: "B-06 Extreme DurationTicks clamping");
    }

    [Fact]
    public void B07_SheetMusicQuantizer_MixedIncomingTieAndFreshAttackPreservesIsTiedFromPrevious()
    {
        PropertyTest.ForAll(
            Gen.Int(60, 74),
            Gen.Int(1, 10),
            (tiedPitch, offset) =>
            {
                int freshPitch = tiedPitch + offset;
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b07",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, tiedPitch, 80, 0, 2400, 0.0, 2500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, freshPitch, 80, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
                    ]);
                QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
                QuantizedChordEvent bar2First = score.Measures[1].TrebleEvents[0];
                Assert.True(bar2First.IsTiedFromPrevious);
                Assert.True(bar2First.Noteheads.First(h => h.MidiNoteNumber == tiedPitch).IsTiedFromPrevious);
                Assert.False(bar2First.Noteheads.First(h => h.MidiNoteNumber == freshPitch).IsTiedFromPrevious);
            },
            trials: 100,
            label: "B-07 Mixed incoming tie + fresh attack");
    }

    [Fact]
    public void B08_SheetMusicQuantizer_EmptyBarsExtremeTotalTicksNeverOverflows()
    {
        PropertyTest.ForAll(
            Gen.Long(1_000_000_000L, long.MaxValue),
            Gen.Int(96, 960),
            (totalTicks, ppqn) =>
            {
                var song = new SongModel(
                    "b08",
                    "B08",
                    "b08.mid",
                    0,
                    ppqn,
                    10_000.0,
                    totalTicks,
                    0,
                    [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
                    [new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    []);

                QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Quarter);
                Assert.InRange(score.Measures.Count, 1, 100_000);
            },
            trials: 12,
            label: "B-08 Empty bars huge TotalTicks cap");
    }

    [Fact]
    public void B19_PracticeEngine_WaitModeAnchorOvershootWithinToleranceClampsChordReachNonNegative()
    {
        PropertyTest.ForAll(
            Gen.Double(1e-9, 9e-7),
            Gen.Int(10, 500),
            (overshootMs, prePlayTicksDelta) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b19",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, 60, 80, 480, 480, 500.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, 64, 80, 1440, 480, 1500.0, 500.0, HandAssignment.Right)
                    ]);
                var clock = new FakePracticeClock { NowTicks = 10_000_000L };
                var queue = new MidiInputQueue();
                using var engine = new PracticeEngine(clock, queue);
                engine.LoadSong(song);
                engine.SetMode(PracticeMode.Wait);
                engine.SetCountInEnabled(false);

                long playAnchorTicks = clock.NowTicks;
                engine.SeekToMs(500.0 + overshootMs);
                engine.Play();

                // A pre-Play() NoteOn must NOT satisfy Wait mode when chordReachTicks is clamped to >= 0.
                queue.Enqueue(new MidiInputEvent(playAnchorTicks - prePlayTicksDelta, 0x90, 60, 100, MidiEventKind.NoteOn));
                clock.AdvanceMs(1.0);
                engine.Update(clock.NowTicks);

                Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
                Assert.True(engine.Snapshot.CurrentSongMs >= 500.0);
            },
            trials: 100,
            label: "B-19 Wait mode chordReachTicks clamp");
    }

    [Fact]
    public void B20_PracticeEngine_WaitModeAnticipatedHoldStaleRejectionRevertAndRestrike()
    {
        PropertyTest.ForAll(
            Gen.Int(10, 140),
            Gen.Int(55, 76),
            (earlyMs, rootPitch) =>
            {
                int secondPitch = rootPitch + 4;
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b20",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, rootPitch, 80, 480, 240, 500.0, 250.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, secondPitch, 80, 480, 240, 500.0, 250.0, HandAssignment.Right),
                        new SongNote(2, 0, 0, rootPitch, 80, 960, 240, 1000.0, 250.0, HandAssignment.Right)
                    ]);

                var clock = new FakePracticeClock();
                var queue = new MidiInputQueue();
                using var engine = new PracticeEngine(clock, queue);
                engine.LoadSong(song);
                engine.SetMode(PracticeMode.Wait);
                engine.Play();

                // 1. Anticipated hold of rootPitch within 150ms of chord at 500ms satisfies note 0 on arrival.
                clock.AdvanceMs(500.0 - earlyMs);
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)rootPitch, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);

                clock.AdvanceMs(earlyMs + 20.0);
                engine.Update(clock.NowTicks);
                Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

                // 2. Lifting rootPitch before secondPitch arrives must revert Wait hit (still waiting).
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, (byte)rootPitch, 0, MidiEventKind.NoteOff));
                engine.Update(clock.NowTicks);
                Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

                // 3. Re-pressing rootPitch, restriking it again (unpenalized), then pressing secondPitch advances!
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)rootPitch, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);
                int wrongsBeforeRestrike = engine.Snapshot.WrongNoteCount;
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)rootPitch, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);
                Assert.Equal(wrongsBeforeRestrike, engine.Snapshot.WrongNoteCount);

                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)secondPitch, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);
                Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

                // 4. Stale held rootPitch must NOT auto-satisfy the repeated rootPitch at 1000ms.
                clock.AdvanceMs(600.0);
                engine.Update(clock.NowTicks);
                Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            },
            trials: 100,
            label: "B-20 Wait mode hold/revert/restrike/stale");
    }

    [Fact]
    public void B21_NoteGrader_EarliestRepeatedMatchLateAbsorptionAndUnisonAbsorption()
    {
        PropertyTest.ForAll(
            Gen.Int(60, 84),
            Gen.Int(160, 290),
            Gen.Int(0, 19),
            (pitch, latePressMs, unisonSpreadMs) =>
            {
                // 1. Earliest eligible repeated note matched first.
                SongModel repeated = StavefallGenerators.BuildSongFromNotes(
                    "b21a",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, pitch, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, pitch, 80, 192, 240, 200.0, 250.0, HandAssignment.Right)
                    ]);
                var grader = new NoteGrader(new GradingWindows(50, 100, 150, 0.0));
                grader.Reset(2, 1);
                HandAssignment[] h2 = [HandAssignment.Right, HandAssignment.Right];
                int idx = 0;
                bool hit = grader.ProcessNoteOn(repeated, h2, PracticeHand.Right, pitch, 110.0, 0.0, 1.0, false, 0, 0, 1, ref idx, out int matchedIdx, out _);
                Assert.True(hit);
                Assert.Equal(0, matchedIdx);

                // 2. Slightly-late press in (OkMs, 2*OkMs] absorbed without WrongNote double penalty.
                SongModel single = StavefallGenerators.BuildSongFromNotes(
                    "b21b",
                    480,
                    1,
                    [new SongNote(0, 0, 0, pitch, 80, 0, 240, 0.0, 250.0, HandAssignment.Right)]);
                grader.Reset(1, 1);
                HandAssignment[] h1 = [HandAssignment.Right];
                idx = 0;
                grader.TryExpireNextMissedNote(single, h1, PracticeHand.Right, latePressMs, 0.0, 1.0, false, 0, 0, ref idx, out _, out _);
                grader.ProcessNoteOn(single, h1, PracticeHand.Right, pitch, latePressMs, 0.0, 1.0, false, 0, 0, 1, ref idx, out _, out _);
                Assert.Equal(0, grader.WrongNoteCount);

                // 3. PlayAlong unison within 20ms absorbed with matching grade.
                SongModel unison = StavefallGenerators.BuildSongFromNotes(
                    "b21c",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, pitch, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, pitch, 80, 1, 240, unisonSpreadMs, 250.0, HandAssignment.Right)
                    ]);
                grader.Reset(2, 1);
                idx = 0;
                bool uHit = grader.ProcessNoteOn(unison, h2, PracticeHand.Right, pitch, 5.0, 0.0, 1.0, false, 0, 0, 1, ref idx, out _, out NoteGrade uGrade);
                Assert.True(uHit);
                Assert.Equal(NoteGrade.Perfect, uGrade);
                Assert.Equal(NoteGrade.Perfect, grader.NoteGrades[0]);
                Assert.Equal(NoteGrade.Perfect, grader.NoteGrades[1]);
            },
            trials: 120,
            label: "B-21 Grader repeated/late/unison");
    }

    [Fact]
    public void B22_PracticeEngine_PlayAlongWaitForFirstKeyGradesStartChordAcrossExtremeLatencyOffsets()
    {
        PropertyTest.ForAll(
            Gen.Int(-400, 400),
            Gen.Int(35, 140),
            (latencyMs, tempoPercent) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b22",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, 64, 80, 480, 480, 500.0, 500.0, HandAssignment.Right)
                    ]);
                var clock = new FakePracticeClock();
                var queue = new MidiInputQueue();
                using var engine = new PracticeEngine(clock, queue);
                engine.ApplySettings(new AppSettings
                {
                    PerfectMs = 50,
                    GoodMs = 100,
                    OkMs = 150,
                    LatencyOffsetMs = latencyMs
                });
                engine.LoadSong(song);
                engine.SetMode(PracticeMode.PlayAlong);
                engine.SetPlayModeStartReadiness(PlayModeStartReadiness.WaitForFirstKey, 3);
                engine.SetTempoPercent(tempoPercent);
                engine.Play();

                Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);

                Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
                Assert.Equal(1, engine.Snapshot.PerfectCount);
                Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            },
            trials: 120,
            label: "B-22 WaitForFirstKey extreme latency");
    }

    [Fact]
    public void B23_NoteGrader_PauseRewindAfterAbsorbedUnisonNeverInflatesCombo()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 15),
            Gen.Int(60, 76),
            (unisonSpreadMs, pitch) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b23",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, pitch, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, pitch, 80, 1, 240, unisonSpreadMs, 250.0, HandAssignment.Right),
                        new SongNote(2, 0, 0, pitch + 2, 80, 480, 240, 500.0, 250.0, HandAssignment.Right)
                    ]);
                var grader = new NoteGrader(new GradingWindows(50, 100, 150, 0.0));
                grader.Reset(3, 1);
                HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right, HandAssignment.Right];
                int idx = 0;

                // Single press hits unison pair -> Combo should be 1, NOT 2 after rewind!
                grader.ProcessNoteOn(song, hands, PracticeHand.Right, pitch, 0.0, 0.0, 1.0, false, 0, 0, 1, ref idx, out _, out _);
                int comboBefore = grader.Combo;
                grader.RewindFrom(2, 500.0, song);
                Assert.Equal(comboBefore, grader.Combo);
                Assert.Equal(1, grader.Combo);
            },
            trials: 100,
            label: "B-23 Pause rewind unison combo dedup");
    }

    [Fact]
    public void B24_PracticeEngine_StopAndSeekAlwaysSilenceNotesAndReleaseSustain()
    {
        PropertyTest.ForAll(
            Gen.Int(48, 84),
            Gen.Bool(),
            (pitch, doStop) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "b24",
                    480,
                    1,
                    [new SongNote(0, 0, 0, pitch, 95, 0, 960, 0.0, 1000.0, HandAssignment.Right)]) with
                {
                    ControlChanges = [new SongControlChange(0, 0.0, 0, 64, 127)]
                };
                var clock = new FakePracticeClock();
                var output = new FakeMidiOutput();
                using var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
                engine.LoadSong(song);
                engine.SetMode(PracticeMode.Listen);
                engine.Play();

                clock.AdvanceMs(100.0);
                engine.Update(clock.NowTicks);
                int before = output.SentMessages.Count;

                if (doStop)
                {
                    engine.Stop();
                }
                else
                {
                    engine.SeekToMs(800.0);
                }

                var after = output.SentMessages.Skip(before).ToList();
                Assert.Contains(after, m => m.Kind == "NoteOff" && m.Data1 == pitch);
                Assert.Contains(after, static m => m.Kind == "CC" && m.Data1 == 64 && m.Data2 == 0);
            },
            trials: 100,
            label: "B-24 Stop/Seek silence and CC64=0");
    }

    [Fact]
    public void B25_MetronomeScheduler_NonPositiveBarDenominatorNeverDividesByZero()
    {
        PropertyTest.ForAll(
            Gen.Int(-8, 12),
            Gen.Int(-8, 16),
            (num, den) =>
            {
                var song = new SongModel(
                    "b25",
                    "B25",
                    "b25.mid",
                    0,
                    480,
                    2000.0,
                    1920L,
                    0,
                    [],
                    [],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, Math.Max(1, num), Math.Max(1, den))],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    [new BarMarker(1, 0, 1920, 0.0, 2000.0, num, den)]);

                var scheduler = new MetronomeScheduler();
                scheduler.LoadSong(song);
                scheduler.ResetPlaybackCursor(0.0);
                Assert.True(scheduler.NextBeatIndex >= 0);
            },
            trials: 120,
            label: "B-25 MetronomeScheduler non-positive denominator");
    }

    [Fact]
    public void B26_StopwatchOutputScheduler_SparseLookaheadCancelAndConcurrentDisposeSafe()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 8),
            Gen.Int(5, 40),
            (noteCount, spacingMs) =>
            {
                var clock = new FakePracticeClock();
                var output = new FakeMidiOutput();
                using var scheduler = new StopwatchOutputScheduler(clock, output, startBackgroundThread: false);
                long gen = scheduler.CancelPending();

                for (int i = 0; i < noteCount; i++)
                {
                    long t = clock.MillisecondsToTicks((i + 1) * spacingMs);
                    scheduler.ScheduleNoteOn(t, 0, 60 + i, 90, gen);
                }

                // Stale generation cancelled immediately must never dispatch.
                long nextGen = scheduler.CancelPending();
                Assert.True(nextGen > gen);
                scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(5), 0, 72, 95, nextGen);

                clock.AdvanceMs((noteCount + 2) * spacingMs);
                _ = scheduler.ProcessDueEvents(clock.NowTicks);
                Assert.Single(output.SentMessages);
                Assert.Equal(72, output.SentMessages[0].Data1);
            },
            trials: 100,
            label: "B-26 StopwatchOutputScheduler generation & sparse dispatch");
    }

    [Fact]
    public void B27_PianoPlayerHandOptimizer_DenseChordsRemainFastAndDistinct()
    {
        PropertyTest.ForAll(
            Gen.Int(3, 5),
            Gen.Int(6, 20),
            (chordSize, chordCount) =>
            {
                var notes = new List<SongNote>(chordSize * chordCount);
                int idx = 0;
                for (int c = 0; c < chordCount; c++)
                {
                    long tick = c * 480L;
                    for (int k = 0; k < chordSize; k++)
                    {
                        notes.Add(new SongNote(idx++, 0, 0, 60 + (k * 2) + (c % 3), 80, tick, 480, tick, 500.0, HandAssignment.Right));
                    }
                }

                SongModel song = StavefallGenerators.BuildSongFromNotes("b27", 480, 1, [.. notes]);
                AutoFingeringResult res = PianoPlayerAutoFingerer.Generate(song, new AutoFingeringOptions { Depth = 5 });
                Assert.Equal(notes.Count, res.AnnotatedNoteCount);

                for (int c = 0; c < chordCount; c++)
                {
                    var fingers = Enumerable.Range(c * chordSize, chordSize).Select(i => res.Fingerings[i]).ToList();
                    Assert.Equal(chordSize, fingers.Distinct().Count());
                }
            },
            trials: 40,
            label: "B-27 Chord group consistency");
    }

    [Fact]
    public void B28_PianoPlayerAutoFingerer_ExistingFingeringsOverridePreventsPartialLossAndResurrection()
    {
        PropertyTest.ForAll(
            StavefallGenerators.RandomSong(minNotes: 6, maxNotes: 18, minTracks: 2, maxTracks: 2, includeFingerings: true),
            song =>
            {
                HandSplitResult split = HandSplitter.Split(song);

                // 1. Passing an explicit empty ExistingFingerings dictionary must NOT resurrect song.NoteFingerings on non-targeted hand.
                AutoFingeringResult cleared = PianoPlayerAutoFingerer.Generate(
                    song,
                    split.NoteHands,
                    new AutoFingeringOptions
                    {
                        HandScope = AutoFingeringHandScope.RightOnly,
                        ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
                        ExistingFingerings = new Dictionary<int, byte>()
                    });
                for (int i = 0; i < song.Notes.Count; i++)
                {
                    if (split.NoteHands[i] == HandAssignment.Left)
                    {
                        Assert.False(cleared.Fingerings.ContainsKey(i), $"Cleared MusicXML fingering on LH note {i} resurrected!");
                    }
                }

                // 2. Partial RightOnly followed by LeftOnly passing RightOnly's dictionary must preserve all RH fingerings.
                AutoFingeringResult combined = PianoPlayerAutoFingerer.Generate(
                    song,
                    split.NoteHands,
                    new AutoFingeringOptions
                    {
                        HandScope = AutoFingeringHandScope.LeftOnly,
                        ExistingPolicy = ExistingFingeringPolicy.ReplaceAll,
                        ExistingFingerings = cleared.Fingerings
                    });
                foreach (KeyValuePair<int, byte> kvp in cleared.Fingerings)
                {
                    Assert.Equal(kvp.Value, combined.Fingerings[kvp.Key]);
                }
            },
            trials: 100,
            label: "B-28 ExistingFingerings override");
    }

    [Fact]
    public void B29_PianoPlayerHandOptimizer_ManualDepth5To9AvoidsMidPhraseTailPopRepeats()
    {
        int[] twoOctaveC = [60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79, 81, 83, 84];
        PropertyTest.ForAll(
            Gen.OneOf(5, 6, 7, 8, 9),
            Gen.Int(10, twoOctaveC.Length),
            (depth, length) =>
            {
                var notes = new SongNote[length];
                for (int i = 0; i < length; i++)
                {
                    notes[i] = new SongNote(i, 0, 0, twoOctaveC[i], 80, i * 240L, 240L, i * 250.0, 250.0, HandAssignment.Right);
                }

                SongModel song = StavefallGenerators.BuildSongFromNotes("b29", 480, 1, notes);
                AutoFingeringResult res = PianoPlayerAutoFingerer.Generate(song, new AutoFingeringOptions { Depth = depth });
                Assert.Equal(length, res.Fingerings.Count);
                Assert.All(res.Fingerings.Values, static f => Assert.InRange(f, (byte)1, (byte)5));

                if (depth < 9)
                {
                    for (int i = 1; i < length; i++)
                    {
                        Assert.NotEqual(res.Fingerings[i - 1], res.Fingerings[i]);
                    }
                }
            },
            trials: 40,
            label: "B-29 Manual depth tail-pop");
    }

    [Fact]
    public void B30_PianoPlayerAutoFingerer_ProgressReportingThrottledAndMonotonic()
    {
        PropertyTest.ForAll(
            Gen.Int(450, 1200),
            noteCount =>
            {
                var notes = new SongNote[noteCount];
                for (int i = 0; i < noteCount; i++)
                {
                    int pitch = 60 + (i % 8);
                    notes[i] = new SongNote(i, 0, 0, pitch, 80, i * 120L, 120L, i * 125.0, 125.0, HandAssignment.Right);
                }

                SongModel song = StavefallGenerators.BuildSongFromNotes("b30", 480, 1, notes);
                var reports = new List<AutoFingeringProgress>();
                var progress = new SyncProgress<AutoFingeringProgress>(reports.Add);

                _ = PianoPlayerAutoFingerer.Generate(song, new AutoFingeringOptions { Depth = 5 }, progress);

                int step = Math.Max(1, noteCount / 200);
                int maxExpectedReports = (noteCount / step) + 3;
                Assert.True(reports.Count <= maxExpectedReports, $"Unthrottled progress callback count: {reports.Count} (max {maxExpectedReports}) for {noteCount} notes");
                Assert.True(reports.Count < noteCount);
                int prev = 0;
                foreach (AutoFingeringProgress p in reports)
                {
                    Assert.True(p.ProcessedNotes >= prev);
                    Assert.InRange(p.ProgressFraction, 0.0, 1.0);
                    prev = p.ProcessedNotes;
                }

                Assert.Equal(reports[^1].TotalNotes, reports[^1].ProcessedNotes);
            },
            trials: 20,
            label: "B-30 IProgress throttling");
    }

    [Fact]
    public void B33_RunHistoryStore_LockFailurePendingSafetyAndRemoveNonResurrection()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 2),
            extraRuns =>
            {
                string dir = Path.Combine(_scratchRoot, "b33_" + Guid.NewGuid().ToString("N"));
                var store = new RunHistoryStore(dir);
                DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

                _ = store.RecordRun(MakeRun("r-init", "song-a", baseUtc, 80.0));
                Assert.Equal(0, store.PendingRunCount);

                using (var lockStream = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    for (int i = 0; i < extraRuns; i++)
                    {
                        _ = store.RecordRun(MakeRun($"r-lock-{i}", "song-a", baseUtc.AddMinutes(i + 1), 90.0));
                    }

                    Assert.Equal(extraRuns, store.PendingRunCount);
                    // RemoveRunsForSong while locked must purge pending runs so they never resurrect on unlock+Flush.
                    _ = store.RemoveRunsForSong("song-a");
                }

                store.Flush();
                Assert.DoesNotContain(store.GetBySong("song-a"), static r => r.Id.StartsWith("r-lock-", StringComparison.Ordinal));
                _ = store.RemoveRunsForSong("song-a");
                Assert.Empty(store.GetBySong("song-a"));
            },
            trials: 2,
            label: "B-33 RunHistoryStore lock & purge");
    }

    [Fact]
    public void B34_AtomicFileHelper_QuarantineNeverCollidesAndLibraryRecoversCleanly()
    {
        PropertyTest.ForAll(
            Gen.Int(2, 8),
            burstCount =>
            {
                string dir = Path.Combine(_scratchRoot, "b34_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var quarantined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < burstCount; i++)
                {
                    string file = Path.Combine(dir, "index.json");
                    File.WriteAllText(file, $"corrupt-{i}");
                    string? backup = AtomicFileHelper.TryQuarantineCorruptFile(file, new JsonException("corrupt"));
                    Assert.NotNull(backup);
                    Assert.True(quarantined.Add(backup!), $"Quarantine filename collision on iter {i}: {backup}");
                }

                string libDir = Path.Combine(dir, "lib");
                Directory.CreateDirectory(libDir);
                File.WriteAllText(Path.Combine(libDir, "library.json"), """[{"id":"broken"}]""");
                var lib = new LibraryService(libDir);
                Assert.Empty(lib.GetAll());
                Assert.Equal("[]", File.ReadAllText(Path.Combine(libDir, "library.json")).Trim());
            },
            trials: 15,
            label: "B-34 Quarantine uniqueness & recovery");
    }

    [Fact]
    public void B35_StavefallJsonContext_AppSettingsRejectsUndefinedEnumIntsAndGuardsNullStrings()
    {
        PropertyTest.ForAll(
            Gen.OneOf(-5, -1, 99, 255),
            badEnumInt =>
            {
                string badJson = string.Create(CultureInfo.InvariantCulture, $"{{\"outputMode\":{badEnumInt}}}");
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(badJson, StavefallJsonContext.Default.AppSettings));

                string nullStringsJson = """{"theme":null,"rightHandColor":null,"leftHandColor":null}""";
                AppSettings? parsed = JsonSerializer.Deserialize(nullStringsJson, StavefallJsonContext.Default.AppSettings);
                Assert.NotNull(parsed);
                AppSettings normalized = parsed!.Normalize();
                Assert.False(string.IsNullOrEmpty(normalized.Theme));
                Assert.False(string.IsNullOrEmpty(normalized.RightHandColor));
                Assert.False(string.IsNullOrEmpty(normalized.LeftHandColor));
            },
            trials: 40,
            label: "B-35 AppSettings JSON enum & null-string safety");
    }

    [Fact]
    public void B36_StoragePathCoordinator_SameCoordinatorNestedReentrantExecuteAndFlushNeverDeadlocks()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 5),
            depth =>
            {
                string file = Path.Combine(_scratchRoot, $"b36_{Guid.NewGuid():N}.json");
                StoragePathCoordinator coordinator = StoragePathCoordinator.ForPath(file);
                var order = new List<int>();

                void Recurse(int level)
                {
                    order.Add(level);
                    if (level < depth)
                    {
                        coordinator.ExecuteSync(() => Recurse(level + 1));
                    }

                    Assert.True(coordinator.Flush(TimeSpan.FromSeconds(2)));
                }

                coordinator.ExecuteSync(() => Recurse(1));
                Assert.Equal(Enumerable.Range(1, depth).ToArray(), order);
            },
            trials: 25,
            label: "B-36 Same-coordinator re-entrant ExecuteSync/Flush");
    }

    [Fact]
    public void B37_LibraryService_RejectsInvalidNumericAndEnumEntriesOnLoad()
    {
        Gen<string> badEntryJsonGen = Gen.OneOf(
            """[{"id":"a","title":"T","fileName":"a.mid","durationMs":-5,"noteCount":1,"trackCount":1,"splitPoint":60}]""",
            """[{"id":"a","title":"T","fileName":"a.mid","durationMs":1000,"noteCount":-1,"trackCount":1,"splitPoint":60}]""",
            """[{"id":"a","title":"T","fileName":"a.mid","durationMs":1000,"noteCount":1,"trackCount":1,"splitPoint":999}]""",
            """[{"id":"a","title":"T","fileName":"a.mid","durationMs":1000,"noteCount":1,"trackCount":1,"splitPoint":60,"bestScore":150}]""",
            """[{"id":"","title":"T","fileName":"a.mid","durationMs":1000,"noteCount":1,"trackCount":1,"splitPoint":60}]""");

        PropertyTest.ForAll(
            badEntryJsonGen,
            badJson =>
            {
                string dir = Path.Combine(_scratchRoot, "b37_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "library.json"), badJson);
                var svc = new LibraryService(dir);
                Assert.Empty(svc.GetAll());
            },
            trials: 20,
            label: "B-37 LibraryService invalid entry rejection");
    }

    [Fact]
    public void B38_SettingsStore_TransientReadLockNeverOverwritesPersistedSettings()
    {
        PropertyTest.ForAll(
            Gen.Int(36, 84),
            splitPoint =>
            {
                string dir = Path.Combine(_scratchRoot, "b38_" + Guid.NewGuid().ToString("N"));
                var store = new SettingsStore(dir);
                store.Save(new AppSettings { SplitPoint = splitPoint });

                using (var lockStream = new FileStream(store.SettingsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    AppSettings fallback = store.Load();
                    Assert.NotNull(fallback);
                }

                // After lock clears, fresh load must still return the user's persisted splitPoint!
                var fresh = new SettingsStore(dir);
                Assert.Equal(splitPoint, fresh.Load().SplitPoint);
            },
            trials: 2,
            label: "B-38 SettingsStore transient read lock");
    }

    [Fact]
    public void B39_AtomicFileHelper_WritesUtf8NoBomAndLeavesZeroTmpFiles()
    {
        PropertyTest.ForAll(
            Gen.String(0, 256),
            payload =>
            {
                string dir = Path.Combine(_scratchRoot, "b39_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, "data.txt");

                AtomicFileHelper.WriteAllTextAtomic(target, payload);
                byte[] raw = File.ReadAllBytes(target);
                Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "Unexpected UTF-8 BOM.");
                Assert.Equal(payload, Encoding.UTF8.GetString(raw));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            },
            trials: 40,
            label: "B-39 AtomicFileHelper UTF-8 no-BOM & no .tmp");
    }

    [Fact]
    public void B41_MidiDeviceManager_ConcurrentNotifyDeviceChangedAndDisposeNeverThrows()
    {
        PropertyTest.ForAll(
            Gen.Int(2, 10),
            bursts =>
            {
                string dir = Path.Combine(_scratchRoot, "b41_" + Guid.NewGuid().ToString("N"));
                var input = new FakeMidiInput();
                input.Devices.Add(new MidiDeviceInfo(0, "USB Piano", true));
                var output = new FakeMidiOutput();
                var manager = new MidiDeviceManager(input, output, new SettingsStore(dir), debounceDelay: TimeSpan.FromMilliseconds(1), enableBackgroundPolling: false, ownsDevices: false);

                var errors = new ConcurrentQueue<Exception>();
                Parallel.Invoke(
                    () =>
                    {
                        for (int i = 0; i < bursts; i++)
                        {
                            try
                            {
                                manager.NotifyDeviceChanged();
                            }
                            catch (ObjectDisposedException ex)
                            {
                                errors.Enqueue(ex);
                            }
                        }
                    },
                    manager.Dispose);

                Assert.Empty(errors);
            },
            trials: 25,
            label: "B-41 MidiDeviceManager concurrent NotifyDeviceChanged + Dispose");
    }

    [Fact]
    public void B42_MidiDevice_OpenCloseLifecycleMaintainsZeroHandleLeakAndReentrantSafety()
    {
        PropertyTest.ForAll(
            Gen.Int(2, 12),
            cycles =>
            {
                var input = new FakeMidiInput();
                input.Devices.Add(new MidiDeviceInfo(0, "USB Piano", true));
                var output = new FakeMidiOutput();
                output.Devices.Add(new MidiDeviceInfo(0, "USB Piano Out", false));

                for (int i = 0; i < cycles; i++)
                {
                    Assert.True(input.Open(0, out _));
                    Assert.True(output.Open(0, out _));
                    input.Close();
                    output.Close();
                    Assert.Equal(0, input.OpenHandleBalance);
                    Assert.Equal(0, output.OpenHandleBalance);
                }

                input.Dispose();
                output.Dispose();
                Assert.Equal(0, input.OpenHandleBalance);
                Assert.Equal(0, output.OpenHandleBalance);
            },
            trials: 50,
            label: "B-42 MIDI open/close handle balance");
    }

    [Fact]
    public void B43_MidiDeviceManager_VirtualPortsExcludedAndStandInPreservesSavedDevice()
    {
        Gen<string> virtualPortGen = Gen.OneOf("loopMIDI Port", "MIDI Yoke NT: 1", "Microsoft GS Wavetable Synth", "IAC Driver Bus 1");
        PropertyTest.ForAll(
            virtualPortGen,
            Gen.OneOf("Yamaha P-125", "Kawai ES120", "Casio PX-S1100"),
            (virtualName, usbName) =>
            {
                string dir = Path.Combine(_scratchRoot, "b43_" + Guid.NewGuid().ToString("N"));
                var store = new SettingsStore(dir);
                store.Save(new AppSettings { LastInputDeviceName = "Saved Roland FP-30X" });

                var input = new FakeMidiInput();
                input.Devices.Add(new MidiDeviceInfo(0, virtualName, true));
                input.Devices.Add(new MidiDeviceInfo(1, usbName, true));
                var output = new FakeMidiOutput();

                using var manager = new MidiDeviceManager(input, output, store, enableBackgroundPolling: false, ownsDevices: false);
                manager.RefreshDevices();

                // Stand-in USB piano may connect (never virtual port), and saved preference must NEVER be overwritten by stand-in!
                if (input.CurrentDevice is not null)
                {
                    Assert.Equal(usbName, input.CurrentDevice.Name);
                }

                Assert.Equal("Saved Roland FP-30X", store.Load().LastInputDeviceName);
            },
            trials: 30,
            label: "B-43 Virtual port exclusion & saved-device preservation");
    }

    [Fact]
    public void B44_KeyboardMidiMapper_OverlappingKeysRefCountPreventsPrematureNoteOff()
    {
        var clock = new FakePracticeClock();
        PropertyTest.ForAll(
            Gen.Int(KeyboardMidiMapper.MinOctaveShift, KeyboardMidiMapper.MaxOctaveShift),
            Gen.Int(-2, 2),
            (initialShift, midShift) =>
            {
                var mapper = new KeyboardMidiMapper(clock, baseOctave: 4);
                mapper.SetOctaveShift(initialShift);

                // Comma (lower row C5) and Q (upper row C5) map to the exact same MIDI pitch.
                MidiInputEvent? e1 = mapper.HandleKeyDown(MidiKeyboardKey.Comma);
                MidiInputEvent? e2 = mapper.HandleKeyDown(MidiKeyboardKey.Q);
                if (e1 is not null && e2 is not null && e1.Value.NoteNumber == e2.Value.NoteNumber)
                {
                    mapper.ShiftOctave(midShift);
                    // Releasing Comma while Q is still held must NOT emit NoteOff!
                    Assert.Null(mapper.HandleKeyUp(MidiKeyboardKey.Comma));
                    MidiInputEvent? finalOff = mapper.HandleKeyUp(MidiKeyboardKey.Q);
                    Assert.NotNull(finalOff);
                    Assert.True(finalOff.Value.IsNoteOff);
                    Assert.Equal(e1.Value.NoteNumber, finalOff.Value.NoteNumber);
                    Assert.Equal(0, mapper.HeldNoteCount);
                }
            },
            trials: 60,
            label: "B-44 Overlapping key refcount");
    }

    [Fact]
    public void B55_BuildStoreImportScript_PreservesHostedUrlsEofCrlfAndCleansStaleFiles()
    {
        string scriptPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "scripts", "build-store-import.py");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        // Verify the script's critical regression invariants directly via Python when python is available on PATH.
        string pyProbe = """
            import importlib.util, pathlib, tempfile, sys
            spec = importlib.util.spec_from_file_location("bsi", sys.argv[1])
            mod = importlib.util.module_from_spec(spec)
            sys.modules[spec.name] = mod
            spec.loader.exec_module(mod)
            for ends_crlf in (False, True):
                rows = [list(mod.EXPECTED_HEADER), ["Description", "2", "Text", ""] + ["Desc"] * 8]
                with tempfile.TemporaryDirectory() as td:
                    p = pathlib.Path(td) / "listingData-test.csv"
                    mod.write_partner_center_csv(p, rows, ends_with_crlf=ends_crlf)
                    raw = p.read_bytes()
                    assert raw.startswith(b"\xef\xbb\xbf"), "Missing UTF-8 BOM"
                    assert raw.endswith(b"\r\n") == ends_crlf, f"EOF CRLF mismatch for {ends_crlf}"
                    stale = pathlib.Path(td) / "stale.png"
                    stale.write_bytes(b"old")
                    removed = mod.clean_unreferenced_output_files(pathlib.Path(td), p, set())
                    assert removed == ["stale.png"] and not stale.exists()
            print("PY_B55_OK")
            """;

        var psi = new ProcessStartInfo("python", ["-B", "-c", pyProbe, scriptPath])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            using Process? proc = Process.Start(psi);
            Assert.NotNull(proc);
            string stdout = proc!.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(10_000), "Python verification timed out.");
            Assert.True(proc.ExitCode == 0, $"Python B-55 check failed ({proc.ExitCode}): {stderr}");
            Assert.Contains("PY_B55_OK", stdout, StringComparison.Ordinal);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Fallback static contract check if python is absent on a stripped CI runner.
            string text = File.ReadAllText(scriptPath);
            Assert.Contains("is_hosted_partner_center_url", text, StringComparison.Ordinal);
            Assert.Contains("clean_unreferenced_output_files", text, StringComparison.Ordinal);
            Assert.Contains("ends_with_crlf", text, StringComparison.Ordinal);
        }
    }

    private static PracticeRunResult MakeRun(string id, string songId, DateTime utc, double accuracy)
        => new(id, songId, "Song", utc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, accuracy, 10, 8, 1, 1, 0, 0, 10, new Dictionary<int, int>());

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
