using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class R1LayoutAndHighDpiTests
{
    [Theory]
    [InlineData("Roland Digital Piano")]
    [InlineData("Roland FP-10 Digital Piano USB-MIDI Port 1")]
    public void T1_R1_01_HeaderInputBadge_RolandDeviceName_HasTooltipAndTrimmingInWinUiShell(string deviceName)
    {
        using var harness = new E2EAppHarness("t1_r1_01", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices(deviceName);
        harness.DeviceManager.RefreshDevices();

        Assert.Contains(deviceName, harness.ViewModel.InputBadgeText, StringComparison.Ordinal);
        Assert.Contains(deviceName, harness.ViewModel.InputBadgeToolTip, StringComparison.Ordinal);

        var mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        var badgeText = HeadlessUiProbe.FindXamlElementByName(mainXaml, "InputBadgeTextBlock");
        Assert.NotNull(badgeText);
        Assert.Equal("CharacterEllipsis", badgeText!.Attribute("TextTrimming")?.Value);
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "InputBadgeBorder"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "HeaderOutputModeComboBox"));
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1024, 640)]
    [InlineData(1280, 640)]
    public void T1_R1_02_SplitViewGeometry_PreservesSheetAndFallingZoneAcrossViewportSizes(int width, int height)
    {
        using var harness = new E2EAppHarness("t1_r1_02");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(200.0);

        using E2ERendererHost renderers = harness.CreateRenderers();
        int stageHeight = Math.Max(260, height - 220);
        int sheetH = (int)(stageHeight * 0.48);
        int fallingH = stageHeight - sheetH - 8;

        using SKBitmap sheetFrame = DpiRenderProbe.RenderAtDpi(renderers.SheetMusic.DrawFrame, width - 80, sheetH, 1.0);
        using SKBitmap fallingFrame = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, width - 80, fallingH, 1.0);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame), $"SheetMusic blank at {width}x{height}.");
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame), $"FallingNotes blank at {width}x{height}.");
    }

    [Fact]
    public void T1_R1_03_ShortcutsHelpOverlay_HasArbitrationSectionAndScrollableHost()
    {
        using var harness = new E2EAppHarness("t1_r1_03");
        harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);

        string helpXaml = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Views", "ShortcutsHelpOverlay.xaml"));
        Assert.Contains("HelpOverlayCard", helpXaml, StringComparison.Ordinal);
        Assert.Contains("CloseHelpOverlayButton", helpXaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer", helpXaml, StringComparison.Ordinal);
        Assert.Contains("HelpSectionPcPiano", helpXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void T1_R1_04a_Dpi1xBaseline_SharpnessPositiveControl()
    {
        AssertDpiSharpness(1.0);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [InlineData(2.5)]
    public void T1_R1_04b_FractionalAndHighDpi_SkiaImageCachesRemainSharp(double scale)
    {
        AssertDpiSharpness(scale);
    }

    [Fact]
    public void T1_R1_05_SubtitlesAndLibraryTrackRow_WrapOrTrimCleanlyInWinUiXaml()
    {
        string libXaml = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Views", "LibraryView.xaml"));
        Assert.Contains("TextWrapping=\"Wrap\"", libXaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", libXaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1024, 640)]
    public void T1_R1_06_KeyboardAndFallingNoteLabels_RenderDistinctPixelsWithShowNoteNames(int width, int height)
    {
        using var harness = new E2EAppHarness("t1_r1_06");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(150.0);

        using E2ERendererHost renderers = harness.CreateRenderers();
        harness.ViewModel.Practice.ShowNoteNames = true;
        renderers.SyncFromViewModel();
        using SKBitmap withNames = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, width - 64, Math.Max(240, height - 220), 1.0);

        harness.ViewModel.Practice.ShowNoteNames = false;
        renderers.SyncFromViewModel();
        using SKBitmap withoutNames = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, width - 64, Math.Max(240, height - 220), 1.0);

        Assert.True(HeadlessUiProbe.CountDifferingPixels(withNames, withoutNames) > 20, $"Note names did not render at {width}x{height}.");
    }

    [Fact]
    public void T1_R1_07_SheetMusic4kVerticalScaling_UtilizesViewportProportionally()
    {
        using var harness = new E2EAppHarness("t1_r1_07");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap hdFrame = DpiRenderProbe.RenderAtDpi(renderers.SheetMusic.DrawFrame, 1280, 420, 1.0);
        using SKBitmap uhdFrame = DpiRenderProbe.RenderAtDpi(renderers.SheetMusic.DrawFrame, 1920, 900, 2.0);

        Assert.True(HeadlessUiProbe.HasNonUniformPixels(hdFrame));
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(uhdFrame));
        Assert.Equal(3840, uhdFrame.Width);
        Assert.Equal(1800, uhdFrame.Height);
    }

    private static void AssertDpiSharpness(double scale)
    {
        using var harness = new E2EAppHarness($"t1_r1_04_{scale:F2}");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.SelectedTheme = "Light";

        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap fallingBmp = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, 1024, 320, scale);
        using SKBitmap timelineBmp = DpiRenderProbe.RenderAtDpi(renderers.TopTimeline.DrawFrame, 1024, 44, scale);
        using SKBitmap sheetBmp = DpiRenderProbe.RenderAtDpi(renderers.SheetMusic.DrawFrame, 1024, 280, scale);

        DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(
            fallingBmp,
            new SKRectI(0, (int)(fallingBmp.Height * 0.78), fallingBmp.Width, fallingBmp.Height));
        Assert.True(kbMetrics.HasNonUniformPixels, $"FallingNotes keyboard blank at {scale}x DPI.");
        Assert.True(kbMetrics.CrispWhitePixels > 50, $"Expected crisp white keys at {scale}x DPI.");

        DpiSharpnessMetrics timelineMetrics = DpiRenderProbe.AnalyzeSharpness(timelineBmp);
        Assert.True(timelineMetrics.HasNonUniformPixels, $"TopTimeline blank at {scale}x DPI.");

        DpiSharpnessMetrics sheetMetrics = DpiRenderProbe.AnalyzeSharpness(sheetBmp);
        Assert.True(sheetMetrics.HasNonUniformPixels, $"SheetMusic blank at {scale}x DPI.");
    }
}

[Collection("MemoryAndPackagingSerial")]
public sealed class R1LiveWindowFrameTests
{
    [Fact]
    public void T1_R1_08_DefaultMainWindowOuterFrame_Fits720pWorkingArea()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t1_r1_08_frame");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox);
        string dataDir = sandbox.GetPath("data");
        LiveProcessProbe.SeedDataDirectory(dataDir);

        using LiveProcessSession session = LiveProcessProbe.Launch(exePath, dataDir);
        UiRect outerRect = UiaAutomationProbe.GetWindowRectDips(session.MainWindowHandle);
        UiRect workArea = UiaAutomationProbe.GetWindowWorkingAreaDips(session.MainWindowHandle);

        var (cleanClose, exitCode) = session.CloseCleanly();
        Assert.True(cleanClose, "Stavefall.App.exe did not close cleanly after outer frame check.");
        Assert.Equal(0, exitCode);

        Assert.True(
            outerRect.Height <= 672.0 && outerRect.Height <= workArea.Height + 1.0,
            $"Default MainWindow outer frame height ({outerRect.Height:F1} DIPs) exceeded 720p logical WorkingArea (672.0 DIPs, host workArea={workArea.Height:F1} DIPs).");
        Assert.True(
            outerRect.Width <= 1280.0 && outerRect.Width <= workArea.Width + 1.0,
            $"Default MainWindow outer frame width ({outerRect.Width:F1} DIPs) exceeded 720p width (1280.0 DIPs, host workArea={workArea.Width:F1} DIPs).");
    }
}
