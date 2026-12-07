using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;

namespace Stavefall.App.ViewModels;

/// <summary>View model driving the guided tap-along latency calibration dialog over <see cref="LatencyCalibrator"/>.</summary>
public sealed partial class CalibrationViewModel : ObservableObject, IDisposable
{
    private const double ClickGateDurationMs = 40.0;
    private readonly IPracticeClock _clock;
    private readonly MidiDeviceManager _deviceManager;
    private readonly IMetronomeClickPlayer _clickPlayer;
    private readonly Action<double> _onSaveOffset;
    private readonly Action _onClose;
    private readonly Action _requestWake;
    private readonly LatencyCalibrator _calibrator;
    private readonly object _calibratorLock = new();
    private readonly HashSet<AppKey> _heldTapKeys = [];
    private readonly List<MidiInputEvent> _drainBuffer = new(64);

    private int _lastBeatIndex = -1, _lastMatchedTapCount = -1, _lastBeatCounterBeat = -1, _activeClickNote = -1;
    private CalibrationState _lastPhaseState = CalibrationState.Idle;
    private long _clickOffTicks;
    private bool _completionHandled;
    private volatile bool _isOpen, _disposed;

    /// <summary>Initializes a new instance of <see cref="CalibrationViewModel"/>.</summary>
    public CalibrationViewModel(
        IPracticeClock clock, MidiDeviceManager deviceManager, IMetronomeClickPlayer clickPlayer,
        Action<double> onSaveOffset, Action onClose, Action requestWake)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _clickPlayer = clickPlayer ?? throw new ArgumentNullException(nameof(clickPlayer));
        _onSaveOffset = onSaveOffset ?? throw new ArgumentNullException(nameof(onSaveOffset));
        _onClose = onClose ?? throw new ArgumentNullException(nameof(onClose));
        _requestWake = requestWake ?? throw new ArgumentNullException(nameof(requestWake));
        _calibrator = new LatencyCalibrator(_clock);
    }

    /// <summary>Gets the total number of audible/visual beat cues fired during the current or last run.</summary>
    public int BeatCueCount
    {
        get; private set;
    }
    /// <summary>Gets the most recent <see cref="LatencyCalibrationResult"/> produced upon completion.</summary>
    public LatencyCalibrationResult? MeasuredResult
    {
        get; private set;
    }
    /// <summary>Gets a value indicating whether the last completed calibration failed.</summary>
    public bool IsResultFailure => IsCompleted && !IsResultSuccess;

    /// <summary>Gets the current calibration state.</summary>
    [ObservableProperty] private CalibrationState _state = CalibrationState.Idle;
    /// <summary>Gets a value indicating whether calibration is idle and ready to start.</summary>
    [ObservableProperty] private bool _isIdle = true;
    /// <summary>Gets a value indicating whether calibration is currently counting lead-in or listening for taps.</summary>
    [ObservableProperty] private bool _isActive;
    /// <summary>Gets a value indicating whether the current calibration session has completed.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsResultFailure))] private bool _isCompleted;
    /// <summary>Gets or sets the calibration tempo in beats per minute (30–240).</summary>
    [ObservableProperty] private decimal? _bpm = (decimal)LatencyCalibrator.DefaultBpm;
    /// <summary>Gets the human-readable phase header text.</summary>
    [ObservableProperty] private string _phaseText = "Ready to Calibrate";
    /// <summary>Gets the formatted beat counter label.</summary>
    [ObservableProperty] private string _beatCounterText = "4 lead-in beats + 8 target beats";
    /// <summary>Gets the formatted matched tap counter label.</summary>
    [ObservableProperty] private string _matchedTapsText = "Matched taps: 0 / 8 (min 4)";
    /// <summary>Gets the normalized progress within the active beat (0.0–1.0).</summary>
    [ObservableProperty] private double _beatProgress;
    /// <summary>Gets a value indicating whether the visual beat pulse indicator is currently lit.</summary>
    [ObservableProperty] private bool _isBeatFlashing;
    /// <summary>Gets a value indicating whether the current beat cue is a downbeat.</summary>
    [ObservableProperty] private bool _isDownbeat;
    /// <summary>Gets the measured latency offset in milliseconds.</summary>
    [ObservableProperty] private double _resultOffsetMs;
    /// <summary>Gets the formatted measured offset string.</summary>
    [ObservableProperty] private string _resultOffsetText = $"{0.0.ToString("F1", CultureInfo.CurrentCulture)} ms";
    /// <summary>Gets the detailed summary or failure explanation for the completed calibration run.</summary>
    [ObservableProperty] private string _resultDetailsText = "Press Start, listen to the 4 lead-in beats, then tap along with the 8 target beats.";
    /// <summary>Gets a value indicating whether the last completed calibration succeeded.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsResultFailure))] private bool _isResultSuccess;
    /// <summary>Gets a value indicating whether the Save &amp; Apply action is enabled.</summary>
    [ObservableProperty] private bool _canSave;
    /// <summary>Gets the Start/Retry button text.</summary>
    [ObservableProperty] private string _startButtonText = "Start Calibration";

    /// <summary>Prepares the dialog for a new calibration session when opened.</summary>
    public void OpenSession()
    {
        _isOpen = true;
        ResetSession();
    }
    /// <summary>Marks the dialog closed and resets any active calibration state.</summary>
    public void CloseSession()
    {
        _isOpen = false;
        ResetSession();
    }

    /// <summary>Starts a calibration session using <see cref="Bpm"/> and default beat parameters.</summary>
    [RelayCommand]
    public void StartCalibration() => Start(
        Math.Clamp((double)(Bpm ?? (decimal)LatencyCalibrator.DefaultBpm), LatencyCalibrator.MinBpm, LatencyCalibrator.MaxBpm),
        LatencyCalibrator.DefaultLeadInBeats, LatencyCalibrator.DefaultTargetBeats, LatencyCalibrator.DefaultMinRequiredTaps);

    /// <summary>Starts a calibration session with explicit tempo and beat counts.</summary>
    public void Start(
        double bpm = LatencyCalibrator.DefaultBpm, int leadInBeats = LatencyCalibrator.DefaultLeadInBeats,
        int targetBeats = LatencyCalibrator.DefaultTargetBeats, int minRequiredTaps = LatencyCalibrator.DefaultMinRequiredTaps)
    {
        _isOpen = true;
        Bpm = (decimal)Math.Clamp(bpm, LatencyCalibrator.MinBpm, LatencyCalibrator.MaxBpm);
        lock (_calibratorLock)
        {
            _calibrator.Start(bpm, leadInBeats, targetBeats, minRequiredTaps);
            _lastBeatIndex = -1;
            _completionHandled = false;
        }
        ResetUiState(isStart: true);
        StepCalibration();
        _requestWake();
    }

    /// <summary>Advances calibration state from the clock, drains MIDI taps, and emits beat cues.</summary>
    public void StepCalibration()
    {
        if (_disposed)
        {
            return;
        }
        CalibrationProgress progress;
        bool beatFired = false, downbeat = false;
        LatencyCalibrationResult? completedResult = null;
        int minRequired, targetBeats, leadInBeats;

        lock (_calibratorLock)
        {
            if (_calibrator.State == CalibrationState.Idle)
            {
                return;
            }
            minRequired = _calibrator.MinRequiredTaps;
            targetBeats = _calibrator.TargetBeats;
            leadInBeats = _calibrator.LeadInBeats;

            _deviceManager.InputQueue.DrainTo(_drainBuffer);
            try
            {
                if (_isOpen && _calibrator.State is CalibrationState.LeadIn or CalibrationState.Listening)
                {
                    for (int i = 0; i < _drainBuffer.Count; i++)
                    {
                        if (_drainBuffer[i].IsNoteOn)
                        {
                            _calibrator.RecordTap(_drainBuffer[i].TimestampTicks);
                        }
                    }
                }

                progress = _calibrator.Update();
                if (progress.State is CalibrationState.LeadIn or CalibrationState.Listening && progress.CurrentBeatIndex > _lastBeatIndex)
                {
                    _lastBeatIndex = progress.CurrentBeatIndex;
                    beatFired = true;
                    downbeat = (_lastBeatIndex % 4) == 0;
                }

                if (progress.State == CalibrationState.Completed && !_completionHandled)
                {
                    _completionHandled = true;
                    completedResult = _calibrator.Complete();
                }
            }
            finally { _drainBuffer.Clear(); }
        }

        if (Volatile.Read(ref _activeClickNote) >= 0 && _clock.NowTicks >= Volatile.Read(ref _clickOffTicks))
        {
            SilenceActiveClick();
        }
        if (beatFired)
        {
            BeatCueCount++;
            IsDownbeat = downbeat;
            EmitBeatClick(downbeat);
        }

        State = progress.State;
        IsIdle = progress.State == CalibrationState.Idle;
        IsActive = progress.State is CalibrationState.LeadIn or CalibrationState.Listening;
        IsCompleted = progress.State == CalibrationState.Completed;
        BeatProgress = progress.BeatProgress;
        IsBeatFlashing = IsActive && progress.BeatProgress < 0.35;

        if (progress.State != _lastPhaseState || progress.CurrentBeatIndex != _lastBeatCounterBeat)
        {
            _lastPhaseState = progress.State;
            _lastBeatCounterBeat = progress.CurrentBeatIndex;
            if (progress.State == CalibrationState.LeadIn)
            {
                PhaseText = "Lead-In — Listen to the Tempo";
                BeatCounterText = $"Lead-In Beat {Math.Clamp(progress.CurrentBeatIndex + 1, 1, Math.Max(1, leadInBeats))} / {leadInBeats}";
            }
            else if (progress.State == CalibrationState.Listening)
            {
                PhaseText = "Tap Along to Every Beat!";
                BeatCounterText = $"Target Beat {Math.Clamp(progress.CurrentBeatIndex - leadInBeats + 1, 1, Math.Max(1, targetBeats))} / {targetBeats}";
            }
        }

        if (progress.MatchedTapCount != _lastMatchedTapCount)
        {
            _lastMatchedTapCount = progress.MatchedTapCount;
            MatchedTapsText = $"Matched taps: {progress.MatchedTapCount} / {targetBeats} (min {minRequired})";
        }
        if (completedResult is not null)
        {
            ApplyCompletedResult(completedResult);
        }
    }

    /// <summary>Records a manual tap from the UI button at the current clock timestamp.</summary>
    [RelayCommand] public void TapBeat() => RecordTapAtTicks(_clock.NowTicks);

    /// <summary>Handles a keyboard tap key-down event with repeat suppression.</summary>
    public bool HandleTapKeyDown(AppKey key)
    {
        if (key is not (AppKey.Space or AppKey.Enter))
        {
            return false;
        }
        if (_heldTapKeys.Add(key))
        {
            RecordTapAtTicks(_clock.NowTicks);
        }
        return true;
    }

    /// <summary>Releases a held keyboard tap key so subsequent presses register.</summary>
    public void HandleTapKeyUp(AppKey key) => _heldTapKeys.Remove(key);

    /// <summary>Saves the measured offset via the host callback and closes the dialog.</summary>
    [RelayCommand]
    public void SaveAndApply()
    {
        if (MeasuredResult is not { IsSuccess: true } res)
        {
            return;
        }
        _isOpen = false;
        _onSaveOffset(res.OffsetMs);
        _onClose();
    }

    /// <summary>Resets the calibration session back to <see cref="CalibrationState.Idle"/>.</summary>
    [RelayCommand]
    public void ResetSession()
    {
        lock (_calibratorLock)
        {
            _calibrator.Reset();
            _lastBeatIndex = -1;
            _completionHandled = false;
        }
        ResetUiState(isStart: false);
    }

    /// <summary>Cancels calibration and closes the modal overlay.</summary>
    [RelayCommand]
    public void Cancel()
    {
        CloseSession();
        _onClose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _isOpen = false;
        SilenceActiveClick();
    }

    private void ResetUiState(bool isStart)
    {
        _lastMatchedTapCount = -1;
        _lastBeatCounterBeat = -1;
        _lastPhaseState = CalibrationState.Idle;
        SilenceActiveClick();
        _heldTapKeys.Clear();
        BeatCueCount = 0;
        MeasuredResult = null;
        IsResultSuccess = false;
        CanSave = false;
        ResultOffsetMs = 0.0;
        ResultOffsetText = $"{0.0.ToString("F1", CultureInfo.CurrentCulture)} ms";
        ResultDetailsText = isStart ? "Tap any piano key, Spacebar, or the Tap button in time with the beat." : "Press Start, listen to the 4 lead-in beats, then tap along with the 8 target beats.";
        StartButtonText = isStart ? "Restart" : "Start Calibration";
        if (!isStart)
        {
            State = CalibrationState.Idle;
            IsIdle = true;
            IsActive = false;
            IsCompleted = false;
            BeatProgress = 0.0;
            IsBeatFlashing = false;
            IsDownbeat = false;
            PhaseText = "Ready to Calibrate";
            BeatCounterText = "4 lead-in beats + 8 target beats";
            MatchedTapsText = "Matched taps: 0 / 8 (min 4)";
        }
    }

    private void RecordTapAtTicks(long timestampTicks)
    {
        if (_disposed)
        {
            return;
        }
        int matchedCount, targetBeats, minRequired;
        bool active;
        lock (_calibratorLock)
        {
            if (_calibrator.State is CalibrationState.Idle or CalibrationState.Completed)
            {
                return;
            }
            _calibrator.RecordTap(timestampTicks);
            matchedCount = _calibrator.MatchedTapCount;
            targetBeats = _calibrator.TargetBeats;
            minRequired = _calibrator.MinRequiredTaps;
            active = _calibrator.State is CalibrationState.LeadIn or CalibrationState.Listening;
        }
        if (active)
        {
            if (matchedCount != _lastMatchedTapCount)
            {
                _lastMatchedTapCount = matchedCount;
                MatchedTapsText = $"Matched taps: {matchedCount} / {targetBeats} (min {minRequired})";
            }
            _requestWake();
        }
    }

    private void ApplyCompletedResult(LatencyCalibrationResult res)
    {
        MeasuredResult = res;
        IsResultSuccess = res.IsSuccess;
        CanSave = res.IsSuccess;
        ResultOffsetMs = res.OffsetMs;
        StartButtonText = "Try Again";
        if (res.IsSuccess)
        {
            PhaseText = "Calibration Complete";
            ResultOffsetText = $"{(res.OffsetMs > 0.0 ? "+" : string.Empty)}{res.OffsetMs.ToString("F1", CultureInfo.CurrentCulture)} ms";
            ResultDetailsText = res.RejectedOutlierCount > 0
                ? string.Create(CultureInfo.CurrentCulture, $"Kept {res.KeptTapCount} of {res.MatchedTapCount} taps ({res.RejectedOutlierCount} outlier(s) filtered). Click Save & Apply to use this offset.")
                : string.Create(CultureInfo.CurrentCulture, $"Kept {res.KeptTapCount} consistent taps. Click Save & Apply to use this offset.");
        }
        else
        {
            PhaseText = "Calibration Needs Another Try";
            ResultOffsetText = "—";
            ResultDetailsText = res.FailureReason ?? "Insufficient consistent taps recorded.";
        }
    }

    private void EmitBeatClick(bool isDownbeat)
    {
        if (_disposed)
        {
            return;
        }
        SilenceActiveClick();
        if (_disposed)
        {
            return;
        }
        MidiDeviceStateSnapshot snapshot = _deviceManager.CurrentSnapshot;
        if (snapshot.OutputMode != MidiOutputMode.None && snapshot.OutputState == MidiConnectionState.Connected)
        {
            int note = isDownbeat ? 76 : 77;
            Volatile.Write(ref _clickOffTicks, _clock.NowTicks + _clock.MillisecondsToTicks(ClickGateDurationMs));
            _deviceManager.Output.SendNoteOn(9, note, isDownbeat ? 110 : 85);
            int previous = Interlocked.Exchange(ref _activeClickNote, note);
            if (previous >= 0)
            {
                _deviceManager.Output.SendNoteOff(9, previous);
            }
            if (_disposed)
            {
                SilenceActiveClick();
            }
        }
        else
        {
            _clickPlayer.PlayClick(isDownbeat);
        }
    }

    private void SilenceActiveClick()
    {
        int note = Interlocked.Exchange(ref _activeClickNote, -1);
        if (note < 0)
        {
            return;
        }
        MidiDeviceStateSnapshot snapshot = _deviceManager.CurrentSnapshot;
        if (snapshot.OutputMode != MidiOutputMode.None && snapshot.OutputState == MidiConnectionState.Connected)
        {
            _deviceManager.Output.SendNoteOff(9, note);
        }
    }
}
