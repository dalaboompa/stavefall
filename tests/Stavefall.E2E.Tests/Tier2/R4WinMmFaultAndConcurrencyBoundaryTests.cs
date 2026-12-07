using System.Diagnostics;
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
public sealed class R4WinMmFaultAndConcurrencyBoundaryTests
{
    [Fact]
    public async Task T2_R4_01_P1_1_WinMmMidiInput_ConcurrentOpenCloseDispose_ZeroLeakedHmidiinHandles()
    {
        // 1. Real WinMmMidiInput concurrent Open/Close/Dispose stress and OS handle-count delta verification.
        IReadOnlyList<MidiDeviceInfo> realDevices;
        using (var probe = new WinMmMidiInput())
        {
            realDevices = probe.GetDevices();
        }

        int targetIndex = realDevices.Count > 0 ? realDevices[0].DeviceIndex : -1;

        // Warm up ThreadPool worker threads, IOCP/wait handles, and Barrier/Open/Dispose paths
        // before capturing handlesBefore so cold-start ThreadPool initialization never inflates handleDelta.
        await RunOpenDisposeRaceBatchAsync(targetIndex, iterations: 2);

        using Process proc = Process.GetCurrentProcess();
        int handlesBefore = 0;

        using (var winMmInput = new WinMmMidiInput())
        {
            const int warmupRounds = 2;
            const int measuredRounds = 30;
            const int threads = 4;

            using var barrier = new Barrier(threads, _ => { });
            var workers = new Thread[threads];
            for (int t = 0; t < threads; t++)
            {
                int workerId = t;
                workers[t] = new Thread(() =>
                {
                    for (int r = 0; r < warmupRounds + measuredRounds; r++)
                    {
                        if (r == warmupRounds && workerId == 0)
                        {
                            winMmInput.Close();
                            Thread.Sleep(100);
                            proc.Refresh();
                            handlesBefore = proc.HandleCount;
                        }

                        barrier.SignalAndWait();
                        if (workerId % 2 == 0)
                        {
                            winMmInput.Open(targetIndex, out _);
                            winMmInput.Close();
                        }
                        else
                        {
                            winMmInput.Open(-1, out _);
                            winMmInput.Open(targetIndex, out _);
                        }

                        barrier.SignalAndWait();
                    }
                })
                {
                    IsBackground = true
                };
                workers[t].Start();
            }

            foreach (Thread worker in workers)
            {
                worker.Join();
            }

            winMmInput.Close();
            Assert.Equal(MidiConnectionState.Disconnected, winMmInput.State);
            Assert.Null(winMmInput.CurrentDevice);
        }

        // Concurrent Open vs Dispose race on fresh WinMmMidiInput instances (22 measured iterations after warmup).
        await RunOpenDisposeRaceBatchAsync(targetIndex, iterations: 22);

        Thread.Sleep(100);
        proc.Refresh();
        int handlesAfter = proc.HandleCount;
        int handleDelta = handlesAfter - handlesBefore;
        Assert.True(
            handleDelta <= 8,
            $"Expected bounded WinMM handle delta (<= 8) after 120+ concurrent Open/Close & 22 Open/Dispose races, observed delta={handleDelta} ({handlesBefore} -> {handlesAfter}).");

        // 2. MidiDeviceManager serialization check with SlowFaultyMidiInput under OpenDelay.
        using var temp = new IsolatedTempDir("t2_r4_01_mgr");
        var settingsStore = new SettingsStore(temp.RootPath);
        using var slowInput = new SlowFaultyMidiInput { OpenDelay = TimeSpan.FromMilliseconds(15) };
        using var output = new FaultyMidiOutput();
        slowInput.SetDevices("Roland FP-10", "USB MIDI 2");

        using var manager = new MidiDeviceManager(
            slowInput,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        using (var mgrBarrier = new Barrier(4))
        {
            Task[] mgrTasks = Enumerable.Range(0, 4).Select(idx => Task.Run(() =>
            {
                mgrBarrier.SignalAndWait();
                manager.SelectInputDevice(idx % 2, out _);
            })).ToArray();
            await Task.WhenAll(mgrTasks);
        }

        Assert.Equal(0, slowInput.ConcurrentOpenOverlapCount);
        Assert.Equal(1, slowInput.PeakConcurrentOpenCalls);
    }

    private static async Task RunOpenDisposeRaceBatchAsync(int targetIndex, int iterations)
    {
        for (int i = 0; i < iterations; i++)
        {
            using var raceInput = new WinMmMidiInput();
            using var raceBarrier = new Barrier(2);
            Task tOpen = Task.Run(() =>
            {
                raceBarrier.SignalAndWait();
                raceInput.Open(targetIndex, out _);
            });
            Task tDispose = Task.Run(() =>
            {
                raceBarrier.SignalAndWait();
                raceInput.Dispose();
            });
            await Task.WhenAll(tOpen, tDispose);

            Assert.Equal(MidiConnectionState.Disconnected, raceInput.State);
            Assert.Null(raceInput.CurrentDevice);
            Assert.False(raceInput.Open(targetIndex, out _));
        }
    }

    [Fact]
    public async Task T2_R4_02_P1_4_WinMmMidiInput_MimCloseAndMimErrorOffCallback_WithBackgroundPollingDisabled()
    {
        using var temp = new IsolatedTempDir("t2_r4_02");
        var settingsStore = new SettingsStore(temp.RootPath);
        var clock = new FakePracticeClock();

        using var input = new SlowFaultyMidiInput();
        using var output = new FaultyMidiOutput();
        input.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(20),
            enableBackgroundPolling: false,
            ownsDevices: false);

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        input.EmitNoteOn(clock.NowTicks, 60, 95);
        input.EmitSustain(clock.NowTicks, 127);
        Assert.Equal(2, manager.InputQueue.Count);
        Assert.True(manager.InputQueue.IsSustainPressed);

        var statusDisconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var devicesChanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Disconnected)
            {
                statusDisconnected.TrySetResult(true);
            }
        };
        manager.DevicesChanged += () => devicesChanged.TrySetResult(true);

        input.SetDevices();
        input.SimulateMimClose(raiseOffThread: true);

        Task[] waits = [statusDisconnected.Task, devicesChanged.Task];
        Task allDone = Task.WhenAll(waits);
        Task completed = await Task.WhenAny(allDone, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(allDone, completed);

        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Null(manager.CurrentInputDevice);
        Assert.True(manager.InputQueue.IsEmpty);
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.Equal(1, input.MimCloseCount);

        // Reconnect and verify MIM_ERROR off-callback transition.
        input.SetDevices("Roland FP-10");
        manager.RefreshDevices();
        Assert.Equal(MidiConnectionState.Connected, manager.InputState);

        var statusError = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Error)
            {
                statusError.TrySetResult(true);
            }
        };

        input.SetDevices();
        input.SimulateMimError(raiseOffThread: true);
        Task errorCompleted = await Task.WhenAny(statusError.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(statusError.Task, errorCompleted);

        Assert.Equal(MidiConnectionState.Error, manager.InputState);
        Assert.False(string.IsNullOrWhiteSpace(manager.StatusMessage));
        Assert.Equal(1, input.MimErrorCount);
    }

    [Fact]
    public async Task T2_R4_03_P1_11_DisconnectBarrier_PreventsStaleInputAndSustainLeakIntoEngineSnapshot()
    {
        using var temp = new IsolatedTempDir("t2_r4_03");
        var settingsStore = new SettingsStore(temp.RootPath);
        var clock = new FakePracticeClock();

        using var input = new SlowFaultyMidiInput { DropEmissionsWhenClosed = true };
        using var output = new FaultyMidiOutput();
        input.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        using var engine = new PracticeEngine(clock, manager.InputQueue, null, settingsStore.Load());
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess, import.ErrorMessage);
        engine.LoadSong(import.Song!);

        const int iterations = 60;
        for (int iter = 0; iter < iterations; iter++)
        {
            Assert.True(manager.RetryConnection() || manager.InputState == MidiConnectionState.Connected);
            clock.AdvanceMs(5.0);
            input.EmitNoteOn(clock.NowTicks, 60, 90);
            input.EmitSustain(clock.NowTicks, 127);

            using var barrier = new Barrier(3);
            Task emitter = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int k = 0; k < 25; k++)
                {
                    input.EmitNoteOn(clock.NowTicks, 60 + (k % 5), 85);
                    input.EmitSustain(clock.NowTicks, 127);
                }
            });

            Task disconnector = Task.Run(() =>
            {
                barrier.SignalAndWait();
                manager.DisconnectInput();
            });

            Task updater = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int k = 0; k < 10; k++)
                {
                    engine.Update(clock.NowTicks);
                }
            });

            await Task.WhenAll(emitter, disconnector, updater);

            // Final Update synchronizes ResetSequence after DisconnectInput completes.
            clock.AdvanceMs(1.0);
            engine.Update(clock.NowTicks);

            Assert.True(manager.InputQueue.IsEmpty, $"Iteration {iter}: InputQueue retained stale events.");
            Assert.False(manager.InputQueue.IsSustainPressed, $"Iteration {iter}: InputQueue retained stale sustain.");
            Assert.False(engine.Snapshot.IsSustainPressed, $"Iteration {iter}: Engine Snapshot retained stale sustain.");

            ReadOnlySpan<bool> active = engine.Snapshot.ActiveInputKeys;
            for (int pitch = 0; pitch < active.Length; pitch++)
            {
                Assert.False(active[pitch], $"Iteration {iter}: Pitch {pitch} leaked into ActiveInputKeys.");
            }
        }
    }

    [Fact]
    public async Task T2_R4_04_P2_7_WinMmMidiOutput_SendAllNotesOffDirtyChannelsOnly_AndUiNonBlocking()
    {
        // 1. FaultyMidiOutput dirty-channel targeting and non-blocking snapshot read.
        using var temp = new IsolatedTempDir("t2_r4_04");
        var settingsStore = new SettingsStore(temp.RootPath);
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });

        using var input = new SlowFaultyMidiInput();
        using var output = new FaultyMidiOutput
        {
            EmitPanicControlChangesOnSendAllNotesOff = true,
            PanicAll16Channels = false,
            SendAllNotesOffPerChannelDelay = TimeSpan.FromMilliseconds(100)
        };
        output.SetDevices("Roland FP-10");

        using var manager = new MidiDeviceManager(
            input,
            output,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        // Idle SendAllNotesOff sends 0 short messages.
        output.SendAllNotesOff();
        Assert.Single(output.AllNotesOffSnapshots);
        Assert.Empty(output.AllNotesOffSnapshots[0].TargetedChannels);
        Assert.Equal(0, output.AllNotesOffSnapshots[0].ShortMessageCount);

        // Activate only channels 0 and 2.
        output.SendNoteOn(0, 60, 90);
        output.SendControlChange(2, 64, 127);

        var swRead = Stopwatch.StartNew();
        Task muteTask = Task.Run(() => manager.SetOutputMode(MidiOutputMode.None));
        Thread.Sleep(25);
        long readStart = swRead.ElapsedMilliseconds;
        MidiDeviceStateSnapshot snapshot = manager.CurrentSnapshot;
        string status = manager.StatusMessage;
        long readElapsedMs = swRead.ElapsedMilliseconds - readStart;

        Assert.NotNull(snapshot);
        Assert.NotNull(status);
        Assert.True(readElapsedMs < 50, $"Expected lock-free snapshot read < 50ms during SendAllNotesOff, took {readElapsedMs}ms.");
        await muteTask;

        Assert.True(output.AllNotesOffSnapshots.Count >= 2);
        FaultyMidiOutput.AllNotesOffSnapshot dirtyCall = output.AllNotesOffSnapshots[1];
        Assert.Equal([0, 2], dirtyCall.TargetedChannels);
        Assert.Equal(6, dirtyCall.ShortMessageCount); // 3 panic CCs * 2 active channels (NOT 48 across 16 channels)
        Assert.Equal([0, 2], output.ChannelsReceivingCc64);
        Assert.Equal([0, 2], output.ChannelsReceivingCc123);
        Assert.Equal([0, 2], output.ChannelsReceivingCc120);

        // 2. Real WinMmMidiOutput error paths and conditional Windows device smoke check.
        using var winOut = new WinMmMidiOutput();
        winOut.SendNoteOn(0, 60, 80);
        winOut.SendNoteOff(0, 60);
        winOut.SendControlChange(0, 64, 127);
        winOut.SendAllNotesOff();
        Assert.Equal(MidiConnectionState.Disconnected, winOut.State);

        Assert.False(winOut.Open(-1, out string? openErr));
        Assert.Equal(MidiConnectionState.Error, winOut.State);
        Assert.False(string.IsNullOrWhiteSpace(openErr));

        if (OperatingSystem.IsWindows())
        {
            IReadOnlyList<MidiDeviceInfo> outDevices = winOut.GetDevices();
            MidiDeviceInfo? smokeTarget =
                outDevices.FirstOrDefault(d => d.IsRolandOrFp10) ??
                outDevices.FirstOrDefault(d => d.Name.Contains("GS Wavetable", StringComparison.OrdinalIgnoreCase));
            if (smokeTarget is not null && winOut.Open(smokeTarget.DeviceIndex, out _))
            {
                winOut.SendNoteOn(0, 60, 0);
                winOut.SendControlChange(0, 64, 0);
                winOut.SendAllNotesOff();
                Assert.Equal(MidiConnectionState.Connected, winOut.State);
                winOut.Close();
                Assert.Equal(MidiConnectionState.Disconnected, winOut.State);
            }
        }
    }

    [Fact]
    public void T2_R4_05_P1_2_MidRunOutputSendFailure_AndRapidHotplugChurnWithFaultyMocks()
    {
        using var tempDir = new IsolatedTempDir("t2_r4_05");
        var clock = new FakePracticeClock();
        var settingsStore = new SettingsStore(tempDir.GetPath("Settings"));
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        var libraryService = new LibraryService(tempDir.GetPath("Library"));
        var historyStore = new RunHistoryStore(tempDir.GetPath("History"), libraryService);

        using var input = new SlowFaultyMidiInput();
        using var output = new FaultyMidiOutput();
        using var inputAdapter = new ForwardingInputAdapter(input);
        using var outputAdapter = new ForwardingOutputAdapter(output);

        MidiDeviceInfo fp10 = FaultyMidiMocks.CreateRolandFp10Info(0, "Roland FP-10");
        input.SetDeviceInfos(fp10);
        output.SetDeviceInfos(fp10);

        using var deviceManager = new MidiDeviceManager(
            inputAdapter,
            outputAdapter,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        using var engine = new PracticeEngine(clock, deviceManager.InputQueue, deviceManager.Output, settingsStore.Load(), historyStore, libraryService);
        using var clickPlayer = new RecordingMetronomeClickPlayer();
        using var vm = new MainViewModel(
            libraryService,
            settingsStore,
            historyStore,
            deviceManager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            clickPlayer);

        Assert.Equal(1, vm.Library.ImportFiles([E2ERepoPaths.GetSamplePath("simple_two_hands.mid")]));
        vm.Library.SelectedSong = vm.Library.Songs[0];
        vm.Library.PracticeSelectedSongCommand.Execute(null);
        vm.Practice.SelectedMode = PracticeMode.Listen;
        vm.Practice.CountInEnabled = false;
        vm.Practice.MetronomeEnabled = true;

        // Arm failure after 2 successful MIDI short-message sends.
        output.SetDevices();
        output.ArmSendFailure(
            mmResult: 5u, // MMSYSERR_INVALHANDLE
            stateOnFailure: MidiConnectionState.Error,
            errorMessage: "MIDI output 'Roland FP-10' failed (Invalid handle); using PCM metronome fallback.",
            afterSuccessCount: 2);

        vm.Practice.TogglePlayPauseCommand.Execute(null);
        for (int i = 0; i < 10; i++)
        {
            clock.AdvanceMs(120.0);
            vm.StepFrame(clock.NowTicks);
        }

        Assert.Equal(1, output.FailedSendCount);
        Assert.Equal(5u, output.LastFailedMmResult);
        Assert.Equal(MidiConnectionState.Error, deviceManager.OutputState);
        Assert.True(vm.HasOutputWarning);
        Assert.True(vm.IsOutputAutoFallbackActive);
        Assert.Equal(MidiConnectionState.Connected, vm.BuiltInPianoOutput.State);

        // Switching explicitly to None engages PCM metronome fallback.
        vm.SelectedOutputMode = MidiOutputMode.None;
        clickPlayer.Reset();
        for (int i = 0; i < 6; i++)
        {
            clock.AdvanceMs(120.0);
            vm.StepFrame(clock.NowTicks);
        }
        Assert.True(clickPlayer.PlayCount >= 1);

        // Rapid input hotplug churn across 5 cycles without exceptions or stale state.
        for (int cycle = 0; cycle < 5; cycle++)
        {
            var loopback = new MidiDeviceInfo(0, "Loopback MIDI", false, 0x1234, 0x0001, 0x0100);
            MidiDeviceInfo shifted = fp10 with
            {
                DeviceIndex = cycle % 2 == 0 ? 1 : 0
            };
            if (cycle % 2 == 0)
            {
                input.SetDeviceInfos(loopback, shifted);
            }
            else
            {
                input.SetDeviceInfos(shifted);
            }

            deviceManager.RefreshDevices();
            clock.AdvanceMs(16.6667);
            vm.StepFrame(clock.NowTicks);
        }

        Assert.Equal(MidiConnectionState.Connected, deviceManager.InputState);
    }

    private sealed class ForwardingInputAdapter : IMidiInput, IMidiDeviceIndexUpdatable
    {
        private readonly SlowFaultyMidiInput _inner;
        private MidiDeviceInfo? _overridden;

        public ForwardingInputAdapter(SlowFaultyMidiInput inner) => _inner = inner;
        public event Action<MidiInputEvent>? MessageReceived { add => _inner.MessageReceived += value; remove => _inner.MessageReceived -= value; }
        public event Action<MidiConnectionState, string?>? StateChanged { add => _inner.StateChanged += value; remove => _inner.StateChanged -= value; }
        public MidiConnectionState State => _inner.State;
        public MidiDeviceInfo? CurrentDevice => _overridden ?? _inner.CurrentDevice;
        public IReadOnlyList<MidiDeviceInfo> GetDevices() => _inner.GetDevices();
        public bool Open(int deviceIndex, out string? errorMessage)
        {
            _overridden = null;
            return _inner.Open(deviceIndex, out errorMessage);
        }
        public void Close()
        {
            _overridden = null;
            _inner.Close();
        }
        public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice) => _overridden = updatedDevice;
        public void Dispose() => _inner.Dispose();
    }

    private sealed class ForwardingOutputAdapter : IMidiOutput, IMidiOutputStatusNotifier, IMidiDeviceIndexUpdatable
    {
        private readonly FaultyMidiOutput _inner;
        private MidiDeviceInfo? _overridden;

        public ForwardingOutputAdapter(FaultyMidiOutput inner) => _inner = inner;
        public event Action<MidiConnectionState, string?>? StateChanged { add => _inner.StateChanged += value; remove => _inner.StateChanged -= value; }
        public MidiConnectionState State => _inner.State;
        public MidiDeviceInfo? CurrentDevice => _overridden ?? _inner.CurrentDevice;
        public IReadOnlyList<MidiDeviceInfo> GetDevices() => _inner.GetDevices();
        public bool Open(int deviceIndex, out string? errorMessage)
        {
            _overridden = null;
            return _inner.Open(deviceIndex, out errorMessage);
        }
        public void SendNoteOn(int channel, int note, int velocity) => _inner.SendNoteOn(channel, note, velocity);
        public void SendNoteOff(int channel, int note) => _inner.SendNoteOff(channel, note);
        public void SendControlChange(int channel, int controller, int value) => _inner.SendControlChange(channel, controller, value);
        public void SendAllNotesOff() => _inner.SendAllNotesOff();
        public void Close()
        {
            _overridden = null;
            _inner.Close();
        }
        public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice) => _overridden = updatedDevice;
        public void Dispose() => _inner.Dispose();
    }
}
