using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;

namespace Stavefall.App.ViewModels;

/// <summary>Display option for selecting the practice workspace visualization mode.</summary>
public sealed record ViewModeOption(PracticeViewMode Mode, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Display option for selecting the sheet-music rhythmic quantization grid.</summary>
public sealed record QuantizationOption(QuantizationGrid Grid, string Label)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>View model driving the Practice workspace: transport, mode/hand, view mode, tempo, loop, and HUD.</summary>
public sealed partial class PracticeViewModel : ObservableObject, IDisposable
{
    private readonly PracticeEngine _engine;
    private readonly SettingsStore _settingsStore;
    private readonly Action _requestWake;
    private readonly Func<Func<AppSettings, AppSettings>, AppSettings>? _updateSettings;

    private AppSettings _settings;
    private bool _suppressEngineSync;
    private CtsSlot _quantizeCts;
    private int _quantizeVersion;
    private volatile bool _disposed;

    private int _lastDisplayedSecond = -1, _lastDurationSecond = -1, _lastBarNumber = -1, _lastTotalBars = -1;
    private int _lastTempoPercent = -1, _lastCombo = -1, _lastRoundedAccuracyTenths = -1;
    private int _lastLoopStartBar = -1, _lastLoopEndBar = -1, _lastSpeedTrainerCleanPassCount = -1;
    private int _lastSpeedTrainerAccTenths = -2, _lastSpeedTrainerThresholdTenths = -1, _lastHandAssignmentVersion = -1, _scoredHandVersion = -1;
    private int _lastReadyCountdownRemainingSeconds = -1, _lastWaitStartKeyPitch = -1, _lastWaitStartKeyTargetCount = -1;
    private bool _lastIsPlaying, _lastIsSustain, _lastMetronomeBeatActive, _lastIsLoopEnabled, _lastSpeedTrainerEnabled, _lastIsReadyCountdown, _lastIsWaitingForStartKey;
    private static readonly string[] PitchNoteNames = CreatePitchNoteNames();
    private PracticeMode _lastMode = (PracticeMode)(-1);
    private PracticeHand _lastHand = (PracticeHand)(-1);
    private SongModel? _scoredSong;
    private QuantizationGrid _scoredGrid;

    private bool RequiresQuantizedScore => SelectedViewMode.Mode != PracticeViewMode.FallingNotes;

    /// <summary>Initializes a new instance of <see cref="PracticeViewModel"/>.</summary>
    public PracticeViewModel(
        PracticeEngine engine, SettingsStore settingsStore, AppSettings initialSettings,
        Action requestWake, Func<Func<AppSettings, AppSettings>, AppSettings>? updateSettings = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _settings = (initialSettings ?? throw new ArgumentNullException(nameof(initialSettings))).Normalize();
        _requestWake = requestWake ?? throw new ArgumentNullException(nameof(requestWake));
        _updateSettings = updateSettings;

        _fallSpeed = _settings.FallSpeed;
        _showNoteNames = _settings.ShowNoteNames;
        _rightHandColor = _settings.RightHandColor;
        _leftHandColor = _settings.LeftHandColor;
        AvailableViewModes = BuildViewModeOptions();
        _selectedViewMode = FindViewModeOption(_settings.ViewMode);
        _selectedQuantization = FindQuantizationOption(_settings.QuantizationGrid);
        _showAllPracticeControls = _settings.ShowAllPracticeControls;
        _engine.SetMode(_settings.PracticeMode);
        SyncFromSnapshot(force: true);
    }

    internal bool UseAsyncBackgroundWork
    {
        get; set;
    }
    /// <summary>Gets the underlying <see cref="PracticeEngine"/> instance.</summary>
    public PracticeEngine Engine => _engine;
    /// <summary>Gets the available practice modes.</summary>
    public IReadOnlyList<PracticeMode> AvailableModes { get; private set; } = [PracticeMode.Listen, PracticeMode.PlayAlong, PracticeMode.Wait];
    /// <summary>Gets the available practice hand filters.</summary>
    public IReadOnlyList<PracticeHand> AvailableHands { get; private set; } = [PracticeHand.Both, PracticeHand.Right, PracticeHand.Left];
    /// <summary>Gets the available practice visualization view modes.</summary>
    public IReadOnlyList<ViewModeOption> AvailableViewModes
    {
        get; private set;
    }

    private static ViewModeOption[] BuildViewModeOptions() =>
    [
        new(PracticeViewMode.FallingNotes, LocalizationService.GetString("ViewMode_FallingNotes")),
        new(PracticeViewMode.SheetMusic, LocalizationService.GetString("ViewMode_SheetMusic")),
        new(PracticeViewMode.SplitView, LocalizationService.GetString("ViewMode_SplitView"))
    ];
    /// <summary>Gets the available sheet-music rhythmic quantization grids.</summary>
    public IReadOnlyList<QuantizationOption> AvailableQuantizations
    {
        get;
    } =
    [
        new(QuantizationGrid.Quarter, "1/4"),
        new(QuantizationGrid.Eighth, "1/8"),
        new(QuantizationGrid.Sixteenth, "1/16"),
        new(QuantizationGrid.ThirtySecond, "1/32")
    ];
    /// <summary>Gets the currently quantized grand-staff score, or <see langword="null"/> if no song is loaded.</summary>
    public QuantizedScore? CurrentQuantizedScore
    {
        get; private set;
    }

    /// <summary>Raised whenever visual preferences change.</summary>
    public event Action? VisualSettingsChanged;
    /// <summary>Raised whenever a new song is loaded into the practice engine.</summary>
    public event Action<SongModel?>? SongLoaded;
    /// <summary>Raised whenever <see cref="CurrentQuantizedScore"/> is recomputed.</summary>
    public event Action<QuantizedScore?>? ScoreChanged;
    /// <summary>Raised whenever the active <see cref="PracticeViewMode"/> changes.</summary>
    public event Action<PracticeViewMode>? ViewModeChanged;
    /// <summary>Raised when a touch or pointer piano key on the on-screen keyboard is pressed or released.</summary>
    public event Action<int, bool>? VirtualPianoKeyTriggered;

    internal void HandleVirtualPianoKey(int pitch, bool isPressed) => VirtualPianoKeyTriggered?.Invoke(pitch, isPressed);

    /// <summary>Gets the currently loaded song title.</summary>
    [ObservableProperty] private string _songTitle = "No Song Loaded";
    /// <summary>Gets a value indicating whether a song is currently loaded for practice.</summary>
    [ObservableProperty] private bool _hasLoadedSong;
    /// <summary>Gets or sets the active practice mode.</summary>
    [ObservableProperty] private PracticeMode _selectedMode = AppSettings.DefaultPracticeMode;
    /// <summary>Gets or sets a value indicating whether the toolbar's secondary options row is visible.</summary>
    [ObservableProperty] private bool _showAllPracticeControls;
    /// <summary>Gets or sets the active hand filter.</summary>
    [ObservableProperty] private PracticeHand _selectedHand = PracticeHand.Both;
    /// <summary>Gets or sets the active workspace view mode option.</summary>
    [ObservableProperty] private ViewModeOption _selectedViewMode;
    /// <summary>Gets or sets the active sheet-music quantization grid option.</summary>
    [ObservableProperty] private QuantizationOption _selectedQuantization;
    /// <summary>Gets or sets a value indicating whether inactive-hand notes auto-play through MIDI output.</summary>
    [ObservableProperty] private bool _autoPlayInactiveHand = true;
    /// <summary>Gets or sets the tempo percentage (25–150 in 5% steps).</summary>
    [ObservableProperty] private int _tempoPercent = PracticeEngine.DefaultTempoPercent;
    /// <summary>Gets the formatted tempo percentage label.</summary>
    [ObservableProperty] private string _tempoText = "100%";
    /// <summary>Gets or sets a value indicating whether section looping is enabled.</summary>
    [ObservableProperty] private bool _isLoopEnabled;
    /// <summary>Gets or sets the one-based loop start bar bound to <c>NumericUpDown</c>.</summary>
    [ObservableProperty] private decimal? _loopStartBar = 1m;
    /// <summary>Gets or sets the one-based inclusive loop end bar bound to <c>NumericUpDown</c>.</summary>
    [ObservableProperty] private decimal? _loopEndBar = 1m;
    /// <summary>Gets the maximum one-based bar number for the loaded song.</summary>
    [ObservableProperty] private decimal _maxBarNumber = 1m;
    /// <summary>Gets or sets a value indicating whether the one-bar count-in is enabled.</summary>
    [ObservableProperty] private bool _countInEnabled;
    /// <summary>Gets or sets a value indicating whether the metronome click and visual pulse are enabled.</summary>
    [ObservableProperty] private bool _metronomeEnabled;
    /// <summary>Gets or sets a value indicating whether note pitch names are drawn on keys and falling blocks.</summary>
    [ObservableProperty] private bool _showNoteNames = true;
    /// <summary>Gets or sets the falling-note speed multiplier (<c>0.25..4.0</c>).</summary>
    [ObservableProperty] private double _fallSpeed = 1.0;
    /// <summary>Gets the formatted fall speed label.</summary>
    [ObservableProperty] private string _fallSpeedText = "1.00x";
    /// <summary>Gets or sets the right-hand hex color.</summary>
    [ObservableProperty] private string _rightHandColor = AppSettings.DefaultRightHandColor;
    /// <summary>Gets or sets the left-hand hex color.</summary>
    [ObservableProperty] private string _leftHandColor = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets a value indicating whether playback or count-in is currently active.</summary>
    [ObservableProperty] private bool _isPlaying;
    /// <summary>Gets the Play/Pause button text.</summary>
    [ObservableProperty] private string _playPauseLabel = "Play";
    /// <summary>Gets the formatted elapsed/total song time readout.</summary>
    [ObservableProperty] private string _timeReadout = "00:00 / 00:00";
    /// <summary>Gets the formatted current bar readout.</summary>
    [ObservableProperty] private string _barReadout = "Bar 1 / 1";
    /// <summary>Gets a value indicating whether the engine is currently in Listen mode.</summary>
    [ObservableProperty] private bool _isListenMode;
    /// <summary>Gets a value indicating whether grading HUD metrics should be shown.</summary>
    [ObservableProperty] private bool _isGradedMode = true;
    /// <summary>Gets the formatted live combo counter text.</summary>
    [ObservableProperty] private string _comboText = "0x";
    /// <summary>Gets the formatted live accuracy percentage text.</summary>
    [ObservableProperty] private string _accuracyText = "0.0%";
    /// <summary>Gets a value indicating whether sustain pedal (CC 64) is currently pressed.</summary>
    [ObservableProperty] private bool _isSustainPressed;
    /// <summary>Gets a value indicating whether the metronome visual beat pulse indicator is lit.</summary>
    [ObservableProperty] private bool _isMetronomeBeatActive;
    /// <summary>Gets or sets a value indicating whether automatic Speed Trainer progression is enabled.</summary>
    [ObservableProperty] private bool _isSpeedTrainerEnabled;
    /// <summary>Gets or sets the starting tempo percentage (25–100 in 5% steps) for Speed Trainer.</summary>
    [ObservableProperty] private decimal? _speedTrainerStartTempo = 75m;
    /// <summary>Gets or sets the clean-pass accuracy threshold percentage (1–100) for Speed Trainer.</summary>
    [ObservableProperty] private decimal? _speedTrainerThreshold = (decimal)SpeedTrainer.DefaultThresholdPercent;
    /// <summary>Gets the number of clean passes achieved in Speed Trainer.</summary>
    [ObservableProperty] private int _speedTrainerCleanPassCount;
    /// <summary>Gets the formatted Speed Trainer status readout.</summary>
    [ObservableProperty] private string _speedTrainerStatusText = LocalizationService.GetString("Practice_SpeedTrainerDefaultStatus");
    /// <summary>Gets a value indicating whether sheet-music quantization is currently running in the background.</summary>
    [ObservableProperty] private bool _isQuantizing;
    /// <summary>Gets a value indicating whether a Play Along start-readiness countdown is currently active.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReadinessActive))] private bool _isReadyCountdown;
    /// <summary>Gets a value indicating whether Play Along mode is currently waiting for the first expected key.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReadinessActive))] private bool _isWaitingForStartKey;
    /// <summary>Gets a value indicating whether Play Along start readiness (countdown or wait-for-first-key) is currently active.</summary>
    public bool IsReadinessActive => IsReadyCountdown || IsWaitingForStartKey;
    /// <summary>Gets the localized status text displayed for active Play Along start readiness.</summary>
    [ObservableProperty] private string _readinessBannerText = string.Empty;

    /// <summary>Refreshes culture-sensitive and localized readouts after a runtime language change.</summary>
    public void RefreshLocalizedStrings()
    {
        PracticeMode currentMode = SelectedMode;
        PracticeHand currentHand = SelectedHand;
        PracticeViewMode currentViewMode = SelectedViewMode.Mode;

        _suppressEngineSync = true;
        try
        {
            AvailableModes = [PracticeMode.Listen, PracticeMode.PlayAlong, PracticeMode.Wait];
            AvailableHands = [PracticeHand.Both, PracticeHand.Right, PracticeHand.Left];
            AvailableViewModes = BuildViewModeOptions();
            OnPropertyChanged(nameof(AvailableModes));
            OnPropertyChanged(nameof(AvailableHands));
            OnPropertyChanged(nameof(AvailableViewModes));
            SelectedMode = currentMode;
            SelectedHand = currentHand;
            SelectedViewMode = FindViewModeOption(currentViewMode);
            OnPropertyChanged(nameof(SelectedMode));
            OnPropertyChanged(nameof(SelectedHand));
            OnPropertyChanged(nameof(SelectedViewMode));
        }
        finally { _suppressEngineSync = false; }

        if (!HasLoadedSong)
        {
            SongTitle = LocalizationService.GetString("Practice_NoSongLoaded");
        }
        FallSpeedText = $"{FallSpeed.ToString("F2", CultureInfo.CurrentCulture)}x";
        SyncFromSnapshot(force: true);
    }

    /// <summary>Loads a song into the underlying <see cref="PracticeEngine"/> and resets HUD/loop ranges.</summary>
    public void LoadSong(SongModel song, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides = null, int? splitPoint = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        _engine.LoadSong(song, trackHandOverrides, splitPoint);
        HasLoadedSong = true;
        SongTitle = song.Title;
        int barCount = Math.Max(1, song.Bars.Count);
        _suppressEngineSync = true;
        try
        {
            MaxBarNumber = barCount;
            LoopStartBar = 1m;
            LoopEndBar = barCount;
        }
        finally { _suppressEngineSync = false; }
        RefreshNotation();
        SongLoaded?.Invoke(song);
        SyncFromSnapshot(force: true);
    }

    /// <summary>Re-quantizes the currently loaded song using the active hand assignments and quantization grid.</summary>
    public void RefreshNotation()
    {
        if (RequiresQuantizedScore)
        {
            RecomputeCurrentScore();
        }
        else
        {
            ClearCurrentScore();
        }
        _requestWake();
    }

    /// <summary>Updates stored settings references when settings change externally.</summary>
    public void ApplyExternalSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings.Normalize();
        _engine.ApplySettings(_settings);
        bool gridChanged = SelectedQuantization.Grid != _settings.QuantizationGrid;
        bool viewModeChanged = SelectedViewMode.Mode != _settings.ViewMode;

        _suppressEngineSync = true;
        try
        {
            FallSpeed = _settings.FallSpeed;
            ShowNoteNames = _settings.ShowNoteNames;
            RightHandColor = _settings.RightHandColor;
            LeftHandColor = _settings.LeftHandColor;
            SelectedViewMode = FindViewModeOption(_settings.ViewMode);
            SelectedQuantization = FindQuantizationOption(_settings.QuantizationGrid);
        }
        finally { _suppressEngineSync = false; }

        if (RequiresQuantizedScore)
        {
            if (_engine.CurrentSong is not null && (gridChanged || !IsCurrentScoreUpToDate()))
            {
                RecomputeCurrentScore();
            }
        }
        else if (gridChanged || _engine.Snapshot.HandAssignmentVersion != _lastHandAssignmentVersion)
        {
            ClearCurrentScore();
        }

        if (viewModeChanged)
        {
            ViewModeChanged?.Invoke(SelectedViewMode.Mode);
        }
        VisualSettingsChanged?.Invoke();
    }

    /// <summary>Synchronizes observable HUD properties from <see cref="PracticeEngine.Snapshot"/>.</summary>
    public void SyncFromSnapshot(bool force = false)
    {
        PracticeRenderSnapshot snap = _engine.Snapshot;
        bool playing = snap.State is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey;
        if (force || playing != _lastIsPlaying)
        {
            _lastIsPlaying = playing;
            IsPlaying = playing;
            PlayPauseLabel = playing ? LocalizationService.GetString("Practice_Pause") : LocalizationService.GetString("Practice_Play");
        }

        int curSec = Math.Max(0, (int)(snap.CurrentSongMs / 1000.0)), totSec = Math.Max(0, (int)(snap.SongDurationMs / 1000.0));
        if (force || curSec != _lastDisplayedSecond || totSec != _lastDurationSecond)
        {
            _lastDisplayedSecond = curSec;
            _lastDurationSecond = totSec;
            TimeReadout = string.Create(CultureInfo.CurrentCulture, $"{curSec / 60:D2}:{curSec % 60:D2} / {totSec / 60:D2}:{totSec % 60:D2}");
        }

        int totalBars = Math.Max(1, _engine.CurrentSong?.Bars.Count ?? 1);
        int currentBar = Math.Clamp(snap.CurrentBarNumber, 1, totalBars);
        if (force || currentBar != _lastBarNumber || totalBars != _lastTotalBars)
        {
            _lastBarNumber = currentBar;
            _lastTotalBars = totalBars;
            BarReadout = LocalizationService.Format("Practice_BarReadoutFormat", currentBar, totalBars);
        }

        if (force || snap.TempoPercent != _lastTempoPercent)
        {
            _lastTempoPercent = snap.TempoPercent;
            _suppressEngineSync = true;
            TempoPercent = snap.TempoPercent;
            _suppressEngineSync = false;
            TempoText = $"{snap.TempoPercent.ToString(CultureInfo.CurrentCulture)}%";
        }

        bool modeChanged = force || snap.Mode != _lastMode;
        if (modeChanged)
        {
            _lastMode = snap.Mode;
            _suppressEngineSync = true;
            SelectedMode = snap.Mode;
            _suppressEngineSync = false;
            IsListenMode = snap.Mode == PracticeMode.Listen;
            IsGradedMode = snap.Mode != PracticeMode.Listen;
        }

        if (force || snap.Hand != _lastHand)
        {
            _lastHand = snap.Hand;
            _suppressEngineSync = true;
            SelectedHand = snap.Hand;
            _suppressEngineSync = false;
        }

        if (force || snap.Combo != _lastCombo)
        {
            _lastCombo = snap.Combo;
            ComboText = $"{snap.Combo.ToString(CultureInfo.CurrentCulture)}x";
        }

        int accTenths = (int)Math.Round(snap.AccuracyPercent * 10.0);
        if (force || modeChanged || (!IsListenMode && accTenths != _lastRoundedAccuracyTenths))
        {
            _lastRoundedAccuracyTenths = accTenths;
            AccuracyText = IsListenMode ? LocalizationService.GetString("PracticeMode_Listen") : $"{snap.AccuracyPercent.ToString("F1", CultureInfo.CurrentCulture)}%";
        }

        if (force || snap.IsSustainPressed != _lastIsSustain)
        {
            _lastIsSustain = snap.IsSustainPressed;
            IsSustainPressed = snap.IsSustainPressed;
        }

        if (force
            || snap.IsReadyCountdown != _lastIsReadyCountdown
            || snap.ReadyCountdownRemainingSeconds != _lastReadyCountdownRemainingSeconds
            || snap.IsWaitingForStartKey != _lastIsWaitingForStartKey
            || snap.WaitStartKeyPitch != _lastWaitStartKeyPitch
            || snap.WaitStartKeyTargetCount != _lastWaitStartKeyTargetCount)
        {
            _lastIsReadyCountdown = snap.IsReadyCountdown;
            _lastReadyCountdownRemainingSeconds = snap.ReadyCountdownRemainingSeconds;
            _lastIsWaitingForStartKey = snap.IsWaitingForStartKey;
            _lastWaitStartKeyPitch = snap.WaitStartKeyPitch;
            _lastWaitStartKeyTargetCount = snap.WaitStartKeyTargetCount;
            IsReadyCountdown = snap.IsReadyCountdown;
            IsWaitingForStartKey = snap.IsWaitingForStartKey;
            ReadinessBannerText = snap.IsReadyCountdown
                ? LocalizationService.Format("Practice_ReadyCountdownFormat", snap.ReadyCountdownRemainingSeconds)
                : snap.IsWaitingForStartKey
                    ? (snap.WaitStartKeyTargetCount == 1 && snap.WaitStartKeyPitch is >= 0 and < 128
                        ? LocalizationService.Format("Practice_WaitingForKeyFormat", PitchNoteNames[snap.WaitStartKeyPitch])
                        : snap.WaitStartKeyTargetCount > 1
                            ? LocalizationService.GetString("Practice_WaitingForChordStart")
                            : LocalizationService.GetString("Practice_WaitingForFirstKey"))
                    : string.Empty;
        }

        bool metroActive = (snap.MetronomeEnabled || snap.IsCountingIn) && snap.MetronomeFlashIntensity > 0.25f;
        if (force || metroActive != _lastMetronomeBeatActive)
        {
            _lastMetronomeBeatActive = metroActive;
            IsMetronomeBeatActive = metroActive;
        }

        if (force || snap.IsLoopEnabled != _lastIsLoopEnabled || snap.LoopStartBar != _lastLoopStartBar || snap.LoopEndBar != _lastLoopEndBar)
        {
            _lastIsLoopEnabled = snap.IsLoopEnabled;
            _lastLoopStartBar = snap.LoopStartBar;
            _lastLoopEndBar = snap.LoopEndBar;
            _suppressEngineSync = true;
            try
            {
                IsLoopEnabled = snap.IsLoopEnabled;
                if (snap.IsLoopEnabled && snap.LoopStartBar >= 1 && snap.LoopEndBar >= snap.LoopStartBar)
                {
                    LoopStartBar = snap.LoopStartBar;
                    LoopEndBar = snap.LoopEndBar;
                }
            }
            finally { _suppressEngineSync = false; }
        }

        int thresholdTenths = (int)Math.Round(snap.SpeedTrainerThresholdPercent * 10.0);
        int lastPassTenths = snap.LastPassAccuracyPercent.HasValue ? (int)Math.Round(snap.LastPassAccuracyPercent.Value * 10.0) : -1;
        if (force || snap.IsSpeedTrainerEnabled != _lastSpeedTrainerEnabled || snap.SpeedTrainerCleanPassCount != _lastSpeedTrainerCleanPassCount
            || lastPassTenths != _lastSpeedTrainerAccTenths || thresholdTenths != _lastSpeedTrainerThresholdTenths)
        {
            _lastSpeedTrainerEnabled = snap.IsSpeedTrainerEnabled;
            _lastSpeedTrainerCleanPassCount = snap.SpeedTrainerCleanPassCount;
            _lastSpeedTrainerAccTenths = lastPassTenths;
            _lastSpeedTrainerThresholdTenths = thresholdTenths;
            _suppressEngineSync = true;
            IsSpeedTrainerEnabled = snap.IsSpeedTrainerEnabled;
            _suppressEngineSync = false;
            SpeedTrainerCleanPassCount = snap.SpeedTrainerCleanPassCount;
            SpeedTrainerStatusText = snap.LastPassAccuracyPercent.HasValue
                ? LocalizationService.Format(
                    "Practice_SpeedTrainerLastFormat",
                    snap.SpeedTrainerCleanPassCount,
                    snap.LastPassAccuracyPercent.Value.ToString("F1", CultureInfo.CurrentCulture))
                : LocalizationService.Format(
                    "Practice_SpeedTrainerGoalFormat",
                    snap.SpeedTrainerCleanPassCount,
                    snap.SpeedTrainerThresholdPercent.ToString("F0", CultureInfo.CurrentCulture));
        }

        if (snap.HandAssignmentVersion != _lastHandAssignmentVersion)
        {
            EnsureOrDeferScore();
        }
    }

    /// <summary>Seeks the engine to <paramref name="songMs"/> and wakes the render loop.</summary>
    public void SeekToMs(double songMs)
    {
        _engine.SeekToMs(songMs);
        CommitEngineState();
    }
    /// <summary>Applies a bar-range loop selected via timeline drag.</summary>
    public void SetLoopFromTimeline(int startBar, int endBar)
    {
        _engine.SetLoopBars(startBar, endBar);
        CommitEngineState();
    }
    /// <summary>Toggles between Play and Pause.</summary>
    [RelayCommand]
    public void TogglePlayPause()
    {
        if (!HasLoadedSong)
        {
            return;
        }
        if (_engine.Snapshot.State is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            _engine.Pause();
        }
        else
        {
            _engine.Play();
        }
        CommitEngineState();
    }
    /// <summary>Restarts playback from the start or loop start bar.</summary>
    [RelayCommand]
    public void Restart()
    {
        if (HasLoadedSong)
        {
            _engine.Restart();
            CommitEngineState();
        }
    }
    /// <summary>Stops playback and sends All Notes Off.</summary>
    [RelayCommand]
    public void Stop()
    {
        _engine.Stop();
        CommitEngineState();
    }
    /// <summary>Increases tempo by 5% (up to 150%).</summary>
    [RelayCommand] public void TempoUp() => SetTempo(_engine.TempoPercent + PracticeEngine.TempoStepPercent);
    /// <summary>Decreases tempo by 5% (down to 25%).</summary>
    [RelayCommand] public void TempoDown() => SetTempo(_engine.TempoPercent - PracticeEngine.TempoStepPercent);
    /// <summary>Sets the engine tempo percentage (clamped 25–150 in 5% steps).</summary>
    public void SetTempo(int percent)
    {
        _engine.SetTempoPercent(percent);
        CommitEngineState();
    }
    /// <summary>Toggles between <see cref="PracticeMode.Wait"/> and <see cref="PracticeMode.PlayAlong"/>.</summary>
    [RelayCommand]
    public void ToggleWaitMode()
    {
        PracticeMode next = _engine.Mode == PracticeMode.Wait ? PracticeMode.PlayAlong : PracticeMode.Wait;
        _engine.SetMode(next);
        CommitEngineState();
        SaveSetting(s => s with { PracticeMode = next });
    }
    /// <summary>Cycles the active practice hand: Both -&gt; Right -&gt; Left -&gt; Both.</summary>
    [RelayCommand]
    public void CycleHand()
    {
        _engine.SetHand(_engine.Hand switch
        {
            PracticeHand.Both => PracticeHand.Right,
            PracticeHand.Right => PracticeHand.Left,
            _ => PracticeHand.Both
        });
        CommitEngineState();
    }

    /// <summary>Applies the loop bar range currently entered in <see cref="LoopStartBar"/> and <see cref="LoopEndBar"/>.</summary>
    [RelayCommand]
    public void ApplyLoop()
    {
        if (!HasLoadedSong)
        {
            return;
        }
        int start = (int)Math.Round(LoopStartBar ?? 1m);
        _engine.SetLoopBars(start, (int)Math.Round(LoopEndBar ?? start));
        CommitEngineState();
    }

    /// <summary>Disables section looping while preserving playhead position.</summary>
    [RelayCommand]
    public void ClearLoop()
    {
        _engine.ClearLoop();
        CommitEngineState();
    }

    /// <summary>Sets the loop start bar to the current playhead bar and enables looping (<c>[</c> shortcut).</summary>
    [RelayCommand]
    public void SetLoopStartToCurrentBar()
    {
        if (!HasLoadedSong)
        {
            return;
        }
        int maxBar = Math.Max(1, _engine.CurrentSong?.Bars.Count ?? 1);
        int cur = Math.Clamp(_engine.Snapshot.CurrentBarNumber, 1, maxBar);
        _engine.SetLoopBars(cur, _engine.Loop.IsEnabled ? Math.Max(cur, _engine.Loop.EndBar) : maxBar);
        CommitEngineState();
    }

    /// <summary>Sets the loop end bar to the current playhead bar and enables looping (<c>]</c> shortcut).</summary>
    [RelayCommand]
    public void SetLoopEndToCurrentBar()
    {
        if (!HasLoadedSong)
        {
            return;
        }
        int maxBar = Math.Max(1, _engine.CurrentSong?.Bars.Count ?? 1);
        int cur = Math.Clamp(_engine.Snapshot.CurrentBarNumber, 1, maxBar);
        _engine.SetLoopBars(_engine.Loop.IsEnabled ? Math.Min(cur, _engine.Loop.StartBar) : 1, cur);
        CommitEngineState();
    }

    private void CommitEngineState()
    {
        SyncFromSnapshot(force: false);
        _requestWake();
    }

    partial void OnSelectedModeChanged(PracticeMode value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetMode(value);
            CommitEngineState();
            SaveSetting(s => s with { PracticeMode = value });
        }
    }
    partial void OnShowAllPracticeControlsChanged(bool value) => SaveSetting(s => s with { ShowAllPracticeControls = value });
    partial void OnSelectedHandChanged(PracticeHand value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetHand(value);
            CommitEngineState();
        }
    }
    partial void OnTempoPercentChanged(int value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetTempoPercent(value);
            CommitEngineState();
        }
    }
    partial void OnIsLoopEnabledChanged(bool value)
    {
        if (!_suppressEngineSync)
        {
            if (value)
            {
                ApplyLoop();
            }
            else
            {
                ClearLoop();
            }
        }
    }
    partial void OnLoopStartBarChanged(decimal? value)
    {
        if (!_suppressEngineSync && IsLoopEnabled && value.HasValue)
        {
            ApplyLoop();
        }
    }
    partial void OnLoopEndBarChanged(decimal? value)
    {
        if (!_suppressEngineSync && IsLoopEnabled && value.HasValue)
        {
            ApplyLoop();
        }
    }
    partial void OnAutoPlayInactiveHandChanged(bool value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetAutoPlayInactiveHand(value);
            _requestWake();
        }
    }
    partial void OnCountInEnabledChanged(bool value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetCountInEnabled(value);
            _requestWake();
        }
    }
    partial void OnMetronomeEnabledChanged(bool value)
    {
        if (!_suppressEngineSync)
        {
            _engine.SetMetronomeEnabled(value);
            _requestWake();
        }
    }

    partial void OnSelectedViewModeChanged(ViewModeOption value)
    {
        if (value is null || _suppressEngineSync)
        {
            return;
        }
        SaveSetting(s => s with { ViewMode = value.Mode });
        EnsureOrDeferScore();
        ViewModeChanged?.Invoke(value.Mode);
        _requestWake();
    }

    partial void OnSelectedQuantizationChanged(QuantizationOption value)
    {
        if (value is null || _suppressEngineSync)
        {
            return;
        }
        SaveSetting(s => s with { QuantizationGrid = value.Grid });
        RecomputeCurrentScore();
        _requestWake();
    }

    partial void OnFallSpeedChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.25, 4.0) : 1.0;
        if (!double.IsFinite(value) || Math.Abs(clamped - value) > 1e-6)
        {
            FallSpeed = clamped;
            return;
        }
        FallSpeedText = $"{clamped.ToString("F2", CultureInfo.CurrentCulture)}x";
        if (!_suppressEngineSync)
        {
            SaveSetting(s => s with { FallSpeed = clamped });
            VisualSettingsChanged?.Invoke();
        }
    }

    partial void OnShowNoteNamesChanged(bool value)
    {
        if (!_suppressEngineSync)
        {
            SaveSetting(s => s with { ShowNoteNames = value });
            VisualSettingsChanged?.Invoke();
        }
    }

    partial void OnIsSpeedTrainerEnabledChanged(bool value)
    {
        if (_suppressEngineSync)
        {
            return;
        }
        if (value && !IsLoopEnabled && HasLoadedSong)
        {
            int start = (int)Math.Round(LoopStartBar ?? 1m);
            _engine.SetLoopBars(start, (int)Math.Round(LoopEndBar ?? start));
        }
        int startTempo = SnapTempoTo5((int)Math.Round((double)(SpeedTrainerStartTempo ?? 75m)), 25, 100);
        double threshold = Math.Clamp((double)(SpeedTrainerThreshold ?? 90m), 1.0, 100.0);
        _suppressEngineSync = true;
        SpeedTrainerStartTempo = startTempo;
        SpeedTrainerThreshold = (decimal)threshold;
        _suppressEngineSync = false;
        _engine.SetSpeedTrainer(value, threshold, value ? startTempo : null);
        CommitEngineState();
    }

    partial void OnSpeedTrainerStartTempoChanged(decimal? value)
    {
        if (_suppressEngineSync || !value.HasValue)
        {
            return;
        }
        int startTempo = SnapTempoTo5((int)Math.Round((double)value.Value), 25, 100);
        if (startTempo != value.Value)
        {
            _suppressEngineSync = true;
            try
            {
                SpeedTrainerStartTempo = startTempo;
            }
            finally { _suppressEngineSync = false; }
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SpeedTrainerStartTempo)));
        }
        if (IsSpeedTrainerEnabled)
        {
            _engine.SetSpeedTrainer(true, Math.Clamp((double)(SpeedTrainerThreshold ?? 90m), 1.0, 100.0), startTempo);
            CommitEngineState();
        }
    }

    partial void OnSpeedTrainerThresholdChanged(decimal? value)
    {
        if (_suppressEngineSync || !value.HasValue)
        {
            return;
        }
        double threshold = Math.Clamp((double)value.Value, 1.0, 100.0);
        decimal clamped = (decimal)threshold;
        if (clamped != value.Value)
        {
            _suppressEngineSync = true;
            try
            {
                SpeedTrainerThreshold = clamped;
            }
            finally { _suppressEngineSync = false; }
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SpeedTrainerThreshold)));
        }
        if (IsSpeedTrainerEnabled)
        {
            _engine.SetSpeedTrainer(true, threshold, startTempoPercent: null);
            CommitEngineState();
        }
    }

    private void SaveSetting(Func<AppSettings, AppSettings> mutator) =>
        _settings = _updateSettings is not null ? _updateSettings(mutator) : _settingsStore.Update(mutator);

    private bool IsCurrentScoreUpToDate() =>
        _engine.CurrentSong is { } song && CurrentQuantizedScore is not null
        && ReferenceEquals(_scoredSong, song) && _scoredGrid == SelectedQuantization.Grid
        && _scoredHandVersion == _engine.Snapshot.HandAssignmentVersion;

    private void ClearCurrentScore()
    {
        _quantizeCts.Cancel();
        _quantizeVersion++;
        _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        _scoredSong = null;
        _scoredHandVersion = -1;
        if (CurrentQuantizedScore is not null)
        {
            CurrentQuantizedScore = null;
            ScoreChanged?.Invoke(null);
        }
    }

    private void EnsureOrDeferScore()
    {
        _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        if (!RequiresQuantizedScore || _engine.CurrentSong is null)
        {
            ClearCurrentScore();
            return;
        }
        if (!IsCurrentScoreUpToDate())
        {
            RecomputeCurrentScore();
        }
    }

    private void RecomputeCurrentScore()
    {
        if (UseAsyncBackgroundWork)
        {
            _ = RecomputeCurrentScoreAsync();
            return;
        }
        _quantizeCts.Cancel();
        _quantizeVersion++;
        _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        SongModel? song = _engine.CurrentSong;
        _scoredSong = song;
        _scoredGrid = SelectedQuantization.Grid;
        _scoredHandVersion = _lastHandAssignmentVersion;
        CurrentQuantizedScore = song is null ? null : SheetMusicQuantizer.QuantizeFromSpan(song, _engine.Snapshot.NoteHands, _scoredGrid);
        ScoreChanged?.Invoke(CurrentQuantizedScore);
    }

    /// <summary>Asynchronously quantizes the currently loaded song off the UI thread.</summary>
    public async Task RecomputeCurrentScoreAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }
        CancellationTokenSource cts = _quantizeCts.Begin(cancellationToken, out CancellationToken ct);
        int version = ++_quantizeVersion;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            SongModel? song = _engine.CurrentSong;
            QuantizationGrid grid = SelectedQuantization.Grid;
            int handVersion = _engine.Snapshot.HandAssignmentVersion;
            _lastHandAssignmentVersion = handVersion;
            if (song is null || !RequiresQuantizedScore)
            {
                ClearCurrentScore();
                return;
            }
            IsQuantizing = true;
            HandAssignment[] handsCopy = _engine.Snapshot.NoteHands.ToArray();
            QuantizedScore score = await Task.Run(() => { ct.ThrowIfCancellationRequested(); return SheetMusicQuantizer.QuantizeFromSpan(song, handsCopy, grid); }, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || version != _quantizeVersion || !ReferenceEquals(_engine.CurrentSong, song)
                || SelectedQuantization.Grid != grid || _engine.Snapshot.HandAssignmentVersion != handVersion || !RequiresQuantizedScore)
            {
                return;
            }
            _scoredSong = song;
            _scoredGrid = grid;
            _scoredHandVersion = handVersion;
            CurrentQuantizedScore = score;
            ScoreChanged?.Invoke(score);
            _requestWake();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("PracticeViewModel", "Asynchronous sheet-music quantization failed.", ex);
            if (!_disposed && version == _quantizeVersion)
            {
                _scoredSong = null;
                _scoredHandVersion = -1;
                if (CurrentQuantizedScore is not null)
                {
                    CurrentQuantizedScore = null;
                    ScoreChanged?.Invoke(null);
                }
                _requestWake();
            }
        }
        finally
        {
            IsQuantizing = false;
            _quantizeCts.Complete(cts);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _quantizeCts.Cancel();
        }
    }

    private ViewModeOption FindViewModeOption(PracticeViewMode mode) => AvailableViewModes.FirstOrDefault(m => m.Mode == mode) ?? AvailableViewModes[0];
    private QuantizationOption FindQuantizationOption(QuantizationGrid grid) => AvailableQuantizations.FirstOrDefault(q => q.Grid == grid) ?? AvailableQuantizations[2];

    private static int SnapTempoTo5(int percent, int min, int max) =>
        Math.Clamp((int)(Math.Round(Math.Clamp(percent, min, max) / 5.0, MidpointRounding.AwayFromZero) * 5), min, max);

    private static string[] CreatePitchNoteNames()
    {
        string[] classes = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        var names = new string[128];
        for (int p = 0; p < 128; p++)
        {
            names[p] = $"{classes[p % 12]}{(p / 12) - 1}";
        }
        return names;
    }
}
