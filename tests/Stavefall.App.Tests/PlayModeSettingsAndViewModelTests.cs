using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class PlayModeSettingsAndViewModelTests : IDisposable
{
    private readonly string _scratchRoot;

    public PlayModeSettingsAndViewModelTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_play_readiness_vm",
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
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void ReadinessResxKeys_HaveEnglishAndArabicParity_AndConverterFormatsBothLanguages()
    {
        string resDir = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Resources");
        Dictionary<string, string> enKeys = LoadResxEntries(Path.Combine(resDir, "Strings.resx"));
        Dictionary<string, string> arKeys = LoadResxEntries(Path.Combine(resDir, "Strings.ar-SA.resx"));

        string[] missingInAr = enKeys.Keys.Where(k => !arKeys.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
        string[] extraInAr = arKeys.Keys.Where(k => !enKeys.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
        Assert.Empty(missingInAr);
        Assert.Empty(extraInAr);

        string[] requiredKeys =
        [
            "Settings_PlayModeStartReadiness",
            "Settings_PlayModeStartReadinessDesc",
            "Settings_PlayModeCountdownSeconds",
            "PlayModeReadiness_Countdown",
            "PlayModeReadiness_WaitForFirstKey",
            "Practice_ReadyCountdownFormat",
            "Practice_WaitingForFirstKey",
            "Practice_WaitingForChordStart",
            "Practice_WaitingForKeyFormat"
        ];

        foreach (string key in requiredKeys)
        {
            Assert.True(enKeys.TryGetValue(key, out string? enVal) && !string.IsNullOrWhiteSpace(enVal), $"Missing EN key '{key}'.");
            Assert.True(arKeys.TryGetValue(key, out string? arVal) && !string.IsNullOrWhiteSpace(arVal), $"Missing AR key '{key}'.");
        }

        try
        {
            var converter = new PlayModeStartReadinessDisplayConverter();
            LocalizationService.Instance.ApplyLanguage("en-US");
            string enCountdown = Assert.IsType<string>(converter.Convert(PlayModeStartReadiness.Countdown, typeof(string), null!, string.Empty));
            string enWaitKey = Assert.IsType<string>(converter.Convert(PlayModeStartReadiness.WaitForFirstKey, typeof(string), null!, string.Empty));
            Assert.False(string.IsNullOrWhiteSpace(enCountdown));
            Assert.False(string.IsNullOrWhiteSpace(enWaitKey));
            Assert.NotEqual(enCountdown, enWaitKey);

            LocalizationService.Instance.ApplyLanguage("ar-SA");
            string arCountdown = Assert.IsType<string>(converter.Convert(PlayModeStartReadiness.Countdown, typeof(string), null!, string.Empty));
            string arWaitKey = Assert.IsType<string>(converter.Convert(PlayModeStartReadiness.WaitForFirstKey, typeof(string), null!, string.Empty));
            Assert.False(string.IsNullOrWhiteSpace(arCountdown));
            Assert.False(string.IsNullOrWhiteSpace(arWaitKey));
            Assert.NotEqual(enCountdown, arCountdown);
            Assert.NotEqual(enWaitKey, arWaitKey);
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    [Fact]
    public void SettingsViewAndPracticeViewXaml_SatisfyPlayModeReadinessAndUiaContracts()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        string settingsXamlPath = Path.Combine(appRoot, "Views", "SettingsView.xaml");
        string settingsCsPath = Path.Combine(appRoot, "Views", "SettingsView.xaml.cs");
        string practiceXamlPath = Path.Combine(appRoot, "Views", "PracticeView.xaml");
        string tokensXamlPath = Path.Combine(appRoot, "Styles", "Fluent2Tokens.xaml");

        XDocument settingsDoc = XDocument.Load(settingsXamlPath);
        XElement readinessCombo = settingsDoc.Descendants().Single(e =>
            e.Name.LocalName == "ComboBox"
            && e.Attribute("AutomationProperties.AutomationId")?.Value == "PlayModeStartReadinessComboBox");
        Assert.False(string.IsNullOrWhiteSpace(readinessCombo.Attribute("AutomationProperties.Name")?.Value));

        XElement countdownBox = settingsDoc.Descendants().Single(e =>
            e.Name.LocalName == "NumberBox"
            && e.Attribute("AutomationProperties.AutomationId")?.Value == "PlayModeCountdownSecondsNumberBox");
        Assert.False(string.IsNullOrWhiteSpace(countdownBox.Attribute("AutomationProperties.Name")?.Value));
        Assert.Equal("Compact", countdownBox.Attribute("SpinButtonPlacementMode")?.Value);
        Assert.Equal("0", countdownBox.Attribute("Minimum")?.Value);
        Assert.Equal("10", countdownBox.Attribute("Maximum")?.Value);
        Assert.Equal("1", countdownBox.Attribute("SmallChange")?.Value);
        Assert.Equal("InvalidInputOverwritten", countdownBox.Attribute("ValidationMode")?.Value);
        Assert.Contains("IsPlayModeCountdownEnabled", countdownBox.Attribute("IsEnabled")?.Value ?? string.Empty, StringComparison.Ordinal);

        string settingsRaw = File.ReadAllText(settingsXamlPath);
        Assert.Contains("PlayModeReadinessActionsPanel", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("PlayModeReadinessCtrlCol", settingsRaw, StringComparison.Ordinal);
        Assert.Contains("PlayModeStartReadinessDisplay", settingsRaw, StringComparison.Ordinal);

        string settingsCs = File.ReadAllText(settingsCsPath);
        Assert.Contains("ApplyResponsiveCard(PlayModeReadinessCtrlCol, PlayModeReadinessActionsPanel, readinessCompact)", settingsCs, StringComparison.Ordinal);
        Assert.Contains("RefreshComboBoxItemTemplate(PlayModeStartReadinessComboBox)", settingsCs, StringComparison.Ordinal);

        string tokensRaw = File.ReadAllText(tokensXamlPath);
        Assert.Contains("PlayModeStartReadinessDisplayConverter", tokensRaw, StringComparison.Ordinal);

        XDocument practiceDoc = XDocument.Load(practiceXamlPath);
        XElement readinessStatus = practiceDoc.Descendants().Single(e =>
            e.Name.LocalName == "TextBlock"
            && e.Attribute("AutomationProperties.AutomationId")?.Value == "ReadinessStatusText");
        Assert.Equal("Polite", readinessStatus.Attribute("AutomationProperties.LiveSetting")?.Value);
    }

    [Fact]
    public void SettingsViewModel_PlayModeReadinessAndDuration_SyncClampPersistAndPreserveAcrossLocaleChange()
    {
        using TestHarness h = CreateHarness("settings_vm");
        SettingsViewModel settingsVm = h.Vm.Settings;

        Assert.Equal(2, settingsVm.PlayModeStartReadinessOptions.Count);
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, settingsVm.SelectedPlayModeStartReadiness);
        Assert.False(settingsVm.IsPlayModeCountdownEnabled);
        Assert.Equal(3m, settingsVm.PlayModeCountdownSeconds);

        // Switching to Countdown enables duration input and persists immediately.
        settingsVm.SelectedPlayModeStartReadiness = PlayModeStartReadiness.Countdown;
        Assert.True(settingsVm.IsPlayModeCountdownEnabled);
        Assert.Equal(PlayModeStartReadiness.Countdown, h.SettingsStore.Load().PlayModeStartReadiness);
        Assert.Equal(PlayModeStartReadiness.Countdown, h.Engine.PlayModeStartReadiness);

        // RefreshLocalizedStrings preserves selection across language switch.
        try
        {
            LocalizationService.Instance.ApplyLanguage("ar-SA");
            settingsVm.RefreshLocalizedStrings();
            Assert.Equal(PlayModeStartReadiness.Countdown, settingsVm.SelectedPlayModeStartReadiness);
            Assert.True(settingsVm.IsPlayModeCountdownEnabled);
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
            settingsVm.RefreshLocalizedStrings();
        }

        // Switching to WaitForFirstKey disables NumberBox and preserves clamping behavior when back in Countdown.
        settingsVm.SelectedPlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey;
        Assert.False(settingsVm.IsPlayModeCountdownEnabled);
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, h.SettingsStore.Load().PlayModeStartReadiness);
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, h.Engine.PlayModeStartReadiness);

        settingsVm.SelectedPlayModeStartReadiness = PlayModeStartReadiness.Countdown;
        Assert.True(settingsVm.IsPlayModeCountdownEnabled);

        settingsVm.PlayModeCountdownSeconds = 25m;
        Assert.Equal(10m, settingsVm.PlayModeCountdownSeconds);
        Assert.Equal(10, h.SettingsStore.Load().PlayModeCountdownSeconds);
        Assert.Equal(10, h.Engine.PlayModeCountdownSeconds);

        settingsVm.PlayModeCountdownSeconds = -3m;
        Assert.Equal(0m, settingsVm.PlayModeCountdownSeconds);
        Assert.Equal(0, h.SettingsStore.Load().PlayModeCountdownSeconds);
        Assert.Equal(0, h.Engine.PlayModeCountdownSeconds);

        // SyncFromSettings updates UI state without overwriting persisted store.
        settingsVm.SyncFromSettings(new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 4
        });
        Assert.Equal(PlayModeStartReadiness.Countdown, settingsVm.SelectedPlayModeStartReadiness);
        Assert.Equal(4m, settingsVm.PlayModeCountdownSeconds);
        Assert.Equal(0, h.SettingsStore.Load().PlayModeCountdownSeconds);
    }

    [Fact]
    public void PracticeViewModel_And_MainViewModel_SyncReadinessBannersRenderLoopAndLeavePause()
    {
        using TestHarness h = CreateHarness("practice_vm", new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 3
        });

        SongModel song = CreateTestSong([(0.0, 60), (500.0, 64), (510.0, 67)]);
        h.Vm.NavigateToPractice();
        h.Vm.Practice.LoadSong(song);

        // Start Countdown via TogglePlayPause -> IsPlaying, IsReadyCountdown, IsReadinessActive, ShouldContinueRendering.
        h.Vm.Practice.TogglePlayPause();
        Assert.Equal(PracticeState.ReadyCountdown, h.Engine.Snapshot.State);
        Assert.True(h.Vm.Practice.IsPlaying);
        Assert.True(h.Vm.Practice.IsReadyCountdown);
        Assert.False(h.Vm.Practice.IsWaitingForStartKey);
        Assert.True(h.Vm.Practice.IsReadinessActive);
        Assert.Contains("3", h.Vm.Practice.ReadinessBannerText, StringComparison.Ordinal);
        Assert.True(h.Vm.ShouldContinueRendering());

        h.Clock.AdvanceMs(1000.0);
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.Contains("2", h.Vm.Practice.ReadinessBannerText, StringComparison.Ordinal);

        // Navigating away pauses active ReadyCountdown.
        h.Vm.NavigateToLibrary();
        Assert.Equal(PracticeState.Paused, h.Engine.Snapshot.State);
        Assert.False(h.Vm.Practice.IsPlaying);
        Assert.False(h.Vm.Practice.IsReadinessActive);

        // Live Settings update switches to WaitForFirstKey; resuming enters WaitingForStartKey.
        h.Vm.ApplyAndPersistSettings(s => s with { PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey });
        h.Vm.NavigateToPractice();
        h.Vm.Practice.TogglePlayPause();
        Assert.Equal(PracticeState.WaitingForStartKey, h.Engine.Snapshot.State);
        Assert.True(h.Vm.Practice.IsPlaying);
        Assert.True(h.Vm.Practice.IsWaitingForStartKey);
        Assert.True(h.Vm.Practice.IsReadinessActive);
        Assert.Contains("C4", h.Vm.Practice.ReadinessBannerText, StringComparison.Ordinal);
        Assert.False(h.Vm.ShouldContinueRendering());

        // TogglePlayPause pauses out of WaitingForStartKey.
        h.Vm.Practice.TogglePlayPause();
        Assert.Equal(PracticeState.Paused, h.Engine.Snapshot.State);
        Assert.False(h.Vm.Practice.IsReadinessActive);

        // Seek to chord at 500ms, pause, resume -> chord start banner uses Practice_WaitingForChordStart.
        h.Vm.Practice.SeekToMs(500.0);
        h.Engine.Pause();
        h.Vm.Practice.TogglePlayPause();
        Assert.Equal(PracticeState.WaitingForStartKey, h.Engine.Snapshot.State);
        Assert.Equal(LocalizationService.GetString("Practice_WaitingForChordStart"), h.Vm.Practice.ReadinessBannerText);

        // RefreshLocalizedStrings updates banner text in Arabic and restores English cleanly.
        try
        {
            LocalizationService.Instance.ApplyLanguage("ar-SA");
            h.Vm.Practice.RefreshLocalizedStrings();
            Assert.Equal(LocalizationService.GetString("Practice_WaitingForChordStart"), h.Vm.Practice.ReadinessBannerText);
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
            h.Vm.Practice.RefreshLocalizedStrings();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkiaRenderers_ReadinessOverlaysAndAutomationPeers_RenderDistinctPixelsWithZeroSteadyStateAlloc(bool isDarkTheme)
    {
        SongModel song = CreateTestSong([(0.0, 60), (500.0, 64), (510.0, 67)]);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue, settings: new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 3
        });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        using var falling = new FallingNotesRenderer { IsDarkTheme = isDarkTheme, ShowNoteNames = true };
        falling.SetEngine(engine);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = isDarkTheme, ShowNoteNames = true, ShowsWaitingPill = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var stoppedFallingSurface = SKSurface.Create(new SKImageInfo(1000, 460, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var activeFallingSurface = SKSurface.Create(new SKImageInfo(1000, 460, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var sheetSurface = SKSurface.Create(new SKImageInfo(1000, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(stoppedFallingSurface);
        Assert.NotNull(activeFallingSurface);
        Assert.NotNull(sheetSurface);

        // Baseline stopped frame.
        falling.DrawFrame(stoppedFallingSurface!.Canvas, 1000f, 460f);

        // 1. ReadyCountdown state: warm up, verify 0-alloc DrawFrame, distinct pixels, and AutomationPeer help text.
        engine.Play();
        engine.Update(clock.NowTicks);

        falling.DrawFrame(activeFallingSurface!.Canvas, 1000f, 460f);
        falling.DrawFrame(activeFallingSurface.Canvas, 1000f, 460f);
        long fallingCountdownBefore = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(activeFallingSurface.Canvas, 1000f, 460f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fallingCountdownBefore);

        sheet.DrawFrame(sheetSurface!.Canvas, 1000f, 300f);
        sheet.DrawFrame(sheetSurface.Canvas, 1000f, 300f);
        long sheetCountdownBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(sheetSurface.Canvas, 1000f, 300f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sheetCountdownBefore);

        Assert.True(CountDifferingPixels(stoppedFallingSurface, activeFallingSurface) > 50);

        string fallingCountdownHelp = FallingNotesAutomationPeer.BuildHelpText(null, falling.GetAccessibilitySnapshot());
        string sheetCountdownHelp = SheetMusicAutomationPeer.BuildHelpText(null, sheet.GetAccessibilitySnapshot());
        Assert.Contains("3", fallingCountdownHelp, StringComparison.Ordinal);
        Assert.Contains("3", sheetCountdownHelp, StringComparison.Ordinal);

        // 2. WaitingForStartKey state: warm up, verify 0-alloc DrawFrame, distinct pixels, and AutomationPeer help text.
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.WaitForFirstKey, 3);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);

        falling.DrawFrame(activeFallingSurface.Canvas, 1000f, 460f);
        falling.DrawFrame(activeFallingSurface.Canvas, 1000f, 460f);
        long fallingWaitBefore = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(activeFallingSurface.Canvas, 1000f, 460f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fallingWaitBefore);

        sheet.DrawFrame(sheetSurface.Canvas, 1000f, 300f);
        sheet.DrawFrame(sheetSurface.Canvas, 1000f, 300f);
        long sheetWaitBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(sheetSurface.Canvas, 1000f, 300f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sheetWaitBefore);

        Assert.True(CountDifferingPixels(stoppedFallingSurface, activeFallingSurface) > 50);

        string fallingWaitHelp = FallingNotesAutomationPeer.BuildHelpText(null, falling.GetAccessibilitySnapshot());
        string sheetWaitHelp = SheetMusicAutomationPeer.BuildHelpText(null, sheet.GetAccessibilitySnapshot());
        Assert.False(string.IsNullOrWhiteSpace(fallingWaitHelp));
        Assert.False(string.IsNullOrWhiteSpace(sheetWaitHelp));
        Assert.NotEqual("Tap or drag piano keys to play notes.", fallingWaitHelp);
        Assert.NotEqual("Drag or Shift+wheel to pan; pinch or Ctrl+wheel to zoom.", sheetWaitHelp);
    }

    private static int CountDifferingPixels(SKSurface a, SKSurface b)
    {
        using SKImage imgA = a.Snapshot();
        using SKImage imgB = b.Snapshot();
        using SKPixmap pixA = imgA.PeekPixels();
        using SKPixmap pixB = imgB.PeekPixels();
        ReadOnlySpan<byte> bytesA = pixA.GetPixelSpan();
        ReadOnlySpan<byte> bytesB = pixB.GetPixelSpan();
        int len = Math.Min(bytesA.Length, bytesB.Length);
        int diff = 0;
        for (int i = 0; i + 3 < len; i += 4)
        {
            if (bytesA[i] != bytesB[i] || bytesA[i + 1] != bytesB[i + 1] || bytesA[i + 2] != bytesB[i + 2] || bytesA[i + 3] != bytesB[i + 3])
            {
                diff++;
            }
        }
        return diff;
    }

    private static Dictionary<string, string> LoadResxEntries(string path)
    {
        XDocument doc = XDocument.Load(path);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement data in doc.Root!.Elements("data"))
        {
            string? name = data.Attribute("name")?.Value;
            string? value = data.Element("value")?.Value;
            if (!string.IsNullOrEmpty(name))
            {
                entries[name] = value ?? string.Empty;
            }
        }
        return entries;
    }

    private static SongModel CreateTestSong(IReadOnlyList<(double StartMs, int Pitch)> notesSpec)
    {
        var notes = new SongNote[notesSpec.Count];
        for (int i = 0; i < notesSpec.Count; i++)
        {
            double startMs = notesSpec[i].StartMs;
            long startTick = (long)Math.Round(startMs * 480.0 / 500.0, MidpointRounding.AwayFromZero);
            notes[i] = new SongNote(i, 0, 0, notesSpec[i].Pitch, 90, startTick, startTick + 240, startMs, startMs + 250.0, HandAssignment.Right);
        }

        return new SongModel(
            Id: "vm-test-song",
            Title: "VM Test Song",
            FilePath: "vm-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", notesSpec.Count, 0, 64, 60, 67, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
    }

    private TestHarness CreateHarness(string tag, AppSettings? initialSettings = null)
    {
        string dir = Path.Combine(_scratchRoot, tag);
        var settingsStore = new SettingsStore(Path.Combine(dir, "Settings"));
        if (initialSettings is not null)
        {
            settingsStore.Save(initialSettings);
        }
        var library = new LibraryService(Path.Combine(dir, "Library"));
        var history = new RunHistoryStore(Path.Combine(dir, "History"), library);
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        var devMgr = new MidiDeviceManager(midiIn, midiOut, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, settingsStore.Load(), history, library);
        var vm = new MainViewModel(library, settingsStore, history, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);
        return new TestHarness(clock, midiIn, midiOut, devMgr, engine, settingsStore, vm);
    }

    private sealed class TestHarness(
        FakePracticeClock clock,
        FakeMidiInput fakeInput,
        FakeMidiOutput fakeOutput,
        MidiDeviceManager deviceManager,
        PracticeEngine engine,
        SettingsStore settingsStore,
        MainViewModel vm) : IDisposable
    {
        public FakePracticeClock Clock { get; } = clock;
        public FakeMidiInput FakeInput { get; } = fakeInput;
        public FakeMidiOutput FakeOutput { get; } = fakeOutput;
        public MidiDeviceManager DeviceManager { get; } = deviceManager;
        public PracticeEngine Engine { get; } = engine;
        public SettingsStore SettingsStore { get; } = settingsStore;
        public MainViewModel Vm { get; } = vm;

        public void Dispose()
        {
            Vm.Dispose();
            Engine.Dispose();
            DeviceManager.Dispose();
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
