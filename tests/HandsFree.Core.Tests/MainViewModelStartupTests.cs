using Avalonia.Headless.XUnit;
using HandsFree.App.ViewModels;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using Xunit;

namespace HandsFree.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class MainViewModelStartupTests : IDisposable
{
    private const string DataDirEnvVar = "HANDSFREE_DATA_DIR";

    private readonly string _dataDir;
    private readonly string? _previousDataDir;

    public MainViewModelStartupTests()
    {
        _dataDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_m5_startup",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        _previousDataDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        Environment.SetEnvironmentVariable(DataDirEnvVar, _dataDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataDirEnvVar, _previousDataDir);
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void CreateForDesktopStartup_WithHandFreeDataDir_DefersHydrationUntilCompleteDeferredStartupOnUiThread()
    {
        var settingsStore = new SettingsStore(_dataDir);
        settingsStore.Save(new AppSettings
        {
            Theme = "Light",
            FallSpeed = 1.5
        });

        var libraryService = new LibraryService(Path.Combine(_dataDir, "Library"));
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongImportResult importResult = libraryService.ImportFile(samplePath);
        Assert.True(importResult.IsSuccess);
        Assert.NotNull(importResult.Song);

        using var vm = MainViewModel.CreateForDesktopStartup();

        // Settings and library metadata load immediately while heavy TrackConfigs hydration is deferred.
        Assert.Equal("Light", vm.Settings.SelectedTheme);
        Assert.Equal(1.5, vm.Practice.FallSpeed);
        Assert.Single(vm.Library.Songs);
        Assert.NotNull(vm.Library.SelectedSong);
        Assert.Equal(importResult.Song!.Id, vm.Library.SelectedSong!.Id);
        Assert.Empty(vm.Library.TrackConfigs);
        Assert.False(vm.Library.IsMultiTrackConfig);
        Assert.False(vm.Library.UsesPitchSplit);

        // Deferred UI-thread completion hydrates SelectedSong TrackConfigs cleanly.
        vm.CompleteDeferredStartupOnUiThread();

        Assert.Equal(2, vm.Library.TrackConfigs.Count);
        Assert.True(vm.Library.IsMultiTrackConfig);
        Assert.False(vm.Library.UsesPitchSplit);

        // Practicing the selected song succeeds seamlessly.
        vm.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(vm.IsPracticeActive);
        Assert.NotNull(vm.Engine.CurrentSong);
        Assert.Equal(importResult.Song.Id, vm.Engine.CurrentSong!.Id);
    }

    [AvaloniaFact]
    public void CompleteDeferredStartupOnUiThread_AfterDispose_IsSafeNoOp()
    {
        var libraryService = new LibraryService(Path.Combine(_dataDir, "Library"));
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.True(libraryService.ImportFile(samplePath).IsSuccess);

        var vm = MainViewModel.CreateForDesktopStartup();
        Assert.NotNull(vm.Library.SelectedSong);
        Assert.Empty(vm.Library.TrackConfigs);

        vm.Dispose();

        // Post-Dispose deferred startup callback must be an idempotent no-op without throwing.
        vm.CompleteDeferredStartupOnUiThread();
        vm.Dispose();

        Assert.Empty(vm.Library.TrackConfigs);
        Assert.False(vm.DeviceManager.HasPerformedInitialRefresh);
    }
}
