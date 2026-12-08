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
        int perfect = Math.Clamp(PerfectMs, 1, 500);
        int good = Math.Clamp(GoodMs, perfect, 1000);
        int ok = Math.Clamp(OkMs, good, 2000);
        return new GradingWindows(perfect, good, ok, double.IsFinite(LatencyOffsetMs) ? Math.Clamp(LatencyOffsetMs, -500.0, 500.0) : 0.0);
    }
}

/// <summary>Evaluates incoming MIDI note timing against expected song notes using tempo-invariant, latency-compensated windows.</summary>
public sealed class NoteGrader
{
    private const int DefaultWrongNoteHistoryCapacity = 128, MaxWrongNoteHistoryCapacity = 65_536;
    /// <summary>Maximum onset spread in song milliseconds for two same-pitch notes to be absorbed as a Play-Along unison (20 ms).</summary>
    public const double PlayAlongUnisonToleranceMs = 20.0;
    private readonly record struct WrongNoteEntry(double SongTimeMs, int BarNumber, long Sequence);
    private readonly record struct ComboReplayEvent(long Sequence, bool IsHit);

    private NoteGrade[] _noteGrades = [];
    private long[] _noteGradeSequence = [];
    private bool[] _skipExpiration = [];
    private bool[] _latePressAbsorbed = [];
    private int[] _barMistakeCounts = [];
    private WrongNoteEntry[] _wrongNoteHistory = new WrongNoteEntry[DefaultWrongNoteHistoryCapacity];
    private ComboReplayEvent[] _comboReplayBuffer = new ComboReplayEvent[256];
    private int _noteCount, _barCount, _wrongNoteHistoryCount;
    private long _nextEventSequence;
    private double _startChordNoLatencyEndMs = double.NegativeInfinity;

    /// <summary>Initializes a new instance of <see cref="NoteGrader"/>.</summary>
    public NoteGrader(GradingWindows? windows = null) => Windows = (windows ?? new GradingWindows()).Normalize();

    /// <summary>Gets the active normalized grading windows and latency offset.</summary>
    public GradingWindows Windows
    {
        get; private set;
    }
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Perfect"/> in the current run.</summary>
    public int PerfectCount
    {
        get; private set;
    }
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Good"/> in the current run.</summary>
    public int GoodCount
    {
        get; private set;
    }
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.OK"/> in the current run.</summary>
    public int OkCount
    {
        get; private set;
    }
    /// <summary>Gets the number of notes graded <see cref="NoteGrade.Miss"/> in the current run.</summary>
    public int MissCount
    {
        get; private set;
    }
    /// <summary>Gets the number of extra or wrong key presses recorded in the current run.</summary>
    public int WrongNoteCount
    {
        get; private set;
    }
    /// <summary>Gets the current consecutive hit streak.</summary>
    public int Combo
    {
        get; private set;
    }
    /// <summary>Gets the maximum consecutive hit streak achieved in the current run.</summary>
    public int MaxCombo
    {
        get; private set;
    }
    /// <summary>Gets the total number of graded target notes (<c>Perfect + Good + OK + Miss</c>).</summary>
    public int TotalTargetNotes => PerfectCount + GoodCount + OkCount + MissCount;
    /// <summary>Gets the current accuracy percentage (0–100) using the zero-note-safe accuracy formula.</summary>
    public double AccuracyPercent => ComputeAccuracyPercent(PerfectCount, GoodCount, OkCount, MissCount, WrongNoteCount);
    /// <summary>Gets a read-only span over the per-note grades for the active song.</summary>
    public ReadOnlySpan<NoteGrade> NoteGrades => _noteGrades.AsSpan(0, _noteCount);
    internal ReadOnlySpan<bool> SkippedNotes => _skipExpiration.AsSpan(0, _noteCount);
    internal double StartChordNoLatencyEndMs => _startChordNoLatencyEndMs;

    /// <summary>Updates the active grading windows and latency offset.</summary>
    public void UpdateWindows(GradingWindows windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        Windows = windows.Normalize();
    }

    /// <summary>Resets per-note grades, counters, combo, and bar mistake counts for a song or run.</summary>
    public void Reset(int noteCount, int barCount)
    {
        _noteCount = Math.Max(0, noteCount);
        _barCount = Math.Max(0, barCount);
        if (_noteCount == 0)
        {
            _noteGrades = [];
            _noteGradeSequence = [];
            _skipExpiration = [];
            _latePressAbsorbed = [];
        }
        else
        {
            int maxKeepNotes = Math.Max(1024, _noteCount * 2);
            EnsureCapacity(ref _noteGrades, _noteCount, maxKeepNotes);
            EnsureCapacity(ref _noteGradeSequence, _noteCount, maxKeepNotes);
            EnsureCapacity(ref _skipExpiration, _noteCount, maxKeepNotes);
            EnsureCapacity(ref _latePressAbsorbed, _noteCount, maxKeepNotes);
            Array.Fill(_noteGrades, NoteGrade.Pending, 0, _noteCount);
            Array.Clear(_noteGradeSequence, 0, _noteCount);
            Array.Clear(_skipExpiration, 0, _noteCount);
            Array.Clear(_latePressAbsorbed, 0, _noteCount);
        }

        int requiredBars = _barCount + 1;
        EnsureCapacity(ref _barMistakeCounts, requiredBars, Math.Max(256, requiredBars * 2));
        Array.Clear(_barMistakeCounts, 0, requiredBars);
        if (_wrongNoteHistory.Length > 256)
        {
            _wrongNoteHistory = new WrongNoteEntry[DefaultWrongNoteHistoryCapacity];
        }
        int neededReplay = _noteCount + _wrongNoteHistory.Length;
        EnsureCapacity(ref _comboReplayBuffer, Math.Max(256, neededReplay), Math.Max(512, neededReplay * 2));
        _wrongNoteHistoryCount = 0;
        _nextEventSequence = 0;
        _startChordNoLatencyEndMs = double.NegativeInfinity;
        PerfectCount = GoodCount = OkCount = MissCount = WrongNoteCount = Combo = MaxCombo = 0;
    }

    internal void SetStartChordNoLatencyEndMs(double endMs)
        => _startChordNoLatencyEndMs = double.IsFinite(endMs) ? endMs : double.NegativeInfinity;

    internal void ClearStartChordNoLatency()
        => _startChordNoLatencyEndMs = double.NegativeInfinity;

    private double GetEffectiveLatencyOffsetMs(double noteStartTimeMs)
        => noteStartTimeMs <= _startChordNoLatencyEndMs ? 0.0 : Windows.LatencyOffsetMs;

    private static void EnsureCapacity<T>(ref T[] buf, int needed, int maxKeep)
    {
        if (buf.Length < needed || buf.Length > maxKeep)
        {
            buf = new T[needed];
        }
    }

    /// <summary>Computes the latency-compensated timing error in real milliseconds.</summary>
    public static double ComputeDeltaRealMs(double inputRealMs, double targetRealMs, double latencyOffsetMs) => (inputRealMs - latencyOffsetMs) - targetRealMs;

    /// <summary>Evaluates a signed timing delta in real milliseconds against <see cref="Windows"/>.</summary>
    public NoteGrade EvaluateDelta(double deltaRealMs)
    {
        if (!double.IsFinite(deltaRealMs))
        {
            return NoteGrade.Miss;
        }
        double abs = Math.Abs(deltaRealMs);
        return abs <= Windows.PerfectMs ? NoteGrade.Perfect : abs <= Windows.GoodMs ? NoteGrade.Good : abs <= Windows.OkMs ? NoteGrade.OK : NoteGrade.Miss;
    }

    /// <summary>Computes accuracy percentage (0–100) using weighted target grades over <c>TotalExpectedNotes + WrongNoteCount</c>.</summary>
    public static double ComputeAccuracyPercent(int perfectCount, int goodCount, int okCount, int missCount, int wrongNoteCount)
    {
        int p = Math.Max(0, perfectCount), g = Math.Max(0, goodCount), o = Math.Max(0, okCount), m = Math.Max(0, missCount);
        int totalExpected = p + g + o + m;
        double denom = totalExpected + Math.Max(0, wrongNoteCount);
        return totalExpected == 0 || denom <= 0.0 ? 0.0 : Math.Clamp((p + g * 0.75 + o * 0.5) * 100.0 / denom, 0.0, 100.0);
    }

    /// <summary>Matches an incoming MIDI Note On against the earliest unhit active-hand note within <see cref="GradingWindows.OkMs"/> or records a wrong note.</summary>
    public bool ProcessNoteOn(
        SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand, int noteNumber,
        double inputRealMs, double anchorSongMs, double tempoScale, bool isLoopEnabled, long loopStartTick, long loopEndTick,
        int currentBarNumber, ref int searchStartIndex, out int matchedNoteIndex, out NoteGrade grade)
        => ProcessNoteOnAtTime(song, noteHands, practiceHand, noteNumber, inputRealMs, anchorSongMs, tempoScale,
            isLoopEnabled, loopStartTick, loopEndTick, currentBarNumber, 0.0, ref searchStartIndex, out matchedNoteIndex, out grade, out _, snapshot: null);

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

        for (int i = Math.Max(0, searchStartIndex); i < count; i++)
        {
            SongNote note = notes[i];
            if (isLoopEnabled && note.StartTick >= loopEndTick)
            {
                break;
            }
            if (_skipExpiration[i] || _noteGrades[i] != NoteGrade.Pending || !HandSplitter.IsHandActive(noteHands[i], practiceHand)
                || (isLoopEnabled && note.StartTick < loopStartTick))
            {
                continue;
            }

            double deltaRealMs = ComputeDeltaRealMs(inputRealMs, (note.StartTimeMs - anchorSongMs) / tempoScale, GetEffectiveLatencyOffsetMs(note.StartTimeMs));
            if (deltaRealMs < -Windows.OkMs)
            {
                break;
            }
            if (note.NoteNumber == noteNumber && Math.Abs(deltaRealMs) <= Windows.OkMs)
            {
                bestDelta = deltaRealMs;
                bestIndex = i;
                break;
            }
        }

        if (bestIndex >= 0)
        {
            grade = EvaluateDelta(bestDelta);
            _noteGrades[bestIndex] = grade;
            long seq = ++_nextEventSequence;
            _noteGradeSequence[bestIndex] = seq;
            ApplyHitGrade(grade);
            snapshot?.SetNoteGrade(bestIndex, grade);

            double primaryStartMs = notes[bestIndex].StartTimeMs;
            for (int i = bestIndex + 1; i < count; i++)
            {
                SongNote candidate = notes[i];
                if (isLoopEnabled && candidate.StartTick >= loopEndTick)
                {
                    break;
                }
                if (candidate.StartTimeMs - primaryStartMs > PlayAlongUnisonToleranceMs)
                {
                    break;
                }
                if (_skipExpiration[i] || _noteGrades[i] != NoteGrade.Pending || !HandSplitter.IsHandActive(noteHands[i], practiceHand)
                    || (isLoopEnabled && candidate.StartTick < loopStartTick))
                {
                    continue;
                }
                if (candidate.NoteNumber == noteNumber)
                {
                    _noteGrades[i] = grade;
                    _noteGradeSequence[i] = seq;
                    ApplyAbsorbedUnisonGrade(grade);
                    snapshot?.SetNoteGrade(i, grade);
                }
            }

            while (searchStartIndex < count && _noteGrades[searchStartIndex] != NoteGrade.Pending)
            {
                searchStartIndex++;
            }
            matchedNoteIndex = bestIndex;
            recordedWrongNote = false;
            return true;
        }

        double maxLateAbsorbMs = Windows.OkMs * 2.0;
        int lateScanStart = Math.Min(count - 1, Math.Max(0, searchStartIndex));
        for (int i = lateScanStart; i >= 0; i--)
        {
            SongNote candidate = notes[i];
            if (isLoopEnabled && candidate.StartTick >= loopEndTick)
            {
                continue;
            }
            if (isLoopEnabled && candidate.StartTick < loopStartTick)
            {
                break;
            }

            double deltaRealMs = ComputeDeltaRealMs(inputRealMs, (candidate.StartTimeMs - anchorSongMs) / tempoScale, GetEffectiveLatencyOffsetMs(candidate.StartTimeMs));
            if (deltaRealMs > maxLateAbsorbMs)
            {
                break;
            }
            if (deltaRealMs > Windows.OkMs && candidate.NoteNumber == noteNumber && !_skipExpiration[i] && !_latePressAbsorbed[i]
                && (_noteGrades[i] == NoteGrade.Miss || _noteGrades[i] == NoteGrade.Pending)
                && HandSplitter.IsHandActive(noteHands[i], practiceHand))
            {
                _latePressAbsorbed[i] = true;
                matchedNoteIndex = -1;
                grade = NoteGrade.Miss;
                recordedWrongNote = false;
                return false;
            }
        }

        RecordWrongNoteAt(currentBarNumber, songTimeMs);
        matchedNoteIndex = -1;
        grade = NoteGrade.Miss;
        recordedWrongNote = true;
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
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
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
            if (ComputeDeltaRealMs(nowRealMs, (note.StartTimeMs - anchorSongMs) / tempoScale, GetEffectiveLatencyOffsetMs(note.StartTimeMs)) <= Windows.OkMs)
            {
                break;
            }
            if (_skipExpiration[searchStartIndex] || !HandSplitter.IsHandActive(noteHands[searchStartIndex], practiceHand))
            {
                searchStartIndex++;
                continue;
            }

            _noteGrades[searchStartIndex] = NoteGrade.Miss;
            _noteGradeSequence[searchStartIndex] = ++_nextEventSequence;
            MissCount++;
            Combo = 0;
            IncrementBarMistake(FindBarNumberForTick(bars, note.StartTick));
            expiredNoteIndex = searchStartIndex++;
            expiredNoteNumber = note.NoteNumber;
            return true;
        }

        expiredNoteIndex = -1;
        expiredNoteNumber = -1;
        return false;
    }

    internal void RecordWaitModeHit(int noteIndex)
    {
        if ((uint)noteIndex >= (uint)_noteCount)
        {
            return;
        }
        _noteGrades[noteIndex] = NoteGrade.Perfect;
        _noteGradeSequence[noteIndex] = ++_nextEventSequence;
        PerfectCount++;
        if (++Combo > MaxCombo)
        {
            MaxCombo = Combo;
        }
    }

    internal void RevertWaitModeHit(int noteIndex)
    {
        if ((uint)noteIndex >= (uint)_noteCount || _noteGrades[noteIndex] != NoteGrade.Perfect)
        {
            return;
        }
        _noteGrades[noteIndex] = NoteGrade.Pending;
        _noteGradeSequence[noteIndex] = 0;
        PerfectCount = Math.Max(0, PerfectCount - 1);
        RecomputeComboFromSequences(_noteCount, _wrongNoteHistoryCount);
    }

    /// <summary>Records a wrong or extra key press in <paramref name="barNumber"/> and resets the active combo.</summary>
    public void RecordWrongNote(int barNumber) => RecordWrongNoteAt(barNumber, 0.0);

    internal void RecordWrongNoteAt(int barNumber, double songTimeMs)
    {
        WrongNoteCount++;
        Combo = 0;
        IncrementBarMistake(barNumber);
        if (_wrongNoteHistoryCount < MaxWrongNoteHistoryCapacity)
        {
            if (_wrongNoteHistoryCount == _wrongNoteHistory.Length)
            {
                Array.Resize(ref _wrongNoteHistory, Math.Min(MaxWrongNoteHistoryCapacity, _wrongNoteHistory.Length * 2));
            }
            _wrongNoteHistory[_wrongNoteHistoryCount++] = new WrongNoteEntry(songTimeMs, barNumber, ++_nextEventSequence);
        }
    }

    internal bool HasGradedNotesFrom(int startIndex)
    {
        for (int i = Math.Max(0, startIndex); i < _noteCount; i++)
        {
            if (_noteGrades[i] != NoteGrade.Pending)
            {
                return true;
            }
        }
        return false;
    }

    internal void RewindFrom(int firstIndexAtOrAfter, double seekMs, SongModel song, PracticeRenderSnapshot? snapshot = null)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        int count = Math.Min(_noteCount, notes.Length), start = Math.Clamp(firstIndexAtOrAfter, 0, count);

        for (int i = start; i < _noteCount; i++)
        {
            if (i < count)
            {
                switch (_noteGrades[i])
                {
                    case NoteGrade.Perfect:
                        PerfectCount = Math.Max(0, PerfectCount - 1);
                        break;
                    case NoteGrade.Good:
                        GoodCount = Math.Max(0, GoodCount - 1);
                        break;
                    case NoteGrade.OK:
                        OkCount = Math.Max(0, OkCount - 1);
                        break;
                    case NoteGrade.Miss:
                        MissCount = Math.Max(0, MissCount - 1);
                        DecrementBarMistake(FindBarNumberForTick(bars, notes[i].StartTick));
                        break;
                }
            }

            _noteGrades[i] = NoteGrade.Pending;
            _noteGradeSequence[i] = 0;
            _skipExpiration[i] = false;
            _latePressAbsorbed[i] = false;
            snapshot?.SetNoteGrade(i, NoteGrade.Pending);
        }

        int keptWrongNotes = 0;
        for (int i = 0; i < _wrongNoteHistoryCount; i++)
        {
            WrongNoteEntry entry = _wrongNoteHistory[i];
            if (entry.SongTimeMs >= seekMs - 1e-6)
            {
                WrongNoteCount = Math.Max(0, WrongNoteCount - 1);
                DecrementBarMistake(entry.BarNumber);
            }
            else
            {
                _wrongNoteHistory[keptWrongNotes++] = entry;
            }
        }

        _wrongNoteHistoryCount = keptWrongNotes;
        _startChordNoLatencyEndMs = double.NegativeInfinity;
        RecomputeComboFromSequences(start, keptWrongNotes);
    }

    private void RecomputeComboFromSequences(int noteLimit, int wrongNoteLimit)
    {
        int neededReplay = noteLimit + wrongNoteLimit;
        if (_comboReplayBuffer.Length < neededReplay)
        {
            _comboReplayBuffer = new ComboReplayEvent[neededReplay];
        }

        int replayCount = 0;
        for (int i = 0; i < noteLimit; i++)
        {
            NoteGrade g = _noteGrades[i];
            long seq = _noteGradeSequence[i];
            if (g != NoteGrade.Pending && seq > 0)
            {
                _comboReplayBuffer[replayCount++] = new ComboReplayEvent(seq, g is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK);
            }
        }

        for (int i = 0; i < wrongNoteLimit; i++)
        {
            _comboReplayBuffer[replayCount++] = new ComboReplayEvent(_wrongNoteHistory[i].Sequence, false);
        }
        if (replayCount > 1)
        {
            SortComboReplayEvents(_comboReplayBuffer, replayCount);
        }

        int combo = 0, maxCombo = 0;
        for (int i = 0; i < replayCount; i++)
        {
            if (i > 0 && _comboReplayBuffer[i].Sequence == _comboReplayBuffer[i - 1].Sequence)
            {
                continue;
            }
            if (_comboReplayBuffer[i].IsHit)
            {
                if (++combo > maxCombo)
                {
                    maxCombo = combo;
                }
            }
            else
            {
                combo = 0;
            }
        }
        Combo = combo;
        MaxCombo = maxCombo;
    }

    private static void SortComboReplayEvents(ComboReplayEvent[] buffer, int count)
    {
        if (count <= 32)
        {
            for (int i = 1; i < count; i++)
            {
                ComboReplayEvent key = buffer[i];
                int j = i - 1;
                while (j >= 0 && buffer[j].Sequence > key.Sequence)
                {
                    buffer[j + 1] = buffer[j];
                    j--;
                }
                buffer[j + 1] = key;
            }

            return;
        }

        for (int i = (count >> 1) - 1; i >= 0; i--)
        {
            SiftDown(buffer, i, count);
        }
        for (int i = count - 1; i > 0; i--)
        {
            (buffer[0], buffer[i]) = (buffer[i], buffer[0]);
            SiftDown(buffer, 0, i);
        }
    }

    private static void SiftDown(ComboReplayEvent[] buffer, int root, int count)
    {
        ComboReplayEvent value = buffer[root];
        int half = count >> 1;
        while (root < half)
        {
            int child = (root << 1) + 1;
            if (child + 1 < count && buffer[child + 1].Sequence > buffer[child].Sequence)
            {
                child++;
            }
            if (value.Sequence >= buffer[child].Sequence)
            {
                break;
            }
            buffer[root] = buffer[child];
            root = child;
        }

        buffer[root] = value;
    }

    internal void MarkPendingNotesSkippedBefore(int exclusiveEndIndex)
    {
        int limit = Math.Clamp(exclusiveEndIndex, 0, _noteCount);
        for (int i = 0; i < limit; i++)
        {
            if (_noteGrades[i] == NoteGrade.Pending)
            {
                _skipExpiration[i] = true;
            }
        }
    }

    internal void ClearSkippedNotesFrom(int startIndex)
    {
        int start = Math.Clamp(startIndex, 0, _noteCount);
        if (start < _noteCount)
        {
            Array.Clear(_skipExpiration, start, _noteCount - start);
        }
    }

    internal void ExpireRemainingPendingAsMiss(
        SongModel song, ReadOnlySpan<HandAssignment> noteHands, PracticeHand practiceHand,
        bool isLoopEnabled, long loopStartTick, long loopEndTick, PracticeRenderSnapshot? snapshot = null)
    {
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        int count = Math.Min(_noteCount, notes.Length);
        for (int i = 0; i < count; i++)
        {
            SongNote note = notes[i];
            if (isLoopEnabled && (note.StartTick < loopStartTick || note.StartTick >= loopEndTick))
            {
                continue;
            }
            if (!_skipExpiration[i] && _noteGrades[i] == NoteGrade.Pending && HandSplitter.IsHandActive(noteHands[i], practiceHand))
            {
                _noteGrades[i] = NoteGrade.Miss;
                _noteGradeSequence[i] = ++_nextEventSequence;
                MissCount++;
                Combo = 0;
                IncrementBarMistake(FindBarNumberForTick(bars, note.StartTick));
                snapshot?.SetNoteGrade(i, NoteGrade.Miss);
            }
        }
    }

    /// <summary>Builds an immutable <see cref="PracticeRunResult"/> snapshot of the current grading counters.</summary>
    public PracticeRunResult BuildResult(SongModel song, PracticeMode mode, PracticeHand hand, SectionLoop loop, int tempoPercent, DateTime completedUtc)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(loop);
        var mistakes = new Dictionary<int, int>();
        for (int bar = 1; bar <= _barCount && bar < _barMistakeCounts.Length; bar++)
        {
            if (_barMistakeCounts[bar] > 0)
            {
                mistakes[bar] = _barMistakeCounts[bar];
            }
        }

        return new PracticeRunResult(
            Guid.NewGuid().ToString("N"), song.Id, song.Title,
            completedUtc.Kind == DateTimeKind.Utc ? completedUtc : completedUtc.ToUniversalTime(),
            mode, hand, loop.IsEnabled, loop.IsEnabled ? loop.StartBar : null, loop.IsEnabled ? loop.EndBar : null,
            tempoPercent, mode == PracticeMode.Listen ? 0.0 : AccuracyPercent, mode == PracticeMode.Listen ? 0 : TotalTargetNotes,
            PerfectCount, GoodCount, OkCount, MissCount, WrongNoteCount, MaxCombo, mistakes);
    }

    private void ApplyAbsorbedUnisonGrade(NoteGrade grade)
    {
        switch (grade)
        {
            case NoteGrade.Perfect:
                PerfectCount++;
                break;
            case NoteGrade.Good:
                GoodCount++;
                break;
            case NoteGrade.OK:
                OkCount++;
                break;
        }
    }

    private void ApplyHitGrade(NoteGrade grade)
    {
        switch (grade)
        {
            case NoteGrade.Perfect:
                PerfectCount++;
                break;
            case NoteGrade.Good:
                GoodCount++;
                break;
            case NoteGrade.OK:
                OkCount++;
                break;
            default:
                MissCount++;
                Combo = 0;
                return;
        }

        if (++Combo > MaxCombo)
        {
            MaxCombo = Combo;
        }
    }

    private void IncrementBarMistake(int barNumber)
    {
        if ((uint)(barNumber - 1) < (uint)(_barMistakeCounts.Length - 1))
        {
            _barMistakeCounts[barNumber]++;
        }
    }
    private void DecrementBarMistake(int barNumber)
    {
        if ((uint)(barNumber - 1) < (uint)(_barMistakeCounts.Length - 1) && _barMistakeCounts[barNumber] > 0)
        {
            _barMistakeCounts[barNumber]--;
        }
    }

    internal static int FindBarNumberForTick(ReadOnlySpan<BarMarker> bars, long tick)
    {
        if (bars.Length == 0)
        {
            return 1;
        }
        int lo = 0, hi = bars.Length - 1, idx = 0;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (bars[mid].StartTick <= tick)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return bars[idx].BarNumber;
    }
}
