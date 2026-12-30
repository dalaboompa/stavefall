using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.Core.Engine;

/// <summary>Configurable real-time grading windows and latency offset in milliseconds.</summary>
public sealed record GradingWindows(int PerfectMs = 50, int GoodMs = 100, int OkMs = 150, double LatencyOffsetMs = 0.0)
{
    /// <summary>Creates a normalized <see cref="GradingWindows"/> instance from <see cref="AppSettings"/>.</summary>
    public static GradingWindows FromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings n = settings.Normalize();
        return new GradingWindows(n.PerfectMs, n.GoodMs, n.OkMs, n.LatencyOffsetMs);
    }

    /// <summary>Returns a copy with all fields clamped to safe, ordered bounds matching <see cref="AppSettings.Normalize"/>.</summary>
    public GradingWindows Normalize()
    {
        int p = Math.Clamp(PerfectMs, 1, 500), g = Math.Clamp(GoodMs, p, 1000);
        return new GradingWindows(p, g, Math.Clamp(OkMs, g, 2000), double.IsFinite(LatencyOffsetMs) ? Math.Clamp(LatencyOffsetMs, -500.0, 500.0) : 0.0);
    }
}

/// <summary>Evaluates incoming MIDI note timing against expected song notes using tempo-invariant, latency-compensated windows.</summary>
public sealed class NoteGrader
{
    private const int DefaultEventCapacity = 256;
    /// <summary>Maximum onset spread in song milliseconds for two same-pitch notes to be absorbed as a Play-Along unison (20 ms).</summary>
    public const double PlayAlongUnisonToleranceMs = 20.0;

    private readonly record struct GradedEvent(int NoteIndex, int BarNumber, double EventTimeMs, bool IsHit, bool IsAbsorbedUnison, int ComboAfter, int MaxComboAfter, int MaxNoteIndexSoFar);

    private GradingWindows _windows;
    private NoteGrade[] _noteGrades = [];
    private bool[] _latePressAbsorbed = [];
    private int[] _barMistakeCounts = [];
    private GradedEvent[] _events = new GradedEvent[DefaultEventCapacity];
    private int _perfectCount, _goodCount, _okCount, _missCount, _wrongNoteCount, _combo, _maxCombo;
    private int _noteCount, _barCount, _eventCount, _skipBeforeIndex, _maxGradedIndex = -1, _maxLateAbsorbedIndex = -1, _latePressAbsorbedCount;
    private bool _hasBarMistakes, _eventsAreMonotonic = true;
    private double _lastEventTimeMs = double.NegativeInfinity, _startChordNoLatencyEndMs = double.NegativeInfinity;

    /// <summary>Initializes a new instance of <see cref="NoteGrader"/>.</summary>
    public NoteGrader(GradingWindows? windows = null) => _windows = (windows ?? new GradingWindows()).Normalize();

    /// <summary>Gets the active normalized grading windows and latency offset.</summary>
    public GradingWindows Windows => _windows;
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Perfect"/> in the current run.</summary>
    public int PerfectCount => _perfectCount;
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Good"/> in the current run.</summary>
    public int GoodCount => _goodCount;
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.OK"/> in the current run.</summary>
    public int OkCount => _okCount;
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Miss"/> in the current run.</summary>
    public int MissCount => _missCount;
    /// <summary>Gets the number of extra or wrong key presses recorded in the current run.</summary>
    public int WrongNoteCount => _wrongNoteCount;
    /// <summary>Gets the current consecutive hit streak.</summary>
    public int Combo => _combo;
    /// <summary>Gets the maximum consecutive hit streak achieved in the current run.</summary>
    public int MaxCombo => _maxCombo;
    /// <summary>Gets the total number of graded target notes (<c>Perfect + Good + OK + Miss</c>).</summary>
    public int TotalTargetNotes => _perfectCount + _goodCount + _okCount + _missCount;
    /// <summary>Gets the current accuracy percentage (0–100) using the zero-note-safe accuracy formula.</summary>
    public double AccuracyPercent => ComputeAccuracyPercent(_perfectCount, _goodCount, _okCount, _missCount, _wrongNoteCount);
    /// <summary>Gets a read-only span over the per-note grades for the active song.</summary>
    public ReadOnlySpan<NoteGrade> NoteGrades => _noteGrades.AsSpan(0, _noteCount);
    internal double StartChordNoLatencyEndMs => _startChordNoLatencyEndMs;
    internal bool IsNoteSkipped(int index) => index < _skipBeforeIndex && _noteGrades[index] == NoteGrade.Pending;
    internal void SetStartChordNoLatencyEndMs(double endMs) => _startChordNoLatencyEndMs = double.IsFinite(endMs) ? endMs : double.NegativeInfinity;
    internal void ClearStartChordNoLatency() => _startChordNoLatencyEndMs = double.NegativeInfinity;
    internal bool HasGradedNotesFrom(int startIndex) => _maxGradedIndex >= Math.Max(0, startIndex);
    internal void MarkPendingNotesSkippedBefore(int exclusiveEndIndex) => _skipBeforeIndex = Math.Max(_skipBeforeIndex, Math.Clamp(exclusiveEndIndex, 0, _noteCount));
    internal void ClearSkippedNotesFrom(int startIndex) => _skipBeforeIndex = Math.Min(_skipBeforeIndex, Math.Clamp(startIndex, 0, _noteCount));

    /// <summary>Updates the active grading windows and latency offset.</summary>
    public void UpdateWindows(GradingWindows windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        _windows = windows.Normalize();
    }

    /// <summary>Resets per-note grades, counters, combo, and bar mistake counts for a song or run.</summary>
    public void Reset(int noteCount, int barCount)
    {
        (_noteCount, _barCount) = (Math.Max(0, noteCount), Math.Max(0, barCount));
        if (_noteCount == 0)
        {
            (_noteGrades, _latePressAbsorbed) = ([], []);
        }
        else
        {
            int maxKeep = Math.Max(1024, _noteCount * 2);
            ResetBuffer(ref _noteGrades, _noteCount, maxKeep, _maxGradedIndex + 1);
            ResetBuffer(ref _latePressAbsorbed, _noteCount, maxKeep, _maxLateAbsorbedIndex + 1);
        }
        int reqBars = _barCount + 1, needEvents = Math.Max(DefaultEventCapacity, _noteCount + 128);
        ResetBuffer(ref _barMistakeCounts, reqBars, Math.Max(256, reqBars * 2), _hasBarMistakes ? reqBars : 0);
        ResetBuffer(ref _events, needEvents, Math.Max(512, needEvents * 2), 0);
        _eventCount = _skipBeforeIndex = _latePressAbsorbedCount = _perfectCount = _goodCount = _okCount = _missCount = _wrongNoteCount = _combo = _maxCombo = 0;
        (_maxGradedIndex, _maxLateAbsorbedIndex, _hasBarMistakes, _eventsAreMonotonic) = (-1, -1, false, true);
        _lastEventTimeMs = _startChordNoLatencyEndMs = double.NegativeInfinity;
    }

    /// <summary>Computes the latency-compensated timing error in real milliseconds.</summary>
    public static double ComputeDeltaRealMs(double inputRealMs, double targetRealMs, double latencyOffsetMs) => (inputRealMs - latencyOffsetMs) - targetRealMs;

    /// <summary>Evaluates a signed timing delta in real milliseconds against <see cref="Windows"/>.</summary>
    public NoteGrade EvaluateDelta(double deltaRealMs)
        => !double.IsFinite(deltaRealMs) ? NoteGrade.Miss
            : Math.Abs(deltaRealMs) is double abs && abs <= _windows.PerfectMs ? NoteGrade.Perfect
            : abs <= _windows.GoodMs ? NoteGrade.Good : abs <= _windows.OkMs ? NoteGrade.OK : NoteGrade.Miss;

    /// <summary>Computes accuracy percentage (0–100) using weighted target grades over <c>TotalExpectedNotes + WrongNoteCount</c>.</summary>
    public static double ComputeAccuracyPercent(int perfectCount, int goodCount, int okCount, int missCount, int wrongNoteCount)
    {
        int p = Math.Max(0, perfectCount), g = Math.Max(0, goodCount), o = Math.Max(0, okCount), total = p + g + o + Math.Max(0, missCount);
        double denom = total + Math.Max(0, wrongNoteCount);
        return total == 0 || denom <= 0.0 ? 0.0 : Math.Clamp((p + g * 0.75 + o * 0.5) * 100.0 / denom, 0.0, 100.0);
    }

    /// <summary>Matches an incoming MIDI Note On against the earliest unhit active-hand note within <see cref="GradingWindows.OkMs"/> or records a wrong note.</summary>
    public bool ProcessNoteOn(
        SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand, int noteNumber,
        double inputRealMs, double anchorSongMs, double tempoScale, bool isLoopEnabled, long loopStartTick, long loopEndTick,
        int currentBarNumber, ref int searchStartIndex, out int matchedNoteIndex, out NoteGrade grade)
        => ProcessNoteOnAtTime(song, noteHands, practiceHand, noteNumber, inputRealMs, anchorSongMs, tempoScale,
            isLoopEnabled, loopStartTick, loopEndTick, currentBarNumber, 0.0, ref searchStartIndex, out matchedNoteIndex, out grade, out _, null);

    internal bool ProcessNoteOnAtTime(
        SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand, int noteNumber,
        double inputRealMs, double anchorSongMs, double tempoScale, bool isLoopEnabled, long loopStartTick, long loopEndTick,
        int currentBarNumber, double songTimeMs, ref int searchStartIndex, out int matchedNoteIndex, out NoteGrade grade,
        out bool recordedWrongNote, PracticeRenderSnapshot? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        int count = Math.Min(_noteCount, notes.Length), bestIndex = -1;
        double bestDelta = 0.0;
        bool hasStartNoLat = _startChordNoLatencyEndMs > double.NegativeInfinity;
        double minEffLat = hasStartNoLat ? Math.Min(0.0, _windows.LatencyOffsetMs) : _windows.LatencyOffsetMs;
        double maxEffLat = hasStartNoLat ? Math.Max(0.0, _windows.LatencyOffsetMs) : _windows.LatencyOffsetMs;

        for (int i = Math.Max(0, searchStartIndex); i < count; i++)
        {
            SongNote note = notes[i];
            if (isLoopEnabled && note.StartTick >= loopEndTick)
            {
                break;
            }
            if (i < _skipBeforeIndex || _noteGrades[i] != NoteGrade.Pending || !HandSplitter.IsHandActive(noteHands[i], practiceHand) || (isLoopEnabled && note.StartTick < loopStartTick))
            {
                continue;
            }
            double targetRealMs = (note.StartTimeMs - anchorSongMs) / tempoScale, effLat = GetEffectiveLatencyOffsetMs(note.StartTimeMs);
            double delta = ComputeDeltaRealMs(inputRealMs, targetRealMs, effLat);
            if (delta < -_windows.OkMs)
            {
                if (ComputeDeltaRealMs(inputRealMs, targetRealMs, note.StartTimeMs <= _startChordNoLatencyEndMs ? minEffLat : effLat) < -_windows.OkMs)
                {
                    break;
                }
                continue;
            }
            if (note.NoteNumber == noteNumber && Math.Abs(delta) <= _windows.OkMs)
            {
                (bestDelta, bestIndex) = (delta, i);
                break;
            }
        }

        if (bestIndex >= 0)
        {
            grade = EvaluateDelta(bestDelta);
            _noteGrades[bestIndex] = grade;
            AdjustGradeCount(grade, 1);
            bool isHit = grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK;
            _combo = isHit ? _combo + 1 : 0;
            _maxCombo = Math.Max(_maxCombo, _combo);
            double primaryStartMs = notes[bestIndex].StartTimeMs;
            AppendEvent(bestIndex, 0, primaryStartMs, isHit, false);
            snapshot?.SetNoteGrade(bestIndex, grade);

            for (int i = bestIndex + 1; i < count; i++)
            {
                SongNote c = notes[i];
                if ((isLoopEnabled && c.StartTick >= loopEndTick) || c.StartTimeMs - primaryStartMs > PlayAlongUnisonToleranceMs)
                {
                    break;
                }
                if (i >= _skipBeforeIndex && _noteGrades[i] == NoteGrade.Pending && c.NoteNumber == noteNumber && HandSplitter.IsHandActive(noteHands[i], practiceHand) && (!isLoopEnabled || c.StartTick >= loopStartTick))
                {
                    _noteGrades[i] = grade;
                    AdjustGradeCount(grade, 1);
                    AppendEvent(i, 0, c.StartTimeMs, true, true);
                    snapshot?.SetNoteGrade(i, grade);
                }
            }
            while (searchStartIndex < count && _noteGrades[searchStartIndex] != NoteGrade.Pending)
            {
                searchStartIndex++;
            }
            (matchedNoteIndex, recordedWrongNote) = (bestIndex, false);
            return true;
        }

        double maxLateMs = _windows.OkMs * 2.0;
        if (count > 0)
        {
            int lateStart = Math.Min(count - 1, Math.Max(0, searchStartIndex));
            while (lateStart + 1 < count && (!isLoopEnabled || notes[lateStart + 1].StartTick < loopEndTick)
                && ComputeDeltaRealMs(inputRealMs, (notes[lateStart + 1].StartTimeMs - anchorSongMs) / tempoScale, minEffLat) > _windows.OkMs)
            {
                lateStart++;
            }
            for (int i = lateStart; i >= 0; i--)
            {
                SongNote c = notes[i];
                if (isLoopEnabled && c.StartTick >= loopEndTick)
                {
                    continue;
                }
                if (isLoopEnabled && c.StartTick < loopStartTick)
                {
                    break;
                }
                double targetRealMs = (c.StartTimeMs - anchorSongMs) / tempoScale, delta = ComputeDeltaRealMs(inputRealMs, targetRealMs, GetEffectiveLatencyOffsetMs(c.StartTimeMs));
                if (delta > maxLateMs)
                {
                    if (ComputeDeltaRealMs(inputRealMs, targetRealMs, maxEffLat) > maxLateMs)
                    {
                        break;
                    }
                    continue;
                }
                if (delta > _windows.OkMs && c.NoteNumber == noteNumber && !IsNoteSkipped(i) && !_latePressAbsorbed[i]
                    && (_noteGrades[i] is NoteGrade.Miss or NoteGrade.Pending) && HandSplitter.IsHandActive(noteHands[i], practiceHand))
                {
                    _latePressAbsorbed[i] = true;
                    _latePressAbsorbedCount++;
                    _maxLateAbsorbedIndex = Math.Max(_maxLateAbsorbedIndex, i);
                    (matchedNoteIndex, grade, recordedWrongNote) = (-1, NoteGrade.Miss, false);
                    return false;
                }
            }
        }

        RecordWrongNoteAt(currentBarNumber, songTimeMs);
        (matchedNoteIndex, grade, recordedWrongNote) = (-1, NoteGrade.Miss, true);
        return false;
    }

    /// <summary>Expires the earliest unhit active-hand note whose latency-compensated OK window has elapsed.</summary>
    public bool TryExpireNextMissedNote(
        SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand,
        double nowRealMs, double anchorSongMs, double tempoScale, bool isLoopEnabled, long loopStartTick, long loopEndTick,
        ref int searchStartIndex, out int expiredNoteIndex, out int expiredNoteNumber)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        int count = Math.Min(_noteCount, notes.Length);
        while (searchStartIndex < count)
        {
            SongNote note = notes[searchStartIndex];
            if (isLoopEnabled && note.StartTick >= loopEndTick)
            {
                break;
            }
            if (_noteGrades[searchStartIndex] != NoteGrade.Pending || (isLoopEnabled && note.StartTick < loopStartTick))
            {
                searchStartIndex++;
                continue;
            }
            if (ComputeDeltaRealMs(nowRealMs, (note.StartTimeMs - anchorSongMs) / tempoScale, GetEffectiveLatencyOffsetMs(note.StartTimeMs)) <= _windows.OkMs)
            {
                break;
            }
            if (searchStartIndex < _skipBeforeIndex || !HandSplitter.IsHandActive(noteHands[searchStartIndex], practiceHand))
            {
                searchStartIndex++;
                continue;
            }
            int idx = searchStartIndex++, barNum = FindBarNumberForTick(song.BarsSpan, note.StartTick);
            RecordMiss(idx, barNum, note.StartTimeMs, null);
            (expiredNoteIndex, expiredNoteNumber) = (idx, note.NoteNumber);
            return true;
        }
        expiredNoteIndex = expiredNoteNumber = -1;
        return false;
    }

    internal void RecordWaitModeHit(int noteIndex, double noteStartTimeMs, bool isAbsorbedUnison = false)
    {
        if ((uint)noteIndex >= (uint)_noteCount)
        {
            return;
        }
        _noteGrades[noteIndex] = NoteGrade.Perfect;
        _perfectCount++;
        if (!isAbsorbedUnison)
        {
            _maxCombo = Math.Max(_maxCombo, ++_combo);
        }
        AppendEvent(noteIndex, 0, noteStartTimeMs, true, isAbsorbedUnison);
    }

    internal void ExpireSinglePendingAsMiss(int noteIndex, int barNumber, double startTimeMs, PracticeRenderSnapshot? snapshot)
    {
        if ((uint)noteIndex < (uint)_noteCount && _noteGrades[noteIndex] == NoteGrade.Pending)
        {
            RecordMiss(noteIndex, barNumber, startTimeMs, snapshot);
        }
    }

    internal int CopyBarMistakesTo(int[] destination)
    {
        int len = Math.Min(destination.Length, _barMistakeCounts.Length);
        if (_hasBarMistakes && len > 0)
        {
            Array.Copy(_barMistakeCounts, destination, len);
            return len;
        }
        if (len > 0)
        {
            Array.Clear(destination, 0, len);
        }
        return 0;
    }

    internal void RevertWaitModeHit(int noteIndex)
    {
        if ((uint)noteIndex >= (uint)_noteCount || _noteGrades[noteIndex] != NoteGrade.Perfect)
        {
            return;
        }
        _noteGrades[noteIndex] = NoteGrade.Pending;
        _perfectCount = Math.Max(0, _perfectCount - 1);
        for (int i = _eventCount - 1; i >= 0; i--)
        {
            if (_events[i].NoteIndex != noteIndex)
            {
                continue;
            }
            int combo = i > 0 ? _events[i - 1].ComboAfter : 0, maxCombo = i > 0 ? _events[i - 1].MaxComboAfter : 0, maxIdx = i > 0 ? _events[i - 1].MaxNoteIndexSoFar : -1;
            for (int j = i + 1; j < _eventCount; j++)
            {
                GradedEvent ev = _events[j];
                AdvanceComboState(ev, ref combo, ref maxCombo, ref maxIdx);
                _events[j - 1] = ev with
                {
                    ComboAfter = combo,
                    MaxComboAfter = maxCombo,
                    MaxNoteIndexSoFar = maxIdx
                };
            }
            _eventCount--;
            (_combo, _maxCombo, _maxGradedIndex) = (combo, maxCombo, maxIdx);
            if (_eventCount == 0)
            {
                (_eventsAreMonotonic, _lastEventTimeMs) = (true, double.NegativeInfinity);
            }
            else if (i == _eventCount)
            {
                _lastEventTimeMs = _events[_eventCount - 1].EventTimeMs;
            }
            break;
        }
    }

    /// <summary>Records a wrong or extra key press in <paramref name="barNumber"/> and resets the active combo.</summary>
    public void RecordWrongNote(int barNumber) => RecordWrongNoteAt(barNumber, 0.0);

    internal void RecordWrongNoteAt(int barNumber, double songTimeMs)
    {
        _wrongNoteCount++;
        _combo = 0;
        AdjustBarMistake(barNumber, 1);
        AppendEvent(-1, barNumber, songTimeMs, false, false);
    }

    internal void RewindFrom(int firstIndexAtOrAfter, double seekMs, SongModel song, PracticeRenderSnapshot? snapshot = null)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        int count = Math.Min(_noteCount, notes.Length), start = Math.Clamp(firstIndexAtOrAfter, 0, count);

        int barCursor = bars.Length > 0 && start < count ? FindBarIndexForTick(bars, notes[start].StartTick) : 0;
        for (int i = start, end = Math.Min(_maxGradedIndex, _noteCount - 1); i <= end; i++)
        {
            NoteGrade g = _noteGrades[i];
            if (g == NoteGrade.Pending)
            {
                continue;
            }
            if (i < count)
            {
                AdjustGradeCount(g, -1);
                if (g == NoteGrade.Miss)
                {
                    if (bars.Length > 0)
                    {
                        long tick = notes[i].StartTick;
                        while (barCursor + 1 < bars.Length && bars[barCursor + 1].StartTick <= tick)
                        {
                            barCursor++;
                        }
                        AdjustBarMistake(bars[barCursor].BarNumber, -1);
                    }
                    else
                    {
                        AdjustBarMistake(1, -1);
                    }
                }
            }
            _noteGrades[i] = NoteGrade.Pending;
            snapshot?.SetNoteGrade(i, NoteGrade.Pending);
        }

        int lateEnd = Math.Min(_maxLateAbsorbedIndex, _noteCount - 1);
        if (start <= lateEnd)
        {
            for (int i = start; i <= lateEnd; i++)
            {
                if (_latePressAbsorbed[i])
                {
                    _latePressAbsorbed[i] = false;
                    _latePressAbsorbedCount--;
                }
            }
            if (_latePressAbsorbedCount <= 0)
            {
                (_latePressAbsorbedCount, _maxLateAbsorbedIndex) = (0, -1);
            }
            else
            {
                int m = start - 1;
                while (m >= 0 && !_latePressAbsorbed[m])
                {
                    m--;
                }
                _maxLateAbsorbedIndex = m;
            }
        }

        _skipBeforeIndex = Math.Min(_skipBeforeIndex, start);
        _startChordNoLatencyEndMs = double.NegativeInfinity;
        double wrongThresh = seekMs - 1e-6;

        if (_eventsAreMonotonic)
        {
            while (_eventCount > 0 && ShouldRemoveOnRewind(_events[_eventCount - 1], start, wrongThresh))
            {
                DropWrongEvent(_events[--_eventCount]);
            }
            if (_eventCount == 0)
            {
                (_combo, _maxCombo, _maxGradedIndex, _lastEventTimeMs) = (0, 0, -1, double.NegativeInfinity);
                return;
            }
            GradedEvent last = _events[_eventCount - 1];
            if (last.EventTimeMs < wrongThresh && (start >= count || last.EventTimeMs < notes[start].StartTimeMs - 1e-6))
            {
                (_combo, _maxCombo, _maxGradedIndex, _lastEventTimeMs) = (last.ComboAfter, last.MaxComboAfter, last.MaxNoteIndexSoFar, last.EventTimeMs);
                return;
            }
        }

        int kept = 0, combo = 0, maxCombo = 0, maxIdx = -1;
        bool mono = true;
        double prevMs = double.NegativeInfinity;
        for (int i = 0; i < _eventCount; i++)
        {
            GradedEvent ev = _events[i];
            if (ShouldRemoveOnRewind(ev, start, wrongThresh))
            {
                DropWrongEvent(ev);
                continue;
            }
            AdvanceComboState(ev, ref combo, ref maxCombo, ref maxIdx);
            mono &= ev.EventTimeMs >= prevMs - 1e-6;
            prevMs = ev.EventTimeMs;
            _events[kept++] = ev with
            {
                ComboAfter = combo,
                MaxComboAfter = maxCombo,
                MaxNoteIndexSoFar = maxIdx
            };
        }
        (_eventCount, _combo, _maxCombo, _maxGradedIndex, _eventsAreMonotonic, _lastEventTimeMs) = (kept, combo, maxCombo, maxIdx, mono, prevMs);
    }

    internal void ExpireRemainingPendingAsMiss(SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand, bool isLoopEnabled, long loopStartTick, long loopEndTick, PracticeRenderSnapshot? snapshot = null)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        int start = Math.Max(0, _skipBeforeIndex), count = Math.Min(_noteCount, notes.Length);
        int barCursor = bars.Length > 0 && start < count ? FindBarIndexForTick(bars, notes[start].StartTick) : 0;
        for (int i = start; i < count; i++)
        {
            SongNote note = notes[i];
            if ((!isLoopEnabled || (note.StartTick >= loopStartTick && note.StartTick < loopEndTick)) && _noteGrades[i] == NoteGrade.Pending && HandSplitter.IsHandActive(noteHands[i], practiceHand))
            {
                int barNum = 1;
                if (bars.Length > 0)
                {
                    while (barCursor + 1 < bars.Length && bars[barCursor + 1].StartTick <= note.StartTick)
                    {
                        barCursor++;
                    }
                    barNum = bars[barCursor].BarNumber;
                }
                RecordMiss(i, barNum, note.StartTimeMs, snapshot);
            }
        }
    }

    /// <summary>Builds an immutable <see cref="PracticeRunResult"/> snapshot of the current grading counters.</summary>
    public PracticeRunResult BuildResult(SongModel song, PracticeMode mode, PracticeHand hand, SectionLoop loop, int tempoPercent, DateTime completedUtc)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(loop);
        var mistakes = new Dictionary<int, int>();
        if (_hasBarMistakes)
        {
            for (int bar = 1; bar <= _barCount && bar < _barMistakeCounts.Length; bar++)
            {
                if (_barMistakeCounts[bar] > 0)
                {
                    mistakes[bar] = _barMistakeCounts[bar];
                }
            }
        }
        return new PracticeRunResult(
            Guid.NewGuid().ToString("N"), song.Id, song.Title,
            completedUtc.Kind == DateTimeKind.Utc ? completedUtc : completedUtc.ToUniversalTime(),
            mode, hand, loop.IsEnabled, loop.IsEnabled ? loop.StartBar : null, loop.IsEnabled ? loop.EndBar : null,
            tempoPercent, mode == PracticeMode.Listen ? 0.0 : AccuracyPercent, mode == PracticeMode.Listen ? 0 : TotalTargetNotes,
            _perfectCount, _goodCount, _okCount, _missCount, _wrongNoteCount, _maxCombo, mistakes);
    }

    private double GetEffectiveLatencyOffsetMs(double noteStartTimeMs) => noteStartTimeMs <= _startChordNoLatencyEndMs ? 0.0 : _windows.LatencyOffsetMs;

    private void RecordMiss(int index, int barNum, double startTimeMs, PracticeRenderSnapshot? snapshot)
    {
        _noteGrades[index] = NoteGrade.Miss;
        _missCount++;
        _combo = 0;
        AdjustBarMistake(barNum, 1);
        AppendEvent(index, barNum, startTimeMs, false, false);
        snapshot?.SetNoteGrade(index, NoteGrade.Miss);
    }

    private void DropWrongEvent(in GradedEvent ev)
    {
        if (ev.NoteIndex < 0)
        {
            _wrongNoteCount = Math.Max(0, _wrongNoteCount - 1);
            AdjustBarMistake(ev.BarNumber, -1);
        }
    }

    private void AppendEvent(int noteIndex, int barNumber, double eventTimeMs, bool isHit, bool isAbsorbedUnison)
    {
        if (_eventCount == _events.Length)
        {
            Array.Resize(ref _events, Math.Max(DefaultEventCapacity, checked(_events.Length * 2)));
        }
        _eventsAreMonotonic &= eventTimeMs >= _lastEventTimeMs - 1e-6;
        _lastEventTimeMs = eventTimeMs;
        _maxGradedIndex = Math.Max(_maxGradedIndex, noteIndex);
        _events[_eventCount++] = new GradedEvent(noteIndex, barNumber, eventTimeMs, isHit, isAbsorbedUnison, _combo, _maxCombo, _maxGradedIndex);
    }

    private static bool ShouldRemoveOnRewind(in GradedEvent ev, int startIndex, double wrongThresh)
        => ev.NoteIndex >= 0 ? ev.NoteIndex >= startIndex : ev.EventTimeMs >= wrongThresh;

    private static void AdvanceComboState(in GradedEvent ev, ref int combo, ref int maxCombo, ref int maxNoteIdx)
    {
        if (!ev.IsAbsorbedUnison)
        {
            combo = ev.IsHit ? combo + 1 : 0;
            maxCombo = Math.Max(maxCombo, combo);
        }
        maxNoteIdx = Math.Max(maxNoteIdx, ev.NoteIndex);
    }

    private void AdjustGradeCount(NoteGrade grade, int delta)
    {
        switch (grade)
        {
            case NoteGrade.Perfect:
                _perfectCount = Math.Max(0, _perfectCount + delta);
                break;
            case NoteGrade.Good:
                _goodCount = Math.Max(0, _goodCount + delta);
                break;
            case NoteGrade.OK:
                _okCount = Math.Max(0, _okCount + delta);
                break;
            case NoteGrade.Miss:
                _missCount = Math.Max(0, _missCount + delta);
                break;
        }
    }

    private void AdjustBarMistake(int barNumber, int delta)
    {
        if ((uint)(barNumber - 1) < (uint)(_barMistakeCounts.Length - 1))
        {
            _barMistakeCounts[barNumber] = Math.Max(0, _barMistakeCounts[barNumber] + delta);
            if (delta > 0)
            {
                _hasBarMistakes = true;
            }
        }
    }

    private static void ResetBuffer<T>(ref T[] buf, int needed, int maxKeep, int clearCount)
    {
        if (buf.Length < needed || buf.Length > maxKeep)
        {
            buf = new T[needed];
        }
        else if (clearCount > 0)
        {
            Array.Clear(buf, 0, Math.Min(clearCount, buf.Length));
        }
    }

    internal static int FindBarNumberForTick(ReadOnlySpan<BarMarker> bars, long tick) => bars.Length == 0 ? 1 : bars[FindBarIndexForTick(bars, tick)].BarNumber;

    private static int FindBarIndexForTick(ReadOnlySpan<BarMarker> bars, long tick)
    {
        int lo = 0, hi = bars.Length - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (bars[mid].StartTick <= tick)
            {
                (idx, lo) = (mid, mid + 1);
            }
            else
            {
                hi = mid - 1;
            }
        }
        return idx;
    }
}
