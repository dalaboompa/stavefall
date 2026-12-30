using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Storage;

namespace Stavefall.App.Diagnostics;

internal sealed class CrashReporter
{
    internal const string CrashFilePrefix = "crash-", UnobservedFilePrefix = "unobserved-", SeenMarkerFileName = "crash-seen.txt";
    internal const int MaxRetainedCrashFiles = 10, MaxReportsPerProcess = 20;

    private const string LogCategory = "Crash";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan PersistenceFlushTimeout = TimeSpan.FromMilliseconds(750), SinkFlushTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly Lock _sync = new();
    private readonly ILogSink? _sink;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAtUtc;
    private readonly HashSet<Exception> _reportedExceptions = new(ReferenceEqualityComparer.Instance);
    private Action? _persistenceFlushCallback;
    private int _persistenceFlushGate, _reportCount;

    internal CrashReporter(string logDirectory, ILogSink? sink = null, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        LogDirectory = Path.GetFullPath(logDirectory);
        _sink = sink;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startedAtUtc = _timeProvider.GetUtcNow();
    }

    internal string LogDirectory
    {
        get;
    }

    internal void SetPersistenceFlushCallback(Action? callback)
    {
        Volatile.Write(ref _persistenceFlushCallback, callback);
        Interlocked.Exchange(ref _persistenceFlushGate, 0);
    }

    internal void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e) =>
        Report("AppDomain.CurrentDomain.UnhandledException", e.ExceptionObject as Exception, e.IsTerminating,
            e.ExceptionObject is Exception ? null : "Non-exception object thrown: " + (e.ExceptionObject?.ToString() ?? "<null>"));

    internal void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        Exception? ex = e.Exception;
        // Offload off the GC Finalizer thread so disk/lock I/O never stalls finalization, and write unobserved-*.log instead of crash-*.log.
        _ = ThreadPool.UnsafeQueueUserWorkItem(
            static state => _ = state.Reporter.ReportCore("TaskScheduler.UnobservedTaskException", state.Exception, isTerminating: false, additionalMessage: null, filePrefix: UnobservedFilePrefix),
            (Reporter: this, Exception: ex),
            preferLocal: false);
    }

    internal void OnUiUnhandledException(string source, Exception? exception, bool isTerminating) =>
        Report(source, exception, isTerminating, additionalMessage: null);

    internal void OnUiUnhandledException(string source, Exception? exception, string? additionalMessage, bool isTerminating) =>
        Report(source, exception, isTerminating, additionalMessage);

    internal string? Report(string source, Exception? exception, bool isTerminating, string? additionalMessage = null) =>
        ReportCore(source, exception, isTerminating, additionalMessage, CrashFilePrefix);

    private string? ReportCore(string source, Exception? exception, bool isTerminating, string? additionalMessage, string filePrefix)
    {
        try
        {
            Exception effectiveException = exception ?? new InvalidOperationException(
                string.IsNullOrWhiteSpace(additionalMessage)
                    ? $"{source}: unhandled error without an exception object."
                    : additionalMessage);

            bool duplicate, limitReached = false;
            lock (_sync)
            {
                duplicate = !_reportedExceptions.Add(effectiveException);
                if (!duplicate)
                {
                    if (_reportCount >= MaxReportsPerProcess)
                    {
                        _reportedExceptions.Remove(effectiveException);
                        limitReached = true;
                    }
                    else
                    {
                        _reportCount++;
                    }
                }
            }

            if (duplicate)
            {
                if (isTerminating)
                {
                    FlushPersistenceOnce();
                    FlushSink();
                }
                return null;
            }

            // Flush user persistence BEFORE diagnostic logging on terminating crashes so user data is saved first.
            if (isTerminating)
            {
                FlushPersistenceOnce();
            }

            if (limitReached)
            {
                AppLog.Error(LogCategory, $"{source}: crash report limit reached; exception logged only.", effectiveException);
                if (isTerminating)
                {
                    FlushSink();
                }
                return null;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            string? path = WriteReportFile(BuildReport(source, effectiveException, isTerminating, now, additionalMessage), now, filePrefix);
            string loggedPath = path is null ? "<not written>" : AppLog.RedactSensitivePaths(path);
            AppLog.Error(LogCategory, $"{source}: unhandled {effectiveException.GetType().FullName} (terminating={isTerminating}); crash report: {loggedPath}", effectiveException);
            FlushSink();
            PruneOldReports(filePrefix);
            return path;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal string BuildReport(string source, Exception exception, bool isTerminating, DateTimeOffset timestampUtc, string? additionalMessage = null)
    {
        var sb = new StringBuilder(4096);
        sb.Append(CultureInfo.InvariantCulture,
            $"Stavefall crash report\n======================\nTimestamp (UTC): {timestampUtc.UtcDateTime:O}\nSource: {source}\nIs terminating: {(isTerminating ? "true" : "false")}\nApp version: {AppVersionInfo.InformationalVersion}\nAssembly version: {typeof(CrashReporter).Assembly.GetName().Version?.ToString() ?? "<unknown>"}\nFile version: {AppVersionInfo.FileVersion}\nOS: {RuntimeInformation.OSDescription}\nOS architecture: {RuntimeInformation.OSArchitecture}\nProcess architecture: {RuntimeInformation.ProcessArchitecture}\nRuntime: {RuntimeInformation.FrameworkDescription}\nRuntime identifier: {RuntimeInformation.RuntimeIdentifier}\nProcess: {SafeProcessName()} (PID {Environment.ProcessId})\nUptime: {timestampUtc - _startedAtUtc:c}\nThread: {Environment.CurrentManagedThreadId} ({Thread.CurrentThread.Name ?? "unnamed"})\nCulture: {CultureInfo.CurrentCulture.Name} / UI {CultureInfo.CurrentUICulture.Name}\nMemory: {FormatMemory()}\n");
        if (!string.IsNullOrWhiteSpace(additionalMessage))
        {
            sb.Append("Additional message: ").AppendLine(AppLog.RedactSensitivePaths(additionalMessage));
        }
        sb.Append("\nException chain\n---------------\n");
        AppendExceptionChain(sb, exception, 0, "0");
        sb.Append("\nFull exception\n--------------\n").AppendLine(AppLog.RedactSensitivePaths(exception.ToString()));
        return sb.ToString();
    }

    internal static DateTime? TakeNewestUnseenCrash(string? logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
        {
            return null;
        }
        try
        {
            FileInfo? newest = new DirectoryInfo(logDirectory).GetFiles(CrashFilePrefix + "*")
                .Where(static f => f.Name != SeenMarkerFileName)
                .MaxBy(static f => f.LastWriteTimeUtc);
            if (newest is null)
            {
                return null;
            }
            string marker = Path.Combine(logDirectory, SeenMarkerFileName);
            if (File.Exists(marker)
                && long.TryParse(AtomicFileHelper.ReadAllTextShared(marker).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seenTicks)
                && newest.LastWriteTimeUtc.Ticks <= seenTicks)
            {
                return null;
            }

            AtomicFileHelper.WriteAllTextAtomic(marker, newest.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            return newest.LastWriteTimeUtc;
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
        {
            return null;
        }
    }

    private static string FormatMemory()
    {
        try
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            return string.Create(CultureInfo.InvariantCulture,
                $"working set {Environment.WorkingSet / 1048576.0:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576.0:F1} MiB, heap {info.HeapSizeBytes / 1048576.0:F1} MiB, available {info.TotalAvailableMemoryBytes / 1048576.0:F1} MiB, gen2 collections {GC.CollectionCount(2)}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return "<unavailable>";
        }
    }

    private static void AppendExceptionChain(StringBuilder sb, Exception exception, int depth, string label)
    {
        string indent = new(' ', Math.Min(depth, 16) * 2);
        string redactedMsg = AppLog.RedactSensitivePaths(exception.Message);
        sb.AppendLine(CultureInfo.InvariantCulture, $"{indent}[{label}] {exception.GetType().FullName} (HResult 0x{exception.HResult:X8}): {redactedMsg}");
        if (!string.IsNullOrEmpty(exception.StackTrace))
        {
            string redactedStack = AppLog.RedactSensitivePaths(exception.StackTrace);
            foreach (string frame in redactedStack.Split('\n'))
            {
                sb.Append(indent).Append("    ").AppendLine(frame.TrimEnd('\r'));
            }
        }
        if (depth >= 16)
        {
            return;
        }
        if (exception is AggregateException aggregate)
        {
            for (int i = 0; i < aggregate.InnerExceptions.Count; i++)
            {
                AppendExceptionChain(sb, aggregate.InnerExceptions[i], depth + 1, $"{label}.{i.ToString(CultureInfo.InvariantCulture)}");
            }
        }
        else if (exception.InnerException is not null)
        {
            AppendExceptionChain(sb, exception.InnerException, depth + 1, label + ".0");
        }
    }

    private static string SafeProcessName()
    {
        try
        {
            using Process p = Process.GetCurrentProcess();
            return p.ProcessName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return "Stavefall.App";
        }
    }

    private string? WriteReportFile(string report, DateTimeOffset now, string filePrefix)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            string stem = string.Create(CultureInfo.InvariantCulture, $"{filePrefix}{now.UtcDateTime:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}");
            for (int attempt = 0; attempt < 100; attempt++)
            {
                string path = Path.Combine(LogDirectory, attempt == 0 ? stem + ".log" : string.Create(CultureInfo.InvariantCulture, $"{stem}-{attempt}.log"));
                try
                {
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    byte[] bytes = Utf8NoBom.GetBytes(report);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                    return path;
                }
                catch (IOException) when (File.Exists(path))
                {
                }
            }
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
        {
        }
        return null;
    }

    private void PruneOldReports(string filePrefix)
    {
        try
        {
            foreach (FileInfo report in new DirectoryInfo(LogDirectory).GetFiles(filePrefix + "*.log")
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .ThenByDescending(static f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(MaxRetainedCrashFiles))
            {
                try
                {
                    report.Delete();
                }
                catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
                {
                }
            }
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
        {
        }
    }

    private void FlushPersistenceOnce()
    {
        Action? flush = Volatile.Read(ref _persistenceFlushCallback);
        if (flush is null || Interlocked.CompareExchange(ref _persistenceFlushGate, 1, 0) != 0)
        {
            return;
        }
        Exception? flushError = null;
        try
        {
            // Dedicated background thread avoids thread-pool starvation during terminating crashes.
            var flushThread = new Thread(() =>
            {
                try
                {
                    flush();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    flushError = ex;
                }
            })
            {
                Name = "Stavefall.CrashPersistenceFlush",
                IsBackground = true
            };
            flushThread.Start();
            if (!flushThread.Join(PersistenceFlushTimeout))
            {
                AppLog.Warn(LogCategory, "Persisted state flush timed out during crash handling.");
            }
            else if (flushError is not null)
            {
                AppLog.Warn(LogCategory, "Persisted state flush failed during crash handling.", flushError);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn(LogCategory, "Persisted state flush failed during crash handling.", ex);
        }
    }

    private void FlushSink() => _ = (_sink as RollingFileLogSink)?.Flush(SinkFlushTimeout);
}
