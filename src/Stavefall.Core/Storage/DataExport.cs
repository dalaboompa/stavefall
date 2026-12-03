using System.Globalization;
using System.IO.Compression;
using System.Text;
using Stavefall.Core.Models;

namespace Stavefall.Core.Storage;

/// <summary>Writes user data out of Stavefall: a zip backup of everything, or practice history as CSV.</summary>
public static class DataExport
{
    /// <summary>The note placed in every backup that explains how to restore it.</summary>
    public const string RestoreNote =
        "Stavefall backup\r\n" +
        "================\r\n\r\n" +
        "This archive holds your Stavefall song library (Library), practice history (History) and settings (settings.json).\r\n\r\n" +
        "To restore it, close Stavefall, then copy the contents of this archive into %LOCALAPPDATA%\\Stavefall,\r\n" +
        "replacing the files there. Start Stavefall again.\r\n";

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
}
