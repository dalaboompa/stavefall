using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaAMidiImportAndLibraryTests
{
    [Fact]
    public void E2E_M1_01_ImportCMajorScaleSample_ParsesSingleTrackType0AndSplitsAtMiddleC()
    {
        var importer = new MidiFileImporter();
        string path = E2ERepoPaths.GetSamplePath("c_major_scale.mid");

        SongImportResult res = importer.Import(path);

        Assert.True(res.IsSuccess);
        Assert.Null(res.ErrorMessage);
        Assert.Null(res.WarningMessage);
        SongModel song = Assert.IsType<SongModel>(res.Song);

        Assert.Equal(0, song.MidiFormat);
        Assert.Equal(480, song.Ppqn);
        Assert.Equal(0, song.ExcludedDrumNoteCount);
        Assert.Equal(15, song.Notes.Count);
        Assert.Equal(4, song.Bars.Count);
        Assert.Equal(8000.0, song.DurationMs, precision: 3);

        TempoChange tempo = Assert.Single(song.TempoChanges);
        Assert.Equal(120.0, tempo.BeatsPerMinute, precision: 2);

        TimeSignatureChange timeSig = Assert.Single(song.TimeSignatures);
        Assert.Equal(4, timeSig.Numerator);
        Assert.Equal(4, timeSig.Denominator);

        KeySignatureChange keySig = Assert.Single(song.KeySignatures);
        Assert.Equal((sbyte)0, keySig.Fifths);
        Assert.False(keySig.IsMinor);

        Assert.All(song.Notes, note =>
        {
            HandAssignment expected = note.NoteNumber >= 60 ? HandAssignment.Right : HandAssignment.Left;
            Assert.Equal(expected, note.DefaultHand);
        });
        Assert.All(song.Notes, note => Assert.Equal(HandAssignment.Right, note.DefaultHand));
    }

    [Fact]
    public void E2E_M1_02_ImportSimpleTwoHandsSample_ParsesTwoTracksAndAssignsHands()
    {
        var importer = new MidiFileImporter();
        string path = E2ERepoPaths.GetSamplePath("simple_two_hands.mid");

        SongImportResult res = importer.Import(path);

        Assert.True(res.IsSuccess);
        Assert.Null(res.ErrorMessage);
        Assert.Null(res.WarningMessage);
        SongModel song = Assert.IsType<SongModel>(res.Song);

        Assert.Equal(1, song.MidiFormat);
        Assert.Equal(2, song.Tracks.Count);
        Assert.Equal(32, song.Notes.Count);
        Assert.Equal(4, song.Bars.Count);
        Assert.Equal(8000.0, song.DurationMs, precision: 3);

        Assert.Equal("Right Hand", song.Tracks[0].Name);
        Assert.Equal(HandAssignment.Right, song.Tracks[0].DefaultHand);
        Assert.Equal(15, song.Tracks[0].NoteCount);

        Assert.Equal("Left Hand", song.Tracks[1].Name);
        Assert.Equal(HandAssignment.Left, song.Tracks[1].DefaultHand);
        Assert.Equal(17, song.Tracks[1].NoteCount);

        var trackHandByIndex = song.Tracks.ToDictionary(t => t.TrackIndex, t => t.DefaultHand);
        long prevTick = -1;
        foreach (SongNote note in song.Notes)
        {
            Assert.Equal(trackHandByIndex[note.TrackIndex], note.DefaultHand);
            Assert.True(note.StartTick >= prevTick);
            prevTick = note.StartTick;
        }
    }

    [Fact]
    public void E2E_M1_03_ImportTempoAndMeterChangesSample_ParsesAllChangesAndPiecewiseTiming()
    {
        var importer = new MidiFileImporter();
        string path = E2ERepoPaths.GetSamplePath("tempo_and_meter_changes.mid");

        SongImportResult res = importer.Import(path);

        Assert.True(res.IsSuccess);
        Assert.Null(res.ErrorMessage);
        Assert.Null(res.WarningMessage);
        SongModel song = Assert.IsType<SongModel>(res.Song);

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
        Assert.All(song.KeySignatures, k => Assert.False(k.IsMinor));

        Assert.Equal(6, song.Bars.Count);
        Assert.Equal((4, 4), (song.Bars[0].Numerator, song.Bars[0].Denominator));
        Assert.Equal((4, 4), (song.Bars[1].Numerator, song.Bars[1].Denominator));
        Assert.Equal((3, 4), (song.Bars[2].Numerator, song.Bars[2].Denominator));
        Assert.Equal((3, 4), (song.Bars[3].Numerator, song.Bars[3].Denominator));
        Assert.Equal((6, 8), (song.Bars[4].Numerator, song.Bars[4].Denominator));
        Assert.Equal((6, 8), (song.Bars[5].Numerator, song.Bars[5].Denominator));

        Assert.True(song.DurationMs > 0);
        Assert.Equal(4000.0, song.TickToTimeMs(3840), precision: 2);
        Assert.Equal(8000.0, song.TickToTimeMs(6720), precision: 1);
    }

    [Fact]
    public void E2E_M1_04_ImportMidiExtensionAndStreamOverload_RespectsCustomDisplayTitle()
    {
        using var temp = new IsolatedTempDir("m1_04");
        byte[] sampleBytes = File.ReadAllBytes(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        string midiPath = temp.WriteBytes("test_case.midi", sampleBytes);

        var importer = new MidiFileImporter();

        SongImportResult fromMidiExtension = importer.Import(midiPath);
        Assert.True(fromMidiExtension.IsSuccess);
        Assert.NotNull(fromMidiExtension.Song);
        Assert.Equal(15, fromMidiExtension.Song.Notes.Count);

        using var memStream = new MemoryStream(sampleBytes, writable: false);
        SongImportResult fromStream = importer.Import(memStream, "Custom Display Title");
        Assert.True(fromStream.IsSuccess);
        Assert.NotNull(fromStream.Song);
        Assert.Equal(15, fromStream.Song.Notes.Count);
        Assert.Equal("Custom Display Title", fromStream.Song.Title);
    }

    [Fact]
    public void E2E_M1_05_ImportWithDrumChannel10_ExcludesByDefaultAndIncludesWhenRequested()
    {
        using var temp = new IsolatedTempDir("m1_05");
        string midiPath = temp.WriteBytes("mixed_drums.mid", MidiFixtureBuilder.BuildType1MixedDrumAndMelody());

        var importer = new MidiFileImporter();

        SongImportResult defaultResult = importer.Import(midiPath);
        Assert.True(defaultResult.IsSuccess);
        SongModel defaultSong = Assert.IsType<SongModel>(defaultResult.Song);
        Assert.Equal(3, defaultSong.Notes.Count);
        Assert.Equal(3, defaultSong.ExcludedDrumNoteCount);
        Assert.False(string.IsNullOrWhiteSpace(defaultResult.WarningMessage));
        Assert.DoesNotContain(defaultSong.Notes, n => n.Channel == 9);

        SongImportResult includeDrumsResult = importer.Import(midiPath, includeDrumChannel: true);
        Assert.True(includeDrumsResult.IsSuccess);
        SongModel includeDrumsSong = Assert.IsType<SongModel>(includeDrumsResult.Song);
        Assert.Equal(6, includeDrumsSong.Notes.Count);
        Assert.Equal(0, includeDrumsSong.ExcludedDrumNoteCount);
        Assert.Null(includeDrumsResult.WarningMessage);
    }

    [Fact]
    public void E2E_M1_10_LibraryServiceImport_CopiesFilePersistsIndexAndReloadsOnFreshInstance()
    {
        using var temp = new IsolatedTempDir("m1_10");
        string sourcePath = E2ERepoPaths.GetSamplePath("simple_two_hands.mid");

        var svc1 = new LibraryService(temp.RootPath);
        SongImportResult imported = svc1.ImportFile(sourcePath);

        Assert.True(imported.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(imported.Song);
        Assert.False(string.IsNullOrWhiteSpace(song.Id));
        Assert.True(File.Exists(song.FilePath));
        Assert.StartsWith(Path.GetFullPath(temp.RootPath), Path.GetFullPath(song.FilePath), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(temp.RootPath, "library.json")));

        var svc2 = new LibraryService(temp.RootPath);
        IReadOnlyList<LibraryEntry> reloadedEntries = svc2.GetAll();
        LibraryEntry entry = Assert.Single(reloadedEntries);

        Assert.Equal(song.Id, entry.Id);
        Assert.Equal(song.Title, entry.Title);
        Assert.Equal(song.DurationMs, entry.DurationMs, precision: 3);
        Assert.Equal(2, entry.TrackCount);
        Assert.Equal(32, entry.NoteCount);

        LibraryEntry? byId = svc2.GetById(entry.Id);
        Assert.Equal(entry, byId);

        string storedFilePath = svc2.GetSongFilePath(entry);
        Assert.True(File.Exists(storedFilePath));
        SongImportResult reimported = new MidiFileImporter().Import(storedFilePath);
        Assert.True(reimported.IsSuccess);
        Assert.Equal(32, reimported.Song?.Notes.Count);
    }

    [Fact]
    public void E2E_M1_12_LibraryServiceStatsAndHandPreferences_PersistAcrossReload()
    {
        using var temp = new IsolatedTempDir("m1_12");
        var svc1 = new LibraryService(temp.RootPath);
        SongImportResult imported = svc1.ImportFile(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(imported.IsSuccess);
        string entryId = imported.Song!.Id;

        DateTime t1 = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        DateTime t2 = new(2026, 11, 25, 12, 30, 0, DateTimeKind.Utc);

        Assert.True(svc1.UpdatePracticeStats(entryId, t1, 88.5));
        Assert.True(svc1.UpdatePracticeStats(entryId, t2, 72.0));

        var overrides = new Dictionary<int, HandAssignment>
        {
            [0] = HandAssignment.Left,
            [1] = HandAssignment.Right
        };
        Assert.True(svc1.UpdateHandPreferences(entryId, overrides, splitPoint: 64));

        var svc2 = new LibraryService(temp.RootPath);
        LibraryEntry reloaded = Assert.IsType<LibraryEntry>(svc2.GetById(entryId));

        Assert.Equal(88.5, reloaded.BestScore);
        Assert.Equal(t2, reloaded.LastPracticedUtc);
        Assert.Equal(64, reloaded.SplitPoint);
        Assert.NotNull(reloaded.TrackHandOverrides);
        Assert.Equal(HandAssignment.Left, reloaded.TrackHandOverrides[0]);
        Assert.Equal(HandAssignment.Right, reloaded.TrackHandOverrides[1]);
    }

    [Fact]
    public void E2E_M1_14_SamplesDirectoryIntegrityAndConditionalRootVerificationFiles()
    {
        string[] expectedSamples =
        [
            "c_major_scale.mid",
            "simple_two_hands.mid",
            "tempo_and_meter_changes.mid"
        ];

        string[] actualFiles = Directory
            .GetFiles(E2ERepoPaths.SamplesDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(expectedSamples, actualFiles);

        var importer = new MidiFileImporter();
        foreach (string sampleName in expectedSamples)
        {
            SongImportResult sampleResult = importer.Import(E2ERepoPaths.GetSamplePath(sampleName));
            Assert.True(sampleResult.IsSuccess);
            Assert.Null(sampleResult.WarningMessage);
            Assert.NotNull(sampleResult.Song);
            Assert.Equal(0, sampleResult.Song.ExcludedDrumNoteCount);
            Assert.True(sampleResult.Song.Notes.Count > 0);
            Assert.True(sampleResult.Song.Bars.Count > 0);
        }

        string[] optionalRootFiles =
        [
            E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.DearlyBelovedFileName),
            E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.AliciaFileName)
        ];

        using var temp = new IsolatedTempDir("m1_14_root");
        var library = new LibraryService(temp.RootPath);

        foreach (string rootFile in optionalRootFiles)
        {
            if (!File.Exists(rootFile))
            {
                continue;
            }

            SongImportResult result = library.ImportFile(rootFile);
            Assert.True(result.IsSuccess, $"Expected '{rootFile}' to import cleanly, got: {result.ErrorMessage}");
            SongModel song = Assert.IsType<SongModel>(result.Song);
            Assert.True(song.Notes.Count > 0);
            Assert.True(song.Bars.Count > 0);
            Assert.True(song.DurationMs > 0);
        }
    }
}
