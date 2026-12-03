using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Settings &gt; About backs up all user data; Progress exports practice history as CSV.</summary>
public sealed class DataExportTests
{
    [AvaloniaFact]
    public void BackupAndCsvExport_AreReachable_AndContainTheUsersData()
    {
        using var harness = new E2EAppHarness("data_export");
        harness.ImportSample("c_major_scale.mid");
        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(window.FindControl<UserControl>("SettingsWorkspace")!.FindControl<Button>("AboutBackupButton")!.IsEffectivelyVisible);

            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var exportButton = window.FindControl<UserControl>("ProgressWorkspace")!.FindControl<Button>("ProgressExportCsvButton")!;
            Assert.True(exportButton.IsEffectivelyVisible);
            Assert.True(exportButton.Bounds.Height >= 40);

            using var zipStream = new MemoryStream();
            Assert.True(harness.ViewModel.WriteDataBackup(zipStream) >= 2);
            zipStream.Position = 0;
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
            {
                Assert.Contains(zip.Entries, static e => e.FullName.StartsWith("Library/", StringComparison.Ordinal));
                Assert.Contains(zip.Entries, static e => e.FullName == "settings.json");
            }

            using var csv = new StringWriter();
            Assert.Equal(0, harness.ViewModel.WriteHistoryCsv(csv));
            Assert.StartsWith("Completed (UTC),Song,", csv.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    }
}
