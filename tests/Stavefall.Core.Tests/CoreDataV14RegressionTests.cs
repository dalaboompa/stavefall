using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class CoreDataV14RegressionTests : IDisposable
{
    private readonly string _scratchDir;

    public CoreDataV14RegressionTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_core_v14",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratchDir))
            {
                Directory.Delete(_scratchDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // -------------------------------------------------------------------------
    // 1. Storage Durability, Cross-Process Safety & Security
    // -------------------------------------------------------------------------

    [Fact]
    public async Task StoragePathCoordinator_CrossProcessMutex_SerializesAccessAndRecoversAbandonedMutex()
    {
        string targetPath = Path.Combine(_scratchDir, "mutex_test", "settings.json");
        StoragePathCoordinator coordinator = StoragePathCoordinator.ForPath(targetPath);
        string mutexName = StoragePathCoordinator.GetCrossProcessMutexName(targetPath);

        // Part A: Active holder on another thread blocks coordinator until released.
        using var acquired = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var workEntered = new ManualResetEventSlim(false);

        var holderThread = new Thread(() =>
        {
            using var externalMutex = new Mutex(initiallyOwned: false, name: mutexName);
            Assert.True(externalMutex.WaitOne(TimeSpan.FromSeconds(5)));
            try
            {
                acquired.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                externalMutex.ReleaseMutex();
            }
        })
        {
            IsBackground = true
        };
        holderThread.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)));

        Task<int> blockedTask = Task.Run(() => coordinator.ExecuteSync(() =>
        {
            workEntered.Set();
            return 17;
        }));

        Assert.False(workEntered.Wait(150));
        release.Set();
        Assert.True(holderThread.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(17, await blockedTask);

        // Part B: Abandoned mutex (owner thread exits without ReleaseMutex) recovers cleanly.
        string abandonedPath = Path.Combine(_scratchDir, "mutex_abandoned", "settings.json");
        StoragePathCoordinator abandonedCoord = StoragePathCoordinator.ForPath(abandonedPath);
        string abandonedName = StoragePathCoordinator.GetCrossProcessMutexName(abandonedPath);

        using var liveHandle = new Mutex(initiallyOwned: false, name: abandonedName);
        using var abandonAcquired = new ManualResetEventSlim(false);
        var abandoner = new Thread(() =>
        {
            Assert.True(liveHandle.WaitOne(TimeSpan.FromSeconds(5)));
            abandonAcquired.Set();
            // Intentionally exit without calling ReleaseMutex() to leave an abandoned mutex.
        })
        {
            IsBackground = true
        };
        abandoner.Start();
        Assert.True(abandonAcquired.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(abandoner.Join(TimeSpan.FromSeconds(5)));

        int recoveredResult = abandonedCoord.ExecuteSync(static () => 42);
        Assert.Equal(42, recoveredResult);
    }

    [Fact]
    public void SettingsStore_Reset_PreservesOnboardingFlagsWhileResettingPreferences()
    {
        string dir = Path.Combine(_scratchDir, "settings_reset");
        var store = new SettingsStore(dir);
        store.Save(new AppSettings
        {
            Theme = "Dark",
            PerfectMs = 80,
            SplitPoint = 48,
            StarterSongsOffered = true,
            HasSeenAutoFingeringTip = true
        });

        AppSettings reset = store.Reset();

        Assert.Equal(AppSettings.DefaultTheme, reset.Theme);
        Assert.Equal(50, reset.PerfectMs);
        Assert.Equal(60, reset.SplitPoint);
        Assert.True(reset.StarterSongsOffered);
        Assert.True(reset.HasSeenAutoFingeringTip);

        AppSettings reloaded = store.Load();
        Assert.True(reloaded.StarterSongsOffered);
        Assert.True(reloaded.HasSeenAutoFingeringTip);
    }

    [Fact]
    public void SettingsStore_EnqueueUpdate_WhenLocked_FiresPersistenceFailedAndRetriesOnFlush()
    {
        string dir = Path.Combine(_scratchDir, "settings_retry");
        var store = new SettingsStore(dir);
        store.Save(new AppSettings { PerfectMs = 50 });

        Exception? observedFailure = null;
        using var failureSignal = new ManualResetEventSlim(false);
        store.PersistenceFailed += ex =>
        {
            observedFailure = ex;
            failureSignal.Set();
        };

        using (var exclusiveLock = new FileStream(store.SettingsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.EnqueueUpdate(static s => s with { PerfectMs = 75 });
            Assert.True(failureSignal.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotNull(observedFailure);
            Assert.True(store.PendingUpdateCount >= 1);
            Assert.True(exclusiveLock.CanWrite);
        }

        Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, store.PendingUpdateCount);
        Assert.Equal(75, store.Load().PerfectMs);
    }

    [Fact]
    public void CorruptJsonStores_QuarantineAndExposeRecoveryNotice_AndRefuseOverwriteWhenQuarantineBlocked()
    {
        // Part A: Successful quarantine exposes LastRecoveryNotice and ClearRecoveryNotice clears it.
        string dirA = Path.Combine(_scratchDir, "corrupt_quarantine");
        string libDirA = Path.Combine(dirA, "Library");
        string histDirA = Path.Combine(dirA, "History");
        Directory.CreateDirectory(libDirA);
        Directory.CreateDirectory(histDirA);
        File.WriteAllText(Path.Combine(dirA, "settings.json"), "{{{corrupt-settings");
        File.WriteAllText(Path.Combine(libDirA, "library.json"), "{{{corrupt-library");
        File.WriteAllText(Path.Combine(histDirA, "runs.json"), "{{{corrupt-runs");

        var settingsStore = new SettingsStore(dirA);
        _ = settingsStore.Load();
        Assert.NotNull(settingsStore.LastRecoveryNotice);
        Assert.NotNull(settingsStore.LastRecoveryNotice!.QuarantinedBackupPath);
        Assert.True(File.Exists(settingsStore.LastRecoveryNotice.QuarantinedBackupPath));
        settingsStore.ClearRecoveryNotice();
        Assert.Null(settingsStore.LastRecoveryNotice);

        var library = new LibraryService(libDirA);
        Assert.Empty(library.GetAll());
        Assert.NotNull(library.LastRecoveryNotice);
        Assert.NotNull(library.LastRecoveryNotice!.QuarantinedBackupPath);
        Assert.True(File.Exists(library.LastRecoveryNotice.QuarantinedBackupPath));
        library.ClearRecoveryNotice();
        Assert.Null(library.LastRecoveryNotice);

        var history = new RunHistoryStore(histDirA);
        Assert.Empty(history.GetAll());
        Assert.NotNull(history.LastRecoveryNotice);
        Assert.NotNull(history.LastRecoveryNotice!.QuarantinedBackupPath);
        Assert.True(File.Exists(history.LastRecoveryNotice.QuarantinedBackupPath));
        history.ClearRecoveryNotice();
        Assert.Null(history.LastRecoveryNotice);

        // Part B: When quarantine rename is blocked (no FileShare.Delete), refuse destructive overwrite.
        string libDirB = Path.Combine(_scratchDir, "corrupt_blocked", "Library");
        Directory.CreateDirectory(libDirB);
        string indexPathB = Path.Combine(libDirB, "library.json");
        const string originalCorruptPayload = "{{{do-not-destroy-this-corrupt-index";
        File.WriteAllText(indexPathB, originalCorruptPayload);

        var blockedLibrary = new LibraryService(libDirB);
        using (var noDeleteLock = new FileStream(indexPathB, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Empty(blockedLibrary.GetAll());
            Assert.NotNull(blockedLibrary.LastRecoveryNotice);
            Assert.Null(blockedLibrary.LastRecoveryNotice!.QuarantinedBackupPath);
            Assert.True(noDeleteLock.CanRead);
        }

        Assert.Equal(originalCorruptPayload, File.ReadAllText(indexPathB));
    }

    [Fact]
    public void RunHistoryStore_Flush_RespectsShortTimeoutBudgetWhenLocked()
    {
        string histDir = Path.Combine(_scratchDir, "history_flush_timeout");
        var store = new RunHistoryStore(histDir);
        store.RecordRun(CreateSampleRun("run-1", "song-1", "Etude 1", DateTime.UtcNow.AddMinutes(-2)));

        using (var exclusiveLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.EnqueueRecordRun(CreateSampleRun("run-2", "song-1", "Etude 1", DateTime.UtcNow.AddMinutes(-1)));
            var sw = Stopwatch.StartNew();
            _ = store.Flush(TimeSpan.FromMilliseconds(100));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 2500, $"RunHistoryStore.Flush(100ms) took {sw.ElapsedMilliseconds} ms.");
            Assert.True(exclusiveLock.CanWrite);
        }

        Assert.True(store.Flush(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, store.GetAll().Count);
    }

    [Theory]
    [InlineData("prelude.mid", true)]
    [InlineData("sonata.MIDI", true)]
    [InlineData("etude.musicxml", true)]
    [InlineData("waltz.xml", true)]
    [InlineData("nocturne.mxl", true)]
    [InlineData("library.json", false)]
    [InlineData("CON.mid", false)]
    [InlineData("nul.xml", false)]
    [InlineData("COM1.mid", false)]
    [InlineData("LPT9.musicxml", false)]
    [InlineData("../escape.mid", false)]
    [InlineData("sub/song.mid", false)]
    [InlineData(@"sub\song.mid", false)]
    [InlineData("song:ads.mid", false)]
    [InlineData("payload.exe", false)]
    [InlineData(".mid", false)]
    [InlineData("song.mid ", false)]
    [InlineData(" song.mid", false)]
    [InlineData("song.mid.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LibraryService_IsSafeLibraryFileName_EnforcesAllowlistAndBlocksTraversalOrDeviceNames(string? fileName, bool expected)
        => Assert.Equal(expected, LibraryService.IsSafeLibraryFileName(fileName));

    [Fact]
    public async Task LibraryService_RejectsUnsupportedExtension_ImportsStreamsAsync_AndLoadsReorderedCompactSidecar()
    {
        string libDir = Path.Combine(_scratchDir, "library_v14");
        var library = new LibraryService(libDir);

        string exePath = Path.Combine(_scratchDir, "not_a_song.exe");
        await File.WriteAllBytesAsync(exePath, BuildMinimalMidiBytes());
        SongImportResult badImport = library.ImportFile(exePath);
        Assert.False(badImport.IsSuccess);

        using var midiStream = new MemoryStream(BuildMinimalMidiBytes());
        using var xmlStream = new MemoryStream(Encoding.UTF8.GetBytes(BuildSimpleMusicXml("Stream Prelude")));
        IReadOnlyList<SongImportResult> imported = await library.ImportStreamsAsync(
        [
            new SongStreamSource("stream_midi.mid", midiStream),
            new SongStreamSource("stream_xml.musicxml", xmlStream)
        ]);

        Assert.Equal(2, imported.Count);
        Assert.True(imported[0].IsSuccess, imported[0].ErrorMessage);
        Assert.True(imported[1].IsSuccess, imported[1].ErrorMessage);

        IReadOnlyList<LibraryEntry> entries = library.GetAll();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.True(File.Exists(library.GetSongFilePath(e))));

        // Compact sidecar with reordered JSON keys ("v" not first) must still deserialize cleanly.
        string entryId = entries[0].Id;
        string sidecarPath = library.GetSongFingeringsFilePath(entryId);
        Directory.CreateDirectory(Path.GetDirectoryName(sidecarPath)!);
        string reorderedJson = $"{{\"n\":4,\"d\":\"{Convert.ToBase64String([1, 2, 3, 4])}\",\"v\":2}}";
        await File.WriteAllTextAsync(sidecarPath, reorderedJson);

        IReadOnlyDictionary<int, byte>? loaded = library.LoadSongFingerings(entryId);
        Assert.NotNull(loaded);
        Assert.Equal(4, loaded!.Count);
        Assert.Equal((byte)1, loaded[0]);
        Assert.Equal((byte)2, loaded[1]);
        Assert.Equal((byte)3, loaded[2]);
        Assert.Equal((byte)4, loaded[3]);
    }

    [Fact]
    public void DataExport_WriteBackup_FiltersShellArtifactsAndDocumentsBothInstallPaths()
    {
        string root = Path.Combine(_scratchDir, "backup_filter");
        string libDir = Path.Combine(root, "Library");
        string histDir = Path.Combine(root, "History");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(histDir);

        var settings = new SettingsStore(root);
        settings.Save(new AppSettings { Theme = "Dark" });
        File.WriteAllText(Path.Combine(libDir, "desktop.ini"), "[.ShellClassInfo]");
        File.WriteAllText(Path.Combine(libDir, "Thumbs.db"), "thumb");
        File.WriteAllText(Path.Combine(histDir, "desktop.ini"), "[.ShellClassInfo]");

        using var ms = new MemoryStream();
        _ = DataExport.WriteBackup(ms, settings.SettingsFilePath, libDir, histDir);
        ms.Position = 0;

        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        string[] names = zip.Entries.Select(static e => e.FullName).ToArray();
        Assert.DoesNotContain(names, static n => n.Contains("desktop.ini", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, static n => n.Contains("Thumbs.db", StringComparison.OrdinalIgnoreCase));

        ZipArchiveEntry? readme = zip.GetEntry("README.txt");
        Assert.NotNull(readme);
        using var reader = new StreamReader(readme!.Open());
        string note = reader.ReadToEnd();
        Assert.Contains(@"%LOCALAPPDATA%\Stavefall", note, StringComparison.Ordinal);
        Assert.Contains(@"LocalCache\Local\Stavefall", note, StringComparison.Ordinal);
    }

    [Fact]
    public void DataExport_RestoreDataBackup_RejectsDuplicatesOversizedJsonAndInvalidMetadataWithoutMutatingLiveRoot()
    {
        string liveRoot = Path.Combine(_scratchDir, "restore_live");
        var liveSettings = new SettingsStore(liveRoot);
        liveSettings.Save(new AppSettings { Theme = "Dark", PerfectMs = 66 });

        // 1. Case-insensitive duplicate zip entries.
        string dupZip = Path.Combine(_scratchDir, "dup.zip");
        CreateZip(dupZip,
        [
            ("settings.json", Encoding.UTF8.GetBytes("{}")),
            ("SETTINGS.JSON", Encoding.UTF8.GetBytes("{}"))
        ]);
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(dupZip, liveRoot));

        // 2. Oversized settings.json (> 1 MiB).
        string bigZip = Path.Combine(_scratchDir, "big_settings.zip");
        CreateZip(bigZip,
        [
            ("settings.json", new byte[(1024 * 1024) + 64])
        ]);
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(bigZip, liveRoot));

        // 3. Invalid LibraryEntry (Windows reserved device filename).
        string badLibZip = Path.Combine(_scratchDir, "bad_lib.zip");
        string badLibJson = JsonSerializer.Serialize(new[]
        {
            new LibraryEntry("id1", "Bad", "CON.mid", 1000.0, 1, 1, DateTime.UtcNow)
        });
        CreateZip(badLibZip,
        [
            ("Library/library.json", Encoding.UTF8.GetBytes(badLibJson))
        ]);
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(badLibZip, liveRoot));

        // 4. Invalid PracticeRunResult (missing SongId / negative totals).
        string badRunsZip = Path.Combine(_scratchDir, "bad_runs.zip");
        string badRunsJson = JsonSerializer.Serialize(new[]
        {
            new PracticeRunResult(
                "r1", "", "Broken", DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both,
                false, null, null, 100, 100.0, -5, 0, 0, 0, 0, 0, 0, new Dictionary<int, int>())
        });
        CreateZip(badRunsZip,
        [
            ("History/runs.json", Encoding.UTF8.GetBytes(badRunsJson))
        ]);
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(badRunsZip, liveRoot));

        // Live settings must remain untouched after every rejected restore attempt.
        AppSettings after = liveSettings.Load();
        Assert.Equal("Dark", after.Theme);
        Assert.Equal(66, after.PerfectMs);
    }

    [Fact]
    public void DataExport_WriteHistoryCsv_NeutralizesLeadingWhitespaceBomFormulasAndFlattensNewlines()
    {
        var t0 = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
        PracticeRunResult[] runs =
        [
            CreateSampleRun("r1", "s1", "  =CMD('calc')", t0),
            CreateSampleRun("r2", "s2", "\uFEFF+1+1", t0.AddMinutes(1)),
            CreateSampleRun("r3", "s3", "Line1\r\nLine2", t0.AddMinutes(2))
        ];

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        DataExport.WriteHistoryCsv(writer, runs);
        string csv = writer.ToString();
        string[] lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, lines.Length);
        Assert.Contains("\"'  =CMD('calc')\"", lines[1], StringComparison.Ordinal);
        Assert.Contains("\"'\uFEFF+1+1\"", lines[2], StringComparison.Ordinal);
        Assert.Contains("\"Line1  Line2\"", lines[3], StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 2. Practice Engine, Metronome, SpeedTrainer & Importers
    // -------------------------------------------------------------------------

    [Fact]
    public void PracticeEngine_LoopTailCarryover_GradesLateHitWithoutWrongNote_AndExpiresUnhitTailCleanly()
    {
        SongModel song = CreateLoopTailSong();
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 1);
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 80.0, startTempoPercent: 80);

        var completedPasses = new List<PracticeRunResult>();
        engine.LoopPassCompleted += completedPasses.Add;

        engine.Play();
        engine.Update(clock.NowTicks);

        // Hit Note 0 (at 0 ms) immediately.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // At 80% tempo, 2000 song-ms = 2500 real-ms. Advance to 2525 real-ms (25 real-ms past loop wrap; 87.5 real-ms after 1950 song-ms Note 1).
        clock.AdvanceMs(2525.0);
        engine.Update(clock.NowTicks);

        // Deferred loop pass must NOT have finalized prematurely as a Miss yet.
        Assert.Empty(completedPasses);

        // Strike pitch 64 during the carryover grace window.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        PracticeRunResult pass1 = Assert.Single(completedPasses);
        Assert.Equal(2, pass1.TotalExpectedNotes);
        Assert.Equal(1, pass1.PerfectCount);
        Assert.Equal(1, pass1.GoodCount);
        Assert.Equal(0, pass1.MissCount);
        Assert.Equal(0, pass1.WrongNoteCount);
        Assert.Equal(87.5, pass1.AccuracyPercent);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(85, engine.TempoPercent);

        // Now verify an UNHIT loop-tail note expires cleanly as Miss after its grace window elapses.
        var missClock = new FakePracticeClock();
        var missQueue = new MidiInputQueue();
        using var engine2 = new PracticeEngine(missClock, missQueue);
        engine2.LoadSong(song);
        engine2.SetMode(PracticeMode.PlayAlong);
        engine2.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        engine2.SetCountInEnabled(false);
        engine2.SetLoopBars(1, 1);
        engine2.SetSpeedTrainer(enabled: true, thresholdPercent: 80.0, startTempoPercent: 80);

        var missPasses = new List<PracticeRunResult>();
        engine2.LoopPassCompleted += missPasses.Add;

        engine2.Play();
        engine2.Update(missClock.NowTicks);
        missQueue.Enqueue(new MidiInputEvent(missClock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine2.Update(missClock.NowTicks);

        // Wrap at 2500 real-ms, then advance past Note 1's 150ms Ok window (1950ms / 0.8 = 2437.5ms; +150ms = 2587.5ms).
        missClock.AdvanceMs(2525.0);
        engine2.Update(missClock.NowTicks);
        Assert.Empty(missPasses);

        missClock.AdvanceMs(200.0);
        engine2.Update(missClock.NowTicks);

        PracticeRunResult expiredPass = Assert.Single(missPasses);
        Assert.Equal(1, expiredPass.MissCount);
        Assert.Equal(80, engine2.TempoPercent);
    }

    [Fact]
    public void PracticeEngine_WaitMode_WithOutputScheduler_AlignsStaccatoAccompanimentWithChordSatisfaction()
    {
        SongModel song = CreateTwoHandWaitSong();
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var midiOut = new FakeMidiOutput();
        using var scheduler = new StopwatchOutputScheduler(clock, midiOut, startBackgroundThread: false);
        using var engine = new PracticeEngine(clock, queue, midiOut);
        engine.SetOutputScheduler(scheduler, ownsScheduler: false);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetHand(PracticeHand.Right);
        engine.SetAutoPlayInactiveHand(true);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);

        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.DoesNotContain(midiOut.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 48);

        // Waiting 200 ms must NOT prematurely sound chord-coincident accompaniment.
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.DoesNotContain(midiOut.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 48);

        // Satisfying RH chord 60 dispatches LH staccato note 48 immediately and closes it after MinStaccatoOutputMs.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(midiOut.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 48);

        clock.AdvanceMs(35.0);
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(midiOut.SentMessages, static m => m.Kind == "NoteOff" && m.Data1 == 48);

        // Advance to chord 2 at 500 ms -> pauses before LH 52 sounds.
        clock.AdvanceMs(480.0);
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.DoesNotContain(midiOut.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 52);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(midiOut.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 52);
    }

    [Fact]
    public void PracticeEngine_PlayAlong_PauseRewind_PreservesUnexpiredPendingNotes_AndCapsLongRest()
    {
        var bars = new BarMarker[]
        {
            new(1, 0, 1920, 0.0, 2000.0, 4, 4),
            new(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
            new(3, 3840, 1920, 4000.0, 6000.0, 4, 4),
            new(4, 5760, 1920, 6000.0, 8000.0, 4, 4),
            new(5, 7680, 1920, 8000.0, 10000.0, 4, 4),
            new(6, 9600, 1920, 10000.0, 12000.0, 4, 4)
        };
        var notes = new SongNote[]
        {
            new(0, 0, 0, 60, 100, 960, 120, 1000.0, 125.0, HandAssignment.Right),
            new(1, 0, 0, 64, 100, 1080, 120, 1125.0, 125.0, HandAssignment.Right),
            new(2, 0, 0, 67, 100, 9600, 480, 10000.0, 500.0, HandAssignment.Right)
        };
        SongModel song = CreateCustomSong(bars, notes, durationMs: 12000.0, totalTicks: 11520);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        // Pause at 1140 ms (Note 0 at 1000 ms is 140 ms old -> still inside 150 ms Ok window).
        clock.AdvanceMs(1140.0);
        engine.Update(clock.NowTicks);
        engine.Pause();

        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(1000.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

        // Resume and pause in the middle of a long 8.8 s rest (at 9000 ms): rewind must NOT jump back > 4 s.
        engine.Play();
        engine.Update(clock.NowTicks);
        clock.AdvanceMs(8000.0);
        engine.Update(clock.NowTicks);
        engine.Pause();

        Assert.True(engine.Snapshot.CurrentSongMs >= 5000.0, $"Expected pause rewind capped during long rest, got {engine.Snapshot.CurrentSongMs} ms.");
    }

    [Fact]
    public void PracticeEngine_SongSustainPedal_SchedulesBeforeNoteOn_AndReplaysOnSeek()
    {
        var bars = new BarMarker[] { new(1, 0, 1920, 0.0, 2000.0, 4, 4) };
        var notes = new SongNote[] { new(0, 0, 0, 60, 100, 0, 1440, 0.0, 1500.0, HandAssignment.Right) };
        var ccs = new SongControlChange[]
        {
            new(0, 0.0, 0, 64, 127),
            new(960, 1000.0, 0, 64, 0)
        };
        SongModel song = CreateCustomSong(bars, notes, durationMs: 2000.0, totalTicks: 1920, controlChanges: ccs);

        var clock = new FakePracticeClock();
        using var midiOut = new FakeMidiOutput();
        using var scheduler = new StopwatchOutputScheduler(clock, midiOut, startBackgroundThread: false);
        using var engine = new PracticeEngine(clock, midiOutput: midiOut);
        engine.SetOutputScheduler(scheduler, ownsScheduler: false);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);

        int ccOnIndex = midiOut.SentMessages.FindIndex(static m => m.Kind == "CC" && m.Channel == 0 && m.Data1 == 64 && m.Data2 == 127);
        int noteOnIndex = midiOut.SentMessages.FindIndex(static m => m.Kind == "NoteOn" && m.Channel == 0 && m.Data1 == 60);
        Assert.True(ccOnIndex >= 0, "Expected CC64=127 scheduled and dispatched.");
        Assert.True(noteOnIndex > ccOnIndex, "Expected CC64=127 ordered before same-tick NoteOn.");

        clock.AdvanceMs(1050.0);
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(midiOut.SentMessages, static m => m.Kind == "CC" && m.Channel == 0 && m.Data1 == 64 && m.Data2 == 0);

        // Seeking into the middle of the sustained window (500 ms) must replay CC64=127.
        midiOut.SentMessages.Clear();
        engine.SeekToMs(500.0);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(midiOut.SentMessages, static m => m.Kind == "CC" && m.Channel == 0 && m.Data1 == 64 && m.Data2 == 127);
    }

    [Fact]
    public void PracticeEngine_SeekToMs_PreservesPlayAlongReadinessStates()
    {
        SongModel song = CreateLoopTailSong();
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);

        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.WaitForFirstKey, 0);
        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        engine.SeekToMs(500.0);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);

        engine.Stop();
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 3);
        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        engine.SeekToMs(500.0);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
    }

    [Fact]
    public void PracticeEngine_SpeedTrainer_GuardsWaitMode_PreservesOver100Tempo_AndDisablesOnClearLoop()
    {
        SongModel song = CreateLoopTailSong();
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 1);
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 80.0, startTempoPercent: 80);

        engine.Play();
        engine.Update(clock.NowTicks);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        clock.AdvanceMs(2500.0);
        engine.Update(clock.NowTicks);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        clock.AdvanceMs(120.0);
        engine.Update(clock.NowTicks);

        // Wait mode must never auto-advance SpeedTrainer tempo.
        Assert.Equal(80, engine.TempoPercent);

        // PlayAlong above 100% must preserve manual >100% engine tempo rather than lowering it to 100%,
        // while SpeedTrainer itself stays clamped to its [MinTempoPercent, MaxTempoPercent] ceiling (CE-16).
        engine.Stop();
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 80.0);
        engine.SetTempoPercent(120);
        Assert.Equal(120, engine.TempoPercent);

        bool increased = engine.SpeedTrainer.EvaluatePass(100.0, gradedNoteCount: 2, out int nextTempo);
        Assert.False(increased);
        Assert.Equal(SpeedTrainer.MaxTempoPercent, nextTempo);
        Assert.Equal(120, engine.TempoPercent);

        // Clearing loop disables SpeedTrainer automatically.
        engine.ClearLoop();
        Assert.False(engine.SpeedTrainer.IsEnabled);
    }

    [Fact]
    public void MetronomeScheduler_AlignsPickupMeasures_AndSupportsOptInCompound68Grouping()
    {
        // Part A: 1-beat pickup in 4/4 followed by a full 4/4 bar.
        var pickupBars = new BarMarker[]
        {
            new(1, 0, 480, 0.0, 500.0, 4, 4),
            new(2, 480, 1920, 500.0, 2500.0, 4, 4)
        };
        var pickupNotes = new SongNote[] { new(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right) };
        SongModel pickupSong = CreateCustomSong(pickupBars, pickupNotes, durationMs: 2500.0, totalTicks: 2400);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(pickupSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(true);
        engine.SetCountInEnabled(true);

        var beats = new List<MetronomeBeatEvent>();
        engine.MetronomeBeat += beats.Add;

        engine.Play();
        for (int step = 0; step < 50; step++)
        {
            engine.Update(clock.NowTicks);
            clock.AdvanceMs(100.0);
        }

        MetronomeBeatEvent[] countIn = beats.Where(static b => b.IsCountIn).ToArray();
        Assert.Equal(3, countIn.Length);
        Assert.Equal([1, 2, 3], countIn.Select(static b => b.BeatInBar).ToArray());

        MetronomeBeatEvent pickupBeat = Assert.Single(beats, static b => !b.IsCountIn && b.BarNumber == 1);
        Assert.Equal(4, pickupBeat.BeatInBar);
        Assert.False(pickupBeat.IsDownbeat);

        MetronomeBeatEvent bar2First = beats.First(static b => !b.IsCountIn && b.BarNumber == 2);
        Assert.Equal(1, bar2First.BeatInBar);
        Assert.True(bar2First.IsDownbeat);

        // Part B: 6/8 default (6 eighth beats) vs opt-in compound grouping (2 dotted-quarter beats).
        var compoundBars = new BarMarker[] { new(1, 0, 1440, 0.0, 1500.0, 6, 8) };
        var compoundNotes = new SongNote[] { new(0, 0, 0, 60, 100, 0, 1440, 0.0, 1500.0, HandAssignment.Right) };
        SongModel compoundSong = CreateCustomSong(compoundBars, compoundNotes, durationMs: 1500.0, totalTicks: 1440, timeSigs: [new TimeSignatureChange(0, 0.0, 6, 8)]);

        var clock68 = new FakePracticeClock();
        using var engine68 = new PracticeEngine(clock68);
        engine68.LoadSong(compoundSong);
        engine68.SetMode(PracticeMode.Listen);
        engine68.SetMetronomeEnabled(true);
        engine68.SetCountInEnabled(false);

        Assert.False(engine68.UseCompoundMeterGrouping);
        var default68Beats = new List<MetronomeBeatEvent>();
        engine68.MetronomeBeat += default68Beats.Add;
        engine68.Play();
        for (int step = 0; step < 20; step++)
        {
            engine68.Update(clock68.NowTicks);
            clock68.AdvanceMs(100.0);
        }
        Assert.Equal(6, default68Beats.Count);
        Assert.All(default68Beats, static b => Assert.Equal(6, b.BeatsInBar));

        engine68.Stop();
        default68Beats.Clear();
        engine68.SetCompoundMeterGrouping(true);
        Assert.True(engine68.UseCompoundMeterGrouping);
        engine68.Play();
        for (int step = 0; step < 20; step++)
        {
            engine68.Update(clock68.NowTicks);
            clock68.AdvanceMs(100.0);
        }
        Assert.Equal(2, default68Beats.Count);
        Assert.All(default68Beats, static b => Assert.Equal(2, b.BeatsInBar));
        Assert.Equal(0.0, default68Beats[0].SongTimeMs, precision: 3);
        Assert.Equal(750.0, default68Beats[1].SongTimeMs, precision: 3);
    }

    [Fact]
    public void SongTimelineBuilder_And_MidiFileImporter_PreservePickupReset_ToleratePadding_AndClampDenominator()
    {
        // SongTimelineBuilder.BuildTimeSignatures must keep non-barline same-meter 0x58 pickup resets while deduping barline duplicates.
        TempoChange[] tempos = [new TempoChange(0, 0.0, 500_000, 120.0)];
        var rawTimeSigs = new List<RawMetaEvent>
        {
            new(0, 0, 0, 4, 4),
            new(480, 0, 1, 4, 4),    // Non-barline 1-beat pickup reset: MUST be kept.
            new(2400, 0, 2, 4, 4)    // Exact barline (480 + 1920): redundant, deduped.
        };
        TimeSignatureChange[] built = SongTimelineBuilder.BuildTimeSignatures(rawTimeSigs, 480, tempos);
        Assert.Equal(2, built.Length);
        Assert.Equal(0, built[0].Tick);
        Assert.Equal(480, built[1].Tick);

        var importer = new MidiFileImporter();

        // Trailing zero padding bytes after declared tracks must import cleanly.
        byte[] paddedMidi = [.. BuildMinimalMidiBytes(), 0, 0, 0, 0];
        using (var s = new MemoryStream(paddedMidi))
        {
            SongImportResult res = importer.Import(s, "padded");
            Assert.True(res.IsSuccess, res.ErrorMessage);
        }

        // Extreme 0x58 denominator exponent (dd = 20) must clamp safely without crashing.
        byte[] extremeDenomMidi = BuildMidiWithTimeSignature(4, 20);
        using (var s = new MemoryStream(extremeDenomMidi))
        {
            SongImportResult res = importer.Import(s, "extreme_denom");
            Assert.True(res.IsSuccess, res.ErrorMessage);
            Assert.InRange(res.Song!.TimeSignatures[0].Denominator, 1, 128);
        }

        // Unsupported Format 3 must report Format 3 (not hardcoded Format 2).
        byte[] format3Midi = BuildMinimalMidiBytes();
        format3Midi[9] = 3;
        using (var s = new MemoryStream(format3Midi))
        {
            SongImportResult res = importer.Import(s, "fmt3");
            Assert.False(res.IsSuccess);
            Assert.Contains("MIDI Format 3", res.ErrorMessage!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MusicXmlImporter_SupportsPedals_Pickup_AdditiveMeter_Repeats_CrossStaffTies_ClefHand_AndBounds()
    {
        var importer = new MusicXmlImporter();

        // 1. Pickup measure number="0", additive 3+2 meter, <sound tempo> over <metronome>, XML comment in text, <pedal> & <sound damper-pedal>, cross-staff voice-aware tie.
        const string richXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <work><work-title>V14 Feature Suite</work-title></work>
              <part-list>
                <score-part id="P1"><part-name>Piano</part-name></score-part>
              </part-list>
              <part id="P1">
                <measure number="0">
                  <attributes>
                    <divisions>2</divisions>
                    <time><beats>3+2</beats><beat-type>4</beat-type></time>
                    <staves>2</staves>
                    <clef number="1"><sign>G</sign><line>2</line></clef>
                    <clef number="2"><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <direction>
                    <direction-type>
                      <metronome><beat-unit>quarter</beat-unit><per-minute>100</per-minute></metronome>
                    </direction-type>
                    <sound tempo="140"/>
                  </direction>
                  <direction>
                    <direction-type><pedal type="start"/></direction-type>
                  </direction>
                  <note>
                    <pitch><step>C</step><octave>4</octave></pitch>
                    <duration>2<!-- inline comment --></duration>
                    <voice>1</voice>
                    <staff>1</staff>
                    <tie type="start"/>
                  </note>
                </measure>
                <measure number="1">
                  <direction>
                    <direction-type><pedal type="stop"/></direction-type>
                  </direction>
                  <direction>
                    <sound damper-pedal="yes"/>
                  </direction>
                  <note>
                    <pitch><step>C</step><octave>4</octave></pitch>
                    <duration>4</duration>
                    <voice>1</voice>
                    <staff>2</staff>
                    <tie type="stop"/>
                  </note>
                  <backup><duration>4</duration></backup>
                  <note>
                    <pitch><step>C</step><octave>4</octave></pitch>
                    <duration>2</duration>
                    <voice>2</voice>
                    <staff>2</staff>
                  </note>
                </measure>
              </part>
            </score-partwise>
            """;

        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(richXml)))
        {
            SongImportResult res = importer.ImportStream(ms, "rich.musicxml");
            Assert.True(res.IsSuccess, res.ErrorMessage);
            SongModel song = res.Song!;

            // Additive 3+2 -> Numerator 5; <sound tempo="140"> preferred over metronome 100.
            Assert.Equal(5, song.TimeSignatures[0].Numerator);
            Assert.Equal(140.0, song.TempoChanges[0].BeatsPerMinute, precision: 2);

            // Pickup measure 0 has shorter length (1 quarter = 480 ticks) than full 5/4 bar (2400 ticks).
            Assert.True(song.Bars.Count >= 2);
            Assert.Equal(480, song.Bars[0].LengthTicks);

            // Cross-staff tie in voice 1 merged into 3 quarters (1440 ticks), while voice 2 C4 remained separate!
            Assert.Equal(2, song.Notes.Count);
            Assert.Contains(song.Notes, static n => n.NoteNumber == 60 && n.DurationTicks == 1440);
            Assert.Contains(song.Notes, static n => n.NoteNumber == 60 && n.DurationTicks == 480);

            // Pedal CC64 start(127), stop(0), damper-pedal="yes"(127).
            Assert.Contains(song.ControlChanges, static cc => cc.Controller == 64 && cc.Value == 127);
            Assert.Contains(song.ControlChanges, static cc => cc.Controller == 64 && cc.Value == 0);
        }

        // 2. Repeat + 1st/2nd volta ending unrolling: [M1(C4), M2(D4), M1(C4), M3(E4)].
        const string repeatXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes><divisions>1</divisions><time><beats>1</beats><beat-type>4</beat-type></time></attributes>
                  <barline location="left"><repeat direction="forward"/></barline>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration></note>
                </measure>
                <measure number="2">
                  <barline location="left"><ending number="1" type="start"/></barline>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>1</duration></note>
                  <barline location="right"><ending number="1" type="stop"/><repeat direction="backward"/></barline>
                </measure>
                <measure number="3">
                  <barline location="left"><ending number="2" type="start"/></barline>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration></note>
                  <barline location="right"><ending number="2" type="discontinue"/></barline>
                </measure>
              </part>
            </score-partwise>
            """;

        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(repeatXml)))
        {
            SongImportResult res = importer.ImportStream(ms, "repeat.musicxml");
            Assert.True(res.IsSuccess, res.ErrorMessage);
            int[] pitches = res.Song!.Notes.Select(static n => n.NoteNumber).ToArray();
            Assert.Equal([60, 62, 60, 64], pitches);
        }

        // 3. Single-staff F-clef preserves Left hand through HandSplitter even for pitches above Middle C.
        const string bassClefXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <part-list><score-part id="P1"><part-name>Cello</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                    <clef><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>2</duration></note>
                  <note><pitch><step>G</step><octave>4</octave></pitch><duration>2</duration></note>
                </measure>
              </part>
            </score-partwise>
            """;

        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(bassClefXml)))
        {
            SongImportResult res = importer.ImportStream(ms, "bass_clef.musicxml");
            Assert.True(res.IsSuccess, res.ErrorMessage);
            SongModel song = res.Song!;
            SongTrack track = Assert.Single(song.Tracks);
            Assert.True(track.HasExplicitClefHand);
            Assert.Equal(HandAssignment.Left, track.DefaultHand);

            HandSplitResult split = HandSplitter.Split(song);
            Assert.False(split.UsesPitchSplit);
            Assert.All(split.NoteHands, static h => Assert.Equal(HandAssignment.Left, h));
        }

        // 4. .mxl container with "./" prefix and percent-encoded rootfile path imports cleanly.
        string mxlPath = Path.Combine(_scratchDir, "encoded_root.mxl");
        const string containerXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <container>
              <rootfiles>
                <rootfile full-path="./my%20score.musicxml"/>
              </rootfiles>
            </container>
            """;
        CreateZip(mxlPath,
        [
            ("META-INF/container.xml", Encoding.UTF8.GetBytes(containerXml)),
            ("my score.musicxml", Encoding.UTF8.GetBytes(BuildSimpleMusicXml("MXL Escaped")))
        ]);
        SongImportResult mxlRes = importer.ImportFile(mxlPath);
        Assert.True(mxlRes.IsSuccess, mxlRes.ErrorMessage);
        Assert.Equal("MXL Escaped", mxlRes.Song!.Title);

        // 5. Resource DoS bound: tight file/output limit rejects XML amplification cleanly without throwing.
        var tightImporter = new MusicXmlImporter(new MidiImportLimits { MaxFileSizeBytes = 2048, MaxTrackEventCount = 64 });
        var bloatedSb = new StringBuilder();
        bloatedSb.Append("<score-partwise><part-list><score-part id=\"P1\"/></part-list><part id=\"P1\"><measure number=\"1\"><attributes><divisions>1</divisions></attributes>");
        for (int i = 0; i < 400; i++)
        {
            bloatedSb.Append("<note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration></note>");
        }
        bloatedSb.Append("</measure></part></score-partwise>");
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(bloatedSb.ToString())))
        {
            SongImportResult limited = tightImporter.ImportStream(ms, "bloated.musicxml");
            Assert.False(limited.IsSuccess);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Sheet Music Quantizer & Auto-Fingering
    // -------------------------------------------------------------------------

    [Fact]
    public void SheetMusicQuantizer_FixesMidMeasureTieGhosts_QuantizesTriplets_SplitsBeats_AndAvoidsDottedHalfRests()
    {
        // 1. Mid-measure sustained note (Bar 1 beat 1 C3 sustained into Bar 2 while beat 2 G3 starts) must NOT create an orphaned untied ghost notehead in Bar 2.
        //    Meanwhile a genuine barline-reaching tie (Beat 4 C4 -> Bar 2 Beat 1) MUST preserve cross-bar tie & SongNoteIndex!
        var twoBars = new BarMarker[]
        {
            new(1, 0, 1920, 0.0, 2000.0, 4, 4),
            new(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
        };
        var tieNotes = new SongNote[]
        {
            new(0, 1, 0, 48, 90, 0, 2400, 0.0, 2500.0, HandAssignment.Left),       // Mid-measure sustain cut off by G3 at beat 2
            new(1, 1, 0, 55, 90, 480, 480, 500.0, 500.0, HandAssignment.Left),     // Beat 2 G3
            new(2, 0, 0, 60, 90, 1440, 960, 1500.0, 1000.0, HandAssignment.Right)  // Genuine Beat 4 -> Bar 2 Beat 1 cross-bar tie
        };
        SongModel tieSong = CreateCustomSong(twoBars, tieNotes, durationMs: 4000.0, totalTicks: 3840);
        QuantizedScore tieScore = SheetMusicQuantizer.Quantize(tieSong, QuantizationGrid.Sixteenth);

        Assert.DoesNotContain(tieScore.Measures[1].BassEvents, static e => e.Noteheads.Any(static h => h.SongNoteIndex == 0));

        QuantizedChordEvent bar1LastTreble = tieScore.Measures[0].TrebleEvents.Last(static e => !e.IsRest);
        QuantizedChordEvent bar2FirstTreble = tieScore.Measures[1].TrebleEvents.First(static e => !e.IsRest);
        Assert.True(bar1LastTreble.IsTiedToNext);
        Assert.True(bar2FirstTreble.IsTiedFromPrevious);
        Assert.Equal(2, Assert.Single(bar1LastTreble.Noteheads).SongNoteIndex);
        Assert.Equal(2, Assert.Single(bar2FirstTreble.Noteheads).SongNoteIndex);

        // 2. Beat-level 8th-note triplets (0, 160, 320 ticks) + binary quarters on beats 2..4 on BOTH Sixteenth and Eighth grids.
        var tripletNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 0, 160, 0.0, 166.7, HandAssignment.Right),
            new(1, 0, 0, 62, 90, 160, 160, 166.7, 166.7, HandAssignment.Right),
            new(2, 0, 0, 64, 90, 320, 160, 333.3, 166.7, HandAssignment.Right),
            new(3, 0, 0, 65, 90, 480, 480, 500.0, 500.0, HandAssignment.Right),
            new(4, 0, 0, 67, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right),
            new(5, 0, 0, 69, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Right)
        };
        SongModel tripletSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], tripletNotes, durationMs: 2000.0, totalTicks: 1920);

        foreach (QuantizationGrid grid in new[] { QuantizationGrid.Sixteenth, QuantizationGrid.Eighth })
        {
            QuantizedScore qScore = SheetMusicQuantizer.Quantize(tripletSong, grid);
            QuantizedMeasure bar = Assert.Single(qScore.Measures);
            Assert.Equal(6, bar.TrebleEvents.Count);
            Assert.All(bar.TrebleEvents, static e => Assert.False(e.IsRest));
            Assert.Equal(bar.SlotsPerMeasure, bar.TrebleEvents.Sum(static e => e.SlotLength));

            int groupId = bar.TrebleEvents[0].TupletGroupId;
            Assert.True(groupId >= 0);
            for (int t = 0; t < 3; t++)
            {
                QuantizedChordEvent evt = bar.TrebleEvents[t];
                Assert.Equal(NoteDurationKind.Eighth, evt.DurationKind);
                Assert.Equal(3, evt.TupletActual);
                Assert.Equal(2, evt.TupletNormal);
                Assert.Equal(groupId, evt.TupletGroupId);
                Assert.Single(evt.Noteheads);
            }
            for (int b = 3; b < 6; b++)
            {
                Assert.Equal(NoteDurationKind.Quarter, bar.TrebleEvents[b].DurationKind);
                Assert.Equal(0, bar.TrebleEvents[b].TupletActual);
            }
        }

        // 3. Offbeat note crossing Beat 3 mid-barline (slot 6..14 in 4/4) splits cleanly at Beat 3 (slot 8);
        //    and 3-beat rest (slot 0..12 in 4/4) splits into Half + Quarter (never dotted-half rest).
        var splitAndRestNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 720, 960, 750.0, 1000.0, HandAssignment.Right),    // Treble: beat 2.5 .. 4.5 (slots 6..14)
            new(1, 1, 0, 48, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Left)     // Bass: beats 1..3 rest (slots 0..12), note on beat 4
        };
        SongModel splitSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], splitAndRestNotes, durationMs: 2000.0, totalTicks: 1920);
        QuantizedMeasure splitBar = Assert.Single(SheetMusicQuantizer.Quantize(splitSong, QuantizationGrid.Sixteenth).Measures);

        QuantizedChordEvent[] noteParts = splitBar.TrebleEvents.Where(static e => !e.IsRest).ToArray();
        Assert.True(noteParts.Length >= 2);
        Assert.Contains(noteParts, static e => e.StartSlot == 6 && e.StartSlot + e.SlotLength == 8 && e.IsTiedToNext);
        Assert.Contains(noteParts, static e => e.StartSlot == 8 && e.IsTiedFromPrevious);

        QuantizedChordEvent[] bassRests = splitBar.BassEvents.Where(static e => e.IsRest).ToArray();
        Assert.Equal(2, bassRests.Length);
        Assert.Equal(NoteDurationKind.Half, bassRests[0].DurationKind);
        Assert.False(bassRests[0].IsDotted);
        Assert.Equal(NoteDurationKind.Quarter, bassRests[1].DurationKind);

        // 4. 32nd-note pickup before barline (startTick 1860, endTick 1920) stays in Bar 1 without colliding into Bar 2 beat 1.
        var pickup32Notes = new SongNote[]
        {
            new(0, 0, 0, 62, 90, 1860, 60, 1937.5, 62.5, HandAssignment.Right),
            new(1, 0, 0, 64, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
        };
        SongModel pickup32Song = CreateCustomSong(twoBars, pickup32Notes, durationMs: 4000.0, totalTicks: 3840);
        QuantizedScore pickup32Score = SheetMusicQuantizer.Quantize(pickup32Song, QuantizationGrid.Sixteenth);
        Assert.Contains(pickup32Score.Measures[0].TrebleEvents, static e => e.Noteheads.Any(static h => h.SongNoteIndex == 0));
        Assert.DoesNotContain(pickup32Score.Measures[1].TrebleEvents, static e => e.Noteheads.Any(static h => h.SongNoteIndex == 0));
    }

    [Fact]
    public void AutoFingering_SingleNoteAnchors_PartialRange_SmallHandFallback_HumanizedChord_Posture_And_ParallelProgress()
    {
        // 1. Single-note anchors in lookahead (G4 -> F4[anchor=2] -> E4[anchor=1]): G4 must NOT collide with finger 2!
        var anchorNotes = new SongNote[]
        {
            new(0, 0, 0, 67, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(1, 0, 0, 65, 90, 480, 480, 500.0, 500.0, HandAssignment.Right),
            new(2, 0, 0, 64, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right)
        };
        SongModel anchorSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], anchorNotes, durationMs: 2000.0, totalTicks: 1920);
        AutoFingeringResult anchorResult = PianoPlayerAutoFingerer.Generate(
            anchorSong,
            new AutoFingeringOptions
            {
                ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
                ExistingFingerings = new Dictionary<int, byte> { [1] = 2, [2] = 1 }
            });
        Assert.Equal((byte)2, anchorResult.Fingerings[1]);
        Assert.Equal((byte)1, anchorResult.Fingerings[2]);
        Assert.True(anchorResult.Fingerings[0] > 2, $"Expected G4 finger > 2 to avoid repeating anchored F4=2, got {anchorResult.Fingerings[0]}.");

        // 2. Partial bar-range optimization preserves entry/exit barline continuity.
        var rangeBars = new BarMarker[]
        {
            new(1, 0, 1920, 0.0, 2000.0, 4, 4),
            new(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
            new(3, 3840, 1920, 4000.0, 6000.0, 4, 4)
        };
        var rangeNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Right), // Bar 1 beat 4: C4 = 1
            new(1, 0, 0, 62, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right), // Bar 2 beat 1: D4 -> 2
            new(2, 0, 0, 64, 90, 2400, 480, 2500.0, 500.0, HandAssignment.Right), // Bar 2 beat 2: E4 -> 3
            new(3, 0, 0, 65, 90, 3360, 480, 3500.0, 500.0, HandAssignment.Right), // Bar 2 beat 4: F4 -> 4
            new(4, 0, 0, 67, 90, 3840, 480, 4000.0, 500.0, HandAssignment.Right)  // Bar 3 beat 1: G4 = 5
        };
        SongModel rangeSong = CreateCustomSong(rangeBars, rangeNotes, durationMs: 6000.0, totalTicks: 5760);
        AutoFingeringResult rangeResult = PianoPlayerAutoFingerer.Generate(
            rangeSong,
            new AutoFingeringOptions
            {
                StartBar = 2,
                EndBar = 2,
                ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors,
                ExistingFingerings = new Dictionary<int, byte> { [0] = 1, [4] = 5 }
            });
        Assert.Equal((byte)1, rangeResult.Fingerings[0]);
        Assert.Equal((byte)2, rangeResult.Fingerings[1]);
        Assert.Equal((byte)3, rangeResult.Fingerings[2]);
        Assert.Equal((byte)4, rangeResult.Fingerings[3]);
        Assert.Equal((byte)5, rangeResult.Fingerings[4]);

        // 3. Small-hand (XXS) octave chord fallback maps outer fingers 1..5 cleanly with zero duplicates.
        var octaveChordNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(1, 0, 0, 67, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(2, 0, 0, 72, 90, 0, 480, 0.0, 500.0, HandAssignment.Right)
        };
        SongModel octaveSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], octaveChordNotes, durationMs: 2000.0, totalTicks: 1920);
        AutoFingeringResult smallHandRes = PianoPlayerAutoFingerer.Generate(octaveSong, new AutoFingeringOptions { HandSize = HandSize.XXS });
        Assert.Equal((byte)1, smallHandRes.Fingerings[0]);
        Assert.Equal((byte)5, smallHandRes.Fingerings[2]);
        Assert.Equal(3, smallHandRes.Fingerings.Values.Distinct().Count());
        Assert.True(smallHandRes.Fingerings[0] < smallHandRes.Fingerings[1] && smallHandRes.Fingerings[1] < smallHandRes.Fingerings[2]);

        // 4. Humanized MIDI chord (6 ms stagger) groups into one chord with strictly ascending distinct fingers.
        var humanizedNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(1, 0, 0, 64, 90, 6, 480, 6.25, 500.0, HandAssignment.Right),
            new(2, 0, 0, 67, 90, 12, 480, 12.5, 500.0, HandAssignment.Right)
        };
        SongModel humanizedSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], humanizedNotes, durationMs: 2000.0, totalTicks: 1920);
        AutoFingeringResult humanizedRes = PianoPlayerAutoFingerer.Generate(humanizedSong);
        Assert.True(humanizedRes.Fingerings[0] < humanizedRes.Fingerings[1] && humanizedRes.Fingerings[1] < humanizedRes.Fingerings[2]);

        // 5. PreservePostureMemory on wide jumps produces valid 1..5 assignments without collapse.
        var leapNotes = new SongNote[]
        {
            new(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(1, 0, 0, 84, 90, 480, 480, 500.0, 500.0, HandAssignment.Right),
            new(2, 0, 0, 48, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right),
            new(3, 0, 0, 72, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Right)
        };
        SongModel leapSong = CreateCustomSong([new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)], leapNotes, durationMs: 2000.0, totalTicks: 1920);
        AutoFingeringResult postureRes = PianoPlayerAutoFingerer.Generate(leapSong, new AutoFingeringOptions { PreservePostureMemory = true });
        Assert.Equal(4, postureRes.Fingerings.Count);
        Assert.All(postureRes.Fingerings.Values, static f => Assert.InRange(f, (byte)1, (byte)5));

        // 6. Parallel 2-hand generation with IProgress reports monotonic progress across both hands cleanly.
        const int notesPerHand = 200;
        var parallelNotes = new List<SongNote>(notesPerHand * 2);
        var parallelBars = new List<BarMarker>();
        for (int b = 0; b < 50; b++)
        {
            parallelBars.Add(new BarMarker(b + 1, b * 1920L, 1920L, b * 2000.0, (b + 1) * 2000.0, 4, 4));
        }
        int idx = 0;
        for (int i = 0; i < notesPerHand; i++)
        {
            long tick = i * 480L;
            double ms = i * 500.0;
            parallelNotes.Add(new SongNote(idx++, 0, 0, 60 + (i % 8), 90, tick, 480, ms, 500.0, HandAssignment.Right));
            parallelNotes.Add(new SongNote(idx++, 1, 0, 48 - (i % 8), 90, tick, 480, ms, 500.0, HandAssignment.Left));
        }
        SongModel parallelSong = CreateCustomSong(parallelBars, parallelNotes, durationMs: 100000.0, totalTicks: 96000);

        var reported = new List<AutoFingeringProgress>();
        var progressSync = new Lock();
        var syncProgress = new SyncProgress<AutoFingeringProgress>(p =>
        {
            lock (progressSync)
            {
                reported.Add(p);
            }
        });

        AutoFingeringResult parallelRes = PianoPlayerAutoFingerer.Generate(parallelSong, progress: syncProgress);
        Assert.Equal(notesPerHand * 2, parallelRes.Fingerings.Count);
        Assert.NotEmpty(reported);
        Assert.Equal(notesPerHand * 2, reported[^1].ProcessedNotes);
        Assert.Equal(notesPerHand * 2, reported[^1].TotalNotes);
        for (int i = 1; i < reported.Count; i++)
        {
            Assert.True(reported[i].ProcessedNotes >= reported[i - 1].ProcessedNotes);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static PracticeRunResult CreateSampleRun(string id, string songId, string title, DateTime completedUtc)
        => new(
            id, songId, title, completedUtc, PracticeMode.PlayAlong, PracticeHand.Both,
            false, null, null, 100, 95.0, 10, 9, 1, 0, 0, 0, 10, new Dictionary<int, int>());

    private static SongModel CreateLoopTailSong()
    {
        var bars = new BarMarker[] { new(1, 0, 1920, 0.0, 2000.0, 4, 4) };
        var notes = new SongNote[]
        {
            new(0, 0, 0, 60, 100, 0, 240, 0.0, 250.0, HandAssignment.Right),
            new(1, 0, 0, 64, 100, 1872, 48, 1950.0, 50.0, HandAssignment.Right)
        };
        return CreateCustomSong(bars, notes, durationMs: 2000.0, totalTicks: 1920);
    }

    private static SongModel CreateTwoHandWaitSong()
    {
        var bars = new BarMarker[] { new(1, 0, 1920, 0.0, 2000.0, 4, 4) };
        var notes = new SongNote[]
        {
            new(0, 0, 0, 60, 100, 0, 96, 0.0, 100.0, HandAssignment.Right),
            new(1, 1, 0, 48, 90, 0, 28, 0.0, 30.0, HandAssignment.Left),
            new(2, 0, 0, 64, 100, 480, 96, 500.0, 100.0, HandAssignment.Right),
            new(3, 1, 0, 52, 90, 480, 28, 500.0, 30.0, HandAssignment.Left)
        };
        return CreateCustomSong(bars, notes, durationMs: 2000.0, totalTicks: 1920);
    }

    private static SongModel CreateCustomSong(
        IReadOnlyList<BarMarker> bars,
        IReadOnlyList<SongNote> notes,
        double durationMs,
        long totalTicks,
        IReadOnlyList<TimeSignatureChange>? timeSigs = null,
        IReadOnlyList<SongControlChange>? controlChanges = null)
    {
        SongTrack[] tracks = notes
            .GroupBy(static n => n.TrackIndex)
            .OrderBy(static g => g.Key)
            .Select(static g => new SongTrack(
                g.Key,
                g.First().DefaultHand == HandAssignment.Left ? "Left Hand" : "Right Hand",
                g.Count(),
                0,
                g.Average(static n => n.NoteNumber),
                g.Min(static n => n.NoteNumber),
                g.Max(static n => n.NoteNumber),
                g.First().DefaultHand))
            .ToArray();

        return new SongModel(
            Id: "v14-synthetic",
            Title: "V14 Synthetic",
            FilePath: "v14-synthetic.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: durationMs,
            TotalTicks: totalTicks,
            ExcludedDrumNoteCount: 0,
            Tracks: tracks,
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: timeSigs ?? [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars)
        {
            ControlChanges = controlChanges ?? []
        };
    }

    private static byte[] BuildMinimalMidiBytes()
        =>
        [
            0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06,
            0x00, 0x00, 0x00, 0x01, 0x01, 0xE0,
            0x4D, 0x54, 0x72, 0x6B, 0x00, 0x00, 0x00, 0x0D,
            0x00, 0x90, 0x3C, 0x64,
            0x83, 0x60, 0x80, 0x3C, 0x00,
            0x00, 0xFF, 0x2F, 0x00
        ];

    private static byte[] BuildMidiWithTimeSignature(byte numerator, byte denomExponent)
        =>
        [
            0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06,
            0x00, 0x00, 0x00, 0x01, 0x01, 0xE0,
            0x4D, 0x54, 0x72, 0x6B, 0x00, 0x00, 0x00, 0x15,
            0x00, 0xFF, 0x58, 0x04, numerator, denomExponent, 0x18, 0x08,
            0x00, 0x90, 0x3C, 0x64,
            0x83, 0x60, 0x80, 0x3C, 0x00,
            0x00, 0xFF, 0x2F, 0x00
        ];

    private static string BuildSimpleMusicXml(string title)
        => $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <work><work-title>{title}</work-title></work>
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes><divisions>1</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration></note>
                </measure>
              </part>
            </score-partwise>
            """;

    private static void CreateZip(string zipPath, IReadOnlyList<(string EntryName, byte[] Content)> entries)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        for (int i = 0; i < entries.Count; i++)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entries[i].EntryName);
            using Stream s = entry.Open();
            s.Write(entries[i].Content);
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
