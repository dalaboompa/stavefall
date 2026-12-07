using System.Xml.Linq;
using SkiaSharp;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_ThemeDpiAndSettingsCustomizationTests
{
    [Fact]
    public void T4_06_ThemeAndResolutionCustomization_SplitViewSettingsAndVisualBounds()
    {
        using var harness = new E2EAppHarness("t4_06");
        harness.ImportSample("simple_two_hands.mid");

        // Customize colors, note names, fall speed, and Dark theme via Settings
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        harness.ViewModel.Settings.RightHandColor = "#DC2626";
        harness.ViewModel.Settings.LeftHandColor = "#059669";
        harness.ViewModel.Settings.ShowNoteNames = false;
        harness.ViewModel.Settings.FallSpeed = 1.5;
        harness.ViewModel.Settings.SelectedTheme = "Dark";

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
        foreach (string name in new[]
                 {
                     "ResetDefaultsButton",
                     "SettingsInputDeviceComboBox",
                     "SettingsOutputModeComboBox",
                     "SettingsThemeComboBox",
                     "RightHandHexTextBox",
                     "LeftHandHexTextBox"
                 })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, name));
        }

        // Switch to Practice SplitView at 1280x720 Dark
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();

        Assert.Equal("#DC2626", renderers.FallingNotes.RightHandHexColor);
        Assert.Equal("#059669", renderers.FallingNotes.LeftHandHexColor);
        Assert.False(renderers.FallingNotes.ShowNoteNames);
        Assert.False(renderers.SheetMusic.ShowNoteNames);

        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        foreach (string name in new[] { "PlayPauseButton", "ModeComboBox", "ViewModeComboBox", "SheetControl", "NotesControl" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, name));
        }

        using SKBitmap dark1280Falling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 320);
        using SKBitmap dark1280Sheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);
        Assert.Equal(1240, dark1280Falling.Width);
        Assert.Equal(320, dark1280Falling.Height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(dark1280Falling));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(dark1280Sheet));

        // Switch to Light theme at 1280x720 and confirm full-frame Light vs Dark visual contrast
        harness.ViewModel.SelectedTheme = "Light";
        renderers.SyncFromViewModel();

        using SKBitmap light1280Falling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 320);
        using SKBitmap light1280Sheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(dark1280Falling, light1280Falling) > 10_000);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(dark1280Sheet, light1280Sheet) > 10_000);

        // Compact 1024x640 (minimum supported size) SplitView & Progress rendering
        using (SKBitmap compactFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 960, 220))
        using (SKBitmap compactSheet = HeadlessUiProbe.CaptureRendererFrame(
                   (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
                   960,
                   180))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactFalling));
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactSheet));
        }

        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        renderers.SyncFromViewModel();

        XDocument progressXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "ProgressView.xaml"));
        foreach (string name in new[] { "ProgressSongFilterComboBox", "ProgressRefreshButton", "ChartControl" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(progressXaml, name));
        }

        using SKBitmap compactChart = HeadlessUiProbe.CaptureRendererFrame(renderers.AccuracyChart.DrawFrame, 960, 220);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(compactChart));
    }
}
