using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class M2ConcurrencyAndPerfTests : IDisposable
{
    private readonly string _scratchRoot;
    private readonly string _libraryDir;
    private readonly string _settingsDir;
    private readonly string _historyDir;

    public M2ConcurrencyAndPerfTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_m2", Guid.NewGuid().ToString("N"));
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
    public void Calibration_P07_DrainsInputQueueWithoutEngineStealing_ZeroAllocSteadyState_AndConcurrentStressSafe()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);
        using var fakeInput = new FakeMidiInput();
        fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        using var fakeOutput = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(fakeInput, fakeOutput, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        var clickPlayer = new RecordingClickPlayer();
        TestSettings.UseFullToolbarPlayAlong(settingsStore);
        using var vm = new MainViewModel(libraryService, settingsStore, runHistoryStore, deviceManager, engine: null, clock, keyboardMapper: null, clickPlayer);

        SongModel song = CreateSimpleSong(12);
        vm.Practice.LoadSong(song);
        vm.OpenCalibration();
        Assert.True(vm.IsCalibrationOpen);
        Assert.True(deviceManager.InputQueue.IsEmpty);

        vm.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
        long startTicks = clock.NowTicks;

        // Advance to target beat 0 and emit a MIDI tap via FakeMidiInput -> InputQueue
        clock.NowTicks = startTicks + clock.MillisecondsToTicks(1000.0);
        vm.StepFrame(clock.NowTicks);
        clock.NowTicks = startTicks + clock.MillisecondsToTicks(1020.0);
        fakeInput.Emit(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));

        // MainViewModel.StepFrame must route to Calibration.StepCalibration() instead of PracticeEngine.Update()
        vm.StepFrame(clock.NowTicks);
        Assert.Contains("Matched taps: 1 / 4", vm.Calibration.MatchedTapsText);
        Assert.True(deviceManager.InputQueue.IsEmpty);

        // Steady-state StepCalibration within the same beat without new taps must allocate 0 bytes
        clock.NowTicks = startTicks + clock.MillisecondsToTicks(1040.0);
        vm.Calibration.StepCalibration();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        clock.NowTicks = startTicks + clock.MillisecondsToTicks(1060.0);
        vm.Calibration.StepCalibration();
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0L, allocDelta);

        // Concurrent stress across Start / StepCalibration / InputQueue enqueues / device hotplug / Dispose
        using var calVm = new CalibrationViewModel(
            StopwatchClock.Shared,
            deviceManager,
            clickPlayer,
            _ => { },
            () => { },
            () => { });
        calVm.OpenSession();
        calVm.Start(bpm: 120.0, leadInBeats: 1, targetBeats: 4, minRequiredTaps: 2);

        Exception? stressEx = null;
        Task producer = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 400; i++)
                {
                    fakeInput.Emit(new MidiInputEvent(StopwatchClock.Shared.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
                    if (i % 40 == 0)
                    {
                        fakeInput.Devices.Clear();
                        if (i % 80 != 0)
                        {
                            fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
                        }

                        deviceManager.RefreshDevices();
                    }
                }
            }
            catch (Exception ex)
            {
                stressEx = ex;
            }
        });

        Task consumer = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    calVm.StepCalibration();
                    if (i == 120)
                    {
                        calVm.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                stressEx = ex;
            }
        });

        Task.WaitAll(producer, consumer);
        Assert.Null(stressEx);
    }

    [AvaloniaFact]
    public async Task MainViewModel_P08_StopwatchOutputScheduler_SingleClickPerBeat_AndWaitStopsSpinning()
    {
        var settingsStore = new SettingsStore(_settingsDir);
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.None, PracticeMode = PracticeMode.PlayAlong });
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);
        using var fakeInput = new FakeMidiInput();
        using var fakeOutput = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(fakeInput, fakeOutput, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        var clickPlayer = new RecordingClickPlayer();

        using (var vm = new MainViewModel(libraryService, settingsStore, runHistoryStore, deviceManager, engine: null, StopwatchClock.Shared, keyboardMapper: null, clickPlayer))
        {
            SongModel song = CreateSimpleSong(12);
            vm.Practice.LoadSong(song);
            vm.NavigateToPractice();
            vm.Practice.CountInEnabled = false;
            vm.Practice.MetronomeEnabled = true;
            vm.Practice.TogglePlayPause();

            long start = StopwatchClock.Shared.NowTicks;
            vm.StepFrame(start);
            Assert.True(vm.TryGetNextWakeTicks(start, out _));

            // Allow StopwatchOutputScheduler to fire Beat 1 (~500ms at 120 BPM)
            await Task.Delay(180);
            vm.StepFrame(StopwatchClock.Shared.NowTicks);
            int clicksAfterFirstWindow = clickPlayer.PlayCount;
            // Beat 1 fires immediately around t=0..50ms -> must be exactly 1 click, NOT 2 (no double click!)
            Assert.Equal(1, clicksAfterFirstWindow);

            vm.Practice.Stop();
        }

        // Wait mode steady-state idle check (P0-5 / P0-8)
        var fakeClock = new FakePracticeClock();
        using var waitDeviceManager = new MidiDeviceManager(fakeInput, fakeOutput, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        using var waitVm = new MainViewModel(libraryService, settingsStore, runHistoryStore, waitDeviceManager, engine: null, fakeClock, keyboardMapper: null, clickPlayer);
        SongModel waitSong = CreateSimpleSong(4);
        waitVm.Practice.LoadSong(waitSong);
        waitVm.NavigateToPractice();
        waitVm.Practice.SelectedMode = PracticeMode.Wait;
        waitVm.Practice.CountInEnabled = false;
        waitVm.Practice.TogglePlayPause();

        // Advance to note 0 wait chord at 0ms
        fakeClock.AdvanceMs(20.0);
        waitVm.StepFrame(fakeClock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, waitVm.Engine.Snapshot.State);

        // Advance past flash decay (> 400ms) -> steady WaitingForChord must stop spinning (0 FPS)
        fakeClock.AdvanceMs(500.0);
        waitVm.StepFrame(fakeClock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, waitVm.Engine.Snapshot.State);
        Assert.False(waitVm.ShouldContinueRendering());

        // Enqueue MIDI input -> wakes immediately
        fakeInput.Emit(new MidiInputEvent(fakeClock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        Assert.True(waitVm.ShouldContinueRendering());
    }

    [AvaloniaFact]
    public async Task SheetMusicControl_P15_And_MC2_ZeroRebuildOn1PxHeightResize_AndParallelChunksMatchSync()
    {
        SongModel song = CreateSimpleSong(24);
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 760, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Warm up at 1280x360 (s saturated at 9.5f)
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        // Wait briefly for MC-2 background chunk workers (12 chunks > 4)
        await Task.Delay(250);
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);

        int layoutsAfterWarmup = sheet.LayoutRebuildCountForTest;
        int chunkCacheAfterWarmup = sheet.ChunkCacheRebuildCountForTest;
        Assert.Equal(12, sheet.RecordedChunkCountForTest);

        // 20 x 1px height resize steps across 361..380 where s=9.5f is unchanged -> 0 layout & 0 SKPicture rebuilds!
        for (int dh = 1; dh <= 20; dh++)
        {
            sheet.DrawFrame(surface.Canvas, 1280f, 360f + dh);
        }

        Assert.Equal(layoutsAfterWarmup, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunkCacheAfterWarmup, sheet.ChunkCacheRebuildCountForTest);

        // Steady-state after resize allocates 0 B
        sheet.DrawFrame(surface.Canvas, 1280f, 380f);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(surface.Canvas, 1280f, 380f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

        // Pixel parity against a fresh SheetMusicControl rendered directly at 1280x380
        var fresh = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        fresh.SetEngine(engine);
        fresh.NotifyScoreChanged(score);
        using var freshSurface = SKSurface.Create(new SKImageInfo(1280, 760, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(freshSurface);
        fresh.DrawFrame(freshSurface.Canvas, 1280f, 380f);

        using SKImage imgA = surface.Snapshot();
        using SKImage imgB = freshSurface.Snapshot();
        using SKPixmap pixA = imgA.PeekPixels();
        using SKPixmap pixB = imgB.PeekPixels();
        Assert.True(pixA.GetPixelSpan().SequenceEqual(pixB.GetPixelSpan()));

        // Rapid score switch + detach stress without leaks or exceptions
        var window = new Window { Width = 1280, Height = 380, Content = sheet };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            for (int i = 0; i < 8; i++)
            {
                QuantizedScore nextScore = SheetMusicQuantizer.QuantizeFromSpan(
                    song,
                    engine.Snapshot.NoteHands,
                    i % 2 == 0 ? QuantizationGrid.Eighth : QuantizationGrid.Sixteenth);
                sheet.NotifyScoreChanged(nextScore);
                sheet.DrawFrame(surface.Canvas, 1280f, 380f);
            }

            window.Content = null;
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void FallingNotes_P211_OutOfRangeWaitTargets_And_P28_ResizeStability_ZeroAlloc()
    {
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        var song = new SongModel(
            Id: "out-of-range",
            Title: "Out Of Range",
            FilePath: "out-of-range.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 60.0, 19, 112, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 19, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 112, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(20.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.WaitTargetKeys[19]);
        Assert.True(engine.Snapshot.WaitTargetKeys[112]);

        var activeCtrl = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };
        activeCtrl.SetEngine(engine);

        var baselineCtrl = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };

        using var activeSurf = SKSurface.Create(new SKImageInfo(1280, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var baseSurf = SKSurface.Create(new SKImageInfo(1280, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(activeSurf);
        Assert.NotNull(baseSurf);

        activeCtrl.DrawFrame(activeSurf.Canvas, 1280f, 520f);
        activeCtrl.DrawFrame(activeSurf.Canvas, 1280f, 520f);
        baselineCtrl.DrawFrame(baseSurf.Canvas, 1280f, 520f);

        long before = GC.GetAllocatedBytesForCurrentThread();
        activeCtrl.DrawFrame(activeSurf.Canvas, 1280f, 520f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        // Verify left (<21) and right (>108) edge pixels differ inside keyboard strip
        using SKImage activeImg = activeSurf.Snapshot();
        using SKImage baseImg = baseSurf.Snapshot();
        using SKPixmap activePix = activeImg.PeekPixels();
        using SKPixmap basePix = baseImg.PeekPixels();

        float hitLineY = 520f - Math.Clamp(520f * 0.22f, 88f, 140f);
        int leftDiff = 0;
        int rightDiff = 0;
        for (int y = (int)hitLineY + 4; y < (int)hitLineY + 32; y++)
        {
            for (int x = 6; x < 48; x++)
            {
                if (activePix.GetPixelColor(x, y) != basePix.GetPixelColor(x, y))
                {
                    leftDiff++;
                }
            }

            for (int x = 1232; x < 1274; x++)
            {
                if (activePix.GetPixelColor(x, y) != basePix.GetPixelColor(x, y))
                {
                    rightDiff++;
                }
            }
        }

        Assert.True(leftDiff > 20, $"Expected left-edge indicator pixels for pitch 19 (<21), found {leftDiff}.");
        Assert.True(rightDiff > 20, $"Expected right-edge indicator pixels for pitch 112 (>108), found {rightDiff}.");

        // TopTimelineControl & AccuracyChartControl resize stability + 0 B steady-state
        var timeline = new TopTimelineControl();
        timeline.SetEngine(engine);
        var chart = new AccuracyChartControl();
        DateTime nowUtc = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        chart.SetRuns([new PracticeRunResult("r1", song.Id, song.Title, nowUtc, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 90.0, 2, 2, 0, 0, 0, 0, 2, new Dictionary<int, int>())], 90.0);

        using var wideSurf = SKSurface.Create(new SKImageInfo(1320, 240, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(wideSurf);
        for (int dw = 0; dw < 10; dw++)
        {
            timeline.DrawFrame(wideSurf.Canvas, 1280f + dw, 44f);
            chart.DrawFrame(wideSurf.Canvas, 1280f + dw, 220f);
        }

        // Stabilize at 1289 for 1 frame, then verify 0 B steady-state
        timeline.DrawFrame(wideSurf.Canvas, 1289f, 44f);
        chart.DrawFrame(wideSurf.Canvas, 1289f, 220f);

        long tlBefore = GC.GetAllocatedBytesForCurrentThread();
        timeline.DrawFrame(wideSurf.Canvas, 1289f, 44f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - tlBefore);

        long chBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(wideSurf.Canvas, 1289f, 220f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - chBefore);
    }

    [AvaloniaFact]
    public async Task MC1_MC3_MC5_BatchImport_AsyncHydrateQuantizeProgress_AndCancellation()
    {
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);
        string repoRoot = TestRepoPaths.GetRepoRoot();
        string s1 = Path.Combine(repoRoot, "samples", "c_major_scale.mid");
        string s2 = Path.Combine(repoRoot, "samples", "simple_two_hands.mid");
        string s3 = Path.Combine(repoRoot, "samples", "tempo_and_meter_changes.mid");
        string corrupt = Path.Combine(_scratchRoot, "bad.mid");
        await File.WriteAllTextAsync(corrupt, "BAD_MIDI");

        using var libraryVm = new LibraryViewModel(libraryService);
        int resetCount = 0;
        libraryVm.Songs.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                resetCount++;
            }
        };

        int imported = await libraryVm.ImportFilesAsync([s1, s2, corrupt, s3]);
        Assert.Equal(3, imported);
        Assert.Equal(1, resetCount);
        Assert.Equal(3, libraryVm.Songs.Count);
        Assert.True(libraryVm.HasBanner);
        Assert.True(libraryVm.IsBannerError);
        Assert.Equal(3, libraryService.GetAll().Count);

        // MC-3: Async hydration + superseded selection cancellation
        libraryVm.UseAsyncBackgroundWork = true;
        libraryVm.SelectedSong = libraryVm.Songs[0];
        Task tHydrate1 = libraryVm.HydrateSelectedSongAsync();
        libraryVm.SelectedSong = libraryVm.Songs[1];
        Task tHydrate2 = libraryVm.HydrateSelectedSongAsync();
        await Task.WhenAll(tHydrate1, tHydrate2);
        Assert.Equal(libraryVm.Songs[1].Id, libraryVm.SelectedSong!.Id);

        // MC-3: Async quantization + superseded grid cancellation
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        var settingsStore = new SettingsStore(_settingsDir);
        using var practiceVm = new PracticeViewModel(engine, settingsStore, new AppSettings(), () => { })
        {
            UseAsyncBackgroundWork = true
        };
        SongModel song2 = new MidiFileImporter().Import(s2).Song!;
        practiceVm.LoadSong(song2);
        practiceVm.SelectedViewMode = practiceVm.AvailableViewModes[2]; // SplitView
        practiceVm.SelectedQuantization = practiceVm.AvailableQuantizations[1]; // 1/8
        Task q1 = practiceVm.RecomputeCurrentScoreAsync();
        practiceVm.SelectedQuantization = practiceVm.AvailableQuantizations[2]; // 1/16
        Task q2 = practiceVm.RecomputeCurrentScoreAsync();
        await Task.WhenAll(q1, q2);
        Assert.NotNull(practiceVm.CurrentQuantizedScore);
        Assert.Equal(QuantizationGrid.Sixteenth, practiceVm.CurrentQuantizedScore!.Grid);

        // MC-5: ProgressViewModel async refresh & select song
        runHistoryStore.RecordRun(new PracticeRunResult(
            "run-mc5",
            libraryVm.Songs[1].Id,
            libraryVm.Songs[1].Title,
            DateTime.UtcNow,
            PracticeMode.PlayAlong,
            PracticeHand.Both,
            false,
            null,
            null,
            100,
            95.5,
            10,
            9,
            1,
            0,
            0,
            0,
            9,
            new Dictionary<int, int>()));
        await runHistoryStore.FlushAsync();

        using var progressVm = new ProgressViewModel(runHistoryStore, libraryService)
        {
            UseAsyncBackgroundWork = true
        };
        await progressVm.RefreshAsync();
        Assert.True(progressVm.HasRuns);
        Assert.Equal("1", progressVm.TotalRunsText);
        Assert.Equal("95.5%", progressVm.BestScoreText);

        await progressVm.SelectSongAsync(libraryVm.Songs[0].Id);
        Assert.False(progressVm.HasRuns);
        await progressVm.SelectSongAsync(libraryVm.Songs[1].Id);
        Assert.True(progressVm.HasRuns);
    }

    [AvaloniaFact]
    public void P28_SeekToMs_P29_KeyboardRouter_ZeroAlloc_And_P213_StatusText()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        var libraryService = new LibraryService(_libraryDir);
        var runHistoryStore = new RunHistoryStore(_historyDir, libraryService);
        using var fakeInput = new FakeMidiInput();
        using var fakeOutput = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(fakeInput, fakeOutput, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        var clickPlayer = new RecordingClickPlayer();
        using var vm = new MainViewModel(libraryService, settingsStore, runHistoryStore, deviceManager, engine: null, clock, keyboardMapper: null, clickPlayer);

        // P2-13: StatusText shows keyboard fallback ONLY when disconnected AND IsKeyboardPianoEnabled
        Assert.True(vm.IsKeyboardPianoEnabled);
        Assert.Contains("(computer keyboard fallback active)", vm.StatusText);

        vm.ToggleKeyboardPianoCommand.Execute(null);
        Assert.False(vm.IsKeyboardPianoEnabled);
        Assert.DoesNotContain("(computer keyboard fallback active)", vm.StatusText);

        vm.ToggleKeyboardPianoCommand.Execute(null);
        Assert.True(vm.IsKeyboardPianoEnabled);
        Assert.Contains("(computer keyboard fallback active)", vm.StatusText);

        fakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        deviceManager.RefreshDevices();
        Assert.DoesNotContain("(computer keyboard fallback active)", vm.StatusText);

        // P2-8: SeekToMs within same second & bar allocates 0 B
        vm.Practice.LoadSong(CreateSimpleSong(4));
        vm.Practice.SeekToMs(2100.0);
        vm.Practice.SeekToMs(2200.0);

        long seekBefore = GC.GetAllocatedBytesForCurrentThread();
        vm.Practice.SeekToMs(2350.0);
        long seekAlloc = GC.GetAllocatedBytesForCurrentThread() - seekBefore;
        Assert.Equal(0L, seekAlloc);

        // P2-9: KeyboardInputRouter.RouteKeyDown/RouteKeyUp zero managed allocations
        _ = KeyboardInputRouter.RouteKeyDown(Key.Z, KeyModifiers.None, false, false, true, true, false, false);
        _ = KeyboardInputRouter.RouteKeyUp(Key.Z, false, true);

        long keyBefore = GC.GetAllocatedBytesForCurrentThread();
        KeyboardRouteResult r1 = KeyboardInputRouter.RouteKeyDown(Key.Q, KeyModifiers.None, false, false, true, true, false, false);
        KeyboardRouteResult r2 = KeyboardInputRouter.RouteKeyDown(Key.OemSemicolon, KeyModifiers.None, false, false, true, true, false, false);
        KeyboardRouteResult r3 = KeyboardInputRouter.RouteKeyUp(Key.Q, false, true);
        long keyAlloc = GC.GetAllocatedBytesForCurrentThread() - keyBefore;
        Assert.Equal(0L, keyAlloc);
        Assert.Equal(MidiKeyboardKey.Q, r1.PianoKey);
        Assert.Equal(MidiKeyboardKey.Semicolon, r2.PianoKey);
        Assert.Equal(MidiKeyboardKey.Q, r3.PianoKey);

        // P2-6: LibraryViewModel.ReportImportError sets error banner
        vm.Library.ReportImportError("Test import failure");
        Assert.True(vm.Library.HasBanner);
        Assert.True(vm.Library.IsBannerError);
        Assert.Equal("Test import failure", vm.Library.BannerMessage);
    }

    [AvaloniaFact]
    public async Task Calibration_P07_ConcurrentEmitBeatClickAndDispose_NeverDoubleSendsNoteOff()
    {
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(_settingsDir);
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        using var fakeInput = new FakeMidiInput();
        using var threadSafeOutput = new ConcurrentClickMidiOutput();
        threadSafeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        using var deviceManager = new MidiDeviceManager(
            fakeInput,
            threadSafeOutput,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        for (int iteration = 0; iteration < 50; iteration++)
        {
            using var calVm = new CalibrationViewModel(
                clock,
                deviceManager,
                new RecordingClickPlayer(),
                _ => { },
                () => { },
                () => { });

            calVm.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 2);
            using var startGate = new ManualResetEventSlim(false);
            Exception? err = null;

            Task stepper = Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    for (int s = 0; s < 20; s++)
                    {
                        clock.AdvanceMs(500.0);
                        calVm.StepCalibration();
                    }
                }
                catch (Exception ex)
                {
                    err = ex;
                }
            });

            Task disposer = Task.Run(() =>
            {
                startGate.Wait();
                try
                {
                    Thread.SpinWait(50);
                    calVm.Dispose();
                }
                catch (Exception ex)
                {
                    err = ex;
                }
            });

            startGate.Set();
            await Task.WhenAll(stepper, disposer);
            Assert.Null(err);
            Assert.Equal(threadSafeOutput.NoteOnCount, threadSafeOutput.NoteOffCount);
        }
    }

    [AvaloniaFact]
    public async Task LibraryViewModel_IsSelectedSongHydrated_TracksDeferredAndAsyncHydration()
    {
        var libraryService = new LibraryService(_libraryDir);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.True(libraryService.ImportFile(samplePath).IsSuccess);

        using var libraryVm = new LibraryViewModel(libraryService, importer: null, deferInitialSelectionHydration: true);
        Assert.NotNull(libraryVm.SelectedSong);
        Assert.False(libraryVm.IsSelectedSongHydrated);

        await libraryVm.HydrateSelectedSongAsync();
        Assert.True(libraryVm.IsSelectedSongHydrated);
        Assert.Equal(2, libraryVm.TrackConfigs.Count);
    }

    private static SongModel CreateSimpleSong(int barCount)
    {
        var notes = new List<SongNote>(barCount * 2);
        var bars = new List<BarMarker>(barCount);
        for (int b = 0; b < barCount; b++)
        {
            long startTick = b * 1920L;
            double startMs = b * 2000.0;
            bars.Add(new BarMarker(b + 1, startTick, 1920, startMs, 2000.0, 4, 4));
            notes.Add(new SongNote(b * 2, 0, 0, 60 + (b % 5), 100, startTick, 480, startMs, 500.0, HandAssignment.Right));
            notes.Add(new SongNote(b * 2 + 1, 1, 0, 48 + (b % 5), 95, startTick + 960, 480, startMs + 1000.0, 500.0, HandAssignment.Left));
        }

        return new SongModel(
            Id: $"m2-song-{barCount}",
            Title: $"M2 Song {barCount}",
            FilePath: "m2-song.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 62.0, 60, 64, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 0, 50.0, 48, 52, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: bars);
    }

    private sealed class RecordingClickPlayer : IMetronomeClickPlayer
    {
        private int _playCount;
        public int PlayCount => Volatile.Read(ref _playCount);

        public void PlayClick(bool isDownbeat) => Interlocked.Increment(ref _playCount);

        public void Dispose()
        {
        }
    }

    private sealed class ConcurrentClickMidiOutput : IMidiOutput
    {
        private int _noteOnCount;
        private int _noteOffCount;

        public List<MidiDeviceInfo> Devices { get; } = [];
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
        public MidiDeviceInfo? CurrentDevice
        {
            get; private set;
        }
        public int NoteOnCount => Volatile.Read(ref _noteOnCount);
        public int NoteOffCount => Volatile.Read(ref _noteOffCount);

        public IReadOnlyList<MidiDeviceInfo> GetDevices() => Devices.ToArray();

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            MidiDeviceInfo? target = Devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
            if (target is null)
            {
                errorMessage = "Not found";
                State = MidiConnectionState.Error;
                CurrentDevice = null;
                return false;
            }

            CurrentDevice = target;
            State = MidiConnectionState.Connected;
            errorMessage = null;
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity) => Interlocked.Increment(ref _noteOnCount);
        public void SendNoteOff(int channel, int note) => Interlocked.Increment(ref _noteOffCount);
        public void SendControlChange(int channel, int controller, int value)
        {
        }
        public void SendAllNotesOff()
        {
        }
        public void Close()
        {
            State = MidiConnectionState.Disconnected;
            CurrentDevice = null;
        }
        public void Dispose() => Close();
    }
}
