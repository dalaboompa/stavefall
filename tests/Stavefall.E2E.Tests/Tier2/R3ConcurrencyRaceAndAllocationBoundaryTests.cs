using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

[Collection("MemoryAndPackagingSerial")]
public sealed class R3ConcurrencyRaceAndAllocationBoundaryTests
{
    [Fact]
    public async Task T2_R3_01_P0_6_MidiDeviceManager_NonBlockingUiReadsAndZeroTornSnapshotReads()
    {
        using var tempDir = new IsolatedTempDir("t2_r3_01");
        var settingsStore = new SettingsStore(tempDir.GetPath("Settings"));
        using var input = new SlowFaultyMidiInput
        {
            GetDevicesDelay = TimeSpan.FromMilliseconds(150),
            OpenDelay = TimeSpan.FromMilliseconds(150)
        };
        using var output = new FaultyMidiOutput
        {
            GetDevicesDelay = TimeSpan.FromMilliseconds(150),
            OpenDelay = TimeSpan.FromMilliseconds(150)
        };

        input.SetDevices("Roland FP-10", "USB Piano B");
        output.SetStandardDevices(includeFp10: true, includeGeneric: true, includeGsSynth: true);

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false,
            deferInitialRefresh: true);

        using var cts = new CancellationTokenSource();
        Task writerTask = Task.Run(() =>
        {
            int cycle = 0;
            while (!cts.IsCancellationRequested)
            {
                if (cycle % 3 == 0)
                {
                    input.ShiftDevices(
                        new MidiDeviceInfo(0, "USB Piano B", false),
                        new MidiDeviceInfo(1, "Roland FP-10", true));
                }
                else
                {
                    input.SetDevices("Roland FP-10", "USB Piano B");
                }

                manager.RefreshDevices();
                manager.SetOutputMode(cycle % 2 == 0 ? MidiOutputMode.GsWavetableSynth : MidiOutputMode.PianoMidiOut);
                manager.SelectInputDevice(cycle % 2, out _);
                manager.SetOutputMode(MidiOutputMode.None);
                cycle++;
            }
        });

        // Allow background writer to enter slow 150 ms WinMM calls before measuring UI reader latency.
        await Task.Delay(50);

        double maxReadMs = 0.0;
        int readIterations = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 900 || readIterations < 500)
        {
            long t0 = Stopwatch.GetTimestamp();
            MidiDeviceStateSnapshot snap = manager.CurrentSnapshot;
            IReadOnlyList<MidiDeviceInfo> inputs = manager.InputDevices;
            IReadOnlyList<MidiDeviceInfo> outputs = manager.OutputDevices;
            MidiConnectionState inState = manager.InputState;
            MidiConnectionState outState = manager.OutputState;
            MidiDeviceInfo? curIn = manager.CurrentInputDevice;
            MidiDeviceInfo? curOut = manager.CurrentOutputDevice;
            MidiOutputMode outMode = manager.OutputMode;
            string status = manager.StatusMessage;
            string? warning = manager.WarningMessage;
            long t1 = Stopwatch.GetTimestamp();

            double readMs = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
            if (readMs > maxReadMs)
            {
                maxReadMs = readMs;
            }

            // Snapshot invariants: zero TOCTOU torn states inside an atomic MidiDeviceStateSnapshot.
            Assert.NotNull(snap.InputDevices);
            Assert.NotNull(snap.OutputDevices);
            Assert.NotNull(snap.StatusMessage);
            Assert.NotNull(inputs);
            Assert.NotNull(outputs);
            Assert.NotNull(status);
            _ = inState;
            _ = outState;
            _ = curIn;
            _ = curOut;
            _ = outMode;
            _ = warning;

            if (snap.InputState == MidiConnectionState.Connected)
            {
                Assert.NotNull(snap.CurrentInputDevice);
            }
            else if (snap.InputState == MidiConnectionState.Disconnected)
            {
                Assert.Null(snap.CurrentInputDevice);
            }

            if (snap.OutputState == MidiConnectionState.Connected)
            {
                Assert.NotNull(snap.CurrentOutputDevice);
                Assert.NotEqual(MidiOutputMode.None, snap.OutputMode);
            }
            else if (snap.OutputMode == MidiOutputMode.None)
            {
                Assert.Equal(MidiConnectionState.Disconnected, snap.OutputState);
                Assert.Null(snap.CurrentOutputDevice);
            }

            readIterations++;
            if (readIterations % 50 == 0)
            {
                await Task.Yield();
            }
        }

        cts.Cancel();
        await writerTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(
            maxReadMs < 25.0,
            $"UI read on MidiDeviceManager blocked for {maxReadMs:F2} ms (expected non-blocking < 25 ms despite 150 ms WinMM delays).");
    }

    [Fact]
    public async Task T2_R3_02_P0_7_CalibrationViewModel_ConcurrentDeviceRefreshMidiQueueAndDisposeStress()
    {
        using var tempDir = new IsolatedTempDir("t2_r3_02");
        var settingsStore = new SettingsStore(tempDir.GetPath("Settings"));

        for (int trial = 0; trial < 40; trial++)
        {
            var clock = new FakePracticeClock();
            using var input = new SlowFaultyMidiInput();
            using var output = new FaultyMidiOutput();
            input.SetDevices("Roland FP-10");
            output.SetStandardDevices(includeFp10: true, includeGeneric: false, includeGsSynth: true);

            using var manager = new MidiDeviceManager(
                input,
                output,
                settingsStore,
                debounceDelay: TimeSpan.FromMilliseconds(1),
                enableBackgroundPolling: false,
                ownsDevices: false);

            using var clickPlayer = new RecordingMetronomeClickPlayer();
            var vm = new CalibrationViewModel(
                clock,
                manager,
                clickPlayer,
                _ => { },
                () => { },
                () => { });

            vm.OpenSession();
            vm.Start(bpm: 120.0, leadInBeats: 1, targetBeats: 4, minRequiredTaps: 2);

            using var barrier = new ManualResetEventSlim(false);
            using var trialCts = new CancellationTokenSource();

            Task refreshTask = Task.Run(() =>
            {
                barrier.Wait();
                for (int i = 0; i < 6 && !trialCts.IsCancellationRequested; i++)
                {
                    if (i % 2 == 0)
                    {
                        input.SimulateMimClose(raiseOffThread: false);
                        input.SetDevices("Roland FP-10");
                    }

                    manager.RefreshDevices();
                }
            });

            Task midiBurstTask = Task.Run(() =>
            {
                barrier.Wait();
                for (int i = 0; i < 20 && !trialCts.IsCancellationRequested; i++)
                {
                    clock.AdvanceMs(25.0);
                    input.EmitNoteOn(clock.NowTicks, 60, 95);
                }
            });

            Task uiStepAndDisposeTask = Task.Run(() =>
            {
                barrier.Wait();
                for (int i = 0; i < 10; i++)
                {
                    clock.AdvanceMs(40.0);
                    vm.StepCalibration();
                    if (i == 5)
                    {
                        vm.Dispose();
                    }
                }
            });

            barrier.Set();
            await Task.WhenAll(refreshTask, midiBurstTask, uiStepAndDisposeTask).WaitAsync(TimeSpan.FromSeconds(5));
            trialCts.Cancel();

            // Post-dispose safety: zero leaked subscriptions/callbacks or exceptions.
            int clicksBefore = clickPlayer.PlayCount;
            int notesBefore = output.NoteOns.Count;

            input.EmitNoteOn(clock.NowTicks, 60, 100);
            vm.StepCalibration();
            vm.TapBeat();
            manager.RefreshDevices();

            Assert.Equal(clicksBefore, clickPlayer.PlayCount);
            Assert.Equal(notesBefore, output.NoteOns.Count);
        }
    }

    [Fact]
    public async Task T2_R3_03_P1_6_WinMmWaveClickPlayer_ConcurrentPlayDisposeStressAndFinalizerLeakCheck()
    {
        // Part A: Concurrent PlayClick / Dispose race stress across 60 instances.
        for (int round = 0; round < 60; round++)
        {
            var player = new WinMmWaveClickPlayer();
            using var gate = new ManualResetEventSlim(false);

            Task playTask = Task.Run(() =>
            {
                gate.Wait();
                for (int i = 0; i < 10; i++)
                {
                    player.PlayClick((i & 1) == 0);
                }
            });

            Task disposeTask = Task.Run(() =>
            {
                gate.Wait();
                Thread.SpinWait(round % 50);
                player.Dispose();
                player.Dispose();
            });

            gate.Set();
            await Task.WhenAll(playTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
            player.PlayClick(true); // Safe no-op post-dispose.
        }

        // Part B: Undisposed WinMmWaveClickPlayer instances must be reclaimed by GC + finalizer with pinned GCHandles freed.
        // Warm up once so static/JIT metadata does not skew heap delta.
        using (var warm = new WinMmWaveClickPlayer())
        {
            warm.PlayClick(true);
        }

        WeakReference[]? weakRefs = null;
        long heapDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            weakRefs = AllocateUndisposedClickPlayers(40);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        });

        Assert.NotNull(weakRefs);
        Assert.Equal(40, weakRefs!.Length);
        Assert.All(weakRefs, wr => Assert.False(wr.IsAlive, "Undisposed WinMmWaveClickPlayer was leaked after GC + WaitForPendingFinalizers."));
        Assert.True(
            heapDelta < 512L * 1024,
            $"Expected pinned WAV GCHandle buffers from 40 finalized WinMmWaveClickPlayer instances to be released (< 512 KB delta), got {heapDelta} bytes.");
    }

    [Fact]
    public void T2_R3_04_P2_5_PracticeEngine_ClockJumpSleepBurstGuard_AtMostOneWrapAndNoFakeZeroPercentBurst()
    {
        using var tempDir = new IsolatedTempDir("t2_r3_04");
        var library = new LibraryService(tempDir.GetPath("Library"));
        var history = new RunHistoryStore(tempDir.GetPath("History"), library);

        SongImportResult imported = library.ImportFile(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(imported.IsSuccess, imported.ErrorMessage);
        SongModel song = Assert.IsType<SongModel>(imported.Song);
        library.Flush();

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(
            clock,
            runHistoryStore: history,
            libraryService: library,
            asyncPersistence: true);

        engine.LoadSong(song);
        engine.SetLoopBars(1, 1);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();

        int loopWrapEvents = 0;
        int runCompletedEvents = 0;
        engine.LoopPassCompleted += _ => loopWrapEvents++;
        engine.RunCompleted += _ => runCompletedEvents++;

        // Prime initial frame inside bar 1 loop.
        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(0, loopWrapEvents);

        // Simulate OS sleep / +10,000 ms clock jump across multiple loop lengths.
        clock.AdvanceMs(10_000.0);
        long t0 = Stopwatch.GetTimestamp();
        engine.Update(clock.NowTicks);
        long t1 = Stopwatch.GetTimestamp();
        double updateMs = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
        engine.FlushPersistence();

        Assert.True(updateMs < 15.0, $"PracticeEngine.Update stalled on +10,000 ms jump ({updateMs:F2} ms).");
        Assert.InRange(loopWrapEvents, 0, 1);
        Assert.InRange(runCompletedEvents, 0, 1);
        Assert.True(
            history.GetAll().Count <= 1,
            $"Expected at most 1 persisted run after +10,000 ms sleep jump, got {history.GetAll().Count}.");
        Assert.True(
            engine.Snapshot.CurrentSongMs >= engine.Loop.StartTimeMs && engine.Snapshot.CurrentSongMs < engine.Loop.EndTimeMs,
            $"Expected CurrentSongMs ({engine.Snapshot.CurrentSongMs:F2}) clamped within loop [{engine.Loop.StartTimeMs:F2}, {engine.Loop.EndTimeMs:F2}).");
    }

    [AvaloniaFact]
    public async Task T2_R3_05_P2_6_LibraryImportErrorHandlingAndStartupResilience_MixedCorruptAndLockedFiles()
    {
        using var harness = new E2EAppHarness("t2_r3_05");
        using var badDir = new IsolatedTempDir("t2_r3_05_files");

        string validPath = E2ERepoPaths.GetSamplePath("c_major_scale.mid");
        string corruptPath = badDir.WriteBytes("corrupt.mid", MidiFixtureBuilder.BuildTruncatedSmf());
        string emptyPath = badDir.WriteBytes("empty.mid", []);
        string missingPath = badDir.GetPath("does_not_exist.mid");
        string lockedPath = badDir.GetPath("locked.mid");

        // Hold an exclusive lock on locked.mid while importing.
        using (var lockedStream = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            lockedStream.Write(MidiFixtureBuilder.BuildSimpleSingleNoteType0());
            lockedStream.Flush();

            string[] mixedBatch = [validPath, corruptPath, emptyPath, missingPath, lockedPath];

            int asyncImported = await harness.ViewModel.Library.ImportFilesAsync(mixedBatch);
            Assert.Equal(1, asyncImported);
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
            Assert.False(string.IsNullOrWhiteSpace(harness.ViewModel.Library.BannerMessage));
            Assert.Single(harness.ViewModel.Library.Songs);

            // Also test sync ImportFiles and ReportImportError safety.
            int syncImported = harness.ViewModel.Library.ImportFiles([corruptPath, lockedPath]);
            Assert.Equal(0, syncImported);
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
        }

        // Import a second song so the first song is no longer hydrated in memory, delete its file on disk,
        // and verify PracticeSongAsync handles the missing file cleanly with an error banner and no crash.
        string secondSamplePath = E2ERepoPaths.GetSamplePath("simple_two_hands.mid");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([secondSamplePath]));
        Assert.Equal(2, harness.ViewModel.Library.Songs.Count);
        LibrarySongItemViewModel deletedSongItem = harness.ViewModel.Library.Songs[0];
        string? storedPath = harness.LibraryService.GetSongFilePath(deletedSongItem.Entry);
        Assert.NotNull(storedPath);
        File.Delete(storedPath!);

        await harness.ViewModel.Library.PracticeSongAsync(deletedSongItem);
        Assert.True(harness.ViewModel.Library.HasBanner);
        Assert.True(harness.ViewModel.Library.IsBannerError);
        harness.ViewModel.NavigateToLibrary();

        // Verify LibraryView drop flow handles mixed valid + corrupt drops safely on the UI dispatcher.
        MainWindow window = harness.CreateWindow();
        try
        {
            var libraryView = window.FindControl<UserControl>("LibraryWorkspace")!;
            string thirdValidPath = badDir.WriteBytes("valid_drop.mid", MidiFixtureBuilder.BuildSimpleSingleNoteType0(62));
            await HeadlessUiProbe.DropFilesAsync(window, libraryView, thirdValidPath, corruptPath);
            Dispatcher.UIThread.RunJobs();

            Assert.True(harness.ViewModel.Library.Songs.Count >= 3);
            Assert.True(harness.ViewModel.Library.HasBanner);
            Assert.True(harness.ViewModel.Library.IsBannerError);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public async Task T2_R3_06_P2_8_SeekToMsAllocs_1PxResizeChurnOnControls_AndBoundedCaches()
    {
        using var harness = new E2EAppHarness("t2_r3_06");
        harness.ImportFixture("dense_60.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(60, 16, 2));
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);

        // Part A: SeekToMs within the same bar and integer second should allocate 0 bytes in steady state.
        long seekAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                harness.ViewModel.Practice.SeekToMs(100.0);
                harness.ViewModel.Practice.SeekToMs(105.0);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    harness.ViewModel.Practice.SeekToMs(110.0 + i);
                }
            });
        Assert.Equal(0L, seekAlloc);

        // Part B: 1px resize churn on TopTimelineControl, FallingNotesControl, AccuracyChartControl
        SongModel song = Assert.IsType<SongModel>(harness.Engine.CurrentSong);
        var falling = new FallingNotesControl { ShowNoteNames = true, IsDarkTheme = true };
        falling.SetEngine(harness.Engine);

        var timeline = new TopTimelineControl { IsDarkTheme = true };
        timeline.SetEngine(harness.Engine);

        var chart = new AccuracyChartControl { IsDarkTheme = true };
        DateTime baseUtc = new(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        chart.SetRuns(
            Enumerable.Range(0, 20)
                .Select(i => new PracticeRunResult(
                    $"r-{i}", song.Id, song.Title, baseUtc.AddMinutes(i),
                    PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100,
                    80.0 + (i % 15), 200, 170, 15, 10, 5, 1, 50, new Dictionary<int, int>()))
                .ToArray(),
            94.0);

        using SKSurface sharedSurface = PerformanceProbe.CreateOffscreenSurface(1320, 400);

        // Warm up each control at baseline sizes before measuring 1px resize churn.
        await PerformanceProbe.RenderControlOnSurfaceAsync(timeline, sharedSurface, 1280, 44);
        await PerformanceProbe.RenderControlOnSurfaceAsync(falling, sharedSurface, 1280, 300);
        await PerformanceProbe.RenderControlOnSurfaceAsync(chart, sharedSurface, 900, 200);

        const long maxOverlayCallBytes = 4096L;
        long resizeDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            for (int step = 0; step < 20; step++)
            {
                (_, long tlAlloc) = PerformanceProbe.RenderControlOnSurfaceAsync(timeline, sharedSurface, 1280 + step, 44 + (step % 4)).GetAwaiter().GetResult();
                Assert.True(tlAlloc <= maxOverlayCallBytes, $"TopTimelineControl 1px resize step {step} allocated {tlAlloc} B.");

                (_, long fnAlloc) = PerformanceProbe.RenderControlOnSurfaceAsync(falling, sharedSurface, 1280, 300 + step).GetAwaiter().GetResult();
                Assert.True(fnAlloc <= maxOverlayCallBytes, $"FallingNotesControl 1px resize step {step} allocated {fnAlloc} B.");

                (_, long chAlloc) = PerformanceProbe.RenderControlOnSurfaceAsync(chart, sharedSurface, 900, 200 + step).GetAwaiter().GetResult();
                Assert.True(chAlloc <= maxOverlayCallBytes, $"AccuracyChartControl 1px resize step {step} allocated {chAlloc} B.");
            }
        });
        Assert.True(
            resizeDelta < 512L * 1024,
            $"Expected 1px resize churn across TopTimeline/FallingNotes/AccuracyChart to retain < 512 KB, got {resizeDelta} bytes.");

        // Part C: ReleaseCachedImages / ReleaseCachedPictures and repeated dense song loads stay bounded.
        timeline.ReleaseCachedImages();
        falling.ReleaseCachedImages();
        chart.ReleaseCachedImages();

        OffscreenRenderResult postRelease = await PerformanceProbe.RenderControlOffscreenAsync(falling, 1280, 320);
        Assert.True(postRelease.HasNonUniformPixels);

        LibrarySongItemViewModel songB = harness.ImportFixture("dense_80.mid", MidiFixtureBuilder.BuildDenseRepertoireMidi(80, 16, 2));
        LibrarySongItemViewModel songA = harness.ViewModel.Library.Songs[0];
        long loadDelta = PerformanceProbe.MeasureHeapDeltaBytes(() =>
        {
            for (int i = 0; i < 12; i++)
            {
                harness.ViewModel.Library.SelectedSong = (i % 2 == 0) ? songA : songB;
                harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            }
        });
        Assert.True(
            loadDelta < 4L * 1024 * 1024,
            $"Expected bounded cache/score retention across 12 song loads (< 4 MB), got {loadDelta} bytes.");
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_R3_07a_P2_9_IdleRawNonCc64Filtered_AndCc64PositiveControlWakes()
    {
        using var harness = P29MainHarness.Create("t2_r3_07a");

        int wakeCount = 0;
        harness.ViewModel.WakeRequested += () => Interlocked.Increment(ref wakeCount);

        // Raw MIDI non-CC64 CCs (CC 1 mod wheel, CC 7 volume, CC 10 pan) and Active Sensing (0xFE) must not wake or enqueue.
        for (int i = 0; i < 20; i++)
        {
            Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x004001B0u)); // CC 1 value 64
            Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x006407B0u)); // CC 7 value 100
            Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x00400AB0u)); // CC 10 value 64
            Assert.False(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x000000FEu)); // Active Sensing 0xFE
        }

        Assert.Equal(0, harness.DeviceManager.InputQueue.Count);
        Assert.Equal(0, Volatile.Read(ref wakeCount));
        Assert.False(harness.ViewModel.ShouldContinueRendering());

        // Positive control: CC 64 Sustain IS enqueued, updates sustain state, and wakes when idle.
        Assert.True(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x007F40B0u));
        Assert.Equal(1, harness.DeviceManager.InputQueue.Count);
        Assert.True(harness.DeviceManager.InputQueue.IsSustainPressed);
        Assert.True(Volatile.Read(ref wakeCount) >= 1);
        Assert.True(harness.ViewModel.ShouldContinueRendering());

        Assert.True(harness.Input.EmitRawMessage(harness.Clock.NowTicks, 0x000040B0u));
        harness.Clock.AdvanceMs(500.0);
        harness.ViewModel.StepFrame(harness.Clock.NowTicks);
        Assert.False(harness.DeviceManager.InputQueue.IsSustainPressed);
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_R3_07b_P2_9_IdleNonCc64MidiInputEvent_SuppressesWake()
    {
        using var harness = P29MainHarness.Create("t2_r3_07b");

        int wakeCount = 0;
        harness.ViewModel.WakeRequested += () => Interlocked.Increment(ref wakeCount);

        // Non-CC64 ControlChange event via IMidiInput.MessageReceived must also suppress idle wake.
        harness.Input.EmitControlChange(harness.Clock.NowTicks, controller: 1, value: 64);
        Assert.Equal(0, Volatile.Read(ref wakeCount));
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_R3_07c_P2_9_KeyboardInputRouterAndAlphaKeyName_ZeroSteadyStateAllocs()
    {
        long routeAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () =>
            {
                _ = KeyboardInputRouter.RouteKeyDown(Key.Z, KeyModifiers.None, false, false, true, true, false, false);
            },
            measuredIteration: () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    _ = KeyboardInputRouter.RouteKeyDown(Key.Z, KeyModifiers.None, false, false, true, true, false, false);
                }
            });
        Assert.Equal(0L, routeAlloc);

        long parseAlphaAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () => _ = KeyboardMidiMapper.TryParseKeyName("Z", out _),
            measuredIteration: () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    _ = KeyboardMidiMapper.TryParseKeyName("Z", out _);
                }
            });
        Assert.Equal(0L, parseAlphaAlloc);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_R3_07d_P2_9_OemKeyNameParsing_ZeroSteadyStateAllocs()
    {
        long parseOemAlloc = PerformanceProbe.MeasureSteadyStateAllocations(
            warmup: () => _ = KeyboardMidiMapper.TryParseKeyName("OemComma", out _),
            measuredIteration: () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    _ = KeyboardMidiMapper.TryParseKeyName("OemComma", out _);
                }
            });
        Assert.Equal(0L, parseOemAlloc);
    }

    [AvaloniaFact]
    [Trait("Category", "PerformanceTarget")]
    public void T2_R3_07e_P2_9_UnchangedDeviceSyncAndRunCompletion_ZeroCollectionChurn()
    {
        using var harness = P29MainHarness.Create("t2_r3_07e");

        harness.ViewModel.Settings.SyncFromDevices();
        int inputOptionsEvents = 0;
        int outputOptionsEvents = 0;
        harness.ViewModel.Settings.InputDeviceOptions.CollectionChanged += (_, _) => inputOptionsEvents++;
        harness.ViewModel.Settings.OutputDeviceOptions.CollectionChanged += (_, _) => outputOptionsEvents++;

        for (int i = 0; i < 5; i++)
        {
            harness.ViewModel.Settings.SyncFromDevices();
        }

        Assert.Equal(0, inputOptionsEvents);
        Assert.Equal(0, outputOptionsEvents);

        int songCollectionEvents = 0;
        harness.ViewModel.Library.Songs.CollectionChanged += (_, _) => songCollectionEvents++;
        harness.Engine.SetMode(PracticeMode.PlayAlong);
        harness.Engine.Play();
        harness.Clock.AdvanceMs(2000.0);
        harness.Engine.Update(harness.Clock.NowTicks);
        PracticeRunResult? completed = harness.Engine.CompleteRun();
        Assert.NotNull(completed);
        Assert.True(completed!.TotalExpectedNotes > 0);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, songCollectionEvents);
        Assert.NotNull(harness.ViewModel.Library.Songs[0].Entry.LastPracticedUtc);
    }

    private sealed class P29MainHarness : IDisposable
    {
        private P29MainHarness(
            IsolatedTempDir tempDir,
            FakePracticeClock clock,
            SlowFaultyMidiInput input,
            FaultyMidiOutput output,
            MidiDeviceManager deviceManager,
            PracticeEngine engine,
            RecordingMetronomeClickPlayer clickPlayer,
            MainViewModel viewModel)
        {
            TempDir = tempDir;
            Clock = clock;
            Input = input;
            Output = output;
            DeviceManager = deviceManager;
            Engine = engine;
            ClickPlayer = clickPlayer;
            ViewModel = viewModel;
        }

        public IsolatedTempDir TempDir
        {
            get;
        }
        public FakePracticeClock Clock
        {
            get;
        }
        public SlowFaultyMidiInput Input
        {
            get;
        }
        public FaultyMidiOutput Output
        {
            get;
        }
        public MidiDeviceManager DeviceManager
        {
            get;
        }
        public PracticeEngine Engine
        {
            get;
        }
        public RecordingMetronomeClickPlayer ClickPlayer
        {
            get;
        }
        public MainViewModel ViewModel
        {
            get;
        }

        public static P29MainHarness Create(string prefix)
        {
            var tempDir = new IsolatedTempDir(prefix);
            var clock = new FakePracticeClock();
            var settingsStore = new SettingsStore(tempDir.GetPath("Settings"));
            var libraryService = new LibraryService(tempDir.GetPath("Library"));
            var historyStore = new RunHistoryStore(tempDir.GetPath("History"), libraryService);

            var faultyInput = new SlowFaultyMidiInput();
            var faultyOutput = new FaultyMidiOutput();
            faultyInput.SetDevices("Roland FP-10");
            faultyOutput.SetStandardDevices(includeFp10: true, includeGeneric: true, includeGsSynth: true);

            var deviceManager = new MidiDeviceManager(
                faultyInput,
                faultyOutput,
                settingsStore,
                debounceDelay: TimeSpan.FromMilliseconds(10),
                enableBackgroundPolling: false,
                ownsDevices: false);

            var engine = new PracticeEngine(
                clock,
                deviceManager.InputQueue,
                midiOutput: null,
                settings: settingsStore.Load(),
                runHistoryStore: historyStore,
                libraryService: libraryService);
            var keyboardMapper = new KeyboardMidiMapper(clock);
            var clickPlayer = new RecordingMetronomeClickPlayer();

            var vm = new MainViewModel(
                libraryService,
                settingsStore,
                historyStore,
                deviceManager,
                engine,
                clock,
                keyboardMapper,
                clickPlayer);

            SongImportResult imported = libraryService.ImportFile(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
            Assert.True(imported.IsSuccess, imported.ErrorMessage);
            vm.Library.RefreshSongs();
            vm.Library.PracticeSelectedSongCommand.Execute(null);
            vm.Practice.CountInEnabled = false;
            clock.AdvanceMs(250.0);
            vm.StepFrame(clock.NowTicks);
            Assert.False(vm.ShouldContinueRendering());

            return new P29MainHarness(tempDir, clock, faultyInput, faultyOutput, deviceManager, engine, clickPlayer, vm);
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            ClickPlayer.Dispose();
            DeviceManager.Dispose();
            Output.Dispose();
            Input.Dispose();
            TempDir.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] AllocateUndisposedClickPlayers(int count)
    {
        var refs = new WeakReference[count];
        for (int i = 0; i < count; i++)
        {
            var player = new WinMmWaveClickPlayer();
            if (i % 4 == 0)
            {
                player.PlayClick((i & 1) == 0);
            }

            refs[i] = new WeakReference(player);
        }

        return refs;
    }
}
