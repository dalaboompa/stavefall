using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class R2TouchGesturesOskAndCanvasTests
{
    [AvaloniaFact]
    public void T2_R2_01a_TimelineTouchTapSeekAndMouseShiftDragLoop_PositiveControl()
    {
        using var harness = new E2EAppHarness("t2_r2_01a");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var timeline = practiceView!.FindControl<TopTimelineControl>("TimelineControl");
            Assert.NotNull(timeline);

            using var touch = new TouchUiProbe();
            touch.TapControl(window, timeline!, new Point(0.50, 0.50));
            Dispatcher.UIThread.RunJobs();

            Assert.True(
                harness.Engine.Snapshot.CurrentSongMs > 0.0,
                "Touch tap on TimelineControl did not seek song position.");
            Assert.False(
                harness.Engine.Snapshot.IsLoopEnabled,
                "Single touch tap on TimelineControl should seek without enabling loop.");

            HeadlessUiProbe.DragTimelineLoop(window, timeline!, 0.20, 0.60);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                harness.Engine.Snapshot.IsLoopEnabled,
                "Positive control mouse Shift+Drag did not enable loop on TimelineControl.");
            Assert.True(
                harness.Engine.Snapshot.LoopStartBar < harness.Engine.Snapshot.LoopEndBar,
                $"Expected LoopStartBar < LoopEndBar, got {harness.Engine.Snapshot.LoopStartBar}..{harness.Engine.Snapshot.LoopEndBar}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_01b_TimelineTouchLoopSelection_SelectsBarRangeWithoutShiftOrMouse()
    {
        using var harness = new E2EAppHarness("t2_r2_01b_p04");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var timeline = practiceView!.FindControl<TopTimelineControl>("TimelineControl");
            Assert.NotNull(timeline);

            using var touch = new TouchUiProbe();
            TouchHoldAndDragTimeline(touch, window, timeline!, 0.20, 0.60, holdMs: 550);

            int totalBars = Math.Max(1, (int)harness.ViewModel.Practice.MaxBarNumber);
            PracticeRenderSnapshot snap = harness.Engine.Snapshot;
            Assert.True(
                snap.IsLoopEnabled,
                "Touch hold-and-drag on TopTimelineControl did not enable loop selection (P0-4 requires touch loop selection without Shift or right mouse button).");
            Assert.True(
                harness.ViewModel.Practice.IsLoopEnabled,
                "PracticeViewModel.IsLoopEnabled did not sync after touch loop selection.");
            Assert.True(
                snap.LoopStartBar >= 1 && snap.LoopStartBar < snap.LoopEndBar && snap.LoopEndBar <= totalBars,
                $"Touch loop bar range {snap.LoopStartBar}..{snap.LoopEndBar} invalid for TotalBars={totalBars}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_01c_TimelineTouchLoopSelection_OutOfBoundsAndInvertedDrag_ClampsCleanly()
    {
        using var harness = new E2EAppHarness("t2_r2_01c_p04");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var timeline = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<TopTimelineControl>("TimelineControl")!;

            using var touch = new TouchUiProbe();

            int totalBars = Math.Max(1, (int)harness.ViewModel.Practice.MaxBarNumber);

            // 1. Inverted right-to-left touch loop drag
            TouchHoldAndDragTimeline(touch, window, timeline, 0.75, 0.25, holdMs: 550);
            PracticeRenderSnapshot invertedSnap = harness.Engine.Snapshot;
            Assert.True(invertedSnap.IsLoopEnabled, "Inverted touch loop drag did not enable loop.");
            Assert.True(
                invertedSnap.LoopStartBar >= 1 &&
                invertedSnap.LoopStartBar < invertedSnap.LoopEndBar &&
                invertedSnap.LoopEndBar <= totalBars,
                $"Inverted touch loop drag produced invalid range {invertedSnap.LoopStartBar}..{invertedSnap.LoopEndBar}.");

            // 2. Out-of-bounds right drag starting INSIDE TopTimelineControl (0.04 -> 1.30)
            TouchHoldAndDragTimeline(touch, window, timeline, 0.04, 1.30, holdMs: 550);
            PracticeRenderSnapshot clampedRightSnap = harness.Engine.Snapshot;
            Assert.True(clampedRightSnap.IsLoopEnabled, "Out-of-bounds right touch loop drag starting inside timeline did not enable loop.");
            Assert.True(
                clampedRightSnap.LoopStartBar >= 1 && clampedRightSnap.LoopStartBar < clampedRightSnap.LoopEndBar,
                $"Out-of-bounds right drag produced invalid start/end {clampedRightSnap.LoopStartBar}..{clampedRightSnap.LoopEndBar}.");
            Assert.Equal(totalBars, clampedRightSnap.LoopEndBar);

            // 3. Out-of-bounds left drag starting INSIDE TopTimelineControl (0.95 -> -0.25)
            TouchHoldAndDragTimeline(touch, window, timeline, 0.95, -0.25, holdMs: 550);
            PracticeRenderSnapshot clampedLeftSnap = harness.Engine.Snapshot;
            Assert.True(clampedLeftSnap.IsLoopEnabled, "Out-of-bounds left touch loop drag starting inside timeline did not enable loop.");
            Assert.Equal(1, clampedLeftSnap.LoopStartBar);
            Assert.True(
                clampedLeftSnap.LoopStartBar < clampedLeftSnap.LoopEndBar && clampedLeftSnap.LoopEndBar <= totalBars,
                $"Out-of-bounds left drag produced invalid start/end {clampedLeftSnap.LoopStartBar}..{clampedLeftSnap.LoopEndBar}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void T2_R2_02_OskOcclusion_SettingsBottomInputsAndCalibrationDialog_AccommodateBottomOsk(
        double width,
        double height)
    {
        const double simulatedOskHeight = 300.0;
        double occludedViewportHeight = Math.Max(320.0, height - simulatedOskHeight);

        using var harness = new E2EAppHarness("t2_r2_02_p110");
        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            var inputPane = TopLevel.GetTopLevel(window)?.InputPane;
            bool isInputPaneOpen = inputPane is { State: InputPaneState.Open } ||
                                   (inputPane is not null && inputPane.OccludedRect.Height > 0);
            string inputPaneStatus = inputPane is not null
                ? $"present(State={inputPane.State}, OccludedHeight={inputPane.OccludedRect.Height:F1})"
                : "null(Headless)";

            // 1. SettingsView: ALL 6 lower inputs must remain reachable/unoccluded under OSK occlusion.
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            FlushUiAndRender(window);

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            var settingsScroll = settingsView!.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(settingsScroll);

            using var touch = new TouchUiProbe();
            string[] settingsInputIds =
            [
                "LatencyOffsetInput",
                "PerfectMsInput",
                "GoodMsInput",
                "OkMsInput",
                "RightHandColorTextBox",
                "LeftHandColorTextBox"
            ];

            if (isInputPaneOpen)
            {
                double effectiveOskHeight = Math.Max(simulatedOskHeight, inputPane!.OccludedRect.Height);
                double unoccludedBottomLimit = height - effectiveOskHeight;
                Rect scrollRect = HeadlessUiProbe.GetControlRectInWindow(settingsScroll!, window);

                foreach (string inputId in settingsInputIds)
                {
                    Control? inputControl = settingsView.FindControl<Control>(inputId);
                    Assert.NotNull(inputControl);

                    inputControl!.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();

                    Rect rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, window);
                    if (rect.Bottom > unoccludedBottomLimit)
                    {
                        double delta = rect.Bottom - unoccludedBottomLimit + 4.0;
                        double targetY = Math.Clamp(settingsScroll!.Offset.Y + delta, 0.0, settingsScroll.ScrollBarMaximum.Y);
                        settingsScroll.Offset = new Vector(0.0, targetY);
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, window);
                    }
                    else if (rect.Top < scrollRect.Top)
                    {
                        double delta = scrollRect.Top - rect.Top + 4.0;
                        double targetY = Math.Clamp(settingsScroll!.Offset.Y - delta, 0.0, settingsScroll.ScrollBarMaximum.Y);
                        settingsScroll.Offset = new Vector(0.0, targetY);
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, window);
                    }

                    touch.TapControl(window, inputControl);
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, window);

                    Assert.True(
                        rect.Width > 0 && rect.Height > 0,
                        $"At {width}x{height} (InputPane={inputPaneStatus}), SettingsView.{inputId} had zero bounds.");
                    Assert.True(
                        rect.Top >= scrollRect.Top - 1.0 && rect.Bottom <= unoccludedBottomLimit + 1.0,
                        $"At {width}x{height} (InputPane={inputPaneStatus}), SettingsView.{inputId} remained occluded/clipped under OSK " +
                        $"(Top={rect.Top:F1}, Bottom={rect.Bottom:F1}, Allowed=[{scrollRect.Top:F1}..{unoccludedBottomLimit:F1}], ScrollOffset={settingsScroll!.Offset.Y:F1}/{settingsScroll.ScrollBarMaximum.Y:F1}).");
                }
            }
            else
            {
                // Headless / closed OSK: host SettingsView in a standalone Window sized to the OSK-reduced viewport
                // (avoiding MainWindow's MinHeight=640) and verify all 6 lower inputs scroll cleanly into view.
                var standaloneSettings = new SettingsView { DataContext = harness.ViewModel.Settings };
                var settingsWindow = new Window
                {
                    Width = width,
                    Height = occludedViewportHeight,
                    Content = standaloneSettings
                };
                settingsWindow.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    settingsWindow.UpdateLayout();

                    var standaloneScroll = standaloneSettings.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                    Assert.NotNull(standaloneScroll);
                    Assert.True(
                        standaloneScroll!.ScrollBarMaximum.Y > 0.0,
                        $"Standalone SettingsView ScrollViewer expected scrollable overflow at {width}x{occludedViewportHeight}.");
                    Rect scrollRect = HeadlessUiProbe.GetControlRectInWindow(standaloneScroll, settingsWindow);

                    foreach (string inputId in settingsInputIds)
                    {
                        Control? inputControl = standaloneSettings.FindControl<Control>(inputId);
                        Assert.NotNull(inputControl);

                        inputControl!.BringIntoView();
                        Dispatcher.UIThread.RunJobs();
                        settingsWindow.UpdateLayout();

                        Rect rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, settingsWindow);
                        if (rect.Bottom > occludedViewportHeight)
                        {
                            double delta = rect.Bottom - occludedViewportHeight + 4.0;
                            double targetY = Math.Clamp(standaloneScroll.Offset.Y + delta, 0.0, standaloneScroll.ScrollBarMaximum.Y);
                            standaloneScroll.Offset = new Vector(0.0, targetY);
                            Dispatcher.UIThread.RunJobs();
                            settingsWindow.UpdateLayout();
                            rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, settingsWindow);
                        }
                        else if (rect.Top < scrollRect.Top)
                        {
                            double delta = scrollRect.Top - rect.Top + 4.0;
                            double targetY = Math.Clamp(standaloneScroll.Offset.Y - delta, 0.0, standaloneScroll.ScrollBarMaximum.Y);
                            standaloneScroll.Offset = new Vector(0.0, targetY);
                            Dispatcher.UIThread.RunJobs();
                            settingsWindow.UpdateLayout();
                            rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, settingsWindow);
                        }

                        touch.TapControl(settingsWindow, inputControl);
                        Dispatcher.UIThread.RunJobs();
                        settingsWindow.UpdateLayout();
                        rect = HeadlessUiProbe.GetControlRectInWindow(inputControl, settingsWindow);

                        Assert.True(
                            rect.Width > 0 && rect.Height > 0,
                            $"At OSK-reduced viewport {width}x{occludedViewportHeight}, SettingsView.{inputId} had zero bounds.");
                        Assert.True(
                            rect.Left >= -0.5 && rect.Right <= width + 0.5 &&
                            rect.Top >= scrollRect.Top - 1.0 && rect.Bottom <= occludedViewportHeight + 1.0,
                            $"At OSK-reduced viewport {width}x{occludedViewportHeight} (InputPane={inputPaneStatus}), SettingsView.{inputId} failed to scroll into view cleanly " +
                            $"(Rect={rect}, AllowedY=[{scrollRect.Top:F1}..{occludedViewportHeight:F1}], ScrollOffset={standaloneScroll.Offset.Y:F1}/{standaloneScroll.ScrollBarMaximum.Y:F1}).");
                    }

                    // Verify side-by-side timing window inputs do not overlap or clip when scrolled into view.
                    var perfectInput = standaloneSettings.FindControl<Control>("PerfectMsInput")!;
                    var goodInput = standaloneSettings.FindControl<Control>("GoodMsInput")!;
                    var okInput = standaloneSettings.FindControl<Control>("OkMsInput")!;
                    perfectInput.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    settingsWindow.UpdateLayout();
                    Rect perfectRect = HeadlessUiProbe.GetControlRectInWindow(perfectInput, settingsWindow);
                    if (perfectRect.Bottom > occludedViewportHeight)
                    {
                        double delta = perfectRect.Bottom - occludedViewportHeight + 4.0;
                        standaloneScroll.Offset = new Vector(0.0, Math.Clamp(standaloneScroll.Offset.Y + delta, 0.0, standaloneScroll.ScrollBarMaximum.Y));
                        Dispatcher.UIThread.RunJobs();
                        settingsWindow.UpdateLayout();
                    }

                    HeadlessUiProbe.AssertNoOverlapOrClipping(
                        settingsWindow,
                        [perfectInput, goodInput, okInput],
                        width,
                        occludedViewportHeight);
                }
                finally
                {
                    settingsWindow.Close();
                }
            }

            // 2. CalibrationDialog: check live InputPane occlusion when open, or OSK-reduced viewport height when closed/Headless.
            var dialogControl = new CalibrationDialog { DataContext = harness.ViewModel.Calibration };
            var dialogWindow = new Window
            {
                Width = width,
                Height = isInputPaneOpen ? height : occludedViewportHeight,
                Content = dialogControl
            };
            dialogWindow.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                dialogWindow.UpdateLayout();

                var dialogInputPane = TopLevel.GetTopLevel(dialogWindow)?.InputPane;
                bool isDialogOskOpen = dialogInputPane is { State: InputPaneState.Open } ||
                                       (dialogInputPane is not null && dialogInputPane.OccludedRect.Height > 0);
                if (isInputPaneOpen && !isDialogOskOpen)
                {
                    dialogWindow.Height = occludedViewportHeight;
                    Dispatcher.UIThread.RunJobs();
                    dialogWindow.UpdateLayout();
                }

                double dialogWindowHeight = dialogWindow.Height;
                double dialogAllowedBottom = isDialogOskOpen
                    ? height - Math.Max(simulatedOskHeight, dialogInputPane!.OccludedRect.Height)
                    : occludedViewportHeight;

                var calCard = dialogControl.FindControl<Border>("CalibrationCard");
                var calScroll = dialogControl.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                var calBpmInput = dialogControl.FindControl<NumericUpDown>("CalibrationBpmInput");
                var startCalBtn = dialogControl.FindControl<Button>("StartCalibrationButton");
                var tapBeatBtn = dialogControl.FindControl<Button>("TapBeatButton");
                var saveCalBtn = dialogControl.FindControl<Button>("SaveCalibrationButton");
                Assert.NotNull(calCard);
                Assert.NotNull(calScroll);
                Assert.NotNull(calBpmInput);
                Assert.NotNull(startCalBtn);
                Assert.NotNull(tapBeatBtn);
                Assert.NotNull(saveCalBtn);

                Assert.True(
                    calCard!.Bounds.Height <= dialogAllowedBottom + 1.0,
                    $"CalibrationCard height ({calCard.Bounds.Height:F1}) exceeded allowed OSK viewport ({dialogAllowedBottom:F1}) at {width}x{dialogWindowHeight}.");
                Assert.True(
                    calScroll!.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled,
                    "CalibrationDialog ScrollViewer must remain scrollable under OSK occlusion.");

                calBpmInput!.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                dialogWindow.UpdateLayout();

                Rect calScrollRect = HeadlessUiProbe.GetControlRectInWindow(calScroll, dialogWindow);
                Rect bpmRect = HeadlessUiProbe.GetControlRectInWindow(calBpmInput, dialogWindow);
                if (bpmRect.Bottom > calScrollRect.Bottom)
                {
                    double delta = bpmRect.Bottom - calScrollRect.Bottom + 4.0;
                    calScroll.Offset = new Vector(0.0, Math.Clamp(calScroll.Offset.Y + delta, 0.0, calScroll.ScrollBarMaximum.Y));
                    Dispatcher.UIThread.RunJobs();
                    dialogWindow.UpdateLayout();
                }
                else if (bpmRect.Top < calScrollRect.Top)
                {
                    double delta = calScrollRect.Top - bpmRect.Top + 4.0;
                    calScroll.Offset = new Vector(0.0, Math.Clamp(calScroll.Offset.Y - delta, 0.0, calScroll.ScrollBarMaximum.Y));
                    Dispatcher.UIThread.RunJobs();
                    dialogWindow.UpdateLayout();
                }

                touch.TapControl(dialogWindow, calBpmInput);
                Dispatcher.UIThread.RunJobs();
                dialogWindow.UpdateLayout();

                bpmRect = HeadlessUiProbe.GetControlRectInWindow(calBpmInput, dialogWindow);
                Assert.True(
                    bpmRect.Width > 0 && bpmRect.Height > 0,
                    $"CalibrationDialog.CalibrationBpmInput had zero bounds at {width}x{dialogWindowHeight}.");
                Assert.True(
                    bpmRect.Top >= Math.Max(-0.5, calScrollRect.Top - 1.0) &&
                    bpmRect.Bottom <= Math.Min(dialogAllowedBottom, calScrollRect.Bottom) + 1.0,
                    $"At {width}x{dialogWindowHeight} (InputPane={inputPaneStatus}), CalibrationDialog.CalibrationBpmInput occluded/clipped " +
                    $"(Top={bpmRect.Top:F1}, Bottom={bpmRect.Bottom:F1}, Scroll=[{calScrollRect.Top:F1}..{calScrollRect.Bottom:F1}], limit={dialogAllowedBottom:F1}).");

                HeadlessUiProbe.AssertNoOverlapOrClipping(
                    dialogWindow,
                    [startCalBtn!, tapBeatBtn!, saveCalBtn!],
                    width,
                    dialogAllowedBottom);

                // Also verify CalibrationOverlay shrinks/scrolls cleanly at OSK-reduced viewport height inside MainWindow.
                harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.True(harness.ViewModel.IsCalibrationOpen);

                var calibrationOverlay = window.FindControl<UserControl>("CalibrationOverlay")!;
                DpiRenderProbe.MeasureControlLayoutAtSize(calibrationOverlay, width, occludedViewportHeight);
                var overlayCard = calibrationOverlay.FindControl<Border>("CalibrationCard")!;
                var overlayScroll = calibrationOverlay.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()!;
                var overlayBpm = calibrationOverlay.FindControl<NumericUpDown>("CalibrationBpmInput")!;
                var overlayStartBtn = calibrationOverlay.FindControl<Button>("StartCalibrationButton")!;
                var overlaySaveBtn = calibrationOverlay.FindControl<Button>("SaveCalibrationButton")!;

                Assert.True(
                    overlayCard.Bounds.Height <= occludedViewportHeight + 1.0,
                    $"CalibrationCard height ({overlayCard.Bounds.Height:F1}) exceeded OSK-reduced viewport ({occludedViewportHeight:F1}) at {width}x{height}.");
                Assert.True(
                    overlayScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled,
                    "CalibrationDialog ScrollViewer must remain scrollable under OSK occlusion.");
                Assert.True(
                    overlayBpm.Bounds.Width > 0 && overlayBpm.Bounds.Height > 0,
                    "CalibrationDialog.CalibrationBpmInput collapsed under OSK-reduced viewport height.");
                Assert.True(
                    overlayStartBtn.Bounds.Height > 0 && overlayStartBtn.Bounds.Width > 0 &&
                    overlaySaveBtn.Bounds.Height > 0 && overlaySaveBtn.Bounds.Width > 0,
                    "CalibrationDialog footer action buttons collapsed under OSK-reduced viewport height.");

                Point? startOrigin = overlayStartBtn.TranslatePoint(new Point(0, 0), calibrationOverlay);
                Point? saveOrigin = overlaySaveBtn.TranslatePoint(new Point(0, 0), calibrationOverlay);
                Assert.True(
                    startOrigin.HasValue && startOrigin.Value.Y + overlayStartBtn.Bounds.Height <= occludedViewportHeight + 1.0 &&
                    saveOrigin.HasValue && saveOrigin.Value.Y + overlaySaveBtn.Bounds.Height <= occludedViewportHeight + 1.0,
                    "CalibrationDialog footer action buttons exceeded OSK-reduced viewport height.");
            }
            finally
            {
                dialogWindow.Close();
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_03_HoverOnlyTooltips_HaveTouchDisclosuresForBadgeWarningAndDisabledOutput()
    {
        using var harness = new E2EAppHarness(
            "t2_r2_03_p23",
            withStandardDevices: false,
            includeGsSynth: false,
            initialSettings: E2EAppHarness.FullToolbarPlayAlongSettings with
            {
                OutputMode = MidiOutputMode.GsWavetableSynth
            });

        const string rolandName = "Roland FP-10 Digital Piano USB-MIDI";
        harness.MockInput.SetDevices(rolandName);
        harness.DeviceManager.RefreshDevices();

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.HasOutputWarning, "Expected HasOutputWarning == true when GS Synth is unavailable.");
            Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.OutputWarningText));
            Assert.Contains(rolandName, harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal);

            var inputBadge = window.FindControl<Border>("InputBadgeBorder");
            var outputWarning = window.FindControl<Border>("OutputWarningBorder");
            Assert.NotNull(inputBadge);
            Assert.NotNull(outputWarning);

            using var touch = new TouchUiProbe();

            // 1. Touch tap on truncated InputBadgeBorder must disclose full InputBadgeToolTip without mouse hover.
            HashSet<TextBlock> preBadgeMatches = SnapshotMatchingVisibleTextBlocks(window, harness.ViewModel.InputBadgeToolTip);
            touch.TapControl(window, inputBadge!);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(
                IsDisclosureTextAccessible(window, inputBadge!, harness.ViewModel.InputBadgeToolTip, preBadgeMatches),
                $"Tapping InputBadgeBorder did not open a touch disclosure containing full InputBadgeToolTip ('{harness.ViewModel.InputBadgeToolTip}').");

            // 2. Touch tap on icon-only OutputWarningBorder must disclose OutputWarningText without mouse hover.
            HashSet<TextBlock> preWarningMatches = SnapshotMatchingVisibleTextBlocks(window, harness.ViewModel.OutputWarningText);
            touch.TapControl(window, outputWarning!);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(
                IsDisclosureTextAccessible(window, outputWarning!, harness.ViewModel.OutputWarningText, preWarningMatches),
                $"Tapping OutputWarningBorder did not open a touch disclosure containing OutputWarningText ('{harness.ViewModel.OutputWarningText}').");

            // 3. SettingsView disabled SettingsOutputDeviceComboBox must disclose OutputDeviceSelectionToolTip on touch or visible text.
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            FlushUiAndRender(window);

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            var outputDeviceCombo = settingsView!.FindControl<ComboBox>("SettingsOutputDeviceComboBox");
            Assert.NotNull(outputDeviceCombo);
            Assert.False(outputDeviceCombo!.IsEnabled);

            string expectedOutputTip = harness.ViewModel.Settings.OutputDeviceSelectionToolTip;
            Assert.False(string.IsNullOrWhiteSpace(expectedOutputTip));

            bool outputTipDisclosed = ContainsVisibleText(settingsView, expectedOutputTip);
            if (!outputTipDisclosed)
            {
                HashSet<TextBlock> preOutputMatches = SnapshotMatchingVisibleTextBlocks(window, expectedOutputTip);
                touch.TapControl(window, outputDeviceCombo);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                outputTipDisclosed = IsDisclosureTextAccessible(window, outputDeviceCombo, expectedOutputTip, preOutputMatches);
                if (!outputTipDisclosed)
                {
                    TextBlock? midiOutputLabel = settingsView
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .FirstOrDefault(tb => string.Equals(tb.Text, "MIDI Output", StringComparison.Ordinal));
                    if (midiOutputLabel is not null)
                    {
                        touch.TapControl(window, midiOutputLabel);
                        Dispatcher.UIThread.RunJobs();
                        window.UpdateLayout();
                        outputTipDisclosed = IsDisclosureTextAccessible(window, midiOutputLabel, expectedOutputTip, preOutputMatches);
                    }
                }
            }

            Assert.True(
                outputTipDisclosed,
                $"Disabled SettingsOutputDeviceComboBox lacked touch or visible disclosure for '{expectedOutputTip}'.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_04a_AllScrollViewers_ConfigureTouchPanningInertia()
    {
        using var harness = new E2EAppHarness("t2_r2_04a_p215");
        LibrarySongItemViewModel song = harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);
        SeedRuns(harness, song, count: 16);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            var missingInertia = new List<string>();

            // LibraryView (song list ListBox ScrollViewer + inspector ScrollViewer)
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
            CheckAllScrollViewersInertia(libraryView, "LibraryView", missingInertia);

            // ProgressView (ProgressHistoryListBox internal PART_ScrollViewer)
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            CheckAllScrollViewersInertia(progressView, "ProgressView", missingInertia);

            // SettingsView
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            CheckAllScrollViewersInertia(settingsView, "SettingsView", missingInertia);

            // CalibrationDialog
            harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var calOverlay = window.FindControl<UserControl>("CalibrationOverlay")!;
            CheckAllScrollViewersInertia(calOverlay, "CalibrationDialog", missingInertia);
            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // HelpOverlay
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            CheckAllScrollViewersInertia(helpOverlay, "ShortcutsHelpOverlay", missingInertia);
            harness.ViewModel.CloseHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // PostRunSummaryView
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var summaryOverlay = window.FindControl<UserControl>("PostRunSummaryOverlay")!;
            CheckAllScrollViewersInertia(summaryOverlay, "PostRunSummaryView", missingInertia);

            Assert.True(
                missingInertia.Count == 0,
                $"ScrollViewer(s) missing touch inertia configuration:{Environment.NewLine}{string.Join(Environment.NewLine, missingInertia)}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_04b_TouchSwipe_PansScrollViewersWithoutMisTriggeringChildButtons()
    {
        using var harness = new E2EAppHarness("t2_r2_04b_p215");
        for (int i = 0; i < 16; i++)
        {
            byte[] midi = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 2, notesPerBar: 4, tracks: 1);
            LibrarySongItemViewModel item = harness.ImportFixture($"scroll_song_{i:D2}.mid", midi, selectInLibrary: i == 0);
            if (i == 0)
            {
                SeedRuns(harness, item, count: 18);
            }
        }

        MainWindow window = harness.CreateWindow(1024, 640);
        try
        {
            using var touch = new TouchUiProbe();

            // 1. LibraryView ListBox: vertical touch drag starting on a row "Practice" button must pan without triggering navigation.
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
            var libraryListBox = libraryView.GetVisualDescendants().OfType<ListBox>().FirstOrDefault();
            Assert.NotNull(libraryListBox);
            var libraryScroll = libraryListBox!.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(libraryScroll);
            Assert.True(libraryScroll!.ScrollBarMaximum.Y > 0.0, "Library ListBox expected vertical overflow with 16 songs at 1024x640.");

            Button? rowPracticeBtn = libraryListBox
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && string.Equals(b.Content?.ToString(), "Practice", StringComparison.Ordinal));
            Assert.NotNull(rowPracticeBtn);

            Point btnStart = TouchUiProbe.ToWindowPoint(window, rowPracticeBtn!, new Point(0.5, 0.5));
            Point btnDragEnd = new(btnStart.X, Math.Max(10.0, btnStart.Y - 120.0));
            DragWindowPoints(touch, window, btnStart, btnDragEnd, steps: 10);
            Dispatcher.UIThread.RunJobs();

            Assert.True(
                harness.ViewModel.IsLibraryActive,
                "Vertical touch drag starting on a Library row Practice button mis-triggered the button click and navigated away from Library.");
            Assert.True(
                libraryScroll.Offset.Y > 0.0,
                $"Vertical touch drag starting on Library row Practice button did not scroll ListBox (Offset.Y={libraryScroll.Offset.Y:F1}).");

            // 2. ProgressView: ProgressHistoryListBox pans on touch swipe.
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            FlushUiAndRender(window);
            var progressList = window.FindControl<UserControl>("ProgressWorkspace")!
                .FindControl<ListBox>("ProgressHistoryListBox")!;
            var progressScroll = progressList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(progressScroll);
            Assert.True(progressScroll!.ScrollBarMaximum.Y > 0.0, "ProgressHistoryListBox expected vertical overflow with 18 runs at 1024x640.");

            touch.SwipeControl(window, progressScroll, new Vector(0.0, -0.65), steps: 8);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                progressScroll.Offset.Y > 0.0,
                $"Touch swipe did not pan ProgressHistoryListBox ScrollViewer (Offset.Y={progressScroll.Offset.Y:F1}).");

            // 3. SettingsView at 1024x640:
            //    (a) Horizontal Slider drag (SettingsFallSpeedSlider) changes value without getting swallowed by vertical scroll.
            //    (b) >20-DIP vertical drag starting on a swatch-chip pans without clicking.
            //    (c) <=4-DIP tap jitter on a swatch-chip still activates the button.
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            FlushUiAndRender(window);
            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            var settingsScroll = settingsView
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
            Assert.NotNull(settingsScroll);

            Assert.True(
                settingsScroll!.ScrollBarMaximum.Y > 0.0,
                $"SettingsView ScrollViewer expected vertical overflow at 1024x640 (ScrollBarMaximum.Y={settingsScroll.ScrollBarMaximum.Y:F1}).");

            var fallSpeedSlider = settingsView.FindControl<Slider>("SettingsFallSpeedSlider");
            Assert.NotNull(fallSpeedSlider);
            double beforeFallSpeed = harness.ViewModel.Settings.FallSpeed;
            double targetNormX = beforeFallSpeed > 2.5 ? 0.15 : 0.85;
            touch.DragControl(window, fallSpeedSlider!, new Point(0.50, 0.50), new Point(targetNormX, 0.50), steps: 8);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                Math.Abs(harness.ViewModel.Settings.FallSpeed - beforeFallSpeed) > 0.05,
                $"Horizontal touch drag on SettingsFallSpeedSlider inside SettingsScrollViewer did not change FallSpeed (remained {beforeFallSpeed:F2}).");
            Assert.True(
                settingsScroll.Offset.Y <= 1.0,
                $"Horizontal touch drag on SettingsFallSpeedSlider was swallowed by vertical scroll (Offset.Y={settingsScroll.Offset.Y:F1}).");

            string beforeRightColor = harness.ViewModel.Settings.RightHandColor;
            string beforeLeftColor = harness.ViewModel.Settings.LeftHandColor;

            Rect settingsScrollRect = HeadlessUiProbe.GetControlRectInWindow(settingsScroll, window);
            Button? targetSwatch = settingsScroll
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b =>
                {
                    if (!b.IsEffectivelyVisible || !b.Classes.Contains("swatch-chip") || b.Classes.Contains("active"))
                    {
                        return false;
                    }

                    Rect r = HeadlessUiProbe.GetControlRectInWindow(b, window);
                    return r.Top >= settingsScrollRect.Top + 4.0 && r.Bottom <= settingsScrollRect.Bottom - 4.0;
                });
            Assert.NotNull(targetSwatch);

            Point swatchStart = TouchUiProbe.ToWindowPoint(window, targetSwatch!, new Point(0.5, 0.5));
            Point swatchEnd = new(swatchStart.X, Math.Max(10.0, swatchStart.Y - 120.0));
            DragWindowPoints(touch, window, swatchStart, swatchEnd, steps: 10);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(beforeRightColor, harness.ViewModel.Settings.RightHandColor);
            Assert.Equal(beforeLeftColor, harness.ViewModel.Settings.LeftHandColor);
            Assert.True(
                settingsScroll.Offset.Y > 0.0,
                $"Vertical touch drag (>20 DIPs) starting on Settings swatch-chip did not pan Settings ScrollViewer (Offset.Y={settingsScroll.Offset.Y:F1}).");

            // Small <=4 DIP tap jitter on a visible non-active swatch-chip inside SettingsScrollViewer must still activate it.
            FlushUiAndRender(window);
            settingsScrollRect = HeadlessUiProbe.GetControlRectInWindow(settingsScroll, window);
            Button? jitterSwatch = settingsScroll
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b =>
                {
                    if (!b.IsEffectivelyVisible || !b.Classes.Contains("swatch-chip") || b.Classes.Contains("active"))
                    {
                        return false;
                    }

                    Rect r = HeadlessUiProbe.GetControlRectInWindow(b, window);
                    return r.Top >= settingsScrollRect.Top + 4.0 && r.Bottom <= settingsScrollRect.Bottom - 4.0;
                });
            Assert.NotNull(jitterSwatch);
            Point jitterStart = TouchUiProbe.ToWindowPoint(window, jitterSwatch!, new Point(0.5, 0.5));
            Point jitterEnd = new(jitterStart.X, jitterStart.Y + 3.0);
            DragWindowPoints(touch, window, jitterStart, jitterEnd, steps: 2);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                !string.Equals(harness.ViewModel.Settings.RightHandColor, beforeRightColor, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(harness.ViewModel.Settings.LeftHandColor, beforeLeftColor, StringComparison.OrdinalIgnoreCase),
                "Small tap jitter (<=4 DIPs) on a swatch-chip inside SettingsScrollViewer failed to activate the button.");

            // 4. HelpOverlay at 1024x640: MUST overflow and pan on touch swipe (never silently skip).
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            FlushUiAndRender(window);
            var helpScroll = window.FindControl<UserControl>("HelpOverlay")!
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
            Assert.NotNull(helpScroll);
            Assert.True(
                helpScroll!.ScrollBarMaximum.Y > 0.0,
                $"ShortcutsHelpOverlay ScrollViewer expected vertical overflow at 1024x640 (ScrollBarMaximum.Y={helpScroll.ScrollBarMaximum.Y:F1}).");
            touch.SwipeControl(window, helpScroll, new Vector(0.0, -0.60), steps: 8);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                helpScroll.Offset.Y > 0.0,
                $"Touch swipe did not pan ShortcutsHelpOverlay ScrollViewer at 1024x640 (Offset.Y={helpScroll.Offset.Y:F1}).");
            harness.ViewModel.CloseHelpOverlayCommand.Execute(null);
            FlushUiAndRender(window);

            // 5. CalibrationDialog & PostRunSummaryView at 1024x640 (pan if scrollable).
            harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
            FlushUiAndRender(window);
            var calScroll = window.FindControl<UserControl>("CalibrationOverlay")!
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
            Assert.NotNull(calScroll);
            if (calScroll!.ScrollBarMaximum.Y > 0.0)
            {
                touch.SwipeControl(window, calScroll, new Vector(0.0, -0.60), steps: 8);
                Dispatcher.UIThread.RunJobs();
                Assert.True(
                    calScroll.Offset.Y > 0.0,
                    $"Touch swipe did not pan CalibrationDialog ScrollViewer at 1024x640 (Offset.Y={calScroll.Offset.Y:F1}).");
            }

            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            FlushUiAndRender(window);

            harness.ViewModel.IsPostRunSummaryOpen = true;
            FlushUiAndRender(window);
            var summaryScroll = window.FindControl<UserControl>("PostRunSummaryOverlay")!
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
            Assert.NotNull(summaryScroll);
            if (summaryScroll!.ScrollBarMaximum.Y > 0.0)
            {
                touch.SwipeControl(window, summaryScroll, new Vector(0.0, -0.60), steps: 8);
                Dispatcher.UIThread.RunJobs();
                Assert.True(
                    summaryScroll.Offset.Y > 0.0,
                    $"Touch swipe did not pan PostRunSummaryView ScrollViewer at 1024x640 (Offset.Y={summaryScroll.Offset.Y:F1}).");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_05a_FallingNotesControl_TouchKeyAuditionAndWaitSatisfaction()
    {
        byte[] c4WaitSong = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 60)),
                (0, MidiFixtureBuilder.NoteOn(0, 64, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 64))));

        using var harness = new E2EAppHarness("t2_r2_05a_p35");
        harness.ImportFixture("touch_piano_c4_wait.mid", c4WaitSong, selectInLibrary: true);
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.FallingNotes);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(120.0);

            int c4WhiteIdx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
            Assert.True(c4WhiteIdx >= 0);
            Rect c4Rect = HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas, window, c4WhiteIdx);
            Point c4Center = new(c4Rect.X + c4Rect.Width * 0.5, c4Rect.Y + c4Rect.Height * 0.5);

            using WriteableBitmap beforeTouch = HeadlessUiProbe.CaptureFrame(window);
            using var touch = new TouchUiProbe();
            long pointerId = touch.AllocatePointerId();

            touch.TouchBegin(window, c4Center, pointerId);
            harness.StepAndPump(25.0);
            using WriteableBitmap duringTouch = HeadlessUiProbe.CaptureFrame(window);

            bool activeInputKeyPressed = harness.Engine.Snapshot.ActiveInputKeys[60];
            int keyPixelDiff = HeadlessUiProbe.CountDifferingPixels(beforeTouch, duringTouch, c4Rect);

            touch.TouchEnd(window, c4Center, pointerId);
            harness.StepAndPump(60.0);

            Assert.True(
                activeInputKeyPressed || keyPixelDiff > 0,
                $"Touching C4 white key on FallingNotesControl produced neither ActiveInputKeys[60] nor key visual highlight (diffPixels={keyPixelDiff}).");

            PracticeRenderSnapshot afterSnap = harness.Engine.Snapshot;
            Assert.True(
                afterSnap.PerfectCount + afterSnap.GoodCount + afterSnap.OkCount > 0,
                $"Touching C4 key on FallingNotesControl did not satisfy Wait-mode C4 note (Perfect={afterSnap.PerfectCount}, Good={afterSnap.GoodCount}, Ok={afterSnap.OkCount}, Wait={afterSnap.IsWaitingForChord}).");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_R2_05b_SheetMusicControl_TouchPanAndPinchZoom_ChangesRenderedFrame()
    {
        using var harness = new E2EAppHarness("t2_r2_05b_p35");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Assert.True(sheetCanvas.IsVisible);
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);

            using var touch = new TouchUiProbe();

            using WriteableBitmap beforePan = HeadlessUiProbe.CaptureFrame(window);
            touch.DragControl(window, sheetCanvas, new Point(0.75, 0.50), new Point(0.25, 0.50), steps: 8);
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap afterPan = HeadlessUiProbe.CaptureFrame(window);

            int panDiff = HeadlessUiProbe.CountDifferingPixels(beforePan, afterPan, sheetRect);
            Assert.True(
                panDiff > 0,
                $"Horizontal touch pan on SheetMusicControl did not change rendered frame (diffPixels={panDiff}).");

            touch.PinchControl(window, sheetCanvas, startHalfSpanPx: 30.0, endHalfSpanPx: 110.0, steps: 8);
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap afterZoom = HeadlessUiProbe.CaptureFrame(window);

            int zoomDiff = HeadlessUiProbe.CountDifferingPixels(afterPan, afterZoom, sheetRect);
            Assert.True(
                zoomDiff > 0,
                $"Two-finger touch pinch zoom on SheetMusicControl did not change rendered frame (diffPixels={zoomDiff}).");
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

    private static void TouchHoldAndDragTimeline(
        TouchUiProbe touch,
        Window window,
        TopTimelineControl timeline,
        double startNormX,
        double endNormX,
        int holdMs)
    {
        Rect rect = HeadlessUiProbe.GetControlRectInWindow(timeline, window);
        double y = rect.Y + rect.Height * 0.5;
        Point p0 = new(rect.X + rect.Width * startNormX, y);
        Point p1 = new(rect.X + rect.Width * endNormX, y);

        long id = touch.AllocatePointerId();
        touch.TouchBegin(window, p0, id);
        if (holdMs > 0)
        {
            var frame = new DispatcherFrame();
            var holdTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(holdMs),
                DispatcherPriority.Input,
                (_, _) =>
                {
                    frame.Continue = false;
                });
            holdTimer.Start();
            try
            {
                Dispatcher.UIThread.PushFrame(frame);
            }
            finally
            {
                holdTimer.Stop();
            }

            Dispatcher.UIThread.RunJobs();
        }

        const int steps = 8;
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            touch.TouchUpdate(window, new Point(p0.X + (p1.X - p0.X) * t, y), id);
        }

        touch.TouchEnd(window, p1, id);
        Dispatcher.UIThread.RunJobs();
    }

    private static void DragWindowPoints(
        TouchUiProbe touch,
        Window window,
        Point start,
        Point end,
        int steps)
    {
        long id = touch.AllocatePointerId();
        touch.TouchBegin(window, start, id);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            touch.TouchUpdate(
                window,
                new Point(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t),
                id);
        }

        touch.TouchEnd(window, end, id);
        Dispatcher.UIThread.RunJobs();
    }

    private static HashSet<TextBlock> SnapshotMatchingVisibleTextBlocks(Window window, string expectedText)
    {
        var matches = new HashSet<TextBlock>();
        if (string.IsNullOrWhiteSpace(expectedText))
        {
            return matches;
        }

        foreach (TextBlock tb in window.GetVisualDescendants().OfType<TextBlock>())
        {
            if (tb.IsEffectivelyVisible && tb.Text is not null && tb.Text.Contains(expectedText, StringComparison.Ordinal))
            {
                matches.Add(tb);
            }
        }

        return matches;
    }

    private static bool IsDisclosureTextAccessible(
        Window window,
        Control target,
        string expectedText,
        HashSet<TextBlock> preExistingMatches)
    {
        if (string.IsNullOrWhiteSpace(expectedText))
        {
            return false;
        }

        if (ToolTip.GetIsOpen(target))
        {
            return true;
        }

        if (FlyoutBase.GetAttachedFlyout(target) is Flyout attachedFlyout &&
            attachedFlyout.IsOpen &&
            ContainsTextInObject(attachedFlyout.Content, expectedText))
        {
            return true;
        }

        foreach (Popup popup in window.GetVisualDescendants().OfType<Popup>())
        {
            if (popup.IsOpen && popup.Child is Control popupChild && ContainsVisibleText(popupChild, expectedText))
            {
                return true;
            }
        }

        OverlayLayer? overlayLayer = OverlayLayer.GetOverlayLayer(window);
        if (overlayLayer is not null && ContainsVisibleText(overlayLayer, expectedText))
        {
            return true;
        }

        foreach (TextBlock tb in window.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!tb.IsEffectivelyVisible ||
                string.Equals(tb.Name, "InputBadgeTextBlock", StringComparison.Ordinal) ||
                preExistingMatches.Contains(tb))
            {
                continue;
            }

            if (tb.Text is not null && tb.Text.Contains(expectedText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsTextInObject(object? content, string expectedText)
    {
        return content switch
        {
            string s => s.Contains(expectedText, StringComparison.Ordinal),
            Control c => ContainsVisibleText(c, expectedText) ||
                         c.GetVisualDescendants().OfType<TextBlock>().Any(tb => tb.Text?.Contains(expectedText, StringComparison.Ordinal) == true),
            _ => false
        };
    }

    private static bool ContainsVisibleText(Visual root, string expectedText)
    {
        if (root is TextBlock rootTb &&
            rootTb.IsEffectivelyVisible &&
            rootTb.Text is not null &&
            rootTb.Text.Contains(expectedText, StringComparison.Ordinal))
        {
            return true;
        }

        return root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Any(tb => tb.IsEffectivelyVisible && tb.Text is not null && tb.Text.Contains(expectedText, StringComparison.Ordinal));
    }

    private static void CheckAllScrollViewersInertia(Control root, string viewLabel, List<string> failures)
    {
        List<ScrollViewer> scrollViewers = root
            .GetVisualDescendants()
            .OfType<ScrollViewer>()
            .Where(sv => sv.TemplatedParent is not TextBox)
            .ToList();
        Assert.NotEmpty(scrollViewers);
        foreach (ScrollViewer sv in scrollViewers)
        {
            bool isInertiaEnabled = sv.IsScrollInertiaEnabled;
            bool isExplicitlySet = sv.IsSet(ScrollViewer.IsScrollInertiaEnabledProperty);
            if (!isInertiaEnabled || !isExplicitlySet)
            {
                string id = string.IsNullOrWhiteSpace(sv.Name) ? "ScrollViewer" : sv.Name!;
                failures.Add(
                    $"{viewLabel}.{id} lacks explicit IsScrollInertiaEnabled=true configuration " +
                    $"(IsScrollInertiaEnabled={isInertiaEnabled}, IsSet={isExplicitlySet}).");
            }
        }
    }

    private static void SeedRuns(E2EAppHarness harness, LibrarySongItemViewModel song, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var run = new PracticeRunResult(
                $"seed_run_{i:D3}",
                song.Id,
                song.Title,
                DateTime.UtcNow.AddMinutes(-count + i),
                PracticeMode.PlayAlong,
                PracticeHand.Both,
                false,
                null,
                null,
                100,
                80.0 + (i % 20),
                20,
                15,
                3,
                2,
                0,
                0,
                10,
                new Dictionary<int, int>());
            harness.RunHistoryStore.RecordRun(run);
        }

        harness.RunHistoryStore.Flush();
        harness.ViewModel.Progress.RefreshCommand.Execute(null);
    }
}
