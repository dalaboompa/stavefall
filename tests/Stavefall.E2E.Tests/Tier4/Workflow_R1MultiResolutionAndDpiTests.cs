using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.Views;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_R1MultiResolutionAndDpiTests
{
    [AvaloniaFact]
    public void T4_R1_01_MultiResolutionSession_LaptopMacBookSurfaceSnapAnd15xDpi_EndToEnd()
    {
        using var harness = new E2EAppHarness("t4_r1_01", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices("Roland Digital Piano");
        harness.DeviceManager.RefreshDevices();

        harness.ImportSample("simple_two_hands.mid", selectInLibrary: false);
        byte[] denseC6MultiTrack = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 6, notesPerBar: 8, tracks: 2);
        harness.ImportFixture("workflow_r1_multitrack.mid", denseC6MultiTrack, selectInLibrary: true);

        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Step 1: 1280x720 Library + Header Roland pill containment + Track MultiBinding wrap/trim
            AssertRolandBadgeAndSubtitles(window, harness, 1280, 720);

            // Step 2: 1280x720 HelpOverlay arbitration section unclipped in viewport
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AssertHelpOverlayArbitrationVisible(window, 1280, 720);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);

            // Step 3: Practice SplitView (SpeedTrainer ON) across Laptop (1366x768, 1280x640), MacBook (1512x982), Surface (1440x960)
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(150.0);

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            (int W, int H)[] laptopAndTabletProfiles =
            [
                (1366, 768),
                (1512, 982),
                (1440, 960),
                (1280, 640)
            ];

            foreach ((int w, int h) in laptopAndTabletProfiles)
            {
                DpiRenderProbe.MeasureWindowLayoutAtProfile(window, w, h);
                Assert.True(
                    sheetCanvas.Bounds.Height >= 150.0,
                    $"SplitView SheetMusicCanvas height {sheetCanvas.Bounds.Height:F1} < 150.0 at {w}x{h}.");
                double kbH = Math.Clamp(fallingCanvas.Bounds.Height * 0.22, 88.0, 140.0);
                Assert.True(
                    fallingCanvas.Bounds.Height - kbH >= 100.0,
                    $"SplitView falling zone height {fallingCanvas.Bounds.Height - kbH:F1} < 100.0 at {w}x{h}.");

                using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window)));
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window)));
            }

            // Step 4: Verify 1.5x fractional DPI sharpness on FallingNotesControl & SheetMusicControl
            var dpiFailures = new List<string>();
            using (SKBitmap kb15 = DpiRenderProbe.RenderControlAtDpi(
                       new FallingNotesControl { IsDarkTheme = false, IsKeyboardOnly = true, ShowNoteNames = false },
                       fallingCanvas.Bounds.Width,
                       96.0,
                       1.5))
            {
                int topPx = (int)Math.Ceiling(96.0 * 0.68 * 1.5);
                int botPx = kb15.Height - 6;
                var band = new SKRectI(2, topPx, kb15.Width - 2, Math.Max(topPx + 2, botPx));
                DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(kb15, band);
                Assert.True(kbMetrics.HasNonUniformPixels);
                if (kbMetrics.IntermediateGrayRatio >= 0.05)
                {
                    dpiFailures.Add($"1.5x DPI FallingNotesControl intermediate gray ratio {kbMetrics.IntermediateGrayRatio:P2} >= 5%.");
                }

                CollectWhiteKeyDividerUniformity(kb15, (band.Top + band.Bottom) / 2, 1.5, "1.5x FallingNotesControl", dpiFailures);
            }

            SongImportResult sampleImport = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
            Assert.True(sampleImport.IsSuccess && sampleImport.Song is not null, sampleImport.ErrorMessage);
            QuantizedScore sampleScore = SheetMusicQuantizer.Quantize(sampleImport.Song!);

            var sheet15Control = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
            sheet15Control.NotifyScoreChanged(sampleScore);
            double sheetW = Math.Max(800.0, sheetCanvas.Bounds.Width);
            double sheetH = Math.Max(160.0, sheetCanvas.Bounds.Height);
            using (SKBitmap sheet15 = DpiRenderProbe.RenderControlAtDpi(sheet15Control, sheetW, sheetH, 1.5))
            {
                Assert.Equal((int)Math.Ceiling(sheetW * 1.5), sheet15.Width);
                Assert.Equal((int)Math.Ceiling(sheetH * 1.5), sheet15.Height);
                CollectSheetMusicStaffAndNotationSharpness(sheet15, 1.5, $"1.5x SheetMusicControl ({sheetW:F1}x{sheetH:F1})", dpiFailures);
            }

            Assert.True(dpiFailures.Count == 0, string.Join(Environment.NewLine, dpiFailures));

            // Step 5: Resize to Windows Snap 50/50 (640x720) and traverse Practice -> Progress -> Settings
            Size snapSize = DpiRenderProbe.MeasureWindowLayoutAtProfile(window, 640, 720);
            Assert.True(
                snapSize.Width <= 641.0,
                $"Windows Snap 50/50 clamped width to {snapSize.Width:F1} instead of 640.");

            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                ["PlayPauseButton", "ModeComboBox", "ViewModeComboBox", "SheetMusicCanvas", "FallingNotesCanvas"],
                640,
                720);

            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "ProgressWorkspace",
                ["ProgressSongFilterComboBox", "ProgressRefreshButton", "AccuracyChart"],
                640,
                720);

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "SettingsWorkspace",
                ["ResetDefaultsButton", "SettingsInputDeviceComboBox", "SettingsOutputModeComboBox", "LatencyOffsetInput", "LaunchCalibrationButton", "SettingsThemeComboBox", "RightHandColorTextBox"],
                640,
                720);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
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

        MainWindow window = harness.CreateWindow(3840, 2160);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Assert.True(sheetCanvas.IsVisible);
            Assert.True(fallingCanvas.IsKeyboardOnly);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(300.0);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            using (SKBitmap bmp4k = DpiRenderProbe.RenderControlAtDpi(
                       sheetCanvas,
                       sheetCanvas.Bounds.Width,
                       sheetCanvas.Bounds.Height,
                       scale: 1.0))
            {
                double verticalRatio = ComputeNonBackgroundVerticalSpanRatio(bmp4k);
                Assert.True(
                    verticalRatio >= 0.25,
                    $"4K SheetMusic workflow vertical ink span {verticalRatio:P1} < 25.0%.");
            }

            using (SKBitmap kb2x = DpiRenderProbe.RenderControlAtDpi(
                       fallingCanvas,
                       fallingCanvas.Bounds.Width,
                       fallingCanvas.Bounds.Height,
                       scale: 2.0))
            {
                Assert.Equal((int)Math.Ceiling(fallingCanvas.Bounds.Width * 2.0), kb2x.Width);
                Assert.Equal((int)Math.Ceiling(fallingCanvas.Bounds.Height * 2.0), kb2x.Height);
                DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(
                    kb2x,
                    new SKRectI(2, (int)Math.Ceiling(fallingCanvas.Bounds.Height * 0.68 * 2.0), kb2x.Width - 2, kb2x.Height - 16));
                Assert.True(kbMetrics.HasNonUniformPixels);
                Assert.True(
                    kbMetrics.IntermediateGrayRatio < 0.05,
                    $"4K 2.0x keyboard intermediate gray ratio {kbMetrics.IntermediateGrayRatio:P2} >= 5%.");
            }

            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var chart = window.FindControl<UserControl>("ProgressWorkspace")!
                .FindControl<AccuracyChartControl>("AccuracyChart")!;
            using SKBitmap chart2x = DpiRenderProbe.RenderControlAtDpi(
                chart,
                chart.Bounds.Width,
                chart.Bounds.Height,
                scale: 2.0);
            Assert.Equal((int)Math.Ceiling(chart.Bounds.Width * 2.0), chart2x.Width);
            Assert.Equal((int)Math.Ceiling(chart.Bounds.Height * 2.0), chart2x.Height);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertRolandBadgeAndSubtitles(
        MainWindow window,
        E2EAppHarness harness,
        double width,
        double height)
    {
        Assert.Contains("Roland Digital Piano", harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

        var headerBar = window.FindControl<Border>("HeaderBar")!;
        var badge = window.FindControl<Border>("InputBadgeBorder")!;
        var badgeText = window.FindControl<TextBlock>("InputBadgeTextBlock")!;
        PathIcon? speaker = headerBar
            .GetVisualDescendants()
            .OfType<PathIcon>()
            .FirstOrDefault(p => string.Equals(ToolTip.GetTip(p)?.ToString(), "MIDI Playback Output", StringComparison.Ordinal));
        Assert.NotNull(speaker);

        Rect badgeRect = HeadlessUiProbe.GetControlRectInWindow(badge, window);
        Rect textRect = HeadlessUiProbe.GetControlRectInWindow(badgeText, window);
        Rect speakerRect = HeadlessUiProbe.GetControlRectInWindow(speaker!, window);

        HeadlessUiProbe.AssertTextNotClipped(badgeText);
        Assert.True(textRect.Right <= badgeRect.Right - 0.5, $"InputBadgeTextBlock ({textRect}) overflowed InputBadgeBorder ({badgeRect}).");
        Assert.True(badgeRect.Right <= speakerRect.Left + 0.5 && textRect.Right <= speakerRect.Left + 0.5, $"InputBadge collided with IconSpeaker ({speakerRect}) at {width}x{height}.");

        var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
        Rect libraryRect = HeadlessUiProbe.GetControlRectInWindow(libraryView, window);
        TextBlock? trackSummary = libraryView
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(tb => tb.IsVisible && tb.Text is not null && tb.Text.Contains("notes (", StringComparison.Ordinal));
        Assert.NotNull(trackSummary);
        Assert.True(
            trackSummary!.TextWrapping != TextWrapping.NoWrap || trackSummary.TextTrimming != TextTrimming.None,
            "LibraryView track MultiBinding lacks TextWrapping/TextTrimming.");
        HeadlessUiProbe.AssertTextNotClipped(trackSummary);
        Assert.True(HeadlessUiProbe.GetControlRectInWindow(trackSummary, window).Right <= libraryRect.Right + 0.5);
    }

    private static void AssertHelpOverlayArbitrationVisible(MainWindow window, double width, double height)
    {
        var overlayHost = window.FindControl<UserControl>("HelpOverlay")!;
        var overlay = Assert.IsType<ShortcutsHelpOverlay>(overlayHost.Content);
        var helpCard = overlay.FindControl<Border>("HelpOverlayCard")!;
        var gotIt = overlay.FindControl<Button>("GotItHelpOverlayButton")!;
        var scrollViewer = overlay.GetVisualDescendants().OfType<ScrollViewer>().First();
        TextBlock arbHeader = overlay
            .GetVisualDescendants()
            .OfType<TextBlock>()
            .First(tb => string.Equals(tb.Text, "PC Piano vs Shortcut Arbitration", StringComparison.Ordinal));
        Border arbCard = arbHeader.GetVisualAncestors().OfType<Border>().First(b => b != helpCard);

        Rect cardRect = HeadlessUiProbe.GetControlRectInWindow(helpCard, window);
        Rect gotItRect = HeadlessUiProbe.GetControlRectInWindow(gotIt, window);
        Rect scrollRect = HeadlessUiProbe.GetControlRectInWindow(scrollViewer, window);
        Rect arbRect = HeadlessUiProbe.GetControlRectInWindow(arbCard, window);

        Assert.True(cardRect.Bottom <= height + 0.5 && cardRect.Right <= width + 0.5);
        Assert.True(gotItRect.Bottom <= cardRect.Bottom + 0.5);
        Assert.True(
            arbRect.Bottom <= scrollRect.Bottom + 0.5 && scrollViewer.Extent.Height <= scrollViewer.Viewport.Height + 1.0,
            $"HelpOverlay arbitration section ({arbRect}) clipped inside ScrollViewer ({scrollRect}) at {width}x{height}.");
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
                        minY = y;
                    if (y > maxY)
                        maxY = y;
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
