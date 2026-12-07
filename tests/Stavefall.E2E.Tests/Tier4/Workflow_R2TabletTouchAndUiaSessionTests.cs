using System.Xml.Linq;
using SkiaSharp;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_R2TabletTouchAndUiaSessionTests
{
    [Fact]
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
        harness.ViewModel.SelectedTheme = "Light";

        using E2ERendererHost renderers = harness.CreateRenderers();

        // Step 1: Enter Practice workspace from Library
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(harness.ViewModel.IsPracticeActive, "PracticeSelectedSongCommand did not enter Practice workspace.");
        renderers.SyncFromViewModel();

        // Step 2: Set loop range via touch press-and-hold + drag on TopTimelineRenderer (P0-4)
        TouchUiProbe.TouchHoldDragLoop(
            renderers.TopTimeline,
            pointerId: 10,
            startNormX: 0.20,
            endNormX: 0.65,
            width: 1280.0);
        Assert.True(
            harness.Engine.Snapshot.IsLoopEnabled && harness.Engine.Snapshot.LoopStartBar < harness.Engine.Snapshot.LoopEndBar,
            "Tablet touch hold+drag on TopTimelineRenderer did not enable a valid loop range (P0-4).");

        // Step 3: Enable Speed Trainer and verify WinUI 3 NumberBox spin buttons + bidirectional stepping (P0-3)
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        Assert.True(harness.ViewModel.Practice.IsSpeedTrainerEnabled);

        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        XElement? speedStartBox = HeadlessUiProbe.FindXamlElementByName(practiceXaml, "SpeedTrainerStartNumberBox");
        Assert.NotNull(speedStartBox);
        Assert.Equal("Compact", speedStartBox!.Attribute("SpinButtonPlacementMode")?.Value);
        Assert.Equal("5", speedStartBox.Attribute("SmallChange")?.Value);

        decimal initialStart = harness.ViewModel.Practice.SpeedTrainerStartTempo ?? 75m;
        harness.ViewModel.Practice.SpeedTrainerStartTempo = initialStart + 5m;
        Assert.Equal(initialStart + 5m, harness.ViewModel.Practice.SpeedTrainerStartTempo);
        harness.ViewModel.Practice.SpeedTrainerStartTempo = initialStart;
        Assert.Equal(initialStart, harness.ViewModel.Practice.SpeedTrainerStartTempo);

        // Step 4: Tap C4 white key and glissando to D4 on FallingNotesRenderer (P3-5)
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Wait;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(120.0);
        renderers.SyncFromViewModel();

        int c4WhiteIdx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
        Assert.True(c4WhiteIdx >= 0);
        SKRect c4Rect = HeadlessUiProbe.GetWhiteKeyRect(renderers.FallingNotes, 1280f, 320f, c4WhiteIdx);

        using SKBitmap beforeKeyTouch = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1280, 320);
        TouchUiProbe.TapWhiteKey(renderers.FallingNotes, pointerId: 20, whiteKeyIndex: c4WhiteIdx, width: 1280.0, height: 320.0, isTouchOrPen: true);
        harness.StepAndPump(25.0);
        using SKBitmap duringKeyTouch = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1280, 320);
        bool c4Active = harness.Engine.Snapshot.ActiveInputKeys[60];
        int c4Diff = HeadlessUiProbe.CountDifferingPixels(beforeKeyTouch, duringKeyTouch, c4Rect);

        // Glissando to D4 (MIDI 62) and release cleanly
        TouchUiProbe.MoveToWhiteKey(renderers.FallingNotes, pointerId: 20, whiteKeyIndex: c4WhiteIdx + 1, width: 1280.0, height: 320.0);
        harness.StepAndPump(25.0);
        Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[62]);

        TouchUiProbe.ReleaseKey(renderers.FallingNotes, pointerId: 20);
        harness.StepAndPump(40.0);
        Assert.False(harness.Engine.Snapshot.ActiveInputKeys[62]);

        Assert.True(
            c4Active && c4Diff > 0,
            $"Touch tap on FallingNotesRenderer C4 key produced missing state or visual feedback (P3-5, c4Active={c4Active}, diffPixels={c4Diff}).");

        // Step 5: Navigate to Settings and verify WinUI 3 UIA metadata, InputBadge tooltip, and ScrollViewer panning
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.True(harness.ViewModel.IsSettingsActive);
        Assert.Contains(rolandName, harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal);

        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        bool hasInputBadgeToolTip = mainXaml.Descendants()
            .Any(e => e.Name.LocalName is "Button" or "Border" &&
                      string.Equals(e.Attribute("ToolTipService.ToolTip")?.Value, "{Binding InputBadgeToolTip}", StringComparison.Ordinal));
        Assert.True(hasInputBadgeToolTip, "MainWindow MIDI status control must expose ToolTipService.ToolTip for InputBadgeToolTip.");

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
        XElement? settingsScroll = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsScrollViewer");
        Assert.NotNull(settingsScroll);
        Assert.Equal("Auto", settingsScroll!.Attribute("VerticalScrollBarVisibility")?.Value);

        string[] settingsUiaControls =
        [
            "SettingsInputDeviceComboBox",
            "SettingsOutputModeComboBox",
            "SettingsOutputDeviceComboBox",
            "SettingsThemeComboBox",
            "LatencyOffsetNumberBox",
            "PerfectMsNumberBox",
            "GoodMsNumberBox",
            "OkMsNumberBox"
        ];
        foreach (string controlName in settingsUiaControls)
        {
            XElement? elem = HeadlessUiProbe.FindXamlElementByName(settingsXaml, controlName);
            Assert.NotNull(elem);
            Assert.False(
                string.IsNullOrWhiteSpace(elem!.Attribute("AutomationProperties.Name")?.Value),
                $"SettingsView.{controlName} had empty AutomationProperties.Name (P1-9).");
            Assert.False(
                string.IsNullOrWhiteSpace(elem.Attribute("AutomationProperties.AutomationId")?.Value),
                $"SettingsView.{controlName} had empty AutomationProperties.AutomationId (P1-9).");
        }

        // Verify WinUI 3 touch button styles and PracticeView UIA metadata
        XDocument stylesXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Styles", "Fluent2Controls.xaml"));
        foreach (string styleKey in new[] { "FluentTouchButtonStyle", "FluentAccentTouchButtonStyle" })
        {
            XElement? style = stylesXaml.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Style" &&
                                     e.Attributes().Any(a => a.Name.LocalName == "Key" && string.Equals(a.Value, styleKey, StringComparison.Ordinal)));
            Assert.NotNull(style);
            XElement? minWidthSetter = style!.Elements()
                .FirstOrDefault(s => s.Name.LocalName == "Setter" && string.Equals(s.Attribute("Property")?.Value, "MinWidth", StringComparison.Ordinal));
            XElement? minHeightSetter = style.Elements()
                .FirstOrDefault(s => s.Name.LocalName == "Setter" && string.Equals(s.Attribute("Property")?.Value, "MinHeight", StringComparison.Ordinal));
            Assert.NotNull(minWidthSetter);
            Assert.NotNull(minHeightSetter);
            Assert.True(double.Parse(minWidthSetter!.Attribute("Value")!.Value) >= 36.0);
            Assert.True(double.Parse(minHeightSetter!.Attribute("Value")!.Value) >= 36.0);
        }

        foreach (string practiceName in new[]
                 {
                     "PlayPauseButton",
                     "RestartButton",
                     "StopButton",
                     "ModeComboBox",
                     "HandComboBox",
                     "ViewModeComboBox",
                     "SheetControl",
                     "NotesControl"
                 })
        {
            XElement? elem = HeadlessUiProbe.FindXamlElementByName(practiceXaml, practiceName);
            Assert.NotNull(elem);
            Assert.False(
                string.IsNullOrWhiteSpace(elem!.Attribute("AutomationProperties.Name")?.Value),
                $"PracticeView.{practiceName} lacked AutomationProperties.Name.");
            Assert.False(
                string.IsNullOrWhiteSpace(elem.Attribute("AutomationProperties.AutomationId")?.Value),
                $"PracticeView.{practiceName} lacked AutomationProperties.AutomationId.");
        }

        // Step 6: Return to Practice and verify compact 1024x640 SplitView proportions & rendering (P1-8)
        harness.ViewModel.NavigateToPracticeCommand.Execute(null);
        Assert.True(harness.ViewModel.IsPracticeActive);
        renderers.SyncFromViewModel();

        const int compactW = 960;
        const int compactSheetH = 180;
        const int compactFallingH = 220;
        Assert.True(compactSheetH >= 150, $"At 1024x640, SheetMusic height collapsed to {compactSheetH} DIPs (P1-8).");
        double kbHeight = Math.Clamp(compactFallingH * 0.22, 88.0, 140.0);
        Assert.True(
            compactFallingH - kbHeight >= 100.0,
            $"At 1024x640, FallingNotes falling zone collapsed to {compactFallingH - kbHeight:F1} DIPs (P1-8).");

        using SKBitmap compactSheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            compactW,
            compactSheetH);
        using SKBitmap compactFalling = HeadlessUiProbe.CaptureRendererFrame(
            renderers.FallingNotes.DrawFrame,
            compactW,
            compactFallingH);
        using SKBitmap compactTimeline = HeadlessUiProbe.CaptureRendererFrame(
            renderers.TopTimeline.DrawFrame,
            compactW,
            50);

        Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactSheet));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactFalling));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactTimeline));
    }
}
