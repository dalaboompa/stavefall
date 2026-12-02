using System.Text.Json;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Xunit;

namespace HandsFree.Core.Tests;

public sealed class StorageDurabilityTests : IDisposable
{
    private readonly string _scratchRoot;

    public StorageDurabilityTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_durability",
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
    public void SettingsStore_Update_UnderTransient60MsLock_PreservesAllUserSettingsWithoutWiping()
    {
        string settingsDir = Path.Combine(_scratchRoot, "settings_transient");
        Directory.CreateDirectory(settingsDir);
        string settingsPath = Path.Combine(settingsDir, "settings.json");

        // Write settings.json directly so no in-memory LastKnownGood snapshot exists on the coordinator.
        var initial = new AppSettings
        {
            LastInputDeviceName = "Roland FP-10",
            LatencyOffsetMs = 42.5,
            PerfectMs = 30,
            GoodMs = 80,
            OkMs = 130,
            Theme = "Dark",
            RightHandColor = "#112233"
        };
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(initial, HandsFreeJsonContext.Default.AppSettings));

        var store = new SettingsStore(settingsDir);
        var transientLock = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(transientLock, delayMs: 60);

        AppSettings updated;
        try
        {
            updated = store.Update(s => s with { Theme = "Light" });
        }
        finally
        {
            releaseThread.Join();
            transientLock.Dispose();
        }

        Assert.Equal("Light", updated.Theme);
        Assert.Equal("Roland FP-10", updated.LastInputDeviceName);
        Assert.Equal(42.5, updated.LatencyOffsetMs);
        Assert.Equal(30, updated.PerfectMs);
        Assert.Equal("#112233", updated.RightHandColor);

        AppSettings reloaded = new SettingsStore(settingsDir).Load();
        Assert.Equal("Light", reloaded.Theme);
        Assert.Equal("Roland FP-10", reloaded.LastInputDeviceName);
        Assert.Equal(42.5, reloaded.LatencyOffsetMs);
        Assert.Equal(30, reloaded.PerfectMs);
        Assert.Equal("#112233", reloaded.RightHandColor);
        Assert.Empty(Directory.GetFiles(settingsDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));
    }

    [Fact]
    public void SettingsStore_Update_UnderPersistentLock_AbortsAndPreservesDiskSettings()
    {
        string settingsDir = Path.Combine(_scratchRoot, "settings_persistent");
        Directory.CreateDirectory(settingsDir);
        string settingsPath = Path.Combine(settingsDir, "settings.json");

        var initial = new AppSettings
        {
            LastInputDeviceName = "Roland FP-10",
            LatencyOffsetMs = 42.5,
            PerfectMs = 30,
            Theme = "Dark",
            RightHandColor = "#112233"
        };
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(initial, HandsFreeJsonContext.Default.AppSettings));

        var store = new SettingsStore(settingsDir);
        using (var persistentLock = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => store.Update(s => s with { Theme = "Light" }));
        }

        AppSettings persisted = new SettingsStore(settingsDir).Load();
        Assert.Equal("Dark", persisted.Theme);
        Assert.Equal("Roland FP-10", persisted.LastInputDeviceName);
        Assert.Equal(42.5, persisted.LatencyOffsetMs);
        Assert.Equal(30, persisted.PerfectMs);
        Assert.Equal("#112233", persisted.RightHandColor);
        Assert.Empty(Directory.GetFiles(settingsDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));
    }

    [Fact]
    public void SettingsStore_EnqueueUpdate_UnderPersistentLock_DoesNotClobberDiskFile()
    {
        string settingsDir = Path.Combine(_scratchRoot, "settings_enqueue_locked");
        Directory.CreateDirectory(settingsDir);
        string settingsPath = Path.Combine(settingsDir, "settings.json");

        var initial = new AppSettings
        {
            LastInputDeviceName = "Roland FP-10",
            Theme = "Dark",
            PerfectMs = 35
        };
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(initial, HandsFreeJsonContext.Default.AppSettings));

        var store = new SettingsStore(settingsDir);
        using (var persistentLock = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.EnqueueUpdate(s => s with { Theme = "Light" });
            Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        }

        AppSettings persisted = new SettingsStore(settingsDir).Load();
        Assert.Equal("Dark", persisted.Theme);
        Assert.Equal("Roland FP-10", persisted.LastInputDeviceName);
        Assert.Equal(35, persisted.PerfectMs);
        Assert.Empty(Directory.GetFiles(settingsDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));
    }

    [Fact]
    public void RunHistoryStore_EnqueueRecordRun_UnderTransient60MsLock_PersistsWithoutDroppingRuns()
    {
        string histDir = Path.Combine(_scratchRoot, "history_transient");
        var store = new RunHistoryStore(histDir);
        DateTime baseUtc = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        store.RecordRun(MakeRun("r1", "song-1", baseUtc, 82.0));

        var transientLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(transientLock, delayMs: 60);

        try
        {
            store.EnqueueRecordRun(MakeRun("r2", "song-1", baseUtc.AddMinutes(1), 94.5));
            Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseThread.Join();
            transientLock.Dispose();
        }

        Assert.Equal(0, store.PendingRunCount);
        IReadOnlyList<PracticeRunResult> reloaded = new RunHistoryStore(histDir).GetAll();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal("r1", reloaded[0].Id);
        Assert.Equal("r2", reloaded[1].Id);
        Assert.Empty(Directory.GetFiles(histDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(histDir, "*.tmp"));
    }

    [Fact]
    public void RunHistoryStore_EnqueueRecordRun_UnderPersistentLock_QueuesAndPersistsAfterUnlockFlush()
    {
        string histDir = Path.Combine(_scratchRoot, "history_persistent");
        var store = new RunHistoryStore(histDir);
        DateTime baseUtc = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        store.RecordRun(MakeRun("r1", "song-1", baseUtc, 80.0));

        using (var persistentLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.EnqueueRecordRun(MakeRun("r2", "song-1", baseUtc.AddMinutes(1), 91.0));
            bool flushedWhileLocked = store.Flush(TimeSpan.FromSeconds(5));
            Assert.False(flushedWhileLocked);
            Assert.Equal(1, store.PendingRunCount);
        }

        Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, store.PendingRunCount);

        IReadOnlyList<PracticeRunResult> reloaded = new RunHistoryStore(histDir).GetAll();
        Assert.Equal(2, reloaded.Count);
        Assert.Equal("r1", reloaded[0].Id);
        Assert.Equal("r2", reloaded[1].Id);
        Assert.Empty(Directory.GetFiles(histDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(histDir, "*.tmp"));
    }

    [Fact]
    public void LibraryService_GetAll_UnderTransient60MsLock_RetriesAndReturnsExistingEntries()
    {
        string libDir = Path.Combine(_scratchRoot, "lib_transient");
        string sourceDir = Path.Combine(_scratchRoot, "src_transient");
        Directory.CreateDirectory(sourceDir);
        string midiPath = WriteSimpleMidi(Path.Combine(sourceDir, "song.mid"));

        var service = new LibraryService(libDir);
        SongImportResult imported = service.ImportFile(midiPath);
        Assert.True(imported.IsSuccess, imported.ErrorMessage);
        string indexPath = Path.Combine(libDir, "library.json");

        var transientLock = new FileStream(indexPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Thread releaseThread = StartTimedLockRelease(transientLock, delayMs: 60);

        IReadOnlyList<LibraryEntry> entries;
        try
        {
            entries = service.GetAll();
        }
        finally
        {
            releaseThread.Join();
            transientLock.Dispose();
        }

        LibraryEntry only = Assert.Single(entries);
        Assert.Equal(imported.Song!.Id, only.Id);
        Assert.True(service.Flush(TimeSpan.FromSeconds(2)));
        Assert.Empty(Directory.GetFiles(libDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(libDir, "*.tmp"));
    }

    [Fact]
    public void StoragePathCoordinator_FaultingFireAndForgetWork_DoesNotBreakSubsequentOperations()
    {
        string coordFile = Path.Combine(_scratchRoot, "coord", "fault_recovery.json");
        StoragePathCoordinator coordinator = StoragePathCoordinator.ForPath(coordFile);

        int executedAfterFault = 0;
        coordinator.EnqueueFireAndForget(() => throw new InvalidOperationException("Simulated background fault"));
        coordinator.EnqueueFireAndForget(() => Interlocked.Increment(ref executedAfterFault));

        Assert.True(coordinator.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref executedAfterFault));
    }

    private static PracticeRunResult MakeRun(string id, string songId, DateTime completedUtc, double accuracy)
        => new(
            Id: id,
            SongId: songId,
            SongTitle: "Durability Song",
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
            GoodCount: 1,
            OkCount: 0,
            MissCount: 0,
            WrongNoteCount: 0,
            MaxCombo: 10,
            BarMistakeCounts: new Dictionary<int, int>());

    private static string WriteSimpleMidi(string path)
    {
        var track = new TrackChunk(
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)80),
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { DeltaTime = 480 });
        var midi = new MidiFile(track)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(480)
        };
        midi.Write(path, overwriteFile: true, format: MidiFileFormat.SingleTrack);
        return path;
    }

    private static Thread StartTimedLockRelease(FileStream lockStream, int delayMs)
    {
        var releaseThread = new Thread(() =>
        {
            Thread.Sleep(delayMs);
            lockStream.Dispose();
        })
        {
            IsBackground = true,
            Name = "TransientLockReleaser"
        };
        releaseThread.Start();
        return releaseThread;
    }
}
