using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class LocalizationAndRestoreTests : IDisposable
{
    private readonly string _scratchRoot;

    public LocalizationAndRestoreTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_l10n_restore",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void StringsResx_EnglishAndArabic_HaveCompleteKeyParity_AndNonEmptyValues()
    {
        string resDir = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Resources");
        string enPath = Path.Combine(resDir, "Strings.resx");
        Assert.True(File.Exists(enPath));

        Dictionary<string, string> enKeys = LoadResxEntries(enPath);
        Assert.NotEmpty(enKeys);
        foreach ((string key, string value) in enKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"English key '{key}' is empty.");
        }

        string[] satelliteTags = ["zh-CN", "ja-JP", "ko-KR", "es-ES", "fr-FR", "de-DE", "ar-SA"];
        foreach (string tag in satelliteTags)
        {
            string path = Path.Combine(resDir, $"Strings.{tag}.resx");
            Assert.True(File.Exists(path), $"Missing satellite resource file '{path}'.");
            Dictionary<string, string> localized = LoadResxEntries(path);

            string[] missing = enKeys.Keys.Where(k => !localized.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
            string[] extra = localized.Keys.Where(k => !enKeys.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
            Assert.True(missing.Length == 0, $"{tag} missing keys: {string.Join(", ", missing)}");
            Assert.True(extra.Length == 0, $"{tag} extra keys: {string.Join(", ", extra)}");

            foreach ((string key, string value) in localized)
            {
                Assert.False(string.IsNullOrWhiteSpace(value), $"{tag} key '{key}' is empty.");
                for (int p = 0; p <= 5; p++)
                {
                    string token = $"{{{p}}}";
                    Assert.Equal(
                        enKeys[key].Contains(token, StringComparison.Ordinal),
                        value.Contains(token, StringComparison.Ordinal));
                }
            }
        }
    }

    [Fact]
    public void LocalizationService_SupportsAllEightLanguages_AndRegionalFallback()
    {
        try
        {
            LocalizationService loc = LocalizationService.Instance;
            string[] expectedTags = ["en-US", "zh-CN", "ja-JP", "ko-KR", "es-ES", "fr-FR", "de-DE", "ar-SA"];
            string?[] actualTags = [.. loc.SupportedLanguages.Where(o => o.Tag is not null).Select(o => o.Tag)];
            Assert.Equal(expectedTags, actualTags);

            (string Tag, string ExpectedNavLibrary, bool ExpectedRtl)[] cases =
            [
                ("zh-CN", "曲库", false),
                ("ja-JP", "ライブラリ", false),
                ("ko-KR", "라이브러리", false),
                ("es-ES", "Biblioteca", false),
                ("fr-FR", "Bibliothèque", false),
                ("de-DE", "Bibliothek", false),
                ("ar-SA", "المكتبة", true),
                ("en-US", "Library", false)
            ];

            foreach ((string tag, string expectedNav, bool expectedRtl) in cases)
            {
                loc.ApplyLanguage(tag);
                Assert.Equal(tag, loc.CurrentLanguageTag);
                Assert.Equal(expectedRtl, loc.IsRightToLeft);
                Assert.Equal(expectedRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight, loc.CurrentFlowDirection);
                Assert.Equal(expectedNav, Strings.Get("NavLibrary"));
            }

            // Regional siblings fall back to their matching satellite language instead of English.
            Assert.Equal("Biblioteca", Strings.Get("NavLibrary", CultureInfo.GetCultureInfo("es-MX")));
            Assert.Equal("Bibliothèque", Strings.Get("NavLibrary", CultureInfo.GetCultureInfo("fr-CA")));
            Assert.Equal("Bibliothek", Strings.Get("NavLibrary", CultureInfo.GetCultureInfo("de-AT")));
            Assert.Equal("曲库", Strings.Get("NavLibrary", CultureInfo.GetCultureInfo("zh-SG")));
            Assert.Equal("المكتبة", Strings.Get("NavLibrary", CultureInfo.GetCultureInfo("ar-EG")));
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    [Fact]
    public void LocalizationService_AppliesArabicRtl_CultureFormatting_AndSwitchesBackCleanly()
    {
        try
        {
            LocalizationService loc = LocalizationService.Instance;

            loc.ApplyLanguage("ar-SA");
            Assert.Equal("ar-SA", loc.CurrentLanguageTag);
            Assert.True(loc.IsRightToLeft);
            Assert.Equal(FlowDirection.RightToLeft, loc.CurrentFlowDirection);
            Assert.Equal("ar-SA", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("المكتبة", Strings.Get("NavLibrary"));

            loc.ApplyLanguage("en-US");
            Assert.Equal("en-US", loc.CurrentLanguageTag);
            Assert.False(loc.IsRightToLeft);
            Assert.Equal(FlowDirection.LeftToRight, loc.CurrentFlowDirection);
            Assert.Equal("Library", Strings.Get("NavLibrary"));
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    [Fact]
    public void DataExport_RestoreDataBackup_RejectsTraversal_ZipBomb_AndInvalidArchives()
    {
        string targetRoot = Path.Combine(_scratchRoot, "restore_reject");

        // 1. Path traversal ("../evil.txt") rejected
        string traversalZip = Path.Combine(_scratchRoot, "traversal.zip");
        using (var zip = ZipFile.Open(traversalZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e = zip.CreateEntry("../evil.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("evil");
        }
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(traversalZip, targetRoot));

        // 2. Zip bomb exceeding declared/uncompressed 250 MiB limit rejected cleanly
        string bombZip = Path.Combine(_scratchRoot, "bomb.zip");
        using (FileStream fs = File.Create(bombZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            ZipArchiveEntry big = zip.CreateEntry("Library/songs/huge.mid", CompressionLevel.Fastest);
            using Stream s = big.Open();
            byte[] chunk = new byte[1024 * 1024]; // compressible zeroes
            for (int i = 0; i < 252; i++)
            {
                s.Write(chunk, 0, chunk.Length);
            }
        }
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(bombZip, targetRoot));

        // 3. Unrelated zip rejected
        string unrelatedZip = Path.Combine(_scratchRoot, "unrelated.zip");
        using (var zip = ZipFile.Open(unrelatedZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e = zip.CreateEntry("random/notes.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("not a backup");
        }
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(unrelatedZip, targetRoot));

        // 4. Empty / README-only zip rejected cleanly
        string readmeOnlyZip = Path.Combine(_scratchRoot, "readme_only.zip");
        using (FileStream fs = File.Create(readmeOnlyZip))
        {
            Assert.Equal(0, DataExport.WriteBackup(fs, Path.Combine(_scratchRoot, "missing.json"), Path.Combine(_scratchRoot, "nope"), Path.Combine(_scratchRoot, "none")));
        }
        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(readmeOnlyZip, targetRoot));
    }

    [Fact]
    public void DataExport_RestoreDataBackup_RespectsOverwriteExistingFalse()
    {
        string backupZip = Path.Combine(_scratchRoot, "overwrite_test.zip");
        using (var zip = ZipFile.Open(backupZip, ZipArchiveMode.Create))
        {
            WriteZipText(zip, "settings.json", "{\"TempoPercent\":75}");
            WriteZipText(zip, "Library/library.json", "[]");
        }

        string destRoot = Path.Combine(_scratchRoot, "existing_dest");
        Directory.CreateDirectory(destRoot);
        File.WriteAllText(Path.Combine(destRoot, "settings.json"), "{\"TempoPercent\":110}");

        RestoreResult skippedResult = DataExport.RestoreDataBackup(backupZip, destRoot, overwriteExisting: false);
        Assert.False(skippedResult.SettingsRestored);
        Assert.NotNull(skippedResult.Warning);
        Assert.Equal("{\"TempoPercent\":110}", File.ReadAllText(Path.Combine(destRoot, "settings.json")));
        Assert.True(File.Exists(Path.Combine(destRoot, "Library", "library.json")));

        RestoreResult overwrittenResult = DataExport.RestoreDataBackup(backupZip, destRoot, overwriteExisting: true);
        Assert.True(overwrittenResult.SettingsRestored);
        Assert.Equal("{\"TempoPercent\":75}", File.ReadAllText(Path.Combine(destRoot, "settings.json")));
    }

    [Fact]
    public async Task MainViewModel_RestoreDataBackupFromZip_AndReloadFromRestoredStorageAsync_RefreshesWorkspaces()
    {
        // Build a backup archive from an isolated source root containing settings, 1 song, and 1 run.
        string sourceRoot = Path.Combine(_scratchRoot, "backup_src");
        var srcSettings = new SettingsStore(sourceRoot);
        srcSettings.Save(new AppSettings { FallSpeed = 1.5, MidiThruEnabled = false, LanguageTag = "en-US" });
        var srcLibrary = new LibraryService(Path.Combine(sourceRoot, "Library"));
        string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel importedSong = srcLibrary.ImportFile(sample).Song!;
        srcLibrary.Flush();
        var srcHistory = new RunHistoryStore(Path.Combine(sourceRoot, "History"), srcLibrary);
        srcHistory.RecordRun(new PracticeRunResult(
            "r1", importedSong.Id, importedSong.Title, DateTime.UtcNow, PracticeMode.Wait, PracticeHand.Both,
            false, null, null, 85, 92.5, 8, 7, 1, 0, 0, 0, 7, new Dictionary<int, int>()));
        srcHistory.Flush();

        string zipPath = Path.Combine(_scratchRoot, "full_backup.zip");
        using (FileStream fs = File.Create(zipPath))
        {
            Assert.True(DataExport.WriteBackup(fs, srcSettings.SettingsFilePath, srcLibrary.LibraryDirectory, srcHistory.HistoryDirectory) >= 4);
        }

        // Start a clean destination MainViewModel pointing at an empty data root.
        string destRoot = Path.Combine(_scratchRoot, "backup_dest");
        var destSettings = new SettingsStore(destRoot);
        var destLibrary = new LibraryService(Path.Combine(destRoot, "Library"));
        var destHistory = new RunHistoryStore(Path.Combine(destRoot, "History"), destLibrary);
        var clock = new FakePracticeClock();
        using var midiIn = new FakeMidiInput();
        using var midiOut = new FakeMidiOutput();
        using var devMgr = new MidiDeviceManager(midiIn, midiOut, destSettings, enableBackgroundPolling: false, ownsDevices: false);
        using var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, destSettings.Load(), destHistory, destLibrary);
        using var vm = new MainViewModel(destLibrary, destSettings, destHistory, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);

        Assert.Empty(vm.Library.Songs);
        Assert.False(vm.Progress.HasRuns);

        RestoreResult restoreResult = vm.RestoreDataBackupFromZip(zipPath);
        Assert.True(restoreResult.SettingsRestored);
        Assert.Equal(1, restoreResult.SongsRestored);
        Assert.Equal(1, restoreResult.RunsRestored);
        await vm.ReloadFromRestoredStorageAsync();

        Assert.Single(vm.Library.Songs);
        Assert.Equal(1.5, vm.Practice.FallSpeed);
        Assert.False(vm.Settings.MidiThruEnabled);
        Assert.True(vm.Progress.HasRuns);
    }

    [Fact]
    public async Task App_TryExtractSupportedSongPath_AndMainViewModel_OpenExternalSongFileAsync_WorkEndToEnd()
    {
        Assert.Null(global::Stavefall.App.App.TryExtractSupportedSongPath(["--minimized", "/flag", "notes.txt"]));
        string midiArg = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(midiArg, global::Stavefall.App.App.TryExtractSupportedSongPath(["--open", $"\"{midiArg}\""]));
        Assert.Equal("piece.musicxml", global::Stavefall.App.App.TryExtractSupportedSongPath(["piece.musicxml"]));
        Assert.Equal("piece.mxl", global::Stavefall.App.App.TryExtractSupportedSongPath(["piece.mxl"]));

        string dataRoot = Path.Combine(_scratchRoot, "open_ext");
        var settings = new SettingsStore(dataRoot);
        var library = new LibraryService(Path.Combine(dataRoot, "Library"));
        var history = new RunHistoryStore(Path.Combine(dataRoot, "History"), library);
        var clock = new FakePracticeClock();
        using var midiIn = new FakeMidiInput();
        using var midiOut = new FakeMidiOutput();
        using var devMgr = new MidiDeviceManager(midiIn, midiOut, settings, enableBackgroundPolling: false, ownsDevices: false);
        using var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, settings.Load(), history, library);
        using var vm = new MainViewModel(library, settings, history, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);

        await vm.OpenExternalSongFileAsync(midiArg);
        Assert.Single(vm.Library.Songs);
        Assert.True(vm.IsPracticeActive);
        Assert.False(string.IsNullOrWhiteSpace(vm.Practice.SongTitle));
    }

    [Fact]
    public void ProgressAndCalibration_FormatNumbersDatesAndChartLabels_RespectCurrentCultureAndLanguageSwitch()
    {
        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        CultureInfo prevUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            string dataRoot = Path.Combine(_scratchRoot, "culture_fmt");
            var settings = new SettingsStore(dataRoot);
            var library = new LibraryService(Path.Combine(dataRoot, "Library"));
            string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            SongModel song = library.ImportFile(sample).Song!;
            var history = new RunHistoryStore(Path.Combine(dataRoot, "History"), library);
            DateTime completedUtc = new(2026, 3, 15, 14, 30, 0, DateTimeKind.Utc);
            history.RecordRun(new PracticeRunResult(
                "r-fr", song.Id, song.Title, completedUtc, PracticeMode.Wait, PracticeHand.Both,
                false, null, null, 100, 95.5, 10, 9, 1, 0, 0, 0, 9, new Dictionary<int, int>()));
            history.RecordRun(new PracticeRunResult(
                "r-fr2", song.Id, song.Title, completedUtc.AddHours(1), PracticeMode.PlayAlong, PracticeHand.Right,
                true, 1, 2, 90, 80.5, 10, 7, 1, 1, 1, 0, 5, new Dictionary<int, int> { [2] = 1 }));
            history.Flush();

            // Persist LanguageTag = "fr-FR" so MainViewModel initializes Calibration & Progress under French culture (comma decimal).
            CultureInfo fr = CultureInfo.GetCultureInfo("fr-FR");
            settings.Save(new AppSettings { LanguageTag = "fr-FR" });

            var clock = new FakePracticeClock();
            using var midiIn = new FakeMidiInput();
            using var midiOut = new FakeMidiOutput();
            using var devMgr = new MidiDeviceManager(midiIn, midiOut, settings, enableBackgroundPolling: false, ownsDevices: false);
            using var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, settings.Load(), history, library);
            using var vm = new MainViewModel(library, settings, history, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);

            Assert.Equal(fr.Name, CultureInfo.CurrentCulture.Name);
            Assert.Equal("0,0 ms", vm.Calibration.ResultOffsetText);
            vm.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            for (int beat = 0; beat < 6; beat++)
            {
                if (beat >= 2)
                {
                    clock.AdvanceMs(20.0);
                    vm.Calibration.TapBeatCommand.Execute(null);
                    clock.AdvanceMs(480.0);
                }
                else
                {
                    clock.AdvanceMs(500.0);
                }
                vm.Calibration.StepCalibration();
            }
            clock.AdvanceMs(600.0);
            vm.Calibration.StepCalibration();
            Assert.True(vm.Calibration.IsResultSuccess);
            Assert.Contains(",", vm.Calibration.ResultOffsetText, StringComparison.Ordinal);

            vm.Calibration.ResetSessionCommand.Execute(null);
            Assert.Equal("0,0 ms", vm.Calibration.ResultOffsetText);

            vm.Progress.Refresh();
            Assert.Equal("95,5%", vm.Progress.BestScoreText);
            Assert.Equal("80,5%", vm.Progress.LatestScoreText);
            Assert.Equal("88,0%", vm.Progress.AverageScoreText);
            Assert.Equal("80,5%", vm.Progress.RunHistoryItems[0].AccuracyText);
            Assert.Equal(completedUtc.AddHours(1).ToLocalTime().ToString("g", fr), vm.Progress.RunHistoryItems[0].DateText);
            Assert.Equal(Strings.Get("ProgressModePlayAlong", fr), vm.Progress.RunHistoryItems[0].ModeText);
            Assert.Equal(Strings.Get("ProgressModeWaitMode", fr), vm.Progress.RunHistoryItems[1].ModeText);
            Assert.Equal(Strings.Get("ProgressScopeFullSong", fr), vm.Progress.RunHistoryItems[1].SectionText);
            Assert.Equal(Strings.Get("ProgressFilterAllSongs", fr), vm.Progress.SongFilters[0].DisplayName);
            Assert.True(vm.Progress.HasBestChartLabel);
            Assert.Equal(string.Format(fr, Strings.Get("ProgressChartBestFormat", fr), 95.5.ToString("F1", fr)), vm.Progress.BestChartLabel);

            using var chart = new AccuracyChartRenderer();
            using var surf = SKSurface.Create(new SKImageInfo(480, 180, SKColorType.Bgra8888, SKAlphaType.Premul));
            chart.SetRuns(vm.Progress.ChronologicalRuns, vm.Progress.BestScoreValue);
            chart.DrawFrame(surf!.Canvas, 480f, 180f);

            // Runtime switch to ar-SA refreshes ProgressViewModel filters, run items, BestChartLabel, and notifies ChartDataChanged.
            int chartNotifications = 0;
            vm.Progress.ChartDataChanged += () => chartNotifications++;
            vm.Settings.SelectedLanguage = vm.Settings.LanguageOptions.First(o => string.Equals(o.Tag, "ar-SA", StringComparison.Ordinal));

            CultureInfo ar = CultureInfo.GetCultureInfo("ar-SA");
            Assert.True(chartNotifications >= 1);
            Assert.Equal(Strings.Get("ProgressFilterAllSongs", ar), vm.Progress.SongFilters[0].DisplayName);
            Assert.Equal(Strings.Get("ProgressModePlayAlong", ar), vm.Progress.RunHistoryItems[0].ModeText);
            Assert.Equal(Strings.Get("ProgressModeWaitMode", ar), vm.Progress.RunHistoryItems[1].ModeText);
            Assert.Equal(Strings.Get("ProgressScopeFullSong", ar), vm.Progress.RunHistoryItems[1].SectionText);
            Assert.True(vm.Progress.HasBestChartLabel);
            Assert.Equal(string.Format(ar, Strings.Get("ProgressChartBestFormat", ar), 95.5.ToString("F1", ar)), vm.Progress.BestChartLabel);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    [Fact]
    public async Task LanguageSwitch_AndTextScaleRefresh_PreserveComboSelectionsUnderTwoWayCollectionReset()
    {
        try
        {
            string dataRoot = Path.Combine(_scratchRoot, "combo_preserve");
            var settings = new SettingsStore(dataRoot);
            settings.Save(new AppSettings
            {
                OutputMode = MidiOutputMode.BuiltInPiano,
                PracticeMode = PracticeMode.Wait,
                ViewMode = PracticeViewMode.SplitView,
                Theme = "Dark",
                TextScalePercent = 125,
                LanguageTag = "en-US"
            });

            var library = new LibraryService(Path.Combine(dataRoot, "Library"));
            string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
            Assert.True(library.ImportFile(sample).IsSuccess);
            library.Flush();

            var history = new RunHistoryStore(Path.Combine(dataRoot, "History"), library);
            var clock = new FakePracticeClock();
            using var midiIn = new FakeMidiInput();
            using var midiOut = new FakeMidiOutput();
            using var devMgr = new MidiDeviceManager(midiIn, midiOut, settings, enableBackgroundPolling: false, ownsDevices: false);
            using var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, settings.Load(), history, library);
            using var vm = new MainViewModel(library, settings, history, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);

            Assert.Single(vm.Library.Songs);
            vm.Library.EnsureSelectedSongHydrated();
            Assert.True(vm.Library.TrackConfigs.Count >= 1);
            TrackHandItemViewModel track = vm.Library.TrackConfigs[0];
            track.SelectedHand = HandAssignment.Ignored;
            await vm.Library.PracticeSongAsync(vm.Library.Songs[0]);
            vm.Practice.SelectedHand = PracticeHand.Left;
            Assert.Equal(PracticeMode.Wait, vm.Practice.SelectedMode);
            Assert.Equal(PracticeViewMode.SplitView, vm.Practice.SelectedViewMode.Mode);

            var fired = new HashSet<string>(StringComparer.Ordinal);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.OutputModes))
                {
                    fired.Add("Main.OutputModes");
                    vm.SelectedOutputMode = default;
                }
            };
            vm.Settings.PropertyChanged += (_, e) =>
            {
                switch (e.PropertyName)
                {
                    case nameof(SettingsViewModel.OutputModes):
                        fired.Add("Settings.OutputModes");
                        vm.Settings.SelectedOutputMode = default;
                        break;
                    case nameof(SettingsViewModel.ThemeOptions):
                        fired.Add("Settings.ThemeOptions");
                        vm.Settings.SelectedTheme = "System";
                        break;
                    case nameof(SettingsViewModel.TextSizeOptions):
                        fired.Add("Settings.TextSizeOptions");
                        vm.Settings.SelectedTextSize = null;
                        break;
                }
            };
            vm.Practice.PropertyChanged += (_, e) =>
            {
                switch (e.PropertyName)
                {
                    case nameof(PracticeViewModel.AvailableModes):
                        fired.Add("Practice.AvailableModes");
                        vm.Practice.SelectedMode = default;
                        break;
                    case nameof(PracticeViewModel.AvailableHands):
                        fired.Add("Practice.AvailableHands");
                        vm.Practice.SelectedHand = default;
                        break;
                    case nameof(PracticeViewModel.AvailableViewModes):
                        fired.Add("Practice.AvailableViewModes");
                        vm.Practice.SelectedViewMode = vm.Practice.AvailableViewModes[0];
                        break;
                }
            };
            track.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TrackHandItemViewModel.AvailableHands))
                {
                    fired.Add("Track.AvailableHands");
                    track.SelectedHandItem = null;
                    track.SelectedHand = default;
                }
            };

            vm.Settings.SelectedLanguage = vm.Settings.LanguageOptions.First(o => string.Equals(o.Tag, "ar-SA", StringComparison.Ordinal));
            vm.Settings.RefreshSystemTextScaleLabel(1.5);
            vm.Settings.SelectedLanguage = vm.Settings.LanguageOptions.First(o => string.Equals(o.Tag, "en-US", StringComparison.Ordinal));

            Assert.Contains("Main.OutputModes", fired);
            Assert.Contains("Settings.OutputModes", fired);
            Assert.Contains("Settings.ThemeOptions", fired);
            Assert.Contains("Settings.TextSizeOptions", fired);
            Assert.Contains("Practice.AvailableModes", fired);
            Assert.Contains("Practice.AvailableHands", fired);
            Assert.Contains("Practice.AvailableViewModes", fired);
            Assert.Contains("Track.AvailableHands", fired);

            Assert.Equal(MidiOutputMode.BuiltInPiano, vm.SelectedOutputMode);
            Assert.Equal(MidiOutputMode.BuiltInPiano, vm.Settings.SelectedOutputMode);
            Assert.False(vm.HasOutputWarning);
            Assert.Equal("Dark", vm.Settings.SelectedTheme);
            Assert.Equal(125, vm.Settings.SelectedTextSize?.Percent);
            Assert.Equal(PracticeMode.Wait, vm.Practice.SelectedMode);
            Assert.Equal(PracticeHand.Left, vm.Practice.SelectedHand);
            Assert.Equal(PracticeViewMode.SplitView, vm.Practice.SelectedViewMode.Mode);
            Assert.Equal(HandAssignment.Ignored, track.SelectedHand);
            Assert.Equal(HandAssignment.Ignored, track.SelectedHandItem);

            AppSettings persisted = settings.Load();
            Assert.Equal(MidiOutputMode.BuiltInPiano, persisted.OutputMode);
            Assert.Equal(PracticeMode.Wait, persisted.PracticeMode);
            Assert.Equal(PracticeViewMode.SplitView, persisted.ViewMode);
            Assert.Equal("Dark", persisted.Theme);
            Assert.Equal(125, persisted.TextScalePercent);
            Assert.Equal(HandAssignment.Ignored, library.GetById(vm.Library.Songs[0].Id)!.TrackHandOverrides![track.TrackIndex]);
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    private static Dictionary<string, string> LoadResxEntries(string path)
    {
        XDocument doc = XDocument.Load(path);
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement data in doc.Root?.Elements("data") ?? [])
        {
            string? name = data.Attribute("name")?.Value;
            string? val = data.Element("value")?.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                dict[name] = val ?? string.Empty;
            }
        }
        return dict;
    }

    private static void WriteZipText(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }
}
