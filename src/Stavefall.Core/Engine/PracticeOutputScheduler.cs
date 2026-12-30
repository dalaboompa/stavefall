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
    /// <summary>Schedules a MIDI Control Change message (such as CC64 sustain pedal) at <paramref name="targetTicks"/> under <paramref name="generation"/>.</summary>
    void ScheduleControlChange(long targetTicks, int channel, int controller, int value, long generation)
    {
    }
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
    private readonly long _lookaheadTicks;
    private readonly object _sync = new(), _dispatchedStateLock = new();
    private readonly byte[] _dispatchedChannelNoteRefCount = new byte[16 * PracticeRenderSnapshot.MidiKeyCount];
    private readonly AutoResetEvent? _wakeSignal;
    private readonly Thread? _workerThread;
    private ScheduledOutputEvent[] _heap;
    private IMidiOutput? _midiOutput;
    private Action<MetronomeBeatEvent>? _onMetronomeBeat;
    private int _count, _inFlightDispatches, _wakeSignalRefCount, _dispatchedTotalNoteCount, _activeClickNote = -1, _lastDispatchedNoteIndex = -1, _lastDispatchedCountInBeatIndex = -1;
    private ushort _dispatchedChannelMask;
    private long _sequence, _generation = 1, _wakeEpoch;
    private double _lastDispatchedPlaybackBeatSongMs = double.NegativeInfinity;
    private bool _disposed;

    /// <summary>Initializes a new instance of <see cref="StopwatchOutputScheduler"/>.</summary>
    public StopwatchOutputScheduler(
        IPracticeClock? clock = null, IMidiOutput? midiOutput = null, Action<MetronomeBeatEvent>? onMetronomeBeat = null,
        double lookaheadMs = 80.0, bool startBackgroundThread = true, int capacity = 1024, ITimerResolutionProvider? timerResolutionProvider = null)
        : this(clock, midiOutput, onMetronomeBeat, lookaheadMs, startBackgroundThread, capacity, timerResolutionProvider, true)
    {
    }

    internal static StopwatchOutputScheduler CreateWithoutStartupTimerWarmup(
        IPracticeClock? clock, IMidiOutput? midiOutput, Action<MetronomeBeatEvent>? onMetronomeBeat, double lookaheadMs, ITimerResolutionProvider? timerResolutionProvider)
        => new(clock, midiOutput, onMetronomeBeat, lookaheadMs, true, 1024, timerResolutionProvider, false);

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
        (_clock, _timerResolutionProvider, _midiOutput, _onMetronomeBeat) = (clock ?? StopwatchClock.Shared, timerResolutionProvider ?? NullTimerResolutionProvider.Instance, midiOutput, onMetronomeBeat);
        _heap = new ScheduledOutputEvent[capacity];
        _lookaheadTicks = _clock.MillisecondsToTicks(lookaheadMs);
        if (startBackgroundThread)
        {
            (_wakeSignal, _wakeSignalRefCount) = (new AutoResetEvent(false), 2);
            using var workerReady = prewarmTimerOnStart ? new ManualResetEventSlim(false) : null;
            _workerThread = new Thread(state => WorkerLoop((ManualResetEventSlim?)state)) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Stavefall.AudioOutputScheduler" };
            try
            {
                _workerThread.Start(workerReady);
                workerReady?.Wait();
            }
            catch
            {
                _wakeSignalRefCount = 0;
                _wakeSignal.Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc />
    public long LookaheadTicks => _lookaheadTicks;
    /// <summary>Gets the number of currently queued output events.</summary>
    public int PendingCount => ReadLocked(static s => s._count);
    internal int CapacityForTest => ReadLocked(static s => s._heap.Length);
    internal bool HasDispatchedNotes => Volatile.Read(ref _dispatchedTotalNoteCount) > 0;
    /// <summary>Updates the MIDI output sink used when dispatching scheduled events.</summary>
    public void SetMidiOutput(IMidiOutput? midiOutput) => Volatile.Write(ref _midiOutput, midiOutput);
    /// <summary>Updates the callback invoked when a scheduled metronome beat reaches its due time.</summary>
    public void SetMetronomeCallback(Action<MetronomeBeatEvent>? callback) => Volatile.Write(ref _onMetronomeBeat, callback);
    /// <inheritdoc />
    public void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation) => ScheduleNoteOn(targetTicks, channel, note, velocity, generation, -1);
    /// <summary>Schedules a MIDI Note On message at <paramref name="targetTicks"/> recording <paramref name="songNoteIndex"/>.</summary>
    public void ScheduleNoteOn(long targetTicks, int channel, int note, int velocity, long generation, int songNoteIndex)
        => Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.NoteOn, channel & 0x0F, note & 0x7F, Math.Clamp(velocity, 0, 127), default, false, false, songNoteIndex));
    /// <inheritdoc />
    public void ScheduleNoteOff(long targetTicks, int channel, int note, long generation)
        => Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.NoteOff, channel & 0x0F, note & 0x7F, 0, default, false, false));

    /// <inheritdoc />
    public void ScheduleControlChange(long targetTicks, int channel, int controller, int value, long generation)
        => Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.ControlChange, channel & 0x0F, controller & 0x7F, Math.Clamp(value, 0, 127), default, false, false));

    /// <inheritdoc />
    public void ScheduleMetronomeBeat(long targetTicks, MetronomeBeatEvent beatEvent, bool triggerMidiClick, bool isDownbeat, long clickDurationTicks, long generation)
    {
        int note = isDownbeat ? MetronomeScheduler.AccentNote : MetronomeScheduler.RegularNote, vel = isDownbeat ? MetronomeScheduler.AccentVelocity : MetronomeScheduler.RegularVelocity;
        Enqueue(new ScheduledOutputEvent(targetTicks, 0, generation, ScheduledEventKind.MetronomeBeat, MetronomeScheduler.DrumChannel, note, vel, beatEvent, triggerMidiClick, isDownbeat));
        if (triggerMidiClick)
        {
            Enqueue(new ScheduledOutputEvent(targetTicks + Math.Max(1L, clickDurationTicks), 0, generation, ScheduledEventKind.MetronomeClickOff, MetronomeScheduler.DrumChannel, note, 0, default, false, isDownbeat));
        }
    }

    /// <inheritdoc />
    public long CancelPending() => CancelPendingAndConsumeWatermarks(out _, out _, out _);

    internal long CancelPendingAndConsumeWatermarks(out int lastNoteIdx, out int lastCountInIdx, out double lastBeatMs)
    {
        long nextGen;
        lock (_sync)
        {
            _count = 0;
            Volatile.Write(ref _generation, nextGen = _generation + 1);
            Interlocked.Increment(ref _wakeEpoch);
        }
        if (t_inDispatchDepth == 0 && Volatile.Read(ref _inFlightDispatches) > 0)
        {
            long start = Stopwatch.GetTimestamp(), timeout = (long)(Stopwatch.Frequency * (DispatchDrainTimeoutMs / 1000.0));
            var spin = default(SpinWait);
            while (Volatile.Read(ref _inFlightDispatches) > 0 && Stopwatch.GetTimestamp() - start < timeout)
            {
                spin.SpinOnce();
            }
        }
        lock (_dispatchedStateLock)
        {
            (lastNoteIdx, lastCountInIdx, lastBeatMs) = (_lastDispatchedNoteIndex, _lastDispatchedCountInBeatIndex, _lastDispatchedPlaybackBeatSongMs);
            (_lastDispatchedNoteIndex, _lastDispatchedCountInBeatIndex, _lastDispatchedPlaybackBeatSongMs) = (-1, -1, double.NegativeInfinity);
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
        return nextGen;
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
                if (item.Generation == Volatile.Read(ref _generation))
                {
                    DispatchEvent(item);
                    dispatched++;
                }
            }
            finally
            {
                t_inDispatchDepth--;
                Interlocked.Decrement(ref _inFlightDispatches);
            }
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
            (_disposed, _count, _activeClickNote) = (true, 0, -1);
            _generation++;
            Interlocked.Increment(ref _wakeEpoch);
            wakeSignal = _wakeSignal;
        }
        wakeSignal?.Set();
        if (_workerThread is { IsAlive: true } && Thread.CurrentThread != _workerThread)
        {
            _workerThread.Join(TimeSpan.FromMilliseconds(500));
        }
        if (_wakeSignal is not null && Interlocked.Decrement(ref _wakeSignalRefCount) == 0)
        {
            _wakeSignal.Dispose();
        }
    }

    internal ushort CopyDispatchedNoteCounts(byte[] destination)
    {
        lock (_dispatchedStateLock)
        {
            Buffer.BlockCopy(_dispatchedChannelNoteRefCount, 0, destination, 0, _dispatchedChannelNoteRefCount.Length);
            return _dispatchedChannelMask;
        }
    }

    internal void ResetDispatchedNoteTracking()
    {
        _ = Interlocked.Exchange(ref _activeClickNote, -1);
        lock (_dispatchedStateLock)
        {
            if (_dispatchedChannelMask != 0)
            {
                Array.Clear(_dispatchedChannelNoteRefCount);
                _dispatchedChannelMask = 0;
            }
            Volatile.Write(ref _dispatchedTotalNoteCount, 0);
            (_lastDispatchedNoteIndex, _lastDispatchedCountInBeatIndex, _lastDispatchedPlaybackBeatSongMs) = (-1, -1, double.NegativeInfinity);
        }
    }

    internal void SilenceActiveMetronomeClick()
    {
        if (Interlocked.Exchange(ref _activeClickNote, -1) is >= 0 and int prev)
        {
            Volatile.Read(ref _midiOutput)?.SendNoteOff(MetronomeScheduler.DrumChannel, prev);
        }
    }

    private T ReadLocked<T>(Func<StopwatchOutputScheduler, T> getter)
    {
        lock (_sync)
        {
            return getter(this);
        }
    }

    private void DispatchEvent(in ScheduledOutputEvent item)
    {
        IMidiOutput? midi = Volatile.Read(ref _midiOutput);
        switch (item.Kind)
        {
            case ScheduledEventKind.NoteOn:
                midi?.SendNoteOn(item.Channel, item.Note, item.Velocity);
                lock (_dispatchedStateLock)
                {
                    int key = (item.Channel << 7) | item.Note;
                    if (_dispatchedChannelNoteRefCount[key] < byte.MaxValue)
                    {
                        _dispatchedChannelNoteRefCount[key]++;
                        Volatile.Write(ref _dispatchedTotalNoteCount, _dispatchedTotalNoteCount + 1);
                        _dispatchedChannelMask |= (ushort)(1 << item.Channel);
                    }
                    _lastDispatchedNoteIndex = Math.Max(_lastDispatchedNoteIndex, item.SongNoteIndex);
                }
                break;
            case ScheduledEventKind.NoteOff:
                midi?.SendNoteOff(item.Channel, item.Note);
                lock (_dispatchedStateLock)
                {
                    int key = (item.Channel << 7) | item.Note;
                    if (_dispatchedChannelNoteRefCount[key] > 0)
                    {
                        _dispatchedChannelNoteRefCount[key]--;
                        Volatile.Write(ref _dispatchedTotalNoteCount, Math.Max(0, _dispatchedTotalNoteCount - 1));
                    }
                }
                break;
            case ScheduledEventKind.MetronomeBeat:
                if (item.TriggerMidiClick && midi is not null)
                {
                    if (Interlocked.Exchange(ref _activeClickNote, item.Note) is >= 0 and int prev)
                    {
                        midi.SendNoteOff(MetronomeScheduler.DrumChannel, prev);
                    }
                    midi.SendNoteOn(MetronomeScheduler.DrumChannel, item.Note, item.Velocity);
                }
                lock (_dispatchedStateLock)
                {
                    if (item.BeatEvent.IsCountIn)
                    {
                        _lastDispatchedCountInBeatIndex = Math.Max(_lastDispatchedCountInBeatIndex, item.BeatEvent.BeatInBar - 1);
                    }
                    else
                    {
                        _lastDispatchedPlaybackBeatSongMs = Math.Max(_lastDispatchedPlaybackBeatSongMs, item.BeatEvent.SongTimeMs);
                    }
                }
                Volatile.Read(ref _onMetronomeBeat)?.Invoke(item.BeatEvent);
                break;
            case ScheduledEventKind.MetronomeClickOff:
                if (midi is not null && Interlocked.CompareExchange(ref _activeClickNote, -1, item.Note) == item.Note)
                {
                    midi.SendNoteOff(MetronomeScheduler.DrumChannel, item.Note);
                }
                break;
            case ScheduledEventKind.ControlChange:
                midi?.SendControlChange(item.Channel, item.Note, item.Velocity);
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
            long prevTop = _count > 0 ? _heap[0].TargetTicks : long.MaxValue;
            _heap[_count] = evt;
            SiftUpLocked(_count++);
            if (_count == 1 || evt.TargetTicks < prevTop)
            {
                Interlocked.Increment(ref _wakeEpoch);
                _wakeSignal?.Set();
            }
        }
    }

    private void WorkerLoop(ManualResetEventSlim? workerReady)
    {
        AutoResetEvent wake = _wakeSignal!;
        IDisposable? timerScope = null;
        int failures = 0, backoffMs = InitialFaultBackoffMs, suppressed = 0;
        long lastFaultTicks = 0;
        try
        {
            if (workerReady is not null)
            {
                try
                {
                    timerScope = AcquireTimerScope();
                }
                finally
                {
                    workerReady.Set();
                }
            }
            while (!Volatile.Read(ref _disposed))
            {
                try
                {
                    int dispatched = ProcessDueEvents(_clock.NowTicks);
                    bool hasNext;
                    long nextTicks, localEpoch;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            return;
                        }
                        (hasNext, nextTicks, localEpoch) = (_count > 0, _count > 0 ? _heap[0].TargetTicks : 0L, Volatile.Read(ref _wakeEpoch));
                    }
                    if (dispatched > 0 || hasNext)
                    {
                        timerScope ??= AcquireTimerScope();
                    }
                    if (!hasNext)
                    {
                        (failures, backoffMs) = (0, InitialFaultBackoffMs);
                        if (timerScope is not null)
                        {
                            if (!wake.WaitOne(TimerResolutionIdleReleaseMs) && ReadLocked(static s => !s._disposed && s._count == 0))
                            {
                                ReleaseTimerScope(ref timerScope);
                            }
                            continue;
                        }
                        wake.WaitOne();
                        continue;
                    }
                    double remMs = _clock.TicksToMilliseconds(nextTicks - _clock.NowTicks);
                    if (remMs <= 0.0)
                    {
                        continue;
                    }
                    (failures, backoffMs) = (0, InitialFaultBackoffMs);
                    if (remMs > SpinThresholdMs)
                    {
                        wake.WaitOne(Math.Max(1, (int)Math.Floor(remMs - SleepSafetyMarginMs)));
                    }
                    else
                    {
                        var spin = default(SpinWait);
                        while (!Volatile.Read(ref _disposed) && Volatile.Read(ref _wakeEpoch) == localEpoch && _clock.NowTicks < nextTicks)
                        {
                            spin.SpinOnce(sleep1Threshold: -1);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ReleaseTimerScope(ref timerScope);
                    if (Volatile.Read(ref _disposed))
                    {
                        return;
                    }
                    failures++;
                    long nowSw = Stopwatch.GetTimestamp();
                    if (failures == 1 || nowSw - lastFaultTicks >= FaultLogMinIntervalTicks)
                    {
                        AppLog.Error(LogCategory, suppressed > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"Audio output scheduler worker caught an unhandled exception (consecutive failures: {failures}, {suppressed} earlier failures suppressed); backing off {backoffMs} ms.")
                            : string.Create(CultureInfo.InvariantCulture, $"Audio output scheduler worker caught an unhandled exception (consecutive failures: {failures}); backing off {backoffMs} ms."), ex);
                        (lastFaultTicks, suppressed) = (nowSw, 0);
                    }
                    else
                    {
                        suppressed++;
                    }
                    int sleepMs = backoffMs;
                    backoffMs = Math.Min(MaxFaultBackoffMs, backoffMs * 2);
                    long backoffStart = Stopwatch.GetTimestamp();
                    if (wake.WaitOne(sleepMs) && !Volatile.Read(ref _disposed) && failures >= 2)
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
            ReleaseTimerScope(ref timerScope);
            if (_wakeSignal is not null && Interlocked.Decrement(ref _wakeSignalRefCount) == 0)
            {
                _wakeSignal.Dispose();
            }
        }
    }

    private IDisposable? AcquireTimerScope()
    {
        try
        {
            return _timerResolutionProvider.AcquireHighResolution(1);
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Failed to acquire high-resolution timer period; continuing with default OS timer resolution.", ex);
            return null;
        }
    }

    private static void ReleaseTimerScope(ref IDisposable? scope)
    {
        if (scope is not { } active)
        {
            return;
        }
        scope = null;
        try
        {
            active.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Failed to release high-resolution timer period scope.", ex);
        }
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
        while (index > 0 && CompareEvents(item, _heap[(index - 1) >> 1]) < 0)
        {
            _heap[index] = _heap[(index - 1) >> 1];
            index = (index - 1) >> 1;
        }
        _heap[index] = item;
    }

    private void SiftDownLocked(int index)
    {
        ScheduledOutputEvent item = _heap[index];
        for (int half = _count >> 1; index < half;)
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
        if (cmp != 0)
        {
            return cmp;
        }
        int pa = a.Kind == ScheduledEventKind.ControlChange ? 0 : 1;
        int pb = b.Kind == ScheduledEventKind.ControlChange ? 0 : 1;
        return pa != pb ? pa.CompareTo(pb) : a.Sequence.CompareTo(b.Sequence);
    }

    private enum ScheduledEventKind : byte
    {
        NoteOn = 0, NoteOff = 1, MetronomeBeat = 2, MetronomeClickOff = 3, ControlChange = 4
    }

    private readonly record struct ScheduledOutputEvent(
        long TargetTicks, long Sequence, long Generation, ScheduledEventKind Kind,
        int Channel, int Note, int Velocity, MetronomeBeatEvent BeatEvent,
        bool TriggerMidiClick, bool IsDownbeat, int SongNoteIndex = -1);
}
