using System.Collections.Concurrent;
using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Stavefall.Midi.Interop;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class MidiReliabilityRegressionTests : IDisposable
{
    private readonly string _scratchRoot;

    public MidiReliabilityRegressionTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_midi_bugs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public async Task BUG05_NotifyDeviceChanged_ConcurrentBurstAndDispose_NeverThrowsOrLeaksUnobservedExceptions()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            for (int iter = 0; iter < 50; iter++)
            {
                string iterDir = Path.Combine(_scratchRoot, $"iter_{iter}");
                Directory.CreateDirectory(iterDir);

                var input = new FakeMidiInput();
                input.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
                var output = new FakeMidiOutput();
                var store = new SettingsStore(iterDir);

                var manager = new MidiDeviceManager(
                    input,
                    output,
                    store,
                    debounceDelay: TimeSpan.FromMilliseconds(1),
                    enableBackgroundPolling: false,
                    ownsDevices: false);

                var exceptions = new ConcurrentQueue<Exception>();
                using var barrier = new Barrier(3);

                Task t1 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        for (int k = 0; k < 20; k++)
                        {
                            manager.NotifyDeviceChanged();
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                });

                Task t2 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        for (int k = 0; k < 20; k++)
                        {
                            manager.NotifyDeviceChanged();
                        }
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                });

                Task t3 = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        Thread.SpinWait(25);
                        manager.Dispose();
                    }
                    catch (Exception ex)
                    {
                        exceptions.Enqueue(ex);
                    }
                });

                await Task.WhenAll(t1, t2, t3);
                Assert.Empty(exceptions);
                input.Dispose();
                output.Dispose();
                Assert.Equal(0, input.OpenHandleBalance);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task BUG06_WinMmMidiInput_SequentialErrorAndCloseBeforeDrain_AndHandleReuse_PreservesAccurateState()
    {
        using var winMmInput = new WinMmMidiInput(new FakePracticeClock());
        var states = new ConcurrentQueue<(MidiConnectionState State, string? Error)>();
        var firstTerminalTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        winMmInput.StateChanged += (state, err) =>
        {
            states.Enqueue((state, err));
            if (state is MidiConnectionState.Error or MidiConnectionState.Disconnected)
            {
                firstTerminalTcs.TrySetResult(true);
            }
        };

        IntPtr h1 = (IntPtr)0x1111;
        winMmInput.SetSimulatedOpenStateForTest(h1, new MidiDeviceInfo(0, "FP-10", true));

        // Simulate sustained MIM_ERROR burst (reaching threshold) followed immediately by MIM_CLOSE before ThreadPool drains.
        for (int i = 0; i < WinMmMidiInput.ConsecutiveErrorThreshold; i++)
        {
            winMmInput.SimulateNativeCallbackForTest(h1, WinMmInterop.MIM_ERROR, UIntPtr.Zero, UIntPtr.Zero);
        }
        winMmInput.SimulateNativeCallbackForTest(h1, WinMmInterop.MIM_CLOSE, UIntPtr.Zero, UIntPtr.Zero);

        Task done = await Task.WhenAny(firstTerminalTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(firstTerminalTcs.Task, done);
        Assert.Equal(MidiConnectionState.Error, winMmInput.State);

        // Now test rapid Close() + reopen with h2, then late stale MIM_CLOSE on h1 must NOT disturb h2.
        while (states.TryDequeue(out _))
        {
        }

        IntPtr h2 = (IntPtr)0x2222;
        winMmInput.SetSimulatedOpenStateForTest(h2, new MidiDeviceInfo(0, "FP-10", true));
        winMmInput.SimulateNativeCallbackForTest(h1, WinMmInterop.MIM_CLOSE, UIntPtr.Zero, UIntPtr.Zero);
        await Task.Delay(100);

        Assert.Equal(MidiConnectionState.Connected, winMmInput.State);
        Assert.Empty(states);

        winMmInput.SetSimulatedOpenStateForTest(IntPtr.Zero, new MidiDeviceInfo(0, "FP-10", true));
    }

    [Fact]
    public void BUG21_KeyboardMidiMapper_OverlappingKeysSamePitch_OnlyEmitsNoteOffWhenLastKeyReleased()
    {
        var mapper = new KeyboardMidiMapper(new FakePracticeClock());

        MidiInputEvent? commaDown = mapper.HandleKeyDown(MidiKeyboardKey.Comma);
        MidiInputEvent? qDown = mapper.HandleKeyDown(MidiKeyboardKey.Q);
        MidiInputEvent? commaUp = mapper.HandleKeyUp(MidiKeyboardKey.Comma);
        MidiInputEvent? qUp = mapper.HandleKeyUp(MidiKeyboardKey.Q);

        Assert.NotNull(commaDown);
        Assert.NotNull(qDown);
        Assert.Equal(60, commaDown!.Value.NoteNumber);
        Assert.Equal(60, qDown!.Value.NoteNumber);
        Assert.Null(commaUp);
        Assert.NotNull(qUp);
        Assert.Equal(MidiEventKind.NoteOff, qUp!.Value.Kind);
        Assert.Equal(60, qUp.Value.NoteNumber);
    }

    [Fact]
    public void BUG22_WinMmMidiInput_OpenFailure_StateChangedSubscriberCallingCloseOnWorkerThread_DoesNotDeadlock()
    {
        using var input = new WinMmMidiInput(new FakePracticeClock());
        bool? closeCompleted = null;

        input.StateChanged += (_, _) =>
        {
            Task closeTask = Task.Run(() => input.Close());
            closeCompleted = closeTask.Wait(TimeSpan.FromSeconds(1));
        };

        bool ok = input.Open(-1, out string? err);

        Assert.False(ok);
        Assert.NotNull(err);
        Assert.True(closeCompleted ?? false, "Deadlock: StateChanged fired while _lifecycleLock was held.");
    }
}
