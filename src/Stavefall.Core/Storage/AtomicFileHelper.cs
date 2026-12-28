using System.Globalization;
using System.Text;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

/// <summary>Provides bounded-retry atomic file replacement, deletion, shared-read, and corrupt-file quarantine helpers.</summary>
internal static class AtomicFileHelper
{
    internal const string LogCategory = "Storage";
    internal static readonly int[] ReadRetryDelaysMs = [10, 20, 40, 60, 80, 100, 120, 150];
    internal static readonly int[] WriteRetryDelaysMs = [2, 4, 8, 16, 25, 40, 60, 80, 100, 165];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static int ReadRetryBudgetMs => ReadRetryDelaysMs.Sum();
    internal static int WriteRetryBudgetMs => WriteRetryDelaysMs.Sum();

    internal static string ReadAllTextShared(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static string ReadAllTextSharedWithRetry(string path)
        => RetryIo(() => ReadAllTextShared(path), ReadRetryDelaysMs, $"Read of '{Path.GetFileName(path)}' still failing");

    internal static byte[] ReadAllBytesSharedWithRetry(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return RetryIo(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream(checked((int)Math.Min(stream.Length, int.MaxValue)));
            stream.CopyTo(ms);
            return ms.Length == 0 ? [] : ms.TryGetBuffer(out ArraySegment<byte> seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length ? seg.Array : ms.ToArray();
        }, ReadRetryDelaysMs, $"Read of '{Path.GetFileName(path)}' still failing");
    }

    internal static void ReplaceWithRetry(string tempPath, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        try
        {
            _ = RetryIo(() => { File.Move(tempPath, destinationPath, overwrite: true); return true; }, WriteRetryDelaysMs, $"Atomic replace of '{Path.GetFileName(destinationPath)}' failed");
        }
        finally
        {
            TryDeleteFileBestEffort(tempPath);
        }
    }

    internal static void WriteAllTextAtomic(string destinationPath, string contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        WriteAtomicCore(destinationPath, contents, static (fs, text) =>
        {
            using var writer = new StreamWriter(fs, Utf8NoBom, bufferSize: 4096, leaveOpen: true);
            writer.Write(text);
            writer.Flush();
        });
    }

    internal static void WriteAllBytesAtomic(string destinationPath, ReadOnlyMemory<byte> contents)
        => WriteAtomicCore(destinationPath, contents, static (fs, bytes) => fs.Write(bytes.Span));

    private static void WriteAtomicCore<TState>(string destinationPath, TState state, Action<FileStream, TState> writeBody)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string directory = Path.GetDirectoryName(destinationPath) ?? throw new ArgumentException("Destination path must include a directory.", nameof(destinationPath));
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp"));
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                writeBody(fs, state);
                fs.Flush(flushToDisk: true);
            }
            ReplaceWithRetry(tempPath, destinationPath);
        }
        finally
        {
            TryDeleteFileBestEffort(tempPath);
        }
    }

    internal static void DeleteWithRetry(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _ = RetryIo(() => { if (File.Exists(path)) { File.Delete(path); } return true; }, WriteRetryDelaysMs, $"Delete of '{Path.GetFileName(path)}' failed");
    }

    internal static string? TryQuarantineCorruptFile(string path, Exception? reason = null)
    {
        try
        {
            string dir = Path.GetDirectoryName(path) ?? string.Empty, name = Path.GetFileName(path);
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            for (int suffix = 0; ; suffix++)
            {
                string bakName = suffix == 0 ? $"{name}.corrupt.{stamp}.bak" : string.Create(CultureInfo.InvariantCulture, $"{name}.corrupt.{stamp}.{suffix}.bak");
                string bakPath = Path.Combine(dir, bakName);
                if (File.Exists(bakPath))
                {
                    continue;
                }
                try
                {
                    File.Move(path, bakPath, overwrite: false);
                    AppLog.Warn(LogCategory, $"Quarantined corrupt '{name}' to '{bakName}'.", reason);
                    return bakPath;
                }
                catch (IOException) when (File.Exists(bakPath))
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Error(LogCategory, $"Failed to quarantine corrupt '{Path.GetFileName(path)}'.", ex);
            return null;
        }
    }

    internal static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Warn(LogCategory, $"Could not delete temporary file '{Path.GetFileName(path)}'.", ex);
        }
    }

    internal static bool IsRetryableIoFailure(Exception ex)
        => ex is UnauthorizedAccessException || (ex is IOException and not (FileNotFoundException or DirectoryNotFoundException));

    internal static T RetryIo<T>(Func<T> action, int[] delaysMs, string failureContext)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (IsRetryableIoFailure(ex))
            {
                if (attempt >= delaysMs.Length)
                {
                    AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"{failureContext} after {attempt + 1} attempts."), ex);
                    throw;
                }
                Thread.Sleep(delaysMs[attempt]);
            }
        }
    }
}
