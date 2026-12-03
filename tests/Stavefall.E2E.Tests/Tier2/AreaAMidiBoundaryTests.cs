using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaAMidiBoundaryTests
{
    [Fact]
    public void E2E_M1_06_Channel10OnlyMidi_RejectedCleanlyWithoutMelodicNotes()
    {
        using var temp = new IsolatedTempDir("m1_06");
        string drumOnlyPath = temp.WriteBytes("drums_only.mid", MidiFixtureBuilder.BuildChannel10OnlyMidi());

        var importer = new MidiFileImporter();
        SongImportResult res = importer.Import(drumOnlyPath);

        Assert.False(res.IsSuccess);
        Assert.Null(res.Song);
        Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
        Assert.Contains("channel 10", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("melodic", res.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void E2E_M1_07_InvalidMissingEmptyCorruptTruncatedInputs_FailCleanlyWithoutThrowing()
    {
        using var temp = new IsolatedTempDir("m1_07");
        string missingPath = temp.GetPath("does_not_exist.mid");
        string emptyFilePath = temp.WriteBytes("empty.mid", []);
        string textAsMidiPath = temp.WriteText("not_midi.mid", "hello world");
        string truncatedPath = temp.WriteBytes("truncated.mid", MidiFixtureBuilder.BuildTruncatedSmf());

        string[] invalidInputs =
        [
            string.Empty,
            "   ",
            missingPath,
            emptyFilePath,
            textAsMidiPath,
            truncatedPath
        ];

        var importer = new MidiFileImporter();
        foreach (string input in invalidInputs)
        {
            SongImportResult res = importer.Import(input);
            Assert.False(res.IsSuccess);
            Assert.Null(res.Song);
            Assert.False(string.IsNullOrWhiteSpace(res.ErrorMessage));
        }

        using var emptyStream = new MemoryStream([]);
        SongImportResult emptyStreamResult = importer.Import(emptyStream, "EmptyStream");
        Assert.False(emptyStreamResult.IsSuccess);
        Assert.Null(emptyStreamResult.Song);
        Assert.False(string.IsNullOrWhiteSpace(emptyStreamResult.ErrorMessage));
    }

    [Fact]
    public void E2E_M1_08_Format2SmpteAndMetaOnlyZeroNoteMidi_RejectedWithClearMessages()
    {
        using var temp = new IsolatedTempDir("m1_08");
        string format2Path = temp.WriteBytes("format2.mid", MidiFixtureBuilder.BuildFormat2Smf());
        string smptePath = temp.WriteBytes("smpte.mid", MidiFixtureBuilder.BuildSmpteDivisionSmf());
        string metaOnlyPath = temp.WriteBytes("meta_only.mid", MidiFixtureBuilder.BuildMetaOnlyZeroNoteSmf());

        var importer = new MidiFileImporter();

        SongImportResult format2Res = importer.Import(format2Path);
        Assert.False(format2Res.IsSuccess);
        Assert.Null(format2Res.Song);
        Assert.Contains("Format 2", format2Res.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        SongImportResult smpteRes = importer.Import(smptePath);
        Assert.False(smpteRes.IsSuccess);
        Assert.Null(smpteRes.Song);
        Assert.Contains("time division", smpteRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        SongImportResult metaOnlyRes = importer.Import(metaOnlyPath);
        Assert.False(metaOnlyRes.IsSuccess);
        Assert.Null(metaOnlyRes.Song);
        Assert.Contains("no playable notes", metaOnlyRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void E2E_M1_09_NoteOnVelZeroZeroTickStaccatoAndMissingMetaDefaults_HandledCleanly()
    {
        using var temp = new IsolatedTempDir("m1_09");
        string midiPath = temp.WriteBytes(
            "staccato_and_defaults.mid",
            MidiFixtureBuilder.BuildNoteOnVelZeroAndZeroTickStaccatoWithoutMeta());

        var importer = new MidiFileImporter();
        SongImportResult res = importer.Import(midiPath);

        Assert.True(res.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(res.Song);

        TempoChange defaultTempo = Assert.Single(song.TempoChanges);
        Assert.Equal(120.0, defaultTempo.BeatsPerMinute, precision: 2);

        TimeSignatureChange defaultTimeSig = Assert.Single(song.TimeSignatures);
        Assert.Equal(4, defaultTimeSig.Numerator);
        Assert.Equal(4, defaultTimeSig.Denominator);

        KeySignatureChange defaultKeySig = Assert.Single(song.KeySignatures);
        Assert.Equal((sbyte)0, defaultKeySig.Fifths);
        Assert.False(defaultKeySig.IsMinor);

        Assert.Equal(2, song.Notes.Count);
        Assert.True(song.Bars.Count >= 1);

        SongNote staccatoNote = song.Notes[0];
        Assert.Equal(55, staccatoNote.NoteNumber);
        Assert.Equal(0L, staccatoNote.DurationTicks);
        Assert.Equal(HandAssignment.Left, staccatoNote.DefaultHand);

        SongNote velZeroTerminatedNote = song.Notes[1];
        Assert.Equal(64, velZeroTerminatedNote.NoteNumber);
        Assert.Equal(240L, velZeroTerminatedNote.DurationTicks);
        Assert.Equal(HandAssignment.Right, velZeroTerminatedNote.DefaultHand);
    }

    [Fact]
    public void E2E_M1_11_LibraryServiceFilenameCollisionInvalidNonPollutionAndRemove()
    {
        using var temp = new IsolatedTempDir("m1_11");
        string libDir = temp.GetPath("lib");
        string brokenPath = temp.WriteText("src_bad\\broken.mid", "not valid smf bytes");
        string firstEtudePath = temp.WriteBytes("src_a\\etude.mid", MidiFixtureBuilder.BuildSimpleSingleNoteType0(60));
        string secondEtudePath = temp.WriteBytes("src_b\\etude.mid", MidiFixtureBuilder.BuildSimpleSingleNoteType0(64));

        var svc = new LibraryService(libDir);

        SongImportResult badImport = svc.ImportFile(brokenPath);
        Assert.False(badImport.IsSuccess);
        Assert.Empty(svc.GetAll());
        Assert.False(File.Exists(Path.Combine(libDir, "broken.mid")));

        SongImportResult firstImport = svc.ImportFile(firstEtudePath);
        SongImportResult secondImport = svc.ImportFile(secondEtudePath);
        Assert.True(firstImport.IsSuccess);
        Assert.True(secondImport.IsSuccess);

        IReadOnlyList<LibraryEntry> entries = svc.GetAll();
        Assert.Equal(2, entries.Count);
        Assert.Equal("etude.mid", entries[0].FileName);
        Assert.Equal("etude (2).mid", entries[1].FileName);
        Assert.True(File.Exists(svc.GetSongFilePath(entries[0])));
        Assert.True(File.Exists(svc.GetSongFilePath(entries[1])));

        string firstCopiedPath = svc.GetSongFilePath(entries[0]);
        string secondCopiedPath = svc.GetSongFilePath(entries[1]);

        Assert.True(svc.Remove(entries[0].Id, deleteFile: true));
        Assert.False(File.Exists(firstCopiedPath));
        Assert.True(File.Exists(secondCopiedPath));

        LibraryEntry remaining = Assert.Single(svc.GetAll());
        Assert.Equal(entries[1].Id, remaining.Id);
    }

    [Fact]
    public void E2E_M1_12b_LibraryServiceStatsBoundariesSplitClampingAndPathTraversalConfinement()
    {
        using var temp = new IsolatedTempDir("m1_12b");
        var svc = new LibraryService(temp.RootPath);
        SongImportResult imported = svc.ImportFile(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(imported.IsSuccess);
        string entryId = imported.Song!.Id;

        DateTime tEarlier = new(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);
        DateTime tLater = new(2026, 11, 25, 16, 0, 0, DateTimeKind.Utc);

        Assert.False(svc.UpdatePracticeStats(entryId, tLater, double.NaN));
        Assert.False(svc.UpdatePracticeStats(entryId, tLater, double.PositiveInfinity));
        Assert.False(svc.UpdatePracticeStats(entryId, tLater, double.NegativeInfinity));

        Assert.True(svc.UpdatePracticeStats(entryId, tLater, 150.0));
        Assert.True(svc.UpdatePracticeStats(entryId, tEarlier, -10.0));
        Assert.True(svc.UpdateHandPreferences(entryId, null, splitPoint: 200));

        LibraryEntry updated = Assert.IsType<LibraryEntry>(svc.GetById(entryId));
        Assert.Equal(100.0, updated.BestScore);
        Assert.Equal(tLater, updated.LastPracticedUtc);
        Assert.Equal(127, updated.SplitPoint);

        Assert.True(svc.UpdateHandPreferences(entryId, null, splitPoint: -5));
        LibraryEntry clampedLow = Assert.IsType<LibraryEntry>(svc.GetById(entryId));
        Assert.Equal(0, clampedLow.SplitPoint);

        var traversalEntry = updated with
        {
            FileName = "../../outside/secret.mid"
        };
        string resolvedPath = svc.GetSongFilePath(traversalEntry);
        Assert.Equal(Path.Combine(Path.GetFullPath(temp.RootPath), "secret.mid"), resolvedPath);

        Assert.Throws<ArgumentException>(() => svc.GetSongFilePath(updated with { FileName = ".." }));
        Assert.Throws<ArgumentException>(() => svc.GetSongFilePath(updated with { FileName = string.Empty }));
    }

    [Fact]
    public void E2E_M1_13_LibraryServiceCorruptIndexJson_BacksUpAndRecoversCleanly()
    {
        using var temp = new IsolatedTempDir("m1_13");
        temp.WriteText("library.json", "{corrupt");

        var svc = new LibraryService(temp.RootPath);
        IReadOnlyList<LibraryEntry> initialEntries = svc.GetAll();
        Assert.Empty(initialEntries);

        string[] backupFiles = Directory.GetFiles(temp.RootPath, "library.json.corrupt.*.bak");
        Assert.Single(backupFiles);

        SongImportResult imported = svc.ImportFile(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(imported.IsSuccess);

        var reloadedSvc = new LibraryService(temp.RootPath);
        LibraryEntry entry = Assert.Single(reloadedSvc.GetAll());
        Assert.Equal(imported.Song!.Id, entry.Id);
    }
}
