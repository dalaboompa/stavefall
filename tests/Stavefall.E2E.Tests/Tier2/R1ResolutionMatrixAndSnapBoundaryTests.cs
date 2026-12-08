using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Platform;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class R1ResolutionMatrixAndSnapBoundaryTests
{
    public static IEnumerable<object[]> ResolutionProfileData()
        => DpiRenderProbe.ResolutionProfiles.Select(p => new object[] { p.Name, p.Width, p.Height, p.AspectTag });

    public static IEnumerable<object[]> SnapProfileData()
        => DpiRenderProbe.Snap5050Profiles.Select(p => new object[] { p.Name, p.Width, p.Height, p.SourceProfile });

    public static IEnumerable<object[]> DpiScaleData()
        => DpiRenderProbe.DpiScales.Select(s => new object[] { s });

    [Theory]
    [MemberData(nameof(ResolutionProfileData))]
    public void T2_R1_01_All20ResolutionProfiles_ShellHeaderAndAllWorkspacesRenderWithoutOverlapOrClipping(
        string profileName,
        int width,
        int height,
        string aspectTag)
    {
        string label = $"{profileName}/{aspectTag}";
        AssertShellAndWorkspaceXamlIntegrity(label);

        using var harness = new E2EAppHarness("t2_r1_01", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices("Roland Digital Piano");
        harness.DeviceManager.RefreshDevices();
        harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);

        Assert.Contains("Roland Digital Piano", harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

        // Library -> Practice (SplitView + SpeedTrainer ON) -> Progress -> Settings
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.StepAndPump(100.0);

        using E2ERendererHost renderers = harness.CreateRenderers();

        double navPaneWidth = width >= 1008 ? 216.0 : 48.0;
        double contentWidth = Math.Max(320.0, width - navPaneWidth - 28.0);
        double stageHeight = Math.Max(340.0, height - 260.0);
        double sheetHeight = stageHeight * 0.48;
        double fallingHeight = stageHeight * 0.52;

        Assert.True(
            sheetHeight >= 150.0,
            $"[{label}] SheetMusic pane height collapsed to {sheetHeight:F1} DIPs (< 150.0).");
        double keyboardHeight = Math.Clamp(fallingHeight * 0.22, 88.0, 140.0);
        double fallingZoneHeight = fallingHeight - keyboardHeight;
        Assert.True(
            fallingZoneHeight >= 100.0,
            $"[{label}] FallingNotes upper falling zone collapsed to {fallingZoneHeight:F1} DIPs (< 100.0).");

        using (SKBitmap timelineBmp = DpiRenderProbe.RenderAtDpi(renderers.TopTimeline.DrawFrame, contentWidth, 50.0, 1.0))
        using (SKBitmap sheetBmp = DpiRenderProbe.RenderAtDpi((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), contentWidth, sheetHeight, 1.0))
        using (SKBitmap fallingBmp = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, contentWidth, fallingHeight, 1.0))
        {
            Assert.Equal((int)Math.Ceiling(contentWidth), timelineBmp.Width);
            Assert.Equal((int)Math.Ceiling(contentWidth), sheetBmp.Width);
            Assert.Equal((int)Math.Ceiling(contentWidth), fallingBmp.Width);
            Assert.True(HasNonUniformSkPixels(timelineBmp), $"[{label}] TopTimeline rendered uniformly.");
            Assert.True(HasNonUniformSkPixels(sheetBmp), $"[{label}] SheetMusic rendered uniformly.");
            Assert.True(HasNonUniformSkPixels(fallingBmp), $"[{label}] FallingNotes rendered uniformly.");
        }

        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        renderers.SyncFromViewModel();
        using (SKBitmap chartBmp = DpiRenderProbe.RenderAtDpi(renderers.AccuracyChart.DrawFrame, contentWidth, 220.0, 1.0))
        {
            Assert.Equal((int)Math.Ceiling(contentWidth), chartBmp.Width);
            Assert.True(HasNonUniformSkPixels(chartBmp), $"[{label}] AccuracyChart rendered uniformly.");
        }

        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.True(harness.ViewModel.IsSettingsActive);
    }

    [Theory]
    [MemberData(nameof(SnapProfileData))]
    public void T2_R1_02_WindowsSnap5050Widths_DoNotClampTo1024AndRemainUsable(
        string snapName,
        int width,
        int height,
        string sourceProfile)
    {
        string label = $"{snapName}/{sourceProfile}";
        AssertShellAndWorkspaceXamlIntegrity(label);

        // Verify Win32WindowSubclass enforces a minimum width <= 640 DIPs so Windows Snap 50/50 widths never clamp to 1024.
        FieldInfo? minWidthField = typeof(Win32WindowSubclass).GetField("DefaultMinWidthDips", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(minWidthField);
        int minWidthDips = Assert.IsType<int>(minWidthField!.GetRawConstantValue());
        Assert.True(
            minWidthDips <= 640 && minWidthDips <= width,
            $"[{label}] Win32WindowSubclass.DefaultMinWidthDips ({minWidthDips}) prevents Windows Snap 50/50 width {width}.");

        using var harness = new E2EAppHarness("t2_r1_02", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices("Roland Digital Piano");
        harness.DeviceManager.RefreshDevices();
        harness.ImportSample("simple_two_hands.mid", selectInLibrary: true);

        Assert.Contains("Roland Digital Piano", harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

        // PracticeView SplitView at narrow Snap 50/50 width (compact 48 DIP NavigationView rail)
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.StepAndPump(100.0);

        using E2ERendererHost renderers = harness.CreateRenderers();

        double contentWidth = Math.Max(320.0, width - 48.0 - 28.0);
        double stageHeight = Math.Max(340.0, height - 260.0);
        double sheetHeight = stageHeight * 0.48;
        double fallingHeight = stageHeight * 0.52;

        using (SKBitmap timelineBmp = DpiRenderProbe.RenderAtDpi(renderers.TopTimeline.DrawFrame, contentWidth, 50.0, 1.0))
        using (SKBitmap sheetBmp = DpiRenderProbe.RenderAtDpi((c, w, h) => renderers.SheetMusic.DrawFrame(c, w, h), contentWidth, sheetHeight, 1.0))
        using (SKBitmap fallingBmp = DpiRenderProbe.RenderAtDpi(renderers.FallingNotes.DrawFrame, contentWidth, fallingHeight, 1.0))
        {
            Assert.Equal((int)Math.Ceiling(contentWidth), timelineBmp.Width);
            Assert.Equal((int)Math.Ceiling(contentWidth), sheetBmp.Width);
            Assert.Equal((int)Math.Ceiling(contentWidth), fallingBmp.Width);
            Assert.True(HasNonUniformSkPixels(timelineBmp), $"[{label}] TopTimeline rendered uniformly at narrow snap width.");
            Assert.True(HasNonUniformSkPixels(sheetBmp), $"[{label}] SheetMusic rendered uniformly at narrow snap width.");
            Assert.True(HasNonUniformSkPixels(fallingBmp), $"[{label}] FallingNotes rendered uniformly at narrow snap width.");
        }

        // ProgressView & SettingsView remain navigable and usable at narrow snap width
        harness.ViewModel.NavigateToProgressCommand.Execute(null);
        renderers.SyncFromViewModel();
        using (SKBitmap chartBmp = DpiRenderProbe.RenderAtDpi(renderers.AccuracyChart.DrawFrame, contentWidth, 220.0, 1.0))
        {
            Assert.True(HasNonUniformSkPixels(chartBmp), $"[{label}] AccuracyChart rendered uniformly at narrow snap width.");
        }

        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.True(harness.ViewModel.IsSettingsActive);
    }

    [Theory]
    [MemberData(nameof(DpiScaleData))]
    public void T2_R1_03_FractionalDpiBoundarySweep_AllSkiaControlsRenderExactBufferAndSharpEdges(double scale)
    {
        bool isBaseline = Math.Abs(scale - 1.0) < 0.001;
        var failures = new List<string>();

        (double W, double H)[] kbSizes = [(818.3, 92.7), (1072.3, 104.7)];
        foreach ((double w, double h) in kbSizes)
        {
            using var falling = new FallingNotesRenderer
            {
                IsDarkTheme = false,
                IsKeyboardOnly = true,
                ShowNoteNames = false
            };

            using SKBitmap bmp = DpiRenderProbe.RenderAtDpi(falling.DrawFrame, w, h, scale);
            Assert.Equal((int)Math.Ceiling(w * scale), bmp.Width);
            Assert.Equal((int)Math.Ceiling(h * scale), bmp.Height);

            int topPx = (int)Math.Ceiling(h * 0.68 * scale);
            int botPx = (int)Math.Floor((h - 4.0) * scale);
            var band = new SKRectI(2, topPx, bmp.Width - 2, Math.Max(topPx + 2, botPx));
            DpiSharpnessMetrics metrics = DpiRenderProbe.AnalyzeSharpness(bmp, band);
            Assert.True(metrics.HasNonUniformPixels, $"FallingNotesRenderer uniform at {w}x{h} @ {scale}x.");
            if (metrics.IntermediateGrayRatio >= 0.05)
            {
                failures.Add($"FallingNotesRenderer (kbOnly, {w}x{h}) intermediate gray ratio {metrics.IntermediateGrayRatio:P2} >= 5% at {scale:F2}x.");
            }

            CollectWhiteKeyDividerUniformity(bmp, (band.Top + band.Bottom) / 2, scale, isBaseline, $"FallingNotesRenderer (kbOnly, {w}x{h})", failures);
        }

        (double W, double H)[] fullFallingSizes = [(818.3, 198.7), (1072.3, 218.7)];
        foreach ((double w, double h) in fullFallingSizes)
        {
            using var fallingFull = new FallingNotesRenderer
            {
                IsDarkTheme = false,
                IsKeyboardOnly = false,
                ShowNoteNames = false
            };

            double fullKbH = Math.Clamp(h * 0.22, 88.0, 140.0);
            double hitLineY = Math.Max(40.0, h - fullKbH);
            using SKBitmap bmp = DpiRenderProbe.RenderAtDpi(fallingFull.DrawFrame, w, h, scale);
            Assert.Equal((int)Math.Ceiling(w * scale), bmp.Width);
            Assert.Equal((int)Math.Ceiling(h * scale), bmp.Height);

            int topPx = (int)Math.Ceiling((hitLineY + fullKbH * 0.68) * scale);
            int botPx = (int)Math.Floor((h - 4.0) * scale);
            var band = new SKRectI(2, topPx, bmp.Width - 2, Math.Max(topPx + 2, botPx));
            DpiSharpnessMetrics metrics = DpiRenderProbe.AnalyzeSharpness(bmp, band);
            Assert.True(metrics.HasNonUniformPixels, $"FallingNotesRenderer (full) uniform at {w}x{h} @ {scale}x.");
            if (metrics.IntermediateGrayRatio >= 0.05)
            {
                failures.Add($"FallingNotesRenderer (full, {w}x{h}) intermediate gray ratio {metrics.IntermediateGrayRatio:P2} >= 5% at {scale:F2}x.");
            }

            CollectWhiteKeyDividerUniformity(bmp, (band.Top + band.Bottom) / 2, scale, isBaseline, $"FallingNotesRenderer (full, {w}x{h})", failures);
        }

        SongImportResult imported = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(imported.IsSuccess && imported.Song is not null, imported.ErrorMessage);
        QuantizedScore score = SheetMusicQuantizer.Quantize(imported.Song!);

        (double W, double H)[] sheetSizes = [(818.3, 154.7), (1072.3, 178.7)];
        foreach ((double w, double h) in sheetSizes)
        {
            using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
            sheet.NotifyScoreChanged(score);
            using SKBitmap bmp = DpiRenderProbe.RenderAtDpi((c, lw, lh) => sheet.DrawFrame(c, lw, lh), w, h, scale);
            Assert.Equal((int)Math.Ceiling(w * scale), bmp.Width);
            Assert.Equal((int)Math.Ceiling(h * scale), bmp.Height);
            CollectSheetMusicDpiSharpness(bmp, scale, isBaseline, $"SheetMusicRenderer ({w}x{h})", failures);
        }

        using var harness = new E2EAppHarness("t2_r1_dpi");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.Engine.SeekToMs(600.0);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = false };
        timeline.SetEngine(harness.Engine);

        foreach ((double w, double h) in new[] { (612.3, 38.0), (712.3, 38.0) })
        {
            using SKBitmap baseBmp = DpiRenderProbe.RenderAtDpi(timeline.DrawFrame, w, h, 1.0);
            using SKBitmap? scaledBmp = isBaseline ? null : DpiRenderProbe.RenderAtDpi(timeline.DrawFrame, w, h, scale);
            SKBitmap bmp = scaledBmp ?? baseBmp;

            Assert.Equal((int)Math.Ceiling(w * scale), bmp.Width);
            Assert.Equal((int)Math.Ceiling(h * scale), bmp.Height);
            Assert.True(HasNonUniformSkPixels(bmp), $"TopTimelineRenderer uniform at {w}x{h} @ {scale}x.");
            CollectTimelineTickSharpness(baseBmp, bmp, scale, isBaseline, $"TopTimelineRenderer ({w}x{h})", failures);
        }

        var runs = new List<PracticeRunResult>
        {
            new("m1", "s1", "Test", DateTime.UtcNow.AddMinutes(-5), PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 10.0, 10, 1, 2, 7, 0, 1, 10, new Dictionary<int, int>()),
            new("m1", "s1", "Test", DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 10.0, 10, 1, 2, 7, 0, 1, 10, new Dictionary<int, int>())
        };
        using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
        chart.SetRuns(runs, bestScore: 10.0);

        foreach ((double w, double h) in new[] { (520.3, 180.7), (620.3, 220.7) })
        {
            using SKBitmap bmp = DpiRenderProbe.RenderAtDpi(chart.DrawFrame, w, h, scale);
            Assert.Equal((int)Math.Ceiling(w * scale), bmp.Width);
            Assert.Equal((int)Math.Ceiling(h * scale), bmp.Height);
            Assert.True(HasNonUniformSkPixels(bmp), $"AccuracyChartRenderer uniform at {w}x{h} @ {scale}x.");
            CollectAccuracyChartGridlines(bmp, w, h, scale, isBaseline, $"AccuracyChartRenderer ({w}x{h})", failures);
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertShellAndWorkspaceXamlIntegrity(string label)
    {
        XDocument mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XElement? navView = HeadlessUiProbe.FindXamlElementByName(mainXaml, "RootNavView");
        Assert.NotNull(navView);
        Assert.Equal("Left", navView!.Attribute("PaneDisplayMode")?.Value);

        string[] mainControls =
        [
            "NavLibraryButton",
            "NavPracticeButton",
            "NavProgressButton",
            "NavSettingsButton",
            "NavHelpButton",
            "HeaderInputDeviceComboBox",
            "HeaderOutputModeComboBox",
            "PcPianoToggleButton"
        ];
        foreach (string id in mainControls)
        {
            Assert.True(
                FindByNameOrAutomationId(mainXaml, id) is not null,
                $"[{label}] MainWindow.xaml missing shell/header element '{id}'.");
        }

        XElement? badgeText = mainXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "TextBlock"
                && string.Equals(e.Attribute("Text")?.Value, "{Binding InputBadgeText}", StringComparison.Ordinal));
        Assert.NotNull(badgeText);
        Assert.Equal("CharacterEllipsis", badgeText!.Attribute("TextTrimming")?.Value);
        Assert.NotNull(badgeText.Attribute("MaxWidth"));

        XDocument libraryXaml = HeadlessUiProbe.LoadAppXaml("Views/LibraryView.xaml");
        Assert.NotNull(FindByNameOrAutomationId(libraryXaml, "ImportMidiButton"));
        Assert.NotNull(FindByNameOrAutomationId(libraryXaml, "PracticeSelectedSongButton"));

        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml("Views/PracticeView.xaml");
        string[] practiceControls =
        [
            "PlayPauseButton",
            "ModeComboBox",
            "SpeedTrainerCheckBox",
            "ViewModeComboBox",
            "SheetMusicCanvas",
            "FallingNotesCanvas"
        ];
        foreach (string id in practiceControls)
        {
            Assert.True(
                FindByNameOrAutomationId(practiceXaml, id) is not null,
                $"[{label}] PracticeView.xaml missing element '{id}'.");
        }

        XDocument progressXaml = HeadlessUiProbe.LoadAppXaml("Views/ProgressView.xaml");
        string[] progressControls = ["ProgressSongFilterComboBox", "ProgressRefreshButton", "ProgressAccuracyChart"];
        foreach (string id in progressControls)
        {
            Assert.True(
                FindByNameOrAutomationId(progressXaml, id) is not null,
                $"[{label}] ProgressView.xaml missing element '{id}'.");
        }

        XDocument settingsXaml = HeadlessUiProbe.LoadAppXaml("Views/SettingsView.xaml");
        string[] settingsControls =
        [
            "ResetDefaultsButton",
            "SettingsInputDeviceComboBox",
            "SettingsOutputModeComboBox",
            "LatencyOffsetNumberBox",
            "LaunchCalibrationButton",
            "SettingsThemeComboBox",
            "RightHandHexTextBox"
        ];
        foreach (string id in settingsControls)
        {
            Assert.True(
                FindByNameOrAutomationId(settingsXaml, id) is not null,
                $"[{label}] SettingsView.xaml missing element '{id}'.");
        }
    }

    private static XElement? FindByNameOrAutomationId(XDocument doc, string identifier)
    {
        return doc.Descendants().FirstOrDefault(e =>
            e.Attributes().Any(a =>
                (a.Name.LocalName == "Name" || a.Name.LocalName == "AutomationProperties.AutomationId")
                && string.Equals(a.Value, identifier, StringComparison.Ordinal)));
    }

    private static bool HasNonUniformSkPixels(SKBitmap bmp)
    {
        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;
        uint first = MemoryMarshal.Cast<byte, uint>(bytes.Slice(0, 4))[0];
        for (int y = 0; y < bmp.Height; y++)
        {
            ReadOnlySpan<uint> row = MemoryMarshal.Cast<byte, uint>(bytes.Slice(y * rowBytes, bmp.Width * 4));
            for (int x = 0; x < bmp.Width; x++)
            {
                if (row[x] != first)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void CollectWhiteKeyDividerUniformity(
        SKBitmap bmp,
        int scanRowY,
        double scale,
        bool isBaseline,
        string contextLabel,
        List<string> failures)
    {
        int y = Math.Clamp(scanRowY, 0, bmp.Height - 1);
        int marginPx = Math.Max(5, (int)Math.Ceiling(4.0 * scale));
        int xStart = marginPx;
        int xEnd = bmp.Width - marginPx;
        if (xEnd <= xStart + 20)
        {
            failures.Add($"{contextLabel} scan row width too narrow at {scale:F2}x.");
            return;
        }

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
            return;
        }

        if (isBaseline && distinctWidths[0] != 1)
        {
            failures.Add($"{contextLabel} 1.0x baseline divider width was {distinctWidths[0]}px instead of 1px.");
        }
        else if (!isBaseline)
        {
            int maxExpected = Math.Max(1, (int)Math.Ceiling(scale));
            if (distinctWidths[0] < 1 || distinctWidths[0] > maxExpected)
            {
                failures.Add($"{contextLabel} divider width {distinctWidths[0]}px out of expected [1..{maxExpected}] at {scale:F2}x.");
            }
        }
    }

    private static void CollectSheetMusicDpiSharpness(
        SKBitmap bmp,
        double scale,
        bool isBaseline,
        string contextLabel,
        List<string> failures)
    {
        int xStart = (int)Math.Ceiling(bmp.Width * 0.25);
        int xEnd = bmp.Width - Math.Max(16, (int)Math.Ceiling(12.0 * scale));
        var staffAndNotationRegion = new SKRectI(xStart, 2, xEnd, bmp.Height - 2);
        DpiSharpnessMetrics metrics = DpiRenderProbe.AnalyzeSharpness(bmp, staffAndNotationRegion);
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

                if (lum < 120 || r - b > 30 || b - r > 50 || g - r > 50)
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
        int[] distinctWidths = pureStaffWidths.Distinct().OrderBy(w => w).ToArray();
        if (distinctWidths.Length != 1)
        {
            failures.Add($"{contextLabel} grand-staff line pixel thicknesses were non-uniform at {scale:F2}x: [{histogram}].");
            return;
        }

        if (isBaseline && distinctWidths[0] != 1)
        {
            failures.Add($"{contextLabel} 1.0x baseline staff line thickness was {distinctWidths[0]}px instead of 1px.");
        }
        else if (!isBaseline)
        {
            int maxExpected = Math.Max(1, (int)Math.Ceiling(scale));
            if (distinctWidths[0] < 1 || distinctWidths[0] > maxExpected)
            {
                failures.Add($"{contextLabel} staff line thickness {distinctWidths[0]}px out of expected [1..{maxExpected}] at {scale:F2}x.");
            }
        }
    }

    private static void CollectTimelineTickSharpness(
        SKBitmap baselineBmp,
        SKBitmap curBmp,
        double scale,
        bool isBaseline,
        string contextLabel,
        List<string> failures)
    {
        (int baseNonBg, int baseMidPx, List<int> baseTickWidths) = MeasureTimelineTickRow(baselineBmp, 1.0);
        (int curNonBg, int curMidPx, List<int> curTickWidths) = MeasureTimelineTickRow(curBmp, scale);

        if (curNonBg <= 0 || curTickWidths.Count < 3)
        {
            failures.Add($"{contextLabel} lacked interior bar ticks at {scale:F2}x (nonBg={curNonBg}, ticks={curTickWidths.Count}).");
            return;
        }

        double baseMidRatio = (double)baseMidPx / Math.Max(1, baseNonBg);
        double curMidRatio = (double)curMidPx / Math.Max(1, curNonBg);

        if (curMidRatio > baseMidRatio + 0.05)
        {
            failures.Add($"{contextLabel} bar-tick intermediate-luminance smear ratio {curMidRatio:P1} ({curMidPx}/{curNonBg}) degraded vs 1.0x baseline {baseMidRatio:P1} ({baseMidPx}/{baseNonBg}) at {scale:F2}x.");
        }

        string histogram = string.Join(
            ", ",
            curTickWidths.GroupBy(w => w).OrderBy(g => g.Key).Select(g => $"{g.Key}px:{g.Count()}"));
        int[] distinctWidths = curTickWidths.Distinct().OrderBy(w => w).ToArray();
        if (distinctWidths.Length != 1)
        {
            failures.Add($"{contextLabel} interior bar-tick pixel widths were non-uniform at {scale:F2}x: [{histogram}].");
            return;
        }

        if (isBaseline && baseTickWidths.Distinct().Single() != 1)
        {
            failures.Add($"{contextLabel} 1.0x baseline bar-tick width was {baseTickWidths[0]}px instead of 1px.");
        }
    }

    private static (int NonBgPx, int MidTickPx, List<int> TickWidths) MeasureTimelineTickRow(SKBitmap bmp, double scale)
    {
        int y = Math.Clamp((int)Math.Round(2.5 * scale), 2, bmp.Height - 2);
        int marginPx = Math.Max(4, (int)Math.Ceiling(4.0 * scale));
        int xStart = marginPx;
        int xEnd = bmp.Width - marginPx;

        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> row = pixmap.GetPixelSpan().Slice(y * pixmap.RowBytes, bmp.Width * 4);

        int cursorMinX = int.MaxValue;
        int cursorMaxX = int.MinValue;
        for (int x = xStart; x < xEnd; x++)
        {
            int o = x * 4;
            int b = row[o];
            int r = row[o + 2];
            if (r - b > 30)
            {
                if (x < cursorMinX)
                {
                    cursorMinX = x;
                }
                if (x > cursorMaxX)
                {
                    cursorMaxX = x;
                }
            }
        }

        int cursorPad = Math.Max(2, (int)Math.Ceiling(3.0 * scale));
        int nonBg = 0;
        int midPx = 0;
        var tickWidths = new List<int>(16);
        int currentRun = 0;

        for (int x = xStart; x < xEnd; x++)
        {
            if (cursorMinX <= cursorMaxX && x >= cursorMinX - cursorPad && x <= cursorMaxX + cursorPad)
            {
                if (currentRun > 0)
                {
                    tickWidths.Add(currentRun);
                    currentRun = 0;
                }

                continue;
            }

            int o = x * 4;
            int lum = (row[o] + row[o + 1] + row[o + 2]) / 3;
            if (lum <= 244)
            {
                nonBg++;
                if (lum >= 206)
                {
                    midPx++;
                }

                currentRun++;
            }
            else if (currentRun > 0)
            {
                tickWidths.Add(currentRun);
                currentRun = 0;
            }
        }

        if (currentRun > 0)
        {
            tickWidths.Add(currentRun);
        }

        return (nonBg, midPx, tickWidths);
    }

    private static void CollectAccuracyChartGridlines(
        SKBitmap bmp,
        double width,
        double height,
        double scale,
        bool isBaseline,
        string contextLabel,
        List<string> failures)
    {
        int colX = Math.Clamp((int)Math.Round(100.0 * scale), 1, bmp.Width - 2);
        double plotHeight = Math.Max(10.0, height - 26.0 - 20.0);
        int yStart = Math.Clamp((int)Math.Floor(16.0 * scale), 1, bmp.Height - 2);
        int yEnd = Math.Clamp((int)Math.Floor((height - 26.0 - 0.18 * plotHeight) * scale), yStart + 4, bmp.Height - 1);

        using SKPixmap pixmap = bmp.PeekPixels();
        ReadOnlySpan<byte> bytes = pixmap.GetPixelSpan();
        int rowBytes = pixmap.RowBytes;

        var gridThicknesses = new List<int>(4);
        int currentRun = 0;
        for (int y = yStart; y < yEnd; y++)
        {
            int o = y * rowBytes + colX * 4;
            int lum = (bytes[o] + bytes[o + 1] + bytes[o + 2]) / 3;
            if (lum < 245)
            {
                currentRun++;
            }
            else if (currentRun > 0)
            {
                gridThicknesses.Add(currentRun);
                currentRun = 0;
            }
        }

        if (currentRun > 0)
        {
            gridThicknesses.Add(currentRun);
        }

        if (gridThicknesses.Count != 4)
        {
            failures.Add($"{contextLabel} expected 4 gridlines (100/75/50/25%) at {scale:F2}x, found {gridThicknesses.Count}.");
            return;
        }

        string histogram = string.Join(
            ", ",
            gridThicknesses.GroupBy(w => w).OrderBy(g => g.Key).Select(g => $"{g.Key}px:{g.Count()}"));
        int[] distinctThicknesses = gridThicknesses.Distinct().OrderBy(w => w).ToArray();
        if (distinctThicknesses.Length != 1)
        {
            failures.Add($"{contextLabel} horizontal gridlines (100/75/50/25%) had non-uniform pixel thicknesses at {scale:F2}x (width={width}): [{histogram}].");
            return;
        }

        if (isBaseline && distinctThicknesses[0] != 1)
        {
            failures.Add($"{contextLabel} 1.0x baseline gridline thickness was {distinctThicknesses[0]}px instead of 1px.");
        }
        else if (!isBaseline)
        {
            int maxExpected = Math.Max(1, (int)Math.Ceiling(scale));
            if (distinctThicknesses[0] < 1 || distinctThicknesses[0] > maxExpected)
            {
                failures.Add($"{contextLabel} gridline thickness {distinctThicknesses[0]}px out of expected [1..{maxExpected}] at {scale:F2}x.");
            }
        }
    }
}
