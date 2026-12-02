namespace HandsFree.Core.Diagnostics;

/// <summary>Receives structured diagnostic log entries emitted by <see cref="AppLog"/>.</summary>
public interface ILogSink
{
    /// <summary>Writes a single diagnostic log entry.</summary>
    void Write(string level, string category, string message, Exception? exception = null);
}

/// <summary>Thread-safe, fail-safe static diagnostic logger for <c>HandsFree.Core</c> and dependent assemblies.</summary>
public static class AppLog
{
    private static ILogSink? s_sink;

    /// <summary>Gets the currently registered <see cref="ILogSink"/>, or <see langword="null"/> if logging is disabled.</summary>
    public static ILogSink? CurrentSink => Volatile.Read(ref s_sink);

    /// <summary>Registers or clears the active <see cref="ILogSink"/>.</summary>
    public static void SetSink(ILogSink? sink) => Volatile.Write(ref s_sink, sink);

    /// <summary>Writes an informational diagnostic entry. Never throws.</summary>
    public static void Info(string category, string message, Exception? exception = null) => WriteCore("INFO", category, message, exception);

    /// <summary>Writes a warning diagnostic entry. Never throws.</summary>
    public static void Warn(string category, string message, Exception? exception = null) => WriteCore("WARN", category, message, exception);

    /// <summary>Writes an error diagnostic entry. Never throws.</summary>
    public static void Error(string category, string message, Exception? exception = null) => WriteCore("ERROR", category, message, exception);

    private static void WriteCore(string level, string category, string message, Exception? exception)
    {
        ILogSink? sink = Volatile.Read(ref s_sink);
        if (sink is null)
        {
            return;
        }

        try
        {
            sink.Write(level, string.IsNullOrWhiteSpace(category) ? "General" : category, message ?? string.Empty, exception);
        }
        catch
        {
            // Logging must never crash or interfere with caller execution.
        }
    }
}
