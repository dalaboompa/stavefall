using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Storage;

namespace Stavefall.App.Diagnostics;

/// <summary>Thread-safe, fail-safe rolling file <see cref="ILogSink"/> with bounded non-blocking channel I/O and retention pruning.</summary>
public sealed class RollingFileLogSink : ILogSink, IDisposable
{
    /// <summary>Default maximum size of a single log file before rolling over (2 MiB).</summary>
    public const long DefaultMaxFileBytes = 2L * 1024 * 1024;
    /// <summary>Default number of most recent log files retained on disk.</summary>
    public const int DefaultMaxRetainedFiles = 5;
    /// <summary>File name prefix used for rolling application log files.</summary>
    public const string LogFilePrefix = "stavefall-";
    /// <summary>Default bounded queue capacity for asynchronous log writes.</summary>
    public const int DefaultQueueCapacity = 4096;

    private const string LogFileExtension = ".log";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ImmediateFlushWaitTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly record struct LogWorkItem(
        DateTimeOffset TimestampUtc,
        string? Line,
        bool FlushWriter,
        bool FlushToDisk,
        bool RunPrune,
        TaskCompletionSource<bool>? Completion);

    private readonly Lock _stateSync = new();
    private readonly long _maxFileBytes;
    private readonly int _maxRetainedFiles;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<LogWorkItem> _channel;
    private readonly Thread _writerThread;

    private FileStream? _stream;
    private StreamWriter? _writer;
    private string? _currentPath;
    private string? _lastOpenedPath;
    private DateOnly _currentDate;
    private long _currentLength;
    private long _suspendedUntilTicks;
    private long _droppedEntries;
    private bool _pendingPrune;
    private int _disposed;

    /// <summary>Initializes a new instance of <see cref="RollingFileLogSink"/>.</summary>
    public RollingFileLogSink(string logDirectory, long maxFileBytes = DefaultMaxFileBytes, int maxRetainedFiles = DefaultMaxRetainedFiles, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileBytes, 1024L);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetainedFiles, 1);
        LogDirectory = Path.GetFullPath(logDirectory);
        _maxFileBytes = maxFileBytes;
        _maxRetainedFiles = maxRetainedFiles;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _channel = Channel.CreateBounded<LogWorkItem>(new BoundedChannelOptions(DefaultQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        _writerThread = new Thread(RunWriterLoop)
        {
            Name = "Stavefall.LogWriter",
            IsBackground = true
        };
        _writerThread.Start();
    }

    /// <summary>Gets the absolute directory receiving log files.</summary>
    public string LogDirectory
    {
        get;
    }

    /// <summary>Gets the path of the log file currently open for writing, if any.</summary>
    public string? CurrentFilePath => Volatile.Read(ref _currentPath);

    /// <summary>Gets the number of entries dropped because of queue saturation, I/O failures, or back-off.</summary>
    public long DroppedEntries => Interlocked.Read(ref _droppedEntries);

    /// <summary>Resolves the default log directory (<c>%STAVEFALL_DATA_DIR%\logs</c> or <c>%LOCALAPPDATA%\Stavefall\logs</c>).</summary>
    public static string ResolveDefaultLogDirectory() => Path.Combine(StoragePathResolver.ResolveDefaultAppDataDirectory(), "logs");

    /// <inheritdoc />
    public void Write(string level, string category, string message, Exception? exception = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        string line = FormatEntry(now, level, category, message, exception);
        bool immediateFlush = ShouldFlushImmediately(level);

        TaskCompletionSource<bool>? completion = immediateFlush
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        var item = new LogWorkItem(now, line, FlushWriter: immediateFlush, FlushToDisk: false, RunPrune: false, Completion: completion);
        if (!_channel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _droppedEntries);
            return;
        }

        if (completion is not null)
        {
            try
            {
                _ = completion.Task.Wait(ImmediateFlushWaitTimeout);
            }
            catch (Exception ex) when (IsRecoverableIoFailure(ex) || ex is AggregateException)
            {
            }
        }
    }

    /// <summary>Flushes buffered log data to disk. Never throws.</summary>
    public void Flush() => _ = Flush(Timeout.InfiniteTimeSpan);

    /// <summary>Flushes buffered log data to disk within <paramref name="timeout"/>. Never throws.</summary>
    /// <returns><see langword="true"/> when all queued log entries were flushed before <paramref name="timeout"/> elapsed.</returns>
    public bool Flush(TimeSpan timeout)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushItem = new LogWorkItem(default, Line: null, FlushWriter: true, FlushToDisk: true, RunPrune: true, Completion: completion);
        if (!_channel.Writer.TryWrite(flushItem))
        {
            // Channel full or completed; wait briefly for writer thread if completing.
            if (Volatile.Read(ref _disposed) != 0)
            {
                return _writerThread.Join(timeout < TimeSpan.Zero ? TimeSpan.FromMilliseconds(1500) : timeout);
            }
            return false;
        }

        try
        {
            return timeout == Timeout.InfiniteTimeSpan
                ? completion.Task.Wait(Timeout.InfiniteTimeSpan)
                : completion.Task.Wait(timeout);
        }
        catch (Exception ex) when (IsRecoverableIoFailure(ex) || ex is AggregateException)
        {
            return false;
        }
    }

    /// <summary>Asynchronously flushes all previously queued log entries to disk.</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushItem = new LogWorkItem(default, Line: null, FlushWriter: true, FlushToDisk: true, RunPrune: true, Completion: completion);
        if (!_channel.Writer.TryWrite(flushItem))
        {
            return Task.CompletedTask;
        }

        return cancellationToken.CanBeCanceled ? WaitFlushWithCancellationAsync(completion.Task, cancellationToken) : completion.Task;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = _channel.Writer.TryComplete();
        if (Thread.CurrentThread != _writerThread && _writerThread.IsAlive)
        {
            _writerThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    internal static string FormatEntry(DateTimeOffset timestampUtc, string level, string category, string message, Exception? exception)
    {
        var sb = new StringBuilder(128 + (message?.Length ?? 0));
        sb.Append(timestampUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture))
            .Append(" [").Append(NormalizeLevel(level)).Append("] [")
            .Append(Sanitize(string.IsNullOrWhiteSpace(category) ? "General" : category))
            .Append("] [T").Append(Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture)).Append("] ")
            .Append(Sanitize(message ?? string.Empty)).Append('\n');
        if (exception is not null)
        {
            foreach (string line in exception.ToString().Split('\n'))
            {
                sb.Append("    ").Append(line.TrimEnd('\r')).Append('\n');
            }
        }
        return sb.ToString();
    }

    internal static bool IsRecoverableIoFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException or ObjectDisposedException;

    private static async Task WaitFlushWithCancellationAsync(Task flushTask, CancellationToken cancellationToken)
        => await flushTask.WaitAsync(cancellationToken).ConfigureAwait(false);

    private void RunWriterLoop()
    {
        try
        {
            while (true)
            {
                while (_channel.Reader.TryRead(out LogWorkItem item))
                {
                    ProcessWorkItem(item);
                }

                if (!_channel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (IsRecoverableIoFailure(ex) || ex is OperationCanceledException)
        {
        }
        finally
        {
            lock (_stateSync)
            {
                try
                {
                    _writer?.Flush();
                    _stream?.Flush(flushToDisk: true);
                }
                catch (Exception ex) when (IsRecoverableIoFailure(ex)) { }
                CloseWriterLocked();
                if (_pendingPrune)
                {
                    _pendingPrune = false;
                    string? activePath = _currentPath ?? _lastOpenedPath;
                    if (activePath is not null)
                    {
                        PruneOldFiles(activePath);
                    }
                }
            }
        }
    }

    private void ProcessWorkItem(LogWorkItem item)
    {
        try
        {
            lock (_stateSync)
            {
                if (item.Line is not null)
                {
                    if (item.TimestampUtc.UtcTicks < _suspendedUntilTicks)
                    {
                        Interlocked.Increment(ref _droppedEntries);
                    }
                    else
                    {
                        try
                        {
                            int byteCount = Encoding.UTF8.GetByteCount(item.Line);
                            EnsureWriterLocked(item.TimestampUtc, byteCount);
                            if (_writer is null)
                            {
                                Interlocked.Increment(ref _droppedEntries);
                            }
                            else
                            {
                                _writer.Write(item.Line);
                                _currentLength += byteCount;
                                if (item.FlushWriter)
                                {
                                    _writer.Flush();
                                }
                            }
                        }
                        catch (Exception ex) when (IsRecoverableIoFailure(ex))
                        {
                            Interlocked.Increment(ref _droppedEntries);
                            CloseWriterLocked();
                            _suspendedUntilTicks = item.TimestampUtc.UtcTicks + FailureBackoff.Ticks;
                        }
                    }
                }
                else if (item.FlushWriter)
                {
                    try
                    {
                        _writer?.Flush();
                        if (item.FlushToDisk)
                        {
                            _stream?.Flush(flushToDisk: true);
                        }
                    }
                    catch (Exception ex) when (IsRecoverableIoFailure(ex))
                    {
                        CloseWriterLocked();
                    }
                }

                if ((item.RunPrune || item.FlushWriter) && _pendingPrune)
                {
                    _pendingPrune = false;
                    string? activePath = _currentPath ?? _lastOpenedPath;
                    if (activePath is not null)
                    {
                        PruneOldFiles(activePath);
                    }
                }
            }
        }
        finally
        {
            item.Completion?.TrySetResult(true);
        }
    }

    private static bool ShouldFlushImmediately(string? level)
    {
        ReadOnlySpan<char> trimmed = level.AsSpan().Trim();
        return !trimmed.IsEmpty
            && !trimmed.Equals("INFO", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("TRACE", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Equals("DEBUG", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLevel(string level)
    {
        string normalized = string.IsNullOrWhiteSpace(level) ? "INFO" : level.Trim().ToUpperInvariant();
        return normalized.Length >= 5 ? normalized : normalized.PadRight(5);
    }

    private static string Sanitize(string value) =>
        value.AsSpan().IndexOfAny('\r', '\n') < 0 ? value : value.Replace("\r\n", " | ", StringComparison.Ordinal).Replace('\r', ' ').Replace("\n", " | ", StringComparison.Ordinal);

    private void EnsureWriterLocked(DateTimeOffset now, int pendingBytes)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (_writer is not null && today == _currentDate && (_currentLength <= 0 || _currentLength + pendingBytes <= _maxFileBytes))
        {
            return;
        }
        CloseWriterLocked();
        Directory.CreateDirectory(LogDirectory);
        string path = ResolveTargetPathForDateLocked(today, pendingBytes);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);
        _stream = stream;
        _writer = new StreamWriter(stream, Utf8NoBom) { AutoFlush = false };
        Volatile.Write(ref _currentPath, path);
        _lastOpenedPath = path;
        _currentDate = today;
        _currentLength = stream.Length;
        _pendingPrune = true;
    }

    private string ResolveTargetPathForDateLocked(DateOnly today, int pendingBytes)
    {
        string dateStamp = today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string basePath = Path.Combine(LogDirectory, LogFilePrefix + dateStamp);
        int maxSeq = -1;
        FileInfo? latest = null;
        foreach (FileInfo file in new DirectoryInfo(LogDirectory).GetFiles(LogFilePrefix + dateStamp + "*" + LogFileExtension))
        {
            if (TryParseLogFileKey(file.Name, out DateOnly parsedDate, out int seq) && parsedDate == today && seq > maxSeq)
            {
                maxSeq = seq;
                latest = file;
            }
        }

        if (latest is null)
        {
            return basePath + LogFileExtension;
        }
        latest.Refresh();
        long len = latest.Length;
        return len == 0 || len + pendingBytes <= _maxFileBytes ? latest.FullName : $"{basePath}.{(maxSeq + 1).ToString(CultureInfo.InvariantCulture)}{LogFileExtension}";
    }

    private void PruneOldFiles(string activePath)
    {
        try
        {
            var files = new DirectoryInfo(LogDirectory).GetFiles(LogFilePrefix + "*" + LogFileExtension)
                .Select(static f => (File: f, Parsed: TryParseLogFileKey(f.Name, out DateOnly d, out int s), Date: d, Seq: s))
                .OrderByDescending(static x => x.Parsed ? x.Date : DateOnly.MinValue)
                .ThenByDescending(static x => x.Parsed ? x.Seq : -1)
                .ThenByDescending(static x => x.File.LastWriteTimeUtc)
                .ThenByDescending(static x => x.File.Name, StringComparer.OrdinalIgnoreCase);

            int kept = 0;
            foreach ((FileInfo file, _, _, _) in files)
            {
                if (string.Equals(file.FullName, activePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (kept++ < _maxRetainedFiles - 1)
                {
                    continue;
                }
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (IsRecoverableIoFailure(ex)) { }
            }
        }
        catch (Exception ex) when (IsRecoverableIoFailure(ex)) { }
    }

    internal static bool TryParseLogFileKey(string fileName, out DateOnly date, out int sequence)
    {
        date = default;
        sequence = 0;
        if (!fileName.StartsWith(LogFilePrefix, StringComparison.OrdinalIgnoreCase) || !fileName.EndsWith(LogFileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        ReadOnlySpan<char> stem = fileName.AsSpan(LogFilePrefix.Length, fileName.Length - LogFilePrefix.Length - LogFileExtension.Length);
        if (stem.Length < 8 || !DateOnly.TryParseExact(stem[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return false;
        }
        if (stem.Length == 8)
        {
            return true;
        }
        return stem[8] == '.' && stem.Length > 9 && int.TryParse(stem[9..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) && sequence >= 1;
    }

    private void CloseWriterLocked()
    {
        StreamWriter? writer = _writer;
        FileStream? stream = _stream;
        _writer = null;
        _stream = null;
        Volatile.Write(ref _currentPath, null);
        _currentLength = 0;
        try
        {
            writer?.Dispose();
        }
        catch (Exception ex) when (IsRecoverableIoFailure(ex)) { }
        try
        {
            stream?.Dispose();
        }
        catch (Exception ex) when (IsRecoverableIoFailure(ex)) { }
    }
}
