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

    /// <summary>The note placed in every backup that explains how to restore it.</summary>
    public const string RestoreNote =
        "Stavefall backup\r\n================\r\n\r\n" +
        "This archive holds your Stavefall song library (Library), practice history (History) and settings (settings.json).\r\n\r\n" +
        "To restore it inside the app, open Settings > Data & About > Restore Backup and choose this archive.\r\n" +
        "To restore it manually, close Stavefall, then copy the contents of this archive into %LOCALAPPDATA%\\Stavefall,\r\n" +
        "replacing the files there. Start Stavefall again.\r\n";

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
                        CopyBounded(rs, null, copyBuffer, ref actualTotal);
                        continue;
                    }

                    bool isCritical = false;
                    if (string.Equals(normalized, "settings.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSettings = isCritical = true;
                        normalized = "settings.json";
                    }
                    else if (string.Equals(normalized, "Library/library.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasLibraryIndex = isCritical = true;
                        normalized = "Library/library.json";
                    }
                    else if (string.Equals(normalized, "History/runs.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasHistoryRuns = isCritical = true;
                        normalized = "History/runs.json";
                    }
                    else if (IsTemporaryOrCorruptName(Path.GetFileName(normalized)))
                    {
                        continue;
                    }

                    string stagedTarget = ResolveSafeChildPath(stagingRoot, normalized);
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedTarget)!);
                    using (Stream entryStream = entry.Open())
                    using (var fs = new FileStream(stagedTarget, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536))
                    {
                        CopyBounded(entryStream, fs, copyBuffer, ref actualTotal);
                        if (isCritical)
                        {
                            fs.Flush(flushToDisk: true);
                        }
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
            if (hasSettings && JsonSerializer.Deserialize(File.ReadAllText(ResolveSafeChildPath(stagingRoot, "settings.json")), StavefallJsonContext.Default.AppSettings) is null)
            {
                throw new InvalidDataException("Backup contains an invalid settings.json payload.");
            }
            int songsCount = hasLibraryIndex
                ? (JsonSerializer.Deserialize(File.ReadAllText(ResolveSafeChildPath(stagingRoot, "Library/library.json")), StavefallJsonContext.Default.ListLibraryEntry) ?? throw new InvalidDataException("Backup contains an invalid Library/library.json payload.")).Count
                : 0;
            int runsCount = hasHistoryRuns
                ? (JsonSerializer.Deserialize(File.ReadAllText(ResolveSafeChildPath(stagingRoot, "History/runs.json")), StavefallJsonContext.Default.ListPracticeRunResult) ?? throw new InvalidDataException("Backup contains an invalid History/runs.json payload.")).Count
                : 0;

            int skipped = 0;
            foreach ((string rel, string staged) in stagedFiles)
            {
                if (rel.StartsWith("Library/", StringComparison.OrdinalIgnoreCase) && !string.Equals(rel, "Library/library.json", StringComparison.OrdinalIgnoreCase))
                {
                    _ = MoveStagedFile(staged, ResolveSafeChildPath(fullRoot, rel), overwriteExisting, ref skipped);
                }
            }

            bool CommitRoot(bool present, string rel)
            {
                if (!present)
                {
                    return false;
                }
                string dest = ResolveSafeChildPath(fullRoot, rel);
                if (!MoveStagedFile(ResolveSafeChildPath(stagingRoot, rel), dest, overwriteExisting, ref skipped))
                {
                    return false;
                }
                StoragePathCoordinator.InvalidateIfPresent(dest);
                return true;
            }

            bool libCommitted = CommitRoot(hasLibraryIndex, "Library/library.json");
            if (libCommitted && overwriteExisting)
            {
                CleanupOrphanLibraryAssets(ResolveSafeChildPath(fullRoot, "Library"), restoredLibraryRelPaths);
            }
            bool runsCommitted = CommitRoot(hasHistoryRuns, "History/runs.json");
            bool settingsRestored = CommitRoot(hasSettings, "settings.json");

            string? warning = skipped > 0 ? string.Create(CultureInfo.InvariantCulture, $"Skipped {skipped} existing file(s) because overwrite was disabled.") : null;
            return new RestoreResult(libCommitted ? songsCount : 0, runsCommitted ? runsCount : 0, settingsRestored, warning);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
            TryDeleteDirectoryBestEffort(stagingRoot);
        }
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

    // Quotes every title and neutralizes leading formula characters (=, +, -, @, tab, CR, LF) so titles stay plain text in spreadsheets.
    private static void AppendQuoted(TextWriter writer, string? value, Span<char> buf, ref int pos)
    {
        bool flushDirect = value is { Length: > 150 };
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
            if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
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
            ReadOnlySpan<char> span = value.AsSpan();
            int q;
            while ((q = span.IndexOf('"')) >= 0)
            {
                if (flushDirect)
                {
                    writer.Write(span[..q]);
                    writer.Write("\"\"");
                }
                else
                {
                    span[..q].CopyTo(buf[pos..]);
                    pos += q;
                    buf[pos++] = '"';
                    buf[pos++] = '"';
                }
                span = span[(q + 1)..];
            }
            if (flushDirect)
            {
                writer.Write(span);
            }
            else
            {
                span.CopyTo(buf[pos..]);
                pos += span.Length;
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

    private static int AddDirectory(ZipArchive zip, string directory, string entryPrefix)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (!IsTemporaryOrCorruptName(Path.GetFileName(file)))
            {
                AddFile(zip, file, entryPrefix + "/" + Path.GetRelativePath(directory, file).Replace('\\', '/'));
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
            return fileName.EndsWith(".fingerings.json", StringComparison.OrdinalIgnoreCase) || IsTemporaryOrCorruptName(fileName);
        }
        return normalized.StartsWith("Library/", StringComparison.OrdinalIgnoreCase) && (IsAllowedSongExtension(Path.GetExtension(fileName)) || IsTemporaryOrCorruptName(fileName));
    }

    private static bool IsAllowedSongExtension(string ext)
        => ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".musicxml", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mxl", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xml", StringComparison.OrdinalIgnoreCase);

    private static bool IsTemporaryOrCorruptName(string fileName)
        => fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || fileName.Contains(".corrupt.", StringComparison.OrdinalIgnoreCase) || fileName.StartsWith('.');

    private static string ResolveSafeChildPath(string rootDirectory, string relativeNormalizedPath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, relativeNormalizedPath.Replace('/', Path.DirectorySeparatorChar)));
        return combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ? combined : throw new InvalidDataException($"Backup entry '{relativeNormalizedPath}' escapes the target directory.");
    }

    private static void CopyBounded(Stream source, Stream? destination, byte[] buffer, ref long totalBytes)
    {
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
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
