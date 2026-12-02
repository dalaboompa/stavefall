#if HANDSFREE_BENCHMARK_HOOK
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using HandsFree.App.ViewModels;
using HandsFree.Core.Models;

namespace HandsFree.App;

internal static class BenchmarkHook
{
    internal static readonly string? DataDir = NormalizePath(Environment.GetEnvironmentVariable("HANDSFREE_DATA_DIR"));
    internal static readonly bool IsStartupExitEnabled = string.Equals(Environment.GetEnvironmentVariable("HANDSFREE_BENCHMARK_STARTUP_EXIT"), "1", StringComparison.Ordinal);
    internal static readonly string? Scenario = Normalize(Environment.GetEnvironmentVariable("HANDSFREE_BENCHMARK_SCENARIO"));
    internal static readonly string? TelemetryPath = NormalizePath(Environment.GetEnvironmentVariable("HANDSFREE_BENCHMARK_TELEMETRY_PATH"));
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
            window.RequestAnimationFrame(_ => { _firstFrameMs = Stopwatch.GetElapsedTime(_mainEntryTimestamp).TotalMilliseconds; _firstFrameFired = true; TryFinishStartupExit(); });
            return;
        }
        if (!string.IsNullOrEmpty(Scenario) && Interlocked.Exchange(ref _scenarioStarted, 1) == 0) { _ = RunScenarioAsync(window); }
    }

    private static void TryFinishStartupExit()
    {
        if (!_loadedFired || !_firstFrameFired || _startupWindow is null || Interlocked.Exchange(ref _startupExitFinished, 1) != 0) { return; }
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
        Dispatcher.UIThread.Post(window.Close, DispatcherPriority.Send);
    }

    private static async Task RunScenarioAsync(MainWindow window)
    {
        try
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            if (string.Equals(Scenario, "idle_library", StringComparison.OrdinalIgnoreCase)) { await RunIdleScenarioAsync(window, false); }
            else if (string.Equals(Scenario, "idle_practice", StringComparison.OrdinalIgnoreCase)) { await RunIdleScenarioAsync(window, true); }
            else if (string.Equals(Scenario, "memory", StringComparison.OrdinalIgnoreCase)) { await RunMemoryScenarioAsync(window); }
            else if (string.Equals(Scenario, "live_playback", StringComparison.OrdinalIgnoreCase)) { await RunLivePlaybackScenarioAsync(window); }
        }
        catch (Exception ex) { WriteTelemetry(w => w.WriteString("error", ex.ToString()), swallowErrors: true); }
        finally { Dispatcher.UIThread.Post(window.Close, DispatcherPriority.Send); }
    }

    private static async Task RunIdleScenarioAsync(MainWindow window, bool isPractice)
    {
        if (isPractice && window.DataContext is MainViewModel vm && vm.Library.Songs.Count > 0) { await vm.Library.PracticeSongAsync(vm.Library.SelectedSong ?? vm.Library.Songs[0]); }
        await SettleFrameAndBackgroundAsync(window);
        const int settleMs = 3_000, measureMs = 12_000;
        await Task.Delay(settleMs);
        using Process proc = Process.GetCurrentProcess();
        BeginWindow(proc, out long f0, out TimeSpan c0, out long t0);
        await Task.Delay(measureMs);
        WriteTelemetry(w => { w.WriteString("scenario", Scenario); w.WriteNumber("settle_ms", settleMs); WriteEndPerf(w, proc, f0, c0, t0, "idle_render_frames_per_sec"); WriteMemoryObject(w, "memory", CaptureMemorySample()); });
    }

    private static async Task RunLivePlaybackScenarioAsync(MainWindow window)
    {
        if (window.DataContext is not MainViewModel vm) { throw new InvalidOperationException("MainWindow DataContext is not MainViewModel."); }
        await SettleFrameAndBackgroundAsync(window);
        LibrarySongItemViewModel denseItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount >= 1000) ?? vm.Library.Songs.LastOrDefault() ?? vm.Library.Songs.FirstOrDefault()
            ?? throw new InvalidOperationException("No songs available in Library for live_playback scenario.");
        vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, PracticeViewMode.SplitView);
        await vm.Library.PracticeSongAsync(denseItem);
        var loadWait = Stopwatch.StartNew();
        while (loadWait.ElapsedMilliseconds < 5_000 && (!vm.Practice.HasLoadedSong || vm.Practice.CurrentQuantizedScore is null)) { await Task.Delay(25); }
        await SettleFrameAndBackgroundAsync(window);
        vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        vm.Practice.CountInEnabled = false;
        vm.Practice.MetronomeEnabled = true;
        if (!vm.Practice.IsPlaying) { vm.Practice.TogglePlayPause(); }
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
        finally { if (vm.Practice.IsPlaying) { vm.Practice.Stop(); } }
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
        if (window.DataContext is not MainViewModel vm) { throw new InvalidOperationException("MainWindow DataContext is not MainViewModel."); }
        await SettleFrameAndBackgroundAsync(window);
        MemorySample idle = CaptureMemorySample(), sampleLoaded = idle, denseFalling = idle, denseSheet = idle, denseSplit = idle;
        LibrarySongItemViewModel? sampleItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount < 500) ?? vm.Library.Songs.FirstOrDefault();
        LibrarySongItemViewModel? denseItem = vm.Library.Songs.FirstOrDefault(static i => i.Entry.NoteCount >= 1000) ?? vm.Library.Songs.LastOrDefault();
        async Task<MemorySample> SampleMode(LibrarySongItemViewModel song, PracticeViewMode mode, bool load)
        {
            vm.Practice.SelectedViewMode = FindViewMode(vm.Practice, mode);
            if (load) { await vm.Library.PracticeSongAsync(song); }
            await SettleFrameAndBackgroundAsync(window);
            return CaptureMemorySample();
        }
        if (sampleItem is not null) { sampleLoaded = denseFalling = denseSheet = denseSplit = await SampleMode(sampleItem, PracticeViewMode.FallingNotes, true); }
        if (denseItem is not null)
        {
            denseFalling = await SampleMode(denseItem, PracticeViewMode.FallingNotes, true);
            denseSheet = await SampleMode(denseItem, PracticeViewMode.SheetMusic, false);
            denseSplit = await SampleMode(denseItem, PracticeViewMode.SplitView, false);
        }
        if (sampleItem is not null && denseItem is not null)
        {
            for (int i = 0; i < 10; i++) { await vm.Library.PracticeSongAsync(i % 2 == 0 ? sampleItem : denseItem); await SettleFrameAndBackgroundAsync(window); }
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

    private static void BeginWindow(Process proc, out long f0, out TimeSpan c0, out long t0) { proc.Refresh(); f0 = Interlocked.Read(ref _animationFrameCount); c0 = proc.TotalProcessorTime; t0 = Stopwatch.GetTimestamp(); }

    private static void WriteEndPerf(Utf8JsonWriter w, Process proc, long f0, TimeSpan c0, long t0, string fpsKey)
    {
        proc.Refresh();
        long fDelta = Math.Max(0L, Interlocked.Read(ref _animationFrameCount) - f0);
        double wallMs = Stopwatch.GetElapsedTime(t0, Stopwatch.GetTimestamp()).TotalMilliseconds, cpuMs = Math.Max(0.0, (proc.TotalProcessorTime - c0).TotalMilliseconds);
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
        IdleAwareRenderTimer.PulseIfBound();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.RequestAnimationFrame(_ => tcs.TrySetResult());
        await Task.WhenAny(tcs.Task, Task.Delay(2_000));
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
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
        if (string.IsNullOrEmpty(TelemetryPath)) { return; }
        try
        {
            if (Path.GetDirectoryName(TelemetryPath) is { Length: > 0 } parent) { Directory.CreateDirectory(parent); }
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
