using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class R2TouchTargetsAndUiaTests
{
    [AvaloniaFact]
    public void T1_R2_01a_TouchUiProbe_TabNavSettingsSpinnersAndFocusSuppression_PositiveControl()
    {
        using var harness = new E2EAppHarness("t1_r2_01a");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            using var touch = new TouchUiProbe();

            Button? navSettings = window.FindControl<Button>("NavSettingsButton");
            Button? navPractice = window.FindControl<Button>("NavPracticeButton");
            Button? navProgress = window.FindControl<Button>("NavProgressButton");
            Button? navLibrary = window.FindControl<Button>("NavLibraryButton");
            Assert.NotNull(navSettings);
            Assert.NotNull(navPractice);
            Assert.NotNull(navProgress);
            Assert.NotNull(navLibrary);

            touch.TapControl(window, navSettings!);
            FlushUiAndRender(window);
            Assert.True(harness.ViewModel.IsSettingsActive, "Tapping NavSettingsButton via TouchUiProbe did not activate Settings.");

            // Positive control: SettingsView ResetLatencyButton & LatencyOffsetInput spinners inside ScrollViewer.
            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            var latencyInput = settingsView!.FindControl<NumericUpDown>("LatencyOffsetInput");
            var resetLatencyBtn = settingsView.FindControl<Button>("ResetLatencyButton");
            Assert.NotNull(latencyInput);
            Assert.NotNull(resetLatencyBtn);

            harness.ViewModel.Settings.LatencyOffsetMs = 15m;
            FlushUiAndRender(window);
            touch.TapControl(window, resetLatencyBtn!);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0m, latencyInput!.Value);

            List<RepeatButton> latencySpinners = latencyInput
                .GetVisualDescendants()
                .OfType<RepeatButton>()
                .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled)
                .ToList();
            Assert.True(latencySpinners.Count >= 2, $"Expected >= 2 RepeatButton spinners on LatencyOffsetInput, found {latencySpinners.Count}.");

            decimal beforeLatency = latencyInput.Value ?? 0m;
            touch.TapControl(window, latencySpinners[0]);
            Dispatcher.UIThread.RunJobs();
            decimal afterLatency = latencyInput.Value ?? 0m;
            if (afterLatency == beforeLatency)
            {
                touch.TapControl(window, latencySpinners[1]);
                Dispatcher.UIThread.RunJobs();
                afterLatency = latencyInput.Value ?? 0m;
            }

            Assert.NotEqual(beforeLatency, afterLatency);

            // Positive control: tapping TextBox sets KeyboardInputRouter.IsTextInputFocused == true.
            var rightColorBox = settingsView.FindControl<TextBox>("RightHandColorTextBox");
            Assert.NotNull(rightColorBox);
            touch.TapControl(window, rightColorBox!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                KeyboardInputRouter.IsTextInputFocused(window.FocusManager?.GetFocusedElement()),
                "Tapping RightHandColorTextBox did not register IsTextInputFocused == true.");
            Assert.False(
                harness.ViewModel.HandleKeyDown(Key.Space, KeyModifiers.None, isTextInputFocused: true),
                "HandleKeyDown should suppress shortcut handling while text input is focused.");

            touch.TapControl(window, navProgress!);
            FlushUiAndRender(window);
            Assert.True(harness.ViewModel.IsProgressActive, "Tapping NavProgressButton via TouchUiProbe did not activate Progress.");

            touch.TapControl(window, navLibrary!);
            FlushUiAndRender(window);
            Assert.True(harness.ViewModel.IsLibraryActive, "Tapping NavLibraryButton via TouchUiProbe did not activate Library.");

            var practiceSelectedBtn = window.FindControl<UserControl>("LibraryWorkspace")!
                .FindControl<Button>("PracticeSelectedSongButton");
            Assert.NotNull(practiceSelectedBtn);
            touch.TapControl(window, practiceSelectedBtn!);
            WaitForCondition(window, () => harness.ViewModel.IsPracticeActive);
            Assert.True(harness.ViewModel.IsPracticeActive, "Tapping PracticeSelectedSongButton did not activate Practice.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R2_02a_ExistingNamedComboBoxes_ExposeNonEmptyUiaNames_PositiveControl()
    {
        using var harness = new E2EAppHarness("t1_r2_02a");
        harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            string[] expectedNamedComboBoxes =
            [
                "InputDeviceComboBox",
                "OutputModeComboBox",
                "ThemeComboBox",
                "ModeComboBox",
                "HandComboBox",
                "ViewModeComboBox",
                "QuantizationComboBox"
            ];

            foreach (string name in expectedNamedComboBoxes)
            {
                ComboBox? cb = window.FindControl<ComboBox>(name)
                    ?? window.FindControl<UserControl>("PracticeWorkspace")?.FindControl<ComboBox>(name);
                Assert.NotNull(cb);
                string peerName = UiaAutomationProbe.GetPeerName(cb!);
                Assert.False(
                    string.IsNullOrWhiteSpace(peerName),
                    $"Existing ComboBox '{name}' had empty UIA peer Name.");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R2_03a_PracticeNumericInputFocus_SuppressesShortcutRouting_PositiveControl()
    {
        using var harness = new E2EAppHarness("t1_r2_03a");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            using var touch = new TouchUiProbe();
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);

            var loopStart = practiceView!.FindControl<NumericUpDown>("LoopStartInput");
            Assert.NotNull(loopStart);

            touch.TapControl(window, loopStart!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                KeyboardInputRouter.IsTextInputFocused(window.FocusManager?.GetFocusedElement()),
                "Tapping LoopStartInput did not suppress KeyboardInputRouter shortcuts.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R2_01_PracticeNumericInputs_TouchEditableWithoutHardwareKeyboard()
    {
        using var harness = new E2EAppHarness("t1_r2_01_p03");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Verify Touch Keyboard / InputPane readiness query does not throw on desktop or touch devices.
            var inputPane = TopLevel.GetTopLevel(window)?.InputPane;
            _ = inputPane?.State;

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);

            using var touch = new TouchUiProbe();

            var inputs = new (string Name, Func<decimal?> ReadVmValue)[]
            {
                ("LoopStartInput", () => harness.ViewModel.Practice.LoopStartBar),
                ("LoopEndInput", () => harness.ViewModel.Practice.LoopEndBar),
                ("SpeedTrainerStartInput", () => harness.ViewModel.Practice.SpeedTrainerStartTempo),
                ("SpeedTrainerThresholdInput", () => harness.ViewModel.Practice.SpeedTrainerThreshold)
            };

            foreach ((string name, Func<decimal?> readVmValue) in inputs)
            {
                var nud = practiceView!.FindControl<NumericUpDown>(name);
                Assert.NotNull(nud);
                Assert.True(nud!.IsEffectivelyVisible && nud.IsEffectivelyEnabled, $"{name} is not visible/enabled.");

                // 1. Tapping the numeric editor focuses it, suppresses keyboard shortcuts/PC piano, and readies Touch Keyboard text input.
                TextBox? innerEdit = nud.GetVisualDescendants()
                    .OfType<TextBox>()
                    .FirstOrDefault(tb => string.Equals(tb.Name, "PART_TextBox", StringComparison.Ordinal))
                    ?? nud.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
                Assert.NotNull(innerEdit);
                Assert.True(
                    innerEdit!.IsEffectivelyVisible && innerEdit.IsEffectivelyEnabled && !innerEdit.IsReadOnly && innerEdit.IsHitTestVisible,
                    $"{name} inner TextBox is not touch-editable (visible={innerEdit.IsEffectivelyVisible}, enabled={innerEdit.IsEffectivelyEnabled}, readOnly={innerEdit.IsReadOnly}, hitTest={innerEdit.IsHitTestVisible}).");

                touch.TapControl(window, nud);
                Dispatcher.UIThread.RunJobs();
                Assert.True(
                    KeyboardInputRouter.IsTextInputFocused(window.FocusManager?.GetFocusedElement()),
                    $"Tapping {name} did not focus an input element recognized by KeyboardInputRouter.IsTextInputFocused.");
                Assert.False(
                    harness.ViewModel.HandleKeyDown(Key.Space, KeyModifiers.None, isTextInputFocused: true),
                    $"HandleKeyDown should suppress shortcut handling while {name} is touch-focused.");

                // 2. Touch-editable increment & decrement affordances (either internal RepeatButton spinners OR sibling touch +/- Buttons)
                // must be visible and functional in BOTH directions without a hardware keyboard.
                List<Button> steppers = FindTouchSteppers(practiceView, nud, name);
                Assert.True(
                    steppers.Count >= 2,
                    $"{name} lacks visible touch increment/decrement steppers (found {steppers.Count}; P0-3 requires touch editability via RepeatButton spinners or sibling +/- buttons without a hardware keyboard).");

                VerifyBothStepperDirections(touch, window, nud, steppers, name, readVmValue);
            }

            // 3. Verify Loop values edited by touch sync cleanly into PracticeEngine.Snapshot when Set is tapped.
            Button? setLoopButton = practiceView!
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => string.Equals(b.Content?.ToString(), "Set", StringComparison.Ordinal));
            Assert.NotNull(setLoopButton);
            touch.TapControl(window, setLoopButton!);
            Dispatcher.UIThread.RunJobs();

            Assert.True(harness.Engine.Snapshot.IsLoopEnabled, "Applying touch-edited loop bars did not enable loop on PracticeEngine.Snapshot.");
            Assert.Equal((int)(harness.ViewModel.Practice.LoopStartBar ?? 1m), harness.Engine.Snapshot.LoopStartBar);
            Assert.Equal((int)(harness.ViewModel.Practice.LoopEndBar ?? 1m), harness.Engine.Snapshot.LoopEndBar);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void T1_R2_02_InteractiveTouchTargets_Meet40x40MinimumAndPreserve1024x640Usability(
        double width,
        double height)
    {
        using var harness = new E2EAppHarness("t1_r2_02_p18", portBusyInitially: true);
        byte[] multiTrackMidi = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 4, notesPerBar: 6, tracks: 2);
        harness.ImportFixture("touch_targets_multitrack.mid", multiTrackMidi, selectInLibrary: true);

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var undersized = new List<string>();

            // 1. Shell & LibraryView
            var headerBar = window.FindControl<Border>("HeaderBar");
            var navPane = window.FindControl<Border>("NavigationPane");
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace");
            Assert.NotNull(headerBar);
            Assert.NotNull(navPane);
            Assert.NotNull(libraryView);

            CollectUndersized(headerBar!, window, $"Header@{width}x{height}", undersized);
            CollectUndersized(navPane!, window, $"NavPane@{width}x{height}", undersized);
            CollectUndersized(libraryView!, window, $"LibraryView@{width}x{height}", undersized);

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "HeaderBar",
                ["InputDeviceComboBox", "InputBadgeBorder", "RetryMidiButton", "OutputModeComboBox", "OutputWarningBorder", "PcPianoToggleButton", "ThemeComboBox"],
                width,
                height);
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "NavigationPane",
                ["NavLibraryButton", "NavPracticeButton", "NavProgressButton", "NavSettingsButton", "HelpButton"],
                width,
                height);
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "LibraryWorkspace",
                ["ImportMidiButton", "PracticeSelectedSongButton"],
                width,
                height);

            // 2. PracticeView (SplitView + SpeedTrainer ON) + layout non-collapse & no overlap at 1024x640
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var timeline = practiceView!.FindControl<TopTimelineControl>("TimelineControl");
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas");
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas");
            Assert.NotNull(timeline);
            Assert.NotNull(sheetCanvas);
            Assert.NotNull(fallingCanvas);

            TouchTargetMetrics timelineMetrics = TouchUiProbe.MeasureTouchTarget(timeline!, window);
            if (!timelineMetrics.MeetsMin40x40)
            {
                undersized.Add(
                    $"PracticeView@{width}x{height} TimelineControl={timelineMetrics.EffectiveHitBoundsInWindow.Width:F1}x{timelineMetrics.EffectiveHitBoundsInWindow.Height:F1}");
            }

            CollectUndersized(practiceView, window, $"PracticeView@{width}x{height}", undersized);

            // Verify 1024x640 SplitView remains usable and non-overlapping
            if (sheetCanvas!.Bounds.Height < 150.0)
            {
                undersized.Add($"SplitView@{width}x{height} SheetMusicCanvas collapsed to {sheetCanvas.Bounds.Height:F1} DIPs (< 150).");
            }

            double kbHeight = Math.Clamp(fallingCanvas!.Bounds.Height * 0.22, 88.0, 140.0);
            if (fallingCanvas.Bounds.Height - kbHeight < 100.0)
            {
                undersized.Add($"SplitView@{width}x{height} FallingNotesCanvas falling zone collapsed to {fallingCanvas.Bounds.Height - kbHeight:F1} DIPs (< 100).");
            }

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                [
                    "TimelineControl",
                    "PlayPauseButton",
                    "RestartButton",
                    "StopButton",
                    "ModeComboBox",
                    "HandComboBox",
                    "TempoDownButton",
                    "TempoUpButton",
                    "LoopStartInput",
                    "FallSpeedSlider",
                    "SpeedTrainerCheckBox",
                    "ViewModeComboBox",
                    "SheetMusicCanvas",
                    "FallingNotesCanvas"
                ],
                width,
                height);

            // 3. ProgressView
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace");
            Assert.NotNull(progressView);
            Assert.NotNull(progressView!.FindControl<ComboBox>("ProgressSongFilterComboBox"));
            Assert.NotNull(progressView.FindControl<Button>("ProgressRefreshButton"));
            CollectUndersized(progressView, window, $"ProgressView@{width}x{height}", undersized);

            // 4. SettingsView
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            CollectUndersized(settingsView!, window, $"SettingsView@{width}x{height}", undersized);
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "SettingsWorkspace",
                ["ResetDefaultsButton", "SettingsInputDeviceComboBox", "SettingsOutputModeComboBox", "SettingsOutputDeviceComboBox", "SettingsThemeComboBox", "LatencyOffsetInput", "LaunchCalibrationButton"],
                width,
                height);

            // 5. CalibrationDialog (enabled + action controls including TapBeatButton and SaveCalibrationButton)
            harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(harness.ViewModel.IsCalibrationOpen, "Calibration overlay did not open.");
            var calibrationOverlay = window.FindControl<UserControl>("CalibrationOverlay");
            Assert.NotNull(calibrationOverlay);
            CollectUndersized(calibrationOverlay!, window, $"CalibrationDialog@{width}x{height}", undersized);
            CheckNamedTargetsEvenIfDisabled(
                calibrationOverlay!,
                window,
                $"CalibrationDialog@{width}x{height}",
                ["CancelCalibrationButton", "CalibrationBpmInput", "StartCalibrationButton", "TapBeatButton", "SaveCalibrationButton"],
                undersized);
            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // 6. PostRunSummaryView
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var summaryOverlay = window.FindControl<UserControl>("PostRunSummaryOverlay");
            Assert.NotNull(summaryOverlay);
            CollectUndersized(summaryOverlay!, window, $"PostRunSummaryView@{width}x{height}", undersized);
            harness.ViewModel.IsPostRunSummaryOpen = false;
            Dispatcher.UIThread.RunJobs();

            // 7. ShortcutsHelpOverlay
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay");
            Assert.NotNull(helpOverlay);
            CollectUndersized(helpOverlay!, window, $"ShortcutsHelpOverlay@{width}x{height}", undersized);
            harness.ViewModel.CloseHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.True(
                undersized.Count == 0,
                $"Found {undersized.Count} interactive touch target(s) below 40x40 DIPs at {width}x{height}:{Environment.NewLine}{string.Join(Environment.NewLine, undersized.Take(25))}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R2_03_All11EditNodesAnd5ComboBoxes_ExposeNonEmptyUiaNames_InProc()
    {
        using var harness = new E2EAppHarness("t1_r2_03_p19");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            var missingNames = new List<string>();

            // 1. PracticeView: 4 NumericUpDown PART_TextBox Edit nodes
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);

            string[] practiceNumericIds =
            [
                "LoopStartInput",
                "LoopEndInput",
                "SpeedTrainerStartInput",
                "SpeedTrainerThresholdInput"
            ];

            foreach (string id in practiceNumericIds)
            {
                var nud = practiceView!.FindControl<NumericUpDown>(id);
                Assert.NotNull(nud);
                AvaloniaPeerInfo? editPeer = UiaAutomationProbe.FindNumericUpDownEditPeer(nud!);
                if (!editPeer.HasValue || string.IsNullOrWhiteSpace(editPeer.Value.Name))
                {
                    missingNames.Add($"PracticeView.{id} inner Edit peer Name is empty.");
                }
            }

            // 2. ProgressView: ProgressSongFilterComboBox
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace");
            Assert.NotNull(progressView);
            var progressFilterCb = progressView!.FindControl<ComboBox>("ProgressSongFilterComboBox");
            Assert.NotNull(progressFilterCb);
            if (string.IsNullOrWhiteSpace(UiaAutomationProbe.GetPeerName(progressFilterCb!)))
            {
                missingNames.Add("ProgressView.ProgressSongFilterComboBox peer Name is empty.");
            }

            // 3. SettingsView: 4 NumericUpDown Edit nodes + 2 TextBox Edit nodes + 4 ComboBoxes
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);

            string[] settingsNumericIds =
            [
                "LatencyOffsetInput",
                "PerfectMsInput",
                "GoodMsInput",
                "OkMsInput"
            ];

            foreach (string id in settingsNumericIds)
            {
                var nud = settingsView!.FindControl<NumericUpDown>(id);
                Assert.NotNull(nud);
                AvaloniaPeerInfo? editPeer = UiaAutomationProbe.FindNumericUpDownEditPeer(nud!);
                if (!editPeer.HasValue || string.IsNullOrWhiteSpace(editPeer.Value.Name))
                {
                    missingNames.Add($"SettingsView.{id} inner Edit peer Name is empty.");
                }
            }

            string[] settingsTextBoxIds = ["RightHandColorTextBox", "LeftHandColorTextBox"];
            foreach (string id in settingsTextBoxIds)
            {
                var tb = settingsView!.FindControl<TextBox>(id);
                Assert.NotNull(tb);
                if (string.IsNullOrWhiteSpace(UiaAutomationProbe.GetPeerName(tb!)))
                {
                    missingNames.Add($"SettingsView.{id} TextBox peer Name is empty.");
                }
            }

            string[] settingsComboIds =
            [
                "SettingsInputDeviceComboBox",
                "SettingsOutputModeComboBox",
                "SettingsOutputDeviceComboBox",
                "SettingsThemeComboBox"
            ];

            foreach (string id in settingsComboIds)
            {
                var cb = settingsView!.FindControl<ComboBox>(id);
                Assert.NotNull(cb);
                if (string.IsNullOrWhiteSpace(UiaAutomationProbe.GetPeerName(cb!)))
                {
                    missingNames.Add($"SettingsView.{id} ComboBox peer Name is empty.");
                }
            }

            // 4. CalibrationDialog: CalibrationBpmInput inner Edit peer
            var launchCalBtn = settingsView!.FindControl<Button>("LaunchCalibrationButton");
            Assert.NotNull(launchCalBtn);
            harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(harness.ViewModel.IsCalibrationOpen, "Calibration overlay did not open.");

            var calibrationOverlay = window.FindControl<UserControl>("CalibrationOverlay");
            Assert.NotNull(calibrationOverlay);
            var calBpmInput = calibrationOverlay!.FindControl<NumericUpDown>("CalibrationBpmInput");
            Assert.NotNull(calBpmInput);
            AvaloniaPeerInfo? calEditPeer = UiaAutomationProbe.FindNumericUpDownEditPeer(calBpmInput!);
            if (!calEditPeer.HasValue || string.IsNullOrWhiteSpace(calEditPeer.Value.Name))
            {
                missingNames.Add("CalibrationDialog.CalibrationBpmInput inner Edit peer Name is empty.");
            }

            Assert.True(
                missingNames.Count == 0,
                $"UIA AutomationProperties.Name missing on {missingNames.Count} control(s):{Environment.NewLine}{string.Join(Environment.NewLine, missingNames)}");
        }
        finally
        {
            window.Close();
        }
    }

    private static void FlushUiAndRender(Window window)
    {
        using WriteableBitmap _ = HeadlessUiProbe.CaptureFrame(window);
        Dispatcher.UIThread.RunJobs();
    }

    private static void WaitForCondition(Window window, Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        FlushUiAndRender(window);
    }

    private static List<Button> FindTouchSteppers(UserControl practiceView, NumericUpDown nud, string nudName)
    {
        List<Button> internalSpinners = nud
            .GetVisualDescendants()
            .OfType<RepeatButton>()
            .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled)
            .Cast<Button>()
            .ToList();
        if (internalSpinners.Count >= 2)
        {
            return internalSpinners;
        }

        string prefix = nudName.EndsWith("Input", StringComparison.Ordinal)
            ? nudName[..^"Input".Length]
            : nudName;

        List<Button> namedSiblings = practiceView
            .GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.IsEffectivelyVisible &&
                        b.IsEffectivelyEnabled &&
                        !nud.IsVisualAncestorOf(b) &&
                        b.Name is not null &&
                        b.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                        IsStepperButton(b))
            .ToList();
        if (namedSiblings.Count >= 2)
        {
            return namedSiblings;
        }

        if (nud.Parent is Control directParent &&
            directParent.GetVisualDescendants().OfType<NumericUpDown>().Count() == 1)
        {
            List<Button> wrappedSteppers = directParent
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.IsEffectivelyVisible &&
                            b.IsEffectivelyEnabled &&
                            !nud.IsVisualAncestorOf(b) &&
                            IsStepperButton(b))
                .ToList();
            if (wrappedSteppers.Count >= 2)
            {
                return wrappedSteppers;
            }
        }

        if (nud.Parent is Panel panel)
        {
            int idx = panel.Children.IndexOf(nud);
            if (idx >= 0)
            {
                var adjacent = new List<Button>();
                for (int i = idx - 1; i >= 0; i--)
                {
                    if (panel.Children[i] is Button b && b.IsEffectivelyVisible && b.IsEffectivelyEnabled && IsStepperButton(b))
                    {
                        adjacent.Add(b);
                    }
                    else
                    {
                        break;
                    }
                }

                for (int i = idx + 1; i < panel.Children.Count; i++)
                {
                    if (panel.Children[i] is Button b && b.IsEffectivelyVisible && b.IsEffectivelyEnabled && IsStepperButton(b))
                    {
                        adjacent.Add(b);
                    }
                    else
                    {
                        break;
                    }
                }

                if (adjacent.Count >= 2)
                {
                    return adjacent;
                }
            }
        }

        return internalSpinners;
    }

    private static bool IsStepperButton(Button button)
    {
        string content = button.Content?.ToString()?.Trim() ?? string.Empty;
        if (content is "+" or "-" or "−" or "▲" or "▼" or "‹" or "›")
        {
            return true;
        }

        string name = button.Name ?? string.Empty;
        return name.Contains("Up", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Down", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Inc", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Dec", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Plus", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Minus", StringComparison.OrdinalIgnoreCase);
    }

    private static void VerifyBothStepperDirections(
        TouchUiProbe touch,
        Window window,
        NumericUpDown nud,
        IReadOnlyList<Button> steppers,
        string name,
        Func<decimal?> readVmValue)
    {
        decimal initial = nud.Value ?? 0m;
        bool sawIncrease = false;
        bool sawDecrease = false;

        // Pass 1 & 2: tap each stepper; if at min/max boundary on first tap, tapping the opposite stepper moves away so the second pass exercises the reverse direction.
        for (int pass = 0; pass < 2 && !(sawIncrease && sawDecrease); pass++)
        {
            foreach (Button stepper in steppers)
            {
                decimal before = nud.Value ?? 0m;
                touch.TapControl(window, stepper);
                Dispatcher.UIThread.RunJobs();
                decimal after = nud.Value ?? 0m;

                if (after > before)
                {
                    sawIncrease = true;
                    Assert.Equal(after, readVmValue());
                }
                else if (after < before)
                {
                    sawDecrease = true;
                    Assert.Equal(after, readVmValue());
                }
            }
        }

        Assert.True(
            sawIncrease && sawDecrease,
            $"Tapping touch steppers on {name} (initial={initial}) did not exercise BOTH increment and decrement directions (sawIncrease={sawIncrease}, sawDecrease={sawDecrease}).");
    }

    private static void CollectUndersized(Control root, Window window, string scopeLabel, List<string> undersized)
    {
        foreach (Control control in root.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible || !control.IsEffectivelyEnabled)
            {
                continue;
            }

            if (control is not (Button or ComboBox or TextBox or NumericUpDown or CheckBox or Slider))
            {
                continue;
            }

            if (IsScrollBarOrSliderTemplatePart(control))
            {
                continue;
            }

            if (control.TranslatePoint(new Point(0, 0), window) is null)
            {
                continue;
            }

            TouchTargetMetrics metric = TouchUiProbe.MeasureTouchTarget(control, window);
            if (!metric.MeetsMin40x40)
            {
                undersized.Add(
                    $"{scopeLabel} {metric.ControlType} '{metric.Name}'={metric.EffectiveHitBoundsInWindow.Width:F1}x{metric.EffectiveHitBoundsInWindow.Height:F1}");
            }
        }
    }

    private static void CheckNamedTargetsEvenIfDisabled(
        Control root,
        Window window,
        string scopeLabel,
        IReadOnlyList<string> controlNames,
        List<string> undersized)
    {
        foreach (string controlName in controlNames)
        {
            Control? control = root.FindControl<Control>(controlName);
            if (control is null || !control.IsEffectivelyVisible)
            {
                undersized.Add($"{scopeLabel} missing visible interactive control '{controlName}'.");
                continue;
            }

            TouchTargetMetrics metric = TouchUiProbe.MeasureTouchTarget(control, window);
            if (!metric.MeetsMin40x40)
            {
                undersized.Add(
                    $"{scopeLabel} {metric.ControlType} '{metric.Name}'={metric.EffectiveHitBoundsInWindow.Width:F1}x{metric.EffectiveHitBoundsInWindow.Height:F1}");
            }
        }
    }

    private static bool IsScrollBarOrSliderTemplatePart(Control control)
    {
        if (control is not RepeatButton rb)
        {
            return false;
        }

        if (rb.TemplatedParent is ScrollBar or Track or Slider)
        {
            return true;
        }

        return rb.Name is "PART_LineUpButton" or "PART_PageUpButton" or "PART_LineDownButton" or "PART_PageDownButton"
            || (rb.Name is "PART_DecreaseButton" or "PART_IncreaseButton" && rb.FindAncestorOfType<Slider>() is not null);
    }
}

[Collection("MemoryAndPackagingSerial")]
public sealed class R2LiveUiaAutomationTests
{
    [Fact]
    public void T1_R2_04_LiveProcess_UiaEditAndComboBoxNames_AllPopulated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t1_r2_04_live_uia");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox);
        string dataDir = sandbox.GetPath("data");
        // Hidden controls are not in the UI Automation tree. The Practice options start collapsed, so open them;
        // otherwise the four loop and Speed Trainer inputs this test counts are not there to name.
        var settings = new AppSettings
        {
            ViewMode = PracticeViewMode.SplitView,
            OutputMode = MidiOutputMode.None,
            ShowAllPracticeControls = true
        };
        LiveProcessProbe.SeedDataDirectory(dataDir, settings, E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));

        using LiveProcessSession session = LiveProcessProbe.Launch(exePath, dataDir);
        var failures = new List<string>();
        int totalUniqueEdits = 0;
        var observedComboIds = new HashSet<string>(StringComparer.Ordinal);
        var settingsBaselineEditKeys = new HashSet<string>(StringComparer.Ordinal);
        var settingsBaselineComboKeys = new HashSet<string>(StringComparer.Ordinal);

        // 1. Library workspace
        Assert.True(session.WaitForAutomationId("ImportMidiButton", timeoutMs: 10_000), "LibraryView ImportMidiButton did not appear.");
        CollectUiaNameViolations(session, "LibraryView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 2. Practice workspace
        Assert.True(session.WaitForAutomationId("PracticeSelectedSongButton", timeoutMs: 10_000), "PracticeSelectedSongButton not enabled.");
        Assert.True(session.InvokeButton("PracticeSelectedSongButton"), "Failed to invoke PracticeSelectedSongButton.");
        Assert.True(session.WaitForAutomationId("PlayPauseButton", timeoutMs: 10_000), "PracticeView PlayPauseButton did not appear.");
        CollectUiaNameViolations(session, "PracticeView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 3. Progress workspace
        Assert.True(session.InvokeButton("NavProgressButton"), "Failed to invoke NavProgressButton.");
        Assert.True(session.WaitForAutomationId("ProgressSongFilterComboBox", timeoutMs: 10_000), "ProgressSongFilterComboBox did not appear.");
        CollectUiaNameViolations(session, "ProgressView", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: null);

        // 4. Settings workspace (capture keys so CalibrationDialog overlay deduplicates background SettingsView controls cleanly)
        Assert.True(session.InvokeButton("NavSettingsButton"), "Failed to invoke NavSettingsButton.");
        Assert.True(session.WaitForAutomationId("SettingsInputDeviceComboBox", timeoutMs: 10_000), "SettingsInputDeviceComboBox did not appear.");
        CollectUiaNameViolations(
            session,
            "SettingsView",
            failures,
            ref totalUniqueEdits,
            observedComboIds,
            excludeKeys: null,
            capturedEditKeys: settingsBaselineEditKeys,
            capturedComboKeys: settingsBaselineComboKeys);

        // 5. Calibration overlay (never silently skip)
        Assert.True(session.WaitForAutomationId("LaunchCalibrationButton", timeoutMs: 10_000), "SettingsView LaunchCalibrationButton did not appear.");
        Assert.True(session.InvokeButton("LaunchCalibrationButton"), "Failed to invoke LaunchCalibrationButton.");
        Assert.True(
            session.WaitForAutomationId("StartCalibrationButton", timeoutMs: 10_000, requireEnabled: false),
            "CalibrationDialog StartCalibrationButton did not appear.");

        var calExcludeKeys = new HashSet<string>(settingsBaselineEditKeys, StringComparer.Ordinal);
        calExcludeKeys.UnionWith(settingsBaselineComboKeys);
        CollectUiaNameViolations(session, "CalibrationDialog", failures, ref totalUniqueEdits, observedComboIds, excludeKeys: calExcludeKeys);

        var (cleanClose, exitCode) = session.CloseCleanly();
        Assert.True(cleanClose, "Stavefall.App.exe did not close cleanly after live UIA inspection.");
        Assert.Equal(0, exitCode);

        Assert.True(totalUniqueEdits >= 11, $"Expected at least 11 unique live Edit UIA nodes across views (4 Practice + 6 Settings + 1 Calibration), observed {totalUniqueEdits}.");
        Assert.Contains("ProgressSongFilterComboBox", observedComboIds);
        Assert.Contains("SettingsInputDeviceComboBox", observedComboIds);
        Assert.Contains("SettingsOutputModeComboBox", observedComboIds);
        Assert.Contains("SettingsOutputDeviceComboBox", observedComboIds);
        Assert.Contains("SettingsThemeComboBox", observedComboIds);

        Assert.True(
            failures.Count == 0,
            $"Live Win32 UIA tree contained {failures.Count} Edit/ComboBox node(s) with empty Name:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}");
    }

    private static void CollectUiaNameViolations(
        LiveProcessSession session,
        string viewLabel,
        List<string> failures,
        ref int totalUniqueEdits,
        HashSet<string> observedComboIds,
        HashSet<string>? excludeKeys,
        HashSet<string>? capturedEditKeys = null,
        HashSet<string>? capturedComboKeys = null)
    {
        var (edits, combos) = session.InspectUiaEditAndComboBoxes();

        foreach (WinUiaNodeInfo edit in edits)
        {
            string key = BuildNodeKey(edit);
            capturedEditKeys?.Add(key);
            if (excludeKeys is not null && excludeKeys.Contains(key))
            {
                continue;
            }

            totalUniqueEdits++;
            if (string.IsNullOrWhiteSpace(edit.Name))
            {
                failures.Add($"[{viewLabel}] ControlType.Edit (AutomationId='{edit.AutomationId}', Class='{edit.ClassName}', Offscreen={edit.IsOffscreen}) has empty UIA Name.");
            }
        }

        foreach (WinUiaNodeInfo combo in combos)
        {
            if (!string.IsNullOrWhiteSpace(combo.AutomationId))
            {
                observedComboIds.Add(combo.AutomationId);
            }

            string key = BuildNodeKey(combo);
            capturedComboKeys?.Add(key);
            if (excludeKeys is not null && excludeKeys.Contains(key))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(combo.Name))
            {
                failures.Add($"[{viewLabel}] ControlType.ComboBox (AutomationId='{combo.AutomationId}', Class='{combo.ClassName}', Offscreen={combo.IsOffscreen}) has empty UIA Name.");
            }
        }
    }

    private static string BuildNodeKey(WinUiaNodeInfo node)
        => FormattableString.Invariant(
            $"{node.ControlTypeId}|{node.AutomationId}|{node.ClassName}|{Math.Round(node.BoundingRectangle.X)}|{Math.Round(node.BoundingRectangle.Y)}|{Math.Round(node.BoundingRectangle.Width)}|{Math.Round(node.BoundingRectangle.Height)}");
}
