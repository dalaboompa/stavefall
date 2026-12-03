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
    private const long DefaultMicrosecondsPerQuarterNote = 500_000;

    private PrecomputedBeat[] _beats = [];
    private int _nextBeatIndex, _scheduledBeatIndex, _activeClickNote = -1;
    private long _clickOffTicks;
    private int _countInBarNumber = 1, _countInNumerator = 4, _countInDenominator = 4, _countInNextBeatIndex, _countInScheduledBeatIndex;
    private double _countInTargetSongMs, _countInTotalSongMs = 2000.0, _countInBeatSongMs = 500.0;

    public int CountInBarNumber => _countInBarNumber;
    public int CountInNumerator => _countInNumerator;
    public int CountInDenominator => _countInDenominator;
    public double CountInTotalSongMs => _countInTotalSongMs;
    public double CountInTargetSongMs => _countInTargetSongMs;
    public int FiredCountInBeats => _countInNextBeatIndex;
    public int NextBeatIndex => _nextBeatIndex;
    public bool HasActiveClick => _activeClickNote >= 0;
    public long ActiveClickOffTicks => _clickOffTicks;

    public void LoadSong(SongModel song)
    {
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        if (bars.Length == 0 || song.Ppqn <= 0)
        {
            _beats = [];
            _nextBeatIndex = 0;
            _scheduledBeatIndex = 0;
            return;
        }

        var list = new List<PrecomputedBeat>(bars.Length * 4);
        for (int i = 0; i < bars.Length; i++)
        {
            BarMarker bar = bars[i];
            int denominator = bar.Denominator > 0 ? bar.Denominator : 4;
            double ticksPerBeat = (double)song.Ppqn * 4.0 / denominator;
            long barEndTick = bar.StartTick + bar.LengthTicks;

            for (int b = 0; b < bar.Numerator; b++)
            {
                long beatTick = bar.StartTick + (long)Math.Round(b * ticksPerBeat, MidpointRounding.AwayFromZero);
                if (beatTick >= barEndTick)
                {
                    break;
                }
                list.Add(new PrecomputedBeat(bar.BarNumber, b + 1, bar.Numerator, b == 0, song.TickToTimeMs(beatTick), beatTick));
            }
        }

        _beats = list.ToArray();
        _nextBeatIndex = 0;
        _scheduledBeatIndex = 0;
    }

    public void ResetPlaybackCursor(double startSongMs) => _nextBeatIndex = _scheduledBeatIndex = FindBeatIndexAtOrAfter(startSongMs);
    public void ResetScheduledPlaybackCursor(double songTimeMs) => _scheduledBeatIndex = Math.Max(_nextBeatIndex, FindBeatIndexAtOrAfter(songTimeMs));
    public void SetScheduledPlaybackBeatIndex(int beatIndex) => _scheduledBeatIndex = Math.Clamp(beatIndex, 0, _beats.Length);
    public void ResetScheduledCountInCursor() => _countInScheduledBeatIndex = _countInNextBeatIndex;
    public void ResetScheduledCountInCursor(int beatIndex) => _countInScheduledBeatIndex = Math.Clamp(beatIndex, 0, _countInNumerator);

    public bool TryConsumeNextCountInBeatUpTo(int maxBeatIndexInclusive, out MetronomeBeatEvent beatEvent)
    {
        if (_countInNextBeatIndex <= maxBeatIndexInclusive && _countInNextBeatIndex < _countInNumerator)
        {
            beatEvent = CreateCountInBeat(_countInNextBeatIndex++);
            if (_countInScheduledBeatIndex < _countInNextBeatIndex)
            {
                _countInScheduledBeatIndex = _countInNextBeatIndex;
            }
            return true;
        }

        beatEvent = default;
        return false;
    }

    public bool TryConsumeNextPlaybackBeatUpTo(double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
    {
        if (!TryAdvancePlaybackBeat(ref _nextBeatIndex, maxSongTimeMs, isLoopEnabled, loopEndMs, out beatEvent))
        {
            return false;
        }
        if (_scheduledBeatIndex < _nextBeatIndex)
        {
            _scheduledBeatIndex = _nextBeatIndex;
        }
        return true;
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
        _countInTargetSongMs = startSongMs;
        _countInNextBeatIndex = 0;
        _countInScheduledBeatIndex = 0;

        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        if (bars.Length == 0 || song.Ppqn <= 0)
        {
            _countInBarNumber = 1;
            _countInNumerator = 4;
            _countInDenominator = 4;
            _countInTotalSongMs = 2000.0;
            _countInBeatSongMs = 500.0;
            return;
        }

        BarMarker startBar = FindBarAtSongMs(bars, startSongMs);
        long usPerQuarter = FindTempoAtTick(song.TempoChangesSpan, startBar.StartTick);
        int numerator = Math.Max(1, startBar.Numerator);
        int denominator = startBar.Denominator > 0 ? startBar.Denominator : 4;
        long fullBarTicks = Math.Max(1L, (long)numerator * song.Ppqn * 4L / denominator);
        double totalSongMs = (double)fullBarTicks * usPerQuarter / (song.Ppqn * 1000.0);
        if (!double.IsFinite(totalSongMs) || totalSongMs <= 0.0)
        {
            totalSongMs = 2000.0;
        }

        _countInBarNumber = startBar.BarNumber;
        _countInNumerator = numerator;
        _countInDenominator = denominator;
        _countInTotalSongMs = totalSongMs;
        _countInBeatSongMs = totalSongMs / numerator;
    }

    public bool TryGetNextCountInBeat(double countInElapsedSongMs, out MetronomeBeatEvent beatEvent)
    {
        if (_countInNextBeatIndex < _countInNumerator && countInElapsedSongMs + 1e-6 >= _countInNextBeatIndex * _countInBeatSongMs)
        {
            beatEvent = CreateCountInBeat(_countInNextBeatIndex++);
            return true;
        }

        beatEvent = default;
        return false;
    }

    public bool TryGetNextScheduledCountInBeat(double maxElapsedSongMs, out double beatElapsedSongMs, out MetronomeBeatEvent beatEvent)
    {
        if (_countInScheduledBeatIndex < _countInNumerator)
        {
            double triggerMs = _countInScheduledBeatIndex * _countInBeatSongMs;
            if (triggerMs <= maxElapsedSongMs + 1e-6)
            {
                beatElapsedSongMs = triggerMs;
                beatEvent = CreateCountInBeat(_countInScheduledBeatIndex++);
                return true;
            }
        }

        beatElapsedSongMs = 0.0;
        beatEvent = default;
        return false;
    }

    public bool TryPeekNextCountInBeatElapsedSongMs(out double beatElapsedSongMs)
    {
        if (_countInNextBeatIndex < _countInNumerator)
        {
            beatElapsedSongMs = _countInNextBeatIndex * _countInBeatSongMs;
            return true;
        }
        beatElapsedSongMs = 0.0;
        return false;
    }

    public bool TryGetNextPlaybackBeat(double songTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
        => TryAdvancePlaybackBeat(ref _nextBeatIndex, songTimeMs, isLoopEnabled, loopEndMs, out beatEvent);

    public bool TryGetNextScheduledPlaybackBeat(double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
        => TryAdvancePlaybackBeat(ref _scheduledBeatIndex, maxSongTimeMs, isLoopEnabled, loopEndMs, out beatEvent);

    public bool TryPeekNextPlaybackBeatSongMs(bool isLoopEnabled, double loopEndMs, out double beatSongMs)
    {
        if (_nextBeatIndex < _beats.Length)
        {
            PrecomputedBeat beat = _beats[_nextBeatIndex];
            if (!isLoopEnabled || beat.SongTimeMs < loopEndMs - 1e-6)
            {
                beatSongMs = beat.SongTimeMs;
                return true;
            }
        }

        beatSongMs = 0.0;
        return false;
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
        _activeClickNote = note;
        _clickOffTicks = nowTicks + clickDurationTicks;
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

    public static BarMarker FindBarAtSongMs(ReadOnlySpan<BarMarker> bars, double songTimeMs)
        => bars[FindBarIndexAtSongMs(bars, songTimeMs, 0, bars.Length - 1)];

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

    private MetronomeBeatEvent CreateCountInBeat(int beatIndex)
        => new(_countInBarNumber, beatIndex + 1, _countInNumerator, beatIndex == 0, true, _countInTargetSongMs);

    private bool TryAdvancePlaybackBeat(ref int index, double maxSongTimeMs, bool isLoopEnabled, double loopEndMs, out MetronomeBeatEvent beatEvent)
    {
        if (index < _beats.Length)
        {
            PrecomputedBeat beat = _beats[index];
            if ((!isLoopEnabled || beat.SongTimeMs < loopEndMs - 1e-6) && beat.SongTimeMs <= maxSongTimeMs + 1e-6)
            {
                index++;
                beatEvent = new MetronomeBeatEvent(beat.BarNumber, beat.BeatInBar, beat.BeatsInBar, beat.IsDownbeat, false, beat.SongTimeMs);
                return true;
            }
        }

        beatEvent = default;
        return false;
    }

    private static long FindTempoAtTick(ReadOnlySpan<TempoChange> tempoChanges, long tick)
    {
        if (tempoChanges.Length == 0)
        {
            return DefaultMicrosecondsPerQuarterNote;
        }
        int lo = 0, hi = tempoChanges.Length - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (tempoChanges[mid].Tick <= tick)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return tempoChanges[idx].MicrosecondsPerQuarterNote;
    }
}
