#if STAVEFALL_BENCHMARK_HOOK
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Windows.Input;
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
    private const string DemoConnectedDeviceName = "Digital Piano (MIDI)";

    internal static readonly string? DataDir = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_DATA_DIR"));
    internal static readonly bool IsStartupExitEnabled = string.Equals(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_STARTUP_EXIT"), "1", StringComparison.Ordinal);
    internal static readonly string? Scenario = Normalize(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_SCENARIO"));
    internal static readonly string? TelemetryPath = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_BENCHMARK_TELEMETRY_PATH"));
    internal static readonly string? StoreScreenshotsDir = NormalizePath(Environment.GetEnvironmentVariable("STAVEFALL_STORE_SCREENSHOTS_DIR"));
    internal static readonly bool TrackAnimationFrames = Scenario is not null
        && (Scenario.Equals("idle_library", StringComparison.OrdinalIgnoreCase)
            || Scenario.Equals("idle_practice", StringComparison.OrdinalIgnoreCase)
            || Scenario.Equals("live_playback", StringComparison.OrdinalIgnoreCase));

    private static long _mainEntryTimestamp;
    private static long _animationFrameCount;
    private static double _loadedMs;
    private static double _firstFrameMs;
    private static bool _loadedFired;
    private static bool _firstFrameFired;
    private static int _startupExitScheduled;
    private static int _startupExitFinished;
    private static int _scenarioStarted;
    private static MainWindow? _startupWindow;

    internal static void RecordMainEntry(long timestamp)
    {
        if (IsStartupExitEnabled)
        {
            _mainEntryTimestamp = timestamp;
        }
    }

    internal static void RecordWindowLoaded()
    {
        if (IsStartupExitEnabled)
        {
            _loadedMs = Stopwatch.GetElapsedTime(_mainEntryTimestamp).TotalMilliseconds;
            _loadedFired = true;
            TryFinishStartupExit();
        }
    }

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
            w.WriteNumber("init_ms", 0.0);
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
            await (Scenario?.ToLowerInvariant() switch
            {
                "idle_library" => RunIdleScenarioAsync(window, false),
                "idle_practice" => RunIdleScenarioAsync(window, true),
                "memory" => RunMemoryScenarioAsync(window),
                "live_playback" => RunLivePlaybackScenarioAsync(window),
                "store_screenshots" => RunStoreScreenshotsScenarioAsync(window),
                "localized_store_showcase" => RunLocalizedStoreShowcaseScenarioAsync(window),
                _ => Task.CompletedTask
            });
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
        await Task.Delay(3_000);
        using Process proc = Process.GetCurrentProcess();
        BeginWindow(proc, out long f0, out TimeSpan c0, out long t0);
        await Task.Delay(12_000);
        WriteTelemetry(w =>
        {
            w.WriteString("scenario", Scenario);
            w.WriteNumber("settle_ms", 3_000);
            WriteEndPerf(w, proc, f0, c0, t0, "idle_render_frames_per_sec");
            WriteMemoryObject(w, "memory", CaptureMemorySample());
        });
    }

    private static async Task RunLivePlaybackScenarioAsync(MainWindow window)
    {
        MainViewModel vm = window.ViewModel;
        await SettleFrameAndBackgroundAsync(window);
        LibrarySongItemViewModel denseItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount >= 1000)
            ?? vm.Library.Songs.LastOrDefault()
            ?? vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException("No songs available in Library for live_playback scenario.");
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await vm.Library.PracticeSongAsync(denseItem);
        await WaitForQuantizedScoreAsync(vm, requireLoadedSong: true);
        await SettleFrameAndBackgroundAsync(window);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        vm.Engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        vm.Practice.CountInEnabled = false;
        vm.Practice.MetronomeEnabled = true;
        if (!vm.Practice.IsPlaying)
        {
            vm.Practice.TogglePlayPause();
        }
        await Task.Delay(1_500);
        using Process proc = Process.GetCurrentProcess();
        BeginWindow(proc, out long f0, out TimeSpan c0, out long t0);
        long peakWs = proc.WorkingSet64;
        long peakPriv = proc.PrivateMemorySize64;
        try
        {
            for (int elapsed = 0; elapsed < 3_000; elapsed += 1_000)
            {
                await Task.Delay(Math.Min(1_000, 3_000 - elapsed));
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
            w.WriteNumber("settle_ms", 1_500);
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
        MemorySample idle = CaptureMemorySample();
        MemorySample sampleLoaded = idle;
        MemorySample denseFalling = idle;
        MemorySample denseSheet = idle;
        MemorySample denseSplit = idle;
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
        string dir = RequireScreenshotsDir("store_screenshots");
        if (window.Content is not FrameworkElement root)
        {
            throw new InvalidOperationException("MainWindow.Content is not a FrameworkElement.");
        }
        await ResizeClientDipsAsync(window, root, 1280, 720);

        MainViewModel vm = window.ViewModel;
        (LibrarySongItemViewModel libSong, LibrarySongItemViewModel practiceSong, LibrarySongItemViewModel xmlSong) = ResolveShowcaseSongs(vm, "store_screenshots");
        var navView = root.FindName("RootNavView") as NavigationView ?? throw new InvalidOperationException("RootNavView not found.");
        var inputBtn = root.FindName("InputBadgeBorder") as Button ?? throw new InvalidOperationException("InputBadgeBorder not found.");
        FlyoutBase flyout = inputBtn.Flyout ?? throw new InvalidOperationException("InputBadgeBorder.Flyout not found.");
        FrameworkElement layoutRoot = root.FindName("RootLayoutGrid") as FrameworkElement ?? root;

        bool flyoutFallbackUsed = false;
        int capturedCount = 0;
        async Task CaptureAsync(string file, bool isDark, int w = 1920, int h = 1080)
        {
            await CaptureRootPngAsync(root, isDark, Path.Combine(dir, file), w, h);
            capturedCount++;
        }

        async Task CaptureTabAsync(ICommand navCmd, string file, bool isDark, int delayMs = 220, int w = 1920, int h = 1080)
        {
            navCmd.Execute(null);
            await WaitRenderFramesAsync(window, 4, delayMs);
            await CaptureAsync(file, isDark, w, h);
        }

        async Task CaptureToggledAsync(Action open, Action close, string file, int delayMs = 250, int w = 1920, int h = 1080)
        {
            open();
            await WaitRenderFramesAsync(window, 4, delayMs);
            await CaptureAsync(file, false, w, h);
            close();
            await WaitRenderFramesAsync(window, 2, 100);
        }

        bool useDemoBadge = !vm.IsMidiInputConnected;
        if (useDemoBadge)
        {
            ApplyDemoMidiBadge(vm, localized: false);
        }

        // Library, Nav expanded, MIDI Flyout (Light & Dark)
        await SetThemeAsync(window, root, false);
        vm.Library.SelectedSong = libSong;
        await CaptureTabAsync(vm.NavigateToLibraryCommand, "01-library.png", false, 200);
        await CaptureToggledAsync(() => navView.IsPaneOpen = true, () => navView.IsPaneOpen = false, "07-nav-expanded.png", 300);
        flyoutFallbackUsed |= await CaptureFlyoutAsync(window, root, inputBtn, flyout, false, Path.Combine(dir, "08-midi-flyout.png"), 1920, 1080);
        capturedCount++;
        await SetThemeAsync(window, root, true);
        await CaptureAsync("01-library-dark.png", true);
        flyoutFallbackUsed |= await CaptureFlyoutAsync(window, root, inputBtn, flyout, true, Path.Combine(dir, "08-midi-flyout-dark.png"), 1920, 1080);
        capturedCount++;

        // Falling Notes, Wait Mode, Practice Options, Sheet Music
        await CaptureFallingNotesAsync(window, root, practiceSong, (f, d) => CaptureAsync(f, d), alsoLight: true);
        await CaptureWaitModeAsync(window, root, "03-wait-mode.png", false, (f, d) => CaptureAsync(f, d));
        await CaptureWaitModeAsync(window, root, "03-wait-mode-dark.png", true, (f, d) => CaptureAsync(f, d));

        await SetThemeAsync(window, root, false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        await CaptureToggledAsync(() => vm.Practice.ShowAllPracticeControls = true, () => vm.Practice.ShowAllPracticeControls = false, "09-practice-options.png", 200);
        await CaptureSheetMusicAsync(window, root, (f, d) => CaptureAsync(f, d), alsoDark: true);

        // Modal Overlays: Calibration, PostRunSummary, Shortcuts Help
        await SetThemeAsync(window, root, false);
        await CaptureToggledAsync(() => vm.OpenCalibrationCommand.Execute(null), vm.CloseCalibration, "10-calibration-dialog.png");
        await CapturePostRunSummaryAsync(window, vm, practiceSong, (f, d) => CaptureAsync(f, d));
        await CaptureToggledAsync(() =>
        {
            if (!vm.IsHelpOverlayOpen)
            {
                vm.ToggleHelpOverlayCommand.Execute(null);
            }
        }, () =>
        {
            if (vm.IsHelpOverlayOpen)
            {
                vm.ToggleHelpOverlayCommand.Execute(null);
            }
        }, "12-shortcuts-help.png");

        // Progress & Settings (Light, Dark, scrolled)
        await SetThemeAsync(window, root, false);
        await CaptureTabAsync(vm.NavigateToProgressCommand, "05-progress.png", false, 250);
        vm.NavigateToLibraryCommand.Execute(null);
        await SetThemeAsync(window, root, true);
        await CaptureTabAsync(vm.NavigateToProgressCommand, "05-progress-dark.png", true, 250);

        await SetThemeAsync(window, root, false);
        await CaptureTabAsync(vm.NavigateToSettingsCommand, "06-settings.png", false, 200);
        await SetThemeAsync(window, root, true);
        await CaptureAsync("06-settings-dark.png", true);
        await SetThemeAsync(window, root, false);

        (ScrollViewer settingsScroll, FrameworkElement settingsView) = await EnsureScrollableSettingsAsync(window, root);
        settingsScroll.ChangeView(null, ComputeElementScrollOffset(settingsView, settingsScroll, "SettingsLanguageComboBox", 160.0), null, true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureAsync("19-settings-language.png", false);
        settingsScroll.ChangeView(null, settingsScroll.ScrollableHeight, null, true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureAsync("20-settings-backup-about.png", false);
        settingsScroll.ChangeView(null, 0.0, null, true);
        await WaitRenderFramesAsync(window, 3, 150);

        // MusicXML & Auto Fingering
        await CaptureMusicXmlFingeringAsync(window, root, xmlSong, (f, d) => CaptureAsync(f, d), alsoDark: true);
        await CaptureAutoFingeringAsync(window, root, practiceSong, (f, d) => CaptureAsync(f, d), "26-auto-fingering.png");

        // Arabic RTL (ar-SA)
        await SetThemeAsync(window, root, false);
        await SwitchLanguageAsync(window, vm, layoutRoot, "ar-SA", isRtl: true, useDemoBadge);
        vm.Library.SelectedSong = libSong;
        await CaptureTabAsync(vm.NavigateToLibraryCommand, "21-rtl-library.png", false, 250);
        await vm.Library.PracticeSongAsync(practiceSong);
        await CaptureWaitModeAsync(window, root, "22-rtl-practice-split.png", false, (f, d) => CaptureAsync(f, d));
        await CapturePostRunSummaryAsync(window, vm, practiceSong, (f, d) => CaptureAsync(f, d), "24-rtl-post-run-summary.png");

        vm.NavigateToSettingsCommand.Execute(null);
        await WaitRenderFramesAsync(window, 4, 200);
        _ = await EnsureScrollableSettingsAsync(window, root);
        settingsScroll.ChangeView(null, ComputeElementScrollOffset(settingsView, settingsScroll, "SettingsLanguageComboBox", 60.0), null, true);
        await WaitRenderFramesAsync(window, 4, 200);
        await CaptureAsync("23-rtl-settings.png", false);
        settingsScroll.ChangeView(null, 0.0, null, true);
        await WaitRenderFramesAsync(window, 2, 100);
        await CaptureTabAsync(vm.NavigateToProgressCommand, "25-rtl-progress.png", false, 250);

        // Restore English + Narrow/Responsive captures (13-17)
        await SwitchLanguageAsync(window, vm, layoutRoot, "en-US", isRtl: false, useDemoBadge);
        await SetThemeAsync(window, root, false);
        await ResizeClientDipsAsync(window, root, 720, 680);
        vm.Library.SelectedSong = practiceSong;
        await CaptureTabAsync(vm.NavigateToLibraryCommand, "13-narrow-library.png", false, 200, 1080, 1020);
        vm.NavigateToPracticeCommand.Execute(null);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        await CaptureToggledAsync(() => vm.Practice.ShowAllPracticeControls = true, () => vm.Practice.ShowAllPracticeControls = false, "14-narrow-practice-options.png", 250, 1080, 1020);
        await CaptureTabAsync(vm.NavigateToProgressCommand, "15-narrow-progress.png", false, 250, 1080, 1020);
        await CaptureTabAsync(vm.NavigateToSettingsCommand, "16-narrow-settings.png", false, 200, 1080, 1020);

        await ResizeClientDipsAsync(window, root, 600, 680);
        vm.Library.SelectedSong = practiceSong;
        await CaptureTabAsync(vm.NavigateToLibraryCommand, "17-narrow-min-library.png", false, 200, 900, 1020);

        WriteTelemetry(w =>
        {
            w.WriteString("scenario", "store_screenshots");
            w.WriteNumber("captured_count", capturedCount);
            w.WriteBoolean("flyout_constrained_fallback_used", flyoutFallbackUsed);
        }, swallowErrors: true);
    }

    private static string RequireScreenshotsDir(string scenarioName)
    {
        if (string.IsNullOrWhiteSpace(StoreScreenshotsDir))
        {
            throw new InvalidOperationException($"STAVEFALL_STORE_SCREENSHOTS_DIR must be set for {scenarioName} scenario.");
        }
        Directory.CreateDirectory(StoreScreenshotsDir);
        return StoreScreenshotsDir;
    }

    private static (LibrarySongItemViewModel LibrarySong, LibrarySongItemViewModel PracticeSong, LibrarySongItemViewModel MusicXmlSong)
        ResolveShowcaseSongs(MainViewModel vm, string scenarioName)
    {
        LibrarySongItemViewModel lib = vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException($"No songs available in Library for {scenarioName} scenario.");
        LibrarySongItemViewModel practice = vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Minuet", StringComparison.OrdinalIgnoreCase))
            ?? vm.Library.Songs.FirstOrDefault(static s => s.Entry.Title.Contains("Ode to Joy", StringComparison.OrdinalIgnoreCase))
            ?? lib;
        LibrarySongItemViewModel xml = vm.Library.Songs.FirstOrDefault(static s => s.Entry.FileName.EndsWith(".musicxml", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No .musicxml song found in Library for {scenarioName} scenario.");
        return (lib, practice, xml);
    }

    private static void ApplyDemoMidiBadge(MainViewModel vm, bool localized)
    {
        vm.IsMidiInputConnected = true;
        vm.IsPortBusy = false;
        string text = localized ? LocalizationService.Format("ConnectedFormat", DemoConnectedDeviceName) : $"Connected: {DemoConnectedDeviceName}";
        vm.InputBadgeText = vm.InputBadgeToolTip = text;
    }

    private static async Task CaptureFallingNotesAsync(MainWindow window, FrameworkElement root, LibrarySongItemViewModel song, Func<string, bool, Task> capture, bool alsoLight)
    {
        MainViewModel vm = window.ViewModel;
        await SetThemeAsync(window, root, true);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.FallingNotes);
        vm.Engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 0);
        vm.Practice.CountInEnabled = false;
        vm.Practice.ShowNoteNames = true;
        await vm.Library.PracticeSongAsync(song);
        vm.Practice.DismissAutoFingeringTip();
        await WaitRenderFramesAsync(window, 3, 150);
        int[] held = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
        try
        {
            await capture("02-falling-notes.png", true);
            if (alsoLight)
            {
                await SetThemeAsync(window, root, false);
                window.PulseRenderLoop();
                await WaitRenderFramesAsync(window, 3, 150);
                await capture("02-falling-notes-light.png", false);
            }
        }
        finally
        {
            ReleaseHeldVirtualKeys(vm, held);
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }
        }
    }

    private static async Task CaptureWaitModeAsync(MainWindow window, FrameworkElement root, string fileName, bool isDark, Func<string, bool, Task> capture)
    {
        MainViewModel vm = window.ViewModel;
        await SetThemeAsync(window, root, isDark);
        await PrepareWaitModeWaitingChordAsync(window, vm);
        await capture(fileName, isDark);
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.Stop();
        }
    }

    private static async Task CaptureSheetMusicAsync(MainWindow window, FrameworkElement root, Func<string, bool, Task> capture, bool alsoDark)
    {
        MainViewModel vm = window.ViewModel;
        await SetThemeAsync(window, root, false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
        await WaitForQuantizedScoreAsync(vm);
        int[] held = await PrepareLiveMidSongPerformanceAsync(window, vm, chordsToPlay: 8);
        try
        {
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 3, 200);
            await capture("04-sheet-music.png", false);
            if (alsoDark)
            {
                await SetThemeAsync(window, root, true);
                window.PulseRenderLoop();
                await WaitRenderFramesAsync(window, 3, 200);
                await capture("04-sheet-music-dark.png", true);
            }
        }
        finally
        {
            ReleaseHeldVirtualKeys(vm, held);
            if (vm.Practice.IsPlaying)
            {
                vm.Practice.Stop();
            }
        }
    }

    private static async Task CapturePostRunSummaryAsync(MainWindow window, MainViewModel vm, LibrarySongItemViewModel song, Func<string, bool, Task> capture, string fileName = "11-post-run-summary.png")
    {
        vm.PostRunSummary.LoadResult(BuildSampleSummaryResult(song));
        vm.IsPostRunSummaryOpen = true;
        await WaitRenderFramesAsync(window, 4, 240);
        await capture(fileName, false);
        vm.DismissPostRunSummary();
        await WaitRenderFramesAsync(window, 2, 100);
    }

    private static async Task CaptureMusicXmlFingeringAsync(MainWindow window, FrameworkElement root, LibrarySongItemViewModel song, Func<string, bool, Task> capture, bool alsoDark)
    {
        MainViewModel vm = window.ViewModel;
        await SetThemeAsync(window, root, false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SheetMusic);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        await vm.Library.PracticeSongAsync(song);
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 4, 240);
        await capture("18-musicxml-fingering.png", false);
        if (alsoDark)
        {
            await SetThemeAsync(window, root, true);
            vm.Practice.SeekToMs(0.0);
            window.PulseRenderLoop();
            await WaitRenderFramesAsync(window, 4, 240);
            await capture("18-musicxml-fingering-dark.png", true);
        }
    }

    private static async Task CaptureAutoFingeringAsync(MainWindow window, FrameworkElement root, LibrarySongItemViewModel song, Func<string, bool, Task> capture, string contextLabel)
    {
        MainViewModel vm = window.ViewModel;
        await SetThemeAsync(window, root, false);
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        vm.Practice.CountInEnabled = false;
        vm.Practice.ShowNoteNames = true;
        vm.Practice.ShowFingerings = true;
        await vm.Library.PracticeSongAsync(song);
        vm.Practice.DismissAutoFingeringTip();
        await WaitForQuantizedScoreAsync(vm);
        await vm.Practice.QuickAutoFingeringAsync();
        if (!vm.Practice.HasActiveFingerings)
        {
            throw new InvalidOperationException($"QuickAutoFingeringAsync did not populate fingerings for {contextLabel}.");
        }
        await WaitForQuantizedScoreAsync(vm);
        vm.Practice.SeekToMs(0.0);
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 5, 250);
        await capture("26-auto-fingering.png", false);
        await vm.Practice.ClearFingeringsAsync();
        vm.Practice.DismissFingeringInfoBar();
        await WaitRenderFramesAsync(window, 2, 100);
    }

    private static PracticeRunResult BuildSampleSummaryResult(LibrarySongItemViewModel song) => new(
        "store-screenshot-run", song.Entry.Id, song.Entry.Title, DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both,
        false, null, null, 100, 91.4, 128, 84, 24, 9, 11, 4, 38,
        new Dictionary<int, int>
        {
            [7] = 5,
            [12] = 3,
            [4] = 2,
            [15] = 1
        });

    private static async Task<(ScrollViewer ScrollViewer, FrameworkElement SettingsView)> EnsureScrollableSettingsAsync(MainWindow window, FrameworkElement root)
    {
        FrameworkElement settingsView = root.FindName("SettingsViewControl") as FrameworkElement ?? throw new InvalidOperationException("SettingsViewControl not found.");
        ScrollViewer sv = settingsView.FindName("SettingsScrollViewer") as ScrollViewer ?? throw new InvalidOperationException("SettingsScrollViewer not found.");
        if (sv.ScrollableHeight <= 0)
        {
            await WaitRenderFramesAsync(window, 4, 200);
        }
        return (sv, settingsView);
    }

    private static double ComputeElementScrollOffset(FrameworkElement view, ScrollViewer sv, string elementName, double leadSpaceDips) =>
        view.FindName(elementName) is FrameworkElement target && sv.Content is UIElement content
            ? Math.Clamp(target.TransformToVisual(content).TransformPoint(new Point(0, 0)).Y - leadSpaceDips, 0.0, sv.ScrollableHeight)
            : sv.ScrollableHeight * 0.5;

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
        ElementTheme expected = isDark ? ElementTheme.Dark : ElementTheme.Light;
        window.ViewModel.Settings.SelectedTheme = isDark ? "Dark" : "Light";
        for (int i = 0; i < 6 && root.ActualTheme != expected; i++)
        {
            await SettleFrameAndBackgroundAsync(window);
        }
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 3, 150);
    }

    private static int[] ReadWaitTargetPitches(MainViewModel vm)
    {
        var list = new List<int>(4);
        ReadOnlySpan<bool> mask = vm.Practice.Engine.Snapshot.WaitTargetKeys;
        for (int pitch = 0; pitch < mask.Length; pitch++)
        {
            if (mask[pitch])
            {
                list.Add(pitch);
            }
        }
        return [.. list];
    }

    private static async Task<bool> WaitForChordAsync(MainWindow window, MainViewModel vm, int pollMs = 16)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 2_500 && !vm.Practice.Engine.Snapshot.IsWaitingForChord)
        {
            window.PulseRenderLoop();
            await Task.Delay(pollMs);
        }
        return vm.Practice.Engine.Snapshot.IsWaitingForChord;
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
            if (!await WaitForChordAsync(window, vm))
            {
                break;
            }
            int[] targets = ReadWaitTargetPitches(vm);
            if (targets.Length == 0)
            {
                break;
            }
            lastTargets = targets;
            foreach (int pitch in targets)
            {
                vm.Practice.HandleVirtualPianoKey(pitch, true);
            }
            window.PulseRenderLoop();
            await Task.Delay(25);
            window.PulseRenderLoop();
            ReleaseHeldVirtualKeys(vm, targets);
            window.PulseRenderLoop();
            await Task.Delay(16);
        }

        _ = await WaitForChordAsync(window, vm);
        int[] activeKeys = ReadWaitTargetPitches(vm);
        int[] keysToHold = activeKeys.Length > 0 ? activeKeys : lastTargets;
        vm.Practice.TempoPercent = 100;
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        if (vm.Practice.IsPlaying)
        {
            vm.Practice.TogglePlayPause();
        }
        foreach (int pitch in keysToHold)
        {
            vm.Practice.HandleVirtualPianoKey(pitch, true);
        }
        window.PulseRenderLoop();
        await WaitRenderFramesAsync(window, 3, 150);
        return keysToHold;
    }

    private static void ReleaseHeldVirtualKeys(MainViewModel vm, int[] pitches)
    {
        foreach (int pitch in pitches)
        {
            vm.Practice.HandleVirtualPianoKey(pitch, false);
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
        _ = await WaitForChordAsync(window, vm, pollMs: 30);
        await WaitRenderFramesAsync(window, 3, 200);
    }

    private static async Task WaitForQuantizedScoreAsync(MainViewModel vm, bool requireLoadedSong = false)
    {
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 5_000 && (vm.Practice.CurrentQuantizedScore is null || (requireLoadedSong && !vm.Practice.HasLoadedSong)))
        {
            await Task.Delay(25);
        }
    }

    private static async Task<bool> CaptureFlyoutAsync(MainWindow window, FrameworkElement root, Button inputButton, FlyoutBase flyout, bool isDark, string outputPath, int outW, int outH)
    {
        bool allowClose = false;
        void OnFlyoutClosing(FlyoutBase sender, FlyoutBaseClosingEventArgs args)
        {
            if (!allowClose)
            {
                args.Cancel = true;
            }
        }

        async Task HideAsync()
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

        async Task<(bool Open, bool StillOpen, PopupCaptureResult Result)> ShowAndCaptureAsync()
        {
            flyout.ShowAt(inputButton);
            bool open = flyout.IsOpen;
            await WaitRenderFramesAsync(window, 4, 350);
            return (open, flyout.IsOpen, await CaptureRootPngAsync(root, isDark, outputPath, outW, outH));
        }

        flyout.Closing += OnFlyoutClosing;
        try
        {
            window.Activate();
            (bool openD, bool stillD, PopupCaptureResult direct) = await ShowAndCaptureAsync();
            if (direct.AllPopupsRendered && direct.RenderedPopupCount > 0)
            {
                await HideAsync();
                return false;
            }

            await HideAsync();
            allowClose = false;
            bool originalConstrain = flyout.ShouldConstrainToRootBounds;
            try
            {
                flyout.ShouldConstrainToRootBounds = true;
                (bool openC, bool stillC, PopupCaptureResult constrained) = await ShowAndCaptureAsync();
                if (!constrained.AllPopupsRendered || constrained.RenderedPopupCount == 0)
                {
                    throw new InvalidOperationException(
                        $"Flyout popup failed to render for '{outputPath}'. "
                        + $"Direct(open={openD},stillOpen={stillD},count={direct.RenderedPopupCount},diag=[{direct.Diagnostic}]) "
                        + $"Constrained(open={openC},stillOpen={stillC},count={constrained.RenderedPopupCount},diag=[{constrained.Diagnostic}]).");
                }
                return true;
            }
            finally
            {
                await HideAsync();
                flyout.ShouldConstrainToRootBounds = originalConstrain;
            }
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

    private static async Task<(byte[] Bgra, int Width, int Height)> RenderElementPixelsAsync(UIElement element, int targetW, int targetH)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(element, targetW, targetH);
        if (rtb.PixelWidth <= 0 || rtb.PixelHeight <= 0)
        {
            return ([], 0, 0);
        }
        IBuffer buffer = await rtb.GetPixelsAsync();
        byte[] bgra = buffer.ToArray();
        return bgra.Length >= rtb.PixelWidth * rtb.PixelHeight * 4 ? (bgra, rtb.PixelWidth, rtb.PixelHeight) : ([], 0, 0);
    }

    private static async Task<PopupCaptureResult> CaptureRootPngAsync(FrameworkElement root, bool isDark, string outputPath, int outW, int outH)
    {
        (byte[] bgra, int srcW, int srcH) = await RenderElementPixelsAsync(root, outW, outH);
        if (srcW <= 0 || srcH <= 0)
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
            double scaleX = outW / (root.ActualWidth > 1.0 ? root.ActualWidth : outW / 1.5);
            double scaleY = outH / (root.ActualHeight > 1.0 ? root.ActualHeight : outH / 1.5);

            for (int i = popups.Count - 1; i >= 0; i--)
            {
                Popup p = popups[i];
                diagParts.Add($"p[{i}](open={p.IsOpen},constrained={p.IsConstrainedToRootBounds},child={p.Child?.GetType().Name ?? "null"},w={(p.Child as FrameworkElement)?.ActualWidth ?? -1:F0},h={(p.Child as FrameworkElement)?.ActualHeight ?? -1:F0},off={p.HorizontalOffset:F0},{p.VerticalOffset:F0})");
                if (p is not { IsOpen: true, Child: FrameworkElement popupChild } popup || popupChild.ActualWidth <= 0 || popupChild.ActualHeight <= 0)
                {
                    continue;
                }

                Point origin = new(popup.HorizontalOffset, popup.VerticalOffset);
                if (popup.IsConstrainedToRootBounds)
                {
                    try
                    {
                        origin = popupChild.TransformToVisual(root).TransformPoint(new Point(0, 0));
                    }
                    catch (ArgumentException)
                    {
                    }
                }

                int popTargetW = Math.Max(1, (int)Math.Round(popupChild.ActualWidth * scaleX));
                int popTargetH = Math.Max(1, (int)Math.Round(popupChild.ActualHeight * scaleY));
                try
                {
                    var candidates = new List<UIElement>(3) { popupChild };
                    if (VisualTreeHelper.GetChildrenCount(popupChild) > 0 && VisualTreeHelper.GetChild(popupChild, 0) is UIElement tplRoot)
                    {
                        candidates.Add(tplRoot);
                    }
                    if (popupChild is ContentControl { Content: UIElement flyoutContent })
                    {
                        candidates.Add(flyoutContent);
                    }

                    (byte[] Bgra, int W, int H) pop = ([], 0, 0);
                    foreach (UIElement candidate in candidates)
                    {
                        pop = await RenderElementPixelsAsync(candidate, popTargetW, popTargetH);
                        if (pop.W > 0)
                        {
                            diagParts.Add($"p[{i}].rendered={candidate.GetType().Name}({pop.W}x{pop.H},theme={popupChild.ActualTheme})");
                            break;
                        }
                        diagParts.Add($"p[{i}].empty({candidate.GetType().Name})");
                    }

                    if (pop.W == 0)
                    {
                        allPopupsRendered = false;
                        continue;
                    }
                    renderedPopups.Add((pop.Bgra, pop.W, pop.H, new SKRect((float)(origin.X * scaleX), (float)(origin.Y * scaleY), (float)((origin.X * scaleX) + popTargetW), (float)((origin.Y * scaleY) + popTargetH))));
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
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
            canvas.Clear(isDark ? new SKColor(0xFF202020) : new SKColor(0xFFF3F3F3));
            canvas.DrawImage(rawImage, new SKRect(0f, 0f, outW, outH), sampling);
            foreach ((byte[] popBgra, int popW, int popH, SKRect destRect) in renderedPopups)
            {
                using var popBitmap = new SKBitmap(new SKImageInfo(popW, popH, SKColorType.Bgra8888, SKAlphaType.Premul));
                Marshal.Copy(popBgra, 0, popBitmap.GetPixels(), popW * popH * 4);
                using SKImage popImage = SKImage.FromBitmap(popBitmap);
                canvas.DrawImage(popImage, destRect, sampling);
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
        w.WriteNumber("system_cpu_percent", Math.Round(wallMs > 0.0 ? cpuMs / (wallMs * Environment.ProcessorCount) * 100.0 : 0.0, 4));
        w.WriteNumber("core_cpu_percent", Math.Round(wallMs > 0.0 ? cpuMs / wallMs * 100.0 : 0.0, 4));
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
        (string Key, long Bytes)[] metrics =
        [
            ("working_set", s.WorkingSetBytes),
            ("private", s.PrivateBytes),
            ("managed_heap", s.ManagedHeapBytes),
            ("managed_live", s.ManagedLiveBytes),
            ("gc_heap_size", s.GcHeapSizeBytes)
        ];
        w.WriteStartObject(name);
        foreach ((string k, long b) in metrics)
        {
            w.WriteNumber($"{k}_bytes", b);
        }
        foreach ((string k, long b) in metrics)
        {
            w.WriteNumber($"memory_{k}_mb", Math.Round(b / mb, 3));
        }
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
        catch when (swallowErrors)
        {
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? NormalizePath(string? value) => string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
    private readonly record struct MemorySample(long WorkingSetBytes, long PrivateBytes, long ManagedHeapBytes, long ManagedLiveBytes, long GcHeapSizeBytes);
}
#endif
