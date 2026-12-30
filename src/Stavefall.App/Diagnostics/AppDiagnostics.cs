using System.Diagnostics;
using System.Runtime.InteropServices;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Diagnostics;

internal static class AppDiagnostics
{
    private const string LogCategory = "App";
    private static readonly Lock Sync = new();
    private static RollingFileLogSink? s_sink;
    private static CrashReporter? s_crashReporter;
    private static AppLogTraceListener? s_traceListener;
    private static Action? s_detachUiThreadHandler;

    internal static RollingFileLogSink? Sink => Volatile.Read(ref s_sink);
    internal static CrashReporter? CrashReporter => Volatile.Read(ref s_crashReporter);

    internal static void Initialize(string? logDirectory = null)
    {
        string resolvedLogDirectory;
        lock (Sync)
        {
            if (s_sink is not null || s_crashReporter is not null)
            {
                return;
            }
            string targetDir = logDirectory ?? RollingFileLogSink.ResolveDefaultLogDirectory();
            RollingFileLogSink? sink = null;
            try
            {
                sink = new RollingFileLogSink(targetDir);
            }
            catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
            {
                sink = null;
            }

            try
            {
                string crashDir = sink?.LogDirectory ?? targetDir;
                var crashReporter = new CrashReporter(crashDir, sink);
                AppDomain.CurrentDomain.UnhandledException += crashReporter.OnAppDomainUnhandledException;
                TaskScheduler.UnobservedTaskException += crashReporter.OnUnobservedTaskException;
                Volatile.Write(ref s_crashReporter, crashReporter);

                if (sink is not null)
                {
                    var traceListener = new AppLogTraceListener(sink);
                    Trace.Listeners.Add(traceListener);
                    AppLog.SetSink(sink);
                    Volatile.Write(ref s_sink, sink);
                    s_traceListener = traceListener;
                }
                resolvedLogDirectory = crashDir;
            }
            catch (Exception ex) when (RollingFileLogSink.IsRecoverableIoFailure(ex))
            {
                sink?.Dispose();
                return;
            }
        }
        AppLog.Info(LogCategory, $"Stavefall {AppVersionInfo.InformationalVersion} starting (PID {Environment.ProcessId}, {RuntimeInformation.OSDescription}, OS {RuntimeInformation.OSArchitecture}, process {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}, logs '{AppLog.RedactSensitivePaths(resolvedLogDirectory)}').");
    }

    internal static void Flush() => Sink?.Flush();

    internal static void AttachUiThreadHandler(Func<Action<string, Exception?, bool>, Action> attach)
    {
        ArgumentNullException.ThrowIfNull(attach);
        lock (Sync)
        {
            if (s_crashReporter is { } reporter && s_detachUiThreadHandler is null)
            {
                s_detachUiThreadHandler = attach(reporter.OnUiUnhandledException);
            }
        }
    }

    internal static void AttachUiThreadHandlerWithMessage(Func<Action<string, Exception?, string?, bool>, Action> attach)
    {
        ArgumentNullException.ThrowIfNull(attach);
        lock (Sync)
        {
            if (s_crashReporter is { } reporter && s_detachUiThreadHandler is null)
            {
                s_detachUiThreadHandler = attach(reporter.OnUiUnhandledException);
            }
        }
    }

    internal static void SetPersistenceFlushCallback(Action? callback) => CrashReporter?.SetPersistenceFlushCallback(callback);
    internal static void ReportFatal(string source, Exception? exception, string? additionalMessage = null) => CrashReporter?.Report(source, exception, isTerminating: true, additionalMessage);

    internal static void Shutdown(int exitCode)
    {
        RollingFileLogSink? sink;
        lock (Sync)
        {
            sink = s_sink;
            if (sink is null && s_crashReporter is null)
            {
                return;
            }
            if (s_crashReporter is { } reporter)
            {
                AppDomain.CurrentDomain.UnhandledException -= reporter.OnAppDomainUnhandledException;
                TaskScheduler.UnobservedTaskException -= reporter.OnUnobservedTaskException;
                s_detachUiThreadHandler?.Invoke();
                s_detachUiThreadHandler = null;
                reporter.SetPersistenceFlushCallback(null);
                Volatile.Write(ref s_crashReporter, null);
            }
            if (s_traceListener is not null)
            {
                Trace.Listeners.Remove(s_traceListener);
                s_traceListener.Dispose();
                s_traceListener = null;
            }
            AppLog.SetSink(null);
            Volatile.Write(ref s_sink, null);
        }
        if (sink is not null)
        {
            sink.Write("INFO", LogCategory, $"Stavefall exiting with code {exitCode}.");
            sink.Dispose();
        }
    }
}
