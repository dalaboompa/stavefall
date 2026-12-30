using System.Diagnostics;
using Stavefall.App.Diagnostics;
using Stavefall.App.Platform;
using Stavefall.Core.Diagnostics;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class DiagnosticsRegressionTests : IDisposable
{
    private readonly string _scratchDir;

    public DiagnosticsRegressionTests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_diag_bugs",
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
    public void BUG09_CrashReporter_InterleavedExceptions_DeduplicatesPreviouslyReportedException()
    {
        string logDir = Path.Combine(_scratchDir, "bug09_interleaved");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 1, 0, 0, TimeSpan.Zero));
        var reporter = new CrashReporter(logDir, sink: null, timeProvider: time);

        var exA = new InvalidOperationException("Exception A");
        var exB = new ArgumentException("Exception B");

        string? pathA1 = reporter.Report("Dispatcher.UIThread.UnhandledException", exA, isTerminating: false);
        time.Advance(TimeSpan.FromMilliseconds(50));
        string? pathB = reporter.Report("TaskScheduler.UnobservedTaskException", exB, isTerminating: false);
        time.Advance(TimeSpan.FromMilliseconds(50));
        string? pathA2 = reporter.Report("AppDomain.CurrentDomain.UnhandledException", exA, isTerminating: true);

        Assert.NotNull(pathA1);
        Assert.NotNull(pathB);
        Assert.Null(pathA2);
        Assert.Equal(2, Directory.GetFiles(logDir, "crash-*.log").Length);
    }

    [Fact]
    public void BUG09_CrashReporter_WhenPersistenceFlushHangs_DoesNotBlockCallerBeyondBoundedBudget()
    {
        string logDir = Path.Combine(_scratchDir, "bug09_wedged_flush");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 2, 0, 0, TimeSpan.Zero));
        var reporter = new CrashReporter(logDir, sink: null, timeProvider: time);

        using var blocker = new ManualResetEventSlim(false);
        reporter.SetPersistenceFlushCallback(() => blocker.Wait(TimeSpan.FromSeconds(10)));

        string? crashPath;
        var sw = Stopwatch.StartNew();
        try
        {
            crashPath = reporter.Report("AppDomain.CurrentDomain.UnhandledException", new InvalidOperationException("Wedged"), isTerminating: true);
        }
        finally
        {
            sw.Stop();
            blocker.Set();
        }

        Assert.NotNull(crashPath);
        Assert.True(File.Exists(crashPath));
        Assert.True(
            sw.ElapsedMilliseconds < 1500,
            $"CrashReporter.Report blocked for {sw.ElapsedMilliseconds} ms (expected < 1500 ms bounded flush).");
    }

    [Fact]
    public void BUG10_RollingFileLogSink_HighVolumeInfoWrites_NonBlockingWarnError_AndBoundedFlushDurability()
    {
        string logDir = Path.Combine(_scratchDir, "bug10_logging");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 3, 0, 0, TimeSpan.Zero));

        using var sink = new RollingFileLogSink(logDir, maxFileBytes: 1024 * 1024, maxRetainedFiles: 3, timeProvider: time);

        sink.Write("INFO", "Perf", "BufferedInfoProbe");

        var sw = Stopwatch.StartNew();
        sink.Write("WARN", "Perf", "NonBlockingWarnMarker");
        sink.Write("ERROR", "Perf", "NonBlockingErrorMarker");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 250, $"Write() must remain non-blocking on WARN/ERROR (took {sw.ElapsedMilliseconds} ms).");

        Assert.True(sink.Flush(TimeSpan.FromSeconds(2)));
        Assert.NotNull(sink.CurrentFilePath);
        string afterFlush = ReadSharedLog(sink.CurrentFilePath!);
        Assert.Contains("BufferedInfoProbe", afterFlush);
        Assert.Contains("NonBlockingWarnMarker", afterFlush);
        Assert.Contains("NonBlockingErrorMarker", afterFlush);

        for (int i = 0; i < 500; i++)
        {
            sink.Write("INFO", "Perf", $"InfoEntry-{i:D4}");
        }

        Assert.True(sink.Flush(TimeSpan.FromSeconds(2)));

        Assert.Equal(0, sink.DroppedEntries);
        string finalText = ReadSharedLog(sink.CurrentFilePath!);
        Assert.Contains("InfoEntry-0000", finalText);
        Assert.Contains("InfoEntry-0499", finalText);
    }

    [Fact]
    public async Task RollingFileLogSink_AsyncChannelWrites_NonBlockingInfo_AndBoundedFlushAsync()
    {
        string logDir = Path.Combine(_scratchDir, "channel_async");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        using var sink = new RollingFileLogSink(logDir, timeProvider: time);

        sink.Write("INFO", "Async", "BufferedAsyncInfo");
        Assert.True(sink.Flush(TimeSpan.FromMilliseconds(1500)));
        Assert.Contains("BufferedAsyncInfo", ReadSharedLog(sink.CurrentFilePath!));

        sink.Write("INFO", "Async", "SecondAsyncInfo");
        await sink.FlushAsync();
        Assert.Contains("SecondAsyncInfo", ReadSharedLog(sink.CurrentFilePath!));
    }

    [Fact]
    public void CrashReporter_ConcurrentTerminatingCrash_PerformsBoundedSinkFlushSafely()
    {
        string logDir = Path.Combine(_scratchDir, "crash_flush");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 13, 0, 0, TimeSpan.Zero));
        using var sink = new RollingFileLogSink(logDir, timeProvider: time);
        sink.Write("INFO", "App", "PreCrashBreadcrumb");

        var reporter = new CrashReporter(logDir, sink, time);
        var sharedEx = new InvalidOperationException("Fatal concurrent crash");

        Parallel.For(0, 4, i =>
        {
            reporter.Report($"Thread-{i}", i == 0 ? sharedEx : new InvalidOperationException($"Secondary-{i}"), isTerminating: true);
        });

        string logText = ReadSharedLog(sink.CurrentFilePath!);
        Assert.Contains("PreCrashBreadcrumb", logText);
        Assert.Single(Directory.GetFiles(logDir, "crash-*.log"), p => ReadSharedLog(p).Contains("Fatal concurrent crash"));
    }

    [Fact]
    public void PackagedStoragePaths_ResolveOpenLogFolderPath_PrefersLocalCacheLocalWhenPackaged()
    {
        string localAppData = Path.Combine(_scratchDir, "LocalAppData");
        string packagedLogs = Path.Combine(localAppData, "Packages", "Stavefall.Pkg_abc123", "LocalCache", "Local", "Stavefall", "logs");
        Directory.CreateDirectory(packagedLogs);
        string fallback = Path.Combine(_scratchDir, "FallbackLogs");

        string? resolvedPackaged = PackagedStoragePaths.ResolveOpenLogFolderPath(
            fallback,
            packageFamilyNameProvider: () => "Stavefall.Pkg_abc123",
            localAppDataOverride: localAppData);
        Assert.Equal(packagedLogs, resolvedPackaged);

        string? resolvedUnpackaged = PackagedStoragePaths.ResolveOpenLogFolderPath(
            fallback,
            packageFamilyNameProvider: () => null,
            localAppDataOverride: localAppData);
        Assert.Equal(fallback, resolvedUnpackaged);

        string? resolvedMissing = PackagedStoragePaths.ResolveOpenLogFolderPath(
            fallback,
            packageFamilyNameProvider: () => "Other.Pkg_xyz",
            localAppDataOverride: localAppData);
        Assert.Equal(fallback, resolvedMissing);
    }

    private static string ReadSharedLog(string path)
    {
        using var readerStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(readerStream);
        return reader.ReadToEnd();
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
