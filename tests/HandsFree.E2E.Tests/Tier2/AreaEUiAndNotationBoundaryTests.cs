using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.App.Input;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.Core.Storage;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier2;

public sealed class AreaEUiAndNotationBoundaryTests
{
    [AvaloniaFact]
    public void T2_E_01_TextBoxNumericUpDownOpenComboFocusSuppression_AndModalKeyIsolation()
    {
        using var harness = new E2EAppHarness("t2_e_01");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.IsKeyboardPianoEnabled = true;

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var loopStartInput = practiceView.FindControl<NumericUpDown>("LoopStartInput")!;
            var modeCombo = practiceView.FindControl<ComboBox>("ModeComboBox")!;

            // 1. NumericUpDown focus suppresses practice shortcuts & QWERTY piano notes
            loopStartInput.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(loopStartInput));

            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemOpenBrackets, RawInputModifiers.None, PhysicalKey.BracketLeft, "[");
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            HeadlessUiProbe.PressKey(window, Key.Z, RawInputModifiers.None, PhysicalKey.Z, "z");
            harness.StepAndPump();

            Assert.False(harness.ViewModel.Practice.IsPlaying);
            Assert.False(harness.ViewModel.Practice.IsLoopEnabled);
            Assert.Equal(100, harness.ViewModel.Practice.TempoPercent);
            Assert.True(harness.DeviceManager.InputQueue.IsEmpty);

            // 2. Open ComboBox suppresses practice shortcuts
            modeCombo.IsDropDownOpen = true;
            modeCombo.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(modeCombo));

            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.Practice.IsPlaying);
            modeCombo.IsDropDownOpen = false;

            // 3. TextBox focus on Settings suppresses all shortcuts & QWERTY
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            var rightColorBox = settingsView.FindControl<TextBox>("RightHandColorTextBox")!;
            rightColorBox.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(rightColorBox));

            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // 4. Modal key isolation: HelpOverlay > CalibrationOverlay > PostRunSummaryOverlay
            harness.ViewModel.NavigateToPracticeCommand.Execute(null);
            window.Focus();
            Dispatcher.UIThread.RunJobs();

            // HelpOverlay swallows Space/W and dismisses on Esc
            harness.ViewModel.IsHelpOverlayOpen = true;
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.Practice.IsPlaying);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);

            // CalibrationOverlay routes Space->CalibrationTap, swallows W, dismisses on Esc
            harness.ViewModel.OpenCalibrationCommand.Execute(null);
            harness.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 1, targetBeats: 4, minRequiredTaps: 4);
            harness.StepAndPump(510.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.Contains("Matched taps: 0 / 4", harness.ViewModel.Calibration.MatchedTapsText);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.Contains("Matched taps: 1 / 4", harness.ViewModel.Calibration.MatchedTapsText);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsCalibrationOpen);

            // PostRunSummaryOverlay swallows W/Space from practice engine and dismisses on Esc
            harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                "m-1", "s-1", "Test", DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both,
                false, null, null, 100, 90.0, 5, 4, 1, 0, 0, 0, 5, new Dictionary<int, int>()));
            harness.ViewModel.IsPostRunSummaryOpen = true;
            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.False(harness.ViewModel.Practice.IsPlaying);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
        }
        finally
        {
            window.Close();
        }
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
            Assert.Equal((int)grid, score.Measures[0].SlotsPerMeasure);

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

    [AvaloniaFact]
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

        MainWindow window = harness.CreateWindow();
        try
        {
            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);

            harness.ViewModel.SelectedTheme = "Light";
            using WriteableBitmap lightFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightFrame, sheetRect));

            harness.ViewModel.SelectedTheme = "Dark";
            using WriteableBitmap darkFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkFrame, sheetRect));
            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame, sheetRect) > 5000);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_E_04_RapidViewModeAndQuantizationGridSwitching_MidPlaybackAndIdle_NoCrashOrLeakedFrames()
    {
        using var harness = new E2EAppHarness("t2_e_04");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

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

                        Assert.Equal(qOpt.Grid, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
                        if (viewOpt.Mode == PracticeViewMode.FallingNotes)
                        {
                            Assert.False(sheetCanvas.IsVisible);
                            Assert.False(fallingCanvas.IsKeyboardOnly);
                        }
                        else if (viewOpt.Mode == PracticeViewMode.SheetMusic)
                        {
                            Assert.True(sheetCanvas.IsVisible);
                            Assert.True(fallingCanvas.IsKeyboardOnly);
                        }
                        else
                        {
                            Assert.True(sheetCanvas.IsVisible);
                            Assert.False(fallingCanvas.IsKeyboardOnly);
                        }
                    }
                }
            }

            using (WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame));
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
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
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

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            var headerCombo = window.FindControl<ComboBox>("InputDeviceComboBox")!;
            AssertDeviceComboTruncated(headerCombo, longInputName);

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            var settingsInputCombo = settingsView.FindControl<ComboBox>("SettingsInputDeviceComboBox")!;
            var settingsOutputCombo = settingsView.FindControl<ComboBox>("SettingsOutputDeviceComboBox")!;
            AssertDeviceComboTruncated(settingsInputCombo, longInputName);
            AssertDeviceComboTruncated(settingsOutputCombo, longOutputName);

            // TwoWay NumericUpDown clamping
            var perfectNud = settingsView.FindControl<NumericUpDown>("PerfectMsInput")!;
            var goodNud = settingsView.FindControl<NumericUpDown>("GoodMsInput")!;
            var okNud = settingsView.FindControl<NumericUpDown>("OkMsInput")!;
            var latencyNud = settingsView.FindControl<NumericUpDown>("LatencyOffsetInput")!;
            var rightHexBox = settingsView.FindControl<TextBox>("RightHandColorTextBox")!;

            perfectNud.Value = 160m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(160m, goodNud.Value);
            Assert.Equal(160m, okNud.Value);

            okNud.Value = 40m;
            goodNud.Value = 40m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(160m, okNud.Value);
            Assert.Equal(160m, goodNud.Value);

            latencyNud.Value = 999m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(500m, latencyNud.Value);
            latencyNud.Value = -999m;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(-500m, latencyNud.Value);

            // Invalid hex color rejected and previously valid hex preserved in SettingsStore
            rightHexBox.Text = "#123456";
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness.ViewModel.Settings.IsRightHandColorValid);

            rightHexBox.Text = "not-a-hex";
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness.ViewModel.Settings.IsRightHandColorValid);
            Assert.Equal("#123456", harness.SettingsStore.Load().RightHandColor);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertDeviceComboTruncated(ComboBox comboBox, string expectedDeviceName)
    {
        TextBlock? textBlock = comboBox.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(tb => string.Equals(tb.Text, expectedDeviceName, StringComparison.Ordinal));
        Assert.NotNull(textBlock);
        Assert.Equal(TextTrimming.CharacterEllipsis, textBlock!.TextTrimming);
        Assert.True(textBlock.Bounds.Width > 0);
        Assert.True(textBlock.Bounds.Width <= comboBox.Bounds.Width + 0.5);
        Assert.True(textBlock.TextLayout.WidthIncludingTrailingWhitespace <= textBlock.Bounds.Width + 0.5);
    }
}
