using Stavefall.Core.Models;

namespace Stavefall.Core.Engine;

/// <summary>Represents a wrong or extra key press recorded at a specific song time and bar for staff visualization.</summary>
public readonly record struct WrongNoteMarker(int NoteNumber, double SongTimeMs, int BarNumber);

/// <summary>Pre-allocated, zero-per-frame-allocation read-only render snapshot populated by <see cref="PracticeEngine.Update"/>.</summary>
public sealed class PracticeRenderSnapshot
{
    /// <summary>Total number of 7-bit MIDI key pitches (0–127).</summary>
    public const int MidiKeyCount = 128;
    /// <summary>Maximum number of wrong-note markers retained in the pre-allocated ring buffer.</summary>
    public const int MaxWrongNoteMarkers = 128;

    private readonly bool[] _activeInputKeys = new bool[MidiKeyCount], _activePlaybackKeys = new bool[MidiKeyCount], _waitTargetKeys = new bool[MidiKeyCount], _waitSatisfiedKeys = new bool[MidiKeyCount];
    private readonly ushort[] _activeInputChannelMasks = new ushort[MidiKeyCount];
    private readonly long[] _lastInputNoteOnTicks = new long[MidiKeyCount];
    private readonly float[] _keyHitFlash = new float[MidiKeyCount];
    private readonly NoteGrade[] _keyLastGrade = new NoteGrade[MidiKeyCount];
    private readonly WrongNoteMarker[] _wrongNoteMarkers = new WrongNoteMarker[MaxWrongNoteMarkers];

    private NoteGrade[] _noteGrades = [];
    private HandAssignment[] _noteHands = [];
    private PracticeState _state = PracticeState.Stopped;
    private PracticeMode _mode = PracticeMode.PlayAlong;
    private PracticeHand _hand = PracticeHand.Both;
    private NoteGrade _lastFeedbackGrade;
    private PracticeRunResult? _lastRunResult;
    private double _currentSongMs, _songDurationMs, _countInProgress, _readyCountdownProgress, _waitStartKeyTimeMs, _loopStartMs, _loopEndMs, _speedTrainerThresholdPercent = SpeedTrainer.DefaultThresholdPercent, _waitChordTimeMs, _accuracyPercent;
    private double? _lastPassAccuracyPercent;
    private long _metronomePulseSequence;
    private float _metronomeFlashIntensity, _hitFlashIntensity, _missFlashIntensity;
    private int _tempoPercent = 100, _currentBarNumber = 1, _currentBeatInBar = 1, _activeTsNum = 4, _activeTsDen = 4, _countInBeatIndex, _countInTotalBeats, _readyRemainingSec, _readyTotalSec, _waitStartKeyPitch = -1, _waitStartKeyTargetCount, _loopStartBar, _loopEndBar, _speedTrainerCleanPassCount, _waitRemainingPitchCount, _sustainPedalValue, _noteCount, _combo, _maxCombo, _perfectCount, _goodCount, _okCount, _missCount, _wrongNoteCount, _lastHitNoteNumber = -1, _lastWrongNoteNumber = -1, _handAssignmentVersion, _fingeringVersion, _wrongNoteMarkerCount, _maxSetGradeIndex = -1;
    private bool _autoPlayInactiveHand = true, _isCountingIn, _isReadyCountdown, _isWaitingForStartKey, _metronomeEnabled, _isMetronomeDownbeat, _isLoopEnabled, _isSpeedTrainerEnabled, _isWaitingForChord, _isSustainPressed, _hasActiveKeyFlashes, _hasAnyKeyLastGrade;

    /// <summary>Gets the current practice lifecycle state.</summary>
    public PracticeState State => _state;
    /// <summary>Gets the active practice mode.</summary>
    public PracticeMode Mode => _mode;
    /// <summary>Gets the active hand selection.</summary>
    public PracticeHand Hand => _hand;
    /// <summary>Gets a value indicating whether inactive-hand notes are auto-played via MIDI output.</summary>
    public bool AutoPlayInactiveHand => _autoPlayInactiveHand;
    /// <summary>Gets the current playhead position in song milliseconds.</summary>
    public double CurrentSongMs => _currentSongMs;
    /// <summary>Gets the total duration of the loaded song in milliseconds.</summary>
    public double SongDurationMs => _songDurationMs;
    /// <summary>Gets the active tempo percentage (25–150).</summary>
    public int TempoPercent => _tempoPercent;
    /// <summary>Gets the current one-based musical bar number.</summary>
    public int CurrentBarNumber => _currentBarNumber;
    /// <summary>Gets the current one-based beat index within the bar.</summary>
    public int CurrentBeatInBar => _currentBeatInBar;
    /// <summary>Gets the active time signature numerator.</summary>
    public int ActiveTimeSignatureNumerator => _activeTsNum;
    /// <summary>Gets the active time signature denominator.</summary>
    public int ActiveTimeSignatureDenominator => _activeTsDen;
    /// <summary>Gets a value indicating whether a one-bar count-in is currently active.</summary>
    public bool IsCountingIn => _isCountingIn;
    /// <summary>Gets the current one-based count-in beat index.</summary>
    public int CountInBeatIndex => _countInBeatIndex;
    /// <summary>Gets the total number of beats in the active count-in bar.</summary>
    public int CountInTotalBeats => _countInTotalBeats;
    /// <summary>Gets normalized count-in progress from <c>0.0</c> to <c>1.0</c>.</summary>
    public double CountInProgress => _countInProgress;
    /// <summary>Gets a value indicating whether a Play Along start-readiness countdown is currently active.</summary>
    public bool IsReadyCountdown => _isReadyCountdown;
    /// <summary>Gets the remaining whole seconds in the active Play Along readiness countdown (<c>0</c> when inactive).</summary>
    public int ReadyCountdownRemainingSeconds => _readyRemainingSec;
    /// <summary>Gets the total configured seconds for the active Play Along readiness countdown (<c>0</c> when inactive).</summary>
    public int ReadyCountdownTotalSeconds => _readyTotalSec;
    /// <summary>Gets normalized Play Along readiness countdown elapsed progress from <c>0.0</c> to <c>1.0</c>.</summary>
    public double ReadyCountdownProgress => _readyCountdownProgress;
    /// <summary>Gets a value indicating whether Play Along mode is waiting for the first expected key before starting or resuming.</summary>
    public bool IsWaitingForStartKey => _isWaitingForStartKey;
    /// <summary>Gets the song time in milliseconds of the expected note or chord awaited in <see cref="PracticeState.WaitingForStartKey"/>.</summary>
    public double WaitStartKeyTimeMs => _waitStartKeyTimeMs;
    /// <summary>Gets the awaited MIDI pitch when waiting for a single start key (<c>-1</c> when inactive or awaiting a chord).</summary>
    public int WaitStartKeyPitch => _waitStartKeyPitch;
    /// <summary>Gets the number of distinct expected MIDI pitches awaited in <see cref="PracticeState.WaitingForStartKey"/>.</summary>
    public int WaitStartKeyTargetCount => _waitStartKeyTargetCount;
    /// <summary>Gets a value indicating whether the metronome click is enabled during playback.</summary>
    public bool MetronomeEnabled => _metronomeEnabled;
    /// <summary>Gets a monotonically increasing pulse counter incremented on every metronome or count-in beat.</summary>
    public long MetronomePulseSequence => _metronomePulseSequence;
    /// <summary>Gets a value indicating whether the latest metronome pulse was a bar downbeat.</summary>
    public bool IsMetronomeDownbeat => _isMetronomeDownbeat;
    /// <summary>Gets the decaying visual flash intensity (<c>0.0f..1.0f</c>) for the metronome indicator.</summary>
    public float MetronomeFlashIntensity => _metronomeFlashIntensity;
    /// <summary>Gets a value indicating whether section looping is enabled.</summary>
    public bool IsLoopEnabled => _isLoopEnabled;
    /// <summary>Gets the one-based loop start bar number (0 if disabled).</summary>
    public int LoopStartBar => _loopStartBar;
    /// <summary>Gets the one-based inclusive loop end bar number (0 if disabled).</summary>
    public int LoopEndBar => _loopEndBar;
    /// <summary>Gets the loop start position in song milliseconds.</summary>
    public double LoopStartMs => _loopStartMs;
    /// <summary>Gets the loop end position in song milliseconds.</summary>
    public double LoopEndMs => _loopEndMs;
    /// <summary>Gets a value indicating whether the speed trainer is enabled.</summary>
    public bool IsSpeedTrainerEnabled => _isSpeedTrainerEnabled;
    /// <summary>Gets the speed trainer accuracy threshold percentage.</summary>
    public double SpeedTrainerThresholdPercent => _speedTrainerThresholdPercent;
    /// <summary>Gets the number of qualifying clean loop passes achieved by the speed trainer.</summary>
    public int SpeedTrainerCleanPassCount => _speedTrainerCleanPassCount;
    /// <summary>Gets the accuracy percentage of the most recent evaluated speed-trainer loop pass.</summary>
    public double? LastPassAccuracyPercent => _lastPassAccuracyPercent;
    /// <summary>Gets a value indicating whether Wait mode is currently paused waiting for a chord.</summary>
    public bool IsWaitingForChord => _isWaitingForChord;
    /// <summary>Gets the song time in milliseconds of the chord currently awaited in Wait mode.</summary>
    public double WaitChordTimeMs => _waitChordTimeMs;
    /// <summary>Gets the count of distinct MIDI pitches still required to satisfy the current Wait-mode chord.</summary>
    public int WaitRemainingPitchCount => _waitRemainingPitchCount;
    /// <summary>Gets a value indicating whether the sustain pedal (CC 64) is currently pressed (&gt;= 64).</summary>
    public bool IsSustainPressed => _isSustainPressed;
    /// <summary>Gets the current CC 64 sustain pedal value (0–127).</summary>
    public int SustainPedalValue => _sustainPedalValue;
    /// <summary>Gets a value indicating whether the sustain pedal is in the half-pedal range (1–63).</summary>
    public bool IsHalfPedalActive => _sustainPedalValue is > 0 and < 64;
    /// <summary>Gets the number of notes in the loaded song.</summary>
    public int NoteCount => _noteCount;
    /// <summary>Gets the current consecutive hit combo.</summary>
    public int Combo => _combo;
    /// <summary>Gets the highest consecutive hit combo achieved in the current run.</summary>
    public int MaxCombo => _maxCombo;
    /// <summary>Gets the count of Perfect hits in the current run.</summary>
    public int PerfectCount => _perfectCount;
    /// <summary>Gets the count of Good hits in the current run.</summary>
    public int GoodCount => _goodCount;
    /// <summary>Gets the count of OK hits in the current run.</summary>
    public int OkCount => _okCount;
    /// <summary>Gets the count of missed notes in the current run.</summary>
    public int MissCount => _missCount;
    /// <summary>Gets the count of wrong/extra notes in the current run.</summary>
    public int WrongNoteCount => _wrongNoteCount;
    /// <summary>Gets the current run accuracy percentage (0–100).</summary>
    public double AccuracyPercent => _accuracyPercent;
    /// <summary>Gets the grade of the most recent hit or miss feedback event.</summary>
    public NoteGrade LastFeedbackGrade => _lastFeedbackGrade;
    /// <summary>Gets the MIDI pitch of the most recent hit feedback event (<c>-1</c> if none).</summary>
    public int LastHitNoteNumber => _lastHitNoteNumber;
    /// <summary>Gets the decaying visual intensity (<c>0.0f..1.0f</c>) of the latest hit flash.</summary>
    public float HitFlashIntensity => _hitFlashIntensity;
    /// <summary>Gets the MIDI pitch of the most recent wrong/missed note feedback event (<c>-1</c> if none).</summary>
    public int LastWrongNoteNumber => _lastWrongNoteNumber;
    /// <summary>Gets the decaying visual intensity (<c>0.0f..1.0f</c>) of the latest miss flash.</summary>
    public float MissFlashIntensity => _missFlashIntensity;
    /// <summary>Gets the most recently completed practice run or loop pass result, if any.</summary>
    public PracticeRunResult? LastRunResult => _lastRunResult;
    /// <summary>Gets a 128-element read-only span indicating currently pressed user input MIDI keys.</summary>
    public ReadOnlySpan<bool> ActiveInputKeys => _activeInputKeys;
    /// <summary>Gets a 128-element read-only span indicating keys currently sounding via auto-play MIDI output.</summary>
    public ReadOnlySpan<bool> ActivePlaybackKeys => _activePlaybackKeys;
    /// <summary>Gets a 128-element read-only span indicating pitches required by the active Wait-mode chord.</summary>
    public ReadOnlySpan<bool> WaitTargetKeys => _waitTargetKeys;
    /// <summary>Gets a 128-element read-only span indicating Wait-mode chord pitches already satisfied.</summary>
    public ReadOnlySpan<bool> WaitSatisfiedKeys => _waitSatisfiedKeys;
    /// <summary>Gets a 128-element read-only span of decaying per-key flash intensities (<c>0.0f..1.0f</c>).</summary>
    public ReadOnlySpan<float> KeyHitFlash => _keyHitFlash;
    /// <summary>Gets a 128-element read-only span of the most recent <see cref="NoteGrade"/> associated with each MIDI key.</summary>
    public ReadOnlySpan<NoteGrade> KeyLastGrade => _keyLastGrade;
    /// <summary>Gets a monotonically increasing version incremented whenever note hand assignments change.</summary>
    public int HandAssignmentVersion => _handAssignmentVersion;
    /// <summary>Gets a monotonically increasing version incremented whenever effective note fingerings change.</summary>
    public int FingeringVersion => _fingeringVersion;
    /// <summary>Gets a read-only span of per-note grading outcomes aligned with <see cref="SongModel.Notes"/>.</summary>
    public ReadOnlySpan<NoteGrade> NoteGrades => _noteGrades.AsSpan(0, _noteCount);
    /// <summary>Gets a read-only span of per-note hand assignments aligned with <see cref="SongModel.Notes"/>.</summary>
    public ReadOnlySpan<HandAssignment> NoteHands => _noteHands.AsSpan(0, _noteCount);
    /// <summary>Gets a read-only span of recent wrong-note markers recorded during the current run.</summary>
    public ReadOnlySpan<WrongNoteMarker> WrongNoteMarkers => _wrongNoteMarkers.AsSpan(0, _wrongNoteMarkerCount);

    internal bool HasAnyActiveFlash => _hitFlashIntensity > 0.0f || _missFlashIntensity > 0.0f || _metronomeFlashIntensity > 0.0f || _hasActiveKeyFlashes;
    internal HandAssignment[] RawNoteHandsBuffer => _noteHands;
    internal void BumpFingeringVersion() => _fingeringVersion++;
    internal void BumpHandAssignmentVersion() => _handAssignmentVersion++;
    internal void SetLastRunResult(PracticeRunResult? result) => _lastRunResult = result;
    internal void SetSustain(bool pressed, int value) => (_isSustainPressed, _sustainPedalValue) = (pressed, value);
    internal void SetWaitChordState(double chordMs, int remaining) => (_isWaitingForChord, _waitChordTimeMs, _waitRemainingPitchCount) = (true, chordMs, remaining);
    internal void SetWaitRemainingPitchCount(int remaining) => _waitRemainingPitchCount = remaining;
    internal void SetWaitStartKeyState(double timeMs, int singlePitch, int targetCount) => (_isWaitingForStartKey, _waitStartKeyTimeMs, _waitStartKeyPitch, _waitStartKeyTargetCount) = (true, timeMs, singlePitch, targetCount);
    internal void ClearPlaybackKeys() => Array.Clear(_activePlaybackKeys);
    internal void ClearInputKeys()
    {
        Array.Clear(_activeInputChannelMasks);
        Array.Clear(_activeInputKeys);
    }
    internal bool IsWaitTargetKey(int pitch) => (uint)pitch < MidiKeyCount && _waitTargetKeys[pitch];
    internal bool IsWaitSatisfiedKey(int pitch) => (uint)pitch < MidiKeyCount && _waitSatisfiedKeys[pitch];
    internal void SetPlaybackKey(int pitch, bool active)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            _activePlaybackKeys[pitch] = active;
        }
    }
    internal void SetWaitTargetKey(int pitch, bool required)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            _waitTargetKeys[pitch] = required;
        }
    }
    internal void SetWaitSatisfiedKey(int pitch, bool satisfied)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            _waitSatisfiedKeys[pitch] = satisfied;
        }
    }
    internal bool IsDualLayerDuplicate(int channel, int pitch, long timestampTicks, long dualWindowTicks)
        => (uint)pitch < MidiKeyCount && (_activeInputChannelMasks[pitch] & ~(1 << (channel & 0x0F))) != 0 && Math.Abs(timestampTicks - _lastInputNoteOnTicks[pitch]) <= dualWindowTicks;

    internal void RecordMetronomePulse(MetronomeBeatEvent beatEvt)
    {
        (_metronomePulseSequence, _isMetronomeDownbeat, _metronomeFlashIntensity) = (_metronomePulseSequence + 1, beatEvt.IsDownbeat, 1.0f);
        if (beatEvt.IsCountIn)
        {
            (_countInBeatIndex, _countInTotalBeats) = (beatEvt.BeatInBar, beatEvt.BeatsInBar);
        }
    }

    internal void SyncFromEngine(
        PracticeState state, PracticeMode mode, PracticeHand hand, bool autoPlayInactive, double songMs, double songDurMs, int tempoPct, bool metronomeEnabled,
        bool wasPausedDuringCountIn, int countInBeat, int countInTotal, double countInProg, int readyRemSec, int readyTotalSec, double readyProg,
        SectionLoop loop, SpeedTrainer speedTrainer, NoteGrader grader, int barNum, int beatInBar, int tsNum, int tsDen)
    {
        (_state, _mode, _hand, _autoPlayInactiveHand, _currentSongMs, _songDurationMs, _tempoPercent, _metronomeEnabled) = (state, mode, hand, autoPlayInactive, songMs, songDurMs, tempoPct, metronomeEnabled);
        _isCountingIn = state == PracticeState.CountingIn;
        if (_isCountingIn)
        {
            (_countInBeatIndex, _countInTotalBeats, _countInProgress) = (countInBeat, countInTotal, countInProg);
        }
        else if (state != PracticeState.Paused || !wasPausedDuringCountIn)
        {
            (_countInBeatIndex, _countInTotalBeats, _countInProgress) = (0, 0, 0.0);
        }
        _isReadyCountdown = state == PracticeState.ReadyCountdown;
        (_readyRemainingSec, _readyTotalSec, _readyCountdownProgress) = _isReadyCountdown ? (readyRemSec, readyTotalSec, readyProg) : (0, 0, 0.0);
        if (state != PracticeState.WaitingForStartKey)
        {
            (_isWaitingForStartKey, _waitStartKeyTimeMs, _waitStartKeyPitch, _waitStartKeyTargetCount) = (false, 0.0, -1, 0);
        }
        (_isLoopEnabled, _loopStartBar, _loopEndBar, _loopStartMs, _loopEndMs) = (loop.IsEnabled, loop.StartBar, loop.EndBar, loop.StartTimeMs, loop.EndTimeMs);
        (_isSpeedTrainerEnabled, _speedTrainerThresholdPercent, _speedTrainerCleanPassCount, _lastPassAccuracyPercent) = (speedTrainer.IsEnabled, speedTrainer.ThresholdPercent, speedTrainer.CleanPassCount, speedTrainer.LastPassAccuracyPercent);
        (_currentBarNumber, _currentBeatInBar, _activeTsNum, _activeTsDen) = (barNum, beatInBar, tsNum, tsDen);
        (_combo, _maxCombo, _perfectCount, _goodCount, _okCount, _missCount, _wrongNoteCount, _accuracyPercent) = (grader.Combo, grader.MaxCombo, grader.PerfectCount, grader.GoodCount, grader.OkCount, grader.MissCount, grader.WrongNoteCount, grader.AccuracyPercent);
    }

    internal void AllocateForSong(int noteCount)
    {
        _noteCount = Math.Max(0, noteCount);
        if (_noteCount == 0)
        {
            (_noteGrades, _noteHands, _maxSetGradeIndex) = ([], [], -1);
            return;
        }
        int maxKeep = Math.Max(1024, _noteCount * 2);
        if (_noteGrades.Length < _noteCount || _noteGrades.Length > maxKeep)
        {
            (_noteGrades, _maxSetGradeIndex) = (new NoteGrade[_noteCount], -1);
        }
        else
        {
            ResetNoteGrades();
        }
        if (_noteHands.Length < _noteCount || _noteHands.Length > maxKeep)
        {
            _noteHands = new HandAssignment[_noteCount];
        }
        else
        {
            Array.Clear(_noteHands, 0, _noteCount);
        }
    }

    internal void ResetNoteGrades()
    {
        if (_maxSetGradeIndex >= 0)
        {
            Array.Clear(_noteGrades, 0, Math.Min(_maxSetGradeIndex + 1, _noteGrades.Length));
            _maxSetGradeIndex = -1;
        }
    }

    internal void SetNoteGrade(int index, NoteGrade grade)
    {
        if ((uint)index < (uint)_noteCount)
        {
            _noteGrades[index] = grade;
            if (grade != NoteGrade.Pending && index > _maxSetGradeIndex)
            {
                _maxSetGradeIndex = index;
            }
        }
    }

    internal void SetInputKey(int pitch, bool pressed) => SetInputKey(0, pitch, pressed, 0L);

    internal void SetInputKey(int channel, int pitch, bool pressed, long timestampTicks)
    {
        if ((uint)pitch >= MidiKeyCount)
        {
            return;
        }
        ushort bit = (ushort)(1 << (channel & 0x0F));
        _activeInputChannelMasks[pitch] = pressed ? (ushort)(_activeInputChannelMasks[pitch] | bit) : (ushort)(_activeInputChannelMasks[pitch] & ~bit);
        _activeInputKeys[pitch] = _activeInputChannelMasks[pitch] != 0;
        if (pressed)
        {
            _lastInputNoteOnTicks[pitch] = timestampTicks;
        }
    }

    internal void ClearInputChannel(int channel)
    {
        ushort keepMask = (ushort)~(1 << (channel & 0x0F));
        for (int p = 0; p < MidiKeyCount; p++)
        {
            _activeInputKeys[p] = (_activeInputChannelMasks[p] &= keepMask) != 0;
        }
    }

    internal void ClearWaitKeys()
    {
        if (_isWaitingForChord || _isWaitingForStartKey || _waitRemainingPitchCount > 0 || _waitStartKeyTargetCount > 0)
        {
            Array.Clear(_waitTargetKeys);
            Array.Clear(_waitSatisfiedKeys);
        }
        (_isWaitingForChord, _waitRemainingPitchCount, _isWaitingForStartKey, _waitStartKeyTimeMs, _waitStartKeyPitch, _waitStartKeyTargetCount) = (false, 0, false, 0.0, -1, 0);
    }

    internal void TriggerHitFlash(int pitch, NoteGrade grade)
    {
        (_lastFeedbackGrade, _lastHitNoteNumber, _hitFlashIntensity) = (grade, pitch, 1.0f);
        TriggerKeyFlash(pitch, grade);
    }

    internal void TriggerMissFlash(int pitch)
    {
        (_lastFeedbackGrade, _lastWrongNoteNumber, _missFlashIntensity) = (NoteGrade.Miss, pitch, 1.0f);
        TriggerKeyFlash(pitch, NoteGrade.Miss);
    }

    private void TriggerKeyFlash(int pitch, NoteGrade grade)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            (_keyHitFlash[pitch], _keyLastGrade[pitch], _hasActiveKeyFlashes, _hasAnyKeyLastGrade) = (1.0f, grade, true, true);
        }
    }

    internal void RecordWrongNoteMarker(int pitch, double songTimeMs, int barNumber)
    {
        var marker = new WrongNoteMarker(Math.Clamp(pitch, 0, 127), songTimeMs, Math.Max(1, barNumber));
        if (_wrongNoteMarkerCount < MaxWrongNoteMarkers)
        {
            _wrongNoteMarkers[_wrongNoteMarkerCount++] = marker;
        }
        else
        {
            Array.Copy(_wrongNoteMarkers, 1, _wrongNoteMarkers, 0, MaxWrongNoteMarkers - 1);
            _wrongNoteMarkers[MaxWrongNoteMarkers - 1] = marker;
        }
    }

    internal void TruncateWrongNoteMarkersFrom(double seekMs)
    {
        int kept = 0;
        for (int i = 0; i < _wrongNoteMarkerCount; i++)
        {
            if (_wrongNoteMarkers[i].SongTimeMs < seekMs - 1e-6)
            {
                _wrongNoteMarkers[kept++] = _wrongNoteMarkers[i];
            }
        }
        _wrongNoteMarkerCount = kept;
    }

    internal void ClearTransientFeedback()
    {
        (_lastFeedbackGrade, _lastHitNoteNumber, _lastWrongNoteNumber, _hitFlashIntensity, _missFlashIntensity) = (NoteGrade.Pending, -1, -1, 0.0f, 0.0f);
        if (_hasActiveKeyFlashes)
        {
            Array.Clear(_keyHitFlash);
            _hasActiveKeyFlashes = false;
        }
        if (_hasAnyKeyLastGrade)
        {
            Array.Clear(_keyLastGrade);
            _hasAnyKeyLastGrade = false;
        }
    }

    internal void ResetRunVisualFeedback()
    {
        _combo = _maxCombo = _perfectCount = _goodCount = _okCount = _missCount = _wrongNoteCount = _wrongNoteMarkerCount = 0;
        _accuracyPercent = 0.0;
        ClearTransientFeedback();
    }

    internal void DecayFlashes(double deltaRealMs)
    {
        if (!(deltaRealMs > 0.0) || !HasAnyActiveFlash)
        {
            return;
        }
        float step = (float)(deltaRealMs / 200.0);
        (_hitFlashIntensity, _missFlashIntensity, _metronomeFlashIntensity) = (Math.Max(0.0f, _hitFlashIntensity - step), Math.Max(0.0f, _missFlashIntensity - step), Math.Max(0.0f, _metronomeFlashIntensity - step));
        if (!_hasActiveKeyFlashes)
        {
            return;
        }
        bool anyRemaining = false;
        for (int i = 0; i < MidiKeyCount; i++)
        {
            if (_keyHitFlash[i] > 0.0f)
            {
                anyRemaining |= (_keyHitFlash[i] = Math.Max(0.0f, _keyHitFlash[i] - step)) > 0.0f;
            }
        }
        _hasActiveKeyFlashes = anyRemaining;
    }
}
