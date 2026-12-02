using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class LibraryServiceTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _sourceDir;

    public LibraryServiceTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_library", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _sourceDir = Path.Combine(_scratchRoot, "Source");
        Directory.CreateDirectory(_sourceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public void GetAll_WhenIndexMissing_ReturnsEmptyList()
    {
        var service = new LibraryService(_libraryDir);

        IReadOnlyList<LibraryEntry> entries = service.GetAll();

        Assert.Empty(entries);
    }

    [Fact]
    public void ImportFile_ValidMidi_CopiesFileAndPersistsIndex()
    {
        string source = CreateSampleMidi("my_song.mid");
        var service = new LibraryService(_libraryDir);

        SongImportResult result = service.ImportFile(source);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.NotNull(result.Song);
        Assert.False(string.IsNullOrWhiteSpace(result.Song.Id));
        Assert.StartsWith(_libraryDir, result.Song.FilePath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(result.Song.FilePath));

        var reloaded = new LibraryService(_libraryDir);
        IReadOnlyList<LibraryEntry> entries = reloaded.GetAll();
        Assert.Single(entries);
        Assert.Equal("my_song", entries[0].Title);
        Assert.Equal("my_song.mid", entries[0].FileName);
        Assert.Equal(result.Song.Id, entries[0].Id);
        Assert.Equal(result.Song.FilePath, reloaded.GetSongFilePath(entries[0]));
    }

    [Fact]
    public void ImportFile_SameFileNameTwice_ResolvesCollisionWithSuffix()
    {
        string dirA = Path.Combine(_sourceDir, "a");
        string dirB = Path.Combine(_sourceDir, "b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        string fileA = CreateSampleMidiAt(Path.Combine(dirA, "song.mid"), 60);
        string fileB = CreateSampleMidiAt(Path.Combine(dirB, "song.mid"), 64);

        var service = new LibraryService(_libraryDir);
        SongImportResult first = service.ImportFile(fileA);
        SongImportResult second = service.ImportFile(fileB);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);

        IReadOnlyList<LibraryEntry> entries = service.GetAll();
        Assert.Equal(2, entries.Count);
        Assert.Equal("song.mid", entries[0].FileName);
        Assert.Equal("song (2).mid", entries[1].FileName);
        Assert.True(File.Exists(service.GetSongFilePath(entries[0])));
        Assert.True(File.Exists(service.GetSongFilePath(entries[1])));
    }

    [Fact]
    public void ImportFile_InvalidMidi_DoesNotCopyOrPersistEntry()
    {
        string badPath = Path.Combine(_sourceDir, "broken.mid");
        File.WriteAllText(badPath, "corrupt content");
        var service = new LibraryService(_libraryDir);

        SongImportResult result = service.ImportFile(badPath);

        Assert.False(result.IsSuccess);
        Assert.Empty(service.GetAll());
        Assert.False(File.Exists(Path.Combine(_libraryDir, "broken.mid")));
    }

    [Fact]
    public void UpdatePracticeStats_KeepsMaximumBestScoreAndPersistsAcrossInstances()
    {
        string source = CreateSampleMidi("stats_song.mid");
        var service = new LibraryService(_libraryDir);
        SongImportResult imported = service.ImportFile(source);
        string id = imported.Song!.Id;

        DateTime firstRun = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        DateTime secondRun = new(2026, 11, 25, 11, 0, 0, DateTimeKind.Utc);

        Assert.True(service.UpdatePracticeStats(id, firstRun, 91.5));
        Assert.True(service.UpdatePracticeStats(id, secondRun, 84.0));

        var reloaded = new LibraryService(_libraryDir);
        LibraryEntry? entry = reloaded.GetById(id);
        Assert.NotNull(entry);
        Assert.Equal(secondRun, entry.LastPracticedUtc);
        Assert.Equal(91.5, entry.BestScore!.Value, precision: 2);
    }

    [Fact]
    public void UpdateHandPreferences_PersistsOverridesAndSplitPoint()
    {
        string source = CreateSampleMidi("prefs_song.mid");
        var service = new LibraryService(_libraryDir);
        string id = service.ImportFile(source).Song!.Id;

        var overrides = new Dictionary<int, HandAssignment> { [0] = HandAssignment.Left };
        Assert.True(service.UpdateHandPreferences(id, overrides, splitPoint: 62));

        var reloaded = new LibraryService(_libraryDir);
        LibraryEntry? entry = reloaded.GetById(id);
        Assert.NotNull(entry);
        Assert.Equal(62, entry.SplitPoint);
        Assert.NotNull(entry.TrackHandOverrides);
        Assert.Equal(HandAssignment.Left, entry.TrackHandOverrides[0]);
    }

    [Fact]
    public void Remove_DeletesEntryAndCopiedMidiFile()
    {
        string source = CreateSampleMidi("removable.mid");
        var service = new LibraryService(_libraryDir);
        SongImportResult imported = service.ImportFile(source);
        string id = imported.Song!.Id;
        string copiedPath = imported.Song.FilePath;

        Assert.True(File.Exists(copiedPath));
        Assert.True(service.Remove(id, deleteFile: true));
        Assert.False(File.Exists(copiedPath));
        Assert.Empty(service.GetAll());
    }

    [Fact]
    public void GetAll_WhenLibraryJsonCorrupt_RecoversToEmptyAndBacksUpFile()
    {
        Directory.CreateDirectory(_libraryDir);
        string indexPath = Path.Combine(_libraryDir, "library.json");
        File.WriteAllText(indexPath, "{ this is not valid json !!!");

        var service = new LibraryService(_libraryDir);
        IReadOnlyList<LibraryEntry> entries = service.GetAll();

        Assert.Empty(entries);
        string[] backups = Directory.GetFiles(_libraryDir, "library.json.corrupt.*.bak");
        Assert.Single(backups);
    }

    [Fact]
    public void ImportFile_FilenameWithLeadingSpaces_SanitizesCleanly()
    {
        string source = CreateSampleMidi("   spaced_song   .mid");
        var service = new LibraryService(_libraryDir);

        SongImportResult result = service.ImportFile(source);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        LibraryEntry entry = Assert.Single(service.GetAll());
        Assert.Equal("spaced_song.mid", entry.FileName);
        Assert.True(File.Exists(service.GetSongFilePath(entry)));
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"id\":\"x\"}]")]
    [InlineData("null")]
    public void LoadAndQuery_WhenLibraryJsonHasNullOrPartialEntries_DoesNotThrowAndRecoversCleanly(string rawJson)
    {
        Directory.CreateDirectory(_libraryDir);
        string indexPath = Path.Combine(_libraryDir, "library.json");
        File.WriteAllText(indexPath, rawJson);

        var service = new LibraryService(_libraryDir);

        Assert.Empty(service.GetAll());
        Assert.Null(service.GetById("x"));
        Assert.False(service.Remove("x", deleteFile: true));
        Assert.NotEmpty(Directory.GetFiles(_libraryDir, "library.json.corrupt.*.bak"));
    }

    [Fact]
    public void GetAll_WhenLibraryJsonHasMixedValidAndCorruptEntries_KeepsValidAndBacksUpCorruptFile()
    {
        string source = CreateSampleMidi("valid_song.mid");
        var service = new LibraryService(_libraryDir);
        string validId = service.ImportFile(source).Song!.Id;

        string indexPath = Path.Combine(_libraryDir, "library.json");
        string originalJson = File.ReadAllText(indexPath);
        string mixedJson = originalJson.TrimEnd()[..^1] + ", null, {\"id\":\"broken\"}]";
        File.WriteAllText(indexPath, mixedJson);

        var reloaded = new LibraryService(_libraryDir);
        IReadOnlyList<LibraryEntry> entries = reloaded.GetAll();

        LibraryEntry preserved = Assert.Single(entries);
        Assert.Equal(validId, preserved.Id);
        Assert.Null(reloaded.GetById("broken"));
        Assert.NotEmpty(Directory.GetFiles(_libraryDir, "library.json.corrupt.*.bak"));
    }

    [Fact]
    public void GetSongFilePath_WithTraversalFileName_StaysConfinedInsideLibraryDirectory()
    {
        var service = new LibraryService(_libraryDir);
        var entry = new LibraryEntry(
            Id: "abc",
            Title: "Escape",
            FileName: Path.Combine("..", "escape.mid"),
            DurationMs: 1000,
            TrackCount: 1,
            NoteCount: 1,
            ImportedUtc: DateTime.UtcNow);

        string resolved = service.GetSongFilePath(entry);

        Assert.Equal(Path.Combine(_libraryDir, "escape.mid"), resolved);
        Assert.StartsWith(_libraryDir, resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void UpdatePracticeStats_NonFiniteScore_ReturnsFalseAndPreservesExistingStats(double invalidScore)
    {
        string source = CreateSampleMidi("nonfinite_score.mid");
        var service = new LibraryService(_libraryDir);
        string id = service.ImportFile(source).Song!.Id;

        DateTime baselineTime = new(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(service.UpdatePracticeStats(id, baselineTime, 82.5));

        DateTime invalidRunTime = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(service.UpdatePracticeStats(id, invalidRunTime, invalidScore));

        var reloaded = new LibraryService(_libraryDir);
        LibraryEntry? entry = reloaded.GetById(id);
        Assert.NotNull(entry);
        Assert.Equal(baselineTime, entry.LastPracticedUtc);
        Assert.Equal(82.5, entry.BestScore!.Value, precision: 2);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(200, 127)]
    [InlineData(60, 60)]
    [InlineData(null, null)]
    public void UpdateHandPreferences_ClampsSplitPointToMidiRange(int? requestedSplitPoint, int? expectedSplitPoint)
    {
        string source = CreateSampleMidi("clamp_split.mid");
        var service = new LibraryService(_libraryDir);
        string id = service.ImportFile(source).Song!.Id;

        Assert.True(service.UpdateHandPreferences(id, null, requestedSplitPoint));

        var reloaded = new LibraryService(_libraryDir);
        LibraryEntry? entry = reloaded.GetById(id);
        Assert.NotNull(entry);
        Assert.Equal(expectedSplitPoint, entry.SplitPoint);
    }

    [Fact]
    public void UpdatePracticeStats_WhenIndexFileIsLocked_CleansUpTemporaryFile()
    {
        string source = CreateSampleMidi("locked_index.mid");
        var service = new LibraryService(_libraryDir);
        string id = service.ImportFile(source).Song!.Id;
        string indexPath = Path.Combine(_libraryDir, "library.json");

        using (var exclusiveLock = new FileStream(indexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // LoadEntries catches IOException and returns empty (after attempting best-effort backup),
            // or if a save is attempted while locked, no .tmp file may remain.
            _ = service.UpdatePracticeStats(id, DateTime.UtcNow, 95.0);
        }

        Assert.Empty(Directory.GetFiles(_libraryDir, "*.tmp"));
    }

    [Fact]
    public void GetAll_And_UpdatePracticeStats_WhenLibraryJsonHasTransientLock_PreserveExistingEntriesWithoutCorruptBackup()
    {
        string sourceA = CreateSampleMidi("locked_preserve_a.mid");
        string sourceB = CreateSampleMidi("locked_preserve_b.mid");
        var service = new LibraryService(_libraryDir);
        SongImportResult importedA = service.ImportFile(sourceA);
        Assert.True(importedA.IsSuccess);
        string id = importedA.Song!.Id;
        string indexPath = Path.Combine(_libraryDir, "library.json");

        // FileShare.Delete allows File.Move if backup were attempted, reproducing the transient lock trap.
        using (var transientLock = new FileStream(indexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
        {
            Assert.Empty(service.GetAll());
            Assert.Null(service.GetById(id));
            Assert.False(service.UpdatePracticeStats(id, DateTime.UtcNow, 95.0));
            Assert.False(service.UpdateHandPreferences(id, null, 64));
            Assert.False(service.Remove(id, deleteFile: true));

            SongImportResult lockedImport = service.ImportFile(sourceB);
            Assert.False(lockedImport.IsSuccess);
        }

        Assert.Empty(Directory.GetFiles(_libraryDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(_libraryDir, "*.tmp"));
        Assert.False(File.Exists(Path.Combine(_libraryDir, "locked_preserve_b.mid")));

        IReadOnlyList<LibraryEntry> preserved = service.GetAll();
        LibraryEntry only = Assert.Single(preserved);
        Assert.Equal(id, only.Id);
        Assert.Null(only.BestScore);
        Assert.True(File.Exists(service.GetSongFilePath(only)));
    }

    private string CreateSampleMidi(string fileName)
        => CreateSampleMidiAt(Path.Combine(_sourceDir, fileName), 60);

    private static string CreateSampleMidiAt(string fullPath, byte pitch)
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)pitch, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)pitch, (SevenBitNumber)0) { DeltaTime = 480 });
        var midi = new MidiFile(track)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(480)
        };
        midi.Write(fullPath, overwriteFile: true, format: MidiFileFormat.SingleTrack);
        return fullPath;
    }
}
