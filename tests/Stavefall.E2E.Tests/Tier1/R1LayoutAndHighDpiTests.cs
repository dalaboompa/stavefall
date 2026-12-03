using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class R1LayoutAndHighDpiTests
{
    [AvaloniaTheory]
    [InlineData(1280, 720, "Roland Digital Piano")]
    [InlineData(1024, 640, "Roland Digital Piano")]
    [InlineData(1280, 720, "Roland FP-10 Digital Piano USB-MIDI Port 1")]
    [InlineData(1024, 640, "Roland FP-10 Digital Piano USB-MIDI Port 1")]
    public void T1_R1_01_HeaderInputBadge_RolandDeviceName_FitsInsideBadgeAndDoesNotCollideWithSpeaker(
        double width,
        double height,
        string deviceName)
    {
        using var harness = new E2EAppHarness("t1_r1_01", withStandardDevices: false, includeGsSynth: true);
        harness.MockInput.SetDevices(deviceName);
        harness.DeviceManager.RefreshDevices();

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Contains(deviceName, harness.ViewModel.InputBadgeText, StringComparison.Ordinal);

            var headerBar = window.FindControl<Border>("HeaderBar");
            var inputBadgeBorder = window.FindControl<Border>("InputBadgeBorder");
            var inputBadgeTextBlock = window.FindControl<TextBlock>("InputBadgeTextBlock");
            var outputModeComboBox = window.FindControl<ComboBox>("OutputModeComboBox");

            Assert.NotNull(headerBar);
            Assert.NotNull(inputBadgeBorder);
            Assert.NotNull(inputBadgeTextBlock);
            Assert.NotNull(outputModeComboBox);

            PathIcon? speakerIcon = headerBar!
                .GetVisualDescendants()
                .OfType<PathIcon>()
                .FirstOrDefault(p => string.Equals(
                    ToolTip.GetTip(p)?.ToString(),
                    "MIDI Playback Output",
                    StringComparison.Ordinal));
            Assert.NotNull(speakerIcon);

            Rect badgeRect = HeadlessUiProbe.GetControlRectInWindow(inputBadgeBorder!, window);
            Rect textRect = HeadlessUiProbe.GetControlRectInWindow(inputBadgeTextBlock!, window);
            Rect speakerRect = HeadlessUiProbe.GetControlRectInWindow(speakerIcon!, window);
            Rect outputComboRect = HeadlessUiProbe.GetControlRectInWindow(outputModeComboBox!, window);

            Assert.NotEqual(TextTrimming.None, inputBadgeTextBlock!.TextTrimming);
            HeadlessUiProbe.AssertTextNotClipped(inputBadgeTextBlock);

            Assert.True(
                textRect.Left >= badgeRect.Left - 0.5 && textRect.Right <= badgeRect.Right - 0.5,
                $"InputBadgeTextBlock ({textRect}) overflowed InputBadgeBorder ({badgeRect}) for '{deviceName}' at {width}x{height}.");

            Rect badgeSpeakerOverlap = badgeRect.Intersect(speakerRect);
            Assert.False(
                badgeSpeakerOverlap.Width > 0.5 && badgeSpeakerOverlap.Height > 0.5,
                $"InputBadgeBorder ({badgeRect}) overlapped IconSpeaker ({speakerRect}) at {width}x{height}.");

            Rect textSpeakerOverlap = textRect.Intersect(speakerRect);
            Assert.False(
                textSpeakerOverlap.Width > 0.5 && textSpeakerOverlap.Height > 0.5,
                $"InputBadgeTextBlock ({textRect}) collided with IconSpeaker ({speakerRect}) at {width}x{height}.");

            Rect textOutputOverlap = textRect.Intersect(outputComboRect);
            Assert.False(
                textOutputOverlap.Width > 0.5 && textOutputOverlap.Height > 0.5,
                $"InputBadgeTextBlock ({textRect}) collided with OutputModeComboBox ({outputComboRect}) at {width}x{height}.");

            bool sameRow = speakerRect.Top < badgeRect.Bottom - 0.5 && badgeRect.Top < speakerRect.Bottom - 0.5;
            if (sameRow)
            {
                Assert.True(
                    badgeRect.Right <= speakerRect.Left + 0.5,
                    $"InputBadgeBorder right ({badgeRect.Right:F1}) crossed IconSpeaker left ({speakerRect.Left:F1}) at {width}x{height}.");
                Assert.True(
                    textRect.Right <= speakerRect.Left + 0.5,
                    $"InputBadgeTextBlock right ({textRect.Right:F1}) crossed IconSpeaker left ({speakerRect.Left:F1}) at {width}x{height}.");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R1_02a_SplitView_1080pPositiveControl_PreservesSheetAndFallingZone()
    {
        AssertSplitViewC6Geometry(1920, 1080, includeAliciaIfPresent: true);
    }

    [AvaloniaTheory]
    [InlineData(1024, 640)]
    [InlineData(1280, 640)]
    public void T1_R1_02b_SplitView_CompactLaptopHeights_PreservesSheetAndFallingZone(double width, double height)
    {
        AssertSplitViewC6Geometry(width, height, includeAliciaIfPresent: true);
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void T1_R1_03_ShortcutsHelpOverlay_FitsViewportAndShowsArbitrationWithoutClipping(double width, double height)
    {
        using var harness = new E2EAppHarness("t1_r1_03");
        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            harness.ViewModel.SelectedTheme = "Light";
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.IsHelpOverlayOpen);

            var helpOverlayHost = window.FindControl<UserControl>("HelpOverlay");
            Assert.NotNull(helpOverlayHost);
            var helpOverlay = helpOverlayHost!.Content as ShortcutsHelpOverlay;
            Assert.NotNull(helpOverlay);
            var helpCard = helpOverlay!.FindControl<Border>("HelpOverlayCard");
            var gotItButton = helpOverlay.FindControl<Button>("GotItHelpOverlayButton");
            var closeButton = helpOverlay.FindControl<Button>("CloseHelpOverlayButton");
            var scrollViewer = helpOverlay.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            TextBlock? arbitrationHeader = helpOverlay
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => string.Equals(tb.Text, "PC Piano vs Shortcut Arbitration", StringComparison.Ordinal));

            Assert.NotNull(helpCard);
            Assert.NotNull(gotItButton);
            Assert.NotNull(closeButton);
            Assert.NotNull(scrollViewer);
            Assert.NotNull(arbitrationHeader);

            Border? arbitrationCard = arbitrationHeader!
                .GetVisualAncestors()
                .OfType<Border>()
                .FirstOrDefault(b => b != helpCard);
            Assert.NotNull(arbitrationCard);

            TextBlock? arbitrationBody = arbitrationCard!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => tb != arbitrationHeader);
            Assert.NotNull(arbitrationBody);

            Rect cardRect = HeadlessUiProbe.GetControlRectInWindow(helpCard!, window);
            Rect gotItRect = HeadlessUiProbe.GetControlRectInWindow(gotItButton!, window);
            Rect closeRect = HeadlessUiProbe.GetControlRectInWindow(closeButton!, window);
            Rect scrollRect = HeadlessUiProbe.GetControlRectInWindow(scrollViewer!, window);
            Rect arbitrationRect = HeadlessUiProbe.GetControlRectInWindow(arbitrationCard!, window);

            Assert.True(
                cardRect.Left >= -0.5 && cardRect.Top >= -0.5 &&
                cardRect.Right <= width + 0.5 && cardRect.Bottom <= height + 0.5,
                $"HelpOverlayCard ({cardRect}) clipped outside {width}x{height}.");

            Assert.True(
                gotItRect.Left >= cardRect.Left - 0.5 && gotItRect.Right <= cardRect.Right + 0.5 &&
                gotItRect.Top >= cardRect.Top - 0.5 && gotItRect.Bottom <= cardRect.Bottom + 0.5 &&
                gotItRect.Bottom <= height + 0.5,
                $"GotItHelpOverlayButton ({gotItRect}) clipped outside HelpOverlayCard ({cardRect}) at {width}x{height}.");

            Assert.True(
                closeRect.Left >= cardRect.Left - 0.5 && closeRect.Right <= cardRect.Right + 0.5 &&
                closeRect.Top >= cardRect.Top - 0.5 && closeRect.Bottom <= cardRect.Bottom + 0.5,
                $"CloseHelpOverlayButton ({closeRect}) clipped outside HelpOverlayCard ({cardRect}) at {width}x{height}.");

            HeadlessUiProbe.AssertTextNotClipped(arbitrationHeader);
            HeadlessUiProbe.AssertTextNotClipped(arbitrationBody!);
            Assert.True(
                arbitrationRect.Right <= cardRect.Right + 0.5,
                $"Arbitration InfoBar ({arbitrationRect}) overflowed HelpOverlayCard horizontally ({cardRect}) at {width}x{height}.");

            if (height >= 720.0)
            {
                Assert.True(
                    arbitrationRect.Bottom <= scrollRect.Bottom + 0.5 &&
                    scrollViewer!.Extent.Height <= scrollViewer.Viewport.Height + 1.0,
                    $"At {width}x{height}, 'PC Piano vs Shortcut Arbitration' ({arbitrationRect}) clipped below ScrollViewer viewport ({scrollRect}, extentH={scrollViewer!.Extent.Height:F1}, viewportH={scrollViewer.Viewport.Height:F1}).");
            }
            else
            {
                bool fitsDirectly = arbitrationRect.Bottom <= scrollRect.Bottom + 0.5 &&
                                    scrollViewer!.Extent.Height <= scrollViewer.Viewport.Height + 1.0;
                if (!fitsDirectly)
                {
                    Assert.NotEqual(ScrollBarVisibility.Disabled, scrollViewer!.VerticalScrollBarVisibility);
                    Assert.True(scrollViewer.ScrollBarMaximum.Y > 0.0, $"ScrollViewer cannot scroll to reveal arbitration section at {width}x{height}.");

                    scrollViewer.Offset = new Vector(0.0, scrollViewer.ScrollBarMaximum.Y);
                    Dispatcher.UIThread.RunJobs();
                    helpOverlay.UpdateLayout();

                    Rect scrolledArbRect = HeadlessUiProbe.GetControlRectInWindow(arbitrationCard!, window);
                    Assert.True(
                        scrolledArbRect.Bottom <= scrollRect.Bottom + 0.5,
                        $"Even after scrolling to bottom, arbitration InfoBar ({scrolledArbRect}) did not fit inside ScrollViewer ({scrollRect}) at {width}x{height}.");
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R1_04a_Dpi1xBaseline_SharpnessPositiveControl()
    {
        AssertDpiControlSharpness(scale: 1.0, isBaseline: true);
    }

    [AvaloniaTheory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    [InlineData(2.5)]
    public void T1_R1_04b_FractionalAndHighDpi_SkiaImageCachesRemainSharp(double scale)
    {
        AssertDpiControlSharpness(scale, isBaseline: false);
    }

    [AvaloniaTheory]
    [InlineData(1024, 640)]
    [InlineData(1280, 720)]
    public void T1_R1_05_SubtitlesAndLibraryTrackMultiBinding_WrapOrTrimWithoutOverflow(double width, double height)
    {
        using var harness = new E2EAppHarness("t1_r1_05");
        byte[] multiTrackMidi = MidiFixtureBuilder.BuildDenseRepertoireMidi(bars: 6, notesPerBar: 8, tracks: 2);
        harness.ImportFixture("multi_track_subtitle_check.mid", multiTrackMidi, selectInLibrary: true);

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 1. LibraryView subtitle + MultiBinding track items
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace");
            Assert.NotNull(libraryView);
            Rect libraryRect = HeadlessUiProbe.GetControlRectInWindow(libraryView!, window);

            TextBlock? librarySubtitle = libraryView!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Text is not null && tb.Text.StartsWith("Import Type 0 or Type 1 MIDI files", StringComparison.Ordinal));
            Assert.NotNull(librarySubtitle);
            AssertWrappedOrTrimmedAndBounded(librarySubtitle!, libraryRect, width, window, "LibraryView subtitle");

            List<TextBlock> trackSummaryBlocks = libraryView
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(tb => tb.IsVisible && tb.Text is not null && tb.Text.Contains("notes (", StringComparison.Ordinal))
                .ToList();
            Assert.NotEmpty(trackSummaryBlocks);
            foreach (TextBlock trackTb in trackSummaryBlocks)
            {
                AssertWrappedOrTrimmedAndBounded(trackTb, libraryRect, width, window, "LibraryView track MultiBinding");
            }

            // 2. SettingsView subtitle + grading window caption
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace");
            Assert.NotNull(settingsView);
            Rect settingsRect = HeadlessUiProbe.GetControlRectInWindow(settingsView!, window);

            TextBlock? settingsSubtitle = settingsView!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Text is not null && tb.Text.StartsWith("Configure MIDI devices, latency calibration", StringComparison.Ordinal));
            Assert.NotNull(settingsSubtitle);
            AssertWrappedOrTrimmedAndBounded(settingsSubtitle!, settingsRect, width, window, "SettingsView subtitle");

            TextBlock? windowsCaption = settingsView
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Text is not null && tb.Text.StartsWith("Windows stay ordered automatically", StringComparison.Ordinal));
            Assert.NotNull(windowsCaption);
            AssertWrappedOrTrimmedAndBounded(windowsCaption!, settingsRect, width, window, "SettingsView grading caption");

            // 3. ProgressView subtitle
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace");
            Assert.NotNull(progressView);
            Rect progressRect = HeadlessUiProbe.GetControlRectInWindow(progressView!, window);

            TextBlock? progressSubtitle = progressView!
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .FirstOrDefault(tb => tb.Text is not null && tb.Text.StartsWith("Review accuracy trends, personal bests", StringComparison.Ordinal));
            Assert.NotNull(progressSubtitle);
            AssertWrappedOrTrimmedAndBounded(progressSubtitle!, progressRect, width, window, "ProgressView subtitle");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_R1_06a_KeyboardAndFallingNoteLabels_1080pPositiveControl()
    {
        AssertKeyboardAndFallingLabels(width: 1920, height: 1080, viewMode: PracticeViewMode.SplitView);
    }

    [AvaloniaFact]
    public void T1_R1_06b_KeyboardAndFallingNoteLabels_1024x640_NonCKeysAndBlocksLegible()
    {
        AssertKeyboardAndFallingLabels(width: 1024, height: 640, viewMode: PracticeViewMode.FallingNotes);
    }

    [AvaloniaFact]
    public void T1_R1_07_SheetMusic4kVerticalScaling_UtilizesViewportProportionally()
    {
        // Positive control at 1080p
        double ratio1080 = MeasureSheetMusicVerticalInkRatio(1920, 1080);
        Assert.True(ratio1080 >= 0.15, $"1080p SheetMusic positive control ink span ratio was unexpectedly small: {ratio1080:P1}.");

        // 4K (3840x2160) vertical scaling requirement (P3-2)
        double ratio4k = MeasureSheetMusicVerticalInkRatio(3840, 2160);
        Assert.True(
            ratio4k >= 0.25,
            $"4K (3840x2160) SheetMusicControl vertical ink span ratio was {ratio4k:P1} (< 25.0%), indicating staff scaling saturated prematurely.");
    }

    private static void AssertSplitViewC6Geometry(double width, double height, bool includeAliciaIfPresent)
    {
        byte[] denseC6Midi = BuildDenseC6RepertoireMidi();
        AssertSplitViewC6ForMidi(width, height, "dense_c6_split.mid", denseC6Midi, isExternalPath: false);

        if (includeAliciaIfPresent)
        {
            string aliciaPath = E2ERepoPaths.GetLocalVerificationFilePath(E2ERepoPaths.AliciaFileName);
            if (File.Exists(aliciaPath))
            {
                AssertSplitViewC6ForMidi(width, height, aliciaPath, midiBytes: null, isExternalPath: true);
            }
        }
    }

    private static void AssertSplitViewC6ForMidi(
        double width,
        double height,
        string sourcePathOrName,
        byte[]? midiBytes,
        bool isExternalPath)
    {
        using var harness = new E2EAppHarness("t1_r1_02");
        if (isExternalPath)
        {
            int imported = harness.ViewModel.Library.ImportFiles([sourcePathOrName]);
            Assert.Equal(1, imported);
            harness.ViewModel.Library.SelectedSong = harness.ViewModel.Library.Songs[^1];
        }
        else
        {
            harness.ImportFixture(sourcePathOrName, midiBytes!, selectInLibrary: true);
        }

        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var sheetCanvas = practiceView!.FindControl<SheetMusicControl>("SheetMusicCanvas");
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas");
            Assert.NotNull(sheetCanvas);
            Assert.NotNull(fallingCanvas);

            Assert.True(sheetCanvas!.IsVisible);
            Assert.True(fallingCanvas!.IsVisible);
            Assert.False(fallingCanvas.IsKeyboardOnly);

            Assert.True(
                sheetCanvas.Bounds.Height >= 150.0,
                $"SheetMusicCanvas height {sheetCanvas.Bounds.Height:F1} DIPs < 150.0 DIPs in SplitView (SpeedTrainer=ON) at {width}x{height} ({Path.GetFileName(sourcePathOrName)}).");

            double keyboardHeight = Math.Clamp(fallingCanvas.Bounds.Height * 0.22, 88.0, 140.0);
            double fallingZoneHeight = fallingCanvas.Bounds.Height - keyboardHeight;
            Assert.True(
                fallingZoneHeight >= 100.0,
                $"FallingNotesCanvas falling zone height {fallingZoneHeight:F1} DIPs (total={fallingCanvas.Bounds.Height:F1}, kb={keyboardHeight:F1}) < 100.0 DIPs at {width}x{height}.");

            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);
            Rect fallingRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);
            using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);

            Assert.True(
                HeadlessUiProbe.HasNonUniformPixels(frame, sheetRect),
                $"SheetMusicCanvas rendered uniformly at {width}x{height}.");
            Assert.True(
                HeadlessUiProbe.HasNonUniformPixels(frame, fallingRect),
                $"FallingNotesCanvas rendered uniformly at {width}x{height}.");

            bool topRowClean = IsHorizontalRowUniform(frame, sheetRect, rowOffset: 0);
            Assert.True(
                topRowClean,
                $"SheetMusicCanvas top row (y=0) contains clipped notation/playhead ink at {width}x{height} (sheetHeight={sheetCanvas.Bounds.Height:F1}).");
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertDpiControlSharpness(double scale, bool isBaseline)
    {
        var failures = new List<string>();

        // 1a. FallingNotesControl (IsKeyboardOnly=true, lower white-key band has #FFFFFF + #C4CAD4 dividers)
        var fallingKbOnly = new FallingNotesControl
        {
            IsDarkTheme = false,
            IsKeyboardOnly = true,
            ShowNoteNames = false
        };

        const double kbW = 1072.3;
        const double kbH = 104.7;
        using SKBitmap kbBmp = DpiRenderProbe.RenderControlAtDpi(fallingKbOnly, kbW, kbH, scale);
        Assert.Equal((int)Math.Ceiling(kbW * scale), kbBmp.Width);
        Assert.Equal((int)Math.Ceiling(kbH * scale), kbBmp.Height);

        int kbTopPx = (int)Math.Ceiling(kbH * 0.68 * scale);
        int kbBottomPx = (int)Math.Floor((kbH - 4.0) * scale);
        var kbWhiteBand = new SKRectI(2, kbTopPx, kbBmp.Width - 2, Math.Max(kbTopPx + 2, kbBottomPx));
        DpiSharpnessMetrics kbMetrics = DpiRenderProbe.AnalyzeSharpness(kbBmp, kbWhiteBand);
        Assert.True(kbMetrics.HasNonUniformPixels, $"FallingNotesControl keyboard rendered uniformly at {scale:F2}x.");
        Assert.True(kbMetrics.CrispWhitePixels > 0, $"FallingNotesControl lacked crisp white pixels at {scale:F2}x.");
        Assert.True(kbMetrics.DarkDividerPixels > 0, $"FallingNotesControl lacked dark divider pixels at {scale:F2}x.");
        if (kbMetrics.IntermediateGrayRatio >= 0.05)
        {
            failures.Add($"FallingNotesControl (kbOnly) intermediate gray ratio {kbMetrics.IntermediateGrayRatio:P2} >= 5.0% at {scale:F2}x (baseline={isBaseline}).");
        }

        int kbScanY = (kbWhiteBand.Top + kbWhiteBand.Bottom) / 2;
        CollectWhiteKeyDividerUniformity(kbBmp, kbScanY, scale, isBaseline, $"FallingNotesControl (kbOnly, {kbW}x{kbH})", failures);

        // 1b. FallingNotesControl (IsKeyboardOnly=false at 1072.3x218.7 -> fractional hitLineY=130.7, lower white-key band avoids #F4F5F7)
        var fallingFull = new FallingNotesControl
        {
            IsDarkTheme = false,
            IsKeyboardOnly = false,
            ShowNoteNames = false
        };

        const double fullW = 1072.3;
        const double fullH = 218.7;
        double fullKbH = Math.Clamp(fullH * 0.22, 88.0, 140.0);
        double hitLineY = Math.Max(40.0, fullH - fullKbH);
        using SKBitmap fullBmp = DpiRenderProbe.RenderControlAtDpi(fallingFull, fullW, fullH, scale);
        Assert.Equal((int)Math.Ceiling(fullW * scale), fullBmp.Width);
        Assert.Equal((int)Math.Ceiling(fullH * scale), fullBmp.Height);

        int fullTopPx = (int)Math.Ceiling((hitLineY + fullKbH * 0.68) * scale);
        int fullBottomPx = (int)Math.Floor((fullH - 4.0) * scale);
        var fullWhiteBand = new SKRectI(2, fullTopPx, fullBmp.Width - 2, Math.Max(fullTopPx + 2, fullBottomPx));
        DpiSharpnessMetrics fullMetrics = DpiRenderProbe.AnalyzeSharpness(fullBmp, fullWhiteBand);
        Assert.True(fullMetrics.HasNonUniformPixels, $"FallingNotesControl (full) lower white-key band uniform at {scale:F2}x.");
        if (fullMetrics.IntermediateGrayRatio >= 0.05)
        {
            failures.Add($"FallingNotesControl (full, hitLineY={hitLineY:F1}) intermediate gray ratio {fullMetrics.IntermediateGrayRatio:P2} >= 5.0% at {scale:F2}x.");
        }

        int fullScanY = (fullWhiteBand.Top + fullWhiteBand.Bottom) / 2;
        CollectWhiteKeyDividerUniformity(fullBmp, fullScanY, scale, isBaseline, $"FallingNotesControl (full, hitLineY={hitLineY:F1})", failures);

        // 2. SheetMusicControl with loaded QuantizedScore (#FFFFFF background, #94A3B8 staff lines, SMuFL notation chunks)
        SongImportResult imported = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(imported.IsSuccess && imported.Song is not null, imported.ErrorMessage);
        QuantizedScore score = SheetMusicQuantizer.Quantize(imported.Song!);

        var sheet = new SheetMusicControl
        {
            IsDarkTheme = false,
            ShowNoteNames = true
        };
        sheet.NotifyScoreChanged(score);

        const double sheetW = 1072.3;
        const double sheetH = 178.7;
        using SKBitmap sheetBmp = DpiRenderProbe.RenderControlAtDpi(sheet, sheetW, sheetH, scale);
        Assert.Equal((int)Math.Ceiling(sheetW * scale), sheetBmp.Width);
        Assert.Equal((int)Math.Ceiling(sheetH * scale), sheetBmp.Height);
        CollectSheetMusicDpiSharpness(sheetBmp, scale, isBaseline, $"SheetMusicControl ({sheetW}x{sheetH})", failures);

        // 3. TopTimelineControl (bar ticks & density bars on #F6F7F9 background -> tick uniformity + edge crispness)
        using var harness = new E2EAppHarness("t1_r1_dpi_tl");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.Engine.SeekToMs(500.0);

        var timeline = new TopTimelineControl { IsDarkTheme = false };
        timeline.SetEngine(harness.Engine);

        const double tlW = 712.3;
        const double tlH = 38.0;
        using SKBitmap tlBaseline = DpiRenderProbe.RenderControlAtDpi(timeline, tlW, tlH, 1.0);
        using SKBitmap tlBmp = isBaseline ? tlBaseline : DpiRenderProbe.RenderControlAtDpi(timeline, tlW, tlH, scale);
        Assert.Equal((int)Math.Ceiling(tlW * scale), tlBmp.Width);
        Assert.Equal((int)Math.Ceiling(tlH * scale), tlBmp.Height);
        Assert.True(HasNonUniformSkPixels(tlBmp), $"TopTimelineControl rendered uniformly at {scale:F2}x.");
        CollectTimelineTickSharpness(tlBaseline, tlBmp, scale, isBaseline, $"TopTimelineControl ({tlW}x{tlH})", failures);

        // 4. AccuracyChartControl (horizontal 1px gridlines on clean #F6F7F9 background with flat low runs)
        var runs = new List<PracticeRunResult>
        {
            new("m1", "s1", "Test", DateTime.UtcNow.AddMinutes(-10), PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 10.0, 10, 1, 2, 7, 0, 1, 10, new Dictionary<int, int>()),
            new("m1", "s1", "Test", DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 10.0, 10, 1, 2, 7, 0, 1, 10, new Dictionary<int, int>())
        };
        var chart = new AccuracyChartControl { IsDarkTheme = false };
        chart.SetRuns(runs, bestScore: 10.0);

        const double chartW = 620.3;
        const double chartH = 220.7;
        using SKBitmap chartBmp = DpiRenderProbe.RenderControlAtDpi(chart, chartW, chartH, scale);
        Assert.Equal((int)Math.Ceiling(chartW * scale), chartBmp.Width);
        Assert.Equal((int)Math.Ceiling(chartH * scale), chartBmp.Height);
        Assert.True(HasNonUniformSkPixels(chartBmp), $"AccuracyChartControl rendered uniformly at {scale:F2}x.");
        CollectAccuracyChartGridlines(chartBmp, chartW, chartH, scale, isBaseline, $"AccuracyChartControl ({chartW}x{chartH})", failures);

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static void AssertKeyboardAndFallingLabels(double width, double height, PracticeViewMode viewMode)
    {
        byte[] midRegisterSong = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 60)),
                (0, MidiFixtureBuilder.NoteOn(0, 64, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 64)),
                (0, MidiFixtureBuilder.NoteOn(0, 67, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 67)),
                (0, MidiFixtureBuilder.NoteOn(0, 72, 100)),
                (480, MidiFixtureBuilder.NoteOff(0, 72))));

        using var harness = new E2EAppHarness("t1_r1_06");
        harness.ImportFixture("labels_test.mid", midRegisterSong, selectInLibrary: true);
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == viewMode);

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            harness.ViewModel.Practice.ShowNoteNames = true;
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(150.0);

            using WriteableBitmap withNames = HeadlessUiProbe.CaptureFrame(window);

            harness.ViewModel.Practice.ShowNoteNames = false;
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap withoutNames = HeadlessUiProbe.CaptureFrame(window);

            // C4 (60) must show label
            int c4Idx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
            Rect c4Rect = InsetRect(HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas, window, c4Idx), 1.5);
            Assert.True(
                HeadlessUiProbe.CountDifferingPixels(withNames, withoutNames, c4Rect) >= 5,
                $"C4 white-key label was not rendered at {width}x{height}.");

            // Non-C white keys (D4=62, E4=64, F4=65, G4=67, A4=69, B4=71) must also show legible labels rather than total suppression
            int[] nonCPitches = [62, 64, 65, 67, 69, 71];
            int labeledNonCKeys = 0;
            foreach (int pitch in nonCPitches)
            {
                int idx = HeadlessUiProbe.GetWhiteKeyIndexForPitch(pitch);
                Rect keyLabelRect = InsetRect(HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas, window, idx), 1.5);
                if (HeadlessUiProbe.CountDifferingPixels(withNames, withoutNames, keyLabelRect) >= 4)
                {
                    labeledNonCKeys++;
                }
            }

            Assert.True(
                labeledNonCKeys == nonCPitches.Length,
                $"Expected all {nonCPitches.Length} non-C white keys (D4..B4) to display note labels at {width}x{height}, but only {labeledNonCKeys} did (keyboard white-key labels suppressed).");

            // Falling-note blocks should also display pitch labels when ShowNoteNames=true
            Rect upperFallingRect = HeadlessUiProbe.GetUpperFallingAreaRect(fallingCanvas, window);
            int fallingLabelDiff = HeadlessUiProbe.CountDifferingPixels(withNames, withoutNames, upperFallingRect);
            Assert.True(
                fallingLabelDiff >= 10,
                $"Expected falling-note block labels to render in upper falling zone at {width}x{height}, got diffPixels={fallingLabelDiff}.");
        }
        finally
        {
            window.Close();
        }
    }

    private static double MeasureSheetMusicVerticalInkRatio(double width, double height)
    {
        using var harness = new E2EAppHarness("t1_r1_07");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.SelectedTheme = "Light";
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Assert.True(sheetCanvas.Bounds.Width > 100 && sheetCanvas.Bounds.Height > 100);

            using SKBitmap bmp = DpiRenderProbe.RenderControlAtDpi(
                sheetCanvas,
                sheetCanvas.Bounds.Width,
                sheetCanvas.Bounds.Height,
                scale: 1.0);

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

            Assert.True(maxY >= minY, $"SheetMusicControl rendered uniformly at {width}x{height}.");
            return (maxY - minY + 1) / (double)bmp.Height;
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertWrappedOrTrimmedAndBounded(
        TextBlock textBlock,
        Rect containerRect,
        double windowWidth,
        Window window,
        string label)
    {
        Assert.True(
            textBlock.TextWrapping != TextWrapping.NoWrap || textBlock.TextTrimming != TextTrimming.None,
            $"{label} ('{textBlock.Text}') has TextWrapping=NoWrap AND TextTrimming=None.");

        HeadlessUiProbe.AssertTextNotClipped(textBlock);
        Rect rect = HeadlessUiProbe.GetControlRectInWindow(textBlock, window);
        Assert.True(
            rect.Right <= windowWidth + 0.5 && rect.Right <= containerRect.Right + 0.5,
            $"{label} ('{textBlock.Text}') overflowed container ({containerRect.Right:F1}) / window ({windowWidth:F1}): right={rect.Right:F1}.");
    }

    private static bool IsHorizontalRowUniform(WriteableBitmap bitmap, Rect region, int rowOffset)
    {
        using ILockedFramebuffer fb = bitmap.Lock();
        int width = fb.Size.Width;
        int height = fb.Size.Height;
        // Inset horizontally by 16 DIPs to avoid parent Border.fluent-card CornerRadius=8 corner masking.
        int xStart = Math.Clamp((int)Math.Ceiling(region.X) + 16, 0, width);
        int xEnd = Math.Clamp((int)Math.Floor(region.Right) - 16, 0, width);
        int y = Math.Clamp((int)Math.Ceiling(region.Y) + rowOffset, 0, height - 1);
        if (xEnd <= xStart)
        {
            return false;
        }

        byte[] buffer = new byte[fb.RowBytes * height];
        Marshal.Copy(fb.Address, buffer, 0, buffer.Length);

        int bgY = Math.Clamp((int)Math.Ceiling(region.Y) + 1, 0, height - 1);
        int bgX = Math.Clamp((int)Math.Ceiling(region.X) + 16, 0, width - 1);
        uint expectedBg = BitConverter.ToUInt32(buffer, bgY * fb.RowBytes + bgX * 4);
        int rowBase = y * fb.RowBytes;
        for (int x = xStart; x < xEnd; x++)
        {
            if (BitConverter.ToUInt32(buffer, rowBase + x * 4) != expectedBg)
            {
                return false;
            }
        }

        return true;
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
                    cursorMinX = x;
                if (x > cursorMaxX)
                    cursorMaxX = x;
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

    private static Rect InsetRect(Rect rect, double inset)
    {
        double w = Math.Max(2.0, rect.Width - 2.0 * inset);
        double h = Math.Max(2.0, rect.Height - 2.0 * inset);
        return new Rect(rect.X + inset, rect.Y + inset, w, h);
    }

    private static byte[] BuildDenseC6RepertoireMidi()
    {
        var events = new List<(long DeltaTicks, byte[] EventBytes)>
        {
            (0, MidiFixtureBuilder.TrackName("RH C6")),
            (0, MidiFixtureBuilder.SetTempo(500_000)),
            (0, MidiFixtureBuilder.TimeSignature(4, 2))
        };

        int[] pitches = [84, 86, 88, 84, 88, 86, 84, 83];
        for (int bar = 0; bar < 4; bar++)
        {
            for (int i = 0; i < pitches.Length; i++)
            {
                events.Add((0, MidiFixtureBuilder.NoteOn(0, pitches[i], 96)));
                events.Add((240, MidiFixtureBuilder.NoteOff(0, pitches[i])));
            }
        }

        var lhEvents = new List<(long DeltaTicks, byte[] EventBytes)>
        {
            (0, MidiFixtureBuilder.TrackName("LH Bass"))
        };
        for (int bar = 0; bar < 4; bar++)
        {
            lhEvents.Add((0, MidiFixtureBuilder.NoteOn(1, 48, 88)));
            lhEvents.Add((960, MidiFixtureBuilder.NoteOff(1, 48)));
            lhEvents.Add((0, MidiFixtureBuilder.NoteOn(1, 55, 88)));
            lhEvents.Add((960, MidiFixtureBuilder.NoteOff(1, 55)));
        }

        return MidiFixtureBuilder.BuildSmf(
            1,
            480,
            MidiFixtureBuilder.BuildTrackPayload(events.ToArray()),
            MidiFixtureBuilder.BuildTrackPayload(lhEvents.ToArray()));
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
        Rect outerRect = UiaAutomationProbe.GetWindowRectDips(session.MainWindowHandle);
        Rect workArea = UiaAutomationProbe.GetWindowWorkingAreaDips(session.MainWindowHandle);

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
