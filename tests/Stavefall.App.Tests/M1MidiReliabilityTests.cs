using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stavefall.App.Audio;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Stavefall.Midi.Interop;
using Xunit;
using Xunit.Abstractions;

namespace Stavefall.Core.Tests;

/// <summary>
/// Comprehensive Milestone 1 unit, concurrency, fault-injection, and hardware probe tests
/// covering WinMM MIDI input/output reliability, <see cref="MidiDeviceManager"/> lock-free snapshots,
/// and <see cref="WinMmWaveClickPlayer"/> safety.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class M1MidiReliabilityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    /// <summary>Initializes a new test instance with an isolated temporary storage directory.</summary>
    public M1MidiReliabilityTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_m1_midi",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>Cleans up temporary test storage.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task P1_1_ConcurrentOpenAndClose_SerializesLifecycleAndLeavesZeroHandles()
    {
        using var midiInput = new WinMmMidiInput();
        FieldInfo handleField = typeof(WinMmMidiInput).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo acceptingField = typeof(WinMmMidiInput).GetField("_acceptingMessages", BindingFlags.Instance | BindingFlags.NonPublic)!;

        IReadOnlyList<MidiDeviceInfo> devices = midiInput.GetDevices();
        int targetIdx = devices.Count > 0 ? devices[0].DeviceIndex : -1;

        var exceptions = new ConcurrentQueue<Exception>();
        for (int iter = 0; iter < 20; iter++)
        {
            Task[] workers = Enumerable.Range(0, 4)
                .Select(t => Task.Run(() =>
                {
                    try
                    {
                        if (t % 2 == 0)
                        {
                            _ = midiInput.Open(targetIdx, out _);
                        }
                        else
                        {
                            midiInput.Close();
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                }))
                .ToArray();

            await Task.WhenAll(workers);
            midiInput.Close();
            Assert.Equal(IntPtr.Zero, (IntPtr)handleField.GetValue(midiInput)!);
            Assert.Equal(0, (int)acceptingField.GetValue(midiInput)!);
            Assert.Equal(MidiConnectionState.Disconnected, midiInput.State);
        }

        Assert.Empty(exceptions);
    }

    [Fact]
    public void P1_2_WinMmMidiOutput_SendFailurePropagatesErrorAndEngagesPcmMetronomeFallback()
    {
        var input = new FakeMidiInput();
        var winMmOutput = new WinMmMidiOutput();
        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { OutputMode = MidiOutputMode.PianoMidiOut });
        var clickPlayer = new RecordingClickPlayer();

        var simulatedDevice = new MidiDeviceInfo(0, "Simulated FP-10 Out", true);
        winMmOutput.SetSimulatedOpenHandleForTest((IntPtr)0x1234, simulatedDevice);

        using var manager = new MidiDeviceManager(
            input,
            winMmOutput,
            store,
            debounceDelay: TimeSpan.FromSeconds(30),
            ownsDevices: false);

        // Re-apply simulated handle after initial refresh (which closes unknown device).
        winMmOutput.SetSimulatedOpenHandleForTest((IntPtr)0x1234, simulatedDevice);
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, manager.InputQueue, winMmOutput);

        using var vm = new MainViewModel(
            new LibraryService(Path.Combine(_tempDir, "lib")),
            store,
            new RunHistoryStore(Path.Combine(_tempDir, "hist")),
            manager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            clickPlayer);

        // Make sure manager reflects Connected before fault injection.
        var stateChangedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.OutputState == MidiConnectionState.Error)
            {
                stateChangedTcs.TrySetResult(true);
            }
        };

        // Trigger midiOutShortMsg failure (MMSYSERR_INVALHANDLE = 5) on simulated invalid handle.
        winMmOutput.SendNoteOn(0, 60, 80);

        FieldInfo handleField = typeof(WinMmMidiOutput).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Equal(IntPtr.Zero, (IntPtr)handleField.GetValue(winMmOutput)!);
        Assert.Equal(MidiConnectionState.Error, winMmOutput.State);
        Assert.Null(winMmOutput.CurrentDevice);
        Assert.Equal(MidiConnectionState.Error, manager.OutputState);
        Assert.False(string.IsNullOrWhiteSpace(manager.WarningMessage));
        Assert.Contains("fallback", manager.WarningMessage, StringComparison.OrdinalIgnoreCase);

        // With R1 Built-in Piano auto-fallback wired, PianoMidiOut error automatically engages BuiltInPianoOutput.
        Assert.True(vm.IsOutputAutoFallbackActive);
        Assert.Equal(MidiConnectionState.Connected, vm.BuiltInPianoOutput.State);

        // Load a song with metronome enabled and advance 1 beat -> built-in audio fallback plays cleanly,
        // and switching to OutputMode.None engages the injected PCM metronome click player.
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(true);
        engine.Play();
        engine.Update(clock.NowTicks);

        manager.SetOutputMode(MidiOutputMode.None);
        clock.AdvanceMs(600);
        engine.Update(clock.NowTicks);

        Assert.True(clickPlayer.PlayCount >= 1);
    }

    [Fact]
    public void P1_3_And_P2_12_DuplicateDeviceDisambiguation_AndHotplugIndexShiftWithoutReopening()
    {
        var input = new FakeMidiInput();
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        // Two identical-name input devices with distinct hardware IDs and identical-name outputs.
        var devA = new MidiDeviceInfo(0, "USB MIDI", false, ManufacturerId: 0x0001, ProductId: 0x0010, DriverVersion: 1);
        var devB = new MidiDeviceInfo(1, "USB MIDI", false, ManufacturerId: 0x0001, ProductId: 0x0020, DriverVersion: 1);
        input.Devices.Add(devA);
        input.Devices.Add(devB);

        var outA = new MidiDeviceInfo(0, "USB MIDI", false, ManufacturerId: 0x0001, ProductId: 0x0010, DriverVersion: 1);
        var outB = new MidiDeviceInfo(1, "USB MIDI", false, ManufacturerId: 0x0001, ProductId: 0x0020, DriverVersion: 1);
        output.Devices.Add(outA);
        output.Devices.Add(outB);

        using var manager = new MidiDeviceManager(input, output, store);
        Assert.True(devB.HasHardwareIds);
        Assert.Equal("USB MIDI", devB.DisambiguatedName);

        var sameHwDup = new MidiDeviceInfo(2, "USB MIDI", false, DuplicateOrdinal: 1);
        Assert.Equal("USB MIDI (#2)", sameHwDup.DisambiguatedName);

        Assert.True(manager.SelectInputDevice(1, out _));
        Assert.True(manager.SelectOutputDevice(1, out _));
        Assert.Equal(1, manager.CurrentInputDevice?.DeviceIndex);
        Assert.Equal((ushort)0x0020, manager.CurrentInputDevice?.ProductId);

        int inputOpensBeforeShift = input.OpenCallCount;
        int outputOpensBeforeShift = output.OpenCallCount;

        // Prepend a new device at index 0, shifting devB/outB from index 1 -> index 2.
        input.Devices.Clear();
        input.Devices.Add(new MidiDeviceInfo(0, "Loopback In", false));
        input.Devices.Add(devA with
        {
            DeviceIndex = 1
        });
        input.Devices.Add(devB with
        {
            DeviceIndex = 2
        });

        output.Devices.Clear();
        output.Devices.Add(new MidiDeviceInfo(0, "Loopback Out", false));
        output.Devices.Add(outA with
        {
            DeviceIndex = 1
        });
        output.Devices.Add(outB with
        {
            DeviceIndex = 2
        });

        manager.RefreshDevices();

        Assert.Equal(MidiConnectionState.Connected, manager.InputState);
        Assert.Equal(MidiConnectionState.Connected, manager.OutputState);
        Assert.Equal(2, manager.CurrentInputDevice?.DeviceIndex);
        Assert.Equal(2, manager.CurrentOutputDevice?.DeviceIndex);
        Assert.Equal(inputOpensBeforeShift, input.OpenCallCount);
        Assert.Equal(outputOpensBeforeShift, output.OpenCallCount);

        // Now unplug devB specifically while devA remains -> disconnect MUST be detected (does not match devA!).
        input.Devices.RemoveAt(2);
        manager.RefreshDevices();

        Assert.Equal(MidiConnectionState.Disconnected, manager.InputState);
        Assert.Null(manager.CurrentInputDevice);
    }

    [Fact]
    public void P1_3_WinMmDeviceIndexUpdatable_UpdatesCurrentDeviceIndexWithoutReopening()
    {
        using var winMmInput = new WinMmMidiInput();
        using var winMmOutput = new WinMmMidiOutput();

        var initialIn = new MidiDeviceInfo(1, "Roland FP-10", true, 1, 0x67, 1, 0);
        var initialOut = new MidiDeviceInfo(1, "Roland FP-10", true, 1, 0x66, 1, 0);
        winMmInput.SetSimulatedOpenStateForTest((IntPtr)0x1010, initialIn);
        winMmOutput.SetSimulatedOpenHandleForTest((IntPtr)0x2020, initialOut);

        var shiftedIn = initialIn with
        {
            DeviceIndex = 3
        };
        var shiftedOut = initialOut with
        {
            DeviceIndex = 4
        };
        ((IMidiDeviceIndexUpdatable)winMmInput).UpdateCurrentDeviceInfo(shiftedIn);
        ((IMidiDeviceIndexUpdatable)winMmOutput).UpdateCurrentDeviceInfo(shiftedOut);

        Assert.Equal(3, winMmInput.CurrentDevice?.DeviceIndex);
        Assert.Equal(4, winMmOutput.CurrentDevice?.DeviceIndex);

        // Reset simulated handles to Zero so Dispose doesn't touch fake handles unnecessarily (though BestEffort handles it).
        winMmInput.SetSimulatedOpenStateForTest(IntPtr.Zero, shiftedIn);
        winMmOutput.SetSimulatedOpenHandleForTest(IntPtr.Zero, shiftedOut);
    }

    [Fact]
    public async Task P1_4_WinMmMidiInput_HandlesMimCloseAndMimErrorOffCallbackThread_AndAllocatesZeroBytesOnMimData()
    {
        var clock = new FakePracticeClock();
        using var winMmInput = new WinMmMidiInput(clock);
        var fakeOutput = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(
            winMmInput,
            fakeOutput,
            store,
            enableBackgroundPolling: false);

        // 1. Test MIM_CLOSE off-callback disconnect
        IntPtr simHandle1 = (IntPtr)0x7001;
        winMmInput.SetSimulatedOpenStateForTest(simHandle1, new MidiDeviceInfo(0, "FP-10", true));
        manager.InputQueue.Enqueue(new MidiInputEvent(10, 0xB0, 64, 127, MidiEventKind.Sustain));
        Assert.True(manager.InputQueue.IsSustainPressed);

        // Verify MIM_DATA allocates 0 bytes on callback hot path
        winMmInput.SimulateNativeCallbackForTest(simHandle1, WinMmInterop.MIM_DATA, (UIntPtr)0x00643C90u, UIntPtr.Zero);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            winMmInput.SimulateNativeCallbackForTest(simHandle1, WinMmInterop.MIM_DATA, (UIntPtr)0x00643C90u, UIntPtr.Zero);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);

        var disconnectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Disconnected)
            {
                disconnectedTcs.TrySetResult(true);
            }
        };

        winMmInput.SimulateNativeCallbackForTest(simHandle1, WinMmInterop.MIM_CLOSE, UIntPtr.Zero, UIntPtr.Zero);
        Task completedClose = await Task.WhenAny(disconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(disconnectedTcs.Task, completedClose);
        Assert.Equal(MidiConnectionState.Disconnected, winMmInput.State);
        Assert.True(manager.InputQueue.IsEmpty);
        Assert.False(manager.InputQueue.IsSustainPressed);
        Assert.Equal("No MIDI piano connected.", manager.StatusMessage);

        // 2. Test MIM_ERROR resilience to single transient glitch byte + off-callback error transition after consecutive threshold
        IntPtr simHandle2 = (IntPtr)0x7002;
        winMmInput.SetSimulatedOpenStateForTest(simHandle2, new MidiDeviceInfo(0, "FP-10", true));
        var errorTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.StatusChanged += () =>
        {
            if (manager.InputState == MidiConnectionState.Error)
            {
                errorTcs.TrySetResult(true);
            }
        };

        // Single transient MIM_ERROR must NOT tear down the port (AUD-P0-05).
        winMmInput.SimulateNativeCallbackForTest(simHandle2, WinMmInterop.MIM_ERROR, (UIntPtr)0x000000F1u, UIntPtr.Zero);
        Assert.Equal(MidiConnectionState.Connected, winMmInput.State);

        // Sustained consecutive MIM_ERROR burst reaching ConsecutiveErrorThreshold triggers off-callback Error transition.
        for (int i = 1; i < WinMmMidiInput.ConsecutiveErrorThreshold; i++)
        {
            winMmInput.SimulateNativeCallbackForTest(simHandle2, WinMmInterop.MIM_ERROR, UIntPtr.Zero, UIntPtr.Zero);
        }
        Task completedErr = await Task.WhenAny(errorTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(errorTcs.Task, completedErr);
        Assert.Equal(MidiConnectionState.Error, winMmInput.State);
        Assert.Contains("error", manager.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task P1_6_WinMmWaveClickPlayer_FinalizerFreesPinnedHandlesAndConcurrentPlayClickDisposeIsSafe()
    {
        WeakReference[] refs = CreateClickPlayersNoInlining(50);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (refs.All(static r => !r.IsAlive))
            {
                break;
            }

            await Task.Delay(20);
        }

        Assert.All(refs, static r => Assert.False(r.IsAlive));

        // Stress concurrent PlayClick + Dispose across 10,000 iterations with 0 exceptions.
        var exceptions = new ConcurrentQueue<Exception>();
        using var player = new WinMmWaveClickPlayer();
        using var gate = new ManualResetEventSlim(false);

        Task caller = Task.Run(() =>
        {
            gate.Wait();
            for (int i = 0; i < 10_000; i++)
            {
                try
                {
                    player.PlayClick(i % 2 == 0);
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            }
        });

        Task disposer = Task.Run(() =>
        {
            gate.Wait();
            Thread.Yield();
            try
            {
                player.Dispose();
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        });

        gate.Set();
        await Task.WhenAll(caller, disposer);
        Assert.Empty(exceptions);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateClickPlayersNoInlining(int count)
    {
        var list = new WeakReference[count];
        for (int i = 0; i < count; i++)
        {
            var p = new WinMmWaveClickPlayer();
            list[i] = new WeakReference(p);
        }

        return list;
    }

    [Fact]
    public async Task P1_11_StaleEventBarrier_PreventsPreClearEventsAfterDisconnect()
    {
        var clock = new FakePracticeClock();
        using var winMmInput = new WinMmMidiInput(clock);
        var output = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);
        using var manager = new MidiDeviceManager(winMmInput, output, store);

        for (int iter = 0; iter < 250; iter++)
        {
            IntPtr h = (IntPtr)(0x8000 + iter);
            winMmInput.SetSimulatedOpenStateForTest(h, new MidiDeviceInfo(0, "FP-10", true));

            using var barrier = new Barrier(2);
            Task producer = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int n = 0; n < 20; n++)
                {
                    winMmInput.SimulateNativeCallbackForTest(h, WinMmInterop.MIM_DATA, (UIntPtr)0x00643C90u, UIntPtr.Zero);
                }
            });

            Task closer = Task.Run(() =>
            {
                barrier.SignalAndWait();
                manager.DisconnectInput();
            });

            await Task.WhenAll(producer, closer);

            // Once DisconnectInput has completed (and producer finished), queue MUST be empty!
            Assert.True(manager.InputQueue.IsEmpty);
        }
    }

    [Fact]
    public async Task P0_6_SlowDriverOperations_NeverBlockSnapshotReadersOrProduceTornState()
    {
        var slowInput = new SlowFakeMidiInput(delayMs: 80);
        slowInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var slowOutput = new SlowFakeMidiOutput(delayMs: 80);
        slowOutput.Devices.Add(new MidiDeviceInfo(0, "Microsoft GS Wavetable Synth", false));
        var store = new SettingsStore(_tempDir);

        using var manager = new MidiDeviceManager(slowInput, slowOutput, store);

        // Verify DevicesChanged subscriber calling RefreshDevices() does not deadlock.
        int reentrantCalls = 0;
        manager.DevicesChanged += () =>
        {
            if (Interlocked.Increment(ref reentrantCalls) == 1)
            {
                manager.RefreshDevices();
            }
        };

        using var cts = new CancellationTokenSource();
        var tornErrors = new ConcurrentQueue<string>();
        double maxReadMs = 0.0;

        Task backgroundDriverTask = Task.Run(() =>
        {
            for (int i = 0; i < 4; i++)
            {
                manager.SetOutputMode(i % 2 == 0 ? MidiOutputMode.None : MidiOutputMode.GsWavetableSynth);
                manager.RefreshDevices();
            }
        });

        Task uiReaderTask = Task.Run(() =>
        {
            var sw = new Stopwatch();
            while (!backgroundDriverTask.IsCompleted && !cts.IsCancellationRequested)
            {
                sw.Restart();
                MidiDeviceStateSnapshot snap = manager.CurrentSnapshot;
                _ = manager.InputDevices;
                _ = manager.OutputDevices;
                _ = manager.StatusMessage;
                _ = manager.WarningMessage;
                sw.Stop();

                if (sw.Elapsed.TotalMilliseconds > maxReadMs)
                {
                    maxReadMs = sw.Elapsed.TotalMilliseconds;
                }

                if (snap.OutputMode == MidiOutputMode.None && snap.OutputState == MidiConnectionState.Connected)
                {
                    tornErrors.Enqueue("Torn state: OutputMode==None while OutputState==Connected.");
                }
            }
        });

        await Task.WhenAll(backgroundDriverTask, uiReaderTask);
        Assert.Empty(tornErrors);
        // Reads must never block on 80ms WinMM Sleep calls.
        Assert.True(maxReadMs < 60.0, $"Expected lock-free snapshot reads < 60ms (80ms driver delay), observed {maxReadMs:F2}ms");
    }

    [Fact]
    public void P2_7_WinMmMidiOutput_SendAllNotesOffTargetsOnlyDirtyChannels()
    {
        using var midiOutput = new WinMmMidiOutput();
        midiOutput.SetSimulatedOpenHandleForTest((IntPtr)0x1234, new MidiDeviceInfo(0, "Simulated", false));

        // Idle output: SendAllNotesOff sends 0 messages and does NOT trigger invalid-handle error!
        Assert.Equal((ushort)0, midiOutput.DirtyChannelsMaskForTest);
        midiOutput.SendAllNotesOff();
        Assert.Equal(MidiConnectionState.Connected, midiOutput.State);

        // Clean up simulated handle before testing dirty channels on GS Synth if available.
        midiOutput.SetSimulatedOpenHandleForTest(IntPtr.Zero, new MidiDeviceInfo(0, "Simulated", false));
        midiOutput.Close();

        // If GS Synth is present, exercise real WinMM dirty channel mask + clearing.
        MidiDeviceInfo? gsSynth = midiOutput.GetDevices().FirstOrDefault(
            static d => d.Name.Contains("Microsoft GS Wavetable Synth", StringComparison.OrdinalIgnoreCase));
        if (gsSynth is not null && midiOutput.Open(gsSynth.DeviceIndex, out _))
        {
            Assert.Equal((ushort)0, midiOutput.DirtyChannelsMaskForTest);
            midiOutput.SendNoteOn(2, 60, 0);
            midiOutput.SendControlChange(9, 64, 0);
            Assert.Equal((ushort)((1 << 2) | (1 << 9)), midiOutput.DirtyChannelsMaskForTest);

            midiOutput.SendAllNotesOff();
            Assert.Equal((ushort)0, midiOutput.DirtyChannelsMaskForTest);
            Assert.Equal(MidiConnectionState.Connected, midiOutput.State);
            midiOutput.Close();
        }
    }

    [Fact]
    public void P2_9_P3_3_P2_13_CcFilteringHalfPedalMidiInOpenUintAndStatusMessage()
    {
        // P3-3: WinMmInterop.midiInOpen parameter 2 must be 32-bit uint (not UIntPtr).
        MethodInfo midiInOpen = typeof(WinMmInterop).GetMethod("midiInOpen", BindingFlags.Static | BindingFlags.NonPublic)!;
        ParameterInfo[] parameters = midiInOpen.GetParameters();
        Assert.Equal(typeof(uint), parameters[1].ParameterType);

        // P2-9: Idle CCs (1, 7, 11, 66, 67, 121) are filtered out; CC 64, 120, 123 pass through.
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x004001B0u, out _)); // CC 1
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x006407B0u, out _)); // CC 7
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x007F42B0u, out _)); // CC 66
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x007F43B0u, out _)); // CC 67
        Assert.False(MidiInputEvent.TryFromRawMessage(100, 0x000079B0u, out _)); // CC 121

        Assert.True(MidiInputEvent.TryFromRawMessage(101, 0x000078B0u, out MidiInputEvent allSoundOff));
        Assert.True(allSoundOff.IsAllSoundOff);
        Assert.True(allSoundOff.IsAllNotesOrSoundOff);

        Assert.True(MidiInputEvent.TryFromRawMessage(102, 0x00007BB2u, out MidiInputEvent allNotesOff));
        Assert.True(allNotesOff.IsAllNotesOff);
        Assert.Equal(2, allNotesOff.Channel);

        // P3-3: Half-pedal CC 64 (1..63) preserves IsSustainPressed == false while exposing SustainValue & IsHalfPedal.
        Assert.True(MidiInputEvent.TryFromRawMessage(103, 0x002A40B0u, out MidiInputEvent halfPedal)); // value 42
        Assert.True(halfPedal.IsSustain);
        Assert.False(halfPedal.IsSustainPressed);
        Assert.True(halfPedal.IsHalfPedal);
        Assert.True(halfPedal.IsSustainEngagedOrHalfPedal);
        Assert.Equal((byte)42, halfPedal.SustainValue);

        var queue = new MidiInputQueue();
        queue.Enqueue(halfPedal);
        Assert.False(queue.IsSustainPressed);
        Assert.Equal(42, queue.SustainPedalValue);
        Assert.True(queue.IsHalfPedalActive);

        // P2-13: Disconnected status message does NOT falsely claim computer keyboard fallback is active.
        var inFake = new FakeMidiInput();
        var outFake = new FakeMidiOutput();
        var store = new SettingsStore(_tempDir);
        using var manager = new MidiDeviceManager(inFake, outFake, store);
        Assert.Equal("No MIDI piano connected.", manager.StatusMessage);
        Assert.DoesNotContain("keyboard fallback", manager.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task M1_Fix1_WinMmMidiOutput_ConcurrentOpenDisposeAndSend_NeverDeadlocksOrThrows()
    {
        for (int iter = 0; iter < 25; iter++)
        {
            using var midiOutput = new WinMmMidiOutput();
            IReadOnlyList<MidiDeviceInfo> devices = midiOutput.GetDevices();
            int targetIdx = devices.Count > 0 ? devices[0].DeviceIndex : -1;

            midiOutput.SetSimulatedOpenHandleForTest(IntPtr.Zero, new MidiDeviceInfo(0, "Sim", false));

            using var gate = new ManualResetEventSlim(false);
            var exceptions = new ConcurrentQueue<Exception>();

            Task opener = Task.Run(() =>
            {
                gate.Wait();
                try
                {
                    for (int i = 0; i < 5; i++)
                    {
                        _ = midiOutput.Open(targetIdx, out _);
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            });

            Task sender = Task.Run(() =>
            {
                gate.Wait();
                try
                {
                    for (int i = 0; i < 200; i++)
                    {
                        midiOutput.SendNoteOn(0, 60, 80);
                        midiOutput.SendAllNotesOff();
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            });

            Task disposer = Task.Run(() =>
            {
                gate.Wait();
                try
                {
                    Thread.Yield();
                    midiOutput.Dispose();
                }
                catch (Exception ex)
                {
                    exceptions.Enqueue(ex);
                }
            });

            gate.Set();
            Task all = Task.WhenAll(opener, sender, disposer);
            Task completed = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(all, completed);
            Assert.Empty(exceptions);
            Assert.Equal(MidiConnectionState.Disconnected, midiOutput.State);
            Assert.Null(midiOutput.CurrentDevice);
        }
    }

    [Fact]
    public void M1_Fix2_SelectOutputDeviceFailure_PreservesInputPortBusyAndErrorStatusMessage()
    {
        // 1. Input in PortBusy -> invalid SelectOutputDevice sets WarningMessage without overwriting StatusMessage.
        var input = new FakeMidiInput { NextOpenPortBusy = true };
        input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var output = new FakeMidiOutput();
        var store = new SettingsStore(Path.Combine(_tempDir, "fix2_busy"));

        using var managerBusy = new MidiDeviceManager(input, output, store);
        Assert.Equal(MidiConnectionState.PortBusy, managerBusy.InputState);
        string expectedBusyStatus = managerBusy.StatusMessage;
        Assert.Contains("already in use", expectedBusyStatus, StringComparison.OrdinalIgnoreCase);

        bool selected = managerBusy.SelectOutputDevice(99, out string? outErr);
        Assert.False(selected);
        Assert.False(string.IsNullOrWhiteSpace(outErr));
        Assert.Equal(expectedBusyStatus, managerBusy.StatusMessage);
        Assert.Equal(outErr, managerBusy.WarningMessage);

        // 2. Input in Error -> invalid SelectOutputDevice sets WarningMessage without overwriting StatusMessage.
        var inputErr = new FakeMidiInput { NextOpenError = "Input hardware failure X" };
        inputErr.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        var outputErr = new FakeMidiOutput();
        var storeErr = new SettingsStore(Path.Combine(_tempDir, "fix2_err"));

        using var managerErr = new MidiDeviceManager(inputErr, outputErr, storeErr);
        Assert.Equal(MidiConnectionState.Error, managerErr.InputState);
        Assert.Equal("Input hardware failure X", managerErr.StatusMessage);

        Assert.False(managerErr.SelectOutputDevice(99, out string? outErr2));
        Assert.Equal("Input hardware failure X", managerErr.StatusMessage);
        Assert.Equal(outErr2, managerErr.WarningMessage);
    }

    [Fact]
    public async Task M1_Fix4_WinMmMidiInput_CloseClearsPendingDisconnect_SoReusedHandleIsNotStaleDisconnected()
    {
        using var winMmInput = new WinMmMidiInput();
        IntPtr reusedHandle = (IntPtr)0x7777;
        var device = new MidiDeviceInfo(0, "FP-10", true);

        winMmInput.SetSimulatedOpenStateForTest(reusedHandle, device);
        // Simulate MIM_CLOSE (queues ThreadPool disconnect for reusedHandle).
        winMmInput.SimulateNativeCallbackForTest(reusedHandle, WinMmInterop.MIM_CLOSE, UIntPtr.Zero, UIntPtr.Zero);

        // Immediately close and re-open with the exact same handle value before/around queued callback execution.
        winMmInput.SetSimulatedOpenStateForTest(IntPtr.Zero, device);
        winMmInput.Close();
        winMmInput.SetSimulatedOpenStateForTest(reusedHandle, device);

        await Task.Delay(100);

        Assert.Equal(MidiConnectionState.Connected, winMmInput.State);
        Assert.Equal(device, winMmInput.CurrentDevice);

        // Clean up fake handle before Dispose.
        winMmInput.SetSimulatedOpenStateForTest(IntPtr.Zero, device);
    }

    [Fact]
    public void P4B_WinMmMidiOutput_StaleEpochSendFailure_DoesNotClobberConcurrentOpenState()
    {
        using var midiOutput = new WinMmMidiOutput();
        var oldDevice = new MidiDeviceInfo(0, "Old Out", false);
        var newDevice = new MidiDeviceInfo(1, "New Out", false);

        midiOutput.SetSimulatedOpenHandleForTest((IntPtr)0x1234, oldDevice);
        FieldInfo openEpochField = typeof(WinMmMidiOutput).GetField("_openEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        long staleEpoch = (long)openEpochField.GetValue(midiOutput)!;

        // Simulate a concurrent Open() completing before the stale HandleSendFailure acquires _stateLock.
        midiOutput.SetSimulatedOpenHandleForTest((IntPtr)0x5678, newDevice);

        int stateChangedCount = 0;
        midiOutput.StateChanged += (_, _) => Interlocked.Increment(ref stateChangedCount);

        MethodInfo handleSendFailure = typeof(WinMmMidiOutput).GetMethod("HandleSendFailure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        handleSendFailure.Invoke(midiOutput, [(IntPtr)0x1234, staleEpoch, 5u]);

        Assert.Equal(MidiConnectionState.Connected, midiOutput.State);
        Assert.Equal(newDevice, midiOutput.CurrentDevice);
        Assert.Equal(0, stateChangedCount);

        // Reset simulated handle before Dispose.
        midiOutput.SetSimulatedOpenHandleForTest(IntPtr.Zero, newDevice);
        midiOutput.Close();
    }

    [Fact]
    public async Task RolandFp10HardwareProbe_ConcurrentOpenAndDirtyAllNotesOff_ZeroLeakedHandles()
    {
        // 1. Deterministic hardware-independent baseline (always runs even without a physical Roland/FP-10 attached):
        // Verify concurrent Open/Dispose races leave zero native handle balance and zero kernel Event handle leaks,
        // and verify WinMmMidiOutput dirty-channel tracking resets cleanly on Close().
        using (var probeInput = new WinMmMidiInput())
        {
            IReadOnlyList<MidiDeviceInfo> enumeratedInputs = probeInput.GetDevices();
            int probeTargetIndex = enumeratedInputs.Count > 0 ? enumeratedInputs[0].DeviceIndex : -1;

            // Warmup ThreadPool + WinMM once before capturing baseline OS handles.
            for (int w = 0; w < 2; w++)
            {
                using var warm = new WinMmMidiInput();
                warm.Open(probeTargetIndex, out _);
                warm.Dispose();
            }

            using var baselineProc = Process.GetCurrentProcess();
            Thread.Sleep(50);
            baselineProc.Refresh();
            int handlesBeforeRace = baselineProc.HandleCount;

            for (int i = 0; i < 24; i++)
            {
                using var raceInput = new WinMmMidiInput();
                using var raceBarrier = new Barrier(2);
                Task openTask = Task.Run(() =>
                {
                    raceBarrier.SignalAndWait();
                    _ = raceInput.Open(probeTargetIndex, out _);
                });
                Task disposeTask = Task.Run(() =>
                {
                    raceBarrier.SignalAndWait();
                    raceInput.Dispose();
                });
                await Task.WhenAll(openTask, disposeTask);

                Assert.Equal(0, raceInput.NativeOpenHandleBalanceForTest);
                Assert.Equal(MidiConnectionState.Disconnected, raceInput.State);
                Assert.Null(raceInput.CurrentDevice);
                Assert.False(raceInput.Open(probeTargetIndex, out _));
            }

            Thread.Sleep(50);
            baselineProc.Refresh();
            int raceDelta = baselineProc.HandleCount - handlesBeforeRace;
            Assert.True(
                raceDelta <= 8,
                $"Expected bounded OS handle delta (<= 8) across 24 WinMmMidiInput Open/Dispose races, observed delta={raceDelta}.");
        }

        using (var simOutput = new WinMmMidiOutput())
        {
            var simDevice = new MidiDeviceInfo(0, "Simulated FP-10 Out", true);
            simOutput.SetSimulatedOpenHandleForTest((IntPtr)0x2468, simDevice);
            Assert.Equal(0, simOutput.DirtyChannelsMaskForTest);
            simOutput.SendControlChange(0, 64, 0); // Triggers invalid-handle send failure cleanup without throwing.
            Assert.Equal(0, simOutput.DirtyChannelsMaskForTest);
            Assert.Equal(MidiConnectionState.Error, simOutput.State);
            simOutput.Close();
            Assert.Equal(MidiConnectionState.Disconnected, simOutput.State);
        }

        // 2. Live physical Roland/FP-10 hardware probe whenever attached on Windows.
        if (!OperatingSystem.IsWindows())
        {
            _output.WriteLine("Deterministic WinMM baseline passed; live Roland/FP-10 hardware probe is Windows-only.");
            return;
        }

        using var midiInput = new WinMmMidiInput();
        using var midiOutput = new WinMmMidiOutput();

        IReadOnlyList<MidiDeviceInfo> inputs = midiInput.GetDevices();
        IReadOnlyList<MidiDeviceInfo> outputs = midiOutput.GetDevices();

        MidiDeviceInfo? fp10In = inputs.FirstOrDefault(static d => d.IsRolandOrFp10);
        MidiDeviceInfo? fp10Out = outputs.FirstOrDefault(static d => d.IsRolandOrFp10);

        if (fp10In is null)
        {
            _output.WriteLine("Deterministic WinMM baseline passed; no physical Roland/FP-10 MIDI input detected on this host for extended hardware probe.");
            return;
        }

        _output.WriteLine(
            $"FP-10 Input detected: idx={fp10In.DeviceIndex}, name='{fp10In.Name}', wMid=0x{fp10In.ManufacturerId:X4}, wPid=0x{fp10In.ProductId:X4}, ver=0x{fp10In.DriverVersion:X8}, ord={fp10In.DuplicateOrdinal}");
        Assert.True(fp10In.HasHardwareIds);
        Assert.Equal(0, fp10In.DuplicateOrdinal);

        // Run 4 persistent threads racing 15 + 30 iterations of Open() simultaneously (after warming WinMM on those same 4 threads).
        using var proc = Process.GetCurrentProcess();
        int baselineHandles = 0;
        int midHandles = 0;
        int finalHandles = 0;

        RunConcurrentOpenRaceWithWarmup(
            midiInput,
            fp10In.DeviceIndex,
            threadCount: 4,
            warmupIterations: 2,
            phase1Iterations: 15,
            phase2Iterations: 30,
            onAfterWarmup: () => { midiInput.Close(); Thread.Sleep(100); proc.Refresh(); baselineHandles = proc.HandleCount; },
            onAfterPhase1: () => { midiInput.Close(); Thread.Sleep(100); proc.Refresh(); midHandles = proc.HandleCount; },
            onAfterPhase2: () => { midiInput.Close(); Thread.Sleep(100); proc.Refresh(); finalHandles = proc.HandleCount; });

        int delta15 = midHandles - baselineHandles;
        int delta45 = finalHandles - baselineHandles;
        int nativeBalance = midiInput.NativeOpenHandleBalanceForTest;
        _output.WriteLine($"FP-10 concurrent Open (180 calls): nativeHandleBalance={nativeBalance}, osHandleDelta15={delta15}, osHandleDelta45={delta45} (baseline={baselineHandles}, final={finalHandles})");

        Assert.Equal(0, nativeBalance);
        Assert.True(delta45 < 25, $"Detected potential HMIDIIN handle leak: delta15={delta15}, delta45={delta45}");

        if (fp10Out is not null)
        {
            _output.WriteLine(
                $"FP-10 Output detected: idx={fp10Out.DeviceIndex}, name='{fp10Out.Name}', wMid=0x{fp10Out.ManufacturerId:X4}, wPid=0x{fp10Out.ProductId:X4}");
            Assert.True(fp10Out.HasHardwareIds);
            Assert.True(midiOutput.Open(fp10Out.DeviceIndex, out string? outErr), outErr);

            var sw = Stopwatch.StartNew();
            midiOutput.SendAllNotesOff(); // idle: 0 calls
            double idleMs = sw.Elapsed.TotalMilliseconds;

            midiOutput.SendControlChange(0, 64, 0);
            sw.Restart();
            midiOutput.SendAllNotesOff(); // 1 dirty channel: 3 calls
            double dirty1Ms = sw.Elapsed.TotalMilliseconds;

            _output.WriteLine($"FP-10 SendAllNotesOff timing: idle={idleMs:F4}ms, 1-dirty-channel={dirty1Ms:F4}ms");
            midiOutput.Close();
        }
    }

    private static void RunConcurrentOpenRaceWithWarmup(
        WinMmMidiInput midiInput,
        int deviceIndex,
        int threadCount,
        int warmupIterations,
        int phase1Iterations,
        int phase2Iterations,
        Action onAfterWarmup,
        Action onAfterPhase1,
        Action onAfterPhase2)
    {
        int phase = 0;
        using var barrier = new Barrier(threadCount, _ =>
        {
            if (phase == warmupIterations)
            {
                onAfterWarmup();
            }
            else if (phase == warmupIterations + phase1Iterations)
            {
                onAfterPhase1();
            }
            else if (phase == warmupIterations + phase1Iterations + phase2Iterations)
            {
                onAfterPhase2();
            }

            phase++;
        });

        int total = warmupIterations + phase1Iterations + phase2Iterations;
        var threads = new Thread[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            threads[t] = new Thread(() =>
            {
                for (int i = 0; i <= total; i++)
                {
                    barrier.SignalAndWait();
                    if (i < total)
                    {
                        _ = midiInput.Open(deviceIndex, out _);
                    }
                }
            })
            {
                IsBackground = true
            };
            threads[t].Start();
        }

        for (int t = 0; t < threadCount; t++)
        {
            threads[t].Join();
        }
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

    private sealed class SlowFakeMidiInput(int delayMs) : IMidiInput
    {
        public event Action<MidiInputEvent>? MessageReceived { add { } remove { } }
        public event Action<MidiConnectionState, string?>? StateChanged;
        public List<MidiDeviceInfo> Devices { get; } = [];
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
        public MidiDeviceInfo? CurrentDevice
        {
            get; private set;
        }

        public IReadOnlyList<MidiDeviceInfo> GetDevices()
        {
            Thread.Sleep(delayMs);
            return Devices.ToArray();
        }

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            Thread.Sleep(delayMs);
            MidiDeviceInfo? target = Devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
            if (target is null)
            {
                errorMessage = "Not found";
                State = MidiConnectionState.Error;
                CurrentDevice = null;
                StateChanged?.Invoke(State, errorMessage);
                return false;
            }

            State = MidiConnectionState.Connected;
            CurrentDevice = target;
            errorMessage = null;
            StateChanged?.Invoke(State, null);
            return true;
        }

        public void Close()
        {
            State = MidiConnectionState.Disconnected;
            CurrentDevice = null;
            StateChanged?.Invoke(State, null);
        }

        public void Dispose() => Close();
    }

    private sealed class SlowFakeMidiOutput(int delayMs) : IMidiOutput
    {
        public List<MidiDeviceInfo> Devices { get; } = [];
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
        public MidiDeviceInfo? CurrentDevice
        {
            get; private set;
        }

        public IReadOnlyList<MidiDeviceInfo> GetDevices()
        {
            Thread.Sleep(delayMs);
            return Devices.ToArray();
        }

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            Thread.Sleep(delayMs);
            MidiDeviceInfo? target = Devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
            if (target is null)
            {
                errorMessage = "Not found";
                State = MidiConnectionState.Error;
                CurrentDevice = null;
                return false;
            }

            State = MidiConnectionState.Connected;
            CurrentDevice = target;
            errorMessage = null;
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
        }
        public void SendNoteOff(int channel, int note)
        {
        }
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
