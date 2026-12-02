using System.Text.Json;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class StorageBugRegressionTests : IDisposable
{
    private readonly string _scratchRoot;

    public StorageBugRegressionTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_storage_bugs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public void BUG01_RecordRun_WhenRunsJsonPersistentlyLocked_DoesNotUpdateLibraryStatsOutOfSync()
    {
        string libDir = Path.Combine(_scratchRoot, "bug01_sync_lib");
        string histDir = Path.Combine(_scratchRoot, "bug01_sync_hist");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;
        var history = new RunHistoryStore(histDir, library);
        DateTime baseUtc = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        history.RecordRun(MakeRun("r1", song.Id, baseUtc, 70.0));
        Assert.Equal(70.0, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);

        using (var lockStream = new FileStream(history.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _ = history.RecordRun(MakeRun("r2", song.Id, baseUtc.AddMinutes(5), 99.0));

            Assert.Equal(1, history.PendingRunCount);
            Assert.DoesNotContain(new RunHistoryStore(histDir).GetBySong(song.Id), r => r.Id == "r2");
            Assert.Equal(70.0, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);
        }

        history.Flush();
        Assert.Equal(0, history.PendingRunCount);
        IReadOnlyList<PracticeRunResult> finalRuns = new RunHistoryStore(histDir).GetBySong(song.Id);
        double expectedBest = finalRuns.Max(r => r.AccuracyPercent);
        Assert.Equal(expectedBest, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);
    }

    [Fact]
    public async Task BUG01_EnqueueRecordRun_And_RecordRunAsync_WhenRunsJsonLocked_DoNotUpdateLibraryStatsUntilPersisted()
    {
        string libDir = Path.Combine(_scratchRoot, "bug01_async_lib");
        string histDir = Path.Combine(_scratchRoot, "bug01_async_hist");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;
        var history = new RunHistoryStore(histDir, library);
        DateTime baseUtc = new(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        history.RecordRun(MakeRun("r1", song.Id, baseUtc, 70.0));

        using (var lockStream = new FileStream(history.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            history.EnqueueRecordRun(MakeRun("r2", song.Id, baseUtc.AddMinutes(1), 98.0));
            _ = history.Flush(TimeSpan.FromSeconds(2));
            Assert.Equal(70.0, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);

            _ = await history.RecordRunAsync(MakeRun("r3", song.Id, baseUtc.AddMinutes(2), 99.0));
            Assert.Equal(70.0, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);
        }

        history.Flush();
        IReadOnlyList<PracticeRunResult> finalRuns = new RunHistoryStore(histDir).GetBySong(song.Id);
        double expectedBest = finalRuns.Max(r => r.AccuracyPercent);
        Assert.Equal(expectedBest, new LibraryService(libDir).GetById(song.Id)!.BestScore!.Value, precision: 2);
    }

    [Fact]
    public void BUG02_GetAll_WhenAllEntriesCorrupt_QuarantinesAndRewritesEmptyValidIndexConsistently()
    {
        string libDir = Path.Combine(_scratchRoot, "bug02_all_corrupt");
        Directory.CreateDirectory(libDir);
        string indexPath = Path.Combine(libDir, "library.json");
        File.WriteAllText(indexPath, """[{"id":"broken"}]""");

        var library = new LibraryService(libDir);
        IReadOnlyList<LibraryEntry> entries = library.GetAll();

        Assert.Empty(entries);
        Assert.Single(Directory.GetFiles(libDir, "library.json.corrupt.*.bak"));
        Assert.True(File.Exists(indexPath), "library.json should be rewritten as an empty JSON array after quarantine.");
        Assert.Equal("[]", File.ReadAllText(indexPath).Trim());
    }

    [Fact]
    public void BUG02_GetAll_WhenMixedCorruptAndValidEntries_PreservesValidIndexOnDisk()
    {
        string libDir = Path.Combine(_scratchRoot, "bug02_mixed");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;
        string indexPath = Path.Combine(libDir, "library.json");

        string validJson = File.ReadAllText(indexPath).TrimEnd();
        string mixedJson = validJson[..^1] + ",{\"id\":\"broken\"}]";
        File.WriteAllText(indexPath, mixedJson);

        IReadOnlyList<LibraryEntry> entries = new LibraryService(libDir).GetAll();
        Assert.Single(entries);
        Assert.Equal(song.Id, entries[0].Id);
        Assert.Single(Directory.GetFiles(libDir, "library.json.corrupt.*.bak"));
        Assert.True(File.Exists(indexPath));
        Assert.Single(new LibraryService(libDir).GetAll());
    }

    [Theory]
    [InlineData("""{"outputMode":999}""")]
    [InlineData("""{"quantizationGrid":999}""")]
    [InlineData("""{"viewMode":-1}""")]
    public void BUG03_StavefallJsonContext_DeserializeAppSettings_RejectsUndefinedEnumIntegers(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings));
    }

    [Fact]
    public void BUG03_StavefallJsonContext_DeserializeAppSettings_DoesNotLeaveNullOnNonNullableStringProperties()
    {
        const string json = """{"theme":null,"rightHandColor":null,"leftHandColor":null}""";

        AppSettings? settings = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings);
        Assert.NotNull(settings);
        Assert.NotNull(settings!.Theme);
        Assert.NotNull(settings.RightHandColor);
        Assert.NotNull(settings.LeftHandColor);
    }

    [Fact]
    public async Task BUG04_StoragePathCoordinator_ReentrantExecuteSync_DoesNotDeadlock()
    {
        string path = Path.Combine(_scratchRoot, "reentrant_sync.json");
        var coord = StoragePathCoordinator.ForPath(path);

        Task<int> work = Task.Run(() => coord.ExecuteSync(() => coord.ExecuteSync(() => 42)));
        Task completed = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(2)));

        Assert.Same(work, completed);
        Assert.Equal(42, await work);
    }

    [Fact]
    public async Task BUG04_StoragePathCoordinator_EnqueueFireAndForgetCallingExecuteSync_DoesNotDeadlock()
    {
        string path = Path.Combine(_scratchRoot, "reentrant_enqueue.json");
        var coord = StoragePathCoordinator.ForPath(path);
        bool innerExecuted = false;

        coord.EnqueueFireAndForget(() => coord.ExecuteSync(() =>
        {
            innerExecuted = true;
        }));

        Task<bool> flushTask = Task.Run(() => coord.Flush(TimeSpan.FromSeconds(2)));
        Task completed = await Task.WhenAny(flushTask, Task.Delay(TimeSpan.FromSeconds(3)));

        Assert.Same(flushTask, completed);
        Assert.True(await flushTask);
        Assert.True(innerExecuted);
    }

    [Fact]
    public void BUG14_RunHistoryStore_WhenAllEntriesCorrupt_QuarantinesAndRewritesEmptyValidIndex()
    {
        string histDir = Path.Combine(_scratchRoot, "bug14_runs");
        Directory.CreateDirectory(histDir);
        string runsPath = Path.Combine(histDir, "runs.json");
        File.WriteAllText(runsPath, """[{"id":"broken"}]""");

        var store = new RunHistoryStore(histDir);
        IReadOnlyList<PracticeRunResult> runs = store.GetAll();

        Assert.Empty(runs);
        Assert.Single(Directory.GetFiles(histDir, "runs.json.corrupt.*.bak"));
        Assert.True(File.Exists(store.RunsFilePath), "runs.json should be rewritten as an empty JSON array after quarantine.");
        Assert.Equal("[]", File.ReadAllText(store.RunsFilePath).Trim());
    }

    [Fact]
    public void BUG14_TryQuarantineCorruptFile_RapidCallsSameMillisecond_DoNotOverwritePreviousBackup()
    {
        string dir = Path.Combine(_scratchRoot, "bug14_quarantine");
        Directory.CreateDirectory(dir);
        string targetPath = Path.Combine(dir, "target.json");

        // Warm up File.WriteAllText + TryQuarantineCorruptFile, then wait for a fresh millisecond tick
        // so consecutive rapid quarantines land inside the same yyyyMMddHHmmssfff window.
        File.WriteAllText(targetPath, """{"warmup":0}""");
        string? warmup = AtomicFileHelper.TryQuarantineCorruptFile(targetPath);
        Assert.NotNull(warmup);
        File.Delete(warmup!);

        int startMs = DateTime.UtcNow.Millisecond;
        while (DateTime.UtcNow.Millisecond == startMs)
        {
        }

        const int attempts = 15;
        for (int i = 0; i < attempts; i++)
        {
            File.WriteAllText(targetPath, $$"""{"broken":{{i}}}""");
            string? backupPath = AtomicFileHelper.TryQuarantineCorruptFile(targetPath);
            Assert.NotNull(backupPath);
        }

        Assert.Equal(attempts, Directory.GetFiles(dir, "target.json.corrupt.*.bak").Length);
    }

    [Theory]
    [InlineData("""[{"id":"1","title":"T","fileName":"a.mid","durationMs":-5,"trackCount":1,"noteCount":1,"importedUtc":"2026-11-30T00:00:00Z"}]""")]
    [InlineData("""[{"id":"1","title":"T","fileName":"a.mid","durationMs":1000,"trackCount":-1,"noteCount":1,"importedUtc":"2026-11-30T00:00:00Z"}]""")]
    [InlineData("""[{"id":"1","title":"T","fileName":"a.mid","durationMs":1000,"trackCount":1,"noteCount":1,"importedUtc":"2026-11-30T00:00:00Z","bestScore":150.0}]""")]
    [InlineData("""[{"id":"1","title":"T","fileName":"a.mid","durationMs":1000,"trackCount":1,"noteCount":1,"importedUtc":"2026-11-30T00:00:00Z","splitPoint":200}]""")]
    [InlineData("""[{"id":"1","title":"T","fileName":"a.mid","durationMs":1000,"trackCount":1,"noteCount":1,"importedUtc":"2026-11-30T00:00:00Z","trackHandOverrides":{"0":999}}]""")]
    public void BUG15_LibraryService_LoadCorruptNumericOrEnumFields_QuarantinesInvalidEntries(string corruptJson)
    {
        string libDir = Path.Combine(_scratchRoot, "bug15_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(libDir);
        File.WriteAllText(Path.Combine(libDir, "library.json"), corruptJson);

        IReadOnlyList<LibraryEntry> entries = new LibraryService(libDir).GetAll();

        Assert.Empty(entries);
        Assert.Single(Directory.GetFiles(libDir, "library.json.corrupt.*.bak"));
    }

    [Fact]
    public void BUG16_RemoveRunsForSong_WhenPendingRunsExistAndRunsJsonLocked_PurgesPendingWithoutResurrection()
    {
        string histDir = Path.Combine(_scratchRoot, "bug16_delete_pending");
        var store = new RunHistoryStore(histDir);
        DateTime baseUtc = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        _ = store.RecordRun(MakeRun("r-keep", "song-keep", baseUtc, 85.0));

        int removed;
        using (var lockStream = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _ = store.RecordRun(MakeRun("r-del", "song-del", baseUtc.AddMinutes(1), 90.0));
            Assert.Equal(1, store.PendingRunCount);

            removed = store.RemoveRunsForSong("song-del");
        }

        store.Flush();

        Assert.Equal(1, removed);
        Assert.Equal(0, store.PendingRunCount);
        Assert.Empty(store.GetBySong("song-del"));
        Assert.Single(store.GetBySong("song-keep"));
    }

    private static PracticeRunResult MakeRun(string id, string songId, DateTime completedUtc, double accuracy)
        => new(
            Id: id,
            SongId: songId,
            SongTitle: "Storage Regression Test",
            CompletedUtc: completedUtc,
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: false,
            LoopStartBar: null,
            LoopEndBar: null,
            TempoPercent: 100,
            AccuracyPercent: accuracy,
            TotalExpectedNotes: 10,
            PerfectCount: 9,
            GoodCount: 0,
            OkCount: 0,
            MissCount: 1,
            WrongNoteCount: 0,
            MaxCombo: 9,
            BarMistakeCounts: new Dictionary<int, int>());
}
