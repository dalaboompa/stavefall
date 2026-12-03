using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class UiProductionBugFixesRegressionTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public UiProductionBugFixesRegressionTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_ui_fixes", Guid.NewGuid().ToString("N"));
        _libraryDir = Path.Combine(_scratchRoot, "Library");
        _settingsDir = Path.Combine(_scratchRoot, "Settings");
        _historyDir = Path.Combine(_scratchRoot, "History");
        Directory.CreateDirectory(_libraryDir);
        Directory.CreateDirectory(_settingsDir);
        Directory.CreateDirectory(_historyDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720)]
    [InlineData(1024, 640)]
    public void R1_AllVisibleButtonsNumericUpDownsAndKeycaps_AreCenteredWithValidBounds(double width, double height)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Test Piano", true));
            harness.DeviceManager.RefreshDevices();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // 1. Shell & LibraryView
            AssertButtonsCentered(window, $"Shell+Library@{width}x{height}");
            AssertKeycapsCentered(window, $"Shell@{width}x{height}");

            // 2. PracticeView (SpeedTrainer ON + Sustain ON + Listen Mode)
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            AssertButtonsCentered(practiceWs, $"PracticeView@{width}x{height}");
            AssertNumericUpDownsCentered(practiceWs, $"PracticeView@{width}x{height}");

            // 3. ProgressView
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var progressWs = window.FindControl<UserControl>("ProgressWorkspace")!;
            AssertButtonsCentered(progressWs, $"ProgressView@{width}x{height}");

            // 4. SettingsView
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var settingsWs = window.FindControl<UserControl>("SettingsWorkspace")!;
            AssertButtonsCentered(settingsWs, $"SettingsView@{width}x{height}");
            AssertNumericUpDownsCentered(settingsWs, $"SettingsView@{width}x{height}");

            // Verify OkMsInput does not overflow SettingsLatencyCard inner content rect at 1024x640
            var latencyCard = settingsWs.FindControl<Border>("SettingsLatencyCard")!;
            var okInput = settingsWs.FindControl<NumericUpDown>("OkMsInput")!;
            Rect latencyInnerRect = GetInnerContentRectInWindow(latencyCard, window);
            Rect okInputRect = GetRectInWindow(okInput, window);
            Assert.True(
                okInputRect.Right <= latencyInnerRect.Right + 0.5,
                $"OkMsInput ({okInputRect.Right:F1}) overflowed SettingsLatencyCard inner content ({latencyInnerRect.Right:F1}) at {width}x{height}.");

            // 5. CalibrationDialog
            harness.ViewModel.Settings.OpenCalibrationCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var calOverlay = window.FindControl<UserControl>("CalibrationOverlay")!;
            AssertButtonsCentered(calOverlay, $"CalibrationDialog@{width}x{height}");
            AssertNumericUpDownsCentered(calOverlay, $"CalibrationDialog@{width}x{height}");
            harness.ViewModel.Calibration.CancelCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            // 6. PostRunSummaryView
            harness.ViewModel.PostRunSummary.LoadResult(new PracticeRunResult(
                "r-r1", "s-1", "R1 Test Song", DateTime.UtcNow,
                PracticeMode.PlayAlong, PracticeHand.Both, false, 1, 4, 100,
                94.0, 10, 9, 1, 0, 0, 0, 9, new Dictionary<int, int>()));
            harness.ViewModel.IsPostRunSummaryOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var summaryOverlay = window.FindControl<UserControl>("PostRunSummaryOverlay")!;
            AssertButtonsCentered(summaryOverlay, $"PostRunSummaryView@{width}x{height}");
            harness.ViewModel.IsPostRunSummaryOpen = false;
            Dispatcher.UIThread.RunJobs();

            // 7. ShortcutsHelpOverlay
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            AssertButtonsCentered(helpOverlay, $"ShortcutsHelpOverlay@{width}x{height}");
            AssertKeycapsCentered(helpOverlay, $"ShortcutsHelpOverlay@{width}x{height}");
            harness.ViewModel.CloseHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void R1_AccuracyChartControl_EmptyStateText_IsCenteredInCard(bool isDarkTheme)
    {
        var chart = new AccuracyChartControl { IsDarkTheme = isDarkTheme };
        chart.SetRuns([], bestScore: null);

        const int width = 800;
        const int height = 220;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        chart.DrawFrame(surface!.Canvas, width, height);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();

        // Find ink bounds of empty-state text in center band (excluding left Y-axis labels x < 60 and gridline rows)
        SKColor bg = isDarkTheme ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xF6, 0xF7, 0xF9);
        SKColor grid = isDarkTheme ? new SKColor(0x30, 0x30, 0x30) : new SKColor(0xE8, 0xEB, 0xF0);

        int minX = width;
        int maxX = -1;
        int minY = height;
        int maxY = -1;
        for (int y = 40; y < height - 40; y++)
        {
            for (int x = 60; x < width - 30; x++)
            {
                SKColor c = pix.GetPixelColor(x, y);
                bool isBgOrGrid = (Math.Abs(c.Red - bg.Red) <= 2 && Math.Abs(c.Green - bg.Green) <= 2 && Math.Abs(c.Blue - bg.Blue) <= 2)
                    || (Math.Abs(c.Red - grid.Red) <= 2 && Math.Abs(c.Green - grid.Green) <= 2 && Math.Abs(c.Blue - grid.Blue) <= 2);
                if (!isBgOrGrid)
                {
                    if (x < minX)
                        minX = x;
                    if (x > maxX)
                        maxX = x;
                    if (y < minY)
                        minY = y;
                    if (y > maxY)
                        maxY = y;
                }
            }
        }

        Assert.True(maxX > minX && maxY > minY, "Expected empty-state text pixels in AccuracyChartControl.");
        double leftGap = minX;
        double rightGap = (width - 1) - maxX;
        double topGap = minY;
        double bottomGap = (height - 1) - maxY;

        Assert.True(
            Math.Abs(leftGap - rightGap) <= 6.0,
            $"AccuracyChart empty state horizontally off-center (theme={isDarkTheme}): left={leftGap:F1}, right={rightGap:F1}.");
        Assert.True(
            Math.Abs(topGap - bottomGap) <= 6.0,
            $"AccuracyChart empty state vertically off-center (theme={isDarkTheme}): top={topGap:F1}, bottom={bottomGap:F1}.");
    }

    [AvaloniaTheory]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.0)]
    [InlineData(false, 1.25)]
    [InlineData(true, 1.5)]
    [InlineData(false, 2.0)]
    [InlineData(true, 2.5)]
    public void R2_WhiteKeyPressAndFlashDecay_CausesZeroWhiteLineFlashOnNonAdjacentBlackKeys_AndZeroAlloc(
        bool isDarkTheme,
        double dpiScale)
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        var control = new FallingNotesControl
        {
            IsDarkTheme = isDarkTheme,
            ShowNoteNames = true
        };
        control.SetEngine(engine);

        const float width = 1072.3f;
        const float height = 360f;
        int pxW = (int)MathF.Ceiling(width * (float)dpiScale);
        int pxH = (int)MathF.Ceiling(height * (float)dpiScale);

        using var baseSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var pressSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var decaySurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(baseSurface);
        Assert.NotNull(pressSurface);
        Assert.NotNull(decaySurface);

        // Warm up _kbCache with idle frame
        baseSurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        pressSurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        decaySurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        control.DrawFrame(baseSurface.Canvas, width, height);
        control.DrawFrame(baseSurface.Canvas, width, height);

        using SKImage baseImg = baseSurface.Snapshot();
        using SKPixmap basePix = baseImg.PeekPixels();

        float kbH = Math.Clamp(height * 0.22f, 88f, 140f);
        float hitLineY = Math.Max(40f, height - kbH);
        float whiteW = width / 52f;
        float blackW = whiteW * 0.60f;
        float blackH = kbH * 0.62f;

        // Press multiple white keys across the keyboard: A0(21), C4(60), E4(64), B7(107), C8(108)
        int[] testWhitePitches = [21, 60, 64, 107, 108];
        foreach (int pitch in testWhitePitches)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)pitch, 100, MidiEventKind.NoteOn));
        }

        engine.Update(clock.NowTicks);

        // Warm up once, then verify 0 B/frame allocations during active white-key press
        control.DrawFrame(pressSurface.Canvas, width, height);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(pressSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

        using (SKImage pressImg = pressSurface.Snapshot())
        using (SKPixmap pressPix = pressImg.PeekPixels())
        {
            AssertNonAdjacentBlackKeysUnchanged(basePix, pressPix, testWhitePitches, width, hitLineY, whiteW, blackW, blackH, (float)dpiScale, $"ActivePress({isDarkTheme},{dpiScale}x)");

            // Verify pressed C4 white key interior has no 1px resting-white gap next to its left/right dividers
            int c4WhiteIdx = GetWhiteKeyIndex(60);
            int c4MidY = (int)MathF.Round((hitLineY + kbH * 0.78f) * (float)dpiScale);
            int c4StartX = (int)MathF.Ceiling((c4WhiteIdx * whiteW + 2f) * (float)dpiScale);
            int c4EndX = (int)MathF.Floor(((c4WhiteIdx + 1) * whiteW - 2f) * (float)dpiScale);
            SKColor restingWhite = isDarkTheme ? new SKColor(0xEC, 0xEF, 0xF3) : new SKColor(0xFF, 0xFF, 0xFF);
            for (int x = c4StartX; x <= c4EndX; x++)
            {
                SKColor c = pressPix.GetPixelColor(x, c4MidY);
                Assert.NotEqual(restingWhite, c);
            }
        }

        // Release keys -> KeyHitFlash still active during decay -> still 0 pixels changed on non-adjacent black keys
        foreach (int pitch in testWhitePitches)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, (byte)pitch, 0, MidiEventKind.NoteOff));
        }

        clock.AdvanceMs(60.0);
        engine.Update(clock.NowTicks);
        control.DrawFrame(pressSurface.Canvas, width, height);
        using (SKImage flashImg = pressSurface.Snapshot())
        using (SKPixmap flashPix = flashImg.PeekPixels())
        {
            AssertNonAdjacentBlackKeysUnchanged(basePix, flashPix, testWhitePitches, width, hitLineY, whiteW, blackW, blackH, (float)dpiScale, $"FlashDecay({isDarkTheme},{dpiScale}x)");
        }

        // After full flash decay (> 350ms), entire keyboard matches resting baseline pixel-for-pixel
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        control.DrawFrame(decaySurface.Canvas, width, height);
        using (SKImage settledImg = decaySurface.Snapshot())
        using (SKPixmap settledPix = settledImg.PeekPixels())
        {
            int kbStartY = (int)MathF.Ceiling((hitLineY + 2f) * (float)dpiScale);
            int kbEndY = (int)MathF.Floor((height - 2f) * (float)dpiScale);
            int diffCount = 0;
            for (int y = kbStartY; y < kbEndY; y++)
            {
                for (int x = 2; x < pxW - 2; x++)
                {
                    if (basePix.GetPixelColor(x, y) != settledPix.GetPixelColor(x, y))
                    {
                        diffCount++;
                    }
                }
            }

            Assert.Equal(0, diffCount);
        }
    }

    [AvaloniaTheory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void R2_MainWindow_WhiteKeyPress_ProducesZeroBlackKeyFlashPixels(string themeName)
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1280,
            Height = 720
        };
        window.Show();

        try
        {
            harness.ViewModel.SelectedTheme = themeName;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            var falling = practiceWs.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect canvasRect = GetRectInWindow(falling, window);

            using WriteableBitmap idleBmp = CaptureWindowFrame(window, practiceWs);

            // Press C4 (60) via MIDI input queue
            harness.FakeInput.Emit(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            using WriteableBitmap pressedBmp = CaptureWindowFrame(window, practiceWs);

            double kbH = Math.Clamp(canvasRect.Height * 0.22, 88.0, 140.0);
            double hitLineY = Math.Max(40.0, canvasRect.Height - kbH);
            double whiteW = canvasRect.Width / 52.0;
            double blackW = whiteW * 0.60;
            double blackH = kbH * 0.62;

            int whiteIdx = 0;
            for (int p = FallingNotesControl.MinPianoPitch; p <= FallingNotesControl.MaxPianoPitch; p++)
            {
                bool isBlack = (p % 12) is 1 or 3 or 6 or 8 or 10;
                if (!isBlack)
                {
                    whiteIdx++;
                    continue;
                }

                // Skip C#4 (61) which is adjacent to C4 (60)
                if (p == 61)
                {
                    continue;
                }

                double bx = canvasRect.X + whiteIdx * whiteW - blackW * 0.5;
                double by = canvasRect.Y + hitLineY;
                var blackRegion = new Rect(bx + 1.5, by + 2.0, Math.Max(1.0, blackW - 3.0), Math.Max(1.0, blackH - 4.0));
                int diff = CountDifferingPixels(idleBmp, pressedBmp, blackRegion);
                Assert.Equal(0, diff);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void R3_PracticeComboBoxes_SettingsTheme_CompactNav_TimelineAndSmallCanvasKeyboard_RenderCleanly()
    {
        using var harness = CreateHarness(withOutputDevices: true);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1280,
            Height = 720
        };
        window.Show();

        try
        {
            // 1. PracticeView ComboBox non-truncation across all view modes and quantizations
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            var viewModeCb = practiceWs.FindControl<ComboBox>("ViewModeComboBox")!;
            var quantCb = practiceWs.FindControl<ComboBox>("QuantizationComboBox")!;
            var modeCb = practiceWs.FindControl<ComboBox>("ModeComboBox")!;
            var handCb = practiceWs.FindControl<ComboBox>("HandComboBox")!;

            foreach (ViewModeOption modeOpt in harness.ViewModel.Practice.AvailableViewModes)
            {
                harness.ViewModel.Practice.SelectedViewMode = modeOpt;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AssertComboBoxTextNotTruncated(viewModeCb, $"ViewModeComboBox({modeOpt.Label})");
            }

            foreach (QuantizationOption qOpt in harness.ViewModel.Practice.AvailableQuantizations)
            {
                harness.ViewModel.Practice.SelectedQuantization = qOpt;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AssertComboBoxTextNotTruncated(quantCb, $"QuantizationComboBox({qOpt.Label})");
            }

            foreach (PracticeMode mode in harness.ViewModel.Practice.AvailableModes)
            {
                harness.ViewModel.Practice.SelectedMode = mode;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AssertComboBoxTextNotTruncated(modeCb, $"ModeComboBox({mode})");
            }

            foreach (PracticeHand hand in harness.ViewModel.Practice.AvailableHands)
            {
                harness.ViewModel.Practice.SelectedHand = hand;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AssertComboBoxTextNotTruncated(handCb, $"HandComboBox({hand})");
            }

            // 2. SettingsView SettingsThemeComboBox alignment
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var settingsWs = window.FindControl<UserControl>("SettingsWorkspace")!;
            var themeCb = settingsWs.FindControl<ComboBox>("SettingsThemeComboBox")!;
            var fallSpeedSlider = settingsWs.FindControl<Slider>("SettingsFallSpeedSlider")!;
            var noteNamesCb = settingsWs.FindControl<CheckBox>("SettingsNoteNamesCheckBox")!;
            Assert.Equal(HorizontalAlignment.Left, themeCb.HorizontalAlignment);
            Assert.Equal(156.0, themeCb.Width);
            Rect themeRect = GetRectInWindow(themeCb, window);
            Rect fallSpeedRect = GetRectInWindow(fallSpeedSlider, window);
            Rect noteNamesRect = GetRectInWindow(noteNamesCb, window);
            Assert.True(
                Math.Abs(themeRect.Left - fallSpeedRect.Left) <= 1.0 &&
                Math.Abs(themeRect.Left - noteNamesRect.Left) <= 1.0,
                $"SettingsThemeComboBox left ({themeRect.Left:F1}) did not align with sibling inputs ({fallSpeedRect.Left:F1}, {noteNamesRect.Left:F1}).");

            // 3. Compact nav icon centering at 600x520 (both active & inactive buttons)
            window.Width = 600;
            window.Height = 520;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var shellGrid = window.FindControl<Grid>("MainShellGrid")!;
            Assert.Contains("compact-nav", shellGrid.Classes);

            string[] navButtonNames =
            [
                "NavLibraryButton",
                "NavPracticeButton",
                "NavProgressButton",
                "NavSettingsButton",
                "HelpButton"
            ];

            foreach (string btnName in navButtonNames)
            {
                var btn = window.FindControl<Button>(btnName)!;
                PathIcon? icon = btn.GetVisualDescendants().OfType<PathIcon>().FirstOrDefault();
                Assert.NotNull(icon);
                Rect btnRect = GetRectInWindow(btn, window);
                Rect iconRect = GetRectInWindow(icon!, window);
                double leftGap = iconRect.Left - btnRect.Left;
                double rightGap = btnRect.Right - iconRect.Right;
                Assert.True(
                    Math.Abs(leftGap - rightGap) <= 1.5,
                    $"Compact nav icon in {btnName} (active={btn.Classes.Contains("active")}) off-center: leftGap={leftGap:F1}, rightGap={rightGap:F1}.");
            }

            // 4. Small-height PracticeView at 600x520 keeps FallingNotesControl keyboard unclipped
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.FallingNotes);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var fallingSmall = practiceWs.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Assert.True(fallingSmall.Bounds.Height > 10.0);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void R3_TopTimelineControl_AtStartAndEnd_PlayheadDotUnclippedAndClearsBarOneLabel()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        var timeline = new TopTimelineControl { IsDarkTheme = false };
        timeline.SetEngine(engine);

        const int width = 600;
        const int height = 40;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Render at t = 0
        engine.SeekToMs(0.0);
        timeline.DrawFrame(surface!.Canvas, width, height);
        using (SKImage startImg = surface.Snapshot())
        using (SKPixmap startPix = startImg.PeekPixels())
        {
            // Leftmost column x = 0 must NOT contain red cursor dot pixels (dot center at x = 6, outer radius = 4.5 -> x >= 1.5)
            for (int y = 1; y < 10; y++)
            {
                SKColor c = startPix.GetPixelColor(0, y);
                Assert.False(c.Red > c.Blue + 40, $"Playhead dot clipped into x=0 at y={y} ({c}).");
            }

            // Dot spans cleanly around x = 6 (check red playhead dot at (6,5))
            SKColor centerPixel = startPix.GetPixelColor(6, 5);
            Assert.True(centerPixel.Red > centerPixel.Blue + 40, $"Expected red playhead dot at (6,5), got {centerPixel}.");

            // Gap column x = 11 between dot (right edge 10.5) and bar "1" label (starts at 12) should be free of dark bar-"1" text
            SKColor gapPixel = startPix.GetPixelColor(11, 8);
            Assert.False(gapPixel.Red < 120 && gapPixel.Green < 120 && gapPixel.Blue < 120,
                $"Unexpected dark bar '1' ink overlapping playhead gap at (11,8): {gapPixel}.");
        }

        // Render at t = DurationMs -> rightmost column x = width - 1 must NOT contain clipped dot pixels
        engine.SeekToMs(song.DurationMs);
        timeline.DrawFrame(surface.Canvas, width, height);
        using (SKImage endImg = surface.Snapshot())
        using (SKPixmap endPix = endImg.PeekPixels())
        {
            for (int y = 1; y < 10; y++)
            {
                SKColor c = endPix.GetPixelColor(width - 1, y);
                Assert.False(c.Red > c.Blue + 40, $"Playhead dot clipped into x={width - 1} at y={y} ({c}).");
            }

            SKColor endCenter = endPix.GetPixelColor(width - 6, 5);
            Assert.True(endCenter.Red > endCenter.Blue + 40, $"Expected red playhead dot at ({width - 6},5), got {endCenter}.");
        }
    }

    [AvaloniaTheory]
    [InlineData(60f)]
    [InlineData(96f)]
    public void R3_FallingNotesControl_SmallHeight_ClampsKeyboardInsideBoundsWithoutBottomClipping(float height)
    {
        var control = new FallingNotesControl
        {
            IsDarkTheme = false,
            ShowNoteNames = false,
            IsKeyboardOnly = false
        };

        const float width = 600f;
        using var surface = SKSurface.Create(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        control.DrawFrame(surface!.Canvas, width, height);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();

        // Bottom border of keyboard (#C4CAD4) should sit at y = height - 1, and white keys (#FFFFFF) just above it (y = height - 3)
        SKColor bg = new(0xF4, 0xF5, 0xF7);
        int whiteKeyPixelsNearBottom = 0;
        int yCheck = (int)height - 3;
        for (int x = 10; x < (int)width - 10; x += 12)
        {
            SKColor c = pix.GetPixelColor(x, yCheck);
            if (c.Red == 255 && c.Green == 255 && c.Blue == 255 && c != bg)
            {
                whiteKeyPixelsNearBottom++;
            }
        }

        Assert.True(
            whiteKeyPixelsNearBottom >= 10,
            $"Expected unclipped white keyboard keys near bottom at height={height}, found only {whiteKeyPixelsNearBottom} samples.");
    }

    [AvaloniaTheory]
    [InlineData(600, 520)]
    [InlineData(640, 720)]
    [InlineData(720, 600)]
    [InlineData(900, 600)]
    [InlineData(960, 1080)]
    [InlineData(1024, 640)]
    [InlineData(1280, 720)]
    [InlineData(1920, 1080)]
    public void R3_SettingsView_ResponsiveBreakpoints_ZeroOverlapAndZeroInnerPaddingOverflow(double width, double height)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsWs = window.FindControl<UserControl>("SettingsWorkspace")!;
            var devicesCard = settingsWs.FindControl<Border>("SettingsDevicesCard")!;
            var latencyCard = settingsWs.FindControl<Border>("SettingsLatencyCard")!;
            var appearanceCard = settingsWs.FindControl<Border>("SettingsAppearanceCard")!;
            var colorsCard = settingsWs.FindControl<Border>("SettingsColorsCard")!;

            var perfectInput = settingsWs.FindControl<NumericUpDown>("PerfectMsInput")!;
            var goodInput = settingsWs.FindControl<NumericUpDown>("GoodMsInput")!;
            var okInput = settingsWs.FindControl<NumericUpDown>("OkMsInput")!;
            var refreshBtn = settingsWs.FindControl<Button>("SettingsRefreshDevicesButton")!;
            var retryBtn = settingsWs.FindControl<Button>("SettingsRetryMidiButton")!;
            var themeCb = settingsWs.FindControl<ComboBox>("SettingsThemeComboBox")!;
            var fallSpeedSlider = settingsWs.FindControl<Slider>("SettingsFallSpeedSlider")!;
            var noteNamesCb = settingsWs.FindControl<CheckBox>("SettingsNoteNamesCheckBox")!;
            var rightColorBox = settingsWs.FindControl<TextBox>("RightHandColorTextBox")!;
            var leftColorBox = settingsWs.FindControl<TextBox>("LeftHandColorTextBox")!;

            // 1. Zero pairwise overlap among timing inputs
            Rect perfectRect = GetRectInWindow(perfectInput, window);
            Rect goodRect = GetRectInWindow(goodInput, window);
            Rect okRect = GetRectInWindow(okInput, window);
            Rect[] timingRects = [perfectRect, goodRect, okRect];
            for (int i = 0; i < timingRects.Length; i++)
            {
                for (int j = i + 1; j < timingRects.Length; j++)
                {
                    Rect overlap = timingRects[i].Intersect(timingRects[j]);
                    Assert.False(
                        overlap.Width > 0.5 && overlap.Height > 0.5,
                        $"Settings timing inputs {i} and {j} overlapped by {overlap} at {width}x{height}.");
                }
            }

            // 2. Zero inner-padding overflow of inputs, buttons, combo, and headers inside each card
            Rect devicesInner = GetInnerContentRectInWindow(devicesCard, window);
            Rect latencyInner = GetInnerContentRectInWindow(latencyCard, window);
            Rect appearanceInner = GetInnerContentRectInWindow(appearanceCard, window);
            Rect colorsInner = GetInnerContentRectInWindow(colorsCard, window);

            AssertCardHeaderFits(devicesCard, devicesInner, window, $"SettingsDevicesCard@{width}x{height}");
            AssertCardHeaderFits(latencyCard, latencyInner, window, $"SettingsLatencyCard@{width}x{height}");
            AssertCardHeaderFits(appearanceCard, appearanceInner, window, $"SettingsAppearanceCard@{width}x{height}");
            AssertCardHeaderFits(colorsCard, colorsInner, window, $"SettingsColorsCard@{width}x{height}");

            AssertFitsHorizontallyInside(refreshBtn, devicesInner, window, $"SettingsRefreshDevicesButton@{width}x{height}");
            AssertFitsHorizontallyInside(retryBtn, devicesInner, window, $"SettingsRetryMidiButton@{width}x{height}");
            AssertFitsHorizontallyInside(perfectInput, latencyInner, window, $"PerfectMsInput@{width}x{height}");
            AssertFitsHorizontallyInside(goodInput, latencyInner, window, $"GoodMsInput@{width}x{height}");
            AssertFitsHorizontallyInside(okInput, latencyInner, window, $"OkMsInput@{width}x{height}");
            AssertFitsHorizontallyInside(themeCb, appearanceInner, window, $"SettingsThemeComboBox@{width}x{height}");
            AssertFitsHorizontallyInside(rightColorBox, colorsInner, window, $"RightHandColorTextBox@{width}x{height}");
            AssertFitsHorizontallyInside(leftColorBox, colorsInner, window, $"LeftHandColorTextBox@{width}x{height}");

            // 3. SettingsThemeComboBox stays left-aligned with sibling inputs
            Assert.Equal(HorizontalAlignment.Left, themeCb.HorizontalAlignment);
            Assert.Equal(156.0, themeCb.Width);
            Rect themeRect = GetRectInWindow(themeCb, window);
            Rect fallSpeedRect = GetRectInWindow(fallSpeedSlider, window);
            Rect noteNamesRect = GetRectInWindow(noteNamesCb, window);
            Assert.True(
                Math.Abs(themeRect.Left - fallSpeedRect.Left) <= 1.0 &&
                Math.Abs(themeRect.Left - noteNamesRect.Left) <= 1.0,
                $"SettingsThemeComboBox left ({themeRect.Left:F1}) misaligned with sibling inputs ({fallSpeedRect.Left:F1}, {noteNamesRect.Left:F1}) at {width}x{height}.");

            // 4. R1 centering invariants still hold
            AssertButtonsCentered(settingsWs, $"SettingsView@{width}x{height}");
            AssertNumericUpDownsCentered(settingsWs, $"SettingsView@{width}x{height}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(PracticeViewMode.FallingNotes)]
    [InlineData(PracticeViewMode.SheetMusic)]
    [InlineData(PracticeViewMode.SplitView)]
    public void R3_PracticeView_600x520_PreservesUsableCanvasAndToolbarHeight(PracticeViewMode mode)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 600,
            Height = 520
        };
        window.Show();

        try
        {
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == mode);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            var toolbarScroll = practiceWs.FindControl<ScrollViewer>("PracticeToolbarScrollViewer")!;
            var secondaryWrap = practiceWs.FindControl<WrapPanel>("PracticeSecondaryWrapPanel")!;
            var speedPill = practiceWs.FindControl<Border>("SpeedTrainerStatusPill")!;
            var speedStatusTb = practiceWs.FindControl<TextBlock>("SpeedTrainerStatusTextBlock")!;
            var playPauseBtn = practiceWs.FindControl<Button>("PlayPauseButton")!;
            var hostBorder = practiceWs.FindControl<Border>("PracticeCanvasHostBorder")!;
            var fallingCanvas = practiceWs.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            var sheetCanvas = practiceWs.FindControl<SheetMusicControl>("SheetMusicCanvas")!;

            Assert.Equal(ScrollBarVisibility.Auto, toolbarScroll.VerticalScrollBarVisibility);
            Assert.True(
                toolbarScroll.Viewport.Height >= 100.0,
                $"PracticeToolbarScrollViewer viewport height {toolbarScroll.Viewport.Height:F1} < 100.0 at 600x520 ({mode}).");

            Rect toolbarRect = GetRectInWindow(toolbarScroll, window);
            Rect playRect = GetRectInWindow(playPauseBtn, window);
            Assert.True(
                playRect.Left >= toolbarRect.Left - 0.5 &&
                playRect.Right <= toolbarRect.Right + 0.5 &&
                playRect.Top >= toolbarRect.Top - 0.5 &&
                playRect.Bottom <= toolbarRect.Bottom + 0.5,
                $"PlayPauseButton ({playRect}) clipped outside PracticeToolbarScrollViewer ({toolbarRect}) at 600x520 ({mode}).");

            // Scroll down inside PracticeToolbarScrollViewer to reveal the Speed Trainer row and verify zero horizontal overflow.
            toolbarScroll.Offset = new Vector(0, Math.Max(0.0, toolbarScroll.Extent.Height - toolbarScroll.Viewport.Height));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            ScrollContentPresenter? contentPresenter = toolbarScroll.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
            Rect viewportRect = contentPresenter is not null ? GetRectInWindow(contentPresenter, window) : toolbarRect;

            Assert.True(speedPill.IsEffectivelyVisible, $"SpeedTrainerStatusPill should be visible at 600x520 ({mode}).");
            Assert.True(speedStatusTb.IsEffectivelyVisible, $"SpeedTrainerStatusTextBlock should be visible at 600x520 ({mode}).");

            foreach (Control ctrl in secondaryWrap.GetVisualDescendants().OfType<Control>())
            {
                if (!ctrl.IsEffectivelyVisible || ctrl.Bounds.Width <= 0 || ctrl.Bounds.Height <= 0
                    || ctrl.GetVisualAncestors().OfType<Viewbox>().Any())
                {
                    continue;
                }

                Rect r = GetRectInWindow(ctrl, window);
                string ctrlName = string.IsNullOrWhiteSpace(ctrl.Name) ? ctrl.GetType().Name : ctrl.Name!;
                Assert.True(
                    r.Left >= viewportRect.Left - 0.5 && r.Right <= viewportRect.Right + 0.5,
                    $"Wrap1 control '{ctrlName}' ({r.Left:F1}..{r.Right:F1}) overflowed PracticeToolbarScrollViewer ({viewportRect.Left:F1}..{viewportRect.Right:F1}) at 600x520 ({mode}).");
            }

            Rect pillRect = GetRectInWindow(speedPill, window);
            Rect statusTbRect = GetRectInWindow(speedStatusTb, window);
            Assert.True(
                pillRect.Right <= toolbarRect.Right + 0.5 && pillRect.Left >= toolbarRect.Left - 0.5,
                $"SpeedTrainerStatusPill ({pillRect}) overflowed PracticeToolbarScrollViewer ({toolbarRect}) at 600x520 ({mode}).");
            Assert.True(
                statusTbRect.Right <= toolbarRect.Right + 0.5 && statusTbRect.Left >= toolbarRect.Left - 0.5,
                $"SpeedTrainerStatusTextBlock ({statusTbRect}) overflowed PracticeToolbarScrollViewer ({toolbarRect}) at 600x520 ({mode}).");

            Assert.True(
                hostBorder.Bounds.Height >= 180.0,
                $"PracticeCanvasHostBorder height {hostBorder.Bounds.Height:F1} < 180.0 at 600x520 ({mode}).");

            double minFalling = mode == PracticeViewMode.SplitView ? 100.0 : 88.0;
            Assert.True(
                fallingCanvas.Bounds.Height >= minFalling,
                $"FallingNotesCanvas height {fallingCanvas.Bounds.Height:F1} < {minFalling:F1} at 600x520 ({mode}).");

            if (mode is PracticeViewMode.SheetMusic or PracticeViewMode.SplitView)
            {
                Assert.True(
                    sheetCanvas.Bounds.Height >= 80.0,
                    $"SheetMusicCanvas height {sheetCanvas.Bounds.Height:F1} < 80.0 at 600x520 ({mode}).");
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("Clean: 0 | Goal ≥90%")]
    [InlineData("Clean: 1 | Last: 100.0%")]
    [InlineData("Clean: 12 | Goal ≥95%")]
    [InlineData("Clean: 12 | Last: 98.5%")]
    [InlineData("Clean: 100 | Last: 100.0%")]
    public void R3_PracticeView_1024x640_SplitView_LongSpeedTrainerStatus_KeepsRow1Within138Px(string statusText)
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 1024,
            Height = 640
        };
        window.Show();

        try
        {
            // Simulate worst-case header (HasOutputWarning=true) and active Speed Trainer in SplitView
            harness.DeviceManager.RefreshDevices();
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SpeedTrainerStatusText = statusText;
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.HasOutputWarning);

            var practiceWs = window.FindControl<UserControl>("PracticeWorkspace")!;
            var rootGrid = practiceWs.FindControl<Grid>("PracticeRootGrid")!;
            var row1Border = (Border)rootGrid.Children[1];
            var speedPill = practiceWs.FindControl<Border>("SpeedTrainerStatusPill")!;
            var fallSpeedSlider = practiceWs.FindControl<Slider>("FallSpeedSlider")!;
            var sheetCanvas = practiceWs.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceWs.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Assert.True(speedPill.IsEffectivelyVisible, $"SpeedTrainerStatusPill should be visible for '{statusText}'.");
            Assert.True(
                row1Border.Bounds.Height <= 138.0,
                $"PracticeView Row 1 height {row1Border.Bounds.Height:F1} > 138.0 at 1024x640 for '{statusText}'.");
            Assert.True(
                sheetCanvas.Bounds.Height >= 150.0,
                $"SheetMusicCanvas height {sheetCanvas.Bounds.Height:F1} < 150.0 at 1024x640 for '{statusText}'.");
            Assert.True(
                fallingCanvas.Bounds.Height >= 100.0,
                $"FallingNotesCanvas height {fallingCanvas.Bounds.Height:F1} < 100.0 at 1024x640 for '{statusText}'.");
            Assert.True(
                fallSpeedSlider.Bounds.Width >= 40.0 && fallSpeedSlider.Bounds.Height >= 40.0,
                $"FallSpeedSlider touch target undersized: {fallSpeedSlider.Bounds} at 1024x640.");

            Rect row1Rect = GetRectInWindow(row1Border, window);
            Rect pillRect = GetRectInWindow(speedPill, window);
            Assert.True(
                pillRect.Left >= row1Rect.Left - 0.5 && pillRect.Right <= row1Rect.Right + 0.5,
                $"SpeedTrainerStatusPill ({pillRect.Left:F1}..{pillRect.Right:F1}) outside Row 1 border ({row1Rect.Left:F1}..{row1Rect.Right:F1}) for '{statusText}'.");
            Assert.True(
                pillRect.Bottom <= row1Rect.Bottom + 0.5,
                $"SpeedTrainerStatusPill bottom ({pillRect.Bottom:F1}) overflowed Row 1 border ({row1Rect.Bottom:F1}) for '{statusText}'.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(600, 520)]
    [InlineData(740, 740)]
    [InlineData(900, 600)]
    public void R3_LibraryView_NarrowWindow_PreservesInspectorScrollViewport(double width, double height)
    {
        using var harness = CreateHarness(withOutputDevices: true);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = width,
            Height = height
        };
        window.Show();

        try
        {
            // Keep import banner visible and song selected
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.HasSelectedSong);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var libraryWs = window.FindControl<UserControl>("LibraryWorkspace")!;
            var pageScroll = libraryWs.FindControl<ScrollViewer>("LibraryPageScrollViewer")!;
            var songListCard = libraryWs.FindControl<Border>("LibrarySongListCard")!;
            var inspectorCard = libraryWs.FindControl<Border>("LibraryInspectorCard")!;
            ScrollViewer inspectorScroll = inspectorCard.GetVisualDescendants().OfType<ScrollViewer>().First();

            Assert.Equal(ScrollBarVisibility.Auto, pageScroll.VerticalScrollBarVisibility);
            Assert.True(
                inspectorScroll.Viewport.Height >= 60.0,
                $"LibraryInspectorCard ScrollViewer viewport height {inspectorScroll.Viewport.Height:F1} < 60.0 at {width}x{height}.");

            Rect listRect = GetRectInWindow(songListCard, window);
            Rect inspRect = GetRectInWindow(inspectorCard, window);
            Rect overlap = listRect.Intersect(inspRect);
            Assert.False(
                overlap.Width > 0.5 && overlap.Height > 0.5,
                $"LibrarySongListCard ({listRect}) overlapped LibraryInspectorCard ({inspRect}) at {width}x{height}.");
        }
        finally
        {
            window.Close();
        }
    }

    private static Rect GetInnerContentRectInWindow(Border border, Window window)
    {
        Rect outer = GetRectInWindow(border, window);
        Thickness b = border.BorderThickness;
        Thickness p = border.Padding;
        double left = outer.Left + b.Left + p.Left;
        double top = outer.Top + b.Top + p.Top;
        double right = outer.Right - b.Right - p.Right;
        double bottom = outer.Bottom - b.Bottom - p.Bottom;
        return new Rect(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
    }

    private static void AssertFitsHorizontallyInside(Control control, Rect innerRect, Window window, string label)
    {
        Rect rect = GetRectInWindow(control, window);
        Assert.True(
            rect.Left >= innerRect.Left - 0.5 && rect.Right <= innerRect.Right + 0.5,
            $"{label} ({rect.Left:F1}..{rect.Right:F1}) overflowed inner card rect ({innerRect.Left:F1}..{innerRect.Right:F1}).");
    }

    private static void AssertCardHeaderFits(Border card, Rect innerRect, Window window, string label)
    {
        StackPanel? bodyStack = card.Child as StackPanel;
        Assert.NotNull(bodyStack);
        Grid? headerGrid = bodyStack!.Children.OfType<Grid>().FirstOrDefault();
        Assert.NotNull(headerGrid);
        TextBlock? headerText = headerGrid!.Children.OfType<TextBlock>().FirstOrDefault();
        Assert.NotNull(headerText);
        AssertFitsHorizontallyInside(headerText!, innerRect, window, $"{label}.HeaderText");
    }

    private static void AssertButtonsCentered(Control root, string scope)
    {
        foreach (Button btn in root.GetVisualDescendants().OfType<Button>())
        {
            if (!btn.IsEffectivelyVisible || btn is RepeatButton or CheckBox || btn.Classes.Contains("nav-item"))
            {
                continue;
            }

            if (btn.GetVisualAncestors().OfType<NumericUpDown>().Any())
            {
                continue;
            }

            // Expander headers are left-aligned disclosure rows (Fluent 2 Expander pattern), not centered buttons.
            if (btn.TemplatedParent is Expander)
            {
                continue;
            }

            string id = string.IsNullOrWhiteSpace(btn.Name) ? btn.Content?.ToString() ?? "Button" : btn.Name!;
            Assert.True(
                btn.HorizontalContentAlignment == HorizontalAlignment.Center,
                $"{scope} Button '{id}' HCA={btn.HorizontalContentAlignment} != Center.");
            Assert.True(
                btn.VerticalContentAlignment == VerticalAlignment.Center,
                $"{scope} Button '{id}' VCA={btn.VerticalContentAlignment} != Center.");

            ContentPresenter? cp = btn.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();
            if (cp?.Child is not Control child || child.Bounds.Width <= 0 || child.Bounds.Height <= 0)
            {
                continue;
            }

            Point? childPos = child.TranslatePoint(new Point(0, 0), btn);
            if (!childPos.HasValue)
            {
                continue;
            }

            double topGap = childPos.Value.Y;
            double bottomGap = btn.Bounds.Height - (childPos.Value.Y + child.Bounds.Height);
            Assert.True(
                Math.Abs(topGap - bottomGap) <= 2.5,
                $"{scope} Button '{id}' vertical content off-center: topGap={topGap:F1}, bottomGap={bottomGap:F1}.");

            double leftGap = childPos.Value.X;
            double rightGap = btn.Bounds.Width - (childPos.Value.X + child.Bounds.Width);
            Assert.True(
                Math.Abs(leftGap - rightGap) <= 2.5,
                $"{scope} Button '{id}' horizontal content off-center: leftGap={leftGap:F1}, rightGap={rightGap:F1}.");
        }
    }

    private static void AssertNumericUpDownsCentered(Control root, string scope)
    {
        foreach (NumericUpDown nud in root.GetVisualDescendants().OfType<NumericUpDown>())
        {
            if (!nud.IsEffectivelyVisible)
            {
                continue;
            }

            string id = string.IsNullOrWhiteSpace(nud.Name) ? "NumericUpDown" : nud.Name!;
            Assert.Equal(HorizontalAlignment.Center, nud.HorizontalContentAlignment);
            Assert.Equal(VerticalAlignment.Center, nud.VerticalContentAlignment);

            ContentPresenter? cp = nud.GetVisualDescendants()
                .OfType<ContentPresenter>()
                .FirstOrDefault(p => string.Equals(p.Name, "PART_ContentPresenter", StringComparison.Ordinal));
            Assert.NotNull(cp);
            Assert.True(
                cp!.Bounds.Width >= 40.0 && cp.Bounds.Height >= 40.0,
                $"{scope} NumericUpDown '{id}' PART_ContentPresenter undersized: {cp.Bounds}.");

            TextBox? tb = nud.GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(t => string.Equals(t.Name, "PART_TextBox", StringComparison.Ordinal));
            Assert.NotNull(tb);
            Assert.Equal(HorizontalAlignment.Center, tb!.HorizontalContentAlignment);
            Assert.Equal(VerticalAlignment.Center, tb.VerticalContentAlignment);
            Assert.True(
                tb.Bounds.Width >= 40.0 && tb.Bounds.Height >= 40.0,
                $"{scope} NumericUpDown '{id}' PART_TextBox bounds invalid: {tb.Bounds}.");

            TextPresenter? presenter = tb.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
            Assert.NotNull(presenter);
            double textW = presenter!.TextLayout.WidthIncludingTrailingWhitespace;
            double textH = presenter.TextLayout.Height;
            double availW = tb.Bounds.Width - tb.Padding.Left - tb.Padding.Right;
            Assert.True(
                textW <= availW + 0.5,
                $"{scope} NumericUpDown '{id}' text '{tb.Text}' clipped ({textW:F1} > {availW:F1}).");

            Point? presPos = presenter.TranslatePoint(new Point(0, 0), tb);
            Assert.NotNull(presPos);
            double leftGap = presPos!.Value.X;
            double rightGap = tb.Bounds.Width - (presPos.Value.X + presenter.Bounds.Width);
            Assert.True(
                Math.Abs(leftGap - rightGap) <= 2.5,
                $"{scope} NumericUpDown '{id}' horizontal text off-center: leftGap={leftGap:F1}, rightGap={rightGap:F1}.");
            double topGap = presPos.Value.Y;
            double bottomGap = tb.Bounds.Height - (presPos.Value.Y + Math.Max(presenter.Bounds.Height, textH));
            Assert.True(
                Math.Abs(topGap - bottomGap) <= 2.5,
                $"{scope} NumericUpDown '{id}' vertical text off-center: topGap={topGap:F1}, bottomGap={bottomGap:F1}.");
        }
    }

    private static void AssertKeycapsCentered(Control root, string scope)
    {
        foreach (Border keycap in root.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("fluent-keycap") && b.IsEffectivelyVisible))
        {
            TextBlock? tb = keycap.Child as TextBlock;
            Assert.NotNull(tb);
            Assert.Equal(HorizontalAlignment.Center, tb!.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Center, tb.VerticalAlignment);
            Assert.Equal(TextAlignment.Center, tb.TextAlignment);

            Point? pos = tb.TranslatePoint(new Point(0, 0), keycap);
            Assert.NotNull(pos);
            double leftGap = pos!.Value.X;
            double rightGap = keycap.Bounds.Width - (pos.Value.X + tb.Bounds.Width);
            Assert.True(
                Math.Abs(leftGap - rightGap) <= 2.5,
                $"{scope} Keycap '{tb.Text}' horizontally off-center: leftGap={leftGap:F1}, rightGap={rightGap:F1}.");
        }
    }

    private static void AssertComboBoxTextNotTruncated(ComboBox cb, string label)
    {
        TextPresenter? tp = cb.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        TextBlock? tb = cb.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible);
        if (tp is not null)
        {
            Assert.True(
                tp.TextLayout.WidthIncludingTrailingWhitespace <= tp.Bounds.Width + 0.5,
                $"{label} truncated: {tp.TextLayout.WidthIncludingTrailingWhitespace:F1} > {tp.Bounds.Width:F1}.");
        }
        else if (tb is not null)
        {
            Assert.True(
                tb.TextLayout.WidthIncludingTrailingWhitespace <= tb.Bounds.Width + 0.5,
                $"{label} truncated: {tb.TextLayout.WidthIncludingTrailingWhitespace:F1} > {tb.Bounds.Width:F1}.");
        }
    }

    private static void AssertNonAdjacentBlackKeysUnchanged(
        SKPixmap basePix,
        SKPixmap testPix,
        int[] pressedWhitePitches,
        float width,
        float hitLineY,
        float whiteW,
        float blackW,
        float blackH,
        float scale,
        string label)
    {
        var pressedSet = new HashSet<int>(pressedWhitePitches);
        int whiteIdx = 0;
        for (int p = FallingNotesControl.MinPianoPitch; p <= FallingNotesControl.MaxPianoPitch; p++)
        {
            if (!SkiaRenderCache.IsBlackKeyTable[p])
            {
                whiteIdx++;
                continue;
            }

            if (pressedSet.Contains(p - 1) || pressedSet.Contains(p + 1))
            {
                continue;
            }

            float bx = whiteIdx * whiteW - blackW * 0.5f;
            int x0 = Math.Clamp((int)MathF.Ceiling((bx + 1.5f) * scale), 0, basePix.Width - 1);
            int x1 = Math.Clamp((int)MathF.Floor((bx + blackW - 1.5f) * scale), x0, basePix.Width);
            int y0 = Math.Clamp((int)MathF.Ceiling((hitLineY + 2f) * scale), 0, basePix.Height - 1);
            int y1 = Math.Clamp((int)MathF.Floor((hitLineY + blackH - 2f) * scale), y0, basePix.Height);

            int diff = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    if (basePix.GetPixelColor(x, y) != testPix.GetPixelColor(x, y))
                    {
                        diff++;
                    }
                }
            }

            Assert.True(
                diff == 0,
                $"{label} black key pitch {p} (non-adjacent) had {diff} flashed pixels (width={width}).");
        }
    }

    private static WriteableBitmap CaptureWindowFrame(Window window, Control practiceWs)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        practiceWs.GetVisualDescendants().OfType<FallingNotesControl>().FirstOrDefault()?.InvalidateVisual();
        Dispatcher.UIThread.RunJobs();
        using (WriteableBitmap? flush = window.CaptureRenderedFrame())
        {
        }
        practiceWs.GetVisualDescendants().OfType<FallingNotesControl>().FirstOrDefault()?.InvalidateVisual();
        Dispatcher.UIThread.RunJobs();
        WriteableBitmap? bmp = window.CaptureRenderedFrame();
        Assert.NotNull(bmp);
        return bmp!;
    }

    private static int GetWhiteKeyIndex(int pitch)
    {
        int count = 0;
        for (int p = FallingNotesControl.MinPianoPitch; p < pitch; p++)
        {
            if (!SkiaRenderCache.IsBlackKeyTable[p])
            {
                count++;
            }
        }

        return count;
    }

    private static Rect GetRectInWindow(Control control, Window window)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(origin);
        return new Rect(origin!.Value, control.Bounds.Size);
    }

    private static int CountDifferingPixels(WriteableBitmap a, WriteableBitmap b, Rect region)
    {
        using ILockedFramebuffer fbA = a.Lock();
        using ILockedFramebuffer fbB = b.Lock();
        int width = Math.Min(fbA.Size.Width, fbB.Size.Width);
        int height = Math.Min(fbA.Size.Height, fbB.Size.Height);
        int x0 = Math.Clamp((int)Math.Ceiling(region.X), 0, width);
        int x1 = Math.Clamp((int)Math.Floor(region.Right), 0, width);
        int y0 = Math.Clamp((int)Math.Ceiling(region.Y), 0, height);
        int y1 = Math.Clamp((int)Math.Floor(region.Bottom), 0, height);
        if (x1 <= x0 || y1 <= y0)
        {
            return 0;
        }

        byte[] bufA = new byte[fbA.RowBytes * fbA.Size.Height];
        byte[] bufB = new byte[fbB.RowBytes * fbB.Size.Height];
        Marshal.Copy(fbA.Address, bufA, 0, bufA.Length);
        Marshal.Copy(fbB.Address, bufB, 0, bufB.Length);

        int diff = 0;
        for (int y = y0; y < y1; y++)
        {
            int rowA = y * fbA.RowBytes;
            int rowB = y * fbB.RowBytes;
            for (int x = x0; x < x1; x++)
            {
                if (BitConverter.ToUInt32(bufA, rowA + x * 4) != BitConverter.ToUInt32(bufB, rowB + x * 4))
                {
                    diff++;
                }
            }
        }

        return diff;
    }

    private TestHarness CreateHarness(bool withOutputDevices = false)
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        if (withOutputDevices)
        {
            fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            fakeOutput.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        }

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

        TestSettings.UseFullToolbarPlayAlong(settingsStore);
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: deviceManager.InputQueue,
            midiOutput: deviceManager.OutputMode == MidiOutputMode.None ? null : deviceManager.Output,
            settings: settingsStore.Load(),
            runHistoryStore: runHistoryStore,
            libraryService: libraryService);

        var vm = new MainViewModel(
            libraryService,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            new NullClickPlayer());

        return new TestHarness(clock, fakeInput, fakeOutput, deviceManager, vm);
    }

    private sealed class NullClickPlayer : IMetronomeClickPlayer
    {
        public void PlayClick(bool isDownbeat)
        {
        }
        public void Dispose()
        {
        }
    }

    private sealed class TestHarness(
        FakePracticeClock clock,
        FakeMidiInput fakeInput,
        FakeMidiOutput fakeOutput,
        MidiDeviceManager deviceManager,
        MainViewModel viewModel) : IDisposable
    {
        public FakePracticeClock Clock { get; } = clock;
        public FakeMidiInput FakeInput => fakeInput;
        public MidiDeviceManager DeviceManager { get; } = deviceManager;
        public MainViewModel ViewModel { get; } = viewModel;

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            fakeInput.Dispose();
            fakeOutput.Dispose();
        }
    }
}
