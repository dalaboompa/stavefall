using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class RunHistoryStoreTests : IDisposable
{
    private readonly string _scratchDir;

    public RunHistoryStoreTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_runs",
            Guid.NewGuid().ToString("N"));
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
    public void DefaultConstructor_TargetsLocalAppDataStavefallHistory()
    {
        string? originalDataDir = Environment.GetEnvironmentVariable("STAVEFALL_DATA_DIR");
        RunHistoryStore store;
        try
        {
            Environment.SetEnvironmentVariable("STAVEFALL_DATA_DIR", null);
            store = new RunHistoryStore();
        }
        finally
        {
            Environment.SetEnvironmentVariable("STAVEFALL_DATA_DIR", originalDataDir);
        }

        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Stavefall",
            "History",
            "runs.json");

        Assert.Equal(expected, store.RunsFilePath);
    }

    [Fact]
    public void RecordRun_RoundTripsAndQueriesChronologicallyAndTracksBestScore()
    {
        var store = new RunHistoryStore(_scratchDir);
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

        store.RecordRun(MakeRun("r2", "song-a", baseUtc.AddMinutes(5), 92.5, isLoop: true, 2, 4, new Dictionary<int, int> { [3] = 2 }));
        store.RecordRun(MakeRun("r1", "song-a", baseUtc, 78.0, isLoop: false, null, null, new Dictionary<int, int> { [1] = 4 }));
        store.RecordRun(MakeRun("r3", "song-b", baseUtc.AddMinutes(10), 85.0, isLoop: false, null, null, new Dictionary<int, int>()));

        // Reload via new store instance to verify true JSON persistence
        var reloaded = new RunHistoryStore(_scratchDir);
        IReadOnlyList<PracticeRunResult> songARuns = reloaded.GetBySong("song-a");

        Assert.Equal(2, songARuns.Count);
        Assert.Equal("r1", songARuns[0].Id);
        Assert.Equal("r2", songARuns[1].Id);
        Assert.True(songARuns[1].IsLoop);
        Assert.Equal(2, songARuns[1].LoopStartBar);
        Assert.Equal(4, songARuns[1].LoopEndBar);
        Assert.Equal(2, songARuns[1].BarMistakeCounts[3]);
        Assert.Equal(92.5, reloaded.GetBestScoreForSong("song-a"));
        Assert.Equal(85.0, reloaded.GetBestScoreForSong("song-b"));
        Assert.Null(reloaded.GetBestScoreForSong("missing-song"));

        Assert.Equal(2, reloaded.RemoveRunsForSong("song-a"));
        Assert.Empty(reloaded.GetBySong("song-a"));
        Assert.Single(reloaded.GetAll());

        reloaded.Clear();
        Assert.Empty(reloaded.GetAll());
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("null")]
    [InlineData("[null]")]
    public void GetAll_WhenJsonIsCorruptOrNull_RecoversAndBacksUpCorruptFile(string badJson)
    {
        Directory.CreateDirectory(_scratchDir);
        var store = new RunHistoryStore(_scratchDir);
        File.WriteAllText(store.RunsFilePath, badJson);

        IReadOnlyList<PracticeRunResult> runs = store.GetAll();

        Assert.Empty(runs);
        string[] backups = Directory.GetFiles(_scratchDir, "runs.json.corrupt.*.bak");
        Assert.Single(backups);
    }

    [Fact]
    public void GetAll_WhenMixedValidAndCorruptEntries_KeepsValidAndBacksUpCorruptFile()
    {
        var store = new RunHistoryStore(_scratchDir);
        const string mixedJson = """
            [
              {
                "id": "valid-1",
                "songId": "song-x",
                "songTitle": "Valid",
                "completedUtc": "2026-11-25T12:00:00Z",
                "mode": "PlayAlong",
                "hand": "Both",
                "isLoop": false,
                "tempoPercent": 100,
                "accuracyPercent": 88.5,
                "totalExpectedNotes": 10,
                "perfectCount": 8,
                "goodCount": 1,
                "okCount": 0,
                "missCount": 1,
                "wrongNoteCount": 0,
                "maxCombo": 8,
                "barMistakeCounts": { "2": 1 }
              },
              { "id": "", "songId": "" },
              null
            ]
            """;
        File.WriteAllText(store.RunsFilePath, mixedJson);

        IReadOnlyList<PracticeRunResult> loaded = store.GetAll();

        Assert.Single(loaded);
        Assert.Equal("valid-1", loaded[0].Id);
        Assert.Single(Directory.GetFiles(_scratchDir, "runs.json.corrupt.*.bak"));
    }

    [Fact]
    public async Task ConcurrentRecordAndGetAll_ProduceZeroExceptionsAndZeroTempFiles()
    {
        var store = new RunHistoryStore(_scratchDir);
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

        Task[] tasks = Enumerable.Range(0, 16)
            .Select(i => Task.Run(() =>
            {
                store.RecordRun(MakeRun(
                    $"run-{i}",
                    "concurrent-song",
                    baseUtc.AddSeconds(i),
                    70.0 + i,
                    false,
                    null,
                    null,
                    new Dictionary<int, int>()));
                _ = store.GetAll();
                _ = store.GetBestScoreForSong("concurrent-song");
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(16, store.GetBySong("concurrent-song").Count);
        Assert.Empty(Directory.GetFiles(_scratchDir, "*.tmp"));
    }

    [Fact]
    public void PracticeEngineIntegration_RecordsGradedRunsToLibraryAndExcludesListenMode()
    {
        string libDir = Path.Combine(_scratchDir, "lib");
        string histDir = Path.Combine(_scratchDir, "hist");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;
        var history = new RunHistoryStore(histDir, library);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue, runHistoryStore: history, libraryService: library);
        engine.LoadSong(song);

        // 1. Listen mode completion must NOT overwrite BestScore or record graded score
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        clock.AdvanceMs(song.DurationMs + 50.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Empty(history.GetBySong(song.Id));
        Assert.Null(library.GetById(song.Id)!.BestScore);

        // 2. PlayAlong completion records run and updates LibraryEntry BestScore & LastPracticedUtc
        engine.Stop();
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        engine.Update(clock.NowTicks);

        int noteIdx = 0;
        while (engine.Snapshot.State != PracticeState.Completed)
        {
            while (noteIdx < song.Notes.Count && song.Notes[noteIdx].StartTimeMs <= engine.Snapshot.CurrentSongMs + 1.0)
            {
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)song.Notes[noteIdx].NoteNumber, 90, MidiEventKind.NoteOn));
                noteIdx++;
            }

            clock.AdvanceMs(10.0);
            engine.Update(clock.NowTicks);
        }

        IReadOnlyList<PracticeRunResult> runs = history.GetBySong(song.Id);
        Assert.Single(runs);
        Assert.Equal(100.0, runs[0].AccuracyPercent, precision: 2);

        LibraryEntry updatedEntry = library.GetById(song.Id)!;
        Assert.NotNull(updatedEntry.LastPracticedUtc);
        Assert.Equal(100.0, updatedEntry.BestScore!.Value, precision: 2);
    }

    [Fact]
    public async Task MultiInstanceConcurrentWrites_AcrossStoresAndLibrary_LoseZeroRunsAndPreserveBestScore()
    {
        string libDir = Path.Combine(_scratchDir, "multi_lib");
        string histDir = Path.Combine(_scratchDir, "multi_hist");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var primaryLibrary = new LibraryService(libDir);
        string songId = primaryLibrary.ImportFile(samplePath).Song!.Id;

        var libraryA = new LibraryService(libDir);
        var libraryB = new LibraryService(libDir);
        var storeA = new RunHistoryStore(histDir, libraryA);
        var storeB = new RunHistoryStore(histDir, libraryB);

        const int threadCount = 8;
        const int runsPerThread = 10;
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        using var startGate = new ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Task[] tasks = Enumerable.Range(0, threadCount)
            .Select(t => Task.Run(() =>
            {
                startGate.Wait();
                RunHistoryStore store = (t % 2 == 0) ? storeA : storeB;
                for (int i = 0; i < runsPerThread; i++)
                {
                    try
                    {
                        double accuracy = 20.0 + t * 10.0 + (i * 0.5); // max = 20 + 70 + 4.5 = 94.5
                        store.RecordRun(MakeRun(
                            $"t{t}-r{i}",
                            songId,
                            baseUtc.AddSeconds(t * runsPerThread + i),
                            accuracy,
                            false,
                            null,
                            null,
                            new Dictionary<int, int>()));
                        _ = store.GetBySong(songId);
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            }))
            .ToArray();

        startGate.Set();
        await Task.WhenAll(tasks);

        Assert.Empty(errors);
        Assert.Equal(threadCount * runsPerThread, new RunHistoryStore(histDir).GetBySong(songId).Count);
        Assert.Equal(94.5, new LibraryService(libDir).GetById(songId)!.BestScore!.Value, precision: 2);
        Assert.Empty(Directory.GetFiles(histDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(libDir, "*.tmp"));
    }

    [Fact]
    public void PracticeEngine_WithSeparateRunHistoryStoreAndLibraryService_StillUpdatesLibraryStats()
    {
        string libDir = Path.Combine(_scratchDir, "sep_lib");
        string histDir = Path.Combine(_scratchDir, "sep_hist");
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");

        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;

        // RunHistoryStore constructed WITHOUT libraryService; PracticeEngine receives both separately.
        var history = new RunHistoryStore(histDir);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue, runHistoryStore: history, libraryService: library);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        engine.Update(clock.NowTicks);

        int noteIdx = 0;
        while (engine.Snapshot.State != PracticeState.Completed)
        {
            while (noteIdx < song.Notes.Count && song.Notes[noteIdx].StartTimeMs <= engine.Snapshot.CurrentSongMs + 1.0)
            {
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)song.Notes[noteIdx].NoteNumber, 90, MidiEventKind.NoteOn));
                noteIdx++;
            }

            clock.AdvanceMs(10.0);
            engine.Update(clock.NowTicks);
        }

        Assert.Single(history.GetBySong(song.Id));
        LibraryEntry updated = library.GetById(song.Id)!;
        Assert.NotNull(updated.LastPracticedUtc);
        Assert.Equal(100.0, updated.BestScore!.Value, precision: 2);
    }

    [Fact]
    public void GetAll_And_RecordRun_WhenRunsJsonHasTransientLock_PreserveExistingRunsWithoutCorruptBackup()
    {
        var store = new RunHistoryStore(_scratchDir);
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        store.RecordRun(MakeRun("r1", "song-a", baseUtc, 88.0, false, null, null, new Dictionary<int, int>()));

        // FileShare.Delete allows File.Move if backup were attempted, reproducing the transient lock trap.
        using (var transientLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
        {
            Assert.Empty(store.GetAll());
            Assert.Empty(store.GetBySong("song-a"));
            Assert.Null(store.GetBestScoreForSong("song-a"));
            Assert.Equal(0, store.RemoveRunsForSong("song-a"));

            // Recording while persistently locked queues the run in memory instead of silently dropping it.
            _ = store.RecordRun(MakeRun("r2", "song-a", baseUtc.AddMinutes(5), 95.0, false, null, null, new Dictionary<int, int>()));
            Assert.Equal(1, store.PendingRunCount);
        }

        Assert.Empty(Directory.GetFiles(_scratchDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(_scratchDir, "*.tmp"));

        IReadOnlyList<PracticeRunResult> preserved = store.GetAll();
        Assert.Equal(2, preserved.Count);
        Assert.Equal("r1", preserved[0].Id);
        Assert.Equal(88.0, preserved[0].AccuracyPercent);
        Assert.Equal("r2", preserved[1].Id);
        Assert.Equal(95.0, preserved[1].AccuracyPercent);
        Assert.Equal(0, store.PendingRunCount);

        IReadOnlyList<PracticeRunResult> reloaded = new RunHistoryStore(_scratchDir).GetAll();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal("r1", reloaded[0].Id);
        Assert.Equal("r2", reloaded[1].Id);
    }

    private static PracticeRunResult MakeRun(
        string id,
        string songId,
        DateTime completedUtc,
        double accuracy,
        bool isLoop,
        int? startBar,
        int? endBar,
        IReadOnlyDictionary<int, int> mistakes)
        => new(
            Id: id,
            SongId: songId,
            SongTitle: "Test Song",
            CompletedUtc: completedUtc,
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: isLoop,
            LoopStartBar: startBar,
            LoopEndBar: endBar,
            TempoPercent: 100,
            AccuracyPercent: accuracy,
            TotalExpectedNotes: 10,
            PerfectCount: 9,
            GoodCount: 0,
            OkCount: 0,
            MissCount: 1,
            WrongNoteCount: 0,
            MaxCombo: 9,
            BarMistakeCounts: mistakes);
}
