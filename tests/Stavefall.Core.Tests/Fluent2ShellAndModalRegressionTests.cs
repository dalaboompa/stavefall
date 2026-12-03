using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class Fluent2ShellAndModalRegressionTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public Fluent2ShellAndModalRegressionTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m4_shell", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _settingsDir = Path.Combine(_scratchRoot, "Settings");
        _historyDir = Path.Combine(_scratchRoot, "History");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_historyDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public void MainShellGrid_IsEnabled_FlipsFalseUnderAnyModal_AndTrueWhenDismissed()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            var shell = window.FindControl<Grid>("MainShellGrid");
            Assert.NotNull(shell);
            Assert.True(shell!.IsEnabled);

            // 1. HelpOverlay
            harness.ViewModel.IsHelpOverlayOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(shell.IsEnabled);
            harness.ViewModel.IsHelpOverlayOpen = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.IsEnabled);

            // 2. CalibrationOverlay
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(shell.IsEnabled);
            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.IsEnabled);

            // 3. PostRunSummaryOverlay
            harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                "r-shell", "s-1", "Shell Test Song", DateTime.UtcNow,
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 2, 100,
                92.0, 10, 9, 1, 0, 0, 0, 9, new Dictionary<int, int>()));
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(shell.IsEnabled);
            harness.ViewModel.PostRunSummary.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Modals_TabCycling_AndPreModalFocusRestoration_WorkAcrossSingleAndStackedModals()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            var shell = window.FindControl<Grid>("MainShellGrid")!;
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            var calibrationOverlay = window.FindControl<UserControl>("CalibrationOverlay")!;
            var summaryOverlay = window.FindControl<UserControl>("PostRunSummaryOverlay")!;

            // 1. Single modal: HelpOverlay from NavPracticeButton
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var navPractice = window.FindControl<Button>("NavPracticeButton")!;
            navPractice.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(navPractice.IsFocused);

            PressKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(shell.IsEnabled);
            var gotItBtn = helpOverlay.FindControl<Button>("GotItHelpOverlayButton")!;
            Assert.Equal(gotItBtn, window.FocusManager?.GetFocusedElement());

            for (int i = 0; i < 6; i++)
            {
                PressKey(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
                AssertFocusInside(window, helpOverlay, $"HelpOverlay forward Tab #{i + 1}");
            }
            for (int i = 0; i < 4; i++)
            {
                PressKey(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
                AssertFocusInside(window, helpOverlay, $"HelpOverlay backward Shift+Tab #{i + 1}");
            }

            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.True(shell.IsEnabled);
            Assert.Equal(navPractice, window.FocusManager?.GetFocusedElement());

            // 2. Stacked Calibration + HelpOverlay from LaunchCalibrationButton
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var settingsWs = window.FindControl<UserControl>("SettingsWorkspace")!;
            var launchCalBtn = settingsWs.FindControl<Button>("LaunchCalibrationButton")!;
            launchCalBtn.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(launchCalBtn, window.FocusManager?.GetFocusedElement());

            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.IsCalibrationOpen);
            Assert.False(shell.IsEnabled);
            var startCalBtn = calibrationOverlay.FindControl<Button>("StartCalibrationButton")!;
            Assert.Equal(startCalBtn, window.FocusManager?.GetFocusedElement());

            for (int i = 0; i < 6; i++)
            {
                PressKey(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
                AssertFocusInside(window, calibrationOverlay, $"CalibrationOverlay forward Tab #{i + 1}");
            }
            for (int i = 0; i < 3; i++)
            {
                PressKey(window, Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab);
                AssertFocusInside(window, calibrationOverlay, $"CalibrationOverlay backward Shift+Tab #{i + 1}");
            }

            // Stack HelpOverlay over CalibrationOverlay via F1
            PressKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(calibrationOverlay.IsEnabled);
            AssertFocusInside(window, helpOverlay, "Stacked HelpOverlay over Calibration");

            // Dismiss HelpOverlay -> returns to CalibrationOverlay
            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.True(calibrationOverlay.IsEnabled);
            Assert.False(shell.IsEnabled);
            AssertFocusInside(window, calibrationOverlay, "Restored CalibrationOverlay after Help close");

            // Dismiss CalibrationOverlay -> returns to LaunchCalibrationButton
            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.False(harness.ViewModel.IsCalibrationOpen);
            Assert.True(shell.IsEnabled);
            Assert.Equal(launchCalBtn, window.FocusManager?.GetFocusedElement());

            // 3. Stacked PostRunSummary + HelpOverlay
            harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                "r-stack", "s-stack", "Stacked Song", DateTime.UtcNow,
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 2, 100,
                88.0, 10, 8, 1, 0, 1, 0, 8, new Dictionary<int, int> { [1] = 1 }));
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(shell.IsEnabled);
            var practiceAgainBtn = summaryOverlay.FindControl<Button>("SummaryPracticeAgainButton")!;
            Assert.Equal(practiceAgainBtn, window.FocusManager?.GetFocusedElement());

            for (int i = 0; i < 6; i++)
            {
                PressKey(window, Key.Tab, RawInputModifiers.None, PhysicalKey.Tab);
                AssertFocusInside(window, summaryOverlay, $"PostRunSummary forward Tab #{i + 1}");
            }

            PressKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(summaryOverlay.IsEnabled);
            AssertFocusInside(window, helpOverlay, "Stacked HelpOverlay over PostRunSummary");

            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.True(summaryOverlay.IsEnabled);
            AssertFocusInside(window, summaryOverlay, "Restored PostRunSummary after Help close");

            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.True(shell.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void HelpOverlay_SpaceAndEnterDismissal_DoesNotLeakToPlayPause()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // Canary: Space toggles Play/Pause normally when HelpOverlay is closed
            PressKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.True(harness.ViewModel.Practice.IsPlaying);
            PressKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // 1. Open HelpOverlay via F1 -> GotItHelpOverlayButton focused -> Space dismisses without starting playback
            PressKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            var gotItBtn = helpOverlay.FindControl<Button>("GotItHelpOverlayButton")!;
            Assert.Equal(gotItBtn, window.FocusManager?.GetFocusedElement());

            PressKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // 2. Re-open via Shift+? -> Enter dismisses without starting playback
            PressKey(window, Key.OemQuestion, RawInputModifiers.Shift, PhysicalKey.Slash, "?");
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            PressKey(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // 3. Re-open via F1 -> Tab to CloseHelpOverlayButton -> Space dismisses without starting playback
            PressKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            var closeBtn = helpOverlay.FindControl<Button>("CloseHelpOverlayButton")!;
            closeBtn.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(closeBtn, window.FocusManager?.GetFocusedElement());

            PressKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(harness.ViewModel.Practice.IsPlaying);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MainWindow_OnAnimationFrame_SkipsSkiaInvalidationWhenPracticeInactive_AndStillStepsCalibration()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            Assert.True(harness.ViewModel.IsLibraryActive);
            Assert.False(harness.ViewModel.IsPracticeActive);
            Assert.False(practiceWs.IsVisible);

            // Start calibration while Library is active (!IsPracticeActive)
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            harness.Clock.AdvanceMs(550.0);
            Dispatcher.UIThread.RunJobs();
            using (WriteableBitmap? calFrame = window.CaptureRenderedFrame())
            {
                Assert.NotNull(calFrame);
            }

            Assert.False(practiceWs.IsVisible);
            Assert.True(harness.ViewModel.Calibration.BeatCueCount >= 2);
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // Close calibration and switch to Practice -> PracticeWorkspace becomes active and renders cleanly
            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.IsPracticeActive);
            Assert.True(practiceWs.IsVisible);
            using WriteableBitmap? practiceFrame = window.CaptureRenderedFrame();
            Assert.NotNull(practiceFrame);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Fluent2Tokens_LightAndDarkSemanticFillsAreOpaqueInDark_AndMeetWcagContrast()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            // Verify opaque Dark semantic fill surfaces (A == 255)
            string[] semanticFills =
            [
                "FluentSuccessFillBrush",
                "FluentWarningFillBrush",
                "FluentDangerFillBrush",
                "FluentInfoFillBrush"
            ];

            foreach (string key in semanticFills)
            {
                Color darkFill = GetBrushColor(key, ThemeVariant.Dark);
                Assert.Equal(255, darkFill.A);
            }

            // Verify WCAG AA (>= 4.5:1) across Light and Dark
            foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Color baseBg = GetBrushColor("FluentBaseBackgroundBrush", theme);
                Color layerBg = CompositeOver(GetBrushColor("FluentLayerBackgroundBrush", theme), baseBg);
                Color cardBg = CompositeOver(GetBrushColor("FluentCardBackgroundBrush", theme), layerBg);
                Color cardSecBg = CompositeOver(GetBrushColor("FluentCardSecondaryBrush", theme), cardBg);

                Color textPrimary = GetBrushColor("FluentTextPrimaryBrush", theme);
                Color textSecondary = GetBrushColor("FluentTextSecondaryBrush", theme);
                Color accentBg = GetBrushColor("FluentAccentBrush", theme);
                Color textOnAccent = GetBrushColor("FluentTextOnAccentBrush", theme);

                AssertContrastAtLeast(textPrimary, baseBg, 4.5, $"{theme} TextPrimary/Base");
                AssertContrastAtLeast(textPrimary, layerBg, 4.5, $"{theme} TextPrimary/Layer");
                AssertContrastAtLeast(textPrimary, cardBg, 4.5, $"{theme} TextPrimary/Card");
                AssertContrastAtLeast(textPrimary, cardSecBg, 4.5, $"{theme} TextPrimary/CardSecondary");
                AssertContrastAtLeast(textSecondary, baseBg, 4.5, $"{theme} TextSecondary/Base");
                AssertContrastAtLeast(textSecondary, layerBg, 4.5, $"{theme} TextSecondary/Layer");
                AssertContrastAtLeast(textSecondary, cardBg, 4.5, $"{theme} TextSecondary/Card");
                AssertContrastAtLeast(textSecondary, cardSecBg, 4.5, $"{theme} TextSecondary/CardSecondary");
                AssertContrastAtLeast(textOnAccent, accentBg, 4.5, $"{theme} TextOnAccent/Accent");

                (string Fill, string Text)[] semanticPairs =
                [
                    ("FluentSuccessFillBrush", "FluentSuccessTextBrush"),
                    ("FluentWarningFillBrush", "FluentWarningTextBrush"),
                    ("FluentDangerFillBrush", "FluentDangerTextBrush"),
                    ("FluentInfoFillBrush", "FluentInfoTextBrush")
                ];

                foreach ((string fillKey, string textKey) in semanticPairs)
                {
                    Color fill = CompositeOver(GetBrushColor(fillKey, theme), cardBg);
                    Color semText = GetBrushColor(textKey, theme);
                    AssertContrastAtLeast(semText, fill, 4.5, $"{theme} {textKey}/{fillKey}");
                    AssertContrastAtLeast(textPrimary, fill, 4.5, $"{theme} TextPrimary/{fillKey}");
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void PressKey(
        Window window,
        Key key,
        RawInputModifiers modifiers,
        PhysicalKey physicalKey,
        string? symbol = null)
    {
        window.KeyPress(key, modifiers, physicalKey, symbol);
        window.KeyRelease(key, modifiers, physicalKey, symbol);
        Dispatcher.UIThread.RunJobs();
    }

    private static void AssertFocusInside(Window window, Control container, string context)
    {
        var focused = window.FocusManager?.GetFocusedElement() as Control;
        Assert.NotNull(focused);
        bool inside = ReferenceEquals(focused, container) || container.IsVisualAncestorOf(focused!);
        Assert.True(inside, $"Expected focus inside {container.Name} ({context}), actual focused: {focused!.GetType().Name} '{focused.Name}'.");
    }

    private static Color GetBrushColor(string resourceKey, ThemeVariant theme)
    {
        App.App app = Assert.IsType<App.App>(Application.Current);
        Assert.True(app.TryGetResource(resourceKey, theme, out object? resource), $"Missing resource '{resourceKey}' in {theme}.");
        ISolidColorBrush brush = Assert.IsAssignableFrom<ISolidColorBrush>(resource);
        return brush.Color;
    }

    private static Color CompositeOver(Color fg, Color bg)
    {
        if (fg.A == 255)
        {
            return fg;
        }

        double a = fg.A / 255.0;
        double invA = 1.0 - a;
        byte r = (byte)Math.Clamp((int)Math.Round(fg.R * a + bg.R * invA), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(fg.G * a + bg.G * invA), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(fg.B * a + bg.B * invA), 0, 255);
        return Color.FromArgb(255, r, g, b);
    }

    private static void AssertContrastAtLeast(Color fg, Color bg, double minRatio, string label)
    {
        Color effectiveFg = CompositeOver(fg, bg);
        double ratio = WcagContrastRatio(effectiveFg, bg);
        Assert.True(ratio >= minRatio, $"{label} contrast {ratio:F2}:1 < {minRatio:F1}:1 (fg={effectiveFg}, bg={bg}).");
    }

    private static double WcagContrastRatio(Color c1, Color c2)
    {
        double l1 = RelativeLuminance(c1);
        double l2 = RelativeLuminance(c2);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private TestHarness CreateHarness(bool withOutputDevices = false)
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        if (withOutputDevices)
        {
            fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        }

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
            settings: settingsStore.Load(),
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        var keyboardMapper = new KeyboardMidiMapper(clock);
        var clickPlayer = new RecordingMetronomeClickPlayer();

        var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            keyboardMapper,
            clickPlayer);

        return new TestHarness(clock, settingsStore, libraryService, runHistoryStore, fakeInput, fakeOutput, deviceManager, engine, clickPlayer, vm);
    }

    private sealed class RecordingMetronomeClickPlayer : IMetronomeClickPlayer
    {
        public void PlayClick(bool isDownbeat)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class TestHarness : IDisposable
    {
        public TestHarness(
            FakePracticeClock clock,
            SettingsStore settingsStore,
            LibraryService libraryService,
            RunHistoryStore runHistoryStore,
            FakeMidiInput fakeInput,
            FakeMidiOutput fakeOutput,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            RecordingMetronomeClickPlayer clickPlayer,
            MainViewModel viewModel)
        {
            Clock = clock;
            SettingsStore = settingsStore;
            LibraryService = libraryService;
            RunHistoryStore = runHistoryStore;
            FakeInput = fakeInput;
            FakeOutput = fakeOutput;
            DeviceManager = deviceManager;
            Engine = engine;
            ClickPlayer = clickPlayer;
            ViewModel = viewModel;
        }

        public FakePracticeClock Clock
        {
            get;
        }
        public SettingsStore SettingsStore
        {
            get;
        }
        public LibraryService LibraryService
        {
            get;
        }
        public RunHistoryStore RunHistoryStore
        {
            get;
        }
        public FakeMidiInput FakeInput
        {
            get;
        }
        public FakeMidiOutput FakeOutput
        {
            get;
        }
        public MidiDeviceManager DeviceManager
        {
            get;
        }
        public PracticeEngine Engine
        {
            get;
        }
        public RecordingMetronomeClickPlayer ClickPlayer
        {
            get;
        }
        public MainViewModel ViewModel
        {
            get;
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
