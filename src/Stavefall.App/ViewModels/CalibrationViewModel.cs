using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.Localization;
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
    private readonly Action _onClose, _requestWake;
    private readonly LatencyCalibrator _calibrator;
    private readonly Lock _calibratorLock = new();
    private readonly HashSet<AppKey> _heldTapKeys = [];
    private readonly List<MidiInputEvent> _drainBuffer = new(64);

    private int _lastBeatIndex = -1, _lastMatchedTapCount = -1, _lastBeatCounterBeat = -1, _activeClickNote = -1;
    private int _lastLeadInBeats = LatencyCalibrator.DefaultLeadInBeats;
    private int _lastTargetBeats = LatencyCalibrator.DefaultTargetBeats;
    private int _lastMinRequiredTaps = LatencyCalibrator.DefaultMinRequiredTaps;
    private CalibrationState _lastPhaseState = CalibrationState.Idle;
    private long _clickOffTicks;
    private bool _completionHandled;
    private volatile bool _isOpen, _disposed;

    /// <summary>Initializes a new instance of <see cref="CalibrationViewModel"/>.</summary>
    public CalibrationViewModel(IPracticeClock clock, MidiDeviceManager deviceManager, IMetronomeClickPlayer clickPlayer, Action<double> onSaveOffset, Action onClose, Action requestWake)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _deviceManager = deviceManager ?? throw new ArgumentNullException(nameof(deviceManager));
        _clickPlayer = clickPlayer ?? throw new ArgumentNullException(nameof(clickPlayer));
        _onSaveOffset = onSaveOffset ?? throw new ArgumentNullException(nameof(onSaveOffset));
        _onClose = onClose ?? throw new ArgumentNullException(nameof(onClose));
        _requestWake = requestWake ?? throw new ArgumentNullException(nameof(requestWake));
        _calibrator = new LatencyCalibrator(_clock);
        ResetUiState(isStart: false);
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
    [ObservableProperty]
    public partial CalibrationState State { get; set; } = CalibrationState.Idle;
    /// <summary>Gets a value indicating whether calibration is idle and ready to start.</summary>
    [ObservableProperty]
    public partial bool IsIdle { get; set; } = true;
    /// <summary>Gets a value indicating whether calibration is currently counting lead-in or listening for taps.</summary>
    [ObservableProperty]
    public partial bool IsActive
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the current calibration session has completed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResultFailure))]
    public partial bool IsCompleted
    {
        get; set;
    }
    /// <summary>Gets or sets the calibration tempo in beats per minute (30–240).</summary>
    [ObservableProperty]
    public partial decimal? Bpm { get; set; } = (decimal)LatencyCalibrator.DefaultBpm;
    /// <summary>Gets the human-readable phase header text.</summary>
    [ObservableProperty]
    public partial string PhaseText { get; set; } = string.Empty;
    /// <summary>Gets the formatted beat counter label.</summary>
    [ObservableProperty]
    public partial string BeatCounterText { get; set; } = string.Empty;
    /// <summary>Gets the formatted matched tap counter label.</summary>
    [ObservableProperty]
    public partial string MatchedTapsText { get; set; } = string.Empty;
    /// <summary>Gets the normalized progress within the active beat (0.0–1.0).</summary>
    [ObservableProperty]
    public partial double BeatProgress
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the visual beat pulse indicator is currently lit.</summary>
    [ObservableProperty]
    public partial bool IsBeatFlashing
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the current beat cue is a downbeat.</summary>
    [ObservableProperty]
    public partial bool IsDownbeat
    {
        get; set;
    }
    /// <summary>Gets the measured latency offset in milliseconds.</summary>
    [ObservableProperty]
    public partial double ResultOffsetMs
    {
        get; set;
    }
    /// <summary>Gets the formatted measured offset string.</summary>
    [ObservableProperty]
    public partial string ResultOffsetText { get; set; } = string.Empty;
    /// <summary>Gets the detailed summary or failure explanation for the completed calibration run.</summary>
    [ObservableProperty]
    public partial string ResultDetailsText { get; set; } = string.Empty;
    /// <summary>Gets a value indicating whether the last completed calibration succeeded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResultFailure))]
    public partial bool IsResultSuccess
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the Save &amp; Apply action is enabled.</summary>
    [ObservableProperty]
    public partial bool CanSave
    {
        get; set;
    }
    /// <summary>Gets the Start/Retry button text.</summary>
    [ObservableProperty]
    public partial string StartButtonText { get; set; } = string.Empty;

    /// <summary>Refreshes all localized calibration labels after a runtime display language change.</summary>
    public void RefreshLocalizedStrings()
    {
        if (_disposed)
        {
            return;
        }
        if (IsCompleted && MeasuredResult is { } res)
        {
            ApplyCompletedResult(res, _lastMinRequiredTaps);
            MatchedTapsText = FormatMatchedTaps(Math.Max(0, _lastMatchedTapCount), _lastTargetBeats, _lastMinRequiredTaps);
            return;
        }
        if (IsActive)
        {
            StartButtonText = LocalizationService.GetString("Calibration_RestartButton");
            ResultDetailsText = LocalizationService.GetString("Calibration_ActiveInstructions");
            ResultOffsetText = FormatOffsetMs(0.0);
            UpdateActivePhaseLabels(State, Math.Max(0, _lastBeatCounterBeat), _lastLeadInBeats, _lastTargetBeats);
            MatchedTapsText = FormatMatchedTaps(Math.Max(0, _lastMatchedTapCount), _lastTargetBeats, _lastMinRequiredTaps);
            return;
        }
        ApplyIdleLabels();
    }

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
    public void StartCalibration() => Start(Math.Clamp((double)(Bpm ?? (decimal)LatencyCalibrator.DefaultBpm), LatencyCalibrator.MinBpm, LatencyCalibrator.MaxBpm));

    /// <summary>Starts a calibration session with explicit tempo and beat counts.</summary>
    public void Start(double bpm = LatencyCalibrator.DefaultBpm, int leadInBeats = LatencyCalibrator.DefaultLeadInBeats, int targetBeats = LatencyCalibrator.DefaultTargetBeats, int minRequiredTaps = LatencyCalibrator.DefaultMinRequiredTaps)
    {
        _isOpen = true;
        Bpm = (decimal)Math.Clamp(bpm, LatencyCalibrator.MinBpm, LatencyCalibrator.MaxBpm);
        lock (_calibratorLock)
        {
            _calibrator.Start(bpm, leadInBeats, targetBeats, minRequiredTaps);
            _lastLeadInBeats = _calibrator.LeadInBeats;
            _lastTargetBeats = _calibrator.TargetBeats;
            _lastMinRequiredTaps = _calibrator.MinRequiredTaps;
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
            _lastMinRequiredTaps = minRequired;
            _lastTargetBeats = targetBeats;
            _lastLeadInBeats = leadInBeats;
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
            UpdateActivePhaseLabels(progress.State, progress.CurrentBeatIndex, leadInBeats, targetBeats);
        }
        if (progress.MatchedTapCount != _lastMatchedTapCount)
        {
            _lastMatchedTapCount = progress.MatchedTapCount;
            MatchedTapsText = FormatMatchedTaps(progress.MatchedTapCount, targetBeats, minRequired);
        }
        if (completedResult is not null)
        {
            ApplyCompletedResult(completedResult, minRequired);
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
        if (MeasuredResult is { IsSuccess: true } res)
        {
            _isOpen = false;
            _onSaveOffset(res.OffsetMs);
            _onClose();
        }
    }

    /// <summary>Resets the calibration session back to <see cref="CalibrationState.Idle"/>.</summary>
    [RelayCommand]
    public void ResetSession()
    {
        lock (_calibratorLock)
        {
            _calibrator.Reset();
            _lastLeadInBeats = LatencyCalibrator.DefaultLeadInBeats;
            _lastTargetBeats = LatencyCalibrator.DefaultTargetBeats;
            _lastMinRequiredTaps = LatencyCalibrator.DefaultMinRequiredTaps;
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
        if (!_disposed)
        {
            _disposed = true;
            _isOpen = false;
            SilenceActiveClick();
        }
    }

    private void ResetUiState(bool isStart)
    {
        _lastMatchedTapCount = _lastBeatCounterBeat = -1;
        _lastPhaseState = CalibrationState.Idle;
        SilenceActiveClick();
        _heldTapKeys.Clear();
        BeatCueCount = 0;
        MeasuredResult = null;
        IsResultSuccess = CanSave = false;
        ResultOffsetMs = 0.0;
        ResultOffsetText = FormatOffsetMs(0.0);
        if (isStart)
        {
            ResultDetailsText = LocalizationService.GetString("Calibration_ActiveInstructions");
            StartButtonText = LocalizationService.GetString("Calibration_RestartButton");
        }
        else
        {
            State = CalibrationState.Idle;
            IsIdle = true;
            IsActive = IsCompleted = IsBeatFlashing = IsDownbeat = false;
            BeatProgress = 0.0;
            ApplyIdleLabels();
        }
    }

    private void ApplyIdleLabels()
    {
        PhaseText = LocalizationService.GetString("Calibration_ReadyPhase");
        BeatCounterText = LocalizationService.Format(
            "Calibration_IntroBeatSummaryFormat",
            LatencyCalibrator.DefaultLeadInBeats.ToString(CultureInfo.CurrentCulture),
            LatencyCalibrator.DefaultTargetBeats.ToString(CultureInfo.CurrentCulture));
        MatchedTapsText = FormatMatchedTaps(0, LatencyCalibrator.DefaultTargetBeats, LatencyCalibrator.DefaultMinRequiredTaps);
        ResultOffsetText = FormatOffsetMs(0.0);
        ResultDetailsText = LocalizationService.Format(
            "Calibration_IntroInstructionsFormat",
            LatencyCalibrator.DefaultLeadInBeats.ToString(CultureInfo.CurrentCulture),
            LatencyCalibrator.DefaultTargetBeats.ToString(CultureInfo.CurrentCulture));
        StartButtonText = LocalizationService.GetString("Calibration_StartButton");
    }

    private void UpdateActivePhaseLabels(CalibrationState state, int beatIndex, int leadInBeats, int targetBeats)
    {
        if (state == CalibrationState.LeadIn)
        {
            PhaseText = LocalizationService.GetString("Calibration_LeadInPhase");
            BeatCounterText = LocalizationService.Format(
                "Calibration_LeadInBeatFormat",
                Math.Clamp(beatIndex + 1, 1, Math.Max(1, leadInBeats)).ToString(CultureInfo.CurrentCulture),
                leadInBeats.ToString(CultureInfo.CurrentCulture));
        }
        else if (state == CalibrationState.Listening)
        {
            PhaseText = LocalizationService.GetString("Calibration_ListeningPhase");
            BeatCounterText = LocalizationService.Format(
                "Calibration_TargetBeatFormat",
                Math.Clamp(beatIndex - leadInBeats + 1, 1, Math.Max(1, targetBeats)).ToString(CultureInfo.CurrentCulture),
                targetBeats.ToString(CultureInfo.CurrentCulture));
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
                MatchedTapsText = FormatMatchedTaps(matchedCount, targetBeats, minRequired);
            }
            _requestWake();
        }
    }

    private void ApplyCompletedResult(LatencyCalibrationResult res, int minRequired)
    {
        MeasuredResult = res;
        IsResultSuccess = CanSave = res.IsSuccess;
        ResultOffsetMs = res.OffsetMs;
        StartButtonText = LocalizationService.GetString("Calibration_TryAgainButton");
        if (res.IsSuccess)
        {
            PhaseText = LocalizationService.GetString("Calibration_CompletePhase");
            string signed = $"{(res.OffsetMs > 0.0 ? "+" : string.Empty)}{res.OffsetMs.ToString("F1", CultureInfo.CurrentCulture)}";
            ResultOffsetText = LocalizationService.Format("Calibration_OffsetMsFormat", signed);
            ResultDetailsText = res.RejectedOutlierCount > 0
                ? LocalizationService.Format(
                    "Calibration_SuccessWithOutliersFormat",
                    res.KeptTapCount.ToString(CultureInfo.CurrentCulture),
                    res.MatchedTapCount.ToString(CultureInfo.CurrentCulture),
                    res.RejectedOutlierCount.ToString(CultureInfo.CurrentCulture))
                : LocalizationService.Format(
                    "Calibration_SuccessConsistentFormat",
                    res.KeptTapCount.ToString(CultureInfo.CurrentCulture));
        }
        else
        {
            PhaseText = LocalizationService.GetString("Calibration_FailedPhase");
            ResultOffsetText = "—";
            ResultDetailsText = LocalizeFailureReason(res, minRequired);
        }
    }

    private static string LocalizeFailureReason(LatencyCalibrationResult res, int minRequired)
    {
        if (res.FailureReason is not null && res.FailureReason.Contains("not been started", StringComparison.OrdinalIgnoreCase))
        {
            return LocalizationService.GetString("Calibration_ErrorNotStarted");
        }
        if (res.MatchedTapCount < minRequired)
        {
            return LocalizationService.Format(
                "Calibration_ErrorNotEnoughTapsFormat",
                res.MatchedTapCount.ToString(CultureInfo.CurrentCulture),
                minRequired.ToString(CultureInfo.CurrentCulture));
        }
        if (res.KeptTapCount < minRequired)
        {
            return LocalizationService.Format(
                "Calibration_ErrorInconsistentTapsFormat",
                res.KeptTapCount.ToString(CultureInfo.CurrentCulture),
                minRequired.ToString(CultureInfo.CurrentCulture));
        }
        return LocalizationService.GetString("Calibration_ErrorGeneric");
    }

    private static string FormatMatchedTaps(int matched, int targetBeats, int minRequired) =>
        LocalizationService.Format(
            "Calibration_MatchedTapsFormat",
            matched.ToString(CultureInfo.CurrentCulture),
            targetBeats.ToString(CultureInfo.CurrentCulture),
            minRequired.ToString(CultureInfo.CurrentCulture));

    private static string FormatOffsetMs(double value) =>
        LocalizationService.Format("Calibration_OffsetMsFormat", value.ToString("F1", CultureInfo.CurrentCulture));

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
        if (note >= 0 && _deviceManager.CurrentSnapshot is { OutputMode: not MidiOutputMode.None, OutputState: MidiConnectionState.Connected })
        {
            _deviceManager.Output.SendNoteOff(9, note);
        }
    }
}
