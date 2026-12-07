using System.IO.Compression;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Settings &gt; About backs up and restores all user data; Progress exports practice history as CSV.</summary>
public sealed class DataExportTests
{
    [Fact]
    public void BackupAndCsvExport_AreReachable_AndContainTheUsersData()
    {
        using var harness = new E2EAppHarness("data_export");
        harness.ImportSample("c_major_scale.mid");

        var settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "BackupDataButton"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "RestoreBackupButton"));

        var progressXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "ProgressView.xaml"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(progressXaml, "ExportCsvButton"));

        string backupZipPath = harness.TempDir.GetPath("backup.zip");
        using (var zipFile = File.Create(backupZipPath))
        {
            Assert.True(harness.ViewModel.WriteDataBackup(zipFile) >= 2);
        }

        using (var zip = ZipFile.OpenRead(backupZipPath))
        {
            Assert.Contains(zip.Entries, static e => e.FullName.StartsWith("Library/", StringComparison.Ordinal));
            Assert.Contains(zip.Entries, static e => e.FullName == "settings.json");
        }

        // Remove the imported song, then verify off-UI-thread restore recovers it cleanly.
        Assert.True(harness.ViewModel.Library.Songs.Count > 0);
        harness.LibraryService.Remove(harness.ViewModel.Library.Songs[0].Id);
        Assert.Empty(harness.LibraryService.GetAll());

        RestoreResult restore = DataExport.RestoreDataBackup(backupZipPath, harness.TempDir.RootPath, overwriteExisting: true);
        harness.LibraryService.InvalidateCache();
        Assert.True(restore.SettingsRestored);
        Assert.True(restore.SongsRestored >= 1);
        Assert.NotEmpty(harness.LibraryService.GetAll());

        // Also exercise MainViewModel.RestoreDataBackupFromZip against a unified data root.
        using var unifiedDir = new IsolatedTempDir("data_export_restore_vm");
        var vmRestoreSettings = new SettingsStore(unifiedDir.RootPath);
        var vmRestoreLibrary = new LibraryService(Path.Combine(unifiedDir.RootPath, "Library"));
        var vmRestoreHistory = new RunHistoryStore(Path.Combine(unifiedDir.RootPath, "History"), vmRestoreLibrary);
        using var vmRestoreDeviceManager = new Stavefall.Midi.Devices.MidiDeviceManager(
            new MockMidiInput(),
            new MockMidiOutput(),
            vmRestoreSettings,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);
        var vmClock = new FakePracticeClock();
        using var vmRestoreEngine = new Stavefall.Core.Engine.PracticeEngine(vmClock, vmRestoreDeviceManager.InputQueue, null, vmRestoreSettings.Load(), vmRestoreHistory, vmRestoreLibrary);
        using var vmRestore = new Stavefall.App.ViewModels.MainViewModel(
            vmRestoreLibrary,
            vmRestoreSettings,
            vmRestoreHistory,
            vmRestoreDeviceManager,
            vmRestoreEngine,
            vmClock,
            new Stavefall.Midi.Devices.KeyboardMidiMapper(vmClock),
            new RecordingMetronomeClickPlayer());
        RestoreResult vmResult = vmRestore.RestoreDataBackupFromZip(backupZipPath);
        Assert.True(vmResult.SettingsRestored);
        Assert.True(vmResult.SongsRestored >= 1);
        Assert.NotEmpty(vmRestoreLibrary.GetAll());

        using var csv = new StringWriter();
        Assert.Equal(0, harness.ViewModel.WriteHistoryCsv(csv));
        Assert.StartsWith("Completed (UTC),Song,", csv.ToString(), StringComparison.Ordinal);
    }
}
