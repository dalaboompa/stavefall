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
        "Stavefall backup\r\n" +
        "================\r\n\r\n" +
        "This archive holds your Stavefall song library (Library), practice history (History) and settings (settings.json).\r\n\r\n" +
        "To restore it inside the app, open Settings > Data & About > Restore Backup and choose this archive.\r\n" +
        "To restore it manually, close Stavefall, then copy the contents of this archive into %LOCALAPPDATA%\\Stavefall,\r\n" +
        "replacing the files there. Start Stavefall again.\r\n";

    /// <summary>
    /// Validates a Stavefall backup archive and atomically restores settings, song library, and practice history
    /// into <paramref name="dataRootDirectory"/>. Rejects unrelated archives, path traversal, and zip bombs (&gt; 250 MiB).
    /// </summary>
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
        Directory.CreateDirectory(fullRoot);
        string stagingRoot = Path.Combine(fullRoot, $".restore-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingRoot);

        try
        {
            bool hasSettings = false;
            bool hasLibraryIndex = false;
            bool hasHistoryRuns = false;
            var stagedFiles = new List<(string RelativePath, string StagedPath)>();

            using (var stream = new FileStream(fullZipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
            {
                if (zip.Entries.Count > MaxRestoreEntries)
                {
                    throw new InvalidDataException($"Backup archive contains too many entries ({zip.Entries.Count}).");
                }

                long declaredTotalBytes = 0;
                long actualTotalBytes = 0;
                byte[] copyBuffer = new byte[81920];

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

                    if (entry.Length < 0 || entry.Length > MaxRestoreUncompressedBytes)
                    {
                        throw new InvalidDataException($"Backup entry '{entry.FullName}' exceeds the maximum allowed size.");
                    }

                    declaredTotalBytes += entry.Length;
                    if (declaredTotalBytes > MaxRestoreUncompressedBytes)
                    {
                        throw new InvalidDataException("Backup archive exceeds the maximum allowed uncompressed size (250 MiB).");
                    }

                    if (string.Equals(normalized, "README.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        // Drain bounded bytes to verify no zip bomb hides inside README.txt, without copying it into data root.
                        using Stream readmeStream = entry.Open();
                        DrainBounded(readmeStream, copyBuffer, ref actualTotalBytes);
                        continue;
                    }

                    if (string.Equals(normalized, "settings.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSettings = true;
                        normalized = "settings.json";
                    }
                    else if (string.Equals(normalized, "Library/library.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasLibraryIndex = true;
                        normalized = "Library/library.json";
                    }
                    else if (string.Equals(normalized, "History/runs.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasHistoryRuns = true;
                        normalized = "History/runs.json";
                    }
                    else if (IsTemporaryOrCorruptName(Path.GetFileName(normalized)))
                    {
                        continue;
                    }

                    string stagedTarget = ResolveSafeChildPath(stagingRoot, normalized);
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedTarget)!);

                    using (Stream entryStream = entry.Open())
                    using (var fs = new FileStream(stagedTarget, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        CopyBounded(entryStream, fs, copyBuffer, ref actualTotalBytes);
                        fs.Flush(flushToDisk: true);
                    }

                    stagedFiles.Add((normalized, stagedTarget));
                }
            }

            if (!hasSettings && !hasLibraryIndex && !hasHistoryRuns)
            {
                throw new InvalidDataException("Backup archive does not contain any Stavefall settings, library, or practice history data.");
            }

            int songsCount = 0;
            int runsCount = 0;

            if (hasSettings)
            {
                string stagedSettings = ResolveSafeChildPath(stagingRoot, "settings.json");
                string json = File.ReadAllText(stagedSettings);
                AppSettings? parsed = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings);
                if (parsed is null)
                {
                    throw new InvalidDataException("Backup contains an invalid settings.json payload.");
                }
            }

            if (hasLibraryIndex)
            {
                string stagedLib = ResolveSafeChildPath(stagingRoot, "Library/library.json");
                string json = File.ReadAllText(stagedLib);
                List<LibraryEntry>? parsed = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.ListLibraryEntry);
                if (parsed is null)
                {
                    throw new InvalidDataException("Backup contains an invalid Library/library.json payload.");
                }
                songsCount = parsed.Count;
            }

            if (hasHistoryRuns)
            {
                string stagedRuns = ResolveSafeChildPath(stagingRoot, "History/runs.json");
                string json = File.ReadAllText(stagedRuns);
                List<PracticeRunResult>? parsed = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.ListPracticeRunResult);
                if (parsed is null)
                {
                    throw new InvalidDataException("Backup contains an invalid History/runs.json payload.");
                }
                runsCount = parsed.Count;
            }

            bool settingsRestored = false;
            int restoredSongs = 0;
            int restoredRuns = 0;
            int skippedExisting = 0;

            // Restore non-index Library assets first so library.json never references missing song files.
            foreach ((string rel, string staged) in stagedFiles)
            {
                if (!rel.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rel, "Library/library.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string dest = ResolveSafeChildPath(fullRoot, rel);
                if (!overwriteExisting && File.Exists(dest))
                {
                    skippedExisting++;
                    continue;
                }
                ReplaceFromStagedAtomic(staged, dest);
            }

            if (hasLibraryIndex)
            {
                string stagedLib = ResolveSafeChildPath(stagingRoot, "Library/library.json");
                string destLib = ResolveSafeChildPath(fullRoot, "Library/library.json");
                if (overwriteExisting || !File.Exists(destLib))
                {
                    ReplaceFromStagedAtomic(stagedLib, destLib);
                    restoredSongs = songsCount;
                }
                else
                {
                    skippedExisting++;
                }
            }

            if (hasHistoryRuns)
            {
                string stagedRuns = ResolveSafeChildPath(stagingRoot, "History/runs.json");
                string destRuns = ResolveSafeChildPath(fullRoot, "History/runs.json");
                if (overwriteExisting || !File.Exists(destRuns))
                {
                    ReplaceFromStagedAtomic(stagedRuns, destRuns);
                    restoredRuns = runsCount;
                }
                else
                {
                    skippedExisting++;
                }
            }

            if (hasSettings)
            {
                string stagedSettings = ResolveSafeChildPath(stagingRoot, "settings.json");
                string destSettings = ResolveSafeChildPath(fullRoot, "settings.json");
                if (overwriteExisting || !File.Exists(destSettings))
                {
                    ReplaceFromStagedAtomic(stagedSettings, destSettings);
                    settingsRestored = true;
                }
                else
                {
                    skippedExisting++;
                }
            }

            string? warning = skippedExisting > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Skipped {skippedExisting} existing file(s) because overwrite was disabled.")
                : null;
            return new RestoreResult(restoredSongs, restoredRuns, settingsRestored, warning);
        }
        finally
        {
            TryDeleteDirectoryBestEffort(stagingRoot);
        }
    }

    /// <summary>
    /// Writes a zip backup of the settings file and the library and history folders to <paramref name="destination"/>.
    /// Temporary files left by atomic writes and quarantined corrupt copies are skipped. Returns the number of data files written.
    /// </summary>
    public static int WriteBackup(Stream destination, string settingsFilePath, string libraryDirectory, string historyDirectory)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int count = 0;
        using (var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (File.Exists(settingsFilePath))
            {
                AddFile(zip, settingsFilePath, "settings.json");
                count++;
            }
            count += AddDirectory(zip, libraryDirectory, "Library");
            count += AddDirectory(zip, historyDirectory, "History");
            using var note = new StreamWriter(zip.CreateEntry("README.txt", CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            note.Write(RestoreNote);
        }

        return count;
    }

    /// <summary>
    /// Writes <paramref name="runs"/> as CSV (RFC 4180, invariant culture, UTC times in ISO 8601), one row per run,
    /// oldest first, so a spreadsheet opens it without import settings.
    /// </summary>
    public static void WriteHistoryCsv(TextWriter writer, IEnumerable<PracticeRunResult> runs)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(runs);
        writer.Write("Completed (UTC),Song,Mode,Hand,Section,Tempo %,Accuracy %,Notes,Perfect,Good,OK,Miss,Wrong,Max combo\r\n");
        foreach (PracticeRunResult r in runs.OrderBy(static r => r.CompletedUtc))
        {
            string section = r.IsLoop && r.LoopStartBar is int start && r.LoopEndBar is int end
                ? string.Create(CultureInfo.InvariantCulture, $"Bars {start}-{end}") : "Full song";
            writer.Write(string.Join(',',
                r.CompletedUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Quote(r.SongTitle),
                r.Mode.ToString(),
                r.Hand.ToString(),
                section,
                r.TempoPercent.ToString(CultureInfo.InvariantCulture),
                r.AccuracyPercent.ToString("0.0", CultureInfo.InvariantCulture),
                r.TotalExpectedNotes.ToString(CultureInfo.InvariantCulture),
                r.PerfectCount.ToString(CultureInfo.InvariantCulture),
                r.GoodCount.ToString(CultureInfo.InvariantCulture),
                r.OkCount.ToString(CultureInfo.InvariantCulture),
                r.MissCount.ToString(CultureInfo.InvariantCulture),
                r.WrongNoteCount.ToString(CultureInfo.InvariantCulture),
                r.MaxCombo.ToString(CultureInfo.InvariantCulture)));
            writer.Write("\r\n");
        }
    }

    // Quotes every title and neutralises leading formula characters, so a title such as "=HYPERLINK(...)" stays text in a spreadsheet.
    private static string Quote(string? value)
    {
        string text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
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
            string name = Path.GetFileName(file);
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.Contains(".corrupt.", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.'))
            {
                continue;
            }
            string relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            AddFile(zip, file, entryPrefix + "/" + relative);
            count++;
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
            string seg = segments[i];
            if (seg == ".." || seg == ".")
            {
                throw new InvalidDataException($"Backup archive contains an unsafe path traversal entry '{fullName}'.");
            }
            if (seg.Length == 0 && i < segments.Length - 1)
            {
                throw new InvalidDataException($"Backup archive contains a malformed entry path '{fullName}'.");
            }
        }

        return normalized;
    }

    private static bool IsAllowedBackupEntry(string normalized)
        => string.Equals(normalized, "settings.json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "README.txt", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("History/", StringComparison.OrdinalIgnoreCase);

    private static bool IsTemporaryOrCorruptName(string fileName)
        => fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".corrupt.", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith('.');

    private static string ResolveSafeChildPath(string rootDirectory, string relativeNormalizedPath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(fullRoot, relativeNormalizedPath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Backup entry '{relativeNormalizedPath}' escapes the target directory.");
        }
        return combined;
    }

    private static void DrainBounded(Stream source, byte[] buffer, ref long totalBytes)
    {
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalBytes += read;
            if (totalBytes > MaxRestoreUncompressedBytes)
            {
                throw new InvalidDataException("Backup archive exceeds the maximum allowed uncompressed size (250 MiB).");
            }
        }
    }

    private static void CopyBounded(Stream source, Stream destination, byte[] buffer, ref long totalBytes)
    {
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalBytes += read;
            if (totalBytes > MaxRestoreUncompressedBytes)
            {
                throw new InvalidDataException("Backup archive exceeds the maximum allowed uncompressed size (250 MiB).");
            }
            destination.Write(buffer, 0, read);
        }
    }

    private static void ReplaceFromStagedAtomic(string stagedPath, string destinationPath)
    {
        string destDir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(destDir);
        string tempPath = Path.Combine(destDir, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp"));
        try
        {
            using (var src = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }
            AtomicFileHelper.ReplaceWithRetry(tempPath, destinationPath);
        }
        finally
        {
            AtomicFileHelper.TryDeleteFileBestEffort(tempPath);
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
