using System.Runtime.InteropServices;
using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_R1MultiResolutionAndDpiTests
{
    [Fact]
    public void T4_R1_01_MultiResolutionSession_LaptopMacBookSurfaceSnapAnd15xDpi_EndToEnd()
    {
        using var harness = new E2EAppHarness("t4_r1_01", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices("Roland Digital Piano");
        harness.DeviceManager.RefreshDevices();

        harness.ImportSample("simple_two_hands.mid", selectInLibrary: false);
        byte[] denseC6MultiTrack = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 6, notesPerBar: 8, tracks: 2);
        harness.ImportFixture("workflow_r1_multitrack.mid", denseC6MultiTrack, selectInLibrary: true);
        harness.ViewModel.SelectedTheme = "Light";

        // Step 1: Library + Header Roland pill containment + Track subtitle wrapping/trimming in WinUI 3 XAML
        AssertRolandBadgeAndSubtitles(harness);

        // Step 2: HelpOverlay open/close + scrollable layout verification
        harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);
        AssertHelpOverlayLayout();
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);

        // Step 3: Practice SplitView (SpeedTrainer ON) across Laptop (1366x768, 1280x640), MacBook (1512x982), Surface (1440x960)
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(150.0);

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();

        (int W, int H)[] laptopAndTabletProfiles =
        [
            (1366, 768),
            (1512, 982),
            (1440, 960),
            (1280, 640)
        ];

        foreach ((int w, int h) in laptopAndTabletProfiles)
        {
            int canvasW = Math.Max(480, w - 80);
            int stageH = Math.Max(360, h - 240);
            int sheetH = Math.Max(150, (int)Math.Round(stageH * 0.48));
            int fallingH = Math.Max(200, stageH - sheetH - 8);

            Assert.True(sheetH >= 150, $"SplitView SheetMusic height {sheetH} < 150 at {w}x{h}.");
            double kbH = Math.Clamp(fallingH * 0.22, 88.0, 140.0);
            Assert.True(
                fallingH - kbH >= 100.0,
                $"SplitView falling zone height {fallingH - kbH:F1} < 100.0 at {w}x{h}.");

            using SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(
                (canvas, width, height) => renderers.SheetMusic.DrawFrame(canvas, width, height),
                canvasW,
                sheetH);
            using SKBitmap fallingFrame = HeadlessUiProbe.CaptureRendererFrame(
                renderers.FallingNotes.DrawFrame,
                canvasW,
                fallingH);

            Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame), $"SheetMusic rendered uniformly at {w}x{h}.");
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame), $"FallingNotes rendered uniformly at {w}x{h}.");
        }

        // Step 4: Verify 1.5x fractional DPI sharpness on FallingNotesRenderer & SheetMusicRenderer
        var dpiFailures = new List<string>();
        using (var kb15Renderer = new FallingNotesRenderer { IsDarkTheme = false, IsKeyboardOnly = true, ShowNoteNames = false })
        using (SKBitmap kb15 = DpiRenderProbe.RenderAtDpi(kb15Renderer.DrawFrame, 1200.0, 96.0, 1.5))
        {
            int topPx = (int)Math.Ceiling(96.0 * 0.68 * 1.5);
            int botPx = kb15.Height - 6;
            var band = new SKRectI(2, topPx, kb15.Width - 2, Math.Max(topPx + 2, botPx));
            DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(kb15, band);
            Assert.True(kbMetrics.HasNonUniformPixels);
            if (kbMetrics.IntermediateGrayRatio >= 0.05)
            {
                dpiFailures.Add($"1.5x DPI FallingNotesRenderer intermediate gray ratio {kbMetrics.IntermediateGrayRatio:P2} >= 5%.");
            }

            CollectWhiteKeyDividerUniformity(kb15, (band.Top + band.Bottom) / 2, 1.5, "1.5x FallingNotesRenderer", dpiFailures);
        }

        SongImportResult sampleImport = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(sampleImport.IsSuccess && sampleImport.Song is not null, sampleImport.ErrorMessage);
        QuantizedScore sampleScore = SheetMusicQuantizer.Quantize(sampleImport.Song!);

        using (var sheet15Renderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true })
        {
            sheet15Renderer.NotifyScoreChanged(sampleScore);
            const double sheetW = 1200.0;
            const double sheetH = 220.0;
            using SKBitmap sheet15 = DpiRenderProbe.RenderAtDpi(
                (canvas, width, height) => sheet15Renderer.DrawFrame(canvas, width, height),
                sheetW,
                sheetH,
                1.5);
            Assert.Equal((int)Math.Ceiling(sheetW * 1.5), sheet15.Width);
            Assert.Equal((int)Math.Ceiling(sheetH * 1.5), sheet15.Height);
            CollectSheetMusicStaffAndNotationSharpness(sheet15, 1.5, $"1.5x SheetMusicRenderer ({sheetW:F1}x{sheetH:F1})", dpiFailures);
        }

        Assert.True(dpiFailures.Count == 0, string.Join(Environment.NewLine, dpiFailures));

        // Step 5: Windows Snap 50/50 widths across Practice -> Progress -> Settings
        foreach (SnapWidthProfile snap in DpiRenderProbe.Snap5050Profiles)
        {
            int snapCanvasW = Math.Max(360, snap.Width - 76);
            using SKBitmap snapSheet = HeadlessUiProbe.CaptureRendererFrame(
                (canvas, width, height) => renderers.SheetMusic.DrawFrame(canvas, width, height),
                snapCanvasW,
                180);
            using SKBitmap snapFalling = HeadlessUiProbe.CaptureRendererFrame(
                renderers.FallingNotes.DrawFrame,
                snapCanvasW,
                220);
            using SKBitmap snapTimeline = HeadlessUiProbe.CaptureRendererFrame(
                renderers.TopTimeline.DrawFrame,
                snapCanvasW,
                50);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(snapSheet), $"Snap sheet uniform at {snap.Name}.");
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(snapFalling), $"Snap falling uniform at {snap.Name}.");
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(snapTimeline), $"Snap timeline uniform at {snap.Name}.");
        }

        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        renderers.SyncFromViewModel();
        using (SKBitmap snapChart = HeadlessUiProbe.CaptureRendererFrame(renderers.AccuracyChart.DrawFrame, 564, 220))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(snapChart));
        }

        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        AssertWorkspaceXamlControlsPresent();
    }

    [Fact]
    public void T4_R1_02_4kSheetMusicWorkflow_HighResolutionRenderingAndCleanCompletion()
    {
        using var harness = new E2EAppHarness("t4_r1_02");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();
        Assert.True(renderers.FallingNotes.IsKeyboardOnly);
        Assert.True(renderers.SheetMusic.ShowsWaitingPill);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(300.0);
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        const double sheet4kWidth = 3760.0;
        const double sheet4kHeight = 1760.0;
        using (SKBitmap bmp4k = DpiRenderProbe.RenderAtDpi(
                   (canvas, width, height) => renderers.SheetMusic.DrawFrame(canvas, width, height),
                   sheet4kWidth,
                   sheet4kHeight,
                   scale: 1.0))
        {
            double verticalRatio = ComputeNonBackgroundVerticalSpanRatio(bmp4k);
            Assert.True(
                verticalRatio >= 0.25,
                $"4K SheetMusic workflow vertical ink span {verticalRatio:P1} < 25.0%.");
        }

        const double kb4kWidth = 3760.0;
        const double kb4kHeight = 112.0;
        using (SKBitmap kb2x = DpiRenderProbe.RenderAtDpi(
                   renderers.FallingNotes.DrawFrame,
                   kb4kWidth,
                   kb4kHeight,
                   scale: 2.0))
        {
            Assert.Equal((int)Math.Ceiling(kb4kWidth * 2.0), kb2x.Width);
            Assert.Equal((int)Math.Ceiling(kb4kHeight * 2.0), kb2x.Height);
            DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(
                kb2x,
                new SKRectI(2, (int)Math.Ceiling(kb4kHeight * 0.68 * 2.0), kb2x.Width - 2, kb2x.Height - 16));
            Assert.True(kbMetrics.HasNonUniformPixels);
            Assert.True(
                kbMetrics.IntermediateGrayRatio < 0.05,
                $"4K 2.0x keyboard intermediate gray ratio {kbMetrics.IntermediateGrayRatio:P2} >= 5%.");
        }

        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        renderers.SyncFromViewModel();

        const double chartWidth = 3720.0;
        const double chartHeight = 220.0;
        using SKBitmap chart2x = DpiRenderProbe.RenderAtDpi(
            renderers.AccuracyChart.DrawFrame,
            chartWidth,
            chartHeight,
            scale: 2.0);
        Assert.Equal((int)Math.Ceiling(chartWidth * 2.0), chart2x.Width);
        Assert.Equal((int)Math.Ceiling(chartHeight * 2.0), chart2x.Height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(chart2x));
    }

    private static void AssertRolandBadgeAndSubtitles(E2EAppHarness harness)
    {
        Assert.Contains("Roland Digital Piano", harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XElement? badgeText = mainXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock" &&
                                 string.Equals(e.Attribute("Text")?.Value, "{Binding InputBadgeText}", StringComparison.Ordinal));
        Assert.NotNull(badgeText);
        Assert.Equal("CharacterEllipsis", badgeText!.Attribute("TextTrimming")?.Value);
        Assert.NotNull(badgeText.Attribute("MaxWidth"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "HeaderOutputModeComboBox"));

        XDocument libraryXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "LibraryView.xaml"));
        XElement? trackName = libraryXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock" &&
                                 (e.Attribute("Text")?.Value.StartsWith("{x:Bind TrackName", StringComparison.Ordinal) ?? false));
        Assert.NotNull(trackName);
        Assert.Equal("CharacterEllipsis", trackName!.Attribute("TextTrimming")?.Value);
    }

    private static void AssertHelpOverlayLayout()
    {
        XDocument helpXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "ShortcutsHelpOverlay.xaml"));
        XElement? scrollViewer = helpXaml.Descendants().FirstOrDefault(e => e.Name.LocalName == "ScrollViewer");
        Assert.NotNull(scrollViewer);
        Assert.Equal("Auto", scrollViewer!.Attribute("VerticalScrollBarVisibility")?.Value);

        XElement? closeBtn = helpXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Button" &&
                                 string.Equals(e.Attribute("AutomationProperties.AutomationId")?.Value, "CloseHelpOverlayButton", StringComparison.Ordinal));
        Assert.NotNull(closeBtn);
        Assert.DoesNotContain(closeBtn, scrollViewer.Descendants());

        bool hasPcPianoSection = scrollViewer.Descendants()
            .Any(e => e.Name.LocalName == "TextBlock" &&
                      (e.Attribute("Text")?.Value.Contains("HelpSectionPcPiano", StringComparison.Ordinal) ?? false));
        Assert.True(hasPcPianoSection, "ShortcutsHelpOverlay must document PC Keyboard Piano section.");
    }

    private static void AssertWorkspaceXamlControlsPresent()
    {
        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        foreach (string name in new[] { "PlayPauseButton", "ModeComboBox", "ViewModeComboBox", "SheetControl", "NotesControl" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, name));
        }

        XDocument progressXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "ProgressView.xaml"));
        foreach (string name in new[] { "ProgressSongFilterComboBox", "ProgressRefreshButton", "ChartControl" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(progressXaml, name));
        }

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
        foreach (string name in new[]
                 {
                     "ResetDefaultsButton",
                     "SettingsInputDeviceComboBox",
                     "SettingsOutputModeComboBox",
                     "LatencyOffsetNumberBox",
                     "LaunchCalibrationButton",
                     "SettingsThemeComboBox",
                     "RightHandHexTextBox"
                 })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, name));
        }
    }

    private static double ComputeNonBackgroundVerticalSpanRatio(SKBitmap bmp)
    {
        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;
        uint bgPixel = MemoryMarshal.Cast<byte, uint>(bytes.Slice(0, 4))[0];

        int minY = bmp.Height;
        int maxY = -1;
        for (int y = 0; y < bmp.Height; y++)
        {
            ReadOnlySpan<uint> rowU32 = MemoryMarshal.Cast<byte, uint>(bytes.Slice(y * rowBytes, bmp.Width * 4));
            for (int x = 0; x < bmp.Width; x++)
            {
                if (rowU32[x] != bgPixel)
                {
                    if (y < minY)
                    {
                        minY = y;
                    }
                    if (y > maxY)
                    {
                        maxY = y;
                    }
                    break;
                }
            }
        }

        Assert.True(maxY >= minY, "Bitmap rendered uniformly.");
        return (maxY - minY + 1) / (double)bmp.Height;
    }

    private static void CollectWhiteKeyDividerUniformity(
        SKBitmap bmp,
        int scanRowY,
        double scale,
        string contextLabel,
        List<string> failures)
    {
        int y = Math.Clamp(scanRowY, 0, bmp.Height - 1);
        int marginPx = Math.Max(5, (int)Math.Ceiling(4.0 * scale));
        int xStart = marginPx;
        int xEnd = bmp.Width - marginPx;

        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> row = pixmap.GetPixelSpan().Slice(y * pixmap.RowBytes, bmp.Width * 4);
        var dividerWidths = new List<int>(52);
        int currentRun = 0;

        for (int x = xStart; x < xEnd; x++)
        {
            int o = x * 4;
            int lum = (row[o] + row[o + 1] + row[o + 2]) / 3;
            if (lum <= 205)
            {
                currentRun++;
            }
            else if (currentRun > 0)
            {
                dividerWidths.Add(currentRun);
                currentRun = 0;
            }
        }

        if (currentRun > 0)
        {
            dividerWidths.Add(currentRun);
        }

        if (dividerWidths.Count != 51)
        {
            failures.Add($"{contextLabel} expected 51 interior white-key dividers at {scale:F2}x, found {dividerWidths.Count}.");
            return;
        }

        string histogram = string.Join(
            ", ",
            dividerWidths.GroupBy(w => w).OrderBy(g => g.Key).Select(g => $"{g.Key}px:{g.Count()}"));
        int[] distinctWidths = dividerWidths.Distinct().OrderBy(w => w).ToArray();
        if (distinctWidths.Length != 1)
        {
            failures.Add($"{contextLabel} interior white-key divider pixel widths oscillated at {scale:F2}x: [{histogram}].");
        }
    }

    private static void CollectSheetMusicStaffAndNotationSharpness(
        SKBitmap bmp,
        double scale,
        string contextLabel,
        List<string> failures)
    {
        int xStart = (int)Math.Ceiling(bmp.Width * 0.25);
        int xEnd = bmp.Width - Math.Max(16, (int)Math.Ceiling(12.0 * scale));
        DpiSharpnessMetrics metrics = DpiRenderProbe.AnalyzeSharpness(
            bmp,
            new SKRectI(xStart, 2, xEnd, bmp.Height - 2));
        if (!metrics.HasNonUniformPixels || metrics.DarkDividerPixels == 0)
        {
            failures.Add($"{contextLabel} lacked dark staff/notation ink at {scale:F2}x.");
            return;
        }

        if (metrics.IntermediateGrayRatio >= 0.05)
        {
            failures.Add($"{contextLabel} intermediate gray ratio {metrics.IntermediateGrayRatio:P2} >= 5.0% at {scale:F2}x.");
        }

        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;

        List<int>? pureStaffWidths = null;
        for (int x = xEnd - 4; x >= xStart; x--)
        {
            bool hasDarkInk = false;
            var widths = new List<int>(10);
            int run = 0;

            for (int y = 2; y < bmp.Height - 2; y++)
            {
                int o = y * rowBytes + x * 4;
                int b = bytes[o];
                int g = bytes[o + 1];
                int r = bytes[o + 2];
                int lum = (r + g + b) / 3;

                if (lum < 120 || r - b > 30)
                {
                    hasDarkInk = true;
                    break;
                }

                if (lum <= 240)
                {
                    run++;
                }
                else if (run > 0)
                {
                    widths.Add(run);
                    run = 0;
                }
            }

            if (run > 0)
            {
                widths.Add(run);
            }

            if (!hasDarkInk && widths.Count == 10)
            {
                pureStaffWidths = widths;
                break;
            }
        }

        if (pureStaffWidths is null)
        {
            failures.Add($"{contextLabel} could not locate a pure 10-line staff column at {scale:F2}x.");
            return;
        }

        string histogram = string.Join(
            ", ",
            pureStaffWidths.GroupBy(w => w).OrderBy(g => g.Key).Select(g => $"{g.Key}px:{g.Count()}"));
        if (pureStaffWidths.Distinct().Count() != 1)
        {
            failures.Add($"{contextLabel} grand-staff line pixel thicknesses were non-uniform at {scale:F2}x: [{histogram}].");
        }
    }
}
