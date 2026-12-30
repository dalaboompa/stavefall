using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaEUiAndNotationBoundaryTests
{
    [Fact]
    public void T2_E_01_TextBoxNumericUpDownOpenComboFocusSuppression_AndModalKeyIsolation()
    {
        // Verify WinUI 3 XAML declares expected text/number/combo inputs and modal overlays.
        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml("Views/PracticeView.xaml");
        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");

        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "LoopStartNumberBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "ModeComboBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "RightHandHexTextBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "HelpOverlay"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "CalibrationOverlay"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "PostRunSummaryOverlay"));

        using var harness = new E2EAppHarness("t2_e_01");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.IsKeyboardPianoEnabled = true;

        // 1. NumberBox / TextBox / open ComboBox focus suppresses practice shortcuts & QWERTY piano notes
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.Space));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.OemOpenBrackets, AppKeyModifiers.None, isTextInputFocused: true));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.OemPlus, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.Equal));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Z, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.Z));
        harness.StepAndPump();

        Assert.False(harness.ViewModel.Practice.IsPlaying);
        Assert.False(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.Equal(100, harness.ViewModel.Practice.TempoPercent);
        Assert.True(harness.DeviceManager.InputQueue.IsEmpty);

        // 2. Focused interactive control (e.g. closed ComboBox/Button/CheckBox) suppresses Space/Enter hijacking (WCAG 2.1.1)
        Assert.False(harness.ViewModel.HandleKeyDown(
            AppKey.Space,
            AppKeyModifiers.None,
            isTextInputFocused: false,
            AppPhysicalKey.Space,
            isInteractiveControlFocused: true));
        Assert.False(harness.ViewModel.Practice.IsPlaying);

        // 3. TextBox focus on Settings suppresses all shortcuts & QWERTY
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.W));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.Space));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);
        Assert.False(harness.ViewModel.Practice.IsPlaying);

        // 4. Modal key isolation: HelpOverlay > CalibrationOverlay > PostRunSummaryOverlay
        harness.ViewModel.NavigateToPracticeCommand.Execute(null);

        // HelpOverlay keeps Space away from practice playback (so modal controls/scroll remain WCAG-accessible) and dismisses on Esc
        harness.ViewModel.IsHelpOverlayOpen = true;
        _ = harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Space);
        Assert.False(harness.ViewModel.Practice.IsPlaying);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);

        // CalibrationOverlay routes Space->CalibrationTap, swallows W, dismisses on Esc
        harness.ViewModel.OpenCalibrationCommand.Execute(null);
        harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 1, targetBeats: 4, minRequiredTaps: 4);
        harness.StepAndPump(510.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.W));
        Assert.Contains("Matched taps: 0 / 4", harness.ViewModel.Calibration.MatchedTapsText);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Space));
        _ = harness.ViewModel.HandleKeyUp(AppKey.Space, isTextInputFocused: false, AppPhysicalKey.Space);
        Assert.Contains("Matched taps: 1 / 4", harness.ViewModel.Calibration.MatchedTapsText);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness.ViewModel.IsCalibrationOpen);

        // PostRunSummaryOverlay swallows W/Space from practice engine and dismisses on Esc
        harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
            "m-1", "s-1", "Test", DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both,
            false, null, null, 100, 90.0, 5, 4, 1, 0, 0, 0, 5, new Dictionary<int, int>()));
        harness.ViewModel.IsPostRunSummaryOpen = true;
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.W));
        Assert.False(harness.ViewModel.Practice.IsPlaying);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
    }

    [Fact]
    public void T2_E_02_QuantizationGridExtremesTripletsAndBarlineTies_QuantizeDeterministically()
    {
        byte[] midi = MidiFixtureBuilder.BuildTripletAndBarlineTieMidi();
        using var stream = new MemoryStream(midi, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Triplet and Tie");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        QuantizationGrid[] grids =
        [
            QuantizationGrid.Quarter,
            QuantizationGrid.Eighth,
            QuantizationGrid.Sixteenth,
            QuantizationGrid.ThirtySecond
        ];

        foreach (QuantizationGrid grid in grids)
        {
            QuantizedScore score = SheetMusicQuantizer.Quantize(song, grid);
            Assert.Equal(grid, score.Grid);
            Assert.Equal(2, score.Measures.Count);
            int expectedBar1Slots = grid == QuantizationGrid.Quarter ? (int)grid : (int)grid * 3;
            Assert.Equal(expectedBar1Slots, score.Measures[0].SlotsPerMeasure);
            Assert.Equal((int)grid, score.Measures[1].SlotsPerMeasure);
            if (grid != QuantizationGrid.Quarter)
            {
                Assert.Equal(3, score.Measures[0].TrebleEvents.Count(e => !e.IsRest && e.TupletActual == 3 && e.TupletNormal == 2));
            }

            foreach (QuantizedMeasure measure in score.Measures)
            {
                foreach (QuantizedChordEvent evt in measure.TrebleEvents.Concat(measure.BassEvents))
                {
                    Assert.True(evt.SlotLength > 0);
                    Assert.True(evt.EndTimeMs >= evt.StartTimeMs);
                }
            }

            // G4 (67) spans barline 1 -> 2, so Bar 1 has IsTiedToNext and Bar 2 has IsTiedFromPrevious
            Assert.Contains(score.Measures[0].TrebleEvents, e => !e.IsRest && e.IsTiedToNext);
            Assert.Contains(score.Measures[1].TrebleEvents, e => !e.IsRest && e.IsTiedFromPrevious);
        }

        // Finest grid (1/32) preserves more distinct triplet onset slots than coarsest grid (1/4)
        QuantizedScore quarterScore = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Quarter);
        QuantizedScore thirtySecondScore = SheetMusicQuantizer.Quantize(song, QuantizationGrid.ThirtySecond);
        int quarterNoteEvents = quarterScore.Measures[0].TrebleEvents.Count(e => !e.IsRest);
        int thirtySecondNoteEvents = thirtySecondScore.Measures[0].TrebleEvents.Count(e => !e.IsRest);
        Assert.True(thirtySecondNoteEvents >= quarterNoteEvents);
    }

    [Fact]
    public void T2_E_03_ExtremeKeySignaturesPlusMinus7AndLedgerLines_RenderDistinctlyInSheetMusic()
    {
        using var harness = new E2EAppHarness("t2_e_03");
        harness.ImportFixture("extreme_keys_ledgers.mid", MidiFixtureBuilder.BuildExtremeKeySignatureAndLedgerMidi());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        QuantizedScore? score = harness.ViewModel.Practice.CurrentQuantizedScore;
        Assert.NotNull(score);
        Assert.Equal(2, score!.Measures.Count);
        Assert.Equal(-7, score.Measures[0].KeyFifths);
        Assert.True(score.Measures[0].ShowKeySignature);
        Assert.Equal(7, score.Measures[1].KeyFifths);
        Assert.True(score.Measures[1].ShowKeySignature);

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int width = 1280;
        const int height = 420;

        harness.ViewModel.SelectedTheme = "Light";
        renderers.SyncFromViewModel();
        using SKBitmap lightFrame = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightFrame));

        harness.ViewModel.SelectedTheme = "Dark";
        renderers.SyncFromViewModel();
        using SKBitmap darkFrame = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkFrame));
        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame) > 5000);
    }

    [Fact]
    public void T2_E_04_RapidViewModeAndQuantizationGridSwitching_MidPlaybackAndIdle_NoCrashOrLeakedFrames()
    {
        using var harness = new E2EAppHarness("t2_e_04");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        using E2ERendererHost renderers = harness.CreateRenderers();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        for (int cycle = 0; cycle < 3; cycle++)
        {
            foreach (ViewModeOption viewOpt in harness.ViewModel.Practice.AvailableViewModes)
            {
                harness.ViewModel.Practice.SelectedViewMode = viewOpt;
                foreach (QuantizationOption qOpt in harness.ViewModel.Practice.AvailableQuantizations)
                {
                    harness.ViewModel.Practice.SelectedQuantization = qOpt;
                    harness.StepAndPump(40.0);
                    renderers.SyncFromViewModel();

                    Assert.Equal(qOpt.Grid, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
                    if (viewOpt.Mode == PracticeViewMode.FallingNotes)
                    {
                        Assert.False(renderers.FallingNotes.IsKeyboardOnly);
                        Assert.False(renderers.SheetMusic.ShowsWaitingPill);
                    }
                    else if (viewOpt.Mode == PracticeViewMode.SheetMusic)
                    {
                        Assert.True(renderers.FallingNotes.IsKeyboardOnly);
                        Assert.True(renderers.SheetMusic.ShowsWaitingPill);
                    }
                    else
                    {
                        Assert.False(renderers.FallingNotes.IsKeyboardOnly);
                        Assert.False(renderers.SheetMusic.ShowsWaitingPill);
                    }
                }
            }
        }

        using (SKBitmap fallingFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1280, 360))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame));
        }

        using (SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), 1280, 320))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));
        }

        // Stopping playback halts animation loop cleanly
        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.StepAndPump(500.0);
        Assert.False(harness.ViewModel.ShouldContinueRendering());

        // Switching while idle keeps ShouldContinueRendering == false
        harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[0];
        harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes[1];
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }

    [Theory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void T2_E_05_LongDeviceNameTruncationTwoWayNumericClampingAndInvalidHexColor(double width, double height)
    {
        const string longInputName = "Roland FP-10 Digital Piano USB MIDI Interface";
        const string longOutputName = "Roland FP-10 Digital Piano USB MIDI Output Port";

        using var harness = new E2EAppHarness("t2_e_05", withStandardDevices: false, includeGsSynth: false);
        harness.MockInput.SetDevices(longInputName);
        harness.MockOutput.SetDevices(longOutputName);
        harness.DeviceManager.RefreshDevices();

        // Verify WinUI 3 XAML declares bounded device combo/badge truncation contracts.
        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XElement? headerCombo = HeadlessUiProbe.FindXamlElementByName(mainXaml, "HeaderInputDeviceComboBox");
        Assert.NotNull(headerCombo);
        Assert.True(
            headerCombo!.Attribute("MaxWidth") is not null
            || headerCombo.Attribute("Width") is not null
            || string.Equals(headerCombo.Attribute("HorizontalAlignment")?.Value, "Stretch", StringComparison.Ordinal),
            "HeaderInputDeviceComboBox must declare a bounded width or stretch inside its bounded Flyout.");

        XElement? badgeTextBlock = mainXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock"
                && string.Equals(e.Attribute("Text")?.Value, "{Binding InputBadgeText}", StringComparison.Ordinal));
        Assert.NotNull(badgeTextBlock);
        Assert.Equal("CharacterEllipsis", badgeTextBlock!.Attribute("TextTrimming")?.Value);
        Assert.NotNull(badgeTextBlock.Attribute("MaxWidth"));

        Assert.Contains(longInputName, harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

        harness.ViewModel.NavigateToSettingsCommand.Execute(null);

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");
        XElement? settingsInputCombo = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsInputDeviceComboBox");
        XElement? settingsOutputCombo = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsOutputDeviceComboBox");
        Assert.NotNull(settingsInputCombo);
        Assert.NotNull(settingsOutputCombo);
        Assert.True(
            settingsInputCombo!.Attribute("Width") is not null
            || string.Equals(settingsInputCombo.Attribute("HorizontalAlignment")?.Value, "Stretch", StringComparison.Ordinal),
            "SettingsInputDeviceComboBox must have a bounded Width or Stretch alignment.");
        Assert.True(
            settingsOutputCombo!.Attribute("Width") is not null
            || string.Equals(settingsOutputCombo.Attribute("HorizontalAlignment")?.Value, "Stretch", StringComparison.Ordinal),
            "SettingsOutputDeviceComboBox must have a bounded Width or Stretch alignment.");

        Assert.Contains(harness.ViewModel.Settings.InputDeviceOptions, o => string.Equals(o.DisplayName, longInputName, StringComparison.Ordinal));
        Assert.Contains(harness.ViewModel.Settings.OutputDeviceOptions, o => string.Equals(o.DisplayName, longOutputName, StringComparison.Ordinal));

        // Verify WinUI 3 NumberBox bounds match SettingsViewModel clamping invariants.
        XElement? perfectBox = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "PerfectMsNumberBox");
        XElement? goodBox = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "GoodMsNumberBox");
        XElement? okBox = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "OkMsNumberBox");
        XElement? latencyBox = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "LatencyOffsetNumberBox");
        XElement? rightHexBox = HeadlessUiProbe.FindXamlElementByName(settingsXaml, "RightHandHexTextBox");
        Assert.NotNull(perfectBox);
        Assert.NotNull(goodBox);
        Assert.NotNull(okBox);
        Assert.NotNull(latencyBox);
        Assert.NotNull(rightHexBox);
        Assert.Equal("-500", latencyBox!.Attribute("Minimum")?.Value);
        Assert.Equal("500", latencyBox.Attribute("Maximum")?.Value);

        // TwoWay numeric clamping on SettingsViewModel
        harness.ViewModel.Settings.PerfectMs = 160m;
        Assert.Equal(160m, harness.ViewModel.Settings.GoodMs);
        Assert.Equal(160m, harness.ViewModel.Settings.OkMs);

        harness.ViewModel.Settings.OkMs = 40m;
        harness.ViewModel.Settings.GoodMs = 40m;
        Assert.Equal(160m, harness.ViewModel.Settings.OkMs);
        Assert.Equal(160m, harness.ViewModel.Settings.GoodMs);

        harness.ViewModel.Settings.LatencyOffsetMs = 999m;
        Assert.Equal(500m, harness.ViewModel.Settings.LatencyOffsetMs);
        harness.ViewModel.Settings.LatencyOffsetMs = -999m;
        Assert.Equal(-500m, harness.ViewModel.Settings.LatencyOffsetMs);

        // Invalid hex color rejected and previously valid hex preserved in SettingsStore
        harness.ViewModel.Settings.RightHandColor = "#123456";
        Assert.True(harness.ViewModel.Settings.IsRightHandColorValid);

        harness.ViewModel.Settings.RightHandColor = "not-a-hex";
        Assert.False(harness.ViewModel.Settings.IsRightHandColorValid);
        Assert.Equal("#123456", harness.SettingsStore.Load().RightHandColor);

        // Verify Skia renderer preserves the last valid hex color and renders cleanly at the profile dimensions.
        using E2ERendererHost renderers = harness.CreateRenderers();
        Assert.Equal("#123456", renderers.FallingNotes.RightHandHexColor);
        using SKBitmap frame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, (int)width, Math.Max(200, (int)(height * 0.5)));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame));
    }
}
