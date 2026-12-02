using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_R2TabletTouchAndUiaSessionTests
{
    [AvaloniaFact]
    public void T4_R2_01_DetachedKeyboardTabletSession_SurfaceProAndCompact1024x640_AllTouchAndUia()
    {
        using var harness = new E2EAppHarness(
            "t4_r2_01",
            withStandardDevices: false,
            includeGsSynth: false,
            initialSettings: E2EAppHarness.FullToolbarPlayAlongSettings with
            {
                OutputMode = MidiOutputMode.GsWavetableSynth,
                ViewMode = PracticeViewMode.SplitView
            });

        const string rolandName = "Roland Digital Piano";
        harness.MockInput.SetDevices(rolandName);
        harness.DeviceManager.RefreshDevices();
        harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);

        MainWindow window = harness.CreateWindow(1368, 912);
        try
        {
            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using var touch = new TouchUiProbe();

            // Step 1: Detached-keyboard tablet starts in Library at 1368x912 (Surface Pro), taps PracticeSelectedSongButton.
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace");
            Assert.NotNull(libraryView);
            var practiceSongBtn = libraryView!.FindControl<Button>("PracticeSelectedSongButton");
            Assert.NotNull(practiceSongBtn);

            touch.TapControl(window, practiceSongBtn!);
            WaitForCondition(window, () => harness.ViewModel.IsPracticeActive);
            Assert.True(harness.ViewModel.IsPracticeActive, "Touch tap on PracticeSelectedSongButton did not enter PracticeWorkspace.");

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var timeline = practiceView!.FindControl<TopTimelineControl>("TimelineControl");
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas");
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas");
            var speedTrainerCheck = practiceView.FindControl<CheckBox>("SpeedTrainerCheckBox");
            var speedStartInput = practiceView.FindControl<NumericUpDown>("SpeedTrainerStartInput");
            Assert.NotNull(timeline);
            Assert.NotNull(fallingCanvas);
            Assert.NotNull(sheetCanvas);
            Assert.NotNull(speedTrainerCheck);
            Assert.NotNull(speedStartInput);

            // Step 2: Set loop range via touch hold+drag on TopTimelineControl (P0-4).
            Rect tlRect = HeadlessUiProbe.GetControlRectInWindow(timeline!, window);
            double tlY = tlRect.Y + tlRect.Height * 0.5;
            Point tlStart = new(tlRect.X + tlRect.Width * 0.20, tlY);
            Point tlEnd = new(tlRect.X + tlRect.Width * 0.65, tlY);
            long loopPointerId = touch.AllocatePointerId();
            touch.TouchBegin(window, tlStart, loopPointerId);
            var frame = new DispatcherFrame();
            var holdTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(550),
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

            for (int i = 1; i <= 8; i++)
            {
                double t = i / 8.0;
                touch.TouchUpdate(window, new Point(tlStart.X + (tlEnd.X - tlStart.X) * t, tlY), loopPointerId);
            }

            touch.TouchEnd(window, tlEnd, loopPointerId);
            Dispatcher.UIThread.RunJobs();
            Assert.True(
                harness.Engine.Snapshot.IsLoopEnabled && harness.Engine.Snapshot.LoopStartBar < harness.Engine.Snapshot.LoopEndBar,
                "Tablet touch hold+drag on TopTimelineControl did not enable a valid loop range (P0-4).");

            // Step 3: Enable Speed Trainer via touch and edit SpeedTrainerStartInput in both directions via touch without hardware keyboard (P0-3).
            touch.TapControl(window, speedTrainerCheck!);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.Practice.IsSpeedTrainerEnabled, "Touch tap did not enable SpeedTrainerCheckBox.");

            List<Button> speedSteppers = FindTouchSteppers(practiceView, speedStartInput!, "SpeedTrainerStartInput");
            Assert.True(speedSteppers.Count >= 2, "SpeedTrainerStartInput lacks touch-accessible increment/decrement steppers (P0-3).");

            bool sawSpeedIncrease = false;
            bool sawSpeedDecrease = false;
            for (int pass = 0; pass < 2 && !(sawSpeedIncrease && sawSpeedDecrease); pass++)
            {
                foreach (Button stepper in speedSteppers)
                {
                    decimal before = speedStartInput.Value ?? 75m;
                    touch.TapControl(window, stepper);
                    Dispatcher.UIThread.RunJobs();
                    decimal after = speedStartInput.Value ?? 75m;
                    if (after > before)
                    {
                        sawSpeedIncrease = true;
                        Assert.Equal(after, harness.ViewModel.Practice.SpeedTrainerStartTempo);
                    }
                    else if (after < before)
                    {
                        sawSpeedDecrease = true;
                        Assert.Equal(after, harness.ViewModel.Practice.SpeedTrainerStartTempo);
                    }
                }
            }

            Assert.True(
                sawSpeedIncrease && sawSpeedDecrease,
                $"Tapping SpeedTrainerStartInput touch steppers did not exercise both increment and decrement directions (P0-3; inc={sawSpeedIncrease}, dec={sawSpeedDecrease}).");

            // Step 4: Tap C4 white key on FallingNotesControl (P3-5) to audition/input note.
            harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(120.0);

            int c4WhiteIdx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
            Rect c4Rect = HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas!, window, c4WhiteIdx);
            Point c4Center = new(c4Rect.X + c4Rect.Width * 0.5, c4Rect.Y + c4Rect.Height * 0.5);
            using WriteableBitmap beforeKeyTouch = HeadlessUiProbe.CaptureFrame(window);
            long keyPid = touch.AllocatePointerId();
            touch.TouchBegin(window, c4Center, keyPid);
            harness.StepAndPump(25.0);
            using WriteableBitmap duringKeyTouch = HeadlessUiProbe.CaptureFrame(window);
            bool c4Active = harness.Engine.Snapshot.ActiveInputKeys[60];
            int c4Diff = HeadlessUiProbe.CountDifferingPixels(beforeKeyTouch, duringKeyTouch, c4Rect);
            touch.TouchEnd(window, c4Center, keyPid);
            harness.StepAndPump(40.0);

            Assert.True(
                c4Active || c4Diff > 0,
                $"Touch tap on FallingNotesControl C4 key produced no key state or visual feedback (P3-5, diffPixels={c4Diff}).");

            // Step 5: Navigate to Settings via touch, check InputBadgeBorder disclosure (P2-3) and UIA names (P1-9).
            var navSettingsBtn = window.FindControl<Button>("NavSettingsButton");
            Assert.NotNull(navSettingsBtn);
            touch.TapControl(window, navSettingsBtn!);
            FlushUiAndRender(window);
            Assert.True(harness.ViewModel.IsSettingsActive, "Touch tap on NavSettingsButton did not open Settings.");

            var inputBadge = window.FindControl<Border>("InputBadgeBorder");
            Assert.NotNull(inputBadge);
            HashSet<TextBlock> preBadgeMatches = window.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(tb => tb.IsEffectivelyVisible &&
                             tb.Text is not null &&
                             tb.Text.Contains(harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal))
                .ToHashSet();

            touch.TapControl(window, inputBadge!);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            bool badgeDisclosed = ToolTip.GetIsOpen(inputBadge!)
                || (FlyoutBase.GetAttachedFlyout(inputBadge!) is Flyout f && f.IsOpen)
                || window.GetVisualDescendants().OfType<Popup>().Any(p => p.IsOpen)
                || window.GetVisualDescendants().OfType<TextBlock>().Any(tb =>
                    tb.IsEffectivelyVisible &&
                    !preBadgeMatches.Contains(tb) &&
                    !string.Equals(tb.Name, "InputBadgeTextBlock", StringComparison.Ordinal) &&
                    tb.Text is not null &&
                    tb.Text.Contains(harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal));
            Assert.True(badgeDisclosed, "Touch tap on InputBadgeBorder did not disclose full MIDI input badge tooltip (P2-3).");

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            string[] settingsComboIds =
            [
                "SettingsInputDeviceComboBox",
                "SettingsOutputModeComboBox",
                "SettingsOutputDeviceComboBox",
                "SettingsThemeComboBox"
            ];
            foreach (string id in settingsComboIds)
            {
                var cb = settingsView.FindControl<ComboBox>(id);
                Assert.NotNull(cb);
                Assert.False(
                    string.IsNullOrWhiteSpace(UiaAutomationProbe.GetPeerName(cb!)),
                    $"SettingsView.{id} had empty UIA peer Name (P1-9).");
            }

            foreach (string nudId in new[] { "LatencyOffsetInput", "PerfectMsInput", "GoodMsInput", "OkMsInput" })
            {
                var nud = settingsView.FindControl<NumericUpDown>(nudId);
                Assert.NotNull(nud);
                AvaloniaPeerInfo? editPeer = UiaAutomationProbe.FindNumericUpDownEditPeer(nud!);
                Assert.True(
                    editPeer.HasValue && !string.IsNullOrWhiteSpace(editPeer.Value.Name),
                    $"SettingsView.{nudId} inner Edit peer Name was empty (P1-9).");
            }

            // Step 6: Resize to compact 1024x640 tablet profile, pan Settings ScrollViewer (P2-15), then return to Practice & check P1-8 layout.
            DpiRenderProbe.MeasureWindowLayoutAtProfile(window, 1024, 640);
            FlushUiAndRender(window);
            var settingsScroll = settingsView.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(settingsScroll);
            if (settingsScroll!.ScrollBarMaximum.Y > 0.0)
            {
                touch.SwipeControl(window, settingsScroll, new Vector(0.0, -0.60), steps: 8);
                Dispatcher.UIThread.RunJobs();
                Assert.True(settingsScroll.Offset.Y > 0.0, "Touch swipe did not pan Settings ScrollViewer at 1024x640 (P2-15).");
            }

            var navPracticeBtn = window.FindControl<Button>("NavPracticeButton");
            Assert.NotNull(navPracticeBtn);
            touch.TapControl(window, navPracticeBtn!);
            FlushUiAndRender(window);
            Assert.True(harness.ViewModel.IsPracticeActive, "Touch tap on NavPracticeButton did not return to Practice at 1024x640.");

            List<TouchTargetMetrics> undersizedPractice = CollectPracticeTargetsExcludingTemplateParts(practiceView, window)
                .Where(m => !m.MeetsMin40x40)
                .ToList();
            Assert.True(
                undersizedPractice.Count == 0,
                $"At 1024x640, {undersizedPractice.Count} PracticeView target(s) were < 40x40 DIPs (P1-8): {string.Join(", ", undersizedPractice.Select(u => u.Name))}");

            Assert.True(
                sheetCanvas!.Bounds.Height >= 150.0,
                $"At 1024x640, SheetMusicCanvas collapsed to {sheetCanvas.Bounds.Height:F1} DIPs (P1-8).");
            double kbHeight = Math.Clamp(fallingCanvas!.Bounds.Height * 0.22, 88.0, 140.0);
            Assert.True(
                fallingCanvas.Bounds.Height - kbHeight >= 100.0,
                $"At 1024x640, FallingNotesCanvas falling zone collapsed to {fallingCanvas.Bounds.Height - kbHeight:F1} DIPs (P1-8).");
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                ["PlayPauseButton", "RestartButton", "StopButton", "ModeComboBox", "HandComboBox", "SpeedTrainerCheckBox", "ViewModeComboBox", "SheetMusicCanvas", "FallingNotesCanvas"],
                1024,
                640);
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

    private static List<TouchTargetMetrics> CollectPracticeTargetsExcludingTemplateParts(Control root, Window window)
    {
        var results = new List<TouchTargetMetrics>();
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

            if (control is RepeatButton rb &&
                (rb.TemplatedParent is ScrollBar or Track or Slider ||
                 rb.Name is "PART_LineUpButton" or "PART_PageUpButton" or "PART_LineDownButton" or "PART_PageDownButton" ||
                 (rb.Name is "PART_DecreaseButton" or "PART_IncreaseButton" && rb.FindAncestorOfType<Slider>() is not null)))
            {
                continue;
            }

            if (control.TranslatePoint(new Point(0, 0), window) is not null)
            {
                results.Add(TouchUiProbe.MeasureTouchTarget(control, window));
            }
        }

        return results;
    }
}
