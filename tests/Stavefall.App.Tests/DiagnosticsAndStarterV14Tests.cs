using System.Diagnostics;
using Stavefall.App;
using Stavefall.App.Diagnostics;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class DiagnosticsAndStarterV14Tests : IDisposable
{
    private readonly string _scratchDir;

    public DiagnosticsAndStarterV14Tests()
    {
        _scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_diag_starter_v14",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        AppDiagnostics.Shutdown(0);
        AppLog.SetSink(null);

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

    [Fact]
    public void AppLog_RedactSensitivePaths_RedactsUserProfileAndLocalAppDataCaseInsensitively()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string input = $"Opened {localAppData.ToUpperInvariant()}\\Stavefall\\settings.json";
            string redacted = AppLog.RedactSensitivePaths(input);
            Assert.Contains("%LOCALAPPDATA%\\Stavefall\\settings.json", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain(localAppData, redacted, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string input = $"Imported {userProfile}\\Documents\\my_piece.mid";
            string redacted = AppLog.RedactSensitivePaths(input);
            Assert.Contains("%USERPROFILE%\\Documents\\my_piece.mid", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain(userProfile, redacted, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal("plain message", AppLog.RedactSensitivePaths("plain message"));
        Assert.Equal(string.Empty, AppLog.RedactSensitivePaths(null));
    }

    [Fact]
    public async Task RollingFileLogSink_NonBlockingWrite_OutOfBandFlushUnderSaturation_IdleAutoFlush_AndPathRedaction()
    {
        string logDir = Path.Combine(_scratchDir, "sink_v14");
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        using var sink = new RollingFileLogSink(logDir, timeProvider: time);

        // Saturate bounded 4096-item channel and ensure Write stays non-blocking and out-of-band Flush never drops.
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < RollingFileLogSink.DefaultQueueCapacity + 500; i++)
        {
            sink.Write("INFO", "Flood", $"FloodLine-{i}");
        }
        sink.Write("ERROR", "Security", $"Failed loading {userProfile}\\Secret\\song.mid");
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Saturated Write burst blocked for {sw.ElapsedMilliseconds} ms.");

        Assert.True(sink.Flush(TimeSpan.FromSeconds(5)));
        Assert.NotNull(sink.CurrentFilePath);

        // Write a post-drain INFO entry with sensitive path and verify idle-drain auto-flushes without explicit Flush().
        sink.Write("INFO", "IdleFlush", $"AutoFlushMarker {userProfile}\\Documents\\score.mid");

        bool foundAutoFlush = false;
        string logText = string.Empty;
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 3000)
        {
            logText = ReadShared(sink.CurrentFilePath!);
            if (logText.Contains("AutoFlushMarker", StringComparison.Ordinal))
            {
                foundAutoFlush = true;
                break;
            }
            await Task.Delay(25);
        }

        Assert.True(foundAutoFlush, "Expected idle-drain auto-flush to make buffered INFO line readable without explicit Flush().");
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Contains("%USERPROFILE%\\Documents\\score.mid", logText, StringComparison.Ordinal);
            Assert.DoesNotContain(userProfile, logText, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CrashReporter_HandlesNullException_FlushesPersistenceBeforeLogging_AndOffloadsUnobservedTasks()
    {
        string logDir = Path.Combine(_scratchDir, "crash_v14");
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 29, 13, 0, 0, TimeSpan.Zero));
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var sequence = new List<string>();
        var sequenceSync = new Lock();
        var recordingSink = new RecordingLogSink(() =>
        {
            lock (sequenceSync)
            {
                sequence.Add("log");
            }
        });
        AppLog.SetSink(recordingSink);

        var reporter = new CrashReporter(logDir, sink: recordingSink, timeProvider: time);
        reporter.SetPersistenceFlushCallback(() =>
        {
            lock (sequenceSync)
            {
                sequence.Add("persistence");
            }
        });

        // Terminating crash with null Exception and additionalMessage: persistence flush MUST occur before log write.
        string? reportPath = reporter.Report(
            "WinUI.UnhandledException",
            exception: null,
            isTerminating: true,
            additionalMessage: $"Native crash near {userProfile}\\Music\\etude.mid");

        Assert.NotNull(reportPath);
        Assert.True(File.Exists(reportPath));
        string reportText = ReadShared(reportPath!);
        Assert.Contains("Native crash near", reportText, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            Assert.Contains("%USERPROFILE%\\Music\\etude.mid", reportText, StringComparison.Ordinal);
            Assert.DoesNotContain(userProfile, reportText, StringComparison.OrdinalIgnoreCase);
        }

        int persistenceIdx = sequence.IndexOf("persistence");
        int logIdx = sequence.IndexOf("log");
        Assert.True(persistenceIdx >= 0 && logIdx > persistenceIdx, "Expected user persistence flush to execute BEFORE crash logging.");

        // UnobservedTaskException offloads off caller thread and writes unobserved-*.log (never crash-*.log or unseen crash banner).
        string unobservedDir = Path.Combine(_scratchDir, "unobserved_v14");
        var unobservedReporter = new CrashReporter(unobservedDir, sink: null, timeProvider: time);
        var args = new UnobservedTaskExceptionEventArgs(new AggregateException(new InvalidOperationException("Background unobserved fault")));
        unobservedReporter.OnUnobservedTaskException(null, args);
        Assert.True(args.Observed);

        string[] unobservedFiles = [];
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            if (Directory.Exists(unobservedDir))
            {
                unobservedFiles = Directory.GetFiles(unobservedDir, "unobserved-*.log");
                if (unobservedFiles.Length > 0)
                {
                    break;
                }
            }
            await Task.Delay(25);
        }

        string unobservedPath = Assert.Single(unobservedFiles);
        Assert.Contains("Background unobserved fault", ReadShared(unobservedPath), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(unobservedDir, "crash-*.log"));
        Assert.Null(CrashReporter.TakeNewestUnseenCrash(unobservedDir));
    }

    [Fact]
    public void AppDiagnostics_Shutdown_ResetsCrashReporter_AndAllowsCleanReinitializeAndMessageUiHandler()
    {
        string logDir1 = Path.Combine(_scratchDir, "diag_init_1");
        string logDir2 = Path.Combine(_scratchDir, "diag_init_2");

        AppDiagnostics.Initialize(logDir1);
        Assert.NotNull(AppDiagnostics.Sink);
        Assert.NotNull(AppDiagnostics.CrashReporter);

        Action<string, Exception?, string?, bool>? uiCallback = null;
        bool detached = false;
        AppDiagnostics.AttachUiThreadHandlerWithMessage(cb =>
        {
            uiCallback = cb;
            return () => detached = true;
        });
        Assert.NotNull(uiCallback);

        uiCallback!("WinUI.Test", null, "Null exception UI message", false);
        Assert.Single(Directory.GetFiles(logDir1, "crash-*.log"));

        AppDiagnostics.Shutdown(0);
        Assert.True(detached);
        Assert.Null(AppDiagnostics.Sink);
        Assert.Null(AppDiagnostics.CrashReporter);

        // Re-initializing into a fresh directory after Shutdown must attach a brand new CrashReporter.
        AppDiagnostics.Initialize(logDir2);
        Assert.NotNull(AppDiagnostics.Sink);
        Assert.NotNull(AppDiagnostics.CrashReporter);
        Assert.Equal(Path.GetFullPath(logDir2), AppDiagnostics.CrashReporter!.LogDirectory);
    }

    [Fact]
    public async Task StarterSongs_AddOnFirstLaunchAsync_StreamsAll48OnceAndHonorsPreloadedOfferedFlag()
    {
        string rootA = Path.Combine(_scratchDir, "starter_async_a");
        var libraryA = new LibraryService(Path.Combine(rootA, "Library"));
        var settingsA = new SettingsStore(rootA);

        int added = await StarterSongs.AddOnFirstLaunchAsync(libraryA, settingsA);
        Assert.Equal(48, added);
        Assert.True(settingsA.Load().StarterSongsOffered);
        Assert.Equal(48, libraryA.GetAll().Count);

        // Second launch is a no-op.
        Assert.Equal(0, await StarterSongs.AddOnFirstLaunchAsync(libraryA, settingsA));

        // Preloaded flag avoids library work on already-offered profiles.
        string rootB = Path.Combine(_scratchDir, "starter_async_b");
        var libraryB = new LibraryService(Path.Combine(rootB, "Library"));
        var settingsB = new SettingsStore(rootB);
        Assert.Equal(0, await StarterSongs.AddOnFirstLaunchAsync(libraryB, settingsB, starterSongsAlreadyOffered: true));
        Assert.Empty(libraryB.GetAll());
    }

    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    private sealed class RecordingLogSink(Action onWrite) : ILogSink
    {
        public void Write(string level, string category, string message, Exception? exception = null) => onWrite();
        public void Flush()
        {
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialUtc;
    }
}
