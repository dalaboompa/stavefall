using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_ThemeDpiAndSettingsCustomizationTests
{
    [AvaloniaFact]
    public void T4_06_ThemeAndResolutionCustomization_SplitViewSettingsAndVisualBounds()
    {
        using var harness = new E2EAppHarness("t4_06");
        harness.ImportSample("simple_two_hands.mid");

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            // Customize colors, note names, fall speed, and Dark theme via Settings
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            harness.ViewModel.Settings.RightHandColor = "#DC2626";
            harness.ViewModel.Settings.LeftHandColor = "#059669";
            harness.ViewModel.Settings.ShowNoteNames = false;
            harness.ViewModel.Settings.FallSpeed = 1.5;
            harness.ViewModel.Settings.SelectedTheme = "Dark";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "SettingsWorkspace",
                ["ResetDefaultsButton", "SettingsInputDeviceComboBox", "SettingsOutputModeComboBox", "SettingsThemeComboBox", "RightHandColorTextBox", "LeftHandColorTextBox"],
                1280,
                720);

            // Switch to Practice SplitView at 1280x720 Dark
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Assert.Equal("#DC2626", fallingCanvas.RightHandHexColor);
            Assert.Equal("#059669", fallingCanvas.LeftHandHexColor);
            Assert.False(fallingCanvas.ShowNoteNames);
            Assert.False(sheetCanvas.ShowNoteNames);

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                ["PlayPauseButton", "ModeComboBox", "ViewModeComboBox", "SheetMusicCanvas", "FallingNotesCanvas"],
                1280,
                720);

            using WriteableBitmap dark1280Frame = HeadlessUiProbe.CaptureFrame(window);
            Assert.Equal(1280, dark1280Frame.PixelSize.Width);
            Assert.Equal(720, dark1280Frame.PixelSize.Height);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(dark1280Frame));

            // Switch to Light theme at 1280x720 and confirm full-frame Light vs Dark visual contrast
            harness.ViewModel.SelectedTheme = "Light";
            using WriteableBitmap light1280Frame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(dark1280Frame, light1280Frame) > 10_000);

            // Resize to 1024x640 (minimum supported size) and verify zero overlap/clipping
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                ["PlayPauseButton", "ModeComboBox", "ViewModeComboBox", "SheetMusicCanvas", "FallingNotesCanvas"],
                1024,
                640);

            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "ProgressWorkspace",
                ["ProgressSongFilterComboBox", "ProgressRefreshButton", "ProgressTotalRunsTextBlock", "AccuracyChart"],
                1024,
                640);
        }
        finally
        {
            window.Close();
        }
    }
}
