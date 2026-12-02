using System.Collections.Concurrent;
using System.Diagnostics;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Practice;
using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class PracticeOutputSchedulerTests
{
    [Fact]
    public void Constructor_InvalidArguments_ThrowArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StopwatchOutputScheduler(
            clock: new FakePracticeClock(),
            startBackgroundThread: false,
            capacity: 0));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StopwatchOutputScheduler(
            clock: new FakePracticeClock(),
            startBackgroundThread: false,
            capacity: -4));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StopwatchOutputScheduler(
            clock: new FakePracticeClock(),
            lookaheadMs: -1.0,
            startBackgroundThread: false));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StopwatchOutputScheduler(
            clock: new FakePracticeClock(),
            lookaheadMs: double.NaN,
            startBackgroundThread: false));

        Assert.Throws<ArgumentOutOfRangeException>(() => new StopwatchOutputScheduler(
            clock: new FakePracticeClock(),
            lookaheadMs: double.PositiveInfinity,
            startBackgroundThread: false));
    }

    [Fact]
    public void ProcessDueEvents_DispatchesInOrder_HonorsGenerationCancellation_AndResizesHeap()
    {
        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var beats = new List<MetronomeBeatEvent>();

        using var scheduler = new StopwatchOutputScheduler(
            clock: clock,
            midiOutput: output,
            onMetronomeBeat: beats.Add,
            lookaheadMs: 80.0,
            startBackgroundThread: false,
            capacity: 4);

        long gen = scheduler.CancelPending();

        // Schedule 6 events out of order to force min-heap resize beyond initial capacity 4.
        scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(30.0), 0, 67, 90, gen);
        scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(10.0), 0, 60, 100, gen);
        scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(20.0), 0, 64, 95, gen);
        scheduler.ScheduleNoteOff(clock.MillisecondsToTicks(20.0), 0, 60, gen);
        scheduler.ScheduleMetronomeBeat(
            targetTicks: clock.MillisecondsToTicks(40.0),
            beatEvent: new MetronomeBeatEvent(1, 1, 4, IsDownbeat: true, IsCountIn: false, SongTimeMs: 40.0),
            triggerMidiClick: true,
            isDownbeat: true,
            clickDurationTicks: clock.MillisecondsToTicks(10.0),
            generation: gen);

        Assert.True(scheduler.CapacityForTest >= 8);
        Assert.Equal(6, scheduler.PendingCount);

        // Stale generation events must be ignored immediately on schedule.
        scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(5.0), 0, 72, 100, gen - 1);
        Assert.Equal(6, scheduler.PendingCount);

        // Advance to t=20ms: NoteOn(60 @ 10ms), NoteOn(64 @ 20ms), NoteOff(60 @ 20ms) fire in order.
        clock.AdvanceMs(20.0);
        int dispatched = scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(3, dispatched);
        Assert.Equal(3, scheduler.PendingCount);
        (string Kind, int Channel, int Data1, int Data2)[] expectedMessages =
        [
            ("NoteOn", 0, 60, 100),
            ("NoteOn", 0, 64, 95),
            ("NoteOff", 0, 60, 0)
        ];
        Assert.Equal(expectedMessages, output.SentMessages);

        // Advance to t=40ms: NoteOn(67 @ 30ms) + MetronomeBeat(40ms) fire; click NoteOff remains queued at 50ms.
        clock.AdvanceMs(20.0);
        dispatched = scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(2, dispatched);
        Assert.Equal(1, scheduler.PendingCount);
        Assert.Single(beats);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Channel == MetronomeScheduler.DrumChannel && m.Data1 == MetronomeScheduler.AccentNote);

        // Advance to t=50ms: scheduled click NoteOff fires.
        clock.AdvanceMs(10.0);
        dispatched = scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(1, dispatched);
        Assert.Equal(0, scheduler.PendingCount);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOff" && m.Channel == MetronomeScheduler.DrumChannel && m.Data1 == MetronomeScheduler.AccentNote);

        // CancelPending invalidates previously queued future events.
        long gen2 = scheduler.CancelPending();
        Assert.True(gen2 > gen);
        scheduler.ScheduleNoteOn(clock.MillisecondsToTicks(100.0), 0, 70, 80, gen2);
        Assert.Equal(1, scheduler.PendingCount);

        long gen3 = scheduler.CancelPending();
        Assert.True(gen3 > gen2);
        Assert.Equal(0, scheduler.PendingCount);
    }

    [Fact]
    public void WorkerLoop_ThrowingClock_BacksOffAndLogsWithoutTightSpin()
    {
        using var logCapture = new ScopedLogCapture();
        using var firstFaultObserved = new ManualResetEventSlim(false);
        var throwingClock = new ThrowingPracticeClock(firstFaultObserved.Set);

        var scheduler = new StopwatchOutputScheduler(
            clock: throwingClock,
            startBackgroundThread: true);

        try
        {
            Assert.True(
                firstFaultObserved.Wait(TimeSpan.FromSeconds(3)),
                "Expected worker loop to invoke the throwing clock promptly.");

            int callsAtWindowStart = throwingClock.CallCount;
            Thread.Sleep(150);
            int callsAtWindowEnd = throwingClock.CallCount;
            int callsInWindow = callsAtWindowEnd - callsAtWindowStart;

            // Previously spun ~112,945 times in 150ms; exponential backoff (1ms..50ms) bounds this tightly.
            Assert.True(
                callsInWindow < 1000,
                $"Expected throwing clock to back off (< 1000 iterations in 150ms), observed {callsInWindow} (total {callsAtWindowEnd}).");
            Assert.True(
                callsInWindow <= 100,
                $"Expected exponential backoff (<= 100 iterations in 150ms), observed {callsInWindow} (total {callsAtWindowEnd}).");
        }
        finally
        {
            var disposeTimer = Stopwatch.StartNew();
            scheduler.Dispose();
            disposeTimer.Stop();
            Assert.True(
                disposeTimer.ElapsedMilliseconds < 1000,
                $"Expected Dispose() to wake worker promptly during fault backoff, took {disposeTimer.ElapsedMilliseconds}ms.");
        }

        List<CapturedLogEntry> entries = logCapture.Snapshot();
        List<CapturedLogEntry> schedulerErrors = entries
            .Where(e => e.Level == "ERROR" && e.Category == "StopwatchOutputScheduler")
            .ToList();

        Assert.NotEmpty(schedulerErrors);
        Assert.True(
            schedulerErrors.Count <= 5,
            $"Expected throttled fault logging (<= 5 entries in 150ms), observed {schedulerErrors.Count}.");
        Assert.Contains(schedulerErrors, e => e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task WorkerLoop_TransientClockFailure_RecoversAndDispatchesSubsequentEvents()
    {
        using var logCapture = new ScopedLogCapture();
        var flakyClock = new TransientFaultPracticeClock(failuresBeforeRecovery: 3);
        var beatFiredTcs = new TaskCompletionSource<MetronomeBeatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new StopwatchOutputScheduler(
            clock: flakyClock,
            onMetronomeBeat: beat => beatFiredTcs.TrySetResult(beat),
            lookaheadMs: 80.0,
            startBackgroundThread: true);

        long gen = scheduler.CancelPending();
        long targetTicks = StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(20.0);
        scheduler.ScheduleMetronomeBeat(
            targetTicks,
            new MetronomeBeatEvent(1, 2, 4, IsDownbeat: false, IsCountIn: false, SongTimeMs: 500.0),
            triggerMidiClick: false,
            isDownbeat: false,
            clickDurationTicks: StopwatchClock.Shared.MillisecondsToTicks(10.0),
            generation: gen);

        Task completed = await Task.WhenAny(beatFiredTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(beatFiredTcs.Task, completed);

        MetronomeBeatEvent fired = await beatFiredTcs.Task;
        Assert.Equal(2, fired.BeatInBar);
        Assert.True(flakyClock.ThrownCount >= 1);
        Assert.Contains(
            logCapture.Snapshot(),
            e => e.Level == "ERROR" && e.Category == "StopwatchOutputScheduler");
    }

    [Fact]
    public void Dispose_SlowCallbackExceedingJoinTimeout_DoesNotThrowObjectDisposedException()
    {
        using var logCapture = new ScopedLogCapture();
        using var callbackEntered = new ManualResetEventSlim(false);
        using var callbackFinished = new ManualResetEventSlim(false);

        var scheduler = new StopwatchOutputScheduler(
            clock: StopwatchClock.Shared,
            onMetronomeBeat: _ =>
            {
                callbackEntered.Set();
                Thread.Sleep(700);
                callbackFinished.Set();
            },
            lookaheadMs: 80.0,
            startBackgroundThread: true);

        long gen = scheduler.CancelPending();
        scheduler.ScheduleMetronomeBeat(
            targetTicks: StopwatchClock.Shared.NowTicks,
            beatEvent: new MetronomeBeatEvent(1, 1, 4, IsDownbeat: true, IsCountIn: false, SongTimeMs: 0.0),
            triggerMidiClick: false,
            isDownbeat: true,
            clickDurationTicks: StopwatchClock.Shared.MillisecondsToTicks(10.0),
            generation: gen);

        Assert.True(
            callbackEntered.Wait(TimeSpan.FromSeconds(3)),
            "Expected slow metronome callback to start executing.");

        // Dispose returns after its bounded 500ms join without prematurely disposing _wakeSignal.
        var sw = Stopwatch.StartNew();
        scheduler.Dispose();
        sw.Stop();
        Assert.True(
            sw.ElapsedMilliseconds < 2000,
            $"Expected Dispose() to return within bounded join timeout, took {sw.ElapsedMilliseconds}ms.");

        // Slow callback completes safely after Dispose() has returned, and worker exits cleanly.
        Assert.True(
            callbackFinished.Wait(TimeSpan.FromSeconds(3)),
            "Expected slow metronome callback to complete cleanly.");

        // Give WorkerLoop a brief moment to complete its finally block and release _wakeSignal.
        Thread.Sleep(100);

        // Repeated Dispose() and post-dispose calls must remain safe no-ops.
        scheduler.Dispose();
        scheduler.ScheduleNoteOn(StopwatchClock.Shared.NowTicks, 0, 60, 90, gen);
        _ = scheduler.CancelPending();

        List<CapturedLogEntry> entries = logCapture.Snapshot();
        Assert.DoesNotContain(entries, e => e.Exception is ObjectDisposedException);
        Assert.DoesNotContain(entries, e => e.Category == "StopwatchOutputScheduler" && e.Level == "ERROR");
    }

    [Fact]
    public void Dispose_CalledFromInsideMetronomeCallback_DoesNotDeadlockOrThrow()
    {
        using var logCapture = new ScopedLogCapture();
        using var callbackCompleted = new ManualResetEventSlim(false);

        StopwatchOutputScheduler? scheduler = null;
        scheduler = new StopwatchOutputScheduler(
            clock: StopwatchClock.Shared,
            onMetronomeBeat: _ =>
            {
                scheduler?.Dispose();
                callbackCompleted.Set();
            },
            lookaheadMs: 80.0,
            startBackgroundThread: true);

        long gen = scheduler.CancelPending();
        scheduler.ScheduleMetronomeBeat(
            targetTicks: StopwatchClock.Shared.NowTicks,
            beatEvent: new MetronomeBeatEvent(1, 1, 4, IsDownbeat: true, IsCountIn: false, SongTimeMs: 0.0),
            triggerMidiClick: false,
            isDownbeat: true,
            clickDurationTicks: StopwatchClock.Shared.MillisecondsToTicks(10.0),
            generation: gen);

        Assert.True(
            callbackCompleted.Wait(TimeSpan.FromSeconds(3)),
            "Expected re-entrant Dispose() from callback to complete without deadlocking.");

        Thread.Sleep(50);
        scheduler.Dispose();

        List<CapturedLogEntry> entries = logCapture.Snapshot();
        Assert.DoesNotContain(entries, e => e.Exception is ObjectDisposedException);
    }

    [Fact]
    public void WorkerLoop_CustomTimerResolutionProvider_AcquiresAndReleasesBalancedScopes_AndSurvivesProviderFault()
    {
        // 1. Custom provider acquires high-resolution period while waiting and releases it cleanly.
        var provider = new CountingTimerResolutionProvider();
        using var noteDispatched = new ManualResetEventSlim(false);
        using var signalingOutput = new SignalingMidiOutput((_, _, _) => noteDispatched.Set());

        using (var scheduler = new StopwatchOutputScheduler(
            clock: StopwatchClock.Shared,
            midiOutput: signalingOutput,
            lookaheadMs: 100.0,
            startBackgroundThread: true,
            timerResolutionProvider: provider))
        {
            long gen = scheduler.CancelPending();
            long targetTicks = StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(40.0);
            scheduler.ScheduleNoteOn(targetTicks, 0, 60, 100, gen);

            Assert.True(
                noteDispatched.Wait(TimeSpan.FromSeconds(3)),
                "Expected scheduled NoteOn to dispatch.");
        }

        Assert.True(provider.AcquireCount >= 1, "Expected scheduler to acquire high-resolution timer scope.");
        Assert.Equal(1u, provider.LastPeriodMs);
        Assert.Equal(provider.AcquireCount, provider.ReleaseCount);
        Assert.Equal(0, provider.ActiveScopeCount);

        // 2. Throwing provider logs a warning and still dispatches scheduled events cleanly.
        using var logCapture = new ScopedLogCapture();
        using var fallbackNoteDispatched = new ManualResetEventSlim(false);
        using var fallbackOutput = new SignalingMidiOutput((_, _, _) => fallbackNoteDispatched.Set());

        using (var fallbackScheduler = new StopwatchOutputScheduler(
            clock: StopwatchClock.Shared,
            midiOutput: fallbackOutput,
            lookaheadMs: 100.0,
            startBackgroundThread: true,
            timerResolutionProvider: new ThrowingTimerResolutionProvider()))
        {
            long gen = fallbackScheduler.CancelPending();
            long targetTicks = StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(30.0);
            fallbackScheduler.ScheduleNoteOn(targetTicks, 0, 64, 95, gen);

            Assert.True(
                fallbackNoteDispatched.Wait(TimeSpan.FromSeconds(3)),
                "Expected scheduler to continue dispatching when timer resolution provider throws.");
        }

        List<CapturedLogEntry> entries = logCapture.Snapshot();
        Assert.Contains(entries, e => e.Level == "WARN" && e.Category == "StopwatchOutputScheduler");
    }

    [Fact]
    public void PracticeEngine_Dispose_IsIdempotent_SilencesNotes_AndDisposesOnlyOwnedScheduler()
    {
        var clock = new FakePracticeClock();
        var midiOutput = new FakeMidiOutput();
        var timerProvider = new CountingTimerResolutionProvider();

        // 1. Owned scheduler is disposed when replaced and when engine is disposed; Dispose() is idempotent.
        var firstOwned = new TrackingOutputScheduler();
        var secondOwned = new TrackingOutputScheduler();

        var engine = new PracticeEngine(
            clock: clock,
            midiOutput: midiOutput,
            timerResolutionProvider: timerProvider);

        Assert.IsAssignableFrom<IDisposable>(engine);
        Assert.Same(timerProvider, engine.TimerResolutionProvider);

        engine.LoadSong(CreateSingleNoteSong());
        engine.SetMode(PracticeMode.Listen);
        engine.SetOutputScheduler(firstOwned, ownsScheduler: true);
        engine.SetOutputScheduler(secondOwned, ownsScheduler: true);

        Assert.Equal(1, firstOwned.DisposeCount);
        Assert.Equal(0, secondOwned.DisposeCount);

        engine.Play();
        engine.Update(clock.NowTicks);

        engine.Dispose();
        engine.Dispose(); // Second Dispose must be a safe no-op.

        Assert.Equal(1, secondOwned.DisposeCount);
        Assert.True(secondOwned.CancelCount >= 1);
        Assert.True(midiOutput.SendAllNotesOffCount >= 1);
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);

        // Attaching an owned scheduler to an already-disposed engine disposes it immediately.
        var lateOwned = new TrackingOutputScheduler();
        engine.SetOutputScheduler(lateOwned, ownsScheduler: true);
        Assert.Equal(1, lateOwned.DisposeCount);

        // 2. Caller-owned scheduler (default ownsScheduler: false) is cancelled/detached but NOT disposed.
        using var externalScheduler = new TrackingOutputScheduler();
        using (var secondEngine = new PracticeEngine(clock: clock, midiOutput: midiOutput))
        {
            Assert.Same(NullTimerResolutionProvider.Instance, secondEngine.TimerResolutionProvider);
            secondEngine.SetOutputScheduler(externalScheduler);
        }

        Assert.Equal(0, externalScheduler.DisposeCount);
        Assert.True(externalScheduler.CancelCount >= 1);
    }

    [Fact]
    public void AppLog_AndNullTimerResolutionProvider_AreFailSafeAndIdempotent()
    {
        ILogSink? originalSink = AppLog.CurrentSink;
        try
        {
            AppLog.SetSink(null);
            Assert.Null(AppLog.CurrentSink);
            AppLog.Info("Test", "no-op info");
            AppLog.Warn("Test", "no-op warn");
            AppLog.Error("Test", "no-op error", new InvalidOperationException("ignored"));

            var throwingSink = new ThrowingLogSink();
            AppLog.SetSink(throwingSink);
            Assert.Same(throwingSink, AppLog.CurrentSink);

            // Must never propagate sink exceptions to callers.
            AppLog.Info("Test", "throwing info");
            AppLog.Warn("Test", "throwing warn");
            AppLog.Error("Test", "throwing error", new InvalidOperationException("boom"));
        }
        finally
        {
            AppLog.SetSink(originalSink);
        }

        IDisposable scope = NullTimerResolutionProvider.Instance.AcquireHighResolution(1);
        Assert.NotNull(scope);
        scope.Dispose();
        scope.Dispose();
    }

    private static SongModel CreateSingleNoteSong()
    {
        var tracks = new[]
        {
            new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)
        };
        var notes = new[]
        {
            new SongNote(0, 0, 0, 60, 96, 0L, 480L, 0.0, 500.0, HandAssignment.Right)
        };
        var tempos = new[]
        {
            new TempoChange(0L, 0.0, 500_000L, 120.0)
        };
        var timeSigs = new[]
        {
            new TimeSignatureChange(0L, 0.0, 4, 4)
        };
        var keySigs = new[]
        {
            new KeySignatureChange(0L, 0.0, 0, false)
        };
        var bars = new[]
        {
            new BarMarker(1, 0L, 1920L, 0.0, 2000.0, 4, 4)
        };

        return new SongModel(
            Id: "scheduler-test-song",
            Title: "Scheduler Test Song",
            FilePath: "scheduler-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 500.0,
            TotalTicks: 480L,
            ExcludedDrumNoteCount: 0,
            Tracks: tracks,
            Notes: notes,
            TempoChanges: tempos,
            TimeSignatures: timeSigs,
            KeySignatures: keySigs,
            Bars: bars);
    }

    private readonly record struct CapturedLogEntry(
        string Level,
        string Category,
        string Message,
        Exception? Exception);

    private sealed class ScopedLogCapture : ILogSink, IDisposable
    {
        private readonly ILogSink? _previous;
        private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

        public ScopedLogCapture()
        {
            _previous = AppLog.CurrentSink;
            AppLog.SetSink(this);
        }

        public List<CapturedLogEntry> Snapshot()
            => [.. _entries];

        public void Write(string level, string category, string message, Exception? exception = null)
        {
            _entries.Enqueue(new CapturedLogEntry(level, category, message, exception));
            _previous?.Write(level, category, message, exception);
        }

        public void Dispose()
        {
            AppLog.SetSink(_previous);
        }
    }

    private sealed class ThrowingPracticeClock : IPracticeClock
    {
        private readonly Action? _onNowTicks;
        private int _callCount;

        public ThrowingPracticeClock(Action? onNowTicks = null)
        {
            _onNowTicks = onNowTicks;
        }

        public int CallCount => Volatile.Read(ref _callCount);

        public long NowTicks
        {
            get
            {
                Interlocked.Increment(ref _callCount);
                _onNowTicks?.Invoke();
                throw new InvalidOperationException("Simulated clock failure.");
            }
        }

        public double TicksToMilliseconds(long deltaTicks)
            => StopwatchClock.Shared.TicksToMilliseconds(deltaTicks);

        public long MillisecondsToTicks(double milliseconds)
            => StopwatchClock.Shared.MillisecondsToTicks(milliseconds);
    }

    private sealed class TransientFaultPracticeClock : IPracticeClock
    {
        private readonly int _failuresBeforeRecovery;
        private int _thrownCount;

        public TransientFaultPracticeClock(int failuresBeforeRecovery)
        {
            _failuresBeforeRecovery = failuresBeforeRecovery;
        }

        public int ThrownCount => Volatile.Read(ref _thrownCount);

        public long NowTicks
        {
            get
            {
                int current = Interlocked.Increment(ref _thrownCount);
                if (current <= _failuresBeforeRecovery)
                {
                    throw new InvalidOperationException("Simulated transient clock fault.");
                }

                return StopwatchClock.Shared.NowTicks;
            }
        }

        public double TicksToMilliseconds(long deltaTicks)
            => StopwatchClock.Shared.TicksToMilliseconds(deltaTicks);

        public long MillisecondsToTicks(double milliseconds)
            => StopwatchClock.Shared.MillisecondsToTicks(milliseconds);
    }

    private sealed class CountingTimerResolutionProvider : ITimerResolutionProvider
    {
        private int _acquireCount;
        private int _releaseCount;
        private int _activeScopeCount;
        private uint _lastPeriodMs;

        public int AcquireCount => Volatile.Read(ref _acquireCount);
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public int ActiveScopeCount => Volatile.Read(ref _activeScopeCount);
        public uint LastPeriodMs => Volatile.Read(ref _lastPeriodMs);

        public IDisposable AcquireHighResolution(uint periodMs = 1)
        {
            Interlocked.Increment(ref _acquireCount);
            Interlocked.Increment(ref _activeScopeCount);
            Volatile.Write(ref _lastPeriodMs, periodMs);
            return new Scope(this);
        }

        private sealed class Scope : IDisposable
        {
            private readonly CountingTimerResolutionProvider _owner;
            private int _disposed;

            public Scope(CountingTimerResolutionProvider owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref _owner._releaseCount);
                    Interlocked.Decrement(ref _owner._activeScopeCount);
                }
            }
        }
    }

    private sealed class ThrowingTimerResolutionProvider : ITimerResolutionProvider
    {
        public IDisposable AcquireHighResolution(uint periodMs = 1)
            => throw new InvalidOperationException("Simulated timer provider failure.");
    }

    private sealed class TrackingOutputScheduler : IPracticeOutputScheduler
    {
        private int _cancelCount;
        private int _disposeCount;
        private long _generation;

        public long LookaheadTicks => 0L;
        public int CancelCount => Volatile.Read(ref _cancelCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation)
        {
        }

        public void ScheduleNoteOff(long targetTicks, int channel, int note, long generation)
        {
        }

        public void ScheduleMetronomeBeat(
            long targetTicks,
            MetronomeBeatEvent beatEvent,
            bool triggerMidiClick,
            bool isDownbeat,
            long clickDurationTicks,
            long generation)
        {
        }

        public long CancelPending()
        {
            Interlocked.Increment(ref _cancelCount);
            return Interlocked.Increment(ref _generation);
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
        }
    }

    private sealed class SignalingMidiOutput : IMidiOutput
    {
        private readonly Action<int, int, int> _onNoteOn;

        public SignalingMidiOutput(Action<int, int, int> onNoteOn)
        {
            _onNoteOn = onNoteOn;
        }

        public MidiConnectionState State => MidiConnectionState.Connected;
        public MidiDeviceInfo? CurrentDevice => null;
        public IReadOnlyList<MidiDeviceInfo> GetDevices() => [];

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            errorMessage = null;
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity)
            => _onNoteOn(channel, note, velocity);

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
        }

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingLogSink : ILogSink
    {
        public void Write(string level, string category, string message, Exception? exception = null)
            => throw new InvalidOperationException("Simulated sink failure.");
    }
}
