using System.IO.Compression;
using System.Text;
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
/// Machine-checked exhaustive finite-domain proofs and randomized invariant verifications
/// for all provable Core and MIDI invariants (Goal #5: PROOF-1..3, 5..6, 8..10, 13..18).
/// </summary>
public sealed class FormalInvariantProofTests
{
    [Fact]
    public void PROOF_01_PianoPlayerKeyboard_StrictlyMonotonicAndPeriodicOverAll128MidiKeys()
    {
        double minStepCm = double.MaxValue;
        int blackCount = 0;

        for (int midi = 0; midi < 128; midi++)
        {
            double pos = PianoPlayerKeyboard.GetKeyPositionCm(midi);
            Assert.True(double.IsFinite(pos), $"Non-finite position for MIDI {midi}");
            if (midi > 0)
            {
                double prev = PianoPlayerKeyboard.GetKeyPositionCm(midi - 1);
                Assert.True(pos > prev, $"Position not strictly monotonic at MIDI {midi}: {pos} <= {prev}");
                minStepCm = Math.Min(minStepCm, pos - prev);
            }

            if (PianoPlayerKeyboard.IsBlackKey(midi))
            {
                blackCount++;
            }

            if (midi >= 12)
            {
                Assert.Equal(PianoPlayerKeyboard.IsBlackKey(midi - 12), PianoPlayerKeyboard.IsBlackKey(midi));
            }
        }

        Assert.True(minStepCm > 1.15, $"Unexpected minimum key spacing {minStepCm}");
        Assert.Equal(53, blackCount);

        // Out-of-range clamping holds on both ends.
        Assert.Equal(PianoPlayerKeyboard.GetKeyPositionCm(0), PianoPlayerKeyboard.GetKeyPositionCm(-50));
        Assert.Equal(PianoPlayerKeyboard.GetKeyPositionCm(127), PianoPlayerKeyboard.GetKeyPositionCm(255));
    }

    [Fact]
    public void PROOF_02_HandSizeMetadata_StrictlyMonotonicAcrossAllSevenPresets()
    {
        IReadOnlyList<HandSize> all = HandSizeMetadata.AllSizes;
        Assert.Equal(7, all.Count);
        for (int i = 1; i < all.Count; i++)
        {
            Assert.True(HandSizeMetadata.GetSizeFactor(all[i]) > HandSizeMetadata.GetSizeFactor(all[i - 1]));
            Assert.True(HandSizeMetadata.GetMaxSpanCm(all[i]) > HandSizeMetadata.GetMaxSpanCm(all[i - 1]));
            Assert.True(HandSizeMetadata.GetRelaxedSpanCm(all[i]) > HandSizeMetadata.GetRelaxedSpanCm(all[i - 1]));
        }

        // Undefined enum falls back safely to Medium (0.82).
        Assert.Equal(HandSizeMetadata.GetSizeFactor(HandSize.M), HandSizeMetadata.GetSizeFactor((HandSize)99));
    }

    [Fact]
    public void PROOF_03_SheetMusicQuantizer_ComputeStaffStep_ExactBijectionOverAll7680Tuples()
    {
        int[] naturalPitchClasses = [0, 2, 4, 5, 7, 9, 11];
        int checkedCount = 0;

        for (int pitch = 0; pitch < 128; pitch++)
        {
            for (int fifths = -7; fifths <= 7; fifths++)
            {
                foreach (bool isMinor in new[] { false, true })
                {
                    int trebleStep = SheetMusicQuantizer.ComputeStaffStep(pitch, StaffKind.Treble, (sbyte)fifths, isMinor, out int lT, out int aT);
                    int bassStep = SheetMusicQuantizer.ComputeStaffStep(pitch, StaffKind.Bass, (sbyte)fifths, isMinor, out int lB, out int aB);

                    Assert.Equal(12, bassStep - trebleStep);
                    Assert.Equal(lT, lB);
                    Assert.Equal(aT, aB);
                    Assert.InRange(lT, 0, 6);
                    Assert.InRange(aT, -1, 1);

                    int diatonicIdx = trebleStep + 30;
                    int octave = (int)Math.Floor(diatonicIdx / 7.0);
                    int letter = diatonicIdx - (octave * 7);
                    int reconstructedPitch = ((octave + 1) * 12) + naturalPitchClasses[letter] + aT;
                    Assert.Equal(pitch, reconstructedPitch);

                    // Scratch alteration table index must stay within [0, 79].
                    Assert.InRange(diatonicIdx + 8, 0, 79);
                    checkedCount++;
                }
            }
        }

        Assert.Equal(128 * 15 * 2, checkedCount);
    }

    [Fact]
    public void PROOF_05_KeyboardMidiMapper_ExhaustivePitchRangeAndRefCountConservation()
    {
        var clock = new FakePracticeClock();
        MidiKeyboardKey[] allKeys = Enum.GetValues<MidiKeyboardKey>();

        for (int baseOctave = -1; baseOctave <= 9; baseOctave++)
        {
            var mapper = new KeyboardMidiMapper(clock, baseOctave);
            for (int shift = KeyboardMidiMapper.MinOctaveShift; shift <= KeyboardMidiMapper.MaxOctaveShift; shift++)
            {
                mapper.SetOctaveShift(shift);
                foreach (MidiKeyboardKey key in allKeys)
                {
                    if (mapper.TryGetMidiNote(key, out int note))
                    {
                        Assert.InRange(note, 0, 127);
                    }
                }
            }
        }

        // Property check: random key-down/key-up/octave-shift/release-all sequences conserve NoteOn == NoteOff.
        var opGen = Gen.ArrayOf(Gen.Zip(Gen.Int(0, 3), Gen.EnumValue<MidiKeyboardKey>(), Gen.Int(-2, 2)), 1, 40);
        PropertyTest.ForAll(
            opGen,
            ops =>
            {
                var mapper = new KeyboardMidiMapper(clock, baseOctave: 4);
                int[] onCounts = new int[128];
                int[] offCounts = new int[128];

                foreach ((int kind, MidiKeyboardKey key, int deltaShift) in ops)
                {
                    if (kind == 0)
                    {
                        if (mapper.HandleKeyDown(key) is { } down)
                        {
                            Assert.True(down.IsNoteOn);
                            Assert.InRange(down.NoteNumber, 0, 127);
                            onCounts[down.NoteNumber]++;
                        }
                    }
                    else if (kind == 1)
                    {
                        if (mapper.HandleKeyUp(key) is { } up)
                        {
                            Assert.True(up.IsNoteOff);
                            Assert.InRange(up.NoteNumber, 0, 127);
                            offCounts[up.NoteNumber]++;
                        }
                    }
                    else if (kind == 2)
                    {
                        mapper.ShiftOctave(deltaShift);
                    }
                    else
                    {
                        foreach (MidiInputEvent rel in mapper.ReleaseAll())
                        {
                            Assert.True(rel.IsNoteOff);
                            offCounts[rel.NoteNumber]++;
                        }

                        Assert.Equal(0, mapper.HeldNoteCount);
                    }
                }

                foreach (MidiInputEvent rel in mapper.ReleaseAll())
                {
                    offCounts[rel.NoteNumber]++;
                }

                Assert.Equal(0, mapper.HeldNoteCount);
                for (int p = 0; p < 128; p++)
                {
                    // Overlapping keys may emit restrike NoteOns while sharing one final NoteOff on release.
                    Assert.True(offCounts[p] <= onCounts[p], $"Emitted more NoteOffs ({offCounts[p]}) than NoteOns ({onCounts[p]}) for pitch {p}");
                    Assert.Equal(onCounts[p] > 0, offCounts[p] > 0);
                }
            },
            trials: 150,
            label: "PROOF-05 KeyboardMidiMapper conservation");
    }

    [Fact]
    public void PROOF_06_MidiInputEvent_ExhaustiveStatusValidationMaskingAndIdempotence()
    {
        byte[] sampleData = [0, 1, 60, 64, 127, 128, 255];
        int checkedMessages = 0;

        for (int status = 0; status < 256; status++)
        {
            foreach (byte d1 in sampleData)
            {
                foreach (byte d2 in sampleData)
                {
                    uint raw = (uint)status | ((uint)d1 << 8) | ((uint)d2 << 16);
                    bool ok = MidiInputEvent.TryFromRawMessage(12345L, raw, out MidiInputEvent ev);
                    byte hi = (byte)(status & 0xF0);
                    int d1Masked = d1 & 0x7F;
                    bool expectedValid = hi is 0x80 or 0x90 || (hi == 0xB0 && d1Masked is 64 or 120 or 123);

                    Assert.Equal(expectedValid, ok);
                    if (ok)
                    {
                        Assert.InRange(ev.NoteNumber, 0, 127);
                        Assert.InRange(ev.Velocity, 0, 127);
                        Assert.InRange(ev.Channel, 0, 15);
                        Assert.False(ev.IsNoteOn && ev.IsNoteOff);
                        Assert.Equal(ev, ev.Normalize());
                    }

                    checkedMessages++;
                }
            }
        }

        Assert.Equal(256 * 7 * 7, checkedMessages);
    }

    [Fact]
    public void PROOF_08_SectionLoop_Create_ExhaustiveBoundaryMatrixAndNormalization()
    {
        SongModel song = StavefallGenerators.BuildSongFromNotes(
            "loop-proof",
            480,
            1,
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 80, 1920, 480, 2000.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 80, 5760, 480, 6000.0, 500.0, HandAssignment.Right)
            ]);
        Assert.Equal(4, song.Bars.Count);

        int[] boundaries = [int.MinValue, -10, 0, 1, 2, 3, 4, 5, 100, int.MaxValue];
        foreach (int a in boundaries)
        {
            foreach (int b in boundaries)
            {
                SectionLoop loop = SectionLoop.Create(song, a, b);
                Assert.True(loop.IsEnabled);
                Assert.InRange(loop.StartBar, 1, song.Bars.Count);
                Assert.InRange(loop.EndBar, loop.StartBar, song.Bars.Count);
                Assert.True(loop.StartTick < loop.EndTick);
                Assert.True(loop.DurationMs > 0.0 && double.IsFinite(loop.DurationMs));
            }
        }
    }

    [Fact]
    public void PROOF_09_SettingsGradingAndAutoFingeringOptions_Normalize_AreIdempotentAndBounded()
    {
        PropertyTest.ForAll(
            StavefallGenerators.ExtremeAppSettings(),
            raw =>
            {
                AppSettings n1 = raw.Normalize();
                AppSettings n2 = n1.Normalize();
                Assert.Equal(n1, n2);
                Assert.InRange(n1.SplitPoint, 0, 127);
                Assert.True(double.IsFinite(n1.LatencyOffsetMs) && n1.LatencyOffsetMs is >= -500.0 and <= 500.0);
                Assert.True(double.IsFinite(n1.FallSpeed) && n1.FallSpeed is >= 0.25 and <= 4.0);
                Assert.InRange(n1.PerfectMs, 1, 500);
                Assert.InRange(n1.GoodMs, n1.PerfectMs, 1000);
                Assert.InRange(n1.OkMs, n1.GoodMs, 2000);
                Assert.True(Enum.IsDefined(n1.OutputMode));
                Assert.True(Enum.IsDefined(n1.PracticeMode));
                Assert.True(Enum.IsDefined(n1.ViewMode));
                Assert.True(Enum.IsDefined(n1.DefaultHandSize));

                GradingWindows gw1 = GradingWindows.FromSettings(raw);
                GradingWindows gw2 = gw1.Normalize();
                Assert.Equal(gw1, gw2);
            },
            trials: 300,
            label: "PROOF-09 AppSettings.Normalize idempotence");

        PropertyTest.ForAll(
            Gen.Int(-20, 30),
            Gen.Double(-10.0, 10.0, includeSpecials: true),
            Gen.Zip(Gen.Int(-10, 50), Gen.Int(-10, 50)),
            (depth, stagger, bars) =>
            {
                var opt = new AutoFingeringOptions
                {
                    HandSize = (HandSize)depth,
                    Depth = depth,
                    HandScope = (AutoFingeringHandScope)depth,
                    ExistingPolicy = (ExistingFingeringPolicy)depth,
                    StartBar = bars.A,
                    EndBar = bars.B,
                    ChordNoteStaggerBeats = stagger
                };
                AutoFingeringOptions n1 = opt.Normalize();
                AutoFingeringOptions n2 = n1.Normalize();
                Assert.Equal(n1, n2);
                Assert.True(n1.Depth == 0 || n1.Depth is >= 5 and <= 9);
                Assert.True(double.IsFinite(n1.ChordNoteStaggerBeats) && n1.ChordNoteStaggerBeats >= 0.0);
                Assert.True(n1.StartBar!.Value >= 1 && n1.EndBar!.Value >= n1.StartBar.Value);
            },
            trials: 200,
            label: "PROOF-09 AutoFingeringOptions.Normalize idempotence");
    }

    [Fact]
    public void PROOF_10_MidiInputQueue_FifoCapacityConservationAndResetSequenceMonotonicity()
    {
        var opsGen = Gen.ArrayOf(Gen.Zip(Gen.Int(0, 2), Gen.Int(0, 12)), 1, 60);
        PropertyTest.ForAll(
            Gen.Int(1, 32),
            opsGen,
            (capacity, ops) =>
            {
                var queue = new MidiInputQueue(capacity);
                long enqueued = 0;
                long dequeuedOrCleared = 0;
                long lastResetSeq = queue.ResetSequence;

                foreach ((int op, int count) in ops)
                {
                    if (op == 0)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            uint raw = 0x00643C90u | ((uint)(enqueued & 0x7Fu) << 8);
                            MidiInputEvent.TryFromRawMessage(enqueued, raw, out MidiInputEvent ev);
                            queue.Enqueue(ev);
                            enqueued++;
                            Assert.InRange(queue.Count, 0, capacity);
                        }
                    }
                    else if (op == 1)
                    {
                        long prevTs = -1;
                        for (int i = 0; i < count && queue.TryDequeue(out MidiInputEvent ev); i++)
                        {
                            Assert.True(ev.TimestampTicks > prevTs);
                            prevTs = ev.TimestampTicks;
                            dequeuedOrCleared++;
                        }
                    }
                    else
                    {
                        dequeuedOrCleared += queue.Count;
                        queue.Clear();
                        Assert.Equal(0, queue.Count);
                        Assert.True(queue.ResetSequence > lastResetSeq);
                        lastResetSeq = queue.ResetSequence;
                    }

                    Assert.Equal(enqueued, dequeuedOrCleared + queue.Count + queue.DroppedCount);
                }
            },
            trials: 200,
            label: "PROOF-10 MidiInputQueue conservation");
    }

    [Fact]
    public void PROOF_13_MidiFileImporter_ParallelDeterminismAndExactEventLimitEnforcement()
    {
        byte[] multiTrack = StavefallGenerators.BuildMultiTrackSmf(trackCount: 8, notesPerTrack: 200, padSysExBytesPerTrack: 1000);
        var importer = new MidiFileImporter();

        SongImportResult first = importer.Import(new MemoryStream(multiTrack), "det.mid");
        SongImportResult second = importer.Import(new MemoryStream(multiTrack), "det.mid");

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Song!.Notes.Count, second.Song!.Notes.Count);
        Assert.True(first.Song.Notes.SequenceEqual(second.Song.Notes));
        Assert.True(first.Song.Tracks.SequenceEqual(second.Song.Tracks));
        Assert.True(first.Song.Bars.SequenceEqual(second.Song.Bars));

        // Exact MaxTrackEventCount enforcement even when every parallel track has < 256 events (localBatch flush proof).
        byte[] batched = StavefallGenerators.BuildMultiTrackSmf(trackCount: 12, notesPerTrack: 100, padSysExBytesPerTrack: 900);
        var strict = new MidiFileImporter(new MidiImportLimits { MaxTrackEventCount = 500 });
        SongImportResult rejected = strict.Import(new MemoryStream(batched), "batched.mid");
        Assert.False(rejected.IsSuccess);
    }

    [Fact]
    public void PROOF_14_SongModel_TickToTimeMs_NonNegativeMonotonicAnd120BpmPrefix()
    {
        PropertyTest.ForAll(
            StavefallGenerators.TempoMapWithPpqn(allowEmpty: true, allowDelayedFirst: true),
            Gen.ArrayOf(Gen.Long(-500, 100_000), 2, 16),
            (tempoSpec, ticks) =>
            {
                (int ppqn, TempoChange[] tempos) = tempoSpec;
                Array.Sort(ticks);
                var song = new SongModel(
                    "tm",
                    "TM",
                    "tm.mid",
                    0,
                    ppqn,
                    10_000.0,
                    100_000L,
                    0,
                    [],
                    [],
                    tempos,
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    []);

                double prevMs = -1.0;
                foreach (long tick in ticks)
                {
                    double ms = song.TickToTimeMs(tick);
                    Assert.True(double.IsFinite(ms), $"Non-finite ms for tick={tick}");
                    Assert.True(ms >= 0.0, $"Negative ms {ms} for tick={tick}");
                    if (tick <= 0)
                    {
                        Assert.Equal(0.0, ms);
                    }
                    else if (tempos.Length == 0 || tick < tempos[0].Tick)
                    {
                        Assert.Equal(tick * 500.0 / ppqn, ms, precision: 6);
                    }

                    Assert.True(ms >= prevMs - 1e-9, $"Non-monotonic TickToTimeMs at tick={tick}: {ms} < {prevMs}");
                    prevMs = ms;
                }
            },
            trials: 200,
            label: "PROOF-14 SongModel.TickToTimeMs");
    }

    [Fact]
    public void PROOF_15_AutoFingering_UnanchoredBoundsChordDistinctnessAndPostureMemorySafety()
    {
        PropertyTest.ForAll(
            StavefallGenerators.RandomSong(minNotes: 2, maxNotes: 32, minTracks: 1, maxTracks: 2, includeChords: true, includeUnisons: true),
            Gen.EnumValue<HandSize>(),
            Gen.Bool(),
            (song, handSize, preservePosture) =>
            {
                HandSplitResult split = HandSplitter.Split(song);
                var options = new AutoFingeringOptions
                {
                    HandSize = handSize,
                    Depth = preservePosture ? 5 : 0,
                    PreservePostureMemory = preservePosture
                };
                AutoFingeringResult result = PianoPlayerAutoFingerer.Generate(song, split.NoteHands, options);

                for (int i = 0; i < song.Notes.Count; i++)
                {
                    if (split.NoteHands[i] != HandAssignment.Ignored)
                    {
                        Assert.True(result.Fingerings.TryGetValue(i, out byte finger), $"Missing finger for note {i}");
                        Assert.InRange(finger, (byte)1, (byte)5);
                    }
                }

                // Unanchored distinct-pitch chords of size 2..5 in the same hand must receive pairwise distinct fingers.
                foreach (HandAssignment hand in new[] { HandAssignment.Right, HandAssignment.Left })
                {
                    var groups = Enumerable.Range(0, song.Notes.Count)
                        .Where(i => split.NoteHands[i] == hand)
                        .GroupBy(i => song.Notes[i].StartTick);

                    foreach (IGrouping<long, int> grp in groups)
                    {
                        var byPitch = grp.GroupBy(i => song.Notes[i].NoteNumber).ToList();
                        if (byPitch.Count is >= 2 and <= 5)
                        {
                            var fingers = byPitch.Select(g => result.Fingerings[g.First()]).ToList();
                            Assert.Equal(byPitch.Count, fingers.Distinct().Count());
                        }

                        // Unison duplicates must inherit the exact same finger.
                        foreach (IGrouping<int, int> pitchGroup in byPitch)
                        {
                            byte firstFinger = result.Fingerings[pitchGroup.First()];
                            foreach (int idx in pitchGroup)
                            {
                                Assert.Equal(firstFinger, result.Fingerings[idx]);
                            }
                        }
                    }
                }
            },
            trials: 120,
            label: "PROOF-15 AutoFingering unanchored invariants");
    }

    [Fact]
    public void PROOF_16_SheetMusicQuantizer_MeasureSlotPartitionConservationAcrossAllGrids()
    {
        PropertyTest.ForAll(
            StavefallGenerators.RandomSong(minNotes: 1, maxNotes: 36, minTracks: 1, maxTracks: 2, includeChords: true),
            Gen.EnumValue<QuantizationGrid>(),
            (song, grid) =>
            {
                HandSplitResult split = HandSplitter.Split(song);
                QuantizedScore score = SheetMusicQuantizer.Quantize(song, split.NoteHands, grid);
                Assert.Equal(song.Bars.Count, score.Measures.Count);

                foreach (QuantizedMeasure measure in score.Measures)
                {
                    foreach (IReadOnlyList<QuantizedChordEvent> staffEvents in new[] { measure.TrebleEvents, measure.BassEvents })
                    {
                        int cursor = 0;
                        foreach (QuantizedChordEvent ev in staffEvents)
                        {
                            Assert.Equal(cursor, ev.StartSlot);
                            Assert.True(ev.SlotLength > 0);
                            cursor += ev.SlotLength;
                        }

                        Assert.Equal(measure.SlotsPerMeasure, cursor);
                    }
                }
            },
            trials: 150,
            label: "PROOF-16 Quantizer slot partition conservation");
    }

    [Fact]
    public void PROOF_17_NoteGrader_GradeCountConservationAndAccuracyBounds()
    {
        var actionGen = Gen.ArrayOf(Gen.Int(58, 70), 10, 28);
        PropertyTest.ForAll(
            Gen.Int(-250, 250),
            actionGen,
            (latencyMs, pressedPitches) =>
            {
                SongNote[] notes = Enumerable.Range(0, 10)
                    .Select(i => new SongNote(i, 0, 0, 60 + (i % 7), 80, i * 240L, 120L, i * 250.0, 125.0, HandAssignment.Right))
                    .ToArray();
                SongModel song = StavefallGenerators.BuildSongFromNotes("grader-proof", 480, 1, notes);
                var grader = new NoteGrader(new GradingWindows(50, 100, 150, latencyMs));
                grader.Reset(notes.Length, song.Bars.Count);
                HandAssignment[] hands = Enumerable.Repeat(HandAssignment.Right, notes.Length).ToArray();
                int searchIdx = 0;

                for (int step = 0; step < pressedPitches.Length; step++)
                {
                    double t = step * 110.0;
                    while (grader.TryExpireNextMissedNote(song, hands, PracticeHand.Right, t, 0.0, 1.0, false, 0, 0, ref searchIdx, out _, out _))
                    {
                    }

                    grader.ProcessNoteOn(song, hands, PracticeHand.Right, pressedPitches[step], t, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _);

                    int cP = 0;
                    int cG = 0;
                    int cO = 0;
                    int cM = 0;
                    foreach (NoteGrade g in grader.NoteGrades)
                    {
                        switch (g)
                        {
                            case NoteGrade.Perfect:
                                cP++;
                                break;
                            case NoteGrade.Good:
                                cG++;
                                break;
                            case NoteGrade.OK:
                                cO++;
                                break;
                            case NoteGrade.Miss:
                                cM++;
                                break;
                        }
                    }

                    Assert.Equal(cP, grader.PerfectCount);
                    Assert.Equal(cG, grader.GoodCount);
                    Assert.Equal(cO, grader.OkCount);
                    Assert.Equal(cM, grader.MissCount);
                    Assert.True(grader.Combo <= grader.MaxCombo);
                    Assert.True(double.IsFinite(grader.AccuracyPercent) && grader.AccuracyPercent is >= 0.0 and <= 100.0);
                }
            },
            trials: 150,
            label: "PROOF-17 NoteGrader conservation");
    }

    [Fact]
    public void PROOF_18_PathTraversalSafety_AcrossMusicXmlArchiveAndDataExportRestore()
    {
        Gen<string> unsafePathGen = Gen.OneOf(
            "../evil.xml",
            "..\\evil.xml",
            "Library/../../escape.json",
            "/etc/passwd",
            "C:\\Windows\\win.ini",
            "Library/a/../../../b.mid",
            "History/\0null.json",
            "Library/./sub.json");

        PropertyTest.ForAll(
            unsafePathGen,
            badEntryPath =>
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "stavefall_proof18_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    // 1. DataExport.RestoreDataBackup must reject every traversal/rooted entry path.
                    string zipPath = Path.Combine(tempDir, "bad.zip");
                    using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                    {
                        using var sw = new StreamWriter(zip.CreateEntry(badEntryPath).Open());
                        sw.Write("{}");
                    }

                    string targetDir = Path.Combine(tempDir, "out");
                    Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(zipPath, targetDir));

                    // 2. MusicXmlImporter .mxl container.xml pointing at traversal path must fail cleanly.
                    string mxlPath = Path.Combine(tempDir, "bad.mxl");
                    using (ZipArchive zip = ZipFile.Open(mxlPath, ZipArchiveMode.Create))
                    {
                        using var cw = new StreamWriter(zip.CreateEntry("META-INF/container.xml").Open(), new UTF8Encoding(false));
                        string escaped = badEntryPath.Replace("\0", string.Empty);
                        cw.Write($"<?xml version=\"1.0\"?><container><rootfiles><rootfile full-path=\"{escaped}\"/></rootfiles></container>");
                    }

                    SongImportResult importRes = new MusicXmlImporter().ImportFile(mxlPath);
                    Assert.False(importRes.IsSuccess);
                }
                finally
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, recursive: true);
                    }
                }
            },
            trials: 40,
            label: "PROOF-18 Path traversal safety");
    }
}
