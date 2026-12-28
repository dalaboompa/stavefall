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

    private readonly bool[] _activeInputKeys = new bool[MidiKeyCount];
    private readonly ushort[] _activeInputChannelMasks = new ushort[MidiKeyCount];
    private readonly long[] _lastInputNoteOnTicks = new long[MidiKeyCount];
    private readonly bool[] _activePlaybackKeys = new bool[MidiKeyCount];
    private readonly bool[] _waitTargetKeys = new bool[MidiKeyCount];
    private readonly bool[] _waitSatisfiedKeys = new bool[MidiKeyCount];
    private readonly float[] _keyHitFlash = new float[MidiKeyCount];
    private readonly NoteGrade[] _keyLastGrade = new NoteGrade[MidiKeyCount];
    private readonly WrongNoteMarker[] _wrongNoteMarkers = new WrongNoteMarker[MaxWrongNoteMarkers];

    private NoteGrade[] _noteGrades = [];
    private HandAssignment[] _noteHands = [];
    private int _wrongNoteMarkerCount;
    private bool _hasActiveKeyFlashes;

    /// <summary>Gets the current practice lifecycle state.</summary>
    public PracticeState State { get; internal set; } = PracticeState.Stopped;
    /// <summary>Gets the active practice mode.</summary>
    public PracticeMode Mode { get; internal set; } = PracticeMode.PlayAlong;
    /// <summary>Gets the active hand selection.</summary>
    public PracticeHand Hand { get; internal set; } = PracticeHand.Both;
    /// <summary>Gets a value indicating whether inactive-hand notes are auto-played via MIDI output.</summary>
    public bool AutoPlayInactiveHand { get; internal set; } = true;
    /// <summary>Gets the current playhead position in song milliseconds.</summary>
    public double CurrentSongMs
    {
        get; internal set;
    }
    /// <summary>Gets the total duration of the loaded song in milliseconds.</summary>
    public double SongDurationMs
    {
        get; internal set;
    }
    /// <summary>Gets the active tempo percentage (25–150).</summary>
    public int TempoPercent { get; internal set; } = 100;
    /// <summary>Gets the current one-based musical bar number.</summary>
    public int CurrentBarNumber { get; internal set; } = 1;
    /// <summary>Gets the current one-based beat index within the bar.</summary>
    public int CurrentBeatInBar { get; internal set; } = 1;
    /// <summary>Gets the active time signature numerator.</summary>
    public int ActiveTimeSignatureNumerator { get; internal set; } = 4;
    /// <summary>Gets the active time signature denominator.</summary>
    public int ActiveTimeSignatureDenominator { get; internal set; } = 4;
    /// <summary>Gets a value indicating whether a one-bar count-in is currently active.</summary>
    public bool IsCountingIn
    {
        get; internal set;
    }
    /// <summary>Gets the current one-based count-in beat index.</summary>
    public int CountInBeatIndex
    {
        get; internal set;
    }
    /// <summary>Gets the total number of beats in the active count-in bar.</summary>
    public int CountInTotalBeats
    {
        get; internal set;
    }
    /// <summary>Gets normalized count-in progress from <c>0.0</c> to <c>1.0</c>.</summary>
    public double CountInProgress
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether a Play Along start-readiness countdown is currently active.</summary>
    public bool IsReadyCountdown
    {
        get; internal set;
    }
    /// <summary>Gets the remaining whole seconds in the active Play Along readiness countdown (<c>0</c> when inactive).</summary>
    public int ReadyCountdownRemainingSeconds
    {
        get; internal set;
    }
    /// <summary>Gets the total configured seconds for the active Play Along readiness countdown (<c>0</c> when inactive).</summary>
    public int ReadyCountdownTotalSeconds
    {
        get; internal set;
    }
    /// <summary>Gets normalized Play Along readiness countdown elapsed progress from <c>0.0</c> to <c>1.0</c>.</summary>
    public double ReadyCountdownProgress
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether Play Along mode is waiting for the first expected key before starting or resuming.</summary>
    public bool IsWaitingForStartKey
    {
        get; internal set;
    }
    /// <summary>Gets the song time in milliseconds of the expected note or chord awaited in <see cref="PracticeState.WaitingForStartKey"/>.</summary>
    public double WaitStartKeyTimeMs
    {
        get; internal set;
    }
    /// <summary>Gets the awaited MIDI pitch when waiting for a single start key (<c>-1</c> when inactive or awaiting a chord).</summary>
    public int WaitStartKeyPitch { get; internal set; } = -1;
    /// <summary>Gets the number of distinct expected MIDI pitches awaited in <see cref="PracticeState.WaitingForStartKey"/>.</summary>
    public int WaitStartKeyTargetCount
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether the metronome click is enabled during playback.</summary>
    public bool MetronomeEnabled
    {
        get; internal set;
    }
    /// <summary>Gets a monotonically increasing pulse counter incremented on every metronome or count-in beat.</summary>
    public long MetronomePulseSequence
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether the latest metronome pulse was a bar downbeat.</summary>
    public bool IsMetronomeDownbeat
    {
        get; internal set;
    }
    /// <summary>Gets the decaying visual flash intensity (<c>0.0f..1.0f</c>) for the metronome indicator.</summary>
    public float MetronomeFlashIntensity
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether section looping is enabled.</summary>
    public bool IsLoopEnabled
    {
        get; internal set;
    }
    /// <summary>Gets the one-based loop start bar number (0 if disabled).</summary>
    public int LoopStartBar
    {
        get; internal set;
    }
    /// <summary>Gets the one-based inclusive loop end bar number (0 if disabled).</summary>
    public int LoopEndBar
    {
        get; internal set;
    }
    /// <summary>Gets the loop start position in song milliseconds.</summary>
    public double LoopStartMs
    {
        get; internal set;
    }
    /// <summary>Gets the loop end position in song milliseconds.</summary>
    public double LoopEndMs
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether the speed trainer is enabled.</summary>
    public bool IsSpeedTrainerEnabled
    {
        get; internal set;
    }
    /// <summary>Gets the speed trainer accuracy threshold percentage.</summary>
    public double SpeedTrainerThresholdPercent { get; internal set; } = SpeedTrainer.DefaultThresholdPercent;
    /// <summary>Gets the number of qualifying clean loop passes achieved by the speed trainer.</summary>
    public int SpeedTrainerCleanPassCount
    {
        get; internal set;
    }
    /// <summary>Gets the accuracy percentage of the most recent evaluated speed-trainer loop pass.</summary>
    public double? LastPassAccuracyPercent
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether Wait mode is currently paused waiting for a chord.</summary>
    public bool IsWaitingForChord
    {
        get; internal set;
    }
    /// <summary>Gets the song time in milliseconds of the chord currently awaited in Wait mode.</summary>
    public double WaitChordTimeMs
    {
        get; internal set;
    }
    /// <summary>Gets the count of distinct MIDI pitches still required to satisfy the current Wait-mode chord.</summary>
    public int WaitRemainingPitchCount
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether the sustain pedal (CC 64) is currently pressed (&gt;= 64).</summary>
    public bool IsSustainPressed
    {
        get; internal set;
    }
    /// <summary>Gets the current CC 64 sustain pedal value (0–127).</summary>
    public int SustainPedalValue
    {
        get; internal set;
    }
    /// <summary>Gets a value indicating whether the sustain pedal is in the half-pedal range (1–63).</summary>
    public bool IsHalfPedalActive => SustainPedalValue is > 0 and < 64;
    /// <summary>Gets the number of notes in the loaded song.</summary>
    public int NoteCount
    {
        get; internal set;
    }
    /// <summary>Gets the current consecutive hit combo.</summary>
    public int Combo
    {
        get; internal set;
    }
    /// <summary>Gets the highest consecutive hit combo achieved in the current run.</summary>
    public int MaxCombo
    {
        get; internal set;
    }
    /// <summary>Gets the count of Perfect hits in the current run.</summary>
    public int PerfectCount
    {
        get; internal set;
    }
    /// <summary>Gets the count of Good hits in the current run.</summary>
    public int GoodCount
    {
        get; internal set;
    }
    /// <summary>Gets the count of OK hits in the current run.</summary>
    public int OkCount
    {
        get; internal set;
    }
    /// <summary>Gets the count of missed notes in the current run.</summary>
    public int MissCount
    {
        get; internal set;
    }
    /// <summary>Gets the count of wrong/extra notes in the current run.</summary>
    public int WrongNoteCount
    {
        get; internal set;
    }
    /// <summary>Gets the current run accuracy percentage (0–100).</summary>
    public double AccuracyPercent
    {
        get; internal set;
    }
    /// <summary>Gets the grade of the most recent hit or miss feedback event.</summary>
    public NoteGrade LastFeedbackGrade
    {
        get; internal set;
    }
    /// <summary>Gets the MIDI pitch of the most recent hit feedback event (<c>-1</c> if none).</summary>
    public int LastHitNoteNumber { get; internal set; } = -1;
    /// <summary>Gets the decaying visual intensity (<c>0.0f..1.0f</c>) of the latest hit flash.</summary>
    public float HitFlashIntensity
    {
        get; internal set;
    }
    /// <summary>Gets the MIDI pitch of the most recent wrong/missed note feedback event (<c>-1</c> if none).</summary>
    public int LastWrongNoteNumber { get; internal set; } = -1;
    /// <summary>Gets the decaying visual intensity (<c>0.0f..1.0f</c>) of the latest miss flash.</summary>
    public float MissFlashIntensity
    {
        get; internal set;
    }
    /// <summary>Gets the most recently completed practice run or loop pass result, if any.</summary>
    public PracticeRunResult? LastRunResult
    {
        get; internal set;
    }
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
    public int HandAssignmentVersion
    {
        get; internal set;
    }
    /// <summary>Gets a monotonically increasing version incremented whenever effective note fingerings change.</summary>
    public int FingeringVersion
    {
        get; internal set;
    }
    /// <summary>Gets a read-only span of per-note grading outcomes aligned with <see cref="SongModel.Notes"/>.</summary>
    public ReadOnlySpan<NoteGrade> NoteGrades => _noteGrades.AsSpan(0, NoteCount);
    /// <summary>Gets a read-only span of per-note hand assignments aligned with <see cref="SongModel.Notes"/>.</summary>
    public ReadOnlySpan<HandAssignment> NoteHands => _noteHands.AsSpan(0, NoteCount);
    /// <summary>Gets a read-only span of recent wrong-note markers recorded during the current run.</summary>
    public ReadOnlySpan<WrongNoteMarker> WrongNoteMarkers => _wrongNoteMarkers.AsSpan(0, _wrongNoteMarkerCount);

    internal bool HasAnyActiveFlash => HitFlashIntensity > 0.0f || MissFlashIntensity > 0.0f || MetronomeFlashIntensity > 0.0f || _hasActiveKeyFlashes;
    internal HandAssignment[] RawNoteHandsBuffer => _noteHands;

    internal void AllocateForSong(int noteCount)
    {
        NoteCount = Math.Max(0, noteCount);
        if (NoteCount == 0)
        {
            _noteGrades = [];
            _noteHands = [];
            return;
        }

        int maxKeep = Math.Max(1024, NoteCount * 2);
        if (_noteGrades.Length < NoteCount || _noteGrades.Length > maxKeep)
        {
            _noteGrades = new NoteGrade[NoteCount];
        }
        if (_noteHands.Length < NoteCount || _noteHands.Length > maxKeep)
        {
            _noteHands = new HandAssignment[NoteCount];
        }
        ResetNoteGrades();
        Array.Clear(_noteHands, 0, NoteCount);
    }

    internal void ResetNoteGrades()
    {
        if (NoteCount > 0)
        {
            Array.Fill(_noteGrades, NoteGrade.Pending, 0, NoteCount);
        }
    }
    internal void SetNoteGrade(int index, NoteGrade grade)
    {
        if ((uint)index < (uint)NoteCount)
        {
            _noteGrades[index] = grade;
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
        if (pressed)
        {
            _activeInputChannelMasks[pitch] |= bit;
            _activeInputKeys[pitch] = true;
            _lastInputNoteOnTicks[pitch] = timestampTicks;
        }
        else
        {
            _activeInputChannelMasks[pitch] &= (ushort)~bit;
            _activeInputKeys[pitch] = _activeInputChannelMasks[pitch] != 0;
        }
    }

    internal bool IsDualLayerDuplicate(int channel, int pitch, long timestampTicks, long dualWindowTicks)
    {
        if ((uint)pitch >= MidiKeyCount)
        {
            return false;
        }
        return (_activeInputChannelMasks[pitch] & ~(1 << (channel & 0x0F))) != 0
            && Math.Abs(timestampTicks - _lastInputNoteOnTicks[pitch]) <= dualWindowTicks;
    }

    internal void ClearInputChannel(int channel)
    {
        ushort keepMask = (ushort)~(1 << (channel & 0x0F));
        for (int p = 0; p < MidiKeyCount; p++)
        {
            _activeInputChannelMasks[p] &= keepMask;
            _activeInputKeys[p] = _activeInputChannelMasks[p] != 0;
        }
    }

    internal void ClearInputKeys()
    {
        Array.Clear(_activeInputChannelMasks);
        Array.Clear(_activeInputKeys);
    }
    internal void SetPlaybackKey(int pitch, bool active)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            _activePlaybackKeys[pitch] = active;
        }
    }
    internal void ClearPlaybackKeys() => Array.Clear(_activePlaybackKeys);

    internal void ClearWaitKeys()
    {
        Array.Clear(_waitTargetKeys);
        Array.Clear(_waitSatisfiedKeys);
        IsWaitingForChord = false;
        WaitRemainingPitchCount = 0;
        IsWaitingForStartKey = false;
        WaitStartKeyTimeMs = 0.0;
        WaitStartKeyPitch = -1;
        WaitStartKeyTargetCount = 0;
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
    internal bool IsWaitTargetKey(int pitch) => (uint)pitch < MidiKeyCount && _waitTargetKeys[pitch];
    internal bool IsWaitSatisfiedKey(int pitch) => (uint)pitch < MidiKeyCount && _waitSatisfiedKeys[pitch];

    internal void TriggerHitFlash(int pitch, NoteGrade grade)
    {
        LastFeedbackGrade = grade;
        LastHitNoteNumber = pitch;
        HitFlashIntensity = 1.0f;
        TriggerKeyFlash(pitch, grade);
    }

    internal void TriggerMissFlash(int pitch)
    {
        LastFeedbackGrade = NoteGrade.Miss;
        LastWrongNoteNumber = pitch;
        MissFlashIntensity = 1.0f;
        TriggerKeyFlash(pitch, NoteGrade.Miss);
    }

    private void TriggerKeyFlash(int pitch, NoteGrade grade)
    {
        if ((uint)pitch < MidiKeyCount)
        {
            _keyHitFlash[pitch] = 1.0f;
            _keyLastGrade[pitch] = grade;
            _hasActiveKeyFlashes = true;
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
        LastFeedbackGrade = NoteGrade.Pending;
        LastHitNoteNumber = -1;
        LastWrongNoteNumber = -1;
        HitFlashIntensity = 0.0f;
        MissFlashIntensity = 0.0f;
        if (_hasActiveKeyFlashes)
        {
            Array.Clear(_keyHitFlash);
            _hasActiveKeyFlashes = false;
        }
        Array.Clear(_keyLastGrade);
    }

    internal void ResetRunVisualFeedback()
    {
        Combo = 0;
        MaxCombo = 0;
        PerfectCount = 0;
        GoodCount = 0;
        OkCount = 0;
        MissCount = 0;
        WrongNoteCount = 0;
        AccuracyPercent = 0.0;
        _wrongNoteMarkerCount = 0;
        ClearTransientFeedback();
    }

    internal void DecayFlashes(double deltaRealMs)
    {
        if (!(deltaRealMs > 0.0))
        {
            return;
        }
        float step = (float)(deltaRealMs / 200.0);
        HitFlashIntensity = Math.Max(0.0f, HitFlashIntensity - step);
        MissFlashIntensity = Math.Max(0.0f, MissFlashIntensity - step);
        MetronomeFlashIntensity = Math.Max(0.0f, MetronomeFlashIntensity - step);
        if (!_hasActiveKeyFlashes)
        {
            return;
        }

        bool anyRemaining = false;
        for (int i = 0; i < MidiKeyCount; i++)
        {
            if (_keyHitFlash[i] > 0.0f)
            {
                float decayed = Math.Max(0.0f, _keyHitFlash[i] - step);
                _keyHitFlash[i] = decayed;
                if (decayed > 0.0f)
                {
                    anyRemaining = true;
                }
            }
        }

        _hasActiveKeyFlashes = anyRemaining;
    }
}
