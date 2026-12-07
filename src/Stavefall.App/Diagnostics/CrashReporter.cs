using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Diagnostics;

internal sealed class CrashReporter
{
    internal const string CrashFilePrefix = "crash-";
    internal const int MaxRetainedCrashFiles = 10;
    internal const int MaxReportsPerProcess = 20;

    private const string LogCategory = "Crash";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan PersistenceFlushTimeout = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan SinkFlushTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly Lock _sync = new();
    private readonly ILogSink? _sink;
    private readonly TimeProvider _timeProvider;
    private readonly DateTimeOffset _startedAtUtc;
    private readonly HashSet<Exception> _reportedExceptions = new(ReferenceEqualityComparer.Instance);
    private Action? _persistenceFlushCallback;
    private int _persistenceFlushGate;
    private int _reportCount;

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
        Report("AppDomain.CurrentDomain.UnhandledException", e.ExceptionObject as Exception ?? new InvalidOperationException("Non-exception object thrown: " + (e.ExceptionObject?.ToString() ?? "<null>")), e.IsTerminating);

    internal void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Report("TaskScheduler.UnobservedTaskException", e.Exception, isTerminating: false);
        e.SetObserved();
    }

    internal void OnUiUnhandledException(string source, Exception exception, bool isTerminating) =>
        Report(source, exception, isTerminating);

    internal string? Report(string source, Exception exception, bool isTerminating)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(exception);
            bool duplicate;
            bool limitReached = false;
            lock (_sync)
            {
                duplicate = !_reportedExceptions.Add(exception);
                if (!duplicate)
                {
                    if (_reportCount >= MaxReportsPerProcess)
                    {
                        _reportedExceptions.Remove(exception);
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
                    FlushAll();
                }
                return null;
            }

            if (limitReached)
            {
                AppLog.Error(LogCategory, $"{source}: crash report limit reached; exception logged only.", exception);
                return null;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            string? path = WriteReportFile(BuildReport(source, exception, isTerminating, now), now);
            AppLog.Error(LogCategory, $"{source}: unhandled {exception.GetType().FullName} (terminating={isTerminating}); crash report: {path ?? "<not written>"}", exception);
            if (isTerminating)
            {
                FlushAll();
            }
            else
            {
                FlushSink();
            }
            PruneOldReports();
            return path;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    internal string BuildReport(string source, Exception exception, bool isTerminating, DateTimeOffset timestampUtc)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("Stavefall crash report").AppendLine("======================");
        AppendField(sb, "Timestamp (UTC)", timestampUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AppendField(sb, "Source", source);
        AppendField(sb, "Is terminating", isTerminating ? "true" : "false");
        AppendField(sb, "App version", AppVersionInfo.InformationalVersion);
        AppendField(sb, "Assembly version", typeof(CrashReporter).Assembly.GetName().Version?.ToString() ?? "<unknown>");
        AppendField(sb, "File version", AppVersionInfo.FileVersion);
        AppendField(sb, "OS", RuntimeInformation.OSDescription);
        AppendField(sb, "OS architecture", RuntimeInformation.OSArchitecture.ToString());
        AppendField(sb, "Process architecture", RuntimeInformation.ProcessArchitecture.ToString());
        AppendField(sb, "Runtime", RuntimeInformation.FrameworkDescription);
        AppendField(sb, "Runtime identifier", RuntimeInformation.RuntimeIdentifier);
        AppendField(sb, "Process", $"{SafeProcessName()} (PID {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)})");
        AppendField(sb, "Uptime", (timestampUtc - _startedAtUtc).ToString("c", CultureInfo.InvariantCulture));
        AppendField(sb, "Thread", $"{Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture)} ({Thread.CurrentThread.Name ?? "unnamed"})");
        AppendField(sb, "Culture", CultureInfo.CurrentCulture.Name + " / UI " + CultureInfo.CurrentUICulture.Name);
        AppendMemory(sb);
        sb.AppendLine().AppendLine("Exception chain").AppendLine("---------------");
        AppendExceptionChain(sb, exception, depth: 0, label: "0");
        sb.AppendLine().AppendLine("Full exception").AppendLine("--------------").AppendLine(exception.ToString());
        return sb.ToString();
    }

    private static void AppendField(StringBuilder sb, string name, string value) => sb.Append(name).Append(": ").AppendLine(value);

    private static void AppendMemory(StringBuilder sb)
    {
        try
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            AppendField(sb, "Memory", string.Create(CultureInfo.InvariantCulture,
                $"working set {Environment.WorkingSet / 1048576.0:F1} MiB, managed {GC.GetTotalMemory(false) / 1048576.0:F1} MiB, heap {info.HeapSizeBytes / 1048576.0:F1} MiB, available {info.TotalAvailableMemoryBytes / 1048576.0:F1} MiB, gen2 collections {GC.CollectionCount(2)}"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) { AppendField(sb, "Memory", "<unavailable>"); }
    }

    private static void AppendExceptionChain(StringBuilder sb, Exception exception, int depth, string label)
    {
        string indent = new(' ', Math.Min(depth, 16) * 2);
        sb.Append(indent).Append('[').Append(label).Append("] ").Append(exception.GetType().FullName)
            .Append(" (HResult 0x").Append(exception.HResult.ToString("X8", CultureInfo.InvariantCulture)).Append("): ").AppendLine(exception.Message);
        if (!string.IsNullOrEmpty(exception.StackTrace))
        {
            foreach (string frame in exception.StackTrace.Split('\n'))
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
                AppendExceptionChain(sb, aggregate.InnerExceptions[i], depth + 1, label + "." + i.ToString(CultureInfo.InvariantCulture));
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
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { return "Stavefall.App"; }
    }

    internal const string SeenMarkerFileName = "crash-seen.txt";

    /// <summary>
    /// Returns the time of the newest crash report written since the last call, or <see langword="null"/> when there is
    /// none, and records it as seen so the notice appears once per crash.
    /// </summary>
    internal static DateTime? TakeNewestUnseenCrash(string? logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
        {
            return null;
        }
        try
        {
            FileInfo? newest = new DirectoryInfo(logDirectory).GetFiles(CrashFilePrefix + "*").Where(static f => f.Name != SeenMarkerFileName)
                .MaxBy(static f => f.LastWriteTimeUtc);
            if (newest is null)
            {
                return null;
            }
            string marker = Path.Combine(logDirectory, SeenMarkerFileName);
            if (File.Exists(marker) && long.TryParse(File.ReadAllText(marker).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seenTicks)
                && newest.LastWriteTimeUtc.Ticks <= seenTicks)
            {
                return null;
            }

            File.WriteAllText(marker, newest.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            return newest.LastWriteTimeUtc;
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
        {
            return null;
        }
    }

    private string? WriteReportFile(string report, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            string stem = $"{CrashFilePrefix}{now.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}";
            for (int attempt = 0; attempt < 100; attempt++)
            {
                string path = Path.Combine(LogDirectory, attempt == 0 ? stem + ".log" : $"{stem}-{attempt.ToString(CultureInfo.InvariantCulture)}.log");
                try
                {
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    byte[] bytes = Utf8NoBom.GetBytes(report);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                    return path;
                }
                catch (IOException) when (File.Exists(path)) { }
            }
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex)) { }
        return null;
    }

    private void PruneOldReports()
    {
        try
        {
            FileInfo[] reports = new DirectoryInfo(LogDirectory).GetFiles(CrashFilePrefix + "*.log")
                .OrderByDescending(static f => f.LastWriteTimeUtc).ThenByDescending(static f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            for (int i = MaxRetainedCrashFiles; i < reports.Length; i++)
            {
                try
                {
                    reports[i].Delete();
                }
                catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex)) { }
            }
        }
        catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex)) { }
    }

    private void FlushAll()
    {
        Action? flush = Volatile.Read(ref _persistenceFlushCallback);
        if (flush is not null && Interlocked.CompareExchange(ref _persistenceFlushGate, 1, 0) == 0)
        {
            try
            {
                Task flushTask = Task.Run(flush);
                _ = flushTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                if (!flushTask.Wait(PersistenceFlushTimeout))
                {
                    AppLog.Warn(LogCategory, "Persisted state flush timed out during crash handling.");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Warn(LogCategory, "Persisted state flush failed during crash handling.", ex); }
        }

        FlushSink();
    }

    private void FlushSink()
    {
        if (_sink is RollingFileLogSink rolling)
        {
            _ = rolling.Flush(SinkFlushTimeout);
        }
    }
}
