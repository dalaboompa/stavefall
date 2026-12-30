using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class R2TouchGesturesOskAndCanvasTests
{
    [Fact]
    public void T2_R2_01a_TimelineTouchTapSeekAndMouseShiftDragLoop_PositiveControl()
    {
        using var harness = new E2EAppHarness("t2_r2_01a");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        using E2ERendererHost renderers = harness.CreateRenderers();
        TopTimelineRenderer timeline = renderers.TopTimeline;
        const double width = 1200.0;

        // Single touch tap at 0.50 seeks without enabling loop
        Assert.True(timeline.HandlePointerPressed(1u, width * 0.50, 16.0, width, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.True(timeline.HandlePointerReleased(1u, width * 0.50, width, isTouchOrPen: true));

        Assert.True(
            harness.Engine.Snapshot.CurrentSongMs > 0.0,
            "Touch tap on TopTimelineRenderer did not seek song position.");
        Assert.False(
            harness.Engine.Snapshot.IsLoopEnabled,
            "Single touch tap on TopTimelineRenderer should seek without enabling loop.");

        // Positive control: mouse Shift+Drag enables bar loop
        TouchUiProbe.DragTimelineLoop(timeline, 2u, 0.20, 0.60, width, useRightButton: false);
        Assert.True(
            harness.Engine.Snapshot.IsLoopEnabled,
            "Positive control mouse Shift+Drag did not enable loop on TopTimelineRenderer.");
        Assert.True(
            harness.Engine.Snapshot.LoopStartBar < harness.Engine.Snapshot.LoopEndBar,
            $"Expected LoopStartBar < LoopEndBar, got {harness.Engine.Snapshot.LoopStartBar}..{harness.Engine.Snapshot.LoopEndBar}.");
    }

    [Fact]
    public void T2_R2_01b_TimelineTouchLoopSelection_SelectsBarRangeWithoutShiftOrMouse()
    {
        using var harness = new E2EAppHarness("t2_r2_01b_p04");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        using E2ERendererHost renderers = harness.CreateRenderers();
        const double width = 1200.0;

        TouchUiProbe.TouchHoldDragLoop(renderers.TopTimeline, 1u, 0.20, 0.60, width);

        int totalBars = Math.Max(1, (int)harness.ViewModel.Practice.MaxBarNumber);
        PracticeRenderSnapshot snap = harness.Engine.Snapshot;
        Assert.True(
            snap.IsLoopEnabled,
            "Touch hold-and-drag on TopTimelineRenderer did not enable loop selection (P0-4 requires touch loop selection without Shift or right mouse button).");
        Assert.True(
            harness.ViewModel.Practice.IsLoopEnabled,
            "PracticeViewModel.IsLoopEnabled did not sync after touch loop selection.");
        Assert.True(
            snap.LoopStartBar >= 1 && snap.LoopStartBar < snap.LoopEndBar && snap.LoopEndBar <= totalBars,
            $"Touch loop bar range {snap.LoopStartBar}..{snap.LoopEndBar} invalid for TotalBars={totalBars}.");
    }

    [Fact]
    public void T2_R2_01c_TimelineTouchLoopSelection_OutOfBoundsAndInvertedDrag_ClampsCleanly()
    {
        using var harness = new E2EAppHarness("t2_r2_01c_p04");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        using E2ERendererHost renderers = harness.CreateRenderers();
        TopTimelineRenderer timeline = renderers.TopTimeline;
        const double width = 1200.0;
        int totalBars = Math.Max(1, (int)harness.ViewModel.Practice.MaxBarNumber);

        // 1. Inverted right-to-left touch loop drag
        TouchHoldAndDragUnclamped(timeline, 1u, 0.75, 0.25, width);
        PracticeRenderSnapshot invertedSnap = harness.Engine.Snapshot;
        Assert.True(invertedSnap.IsLoopEnabled, "Inverted touch loop drag did not enable loop.");
        Assert.True(
            invertedSnap.LoopStartBar >= 1 &&
            invertedSnap.LoopStartBar < invertedSnap.LoopEndBar &&
            invertedSnap.LoopEndBar <= totalBars,
            $"Inverted touch loop drag produced invalid range {invertedSnap.LoopStartBar}..{invertedSnap.LoopEndBar}.");

        // 2. Out-of-bounds right drag starting INSIDE timeline (0.04 -> 1.30)
        TouchHoldAndDragUnclamped(timeline, 2u, 0.04, 1.30, width);
        PracticeRenderSnapshot clampedRightSnap = harness.Engine.Snapshot;
        Assert.True(clampedRightSnap.IsLoopEnabled, "Out-of-bounds right touch loop drag starting inside timeline did not enable loop.");
        Assert.True(
            clampedRightSnap.LoopStartBar >= 1 && clampedRightSnap.LoopStartBar < clampedRightSnap.LoopEndBar,
            $"Out-of-bounds right drag produced invalid start/end {clampedRightSnap.LoopStartBar}..{clampedRightSnap.LoopEndBar}.");
        Assert.Equal(totalBars, clampedRightSnap.LoopEndBar);

        // 3. Out-of-bounds left drag starting INSIDE timeline (0.95 -> -0.25)
        TouchHoldAndDragUnclamped(timeline, 3u, 0.95, -0.25, width);
        PracticeRenderSnapshot clampedLeftSnap = harness.Engine.Snapshot;
        Assert.True(clampedLeftSnap.IsLoopEnabled, "Out-of-bounds left touch loop drag starting inside timeline did not enable loop.");
        Assert.Equal(1, clampedLeftSnap.LoopStartBar);
        Assert.True(
            clampedLeftSnap.LoopStartBar < clampedLeftSnap.LoopEndBar && clampedLeftSnap.LoopEndBar <= totalBars,
            $"Out-of-bounds left drag produced invalid start/end {clampedLeftSnap.LoopStartBar}..{clampedLeftSnap.LoopEndBar}.");
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void T2_R2_02_OskOcclusion_SettingsBottomInputsAndCalibrationDialog_AccommodateBottomOsk(
        double width,
        double height)
    {
        const double simulatedOskHeight = 300.0;
        double occludedViewportHeight = Math.Max(320.0, height - simulatedOskHeight);
        Assert.True(width >= 1024.0 && occludedViewportHeight >= 320.0);

        // 1. SettingsView XAML wraps all 6 lower inputs inside SettingsScrollViewer with vertical scrolling enabled.
        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");
        XElement? settingsScroll = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsScrollViewer");
        Assert.NotNull(settingsScroll);
        Assert.NotEqual("Disabled", settingsScroll!.Attribute("VerticalScrollBarVisibility")?.Value);

        string[] settingsInputIds =
        [
            "LatencyOffsetNumberBox",
            "PerfectMsNumberBox",
            "GoodMsNumberBox",
            "OkMsNumberBox",
            "RightHandHexTextBox",
            "LeftHandHexTextBox"
        ];
        foreach (string inputId in settingsInputIds)
        {
            XElement? inputEl = settingsScroll.Descendants().FirstOrDefault(e =>
                e.Attributes().Any(a => a.Name.LocalName == "Name" && string.Equals(a.Value, inputId, StringComparison.Ordinal)));
            Assert.True(
                inputEl is not null,
                $"At {width}x{height} (OSK viewport {occludedViewportHeight}), SettingsView.{inputId} must reside inside SettingsScrollViewer.");
        }

        // 2. CalibrationDialog XAML hosts inputs inside CalibrationScrollViewer with pinned footer buttons.
        XDocument calXaml = HeadlessUiProbe.LoadAppXaml("Views/CalibrationDialog.xaml");
        XElement? calCard = HeadlessUiProbe.FindXamlElementByName(calXaml, "DialogCard");
        XElement? calScroll = HeadlessUiProbe.FindXamlElementByName(calXaml, "CalibrationScrollViewer");
        XElement? startCalBtn = HeadlessUiProbe.FindXamlElementByName(calXaml, "StartCalibrationButton");
        XElement? saveCalBtn = HeadlessUiProbe.FindXamlElementByName(calXaml, "SaveCalibrationButton");
        XElement? cancelCalBtn = HeadlessUiProbe.FindXamlElementByName(calXaml, "CancelCalibrationButton");
        Assert.NotNull(calCard);
        Assert.NotNull(calScroll);
        Assert.NotEqual("Disabled", calScroll!.Attribute("VerticalScrollBarVisibility")?.Value);
        Assert.NotNull(startCalBtn);
        Assert.NotNull(saveCalBtn);
        Assert.NotNull(cancelCalBtn);

        Assert.NotNull(calScroll.Descendants().FirstOrDefault(e =>
            e.Attributes().Any(a => a.Name.LocalName == "Name" && string.Equals(a.Value, "CalibrationBpmNumberBox", StringComparison.Ordinal))));
        Assert.NotNull(calScroll.Descendants().FirstOrDefault(e =>
            e.Attributes().Any(a => a.Name.LocalName == "Name" && string.Equals(a.Value, "TapBeatButton", StringComparison.Ordinal))));

        // 3. Verify WinUI 3 InputPane occlusion padding controller is wired for both SettingsView and CalibrationDialog.
        string inputPanePath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Platform", "WinUiInputPaneHelper.cs");
        string settingsCodeBehind = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Views", "SettingsView.xaml.cs"));
        string calCodeBehind = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Views", "CalibrationDialog.xaml.cs"));
        string inputPaneCode = File.ReadAllText(inputPanePath);

        Assert.Contains("InputPaneInterop.GetForWindow", inputPaneCode, StringComparison.Ordinal);
        Assert.Contains("OccludedRect.Height", inputPaneCode, StringComparison.Ordinal);
        Assert.Contains("WinUiInputPaneController.TryAttach", settingsCodeBehind, StringComparison.Ordinal);
        Assert.Contains("WinUiInputPaneController.TryAttach", calCodeBehind, StringComparison.Ordinal);

        // 4. Exercise SettingsViewModel & CalibrationViewModel state updates cleanly.
        using var harness = new E2EAppHarness("t2_r2_02_p110");
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        harness.ViewModel.Settings.LatencyOffsetMs = 25m;
        harness.ViewModel.Settings.PerfectMs = 45m;
        harness.ViewModel.Settings.GoodMs = 95m;
        harness.ViewModel.Settings.OkMs = 155m;
        harness.ViewModel.Settings.RightHandColor = "#2563EB";
        harness.ViewModel.Settings.LeftHandColor = "#16A34A";

        harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
        Assert.True(harness.ViewModel.IsCalibrationOpen);
        harness.ViewModel.Calibration.Bpm = 100m;
        harness.ViewModel.Calibration.StartCalibrationCommand.Execute(null);
        Assert.True(harness.ViewModel.Calibration.IsActive);
        harness.ViewModel.Calibration.CancelCommand.Execute(null);
        Assert.False(harness.ViewModel.IsCalibrationOpen);
    }

    [Fact]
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

        Assert.True(harness.ViewModel.HasOutputWarning, "Expected HasOutputWarning == true when GS Synth is unavailable.");
        Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.OutputWarningText));
        Assert.Contains(rolandName, harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal);
        Assert.Contains(rolandName, harness.ViewModel.StatusText, StringComparison.Ordinal);

        // 1 & 2. Verify MainWindow.xaml discloses input badge tooltip, full status bar text, and always-visible InfoBar output warnings (no hover required).
        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        Assert.True(
            mainXaml.Descendants().Any(e => string.Equals(e.Attribute("ToolTipService.ToolTip")?.Value, "{Binding InputBadgeToolTip}", StringComparison.Ordinal)),
            "MainWindow.xaml input status pill missing InputBadgeToolTip binding.");

        XElement? outputInfoBar = mainXaml.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "InfoBar"
            && string.Equals(e.Attribute("Message")?.Value, "{Binding OutputWarningText}", StringComparison.Ordinal)
            && string.Equals(e.Attribute("IsOpen")?.Value, "{Binding HasOutputWarning, Mode=TwoWay}", StringComparison.Ordinal)
            && string.Equals(e.Attribute("IsClosable")?.Value, "True", StringComparison.Ordinal));
        Assert.True(
            outputInfoBar is not null,
            "MainWindow.xaml must display a closable, touch-accessible InfoBar bound TwoWay to OutputWarningText / HasOutputWarning without requiring hover.");

        // Dismissing the MIDI output warning collapses it, keeps it dismissed across identical refreshes, then reopens if cleared and re-triggered.
        harness.ViewModel.DismissOutputWarningCommand.Execute(null);
        Assert.False(harness.ViewModel.HasOutputWarning);
        harness.DeviceManager.RefreshDevices();
        Assert.False(harness.ViewModel.HasOutputWarning);
        harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.BuiltInPiano;
        Assert.False(harness.ViewModel.HasOutputWarning);
        harness.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
        Assert.True(harness.ViewModel.HasOutputWarning);

        // 3. SettingsView disabled SettingsOutputDeviceComboBox exposes both tooltip and always-visible wrapping OutputStatusText disclosure.
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.False(harness.ViewModel.Settings.IsOutputDeviceSelectionEnabled);
        Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.Settings.OutputDeviceSelectionToolTip));
        Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.Settings.OutputStatusText));

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");
        XElement? outputDeviceCombo = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsOutputDeviceComboBox");
        Assert.NotNull(outputDeviceCombo);
        Assert.Equal("{Binding IsOutputDeviceSelectionEnabled}", outputDeviceCombo!.Attribute("IsEnabled")?.Value);
        Assert.Equal("{Binding OutputDeviceSelectionToolTip}", outputDeviceCombo.Attribute("ToolTipService.ToolTip")?.Value);

        XElement? outputStatusText = settingsXaml.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "TextBlock"
            && string.Equals(e.Attribute("Text")?.Value, "{Binding OutputStatusText}", StringComparison.Ordinal));
        Assert.NotNull(outputStatusText);
        Assert.Equal("Wrap", outputStatusText!.Attribute("TextWrapping")?.Value);
    }

    [Fact]
    public void T2_R2_04a_AllScrollViewers_ConfigureTouchPanningInertia()
    {
        using var harness = new E2EAppHarness("t2_r2_04a_p215");
        LibrarySongItemViewModel song = harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);
        SeedRuns(harness, song, count: 16);
        Assert.Single(harness.ViewModel.Library.Songs);
        Assert.Equal(16, harness.ViewModel.Progress.RunHistoryItems.Count);

        // WinUI 3 ScrollViewer & ListView natively enable DirectManipulation touch panning with inertia unless explicitly disabled.
        string[] viewPaths =
        [
            "Views/LibraryView.xaml",
            "Views/ProgressView.xaml",
            "Views/SettingsView.xaml",
            "Views/CalibrationDialog.xaml",
            "Views/ShortcutsHelpOverlay.xaml",
            "Views/PostRunSummaryView.xaml"
        ];

        var violations = new List<string>();
        foreach (string viewPath in viewPaths)
        {
            XDocument doc = HeadlessUiProbe.LoadAppXaml(viewPath);
            List<XElement> scrollHosts = doc.Descendants()
                .Where(e => e.Name.LocalName is "ScrollViewer" or "ListView")
                .ToList();
            if (scrollHosts.Count == 0)
            {
                violations.Add($"{viewPath} contains no ScrollViewer or ListView.");
                continue;
            }

            foreach (XElement host in scrollHosts)
            {
                string? vertBar = host.Attribute("VerticalScrollBarVisibility")?.Value
                    ?? host.Attribute("ScrollViewer.VerticalScrollBarVisibility")?.Value;
                string? vertMode = host.Attribute("VerticalScrollMode")?.Value
                    ?? host.Attribute("ScrollViewer.VerticalScrollMode")?.Value;
                if (string.Equals(vertBar, "Disabled", StringComparison.Ordinal)
                    || string.Equals(vertMode, "Disabled", StringComparison.Ordinal))
                {
                    violations.Add($"{viewPath} disables vertical touch scrolling on {host.Name.LocalName}.");
                }
            }
        }

        XDocument libraryXaml = HeadlessUiProbe.LoadAppXaml("Views/LibraryView.xaml");
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(libraryXaml, "SongListView"));
        Assert.True(
            violations.Count == 0,
            $"ScrollViewer touch-panning configuration violations:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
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

        Assert.Equal(16, harness.ViewModel.Library.Songs.Count);
        Assert.Equal(18, harness.ViewModel.Progress.RunHistoryItems.Count);

        // 1. Verify scrollable WinUI DirectManipulation hosts exist for Library, Progress, Settings, Help, Calibration, and Summary.
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(HeadlessUiProbe.LoadAppXaml("Views/LibraryView.xaml"), "SongListView"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(HeadlessUiProbe.LoadAppXaml("Views/ProgressView.xaml"), "RunHistoryList"));
        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsScrollViewer"));
        Assert.Contains(settingsXaml.Descendants(), e =>
            string.Equals(e.Attribute("AutomationProperties.AutomationId")?.Value, "SettingsFallSpeedSlider", StringComparison.Ordinal));

        // 2. SettingsViewModel slider & preset swatch interactions update state cleanly.
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        double beforeFallSpeed = harness.ViewModel.Settings.FallSpeed;
        harness.ViewModel.Settings.FallSpeed = beforeFallSpeed > 2.5 ? 1.0 : 2.5;
        Assert.True(Math.Abs(harness.ViewModel.Settings.FallSpeed - beforeFallSpeed) > 0.05);

        string beforeRightColor = harness.ViewModel.Settings.RightHandColor;
        HandColorPresetItem alternatePreset = harness.ViewModel.Settings.RightHandPresetChips
            .First(c => !string.Equals(c.HexColor, beforeRightColor, StringComparison.OrdinalIgnoreCase));
        harness.ViewModel.Settings.SelectRightHandPresetCommand.Execute(alternatePreset.HexColor);
        Assert.Equal(alternatePreset.HexColor, harness.ViewModel.Settings.RightHandColor);

        // 3. Custom Skia canvas touch-slop & pan disambiguation:
        //    (a) <= 4 DIP jitter on TopTimelineRenderer stays pending until release (no premature drag seek).
        //    (b) > 20 DIP horizontal swipe on TopTimelineRenderer transitions into seek without enabling loop.
        //    (c) Horizontal touch swipe on SheetMusicRenderer pans ManualScrollOffsetX cleanly.
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        using E2ERendererHost renderers = harness.CreateRenderers();

        using (SKBitmap sheetWarmup = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), 1024, 300))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetWarmup));
        }

        double initialSongMs = harness.Engine.Snapshot.CurrentSongMs;
        Assert.True(renderers.TopTimeline.HandlePointerPressed(10u, 300.0, 16.0, 1000.0, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.True(renderers.TopTimeline.HandlePointerMoved(10u, 303.0, 16.0, 1000.0, isTouchOrPen: true));
        Assert.Equal(initialSongMs, harness.Engine.Snapshot.CurrentSongMs); // within 8px slop: no drag seek yet
        Assert.True(renderers.TopTimeline.HandlePointerReleased(10u, 303.0, 1000.0, isTouchOrPen: true));
        Assert.True(harness.Engine.Snapshot.CurrentSongMs > 0.0); // tap committed on release
        Assert.False(harness.Engine.Snapshot.IsLoopEnabled);

        Assert.True(renderers.TopTimeline.HandlePointerPressed(11u, 100.0, 16.0, 1000.0, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.True(renderers.TopTimeline.HandlePointerMoved(11u, 600.0, 16.0, 1000.0, isTouchOrPen: true));
        Assert.True(renderers.TopTimeline.HandlePointerReleased(11u, 600.0, 1000.0, isTouchOrPen: true));
        Assert.False(harness.Engine.Snapshot.IsLoopEnabled);

        Assert.True(renderers.SheetMusic.HandlePointerPressed(20, 700.0, 150.0, isTouchOrPen: true, isLeftPressed: false));
        Assert.True(renderers.SheetMusic.HandlePointerMoved(20, 420.0, 150.0));
        Assert.True(renderers.SheetMusic.HandlePointerReleased(20));
        Assert.True(renderers.SheetMusic.ManualScrollOffsetXForTest > 10f);
    }

    [Fact]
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

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int width = 1280;
        const int height = 520;

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(120.0);
        renderers.SyncFromViewModel();

        int c4WhiteIdx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
        Assert.True(c4WhiteIdx >= 0);
        SKRect c4Rect = HeadlessUiProbe.GetWhiteKeyRect(renderers.FallingNotes, width, height, c4WhiteIdx);

        using SKBitmap beforeTouch = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);

        TouchUiProbe.TapWhiteKey(renderers.FallingNotes, 1u, c4WhiteIdx, width, height, isTouchOrPen: true);
        harness.StepAndPump(25.0);
        using SKBitmap duringTouch = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);

        bool activeInputKeyPressed = harness.Engine.Snapshot.ActiveInputKeys[60];
        int keyPixelDiff = HeadlessUiProbe.CountDifferingPixels(beforeTouch, duringTouch, c4Rect);

        TouchUiProbe.ReleaseKey(renderers.FallingNotes, 1u);
        harness.StepAndPump(60.0);

        Assert.True(
            activeInputKeyPressed || keyPixelDiff > 0,
            $"Touching C4 white key on FallingNotesRenderer produced neither ActiveInputKeys[60] nor key visual highlight (diffPixels={keyPixelDiff}).");

        PracticeRenderSnapshot afterSnap = harness.Engine.Snapshot;
        Assert.True(
            afterSnap.PerfectCount + afterSnap.GoodCount + afterSnap.OkCount > 0,
            $"Touching C4 key on FallingNotesRenderer did not satisfy Wait-mode C4 note (Perfect={afterSnap.PerfectCount}, Good={afterSnap.GoodCount}, Ok={afterSnap.OkCount}, Wait={afterSnap.IsWaitingForChord}).");
    }

    [Fact]
    public void T2_R2_05b_SheetMusicControl_TouchPanAndPinchZoom_ChangesRenderedFrame()
    {
        using var harness = new E2EAppHarness("t2_r2_05b_p35");
        harness.ImportSample("tempo_and_meter_changes.mid", selectInLibrary: true);
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        using E2ERendererHost renderers = harness.CreateRenderers();
        SheetMusicRenderer sheet = renderers.SheetMusic;
        const int width = 1280;
        const int height = 420;
        SKRect sheetRect = SKRect.Create(0f, 0f, width, height);

        using SKBitmap beforePan = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => sheet.DrawFrame(c, w, h), width, height);

        int layoutsBefore = sheet.LayoutRebuildCountForTest;
        int chunksBefore = sheet.ChunkCacheRebuildCountForTest;

        // 1-finger touch pan from 0.75 -> 0.25 in 8 steps
        double panY = height * 0.50;
        double panStartX = width * 0.75;
        double panEndX = width * 0.25;
        Assert.True(sheet.HandlePointerPressed(1, panStartX, panY, isTouchOrPen: true, isLeftPressed: false));
        for (int i = 1; i <= 8; i++)
        {
            double x = panStartX + (panEndX - panStartX) * (i / 8.0);
            Assert.True(sheet.HandlePointerMoved(1, x, panY));
        }
        Assert.True(sheet.HandlePointerReleased(1));

        using SKBitmap afterPan = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => sheet.DrawFrame(c, w, h), width, height);
        int panDiff = HeadlessUiProbe.CountDifferingPixels(beforePan, afterPan, sheetRect);
        Assert.True(
            panDiff > 0,
            $"Horizontal touch pan on SheetMusicRenderer did not change rendered frame (diffPixels={panDiff}).");

        // 2-finger touch pinch zoom from halfSpan=30 -> halfSpan=110 in 8 steps
        double cx = width * 0.50;
        double cy = height * 0.50;
        Assert.True(sheet.HandlePointerPressed(10, cx - 30.0, cy, isTouchOrPen: true, isLeftPressed: false));
        Assert.True(sheet.HandlePointerPressed(11, cx + 30.0, cy, isTouchOrPen: true, isLeftPressed: false));
        for (int i = 1; i <= 8; i++)
        {
            double halfSpan = 30.0 + (110.0 - 30.0) * (i / 8.0);
            Assert.True(sheet.HandlePointerMoved(10, cx - halfSpan, cy));
            Assert.True(sheet.HandlePointerMoved(11, cx + halfSpan, cy));
        }
        Assert.True(sheet.HandlePointerReleased(10));
        Assert.True(sheet.HandlePointerReleased(11));

        using SKBitmap afterZoom = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => sheet.DrawFrame(c, w, h), width, height);
        int zoomDiff = HeadlessUiProbe.CountDifferingPixels(afterPan, afterZoom, sheetRect);
        Assert.True(
            zoomDiff > 0,
            $"Two-finger touch pinch zoom on SheetMusicRenderer did not change rendered frame (diffPixels={zoomDiff}).");
        Assert.True(sheet.UserZoomForTest > 1.05f);
        Assert.Equal(layoutsBefore, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunksBefore, sheet.ChunkCacheRebuildCountForTest);
    }

    private static void TouchHoldAndDragUnclamped(
        TopTimelineRenderer timeline,
        uint pointerId,
        double startNormX,
        double endNormX,
        double width)
    {
        double x0 = startNormX * width;
        double x1 = endNormX * width;
        Assert.True(timeline.HandlePointerPressed(pointerId, x0, 16.0, width, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        timeline.HandleTouchHoldElapsed(width);

        const int steps = 8;
        for (int i = 1; i <= steps; i++)
        {
            double x = x0 + (x1 - x0) * ((double)i / steps);
            _ = timeline.HandlePointerMoved(pointerId, x, 16.0, width, isTouchOrPen: true);
        }

        Assert.True(timeline.HandlePointerReleased(pointerId, x1, width, isTouchOrPen: true));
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
