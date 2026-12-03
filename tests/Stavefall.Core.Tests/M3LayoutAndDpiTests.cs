using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class M3LayoutAndDpiTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M3LayoutAndDpiTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m3", Guid.NewGuid().ToString("N"));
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

    [AvaloniaFact]
    public void MainWindow_CompactNavCollapseAndRestore_PreservesNameScopeAndDimensions()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel };
        window.Show();

        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var shellGrid = window.FindControl<Grid>("MainShellGrid")!;
            var navPane = window.FindControl<Border>("NavigationPane")!;
            Assert.Equal(176.0, shellGrid.ColumnDefinitions[0].Width.Value);
            Assert.DoesNotContain("compact-nav", shellGrid.Classes);

            // Shrink to Windows Snap 50/50 width (< 900 DIPs) -> rail collapses to 56 DIPs
            window.Width = 640;
            window.Height = 720;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Contains("compact-nav", shellGrid.Classes);
            Assert.Equal(56.0, shellGrid.ColumnDefinitions[0].Width.Value);
            Assert.True(navPane.Bounds.Width <= 57.0);

            // Switch tabs while compact and verify dynamic workspace registration in NameScope
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.NotNull(window.FindControl<UserControl>("SettingsWorkspace"));

            // Expand back to >= 900 DIPs -> rail restores to 176 DIPs
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.DoesNotContain("compact-nav", shellGrid.Classes);
            Assert.Equal(176.0, shellGrid.ColumnDefinitions[0].Width.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SkiaControls_AtFractional15xDpi_RenderWithZeroSteadyStateAllocations()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        var timeline = new TopTimelineControl { IsDarkTheme = false };
        timeline.SetEngine(engine);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = false };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var chart = new AccuracyChartControl { IsDarkTheme = false };
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 91.0, 10, 9, 0, 1, 0, 0, 9, new Dictionary<int, int>())
            ],
            91.0);

        const float scale = 1.5f;
        using var surface = SKSurface.Create(new SKImageInfo(1600, 500, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;
        canvas.Scale(scale, scale);

        // Warm up at fractional 1.5x DPI
        falling.DrawFrame(canvas, 824.3f, 218.7f);
        timeline.DrawFrame(canvas, 712.3f, 38.0f);
        sheet.DrawFrame(canvas, 824.3f, 178.7f);
        chart.DrawFrame(canvas, 620.3f, 220.7f);

        long fBefore = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(canvas, 824.3f, 218.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fBefore);

        long tBefore = GC.GetAllocatedBytesForCurrentThread();
        timeline.DrawFrame(canvas, 712.3f, 38.0f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - tBefore);

        long sBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 824.3f, 178.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sBefore);

        long cBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 620.3f, 220.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - cBefore);
    }

    [AvaloniaFact]
    public void SheetMusicControl_HeightSweepBelowAndAbove600_TriggersZeroLayoutRebuilds()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1920, 1200, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        sheet.DrawFrame(surface.Canvas, 1280f, 160f);
        int rebuildsAfterWarmup = sheet.LayoutRebuildCountForTest;
        int chunkRebuildsAfterWarmup = sheet.ChunkCacheRebuildCountForTest;

        for (int h = 161; h <= 180; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1280f, h);
        }

        for (int h = 721; h <= 740; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1280f, h);
        }

        for (int h = 1081; h <= 1100; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1920f, h);
        }

        Assert.Equal(rebuildsAfterWarmup, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunkRebuildsAfterWarmup, sheet.ChunkCacheRebuildCountForTest);
    }

    [AvaloniaFact]
    public void SplitView_1024x640_ZeroBottomClippingAndAllSevenWhiteKeyLabelsVisible()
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
            harness.FakeOutput.Devices.Clear();
            harness.DeviceManager.RefreshDevices();
            harness.ViewModel.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            harness.ViewModel.SelectedTheme = "Light";
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.SplitView);
            harness.ViewModel.Practice.ShowNoteNames = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.True(harness.ViewModel.HasOutputWarning);

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var rootGrid = practiceView.FindControl<Grid>("PracticeRootGrid")!;
            var row1Border = (Border)rootGrid.Children[1];
            var row2Border = practiceView.FindControl<Border>("PracticeCanvasHostBorder")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Assert.True(row1Border.Bounds.Height <= 138.0, $"PracticeView Row 1 height {row1Border.Bounds.Height:F1} > 138.0");

            Rect row2Rect = GetRectInWindow(row2Border, window);
            Rect sheetRect = GetRectInWindow(sheetCanvas, window);
            Rect fallingRect = GetRectInWindow(fallingCanvas, window);

            Assert.True(sheetRect.Height >= 152.0, $"SheetMusicCanvas height {sheetRect.Height:F1} < 152.0");
            Assert.True(fallingRect.Height >= 192.0, $"FallingNotesCanvas height {fallingRect.Height:F1} < 192.0");
            Assert.True(
                fallingRect.Bottom <= row2Rect.Bottom + 0.5,
                $"FallingNotesCanvas bottom {fallingRect.Bottom:F1} overflowed Row2Border bottom {row2Rect.Bottom:F1}.");

            using WriteableBitmap? withNamesSplit = window.CaptureRenderedFrame();
            Assert.NotNull(withNamesSplit);

            harness.ViewModel.Practice.ShowNoteNames = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using WriteableBitmap? withoutNamesSplit = window.CaptureRenderedFrame();
            Assert.NotNull(withoutNamesSplit);

            int[] middleOctaveWhitePitches = [60, 62, 64, 65, 67, 69, 71];
            int labeledSplitCount = 0;
            foreach (int pitch in middleOctaveWhitePitches)
            {
                Rect keyRect = GetWhiteKeyRectInWindow(fallingCanvas, window, GetWhiteKeyIndex(pitch));
                if (CountDifferingPixels(withNamesSplit!, withoutNamesSplit!, keyRect) >= 4)
                {
                    labeledSplitCount++;
                }
            }

            Assert.Equal(7, labeledSplitCount);

            // Also confirm FallingNotes mode at 1024x640 renders 7/7 white-key labels with zero bottom clipping
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.FallingNotes);
            harness.ViewModel.Practice.ShowNoteNames = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Rect fallingOnlyRect = GetRectInWindow(fallingCanvas, window);
            Assert.True(fallingOnlyRect.Bottom <= row2Rect.Bottom + 0.5);

            using WriteableBitmap? withNamesFalling = window.CaptureRenderedFrame();
            Assert.NotNull(withNamesFalling);

            harness.ViewModel.Practice.ShowNoteNames = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using WriteableBitmap? withoutNamesFalling = window.CaptureRenderedFrame();
            Assert.NotNull(withoutNamesFalling);

            int labeledFallingCount = 0;
            foreach (int pitch in middleOctaveWhitePitches)
            {
                Rect keyRect = GetWhiteKeyRectInWindow(fallingCanvas, window, GetWhiteKeyIndex(pitch));
                if (CountDifferingPixels(withNamesFalling!, withoutNamesFalling!, keyRect) >= 4)
                {
                    labeledFallingCount++;
                }
            }

            Assert.Equal(7, labeledFallingCount);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void MinWindowSize_600x520_ProgressViewZeroOverlapAndSplitViewZeroBottomClipping()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        string songId = harness.ViewModel.Library.Songs[0].Id;
        DateTime baseUtc = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 12; i++)
        {
            harness.RunHistoryStore.RecordRun(new PracticeRunResult(
                $"seed-{i}",
                songId,
                "Simple Two Hands",
                baseUtc.AddMinutes(i * 5),
                PracticeMode.PlayAlong,
                PracticeHand.Both,
                false,
                null,
                null,
                100,
                85.0 + (i % 10),
                20,
                15,
                3,
                1,
                1,
                0,
                12,
                new Dictionary<int, int>()));
        }

        var window = new MainWindow
        {
            DataContext = harness.ViewModel,
            Width = 600,
            Height = 520
        };
        window.Show();

        try
        {
            Assert.Equal(600.0, window.MinWidth);
            Assert.Equal(520.0, window.MinHeight);

            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var progressView = window.FindControl<UserControl>("ProgressWorkspace")!;
            var pageScroll = progressView.FindControl<ScrollViewer>("ProgressPageScrollViewer")!;
            var accuracyChart = progressView.FindControl<AccuracyChartControl>("AccuracyChart")!;
            var historyList = progressView.FindControl<ListBox>("ProgressHistoryListBox")!;
            var kpiCards = new[]
            {
                progressView.FindControl<Border>("ProgressKpiCard0")!,
                progressView.FindControl<Border>("ProgressKpiCard1")!,
                progressView.FindControl<Border>("ProgressKpiCard2")!,
                progressView.FindControl<Border>("ProgressKpiCard3")!,
                progressView.FindControl<Border>("ProgressKpiCard4")!
            };

            Assert.Equal(ScrollBarVisibility.Auto, pageScroll.VerticalScrollBarVisibility);

            Rect[] kpiRects = kpiCards.Select(c => GetRectInWindow(c, window)).ToArray();
            Rect chartRect = GetRectInWindow(accuracyChart, window);
            Rect chartCardRect = GetRectInWindow((Control)accuracyChart.Parent!.Parent!, window);
            Rect historyCardRect = GetRectInWindow((Control)historyList.Parent!.Parent!, window);

            for (int i = 0; i < kpiRects.Length; i++)
            {
                for (int j = i + 1; j < kpiRects.Length; j++)
                {
                    Rect kpiOverlap = kpiRects[i].Intersect(kpiRects[j]);
                    Assert.False(kpiOverlap.Width > 0.5 && kpiOverlap.Height > 0.5,
                        $"KPI cards {i} and {j} overlapped by {kpiOverlap}.");
                }

                Rect chartOverlap = kpiRects[i].Intersect(chartCardRect);
                Assert.False(chartOverlap.Width > 0.5 && chartOverlap.Height > 0.5,
                    $"ProgressKpiCard{i} ({kpiRects[i]}) overlapped AccuracyChart card ({chartCardRect}) by {chartOverlap}.");

                Rect directChartOverlap = kpiRects[i].Intersect(chartRect);
                Assert.False(directChartOverlap.Width > 0.5 && directChartOverlap.Height > 0.5,
                    $"ProgressKpiCard{i} ({kpiRects[i]}) overlapped AccuracyChart ({chartRect}) by {directChartOverlap}.");
            }

            Rect chartHistoryOverlap = chartCardRect.Intersect(historyCardRect);
            Assert.False(chartHistoryOverlap.Width > 0.5 && chartHistoryOverlap.Height > 0.5,
                $"AccuracyChart card ({chartCardRect}) overlapped RunHistory card ({historyCardRect}) by {chartHistoryOverlap}.");

            // Switch to Practice SplitView at 600x520 and confirm zero parent-border overflow clipping
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            harness.ViewModel.Practice.SelectedViewMode = harness.ViewModel.Practice.AvailableViewModes
                .First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var row2Border = practiceView.FindControl<Border>("PracticeCanvasHostBorder")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Rect row2Rect = GetRectInWindow(row2Border, window);
            Rect sheetRect = GetRectInWindow(sheetCanvas, window);
            Rect fallingRect = GetRectInWindow(fallingCanvas, window);

            Assert.True(sheetRect.Height > 0 && fallingRect.Height > 0);
            Assert.True(
                sheetRect.Bottom <= row2Rect.Bottom + 0.5,
                $"SheetMusicCanvas bottom {sheetRect.Bottom:F1} overflowed Row2Border bottom {row2Rect.Bottom:F1} at 600x520.");
            Assert.True(
                fallingRect.Bottom <= row2Rect.Bottom + 0.5,
                $"FallingNotesCanvas bottom {fallingRect.Bottom:F1} overflowed Row2Border bottom {row2Rect.Bottom:F1} at 600x520.");
        }
        finally
        {
            window.Close();
        }
    }

    private static Rect GetRectInWindow(Control control, Window window)
    {
        Point? origin = control.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(origin);
        return new Rect(origin!.Value, control.Bounds.Size);
    }

    private static int GetWhiteKeyIndex(int pitch)
    {
        int count = 0;
        for (int p = 21; p < pitch; p++)
        {
            int pc = p % 12;
            if (pc is 0 or 2 or 4 or 5 or 7 or 9 or 11)
            {
                count++;
            }
        }

        return count;
    }

    private static Rect GetWhiteKeyRectInWindow(FallingNotesControl fallingCanvas, Window window, int whiteKeyIndex)
    {
        Rect canvasRect = GetRectInWindow(fallingCanvas, window);
        double kbHeight = Math.Clamp(canvasRect.Height * 0.22, 88.0, 140.0);
        double whiteW = canvasRect.Width / 52.0;
        return new Rect(
            canvasRect.X + whiteKeyIndex * whiteW + 1.5,
            canvasRect.Bottom - kbHeight + 1.5,
            Math.Max(1.0, whiteW - 3.0),
            Math.Max(1.0, kbHeight - 3.0));
    }

    private static int CountDifferingPixels(WriteableBitmap a, WriteableBitmap b, Rect region)
    {
        using ILockedFramebuffer fbA = a.Lock();
        using ILockedFramebuffer fbB = b.Lock();
        int width = Math.Min(fbA.Size.Width, fbB.Size.Width);
        int height = Math.Min(fbA.Size.Height, fbB.Size.Height);
        int x0 = Math.Clamp((int)Math.Floor(region.X), 0, width);
        int x1 = Math.Clamp((int)Math.Ceiling(region.Right), 0, width);
        int y0 = Math.Clamp((int)Math.Floor(region.Y), 0, height);
        int y1 = Math.Clamp((int)Math.Ceiling(region.Bottom), 0, height);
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
                int offA = rowA + x * 4;
                int offB = rowB + x * 4;
                if (bufA[offA] != bufB[offB] ||
                    bufA[offA + 1] != bufB[offB + 1] ||
                    bufA[offA + 2] != bufB[offB + 2])
                {
                    diff++;
                }
            }
        }

        return diff;
    }

    private TestHarness CreateHarness()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);

        var fakeInput = new FakeMidiInput();
        var fakeOutput = new FakeMidiOutput();
        fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland Digital Piano", true));
        fakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland Digital Piano", true));

        var deviceManager = new MidiDeviceManager(
            fakeInput,
            fakeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);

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

        return new TestHarness(fakeInput, fakeOutput, deviceManager, runHistoryStore, vm);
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
        FakeMidiInput fakeInput,
        FakeMidiOutput fakeOutput,
        MidiDeviceManager deviceManager,
        RunHistoryStore runHistoryStore,
        MainViewModel viewModel) : IDisposable
    {
        public FakeMidiOutput FakeOutput { get; } = fakeOutput;
        public MidiDeviceManager DeviceManager { get; } = deviceManager;
        public RunHistoryStore RunHistoryStore { get; } = runHistoryStore;
        public MainViewModel ViewModel { get; } = viewModel;

        public void Dispose()
        {
            ViewModel.Dispose();
            DeviceManager.Dispose();
            fakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
