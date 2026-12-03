using Stavefall.Core.Timing;

namespace Stavefall.Core.Midi;

/// <summary>Represents the lifecycle state of a latency calibration session.</summary>
public enum CalibrationState
{
    /// <summary>No calibration session is currently active.</summary>
    Idle = 0,
    /// <summary>Lead-in metronome beats are counting before tap recording targets begin.</summary>
    LeadIn = 1,
    /// <summary>Target beats are active and incoming taps are matched against beat times.</summary>
    Listening = 2,
    /// <summary>All target beats have elapsed or <see cref="LatencyCalibrator.Complete"/> was called.</summary>
    Completed = 3
}

/// <summary>Snapshot of real-time calibration progress for UI rendering.</summary>
public readonly record struct CalibrationProgress(CalibrationState State, int CurrentBeatIndex, int TotalBeats, bool IsLeadIn, double BeatProgress, int MatchedTapCount);

/// <summary>Final result produced by <see cref="LatencyCalibrator.Complete"/>.</summary>
public sealed record LatencyCalibrationResult(bool IsSuccess, double OffsetMs, int MatchedTapCount, int KeptTapCount, int RejectedOutlierCount, string? FailureReason);

/// <summary>Pure clock-driven tap-along latency calibration state machine.</summary>
public sealed class LatencyCalibrator
{
    /// <summary>Default calibration tempo in beats per minute.</summary>
    public const double DefaultBpm = 100.0;
    /// <summary>Minimum allowed calibration tempo in BPM.</summary>
    public const double MinBpm = 30.0;
    /// <summary>Maximum allowed calibration tempo in BPM.</summary>
    public const double MaxBpm = 240.0;
    /// <summary>Default number of silent/count-in beats before target beats start.</summary>
    public const int DefaultLeadInBeats = 4;
    /// <summary>Default number of target beats to tap along with.</summary>
    public const int DefaultTargetBeats = 8;
    /// <summary>Default minimum number of consistent matched taps required for a valid calibration.</summary>
    public const int DefaultMinRequiredTaps = 4;

    private const double MinInterTapDebounceMs = 80.0, MadScaleFactor = 1.4826, MinOutlierCutoffMs = 40.0;
    private readonly IPracticeClock _clock;
    private double?[] _beatOffsetsMs = [];
    private long _startTicks;
    private double _beatIntervalMs, _matchWindowMs;
    private double? _lastAcceptedTapMs;
    private int _unmatchedTapCount;

    /// <summary>Initializes a new instance of <see cref="LatencyCalibrator"/>.</summary>
    public LatencyCalibrator(IPracticeClock? clock = null) => _clock = clock ?? StopwatchClock.Shared;

    /// <summary>Gets the current calibration state.</summary>
    public CalibrationState State { get; private set; } = CalibrationState.Idle;
    /// <summary>Gets the configured tempo in beats per minute.</summary>
    public double Bpm { get; private set; } = DefaultBpm;
    /// <summary>Gets the configured number of lead-in beats.</summary>
    public int LeadInBeats { get; private set; } = DefaultLeadInBeats;
    /// <summary>Gets the configured number of target beats.</summary>
    public int TargetBeats { get; private set; } = DefaultTargetBeats;
    /// <summary>Gets the total number of beats (lead-in plus target beats).</summary>
    public int TotalBeats => LeadInBeats + TargetBeats;
    /// <summary>Gets the minimum number of valid taps required after outlier filtering.</summary>
    public int MinRequiredTaps { get; private set; } = DefaultMinRequiredTaps;
    /// <summary>Gets the number of target beats matched by taps in the current session.</summary>
    public int MatchedTapCount => _beatOffsetsMs.Count(static o => o.HasValue);
    /// <summary>Gets the number of taps ignored because they fell outside beat windows, bounced, or duplicated a beat.</summary>
    public int UnmatchedTapCount => _unmatchedTapCount;
    /// <summary>Gets the recorded per-beat timing offsets in milliseconds (<c>tapMs - beatMs</c>).</summary>
    public IReadOnlyList<double> RecordedOffsetsMs => _beatOffsetsMs.Where(static o => o.HasValue).Select(static o => o!.Value).ToList();

    /// <summary>Starts a new latency calibration session using the configured tempo and beat counts.</summary>
    public void Start(double bpm = DefaultBpm, int leadInBeats = DefaultLeadInBeats, int targetBeats = DefaultTargetBeats, int minRequiredTaps = DefaultMinRequiredTaps)
    {
        if (!double.IsFinite(bpm) || bpm is < MinBpm or > MaxBpm)
        {
            throw new ArgumentOutOfRangeException(nameof(bpm), $"BPM must be a finite value between {MinBpm} and {MaxBpm}.");
        }
        if (leadInBeats is < 0 or > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(leadInBeats), "Lead-in beats must be between 0 and 16.");
        }
        if (targetBeats is < 4 or > 32)
        {
            throw new ArgumentOutOfRangeException(nameof(targetBeats), "Target beats must be between 4 and 32.");
        }
        if (minRequiredTaps < 1 || minRequiredTaps > targetBeats)
        {
            throw new ArgumentOutOfRangeException(nameof(minRequiredTaps), $"Minimum required taps must be between 1 and {targetBeats}.");
        }

        Bpm = bpm;
        LeadInBeats = leadInBeats;
        TargetBeats = targetBeats;
        MinRequiredTaps = minRequiredTaps;
        _beatIntervalMs = 60_000.0 / bpm;
        _matchWindowMs = Math.Min(_beatIntervalMs * 0.45, 300.0);
        _beatOffsetsMs = new double?[targetBeats];
        _lastAcceptedTapMs = null;
        _unmatchedTapCount = 0;
        _startTicks = _clock.NowTicks;
        State = leadInBeats > 0 ? CalibrationState.LeadIn : CalibrationState.Listening;
    }

    /// <summary>Advances the calibration state based on the current clock time and returns progress metrics.</summary>
    public CalibrationProgress Update()
    {
        if (State == CalibrationState.Idle)
        {
            return new CalibrationProgress(CalibrationState.Idle, 0, TotalBeats, false, 0.0, 0);
        }
        if (State == CalibrationState.Completed)
        {
            return new CalibrationProgress(CalibrationState.Completed, Math.Max(0, TotalBeats - 1), TotalBeats, false, 1.0, MatchedTapCount);
        }

        double elapsedMs = Math.Max(0.0, _clock.TicksToMilliseconds(_clock.NowTicks - _startTicks));
        if (elapsedMs >= (LeadInBeats + TargetBeats - 1) * _beatIntervalMs + _matchWindowMs)
        {
            State = CalibrationState.Completed;
            return new CalibrationProgress(CalibrationState.Completed, Math.Max(0, TotalBeats - 1), TotalBeats, false, 1.0, MatchedTapCount);
        }

        double rawBeatPosition = elapsedMs / _beatIntervalMs;
        int beatIndex = Math.Clamp((int)Math.Floor(rawBeatPosition), 0, Math.Max(0, TotalBeats - 1));
        bool isLeadIn = beatIndex < LeadInBeats;
        State = isLeadIn ? CalibrationState.LeadIn : CalibrationState.Listening;
        return new CalibrationProgress(State, beatIndex, TotalBeats, isLeadIn, Math.Clamp(rawBeatPosition - Math.Floor(rawBeatPosition), 0.0, 1.0), MatchedTapCount);
    }

    /// <summary>Records a user tap and attempts to match it to the nearest target beat.</summary>
    public bool RecordTap(long? timestampTicks = null)
    {
        if (State is CalibrationState.Idle or CalibrationState.Completed || _beatOffsetsMs.Length == 0)
        {
            return false;
        }
        double tapMs = _clock.TicksToMilliseconds((timestampTicks ?? _clock.NowTicks) - _startTicks);
        if (tapMs < 0.0)
        {
            return false;
        }
        if (_lastAcceptedTapMs.HasValue && Math.Abs(tapMs - _lastAcceptedTapMs.Value) < MinInterTapDebounceMs)
        {
            _unmatchedTapCount++;
            return false;
        }

        int bestBeatIndex = -1;
        double bestAbsDiff = double.MaxValue, bestSignedDiff = 0.0;
        for (int k = 0; k < TargetBeats; k++)
        {
            double signedDiff = tapMs - (LeadInBeats + k) * _beatIntervalMs, absDiff = Math.Abs(signedDiff);
            if (absDiff < bestAbsDiff)
            {
                bestAbsDiff = absDiff;
                bestSignedDiff = signedDiff;
                bestBeatIndex = k;
            }
        }

        if (bestBeatIndex < 0 || bestAbsDiff > _matchWindowMs || _beatOffsetsMs[bestBeatIndex].HasValue)
        {
            _unmatchedTapCount++;
            return false;
        }
        _beatOffsetsMs[bestBeatIndex] = bestSignedDiff;
        _lastAcceptedTapMs = tapMs;
        return true;
    }

    /// <summary>Finalizes the calibration session, filters outliers using MAD, and computes the average offset.</summary>
    public LatencyCalibrationResult Complete()
    {
        if (State == CalibrationState.Idle)
        {
            return new LatencyCalibrationResult(false, 0.0, 0, 0, 0, "Calibration has not been started.");
        }
        State = CalibrationState.Completed;
        Span<double> matched = stackalloc double[32], deviations = stackalloc double[32], work = stackalloc double[32];
        int matchedCount = 0;
        for (int i = 0; i < _beatOffsetsMs.Length; i++)
        {
            if (_beatOffsetsMs[i].HasValue)
            {
                matched[matchedCount++] = _beatOffsetsMs[i]!.Value;
            }
        }
        if (matchedCount < MinRequiredTaps)
        {
            return new LatencyCalibrationResult(false, 0.0, matchedCount, 0, 0, $"Not enough taps recorded ({matchedCount} of {MinRequiredTaps} required).");
        }

        double median = ComputeMedian(matched[..matchedCount], work[..matchedCount]);
        for (int i = 0; i < matchedCount; i++)
        {
            deviations[i] = Math.Abs(matched[i] - median);
        }
        double cutoff = Math.Max(3.0 * MadScaleFactor * ComputeMedian(deviations[..matchedCount], work[..matchedCount]), MinOutlierCutoffMs);

        int keptCount = 0;
        double sum = 0.0;
        for (int i = 0; i < matchedCount; i++)
        {
            if (Math.Abs(matched[i] - median) <= cutoff)
            {
                sum += matched[i];
                keptCount++;
            }
        }
        int rejectedCount = matchedCount - keptCount;
        if (keptCount < MinRequiredTaps)
        {
            return new LatencyCalibrationResult(false, 0.0, matchedCount, keptCount, rejectedCount, $"Recorded taps were too inconsistent ({keptCount} consistent taps, {MinRequiredTaps} required).");
        }
        return new LatencyCalibrationResult(true, Math.Round(Math.Clamp(sum / keptCount, -500.0, 500.0), 1, MidpointRounding.AwayFromZero), matchedCount, keptCount, rejectedCount, null);
    }

    /// <summary>Resets the calibrator back to <see cref="CalibrationState.Idle"/> and returns <c>0.0</c> ms.</summary>
    public double Reset()
    {
        _beatOffsetsMs = [];
        _lastAcceptedTapMs = null;
        _unmatchedTapCount = 0;
        _startTicks = 0;
        State = CalibrationState.Idle;
        return 0.0;
    }

    private static double ComputeMedian(ReadOnlySpan<double> values, Span<double> scratch)
    {
        values.CopyTo(scratch);
        scratch.Sort();
        int mid = scratch.Length / 2;
        return scratch.Length % 2 == 0 ? (scratch[mid - 1] + scratch[mid]) * 0.5 : scratch[mid];
    }
}
