using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;

namespace Stavefall.Core.Engine;

/// <summary>Clock-driven, zero-per-frame-allocation piano practice engine implementing Listen, Play-Along, Wait modes, looping, speed training, and grading.</summary>
public sealed class PracticeEngine : IDisposable
{
    /// <summary>Minimum supported tempo percentage (25%).</summary>
    public const int MinTempoPercent = 25;
    /// <summary>Maximum supported tempo percentage (150%).</summary>
    public const int MaxTempoPercent = 150;
    /// <summary>Tempo adjustment increment percentage (5%).</summary>
    public const int TempoStepPercent = 5;
    /// <summary>Default tempo percentage (100%).</summary>
    public const int DefaultTempoPercent = 100;
    /// <summary>Maximum time spread in song milliseconds for notes grouped into one Wait-mode chord (20 ms).</summary>
    public const double WaitChordToleranceMs = 20.0;
    /// <summary>Real-time window in milliseconds before a Wait-mode chord during which held notes satisfy the chord without re-striking (150 ms).</summary>
    public const double WaitAnticipationMs = 150.0;
    /// <summary>Minimum audible duration in song milliseconds for zero-length staccato notes (30 ms).</summary>
    public const double MinStaccatoOutputMs = 30.0;
    /// <summary>Time window in milliseconds within which multi-channel Note On events for the same pitch are treated as a single keypress (30 ms).</summary>
    public const double DualLayerDuplicateWindowMs = 30.0;

    private const string LogCategory = "PracticeEngine";
    private const int InitialDrainCapacity = 512, MaxOutputSlots = 256, MaxLoopTailCarryoverSlots = 32;
    private const double MaxPauseRewindRestMs = 4000.0;
    private static readonly IReadOnlyDictionary<int, byte> EmptyNoteFingerings = new Dictionary<int, byte>(0);

    private readonly IPracticeClock _clock;
    private readonly ITimerResolutionProvider _timerResolutionProvider;
    private readonly long _dualLayerWindowTicks;
    private readonly MidiInputQueue _inputQueue;
    private readonly RunHistoryStore? _runHistoryStore;
    private readonly LibraryService? _libraryService;
    private readonly MetronomeScheduler _metronome = new();
    private readonly NoteGrader _grader = new();
    private readonly SpeedTrainer _speedTrainer = new();
    private readonly List<MidiInputEvent> _drainBuffer = new(InitialDrainCapacity);
    private readonly OutputSlotBuffer _activeOutput = new(true), _scheduledOutput = new(false);
    private readonly byte[] _schedulerSoundingScratch = new byte[16 * PracticeRenderSnapshot.MidiKeyCount];
    private readonly long[] _waitInputNoteOnTicks = new long[PracticeRenderSnapshot.MidiKeyCount];
    private readonly bool[] _waitInputConsumed = new bool[PracticeRenderSnapshot.MidiKeyCount];
    private readonly LoopTailCarryoverNote[] _loopTailCarryover = new LoopTailCarryoverNote[MaxLoopTailCarryoverSlots];
    private int[] _pendingLoopPassBarMistakes = new int[64];

    private IMidiOutput? _midiOutput;
    private IPracticeOutputScheduler? _outputScheduler;
    private IDisposable? _timerResolutionScope;
    private SongModel? _song;
    private PracticeRunResult? _lastRunResult;
    private Dictionary<int, HandAssignment> _trackAssignments = new();
    private Dictionary<int, HandAssignment>? _trackHandOverrides;
    private IReadOnlyDictionary<int, byte>? _noteFingeringsOverride;
    private int[] _waitChordNoteIndices = new int[256];
    private PracticeState _state = PracticeState.Stopped;
    private PracticeMode _mode = PracticeMode.PlayAlong;
    private PracticeHand _hand = PracticeHand.Both;
    private PlayModeStartReadiness _playModeStartReadiness = PlayModeStartReadiness.Countdown;
    private SectionLoop _loop = SectionLoop.Disabled, _pendingLoopPassLoop = SectionLoop.Disabled;
    private bool _ownsOutputScheduler, _disposed, _asyncPersistenceEnabled, _autoPlayInactiveHand = true, _hasSongSplitOverride, _usesPitchSplit, _metronomeEnabled, _countInEnabled, _hasUpdated, _wasPausedDuringCountIn, _hasSeekedWhileStopped, _hasPendingLoopPass;
    private int _defaultSplitPoint = HandSplitter.DefaultSplitPoint, _splitPoint = HandSplitter.DefaultSplitPoint, _tempoPercent = DefaultTempoPercent, _playModeCountdownSeconds, _waitChordNoteCount, _waitMinNoteIndex, _autoPlayCursor, _scheduledAutoPlayCursor, _confirmedDispatchedAutoPlayCursor, _controlChangeCursor, _scheduledControlChangeCursor, _confirmedDispatchedCountInBeatIndex, _confirmedDispatchedPlaybackBeatIndex, _graderSearchStartIndex, _lastActiveNoteIndex = -1, _currentBarIndex, _waitChordTotalDistinctPitches, _loopTailCarryoverCount, _loopTailPendingRemaining, _pendingLoopPassPerfect, _pendingLoopPassGood, _pendingLoopPassOk, _pendingLoopPassMiss, _pendingLoopPassWrong, _pendingLoopPassCombo, _pendingLoopPassMaxCombo, _pendingLoopPassTempo, _pendingLoopPassBarCount;
    private long _outputGeneration, _lastInputResetSequence, _lastUpdateTicks, _anchorTicks, _countInAnchorTicks, _waitEnteredTicks, _playStartedTicks = long.MaxValue, _readyCountdownStartTicks, _readyCountdownDurationTicks, _loopTailWrapTicks;
    private double _tempoScale = 1.0, _anchorSongMs, _songTimeMs, _countInAnchorElapsedSongMs, _waitChordAnchorMs, _waitChordLatestOnsetMs, _waitStartKeyAnchorMs, _loopTailMaxExpiryRealMs;
    private ushort _activeSustainOutputChannelMask, _usedOutputChannelMask;

    /// <summary>Initializes a new instance of <see cref="PracticeEngine"/>.</summary>
    public PracticeEngine(
        IPracticeClock? clock = null, MidiInputQueue? inputQueue = null, IMidiOutput? midiOutput = null,
        AppSettings? settings = null, RunHistoryStore? runHistoryStore = null, LibraryService? libraryService = null,
        bool? asyncPersistence = null, ITimerResolutionProvider? timerResolutionProvider = null)
    {
        _clock = clock ?? StopwatchClock.Shared;
        _timerResolutionProvider = timerResolutionProvider ?? NullTimerResolutionProvider.Instance;
        _dualLayerWindowTicks = _clock.MillisecondsToTicks(DualLayerDuplicateWindowMs);
        _inputQueue = inputQueue ?? new MidiInputQueue();
        _lastInputResetSequence = _inputQueue.ResetSequence;
        (_midiOutput, _runHistoryStore, _libraryService, _asyncPersistenceEnabled) = (midiOutput, runHistoryStore, libraryService, asyncPersistence ?? (_clock is StopwatchClock));
        if (settings is not null)
        {
            ApplySettings(settings);
        }
        SyncSnapshot();
    }

    /// <summary>Gets the configured OS timer resolution provider.</summary>
    public ITimerResolutionProvider TimerResolutionProvider => _timerResolutionProvider;
    /// <summary>Gets the pre-allocated read-only render snapshot updated on every <see cref="Update"/> call.</summary>
    public PracticeRenderSnapshot Snapshot { get; } = new();
    /// <summary>Gets the currently loaded song, or <see langword="null"/> if no song is loaded.</summary>
    public SongModel? CurrentSong => _song;
    /// <summary>Gets the most recently completed practice run or loop pass result, if any.</summary>
    public PracticeRunResult? LastRunResult => _lastRunResult;
    /// <summary>Gets the resolved track-index-to-hand mapping for the loaded song.</summary>
    public IReadOnlyDictionary<int, HandAssignment> TrackAssignments => _trackAssignments;
    /// <summary>Gets the active per-note fingerings (<c>1..5</c>) for the loaded song.</summary>
    public IReadOnlyDictionary<int, byte>? EffectiveNoteFingerings => _noteFingeringsOverride ?? _song?.NoteFingerings;
    /// <summary>Gets a monotonically increasing version incremented whenever <see cref="EffectiveNoteFingerings"/> changes.</summary>
    public int FingeringVersion => Snapshot.FingeringVersion;
    /// <summary>Gets the active single-track pitch split point (0–127).</summary>
    public int SplitPoint => _splitPoint;
    /// <summary>Gets the active tempo percentage (25–150, 5% increments).</summary>
    public int TempoPercent => _tempoPercent;
    /// <summary>Gets the active practice mode.</summary>
    public PracticeMode Mode => _mode;
    /// <summary>Gets the active practice hand filter.</summary>
    public PracticeHand Hand => _hand;
    /// <summary>Gets a value indicating whether inactive-hand notes are auto-played via MIDI output.</summary>
    public bool AutoPlayInactiveHand => _autoPlayInactiveHand;
    /// <summary>Gets the active section loop configuration.</summary>
    public SectionLoop Loop => _loop;
    /// <summary>Gets the speed trainer controller.</summary>
    public SpeedTrainer SpeedTrainer => _speedTrainer;
    /// <summary>Gets a value indicating whether the metronome is enabled during playback.</summary>
    public bool MetronomeEnabled => _metronomeEnabled;
    /// <summary>Gets a value indicating whether the one-bar count-in is enabled before playback starts.</summary>
    public bool CountInEnabled => _countInEnabled;
    /// <summary>Gets a value indicating whether compound meters (<c>6/8</c>, <c>9/8</c>, <c>12/8</c>) group metronome beats by dotted quarter notes instead of eighth notes.</summary>
    public bool UseCompoundMeterGrouping => _metronome.UseCompoundMeterGrouping;
    /// <summary>Gets the active Play Along start-readiness behavior applied on start and resume.</summary>
    public PlayModeStartReadiness PlayModeStartReadiness => _playModeStartReadiness;
    /// <summary>Gets the configured Play Along start-readiness countdown duration in seconds (0–10).</summary>
    public int PlayModeCountdownSeconds => _playModeCountdownSeconds;
    /// <summary>Gets the active timing grading windows and latency offset.</summary>
    public GradingWindows GradingWindows => _grader.Windows;

    /// <summary>Raised when a full song run or section loop pass completes.</summary>
    public event Action<PracticeRunResult>? RunCompleted;
    /// <summary>Raised when a section loop pass wraps back to the loop start bar.</summary>
    public event Action<PracticeRunResult>? LoopPassCompleted;
    /// <summary>Raised whenever a metronome or count-in beat fires.</summary>
    public event Action<MetronomeBeatEvent>? MetronomeBeat;

    /// <summary>Clamps <paramref name="tempoPercent"/> to <c>[25, 150]</c> and snaps it to the nearest 5% increment.</summary>
    public static int ClampAndSnapTempoPercent(int tempoPercent)
        => Math.Clamp((int)Math.Round(tempoPercent / (double)TempoStepPercent, MidpointRounding.AwayFromZero) * TempoStepPercent, MinTempoPercent, MaxTempoPercent);

    /// <summary>Loads <paramref name="song"/> into the engine and resets state to <see cref="PracticeState.Stopped"/>.</summary>
    public void LoadSong(SongModel song, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides = null, int? splitPoint = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        SilenceOutputNotes();
        ReleaseTimerResolutionScope();
        (_song, _trackHandOverrides, _noteFingeringsOverride) = (song, trackHandOverrides is null ? null : new Dictionary<int, HandAssignment>(trackHandOverrides), null);
        Snapshot.BumpFingeringVersion();
        (_hasSongSplitOverride, _splitPoint, _loop, _state) = (splitPoint.HasValue, splitPoint.HasValue ? Math.Clamp(splitPoint.Value, 0, 127) : _defaultSplitPoint, SectionLoop.Disabled, PracticeState.Stopped);
        _speedTrainer.Configure(false, _speedTrainer.ThresholdPercent);
        (_wasPausedDuringCountIn, _hasSeekedWhileStopped, _hasUpdated, _lastUpdateTicks, _currentBarIndex) = (false, false, false, _clock.NowTicks, 0);
        ClearLoopTailCarryover();

        int noteCount = song.NotesSpan.Length;
        int reqBarMistakeSlots = Math.Max(16, song.BarsSpan.Length + 1);
        if (_pendingLoopPassBarMistakes.Length < reqBarMistakeSlots)
        {
            _pendingLoopPassBarMistakes = new int[reqBarMistakeSlots];
        }
        Snapshot.AllocateForSong(noteCount);
        if (_waitChordNoteIndices.Length < noteCount || _waitChordNoteIndices.Length > Math.Max(1024, noteCount * 2))
        {
            _waitChordNoteIndices = new int[Math.Max(256, noteCount)];
        }
        if (_drainBuffer.Count == 0 && _drainBuffer.Capacity > InitialDrainCapacity * 4)
        {
            _drainBuffer.Capacity = InitialDrainCapacity;
        }
        RecomputeHandAssignments();
        _metronome.LoadSong(song);
        ResetRunState(0.0);
        SyncSnapshot();
    }

    /// <summary>Applies grading windows, latency offset, default split point, and Play Along start readiness from <paramref name="settings"/>.</summary>
    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings n = settings.Normalize();
        _grader.UpdateWindows(GradingWindows.FromSettings(n));
        SetDefaultSplitPoint(n.SplitPoint);
        SetPlayModeStartReadiness(n.PlayModeStartReadiness, n.PlayModeCountdownSeconds);
    }

    /// <summary>Alias for <see cref="ApplySettings"/>.</summary>
    public void UpdateSettings(AppSettings settings) => ApplySettings(settings);

    /// <summary>Configures Play Along start readiness mode (<paramref name="readiness"/>) and countdown duration in seconds (0–10).</summary>
    public void SetPlayModeStartReadiness(PlayModeStartReadiness readiness, int countdownSeconds)
    {
        if (!Enum.IsDefined(readiness))
        {
            return;
        }
        int clamped = Math.Clamp(countdownSeconds, AppSettings.MinPlayModeCountdownSeconds, AppSettings.MaxPlayModeCountdownSeconds);
        (_playModeStartReadiness, _playModeCountdownSeconds) = (readiness, clamped);
        long now = _clock.NowTicks;
        if (_state == PracticeState.ReadyCountdown && readiness == PlayModeStartReadiness.Countdown)
        {
            if (clamped <= 0 || now >= _readyCountdownStartTicks + (_readyCountdownDurationTicks = _clock.MillisecondsToTicks(clamped * 1000.0)))
            {
                EnterPlayingNow(now, true);
            }
        }
        else if ((_state == PracticeState.ReadyCountdown && readiness == PlayModeStartReadiness.WaitForFirstKey)
            || (_state == PracticeState.WaitingForStartKey && readiness == PlayModeStartReadiness.Countdown))
        {
            Snapshot.ClearWaitKeys();
            BeginPlayAlongReadinessOrPlaying(_songTimeMs, now);
            _playStartedTicks = now;
            MarkAlreadyHeldKeysConsumed();
        }
        SyncSnapshot();
    }

    /// <summary>Starts or resumes playback from the current state.</summary>
    public void Play()
    {
        if (_song is null || _disposed || _state is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            return;
        }
        if (_state == PracticeState.Paused)
        {
            long now = BeginActivePlaybackCommon();
            if (_wasPausedDuringCountIn)
            {
                (_wasPausedDuringCountIn, _countInAnchorTicks, _state) = (false, now, PracticeState.CountingIn);
                _metronome.ResetScheduledCountInCursor(_confirmedDispatchedCountInBeatIndex);
            }
            else if (_mode == PracticeMode.PlayAlong)
            {
                BeginPlayAlongReadinessOrPlaying(_songTimeMs, now);
            }
            else
            {
                (_anchorTicks, _anchorSongMs, _state) = (now, _songTimeMs, PracticeState.Playing);
                ResetScheduledCursors(_songTimeMs);
                ReplayActiveSongSustainAt(_songTimeMs, now);
            }
            SyncSnapshot();
            return;
        }
        StartFreshPlayback(_state == PracticeState.Stopped && _hasSeekedWhileStopped ? _songTimeMs : GetStartPositionMs(), false);
    }

    /// <summary>Restarts playback from the start position, resetting grading state and triggering count-in if enabled.</summary>
    public void Restart()
    {
        if (_song is not null && !_disposed)
        {
            StartFreshPlayback(GetStartPositionMs(), true);
        }
    }

    private long BeginActivePlaybackCommon()
    {
        AcquireTimerResolutionScope();
        long now = _clock.NowTicks;
        if (!_hasUpdated)
        {
            (_lastUpdateTicks, _hasUpdated) = (now, true);
        }
        _playStartedTicks = now;
        MarkAlreadyHeldKeysConsumed();
        return now;
    }

    private void StartFreshPlayback(double startMs, bool silenceFirst)
    {
        long now = BeginActivePlaybackCommon();
        if (silenceFirst)
        {
            SilenceOutputNotes();
        }
        _wasPausedDuringCountIn = _hasSeekedWhileStopped = false;
        ResetRunState(startMs);
        BeginPlaybackFromStartPosition(startMs, now);
        SyncSnapshot();
    }

    /// <summary>Pauses active playback, readiness, or count-in, rewinding Play Along playback to the last active-hand note or chord at or before pause.</summary>
    public void Pause()
    {
        if (_song is null)
        {
            return;
        }
        long now = _clock.NowTicks;
        switch (_state)
        {
            case PracticeState.CountingIn:
                (_countInAnchorElapsedSongMs, _wasPausedDuringCountIn) = (ComputeCountInElapsedSongMs(now), true);
                CancelAndReconcileScheduledOutput(now, _songTimeMs);
                _metronome.SilenceActiveClick(_midiOutput);
                break;
            case PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey or PracticeState.WaitingForChord:
                if (_state == PracticeState.WaitingForChord)
                {
                    _songTimeMs = _waitChordAnchorMs;
                }
                _wasPausedDuringCountIn = false;
                Snapshot.ClearWaitKeys();
                SilenceOutputNotes();
                break;
            case PracticeState.Playing:
                double pauseMs = ClampSongMs(ComputePlayingSongMs(now), GetStartPositionMs());
                _wasPausedDuringCountIn = false;
                SilenceOutputNotes();
                if (_mode != PracticeMode.PlayAlong)
                {
                    _songTimeMs = _anchorSongMs = pauseMs;
                }
                else
                {
                    RewindPlayAlongToPausePosition(pauseMs);
                }
                break;
            default:
                return;
        }
        if (_hasPendingLoopPass)
        {
            FinalizePendingLoopPass();
        }
        _state = PracticeState.Paused;
        _grader.ClearStartChordNoLatency();
        ReleaseTimerResolutionScope();
        SyncSnapshot();
    }

    /// <summary>Stops playback, silences all MIDI output notes, and resets the playhead to the start position.</summary>
    public void Stop()
    {
        ClearLoopTailCarryover();
        SilenceOutputNotes();
        Snapshot.ClearWaitKeys();
        _grader.ClearStartChordNoLatency();
        _inputQueue.Clear(true);
        _lastInputResetSequence = _inputQueue.ResetSequence;
        _drainBuffer.Clear();
        Snapshot.ClearInputKeys();
        Snapshot.SetSustain(false, 0);
        Snapshot.ClearTransientFeedback();
        Array.Clear(_waitInputNoteOnTicks);
        Array.Clear(_waitInputConsumed);
        (_playStartedTicks, _readyCountdownStartTicks, _readyCountdownDurationTicks, _waitStartKeyAnchorMs, _wasPausedDuringCountIn, _hasSeekedWhileStopped, _state) = (long.MaxValue, 0, 0, 0.0, false, false, PracticeState.Stopped);
        ReleaseTimerResolutionScope();
        if (_song is not null)
        {
            ResetRunState(GetStartPositionMs());
        }
        else
        {
            _songTimeMs = 0.0;
        }
        if (_drainBuffer.Capacity > InitialDrainCapacity * 4)
        {
            _drainBuffer.Capacity = InitialDrainCapacity;
        }
        SyncSnapshot();
    }

    /// <summary>Seeks the playhead to <paramref name="songMs"/>, silencing active notes and cancelling any active count-in.</summary>
    public void SeekToMs(double songMs)
    {
        if (_song is null)
        {
            return;
        }
        double clampedMs = ClampSongMs(double.IsFinite(songMs) ? songMs : 0.0, 0.0);
        long now = _clock.NowTicks;
        bool isAtStart = clampedMs <= GetStartPositionMs() + 1e-6, isBackward = clampedMs < _songTimeMs - 1e-6;
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, clampedMs);

        SilenceOutputNotes();
        ClearLoopTailCarryover();
        Snapshot.ClearWaitKeys();
        _grader.ClearStartChordNoLatency();
        (_waitChordNoteCount, _wasPausedDuringCountIn) = (0, false);

        if (isAtStart && (isBackward || _state != PracticeState.Stopped))
        {
            ResetRunState(clampedMs);
            _anchorTicks = now;
        }
        else
        {
            PositionPlayheadAt(clampedMs, firstIdx, now);
            _confirmedDispatchedCountInBeatIndex = 0;
            if (isBackward || _grader.HasGradedNotesFrom(firstIdx))
            {
                _grader.RewindFrom(firstIdx, clampedMs, _song, Snapshot);
                Snapshot.TruncateWrongNoteMarkersFrom(clampedMs);
                Snapshot.ClearTransientFeedback();
            }
            else
            {
                _grader.ClearSkippedNotesFrom(firstIdx);
            }
            if (firstIdx > 0)
            {
                _grader.MarkPendingNotesSkippedBefore(firstIdx);
            }
        }

        if (_state is PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            if (_mode == PracticeMode.PlayAlong)
            {
                BeginPlayAlongReadinessOrPlaying(clampedMs, now);
                _playStartedTicks = now;
                MarkAlreadyHeldKeysConsumed();
            }
            else
            {
                _state = PracticeState.Playing;
                ReplayActiveSongSustainAt(clampedMs, now);
            }
        }
        else if (_state is PracticeState.CountingIn or PracticeState.WaitingForChord)
        {
            _state = PracticeState.Playing;
            ReplayActiveSongSustainAt(clampedMs, now);
        }
        else if (_state == PracticeState.Playing)
        {
            ReplayActiveSongSustainAt(clampedMs, now);
        }
        else if (_state == PracticeState.Completed)
        {
            _state = PracticeState.Paused;
        }
        else if (_state == PracticeState.Stopped)
        {
            _hasSeekedWhileStopped = true;
        }
        SyncSnapshot();
    }

    /// <summary>Sets the playback tempo percentage (25–150%, 5% steps) without playhead jump.</summary>
    public void SetTempoPercent(int tempoPercent)
    {
        int snapped = ClampAndSnapTempoPercent(tempoPercent);
        if (snapped == _tempoPercent)
        {
            return;
        }
        long now = _clock.NowTicks;
        if (_state == PracticeState.Playing)
        {
            _songTimeMs = _anchorSongMs = ComputePlayingSongMs(now);
            _anchorTicks = now;
        }
        else if (_state == PracticeState.CountingIn)
        {
            (_countInAnchorElapsedSongMs, _countInAnchorTicks) = (ComputeCountInElapsedSongMs(now), now);
        }
        (_tempoPercent, _tempoScale) = (snapped, snapped / 100.0);
        _speedTrainer.SyncCurrentTempo(snapped);
        ReconcileAndRescheduleOutput(now, _songTimeMs);
        SyncSnapshot();
    }

    /// <summary>Changes the active <see cref="PracticeMode"/>, silencing output notes and cleanly exiting Wait state if needed.</summary>
    public void SetMode(PracticeMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == _mode)
        {
            return;
        }
        long now = _clock.NowTicks;
        if (_hasPendingLoopPass)
        {
            FinalizePendingLoopPass();
        }
        SilenceOutputNotes();
        _grader.ClearStartChordNoLatency();
        if (_state is PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey or PracticeState.Playing)
        {
            if (_state != PracticeState.Playing)
            {
                Snapshot.ClearWaitKeys();
            }
            if (_state == PracticeState.WaitingForChord)
            {
                (_waitChordNoteCount, _songTimeMs) = (0, _waitChordAnchorMs);
            }
            else if (_state == PracticeState.Playing)
            {
                _songTimeMs = ComputePlayingSongMs(now);
            }
            (_anchorSongMs, _anchorTicks, _state) = (_songTimeMs, now, PracticeState.Playing);
        }

        PracticeMode prev = _mode;
        _mode = mode;
        if (_song is not null)
        {
            int idx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs);
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = idx;
            _controlChangeCursor = _scheduledControlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, _songTimeMs);
            bool active = _state is PracticeState.Playing or PracticeState.Paused;
            if (prev == PracticeMode.Listen && mode is PracticeMode.PlayAlong or PracticeMode.Wait && active)
            {
                _grader.ClearSkippedNotesFrom(idx);
                _grader.MarkPendingNotesSkippedBefore(idx);
                _waitMinNoteIndex = _graderSearchStartIndex = idx;
            }
            else if (mode == PracticeMode.Wait || (mode == PracticeMode.PlayAlong && prev == PracticeMode.Wait))
            {
                if (mode == PracticeMode.Wait)
                {
                    _waitMinNoteIndex = Math.Max(_waitMinNoteIndex, idx);
                }
                if (active)
                {
                    _grader.MarkPendingNotesSkippedBefore(idx);
                }
                if (mode == PracticeMode.PlayAlong || active)
                {
                    _graderSearchStartIndex = Math.Max(_graderSearchStartIndex, idx);
                }
            }
        }
        SyncSnapshot();
    }

    /// <summary>Changes the active <see cref="PracticeHand"/> filter and updates MIDI output and Wait-mode state.</summary>
    public void SetHand(PracticeHand hand)
    {
        if (!Enum.IsDefined(hand) || hand == _hand)
        {
            return;
        }
        _hand = hand;
        RefreshAfterHandMappingChange(recomputeAssignments: false);
    }

    /// <summary>Enables or disables automatic MIDI output playback of inactive-hand notes.</summary>
    public void SetAutoPlayInactiveHand(bool enabled)
    {
        if (_autoPlayInactiveHand == enabled)
        {
            return;
        }
        _autoPlayInactiveHand = enabled;
        SilenceOutputNotes();
        SyncSnapshot();
    }

    /// <summary>Applies custom per-track hand overrides for the loaded song and updates snapshot assignments.</summary>
    public void SetTrackAssignments(IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides)
    {
        _trackHandOverrides = trackHandOverrides is null ? null : new Dictionary<int, HandAssignment>(trackHandOverrides);
        if (_song is not null)
        {
            RefreshAfterHandMappingChange(recomputeAssignments: true);
        }
        else
        {
            SyncSnapshot();
        }
    }

    /// <summary>Sets an explicit per-note fingering override for the loaded song without mutating <see cref="CurrentSong"/>.</summary>
    public void SetNoteFingerings(IReadOnlyDictionary<int, byte>? noteFingerings)
    {
        if (noteFingerings is null)
        {
            _noteFingeringsOverride = null;
        }
        else
        {
            var copy = new Dictionary<int, byte>(noteFingerings.Count);
            foreach (KeyValuePair<int, byte> kvp in noteFingerings)
            {
                if (kvp.Key >= 0 && kvp.Value is >= 1 and <= 5)
                {
                    copy[kvp.Key] = kvp.Value;
                }
            }
            _noteFingeringsOverride = copy.Count == 0 ? EmptyNoteFingerings : copy;
        }
        Snapshot.BumpFingeringVersion();
    }

    /// <summary>Clears all active note fingerings for the loaded song (including any imported MusicXML fingerings).</summary>
    public void ClearNoteFingerings()
    {
        _noteFingeringsOverride = EmptyNoteFingerings;
        Snapshot.BumpFingeringVersion();
    }

    /// <summary>Updates the global default single-track pitch split point (clamped 0–127).</summary>
    public void SetDefaultSplitPoint(int splitPoint)
    {
        _defaultSplitPoint = Math.Clamp(splitPoint, 0, 127);
        if (!_hasSongSplitOverride)
        {
            ApplySplitPointCore(_defaultSplitPoint);
        }
    }

    /// <summary>Updates the active single-track pitch split point (clamped 0–127) and refreshes hand assignments.</summary>
    public void SetSplitPoint(int splitPoint)
    {
        if (_song is not null)
        {
            _hasSongSplitOverride = true;
        }
        ApplySplitPointCore(Math.Clamp(splitPoint, 0, 127));
    }

    private void ApplySplitPointCore(int clamped)
    {
        if (_splitPoint == clamped)
        {
            return;
        }
        _splitPoint = clamped;
        if (_song is not null && _usesPitchSplit)
        {
            RefreshAfterHandMappingChange(recomputeAssignments: true);
        }
        else
        {
            SyncSnapshot();
        }
    }

    private void RefreshAfterHandMappingChange(bool recomputeAssignments)
    {
        SilenceOutputNotes();
        if (recomputeAssignments)
        {
            RecomputeHandAssignments();
        }
        else
        {
            RecomputeLastActiveNoteIndex();
        }
        AdvanceCursorsForHandFilterChange();
        HandleHandChangeDuringWait();
        SyncSnapshot();
    }

    /// <summary>Enables a section loop over <c>[startBar, endBar]</c>, clamping and normalizing out-of-range bars.</summary>
    public void SetLoopBars(int startBar, int endBar)
    {
        if (_song is null || _song.BarsSpan.Length == 0)
        {
            _loop = SectionLoop.Disabled;
            SyncSnapshot();
            return;
        }
        (_loop, _hasSeekedWhileStopped) = (SectionLoop.Create(_song, startBar, endBar), false);
        ClearLoopTailCarryover();
        RecomputeLastActiveNoteIndex();
        if (_state == PracticeState.Stopped)
        {
            ResetRunState(_loop.StartTimeMs);
        }
        else
        {
            long now = _clock.NowTicks;
            SilenceOutputNotes();
            Snapshot.ClearWaitKeys();
            ResetRunState(_loop.StartTimeMs);
            (_anchorTicks, _anchorSongMs) = (now, _loop.StartTimeMs);
            if (_state == PracticeState.WaitingForChord)
            {
                (_waitChordNoteCount, _state) = (0, PracticeState.Playing);
            }
            else if (_state is PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
            {
                BeginPlayAlongReadinessOrPlaying(_loop.StartTimeMs, now);
                _playStartedTicks = now;
                MarkAlreadyHeldKeysConsumed();
            }
            else if (_state == PracticeState.CountingIn || (_state == PracticeState.Paused && _wasPausedDuringCountIn))
            {
                PrepareCountInState(_loop.StartTimeMs, now);
            }
        }
        SyncSnapshot();
    }

    /// <summary>Disables the active section loop while preserving the current playhead position.</summary>
    public void ClearLoop()
    {
        if (!_loop.IsEnabled)
        {
            return;
        }
        if (_hasPendingLoopPass)
        {
            FinalizePendingLoopPass();
        }
        _loop = SectionLoop.Disabled;
        _speedTrainer.Configure(false, _speedTrainer.ThresholdPercent);
        _speedTrainer.SyncCurrentTempo(_tempoPercent);
        RecomputeLastActiveNoteIndex();
        SyncSnapshot();
    }

    /// <summary>Configures the automatic section speed trainer.</summary>
    public void SetSpeedTrainer(bool enabled, double thresholdPercent = SpeedTrainer.DefaultThresholdPercent, int? startTempoPercent = null)
    {
        _speedTrainer.Configure(enabled, thresholdPercent, startTempoPercent);
        if (enabled && startTempoPercent.HasValue)
        {
            SetTempoPercent(_speedTrainer.StartTempoPercent);
        }
        else
        {
            _speedTrainer.SyncCurrentTempo(_tempoPercent);
        }
        SyncSnapshot();
    }

    /// <summary>Enables or disables the playback metronome.</summary>
    public void SetMetronomeEnabled(bool enabled)
    {
        _metronomeEnabled = enabled;
        long now = _clock.NowTicks;
        ReconcileAndRescheduleOutput(now, _state == PracticeState.Playing ? ComputePlayingSongMs(now) : _songTimeMs);
        if (!enabled && _state != PracticeState.CountingIn)
        {
            _metronome.SilenceActiveClick(_midiOutput);
            (_outputScheduler as StopwatchOutputScheduler)?.SilenceActiveMetronomeClick();
        }
        SyncSnapshot();
    }

    /// <summary>Enables or disables the one-bar count-in prior to playback start.</summary>
    public void SetCountInEnabled(bool enabled)
    {
        _countInEnabled = enabled;
        SyncSnapshot();
    }

    /// <summary>Enables or disables dotted-quarter compound beat grouping for <c>6/8</c>, <c>9/8</c>, and <c>12/8</c> meters.</summary>
    public void SetCompoundMeterGrouping(bool enabled)
    {
        if (_metronome.UseCompoundMeterGrouping == enabled)
        {
            return;
        }
        _metronome.UseCompoundMeterGrouping = enabled;
        if (_song is not null)
        {
            long now = _clock.NowTicks;
            double currentMs = _state == PracticeState.Playing ? ComputePlayingSongMs(now) : _songTimeMs;
            _metronome.LoadSong(_song);
            _metronome.ResetPlaybackCursor(currentMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            ReconcileAndRescheduleOutput(now, currentMs);
        }
        SyncSnapshot();
    }

    /// <summary>Replaces the active MIDI output device, sending All Notes Off to the previous output if present.</summary>
    public void SetMidiOutput(IMidiOutput? midiOutput)
    {
        if (ReferenceEquals(_midiOutput, midiOutput))
        {
            return;
        }
        SilenceOutputNotes();
        _midiOutput = midiOutput;
        (_outputScheduler as StopwatchOutputScheduler)?.SetMidiOutput(midiOutput);
    }

    /// <summary>Attaches or detaches an optional <see cref="IPracticeOutputScheduler"/> for lookahead output dispatch.</summary>
    public void SetOutputScheduler(IPracticeOutputScheduler? scheduler, bool ownsScheduler = false)
    {
        if (_disposed)
        {
            if (ownsScheduler)
            {
                scheduler?.Dispose();
            }
            return;
        }
        if (ReferenceEquals(_outputScheduler, scheduler))
        {
            if (scheduler is not null)
            {
                _ownsOutputScheduler = ownsScheduler;
            }
            return;
        }
        (IPracticeOutputScheduler? prev, bool prevOwned) = (_outputScheduler, _ownsOutputScheduler);
        if (prev is not null)
        {
            prev.CancelPending();
            (prev as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
        }
        (_outputScheduler, _ownsOutputScheduler) = (scheduler, scheduler is not null && ownsScheduler);
        if (prevOwned)
        {
            prev?.Dispose();
        }
        if (scheduler is not null)
        {
            _outputGeneration = scheduler.CancelPending();
            (scheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
            _scheduledOutput.Clear(null);
            ResetScheduledCursors(_songTimeMs);
            _metronome.ResetScheduledCountInCursor();
            _confirmedDispatchedCountInBeatIndex = _metronome.FiredCountInBeats;
            if (scheduler is StopwatchOutputScheduler sw && _midiOutput is not null)
            {
                sw.SetMidiOutput(_midiOutput);
            }
        }
    }

    /// <summary>Computes the earliest upcoming <see cref="System.Diagnostics.Stopwatch"/> timestamp requiring an engine wake.</summary>
    public bool TryGetNextWakeTicks(long nowTicks, out long nextWakeTicks)
    {
        bool hasWake = Snapshot.HasAnyActiveFlash;
        long earliest = hasWake ? nowTicks + Math.Max(1L, _clock.MillisecondsToTicks(16.0)) : long.MaxValue;
        if (_song is null || _state is not (PracticeState.ReadyCountdown or PracticeState.CountingIn or PracticeState.Playing))
        {
            nextWakeTicks = hasWake ? Math.Max(nowTicks, earliest) : 0L;
            return hasWake;
        }
        if (_state == PracticeState.ReadyCountdown)
        {
            long deadline = _readyCountdownStartTicks + _readyCountdownDurationTicks, oneSec = Math.Max(1L, _clock.MillisecondsToTicks(1000.0));
            nextWakeTicks = Math.Max(nowTicks, Math.Min(earliest, Math.Min(deadline, _readyCountdownStartTicks + ((Math.Max(0L, nowTicks - _readyCountdownStartTicks) / oneSec) + 1) * oneSec)));
            return true;
        }
        if (_state == PracticeState.CountingIn)
        {
            double targetMs = _metronome.TryPeekNextCountInBeatElapsedSongMs(out double nb) ? Math.Min(_metronome.CountInTotalSongMs, nb) : _metronome.CountInTotalSongMs;
            earliest = Math.Min(earliest, _countInAnchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (targetMs - _countInAnchorElapsedSongMs) / _tempoScale)));
        }
        else
        {
            double earliestMs = _loop.IsEnabled ? _loop.EndTimeMs : ComputeCompletionSongMs();
            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordMs))
            {
                earliestMs = Math.Min(earliestMs, chordMs);
            }
            ReadOnlySpan<SongNote> notes = _song.NotesSpan;
            if (_autoPlayCursor < notes.Length && !IsAtOrPastLoopEnd(notes[_autoPlayCursor].StartTick))
            {
                earliestMs = Math.Min(earliestMs, notes[_autoPlayCursor].StartTimeMs);
            }
            if (ShouldDispatchSongControlChanges() && _controlChangeCursor < _song.ControlChangesSpan.Length && !IsAtOrPastLoopEnd(_song.ControlChangesSpan[_controlChangeCursor].Tick))
            {
                earliestMs = Math.Min(earliestMs, _song.ControlChangesSpan[_controlChangeCursor].TimeMs);
            }
            if (_activeOutput.TryGetEarliestEndMs(out double endMs))
            {
                earliestMs = Math.Min(earliestMs, endMs);
            }
            if (_metronomeEnabled && _metronome.TryPeekNextPlaybackBeatSongMs(_loop.IsEnabled, _loop.EndTimeMs, out double beatMs))
            {
                earliestMs = Math.Min(earliestMs, beatMs);
            }
            if (_mode == PracticeMode.PlayAlong)
            {
                for (int i = Math.Max(0, _graderSearchStartIndex), lim = Math.Min(_grader.NoteGrades.Length, notes.Length); i < lim; i++)
                {
                    SongNote note = notes[i];
                    if (IsAtOrPastLoopEnd(note.StartTick))
                    {
                        break;
                    }
                    if (IsActivePendingNote(i, note))
                    {
                        double lat = note.StartTimeMs <= _grader.StartChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                        earliestMs = Math.Min(earliestMs, note.StartTimeMs + (_grader.Windows.OkMs + lat) * _tempoScale);
                        break;
                    }
                }
            }
            earliest = Math.Min(earliest, SongMsToTicks(earliestMs));
            if (_hasPendingLoopPass)
            {
                earliest = Math.Min(earliest, _loopTailWrapTicks + _clock.MillisecondsToTicks(Math.Max(0.0, _loopTailMaxExpiryRealMs)));
            }
        }
        if (_outputScheduler is null && _metronome.HasActiveClick)
        {
            earliest = Math.Min(earliest, _metronome.ActiveClickOffTicks);
        }
        nextWakeTicks = Math.Max(nowTicks, earliest);
        return true;
    }

    /// <summary>Enables or disables non-blocking background persistence when practice runs complete.</summary>
    public void SetAsyncPersistence(bool enabled) => _asyncPersistenceEnabled = enabled;
    /// <summary>Blocks until any background run-history or library statistics persistence enqueued by this engine completes.</summary>
    public void FlushPersistence()
    {
        _runHistoryStore?.Flush();
        _libraryService?.Flush();
    }

    /// <summary>Asynchronously waits until any background persistence enqueued by this engine completes.</summary>
    public async Task FlushPersistenceAsync(CancellationToken cancellationToken = default)
    {
        if (_runHistoryStore is not null)
        {
            await _runHistoryStore.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        if (_libraryService is not null)
        {
            await _libraryService.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        TryLog(Stop, "Stopping playback during PracticeEngine.Dispose failed.", isError: false);
        ReleaseTimerResolutionScope();
        (IPracticeOutputScheduler? sched, bool owns) = (_outputScheduler, _ownsOutputScheduler);
        (_outputScheduler, _ownsOutputScheduler) = (null, false);
        if (sched is not null)
        {
            TryLog(() => { sched.CancelPending(); (sched as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking(); }, "Cancelling output scheduler during PracticeEngine.Dispose failed.", isError: false);
            if (owns)
            {
                TryLog(sched.Dispose, "Disposing owned output scheduler during PracticeEngine.Dispose failed.", isError: true);
            }
        }
        TryLog(FlushPersistence, "Flushing persistence during PracticeEngine.Dispose failed.", isError: true);
    }

    /// <summary>Explicitly finalizes the current session into a <see cref="PracticeRunResult"/> and raises <see cref="RunCompleted"/>.</summary>
    public PracticeRunResult? CompleteRun()
    {
        if (_song is null)
        {
            return null;
        }
        SilenceOutputNotes();
        Snapshot.ClearWaitKeys();
        (_wasPausedDuringCountIn, _hasSeekedWhileStopped, _state) = (false, false, PracticeState.Completed);
        ReleaseTimerResolutionScope();
        PracticeRunResult result = BuildAndPersistRunResult();
        SyncSnapshot();
        RunCompleted?.Invoke(result);
        return result;
    }

    /// <summary>Advances the practice engine to <paramref name="nowTicks"/> and updates <see cref="Snapshot"/> with zero heap allocations.</summary>
    public void Update(long nowTicks)
    {
        double deltaMs = _hasUpdated ? _clock.TicksToMilliseconds(Math.Max(0L, nowTicks - _lastUpdateTicks)) : 0.0;
        (_lastUpdateTicks, _hasUpdated) = (nowTicks, true);
        Snapshot.DecayFlashes(deltaMs);
        if (_outputScheduler is null)
        {
            _metronome.UpdateClickNoteOff(_midiOutput, nowTicks);
        }

        int deferred = _drainBuffer.Count, drained = _inputQueue.DrainTo(_drainBuffer, out long resetSeq, out bool qSustain, out int qSustainVal);
        if (resetSeq != _lastInputResetSequence)
        {
            _lastInputResetSequence = resetSeq;
            if (deferred > 0)
            {
                for (int i = 0; i < drained; i++)
                {
                    _drainBuffer[i] = _drainBuffer[deferred + i];
                }
                _drainBuffer.RemoveRange(drained, deferred);
            }
            Snapshot.ClearInputKeys();
            Snapshot.SetSustain(qSustain, qSustainVal);
            Array.Clear(_waitInputNoteOnTicks);
            Array.Clear(_waitInputConsumed);
        }
        if (_drainBuffer.Count > 1)
        {
            InsertionSortByTimestamp(_drainBuffer);
        }
        else if (_drainBuffer.Count == 0)
        {
            Snapshot.SetSustain(qSustain, qSustainVal);
        }

        if (_song is null || _state is PracticeState.Stopped or PracticeState.Paused or PracticeState.Completed)
        {
            for (int i = 0; i < _drainBuffer.Count; i++)
            {
                ApplyPassiveInputEvent(_drainBuffer[i]);
            }
            _drainBuffer.Clear();
            SyncSnapshot();
            return;
        }

        int eventIdx = 0;
        if (_state == PracticeState.CountingIn)
        {
            ProcessCountInPhase(nowTicks, ref eventIdx);
        }
        else if (_state == PracticeState.ReadyCountdown)
        {
            ProcessReadyCountdownPhase(nowTicks, ref eventIdx);
        }
        else if (_state == PracticeState.WaitingForStartKey)
        {
            ProcessWaitingForStartKeyPhase(nowTicks, ref eventIdx);
        }
        if (_state is PracticeState.Playing or PracticeState.WaitingForChord)
        {
            ProcessActivePlaybackPhase(nowTicks, ref eventIdx);
        }
        while (eventIdx < _drainBuffer.Count && _drainBuffer[eventIdx].TimestampTicks <= nowTicks)
        {
            ApplyPassiveInputEvent(_drainBuffer[eventIdx++]);
        }
        RetainUnconsumedEvents(eventIdx);
        ScheduleOutputLookahead(nowTicks);
        SyncSnapshot();
    }

    private MidiInputEvent ConsumeDrainEvent(ref int eventIdx, out bool isDualDup)
    {
        MidiInputEvent evt = _drainBuffer[eventIdx++];
        isDualDup = IsDualLayerNoteOn(evt);
        ApplyPassiveInputEvent(evt, isDualDup);
        return evt;
    }

    private void ProcessReadyCountdownPhase(long nowTicks, ref int eventIdx)
    {
        long deadline = _readyCountdownStartTicks + _readyCountdownDurationTicks;
        while (_state == PracticeState.ReadyCountdown)
        {
            bool hasEvt = eventIdx < _drainBuffer.Count && _drainBuffer[eventIdx].TimestampTicks <= nowTicks;
            if (Math.Max(_readyCountdownStartTicks, hasEvt ? _drainBuffer[eventIdx].TimestampTicks : nowTicks) >= deadline)
            {
                EnterPlayingNow(deadline, true);
                break;
            }
            if (!hasEvt)
            {
                break;
            }
            _ = ConsumeDrainEvent(ref eventIdx, out _);
        }
    }

    private void ProcessWaitingForStartKeyPhase(long nowTicks, ref int eventIdx)
    {
        while (_song is not null && _state == PracticeState.WaitingForStartKey && eventIdx < _drainBuffer.Count && _drainBuffer[eventIdx].TimestampTicks <= nowTicks)
        {
            MidiInputEvent evt = ConsumeDrainEvent(ref eventIdx, out bool dup);
            if (!evt.IsNoteOn || dup || evt.TimestampTicks < _playStartedTicks || !Snapshot.IsWaitTargetKey(evt.NoteNumber))
            {
                continue;
            }
            Snapshot.ClearWaitKeys();
            EnterPlayingNow(evt.TimestampTicks, false);
            if (Math.Abs(_waitStartKeyAnchorMs - _songTimeMs) <= WaitChordToleranceMs)
            {
                double matchedMs = _waitStartKeyAnchorMs;
                ReadOnlySpan<SongNote> notes = _song.NotesSpan;
                for (int i = FindFirstNoteIndexAtOrAfterMs(notes, _waitStartKeyAnchorMs); i < notes.Length; i++)
                {
                    SongNote note = notes[i];
                    if (IsAtOrPastLoopEnd(note.StartTick) || note.StartTimeMs - _waitStartKeyAnchorMs > WaitChordToleranceMs)
                    {
                        break;
                    }
                    if (IsActivePendingNote(i, note) && note.NoteNumber == evt.NoteNumber)
                    {
                        matchedMs = note.StartTimeMs;
                        break;
                    }
                }
                _grader.SetStartChordNoLatencyEndMs(_waitStartKeyAnchorMs + WaitChordToleranceMs);
                GradeAndFlashInputNote(evt, (matchedMs - _anchorSongMs) / _tempoScale, _anchorSongMs, _songTimeMs, ResolveBarNumberAt(_songTimeMs));
            }
            break;
        }
    }

    private void ProcessCountInPhase(long nowTicks, ref int eventIdx)
    {
        double totalMs = _metronome.CountInTotalSongMs;
        while (_state == PracticeState.CountingIn)
        {
            bool hasEvt = eventIdx < _drainBuffer.Count && _drainBuffer[eventIdx].TimestampTicks <= nowTicks;
            long stepTicks = Math.Max(_countInAnchorTicks, hasEvt ? _drainBuffer[eventIdx].TimestampTicks : nowTicks);
            double elapsedMs = ComputeCountInElapsedSongMs(stepTicks);
            while (_state == PracticeState.CountingIn && _metronome.TryGetNextCountInBeat(elapsedMs, out MetronomeBeatEvent beatEvt))
            {
                EmitMetronomeBeat(beatEvt, stepTicks);
            }
            if (_state != PracticeState.CountingIn)
            {
                break;
            }
            if (elapsedMs >= totalMs)
            {
                long playStartTicks = stepTicks - _clock.MillisecondsToTicks((elapsedMs - totalMs) / _tempoScale);
                (_anchorTicks, _anchorSongMs, _songTimeMs, _state) = (playStartTicks, _metronome.CountInTargetSongMs, _metronome.CountInTargetSongMs, PracticeState.Playing);
                ReplayActiveSongSustainAt(_songTimeMs, playStartTicks);
                break;
            }
            if (!hasEvt)
            {
                break;
            }
            MidiInputEvent evt = ConsumeDrainEvent(ref eventIdx, out bool dup);
            if (_mode == PracticeMode.PlayAlong && evt.IsNoteOn && !dup && _song is not null)
            {
                double remRealMs = (totalMs - elapsedMs) / _tempoScale;
                if (remRealMs <= Math.Max(0.0, _grader.Windows.OkMs - _grader.Windows.LatencyOffsetMs))
                {
                    GradeAndFlashInputNote(evt, -remRealMs, _metronome.CountInTargetSongMs, _metronome.CountInTargetSongMs, _metronome.CountInBarNumber);
                }
            }
        }
    }

    private void ProcessActivePlaybackPhase(long nowTicks, ref int eventIdx)
    {
        while (_song is not null && _state is PracticeState.Playing or PracticeState.WaitingForChord)
        {
            bool hasEvt = eventIdx < _drainBuffer.Count && _drainBuffer[eventIdx].TimestampTicks <= nowTicks;
            if (_state == PracticeState.WaitingForChord)
            {
                if (!hasEvt)
                {
                    break;
                }
                HandleEventDuringWait(_drainBuffer[eventIdx++], nowTicks);
                continue;
            }
            long stepTicks = Math.Max(_anchorTicks, hasEvt ? _drainBuffer[eventIdx].TimestampTicks : nowTicks);
            double targetMs = ComputePlayingSongMs(stepTicks);
            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordMs) && targetMs >= chordMs)
            {
                long chordTicks = Math.Min(stepTicks, SongMsToTicks(chordMs));
                AdvancePlayingWindow(chordMs, chordTicks, false, stopBeforeChordBoundary: true);
                if (_state == PracticeState.Playing)
                {
                    EnterWaitState(chordMs, chordTicks);
                    if (_state == PracticeState.WaitingForChord && hasEvt && _drainBuffer[eventIdx].TimestampTicks >= _waitEnteredTicks)
                    {
                        HandleEventDuringWait(_drainBuffer[eventIdx++], nowTicks);
                    }
                }
                continue;
            }

            AdvancePlayingWindow(targetMs, stepTicks, true, hasEvt);
            if (_state != PracticeState.Playing)
            {
                continue;
            }
            if (!hasEvt)
            {
                break;
            }
            MidiInputEvent evt = ConsumeDrainEvent(ref eventIdx, out bool dup);
            if (_state == PracticeState.Playing && _mode == PracticeMode.PlayAlong && evt.IsNoteOn && !dup)
            {
                GradeAndFlashInputNote(evt, _clock.TicksToMilliseconds(evt.TimestampTicks - _anchorTicks), _anchorSongMs, _songTimeMs, ResolveBarNumberAt(_songTimeMs));
            }
        }
    }

    private void GradeAndFlashInputNote(MidiInputEvent evt, double inputRealMs, double anchorSongMs, double songTimeMs, int barNumber)
    {
        if (_hasPendingLoopPass && TryHandleLoopTailCarryoverInput(evt))
        {
            return;
        }
        if (_grader.ProcessNoteOnAtTime(_song!, Snapshot.NoteHands, _hand, evt.NoteNumber, inputRealMs, anchorSongMs, _tempoScale,
            _loop.IsEnabled, _loop.StartTick, _loop.EndTick, barNumber, songTimeMs, ref _graderSearchStartIndex, out int matchedIdx, out NoteGrade grade, out bool wrongNote, Snapshot))
        {
            _waitInputConsumed[evt.NoteNumber] = true;
            Snapshot.SetNoteGrade(matchedIdx, grade);
            Snapshot.TriggerHitFlash(evt.NoteNumber, grade);
        }
        else
        {
            Snapshot.TriggerMissFlash(evt.NoteNumber);
            if (wrongNote)
            {
                Snapshot.RecordWrongNoteMarker(evt.NoteNumber, songTimeMs, barNumber);
            }
        }
    }

    private void AdvancePlayingWindow(double targetSongMs, long targetTicks, bool allowLoopOrCompletion, bool hasPendingEventAtTarget = false, bool stopBeforeChordBoundary = false)
    {
        if (_song is null || _state != PracticeState.Playing)
        {
            return;
        }
        if (allowLoopOrCompletion && _loop.IsEnabled && _loop.DurationMs > 0.0 && targetSongMs >= _loop.EndTimeMs)
        {
            long wrapTicks = targetTicks - _clock.MillisecondsToTicks((targetSongMs - _loop.EndTimeMs) / _tempoScale);
            StepAudioAndGradingTo(_loop.EndTimeMs, wrapTicks, true, false);
            if (_state != PracticeState.Playing)
            {
                return;
            }
            HandleLoopWrap(wrapTicks);
            if (_state != PracticeState.Playing)
            {
                return;
            }
            targetSongMs = ComputePlayingSongMs(targetTicks);
            if (targetSongMs >= _loop.EndTimeMs)
            {
                (_anchorTicks, _anchorSongMs, targetSongMs) = (targetTicks, _loop.StartTimeMs, _loop.StartTimeMs);
            }
            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double nextChordMs) && targetSongMs >= nextChordMs)
            {
                long chordTicks = Math.Min(targetTicks, SongMsToTicks(nextChordMs));
                StepAudioAndGradingTo(nextChordMs, chordTicks, false, true);
                if (_state == PracticeState.Playing)
                {
                    EnterWaitState(nextChordMs, chordTicks);
                }
                return;
            }
        }
        else if (allowLoopOrCompletion && !_loop.IsEnabled)
        {
            double completionMs = ComputeCompletionSongMs();
            if (hasPendingEventAtTarget ? targetSongMs > completionMs + 1e-9 : targetSongMs >= completionMs)
            {
                StepAudioAndGradingTo(_song.DurationMs, targetTicks, true, false);
                if (_state == PracticeState.Playing)
                {
                    CompleteSongNaturally();
                }
                return;
            }
        }
        StepAudioAndGradingTo(targetSongMs, targetTicks, false, stopBeforeChordBoundary);
    }

    private void StepAudioAndGradingTo(double songTimeMs, long currentTicks, bool isEndBoundary, bool stopBeforeChordBoundary = false)
    {
        if (_song is null || _state != PracticeState.Playing)
        {
            return;
        }
        _songTimeMs = songTimeMs;
        if (_hasPendingLoopPass && _clock.TicksToMilliseconds(Math.Max(0L, currentTicks - _loopTailWrapTicks)) > _loopTailMaxExpiryRealMs + 1e-6)
        {
            FinalizePendingLoopPass();
            if (_state != PracticeState.Playing)
            {
                return;
            }
        }
        FlushExpiredSlots(_activeOutput, songTimeMs, false);

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        while (_autoPlayCursor < notes.Length)
        {
            SongNote note = notes[_autoPlayCursor];
            if (IsAtOrPastLoopEnd(note.StartTick)
                || (isEndBoundary && _loop.IsEnabled && note.StartTimeMs >= _loop.EndTimeMs - 1e-6)
                || (stopBeforeChordBoundary ? note.StartTimeMs >= songTimeMs - 1e-6 : note.StartTimeMs > songTimeMs + 1e-6))
            {
                break;
            }
            int idx = _autoPlayCursor++;
            double endMs = Math.Max(note.EndTimeMs, note.StartTimeMs + MinStaccatoOutputMs);
            if (!isEndBoundary && endMs > songTimeMs && !IsBeforeLoopStart(note.StartTick) && HandSplitter.ShouldAutoPlay(noteHands[idx], _mode, _hand, _autoPlayInactiveHand))
            {
                DispatchAutoPlayNoteOn(note.Channel, note.NoteNumber, note.Velocity, endMs);
            }
        }

        ReadOnlySpan<SongControlChange> ccs = _song.ControlChangesSpan;
        bool dispatchCc = ShouldDispatchSongControlChanges();
        while (_controlChangeCursor < ccs.Length)
        {
            SongControlChange cc = ccs[_controlChangeCursor];
            if (IsAtOrPastLoopEnd(cc.Tick)
                || (isEndBoundary && _loop.IsEnabled && cc.TimeMs >= _loop.EndTimeMs - 1e-6)
                || (stopBeforeChordBoundary ? cc.TimeMs >= songTimeMs - 1e-6 : cc.TimeMs > songTimeMs + 1e-6))
            {
                break;
            }
            _controlChangeCursor++;
            if (!isEndBoundary && dispatchCc && cc.Controller == 64 && !IsBeforeLoopStart(cc.Tick))
            {
                int ch = cc.Channel & 0x0F, val = cc.Value & 0x7F;
                if (_outputScheduler is null)
                {
                    _midiOutput?.SendControlChange(ch, 64, val);
                }
                _usedOutputChannelMask |= (ushort)(1 << ch);
                _activeSustainOutputChannelMask = val >= 64 ? (ushort)(_activeSustainOutputChannelMask | (1 << ch)) : (ushort)(_activeSustainOutputChannelMask & ~(1 << ch));
            }
        }

        while (_state == PracticeState.Playing && _metronome.TryGetNextPlaybackBeat(songTimeMs, _loop.IsEnabled, _loop.EndTimeMs, out MetronomeBeatEvent beatEvt))
        {
            if (_metronomeEnabled)
            {
                EmitMetronomeBeat(beatEvt, currentTicks);
            }
            else
            {
                _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            }
        }
        if (_state == PracticeState.Playing && _mode == PracticeMode.PlayAlong)
        {
            double nowRealMs = _clock.TicksToMilliseconds(Math.Max(0L, currentTicks - _anchorTicks));
            while (_grader.TryExpireNextMissedNote(_song, noteHands, _hand, nowRealMs, _anchorSongMs, _tempoScale, _loop.IsEnabled, _loop.StartTick, _loop.EndTick, ref _graderSearchStartIndex, out int expIdx, out int expPitch))
            {
                Snapshot.SetNoteGrade(expIdx, NoteGrade.Miss);
                Snapshot.TriggerMissFlash(expPitch);
            }
        }
    }

    private void HandleLoopWrap(long wrapTicks)
    {
        if (_song is null)
        {
            return;
        }
        if (_hasPendingLoopPass)
        {
            FinalizePendingLoopPass();
        }

        if (_mode == PracticeMode.PlayAlong)
        {
            ReadOnlySpan<SongNote> notes = _song.NotesSpan;
            ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
            ReadOnlySpan<BarMarker> bars = _song.BarsSpan;
            int tailCount = 0;
            double maxExpiryRealMs = 0.0;
            int count = Math.Min(_grader.NoteGrades.Length, notes.Length);
            for (int i = Math.Max(0, _graderSearchStartIndex); i < count; i++)
            {
                SongNote note = notes[i];
                if (note.StartTick >= _loop.EndTick)
                {
                    break;
                }
                if (note.StartTick < _loop.StartTick || !IsActivePendingNote(i, note))
                {
                    continue;
                }
                double lat = note.StartTimeMs <= _grader.StartChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                double targetFromWrapRealMs = (note.StartTimeMs - _loop.EndTimeMs) / _tempoScale;
                double expiryFromWrapRealMs = targetFromWrapRealMs + _grader.Windows.OkMs + lat;
                int barNum = NoteGrader.FindBarNumberForTick(bars, note.StartTick);
                if (expiryFromWrapRealMs > 1e-6 && tailCount < MaxLoopTailCarryoverSlots)
                {
                    _loopTailCarryover[tailCount++] = new LoopTailCarryoverNote(note.NoteNumber, targetFromWrapRealMs, lat, expiryFromWrapRealMs, barNum, false);
                    maxExpiryRealMs = Math.Max(maxExpiryRealMs, expiryFromWrapRealMs);
                }
                else
                {
                    _grader.ExpireSinglePendingAsMiss(i, barNum, note.StartTimeMs, Snapshot);
                }
            }

            if (tailCount > 0)
            {
                _loopTailCarryoverCount = tailCount;
                _loopTailPendingRemaining = tailCount;
                _loopTailWrapTicks = wrapTicks;
                _loopTailMaxExpiryRealMs = maxExpiryRealMs;
                _hasPendingLoopPass = true;
                _pendingLoopPassLoop = _loop;
                _pendingLoopPassPerfect = _grader.PerfectCount;
                _pendingLoopPassGood = _grader.GoodCount;
                _pendingLoopPassOk = _grader.OkCount;
                _pendingLoopPassMiss = _grader.MissCount;
                _pendingLoopPassWrong = _grader.WrongNoteCount;
                _pendingLoopPassCombo = _grader.Combo;
                _pendingLoopPassMaxCombo = _grader.MaxCombo;
                _pendingLoopPassTempo = _tempoPercent;
                _pendingLoopPassBarCount = _grader.CopyBarMistakesTo(_pendingLoopPassBarMistakes);

                SilenceOutputNotes();
                ResetRunState(_loop.StartTimeMs);
                (_anchorSongMs, _anchorTicks) = (_loop.StartTimeMs, wrapTicks);
                ReplayActiveSongSustainAt(_loop.StartTimeMs, wrapTicks);
                return;
            }
        }
        else if (_mode != PracticeMode.Listen)
        {
            _grader.ExpireRemainingPendingAsMiss(_song, Snapshot.NoteHands, _hand, true, _loop.StartTick, _loop.EndTick, Snapshot);
        }

        SilenceOutputNotes();
        PracticeRunResult pass = BuildAndPersistRunResult();
        if (_mode == PracticeMode.PlayAlong && pass.TotalExpectedNotes > 0 && _speedTrainer.EvaluatePass(pass.AccuracyPercent, pass.TotalExpectedNotes, _tempoPercent, out int nextTempo))
        {
            (_tempoPercent, _tempoScale) = (nextTempo, nextTempo / 100.0);
        }
        ResetRunState(_loop.StartTimeMs);
        (_anchorSongMs, _anchorTicks) = (_loop.StartTimeMs, wrapTicks);
        ReplayActiveSongSustainAt(_loop.StartTimeMs, wrapTicks);
        LoopPassCompleted?.Invoke(pass);
        RunCompleted?.Invoke(pass);
    }

    private bool TryHandleLoopTailCarryoverInput(MidiInputEvent evt)
    {
        double elapsedSinceWrapMs = _clock.TicksToMilliseconds(evt.TimestampTicks - _loopTailWrapTicks);
        int matchedSlot = -1;
        double matchedDelta = 0.0;
        for (int i = 0; i < _loopTailCarryoverCount; i++)
        {
            ref LoopTailCarryoverNote slot = ref _loopTailCarryover[i];
            if (slot.Consumed)
            {
                continue;
            }
            if (elapsedSinceWrapMs > slot.ExpiryRealOffsetFromWrapMs + 1e-6)
            {
                slot.Consumed = true;
                _loopTailPendingRemaining--;
                _pendingLoopPassMiss++;
                _pendingLoopPassCombo = 0;
                IncrementPendingLoopBarMistake(slot.BarNumber);
                continue;
            }
            if (matchedSlot < 0 && slot.NoteNumber == evt.NoteNumber)
            {
                double delta = NoteGrader.ComputeDeltaRealMs(elapsedSinceWrapMs, slot.TargetRealOffsetFromWrapMs, slot.LatencyOffsetMs);
                if (Math.Abs(delta) <= _grader.Windows.OkMs)
                {
                    matchedSlot = i;
                    matchedDelta = delta;
                }
            }
        }

        if (matchedSlot >= 0)
        {
            _loopTailCarryover[matchedSlot].Consumed = true;
            _loopTailPendingRemaining--;
            NoteGrade grade = _grader.EvaluateDelta(matchedDelta);
            switch (grade)
            {
                case NoteGrade.Perfect:
                    _pendingLoopPassPerfect++;
                    break;
                case NoteGrade.Good:
                    _pendingLoopPassGood++;
                    break;
                case NoteGrade.OK:
                    _pendingLoopPassOk++;
                    break;
                default:
                    _pendingLoopPassMiss++;
                    IncrementPendingLoopBarMistake(_loopTailCarryover[matchedSlot].BarNumber);
                    break;
            }
            if (grade is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK)
            {
                _pendingLoopPassCombo++;
                _pendingLoopPassMaxCombo = Math.Max(_pendingLoopPassMaxCombo, _pendingLoopPassCombo);
                Snapshot.TriggerHitFlash(evt.NoteNumber, grade);
            }
            else
            {
                _pendingLoopPassCombo = 0;
                Snapshot.TriggerMissFlash(evt.NoteNumber);
            }
            _waitInputConsumed[evt.NoteNumber] = true;
            if (_loopTailPendingRemaining <= 0)
            {
                FinalizePendingLoopPass();
            }
            return true;
        }

        if (_loopTailPendingRemaining <= 0)
        {
            FinalizePendingLoopPass();
        }
        return false;
    }

    private void FinalizePendingLoopPass()
    {
        if (!_hasPendingLoopPass || _song is null)
        {
            ClearLoopTailCarryover();
            return;
        }
        for (int i = 0; i < _loopTailCarryoverCount; i++)
        {
            ref LoopTailCarryoverNote slot = ref _loopTailCarryover[i];
            if (!slot.Consumed)
            {
                slot.Consumed = true;
                _pendingLoopPassMiss++;
                _pendingLoopPassCombo = 0;
                IncrementPendingLoopBarMistake(slot.BarNumber);
            }
        }
        int totalExpected = _pendingLoopPassPerfect + _pendingLoopPassGood + _pendingLoopPassOk + _pendingLoopPassMiss;
        double accuracy = NoteGrader.ComputeAccuracyPercent(_pendingLoopPassPerfect, _pendingLoopPassGood, _pendingLoopPassOk, _pendingLoopPassMiss, _pendingLoopPassWrong);
        var mistakes = new Dictionary<int, int>();
        for (int b = 1; b < _pendingLoopPassBarCount && b < _pendingLoopPassBarMistakes.Length; b++)
        {
            if (_pendingLoopPassBarMistakes[b] > 0)
            {
                mistakes[b] = _pendingLoopPassBarMistakes[b];
            }
        }
        var pass = new PracticeRunResult(
            Guid.NewGuid().ToString("N"),
            _song.Id,
            _song.Title,
            DateTime.UtcNow,
            PracticeMode.PlayAlong,
            _hand,
            _pendingLoopPassLoop.IsEnabled,
            _pendingLoopPassLoop.IsEnabled ? _pendingLoopPassLoop.StartBar : null,
            _pendingLoopPassLoop.IsEnabled ? _pendingLoopPassLoop.EndBar : null,
            _pendingLoopPassTempo,
            accuracy,
            totalExpected,
            _pendingLoopPassPerfect,
            _pendingLoopPassGood,
            _pendingLoopPassOk,
            _pendingLoopPassMiss,
            _pendingLoopPassWrong,
            _pendingLoopPassMaxCombo,
            mistakes);

        ClearLoopTailCarryover();
        PersistRunResult(pass);
        if (_mode == PracticeMode.PlayAlong && pass.TotalExpectedNotes > 0 && _speedTrainer.EvaluatePass(pass.AccuracyPercent, pass.TotalExpectedNotes, _tempoPercent, out int nextTempo))
        {
            SetTempoPercent(nextTempo);
        }
        LoopPassCompleted?.Invoke(pass);
        RunCompleted?.Invoke(pass);
    }

    private void IncrementPendingLoopBarMistake(int barNumber)
    {
        if (barNumber > 0 && barNumber < _pendingLoopPassBarMistakes.Length)
        {
            _pendingLoopPassBarMistakes[barNumber]++;
            _pendingLoopPassBarCount = Math.Max(_pendingLoopPassBarCount, barNumber + 1);
        }
    }

    private void ClearLoopTailCarryover()
    {
        _hasPendingLoopPass = false;
        _loopTailCarryoverCount = 0;
        _loopTailPendingRemaining = 0;
        _loopTailMaxExpiryRealMs = 0.0;
    }

    private void CompleteSongNaturally()
    {
        if (_song is null)
        {
            return;
        }
        if (_mode != PracticeMode.Listen)
        {
            _grader.ExpireRemainingPendingAsMiss(_song, Snapshot.NoteHands, _hand, false, 0L, 0L, Snapshot);
        }
        SilenceOutputNotes();
        (_songTimeMs, _state) = (_song.DurationMs, PracticeState.Completed);
        ReleaseTimerResolutionScope();
        PracticeRunResult result = BuildAndPersistRunResult();
        SyncSnapshot();
        RunCompleted?.Invoke(result);
    }

    private PracticeRunResult BuildAndPersistRunResult()
    {
        PracticeRunResult result = _grader.BuildResult(_song!, _mode, _hand, _loop, _tempoPercent, DateTime.UtcNow);
        PersistRunResult(result);
        return result;
    }

    private void PersistRunResult(PracticeRunResult result)
    {
        Snapshot.SetLastRunResult(_lastRunResult = result);
        if (result.Mode != PracticeMode.Listen && result.TotalExpectedNotes > 0)
        {
            bool updateLib = _runHistoryStore is null || !_runHistoryStore.HasLibraryService;
            if (_asyncPersistenceEnabled)
            {
                _runHistoryStore?.EnqueueRecordRun(result);
                if (updateLib)
                {
                    _libraryService?.EnqueueUpdatePracticeStats(result.SongId, result.CompletedUtc, result.AccuracyPercent);
                }
            }
            else
            {
                _runHistoryStore?.RecordRun(result);
                if (updateLib)
                {
                    _libraryService?.UpdatePracticeStats(result.SongId, result.CompletedUtc, result.AccuracyPercent);
                }
            }
        }
    }

    private bool TryFindNextWaitChord(out double chordAnchorMs)
    {
        if (_song is not null)
        {
            ReadOnlySpan<SongNote> notes = _song.NotesSpan;
            for (int i = Math.Max(0, _waitMinNoteIndex); i < notes.Length; i++)
            {
                SongNote n = notes[i];
                if (IsAtOrPastLoopEnd(n.StartTick))
                {
                    break;
                }
                if (n.StartTimeMs >= _songTimeMs - 1e-6 && !IsBeforeLoopStart(n.StartTick) && _grader.NoteGrades[i] == NoteGrade.Pending && HandSplitter.IsHandActive(Snapshot.NoteHands[i], _hand))
                {
                    chordAnchorMs = n.StartTimeMs;
                    return true;
                }
            }
        }
        chordAnchorMs = 0.0;
        return false;
    }

    private void EnterWaitState(double chordAnchorMs, long chordReachTicks)
    {
        if (_song is null)
        {
            return;
        }
        Snapshot.ClearWaitKeys();
        _waitChordNoteCount = 0;
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        int distinct = 0;
        double latestMs = chordAnchorMs;
        for (int i = Math.Max(0, _waitMinNoteIndex); i < notes.Length; i++)
        {
            SongNote n = notes[i];
            if (IsAtOrPastLoopEnd(n.StartTick) || n.StartTimeMs - chordAnchorMs > WaitChordToleranceMs)
            {
                break;
            }
            if (n.StartTimeMs < chordAnchorMs - 1e-6 || IsBeforeLoopStart(n.StartTick) || _grader.NoteGrades[i] != NoteGrade.Pending || !HandSplitter.IsHandActive(Snapshot.NoteHands[i], _hand))
            {
                continue;
            }
            if (_waitChordNoteCount < _waitChordNoteIndices.Length)
            {
                _waitChordNoteIndices[_waitChordNoteCount++] = i;
            }
            latestMs = Math.Max(latestMs, n.StartTimeMs);
            if (!Snapshot.IsWaitTargetKey(n.NoteNumber))
            {
                Snapshot.SetWaitTargetKey(n.NoteNumber, true);
                distinct++;
            }
        }

        (_waitChordAnchorMs, _songTimeMs, _waitChordLatestOnsetMs, _waitChordTotalDistinctPitches, _waitEnteredTicks, _state) = (chordAnchorMs, chordAnchorMs, latestMs, distinct, chordReachTicks, PracticeState.WaitingForChord);
        Snapshot.SetWaitChordState(chordAnchorMs, distinct);

        long anticipation = _clock.MillisecondsToTicks(WaitAnticipationMs);
        for (int k = 0; k < _waitChordNoteCount; k++)
        {
            int pitch = notes[_waitChordNoteIndices[k]].NoteNumber;
            long pressed = _waitInputNoteOnTicks[pitch];
            if (Snapshot.IsWaitTargetKey(pitch) && !Snapshot.IsWaitSatisfiedKey(pitch) && Snapshot.ActiveInputKeys[pitch] && !_waitInputConsumed[pitch]
                && pressed >= _playStartedTicks && pressed <= chordReachTicks && (chordReachTicks - pressed) <= anticipation)
            {
                SatisfyWaitPitch(notes, pitch, k);
            }
        }
        if (distinct > 0 && Snapshot.WaitRemainingPitchCount == 0)
        {
            CompleteWaitChordAndResumePlaying(chordAnchorMs, chordReachTicks);
        }
    }

    private void HandleEventDuringWait(MidiInputEvent evt, long nowTicks)
    {
        if (_song is null)
        {
            return;
        }
        bool dup = IsDualLayerNoteOn(evt);
        ApplyPassiveInputEvent(evt, dup);
        if (evt.TimestampTicks < _waitEnteredTicks)
        {
            return;
        }
        int pitch = evt.NoteNumber;
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        if (evt.IsSustain && !evt.IsSustainPressed && _waitChordTotalDistinctPitches > 1)
        {
            for (int k = 0; k < _waitChordNoteCount; k++)
            {
                int cp = notes[_waitChordNoteIndices[k]].NoteNumber;
                if (Snapshot.IsWaitTargetKey(cp) && Snapshot.IsWaitSatisfiedKey(cp) && !Snapshot.ActiveInputKeys[cp] && ShouldEnforceSimultaneousHold(notes, cp))
                {
                    RevertWaitSatisfiedPitch(notes, cp);
                }
            }
            return;
        }
        if (evt.IsNoteOff)
        {
            if (_waitChordTotalDistinctPitches > 1 && !Snapshot.IsSustainPressed && Snapshot.IsWaitTargetKey(pitch) && Snapshot.IsWaitSatisfiedKey(pitch) && !Snapshot.ActiveInputKeys[pitch] && ShouldEnforceSimultaneousHold(notes, pitch))
            {
                RevertWaitSatisfiedPitch(notes, pitch);
            }
            return;
        }
        if (!evt.IsNoteOn || dup)
        {
            return;
        }
        if (Snapshot.IsWaitTargetKey(pitch))
        {
            if (Snapshot.IsWaitSatisfiedKey(pitch))
            {
                _waitInputConsumed[pitch] = true;
                return;
            }
            SatisfyWaitPitch(notes, pitch, 0);
            if (Snapshot.WaitRemainingPitchCount == 0)
            {
                CompleteWaitChordAndResumePlaying(_waitChordAnchorMs, Math.Clamp(evt.TimestampTicks, _waitEnteredTicks, Math.Max(_waitEnteredTicks, nowTicks)));
            }
        }
        else
        {
            int bar = ResolveBarNumberAt(_waitChordAnchorMs);
            _grader.RecordWrongNoteAt(bar, _waitChordAnchorMs);
            Snapshot.TriggerMissFlash(pitch);
            Snapshot.RecordWrongNoteMarker(pitch, _waitChordAnchorMs, bar);
        }
    }

    private void RevertWaitSatisfiedPitch(ReadOnlySpan<SongNote> notes, int pitch)
    {
        Snapshot.SetWaitSatisfiedKey(pitch, false);
        Snapshot.SetWaitRemainingPitchCount(Snapshot.WaitRemainingPitchCount + 1);
        _waitInputConsumed[pitch] = false;
        for (int k = 0; k < _waitChordNoteCount; k++)
        {
            int idx = _waitChordNoteIndices[k];
            if (notes[idx].NoteNumber == pitch)
            {
                _grader.RevertWaitModeHit(idx);
                Snapshot.SetNoteGrade(idx, NoteGrade.Pending);
            }
        }
    }

    private void SatisfyWaitPitch(ReadOnlySpan<SongNote> notes, int pitch, int startSlot)
    {
        Snapshot.SetWaitSatisfiedKey(pitch, true);
        Snapshot.SetWaitRemainingPitchCount(Math.Max(0, Snapshot.WaitRemainingPitchCount - 1));
        _waitInputConsumed[pitch] = true;
        bool absorbedUnison = false;
        for (int j = startSlot; j < _waitChordNoteCount; j++)
        {
            int idx = _waitChordNoteIndices[j];
            if (notes[idx].NoteNumber == pitch && _grader.NoteGrades[idx] == NoteGrade.Pending)
            {
                _grader.RecordWaitModeHit(idx, notes[idx].StartTimeMs, absorbedUnison);
                Snapshot.SetNoteGrade(idx, NoteGrade.Perfect);
                absorbedUnison = true;
            }
        }
        Snapshot.TriggerHitFlash(pitch, NoteGrade.Perfect);
    }

    private bool ShouldEnforceSimultaneousHold(ReadOnlySpan<SongNote> notes, int pitch)
    {
        double maxEnd = double.NegativeInfinity;
        for (int k = 0; k < _waitChordNoteCount; k++)
        {
            if (notes[_waitChordNoteIndices[k]] is var n && n.NoteNumber == pitch && n.EndTimeMs > maxEnd)
            {
                maxEnd = n.EndTimeMs;
            }
        }
        return maxEnd >= _waitChordLatestOnsetMs - 1e-6;
    }

    private void CompleteWaitChordAndResumePlaying(double chordAnchorMs, long resumeAnchorTicks)
    {
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        while (_waitMinNoteIndex < notes.Length)
        {
            SongNote c = notes[_waitMinNoteIndex];
            if (_grader.NoteGrades[_waitMinNoteIndex] == NoteGrade.Pending && c.StartTimeMs >= chordAnchorMs - 1e-6
                && (c.StartTimeMs > chordAnchorMs + 1e-6 || HandSplitter.IsHandActive(Snapshot.NoteHands[_waitMinNoteIndex], _hand)) && !IsBeforeLoopStart(c.StartTick))
            {
                break;
            }
            _waitMinNoteIndex++;
        }
        Snapshot.ClearWaitKeys();
        (_waitChordNoteCount, _waitChordTotalDistinctPitches, _state, _anchorSongMs, _songTimeMs, _anchorTicks) = (0, 0, PracticeState.Playing, chordAnchorMs, chordAnchorMs, resumeAnchorTicks);

        // Dispatch chord-coincident accompaniment CC64 and notes immediately on satisfaction so visuals and audio stay synchronized (including staccato notes).
        DispatchWaitChordAccompanimentAt(chordAnchorMs, resumeAnchorTicks);
    }

    private void DispatchWaitChordAccompanimentAt(double chordAnchorMs, long resumeAnchorTicks)
    {
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongControlChange> ccs = _song.ControlChangesSpan;
        bool dispatchCc = ShouldDispatchSongControlChanges();
        while (_controlChangeCursor < ccs.Length)
        {
            SongControlChange cc = ccs[_controlChangeCursor];
            if (IsAtOrPastLoopEnd(cc.Tick) || cc.TimeMs > chordAnchorMs + 1e-6)
            {
                break;
            }
            _controlChangeCursor++;
            if (dispatchCc && cc.Controller == 64 && !IsBeforeLoopStart(cc.Tick))
            {
                int ch = cc.Channel & 0x0F, val = cc.Value & 0x7F;
                if (_outputScheduler is not null)
                {
                    _outputScheduler.ScheduleControlChange(resumeAnchorTicks, ch, 64, val, _outputGeneration);
                }
                else
                {
                    _midiOutput?.SendControlChange(ch, 64, val);
                }
                _usedOutputChannelMask |= (ushort)(1 << ch);
                _activeSustainOutputChannelMask = val >= 64 ? (ushort)(_activeSustainOutputChannelMask | (1 << ch)) : (ushort)(_activeSustainOutputChannelMask & ~(1 << ch));
            }
        }
        _scheduledControlChangeCursor = Math.Max(_scheduledControlChangeCursor, _controlChangeCursor);

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> hands = Snapshot.NoteHands;
        while (_autoPlayCursor < notes.Length)
        {
            SongNote note = notes[_autoPlayCursor];
            if (IsAtOrPastLoopEnd(note.StartTick) || note.StartTimeMs > chordAnchorMs + 1e-6)
            {
                break;
            }
            int idx = _autoPlayCursor++;
            if (IsBeforeLoopStart(note.StartTick) || !HandSplitter.ShouldAutoPlay(hands[idx], _mode, _hand, _autoPlayInactiveHand))
            {
                continue;
            }
            double endMs = Math.Max(note.EndTimeMs, chordAnchorMs + MinStaccatoOutputMs);
            if (_outputScheduler is not null)
            {
                int ch = note.Channel & 0x0F, pitch = note.NoteNumber & 0x7F, vel = Math.Clamp(note.Velocity, 1, 127);
                _usedOutputChannelMask |= (ushort)(1 << ch);
                FlushExpiredSlots(_scheduledOutput, chordAnchorMs, true);
                if (_scheduledOutput.ChannelRefCount[(ch << 7) | pitch] > 0)
                {
                    _outputScheduler.ScheduleNoteOff(resumeAnchorTicks, ch, pitch, _outputGeneration);
                }
                if (_outputScheduler is StopwatchOutputScheduler sw)
                {
                    sw.ScheduleNoteOn(resumeAnchorTicks, ch, pitch, vel, _outputGeneration, idx);
                }
                else
                {
                    _outputScheduler.ScheduleNoteOn(resumeAnchorTicks, ch, pitch, vel, _outputGeneration);
                }
                AddOutputSlot(_scheduledOutput, ch, pitch, endMs, true);
                Snapshot.SetPlaybackKey(pitch, true);
                AddOutputSlot(_activeOutput, ch, pitch, endMs, false);
            }
            else
            {
                DispatchAutoPlayNoteOn(note.Channel, note.NoteNumber, note.Velocity, endMs);
            }
        }
        _scheduledAutoPlayCursor = Math.Max(_scheduledAutoPlayCursor, _autoPlayCursor);
    }

    private void AdvanceCursorsForHandFilterChange()
    {
        if (_song is null || _state is not (PracticeState.Playing or PracticeState.WaitingForChord or PracticeState.Paused))
        {
            return;
        }
        if (_state == PracticeState.Playing)
        {
            long now = _clock.NowTicks;
            (_songTimeMs, _anchorSongMs, _anchorTicks) = (ComputePlayingSongMs(now), ComputePlayingSongMs(now), now);
        }
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs);
        if (_state == PracticeState.Playing)
        {
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = Math.Max(_autoPlayCursor, firstIdx);
            _controlChangeCursor = _scheduledControlChangeCursor = Math.Max(_controlChangeCursor, FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, _songTimeMs));
            _metronome.AdvancePlaybackCursor(_songTimeMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
        }
        double lateWin = (_grader.Windows.OkMs + _grader.Windows.LatencyOffsetMs) * _tempoScale;
        int graderStart = _mode == PracticeMode.PlayAlong && lateWin < 0.0 ? FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs - lateWin) : firstIdx;
        (_waitMinNoteIndex, _graderSearchStartIndex) = (Math.Max(_waitMinNoteIndex, firstIdx), graderStart);
        _grader.ClearSkippedNotesFrom(graderStart);
        _grader.MarkPendingNotesSkippedBefore(graderStart);
    }

    private void HandleHandChangeDuringWait()
    {
        if (_song is null)
        {
            return;
        }
        if (_state == PracticeState.WaitingForChord)
        {
            EnterWaitState(_waitChordAnchorMs, _waitEnteredTicks);
            if (_state == PracticeState.WaitingForChord && Snapshot.WaitRemainingPitchCount == 0)
            {
                CompleteWaitChordAndResumePlaying(_waitChordAnchorMs, _clock.NowTicks);
            }
        }
        else if (_state == PracticeState.WaitingForStartKey && !TryEnterWaitingForStartKey(_songTimeMs))
        {
            Snapshot.ClearWaitKeys();
            (_anchorSongMs, _anchorTicks, _state) = (_songTimeMs, _clock.NowTicks, PracticeState.Playing);
        }
    }

    private void BeginPlaybackFromStartPosition(double startMs, long nowTicks)
    {
        if (_song is null)
        {
            return;
        }
        if (_countInEnabled)
        {
            (_outputScheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
            PrepareCountInState(startMs, nowTicks);
            _state = PracticeState.CountingIn;
        }
        else if (_mode == PracticeMode.PlayAlong)
        {
            BeginPlayAlongReadinessOrPlaying(startMs, nowTicks);
        }
        else
        {
            (_anchorSongMs, _songTimeMs, _anchorTicks, _state) = (startMs, startMs, nowTicks, PracticeState.Playing);
            ReplayActiveSongSustainAt(startMs, nowTicks);
        }
    }

    private void BeginPlayAlongReadinessOrPlaying(double targetSongMs, long nowTicks)
    {
        _grader.ClearStartChordNoLatency();
        _songTimeMs = _anchorSongMs = targetSongMs;
        ResetScheduledCursors(targetSongMs);
        if (_playModeStartReadiness == PlayModeStartReadiness.Countdown)
        {
            Snapshot.ClearWaitKeys();
            if (_playModeCountdownSeconds <= 0)
            {
                (_anchorTicks, _state) = (nowTicks, PracticeState.Playing);
                ReplayActiveSongSustainAt(targetSongMs, nowTicks);
            }
            else
            {
                (_readyCountdownStartTicks, _readyCountdownDurationTicks, _state) = (nowTicks, _clock.MillisecondsToTicks(_playModeCountdownSeconds * 1000.0), PracticeState.ReadyCountdown);
            }
        }
        else if (!TryEnterWaitingForStartKey(targetSongMs))
        {
            Snapshot.ClearWaitKeys();
            (_anchorTicks, _state) = (nowTicks, PracticeState.Playing);
            ReplayActiveSongSustainAt(targetSongMs, nowTicks);
        }
    }

    private bool TryEnterWaitingForStartKey(double targetSongMs)
    {
        if (_song is null)
        {
            return false;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        int firstIdx = -1;
        double firstMs = 0.0;
        for (int i = FindFirstNoteIndexAtOrAfterMs(notes, targetSongMs); i < notes.Length; i++)
        {
            SongNote n = notes[i];
            if (IsAtOrPastLoopEnd(n.StartTick))
            {
                break;
            }
            if (n.StartTimeMs >= targetSongMs - 1e-6 && IsActivePendingNote(i, n))
            {
                (firstIdx, firstMs) = (i, n.StartTimeMs);
                break;
            }
        }
        if (firstIdx < 0)
        {
            return false;
        }
        Snapshot.ClearWaitKeys();
        int distinct = 0, singlePitch = -1;
        for (int i = firstIdx; i < notes.Length; i++)
        {
            SongNote n = notes[i];
            if (IsAtOrPastLoopEnd(n.StartTick) || n.StartTimeMs - firstMs > WaitChordToleranceMs)
            {
                break;
            }
            if (IsActivePendingNote(i, n) && !Snapshot.IsWaitTargetKey(n.NoteNumber))
            {
                Snapshot.SetWaitTargetKey(n.NoteNumber, true);
                singlePitch = ++distinct == 1 ? n.NoteNumber : -1;
            }
        }
        if (distinct == 0)
        {
            return false;
        }
        (_waitStartKeyAnchorMs, _state) = (firstMs, PracticeState.WaitingForStartKey);
        Snapshot.SetWaitStartKeyState(firstMs, singlePitch, distinct);
        return true;
    }

    private void RewindPlayAlongToPausePosition(double pauseSongMs)
    {
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> hands = Snapshot.NoteHands;
        int lo = 0, hi = notes.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (notes[mid].StartTimeMs <= pauseSongMs + 1e-6)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        int lastActive = -1, earliestUnexpiredPending = -1;
        double maxPendingLookbackMs = Math.Max(0.0, _grader.Windows.OkMs + Math.Max(0.0, _grader.Windows.LatencyOffsetMs)) * _tempoScale + WaitChordToleranceMs;
        for (int i = lo - 1; i >= 0; i--)
        {
            SongNote n = notes[i];
            if (_loop.IsEnabled && (n.StartTick < _loop.StartTick || n.StartTimeMs < _loop.StartTimeMs - 1e-6))
            {
                break;
            }
            if ((_loop.IsEnabled && n.StartTick >= _loop.EndTick) || !HandSplitter.IsHandActive(hands[i], _hand))
            {
                continue;
            }
            double distMs = pauseSongMs - n.StartTimeMs;
            if (lastActive < 0 && distMs <= MaxPauseRewindRestMs)
            {
                lastActive = i;
            }
            if (distMs <= maxPendingLookbackMs)
            {
                if (_grader.NoteGrades[i] == NoteGrade.Pending && !_grader.IsNoteSkipped(i))
                {
                    double lat = n.StartTimeMs <= _grader.StartChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                    if ((pauseSongMs - n.StartTimeMs) / _tempoScale - lat <= _grader.Windows.OkMs + 1e-6)
                    {
                        earliestUnexpiredPending = i;
                    }
                }
            }
            else if (lastActive >= 0 || distMs > MaxPauseRewindRestMs)
            {
                break;
            }
        }
        int rewindAnchorIdx = earliestUnexpiredPending >= 0
            ? (lastActive >= 0 ? Math.Min(lastActive, earliestUnexpiredPending) : earliestUnexpiredPending)
            : lastActive;
        double rewindMs = pauseSongMs;
        if (rewindAnchorIdx >= 0)
        {
            double anchorMs = notes[rewindAnchorIdx].StartTimeMs, chordStart = anchorMs;
            for (int j = rewindAnchorIdx - 1; j >= 0; j--)
            {
                SongNote c = notes[j];
                if (IsBeforeLoopStart(c.StartTick) || anchorMs - c.StartTimeMs > WaitChordToleranceMs)
                {
                    break;
                }
                if (HandSplitter.IsHandActive(hands[j], _hand))
                {
                    chordStart = c.StartTimeMs;
                }
            }
            (rewindMs, _currentBarIndex) = (Math.Max(GetStartPositionMs(), chordStart), 0);
        }
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(notes, rewindMs);
        PositionPlayheadAt(rewindMs, firstIdx, _anchorTicks);
        _grader.RewindFrom(firstIdx, rewindMs, _song, Snapshot);
        Snapshot.TruncateWrongNoteMarkersFrom(rewindMs);
        Snapshot.ClearTransientFeedback();
    }

    private double ComputeCompletionSongMs()
    {
        if (_song is null)
        {
            return 0.0;
        }
        double completionMs = _song.DurationMs;
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        if (_mode == PracticeMode.PlayAlong && (uint)_lastActiveNoteIndex < (uint)notes.Length)
        {
            for (int i = _lastActiveNoteIndex, minIdx = Math.Max(0, _graderSearchStartIndex); i >= minIdx; i--)
            {
                if (_grader.NoteGrades[i] == NoteGrade.Pending && !_grader.IsNoteSkipped(i) && HandSplitter.IsHandActive(Snapshot.NoteHands[i], _hand))
                {
                    double lat = notes[i].StartTimeMs <= _grader.StartChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                    return Math.Max(completionMs, notes[i].StartTimeMs + Math.Max(0.0, _grader.Windows.OkMs + lat) * _tempoScale);
                }
            }
        }
        return completionMs;
    }

    private void ResetRunState(double startMs)
    {
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(notes, startMs);
        PositionPlayheadAt(startMs, firstIdx, _anchorTicks);
        _waitChordNoteCount = _waitChordTotalDistinctPitches = _confirmedDispatchedCountInBeatIndex = 0;
        _scheduledOutput.Clear(null);
        _grader.Reset(notes.Length, _song.BarsSpan.Length);
        if (firstIdx > 0)
        {
            _grader.MarkPendingNotesSkippedBefore(firstIdx);
        }
        Snapshot.ResetNoteGrades();
        Snapshot.ClearWaitKeys();
        Snapshot.ResetRunVisualFeedback();
    }

    private void RecomputeHandAssignments()
    {
        if (_song is null)
        {
            return;
        }
        _trackAssignments = HandSplitter.ComputeAssignments(_song, Snapshot.RawNoteHandsBuffer, _trackHandOverrides, _splitPoint, out _usesPitchSplit);
        Snapshot.BumpHandAssignmentVersion();
        RecomputeLastActiveNoteIndex();
    }

    private void RecomputeLastActiveNoteIndex()
    {
        _lastActiveNoteIndex = -1;
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        for (int i = notes.Length - 1; i >= 0; i--)
        {
            if ((!_loop.IsEnabled || (notes[i].StartTick >= _loop.StartTick && notes[i].StartTick < _loop.EndTick)) && HandSplitter.IsHandActive(Snapshot.NoteHands[i], _hand))
            {
                _lastActiveNoteIndex = i;
                break;
            }
        }
    }

    private void DispatchAutoPlayNoteOn(int channel, int noteNumber, int velocity, double endSongMs)
    {
        int ch = channel & 0x0F, pitch = noteNumber & 0x7F;
        _usedOutputChannelMask |= (ushort)(1 << ch);
        if (_outputScheduler is null)
        {
            if (_activeOutput.ChannelRefCount[(ch << 7) | pitch] > 0)
            {
                _midiOutput?.SendNoteOff(ch, pitch);
            }
            _midiOutput?.SendNoteOn(ch, pitch, Math.Clamp(velocity, 1, 127));
        }
        Snapshot.SetPlaybackKey(pitch, true);
        AddOutputSlot(_activeOutput, ch, pitch, endSongMs, false);
    }

    private void AddOutputSlot(OutputSlotBuffer buf, int ch, int pitch, double endMs, bool isScheduled)
    {
        if (buf.Count >= MaxOutputSlots)
        {
            ForceOffSlot(isScheduled, buf.FindEarliestEndSlot());
        }
        buf.AddSlot(ch, pitch, endMs);
    }

    private void FlushExpiredSlots(OutputSlotBuffer buf, double songTimeMs, bool isScheduled)
    {
        for (int i = 0; i < buf.Count;)
        {
            if (buf.Slots[i].EndSongMs <= songTimeMs + 1e-6)
            {
                ForceOffSlot(isScheduled, i);
            }
            else
            {
                i++;
            }
        }
    }

    private void ForceOffSlot(bool isScheduled, int slotIndex)
    {
        (OutputNoteSlot slot, bool chZero, bool pitchZero) = (isScheduled ? _scheduledOutput : _activeOutput).RemoveSlot(slotIndex);
        if (isScheduled)
        {
            if (chZero)
            {
                _outputScheduler?.ScheduleNoteOff(SongMsToTicks(slot.EndSongMs), slot.Channel, slot.NoteNumber, _outputGeneration);
            }
        }
        else
        {
            if (chZero && _outputScheduler is null)
            {
                _midiOutput?.SendNoteOff(slot.Channel, slot.NoteNumber);
            }
            if (pitchZero)
            {
                Snapshot.SetPlaybackKey(slot.NoteNumber, false);
            }
        }
    }

    private void SilenceOutputNotes()
    {
        CancelScheduledOutput();
        ushort chMask = (ushort)(_activeSustainOutputChannelMask | _usedOutputChannelMask);
        if (_midiOutput is not null)
        {
            if (_outputScheduler is StopwatchOutputScheduler sw)
            {
                ushort dispMask = sw.HasDispatchedNotes ? sw.CopyDispatchedNoteCounts(_schedulerSoundingScratch) : (ushort)0;
                SendSustainOffForMask((ushort)(chMask | dispMask));
                for (int ch = 0; dispMask != 0 && ch < 16; ch++)
                {
                    if ((dispMask & (1 << ch)) == 0)
                    {
                        continue;
                    }
                    for (int p = 0, baseK = ch << 7; p < PracticeRenderSnapshot.MidiKeyCount; p++)
                    {
                        if (_schedulerSoundingScratch[baseK + p] > 0)
                        {
                            _midiOutput.SendNoteOff(ch, p);
                        }
                    }
                }
            }
            else
            {
                for (int i = 0; i < _activeOutput.Count; i++)
                {
                    chMask |= (ushort)(1 << _activeOutput.Slots[i].Channel);
                }
                SendSustainOffForMask(chMask);
                for (int i = 0; i < _activeOutput.Count; i++)
                {
                    OutputNoteSlot s = _activeOutput.Slots[i];
                    int key = (s.Channel << 7) | s.NoteNumber;
                    if (_activeOutput.ChannelRefCount[key] > 0)
                    {
                        _activeOutput.ChannelRefCount[key] = 0;
                        _midiOutput.SendNoteOff(s.Channel, s.NoteNumber);
                    }
                }
            }
        }
        _activeSustainOutputChannelMask = _usedOutputChannelMask = 0;
        _activeOutput.Clear(Snapshot);
        _metronome.SilenceActiveClick(_midiOutput);
        _midiOutput?.SendAllNotesOff();
        (_outputScheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
        (_confirmedDispatchedAutoPlayCursor, _confirmedDispatchedCountInBeatIndex, _confirmedDispatchedPlaybackBeatIndex) = (_autoPlayCursor, _metronome.FiredCountInBeats, _metronome.NextBeatIndex);
    }

    private void SendSustainOffForMask(ushort mask)
    {
        for (int ch = 0; mask != 0 && ch < 16; ch++)
        {
            if ((mask & (1 << ch)) != 0)
            {
                _midiOutput!.SendControlChange(ch, 64, 0);
            }
        }
    }

    private void CancelScheduledOutput()
    {
        if (_outputScheduler is null)
        {
            return;
        }
        _outputGeneration = _outputScheduler.CancelPending();
        _scheduledOutput.Clear(null);
        _scheduledAutoPlayCursor = _autoPlayCursor;
        _scheduledControlChangeCursor = _controlChangeCursor;
        _metronome.ResetScheduledPlaybackCursor(_songTimeMs);
        _metronome.ResetScheduledCountInCursor();
    }

    private void ReconcileAndRescheduleOutput(long nowTicks, double currentSongMs)
    {
        CancelAndReconcileScheduledOutput(nowTicks, currentSongMs);
        if (_outputScheduler is not null && _song is not null && _state == PracticeState.Playing)
        {
            _scheduledOutput.CopyFrom(_activeOutput);
            double bound = _loop.IsEnabled ? _loop.EndTimeMs : _song.DurationMs;
            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordMs))
            {
                bound = Math.Min(bound, chordMs);
            }
            FlushExpiredSlots(_scheduledOutput, Math.Min(ComputePlayingSongMs(nowTicks + _outputScheduler.LookaheadTicks), bound), true);
        }
        if (_state is PracticeState.CountingIn or PracticeState.Playing)
        {
            ScheduleOutputLookahead(nowTicks);
        }
    }

    private void CancelAndReconcileScheduledOutput(long nowTicks, double currentSongMs)
    {
        if (_outputScheduler is not StopwatchOutputScheduler sw || _song is null || _state is not (PracticeState.CountingIn or PracticeState.Playing))
        {
            CancelScheduledOutput();
            return;
        }
        if (_state == PracticeState.CountingIn)
        {
            _outputGeneration = sw.CancelPendingAndConsumeWatermarks(out _, out int lastBeatIdx, out _);
            _scheduledOutput.Clear(null);
            while (_metronome.TryConsumeNextCountInBeatUpTo(lastBeatIdx, out MetronomeBeatEvent beat))
            {
                EmitMetronomeBeat(beat, nowTicks);
            }
            _confirmedDispatchedCountInBeatIndex = Math.Min(Math.Max(_confirmedDispatchedCountInBeatIndex, lastBeatIdx + 1), _metronome.FiredCountInBeats);
            _metronome.ResetScheduledCountInCursor(_confirmedDispatchedCountInBeatIndex);
            return;
        }

        FlushExpiredSlots(_activeOutput, currentSongMs, false);
        _outputGeneration = sw.CancelPendingAndConsumeWatermarks(out int lastNoteIdx, out _, out double lastBeatMs);
        _scheduledOutput.Clear(null);
        sw.CopyDispatchedNoteCounts(_schedulerSoundingScratch);

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> hands = Snapshot.NoteHands;
        int floor = Math.Max(_confirmedDispatchedAutoPlayCursor, Math.Min(_autoPlayCursor, lastNoteIdx + 1));
        bool prefixResolved = true;

        for (int i = _confirmedDispatchedAutoPlayCursor, lim = Math.Min(_autoPlayCursor, notes.Length); i < lim; i++)
        {
            SongNote n = notes[i];
            int ch = n.Channel & 0x0F, pitch = n.NoteNumber & 0x7F, key = (ch << 7) | pitch;
            if (i <= lastNoteIdx || IsBeforeLoopStart(n.StartTick) || !HandSplitter.ShouldAutoPlay(hands[i], _mode, _hand, _autoPlayInactiveHand)
                || Math.Max(n.EndTimeMs, n.StartTimeMs + MinStaccatoOutputMs) <= currentSongMs + 1e-6 || _activeOutput.ChannelRefCount[key] == 0)
            {
                if (prefixResolved)
                {
                    floor = i + 1;
                }
                continue;
            }
            prefixResolved = false;
            if (_schedulerSoundingScratch[key] > 0)
            {
                _outputScheduler.ScheduleNoteOff(nowTicks, ch, pitch, _outputGeneration);
            }
            else
            {
                _schedulerSoundingScratch[key]++;
            }
            sw.ScheduleNoteOn(nowTicks, ch, pitch, Math.Clamp(n.Velocity, 1, 127), _outputGeneration, i);
        }

        int reconciled = _autoPlayCursor, maxRec = lastNoteIdx >= _autoPlayCursor ? Math.Min(_scheduledAutoPlayCursor - 1, lastNoteIdx) : -1;
        for (int i = _autoPlayCursor; i <= maxRec && i < notes.Length; i++)
        {
            SongNote n = notes[i];
            reconciled = i + 1;
            double endMs = Math.Max(n.EndTimeMs, n.StartTimeMs + MinStaccatoOutputMs);
            if (!IsBeforeLoopStart(n.StartTick) && HandSplitter.ShouldAutoPlay(hands[i], _mode, _hand, _autoPlayInactiveHand) && endMs > currentSongMs + 1e-6)
            {
                Snapshot.SetPlaybackKey(n.NoteNumber & 0x7F, true);
                AddOutputSlot(_activeOutput, n.Channel & 0x0F, n.NoteNumber & 0x7F, endMs, false);
            }
        }
        for (int key = 0; key < _schedulerSoundingScratch.Length; key++)
        {
            while (_schedulerSoundingScratch[key] > _activeOutput.ChannelRefCount[key])
            {
                _schedulerSoundingScratch[key]--;
                _outputScheduler.ScheduleNoteOff(nowTicks, key >> 7, key & 0x7F, _outputGeneration);
            }
        }

        _autoPlayCursor = _scheduledAutoPlayCursor = reconciled;
        _scheduledControlChangeCursor = _controlChangeCursor;
        _confirmedDispatchedAutoPlayCursor = Math.Min(reconciled, Math.Max(floor, lastNoteIdx + 1));
        if (lastBeatMs > double.NegativeInfinity)
        {
            while (_metronome.TryConsumeNextPlaybackBeatUpTo(lastBeatMs, _loop.IsEnabled, _loop.EndTimeMs, out MetronomeBeatEvent beat))
            {
                if (_metronomeEnabled)
                {
                    EmitMetronomeBeat(beat, nowTicks);
                }
            }
            _confirmedDispatchedPlaybackBeatIndex = Math.Max(_confirmedDispatchedPlaybackBeatIndex, _metronome.FindBeatIndexAtOrAfter(lastBeatMs + 1e-4));
        }
        _confirmedDispatchedPlaybackBeatIndex = _metronomeEnabled ? Math.Min(_confirmedDispatchedPlaybackBeatIndex, _metronome.NextBeatIndex) : _metronome.NextBeatIndex;
        _metronome.SetScheduledPlaybackBeatIndex(_confirmedDispatchedPlaybackBeatIndex);
        _metronome.ResetScheduledCountInCursor(_confirmedDispatchedCountInBeatIndex);
    }

    private void ScheduleOutputLookahead(long nowTicks)
    {
        if (_outputScheduler is null || _song is null)
        {
            return;
        }
        long horizonTicks = nowTicks + _outputScheduler.LookaheadTicks;
        if (_state == PracticeState.CountingIn)
        {
            double capped = Math.Min(ComputeCountInElapsedSongMs(horizonTicks), _metronome.CountInTotalSongMs);
            long clickDur = _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs);
            while (_metronome.TryGetNextScheduledCountInBeat(capped, out double beatMs, out MetronomeBeatEvent beatEvt))
            {
                _outputScheduler.ScheduleMetronomeBeat(_countInAnchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (beatMs - _countInAnchorElapsedSongMs) / _tempoScale)), beatEvt, true, beatEvt.IsDownbeat, clickDur, _outputGeneration);
            }
            return;
        }
        if (_state != PracticeState.Playing)
        {
            return;
        }
        double currentMs = Math.Max(_songTimeMs, ComputePlayingSongMs(nowTicks)), chordMs = 0.0;
        bool hasWaitStop = _mode == PracticeMode.Wait && TryFindNextWaitChord(out chordMs);
        double hardBound = hasWaitStop ? Math.Min(_loop.IsEnabled ? _loop.EndTimeMs : _song.DurationMs, chordMs) : (_loop.IsEnabled ? _loop.EndTimeMs : _song.DurationMs);
        double targetMaxMs = Math.Min(ComputePlayingSongMs(horizonTicks), hardBound);

        if (ShouldDispatchSongControlChanges())
        {
            ReadOnlySpan<SongControlChange> ccs = _song.ControlChangesSpan;
            while (_scheduledControlChangeCursor < ccs.Length)
            {
                SongControlChange cc = ccs[_scheduledControlChangeCursor];
                if ((_loop.IsEnabled && (cc.Tick >= _loop.EndTick || cc.TimeMs >= _loop.EndTimeMs - 1e-6))
                    || (hasWaitStop && cc.TimeMs >= chordMs - 1e-6) || cc.TimeMs > targetMaxMs + 1e-6)
                {
                    break;
                }
                _scheduledControlChangeCursor++;
                if (cc.Controller == 64 && !IsBeforeLoopStart(cc.Tick))
                {
                    int ch = cc.Channel & 0x0F, val = cc.Value & 0x7F;
                    _outputScheduler.ScheduleControlChange(SongMsToTicks(cc.TimeMs), ch, 64, val, _outputGeneration);
                    _usedOutputChannelMask |= (ushort)(1 << ch);
                }
            }
        }

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> hands = Snapshot.NoteHands;
        while (_scheduledAutoPlayCursor < notes.Length)
        {
            SongNote note = notes[_scheduledAutoPlayCursor];
            if ((_loop.IsEnabled && (note.StartTick >= _loop.EndTick || note.StartTimeMs >= _loop.EndTimeMs - 1e-6))
                || (hasWaitStop && note.StartTimeMs >= chordMs - 1e-6) || note.StartTimeMs > targetMaxMs + 1e-6)
            {
                break;
            }
            int idx = _scheduledAutoPlayCursor++;
            double endMs = Math.Max(note.EndTimeMs, note.StartTimeMs + MinStaccatoOutputMs);
            if (IsBeforeLoopStart(note.StartTick) || !HandSplitter.ShouldAutoPlay(hands[idx], _mode, _hand, _autoPlayInactiveHand) || endMs <= currentMs + 1e-6)
            {
                continue;
            }
            FlushExpiredSlots(_scheduledOutput, note.StartTimeMs, true);
            int ch = note.Channel & 0x0F, pitch = note.NoteNumber & 0x7F, vel = Math.Clamp(note.Velocity, 1, 127);
            long startTicks = SongMsToTicks(note.StartTimeMs);
            if (_scheduledOutput.ChannelRefCount[(ch << 7) | pitch] > 0)
            {
                _outputScheduler.ScheduleNoteOff(startTicks, ch, pitch, _outputGeneration);
            }
            if (_outputScheduler is StopwatchOutputScheduler sw)
            {
                sw.ScheduleNoteOn(startTicks, ch, pitch, vel, _outputGeneration, idx);
            }
            else
            {
                _outputScheduler.ScheduleNoteOn(startTicks, ch, pitch, vel, _outputGeneration);
            }
            AddOutputSlot(_scheduledOutput, ch, pitch, endMs, true);
        }

        FlushExpiredSlots(_scheduledOutput, targetMaxMs, true);
        if (_metronomeEnabled)
        {
            double beatLim = hasWaitStop ? Math.Min(targetMaxMs, chordMs - 1e-6) : targetMaxMs;
            long clickDur = _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs);
            while (_metronome.TryGetNextScheduledPlaybackBeat(beatLim, _loop.IsEnabled, _loop.EndTimeMs, out MetronomeBeatEvent beatEvt))
            {
                _outputScheduler.ScheduleMetronomeBeat(SongMsToTicks(beatEvt.SongTimeMs), beatEvt, true, beatEvt.IsDownbeat, clickDur, _outputGeneration);
            }
        }
    }

    private void EmitMetronomeBeat(MetronomeBeatEvent beatEvt, long nowTicks)
    {
        if (_outputScheduler is null)
        {
            _metronome.TriggerAudibleClick(_midiOutput, beatEvt.IsDownbeat, nowTicks, _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs));
        }
        Snapshot.RecordMetronomePulse(beatEvt);
        MetronomeBeat?.Invoke(beatEvt);
    }

    private void ApplyPassiveInputEvent(MidiInputEvent evt, bool isDualDup = false)
    {
        if (evt.IsNoteOn || evt.IsNoteOff)
        {
            Snapshot.SetInputKey(evt.Channel, evt.NoteNumber, evt.IsNoteOn, evt.TimestampTicks);
            if ((uint)evt.NoteNumber < PracticeRenderSnapshot.MidiKeyCount)
            {
                if (evt.IsNoteOn && !isDualDup)
                {
                    (_waitInputNoteOnTicks[evt.NoteNumber], _waitInputConsumed[evt.NoteNumber]) = (evt.TimestampTicks, false);
                }
                else if (evt.IsNoteOff && !Snapshot.ActiveInputKeys[evt.NoteNumber])
                {
                    (_waitInputNoteOnTicks[evt.NoteNumber], _waitInputConsumed[evt.NoteNumber]) = (0, false);
                }
            }
        }
        else if (evt.IsSustain)
        {
            Snapshot.SetSustain(evt.IsSustainPressed, evt.ControllerValue);
        }
        else if (evt.IsAllNotesOrSoundOff)
        {
            Snapshot.ClearInputChannel(evt.Channel);
            ReadOnlySpan<bool> active = Snapshot.ActiveInputKeys;
            for (int p = 0; p < active.Length; p++)
            {
                if (!active[p])
                {
                    (_waitInputNoteOnTicks[p], _waitInputConsumed[p]) = (0, false);
                }
            }
        }
    }

    private void SyncSnapshot()
    {
        int countInBeat = 0, countInTotal = 0, readyRem = 0, readyTotal = 0, barNum = 1, beatInBar = 1, tsNum = 4, tsDen = 4;
        double countInProg = 0.0, readyProg = 0.0;
        if (_state == PracticeState.CountingIn)
        {
            (countInTotal, countInBeat, countInProg) = (_metronome.CountInNumerator, Math.Max(1, Math.Min(_metronome.CountInNumerator, _metronome.FiredCountInBeats)), _metronome.CountInTotalSongMs > 0.0 ? Math.Clamp(ComputeCountInElapsedSongMs(_lastUpdateTicks) / _metronome.CountInTotalSongMs, 0.0, 1.0) : 0.0);
        }
        if (_state == PracticeState.ReadyCountdown && _readyCountdownDurationTicks > 0)
        {
            long elapsed = Math.Clamp(_lastUpdateTicks - _readyCountdownStartTicks, 0L, _readyCountdownDurationTicks), rem = Math.Max(0L, _readyCountdownDurationTicks - elapsed);
            (readyTotal, readyRem, readyProg) = (_playModeCountdownSeconds, rem == 0L ? 0 : Math.Clamp((int)Math.Ceiling(_clock.TicksToMilliseconds(rem) / 1000.0 - 1e-9), 1, Math.Max(1, _playModeCountdownSeconds)), Math.Clamp((double)elapsed / _readyCountdownDurationTicks, 0.0, 1.0));
        }
        if (_song is not null && _song.BarsSpan is { Length: > 0 } bars)
        {
            BarMarker bar = ResolveBarAtSongMs(bars, _songTimeMs);
            (barNum, tsNum, tsDen) = (bar.BarNumber, bar.Numerator, bar.Denominator);
            if (!_metronome.TryGetBeatInBarAtSongMs(_songTimeMs, out beatInBar))
            {
                double barDur = bar.EndTimeMs - bar.StartTimeMs;
                beatInBar = barDur > 0.0 && bar.Numerator > 0 ? 1 + (int)(Math.Clamp((_songTimeMs - bar.StartTimeMs) / barDur, 0.0, 0.999999) * bar.Numerator) : 1;
            }
        }
        Snapshot.SyncFromEngine(_state, _mode, _hand, _autoPlayInactiveHand, _songTimeMs, _song?.DurationMs ?? 0.0, _tempoPercent, _metronomeEnabled,
            _wasPausedDuringCountIn, countInBeat, countInTotal, countInProg, readyRem, readyTotal, readyProg, _loop, _speedTrainer, _grader, barNum, beatInBar, tsNum, tsDen);
    }

    private void PositionPlayheadAt(double songMs, int firstNoteIdx, long anchorTicks)
    {
        (_songTimeMs, _anchorSongMs, _anchorTicks) = (songMs, songMs, anchorTicks);
        _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _waitMinNoteIndex = _graderSearchStartIndex = firstNoteIdx;
        _controlChangeCursor = _scheduledControlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song!.ControlChangesSpan, songMs);
        _metronome.ResetPlaybackCursor(songMs);
        _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
    }

    private void ResetScheduledCursors(double songMs)
    {
        _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _autoPlayCursor;
        _scheduledControlChangeCursor = _controlChangeCursor;
        _metronome.ResetScheduledPlaybackCursor(songMs);
        _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
    }

    private void ReplayActiveSongSustainAt(double songMs, long targetTicks)
    {
        if (_song is null || !ShouldDispatchSongControlChanges())
        {
            return;
        }
        ReadOnlySpan<SongControlChange> ccs = _song.ControlChangesSpan;
        if (ccs.Length == 0)
        {
            return;
        }
        int cursor = Math.Clamp(_controlChangeCursor, 0, ccs.Length);
        Span<short> lastVal = stackalloc short[16];
        lastVal.Fill(-1);
        ushort foundMask = 0;
        for (int i = cursor - 1; i >= 0 && foundMask != 0xFFFF; i--)
        {
            SongControlChange cc = ccs[i];
            if (cc.Controller != 64 || cc.TimeMs > songMs + 1e-6)
            {
                continue;
            }
            int ch = cc.Channel & 0x0F;
            ushort bit = (ushort)(1 << ch);
            if ((foundMask & bit) == 0)
            {
                foundMask |= bit;
                lastVal[ch] = (short)(cc.Value & 0x7F);
            }
        }
        for (int ch = 0; ch < 16; ch++)
        {
            int val = lastVal[ch];
            if (val >= 64)
            {
                if (_outputScheduler is not null)
                {
                    _outputScheduler.ScheduleControlChange(targetTicks, ch, 64, val, _outputGeneration);
                }
                else
                {
                    _midiOutput?.SendControlChange(ch, 64, val);
                }
                _usedOutputChannelMask |= (ushort)(1 << ch);
                _activeSustainOutputChannelMask |= (ushort)(1 << ch);
            }
        }
    }

    private void PrepareCountInState(double startMs, long nowTicks)
    {
        _metronome.PrepareCountIn(_song!, startMs);
        (_confirmedDispatchedCountInBeatIndex, _countInAnchorElapsedSongMs, _countInAnchorTicks) = (0, 0.0, nowTicks);
    }

    private void EnterPlayingNow(long nowTicks, bool markHeldKeys)
    {
        (_anchorSongMs, _anchorTicks, _playStartedTicks, _state) = (_songTimeMs, nowTicks, nowTicks, PracticeState.Playing);
        if (markHeldKeys)
        {
            MarkAlreadyHeldKeysConsumed();
        }
        ReplayActiveSongSustainAt(_songTimeMs, nowTicks);
    }

    private double ClampSongMs(double songMs, double minMs)
        => Math.Clamp(songMs, minMs, _song!.DurationMs) is var c && _loop.IsEnabled && _loop.EndTimeMs > _loop.StartTimeMs ? Math.Clamp(c, _loop.StartTimeMs, _loop.EndTimeMs) : c;

    private bool IsAtOrPastLoopEnd(long tick) => _loop.IsEnabled && tick >= _loop.EndTick;
    private bool IsBeforeLoopStart(long tick) => _loop.IsEnabled && tick < _loop.StartTick;
    private bool IsActivePendingNote(int index, in SongNote note) => !IsBeforeLoopStart(note.StartTick) && _grader.NoteGrades[index] == NoteGrade.Pending && !_grader.IsNoteSkipped(index) && HandSplitter.IsHandActive(Snapshot.NoteHands[index], _hand);
    private bool ShouldDispatchSongControlChanges() => _mode == PracticeMode.Listen || (_hand != PracticeHand.Both && _autoPlayInactiveHand);
    private double GetStartPositionMs() => _loop.IsEnabled ? _loop.StartTimeMs : 0.0;
    private double ComputePlayingSongMs(long ticks) => _anchorSongMs + _clock.TicksToMilliseconds(Math.Max(0L, ticks - _anchorTicks)) * _tempoScale;
    private double ComputeCountInElapsedSongMs(long ticks) => _countInAnchorElapsedSongMs + _clock.TicksToMilliseconds(Math.Max(0L, ticks - _countInAnchorTicks)) * _tempoScale;
    private long SongMsToTicks(double songMs) => _anchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (songMs - _anchorSongMs) / _tempoScale));
    private bool IsDualLayerNoteOn(MidiInputEvent evt) => evt.IsNoteOn && Snapshot.IsDualLayerDuplicate(evt.Channel, evt.NoteNumber, evt.TimestampTicks, _dualLayerWindowTicks);
    private int ResolveBarNumberAt(double songMs) => _song!.BarsSpan is { Length: > 0 } bars ? ResolveBarAtSongMs(bars, songMs).BarNumber : 1;

    private void MarkAlreadyHeldKeysConsumed()
    {
        ReadOnlySpan<bool> active = Snapshot.ActiveInputKeys;
        for (int p = 0; p < active.Length; p++)
        {
            if (active[p])
            {
                _waitInputConsumed[p] = true;
            }
        }
    }

    private void AcquireTimerResolutionScope()
    {
        if (_timerResolutionScope is null && !_disposed)
        {
            try
            {
                _timerResolutionScope = _timerResolutionProvider.AcquireHighResolution(1);
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, "Failed to acquire high-resolution timer period; continuing with default OS timer resolution.", ex);
            }
        }
    }

    private void ReleaseTimerResolutionScope()
    {
        if (_timerResolutionScope is { } scope)
        {
            _timerResolutionScope = null;
            try
            {
                scope.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, "Failed to release high-resolution timer period scope.", ex);
            }
        }
    }

    private static void TryLog(Action action, string message, bool isError)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (isError)
            {
                AppLog.Error(LogCategory, message, ex);
            }
            else
            {
                AppLog.Warn(LogCategory, message, ex);
            }
        }
    }

    private BarMarker ResolveBarAtSongMs(ReadOnlySpan<BarMarker> bars, double songTimeMs)
    {
        int idx = (uint)_currentBarIndex < (uint)bars.Length ? _currentBarIndex : 0;
        if ((idx == 0 || bars[idx].StartTimeMs <= songTimeMs + 1e-6) && (idx + 1 == bars.Length || bars[idx + 1].StartTimeMs > songTimeMs + 1e-6))
        {
            return bars[idx];
        }
        _currentBarIndex = idx + 1 < bars.Length && bars[idx + 1].StartTimeMs <= songTimeMs + 1e-6
            ? (idx + 2 == bars.Length || bars[idx + 2].StartTimeMs > songTimeMs + 1e-6 ? idx + 1 : MetronomeScheduler.FindBarIndexAtSongMs(bars, songTimeMs, idx + 1, bars.Length - 1))
            : (idx > 0 && bars[idx - 1].StartTimeMs <= songTimeMs + 1e-6 && bars[idx].StartTimeMs > songTimeMs + 1e-6 ? idx - 1 : MetronomeScheduler.FindBarIndexAtSongMs(bars, songTimeMs, 0, Math.Max(0, idx - 1)));
        return bars[_currentBarIndex];
    }

    private static int FindFirstNoteIndexAtOrAfterMs(ReadOnlySpan<SongNote> notes, double songMs)
    {
        int lo = 0, hi = notes.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (notes[mid].StartTimeMs < songMs - 1e-6)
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

    private static int FindFirstControlChangeIndexAtOrAfterMs(ReadOnlySpan<SongControlChange> ccs, double songMs)
    {
        int lo = 0, hi = ccs.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (ccs[mid].TimeMs < songMs - 1e-6)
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

    private void RetainUnconsumedEvents(int consumedCount)
    {
        if (consumedCount >= _drainBuffer.Count)
        {
            _drainBuffer.Clear();
            return;
        }
        if (consumedCount <= 0)
        {
            return;
        }
        int rem = _drainBuffer.Count - consumedCount;
        for (int i = 0; i < rem; i++)
        {
            _drainBuffer[i] = _drainBuffer[consumedCount + i];
        }
        _drainBuffer.RemoveRange(rem, consumedCount);
    }

    private static void InsertionSortByTimestamp(List<MidiInputEvent> events)
    {
        for (int i = 1; i < events.Count; i++)
        {
            MidiInputEvent key = events[i];
            int j = i - 1;
            while (j >= 0 && events[j].TimestampTicks > key.TimestampTicks)
            {
                events[j + 1] = events[j--];
            }
            events[j + 1] = key;
        }
    }

    private struct LoopTailCarryoverNote(int noteNumber, double targetRealOffsetFromWrapMs, double latencyOffsetMs, double expiryRealOffsetFromWrapMs, int barNumber, bool consumed)
    {
        public int NoteNumber = noteNumber;
        public double TargetRealOffsetFromWrapMs = targetRealOffsetFromWrapMs;
        public double LatencyOffsetMs = latencyOffsetMs;
        public double ExpiryRealOffsetFromWrapMs = expiryRealOffsetFromWrapMs;
        public int BarNumber = barNumber;
        public bool Consumed = consumed;
    }

    private readonly record struct OutputNoteSlot(int Channel, int NoteNumber, double EndSongMs);

    private sealed class OutputSlotBuffer(bool trackPitches)
    {
        public readonly OutputNoteSlot[] Slots = new OutputNoteSlot[MaxOutputSlots];
        public readonly byte[] ChannelRefCount = new byte[16 * PracticeRenderSnapshot.MidiKeyCount];
        private readonly byte[]? _pitchRefCount = trackPitches ? new byte[PracticeRenderSnapshot.MidiKeyCount] : null;
        public int Count;

        public void AddSlot(int ch, int pitch, double endSongMs)
        {
            ChannelRefCount[(ch << 7) | pitch]++;
            if (_pitchRefCount is not null)
            {
                _pitchRefCount[pitch]++;
            }
            Slots[Count++] = new OutputNoteSlot(ch, pitch, endSongMs);
        }

        public (OutputNoteSlot Slot, bool ChannelZero, bool PitchZero) RemoveSlot(int slotIndex)
        {
            OutputNoteSlot slot = Slots[slotIndex];
            Slots[slotIndex] = Slots[--Count];
            int key = (slot.Channel << 7) | slot.NoteNumber;
            return (slot, ChannelRefCount[key] > 0 && --ChannelRefCount[key] == 0, _pitchRefCount is not null && _pitchRefCount[slot.NoteNumber] > 0 && --_pitchRefCount[slot.NoteNumber] == 0);
        }

        public int FindEarliestEndSlot()
        {
            int idx = 0;
            for (int i = 1; i < Count; i++)
            {
                if (Slots[i].EndSongMs < Slots[idx].EndSongMs)
                {
                    idx = i;
                }
            }
            return idx;
        }

        public bool TryGetEarliestEndMs(out double earliestEndMs)
        {
            earliestEndMs = Count > 0 ? Slots[FindEarliestEndSlot()].EndSongMs : 0.0;
            return Count > 0;
        }

        public void CopyFrom(OutputSlotBuffer source)
        {
            for (int i = 0; i < source.Count; i++)
            {
                OutputNoteSlot s = source.Slots[i];
                ChannelRefCount[(s.Channel << 7) | s.NoteNumber]++;
                if (Count < MaxOutputSlots)
                {
                    Slots[Count++] = s;
                }
            }
        }

        public void Clear(PracticeRenderSnapshot? snapshot)
        {
            for (int i = 0; i < Count; i++)
            {
                OutputNoteSlot s = Slots[i];
                ChannelRefCount[(s.Channel << 7) | s.NoteNumber] = 0;
                if (_pitchRefCount is not null)
                {
                    _pitchRefCount[s.NoteNumber] = 0;
                }
            }
            if (Count > 0)
            {
                Count = 0;
                snapshot?.ClearPlaybackKeys();
            }
        }
    }
}
