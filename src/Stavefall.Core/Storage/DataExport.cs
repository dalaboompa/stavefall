using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Stavefall.Core.Models;

namespace Stavefall.Core.Storage;

/// <summary>Summary returned by <see cref="DataExport.RestoreDataBackup"/>.</summary>
public sealed record RestoreResult(int SongsRestored, int RunsRestored, bool SettingsRestored, string? Warning = null);

/// <summary>Writes and restores user data out of Stavefall: a zip backup of everything, or practice history as CSV.</summary>
public static class DataExport
{
    /// <summary>Maximum permitted uncompressed payload size when validating a backup archive (250 MiB).</summary>
    public const long MaxRestoreUncompressedBytes = 250L * 1024 * 1024;
    private const int MaxRestoreEntries = 10_000;
    private const long MaxSettingsJsonBytes = 1L * 1024 * 1024;
    private const long MaxLibraryJsonBytes = 16L * 1024 * 1024;
    private const long MaxRunsJsonBytes = 32L * 1024 * 1024;

    /// <summary>The note placed in every backup that explains how to restore it.</summary>
    public const string RestoreNote =
        "Stavefall backup\r\n================\r\n\r\n" +
        "This archive holds your Stavefall song library (Library), practice history (History) and settings (settings.json).\r\n\r\n" +
        "To restore it inside the app, open Settings > Data & About > Restore Backup and choose this archive.\r\n" +
        "To restore it manually, close Stavefall, then copy the contents of this archive into your Stavefall data folder,\r\n" +
        "replacing the files there:\r\n" +
        "- Portable / unpackaged install: %LOCALAPPDATA%\\Stavefall\r\n" +
        "- Microsoft Store (MSIX) install: %LOCALAPPDATA%\\Packages\\<PackageFamilyName>\\LocalCache\\Local\\Stavefall\r\n" +
        "Start Stavefall again.\r\n";

    /// <summary>Validates a Stavefall backup archive and atomically restores settings, song library, and practice history into <paramref name="dataRootDirectory"/>.</summary>
    public static RestoreResult RestoreDataBackup(string zipPath, string dataRootDirectory, bool overwriteExisting = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRootDirectory);

        string fullZipPath = Path.GetFullPath(zipPath);
        if (!File.Exists(fullZipPath))
        {
            throw new FileNotFoundException("Backup archive was not found.", fullZipPath);
        }

        string fullRoot = Path.GetFullPath(dataRootDirectory);
        string stagingRoot = Path.Combine(fullRoot, $".restore-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);

        byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            bool hasSettings = false, hasLibraryIndex = false, hasHistoryRuns = false;
            var stagedFiles = new List<(string RelativePath, string StagedPath)>();
            var restoredLibraryRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenEntryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var stream = new FileStream(fullZipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
            {
                if (zip.Entries.Count > MaxRestoreEntries)
                {
                    throw new InvalidDataException($"Backup archive contains too many entries ({zip.Entries.Count}).");
                }
                long declaredTotal = 0, actualTotal = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string normalized = NormalizeAndValidateEntryPath(entry.FullName);
                    if (normalized.EndsWith('/'))
                    {
                        continue;
                    }
                    if (!seenEntryPaths.Add(normalized))
                    {
                        throw new InvalidDataException($"Backup archive contains duplicate entry '{entry.FullName}'.");
                    }
                    if (!IsAllowedBackupEntry(normalized))
                    {
                        throw new InvalidDataException($"Archive contains unexpected entry '{entry.FullName}' and is not a valid Stavefall backup.");
                    }
                    if (entry.Length < 0 || entry.Length > MaxRestoreUncompressedBytes || (declaredTotal += entry.Length) > MaxRestoreUncompressedBytes)
                    {
                        throw new InvalidDataException("Backup archive exceeds the maximum allowed uncompressed size (250 MiB).");
                    }
                    if (string.Equals(normalized, "README.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        using Stream rs = entry.Open();
                        CopyBounded(rs, null, copyBuffer, MaxSettingsJsonBytes, ref actualTotal);
                        continue;
                    }

                    long maxEntryBytes = MaxRestoreUncompressedBytes;
                    if (string.Equals(normalized, "settings.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSettings = true;
                        normalized = "settings.json";
                        maxEntryBytes = MaxSettingsJsonBytes;
                    }
                    else if (string.Equals(normalized, "Library/library.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasLibraryIndex = true;
                        normalized = "Library/library.json";
                        maxEntryBytes = MaxLibraryJsonBytes;
                    }
                    else if (string.Equals(normalized, "History/runs.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasHistoryRuns = true;
                        normalized = "History/runs.json";
                        maxEntryBytes = MaxRunsJsonBytes;
                    }
                    else if (IsTemporaryOrCorruptName(Path.GetFileName(normalized)))
                    {
                        continue;
                    }

                    if (entry.Length > maxEntryBytes)
                    {
                        throw new InvalidDataException($"Backup entry '{normalized}' exceeds the maximum allowed size ({maxEntryBytes:N0} bytes).");
                    }

                    string stagedTarget = ResolveSafeChildPath(stagingRoot, normalized);
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedTarget)!);
                    using (Stream entryStream = entry.Open())
                    using (var fs = new FileStream(stagedTarget, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536))
                    {
                        CopyBounded(entryStream, fs, copyBuffer, maxEntryBytes, ref actualTotal);
                        fs.Flush(flushToDisk: true);
                    }

                    stagedFiles.Add((normalized, stagedTarget));
                    if (normalized.StartsWith("Library/", StringComparison.OrdinalIgnoreCase))
                    {
                        restoredLibraryRelPaths.Add(normalized["Library/".Length..]);
                    }
                }
            }

            if (!hasSettings && !hasLibraryIndex && !hasHistoryRuns)
            {
                throw new InvalidDataException("Backup archive does not contain any Stavefall settings, library, or practice history data.");
            }
            if (hasSettings)
            {
                using var fs = new FileStream(ResolveSafeChildPath(stagingRoot, "settings.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (JsonSerializer.Deserialize(fs, StavefallJsonContext.Default.AppSettings) is null)
                {
                    throw new InvalidDataException("Backup contains an invalid settings.json payload.");
                }
            }
            int songsCount = 0;
            if (hasLibraryIndex)
            {
                using var fs = new FileStream(ResolveSafeChildPath(stagingRoot, "Library/library.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                List<LibraryEntry> parsedEntries = JsonSerializer.Deserialize(fs, StavefallJsonContext.Default.ListLibraryEntry)
                    ?? throw new InvalidDataException("Backup contains an invalid Library/library.json payload.");
                for (int i = 0; i < parsedEntries.Count; i++)
                {
                    if (!LibraryService.IsValidEntry(parsedEntries[i]))
                    {
                        throw new InvalidDataException("Backup contains an invalid entry in Library/library.json.");
                    }
                }
                songsCount = parsedEntries.Count;
            }
            int runsCount = 0;
            if (hasHistoryRuns)
            {
                using var fs = new FileStream(ResolveSafeChildPath(stagingRoot, "History/runs.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
                List<PracticeRunResult> parsedRuns = JsonSerializer.Deserialize(fs, StavefallJsonContext.Default.ListPracticeRunResult)
                    ?? throw new InvalidDataException("Backup contains an invalid History/runs.json payload.");
                for (int i = 0; i < parsedRuns.Count; i++)
                {
                    if (!RunHistoryStore.IsValidRun(parsedRuns[i]))
                    {
                        throw new InvalidDataException("Backup contains an invalid entry in History/runs.json.");
                    }
                }
                runsCount = parsedRuns.Count;
            }

            string settingsDest = ResolveSafeChildPath(fullRoot, "settings.json");
            string libraryDest = ResolveSafeChildPath(fullRoot, "Library/library.json");
            string runsDest = ResolveSafeChildPath(fullRoot, "History/runs.json");
            return StoragePathCoordinator.ExecuteMultiSync([settingsDest, libraryDest, runsDest], () =>
                CommitStagedRestoreCore(
                    fullRoot, stagingRoot, stagedFiles, restoredLibraryRelPaths,
                    hasSettings, hasLibraryIndex, hasHistoryRuns, songsCount, runsCount, overwriteExisting));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
            TryDeleteDirectoryBestEffort(stagingRoot);
        }
    }

    private static RestoreResult CommitStagedRestoreCore(
        string fullRoot, string stagingRoot, List<(string RelativePath, string StagedPath)> stagedFiles,
        HashSet<string> restoredLibraryRelPaths, bool hasSettings, bool hasLibraryIndex, bool hasHistoryRuns,
        int songsCount, int runsCount, bool overwriteExisting)
    {
        int skipped = 0;
        foreach ((string rel, string staged) in stagedFiles)
        {
            if (rel.StartsWith("Library/", StringComparison.OrdinalIgnoreCase) && !string.Equals(rel, "Library/library.json", StringComparison.OrdinalIgnoreCase))
            {
                _ = MoveStagedFile(staged, ResolveSafeChildPath(fullRoot, rel), overwriteExisting, ref skipped);
            }
        }

        string rollbackRoot = Path.Combine(stagingRoot, ".rollback");
        var committedCritical = new List<(string DestPath, string? BackupPath)>(3);

        bool CommitRoot(bool present, string rel)
        {
            if (!present)
            {
                return false;
            }
            string dest = ResolveSafeChildPath(fullRoot, rel);
            if (!overwriteExisting && File.Exists(dest))
            {
                skipped++;
                return false;
            }
            string? backupPath = null;
            if (File.Exists(dest))
            {
                backupPath = ResolveSafeChildPath(rollbackRoot, rel);
                AtomicFileHelper.CopyFileAtomic(dest, backupPath);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            AtomicFileHelper.ReplaceWithRetry(ResolveSafeChildPath(stagingRoot, rel), dest);
            committedCritical.Add((dest, backupPath));
            StoragePathCoordinator.InvalidateIfPresent(dest);
            return true;
        }

        bool libCommitted, runsCommitted, settingsRestored;
        try
        {
            libCommitted = CommitRoot(hasLibraryIndex, "Library/library.json");
            runsCommitted = CommitRoot(hasHistoryRuns, "History/runs.json");
            settingsRestored = CommitRoot(hasSettings, "settings.json");
        }
        catch
        {
            for (int i = committedCritical.Count - 1; i >= 0; i--)
            {
                (string destPath, string? backupPath) = committedCritical[i];
                try
                {
                    if (backupPath is not null && File.Exists(backupPath))
                    {
                        AtomicFileHelper.CopyFileAtomic(backupPath, destPath);
                    }
                    else
                    {
                        AtomicFileHelper.TryDeleteFileBestEffort(destPath);
                    }
                    StoragePathCoordinator.InvalidateIfPresent(destPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            throw;
        }

        if (libCommitted && overwriteExisting)
        {
            CleanupOrphanLibraryAssets(ResolveSafeChildPath(fullRoot, "Library"), restoredLibraryRelPaths);
        }

        string? warning = skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $"Skipped {skipped} existing file(s) because overwrite was disabled.") : null;
        return new RestoreResult(libCommitted ? songsCount : 0, runsCommitted ? runsCount : 0, settingsRestored, warning);
    }

    /// <summary>Writes a zip backup of the settings file and the library and history folders to <paramref name="destination"/>.</summary>
    public static int WriteBackup(Stream destination, string settingsFilePath, string libraryDirectory, string historyDirectory)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int count = 0;
        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        if (File.Exists(settingsFilePath))
        {
            AddFile(zip, settingsFilePath, "settings.json");
            count++;
        }
        count += AddDirectory(zip, libraryDirectory, "Library") + AddDirectory(zip, historyDirectory, "History");
        using var note = new StreamWriter(zip.CreateEntry("README.txt", CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        note.Write(RestoreNote);
        return count;
    }

    /// <summary>Writes <paramref name="runs"/> as CSV (RFC 4180, invariant culture, UTC times in ISO 8601), one row per run, oldest first.</summary>
    public static void WriteHistoryCsv(TextWriter writer, IEnumerable<PracticeRunResult> runs)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(runs);
        writer.Write("Completed (UTC),Song,Mode,Hand,Section,Tempo %,Accuracy %,Notes,Perfect,Good,OK,Miss,Wrong,Max combo\r\n");

        var list = runs is ICollection<PracticeRunResult> col ? new List<(PracticeRunResult Run, int Order)>(col.Count) : [];
        int order = 0;
        foreach (PracticeRunResult r in runs)
        {
            list.Add((r, order++));
        }
        if (list.Count == 0)
        {
            return;
        }
        if (list.Count > 1)
        {
            list.Sort(static (a, b) => a.Run.CompletedUtc.CompareTo(b.Run.CompletedUtc) is int cmp && cmp != 0 ? cmp : a.Order.CompareTo(b.Order));
        }

        Span<char> row = stackalloc char[512];
        for (int i = 0; i < list.Count; i++)
        {
            PracticeRunResult r = list[i].Run;
            int pos = 0;
            AppendSpan(r.CompletedUtc.ToUniversalTime(), "yyyy-MM-dd'T'HH:mm:ss'Z'", row, ref pos);
            row[pos++] = ',';
            AppendQuoted(writer, r.SongTitle, row, ref pos);
            row[pos++] = ',';
            AppendText(r.Mode.ToString(), row, ref pos);
            row[pos++] = ',';
            AppendText(r.Hand.ToString(), row, ref pos);
            row[pos++] = ',';
            if (r.IsLoop && r.LoopStartBar is int start && r.LoopEndBar is int end)
            {
                AppendText("Bars ", row, ref pos);
                AppendSpan(start, default, row, ref pos);
                row[pos++] = '-';
                AppendSpan(end, default, row, ref pos);
            }
            else
            {
                AppendText("Full song", row, ref pos);
            }
            AppendComma(r.TempoPercent, default, row, ref pos);
            AppendComma(r.AccuracyPercent, "0.0", row, ref pos);
            AppendComma(r.TotalExpectedNotes, default, row, ref pos);
            AppendComma(r.PerfectCount, default, row, ref pos);
            AppendComma(r.GoodCount, default, row, ref pos);
            AppendComma(r.OkCount, default, row, ref pos);
            AppendComma(r.MissCount, default, row, ref pos);
            AppendComma(r.WrongNoteCount, default, row, ref pos);
            AppendComma(r.MaxCombo, default, row, ref pos);
            row[pos++] = '\r';
            row[pos++] = '\n';
            writer.Write(row[..pos]);
        }
    }

    private static void AppendComma<T>(T value, ReadOnlySpan<char> format, Span<char> buf, ref int pos) where T : ISpanFormattable
    {
        buf[pos++] = ',';
        AppendSpan(value, format, buf, ref pos);
    }
    private static void AppendSpan<T>(T value, ReadOnlySpan<char> format, Span<char> buf, ref int pos) where T : ISpanFormattable
    {
        if (value.TryFormat(buf[pos..], out int w, format, CultureInfo.InvariantCulture))
        {
            pos += w;
        }
    }
    private static void AppendText(ReadOnlySpan<char> text, Span<char> buf, ref int pos)
    {
        text.CopyTo(buf[pos..]);
        pos += text.Length;
    }

    // Quotes every title, neutralizes formula triggers (even after leading whitespace/BOM), and flattens embedded CR/LF/NUL so titles stay single-line plain text in spreadsheets.
    private static void AppendQuoted(TextWriter writer, string? value, Span<char> buf, ref int pos)
    {
        bool flushDirect = value is { Length: > 120 };
        if (flushDirect)
        {
            writer.Write(buf[..pos]);
            pos = 0;
            writer.Write('"');
        }
        else
        {
            buf[pos++] = '"';
        }
        if (!string.IsNullOrEmpty(value))
        {
            ReadOnlySpan<char> span = value.AsSpan();
            if (NeedsSpreadsheetFormulaPrefix(span))
            {
                if (flushDirect)
                {
                    writer.Write('\'');
                }
                else
                {
                    buf[pos++] = '\'';
                }
            }
            for (int i = 0; i < span.Length; i++)
            {
                char ch = span[i];
                if (ch is '\r' or '\n' or '\0')
                {
                    ch = ' ';
                }
                if (ch == '"')
                {
                    if (flushDirect)
                    {
                        writer.Write("\"\"");
                    }
                    else
                    {
                        buf[pos++] = '"';
                        buf[pos++] = '"';
                    }
                }
                else if (flushDirect)
                {
                    writer.Write(ch);
                }
                else
                {
                    buf[pos++] = ch;
                }
            }
        }
        if (flushDirect)
        {
            writer.Write('"');
        }
        else
        {
            buf[pos++] = '"';
        }
    }

    private static bool NeedsSpreadsheetFormulaPrefix(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }
        if (span[0] is '\t' or '\r' or '\n')
        {
            return true;
        }
        int i = 0;
        while (i < span.Length && (char.IsWhiteSpace(span[i]) || span[i] == '\uFEFF'))
        {
            i++;
        }
        return i < span.Length && span[i] is '=' or '+' or '-' or '@';
    }

    private static int AddDirectory(ZipArchive zip, string directory, string entryPrefix)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string fileName = Path.GetFileName(file);
            string entryName = entryPrefix + "/" + Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (!IsTemporaryOrCorruptName(fileName) && IsAllowedBackupEntry(entryName))
            {
                AddFile(zip, file, entryName);
                count++;
            }
        }
        return count;
    }

    private static void AddFile(ZipArchive zip, string path, string entryName)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = File.GetLastWriteTime(path);
        using Stream target = entry.Open();
        source.CopyTo(target);
    }

    private static string NormalizeAndValidateEntryPath(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName) || fullName.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidDataException("Backup archive contains an empty or invalid entry path.");
        }
        string normalized = fullName.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Backup archive contains an unsafe rooted entry path '{fullName}'.");
        }
        string[] segments = normalized.Split('/', StringSplitOptions.None);
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] is ".." or "." || (segments[i].Length == 0 && i < segments.Length - 1))
            {
                throw new InvalidDataException($"Backup archive contains an unsafe entry path '{fullName}'.");
            }
        }
        return normalized;
    }

    private static bool IsAllowedBackupEntry(string normalized)
    {
        if (string.Equals(normalized, "settings.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "README.txt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "History/runs.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Library/library.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string fileName = Path.GetFileName(normalized);
        if (normalized.StartsWith("Library/Fingerings/", StringComparison.OrdinalIgnoreCase))
        {
            return (fileName.EndsWith(".fingerings.json", StringComparison.OrdinalIgnoreCase) && !LibraryService.IsWindowsReservedDeviceName(fileName))
                || IsTemporaryOrCorruptName(fileName);
        }
        return normalized.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            && (LibraryService.IsSafeLibraryFileName(fileName) || IsTemporaryOrCorruptName(fileName));
    }

    private static bool IsAllowedSongExtension(string ext) => LibraryService.IsSupportedSongExtension(ext);

    private static bool IsTemporaryOrCorruptName(string fileName)
        => fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || fileName.Contains(".corrupt.", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith('.');

    private static string ResolveSafeChildPath(string rootDirectory, string relativeNormalizedPath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, relativeNormalizedPath.Replace('/', Path.DirectorySeparatorChar)));
        return combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ? combined : throw new InvalidDataException($"Backup entry '{relativeNormalizedPath}' escapes the target directory.");
    }

    private static void CopyBounded(Stream source, Stream? destination, byte[] buffer, long maxEntryBytes, ref long totalBytes)
    {
        long entryBytes = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if ((entryBytes += read) > maxEntryBytes)
            {
                throw new InvalidDataException($"Backup archive entry exceeds the maximum allowed size ({maxEntryBytes:N0} bytes).");
            }
            if ((totalBytes += read) > MaxRestoreUncompressedBytes)
            {
                throw new InvalidDataException("Backup archive exceeds the maximum allowed uncompressed size (250 MiB).");
            }
            destination?.Write(buffer, 0, read);
        }
    }

    private static bool MoveStagedFile(string stagedPath, string destinationPath, bool overwriteExisting, ref int skippedExisting)
    {
        if (!overwriteExisting && File.Exists(destinationPath))
        {
            skippedExisting++;
            return false;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        AtomicFileHelper.ReplaceWithRetry(stagedPath, destinationPath);
        return true;
    }

    private static void CleanupOrphanLibraryAssets(string libraryRoot, HashSet<string> restoredLibraryRelPaths)
    {
        if (!Directory.Exists(libraryRoot))
        {
            return;
        }
        try
        {
            foreach (string file in Directory.EnumerateFiles(libraryRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(libraryRoot, file).Replace('\\', '/');
                if (string.Equals(rel, "library.json", StringComparison.OrdinalIgnoreCase) || restoredLibraryRelPaths.Contains(rel))
                {
                    continue;
                }
                string fileName = Path.GetFileName(file);
                if (IsAllowedSongExtension(Path.GetExtension(fileName)) || fileName.EndsWith(".fingerings.json", StringComparison.OrdinalIgnoreCase))
                {
                    AtomicFileHelper.TryDeleteFileBestEffort(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectoryBestEffort(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }
    }
}
