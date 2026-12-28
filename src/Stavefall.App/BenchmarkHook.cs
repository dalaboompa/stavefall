#if STAVEFALL_BENCHMARK_HOOK
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Models;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Storage.Streams;

namespace Stavefall.App;

internal static partial class BenchmarkHook
{
    internal static readonly string? DataDir = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_DATA_DIR"));
    internal static readonly bool IsStartupExitEnabled = string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_STARTUP_EXIT"), "1", StringComparison.Ordinal);
    internal static readonly string? Scenario = Normalize(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_SCENARIO"));
    internal static readonly string? TelemetryPath = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_TELEMETRY_PATH"));
    internal static readonly string? StoreScreenshotsDir = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_STORE_SCREENSHOTS_DIR"));
    internal static readonly bool TrackAnimationFrames =
        string.Equals(Scenario, "idle_library", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Scenario, "idle_practice", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Scenario, "live_playback", StringComparison.OrdinalIgnoreCase);

    private static long _mainEntryTimestamp, _animationFrameCount;
    private static double _initMs, _loadedMs, _firstFrameMs;
    private static bool _loadedFired, _firstFrameFired;
    private static int _startupExitScheduled, _startupExitFinished, _scenarioStarted;
    private static MainWindow? _startupWindow;

    internal static void RecordMainEntry(long timestamp) { if (IsStartupExitEnabled) { _mainEntryTimestamp = timestamp; } }
    internal static void RecordInitCompleted() { if (IsStartupExitEnabled) { _initMs = Stopwatch.GetElapsedTime(_mainEntryTimestamp).TotalMilliseconds; } }
    internal static void RecordWindowLoaded() { if (IsStartupExitEnabled) { _loadedMs = Stopwatch.GetElapsedTime(_mainEntryTimestamp).TotalMilliseconds; _loadedFired = true; TryFinishStartupExit(); } }
    internal static void IncrementAnimationFrameCount() => Interlocked.Increment(ref _animationFrameCount);

    internal static void OnWindowOpened(MainWindow window)
    {
        if (IsStartupExitEnabled && Interlocked.Exchange(ref _startupExitScheduled, 1) == 0)
        {
            _startupWindow = window;
            MainWindow.RequestNextFrame(() =>
            {
                _firstFrameMs = Stopwatch.GetElapsedTime(_mainEntryTimestamp).TotalMilliseconds;
                _firstFrameFired = true;
                TryFinishStartupExit();
            });
            return;
        }
        if (!string.IsNullOrEmpty(Scenario) && Interlocked.Exchange(ref _scenarioStarted, 1) == 0)
        {
            _ = RunScenarioAsync(window);
        }
    }

    private static void TryFinishStartupExit()
    {
        if (!_loadedFired || !_firstFrameFired || _startupWindow is null || Interlocked.Exchange(ref _startupExitFinished, 1) != 0)
        {
            return;
        }
        WriteTelemetry(w =>
        {
            w.WriteString("mode", "startup_exit");
            w.WriteNumber("pid", Environment.ProcessId);
            w.WriteNumber("init_ms", Math.Round(_initMs, 3));
            w.WriteNumber("loaded_ms", Math.Round(_loadedMs, 3));
            w.WriteNumber("first_frame_ms", Math.Round(_firstFrameMs, 3));
            w.WriteString("data_dir", DataDir ?? string.Empty);
        }, swallowErrors: true);
        MainWindow window = _startupWindow;
        _startupWindow = null;
        _ = window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, window.Close);
    }

    private static async Task RunScenarioAsync(MainWindow window)
    {
        try
        {
            await EnqueueIdleAsync(window.DispatcherQueue);
            if (string.Equals(Scenario, "idle_library", StringComparison.OrdinalIgnoreCase))
            {
                await RunIdleScenarioAsync(window, false);
            }
            else if (string.Equals(Scenario, "idle_practice", StringComparison.OrdinalIgnoreCase))
            {
                await RunIdleScenarioAsync(window, true);
            }
            else if (string.Equals(Scenario, "memory", StringComparison.OrdinalIgnoreCase))
            {
                await RunMemoryScenarioAsync(window);
            }
            else if (string.Equals(Scenario, "live_playback", StringComparison.OrdinalIgnoreCase))
            {
                await RunLivePlaybackScenarioAsync(window);
            }
            else if (string.Equals(Scenario, "store_screenshots", StringComparison.OrdinalIgnoreCase))
            {
                await RunStoreScreenshotsScenarioAsync(window);
            }
            else if (string.Equals(Scenario, "localized_store_showcase", StringComparison.OrdinalIgnoreCase))
            {
                await RunLocalizedStoreShowcaseScenarioAsync(window);
            }
        }
        catch (Exception ex)
        {
            WriteTelemetry(w => w.WriteString("error", ex.ToString()), swallowErrors: true);
        }
        finally
        {
            _ = window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, window.Close);
        }
    }

    private static async Task RunIdleScenarioAsync(MainWindow window, bool isPractice)
    {
        MainViewModel vm = window.ViewModel;
        if (isPractice && vm.Library.Songs.Count > 0)
        {
            await vm.Library.PracticeSongAsync(vm.Library.SelectedSong ?? vm.Library.Songs[0]);
        }
        await SettleFrameAndBackgroundAsync(window);
        const int settleMs = 3_000, measureMs = 12_000;
        await Task.Delay(settleMs);
        using Process proc = Process.GetCurrentProcess();
        BeginWindow(proc, out long f0, out TimeSpan c0, out long t0);
        await Task.Delay(measureMs);
        WriteTelemetry(w =>
        {
            w.WriteString("scenario", Scenario);
            w.WriteNumber("settle_ms", settleMs);
            WriteEndPerf(w, proc, f0, c0, t0, "idle_render_frames_per_sec");
            WriteMemoryObject(w, "memory", CaptureMemorySample());
        });
    }

    private static async Task RunLivePlaybackScenarioAsync(MainWindow window)
    {
        MainViewModel vm = window.ViewModel;
        await SettleFrameAndBackgroundAsync(window);
        LibrarySongItemViewModel denseItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount >= 1000) ?? vm.Library.Songs.LastOrDefault() ?? vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException("No songs available in Library for live_playback scenario.");
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await vm.Library.PracticeSongAsync(denseItem);
        var loadWait = Stopwatch.StartNew();
        while (loadWait.ElapsedMilliseconds < 5_000 && (!vm.Practice.HasLoadedSong || vm.Practice.CurrentQuantizedScore is null))
        {
            await Task.Delay(25);
        }
        await SettleFrameAndBackgroundAsync(window);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        vm.Engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        vm.Practice.CountInEnabled = false;
        vm.Practice.MetronomeEnabled = true;
        if (!vm.Practice.IsPlaying)
        {
            vm.Practice.TogglePlayPause();
        }
        const int settleMs = 1_500, measureMs = 3_000, stepMs = 1_000;
        await Task.Delay(settleMs);
        using Process proc = Process.GetCurrentProcess();
        BeginWindow(proc, out long f0, out TimeSpan c0, out long t0);
        long peakWs = proc.WorkingSet64, peakPriv = proc.PrivateMemorySize64;
        try
        {
            for (int elapsed = 0; elapsed < measureMs; elapsed += stepMs)
            {
                await Task.Delay(Math.Min(stepMs, measureMs - elapsed));
                proc.Refresh();
                peakWs = Math.Max(peakWs, proc.WorkingSet64);
                peakPriv = Math.Max(peakPriv, proc.PrivateMemorySize64);
            }
        }
        finally
        {
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }
        }
        WriteTelemetry(w =>
        {
            w.WriteString("scenario", "live_playback");
            w.WriteString("view_mode", "SplitView");
            w.WriteNumber("settle_ms", settleMs);
            WriteEndPerf(w, proc, f0, c0, t0, "live_render_frames_per_sec");
            MemorySample mem = CaptureMemorySample();
            peakWs = Math.Max(peakWs, mem.WorkingSetBytes);
            peakPriv = Math.Max(peakPriv, mem.PrivateBytes);
            w.WriteNumber("peak_working_set_bytes", peakWs);
            w.WriteNumber("peak_private_bytes", peakPriv);
            w.WriteNumber("memory_peak_working_set_mb", Math.Round(peakWs / 1048576.0, 3));
            w.WriteNumber("memory_peak_private_mb", Math.Round(peakPriv / 1048576.0, 3));
            WriteMemoryObject(w, "memory", mem);
        });
    }

    private static async Task RunMemoryScenarioAsync(MainWindow window)
    {
        MainViewModel vm = window.ViewModel;
        await SettleFrameAndBackgroundAsync(window);
        MemorySample idle = CaptureMemorySample(), sampleLoaded = idle, denseFalling = idle, denseSheet = idle, denseSplit = idle;
        LibrarySongItemViewModel? sampleItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount < 500) ?? vm.Library.Songs.FirstOrDefault();
        LibrarySongItemViewModel? denseItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount >= 1000) ?? vm.Library.Songs.LastOrDefault();
        async Task<MemorySample> SampleMode(LibrarySongItemViewModel song, PracticeViewMode mode, bool load)
        {
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, mode);
            if (load)
            {
                await vm.Library.PracticeSongAsync(song);
            }
            await SettleFrameAndBackgroundAsync(window);
            return CaptureMemorySample();
        }
        if (sampleItem is not null)
        {
            sampleLoaded = denseFalling = denseSheet = denseSplit = await SampleMode(sampleItem, PracticeViewMode.FallingNotes, true);
        }
        if (denseItem is not null)
        {
            denseFalling = await SampleMode(denseItem, PracticeViewMode.FallingNotes, true);
            denseSheet = await SampleMode(denseItem, PracticeViewMode.SheetMusic, false);
            denseSplit = await SampleMode(denseItem, PracticeViewMode.SplitView, false);
        }
        if (sampleItem is not null && denseItem is not null)
        {
            for (int i = 0; i < 10; i++)
            {
                await vm.Library.PracticeSongAsync(i % 2 == 0 ? sampleItem : denseItem);
                await SettleFrameAndBackgroundAsync(window);
            }
        }
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        await SettleFrameAndBackgroundAsync(window);
        MemorySample afterSwitches = CaptureMemorySample();
        WriteTelemetry(w =>
        {
            w.WriteString("scenario", "memory");
            WriteMemoryObject(w, "idle", idle);
            WriteMemoryObject(w, "sample_loaded", sampleLoaded);
            WriteMemoryObject(w, "dense_falling_notes", denseFalling);
            WriteMemoryObject(w, "dense_sheet_music", denseSheet);
            WriteMemoryObject(w, "dense_split_view", denseSplit);
            WriteMemoryObject(w, "after_10_switches", afterSwitches);
        });
    }

    private static async Task RunStoreScreenshotsScenarioAsync(MainWindow window)
    {
        string screenshotsDir = !string.IsNullOrWhiteSpace(StoreScreenshotsDir)
            ? StoreScreenshotsDir
            : throw new InvalidOperationException("STAVEFALL_STORE_SCREENSHOTS_DIR must be set for store_screenshots scenario.");

        Directory.CreateDirectory(screenshotsDir);
        if (window.Content is not FrameworkElement root)
        {
            throw new InvalidOperationException("MainWindow.Content is not a FrameworkElement.");
        }

        // Size the window to crisp 16:9 desktop proportions (1280x720 DIPs) before rendering at 1920x1080.
        await ResizeClientDipsAsync(window, root, 1280, 720);

        MainViewModel vm = window.ViewModel;
        LibrarySongItemViewModel libraryDisplaySong =
            vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException("No songs available in Library for store_screenshots scenario.");
        LibrarySongItemViewModel practiceSong =
            vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Minuet", StringComparison.OrdinalIgnoreCase))
            ?? vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Ode to Joy", StringComparison.OrdinalIgnoreCase))
            ?? libraryDisplaySong;
        LibrarySongItemViewModel musicXmlSong =
            vm.Library.Songs.FirstOrDefault(static s => s.Entry.FileName.EndsWith(".musicxml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No .musicxml song found in Library for store_screenshots scenario.");

        var navView = root.FindName("RootNavView") as NavigationView
            ?? throw new InvalidOperationException("RootNavView not found.");
        var inputButton = root.FindName("InputBadgeBorder") as Button
            ?? throw new InvalidOperationException("InputBadgeBorder not found.");
        FlyoutBase flyout = inputButton.Flyout
            ?? throw new InvalidOperationException("InputBadgeBorder.Flyout not found.");

        bool flyoutFallbackUsed = false;
        int capturedCount = 0;

        async Task CaptureDesktopAsync(string fileName, bool isDark)
        {
            await CaptureRootPngAsync(root, isDark, Path.Combine(screenshotsDir, fileName), 1920, 1080);
            capturedCount++;
        }

        // Ensure a clean, hardware-neutral connected badge when running screenshots without physical MIDI hardware attached.
        bool injectedDemoBadge = false;
        if (!vm.IsMidiInputConnected)
        {
            vm.IsMidiInputConnected = true;
            vm.IsPortBusy = false;
            vm.InputBadgeText = "Connected: Digital Piano (MIDI)";
            vm.InputBadgeToolTip = "Connected: Digital Piano (MIDI)";
            injectedDemoBadge = true;
        }

        // 1. Light & Dark Library view with 48 starter songs & seeded history
        await SetThemeAsync(window, root, isDark: false);
        vm.NavigateToLibraryCommand.Execute(null);
        vm.Library.SelectedSong = libraryDisplaySong;
        await WaitRenderFramesAsync(window, 3, 200);
        await CaptureDesktopAsync("01-library.png", isDark: false);

        // 7. Expanded NavigationView on Library (Light)
        navView.IsPaneOpen = true;
        await WaitRenderFramesAsync(window, 4, 300);
        await CaptureDesktopAsync("07-nav-expanded.png", isDark: false);
        navView.IsPaneOpen = false;
        await WaitRenderFramesAsync(window, 2, 100);

        // 8a. Title-bar MIDI/Audio Flyout open (Light)
        if (await CaptureFlyoutAsync(window, root, inputButton, flyout, isDark: false, Path.Combine(screenshotsDir, "08-midi-flyout.png"), 1920, 1080))
        {
            flyoutFallbackUsed = true;
        }
        capturedCount++;

        // 1b. Dark Library view
        await SetThemeAsync(window, root, isDark: true);
        await WaitRenderFramesAsync(window, 3, 200);
        await CaptureDesktopAsync("01-library-dark.png", isDark: true);

        // 8b. Title-bar MIDI/Audio Flyout open (Dark)
        if (await CaptureFlyoutAsync(window, root, inputButton, flyout, isDark: true, Path.Combine(screenshotsDir, "08-midi-flyout-dark.png"), 1920, 1080))
        {
            flyoutFallbackUsed = true;
        }
        capturedCount++;

        // 2. Dark & Light Falling Notes view mid-song with live graded combo, accuracy, and active keys
        await SetThemeAsync(window, root, isDark: true);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.FallingNotes);
        vm.Engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        vm.Practice.CountInEnabled = false;
        vm.Practice.ShowNoteNames = true;
        await vm.Library.PracticeSongAsync(practiceSong);
        vm.Practice.DismissAutoFingeringTip();
        await WaitRenderFramesAsync(window, 3, 150);
        int[] heldFallbackKeys = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
        try
        {
            await CaptureDesktopAsync("02-falling-notes.png", isDark: true);

            await SetThemeAsync(window, root, isDark: false);
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 3, 150);
            await CaptureDesktopAsync("02-falling-notes-light.png", isDark: false);
        }
        finally
        {
            ReleaseHeldVirtualKeys(vm, heldFallbackKeys);
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }
        }

        // 3. Light & Dark Split View (Sheet Music + Falling Notes) in Wait Mode
        await SetThemeAsync(window, root, isDark: false);
        await PrepareWaitModeWaitingChordAsync(window, vm);
        await CaptureDesktopAsync("03-wait-mode.png", isDark: false);
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.Stop();
        }

        await SetThemeAsync(window, root, isDark: true);
        await PrepareWaitModeWaitingChordAsync(window, vm);
        await CaptureDesktopAsync("03-wait-mode-dark.png", isDark: true);
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.Stop();
        }

        // 9. Practice Split View with More Options drawer open (Light)
        await SetThemeAsync(window, root, isDark: false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        vm.Practice.ShowAllPracticeControls = true;
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureDesktopAsync("09-practice-options.png", isDark: false);
        vm.Practice.ShowAllPracticeControls = false;
        await WaitRenderFramesAsync(window, 2, 100);

        // 4. Light & Dark Sheet Music view mid-song with live graded hit halos and active keys
        await SetThemeAsync(window, root, isDark: false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
        await WaitForQuantizedScoreAsync(vm);
        int[] heldSheetKeys = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
        try
        {
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 3, 200);
            await CaptureDesktopAsync("04-sheet-music.png", isDark: false);

            await SetThemeAsync(window, root, isDark: true);
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 3, 200);
            await CaptureDesktopAsync("04-sheet-music-dark.png", isDark: true);
        }
        finally
        {
            ReleaseHeldVirtualKeys(vm, heldSheetKeys);
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }
        }

        // 10. CalibrationDialog overlay (Light)
        await SetThemeAsync(window, root, isDark: false);
        vm.OpenCalibrationCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("10-calibration-dialog.png", isDark: false);
        vm.CloseCalibration();
        await WaitRenderFramesAsync(window, 2, 100);

        // 11. PostRunSummaryView overlay (Light)
        vm.PostRunSummary.LoadResult(BuildSampleSummaryResult(practiceSong));
        vm.IsPostRunSummaryOpen = true;
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("11-post-run-summary.png", isDark: false);
        vm.DismissPostRunSummary();
        await WaitRenderFramesAsync(window, 2, 100);

        // 12. ShortcutsHelpOverlay (Light)
        if (!vm.IsHelpOverlayOpen)
        {
            vm.ToggleHelpOverlayCommand.Execute(null);
        }
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("12-shortcuts-help.png", isDark: false);
        if (vm.IsHelpOverlayOpen)
        {
            vm.ToggleHelpOverlayCommand.Execute(null);
        }
        await WaitRenderFramesAsync(window, 2, 100);

        // 5. Light & Dark Progress view with multi-day history & accuracy chart
        await SetThemeAsync(window, root, isDark: false);
        vm.NavigateToProgressCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("05-progress.png", isDark: false);

        vm.NavigateToLibraryCommand.Execute(null);
        await SetThemeAsync(window, root, isDark: true);
        vm.NavigateToProgressCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("05-progress-dark.png", isDark: true);

        // 6. Light & Dark Settings view
        await SetThemeAsync(window, root, isDark: false);
        vm.NavigateToSettingsCommand.Execute(null);
        await WaitRenderFramesAsync(window, 3, 200);
        await CaptureDesktopAsync("06-settings.png", isDark: false);

        await SetThemeAsync(window, root, isDark: true);
        await WaitRenderFramesAsync(window, 3, 200);
        await CaptureDesktopAsync("06-settings-dark.png", isDark: true);

        // 19 & 20. Scrolled Settings sections (Language & Restore Backup / About) at 1280x720 DIPs, Light
        await SetThemeAsync(window, root, isDark: false);
        await WaitRenderFramesAsync(window, 4, 200);
        ScrollViewer settingsScroll = ResolveSettingsScrollViewer(root, out FrameworkElement settingsView);
        if (settingsScroll.ScrollableHeight <= 0)
        {
            await WaitRenderFramesAsync(window, 4, 200);
        }

        double langOffset = ComputeElementScrollOffset(settingsView, settingsScroll, "SettingsLanguageComboBox", leadSpaceDips: 160.0);
        settingsScroll.ChangeView(null, langOffset, null, disableAnimation: true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureDesktopAsync("19-settings-language.png", isDark: false);

        settingsScroll.ChangeView(null, settingsScroll.ScrollableHeight, null, disableAnimation: true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureDesktopAsync("20-settings-backup-about.png", isDark: false);

        settingsScroll.ChangeView(null, 0.0, null, disableAnimation: true);
        await WaitRenderFramesAsync(window, 3, 150);

        // 18. MusicXML 1-5 fingering rendering on grand staff (Light & Dark) at 1280x720 DIPs
        await SetThemeAsync(window, root, isDark: false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        await vm.Library.PracticeSongAsync(musicXmlSong);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("18-musicxml-fingering.png", isDark: false);

        await SetThemeAsync(window, root, isDark: true);
        vm.Practice.SeekToMs(0.0);
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("18-musicxml-fingering-dark.png", isDark: true);

        // 26. Auto Fingering in Split View with generated 1-5 fingerings on Sheet Music + Falling Notes (Light)
        await SetThemeAsync(window, root, isDark: false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        vm.Practice.CountInEnabled = false;
        vm.Practice.ShowNoteNames = true;
        vm.Practice.ShowFingerings = true;
        await vm.Library.PracticeSongAsync(practiceSong);
        vm.Practice.DismissAutoFingeringTip();
        await WaitForQuantizedScoreAsync(vm);
        await vm.Practice.QuickAutoFingeringAsync();
        if (!vm.Practice.HasActiveFingerings)
        {
            throw new InvalidOperationException("QuickAutoFingeringAsync did not populate fingerings for 26-auto-fingering.png.");
        }
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 5, 250);
        await CaptureDesktopAsync("26-auto-fingering.png", isDark: false);
        await vm.Practice.ClearFingeringsAsync();
        vm.Practice.DismissFingeringInfoBar();
        await WaitRenderFramesAsync(window, 2, 100);

        // 21-25. Arabic RTL (ar-SA) verification captures at 1280x720 DIPs, Light
        await SetThemeAsync(window, root, isDark: false);
        FrameworkElement layoutRoot = root.FindName("RootLayoutGrid") as FrameworkElement ?? root;
        LanguageOption arOption = vm.Settings.LanguageOptions.First(
            static o => string.Equals(o.Tag, "ar-SA", StringComparison.OrdinalIgnoreCase));
        LanguageOption enOption = vm.Settings.LanguageOptions.First(
            static o => string.Equals(o.Tag, "en-US", StringComparison.OrdinalIgnoreCase));

        vm.Settings.SelectedLanguage = arOption;
        for (int i = 0; i < 8 && (LocalizationService.Instance.CurrentFlowDirection != FlowDirection.RightToLeft || layoutRoot.FlowDirection != FlowDirection.RightToLeft); i++)
        {
            await WaitRenderFramesAsync(window, 2, 100);
        }
        if (LocalizationService.Instance.CurrentFlowDirection != FlowDirection.RightToLeft || layoutRoot.FlowDirection != FlowDirection.RightToLeft)
        {
            throw new InvalidOperationException("Failed to switch UI FlowDirection to RightToLeft for ar-SA screenshots.");
        }
        await WaitRenderFramesAsync(window, 4, 200);

        if (injectedDemoBadge)
        {
            vm.IsMidiInputConnected = true;
            vm.IsPortBusy = false;
            vm.InputBadgeText = LocalizationService.Format("ConnectedFormat", "Digital Piano (MIDI)");
            vm.InputBadgeToolTip = vm.InputBadgeText;
        }

        // 21. Arabic RTL Library
        vm.NavigateToLibraryCommand.Execute(null);
        vm.Library.SelectedSong = libraryDisplaySong;
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("21-rtl-library.png", isDark: false);

        // 22. Arabic RTL Practice Split View (Wait Mode)
        await vm.Library.PracticeSongAsync(practiceSong);
        await PrepareWaitModeWaitingChordAsync(window, vm);
        await CaptureDesktopAsync("22-rtl-practice-split.png", isDark: false);
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.Stop();
        }

        // 24. Arabic RTL PostRunSummary (re-call LoadResult after switching to ar-SA)
        vm.PostRunSummary.LoadResult(BuildSampleSummaryResult(practiceSong));
        vm.IsPostRunSummaryOpen = true;
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("24-rtl-post-run-summary.png", isDark: false);
        vm.DismissPostRunSummary();
        await WaitRenderFramesAsync(window, 2, 100);

        // 23. Arabic RTL Settings (Language selector + Restore Backup)
        vm.NavigateToSettingsCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 200);
        if (settingsScroll.ScrollableHeight <= 0)
        {
            await WaitRenderFramesAsync(window, 4, 200);
        }
        double rtlSettingsOffset = ComputeElementScrollOffset(settingsView, settingsScroll, "SettingsLanguageComboBox", leadSpaceDips: 60.0);
        settingsScroll.ChangeView(null, rtlSettingsOffset, null, disableAnimation: true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureDesktopAsync("23-rtl-settings.png", isDark: false);
        settingsScroll.ChangeView(null, 0.0, null, disableAnimation: true);
        await WaitRenderFramesAsync(window, 2, 100);

        // 25. Arabic RTL Progress
        vm.NavigateToProgressCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureDesktopAsync("25-rtl-progress.png", isDark: false);

        // Restore English (en-US) before narrow captures
        vm.Settings.SelectedLanguage = enOption;
        for (int i = 0; i < 8 && (LocalizationService.Instance.CurrentFlowDirection != FlowDirection.LeftToRight || layoutRoot.FlowDirection != FlowDirection.LeftToRight); i++)
        {
            await WaitRenderFramesAsync(window, 2, 100);
        }
        await WaitRenderFramesAsync(window, 3, 150);

        if (injectedDemoBadge)
        {
            vm.IsMidiInputConnected = true;
            vm.IsPortBusy = false;
            vm.InputBadgeText = LocalizationService.Format("ConnectedFormat", "Digital Piano (MIDI)");
            vm.InputBadgeToolTip = vm.InputBadgeText;
        }

        // C. Narrow / Responsive Window Widths (720x680 DIPs -> 1080x1020 px, Light)
        await SetThemeAsync(window, root, isDark: false);
        await ResizeClientDipsAsync(window, root, 720, 680);

        vm.NavigateToLibraryCommand.Execute(null);
        vm.Library.SelectedSong = practiceSong;
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureRootPngAsync(root, isDark: false, Path.Combine(screenshotsDir, "13-narrow-library.png"), 1080, 1020);
        capturedCount++;

        vm.NavigateToPracticeCommand.Execute(null);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        vm.Practice.ShowAllPracticeControls = true;
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureRootPngAsync(root, isDark: false, Path.Combine(screenshotsDir, "14-narrow-practice-options.png"), 1080, 1020);
        capturedCount++;
        vm.Practice.ShowAllPracticeControls = false;
        await WaitRenderFramesAsync(window, 2, 100);

        vm.NavigateToProgressCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 250);
        await CaptureRootPngAsync(root, isDark: false, Path.Combine(screenshotsDir, "15-narrow-progress.png"), 1080, 1020);
        capturedCount++;

        vm.NavigateToSettingsCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureRootPngAsync(root, isDark: false, Path.Combine(screenshotsDir, "16-narrow-settings.png"), 1080, 1020);
        capturedCount++;

        // Minimum-width Library capture (600x680 DIPs -> 900x1020 px, Light)
        await ResizeClientDipsAsync(window, root, 600, 680);
        vm.NavigateToLibraryCommand.Execute(null);
        vm.Library.SelectedSong = practiceSong;
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureRootPngAsync(root, isDark: false, Path.Combine(screenshotsDir, "17-narrow-min-library.png"), 900, 1020);
        capturedCount++;

        WriteTelemetry(w =>
        {
            w.WriteString("scenario", "store_screenshots");
            w.WriteNumber("captured_count", capturedCount);
            w.WriteBoolean("flyout_constrained_fallback_used", flyoutFallbackUsed);
        }, swallowErrors: true);
    }

    private static PracticeRunResult BuildSampleSummaryResult(LibrarySongItemViewModel song) => new(
        Id: "store-screenshot-run",
        SongId: song.Entry.Id,
        SongTitle: song.Entry.Title,
        CompletedUtc: DateTime.UtcNow,
        Mode: PracticeMode.PlayAlong,
        Hand: PracticeHand.Both,
        IsLoop: false,
        LoopStartBar: null,
        LoopEndBar: null,
        TempoPercent: 100,
        AccuracyPercent: 91.4,
        TotalExpectedNotes: 128,
        PerfectCount: 84,
        GoodCount: 24,
        OkCount: 9,
        MissCount: 11,
        WrongNoteCount: 4,
        MaxCombo: 38,
        BarMistakeCounts: new Dictionary<int, int> { [7] = 5, [12] = 3, [4] = 2, [15] = 1 });

    private static ScrollViewer ResolveSettingsScrollViewer(FrameworkElement root, out FrameworkElement settingsView)
    {
        settingsView = root.FindName("SettingsViewControl") as FrameworkElement
            ?? throw new InvalidOperationException("SettingsViewControl not found.");
        return settingsView.FindName("SettingsScrollViewer") as ScrollViewer
            ?? throw new InvalidOperationException("SettingsScrollViewer not found.");
    }

    private static double ComputeElementScrollOffset(
        FrameworkElement view,
        ScrollViewer scrollViewer,
        string elementName,
        double leadSpaceDips)
    {
        if (view.FindName(elementName) is FrameworkElement target && scrollViewer.Content is UIElement content)
        {
            Point pt = target.TransformToVisual(content).TransformPoint(new Point(0, 0));
            return Math.Clamp(pt.Y - leadSpaceDips, 0.0, scrollViewer.ScrollableHeight);
        }
        return scrollViewer.ScrollableHeight * 0.5;
    }

    private static async Task ResizeClientDipsAsync(MainWindow window, FrameworkElement root, int widthDips, int heightDips)
    {
        double scale = root.XamlRoot?.RasterizationScale ?? 1.0;
        if (!double.IsFinite(scale) || scale <= 0.1)
        {
            scale = 1.0;
        }
        window.AppWindow.ResizeClient(new SizeInt32((int)Math.Round(widthDips * scale), (int)Math.Round(heightDips * scale)));
        await WaitRenderFramesAsync(window, 4, 250);
    }

    private static async Task SetThemeAsync(MainWindow window, FrameworkElement root, bool isDark)
    {
        string targetTheme = isDark ? "Dark" : "Light";
        ElementTheme expectedElementTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;
        window.ViewModel.Settings.SelectedTheme = targetTheme;
        for (int i = 0; i < 6 && root.ActualTheme != expectedElementTheme; i++)
        {
            await SettleFrameAndBackgroundAsync(window);
        }
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 3, 150);
    }

    private static async Task<int[]> PrepareLiveMidSongPerformanceAsync(MainWindow window, MainViewModel vm, int chordsToPlay)
    {
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.Stop();
        }

        vm.Practice.SelectedMode = PracticeMode.Wait;
        vm.Practice.CountInEnabled = false;
        vm.Practice.TempoPercent = 150;
        vm.Practice.SeekToMs(0.0);
        if (!vm.Practice.IsPlaying)
        {
            vm.Practice.TogglePlayPause();
        }

        int[] lastTargets = [];
        for (int step = 0; step < chordsToPlay; step++)
        {
            var waitTimer = Stopwatch.StartNew();
            while (waitTimer.ElapsedMilliseconds < 2_500 && !vm.Practice.Engine.Snapshot.IsWaitingForChord)
            {
                window.PulseRenderLoop();
                await Task.Delay(16);
            }

            if (!vm.Practice.Engine.Snapshot.IsWaitingForChord)
            {
                break;
            }

            var targets = new List<int>(4);
            ReadOnlySpan<bool> targetMask = vm.Practice.Engine.Snapshot.WaitTargetKeys;
            for (int pitch = 0; pitch < targetMask.Length; pitch++)
            {
                if (targetMask[pitch])
                {
                    targets.Add(pitch);
                }
            }

            if (targets.Count == 0)
            {
                break;
            }

            lastTargets = [.. targets];
            foreach (int pitch in targets)
            {
                vm.Practice.HandleVirtualPianoKey(pitch, isPressed: true);
            }
            window.PulseRenderLoop();
            await Task.Delay(25);
            window.PulseRenderLoop();

            foreach (int pitch in targets)
            {
                vm.Practice.HandleVirtualPianoKey(pitch, isPressed: false);
            }
            window.PulseRenderLoop();
            await Task.Delay(16);
        }

        // Advance cleanly to the next chord onset so Bar 1–2 show graded halos while Bar 3–5 lie ahead.
        var nextWait = Stopwatch.StartNew();
        while (nextWait.ElapsedMilliseconds < 2_500 && !vm.Practice.Engine.Snapshot.IsWaitingForChord)
        {
            window.PulseRenderLoop();
            await Task.Delay(16);
        }

        var activeKeys = new List<int>(4);
        ReadOnlySpan<bool> activeMask = vm.Practice.Engine.Snapshot.WaitTargetKeys;
        for (int pitch = 0; pitch < activeMask.Length; pitch++)
        {
            if (activeMask[pitch])
            {
                activeKeys.Add(pitch);
            }
        }
        int[] keysToHold = activeKeys.Count > 0 ? [.. activeKeys] : lastTargets;

        // Switch display to Play Along at 100% tempo while keeping the live graded state and pressed keys visible.
        vm.Practice.TempoPercent = 100;
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        if (vm.Practice.IsPlaying)
        {
            // Pause briefly after switching mode only if needed; Wait -> PlayAlong stays active or pauses cleanly.
            vm.Practice.TogglePlayPause();
        }
        foreach (int pitch in keysToHold)
        {
            vm.Practice.HandleVirtualPianoKey(pitch, isPressed: true);
        }
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 3, 150);
        return keysToHold;
    }

    private static void ReleaseHeldVirtualKeys(MainViewModel vm, int[] pitches)
    {
        foreach (int pitch in pitches)
        {
            vm.Practice.HandleVirtualPianoKey(pitch, isPressed: false);
        }
    }

    private static async Task PrepareWaitModeWaitingChordAsync(MainWindow window, MainViewModel vm)
    {
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        vm.Practice.SelectedMode = PracticeMode.Wait;
        vm.Practice.CountInEnabled = false;
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        if (!vm.Practice.IsPlaying)
        {
            vm.Practice.TogglePlayPause();
        }
        var chordWait = Stopwatch.StartNew();
        while (chordWait.ElapsedMilliseconds < 2_500 && !vm.Practice.Engine.Snapshot.IsWaitingForChord)
        {
            window.PulseRenderLoop();
            await Task.Delay(30);
        }
        await WaitRenderFramesAsync(window, 3, 200);
    }

    private static async Task WaitForQuantizedScoreAsync(MainViewModel vm)
    {
        var scoreWait = Stopwatch.StartNew();
        while (scoreWait.ElapsedMilliseconds < 5_000 && vm.Practice.CurrentQuantizedScore is null)
        {
            await Task.Delay(25);
        }
    }

    private static async Task<bool> CaptureFlyoutAsync(
        MainWindow window,
        FrameworkElement root,
        Button inputButton,
        FlyoutBase flyout,
        bool isDark,
        string outputPath,
        int outW,
        int outH)
    {
        bool usedFallback = false;
        bool allowClose = false;
        void OnFlyoutClosing(FlyoutBase sender, FlyoutBaseClosingEventArgs args)
        {
            if (!allowClose)
            {
                args.Cancel = true;
            }
        }

        async Task HideAndWaitClosedAsync()
        {
            allowClose = true;
            if (!flyout.IsOpen)
            {
                return;
            }
            var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnClosed(object? s, object e) => closedTcs.TrySetResult();
            flyout.Closed += OnClosed;
            try
            {
                flyout.Hide();
                await Task.WhenAny(closedTcs.Task, Task.Delay(1_000));
            }
            finally
            {
                flyout.Closed -= OnClosed;
            }
            await WaitRenderFramesAsync(window, 2, 150);
        }

        flyout.Closing += OnFlyoutClosing;
        try
        {
            window.Activate();
            flyout.ShowAt(inputButton);
            bool openDirect = flyout.IsOpen;
            await WaitRenderFramesAsync(window, 4, 350);
            bool stillOpenDirect = flyout.IsOpen;
            PopupCaptureResult directResult = await CaptureRootPngAsync(root, isDark, outputPath, outW, outH);

            if (!directResult.AllPopupsRendered || directResult.RenderedPopupCount == 0)
            {
                await HideAndWaitClosedAsync();
                allowClose = false;
                bool originalConstrain = flyout.ShouldConstrainToRootBounds;
                try
                {
                    flyout.ShouldConstrainToRootBounds = true;
                    flyout.ShowAt(inputButton);
                    bool openConstrained = flyout.IsOpen;
                    await WaitRenderFramesAsync(window, 4, 350);
                    bool stillOpenConstrained = flyout.IsOpen;
                    PopupCaptureResult constrainedResult = await CaptureRootPngAsync(root, isDark, outputPath, outW, outH);
                    usedFallback = true;

                    if (!constrainedResult.AllPopupsRendered || constrainedResult.RenderedPopupCount == 0)
                    {
                        throw new InvalidOperationException(
                            $"Flyout popup failed to render for '{outputPath}'. " +
                            $"Direct(open={openDirect},stillOpen={stillOpenDirect},count={directResult.RenderedPopupCount},diag=[{directResult.Diagnostic}]) " +
                            $"Constrained(open={openConstrained},stillOpen={stillOpenConstrained},count={constrainedResult.RenderedPopupCount},diag=[{constrainedResult.Diagnostic}]).");
                    }
                }
                finally
                {
                    await HideAndWaitClosedAsync();
                    flyout.ShouldConstrainToRootBounds = originalConstrain;
                }
            }
            else
            {
                await HideAndWaitClosedAsync();
            }

            return usedFallback;
        }
        finally
        {
            flyout.Closing -= OnFlyoutClosing;
        }
    }

    private static async Task WaitRenderFramesAsync(MainWindow window, int frameCount, int extraDelayMs)
    {
        for (int i = 0; i < frameCount; i++)
        {
            await SettleFrameAndBackgroundAsync(window);
        }
        if (extraDelayMs > 0)
        {
            await Task.Delay(extraDelayMs);
            await SettleFrameAndBackgroundAsync(window);
        }
    }

    private static async Task<PopupCaptureResult> CaptureRootPngAsync(FrameworkElement root, bool isDark, string outputPath, int outW, int outH)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(root, outW, outH);
        IBuffer pixelBuffer = await rtb.GetPixelsAsync();
        byte[] bgra = pixelBuffer.ToArray();
        int srcW = rtb.PixelWidth;
        int srcH = rtb.PixelHeight;
        if (srcW <= 0 || srcH <= 0 || bgra.Length < srcW * srcH * 4)
        {
            throw new InvalidOperationException($"RenderTargetBitmap produced an empty image ({srcW}x{srcH}) for '{outputPath}'.");
        }

        bool allPopupsRendered = true;
        int renderedPopupCount = 0;
        var diagParts = new List<string>();
        var renderedPopups = new List<(byte[] Bgra, int Width, int Height, SKRect DestRect)>();

        if (root.XamlRoot is { } xamlRoot)
        {
            IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
            diagParts.Add($"openPopups={popups.Count}");
            double rootW = root.ActualWidth > 1.0 ? root.ActualWidth : outW / 1.5;
            double rootH = root.ActualHeight > 1.0 ? root.ActualHeight : outH / 1.5;
            double scaleX = outW / rootW;
            double scaleY = outH / rootH;

            for (int i = popups.Count - 1; i >= 0; i--)
            {
                Popup p = popups[i];
                diagParts.Add($"p[{i}](open={p.IsOpen},constrained={p.IsConstrainedToRootBounds},child={p.Child?.GetType().Name ?? "null"},w={(p.Child as FrameworkElement)?.ActualWidth ?? -1:F0},h={(p.Child as FrameworkElement)?.ActualHeight ?? -1:F0},off={p.HorizontalOffset:F0},{p.VerticalOffset:F0})");
                if (p is not { IsOpen: true, Child: FrameworkElement popupChild } popup
                    || popupChild.ActualWidth <= 0
                    || popupChild.ActualHeight <= 0)
                {
                    continue;
                }

                Point origin;
                if (popup.IsConstrainedToRootBounds)
                {
                    try
                    {
                        origin = popupChild.TransformToVisual(root).TransformPoint(new Point(0, 0));
                    }
                    catch (ArgumentException)
                    {
                        origin = new Point(popup.HorizontalOffset, popup.VerticalOffset);
                    }
                }
                else
                {
                    origin = new Point(popup.HorizontalOffset, popup.VerticalOffset);
                }

                int popTargetW = Math.Max(1, (int)Math.Round(popupChild.ActualWidth * scaleX));
                int popTargetH = Math.Max(1, (int)Math.Round(popupChild.ActualHeight * scaleY));

                try
                {
                    var candidates = new List<UIElement> { popupChild };
                    if (VisualTreeHelper.GetChildrenCount(popupChild) > 0
                        && VisualTreeHelper.GetChild(popupChild, 0) is UIElement templateRoot)
                    {
                        candidates.Add(templateRoot);
                    }
                    if (popupChild is ContentControl { Content: UIElement flyoutContent })
                    {
                        candidates.Add(flyoutContent);
                    }

                    byte[]? popBgra = null;
                    int popW = 0;
                    int popH = 0;
                    foreach (UIElement candidate in candidates)
                    {
                        var popRtb = new RenderTargetBitmap();
                        await popRtb.RenderAsync(candidate, popTargetW, popTargetH);
                        if (popRtb.PixelWidth > 0 && popRtb.PixelHeight > 0)
                        {
                            IBuffer popBuffer = await popRtb.GetPixelsAsync();
                            byte[] candidateBgra = popBuffer.ToArray();
                            if (candidateBgra.Length >= popRtb.PixelWidth * popRtb.PixelHeight * 4)
                            {
                                popBgra = candidateBgra;
                                popW = popRtb.PixelWidth;
                                popH = popRtb.PixelHeight;
                                diagParts.Add($"p[{i}].rendered={candidate.GetType().Name}({popW}x{popH},theme={popupChild.ActualTheme})");
                                break;
                            }
                        }
                        else
                        {
                            diagParts.Add($"p[{i}].empty({candidate.GetType().Name})");
                        }
                    }

                    if (popBgra is null)
                    {
                        allPopupsRendered = false;
                        continue;
                    }

                    var destRect = new SKRect(
                        (float)(origin.X * scaleX),
                        (float)(origin.Y * scaleY),
                        (float)(origin.X * scaleX + popTargetW),
                        (float)(origin.Y * scaleY + popTargetH));
                    renderedPopups.Add((popBgra, popW, popH, destRect));
                    renderedPopupCount++;
                }
                catch (Exception ex)
                {
                    diagParts.Add($"p[{i}].err={ex.GetType().Name}:{ex.Message}");
                    allPopupsRendered = false;
                }
            }
        }

        using var rawBitmap = new SKBitmap(new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(bgra, 0, rawBitmap.GetPixels(), srcW * srcH * 4);

        using SKImage rawImage = SKImage.FromBitmap(rawBitmap);
        using var outBitmap = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(outBitmap))
        {
            // Composite transparent MicaBackdrop regions onto the authentic Fluent 2 Mica base tint.
            canvas.Clear(isDark ? new SKColor(0xFF202020) : new SKColor(0xFFF3F3F3));
            canvas.DrawImage(rawImage, new SKRect(0f, 0f, outW, outH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));

            foreach ((byte[] popBgra, int popW, int popH, SKRect destRect) in renderedPopups)
            {
                using var popBitmap = new SKBitmap(new SKImageInfo(popW, popH, SKColorType.Bgra8888, SKAlphaType.Premul));
                Marshal.Copy(popBgra, 0, popBitmap.GetPixels(), popW * popH * 4);
                using SKImage popImage = SKImage.FromBitmap(popBitmap);
                canvas.DrawImage(popImage, destRect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            }
        }

        using SKImage image = SKImage.FromBitmap(outBitmap);
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream fs = File.Create(outputPath);
        png.SaveTo(fs);

        return new PopupCaptureResult(allPopupsRendered, renderedPopupCount, string.Join("; ", diagParts));
    }

    private readonly record struct PopupCaptureResult(bool AllPopupsRendered, int RenderedPopupCount, string Diagnostic);

    private static void BeginWindow(Process proc, out long f0, out TimeSpan c0, out long t0)
    {
        proc.Refresh();
        f0 = Interlocked.Read(ref _animationFrameCount);
        c0 = proc.TotalProcessorTime;
        t0 = Stopwatch.GetTimestamp();
    }

    private static void WriteEndPerf(Utf8JsonWriter w, Process proc, long f0, TimeSpan c0, long t0, string fpsKey)
    {
        proc.Refresh();
        long fDelta = Math.Max(0L, Interlocked.Read(ref _animationFrameCount) - f0);
        double wallMs = Stopwatch.GetElapsedTime(t0, Stopwatch.GetTimestamp()).TotalMilliseconds;
        double cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - c0).TotalMilliseconds);
        w.WriteNumber("window_ms", Math.Round(wallMs, 3));
        w.WriteNumber("cpu_delta_ms", Math.Round(cpuMs, 3));
        w.WriteNumber("system_cpu_percent", Math.Round(wallMs > 0.0 ? (cpuMs / (wallMs * Environment.ProcessorCount)) * 100.0 : 0.0, 4));
        w.WriteNumber("core_cpu_percent", Math.Round(wallMs > 0.0 ? (cpuMs / wallMs) * 100.0 : 0.0, 4));
        w.WriteNumber("frame_count", fDelta);
        w.WriteNumber(fpsKey, Math.Round(wallMs > 0.0 ? fDelta / (wallMs / 1000.0) : 0.0, 4));
    }

    private static ViewModeOption FindViewMode(PracticeViewModel p, PracticeViewMode mode) =>
        p.AvailableViewModes.FirstOrDefault(m => m.Mode == mode) ?? p.AvailableViewModes[0];

    private static async Task SettleFrameAndBackgroundAsync(MainWindow window)
    {
        window.PulseRenderLoop();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MainWindow.RequestNextFrame(() => tcs.TrySetResult());
        await Task.WhenAny(tcs.Task, Task.Delay(2_000));
        await EnqueueIdleAsync(window.DispatcherQueue);
    }

    private static Task EnqueueIdleAsync(DispatcherQueue queue)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = queue.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult());
        return tcs.Task;
    }

    private static MemorySample CaptureMemorySample()
    {
        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        return new(proc.WorkingSet64, proc.PrivateMemorySize64, GC.GetTotalMemory(false), GC.GetTotalMemory(true), GC.GetGCMemoryInfo().HeapSizeBytes);
    }

    private static void WriteMemoryObject(Utf8JsonWriter w, string name, MemorySample s)
    {
        const double mb = 1024.0 * 1024.0;
        w.WriteStartObject(name);
        w.WriteNumber("working_set_bytes", s.WorkingSetBytes);
        w.WriteNumber("private_bytes", s.PrivateBytes);
        w.WriteNumber("managed_heap_bytes", s.ManagedHeapBytes);
        w.WriteNumber("managed_live_bytes", s.ManagedLiveBytes);
        w.WriteNumber("gc_heap_size_bytes", s.GcHeapSizeBytes);
        w.WriteNumber("memory_working_set_mb", Math.Round(s.WorkingSetBytes / mb, 3));
        w.WriteNumber("memory_private_mb", Math.Round(s.PrivateBytes / mb, 3));
        w.WriteNumber("memory_managed_heap_mb", Math.Round(s.ManagedHeapBytes / mb, 3));
        w.WriteNumber("memory_managed_live_mb", Math.Round(s.ManagedLiveBytes / mb, 3));
        w.WriteNumber("memory_gc_heap_size_mb", Math.Round(s.GcHeapSizeBytes / mb, 3));
        w.WriteEndObject();
    }

    private static void WriteTelemetry(Action<Utf8JsonWriter> writeBody, bool swallowErrors = false)
    {
        if (string.IsNullOrEmpty(TelemetryPath))
        {
            return;
        }
        try
        {
            if (Path.GetDirectoryName(TelemetryPath) is { Length: > 0 } parent)
            {
                Directory.CreateDirectory(parent);
            }
            using FileStream fs = File.Create(TelemetryPath);
            using var writer = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writeBody(writer);
            writer.WriteEndObject();
            writer.Flush();
        }
        catch when (swallowErrors) { }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? NormalizePath(string? value) => string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
    private readonly record struct MemorySample(long WorkingSetBytes, long PrivateBytes, long ManagedHeapBytes, long ManagedLiveBytes, long GcHeapSizeBytes);
}
#endif
