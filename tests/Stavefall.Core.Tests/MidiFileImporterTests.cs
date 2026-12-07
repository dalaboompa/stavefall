using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class MidiFileImporterTests : IDisposable
{
    private readonly string _scratchDir;
    private readonly MidiFileImporter _importer = new();

    public MidiFileImporterTests()
    {
        _scratchDir = Path.Combine(AppContext.BaseDirectory, "test_scratch_importer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void Import_CMajorScaleSample_ParsesExpectedMetadataAndTiming()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Null(result.WarningMessage);
        Assert.NotNull(result.Song);

        SongModel song = result.Song;
        Assert.Equal(0, song.MidiFormat);
        Assert.Equal(480, song.Ppqn);
        Assert.Equal(15, song.Notes.Count);
        Assert.Single(song.TempoChanges);
        Assert.Equal(120.0, song.TempoChanges[0].BeatsPerMinute, precision: 3);
        Assert.Single(song.TimeSignatures);
        Assert.Equal(4, song.TimeSignatures[0].Numerator);
        Assert.Equal(4, song.TimeSignatures[0].Denominator);
        Assert.Single(song.KeySignatures);
        Assert.Equal((sbyte)0, song.KeySignatures[0].Fifths);
        Assert.False(song.KeySignatures[0].IsMinor);
        Assert.Equal(4, song.Bars.Count);
        Assert.Equal(8000.0, song.DurationMs, precision: 3);
    }

    [Fact]
    public void Import_SimpleTwoHandsSample_AssignsRightAndLeftTracks()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Song);
        SongModel song = result.Song;

        Assert.Equal(1, song.MidiFormat);
        Assert.Equal(2, song.Tracks.Count);
        Assert.Equal("Right Hand", song.Tracks[0].Name);
        Assert.Equal(HandAssignment.Right, song.Tracks[0].DefaultHand);
        Assert.Equal(15, song.Tracks[0].NoteCount);

        Assert.Equal("Left Hand", song.Tracks[1].Name);
        Assert.Equal(HandAssignment.Left, song.Tracks[1].DefaultHand);
        Assert.Equal(17, song.Tracks[1].NoteCount);

        Assert.Equal(32, song.Notes.Count);
        Assert.Equal(4, song.Bars.Count);
    }

    [Fact]
    public void Import_TempoAndMeterChangesSample_ComputesPiecewiseTimesAndBars()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Song);
        SongModel song = result.Song;

        Assert.Equal(3, song.TempoChanges.Count);
        Assert.Equal(120.0, song.TempoChanges[0].BeatsPerMinute, precision: 2);
        Assert.Equal(90.0, song.TempoChanges[1].BeatsPerMinute, precision: 2);
        Assert.Equal(135.0, song.TempoChanges[2].BeatsPerMinute, precision: 2);

        Assert.Equal(3, song.TimeSignatures.Count);
        Assert.Equal((4, 4), (song.TimeSignatures[0].Numerator, song.TimeSignatures[0].Denominator));
        Assert.Equal((3, 4), (song.TimeSignatures[1].Numerator, song.TimeSignatures[1].Denominator));
        Assert.Equal((6, 8), (song.TimeSignatures[2].Numerator, song.TimeSignatures[2].Denominator));

        Assert.Equal(3, song.KeySignatures.Count);
        Assert.Equal((sbyte)0, song.KeySignatures[0].Fifths);
        Assert.Equal((sbyte)1, song.KeySignatures[1].Fifths);
        Assert.Equal((sbyte)-3, song.KeySignatures[2].Fifths);

        Assert.Equal(6, song.Bars.Count);
        // Bars 1-2: 3840 ticks at 120 BPM = 4000 ms
        Assert.Equal(4000.0, song.TickToTimeMs(3840), precision: 3);
        // Bars 3-4: 2880 ticks at 666667 us/qn (ppqn 480) = 4000.002 ms -> cumulative ~8000.002 ms
        double expectedAt6720 = 4000.0 + (2880.0 * 666_667.0) / (480.0 * 1000.0);
        Assert.Equal(expectedAt6720, song.TickToTimeMs(6720), precision: 3);
    }

    [Fact]
    public void Import_MissingMetaEvents_AppliesDefault120Bpm44CMajor()
    {
        var chunk = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 480 });

        string path = WriteMidiFile("no_meta.mid", MidiFileFormat.SingleTrack, 480, chunk);

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Single(song.TempoChanges);
        Assert.Equal(500_000L, song.TempoChanges[0].MicrosecondsPerQuarterNote);
        Assert.Equal(120.0, song.TempoChanges[0].BeatsPerMinute, precision: 3);
        Assert.Single(song.TimeSignatures);
        Assert.Equal(4, song.TimeSignatures[0].Numerator);
        Assert.Equal(4, song.TimeSignatures[0].Denominator);
        Assert.Single(song.KeySignatures);
        Assert.Equal((sbyte)0, song.KeySignatures[0].Fifths);
        Assert.False(song.KeySignatures[0].IsMinor);
        Assert.Equal(500.0, song.DurationMs, precision: 3);
    }

    [Fact]
    public void Import_TrackNameWithTrailingNullAndWhitespace_TrimsAndFallsBackWhenBlank()
    {
        var track0 = new TrackChunk(
            new SequenceTrackNameEvent("Piano\0  "),
            new NoteOnEvent((SevenBitNumber)64, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)64, (SevenBitNumber)0) { DeltaTime = 480 });
        var track1 = new TrackChunk(
            new SequenceTrackNameEvent("  \0 "),
            new NoteOnEvent((SevenBitNumber)48, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)48, (SevenBitNumber)0) { DeltaTime = 480 });

        string path = WriteMidiFile("track_names.mid", MidiFileFormat.MultiTrack, 480, track0, track1);

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("Piano", result.Song!.Tracks[0].Name);
        Assert.Equal("Track 2", result.Song.Tracks[1].Name);
    }

    [Fact]
    public void Import_MixedMelodicAndChannel10Drums_ExcludesDrumsByDefaultAndIncludesWhenRequested()
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)90) { Channel = (FourBitNumber)0, DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { Channel = (FourBitNumber)0, DeltaTime = 480 },
            new NoteOnEvent((SevenBitNumber)36, (SevenBitNumber)100) { Channel = (FourBitNumber)9, DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)36, (SevenBitNumber)0) { Channel = (FourBitNumber)9, DeltaTime = 240 },
            new NoteOnEvent((SevenBitNumber)38, (SevenBitNumber)100) { Channel = (FourBitNumber)9, DeltaTime = 240 },
            new NoteOffEvent((SevenBitNumber)38, (SevenBitNumber)0) { Channel = (FourBitNumber)9, DeltaTime = 240 });

        string path = WriteMidiFile("mixed_drums.mid", MidiFileFormat.SingleTrack, 480, track);

        SongImportResult excludedResult = _importer.Import(path, includeDrumChannel: false);
        Assert.True(excludedResult.IsSuccess, excludedResult.ErrorMessage);
        Assert.Single(excludedResult.Song!.Notes);
        Assert.Equal(2, excludedResult.Song.ExcludedDrumNoteCount);
        Assert.NotNull(excludedResult.WarningMessage);
        Assert.Contains("channel 10", excludedResult.WarningMessage, StringComparison.OrdinalIgnoreCase);

        SongImportResult includedResult = _importer.Import(path, includeDrumChannel: true);
        Assert.True(includedResult.IsSuccess, includedResult.ErrorMessage);
        Assert.Equal(3, includedResult.Song!.Notes.Count);
        Assert.Equal(0, includedResult.Song.ExcludedDrumNoteCount);
        Assert.Null(includedResult.WarningMessage);
    }

    [Fact]
    public void Import_Channel10Only_ReturnsFailureWithDiagnosticMessage()
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)36, (SevenBitNumber)100) { Channel = (FourBitNumber)9, DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)36, (SevenBitNumber)0) { Channel = (FourBitNumber)9, DeltaTime = 240 });

        string path = WriteMidiFile("drums_only.mid", MidiFileFormat.SingleTrack, 480, track);

        SongImportResult result = _importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("channel 10", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_InvalidInputs_ReturnsFailureWithoutThrowing()
    {
        // 1. Missing file
        SongImportResult missing = _importer.Import(Path.Combine(_scratchDir, "does_not_exist.mid"));
        Assert.False(missing.IsSuccess);
        Assert.NotNull(missing.ErrorMessage);

        // 2. Empty 0-byte file
        string emptyPath = Path.Combine(_scratchDir, "empty.mid");
        File.WriteAllBytes(emptyPath, []);
        SongImportResult empty = _importer.Import(emptyPath);
        Assert.False(empty.IsSuccess);
        Assert.NotNull(empty.ErrorMessage);

        // 3. Non-MIDI garbage bytes
        string garbagePath = Path.Combine(_scratchDir, "garbage.mid");
        File.WriteAllText(garbagePath, "NOT A MIDI FILE AT ALL");
        SongImportResult garbage = _importer.Import(garbagePath);
        Assert.False(garbage.IsSuccess);
        Assert.NotNull(garbage.ErrorMessage);

        // 4. Truncated MIDI header
        string truncatedPath = Path.Combine(_scratchDir, "truncated.mid");
        File.WriteAllBytes(truncatedPath, [0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06, 0x00, 0x01]);
        SongImportResult truncated = _importer.Import(truncatedPath);
        Assert.False(truncated.IsSuccess);
        Assert.NotNull(truncated.ErrorMessage);

        // 5. Valid MIDI with 0 notes
        var emptyTrack = new TrackChunk(new SetTempoEvent(500_000));
        string zeroNotesPath = WriteMidiFile("zero_notes.mid", MidiFileFormat.SingleTrack, 480, emptyTrack);
        SongImportResult zeroNotes = _importer.Import(zeroNotesPath);
        Assert.False(zeroNotes.IsSuccess);
        Assert.NotNull(zeroNotes.ErrorMessage);

        // 6. Format 2 (MultiSequence)
        var format2Track1 = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 480 });
        var format2Track2 = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)62, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)62, (SevenBitNumber)0) { DeltaTime = 480 });
        string format2Path = Path.Combine(_scratchDir, "format2.mid");
        new MidiFile(format2Track1, format2Track2) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) }
            .Write(format2Path, overwriteFile: true, format: MidiFileFormat.MultiSequence);
        SongImportResult format2 = _importer.Import(format2Path);
        Assert.False(format2.IsSuccess);
        Assert.Contains("Format 2", format2.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 7. SMPTE time division
        var smpteTrack = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 100 });
        string smptePath = Path.Combine(_scratchDir, "smpte.mid");
        new MidiFile(smpteTrack) { TimeDivision = new SmpteTimeDivision(SmpteFormat.TwentyFour, 40) }
            .Write(smptePath, overwriteFile: true, format: MidiFileFormat.SingleTrack);
        SongImportResult smpte = _importer.Import(smptePath);
        Assert.False(smpte.IsSuccess);
        Assert.Contains("time division", smpte.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_MidBarTimeSignatureChange_TruncatesPartialBarCleanly()
    {
        // 4/4 at tick 0 (1920 ticks/bar), then 3/4 starting mid-bar at tick 960 (1440 ticks/bar).
        var track = new TrackChunk(
            new TimeSignatureEvent(4, 4) { DeltaTime = 0 },
            new TimeSignatureEvent(3, 4) { DeltaTime = 960 },
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 1440 });

        string path = WriteMidiFile("midbar_ts.mid", MidiFileFormat.SingleTrack, 480, track);

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        IReadOnlyList<BarMarker> bars = result.Song!.Bars;
        Assert.Equal(2, bars.Count);
        Assert.Equal(0L, bars[0].StartTick);
        Assert.Equal(960L, bars[0].LengthTicks);
        Assert.Equal(960L, bars[1].StartTick);
        Assert.Equal(1440L, bars[1].LengthTicks);
    }

    [Fact]
    public void Import_ZeroLengthStaccatoNotes_PreservesNotesWithZeroDuration()
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)72, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)72, (SevenBitNumber)0) { DeltaTime = 0 },
            new NoteOnEvent((SevenBitNumber)74, (SevenBitNumber)80) { DeltaTime = 480 },
            new NoteOffEvent((SevenBitNumber)74, (SevenBitNumber)0) { DeltaTime = 480 });

        string path = WriteMidiFile("staccato.mid", MidiFileFormat.SingleTrack, 480, track);

        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(2, result.Song!.Notes.Count);
        Assert.Equal(0L, result.Song.Notes[0].DurationTicks);
        Assert.Equal(0.0, result.Song.Notes[0].DurationMs, precision: 3);
    }

    [Fact]
    public void Import_LocalDearlyBelovedVerificationFile_IfPresent_MatchesExpectedStructure()
    {
        // Always execute deterministic multi-track / multi-tempo / multi-meter / multi-key DryWetMidi parity
        // so CI environments without local gitignored root .mid files still exercise full verification.
        string syntheticPath = WriteRichMultiTrackPianoFixture(
            "synthetic_repertoire_a.mid",
            tempoChangeCount: 12,
            timeSigCount: 4,
            keySigCount: 5,
            notesPerTrack: 64);
        VerifyDryWetMidiParity(syntheticPath, expectedTracks: 2, expectedNotes: 128, expectedTempos: 12, expectedTimeSigs: 4, expectedKeySigs: 5);

        string path = Path.Combine(
            TestRepoPaths.GetRepoRoot(),
            "local-fixtures",
            "Composed by_ Yoko Shimonura_Arranged by_ Daniel Major - Dearly Beloved.mid");
        if (File.Exists(path))
        {
            SongImportResult result = _importer.Import(path);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            SongModel song = result.Song!;
            Assert.Equal(2, song.Tracks.Count);
            Assert.All(song.Tracks, t => Assert.Equal("Piano", t.Name));
            Assert.Equal(1968, song.Notes.Count);
            Assert.Equal(58, song.TempoChanges.Count);
            Assert.Equal(4, song.TimeSignatures.Count);
            Assert.Equal(5, song.KeySignatures.Count);
            Assert.Equal(88, song.Bars.Count);

            TempoMap dryWetTempoMap = MidiFile.Read(path).GetTempoMap();
            double dryWetDurationMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(song.TotalTicks, dryWetTempoMap))
                .TotalMilliseconds;
            Assert.InRange(Math.Abs(song.DurationMs - dryWetDurationMs), 0.0, 0.05);
        }
    }

    [Fact]
    public void Import_LocalAliciaVerificationFile_IfPresent_MatchesExpectedStructure()
    {
        // Always execute deterministic multi-track / multi-tempo / multi-meter DryWetMidi parity
        // so CI environments without local gitignored root .mid files still exercise full verification.
        string syntheticPath = WriteRichMultiTrackPianoFixture(
            "synthetic_repertoire_b.mid",
            tempoChangeCount: 8,
            timeSigCount: 4,
            keySigCount: 1,
            notesPerTrack: 48);
        VerifyDryWetMidiParity(syntheticPath, expectedTracks: 2, expectedNotes: 96, expectedTempos: 8, expectedTimeSigs: 4, expectedKeySigs: 1);

        string path = Path.Combine(
            TestRepoPaths.GetRepoRoot(),
            "local-fixtures",
            "Lorien Testard_Alice Duport-Percier_arr. Caliko - Alicia.mid");
        if (File.Exists(path))
        {
            SongImportResult result = _importer.Import(path);

            Assert.True(result.IsSuccess, result.ErrorMessage);
            SongModel song = result.Song!;
            Assert.Equal(2, song.Tracks.Count);
            Assert.Equal(857, song.Notes.Count);
            Assert.Equal(35, song.TempoChanges.Count);
            Assert.Equal(4, song.TimeSignatures.Count);
            Assert.Single(song.KeySignatures);
            Assert.True(song.Bars.Count > 0);

            TempoMap dryWetTempoMap = MidiFile.Read(path).GetTempoMap();
            double dryWetDurationMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(song.TotalTicks, dryWetTempoMap))
                .TotalMilliseconds;
            Assert.InRange(Math.Abs(song.DurationMs - dryWetDurationMs), 0.0, 0.05);
        }
    }

    [Fact]
    public void Import_FromStream_SucceedsAndUsesDisplayName()
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 480 });
        var midi = new MidiFile(track) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) };

        using var ms = new MemoryStream();
        midi.Write(ms, format: MidiFileFormat.SingleTrack);
        ms.Position = 0;

        SongImportResult result = _importer.Import(ms, "Stream Study");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("Stream Study", result.Song!.Title);
        Assert.Single(result.Song.Notes);
    }

    [Fact]
    public void Import_TimeSignatureWithZeroNumerator_ReturnsFailureWithoutThrowing()
    {
        // MThd (format 0, 1 track, 480 PPQN) + MTrk with FF 58 04 00 02 18 08 (0/4 time signature) + C4 note.
        byte[] rawMidi =
        [
            0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0,
            0x4D, 0x54, 0x72, 0x6B, 0x00, 0x00, 0x00, 0x14,
            0x00, 0xFF, 0x58, 0x04, 0x00, 0x02, 0x18, 0x08,
            0x00, 0x90, 0x3C, 0x40,
            0x60, 0x80, 0x3C, 0x00,
            0x00, 0xFF, 0x2F, 0x00
        ];

        string path = Path.Combine(_scratchDir, "ts_num_zero.mid");
        File.WriteAllBytes(path, rawMidi);

        SongImportResult fileResult = _importer.Import(path);
        Assert.False(fileResult.IsSuccess);
        Assert.Null(fileResult.Song);
        Assert.False(string.IsNullOrWhiteSpace(fileResult.ErrorMessage));
        Assert.Contains("numerator", fileResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        using var ms = new MemoryStream(rawMidi);
        SongImportResult streamResult = _importer.Import(ms, "ZeroNumerator");
        Assert.False(streamResult.IsSuccess);
        Assert.Null(streamResult.Song);
        Assert.False(string.IsNullOrWhiteSpace(streamResult.ErrorMessage));
        Assert.Contains("numerator", streamResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(typeof(ObjectDisposedException))]
    [InlineData(typeof(InvalidOperationException))]
    public void Import_HostileStreamThrowingOnRead_ReturnsFailureWithoutThrowing(Type exceptionType)
    {
        using Stream hostile = new ThrowingReadStream(() => exceptionType == typeof(ObjectDisposedException)
            ? new ObjectDisposedException("hostileStream")
            : new InvalidOperationException("Stream read failed."));

        SongImportResult result = _importer.Import(hostile, "Hostile");

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Import_DegenerateHugeBarCount_ReturnsFailureWithoutOutOfMemory()
    {
        // PPQN = 1, 4/4 (4 ticks/bar), note ending at 0x0FFFFFFF ticks (~67M bars) -> capped cleanly.
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 0x0FFFFFFF });

        string path = WriteMidiFile("bar_bomb.mid", MidiFileFormat.SingleTrack, 1, track);

        SongImportResult result = _importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("bar", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Import_RawSmfRunningStatusAndSysEx_ImportsCleanly()
    {
        byte[] trackData =
        [
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, // 500,000 us/qn (120 BPM)
            0x00, 0xF0, 0x03, 0x7E, 0x7F, 0xF7,       // SysEx F0 event
            0x00, 0x90, 0x3C, 0x50,                   // NoteOn C4 vel 80
            0x83, 0x60, 0x3C, 0x00,                   // delta 480, running status 0x90 vel 0 -> NoteOff C4
            0x00, 0x40, 0x50,                         // delta 0, running status 0x90 NoteOn E4 vel 80
            0x83, 0x60, 0x40, 0x00,                   // delta 480, running status 0x90 vel 0 -> NoteOff E4
            0x00, 0xFF, 0x2F, 0x00                    // End of track
        ];

        string path = WriteRawSmf("running_status_sysex.mid", format: 0, ppqn: 480, trackData);
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Song);
        Assert.Equal(2, result.Song!.Notes.Count);
        Assert.Equal(60, result.Song.Notes[0].NoteNumber);
        Assert.Equal(64, result.Song.Notes[1].NoteNumber);
    }

    [Fact]
    public void Import_OverlappingSamePitchNoteOn_ImportsWithoutThrowing()
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)90) { DeltaTime = 240 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 240 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 240 });

        string path = WriteMidiFile("overlapping_same_pitch.mid", MidiFileFormat.SingleTrack, 480, track);
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Song);
        Assert.Equal(2, result.Song!.Notes.Count);
        Assert.All(result.Song.Notes, n => Assert.Equal(60, n.NoteNumber));
    }

    [Fact]
    public void Import_ZeroTempoMetaEvent_ReturnsCleanFailureWithoutThrowing()
    {
        byte[] trackData =
        [
            0x00, 0xFF, 0x51, 0x03, 0x00, 0x00, 0x00, // Invalid 0 us/qn tempo
            0x00, 0x90, 0x3C, 0x50,
            0x83, 0x60, 0x80, 0x3C, 0x00,
            0x00, 0xFF, 0x2F, 0x00
        ];

        string path = WriteRawSmf("zero_tempo.mid", format: 0, ppqn: 480, trackData);
        SongImportResult result = _importer.Import(path);

        Assert.False(result.IsSuccess);
        Assert.Null(result.Song);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Import_UnclosedNoteOn_SynthesizesNoteOffWithMinimumNonZeroDuration()
    {
        // Closed note followed by unclosed NoteOn at track end: synthesizes NoteOff with non-zero duration.
        byte[] mixedTrack =
        [
            0x00, 0x90, 0x3C, 0x50,
            0x83, 0x60, 0x80, 0x3C, 0x00,
            0x00, 0x90, 0x40, 0x50, // Unclosed E4 at tick 480 (EOT also at tick 480)
            0x00, 0xFF, 0x2F, 0x00
        ];

        string mixedPath = WriteRawSmf("unclosed_mixed.mid", format: 0, ppqn: 480, mixedTrack);
        SongImportResult mixedResult = _importer.Import(mixedPath);
        Assert.True(mixedResult.IsSuccess, mixedResult.ErrorMessage);
        Assert.Equal(2, mixedResult.Song!.Notes.Count);
        Assert.Equal(60, mixedResult.Song.Notes[0].NoteNumber);
        Assert.Equal(480L, mixedResult.Song.Notes[0].DurationTicks);
        Assert.Equal(64, mixedResult.Song.Notes[1].NoteNumber);
        Assert.True(mixedResult.Song.Notes[1].DurationTicks >= 1L);

        // Only unclosed NoteOn ending at EOT tick 480: synthesizes NoteOff at tick 480.
        byte[] onlyUnclosedTrack =
        [
            0x00, 0x90, 0x3C, 0x50,
            0x83, 0x60, 0xFF, 0x2F, 0x00
        ];

        string onlyUnclosedPath = WriteRawSmf("unclosed_only.mid", format: 0, ppqn: 480, onlyUnclosedTrack);
        SongImportResult onlyUnclosedResult = _importer.Import(onlyUnclosedPath);
        Assert.True(onlyUnclosedResult.IsSuccess, onlyUnclosedResult.ErrorMessage);
        SongNote synthesized = Assert.Single(onlyUnclosedResult.Song!.Notes);
        Assert.Equal(60, synthesized.NoteNumber);
        Assert.Equal(0L, synthesized.StartTick);
        Assert.Equal(480L, synthesized.DurationTicks);
    }

    [Fact]
    public void Import_Latin1AndUtf8TrackMetadata_DecodesCleanlyWithoutReplacementChar()
    {
        // Latin-1 "Für Elise" (0xFC for 'ü')
        byte[] latin1Name = [0x46, 0xFC, 0x72, 0x20, 0x45, 0x6C, 0x69, 0x73, 0x65];
        var latin1Track = new List<byte> { 0x00, 0xFF, 0x03, (byte)latin1Name.Length };
        latin1Track.AddRange(latin1Name);
        latin1Track.AddRange([0x00, 0x90, 0x3C, 0x50, 0x83, 0x60, 0x80, 0x3C, 0x00, 0x00, 0xFF, 0x2F, 0x00]);

        string latin1Path = WriteRawSmf("latin1_fur_elise.mid", format: 0, ppqn: 480, [.. latin1Track]);
        SongImportResult latin1Result = _importer.Import(latin1Path);
        Assert.True(latin1Result.IsSuccess, latin1Result.ErrorMessage);
        Assert.Equal("Für Elise", latin1Result.Song!.Tracks[0].Name);
        Assert.DoesNotContain('\uFFFD', latin1Result.Song.Tracks[0].Name);

        // Strict UTF-8 "Für Elise — Café"
        byte[] utf8Name = System.Text.Encoding.UTF8.GetBytes("Für Elise — Café");
        var utf8Track = new List<byte> { 0x00, 0xFF, 0x03, (byte)utf8Name.Length };
        utf8Track.AddRange(utf8Name);
        utf8Track.AddRange([0x00, 0x90, 0x3C, 0x50, 0x83, 0x60, 0x80, 0x3C, 0x00, 0x00, 0xFF, 0x2F, 0x00]);

        string utf8Path = WriteRawSmf("utf8_fur_elise.mid", format: 0, ppqn: 480, [.. utf8Track]);
        SongImportResult utf8Result = _importer.Import(utf8Path);
        Assert.True(utf8Result.IsSuccess, utf8Result.ErrorMessage);
        Assert.Equal("Für Elise — Café", utf8Result.Song!.Tracks[0].Name);
    }

    [Fact]
    public void Import_SustainPedalCc64Events_PopulatesSortedSongControlChanges()
    {
        var track = new TrackChunk(
            new SetTempoEvent(500_000) { DeltaTime = 0 },
            new ControlChangeEvent((SevenBitNumber)64, (SevenBitNumber)127) { Channel = (FourBitNumber)0, DeltaTime = 0 },
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { Channel = (FourBitNumber)0, DeltaTime = 0 },
            new ControlChangeEvent((SevenBitNumber)64, (SevenBitNumber)0) { Channel = (FourBitNumber)0, DeltaTime = 480 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { Channel = (FourBitNumber)0, DeltaTime = 0 });

        string path = WriteMidiFile("sustain_cc64.mid", MidiFileFormat.SingleTrack, 480, track);
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal(2, song.ControlChanges.Count);
        Assert.Equal(new SongControlChange(0L, 0.0, 0, 64, 127), song.ControlChanges[0]);
        Assert.Equal(new SongControlChange(480L, 500.0, 0, 64, 0), song.ControlChanges[1]);
    }

    [Fact]
    public void Import_ZeroVelocityNoteOnOrphanNoteOffAndMultiChunkTieBreak_MatchesDryWetMidiSemantics()
    {
        var track0 = new TrackChunk(
            new SetTempoEvent(500_000) { DeltaTime = 0 },
            new TimeSignatureEvent(4, 4) { DeltaTime = 0 },
            new KeySignatureEvent(1, 0) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 0 }, // orphan NoteOff
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80) { DeltaTime = 0 },
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)95) { DeltaTime = 0 }, // overlapping same tick
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 240 }, // NoteOn vel 0 -> NoteOff FIFO
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 240 });

        var track1 = new TrackChunk(
            new SetTempoEvent(400_000) { DeltaTime = 0 }, // overrides Track 0 at tick 0
            new TimeSignatureEvent(3, 4) { DeltaTime = 0 }, // overrides Track 0 at tick 0
            new KeySignatureEvent(-2, 1) { DeltaTime = 0 }, // overrides Track 0 at tick 0
            new NoteOnEvent((SevenBitNumber)64, (SevenBitNumber)70) { DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)64, (SevenBitNumber)0) { DeltaTime = 480 });

        string path = WriteMidiFile("multi_chunk_tiebreak.mid", MidiFileFormat.MultiTrack, 480, track0, track1);
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;

        Assert.Single(song.TempoChanges);
        Assert.Equal(400_000L, song.TempoChanges[0].MicrosecondsPerQuarterNote);
        Assert.Single(song.TimeSignatures);
        Assert.Equal(3, song.TimeSignatures[0].Numerator);
        Assert.Equal(4, song.TimeSignatures[0].Denominator);
        Assert.Single(song.KeySignatures);
        Assert.Equal((sbyte)-2, song.KeySignatures[0].Fifths);
        Assert.True(song.KeySignatures[0].IsMinor);

        // Verify FIFO pairing on Track 0's two tick-0 NoteOns (vel=80 duration=240 ticks, vel=95 duration=480 ticks).
        Assert.Equal(3, song.Notes.Count);
        SongNote firstC4 = song.Notes[0];
        SongNote secondC4 = song.Notes[1];
        Assert.Equal(60, firstC4.NoteNumber);
        Assert.Equal(80, firstC4.Velocity);
        Assert.Equal(240, firstC4.DurationTicks);
        Assert.Equal(60, secondC4.NoteNumber);
        Assert.Equal(95, secondC4.Velocity);
        Assert.Equal(480, secondC4.DurationTicks);

        TempoMap dryWetMap = MidiFile.Read(path).GetTempoMap();
        double expectedDurationMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(song.TotalTicks, dryWetMap))
            .TotalMilliseconds;
        Assert.InRange(Math.Abs(song.DurationMs - expectedDurationMs), 0.0, 0.001);
    }

    [Theory]
    [InlineData("c_major_scale.mid")]
    [InlineData("simple_two_hands.mid")]
    [InlineData("tempo_and_meter_changes.mid")]
    public void Import_SampleFiles_MatchDryWetMidiNoteTimingAndCount(string sampleFileName)
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", sampleFileName);
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;

        MidiFile dryWetMidi = MidiFile.Read(path);
        TempoMap tempoMap = dryWetMidi.GetTempoMap();
        List<Note> expectedNotes = dryWetMidi.GetNotes()
            .Where(n => (byte)n.Channel != 9)
            .OrderBy(n => n.Time)
            .ThenBy(n => (byte)n.NoteNumber)
            .ToList();

        Assert.Equal(expectedNotes.Count, song.Notes.Count);
        for (int i = 0; i < song.Notes.Count; i++)
        {
            SongNote n = song.Notes[i];
            double dwStartMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(n.StartTick, tempoMap)).TotalMilliseconds;
            double dwEndMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(n.EndTick, tempoMap)).TotalMilliseconds;
            Assert.InRange(Math.Abs(n.StartTimeMs - dwStartMs), 0.0, 0.001);
            Assert.InRange(Math.Abs(n.EndTimeMs - dwEndMs), 0.0, 0.001);
        }
    }

    private string WriteRawSmf(string fileName, short format, short ppqn, byte[] trackBytes)
    {
        string path = Path.Combine(_scratchDir, fileName);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        bw.Write("MThd"u8);
        WriteBigEndianInt32(bw, 6);
        WriteBigEndianInt16(bw, format);
        WriteBigEndianInt16(bw, 1);
        WriteBigEndianInt16(bw, ppqn);

        bw.Write("MTrk"u8);
        WriteBigEndianInt32(bw, trackBytes.Length);
        bw.Write(trackBytes);
        return path;
    }

    private static void WriteBigEndianInt32(BinaryWriter bw, int value)
    {
        bw.Write((byte)((value >> 24) & 0xFF));
        bw.Write((byte)((value >> 16) & 0xFF));
        bw.Write((byte)((value >> 8) & 0xFF));
        bw.Write((byte)(value & 0xFF));
    }

    private static void WriteBigEndianInt16(BinaryWriter bw, short value)
    {
        bw.Write((byte)((value >> 8) & 0xFF));
        bw.Write((byte)(value & 0xFF));
    }

    private void VerifyDryWetMidiParity(
        string path,
        int expectedTracks,
        int expectedNotes,
        int expectedTempos,
        int expectedTimeSigs,
        int expectedKeySigs)
    {
        SongImportResult result = _importer.Import(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal(expectedTracks, song.Tracks.Count);
        Assert.Equal(expectedNotes, song.Notes.Count);
        Assert.Equal(expectedTempos, song.TempoChanges.Count);
        Assert.Equal(expectedTimeSigs, song.TimeSignatures.Count);
        Assert.Equal(expectedKeySigs, song.KeySignatures.Count);
        Assert.True(song.Bars.Count > 0);

        TempoMap dryWetTempoMap = MidiFile.Read(path).GetTempoMap();
        double dryWetDurationMs = ((TimeSpan)TimeConverter.ConvertTo<MetricTimeSpan>(song.TotalTicks, dryWetTempoMap))
            .TotalMilliseconds;
        Assert.InRange(Math.Abs(song.DurationMs - dryWetDurationMs), 0.0, 0.05);
    }

    private string WriteRichMultiTrackPianoFixture(
        string fileName,
        int tempoChangeCount,
        int timeSigCount,
        int keySigCount,
        int notesPerTrack)
    {
        var track0Items = new List<(long Tick, int Order, MidiEvent Event)>
        {
            (0, 0, new SequenceTrackNameEvent("Piano"))
        };

        for (int i = 0; i < tempoChangeCount; i++)
        {
            long tempoUs = 500_000L - (i * 10_000L);
            track0Items.Add((i * 480L, 1, new SetTempoEvent(tempoUs)));
        }

        (byte Num, byte Den)[] meters = [(4, 4), (3, 4), (6, 8), (5, 4)];
        for (int i = 0; i < timeSigCount; i++)
        {
            (byte num, byte den) = meters[i % meters.Length];
            track0Items.Add((i * 1920L, 2, new TimeSignatureEvent(num, den)));
        }

        sbyte[] fifths = [0, 1, -2, 3, -1];
        for (int i = 0; i < keySigCount; i++)
        {
            track0Items.Add((i * 1920L, 3, new KeySignatureEvent(fifths[i % fifths.Length], (byte)(i % 2))));
        }

        for (int i = 0; i < notesPerTrack; i++)
        {
            var pitch = (SevenBitNumber)(64 + (i % 12));
            long start = i * 480L;
            track0Items.Add((start, 4, new NoteOnEvent(pitch, (SevenBitNumber)84)));
            track0Items.Add((start + 240L, 5, new NoteOffEvent(pitch, (SevenBitNumber)0)));
        }

        TrackChunk track0 = BuildChunkFromAbsoluteEvents(track0Items);

        var track1Items = new List<(long Tick, int Order, MidiEvent Event)>
        {
            (0, 0, new SequenceTrackNameEvent("Piano"))
        };
        for (int i = 0; i < notesPerTrack; i++)
        {
            var pitch = (SevenBitNumber)(48 + (i % 12));
            long start = i * 480L;
            track1Items.Add((start, 1, new NoteOnEvent(pitch, (SevenBitNumber)76)));
            track1Items.Add((start + 240L, 2, new NoteOffEvent(pitch, (SevenBitNumber)0)));
        }

        TrackChunk track1 = BuildChunkFromAbsoluteEvents(track1Items);
        return WriteMidiFile(fileName, MidiFileFormat.MultiTrack, 480, track0, track1);
    }

    private static TrackChunk BuildChunkFromAbsoluteEvents(List<(long Tick, int Order, MidiEvent Event)> items)
    {
        items.Sort(static (a, b) =>
        {
            int c = a.Tick.CompareTo(b.Tick);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });

        var chunk = new TrackChunk();
        long prevTick = 0;
        for (int i = 0; i < items.Count; i++)
        {
            (long tick, _, MidiEvent ev) = items[i];
            ev.DeltaTime = tick - prevTick;
            prevTick = tick;
            chunk.Events.Add(ev);
        }

        return chunk;
    }

    private string WriteMidiFile(string fileName, MidiFileFormat format, short ppqn, params TrackChunk[] chunks)
    {
        string path = Path.Combine(_scratchDir, fileName);
        var midi = new MidiFile(chunks)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(ppqn)
        };
        midi.Write(path, overwriteFile: true, format: format);
        return path;
    }

    private sealed class ThrowingReadStream(Func<Exception> exceptionFactory) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw exceptionFactory();
        public override long Position
        {
            get => throw exceptionFactory(); set => throw exceptionFactory();
        }
        public override void Flush() => throw exceptionFactory();
        public override int Read(byte[] buffer, int offset, int count) => throw exceptionFactory();
        public override long Seek(long offset, SeekOrigin origin) => throw exceptionFactory();
        public override void SetLength(long value) => throw exceptionFactory();
        public override void Write(byte[] buffer, int offset, int count) => throw exceptionFactory();
    }
}
