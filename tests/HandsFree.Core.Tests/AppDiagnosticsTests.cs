using System.Diagnostics;
using Avalonia.Headless.XUnit;
using HandsFree.App.Audio;
using HandsFree.App.Diagnostics;
using HandsFree.App.ViewModels;
using HandsFree.Core.Diagnostics;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using HandsFree.Midi.Devices;
using Xunit;

namespace HandsFree.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class AppDiagnosticsTests : IDisposable
{
    private readonly string _scratchDir;

    public AppDiagnosticsTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_diagnostics",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        AppDiagnostics.Shutdown(0);
        AppLog.SetSink(null);

        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void RollingFileLogSink_ResolveDefaultLogDirectory_RespectsHandsFreeDataDir()
    {
        string? original = Environment.GetEnvironmentVariable(StoragePathResolver.DataDirEnvVar);
        string resolved;
        try
        {
            Environment.SetEnvironmentVariable(StoragePathResolver.DataDirEnvVar, _scratchDir);
            resolved = RollingFileLogSink.ResolveDefaultLogDirectory();
        }
        finally
        {
            Environment.SetEnvironmentVariable(StoragePathResolver.DataDirEnvVar, original);
        }

        Assert.Equal(Path.Combine(Path.GetFullPath(_scratchDir), "logs"), resolved);
    }

    [Fact]
    public void RollingFileLogSink_WritesStructuredEntries_RotatesBySize_AndPrunesOldestDeterministically()
    {
        string logDir = Path.Combine(_scratchDir, "logs_rotation");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
        string payload = new string('X', 120);

        using (var sink = new RollingFileLogSink(logDir, maxFileBytes: 1024, maxRetainedFiles: 3, timeProvider: time))
        {
            // Write enough entries to trigger 12+ rollovers within the same timestamp tick (testing numeric sequence order past .9 -> .10).
            for (int i = 0; i < 85; i++)
            {
                sink.Write("INFO", "RotationTest", $"Entry-{i:D3}-{payload}");
            }

            sink.Flush();
            Assert.Equal(0, sink.DroppedEntries);
        }

        FileInfo[] files = new DirectoryInfo(logDir).GetFiles("handsfree-*.log");
        Assert.Equal(3, files.Length);

        var sequences = new List<int>();
        foreach (FileInfo file in files)
        {
            Assert.True(RollingFileLogSink.TryParseLogFileKey(file.Name, out DateOnly parsedDate, out int seq));
            Assert.Equal(new DateOnly(2026, 11, 29), parsedDate);
            Assert.InRange(file.Length, 1, 1024);
            sequences.Add(seq);
        }

        sequences.Sort();
        Assert.True(sequences[^1] >= 10, $"Expected numeric rollover sequence >= 10, observed {sequences[^1]}.");
        Assert.Equal(sequences[^1] - 2, sequences[0]);
        Assert.Equal(sequences[^1] - 1, sequences[1]);

        FileInfo latestFile = files.Single(f =>
            RollingFileLogSink.TryParseLogFileKey(f.Name, out _, out int seq) && seq == sequences[^1]);
        string latestContent = File.ReadAllText(latestFile.FullName);
        Assert.Contains("Entry-084-", latestContent);
        Assert.Contains("[INFO ]", latestContent);
        Assert.Contains("[RotationTest]", latestContent);
    }

    [Fact]
    public void RollingFileLogSink_RollsOverAcrossDates_AndPrunesOldDays()
    {
        string logDir = Path.Combine(_scratchDir, "logs_dates");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero));

        using (var sink = new RollingFileLogSink(logDir, maxFileBytes: 64 * 1024, maxRetainedFiles: 2, timeProvider: time))
        {
            for (int day = 0; day < 5; day++)
            {
                sink.Write("INFO", "DateRoll", $"Day {day}");
                time.Advance(TimeSpan.FromDays(1));
            }
        }

        string[] names = Directory.GetFiles(logDir, "handsfree-*.log")
            .Select(Path.GetFileName)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray()!;

        Assert.Equal(new[] { "handsfree-20261123.log", "handsfree-20261124.log" }, names);
    }

    [Fact]
    public void RollingFileLogSink_UnusableDirectory_IsFailSafeAndTracksDroppedEntries()
    {
        string blockingFile = Path.Combine(_scratchDir, "not_a_directory");
        File.WriteAllText(blockingFile, "occupied");

        using var sink = new RollingFileLogSink(blockingFile);
        sink.Write("ERROR", "FailSafe", "Should not throw");
        sink.Write("ERROR", "FailSafe", "Still backed off");
        sink.Flush();

        Assert.Equal(2, sink.DroppedEntries);
    }

    [Fact]
    public async Task RollingFileLogSink_ConcurrentWrites_NeverThrowOrLoseEntries()
    {
        string logDir = Path.Combine(_scratchDir, "logs_concurrent");
        const int workerCount = 6;
        const int entriesPerWorker = 50;

        using (var sink = new RollingFileLogSink(logDir, maxFileBytes: 1024 * 1024, maxRetainedFiles: 5))
        {
            Task[] tasks = Enumerable.Range(0, workerCount)
                .Select(worker => Task.Run(() =>
                {
                    for (int i = 0; i < entriesPerWorker; i++)
                    {
                        sink.Write("INFO", "Concurrency", $"W{worker}-E{i:D3}");
                    }
                }))
                .ToArray();

            await Task.WhenAll(tasks);
            sink.Flush();
            Assert.Equal(0, sink.DroppedEntries);
        }

        string[] logFiles = Directory.GetFiles(logDir, "handsfree-*.log");
        Assert.Single(logFiles);

        string content = File.ReadAllText(logFiles[0]);
        for (int worker = 0; worker < workerCount; worker++)
        {
            Assert.Contains($"W{worker}-E000", content);
            Assert.Contains($"W{worker}-E{entriesPerWorker - 1:D3}", content);
        }
    }

    [Fact]
    public void AppLogTraceListener_ForwardsBufferedWritesLinesAndAssertionsToSink()
    {
        var captured = new CapturingLogSink();
        using var listener = new AppLogTraceListener(captured);

        Assert.True(listener.IsThreadSafe);

        listener.Write("Avalonia ");
        listener.WriteLine("warning line");
        listener.Write("pending flushed line");
        listener.Flush();
        listener.Fail("Invariant", "Broken");

        Assert.Equal(3, captured.Entries.Count);
        Assert.Equal(("TRACE", "Trace", "Avalonia warning line"), captured.Entries[0]);
        Assert.Equal(("TRACE", "Trace", "pending flushed line"), captured.Entries[1]);
        Assert.Equal(("ERROR", "Trace", "Assertion failed: Invariant Broken"), captured.Entries[2]);
    }

    [Fact]
    public void CrashReporter_WritesStructuredReport_DeduplicatesSameException_AndFlushesPersistence()
    {
        string logDir = Path.Combine(_scratchDir, "logs_crash");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 30, 45, 123, TimeSpan.Zero));
        using var sink = new RollingFileLogSink(logDir, timeProvider: time);
        AppLog.SetSink(sink);

        var reporter = new CrashReporter(logDir, sink, time);
        int flushCount = 0;
        reporter.SetPersistenceFlushCallback(() => Interlocked.Increment(ref flushCount));

        Exception thrown = CreateThrownNestedException();

        string? crashPath = reporter.Report("Dispatcher.UIThread.UnhandledException", thrown, isTerminating: true);
        Assert.NotNull(crashPath);
        Assert.True(File.Exists(crashPath));
        Assert.Equal(1, Volatile.Read(ref flushCount));

        // Same exception surfacing later via AppDomain.UnhandledException must not duplicate the crash file.
        string? duplicatePath = reporter.Report("AppDomain.CurrentDomain.UnhandledException", thrown, isTerminating: true);
        Assert.Null(duplicatePath);
        Assert.Single(Directory.GetFiles(logDir, "crash-*.log"));

        string reportText = File.ReadAllText(crashPath!);
        Assert.Contains("HandsFree crash report", reportText);
        Assert.Contains("2026-11-29T15:30:45.1230000Z", reportText);
        Assert.Contains("Source: Dispatcher.UIThread.UnhandledException", reportText);
        Assert.Contains("Is terminating: true", reportText);
        Assert.Contains("App version:", reportText);
        Assert.Contains("Runtime identifier:", reportText);
        Assert.Contains("System.AggregateException", reportText);
        Assert.Contains("System.InvalidOperationException", reportText);
        Assert.Contains("Inner fault details", reportText);
        Assert.Contains(nameof(CreateThrownNestedException), reportText);
    }

    [Fact]
    public void CrashReporter_PrunesCrashReportsBeyondRetentionLimit()
    {
        string logDir = Path.Combine(_scratchDir, "logs_crash_prune");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 16, 0, 0, TimeSpan.Zero));
        var reporter = new CrashReporter(logDir, sink: null, timeProvider: time);

        int totalToWrite = CrashReporter.MaxRetainedCrashFiles + 4;
        for (int i = 0; i < totalToWrite; i++)
        {
            string? path = reporter.Report("UnitTest", new InvalidOperationException($"Fault {i}"), isTerminating: false);
            Assert.NotNull(path);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        string[] crashFiles = Directory.GetFiles(logDir, "crash-*.log");
        Assert.Equal(CrashReporter.MaxRetainedCrashFiles, crashFiles.Length);
    }

    [Fact]
    public void AppDiagnostics_InitializeAndShutdown_PersistsAppLogAndTraceListenerMessages()
    {
        string logDir = Path.Combine(_scratchDir, "logs_full_init");
        string traceToken = $"TraceMarker-{Guid.NewGuid():N}";
        string appLogToken = $"AppLogMarker-{Guid.NewGuid():N}";

        AppDiagnostics.Initialize(logDir);
        try
        {
            Assert.NotNull(AppDiagnostics.Sink);
            Assert.NotNull(AppDiagnostics.CrashReporter);

            AppLog.Info("DiagnosticsTest", appLogToken);
            Trace.WriteLine(traceToken);
            Trace.Flush();
            AppDiagnostics.Flush();
        }
        finally
        {
            AppDiagnostics.Shutdown(0);
        }

        Assert.Null(AppDiagnostics.Sink);

        string[] logFiles = Directory.GetFiles(logDir, "handsfree-*.log");
        Assert.Single(logFiles);

        string content = File.ReadAllText(logFiles[0]);
        Assert.Contains("starting (PID", content);
        Assert.Contains(appLogToken, content);
        Assert.Contains(traceToken, content);
        Assert.Contains("HandsFree exiting with code 0.", content);
    }

    [AvaloniaFact]
    public void MainViewModel_Dispose_FlushesPendingSettingsAndRunHistoryToDisk()
    {
        string settingsDir = Path.Combine(_scratchDir, "Settings");
        string libraryDir = Path.Combine(_scratchDir, "Library");
        string historyDir = Path.Combine(_scratchDir, "History");
        Directory.CreateDirectory(settingsDir);
        Directory.CreateDirectory(libraryDir);
        Directory.CreateDirectory(historyDir);

        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libraryDir);
        var runHistoryStore = new RunHistoryStore(historyDir, libraryService);
        var deviceManager = new MidiDeviceManager(
            new FakeMidiInput(),
            new FakeMidiOutput(),
            settingsStore,
            enableBackgroundPolling: false);

        try
        {
            using (var vm = new MainViewModel(
                libraryService,
                settingsStore,
                runHistoryStore,
                deviceManager,
                engine: null,
                clock: clock,
                keyboardMapper: null,
                clickPlayer: NullMetronomeClickPlayer.Instance))
            {
                vm.ApplyAndPersistSettings(static s => s with { Theme = "Dark", PerfectMs = 35 });

                var run = new PracticeRunResult(
                    Id: "run-dispose-flush-1",
                    SongId: "song-dispose-flush",
                    SongTitle: "Flush Verification Piece",
                    CompletedUtc: new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc),
                    Mode: PracticeMode.PlayAlong,
                    Hand: PracticeHand.Both,
                    IsLoop: false,
                    LoopStartBar: null,
                    LoopEndBar: null,
                    TempoPercent: 100,
                    AccuracyPercent: 96.5,
                    TotalExpectedNotes: 20,
                    PerfectCount: 18,
                    GoodCount: 1,
                    OkCount: 1,
                    MissCount: 0,
                    WrongNoteCount: 0,
                    MaxCombo: 20,
                    BarMistakeCounts: new Dictionary<int, int>());

                runHistoryStore.EnqueueRecordRun(run);
            }
        }
        finally
        {
            deviceManager.Dispose();
        }

        // Re-read from fresh store instances to verify MainViewModel.Dispose flushed synchronously to disk.
        AppSettings persistedSettings = new SettingsStore(settingsDir).Load();
        Assert.Equal("Dark", persistedSettings.Theme);
        Assert.Equal(35, persistedSettings.PerfectMs);

        IReadOnlyList<PracticeRunResult> persistedRuns = new RunHistoryStore(historyDir).GetAll();
        Assert.Single(persistedRuns);
        Assert.Equal("run-dispose-flush-1", persistedRuns[0].Id);
        Assert.Equal(96.5, persistedRuns[0].AccuracyPercent, precision: 2);
    }

    private static Exception CreateThrownNestedException()
    {
        try
        {
            try
            {
                throw new InvalidOperationException("Inner fault details");
            }
            catch (InvalidOperationException inner)
            {
                throw new AggregateException("Outer aggregate failure", inner);
            }
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset initialUtc)
        {
            _utcNow = initialUtc;
        }

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class CapturingLogSink : ILogSink
    {
        public List<(string Level, string Category, string Message)> Entries { get; } = [];

        public void Write(string level, string category, string message, Exception? exception = null)
        {
            Entries.Add((level, category, message));
        }
    }
}
