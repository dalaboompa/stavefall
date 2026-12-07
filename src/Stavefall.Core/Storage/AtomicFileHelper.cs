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
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return RetryIo(() => ReadAllTextShared(path), ReadRetryDelaysMs, $"Read of '{Path.GetFileName(path)}' still failing");
    }

    internal static void ReplaceWithRetry(string tempPath, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        try
        {
            _ = RetryIo(() => { File.Move(tempPath, destinationPath, overwrite: true); return true; }, WriteRetryDelaysMs, $"Atomic replace of '{Path.GetFileName(destinationPath)}' failed");
        }
        finally { TryDeleteFileBestEffort(tempPath); }
    }

    internal static void WriteAllTextAtomic(string destinationPath, string contents)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentNullException.ThrowIfNull(contents);
        string directory = Path.GetDirectoryName(destinationPath) ?? throw new ArgumentException("Destination path must include a directory.", nameof(destinationPath));
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp"));
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(contents);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            ReplaceWithRetry(tempPath, destinationPath);
        }
        finally { TryDeleteFileBestEffort(tempPath); }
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
            string directory = Path.GetDirectoryName(path) ?? string.Empty, fileName = Path.GetFileName(path);
            string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            for (int suffix = 0; ; suffix++)
            {
                string backupName = suffix == 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{fileName}.corrupt.{stamp}.bak")
                    : string.Create(CultureInfo.InvariantCulture, $"{fileName}.corrupt.{stamp}.{suffix}.bak");
                string backupPath = Path.Combine(directory, backupName);
                if (File.Exists(backupPath))
                {
                    continue;
                }
                try
                {
                    File.Move(path, backupPath, overwrite: false);
                    AppLog.Warn(LogCategory, $"Quarantined corrupt '{fileName}' to '{backupName}'.", reason);
                    return backupPath;
                }
                catch (IOException) when (File.Exists(backupPath)) { }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { AppLog.Warn(LogCategory, $"Could not delete temporary file '{Path.GetFileName(path)}'.", ex); }
    }

    internal static bool IsRetryableIoFailure(Exception ex)
        => ex is UnauthorizedAccessException || (ex is IOException && ex is not FileNotFoundException && ex is not DirectoryNotFoundException);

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
