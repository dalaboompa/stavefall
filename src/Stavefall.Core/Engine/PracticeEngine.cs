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
    private const int InitialDrainCapacity = 512, MaxOutputSlots = 256;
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
    private readonly OutputSlotBuffer _activeOutput = new(trackPitches: true), _scheduledOutput = new(trackPitches: false);
    private readonly byte[] _schedulerSoundingScratch = new byte[16 * PracticeRenderSnapshot.MidiKeyCount];
    private readonly long[] _waitInputNoteOnTicks = new long[PracticeRenderSnapshot.MidiKeyCount];
    private readonly bool[] _waitInputConsumed = new bool[PracticeRenderSnapshot.MidiKeyCount];

    private IMidiOutput? _midiOutput;
    private IPracticeOutputScheduler? _outputScheduler;
    private IDisposable? _timerResolutionScope;
    private bool _ownsOutputScheduler, _disposed, _asyncPersistenceEnabled;
    private long _outputGeneration, _lastInputResetSequence;
    private SongModel? _song;
    private Dictionary<int, HandAssignment> _trackAssignments = new();
    private Dictionary<int, HandAssignment>? _trackHandOverrides;
    private IReadOnlyDictionary<int, byte>? _noteFingeringsOverride;
    private int[] _waitChordNoteIndices = new int[256];
    private int _waitChordNoteCount;

    private PracticeState _state = PracticeState.Stopped;
    private PracticeMode _mode = PracticeMode.PlayAlong;
    private PracticeHand _hand = PracticeHand.Both;
    private PlayModeStartReadiness _playModeStartReadiness = PlayModeStartReadiness.Countdown;
    private bool _autoPlayInactiveHand = true, _hasSongSplitOverride, _usesPitchSplit, _metronomeEnabled, _countInEnabled;
    private int _defaultSplitPoint = HandSplitter.DefaultSplitPoint, _splitPoint = HandSplitter.DefaultSplitPoint, _tempoPercent = DefaultTempoPercent, _playModeCountdownSeconds;
    private double _tempoScale = 1.0;
    private SectionLoop _loop = SectionLoop.Disabled;

    private long _lastUpdateTicks, _anchorTicks, _countInAnchorTicks, _waitEnteredTicks, _playStartedTicks = long.MaxValue, _readyCountdownStartTicks, _readyCountdownDurationTicks;
    private bool _hasUpdated, _wasPausedDuringCountIn, _hasSeekedWhileStopped;
    private double _anchorSongMs, _songTimeMs, _countInAnchorElapsedSongMs, _waitChordAnchorMs, _waitChordLatestOnsetMs, _waitStartKeyAnchorMs;
    private int _waitMinNoteIndex, _autoPlayCursor, _scheduledAutoPlayCursor, _confirmedDispatchedAutoPlayCursor, _controlChangeCursor;
    private int _confirmedDispatchedCountInBeatIndex, _confirmedDispatchedPlaybackBeatIndex, _graderSearchStartIndex, _lastActiveNoteIndex = -1, _currentBarIndex, _waitChordTotalDistinctPitches;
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
        _midiOutput = midiOutput;
        _runHistoryStore = runHistoryStore;
        _libraryService = libraryService;
        _asyncPersistenceEnabled = asyncPersistence ?? (_clock is StopwatchClock);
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
    public PracticeRunResult? LastRunResult
    {
        get; private set;
    }
    /// <summary>Gets the resolved track-index-to-hand mapping for the loaded song.</summary>
    public IReadOnlyDictionary<int, HandAssignment> TrackAssignments => _trackAssignments;
    /// <summary>
    /// Gets the active per-note fingerings (<c>1..5</c>) for the loaded song, returning any explicit override
    /// applied via <see cref="SetNoteFingerings"/> or falling back to <see cref="SongModel.NoteFingerings"/>.
    /// </summary>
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
        _song = song;
        _trackHandOverrides = trackHandOverrides is null ? null : new Dictionary<int, HandAssignment>(trackHandOverrides);
        _noteFingeringsOverride = null;
        Snapshot.FingeringVersion++;
        _hasSongSplitOverride = splitPoint.HasValue;
        _splitPoint = splitPoint.HasValue ? Math.Clamp(splitPoint.Value, 0, 127) : _defaultSplitPoint;
        _loop = SectionLoop.Disabled;
        _speedTrainer.Configure(enabled: false, _speedTrainer.ThresholdPercent);
        _state = PracticeState.Stopped;
        _wasPausedDuringCountIn = _hasSeekedWhileStopped = _hasUpdated = false;
        _lastUpdateTicks = _clock.NowTicks;
        _currentBarIndex = 0;

        int noteCount = song.NotesSpan.Length;
        Snapshot.AllocateForSong(noteCount);
        if (_waitChordNoteIndices.Length < noteCount || _waitChordNoteIndices.Length > Math.Max(1024, noteCount * 2))
        {
            _waitChordNoteIndices = new int[Math.Max(256, noteCount)];
        }
        TrimDrainBufferIfOversized();
        RecomputeHandAssignments();
        _metronome.LoadSong(song);
        ResetRunState(0.0);
        SyncSnapshot();
    }

    /// <summary>Applies grading windows, latency offset, default split point, and Play Along start readiness from <paramref name="settings"/>.</summary>
    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings normalized = settings.Normalize();
        _grader.UpdateWindows(GradingWindows.FromSettings(normalized));
        SetDefaultSplitPoint(normalized.SplitPoint);
        SetPlayModeStartReadiness(normalized.PlayModeStartReadiness, normalized.PlayModeCountdownSeconds);
    }

    /// <summary>Alias for <see cref="ApplySettings"/>.</summary>
    public void UpdateSettings(AppSettings settings) => ApplySettings(settings);

    /// <summary>Configures Play Along start readiness mode (<paramref name="readiness"/>) and countdown duration in seconds (<paramref name="countdownSeconds"/>, clamped to 0–10).</summary>
    public void SetPlayModeStartReadiness(PlayModeStartReadiness readiness, int countdownSeconds)
    {
        if (!Enum.IsDefined(readiness))
        {
            return;
        }

        int clampedSeconds = Math.Clamp(countdownSeconds, AppSettings.MinPlayModeCountdownSeconds, AppSettings.MaxPlayModeCountdownSeconds);
        _playModeStartReadiness = readiness;
        _playModeCountdownSeconds = clampedSeconds;

        long nowTicks = _clock.NowTicks;
        if (_state == PracticeState.ReadyCountdown)
        {
            if (readiness == PlayModeStartReadiness.WaitForFirstKey)
            {
                BeginPlayAlongReadinessOrPlaying(_songTimeMs, nowTicks);
                _playStartedTicks = nowTicks;
                MarkAlreadyHeldKeysConsumed();
            }
            else if (clampedSeconds <= 0)
            {
                _anchorSongMs = _songTimeMs;
                _anchorTicks = nowTicks;
                _playStartedTicks = nowTicks;
                MarkAlreadyHeldKeysConsumed();
                _state = PracticeState.Playing;
            }
            else
            {
                _readyCountdownDurationTicks = _clock.MillisecondsToTicks(clampedSeconds * 1000.0);
                if (nowTicks >= _readyCountdownStartTicks + _readyCountdownDurationTicks)
                {
                    _anchorSongMs = _songTimeMs;
                    _anchorTicks = nowTicks;
                    _playStartedTicks = nowTicks;
                    MarkAlreadyHeldKeysConsumed();
                    _state = PracticeState.Playing;
                }
            }
        }
        else if (_state == PracticeState.WaitingForStartKey)
        {
            if (readiness == PlayModeStartReadiness.Countdown)
            {
                Snapshot.ClearWaitKeys();
                BeginPlayAlongReadinessOrPlaying(_songTimeMs, nowTicks);
                _playStartedTicks = nowTicks;
                MarkAlreadyHeldKeysConsumed();
            }
        }

        SyncSnapshot();
    }

    /// <summary>Starts or resumes playback from the current state.</summary>
    public void Play()
    {
        if (_song is null || _disposed)
        {
            return;
        }
        if (_state is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord
            or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            return;
        }
        AcquireTimerResolutionScope();
        long nowTicks = _clock.NowTicks;
        EnsureClockInitialized(nowTicks);
        _playStartedTicks = nowTicks;
        MarkAlreadyHeldKeysConsumed();

        if (_state == PracticeState.Paused)
        {
            if (_wasPausedDuringCountIn)
            {
                _wasPausedDuringCountIn = false;
                _countInAnchorTicks = nowTicks;
                _state = PracticeState.CountingIn;
                _metronome.ResetScheduledCountInCursor(_confirmedDispatchedCountInBeatIndex);
            }
            else if (_mode == PracticeMode.PlayAlong)
            {
                BeginPlayAlongReadinessOrPlaying(_songTimeMs, nowTicks);
            }
            else
            {
                _anchorTicks = nowTicks;
                _anchorSongMs = _songTimeMs;
                _state = PracticeState.Playing;
                _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _autoPlayCursor;
                _metronome.ResetScheduledPlaybackCursor(_songTimeMs);
                _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            }

            SyncSnapshot();
            return;
        }

        double startMs = (_state == PracticeState.Stopped && _hasSeekedWhileStopped) ? _songTimeMs : GetStartPositionMs();
        _hasSeekedWhileStopped = false;
        ResetRunState(startMs);
        BeginPlaybackFromStartPosition(startMs, nowTicks);
        SyncSnapshot();
    }

    /// <summary>Pauses active playback, readiness, or count-in, rewinding Play Along playback to the last active-hand note or chord at or immediately before the pause point.</summary>
    public void Pause()
    {
        if (_song is null)
        {
            return;
        }
        long nowTicks = _clock.NowTicks;
        if (_state == PracticeState.CountingIn)
        {
            _countInAnchorElapsedSongMs = ComputeCountInElapsedSongMs(nowTicks);
            _wasPausedDuringCountIn = true;
            CancelAndReconcileScheduledOutput(nowTicks, _songTimeMs);
            _metronome.SilenceActiveClick(_midiOutput);
        }
        else if (_state is PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            _wasPausedDuringCountIn = false;
            Snapshot.ClearWaitKeys();
            SilenceOutputNotes();
        }
        else if (_state == PracticeState.Playing)
        {
            double pauseSongMs = Math.Clamp(ComputePlayingSongMs(nowTicks), GetStartPositionMs(), _song.DurationMs);
            if (_loop.IsEnabled && _loop.EndTimeMs > _loop.StartTimeMs)
            {
                pauseSongMs = Math.Clamp(pauseSongMs, _loop.StartTimeMs, _loop.EndTimeMs);
            }
            _wasPausedDuringCountIn = false;
            SilenceOutputNotes();

            if (_mode != PracticeMode.PlayAlong)
            {
                _songTimeMs = _anchorSongMs = pauseSongMs;
            }
            else
            {
                RewindPlayAlongToPausePosition(pauseSongMs);
            }
        }
        else if (_state == PracticeState.WaitingForChord)
        {
            _songTimeMs = _waitChordAnchorMs;
            _wasPausedDuringCountIn = false;
            Snapshot.ClearWaitKeys();
            SilenceOutputNotes();
        }
        else
        {
            return;
        }

        _state = PracticeState.Paused;
        _grader.ClearStartChordNoLatency();
        ReleaseTimerResolutionScope();
        SyncSnapshot();
    }

    /// <summary>Stops playback, silences all MIDI output notes, and resets the playhead to the start position.</summary>
    public void Stop()
    {
        SilenceOutputNotes();
        Snapshot.ClearWaitKeys();
        _grader.ClearStartChordNoLatency();
        _inputQueue.Clear(resetSustainState: true);
        _lastInputResetSequence = _inputQueue.ResetSequence;
        _drainBuffer.Clear();
        Snapshot.ClearInputKeys();
        Snapshot.IsSustainPressed = false;
        Snapshot.SustainPedalValue = 0;
        Snapshot.ClearTransientFeedback();
        Array.Clear(_waitInputNoteOnTicks);
        Array.Clear(_waitInputConsumed);
        _playStartedTicks = long.MaxValue;
        _readyCountdownStartTicks = 0;
        _readyCountdownDurationTicks = 0;
        _waitStartKeyAnchorMs = 0.0;
        _wasPausedDuringCountIn = _hasSeekedWhileStopped = false;
        _state = PracticeState.Stopped;
        ReleaseTimerResolutionScope();
        if (_song is not null)
        {
            ResetRunState(GetStartPositionMs());
        }
        else
        {
            _songTimeMs = 0.0;
        }
        TrimDrainBufferIfOversized();
        SyncSnapshot();
    }

    /// <summary>Restarts playback from the start position, resetting grading state and triggering count-in if enabled.</summary>
    public void Restart()
    {
        if (_song is null || _disposed)
        {
            return;
        }
        AcquireTimerResolutionScope();
        long nowTicks = _clock.NowTicks;
        EnsureClockInitialized(nowTicks);
        _playStartedTicks = nowTicks;
        MarkAlreadyHeldKeysConsumed();
        SilenceOutputNotes();
        _wasPausedDuringCountIn = _hasSeekedWhileStopped = false;
        double startMs = GetStartPositionMs();
        ResetRunState(startMs);
        BeginPlaybackFromStartPosition(startMs, nowTicks);
        SyncSnapshot();
    }

    /// <summary>Seeks the playhead to <paramref name="songMs"/>, silencing active notes and cancelling any active count-in.</summary>
    public void SeekToMs(double songMs)
    {
        if (_song is null)
        {
            return;
        }
        double clampedMs = double.IsFinite(songMs) ? Math.Clamp(songMs, 0.0, _song.DurationMs) : 0.0;
        if (_loop.IsEnabled && _loop.EndTimeMs > _loop.StartTimeMs)
        {
            clampedMs = Math.Clamp(clampedMs, _loop.StartTimeMs, _loop.EndTimeMs);
        }

        long nowTicks = _clock.NowTicks;
        bool isAtStart = clampedMs <= GetStartPositionMs() + 1e-6, isBackwardSeek = clampedMs < _songTimeMs - 1e-6;
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, clampedMs);

        SilenceOutputNotes();
        Snapshot.ClearWaitKeys();
        _grader.ClearStartChordNoLatency();
        _waitChordNoteCount = 0;
        _wasPausedDuringCountIn = false;

        if (isAtStart && (isBackwardSeek || _state != PracticeState.Stopped))
        {
            ResetRunState(clampedMs);
            _anchorTicks = nowTicks;
        }
        else
        {
            _songTimeMs = _anchorSongMs = clampedMs;
            _anchorTicks = nowTicks;
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _waitMinNoteIndex = _graderSearchStartIndex = firstIdx;
            _controlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, clampedMs);
            _metronome.ResetPlaybackCursor(clampedMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            _confirmedDispatchedCountInBeatIndex = 0;

            if (isBackwardSeek || _grader.HasGradedNotesFrom(firstIdx))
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

        if (_state is PracticeState.CountingIn or PracticeState.WaitingForChord
            or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            _state = PracticeState.Playing;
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

        long nowTicks = _clock.NowTicks;
        if (_state == PracticeState.Playing)
        {
            _songTimeMs = _anchorSongMs = ComputePlayingSongMs(nowTicks);
            _anchorTicks = nowTicks;
        }
        else if (_state == PracticeState.CountingIn)
        {
            _countInAnchorElapsedSongMs = ComputeCountInElapsedSongMs(nowTicks);
            _countInAnchorTicks = nowTicks;
        }

        _tempoPercent = snapped;
        _tempoScale = snapped / 100.0;
        _speedTrainer.SyncCurrentTempo(snapped);
        CancelAndReconcileScheduledOutput(nowTicks, _songTimeMs);
        RescheduleActiveOutputNoteOffsAfterTempoChange(nowTicks);
        if (_state is PracticeState.CountingIn or PracticeState.Playing)
        {
            ScheduleOutputLookahead(nowTicks);
        }
        SyncSnapshot();
    }

    /// <summary>Changes the active <see cref="PracticeMode"/>, silencing output notes and cleanly exiting Wait state if needed.</summary>
    public void SetMode(PracticeMode mode)
    {
        if (!Enum.IsDefined(mode) || mode == _mode)
        {
            return;
        }
        long nowTicks = _clock.NowTicks;
        SilenceOutputNotes();
        _grader.ClearStartChordNoLatency();

        if (_state == PracticeState.WaitingForChord)
        {
            Snapshot.ClearWaitKeys();
            _waitChordNoteCount = 0;
            _songTimeMs = _anchorSongMs = _waitChordAnchorMs;
            _anchorTicks = nowTicks;
            _state = PracticeState.Playing;
        }
        else if (_state is PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            Snapshot.ClearWaitKeys();
            _anchorSongMs = _songTimeMs;
            _anchorTicks = nowTicks;
            _state = PracticeState.Playing;
        }
        else if (_state == PracticeState.Playing)
        {
            _songTimeMs = _anchorSongMs = ComputePlayingSongMs(nowTicks);
            _anchorTicks = nowTicks;
        }

        PracticeMode prev = _mode;
        _mode = mode;
        if (_song is not null)
        {
            int idx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs);
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = idx;
            _controlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, _songTimeMs);
            if (prev == PracticeMode.Listen && mode is PracticeMode.PlayAlong or PracticeMode.Wait && _state is PracticeState.Playing or PracticeState.Paused)
            {
                _grader.ClearSkippedNotesFrom(idx);
                _grader.MarkPendingNotesSkippedBefore(idx);
                _waitMinNoteIndex = _graderSearchStartIndex = idx;
            }
            else if (mode == PracticeMode.Wait)
            {
                _waitMinNoteIndex = Math.Max(_waitMinNoteIndex, idx);
                if (_state is PracticeState.Playing or PracticeState.Paused)
                {
                    _grader.MarkPendingNotesSkippedBefore(idx);
                    _graderSearchStartIndex = Math.Max(_graderSearchStartIndex, idx);
                }
            }
            else if (mode == PracticeMode.PlayAlong && prev == PracticeMode.Wait)
            {
                if (_state is PracticeState.Playing or PracticeState.Paused)
                {
                    _grader.MarkPendingNotesSkippedBefore(idx);
                }
                _graderSearchStartIndex = Math.Max(_graderSearchStartIndex, idx);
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
        SilenceOutputNotes();
        RecomputeLastActiveNoteIndex();
        AdvanceCursorsForHandFilterChange();
        HandleHandChangeDuringWait();
        SyncSnapshot();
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
            SilenceOutputNotes();
            RecomputeHandAssignments();
            AdvanceCursorsForHandFilterChange();
            HandleHandChangeDuringWait();
        }
        SyncSnapshot();
    }

    /// <summary>
    /// Sets an explicit per-note fingering override for the loaded song without mutating <see cref="CurrentSong"/>.
    /// Pass <see langword="null"/> to revert to <see cref="SongModel.NoteFingerings"/>; pass an empty dictionary
    /// (or call <see cref="ClearNoteFingerings"/>) to suppress all fingerings including imported MusicXML fingerings.
    /// </summary>
    public void SetNoteFingerings(IReadOnlyDictionary<int, byte>? noteFingerings)
    {
        if (noteFingerings is null)
        {
            _noteFingeringsOverride = null;
        }
        else if (noteFingerings.Count == 0)
        {
            _noteFingeringsOverride = EmptyNoteFingerings;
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

        Snapshot.FingeringVersion++;
    }

    /// <summary>Clears all active note fingerings for the loaded song (including any imported MusicXML fingerings).</summary>
    public void ClearNoteFingerings()
    {
        _noteFingeringsOverride = EmptyNoteFingerings;
        Snapshot.FingeringVersion++;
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
        int clamped = Math.Clamp(splitPoint, 0, 127);
        if (_song is not null)
        {
            _hasSongSplitOverride = true;
        }
        ApplySplitPointCore(clamped);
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
            SilenceOutputNotes();
            RecomputeHandAssignments();
            AdvanceCursorsForHandFilterChange();
            HandleHandChangeDuringWait();
        }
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
        _loop = SectionLoop.Create(_song, startBar, endBar);
        _hasSeekedWhileStopped = false;
        RecomputeLastActiveNoteIndex();

        if (_state == PracticeState.Stopped)
        {
            ResetRunState(_loop.StartTimeMs);
        }
        else
        {
            long nowTicks = _clock.NowTicks;
            SilenceOutputNotes();
            Snapshot.ClearWaitKeys();
            ResetRunState(_loop.StartTimeMs);
            _anchorTicks = nowTicks;
            _anchorSongMs = _loop.StartTimeMs;
            if (_state == PracticeState.WaitingForChord)
            {
                _waitChordNoteCount = 0;
                _state = PracticeState.Playing;
            }
            else if (_state is PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
            {
                BeginPlayAlongReadinessOrPlaying(_loop.StartTimeMs, nowTicks);
                _playStartedTicks = nowTicks;
                MarkAlreadyHeldKeysConsumed();
            }
            else if (_state == PracticeState.CountingIn || (_state == PracticeState.Paused && _wasPausedDuringCountIn))
            {
                _metronome.PrepareCountIn(_song, _loop.StartTimeMs);
                _confirmedDispatchedCountInBeatIndex = 0;
                _countInAnchorElapsedSongMs = 0.0;
                _countInAnchorTicks = nowTicks;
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
        _loop = SectionLoop.Disabled;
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
        long nowTicks = _clock.NowTicks;
        CancelAndReconcileScheduledOutput(nowTicks, _state == PracticeState.Playing ? ComputePlayingSongMs(nowTicks) : _songTimeMs);
        RescheduleActiveOutputNoteOffsAfterTempoChange(nowTicks);
        if (_state is PracticeState.CountingIn or PracticeState.Playing)
        {
            ScheduleOutputLookahead(nowTicks);
        }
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
            if (ownsScheduler && scheduler is not null)
            {
                scheduler.Dispose();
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

        IPracticeOutputScheduler? prev = _outputScheduler;
        bool prevOwned = _ownsOutputScheduler;
        if (prev is not null)
        {
            prev.CancelPending();
            (prev as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
        }
        _outputScheduler = scheduler;
        _ownsOutputScheduler = scheduler is not null && ownsScheduler;
        if (prevOwned && prev is not null)
        {
            prev.Dispose();
        }

        if (_outputScheduler is not null)
        {
            _outputGeneration = _outputScheduler.CancelPending();
            (_outputScheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
            _scheduledOutput.Clear(null);
            _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _autoPlayCursor;
            _metronome.ResetScheduledPlaybackCursor(_songTimeMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            _metronome.ResetScheduledCountInCursor();
            _confirmedDispatchedCountInBeatIndex = _metronome.FiredCountInBeats;
            if (_outputScheduler is StopwatchOutputScheduler sw && _midiOutput is not null)
            {
                sw.SetMidiOutput(_midiOutput);
            }
        }
    }

    /// <summary>Computes the earliest upcoming <see cref="System.Diagnostics.Stopwatch"/> timestamp requiring an engine wake.</summary>
    public bool TryGetNextWakeTicks(long nowTicks, out long nextWakeTicks)
    {
        bool hasWake = Snapshot.HasAnyActiveFlash;
        long earliestTicks = hasWake ? nowTicks + Math.Max(1L, _clock.MillisecondsToTicks(16.0)) : long.MaxValue;
        if (_song is null)
        {
            nextWakeTicks = hasWake ? Math.Max(nowTicks, earliestTicks) : 0L;
            return hasWake;
        }

        if (_state == PracticeState.ReadyCountdown)
        {
            long deadlineTicks = _readyCountdownStartTicks + _readyCountdownDurationTicks;
            earliestTicks = Math.Min(earliestTicks, deadlineTicks);
            long oneSecondTicks = Math.Max(1L, _clock.MillisecondsToTicks(1000.0));
            long elapsedTicks = Math.Max(0L, nowTicks - _readyCountdownStartTicks);
            long nextSecondBoundaryTicks = _readyCountdownStartTicks + ((elapsedTicks / oneSecondTicks) + 1) * oneSecondTicks;
            if (nextSecondBoundaryTicks < deadlineTicks)
            {
                earliestTicks = Math.Min(earliestTicks, nextSecondBoundaryTicks);
            }
            nextWakeTicks = Math.Max(nowTicks, earliestTicks);
            return true;
        }

        if (_state == PracticeState.CountingIn)
        {
            earliestTicks = Math.Min(earliestTicks, _countInAnchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (_metronome.CountInTotalSongMs - _countInAnchorElapsedSongMs) / _tempoScale)));
            if (_metronome.TryPeekNextCountInBeatElapsedSongMs(out double nextBeatMs))
            {
                earliestTicks = Math.Min(earliestTicks, _countInAnchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (nextBeatMs - _countInAnchorElapsedSongMs) / _tempoScale)));
            }
            if (_outputScheduler is null && _metronome.HasActiveClick)
            {
                earliestTicks = Math.Min(earliestTicks, _metronome.ActiveClickOffTicks);
            }
            nextWakeTicks = Math.Max(nowTicks, earliestTicks);
            return true;
        }

        if (_state == PracticeState.Playing)
        {
            double earliestSongMs = _loop.IsEnabled ? _loop.EndTimeMs : ComputeCompletionSongMs();
            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordAnchorMs))
            {
                earliestSongMs = Math.Min(earliestSongMs, chordAnchorMs);
            }
            ReadOnlySpan<SongNote> notes = _song.NotesSpan;
            if (_autoPlayCursor < notes.Length && (!_loop.IsEnabled || notes[_autoPlayCursor].StartTick < _loop.EndTick))
            {
                earliestSongMs = Math.Min(earliestSongMs, notes[_autoPlayCursor].StartTimeMs);
            }
            if (ShouldDispatchSongControlChanges())
            {
                ReadOnlySpan<SongControlChange> controlChanges = _song.ControlChangesSpan;
                if (_controlChangeCursor < controlChanges.Length && (!_loop.IsEnabled || controlChanges[_controlChangeCursor].Tick < _loop.EndTick))
                {
                    earliestSongMs = Math.Min(earliestSongMs, controlChanges[_controlChangeCursor].TimeMs);
                }
            }
            if (_activeOutput.TryGetEarliestEndMs(out double activeEndMs))
            {
                earliestSongMs = Math.Min(earliestSongMs, activeEndMs);
            }
            if (_metronomeEnabled && _metronome.TryPeekNextPlaybackBeatSongMs(_loop.IsEnabled, _loop.EndTimeMs, out double nextBeatSongMs))
            {
                earliestSongMs = Math.Min(earliestSongMs, nextBeatSongMs);
            }

            if (_mode == PracticeMode.PlayAlong)
            {
                ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
                ReadOnlySpan<bool> skipped = _grader.SkippedNotes;
                ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
                double startChordNoLatencyEndMs = _grader.StartChordNoLatencyEndMs;
                for (int i = Math.Max(0, _graderSearchStartIndex); i < Math.Min(grades.Length, notes.Length); i++)
                {
                    SongNote note = notes[i];
                    if (_loop.IsEnabled && note.StartTick >= _loop.EndTick)
                    {
                        break;
                    }
                    if (grades[i] == NoteGrade.Pending && !skipped[i] && (!_loop.IsEnabled || note.StartTick >= _loop.StartTick) && HandSplitter.IsHandActive(noteHands[i], _hand))
                    {
                        double latencyOffset = note.StartTimeMs <= startChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                        double expireSlack = (_grader.Windows.OkMs + latencyOffset) * _tempoScale;
                        earliestSongMs = Math.Min(earliestSongMs, note.StartTimeMs + expireSlack);
                        break;
                    }
                }
            }

            earliestTicks = Math.Min(earliestTicks, SongMsToTicks(earliestSongMs));
            if (_outputScheduler is null && _metronome.HasActiveClick)
            {
                earliestTicks = Math.Min(earliestTicks, _metronome.ActiveClickOffTicks);
            }
            nextWakeTicks = Math.Max(nowTicks, earliestTicks);
            return true;
        }

        nextWakeTicks = hasWake ? Math.Max(nowTicks, earliestTicks) : 0L;
        return hasWake;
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
        try
        {
            Stop();
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Stopping playback during PracticeEngine.Dispose failed.", ex); }
        ReleaseTimerResolutionScope();
        IPracticeOutputScheduler? scheduler = _outputScheduler;
        bool owns = _ownsOutputScheduler;
        _outputScheduler = null;
        _ownsOutputScheduler = false;
        if (scheduler is not null)
        {
            try
            {
                scheduler.CancelPending();
                (scheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
            }
            catch (Exception ex) { AppLog.Warn(LogCategory, "Cancelling output scheduler during PracticeEngine.Dispose failed.", ex); }
            if (owns)
            {
                try
                {
                    scheduler.Dispose();
                }
                catch (Exception ex) { AppLog.Error(LogCategory, "Disposing owned output scheduler during PracticeEngine.Dispose failed.", ex); }
            }
        }

        try
        {
            FlushPersistence();
        }
        catch (Exception ex) { AppLog.Error(LogCategory, "Flushing persistence during PracticeEngine.Dispose failed.", ex); }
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
        _wasPausedDuringCountIn = _hasSeekedWhileStopped = false;
        _state = PracticeState.Completed;
        ReleaseTimerResolutionScope();
        PracticeRunResult result = BuildAndPersistRunResult();
        SyncSnapshot();
        RunCompleted?.Invoke(result);
        return result;
    }

    /// <summary>Advances the practice engine to <paramref name="nowTicks"/> and updates <see cref="Snapshot"/> with zero heap allocations.</summary>
    public void Update(long nowTicks)
    {
        double deltaRealMs = _hasUpdated ? _clock.TicksToMilliseconds(Math.Max(0L, nowTicks - _lastUpdateTicks)) : 0.0;
        _lastUpdateTicks = nowTicks;
        _hasUpdated = true;
        Snapshot.DecayFlashes(deltaRealMs);
        if (_outputScheduler is null)
        {
            _metronome.UpdateClickNoteOff(_midiOutput, nowTicks);
        }

        int deferredCount = _drainBuffer.Count;
        int drainedCount = _inputQueue.DrainTo(_drainBuffer, out long resetSequence, out bool queueSustainPressed, out int queueSustainValue);
        if (resetSequence != _lastInputResetSequence)
        {
            _lastInputResetSequence = resetSequence;
            if (deferredCount > 0)
            {
                if (drainedCount > 0)
                {
                    for (int i = 0; i < drainedCount; i++)
                    {
                        _drainBuffer[i] = _drainBuffer[deferredCount + i];
                    }
                    _drainBuffer.RemoveRange(drainedCount, deferredCount);
                }
                else
                {
                    _drainBuffer.Clear();
                }
            }

            Snapshot.ClearInputKeys();
            Snapshot.IsSustainPressed = queueSustainPressed;
            Snapshot.SustainPedalValue = queueSustainValue;
            Array.Clear(_waitInputNoteOnTicks);
            Array.Clear(_waitInputConsumed);
        }

        if (_drainBuffer.Count > 1)
        {
            InsertionSortByTimestamp(_drainBuffer);
        }
        if (_drainBuffer.Count == 0)
        {
            Snapshot.IsSustainPressed = queueSustainPressed;
            Snapshot.SustainPedalValue = queueSustainValue;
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

        int eventIndex = 0;
        if (_state == PracticeState.CountingIn)
        {
            ProcessCountInPhase(nowTicks, ref eventIndex);
        }
        else if (_state == PracticeState.ReadyCountdown)
        {
            ProcessReadyCountdownPhase(nowTicks, ref eventIndex);
        }
        else if (_state == PracticeState.WaitingForStartKey)
        {
            ProcessWaitingForStartKeyPhase(nowTicks, ref eventIndex);
        }
        if (_state is PracticeState.Playing or PracticeState.WaitingForChord)
        {
            ProcessActivePlaybackPhase(nowTicks, ref eventIndex);
        }
        while (eventIndex < _drainBuffer.Count && _drainBuffer[eventIndex].TimestampTicks <= nowTicks)
        {
            ApplyPassiveInputEvent(_drainBuffer[eventIndex++]);
        }
        RetainUnconsumedEvents(eventIndex);
        ScheduleOutputLookahead(nowTicks);
        SyncSnapshot();
    }

    private void ProcessReadyCountdownPhase(long nowTicks, ref int eventIndex)
    {
        long deadlineTicks = _readyCountdownStartTicks + _readyCountdownDurationTicks;
        while (_state == PracticeState.ReadyCountdown)
        {
            bool hasNextEvt = eventIndex < _drainBuffer.Count && _drainBuffer[eventIndex].TimestampTicks <= nowTicks;
            long stepTargetTicks = hasNextEvt ? Math.Max(_readyCountdownStartTicks, _drainBuffer[eventIndex].TimestampTicks) : Math.Max(_readyCountdownStartTicks, nowTicks);
            if (stepTargetTicks >= deadlineTicks)
            {
                _state = PracticeState.Playing;
                _anchorTicks = deadlineTicks;
                _anchorSongMs = _songTimeMs;
                _playStartedTicks = deadlineTicks;
                MarkAlreadyHeldKeysConsumed();
                break;
            }

            if (!hasNextEvt)
            {
                break;
            }
            MidiInputEvent evt = _drainBuffer[eventIndex++];
            bool isDualDup = evt.IsNoteOn && Snapshot.IsDualLayerDuplicate(evt.Channel, evt.NoteNumber, evt.TimestampTicks, _dualLayerWindowTicks);
            ApplyPassiveInputEvent(evt, isDualDup);
        }
    }

    private void ProcessWaitingForStartKeyPhase(long nowTicks, ref int eventIndex)
    {
        if (_song is null)
        {
            return;
        }
        while (_state == PracticeState.WaitingForStartKey && eventIndex < _drainBuffer.Count)
        {
            MidiInputEvent evt = _drainBuffer[eventIndex];
            if (evt.TimestampTicks > nowTicks)
            {
                break;
            }
            eventIndex++;
            bool isDualDup = evt.IsNoteOn && Snapshot.IsDualLayerDuplicate(evt.Channel, evt.NoteNumber, evt.TimestampTicks, _dualLayerWindowTicks);
            ApplyPassiveInputEvent(evt, isDualDup);

            if (evt.IsNoteOn && !isDualDup && evt.TimestampTicks >= _playStartedTicks && Snapshot.IsWaitTargetKey(evt.NoteNumber))
            {
                Snapshot.ClearWaitKeys();
                _state = PracticeState.Playing;
                _anchorSongMs = _songTimeMs;
                _anchorTicks = evt.TimestampTicks;
                _playStartedTicks = evt.TimestampTicks;

                if (Math.Abs(_waitStartKeyAnchorMs - _songTimeMs) <= WaitChordToleranceMs)
                {
                    double matchedStartMs = _waitStartKeyAnchorMs;
                    ReadOnlySpan<SongNote> notes = _song.NotesSpan;
                    ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
                    ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
                    ReadOnlySpan<bool> skipped = _grader.SkippedNotes;
                    int searchStart = FindFirstNoteIndexAtOrAfterMs(notes, _waitStartKeyAnchorMs);
                    for (int i = searchStart; i < notes.Length; i++)
                    {
                        SongNote note = notes[i];
                        if ((_loop.IsEnabled && note.StartTick >= _loop.EndTick) || note.StartTimeMs - _waitStartKeyAnchorMs > WaitChordToleranceMs)
                        {
                            break;
                        }
                        if ((_loop.IsEnabled && note.StartTick < _loop.StartTick)
                            || grades[i] != NoteGrade.Pending || skipped[i]
                            || !HandSplitter.IsHandActive(noteHands[i], _hand))
                        {
                            continue;
                        }
                        if (note.NoteNumber == evt.NoteNumber)
                        {
                            matchedStartMs = note.StartTimeMs;
                            break;
                        }
                    }

                    _grader.SetStartChordNoLatencyEndMs(_waitStartKeyAnchorMs + WaitChordToleranceMs);
                    GradeAndFlashInputNote(
                        evt,
                        (matchedStartMs - _anchorSongMs) / _tempoScale,
                        _anchorSongMs,
                        _songTimeMs,
                        ResolveBarNumberAt(_songTimeMs));
                }
                break;
            }
        }
    }

    private void ProcessCountInPhase(long nowTicks, ref int eventIndex)
    {
        double totalCountInSongMs = _metronome.CountInTotalSongMs;
        while (_state == PracticeState.CountingIn)
        {
            bool hasNextEvt = eventIndex < _drainBuffer.Count && _drainBuffer[eventIndex].TimestampTicks <= nowTicks;
            long stepTargetTicks = hasNextEvt ? Math.Max(_countInAnchorTicks, _drainBuffer[eventIndex].TimestampTicks) : Math.Max(_countInAnchorTicks, nowTicks);
            double elapsedSongMs = ComputeCountInElapsedSongMs(stepTargetTicks);
            while (_metronome.TryGetNextCountInBeat(elapsedSongMs, out MetronomeBeatEvent beatEvt))
            {
                EmitMetronomeBeat(beatEvt, stepTargetTicks);
            }

            if (elapsedSongMs >= totalCountInSongMs)
            {
                _anchorTicks = stepTargetTicks - _clock.MillisecondsToTicks((elapsedSongMs - totalCountInSongMs) / _tempoScale);
                _anchorSongMs = _songTimeMs = _metronome.CountInTargetSongMs;
                _state = PracticeState.Playing;
                break;
            }

            if (!hasNextEvt)
            {
                break;
            }
            MidiInputEvent evt = _drainBuffer[eventIndex++];
            bool isDualDup = evt.IsNoteOn && Snapshot.IsDualLayerDuplicate(evt.Channel, evt.NoteNumber, evt.TimestampTicks, _dualLayerWindowTicks);
            ApplyPassiveInputEvent(evt, isDualDup);
            if (_mode == PracticeMode.PlayAlong && evt.IsNoteOn && !isDualDup && _song is not null)
            {
                double remainingRealMs = (totalCountInSongMs - elapsedSongMs) / _tempoScale;
                if (remainingRealMs <= Math.Max(0.0, _grader.Windows.OkMs - _grader.Windows.LatencyOffsetMs))
                {
                    GradeAndFlashInputNote(evt, -remainingRealMs, _metronome.CountInTargetSongMs, _metronome.CountInTargetSongMs, _metronome.CountInBarNumber);
                }
            }
        }
    }

    private void ProcessActivePlaybackPhase(long nowTicks, ref int eventIndex)
    {
        if (_song is null)
        {
            return;
        }
        while (_state is PracticeState.Playing or PracticeState.WaitingForChord)
        {
            bool hasNextEvt = eventIndex < _drainBuffer.Count && _drainBuffer[eventIndex].TimestampTicks <= nowTicks;
            if (_state == PracticeState.WaitingForChord)
            {
                if (!hasNextEvt)
                {
                    break;
                }
                HandleEventDuringWait(_drainBuffer[eventIndex++], nowTicks);
                continue;
            }

            long stepTargetTicks = hasNextEvt ? Math.Max(_anchorTicks, _drainBuffer[eventIndex].TimestampTicks) : Math.Max(_anchorTicks, nowTicks);
            double targetSongMs = ComputePlayingSongMs(stepTargetTicks);

            if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordAnchorMs) && targetSongMs >= chordAnchorMs)
            {
                long chordReachTicks = Math.Min(stepTargetTicks, SongMsToTicks(chordAnchorMs));
                AdvancePlayingWindow(chordAnchorMs, chordReachTicks, allowLoopOrCompletion: false);
                EnterWaitState(chordAnchorMs, chordReachTicks);
                if (_state == PracticeState.WaitingForChord && hasNextEvt && _drainBuffer[eventIndex].TimestampTicks >= _waitEnteredTicks)
                {
                    HandleEventDuringWait(_drainBuffer[eventIndex++], nowTicks);
                }
                continue;
            }

            AdvancePlayingWindow(targetSongMs, stepTargetTicks, allowLoopOrCompletion: true, hasPendingEventAtTarget: hasNextEvt);
            if (_state != PracticeState.Playing || !hasNextEvt)
            {
                if (_state != PracticeState.Playing)
                {
                    continue;
                }
                break;
            }

            MidiInputEvent nextEvt = _drainBuffer[eventIndex++];
            bool isDualDup = nextEvt.IsNoteOn && Snapshot.IsDualLayerDuplicate(nextEvt.Channel, nextEvt.NoteNumber, nextEvt.TimestampTicks, _dualLayerWindowTicks);
            ApplyPassiveInputEvent(nextEvt, isDualDup);
            if (_state == PracticeState.Playing && _mode == PracticeMode.PlayAlong && nextEvt.IsNoteOn && !isDualDup)
            {
                GradeAndFlashInputNote(nextEvt, _clock.TicksToMilliseconds(nextEvt.TimestampTicks - _anchorTicks), _anchorSongMs, _songTimeMs, ResolveBarNumberAt(_songTimeMs));
            }
        }
    }

    private void GradeAndFlashInputNote(MidiInputEvent evt, double inputRealMs, double anchorSongMs, double songTimeMs, int barNumber)
    {
        bool hit = _grader.ProcessNoteOnAtTime(_song!, Snapshot.NoteHands, _hand, evt.NoteNumber, inputRealMs, anchorSongMs, _tempoScale,
            _loop.IsEnabled, _loop.StartTick, _loop.EndTick, barNumber, songTimeMs, ref _graderSearchStartIndex, out int matchedIdx, out NoteGrade grade,
            out bool recordedWrongNote, Snapshot);
        if (hit)
        {
            _waitInputConsumed[evt.NoteNumber] = true;
            Snapshot.SetNoteGrade(matchedIdx, grade);
            Snapshot.TriggerHitFlash(evt.NoteNumber, grade);
        }
        else
        {
            Snapshot.TriggerMissFlash(evt.NoteNumber);
            if (recordedWrongNote)
            {
                Snapshot.RecordWrongNoteMarker(evt.NoteNumber, songTimeMs, barNumber);
            }
        }
    }

    private void AdvancePlayingWindow(double targetSongMs, long targetTicks, bool allowLoopOrCompletion, bool hasPendingEventAtTarget = false)
    {
        if (_song is null)
        {
            return;
        }
        if (allowLoopOrCompletion && _loop.IsEnabled && _loop.DurationMs > 0.0)
        {
            if (targetSongMs >= _loop.EndTimeMs && _state == PracticeState.Playing)
            {
                long wrapTicks = targetTicks - _clock.MillisecondsToTicks((targetSongMs - _loop.EndTimeMs) / _tempoScale);
                StepAudioAndGradingTo(_loop.EndTimeMs, wrapTicks, isEndBoundary: true);
                HandleLoopWrap(wrapTicks);
                targetSongMs = ComputePlayingSongMs(targetTicks);
                if (targetSongMs >= _loop.EndTimeMs)
                {
                    _anchorTicks = targetTicks;
                    _anchorSongMs = targetSongMs = _loop.StartTimeMs;
                }
                if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double nextChordMs) && targetSongMs >= nextChordMs)
                {
                    long chordReachTicks = Math.Min(targetTicks, SongMsToTicks(nextChordMs));
                    StepAudioAndGradingTo(nextChordMs, chordReachTicks, isEndBoundary: false);
                    EnterWaitState(nextChordMs, chordReachTicks);
                    return;
                }
            }
        }
        else if (allowLoopOrCompletion && !_loop.IsEnabled)
        {
            double completionMs = ComputeCompletionSongMs();
            if (hasPendingEventAtTarget ? targetSongMs > completionMs + 1e-9 : targetSongMs >= completionMs)
            {
                StepAudioAndGradingTo(_song.DurationMs, targetTicks, isEndBoundary: true);
                CompleteSongNaturally();
                return;
            }
        }

        StepAudioAndGradingTo(targetSongMs, targetTicks, isEndBoundary: false);
    }

    private void StepAudioAndGradingTo(double songTimeMs, long currentTicks, bool isEndBoundary)
    {
        if (_song is null)
        {
            return;
        }
        _songTimeMs = songTimeMs;
        TurnOffExpiredActiveNotes(songTimeMs);

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        while (_autoPlayCursor < notes.Length)
        {
            SongNote note = notes[_autoPlayCursor];
            if ((_loop.IsEnabled && note.StartTick >= _loop.EndTick) || (isEndBoundary && _loop.IsEnabled && note.StartTimeMs >= _loop.EndTimeMs - 1e-6) || note.StartTimeMs > songTimeMs + 1e-6)
            {
                break;
            }
            _autoPlayCursor++;
            if (_loop.IsEnabled && note.StartTick < _loop.StartTick)
            {
                continue;
            }
            if (HandSplitter.ShouldAutoPlay(noteHands[_autoPlayCursor - 1], _mode, _hand, _autoPlayInactiveHand))
            {
                double effectiveEndMs = Math.Max(note.EndTimeMs, note.StartTimeMs + MinStaccatoOutputMs);
                if (!isEndBoundary && effectiveEndMs > songTimeMs)
                {
                    DispatchAutoPlayNoteOn(note.Channel, note.NoteNumber, note.Velocity, effectiveEndMs);
                }
            }
        }

        ReadOnlySpan<SongControlChange> controlChanges = _song.ControlChangesSpan;
        bool dispatchCc = ShouldDispatchSongControlChanges();
        while (_controlChangeCursor < controlChanges.Length)
        {
            SongControlChange cc = controlChanges[_controlChangeCursor];
            if ((_loop.IsEnabled && cc.Tick >= _loop.EndTick) || (isEndBoundary && _loop.IsEnabled && cc.TimeMs >= _loop.EndTimeMs - 1e-6) || cc.TimeMs > songTimeMs + 1e-6)
            {
                break;
            }
            _controlChangeCursor++;
            if (isEndBoundary || (_loop.IsEnabled && cc.Tick < _loop.StartTick) || !dispatchCc || cc.Controller != 64)
            {
                continue;
            }
            int ch = cc.Channel & 0x0F;
            int val = cc.Value & 0x7F;
            _midiOutput?.SendControlChange(ch, 64, val);
            _usedOutputChannelMask |= (ushort)(1 << ch);
            if (val >= 64)
            {
                _activeSustainOutputChannelMask |= (ushort)(1 << ch);
            }
            else
            {
                _activeSustainOutputChannelMask &= (ushort)~(1 << ch);
            }
        }

        while (_metronome.TryGetNextPlaybackBeat(songTimeMs, _loop.IsEnabled, _loop.EndTimeMs, out MetronomeBeatEvent beatEvt))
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

        if (_mode == PracticeMode.PlayAlong)
        {
            double nowRealMs = _clock.TicksToMilliseconds(Math.Max(0L, currentTicks - _anchorTicks));
            while (_grader.TryExpireNextMissedNote(_song, noteHands, _hand, nowRealMs, _anchorSongMs, _tempoScale,
                _loop.IsEnabled, _loop.StartTick, _loop.EndTick, ref _graderSearchStartIndex, out int expiredIdx, out int expiredPitch))
            {
                Snapshot.SetNoteGrade(expiredIdx, NoteGrade.Miss);
                Snapshot.TriggerMissFlash(expiredPitch);
            }
        }
    }

    private void HandleLoopWrap(long wrapTicks)
    {
        if (_song is null)
        {
            return;
        }
        if (_mode != PracticeMode.Listen)
        {
            _grader.ExpireRemainingPendingAsMiss(_song, Snapshot.NoteHands, _hand, true, _loop.StartTick, _loop.EndTick, Snapshot);
        }
        SilenceOutputNotes();

        PracticeRunResult passResult = BuildPassOrRunResult();
        LastRunResult = Snapshot.LastRunResult = passResult;
        if (_mode != PracticeMode.Listen && passResult.TotalExpectedNotes > 0)
        {
            PersistRunResult(passResult);
            if (_speedTrainer.EvaluatePass(passResult.AccuracyPercent, passResult.TotalExpectedNotes, _tempoPercent, out int nextTempoPercent))
            {
                _tempoPercent = nextTempoPercent;
                _tempoScale = nextTempoPercent / 100.0;
            }
        }

        ResetRunState(_loop.StartTimeMs);
        _anchorSongMs = _loop.StartTimeMs;
        _anchorTicks = wrapTicks;
        LoopPassCompleted?.Invoke(passResult);
        RunCompleted?.Invoke(passResult);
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
        _songTimeMs = _song.DurationMs;
        _state = PracticeState.Completed;
        ReleaseTimerResolutionScope();
        PracticeRunResult result = BuildAndPersistRunResult();
        SyncSnapshot();
        RunCompleted?.Invoke(result);
    }

    private PracticeRunResult BuildAndPersistRunResult()
    {
        PracticeRunResult result = BuildPassOrRunResult();
        LastRunResult = Snapshot.LastRunResult = result;
        if (_mode != PracticeMode.Listen && result.TotalExpectedNotes > 0)
        {
            PersistRunResult(result);
        }
        return result;
    }

    private PracticeRunResult BuildPassOrRunResult() => _grader.BuildResult(_song!, _mode, _hand, _loop, _tempoPercent, DateTime.UtcNow);

    private void PersistRunResult(PracticeRunResult result)
    {
        if (_asyncPersistenceEnabled)
        {
            _runHistoryStore?.EnqueueRecordRun(result);
            if (_runHistoryStore is null || !_runHistoryStore.HasLibraryService)
            {
                _libraryService?.EnqueueUpdatePracticeStats(result.SongId, result.CompletedUtc, result.AccuracyPercent);
            }
        }
        else
        {
            _runHistoryStore?.RecordRun(result);
            if (_runHistoryStore is null || !_runHistoryStore.HasLibraryService)
            {
                _libraryService?.UpdatePracticeStats(result.SongId, result.CompletedUtc, result.AccuracyPercent);
            }
        }
    }

    private bool TryFindNextWaitChord(out double chordAnchorMs)
    {
        if (_song is not null)
        {
            ReadOnlySpan<SongNote> notes = _song.NotesSpan;
            ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
            ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
            for (int i = Math.Max(0, _waitMinNoteIndex); i < notes.Length; i++)
            {
                SongNote note = notes[i];
                if (_loop.IsEnabled && note.StartTick >= _loop.EndTick)
                {
                    break;
                }
                if (note.StartTimeMs < _songTimeMs - 1e-6)
                {
                    continue;
                }
                if (grades[i] == NoteGrade.Pending && HandSplitter.IsHandActive(noteHands[i], _hand) && (!_loop.IsEnabled || note.StartTick >= _loop.StartTick))
                {
                    chordAnchorMs = note.StartTimeMs;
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
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
        int distinctPitches = 0;
        double latestOnsetMs = chordAnchorMs;

        for (int i = Math.Max(0, _waitMinNoteIndex); i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if ((_loop.IsEnabled && note.StartTick >= _loop.EndTick) || note.StartTimeMs - chordAnchorMs > WaitChordToleranceMs)
            {
                break;
            }
            if (note.StartTimeMs < chordAnchorMs - 1e-6 || grades[i] != NoteGrade.Pending
                || !HandSplitter.IsHandActive(noteHands[i], _hand) || (_loop.IsEnabled && note.StartTick < _loop.StartTick))
            {
                continue;
            }
            if (_waitChordNoteCount < _waitChordNoteIndices.Length)
            {
                _waitChordNoteIndices[_waitChordNoteCount++] = i;
            }
            if (note.StartTimeMs > latestOnsetMs)
            {
                latestOnsetMs = note.StartTimeMs;
            }
            if (!Snapshot.IsWaitTargetKey(note.NoteNumber))
            {
                Snapshot.SetWaitTargetKey(note.NoteNumber, true);
                distinctPitches++;
            }
        }

        _waitChordAnchorMs = _songTimeMs = chordAnchorMs;
        _waitChordLatestOnsetMs = latestOnsetMs;
        _waitChordTotalDistinctPitches = distinctPitches;
        _waitEnteredTicks = chordReachTicks;
        _state = PracticeState.WaitingForChord;
        Snapshot.IsWaitingForChord = true;
        Snapshot.WaitChordTimeMs = chordAnchorMs;

        int remaining = distinctPitches;
        long anticipationTicks = _clock.MillisecondsToTicks(WaitAnticipationMs);
        for (int k = 0; k < _waitChordNoteCount; k++)
        {
            int noteIdx = _waitChordNoteIndices[k];
            int pitch = notes[noteIdx].NoteNumber;
            if (!Snapshot.IsWaitTargetKey(pitch) || Snapshot.IsWaitSatisfiedKey(pitch))
            {
                continue;
            }
            if (!Snapshot.ActiveInputKeys[pitch] || _waitInputConsumed[pitch])
            {
                continue;
            }
            long pressedTicks = _waitInputNoteOnTicks[pitch];
            if (pressedTicks >= _playStartedTicks && pressedTicks <= chordReachTicks && (chordReachTicks - pressedTicks) <= anticipationTicks)
            {
                Snapshot.SetWaitSatisfiedKey(pitch, true);
                remaining = Math.Max(0, remaining - 1);
                _waitInputConsumed[pitch] = true;
                for (int j = k; j < _waitChordNoteCount; j++)
                {
                    int matchIdx = _waitChordNoteIndices[j];
                    if (notes[matchIdx].NoteNumber == pitch && _grader.NoteGrades[matchIdx] == NoteGrade.Pending)
                    {
                        _grader.RecordWaitModeHit(matchIdx);
                        Snapshot.SetNoteGrade(matchIdx, NoteGrade.Perfect);
                    }
                }
                Snapshot.TriggerHitFlash(pitch, NoteGrade.Perfect);
            }
        }

        Snapshot.WaitRemainingPitchCount = remaining;
        if (distinctPitches > 0 && remaining == 0)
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
        bool isDualDup = evt.IsNoteOn && Snapshot.IsDualLayerDuplicate(evt.Channel, evt.NoteNumber, evt.TimestampTicks, _dualLayerWindowTicks);
        ApplyPassiveInputEvent(evt, isDualDup);
        if (evt.TimestampTicks < _waitEnteredTicks)
        {
            return;
        }

        int pitch = evt.NoteNumber;
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        if (evt.IsNoteOff)
        {
            if (_waitChordTotalDistinctPitches > 1 && Snapshot.IsWaitTargetKey(pitch) && Snapshot.IsWaitSatisfiedKey(pitch) && !Snapshot.ActiveInputKeys[pitch] && ShouldEnforceSimultaneousHold(notes, pitch))
            {
                Snapshot.SetWaitSatisfiedKey(pitch, false);
                Snapshot.WaitRemainingPitchCount++;
                _waitInputConsumed[pitch] = false;
                for (int k = 0; k < _waitChordNoteCount; k++)
                {
                    int noteIdx = _waitChordNoteIndices[k];
                    if (notes[noteIdx].NoteNumber == pitch)
                    {
                        _grader.RevertWaitModeHit(noteIdx);
                        Snapshot.SetNoteGrade(noteIdx, NoteGrade.Pending);
                    }
                }
            }
            return;
        }

        if (!evt.IsNoteOn || isDualDup)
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

            Snapshot.SetWaitSatisfiedKey(pitch, true);
            Snapshot.WaitRemainingPitchCount = Math.Max(0, Snapshot.WaitRemainingPitchCount - 1);
            _waitInputConsumed[pitch] = true;
            for (int k = 0; k < _waitChordNoteCount; k++)
            {
                int noteIdx = _waitChordNoteIndices[k];
                if (notes[noteIdx].NoteNumber == pitch && _grader.NoteGrades[noteIdx] == NoteGrade.Pending)
                {
                    _grader.RecordWaitModeHit(noteIdx);
                    Snapshot.SetNoteGrade(noteIdx, NoteGrade.Perfect);
                }
            }

            Snapshot.TriggerHitFlash(pitch, NoteGrade.Perfect);
            if (Snapshot.WaitRemainingPitchCount == 0)
            {
                CompleteWaitChordAndResumePlaying(_waitChordAnchorMs, Math.Clamp(evt.TimestampTicks, _waitEnteredTicks, Math.Max(_waitEnteredTicks, nowTicks)));
            }
        }
        else
        {
            int barNumber = ResolveBarNumberAt(_waitChordAnchorMs);
            _grader.RecordWrongNoteAt(barNumber, _waitChordAnchorMs);
            Snapshot.TriggerMissFlash(pitch);
            Snapshot.RecordWrongNoteMarker(pitch, _waitChordAnchorMs, barNumber);
        }
    }

    private bool ShouldEnforceSimultaneousHold(ReadOnlySpan<SongNote> notes, int pitch)
    {
        double maxEndMs = double.NegativeInfinity;
        for (int k = 0; k < _waitChordNoteCount; k++)
        {
            SongNote note = notes[_waitChordNoteIndices[k]];
            if (note.NoteNumber == pitch && note.EndTimeMs > maxEndMs)
            {
                maxEndMs = note.EndTimeMs;
            }
        }
        return maxEndMs >= _waitChordLatestOnsetMs - 1e-6;
    }

    private void CompleteWaitChordAndResumePlaying(double chordAnchorMs, long resumeAnchorTicks)
    {
        if (_song is null)
        {
            return;
        }
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        while (_waitMinNoteIndex < notes.Length)
        {
            SongNote c = notes[_waitMinNoteIndex];
            if (!(grades[_waitMinNoteIndex] != NoteGrade.Pending || c.StartTimeMs < chordAnchorMs - 1e-6
                || (c.StartTimeMs <= chordAnchorMs + 1e-6 && !HandSplitter.IsHandActive(noteHands[_waitMinNoteIndex], _hand))
                || (_loop.IsEnabled && c.StartTick < _loop.StartTick)))
            {
                break;
            }
            _waitMinNoteIndex++;
        }

        Snapshot.ClearWaitKeys();
        _waitChordNoteCount = 0;
        _waitChordTotalDistinctPitches = 0;
        _state = PracticeState.Playing;
        _anchorSongMs = _songTimeMs = chordAnchorMs;
        _anchorTicks = resumeAnchorTicks;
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
            _songTimeMs = _anchorSongMs = ComputePlayingSongMs(now);
            _anchorTicks = now;
        }

        int firstIdx = FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs);
        if (_state == PracticeState.Playing)
        {
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = Math.Max(_autoPlayCursor, firstIdx);
            _controlChangeCursor = Math.Max(_controlChangeCursor, FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, _songTimeMs));
            _metronome.AdvancePlaybackCursor(_songTimeMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
        }

        double lateWindowMs = (_grader.Windows.OkMs + _grader.Windows.LatencyOffsetMs) * _tempoScale;
        int graderStart = _mode == PracticeMode.PlayAlong && lateWindowMs < 0.0 ? FindFirstNoteIndexAtOrAfterMs(_song.NotesSpan, _songTimeMs - lateWindowMs) : firstIdx;
        _waitMinNoteIndex = Math.Max(_waitMinNoteIndex, firstIdx);
        _graderSearchStartIndex = graderStart;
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
        else if (_state == PracticeState.WaitingForStartKey)
        {
            if (!TryEnterWaitingForStartKey(_songTimeMs))
            {
                Snapshot.ClearWaitKeys();
                _anchorSongMs = _songTimeMs;
                _anchorTicks = _clock.NowTicks;
                _state = PracticeState.Playing;
            }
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
            _metronome.PrepareCountIn(_song, startMs);
            _confirmedDispatchedCountInBeatIndex = 0;
            _countInAnchorElapsedSongMs = 0.0;
            _countInAnchorTicks = nowTicks;
            _state = PracticeState.CountingIn;
        }
        else if (_mode == PracticeMode.PlayAlong)
        {
            BeginPlayAlongReadinessOrPlaying(startMs, nowTicks);
        }
        else
        {
            _anchorSongMs = _songTimeMs = startMs;
            _anchorTicks = nowTicks;
            _state = PracticeState.Playing;
        }
    }

    private void BeginPlayAlongReadinessOrPlaying(double targetSongMs, long nowTicks)
    {
        _grader.ClearStartChordNoLatency();
        _songTimeMs = _anchorSongMs = targetSongMs;
        _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _autoPlayCursor;
        _metronome.ResetScheduledPlaybackCursor(targetSongMs);
        _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;

        if (_playModeStartReadiness == PlayModeStartReadiness.Countdown)
        {
            Snapshot.ClearWaitKeys();
            if (_playModeCountdownSeconds <= 0)
            {
                _anchorTicks = nowTicks;
                _state = PracticeState.Playing;
            }
            else
            {
                _readyCountdownStartTicks = nowTicks;
                _readyCountdownDurationTicks = _clock.MillisecondsToTicks(_playModeCountdownSeconds * 1000.0);
                _state = PracticeState.ReadyCountdown;
            }
            return;
        }

        if (!TryEnterWaitingForStartKey(targetSongMs))
        {
            Snapshot.ClearWaitKeys();
            _anchorTicks = nowTicks;
            _state = PracticeState.Playing;
        }
    }

    private bool TryEnterWaitingForStartKey(double targetSongMs)
    {
        if (_song is null)
        {
            return false;
        }

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
        ReadOnlySpan<bool> skipped = _grader.SkippedNotes;

        int searchStart = FindFirstNoteIndexAtOrAfterMs(notes, targetSongMs);
        int firstIdx = -1;
        double firstOnsetMs = 0.0;
        for (int i = searchStart; i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if (_loop.IsEnabled && note.StartTick >= _loop.EndTick)
            {
                break;
            }
            if (note.StartTimeMs < targetSongMs - 1e-6 || (_loop.IsEnabled && note.StartTick < _loop.StartTick))
            {
                continue;
            }
            if (grades[i] == NoteGrade.Pending && !skipped[i] && HandSplitter.IsHandActive(noteHands[i], _hand))
            {
                firstIdx = i;
                firstOnsetMs = note.StartTimeMs;
                break;
            }
        }

        if (firstIdx < 0)
        {
            return false;
        }

        Snapshot.ClearWaitKeys();
        int distinctPitches = 0;
        int singlePitch = -1;
        for (int i = firstIdx; i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if ((_loop.IsEnabled && note.StartTick >= _loop.EndTick) || note.StartTimeMs - firstOnsetMs > WaitChordToleranceMs)
            {
                break;
            }
            if ((_loop.IsEnabled && note.StartTick < _loop.StartTick)
                || grades[i] != NoteGrade.Pending || skipped[i]
                || !HandSplitter.IsHandActive(noteHands[i], _hand))
            {
                continue;
            }
            if (!Snapshot.IsWaitTargetKey(note.NoteNumber))
            {
                Snapshot.SetWaitTargetKey(note.NoteNumber, true);
                distinctPitches++;
                singlePitch = distinctPitches == 1 ? note.NoteNumber : -1;
            }
        }

        if (distinctPitches == 0)
        {
            return false;
        }

        _waitStartKeyAnchorMs = firstOnsetMs;
        _state = PracticeState.WaitingForStartKey;
        Snapshot.IsWaitingForStartKey = true;
        Snapshot.WaitStartKeyTimeMs = firstOnsetMs;
        Snapshot.WaitStartKeyPitch = singlePitch;
        Snapshot.WaitStartKeyTargetCount = distinctPitches;
        return true;
    }

    private void RewindPlayAlongToPausePosition(double pauseSongMs)
    {
        if (_song is null)
        {
            return;
        }

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;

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

        int lastActiveIdx = -1;
        for (int i = lo - 1; i >= 0; i--)
        {
            SongNote note = notes[i];
            if (_loop.IsEnabled && (note.StartTick >= _loop.EndTick || note.StartTick < _loop.StartTick || note.StartTimeMs < _loop.StartTimeMs - 1e-6))
            {
                continue;
            }
            if (HandSplitter.IsHandActive(noteHands[i], _hand))
            {
                lastActiveIdx = i;
                break;
            }
        }

        if (lastActiveIdx < 0)
        {
            _songTimeMs = _anchorSongMs = pauseSongMs;
            int firstIdx = FindFirstNoteIndexAtOrAfterMs(notes, pauseSongMs);
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _waitMinNoteIndex = _graderSearchStartIndex = firstIdx;
            _controlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, pauseSongMs);
            _metronome.ResetPlaybackCursor(pauseSongMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            _grader.RewindFrom(firstIdx, pauseSongMs, _song, Snapshot);
            if (firstIdx > 0)
            {
                _grader.MarkPendingNotesSkippedBefore(firstIdx);
            }
            Snapshot.TruncateWrongNoteMarkersFrom(pauseSongMs);
            Snapshot.ClearTransientFeedback();
        }
        else
        {
            double lastOnsetMs = notes[lastActiveIdx].StartTimeMs;
            double chordStartMs = lastOnsetMs;
            for (int j = lastActiveIdx - 1; j >= 0; j--)
            {
                SongNote candidate = notes[j];
                if (_loop.IsEnabled && candidate.StartTick < _loop.StartTick)
                {
                    break;
                }
                if (lastOnsetMs - candidate.StartTimeMs > WaitChordToleranceMs)
                {
                    break;
                }
                if (HandSplitter.IsHandActive(noteHands[j], _hand))
                {
                    chordStartMs = candidate.StartTimeMs;
                }
            }

            double rewindMs = Math.Max(GetStartPositionMs(), chordStartMs);
            int firstIdx = FindFirstNoteIndexAtOrAfterMs(notes, rewindMs);
            _songTimeMs = _anchorSongMs = rewindMs;
            _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _waitMinNoteIndex = _graderSearchStartIndex = firstIdx;
            _controlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, rewindMs);
            _metronome.ResetPlaybackCursor(rewindMs);
            _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
            _currentBarIndex = 0;
            _grader.RewindFrom(firstIdx, rewindMs, _song, Snapshot);
            if (firstIdx > 0)
            {
                _grader.MarkPendingNotesSkippedBefore(firstIdx);
            }
            Snapshot.TruncateWrongNoteMarkersFrom(rewindMs);
            Snapshot.ClearTransientFeedback();
        }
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
            ReadOnlySpan<NoteGrade> grades = _grader.NoteGrades;
            ReadOnlySpan<bool> skipped = _grader.SkippedNotes;
            ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
            double startChordNoLatencyEndMs = _grader.StartChordNoLatencyEndMs;
            for (int i = _lastActiveNoteIndex; i >= Math.Max(0, _graderSearchStartIndex); i--)
            {
                if (grades[i] == NoteGrade.Pending && !skipped[i] && HandSplitter.IsHandActive(noteHands[i], _hand))
                {
                    double latencyOffset = notes[i].StartTimeMs <= startChordNoLatencyEndMs ? 0.0 : _grader.Windows.LatencyOffsetMs;
                    double slack = Math.Max(0.0, _grader.Windows.OkMs + latencyOffset) * _tempoScale;
                    completionMs = Math.Max(completionMs, notes[i].StartTimeMs + slack);
                    break;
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
        _songTimeMs = _anchorSongMs = startMs;
        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        int firstIdx = FindFirstNoteIndexAtOrAfterMs(notes, startMs);
        _autoPlayCursor = _scheduledAutoPlayCursor = _confirmedDispatchedAutoPlayCursor = _waitMinNoteIndex = _graderSearchStartIndex = firstIdx;
        _controlChangeCursor = FindFirstControlChangeIndexAtOrAfterMs(_song.ControlChangesSpan, startMs);
        _waitChordNoteCount = 0;
        _waitChordTotalDistinctPitches = 0;
        _scheduledOutput.Clear(null);
        _grader.Reset(notes.Length, _song.BarsSpan.Length);
        if (firstIdx > 0)
        {
            _grader.MarkPendingNotesSkippedBefore(firstIdx);
        }
        _metronome.ResetPlaybackCursor(startMs);
        _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
        _confirmedDispatchedCountInBeatIndex = 0;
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
        Snapshot.HandAssignmentVersion++;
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
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        for (int i = notes.Length - 1; i >= 0; i--)
        {
            SongNote note = notes[i];
            if (_loop.IsEnabled && (note.StartTick < _loop.StartTick || note.StartTick >= _loop.EndTick))
            {
                continue;
            }
            if (HandSplitter.IsHandActive(noteHands[i], _hand))
            {
                _lastActiveNoteIndex = i;
                break;
            }
        }
    }

    private void DispatchAutoPlayNoteOn(int channel, int noteNumber, int velocity, double endSongMs)
    {
        int ch = channel & 0x0F, pitch = noteNumber & 0x7F, vel = Math.Clamp(velocity, 1, 127);
        _usedOutputChannelMask |= (ushort)(1 << ch);
        if (_activeOutput.ChannelRefCount[(ch << 7) | pitch] > 0 && _outputScheduler is null)
        {
            _midiOutput?.SendNoteOff(ch, pitch);
        }
        Snapshot.SetPlaybackKey(pitch, true);
        if (_outputScheduler is null)
        {
            _midiOutput?.SendNoteOn(ch, pitch, vel);
        }
        if (_activeOutput.Count >= MaxOutputSlots)
        {
            ForceOffActiveSlot(_activeOutput.FindEarliestEndSlot());
        }
        _activeOutput.AddSlot(ch, pitch, endSongMs);
    }

    private void TurnOffExpiredActiveNotes(double songTimeMs)
    {
        int i = 0;
        while (i < _activeOutput.Count)
        {
            if (_activeOutput.Slots[i].EndSongMs <= songTimeMs + 1e-6)
            {
                ForceOffActiveSlot(i);
            }
            else
            {
                i++;
            }
        }
    }

    private void ForceOffActiveSlot(int slotIndex)
    {
        (OutputNoteSlot slot, bool chZero, bool pitchZero) = _activeOutput.RemoveSlot(slotIndex);
        if (chZero && _outputScheduler is null)
        {
            _midiOutput?.SendNoteOff(slot.Channel, slot.NoteNumber);
        }
        if (pitchZero)
        {
            Snapshot.SetPlaybackKey(slot.NoteNumber, false);
        }
    }

    private void SilenceOutputNotes()
    {
        CancelScheduledOutput();
        ushort channelMask = (ushort)(_activeSustainOutputChannelMask | _usedOutputChannelMask);
        if (_midiOutput is not null)
        {
            if (_outputScheduler is StopwatchOutputScheduler sw)
            {
                sw.CopyDispatchedNoteCounts(_schedulerSoundingScratch);
                for (int key = 0; key < _schedulerSoundingScratch.Length; key++)
                {
                    if (_schedulerSoundingScratch[key] > 0)
                    {
                        channelMask |= (ushort)(1 << (key >> 7));
                    }
                }
                for (int ch = 0; ch < 16; ch++)
                {
                    if ((channelMask & (1 << ch)) != 0)
                    {
                        _midiOutput.SendControlChange(ch, 64, 0);
                    }
                }
                for (int key = 0; key < _schedulerSoundingScratch.Length; key++)
                {
                    if (_schedulerSoundingScratch[key] > 0)
                    {
                        _midiOutput.SendNoteOff(key >> 7, key & 0x7F);
                    }
                }
            }
            else
            {
                for (int key = 0; key < _activeOutput.ChannelRefCount.Length; key++)
                {
                    if (_activeOutput.ChannelRefCount[key] > 0)
                    {
                        channelMask |= (ushort)(1 << (key >> 7));
                    }
                }
                for (int ch = 0; ch < 16; ch++)
                {
                    if ((channelMask & (1 << ch)) != 0)
                    {
                        _midiOutput.SendControlChange(ch, 64, 0);
                    }
                }
                for (int key = 0; key < _activeOutput.ChannelRefCount.Length; key++)
                {
                    if (_activeOutput.ChannelRefCount[key] > 0)
                    {
                        _midiOutput.SendNoteOff(key >> 7, key & 0x7F);
                    }
                }
            }
        }
        _activeSustainOutputChannelMask = 0;
        _usedOutputChannelMask = 0;
        _activeOutput.Clear(Snapshot);
        _metronome.SilenceActiveClick(_midiOutput);
        _midiOutput?.SendAllNotesOff();
        (_outputScheduler as StopwatchOutputScheduler)?.ResetDispatchedNoteTracking();
        _confirmedDispatchedAutoPlayCursor = _autoPlayCursor;
        _confirmedDispatchedCountInBeatIndex = _metronome.FiredCountInBeats;
        _confirmedDispatchedPlaybackBeatIndex = _metronome.NextBeatIndex;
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
        _metronome.ResetScheduledPlaybackCursor(_songTimeMs);
        _metronome.ResetScheduledCountInCursor();
    }

    private void CancelAndReconcileScheduledOutput(long nowTicks, double currentSongMs)
    {
        if (_outputScheduler is null)
        {
            return;
        }
        if (_outputScheduler is StopwatchOutputScheduler sw && _song is not null)
        {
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

            if (_state == PracticeState.Playing)
            {
                TurnOffExpiredActiveNotes(currentSongMs);
                _outputGeneration = sw.CancelPendingAndConsumeWatermarks(out int lastNoteIdx, out _, out double lastBeatMs);
                _scheduledOutput.Clear(null);
                sw.CopyDispatchedNoteCounts(_schedulerSoundingScratch);

                ReadOnlySpan<SongNote> notes = _song.NotesSpan;
                ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
                int floor = Math.Max(_confirmedDispatchedAutoPlayCursor, Math.Min(_autoPlayCursor, lastNoteIdx + 1));
                bool prefixResolved = true;

                for (int i = _confirmedDispatchedAutoPlayCursor; i < Math.Min(_autoPlayCursor, notes.Length); i++)
                {
                    if (i <= lastNoteIdx)
                    {
                        if (prefixResolved)
                        {
                            floor = i + 1;
                        }
                        continue;
                    }
                    SongNote n = notes[i];
                    int ch = n.Channel & 0x0F, pitch = n.NoteNumber & 0x7F, key = (ch << 7) | pitch;
                    double endMs = Math.Max(n.EndTimeMs, n.StartTimeMs + MinStaccatoOutputMs);
                    if ((_loop.IsEnabled && n.StartTick < _loop.StartTick) || !HandSplitter.ShouldAutoPlay(noteHands[i], _mode, _hand, _autoPlayInactiveHand)
                        || endMs <= currentSongMs + 1e-6 || _activeOutput.ChannelRefCount[key] == 0)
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

                int reconciledCursor = _autoPlayCursor, maxReconciled = lastNoteIdx >= _autoPlayCursor ? Math.Min(_scheduledAutoPlayCursor - 1, lastNoteIdx) : -1;
                for (int i = _autoPlayCursor; i <= maxReconciled && i < notes.Length; i++)
                {
                    SongNote n = notes[i];
                    reconciledCursor = i + 1;
                    double endMs = Math.Max(n.EndTimeMs, n.StartTimeMs + MinStaccatoOutputMs);
                    if ((_loop.IsEnabled && n.StartTick < _loop.StartTick) || !HandSplitter.ShouldAutoPlay(noteHands[i], _mode, _hand, _autoPlayInactiveHand) || endMs <= currentSongMs + 1e-6)
                    {
                        continue;
                    }
                    int ch = n.Channel & 0x0F, pitch = n.NoteNumber & 0x7F;
                    Snapshot.SetPlaybackKey(pitch, true);
                    if (_activeOutput.Count >= MaxOutputSlots)
                    {
                        ForceOffActiveSlot(_activeOutput.FindEarliestEndSlot());
                    }
                    _activeOutput.AddSlot(ch, pitch, endMs);
                }

                for (int key = 0; key < _schedulerSoundingScratch.Length; key++)
                {
                    while (_schedulerSoundingScratch[key] > _activeOutput.ChannelRefCount[key])
                    {
                        _schedulerSoundingScratch[key]--;
                        _outputScheduler.ScheduleNoteOff(nowTicks, key >> 7, key & 0x7F, _outputGeneration);
                    }
                }

                _autoPlayCursor = _scheduledAutoPlayCursor = reconciledCursor;
                _confirmedDispatchedAutoPlayCursor = Math.Min(reconciledCursor, Math.Max(floor, lastNoteIdx + 1));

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
                return;
            }
        }

        CancelScheduledOutput();
    }

    private void RescheduleActiveOutputNoteOffsAfterTempoChange(long nowTicks)
    {
        if (_outputScheduler is null || _song is null || _state != PracticeState.Playing)
        {
            return;
        }
        _scheduledOutput.CopyFrom(_activeOutput);
        double horizonMs = ComputePlayingSongMs(nowTicks + _outputScheduler.LookaheadTicks), boundaryMs = _loop.IsEnabled ? _loop.EndTimeMs : _song.DurationMs;
        if (_mode == PracticeMode.Wait && TryFindNextWaitChord(out double chordAnchorMs))
        {
            boundaryMs = Math.Min(boundaryMs, chordAnchorMs);
        }
        FlushScheduledOutputNoteOffsUpTo(Math.Min(horizonMs, boundaryMs));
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
            double cappedElapsed = Math.Min(ComputeCountInElapsedSongMs(horizonTicks), _metronome.CountInTotalSongMs);
            long clickDur = _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs);
            while (_metronome.TryGetNextScheduledCountInBeat(cappedElapsed, out double beatElapsedMs, out MetronomeBeatEvent beatEvt))
            {
                long beatTicks = _countInAnchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (beatElapsedMs - _countInAnchorElapsedSongMs) / _tempoScale));
                _outputScheduler.ScheduleMetronomeBeat(beatTicks, beatEvt, true, beatEvt.IsDownbeat, clickDur, _outputGeneration);
            }

            return;
        }

        if (_state != PracticeState.Playing)
        {
            return;
        }
        double currentSongMs = Math.Max(_songTimeMs, ComputePlayingSongMs(nowTicks)), horizonSongMs = ComputePlayingSongMs(horizonTicks);
        double hardBoundary = _loop.IsEnabled ? _loop.EndTimeMs : _song.DurationMs, chordAnchorMs = 0.0;
        bool hasWaitStop = _mode == PracticeMode.Wait && TryFindNextWaitChord(out chordAnchorMs);
        if (hasWaitStop)
        {
            hardBoundary = Math.Min(hardBoundary, chordAnchorMs);
        }
        double targetMaxSongMs = Math.Min(horizonSongMs, hardBoundary);

        ReadOnlySpan<SongNote> notes = _song.NotesSpan;
        ReadOnlySpan<HandAssignment> noteHands = Snapshot.NoteHands;
        while (_scheduledAutoPlayCursor < notes.Length)
        {
            SongNote note = notes[_scheduledAutoPlayCursor];
            if ((_loop.IsEnabled && (note.StartTick >= _loop.EndTick || note.StartTimeMs >= _loop.EndTimeMs - 1e-6))
                || (hasWaitStop && note.StartTimeMs >= chordAnchorMs - 1e-6) || note.StartTimeMs > targetMaxSongMs + 1e-6)
            {
                break;
            }

            int noteIdx = _scheduledAutoPlayCursor++;
            double effectiveEndMs = Math.Max(note.EndTimeMs, note.StartTimeMs + MinStaccatoOutputMs);
            if ((_loop.IsEnabled && note.StartTick < _loop.StartTick) || !HandSplitter.ShouldAutoPlay(noteHands[noteIdx], _mode, _hand, _autoPlayInactiveHand) || effectiveEndMs <= currentSongMs + 1e-6)
            {
                continue;
            }

            FlushScheduledOutputNoteOffsUpTo(note.StartTimeMs);
            int ch = note.Channel & 0x0F, pitch = note.NoteNumber & 0x7F, vel = Math.Clamp(note.Velocity, 1, 127);
            long startTicks = SongMsToTicks(note.StartTimeMs);
            if (_scheduledOutput.ChannelRefCount[(ch << 7) | pitch] > 0)
            {
                _outputScheduler.ScheduleNoteOff(startTicks, ch, pitch, _outputGeneration);
            }
            if (_outputScheduler is StopwatchOutputScheduler sw)
            {
                sw.ScheduleNoteOn(startTicks, ch, pitch, vel, _outputGeneration, noteIdx);
            }
            else
            {
                _outputScheduler.ScheduleNoteOn(startTicks, ch, pitch, vel, _outputGeneration);
            }
            if (_scheduledOutput.Count >= MaxOutputSlots)
            {
                ForceOffScheduledSlot(_scheduledOutput.FindEarliestEndSlot());
            }
            _scheduledOutput.AddSlot(ch, pitch, effectiveEndMs);
        }

        FlushScheduledOutputNoteOffsUpTo(targetMaxSongMs);
        if (_metronomeEnabled)
        {
            double beatLimitMs = hasWaitStop ? Math.Min(targetMaxSongMs, chordAnchorMs - 1e-6) : targetMaxSongMs;
            long clickDur = _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs);
            while (_metronome.TryGetNextScheduledPlaybackBeat(beatLimitMs, _loop.IsEnabled, _loop.EndTimeMs, out MetronomeBeatEvent beatEvt))
            {
                _outputScheduler.ScheduleMetronomeBeat(SongMsToTicks(beatEvt.SongTimeMs), beatEvt, true, beatEvt.IsDownbeat, clickDur, _outputGeneration);
            }
        }
    }

    private void FlushScheduledOutputNoteOffsUpTo(double songTimeMs)
    {
        int i = 0;
        while (i < _scheduledOutput.Count)
        {
            if (_scheduledOutput.Slots[i].EndSongMs <= songTimeMs + 1e-6)
            {
                ForceOffScheduledSlot(i);
            }
            else
            {
                i++;
            }
        }
    }

    private void ForceOffScheduledSlot(int slotIndex)
    {
        (OutputNoteSlot slot, bool chZero, _) = _scheduledOutput.RemoveSlot(slotIndex);
        if (chZero)
        {
            _outputScheduler?.ScheduleNoteOff(SongMsToTicks(slot.EndSongMs), slot.Channel, slot.NoteNumber, _outputGeneration);
        }
    }

    private double ComputePlayingSongMs(long ticks) => _anchorSongMs + _clock.TicksToMilliseconds(Math.Max(0L, ticks - _anchorTicks)) * _tempoScale;
    private double ComputeCountInElapsedSongMs(long ticks) => _countInAnchorElapsedSongMs + _clock.TicksToMilliseconds(Math.Max(0L, ticks - _countInAnchorTicks)) * _tempoScale;
    private long SongMsToTicks(double songMs) => _anchorTicks + _clock.MillisecondsToTicks(Math.Max(0.0, (songMs - _anchorSongMs) / _tempoScale));

    private void EmitMetronomeBeat(MetronomeBeatEvent beatEvt, long nowTicks)
    {
        if (_outputScheduler is null)
        {
            _metronome.TriggerAudibleClick(_midiOutput, beatEvt.IsDownbeat, nowTicks, _clock.MillisecondsToTicks(MetronomeScheduler.ClickDurationMs));
        }
        Snapshot.MetronomePulseSequence++;
        Snapshot.IsMetronomeDownbeat = beatEvt.IsDownbeat;
        Snapshot.MetronomeFlashIntensity = 1.0f;
        if (beatEvt.IsCountIn)
        {
            Snapshot.CountInBeatIndex = beatEvt.BeatInBar;
            Snapshot.CountInTotalBeats = beatEvt.BeatsInBar;
        }
        MetronomeBeat?.Invoke(beatEvt);
    }

    private void ApplyPassiveInputEvent(MidiInputEvent evt, bool isDualDup = false)
    {
        if (evt.IsNoteOn || evt.IsNoteOff)
        {
            Snapshot.SetInputKey(evt.Channel, evt.NoteNumber, evt.IsNoteOn, evt.TimestampTicks);
            if ((uint)evt.NoteNumber < PracticeRenderSnapshot.MidiKeyCount)
            {
                if (evt.IsNoteOn)
                {
                    if (!isDualDup)
                    {
                        _waitInputNoteOnTicks[evt.NoteNumber] = evt.TimestampTicks;
                        _waitInputConsumed[evt.NoteNumber] = false;
                    }
                }
                else if (!Snapshot.ActiveInputKeys[evt.NoteNumber])
                {
                    _waitInputNoteOnTicks[evt.NoteNumber] = 0;
                    _waitInputConsumed[evt.NoteNumber] = false;
                }
            }
        }
        else if (evt.IsSustain)
        {
            Snapshot.IsSustainPressed = evt.IsSustainPressed;
            Snapshot.SustainPedalValue = evt.ControllerValue;
        }
        else if (evt.IsAllNotesOrSoundOff)
        {
            Snapshot.ClearInputChannel(evt.Channel);
            ReadOnlySpan<bool> activeKeys = Snapshot.ActiveInputKeys;
            for (int p = 0; p < activeKeys.Length; p++)
            {
                if (!activeKeys[p])
                {
                    _waitInputNoteOnTicks[p] = 0;
                    _waitInputConsumed[p] = false;
                }
            }
        }
    }

    private bool ShouldDispatchSongControlChanges() => _mode == PracticeMode.Listen || (_hand != PracticeHand.Both && _autoPlayInactiveHand);

    private void MarkAlreadyHeldKeysConsumed()
    {
        ReadOnlySpan<bool> activeKeys = Snapshot.ActiveInputKeys;
        for (int p = 0; p < activeKeys.Length; p++)
        {
            if (activeKeys[p])
            {
                _waitInputConsumed[p] = true;
            }
        }
    }

    private static int FindFirstControlChangeIndexAtOrAfterMs(ReadOnlySpan<SongControlChange> controlChanges, double songMs)
    {
        int lo = 0, hi = controlChanges.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (controlChanges[mid].TimeMs < songMs - 1e-6)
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

    private void SyncSnapshot()
    {
        Snapshot.State = _state;
        Snapshot.Mode = _mode;
        Snapshot.Hand = _hand;
        Snapshot.AutoPlayInactiveHand = _autoPlayInactiveHand;
        Snapshot.CurrentSongMs = _songTimeMs;
        Snapshot.SongDurationMs = _song?.DurationMs ?? 0.0;
        Snapshot.TempoPercent = _tempoPercent;
        Snapshot.MetronomeEnabled = _metronomeEnabled;
        Snapshot.IsCountingIn = _state == PracticeState.CountingIn;
        if (_state == PracticeState.CountingIn)
        {
            Snapshot.CountInTotalBeats = _metronome.CountInNumerator;
            Snapshot.CountInBeatIndex = Math.Max(1, Math.Min(_metronome.CountInNumerator, _metronome.FiredCountInBeats));
            Snapshot.CountInProgress = _metronome.CountInTotalSongMs > 0.0 ? Math.Clamp(ComputeCountInElapsedSongMs(_lastUpdateTicks) / _metronome.CountInTotalSongMs, 0.0, 1.0) : 0.0;
        }
        else if (_state != PracticeState.Paused || !_wasPausedDuringCountIn)
        {
            Snapshot.CountInBeatIndex = 0;
            Snapshot.CountInTotalBeats = 0;
            Snapshot.CountInProgress = 0.0;
        }

        Snapshot.IsReadyCountdown = _state == PracticeState.ReadyCountdown;
        if (_state == PracticeState.ReadyCountdown && _readyCountdownDurationTicks > 0)
        {
            long elapsedTicks = Math.Clamp(_lastUpdateTicks - _readyCountdownStartTicks, 0L, _readyCountdownDurationTicks);
            long remainingTicks = Math.Max(0L, _readyCountdownDurationTicks - elapsedTicks);
            double remainingSeconds = _clock.TicksToMilliseconds(remainingTicks) / 1000.0;
            Snapshot.ReadyCountdownTotalSeconds = _playModeCountdownSeconds;
            Snapshot.ReadyCountdownRemainingSeconds = remainingTicks == 0L
                ? 0
                : Math.Clamp((int)Math.Ceiling(remainingSeconds - 1e-9), 1, Math.Max(1, _playModeCountdownSeconds));
            Snapshot.ReadyCountdownProgress = Math.Clamp((double)elapsedTicks / _readyCountdownDurationTicks, 0.0, 1.0);
        }
        else
        {
            Snapshot.ReadyCountdownRemainingSeconds = 0;
            Snapshot.ReadyCountdownTotalSeconds = 0;
            Snapshot.ReadyCountdownProgress = 0.0;
        }

        if (_state != PracticeState.WaitingForStartKey)
        {
            Snapshot.IsWaitingForStartKey = false;
            Snapshot.WaitStartKeyTimeMs = 0.0;
            Snapshot.WaitStartKeyPitch = -1;
            Snapshot.WaitStartKeyTargetCount = 0;
        }

        Snapshot.IsLoopEnabled = _loop.IsEnabled;
        Snapshot.LoopStartBar = _loop.StartBar;
        Snapshot.LoopEndBar = _loop.EndBar;
        Snapshot.LoopStartMs = _loop.StartTimeMs;
        Snapshot.LoopEndMs = _loop.EndTimeMs;
        Snapshot.IsSpeedTrainerEnabled = _speedTrainer.IsEnabled;
        Snapshot.SpeedTrainerThresholdPercent = _speedTrainer.ThresholdPercent;
        Snapshot.SpeedTrainerCleanPassCount = _speedTrainer.CleanPassCount;
        Snapshot.LastPassAccuracyPercent = _speedTrainer.LastPassAccuracyPercent;

        ReadOnlySpan<BarMarker> bars = _song is not null ? _song.BarsSpan : ReadOnlySpan<BarMarker>.Empty;
        if (bars.Length > 0)
        {
            BarMarker bar = ResolveBarAtSongMs(bars, _songTimeMs);
            Snapshot.CurrentBarNumber = bar.BarNumber;
            Snapshot.ActiveTimeSignatureNumerator = bar.Numerator;
            Snapshot.ActiveTimeSignatureDenominator = bar.Denominator;
            double barDur = bar.EndTimeMs - bar.StartTimeMs;
            Snapshot.CurrentBeatInBar = barDur > 0.0 && bar.Numerator > 0 ? 1 + (int)(Math.Clamp((_songTimeMs - bar.StartTimeMs) / barDur, 0.0, 0.999999) * bar.Numerator) : 1;
        }
        else
        {
            Snapshot.CurrentBarNumber = 1;
            Snapshot.CurrentBeatInBar = 1;
            Snapshot.ActiveTimeSignatureNumerator = 4;
            Snapshot.ActiveTimeSignatureDenominator = 4;
        }

        Snapshot.Combo = _grader.Combo;
        Snapshot.MaxCombo = _grader.MaxCombo;
        Snapshot.PerfectCount = _grader.PerfectCount;
        Snapshot.GoodCount = _grader.GoodCount;
        Snapshot.OkCount = _grader.OkCount;
        Snapshot.MissCount = _grader.MissCount;
        Snapshot.WrongNoteCount = _grader.WrongNoteCount;
        Snapshot.AccuracyPercent = _grader.AccuracyPercent;
    }

    private double GetStartPositionMs() => _loop.IsEnabled ? _loop.StartTimeMs : 0.0;
    private void AcquireTimerResolutionScope()
    {
        if (_timerResolutionScope is not null || _disposed)
        {
            return;
        }
        try
        {
            _timerResolutionScope = _timerResolutionProvider.AcquireHighResolution(1);
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Failed to acquire high-resolution timer period; continuing with default OS timer resolution.", ex); }
    }

    private void ReleaseTimerResolutionScope()
    {
        IDisposable? scope = _timerResolutionScope;
        if (scope is null)
        {
            return;
        }
        _timerResolutionScope = null;
        try
        {
            scope.Dispose();
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Failed to release high-resolution timer period scope.", ex); }
    }
    private void EnsureClockInitialized(long nowTicks)
    {
        if (!_hasUpdated)
        {
            _lastUpdateTicks = nowTicks;
            _hasUpdated = true;
        }
    }
    private void TrimDrainBufferIfOversized()
    {
        if (_drainBuffer.Count == 0 && _drainBuffer.Capacity > InitialDrainCapacity * 4)
        {
            _drainBuffer.Capacity = InitialDrainCapacity;
        }
    }
    private int ResolveBarNumberAt(double songMs)
    {
        ReadOnlySpan<BarMarker> bars = _song!.BarsSpan;
        return bars.Length > 0 ? ResolveBarAtSongMs(bars, songMs).BarNumber : 1;
    }

    private BarMarker ResolveBarAtSongMs(ReadOnlySpan<BarMarker> bars, double songTimeMs)
    {
        int idx = (uint)_currentBarIndex < (uint)bars.Length ? _currentBarIndex : 0;
        if ((idx == 0 || bars[idx].StartTimeMs <= songTimeMs + 1e-6) && (idx + 1 == bars.Length || bars[idx + 1].StartTimeMs > songTimeMs + 1e-6))
        {
            return bars[idx];
        }
        int best = idx + 1 < bars.Length && bars[idx + 1].StartTimeMs <= songTimeMs + 1e-6
            ? (idx + 2 == bars.Length || bars[idx + 2].StartTimeMs > songTimeMs + 1e-6 ? idx + 1 : MetronomeScheduler.FindBarIndexAtSongMs(bars, songTimeMs, idx + 1, bars.Length - 1))
            : (idx > 0 && bars[idx - 1].StartTimeMs <= songTimeMs + 1e-6 && bars[idx].StartTimeMs > songTimeMs + 1e-6 ? idx - 1 : MetronomeScheduler.FindBarIndexAtSongMs(bars, songTimeMs, 0, Math.Max(0, idx - 1)));
        _currentBarIndex = best;
        return bars[best];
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
                events[j + 1] = events[j];
                j--;
            }
            events[j + 1] = key;
        }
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
            if (Count == 0)
            {
                earliestEndMs = 0.0;
                return false;
            }
            earliestEndMs = Slots[FindEarliestEndSlot()].EndSongMs;
            return true;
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
            Count = 0;
            Array.Clear(ChannelRefCount);
            if (_pitchRefCount is not null)
            {
                Array.Clear(_pitchRefCount);
            }
            snapshot?.ClearPlaybackKeys();
        }
    }
}
