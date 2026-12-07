using System.IO.Compression;
using Stavefall.App.Diagnostics;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>Backup, CSV export and the one-time crash notice.</summary>
public sealed class DataExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "stavefall-export-" + Guid.NewGuid().ToString("N"));

    public DataExportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Backup_HoldsSettingsLibraryAndHistory_ButNotTemporaryOrQuarantinedFiles()
    {
        string library = Directory.CreateDirectory(Path.Combine(_root, "Library")).FullName;
        string history = Directory.CreateDirectory(Path.Combine(_root, "History")).FullName;
        Directory.CreateDirectory(Path.Combine(library, "songs"));
        File.WriteAllText(Path.Combine(_root, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(library, "library.json"), "[]");
        File.WriteAllBytes(Path.Combine(library, "songs", "a.mid"), [0x4D, 0x54, 0x68, 0x64]);
        File.WriteAllText(Path.Combine(library, "library.json.0123abcd.tmp"), "partial");
        File.WriteAllText(Path.Combine(history, "runs.json"), "[]");
        File.WriteAllText(Path.Combine(history, "runs.json.corrupt.20260101.bak"), "broken");

        using var buffer = new MemoryStream();
        int count = DataExport.WriteBackup(buffer, Path.Combine(_root, "settings.json"), library, history);

        buffer.Position = 0;
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        string[] names = zip.Entries.Select(static e => e.FullName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(4, count);
        Assert.Equal(["History/runs.json", "Library/library.json", "Library/songs/a.mid", "README.txt", "settings.json"], names);
        using var reader = new StreamReader(zip.GetEntry("README.txt")!.Open());
        Assert.Contains("%LOCALAPPDATA%\\Stavefall", reader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void Backup_WithNoDataYet_StillWritesTheRestoreNote()
    {
        using var buffer = new MemoryStream();
        Assert.Equal(0, DataExport.WriteBackup(buffer, Path.Combine(_root, "missing.json"), Path.Combine(_root, "nope"), Path.Combine(_root, "none")));
        buffer.Position = 0;
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        Assert.Equal("README.txt", Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public void RestoreDataBackup_RoundTripRestoresSettingsLibraryAndHistory()
    {
        string sourceRoot = Path.Combine(_root, "src");
        string library = Directory.CreateDirectory(Path.Combine(sourceRoot, "Library")).FullName;
        string history = Directory.CreateDirectory(Path.Combine(sourceRoot, "History")).FullName;
        Directory.CreateDirectory(Path.Combine(library, "songs"));
        File.WriteAllText(Path.Combine(sourceRoot, "settings.json"), "{\"TempoPercent\":90}");
        File.WriteAllText(Path.Combine(library, "library.json"), "[]");
        byte[] midiPayload = [0x4D, 0x54, 0x68, 0x64, 0x00, 0x00, 0x00, 0x06];
        File.WriteAllBytes(Path.Combine(library, "songs", "a.mid"), midiPayload);
        File.WriteAllText(Path.Combine(history, "runs.json"), "[]");

        string zipPath = Path.Combine(_root, "backup.zip");
        using (FileStream fs = File.Create(zipPath))
        {
            Assert.Equal(4, DataExport.WriteBackup(fs, Path.Combine(sourceRoot, "settings.json"), library, history));
        }

        string destRoot = Path.Combine(_root, "dest");
        RestoreResult result = DataExport.RestoreDataBackup(zipPath, destRoot, overwriteExisting: true);

        Assert.Equal(0, result.SongsRestored);
        Assert.Equal(0, result.RunsRestored);
        Assert.True(result.SettingsRestored);
        Assert.Equal("{\"TempoPercent\":90}", File.ReadAllText(Path.Combine(destRoot, "settings.json")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(destRoot, "Library", "library.json")));
        Assert.Equal(midiPayload, File.ReadAllBytes(Path.Combine(destRoot, "Library", "songs", "a.mid")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(destRoot, "History", "runs.json")));
    }

    [Fact]
    public void HistoryCsv_IsOldestFirst_InvariantAndSafeForSpreadsheets()
    {
        var bars = new Dictionary<int, int>();
        PracticeRunResult later = new("b", "s1", "Für Elise, \"easy\"", new DateTime(2026, 3, 2, 9, 30, 0, DateTimeKind.Utc), PracticeMode.Wait, PracticeHand.Right,
            true, 3, 6, 80, 87.26, 40, 20, 10, 5, 5, 2, 12, bars);
        PracticeRunResult earlier = new("a", "s2", "=HYPERLINK(\"x\")", new DateTime(2026, 3, 1, 18, 0, 0, DateTimeKind.Utc), PracticeMode.PlayAlong, PracticeHand.Both,
            false, null, null, 100, 100.0, 10, 10, 0, 0, 0, 0, 10, bars);

        using var writer = new StringWriter();
        DataExport.WriteHistoryCsv(writer, [later, earlier]);
        string[] lines = writer.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.StartsWith("Completed (UTC),Song,Mode,Hand,Section,Tempo %,Accuracy %", lines[0], StringComparison.Ordinal);
        Assert.Equal("2026-03-01T18:00:00Z,\"'=HYPERLINK(\"\"x\"\")\",PlayAlong,Both,Full song,100,100.0,10,10,0,0,0,0,10", lines[1]);
        Assert.Equal("2026-03-02T09:30:00Z,\"Für Elise, \"\"easy\"\"\",Wait,Right,Bars 3-6,80,87.3,40,20,10,5,5,2,12", lines[2]);
    }

    [Fact]
    public void CrashNotice_ShowsOncePerCrash()
    {
        string logs = Directory.CreateDirectory(Path.Combine(_root, "logs")).FullName;
        Assert.Null(CrashReporter.TakeNewestUnseenCrash(logs));
        Assert.Null(CrashReporter.TakeNewestUnseenCrash(Path.Combine(_root, "absent")));

        string first = Path.Combine(logs, "crash-20260301-100000-000-42.log");
        File.WriteAllText(first, "report");
        File.SetLastWriteTimeUtc(first, new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc), CrashReporter.TakeNewestUnseenCrash(logs));
        Assert.Null(CrashReporter.TakeNewestUnseenCrash(logs));

        string second = Path.Combine(logs, "crash-20260302-100000-000-43.log");
        File.WriteAllText(second, "report");
        File.SetLastWriteTimeUtc(second, new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc), CrashReporter.TakeNewestUnseenCrash(logs));
        Assert.Null(CrashReporter.TakeNewestUnseenCrash(logs));
    }
}
