using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.App.Views;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class M4TouchUiaOskTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M4TouchUiaOskTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m4", Guid.NewGuid().ToString("N"));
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
    public void TouchKeyboardService_HeadlessOrNullTopLevel_ReturnsFalseSafelyAndHelperIsIdempotent()
    {
        UiaAccessibilityHelper.EnsureInitialized();
        UiaAccessibilityHelper.EnsureInitialized();

        Assert.False(TouchKeyboardService.TryShow(null));
        Assert.False(TouchKeyboardService.CanAttemptNativeInvocation(null, out IntPtr nullHwnd));
        Assert.Equal(IntPtr.Zero, nullHwnd);

        var headlessWindow = new Window { Width = 400, Height = 300 };
        headlessWindow.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(TouchKeyboardService.CanAttemptNativeInvocation(headlessWindow, out IntPtr headlessHwnd));
            Assert.Equal(IntPtr.Zero, headlessHwnd);
            Assert.False(TouchKeyboardService.TryShow(headlessWindow));
        }
        finally
        {
            headlessWindow.Close();
        }
    }

    [AvaloniaFact]
    public void UiaAccessibilityHelper_NumericUpDown_PropagatesNameAndKeepsSpinnersEnabledAtMinMax()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;

        var window = new MainWindow { DataContext = harness.ViewModel, Width = 1280, Height = 720 };
        window.Show();
        try
        {
            SyncHeadlessFrame(window);

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            string[] practiceNumericIds =
            [
                "LoopStartInput",
                "LoopEndInput",
                "SpeedTrainerStartInput",
                "SpeedTrainerThresholdInput"
            ];

            foreach (string id in practiceNumericIds)
            {
                var nud = practiceView.FindControl<NumericUpDown>(id)!;
                Assert.True(nud.ShowButtonSpinner);
                TextBox? partTextBox = nud.GetVisualDescendants()
                    .OfType<TextBox>()
                    .FirstOrDefault(tb => string.Equals(tb.Name, "PART_TextBox", StringComparison.Ordinal));
                Assert.NotNull(partTextBox);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(partTextBox!)));

                List<RepeatButton> spinners = nud.GetVisualDescendants()
                    .OfType<RepeatButton>()
                    .Where(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled)
                    .ToList();
                Assert.Equal(2, spinners.Count);
                Assert.All(spinners, b =>
                {
                    Assert.True(b.Bounds.Width >= 39.5 && b.Bounds.Height >= 39.5,
                        $"{id} spinner {b.Name} below 40x40: {b.Bounds.Size}");
                    Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(b)));
                });
            }

            // Touch-tap LoopStartInput focuses PART_TextBox and suppresses KeyboardInputRouter shortcuts
            var loopStart = practiceView.FindControl<NumericUpDown>("LoopStartInput")!;
            using var touch = new HeadlessTouchInjector();
            touch.TapControl(window, loopStart);
            Dispatcher.UIThread.RunJobs();
            Assert.True(KeyboardInputRouter.IsTextInputFocused(window.FocusManager?.GetFocusedElement()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TopTimelineControl_TouchTapVsMoveVsHold_DistinguishesSeekFromLoopAndCleansOnDetach()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        var timeline = new TopTimelineControl { Height = 40 };
        timeline.SetEngine(engine);

        var seeks = new List<double>();
        var loops = new List<(int Start, int End)>();
        timeline.SeekRequested += ms => seeks.Add(ms);
        timeline.LoopRangeSelected += (s, e) => loops.Add((s, e));

        var window = new Window { Width = 800, Height = 60, Content = timeline };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var _ = window.CaptureRenderedFrame();

            using var touch = new HeadlessTouchInjector();

            // 1. Short touch tap defers seek until release (0 seeks on press, 1 seek on release)
            long tapId = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(400, 20), tapId);
            Assert.Empty(seeks);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(400, 20), tapId);
            Assert.Single(seeks);
            Assert.Empty(loops);

            // 2. Touch move > 8 DIPs before 400 ms enters seek scrub without loop selection
            seeks.Clear();
            long dragId = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(200, 20), dragId);
            touch.Send(window, RawPointerEventType.TouchUpdate, new Point(220, 20), dragId);
            Assert.Single(seeks);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(260, 20), dragId);
            Assert.Empty(loops);

            // 3. Touch hold >= 400 ms promotes to loop selection and selects bar range
            long holdId = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(160, 20), holdId);
            RunHoldFrame(450);
            touch.Send(window, RawPointerEventType.TouchUpdate, new Point(480, 20), holdId);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(480, 20), holdId);
            Assert.Single(loops);
            Assert.True(loops[0].Start < loops[0].End);

            // 4. Detach mid-hold resets gesture state cleanly without firing LoopRangeSelected
            loops.Clear();
            long detachId = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(160, 20), detachId);
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            RunHoldFrame(450);
            window.Content = timeline;
            Dispatcher.UIThread.RunJobs();
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(480, 20), detachId);
            Assert.Empty(loops);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FallingNotesControl_TouchKeysAndGlissando_ZeroAllocDrawFrameAndCleanRelease()
    {
        var falling = new FallingNotesControl
        {
            Width = 1040,
            Height = 400,
            IsDarkTheme = false,
            ShowNoteNames = true
        };

        var events = new List<(int Pitch, bool Pressed)>();
        falling.PianoKeyTouched += (p, pressed) => events.Add((p, pressed));

        var window = new Window { Width = 1040, Height = 400, Content = falling };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var _ = window.CaptureRenderedFrame();

            float kbHeight = Math.Clamp(400f * 0.22f, 88f, 140f);
            float hitLineY = 400f - kbHeight;
            float whiteW = 1040f / 52f;
            int c4WhiteIdx = 23; // A0..B0 (2) + 3 octaves (21) = 23

            // Black key C#4 (61) sits around the border between C4 (23) and D4 (24) in the upper 62%
            Point cSharpPoint = new((c4WhiteIdx + 1) * whiteW, hitLineY + kbHeight * 0.25);
            Point c4Point = new((c4WhiteIdx + 0.5) * whiteW, hitLineY + kbHeight * 0.80);
            Point d4Point = new((c4WhiteIdx + 1.5) * whiteW, hitLineY + kbHeight * 0.80);

            Assert.Equal(61, falling.HitTestPianoKey(cSharpPoint));
            Assert.Equal(60, falling.HitTestPianoKey(c4Point));
            Assert.Equal(62, falling.HitTestPianoKey(d4Point));
            Assert.Equal(-1, falling.HitTestPianoKey(new Point(500, 10))); // Above hit line

            using var touch = new HeadlessTouchInjector();
            long pointerId = touch.NextId();

            // Press C4 -> glissando to D4 -> check zero-alloc DrawFrame while pressed -> hide releases D4
            touch.Send(window, RawPointerEventType.TouchBegin, c4Point, pointerId);
            Assert.Contains((60, true), events);

            touch.Send(window, RawPointerEventType.TouchUpdate, d4Point, pointerId);
            Assert.Contains((60, false), events);
            Assert.Contains((62, true), events);

            using var surface = SKSurface.Create(new SKImageInfo(1040, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            falling.DrawFrame(surface!.Canvas, 1040f, 400f);
            long before = GC.GetAllocatedBytesForCurrentThread();
            falling.DrawFrame(surface.Canvas, 1040f, 400f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

            // Hiding control releases active touch key cleanly
            falling.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((62, false), events);

            // Release pointer after hide does not emit duplicate release
            int countBeforeEnd = events.Count;
            touch.Send(window, RawPointerEventType.TouchEnd, d4Point, pointerId);
            Assert.Equal(countBeforeEnd, events.Count);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SheetMusicControl_TouchPanAndPinchZoom_ZeroRebuildsAndZeroAllocDrawFrame()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.NotifyScoreChanged(score);

        var window = new Window { Width = 1000, Height = 300, Content = sheet };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var _ = window.CaptureRenderedFrame();

            using var surface = SKSurface.Create(new SKImageInfo(1000, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            sheet.DrawFrame(surface!.Canvas, 1000f, 300f);

            int rebuildsAfterWarmup = sheet.LayoutRebuildCountForTest;
            int chunksAfterWarmup = sheet.ChunkCacheRebuildCountForTest;

            using var touch = new HeadlessTouchInjector();

            // 1. Single-finger horizontal pan
            long panId = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(700, 150), panId);
            touch.Send(window, RawPointerEventType.TouchUpdate, new Point(450, 150), panId);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(450, 150), panId);
            Assert.True(sheet.ManualScrollOffsetXForTest > 0f);

            // 2. Two-finger pinch zoom
            long p1 = touch.NextId();
            long p2 = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(460, 150), p1);
            touch.Send(window, RawPointerEventType.TouchBegin, new Point(540, 150), p2);
            touch.Send(window, RawPointerEventType.TouchUpdate, new Point(400, 150), p1);
            touch.Send(window, RawPointerEventType.TouchUpdate, new Point(600, 150), p2);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(400, 150), p1);
            touch.Send(window, RawPointerEventType.TouchEnd, new Point(600, 150), p2);
            Assert.True(sheet.UserZoomForTest > 1.2f && sheet.UserZoomForTest <= 2.25f);

            sheet.DrawFrame(surface.Canvas, 1000f, 300f);
            long before = GC.GetAllocatedBytesForCurrentThread();
            sheet.DrawFrame(surface.Canvas, 1000f, 300f);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(rebuildsAfterWarmup, sheet.LayoutRebuildCountForTest);
            Assert.Equal(chunksAfterWarmup, sheet.ChunkCacheRebuildCountForTest);

            sheet.ResetUserPan();
            Assert.Equal(0f, sheet.ManualScrollOffsetXForTest);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SettingsResponsiveStacking_AndShortcutsHelpOverlayHeightBreakpoint_WorkCorrectly()
    {
        using var harness = CreateHarness();
        var window = new MainWindow { DataContext = harness.ViewModel, Width = 640, Height = 720 };
        window.Show();
        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = window.FindControl<UserControl>("SettingsWorkspace")!;
            var timingGrid = settingsView.FindControl<Grid>("SettingsTimingWindowsGrid")!;
            var okStack = settingsView.FindControl<StackPanel>("SettingsOkStack")!;
            Assert.Equal(2, timingGrid.ColumnDefinitions.Count);
            Assert.Equal(1, Grid.GetRow(okStack));

            // Expand to 1024x640 -> restores 3-column timing window layout
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(3, timingGrid.ColumnDefinitions.Count);
            Assert.Equal(0, Grid.GetRow(okStack));

            // HelpOverlay at 1024x640 stacks vertically and produces vertical overflow
            harness.ViewModel.ToggleHelpOverlayCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var helpOverlay = window.FindControl<UserControl>("HelpOverlay")!;
            var helpScroll = helpOverlay.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(helpScroll.IsScrollInertiaEnabled);
            Assert.True(helpScroll.IsSet(ScrollViewer.IsScrollInertiaEnabledProperty));
            Assert.True(helpScroll.ScrollBarMaximum.Y > 0.0);

            // Resize to 1280x720 -> 2-column layout without vertical overflow
            window.Width = 1280;
            window.Height = 720;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(0.0, helpScroll.ScrollBarMaximum.Y);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void UiaAccessibilityHelper_NumericUpDownTouchTap_InvokesTouchKeyboardOnceAndSkipsSteppersAndMouse()
    {
        using var harness = CreateHarness();
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([samplePath]));
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        var window = new MainWindow { DataContext = harness.ViewModel, Width = 1280, Height = 720 };
        int windowTryShowCount = 0;
        void OnTryShow(TopLevel? tl)
        {
            if (ReferenceEquals(tl, window))
            {
                windowTryShowCount++;
            }
        }

        TouchKeyboardService.TryShowInvoked += OnTryShow;
        window.Show();
        try
        {
            SyncHeadlessFrame(window);

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var loopStart = practiceView.FindControl<NumericUpDown>("LoopStartInput")!;
            TextBox partTextBox = loopStart.GetVisualDescendants()
                .OfType<TextBox>()
                .First(tb => string.Equals(tb.Name, "PART_TextBox", StringComparison.Ordinal));
            RepeatButton increaseBtn = loopStart.GetVisualDescendants()
                .OfType<RepeatButton>()
                .First(b => string.Equals(b.Name, "PART_IncreaseButton", StringComparison.Ordinal));
            RepeatButton decreaseBtn = loopStart.GetVisualDescendants()
                .OfType<RepeatButton>()
                .First(b => string.Equals(b.Name, "PART_DecreaseButton", StringComparison.Ordinal));

            using var touch = new HeadlessTouchInjector();

            // 1. Touch tap on NumericUpDown PART_TextBox fires TryShow exactly 1 time (never 2)
            windowTryShowCount = 0;
            touch.TapControl(window, partTextBox);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, windowTryShowCount);
            Assert.True(KeyboardInputRouter.IsTextInputFocused(window.FocusManager?.GetFocusedElement()));

            // 2. Touch taps on PART_IncreaseButton and PART_DecreaseButton fire TryShow 0 times
            windowTryShowCount = 0;
            touch.TapControl(window, increaseBtn);
            touch.TapControl(window, decreaseBtn);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, windowTryShowCount);

            // 3. Mouse click on PART_TextBox fires TryShow 0 times
            windowTryShowCount = 0;
            Point tbOrigin = partTextBox.TranslatePoint(new Point(0, 0), window)!.Value;
            Point tbCenter = new(tbOrigin.X + partTextBox.Bounds.Width * 0.5, tbOrigin.Y + partTextBox.Bounds.Height * 0.5);
            window.MouseDown(tbCenter, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(tbCenter, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, windowTryShowCount);

            // 4. Touch tap on non-button, non-TextBox area of NumericUpDown (ShowButtonSpinner=False with margin/padding)
            var paddedNud = new NumericUpDown
            {
                Width = 180,
                Height = 44,
                ShowButtonSpinner = false,
                Padding = new Thickness(16, 0),
                Value = 5
            };
            var standaloneTextBox = new TextBox { Width = 180, Height = 44, Text = "abc" };
            var probeWindow = new Window
            {
                Width = 300,
                Height = 200,
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children = { paddedNud, standaloneTextBox }
                }
            };
            int probeCount = 0;
            void OnProbeTryShow(TopLevel? tl)
            {
                if (ReferenceEquals(tl, probeWindow))
                {
                    probeCount++;
                }
            }

            TouchKeyboardService.TryShowInvoked += OnProbeTryShow;
            probeWindow.Show();
            try
            {
                SyncHeadlessFrame(probeWindow);

                TextBox paddedPart = paddedNud.GetVisualDescendants().OfType<TextBox>().First();
                paddedPart.Margin = new Thickness(24, 0);
                SyncHeadlessFrame(probeWindow);

                Point nudOrigin = paddedNud.TranslatePoint(new Point(0, 0), probeWindow)!.Value;
                Point nudEdgePoint = new(nudOrigin.X + 4, nudOrigin.Y + paddedNud.Bounds.Height * 0.5);
                long edgeId = touch.NextId();
                touch.Send(probeWindow, RawPointerEventType.TouchBegin, nudEdgePoint, edgeId);
                touch.Send(probeWindow, RawPointerEventType.TouchEnd, nudEdgePoint, edgeId);
                Assert.Equal(1, probeCount);
                Assert.True(KeyboardInputRouter.IsTextInputFocused(probeWindow.FocusManager?.GetFocusedElement()));

                probeCount = 0;
                touch.TapControl(probeWindow, standaloneTextBox);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, probeCount);
            }
            finally
            {
                TouchKeyboardService.TryShowInvoked -= OnProbeTryShow;
                probeWindow.Close();
            }
        }
        finally
        {
            TouchKeyboardService.TryShowInvoked -= OnTryShow;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FallingNotesControl_AncestorHideOrDisable_ReleasesAllActiveTouchKeys()
    {
        var falling = new FallingNotesControl
        {
            Width = 1040,
            Height = 400,
            IsDarkTheme = false,
            ShowNoteNames = true
        };

        var events = new List<(int Pitch, bool Pressed)>();
        falling.PianoKeyTouched += (p, pressed) => events.Add((p, pressed));

        var ancestorBorder = new Border { Child = falling };
        var ancestorGrid = new Grid { Children = { ancestorBorder } };

        var window = new Window { Width = 1040, Height = 400, Content = ancestorGrid };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            using var _ = window.CaptureRenderedFrame();

            float kbHeight = Math.Clamp(400f * 0.22f, 88f, 140f);
            float hitLineY = 400f - kbHeight;
            float whiteW = 1040f / 52f;
            int c4WhiteIdx = 23;
            Point c4Point = new((c4WhiteIdx + 0.5) * whiteW, hitLineY + kbHeight * 0.80);
            Point e4Point = new((c4WhiteIdx + 2.5) * whiteW, hitLineY + kbHeight * 0.80);
            Point d4Point = new((c4WhiteIdx + 1.5) * whiteW, hitLineY + kbHeight * 0.80);

            using var touch = new HeadlessTouchInjector();

            // 1. Ancestor Border.IsVisible = false releases all multi-touch keys immediately
            long p1 = touch.NextId();
            long p2 = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, c4Point, p1);
            touch.Send(window, RawPointerEventType.TouchBegin, e4Point, p2);
            Assert.Contains((60, true), events);
            Assert.Contains((64, true), events);

            events.Clear();
            ancestorBorder.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((60, false), events);
            Assert.Contains((64, false), events);

            // Releasing pointers after ancestor hide emits no duplicate releases
            int afterHideCount = events.Count;
            touch.Send(window, RawPointerEventType.TouchEnd, c4Point, p1);
            touch.Send(window, RawPointerEventType.TouchEnd, e4Point, p2);
            Assert.Equal(afterHideCount, events.Count);

            // 2. Ancestor Grid.IsEnabled = false (e.g. MainShellGrid disabled on modal open) releases all keys
            ancestorBorder.IsVisible = true;
            SyncHeadlessFrame(window);

            events.Clear();
            long p3 = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, d4Point, p3);
            Assert.Contains((62, true), events);

            ancestorGrid.IsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((62, false), events);
            touch.Send(window, RawPointerEventType.TouchEnd, d4Point, p3);

            // 3. Direct FallingNotesControl.IsEnabled = false releases all keys
            ancestorGrid.IsEnabled = true;
            SyncHeadlessFrame(window);

            events.Clear();
            long p4 = touch.NextId();
            touch.Send(window, RawPointerEventType.TouchBegin, c4Point, p4);
            Assert.Contains((60, true), events);

            falling.IsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains((60, false), events);
            touch.Send(window, RawPointerEventType.TouchEnd, c4Point, p4);
        }
        finally
        {
            window.Close();
        }
    }

    private static void SyncHeadlessFrame(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        using (window.CaptureRenderedFrame())
        {
        }
        Dispatcher.UIThread.RunJobs();
        using (window.CaptureRenderedFrame())
        {
        }
    }

    private static void RunHoldFrame(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(ms), DispatcherPriority.Input, (_, _) => frame.Continue = false);
        timer.Start();
        try
        {
            Dispatcher.UIThread.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }

        Dispatcher.UIThread.RunJobs();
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

        return new TestHarness(fakeInput, fakeOutput, deviceManager, vm);
    }

    private sealed class HeadlessTouchInjector : IDisposable
    {
        private static readonly ConstructorInfo TouchDeviceCtor =
            typeof(TouchDevice).GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null)!;

        private static readonly ConstructorInfo RawTouchCtor =
            typeof(RawTouchEventArgs).GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                [typeof(IInputDevice), typeof(ulong), typeof(IInputRoot), typeof(RawPointerEventType), typeof(Point), typeof(RawInputModifiers), typeof(long)],
                null)!;

        private readonly object _touchDevice = TouchDeviceCtor.Invoke(null);
        private ulong _timestamp = 100;
        private long _nextId = 1;

        public long NextId() => _nextId++;

        public void TapControl(Window window, Control control)
        {
            Point origin = control.TranslatePoint(new Point(0, 0), window)!.Value;
            Point center = new(origin.X + control.Bounds.Width * 0.5, origin.Y + control.Bounds.Height * 0.5);
            long id = NextId();
            Send(window, RawPointerEventType.TouchBegin, center, id);
            Send(window, RawPointerEventType.TouchEnd, center, id);
        }

        public void Send(Window window, RawPointerEventType type, Point pt, long pointerId)
        {
            object impl = window.PlatformImpl!;
            PropertyInfo inputProp = impl.GetType().GetProperty("Input", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            var handler = (Action<RawInputEventArgs>)inputProp.GetValue(impl)!;
            _timestamp += 10;
            var args = (RawInputEventArgs)RawTouchCtor.Invoke([_touchDevice, _timestamp, (IInputRoot)window, type, pt, RawInputModifiers.None, pointerId]);
            handler(args);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            (_touchDevice as IDisposable)?.Dispose();
        }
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
        MainViewModel viewModel) : IDisposable
    {
        public MainViewModel ViewModel { get; } = viewModel;

        public void Dispose()
        {
            ViewModel.Dispose();
            deviceManager.Dispose();
            fakeInput.Dispose();
            fakeOutput.Dispose();
        }
    }
}
