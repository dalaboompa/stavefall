using System.Diagnostics;
using System.Globalization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Practice;
using Stavefall.Core.Timing;

namespace Stavefall.Core.Engine;

/// <summary>Decouples lookahead MIDI output and metronome audio dispatch from UI frame cadence.</summary>
public interface IPracticeOutputScheduler : IDisposable
{
    /// <summary>Gets the lookahead horizon in clock ticks for pre-scheduling future output events.</summary>
    long LookaheadTicks
    {
        get;
    }
    /// <summary>Schedules a MIDI Note On message at <paramref name="targetTicks"/> under <paramref name="generation"/>.</summary>
    void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation);
    /// <summary>Schedules a MIDI Note Off message at <paramref name="targetTicks"/> under <paramref name="generation"/>.</summary>
    void ScheduleNoteOff(long targetTicks, int channel, int note, long generation);
    /// <summary>Schedules a metronome beat (optional MIDI drum-channel click plus audio callback) at <paramref name="targetTicks"/>.</summary>
    void ScheduleMetronomeBeat(long targetTicks, MetronomeBeatEvent beatEvent, bool triggerMidiClick, bool isDownbeat, long clickDurationTicks, long generation);
    /// <summary>Cancels all previously scheduled future events and returns the new active generation token.</summary>
    long CancelPending();
}

/// <summary>High-precision, zero-steady-state-allocation <see cref="IPracticeOutputScheduler"/> backed by a pre-allocated min-heap and dedicated worker thread.</summary>
public sealed class StopwatchOutputScheduler : IPracticeOutputScheduler
{
    private const string LogCategory = "StopwatchOutputScheduler";
    private const double SpinThresholdMs = 3.0, SleepSafetyMarginMs = 2.2, DispatchDrainTimeoutMs = 25.0;
    private const int InitialFaultBackoffMs = 1, MaxFaultBackoffMs = 50, TimerResolutionIdleReleaseMs = 2000;
    private static readonly long FaultLogMinIntervalTicks = Stopwatch.Frequency;
    [ThreadStatic] private static int t_inDispatchDepth;

    private readonly IPracticeClock _clock;
    private readonly ITimerResolutionProvider _timerResolutionProvider;
    private readonly object _sync = new(), _dispatchedStateLock = new();
    private readonly byte[] _dispatchedChannelNoteRefCount = new byte[16 * PracticeRenderSnapshot.MidiKeyCount];
    private readonly AutoResetEvent? _wakeSignal;
    private readonly Thread? _workerThread;
    private ScheduledOutputEvent[] _heap;

    private IMidiOutput? _midiOutput;
    private Action<MetronomeBeatEvent>? _onMetronomeBeat;
    private int _count, _inFlightDispatches, _wakeSignalRefCount;
    private int _activeClickNote = -1, _lastDispatchedNoteIndex = -1, _lastDispatchedCountInBeatIndex = -1;
    private long _sequence, _generation = 1, _wakeEpoch;
    private double _lastDispatchedPlaybackBeatSongMs = double.NegativeInfinity;
    private bool _disposed;

    /// <summary>Initializes a new instance of <see cref="StopwatchOutputScheduler"/>.</summary>
    public StopwatchOutputScheduler(
        IPracticeClock? clock = null, IMidiOutput? midiOutput = null, Action<MetronomeBeatEvent>? onMetronomeBeat = null,
        double lookaheadMs = 80.0, bool startBackgroundThread = true, int capacity = 1024, ITimerResolutionProvider? timerResolutionProvider = null)
        : this(clock, midiOutput, onMetronomeBeat, lookaheadMs, startBackgroundThread, capacity, timerResolutionProvider, prewarmTimerOnStart: true)
    {
    }

    internal static StopwatchOutputScheduler CreateWithoutStartupTimerWarmup(
        IPracticeClock? clock, IMidiOutput? midiOutput, Action<MetronomeBeatEvent>? onMetronomeBeat,
        double lookaheadMs, ITimerResolutionProvider? timerResolutionProvider)
        => new(clock, midiOutput, onMetronomeBeat, lookaheadMs, startBackgroundThread: true, capacity: 1024, timerResolutionProvider, prewarmTimerOnStart: false);

    private StopwatchOutputScheduler(
        IPracticeClock? clock, IMidiOutput? midiOutput, Action<MetronomeBeatEvent>? onMetronomeBeat,
        double lookaheadMs, bool startBackgroundThread, int capacity, ITimerResolutionProvider? timerResolutionProvider, bool prewarmTimerOnStart)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Scheduler capacity must be positive.");
        }
        if (!double.IsFinite(lookaheadMs) || lookaheadMs < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lookaheadMs), "Lookahead must be a finite non-negative number.");
        }

        _clock = clock ?? StopwatchClock.Shared;
        _timerResolutionProvider = timerResolutionProvider ?? NullTimerResolutionProvider.Instance;
        _midiOutput = midiOutput;
        _onMetronomeBeat = onMetronomeBeat;
        _heap = new ScheduledOutputEvent[capacity];
        LookaheadTicks = _clock.MillisecondsToTicks(lookaheadMs);

        if (startBackgroundThread)
        {
            _wakeSignal = new AutoResetEvent(false);
            _wakeSignalRefCount = 2;
            using var workerReady = prewarmTimerOnStart ? new ManualResetEventSlim(false) : null;
            _workerThread = new Thread(state => WorkerLoop((ManualResetEventSlim?)state)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Stavefall.AudioOutputScheduler" };
            try
            {
                _workerThread.Start(workerReady);
                workerReady?.Wait();
            }
            catch { _wakeSignalRefCount = 0; _wakeSignal.Dispose(); throw; }
        }
    }

    /// <inheritdoc />
    public long LookaheadTicks
    {
        get;
    }
    /// <summary>Gets the number of currently queued output events.</summary>
    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _count;
            }
        }
    }
    /// <summary>Updates the MIDI output sink used when dispatching scheduled events.</summary>
    public void SetMidiOutput(IMidiOutput? midiOutput) => Volatile.Write(ref _midiOutput, midiOutput);
    /// <summary>Updates the callback invoked when a scheduled metronome beat reaches its due time.</summary>
    public void SetMetronomeCallback(Action<MetronomeBeatEvent>? callback) => Volatile.Write(ref _onMetronomeBeat, callback);

    /// <inheritdoc />
    public void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation)
        => ScheduleNoteOn(targetTicks, channel, note, velocity, generation, -1);

    /// <summary>Schedules a MIDI Note On message at <paramref name="targetTicks"/> recording <paramref name="songNoteIndex"/>.</summary>
    public void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation, int songNoteIndex)
        => Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.NoteOn, channel & 0x0F, note & 0x7F, Math.Clamp(velocity, 0, 127), default, false, false, songNoteIndex));

    /// <inheritdoc />
    public void ScheduleNoteOff(long targetTicks, int channel, int note, long generation)
        => Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.NoteOff, channel & 0x0F, note & 0x7F, 0, default, false, false));

    /// <inheritdoc />
    public void ScheduleMetronomeBeat(long targetTicks, MetronomeBeatEvent beatEvent, bool triggerMidiClick, bool isDownbeat, long clickDurationTicks, long generation)
    {
        int note = isDownbeat ? MetronomeScheduler.AccentNote : MetronomeScheduler.RegularNote;
        int vel = isDownbeat ? MetronomeScheduler.AccentVelocity : MetronomeScheduler.RegularVelocity;
        Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.MetronomeBeat, MetronomeScheduler.DrumChannel, note, vel, beatEvent, triggerMidiClick, isDownbeat));
        if (triggerMidiClick)
        {
            Enqueue(new ScheduledOutputEvent(targetTicks + Math.Max(1L, clickDurationTicks), 0, generation, ScheduledEventKind.MetronomeClickOff, MetronomeScheduler.DrumChannel, note, 0, default, false, isDownbeat));
        }
    }

    /// <inheritdoc />
    public long CancelPending() => CancelPendingCore(out _, out _, out _);

    internal long CancelPendingAndConsumeWatermarks(out int lastDispatchedNoteIndex, out int lastDispatchedCountInBeatIndex, out double lastDispatchedPlaybackBeatSongMs)
        => CancelPendingCore(out lastDispatchedNoteIndex, out lastDispatchedCountInBeatIndex, out lastDispatchedPlaybackBeatSongMs);

    private long CancelPendingCore(out int lastDispatchedNoteIndex, out int lastDispatchedCountInBeatIndex, out double lastDispatchedPlaybackBeatSongMs)
    {
        long nextGeneration;
        lock (_sync)
        {
            _count = 0;
            nextGeneration = _generation + 1;
            Volatile.Write(ref _generation, nextGeneration);
            Interlocked.Increment(ref _wakeEpoch);
        }

        WaitForInFlightDispatches();
        lock (_dispatchedStateLock)
        {
            (lastDispatchedNoteIndex, lastDispatchedCountInBeatIndex, lastDispatchedPlaybackBeatSongMs) = (_lastDispatchedNoteIndex, _lastDispatchedCountInBeatIndex, _lastDispatchedPlaybackBeatSongMs);
            _lastDispatchedNoteIndex = -1;
            _lastDispatchedCountInBeatIndex = -1;
            _lastDispatchedPlaybackBeatSongMs = double.NegativeInfinity;
        }

        if (_wakeSignal is not null)
        {
            lock (_sync)
            {
                if (!_disposed)
                {
                    _wakeSignal.Set();
                }
            }
        }
        return nextGeneration;
    }

    /// <summary>Drains and dispatches all scheduled events with <c>TargetTicks &lt;= nowTicks</c> in the current generation.</summary>
    public int ProcessDueEvents(long nowTicks)
    {
        int dispatched = 0;
        while (true)
        {
            ScheduledOutputEvent item;
            Interlocked.Increment(ref _inFlightDispatches);
            t_inDispatchDepth++;
            try
            {
                lock (_sync)
                {
                    if (_disposed || _count == 0 || _heap[0].TargetTicks > nowTicks)
                    {
                        break;
                    }
                    item = PopMinLocked();
                    if (item.Generation != _generation)
                    {
                        continue;
                    }
                }

                if (item.Generation != Volatile.Read(ref _generation))
                {
                    continue;
                }
                DispatchEvent(item);
                dispatched++;
            }
            finally { t_inDispatchDepth--; Interlocked.Decrement(ref _inFlightDispatches); }
        }

        return dispatched;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AutoResetEvent? wakeSignal;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _count = 0;
            _activeClickNote = -1;
            _generation++;
            Interlocked.Increment(ref _wakeEpoch);
            wakeSignal = _wakeSignal;
        }

        wakeSignal?.Set();
        if (_workerThread is not null && _workerThread.IsAlive && Thread.CurrentThread != _workerThread)
        {
            _workerThread.Join(TimeSpan.FromMilliseconds(500));
        }
        if (_wakeSignal is not null && Interlocked.Decrement(ref _wakeSignalRefCount) == 0)
        {
            _wakeSignal.Dispose();
        }
    }

    internal int CapacityForTest
    {
        get
        {
            lock (_sync)
            {
                return _heap.Length;
            }
        }
    }
    internal void CopyDispatchedNoteCounts(byte[] destination)
    {
        lock (_dispatchedStateLock)
        {
            Buffer.BlockCopy(_dispatchedChannelNoteRefCount, 0, destination, 0, _dispatchedChannelNoteRefCount.Length);
        }
    }

    internal void ResetDispatchedNoteTracking()
    {
        _ = Interlocked.Exchange(ref _activeClickNote, -1);
        lock (_dispatchedStateLock)
        {
            Array.Clear(_dispatchedChannelNoteRefCount);
            _lastDispatchedNoteIndex = -1;
            _lastDispatchedCountInBeatIndex = -1;
            _lastDispatchedPlaybackBeatSongMs = double.NegativeInfinity;
        }
    }

    internal void SilenceActiveMetronomeClick()
    {
        int prevClick = Interlocked.Exchange(ref _activeClickNote, -1);
        if (prevClick >= 0)
        {
            Volatile.Read(ref _midiOutput)?.SendNoteOff(MetronomeScheduler.DrumChannel, prevClick);
        }
    }

    private void WaitForInFlightDispatches()
    {
        if (t_inDispatchDepth > 0 || Volatile.Read(ref _inFlightDispatches) <= 0)
        {
            return;
        }
        long startTicks = Stopwatch.GetTimestamp(), timeoutTicks = (long)(Stopwatch.Frequency * (DispatchDrainTimeoutMs / 1000.0));
        var spin = default(SpinWait);
        while (Volatile.Read(ref _inFlightDispatches) > 0 && Stopwatch.GetTimestamp() - startTicks < timeoutTicks)
        {
            spin.SpinOnce();
        }
    }

    private void DispatchEvent(in ScheduledOutputEvent item)
    {
        IMidiOutput? midiOutput = Volatile.Read(ref _midiOutput);
        switch (item.Kind)
        {
            case ScheduledEventKind.NoteOn:
                midiOutput?.SendNoteOn(item.Channel, item.Note, item.Velocity);
                lock (_dispatchedStateLock)
                {
                    int key = (item.Channel << 7) | item.Note;
                    if (_dispatchedChannelNoteRefCount[key] < byte.MaxValue)
                    {
                        _dispatchedChannelNoteRefCount[key]++;
                    }
                    if (item.SongNoteIndex > _lastDispatchedNoteIndex)
                    {
                        _lastDispatchedNoteIndex = item.SongNoteIndex;
                    }
                }
                break;

            case ScheduledEventKind.NoteOff:
                midiOutput?.SendNoteOff(item.Channel, item.Note);
                lock (_dispatchedStateLock)
                {
                    int key = (item.Channel << 7) | item.Note;
                    if (_dispatchedChannelNoteRefCount[key] > 0)
                    {
                        _dispatchedChannelNoteRefCount[key]--;
                    }
                }
                break;

            case ScheduledEventKind.MetronomeBeat:
                if (item.TriggerMidiClick && midiOutput is not null)
                {
                    int prevClick = Interlocked.Exchange(ref _activeClickNote, item.Note);
                    if (prevClick >= 0)
                    {
                        midiOutput.SendNoteOff(MetronomeScheduler.DrumChannel, prevClick);
                    }
                    midiOutput.SendNoteOn(MetronomeScheduler.DrumChannel, item.Note, item.Velocity);
                }

                lock (_dispatchedStateLock)
                {
                    if (item.BeatEvent.IsCountIn)
                    {
                        int countInBeatIndex = item.BeatEvent.BeatInBar - 1;
                        if (countInBeatIndex > _lastDispatchedCountInBeatIndex)
                        {
                            _lastDispatchedCountInBeatIndex = countInBeatIndex;
                        }
                    }
                    else if (item.BeatEvent.SongTimeMs > _lastDispatchedPlaybackBeatSongMs)
                    {
                        _lastDispatchedPlaybackBeatSongMs = item.BeatEvent.SongTimeMs;
                    }
                }

                Volatile.Read(ref _onMetronomeBeat)?.Invoke(item.BeatEvent);
                break;

            case ScheduledEventKind.MetronomeClickOff:
                if (midiOutput is not null && Interlocked.CompareExchange(ref _activeClickNote, -1, item.Note) == item.Note)
                {
                    midiOutput.SendNoteOff(MetronomeScheduler.DrumChannel, item.Note);
                }
                break;
        }
    }

    private void Enqueue(ScheduledOutputEvent evt)
    {
        lock (_sync)
        {
            if (_disposed || evt.Generation != _generation)
            {
                return;
            }
            if (_count == _heap.Length)
            {
                Array.Resize(ref _heap, checked(_heap.Length * 2));
            }
            evt = evt with
            {
                Sequence = ++_sequence
            };
            long prevTopTicks = _count > 0 ? _heap[0].TargetTicks : long.MaxValue;
            _heap[_count] = evt;
            SiftUpLocked(_count++);
            if (_count == 1 || evt.TargetTicks < prevTopTicks)
            {
                Interlocked.Increment(ref _wakeEpoch);
                _wakeSignal?.Set();
            }
        }
    }

    private void WorkerLoop(ManualResetEventSlim? workerReady)
    {
        AutoResetEvent wakeSignal = _wakeSignal!;
        IDisposable? timerPeriodScope = null;
        int consecutiveFailures = 0, faultBackoffMs = InitialFaultBackoffMs, suppressedFaultLogs = 0;
        long lastFaultLogTicks = 0;

        try
        {
            if (workerReady is not null)
            {
                try
                {
                    timerPeriodScope = AcquireTimerResolutionScope();
                }
                finally { workerReady.Set(); }
            }

            while (!Volatile.Read(ref _disposed))
            {
                try
                {
                    int dispatched = ProcessDueEvents(_clock.NowTicks);
                    bool hasNext;
                    long nextTicks, localWakeEpoch;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            return;
                        }
                        hasNext = _count > 0;
                        nextTicks = hasNext ? _heap[0].TargetTicks : 0L;
                        localWakeEpoch = Volatile.Read(ref _wakeEpoch);
                    }

                    if (dispatched > 0 || hasNext)
                    {
                        timerPeriodScope ??= AcquireTimerResolutionScope();
                    }

                    if (!hasNext)
                    {
                        consecutiveFailures = 0;
                        faultBackoffMs = InitialFaultBackoffMs;
                        if (timerPeriodScope is not null)
                        {
                            if (!wakeSignal.WaitOne(TimerResolutionIdleReleaseMs))
                            {
                                bool stillIdle;
                                lock (_sync)
                                {
                                    stillIdle = !_disposed && _count == 0;
                                }
                                if (stillIdle)
                                {
                                    ReleaseTimerResolutionScope(ref timerPeriodScope);
                                }
                            }
                            continue;
                        }

                        wakeSignal.WaitOne();
                        continue;
                    }

                    double remainingMs = _clock.TicksToMilliseconds(nextTicks - _clock.NowTicks);
                    if (remainingMs <= 0.0)
                    {
                        continue;
                    }
                    if (remainingMs > SpinThresholdMs)
                    {
                        consecutiveFailures = 0;
                        faultBackoffMs = InitialFaultBackoffMs;
                        wakeSignal.WaitOne(Math.Max(1, (int)Math.Floor(remainingMs - SleepSafetyMarginMs)));
                    }
                    else
                    {
                        var spin = default(SpinWait);
                        while (!Volatile.Read(ref _disposed) && Volatile.Read(ref _wakeEpoch) == localWakeEpoch && _clock.NowTicks < nextTicks)
                        {
                            spin.SpinOnce(sleep1Threshold: -1);
                        }
                        consecutiveFailures = 0;
                        faultBackoffMs = InitialFaultBackoffMs;
                    }
                }
                catch (Exception ex)
                {
                    ReleaseTimerResolutionScope(ref timerPeriodScope);
                    if (Volatile.Read(ref _disposed))
                    {
                        return;
                    }

                    consecutiveFailures++;
                    long nowSw = Stopwatch.GetTimestamp();
                    if (consecutiveFailures == 1 || nowSw - lastFaultLogTicks >= FaultLogMinIntervalTicks)
                    {
                        string msg = suppressedFaultLogs > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"Audio output scheduler worker caught an unhandled exception (consecutive failures: {consecutiveFailures}, {suppressedFaultLogs} earlier failures suppressed); backing off {faultBackoffMs} ms.")
                            : string.Create(CultureInfo.InvariantCulture, $"Audio output scheduler worker caught an unhandled exception (consecutive failures: {consecutiveFailures}); backing off {faultBackoffMs} ms.");
                        AppLog.Error(LogCategory, msg, ex);
                        lastFaultLogTicks = nowSw;
                        suppressedFaultLogs = 0;
                    }
                    else
                    {
                        suppressedFaultLogs++;
                    }

                    int sleepMs = faultBackoffMs;
                    faultBackoffMs = Math.Min(MaxFaultBackoffMs, faultBackoffMs * 2);
                    long backoffStart = Stopwatch.GetTimestamp();
                    if (wakeSignal.WaitOne(sleepMs) && !Volatile.Read(ref _disposed) && consecutiveFailures >= 2)
                    {
                        int remMs = sleepMs - (int)((Stopwatch.GetTimestamp() - backoffStart) * (1000.0 / Stopwatch.Frequency));
                        if (remMs > 0)
                        {
                            Thread.Sleep(Math.Min(remMs, sleepMs));
                        }
                    }
                }
            }
        }
        finally
        {
            ReleaseTimerResolutionScope(ref timerPeriodScope);
            if (_wakeSignal is not null && Interlocked.Decrement(ref _wakeSignalRefCount) == 0)
            {
                _wakeSignal.Dispose();
            }
        }
    }

    private IDisposable? AcquireTimerResolutionScope()
    {
        try
        {
            return _timerResolutionProvider.AcquireHighResolution(1);
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Failed to acquire high-resolution timer period; continuing with default OS timer resolution.", ex); return null; }
    }

    private static void ReleaseTimerResolutionScope(ref IDisposable? scope)
    {
        IDisposable? active = scope;
        if (active is null)
        {
            return;
        }
        scope = null;
        try
        {
            active.Dispose();
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Failed to release high-resolution timer period scope.", ex); }
    }

    private ScheduledOutputEvent PopMinLocked()
    {
        ScheduledOutputEvent min = _heap[0];
        if (--_count > 0)
        {
            _heap[0] = _heap[_count];
            SiftDownLocked(0);
        }
        return min;
    }

    private void SiftUpLocked(int index)
    {
        ScheduledOutputEvent item = _heap[index];
        while (index > 0)
        {
            int parent = (index - 1) >> 1;
            if (CompareEvents(item, _heap[parent]) >= 0)
            {
                break;
            }
            _heap[index] = _heap[parent];
            index = parent;
        }

        _heap[index] = item;
    }

    private void SiftDownLocked(int index)
    {
        ScheduledOutputEvent item = _heap[index];
        int half = _count >> 1;
        while (index < half)
        {
            int child = (index << 1) + 1;
            if (child + 1 < _count && CompareEvents(_heap[child + 1], _heap[child]) < 0)
            {
                child++;
            }
            if (CompareEvents(item, _heap[child]) <= 0)
            {
                break;
            }
            _heap[index] = _heap[child];
            index = child;
        }

        _heap[index] = item;
    }

    private static int CompareEvents(in ScheduledOutputEvent a, in ScheduledOutputEvent b)
    {
        int cmp = a.TargetTicks.CompareTo(b.TargetTicks);
        return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
    }

    private enum ScheduledEventKind : byte
    {
        NoteOn = 0, NoteOff = 1, MetronomeBeat = 2, MetronomeClickOff = 3
    }

    private readonly record struct ScheduledOutputEvent(
        long TargetTicks, long Sequence, long Generation, ScheduledEventKind Kind,
        int Channel, int Note, int Velocity, MetronomeBeatEvent BeatEvent,
        bool TriggerMidiClick, bool IsDownbeat, int SongNoteIndex = -1);
}
