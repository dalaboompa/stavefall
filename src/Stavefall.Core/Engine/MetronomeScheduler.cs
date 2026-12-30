using Stavefall.Core.Midi;
using Stavefall.Core.Models;

namespace Stavefall.Core.Engine;

/// <summary>Represents a single emitted metronome or count-in beat event.</summary>
public readonly record struct MetronomeBeatEvent(int BarNumber, int BeatInBar, int BeatsInBar, bool IsDownbeat, bool IsCountIn, double SongTimeMs);

internal readonly record struct PrecomputedBeat(int BarNumber, int BeatInBar, int BeatsInBar, bool IsDownbeat, double SongTimeMs, long Tick);

/// <summary>Pre-computes beat positions from <see cref="SongModel.Bars"/> and schedules zero-allocation playback and count-in clicks.</summary>
internal sealed class MetronomeScheduler
{
    public const int DrumChannel = 9, AccentNote = 76, RegularNote = 77, AccentVelocity = 110, RegularVelocity = 85;
    public const double ClickDurationMs = 40.0;

    private PrecomputedBeat[] _beats = [];
    private int _nextBeatIndex, _scheduledBeatIndex, _activeClickNote = -1;
    private long _clickOffTicks;
    private int _countInBarNumber = 1, _countInNumerator = 4, _countInDenominator = 4, _countInNextBeatIndex, _countInScheduledBeatIndex;
    private double _countInTargetSongMs, _countInTotalSongMs = 2000.0, _countInBeatSongMs = 500.0;
    private bool _useCompoundMeterGrouping;

    /// <summary>Gets or sets a value indicating whether compound meters (<c>6/8</c>, <c>9/8</c>, <c>12/8</c>) group metronome beats by dotted quarter notes instead of eighth notes.</summary>
    public bool UseCompoundMeterGrouping
    {
        get => _useCompoundMeterGrouping;
        set => _useCompoundMeterGrouping = value;
    }

    public int CountInBarNumber => _countInBarNumber;
    public int CountInNumerator => _countInNumerator;
    public int CountInDenominator => _countInDenominator;
    public double CountInTotalSongMs => _countInTotalSongMs;
    public double CountInTargetSongMs => _countInTargetSongMs;
    public int FiredCountInBeats => _countInNextBeatIndex;
    public int NextBeatIndex => _nextBeatIndex;
    public int PrecomputedBeatCount => _beats.Length;
    public bool HasActiveClick => _activeClickNote >= 0;
    public long ActiveClickOffTicks => _clickOffTicks;

    public void LoadSong(SongModel song)
    {
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        _nextBeatIndex = _scheduledBeatIndex = 0;
        if (bars.Length == 0 || song.Ppqn <= 0)
        {
            _beats = [];
            return;
        }
        var list = new List<PrecomputedBeat>(bars.Length * 4);
        for (int i = 0; i < bars.Length; i++)
        {
            BarMarker bar = bars[i];
            ComputeBarBeatSpec(bar, song.Ppqn, _useCompoundMeterGrouping, out int beatsInFullBar, out double ticksPerBeat);
            long fullBarTicks = Math.Max(1L, (long)Math.Round(beatsInFullBar * ticksPerBeat, MidpointRounding.AwayFromZero));
            long barEndTick = bar.StartTick + bar.LengthTicks;
            long pickupMargin = Math.Max(1L, (long)Math.Round(ticksPerBeat * 0.25, MidpointRounding.AwayFromZero));

            if (i == 0 && bar.LengthTicks > 0 && bar.LengthTicks < fullBarTicks - pickupMargin)
            {
                int pickupBeats = Math.Clamp((int)Math.Round(bar.LengthTicks / ticksPerBeat, MidpointRounding.AwayFromZero), 1, beatsInFullBar);
                if (pickupBeats < beatsInFullBar)
                {
                    int firstBeatNum = beatsInFullBar - pickupBeats + 1;
                    for (int k = 0; k < pickupBeats; k++)
                    {
                        long beatTick = barEndTick - (long)Math.Round((pickupBeats - k) * ticksPerBeat, MidpointRounding.AwayFromZero);
                        beatTick = Math.Clamp(beatTick, bar.StartTick, Math.Max(bar.StartTick, barEndTick - 1));
                        list.Add(new PrecomputedBeat(bar.BarNumber, firstBeatNum + k, beatsInFullBar, false, song.TickToTimeMs(beatTick), beatTick));
                    }
                    continue;
                }
            }

            for (int b = 0; b < beatsInFullBar; b++)
            {
                long beatTick = bar.StartTick + (long)Math.Round(b * ticksPerBeat, MidpointRounding.AwayFromZero);
                if (beatTick >= barEndTick)
                {
                    break;
                }
                list.Add(new PrecomputedBeat(bar.BarNumber, b + 1, beatsInFullBar, b == 0, song.TickToTimeMs(beatTick), beatTick));
            }
        }
        _beats = list.ToArray();
    }

    public bool TryGetBeatInBarAtSongMs(double songTimeMs, out int beatInBar)
    {
        if (_beats.Length == 0)
        {
            beatInBar = 1;
            return false;
        }
        int lo = 0, hi = _beats.Length - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_beats[mid].SongTimeMs <= songTimeMs + 1e-6)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        beatInBar = _beats[idx].BeatInBar;
        return true;
    }

    internal static void ComputeBarBeatSpec(BarMarker bar, int ppqn, bool useCompoundGrouping, out int beatsInFullBar, out double ticksPerBeat)
    {
        int num = Math.Max(1, bar.Numerator);
        int den = bar.Denominator > 0 ? bar.Denominator : 4;
        if (useCompoundGrouping && den == 8 && num >= 6 && num % 3 == 0)
        {
            beatsInFullBar = num / 3;
            ticksPerBeat = ppqn * 1.5;
        }
        else
        {
            beatsInFullBar = num;
            ticksPerBeat = (double)ppqn * 4.0 / den;
        }
    }

    public void ResetPlaybackCursor(double startSongMs) => _nextBeatIndex = _scheduledBeatIndex = FindBeatIndexAtOrAfter(startSongMs);
    public void ResetScheduledPlaybackCursor(double songTimeMs) => _scheduledBeatIndex = Math.Max(_nextBeatIndex, FindBeatIndexAtOrAfter(songTimeMs));
    public void SetScheduledPlaybackBeatIndex(int beatIndex) => _scheduledBeatIndex = Math.Clamp(beatIndex, 0, _beats.Length);
    public void ResetScheduledCountInCursor() => _countInScheduledBeatIndex = _countInNextBeatIndex;
    public void ResetScheduledCountInCursor(int beatIndex) => _countInScheduledBeatIndex = Math.Clamp(beatIndex, 0, _countInNumerator);

    public bool TryConsumeNextCountInBeatUpTo(int maxBeatIndexInclusive, out MetronomeBeatEvent beatEvent)
    {
        bool hit = _countInNextBeatIndex <= maxBeatIndexInclusive && _countInNextBeatIndex < _countInNumerator;
        beatEvent = hit ? CreateCountInBeat(_countInNextBeatIndex++) : default;
        if (hit)
        {
            _countInScheduledBeatIndex = Math.Max(_countInScheduledBeatIndex, _countInNextBeatIndex);
        }
        return hit;
    }

    public bool TryConsumeNextPlaybackBeatUpTo(double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
    {
        bool hit = TryAdvancePlaybackBeat(ref _nextBeatIndex, maxSongTimeMs, isLoopEnabled, loopEndMs, out beatEvent);
        if (hit)
        {
            _scheduledBeatIndex = Math.Max(_scheduledBeatIndex, _nextBeatIndex);
        }
        return hit;
    }

    public void AdvancePlaybackCursor(double songTimeMs)
    {
        while (_nextBeatIndex < _beats.Length && _beats[_nextBeatIndex].SongTimeMs < songTimeMs - 1e-6)
        {
            _nextBeatIndex++;
        }
        _scheduledBeatIndex = _nextBeatIndex;
    }

    public void PrepareCountIn(SongModel song, double startSongMs)
    {
        (_countInTargetSongMs, _countInNextBeatIndex, _countInScheduledBeatIndex) = (startSongMs, 0, 0);
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        if (bars.Length == 0 || song.Ppqn <= 0)
        {
            (_countInBarNumber, _countInNumerator, _countInDenominator, _countInTotalSongMs, _countInBeatSongMs) = (1, 4, 4, 2000.0, 500.0);
            return;
        }
        int barIdx = FindBarIndexAtSongMs(bars, startSongMs, 0, bars.Length - 1);
        BarMarker bar = bars[barIdx];
        int den = bar.Denominator > 0 ? bar.Denominator : 4;
        ComputeBarBeatSpec(bar, song.Ppqn, _useCompoundMeterGrouping, out int beatsInFullBar, out double ticksPerBeat);

        int countInBeats = beatsInFullBar;
        long fullBarTicks = Math.Max(1L, (long)Math.Round(beatsInFullBar * ticksPerBeat, MidpointRounding.AwayFromZero));
        long pickupMargin = Math.Max(1L, (long)Math.Round(ticksPerBeat * 0.25, MidpointRounding.AwayFromZero));
        if (barIdx == 0 && startSongMs <= bar.StartTimeMs + 1e-6 && bar.LengthTicks > 0 && bar.LengthTicks < fullBarTicks - pickupMargin)
        {
            int pickupBeats = (int)Math.Floor((bar.LengthTicks + ticksPerBeat * 0.1) / ticksPerBeat);
            if (pickupBeats >= 1 && pickupBeats < beatsInFullBar)
            {
                countInBeats = beatsInFullBar - pickupBeats;
            }
        }

        ReadOnlySpan<TempoChange> tempos = song.TempoChangesSpan;
        long usPerQ = FindTempoUsAtSongMs(tempos, bar.StartTick, startSongMs);
        double beatMs = ticksPerBeat * usPerQ / (song.Ppqn * 1000.0);
        double totalMs = beatMs * countInBeats;
        if (!double.IsFinite(totalMs) || totalMs <= 0.0 || !double.IsFinite(beatMs) || beatMs <= 0.0)
        {
            beatMs = 500.0;
            totalMs = beatMs * countInBeats;
        }
        (_countInBarNumber, _countInNumerator, _countInDenominator, _countInTotalSongMs, _countInBeatSongMs) = (bar.BarNumber, countInBeats, den, totalMs, beatMs);
    }

    private static long FindTempoUsAtSongMs(ReadOnlySpan<TempoChange> tempos, long fallbackTick, double startSongMs)
    {
        if (tempos.Length == 0)
        {
            return SongTimelineBuilder.DefaultUsPerQuarter;
        }
        if (startSongMs <= 0.0)
        {
            return fallbackTick < tempos[0].Tick
                ? SongTimelineBuilder.DefaultUsPerQuarter
                : tempos[SongTimelineBuilder.FindTempoSegmentIndex(tempos, 0, fallbackTick)].MicrosecondsPerQuarterNote;
        }
        int lo = 0, hi = tempos.Length - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (tempos[mid].TimeMs <= startSongMs + 1e-6)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return idx >= 0 ? tempos[idx].MicrosecondsPerQuarterNote : SongTimelineBuilder.DefaultUsPerQuarter;
    }

    public bool TryGetNextCountInBeat(double elapsedMs, out MetronomeBeatEvent beatEvent)
        => TryAdvanceCountInBeat(ref _countInNextBeatIndex, elapsedMs, out _, out beatEvent);

    public bool TryGetNextScheduledCountInBeat(double maxElapsedMs, out double beatElapsedMs, out MetronomeBeatEvent beatEvent)
        => TryAdvanceCountInBeat(ref _countInScheduledBeatIndex, maxElapsedMs, out beatElapsedMs, out beatEvent);

    public bool TryPeekNextCountInBeatElapsedSongMs(out double beatElapsedMs)
    {
        bool ok = _countInNextBeatIndex < _countInNumerator;
        beatElapsedMs = ok ? _countInNextBeatIndex * _countInBeatSongMs : 0.0;
        return ok;
    }

    public bool TryGetNextPlaybackBeat(double songTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
        => TryAdvancePlaybackBeat(ref _nextBeatIndex, songTimeMs, isLoopEnabled, loopEndMs, out beatEvent);

    public bool TryGetNextScheduledPlaybackBeat(double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
        => TryAdvancePlaybackBeat(ref _scheduledBeatIndex, maxSongTimeMs, isLoopEnabled, loopEndMs, out beatEvent);

    public bool TryPeekNextPlaybackBeatSongMs(bool isLoopEnabled, double loopEndMs, out double beatSongMs)
    {
        bool ok = _nextBeatIndex < _beats.Length && (!isLoopEnabled || _beats[_nextBeatIndex].SongTimeMs < loopEndMs - 1e-6);
        beatSongMs = ok ? _beats[_nextBeatIndex].SongTimeMs : 0.0;
        return ok;
    }

    public void TriggerAudibleClick(IMidiOutput? midiOutput, bool isDownbeat, long nowTicks, long clickDurationTicks)
    {
        if (midiOutput is null)
        {
            return;
        }
        if (_activeClickNote >= 0)
        {
            midiOutput.SendNoteOff(DrumChannel, _activeClickNote);
        }
        int note = isDownbeat ? AccentNote : RegularNote;
        midiOutput.SendNoteOn(DrumChannel, note, isDownbeat ? AccentVelocity : RegularVelocity);
        (_activeClickNote, _clickOffTicks) = (note, nowTicks + clickDurationTicks);
    }

    public void UpdateClickNoteOff(IMidiOutput? midiOutput, long nowTicks)
    {
        if (_activeClickNote >= 0 && nowTicks >= _clickOffTicks)
        {
            SilenceActiveClick(midiOutput);
        }
    }

    public void SilenceActiveClick(IMidiOutput? midiOutput)
    {
        if (_activeClickNote >= 0)
        {
            midiOutput?.SendNoteOff(DrumChannel, _activeClickNote);
            _activeClickNote = -1;
        }
    }

    public static BarMarker FindBarAtSongMs(ReadOnlySpan<BarMarker> bars, double songTimeMs) => bars[FindBarIndexAtSongMs(bars, songTimeMs, 0, bars.Length - 1)];

    internal static int FindBarIndexAtSongMs(ReadOnlySpan<BarMarker> bars, double songTimeMs, int lo, int hi)
    {
        int idx = lo;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (bars[mid].StartTimeMs <= songTimeMs + 1e-6)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return idx;
    }

    public int FindBeatIndexAtOrAfter(double startSongMs)
    {
        int lo = 0, hi = _beats.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_beats[mid].SongTimeMs < startSongMs - 1e-6)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }

    private MetronomeBeatEvent CreateCountInBeat(int beatIndex) => new(_countInBarNumber, beatIndex + 1, _countInNumerator, beatIndex == 0, true, _countInTargetSongMs);

    private bool TryAdvanceCountInBeat(ref int index, double maxElapsedMs, out double beatElapsedMs, out MetronomeBeatEvent beatEvent)
    {
        if (index < _countInNumerator && (beatElapsedMs = index * _countInBeatSongMs) <= maxElapsedMs + 1e-6)
        {
            beatEvent = CreateCountInBeat(index++);
            return true;
        }
        (beatElapsedMs, beatEvent) = (0.0, default);
        return false;
    }

    private bool TryAdvancePlaybackBeat(ref int index, double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
    {
        if (index < _beats.Length && _beats[index] is var b && (!isLoopEnabled || b.SongTimeMs < loopEndMs - 1e-6) && b.SongTimeMs <= maxSongTimeMs + 1e-6)
        {
            index++;
            beatEvent = new MetronomeBeatEvent(b.BarNumber, b.BeatInBar, b.BeatsInBar, b.IsDownbeat, false, b.SongTimeMs);
            return true;
        }
        beatEvent = default;
        return false;
    }
}
