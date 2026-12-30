using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Localization;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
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
    private static readonly IReadOnlyDictionary<int, byte> EmptyFingerings = new Dictionary<int, byte>(0);

    private readonly PracticeEngine _engine;
    private readonly SettingsStore _settingsStore;
    private readonly Action _requestWake;
    private readonly Func<Func<AppSettings, AppSettings>, AppSettings>? _updateSettings;
    private readonly LibraryService? _libraryService;
    private readonly Action<string>? _onSongFingeringsChanged;
    private readonly Action? _onNavigateToLibrary;

    private AppSettings _settings;
    private bool _suppressEngineSync;
    private bool _isSongUnloaded;
    private bool _lastIsPlaying;
    private bool _lastIsSustain;
    private bool _lastMetronomeBeatActive;
    private bool _lastIsLoopEnabled;
    private bool _lastSpeedTrainerEnabled;
    private bool _lastIsReadyCountdown;
    private bool _lastIsWaitingForStartKey;
    private bool _hasFingeringOverride;
    private bool _isSidecarSaved;
    private CtsSlot _quantizeCts;
    private CtsSlot _fingeringCts;
    private int _quantizeVersion;
    private int _fingeringLoadVersion;
    private int _fingeringGenerationEpoch;
    private volatile bool _disposed;
    private int _lastDisplayedSecond = -1;
    private int _lastDurationSecond = -1;
    private int _lastBarNumber = -1;
    private int _lastTotalBars = -1;
    private int _lastTempoPercent = -1;
    private int _lastCombo = -1;
    private int _lastRoundedAccuracyTenths = -1;
    private int _lastLoopStartBar = -1;
    private int _lastLoopEndBar = -1;
    private int _lastSpeedTrainerCleanPassCount = -1;
    private int _lastSpeedTrainerAccTenths = -2;
    private int _lastSpeedTrainerThresholdTenths = -1;
    private int _lastHandAssignmentVersion = -1;
    private int _scoredHandVersion = -1;
    private int _lastFingeringVersion = -1;
    private int _scoredFingeringVersion = -1;
    private int _lastReadyCountdownRemainingSeconds = -1;
    private int _lastWaitStartKeyPitch = -1;
    private int _lastWaitStartKeyTargetCount = -1;
    private HandSize? _savedSidecarHandSize;
    private int? _savedSidecarDepth;
    private AutoFingeringHandScope? _savedSidecarHandScope;
    private int? _activeAutoBarStart;
    private int? _activeAutoBarEnd;
    private PracticeFingeringUndoState? _fingeringUndoState;
    private PracticeMode _lastMode = (PracticeMode)(-1);
    private PracticeHand _lastHand = (PracticeHand)(-1);
    private SongModel? _scoredSong;
    private QuantizationGrid _scoredGrid;

    private sealed record PracticeFingeringUndoState(
        string SongId,
        bool HasOverride,
        IReadOnlyDictionary<int, byte>? OverrideFingerings,
        bool WasSidecarSaved,
        HandSize? SavedHandSize,
        int? SavedDepth,
        AutoFingeringHandScope? SavedHandScope,
        int? SavedBarStart,
        int? SavedBarEnd);

    private SongModel? ActiveLoadedSong => _isSongUnloaded ? null : _engine.CurrentSong;
    private PracticeViewMode EffectiveViewMode => SelectedViewMode?.Mode ?? PracticeViewMode.FallingNotes;
    private QuantizationGrid EffectiveQuantizationGrid => SelectedQuantization?.Grid ?? QuantizationGrid.Sixteenth;
    private bool RequiresQuantizedScore => EffectiveViewMode != PracticeViewMode.FallingNotes;

    /// <summary>Initializes a new instance of <see cref="PracticeViewModel"/>.</summary>
    public PracticeViewModel(PracticeEngine engine, SettingsStore settingsStore, AppSettings initialSettings, Action requestWake, Func<Func<AppSettings, AppSettings>, AppSettings>? updateSettings = null)
        : this(engine, settingsStore, initialSettings, requestWake, updateSettings, null, null, null)
    {
    }

    /// <summary>Initializes a new instance of <see cref="PracticeViewModel"/> with optional library sidecar persistence and navigation callbacks.</summary>
    public PracticeViewModel(
        PracticeEngine engine,
        SettingsStore settingsStore,
        AppSettings initialSettings,
        Action requestWake,
        Func<Func<AppSettings, AppSettings>, AppSettings>? updateSettings,
        LibraryService? libraryService,
        Action<string>? onSongFingeringsChanged = null,
        Action? onNavigateToLibrary = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _settings = (initialSettings ?? throw new ArgumentNullException(nameof(initialSettings))).Normalize();
        _requestWake = requestWake ?? throw new ArgumentNullException(nameof(requestWake));
        _updateSettings = updateSettings;
        _libraryService = libraryService;
        _onSongFingeringsChanged = onSongFingeringsChanged;
        _onNavigateToLibrary = onNavigateToLibrary;

        AvailableViewModes = BuildViewModeOptions();
        WithSuppressedSync(() =>
        {
            FallSpeed = _settings.FallSpeed;
            ShowNoteNames = _settings.ShowNoteNames;
            ShowFingerings = _settings.ShowFingerings;
            RightHandColor = _settings.RightHandColor;
            LeftHandColor = _settings.LeftHandColor;
            SelectedViewMode = FindViewModeOption(_settings.ViewMode);
            SelectedQuantization = FindQuantizationOption(_settings.QuantizationGrid);
            ShowAllPracticeControls = _settings.ShowAllPracticeControls;
        });
        _engine.SetMode(_settings.PracticeMode);
        UpdateFingeringCapabilityFlags();
        SyncFromSnapshot(force: true);
    }

    internal bool UseAsyncBackgroundWork
    {
        get;
        set;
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
        get;
        private set;
    }
    /// <summary>Gets the available sheet-music rhythmic quantization grids.</summary>
    public IReadOnlyList<QuantizationOption> AvailableQuantizations { get; } = [new(QuantizationGrid.Quarter, "1/4"), new(QuantizationGrid.Eighth, "1/8"), new(QuantizationGrid.Sixteenth, "1/16"), new(QuantizationGrid.ThirtySecond, "1/32")];
    /// <summary>Gets the currently quantized grand-staff score, or <see langword="null"/> if no song is loaded.</summary>
    public QuantizedScore? CurrentQuantizedScore
    {
        get;
        private set;
    }

    /// <summary>Raised whenever visual preferences change.</summary>
    public event Action? VisualSettingsChanged;
    /// <summary>Raised whenever a new song is loaded into (or unloaded from) the practice engine.</summary>
    public event Action<SongModel?>? SongLoaded;
    /// <summary>Raised whenever <see cref="CurrentQuantizedScore"/> is recomputed.</summary>
    public event Action<QuantizedScore?>? ScoreChanged;
    /// <summary>Raised whenever the active <see cref="PracticeViewMode"/> changes.</summary>
    public event Action<PracticeViewMode>? ViewModeChanged;
    /// <summary>Raised when a touch or pointer piano key on the on-screen keyboard is pressed or released.</summary>
    public event Action<int, bool>? VirtualPianoKeyTriggered;
    /// <summary>Raised whenever the effective per-note fingerings for the active song change.</summary>
    public event Action<IReadOnlyDictionary<int, byte>?>? EffectiveFingeringsChanged;

    internal void HandleVirtualPianoKey(int pitch, bool isPressed) => VirtualPianoKeyTriggered?.Invoke(pitch, isPressed);

    /// <summary>Gets the currently loaded song title.</summary>
    [ObservableProperty]
    public partial string SongTitle { get; set; } = "No Song Loaded";
    /// <summary>Gets a value indicating whether a song is currently loaded for practice.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunAutoFingering))]
    public partial bool HasLoadedSong
    {
        get; set;
    }
    /// <summary>Gets or sets the active practice mode.</summary>
    [ObservableProperty]
    public partial PracticeMode SelectedMode { get; set; } = AppSettings.DefaultPracticeMode;
    /// <summary>Gets or sets a value indicating whether the toolbar's secondary options row is visible.</summary>
    [ObservableProperty]
    public partial bool ShowAllPracticeControls
    {
        get; set;
    }
    /// <summary>Gets or sets the active hand filter.</summary>
    [ObservableProperty]
    public partial PracticeHand SelectedHand { get; set; } = PracticeHand.Both;
    /// <summary>Gets or sets the active workspace view mode option.</summary>
    [ObservableProperty]
    public partial ViewModeOption SelectedViewMode { get; set; } = null!;
    /// <summary>Gets or sets the active sheet-music quantization grid option.</summary>
    [ObservableProperty]
    public partial QuantizationOption SelectedQuantization { get; set; } = null!;
    /// <summary>Gets or sets a value indicating whether inactive-hand notes auto-play through MIDI output.</summary>
    [ObservableProperty]
    public partial bool AutoPlayInactiveHand { get; set; } = true;
    /// <summary>Gets or sets the tempo percentage (25–150 in 5% steps).</summary>
    [ObservableProperty]
    public partial int TempoPercent { get; set; } = PracticeEngine.DefaultTempoPercent;
    /// <summary>Gets the formatted tempo percentage label.</summary>
    [ObservableProperty]
    public partial string TempoText { get; set; } = "100%";
    /// <summary>Gets or sets a value indicating whether section looping is enabled.</summary>
    [ObservableProperty]
    public partial bool IsLoopEnabled
    {
        get; set;
    }
    /// <summary>Gets or sets the one-based loop start bar bound to <c>NumericUpDown</c>.</summary>
    [ObservableProperty]
    public partial decimal? LoopStartBar { get; set; } = 1m;
    /// <summary>Gets or sets the one-based inclusive loop end bar bound to <c>NumericUpDown</c>.</summary>
    [ObservableProperty]
    public partial decimal? LoopEndBar { get; set; } = 1m;
    /// <summary>Gets the maximum one-based bar number for the loaded song.</summary>
    [ObservableProperty]
    public partial decimal MaxBarNumber { get; set; } = 1m;
    /// <summary>Gets or sets a value indicating whether the one-bar count-in is enabled.</summary>
    [ObservableProperty]
    public partial bool CountInEnabled
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether the metronome click and visual pulse are enabled.</summary>
    [ObservableProperty]
    public partial bool MetronomeEnabled
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether note pitch names are drawn on keys and falling blocks.</summary>
    [ObservableProperty]
    public partial bool ShowNoteNames { get; set; } = true;
    /// <summary>Gets or sets a value indicating whether 1–5 piano fingerings are drawn on sheet music and falling blocks.</summary>
    [ObservableProperty]
    public partial bool ShowFingerings { get; set; } = true;
    /// <summary>Gets or sets the falling-note speed multiplier (<c>0.25..4.0</c>).</summary>
    [ObservableProperty]
    public partial double FallSpeed { get; set; } = 1.0;
    /// <summary>Gets the formatted fall speed label.</summary>
    [ObservableProperty]
    public partial string FallSpeedText { get; set; } = "1.00x";
    /// <summary>Gets or sets the right-hand hex color.</summary>
    [ObservableProperty]
    public partial string RightHandColor { get; set; } = AppSettings.DefaultRightHandColor;
    /// <summary>Gets or sets the left-hand hex color.</summary>
    [ObservableProperty]
    public partial string LeftHandColor { get; set; } = AppSettings.DefaultLeftHandColor;
    /// <summary>Gets a value indicating whether playback or count-in is currently active.</summary>
    [ObservableProperty]
    public partial bool IsPlaying
    {
        get; set;
    }
    /// <summary>Gets the Play/Pause button text.</summary>
    [ObservableProperty]
    public partial string PlayPauseLabel { get; set; } = "Play";
    /// <summary>Gets the formatted elapsed/total song time readout.</summary>
    [ObservableProperty]
    public partial string TimeReadout { get; set; } = "00:00 / 00:00";
    /// <summary>Gets the formatted current bar readout.</summary>
    [ObservableProperty]
    public partial string BarReadout { get; set; } = "Bar 1 / 1";
    /// <summary>Gets a value indicating whether the engine is currently in Listen mode.</summary>
    [ObservableProperty]
    public partial bool IsListenMode
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether grading HUD metrics should be shown.</summary>
    [ObservableProperty]
    public partial bool IsGradedMode { get; set; } = true;
    /// <summary>Gets the formatted live combo counter text.</summary>
    [ObservableProperty]
    public partial string ComboText { get; set; } = "0x";
    /// <summary>Gets the formatted live accuracy percentage text.</summary>
    [ObservableProperty]
    public partial string AccuracyText { get; set; } = "0.0%";
    /// <summary>Gets a value indicating whether sustain pedal (CC 64) is currently pressed.</summary>
    [ObservableProperty]
    public partial bool IsSustainPressed
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the metronome visual beat pulse indicator is lit.</summary>
    [ObservableProperty]
    public partial bool IsMetronomeBeatActive
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether automatic Speed Trainer progression is enabled.</summary>
    [ObservableProperty]
    public partial bool IsSpeedTrainerEnabled
    {
        get; set;
    }
    /// <summary>Gets or sets the starting tempo percentage (25–100 in 5% steps) for Speed Trainer.</summary>
    [ObservableProperty]
    public partial decimal? SpeedTrainerStartTempo { get; set; } = 75m;
    /// <summary>Gets or sets the clean-pass accuracy threshold percentage (1–100) for Speed Trainer.</summary>
    [ObservableProperty]
    public partial decimal? SpeedTrainerThreshold { get; set; } = (decimal)SpeedTrainer.DefaultThresholdPercent;
    /// <summary>Gets the number of clean passes achieved in Speed Trainer.</summary>
    [ObservableProperty]
    public partial int SpeedTrainerCleanPassCount
    {
        get; set;
    }
    /// <summary>Gets the formatted Speed Trainer status readout.</summary>
    [ObservableProperty]
    public partial string SpeedTrainerStatusText { get; set; } = LocalizationService.GetString("Practice_SpeedTrainerDefaultStatus");
    /// <summary>Gets a value indicating whether sheet-music quantization is currently running in the background.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyIndicatorVisible))]
    public partial bool IsQuantizing
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether Auto Fingering generation is currently running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusyIndicatorVisible))]
    [NotifyPropertyChangedFor(nameof(CanRunAutoFingering))]
    public partial bool IsGeneratingFingerings
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether any background Practice operation (quantization or fingering generation) is active.</summary>
    public bool IsBusyIndicatorVisible => IsQuantizing || IsGeneratingFingerings;
    /// <summary>Gets a value indicating whether the Auto Fingering SplitButton can be invoked.</summary>
    public bool CanRunAutoFingering => HasLoadedSong && !IsGeneratingFingerings;
    /// <summary>Gets a value indicating whether the Practice Auto Fingering status InfoBar is open.</summary>
    [ObservableProperty]
    public partial bool HasFingeringInfoBar
    {
        get; set;
    }
    /// <summary>Gets the title displayed in the Practice Auto Fingering status InfoBar.</summary>
    [ObservableProperty]
    public partial string FingeringInfoBarTitle { get; set; } = string.Empty;
    /// <summary>Gets the message displayed in the Practice Auto Fingering status InfoBar.</summary>
    [ObservableProperty]
    public partial string FingeringInfoBarMessage { get; set; } = string.Empty;
    /// <summary>Gets a value indicating whether the Practice Auto Fingering status InfoBar represents an error.</summary>
    [ObservableProperty]
    public partial bool IsFingeringInfoBarError
    {
        get; set;
    }
    /// <summary>Gets a monotonically increasing notification counter bumped on each fingering InfoBar update.</summary>
    [ObservableProperty]
    public partial int FingeringNotificationVersion
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the last fingering mutation can be undone from the InfoBar.</summary>
    [ObservableProperty]
    public partial bool CanUndoFingering
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the currently loaded song has any active fingerings (original or generated).</summary>
    [ObservableProperty]
    public partial bool HasActiveFingerings
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the active fingerings on the loaded song were generated by Auto Fingering.</summary>
    [ObservableProperty]
    public partial bool IsAutoFingeringApplied
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether an active-fingering summary pill should be visible next to the toolbar SplitButton.</summary>
    [ObservableProperty]
    public partial bool HasActiveFingeringBadge
    {
        get; set;
    }
    /// <summary>Gets the compact localized summary of the currently applied fingerings (e.g. <c>"Hand L · Depth 7"</c> or <c>"MusicXML"</c>).</summary>
    [ObservableProperty]
    public partial string ActiveFingeringBadgeText { get; set; } = string.Empty;
    /// <summary>Gets the dynamic localized tooltip for the Auto Fingering SplitButton reflecting active and saved settings.</summary>
    [ObservableProperty]
    public partial string AutoFingeringToolTip { get; set; } = string.Empty;
    /// <summary>Gets the dynamic localized automation name for the Auto Fingering SplitButton.</summary>
    [ObservableProperty]
    public partial string AutoFingeringAutomationName { get; set; } = string.Empty;
    /// <summary>Gets a value indicating whether original MusicXML fingerings exist and can be restored over the current override.</summary>
    [ObservableProperty]
    public partial bool CanRestoreOriginalFingerings
    {
        get; set;
    }
    /// <summary>Gets or sets a value indicating whether the one-time Auto Fingering discovery TeachingTip is open.</summary>
    [ObservableProperty]
    public partial bool IsAutoFingeringTipOpen
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether a Play Along start-readiness countdown is currently active.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReadinessActive))]
    public partial bool IsReadyCountdown
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether Play Along mode is currently waiting for the first expected key.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReadinessActive))]
    public partial bool IsWaitingForStartKey
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether Play Along start readiness (countdown or wait-for-first-key) is currently active.</summary>
    public bool IsReadinessActive => IsReadyCountdown || IsWaitingForStartKey;
    /// <summary>Gets the localized status text displayed for active Play Along start readiness.</summary>
    [ObservableProperty]
    public partial string ReadinessBannerText { get; set; } = string.Empty;

    private void WithSuppressedSync(Action action)
    {
        bool prev = _suppressEngineSync;
        _suppressEngineSync = true;
        try
        {
            action();
        }
        finally
        {
            _suppressEngineSync = prev;
        }
    }

    private static ViewModeOption[] BuildViewModeOptions() =>
    [
        new(PracticeViewMode.FallingNotes, LocalizationService.GetString("ViewMode_FallingNotes")),
        new(PracticeViewMode.SheetMusic, LocalizationService.GetString("ViewMode_SheetMusic")),
        new(PracticeViewMode.SplitView, LocalizationService.GetString("ViewMode_SplitView"))
    ];

    /// <summary>Navigates back to the Song Library workspace from the empty Practice state.</summary>
    [RelayCommand]
    public void GoToLibrary() => _onNavigateToLibrary?.Invoke();

    /// <summary>Refreshes culture-sensitive and localized readouts after a runtime language change.</summary>
    public void RefreshLocalizedStrings()
    {
        PracticeMode mode = SelectedMode;
        PracticeHand hand = SelectedHand;
        PracticeViewMode viewMode = EffectiveViewMode;
        WithSuppressedSync(() =>
        {
            AvailableModes = [PracticeMode.Listen, PracticeMode.PlayAlong, PracticeMode.Wait];
            AvailableHands = [PracticeHand.Both, PracticeHand.Right, PracticeHand.Left];
            AvailableViewModes = BuildViewModeOptions();
            OnPropertyChanged(nameof(AvailableModes));
            OnPropertyChanged(nameof(AvailableHands));
            OnPropertyChanged(nameof(AvailableViewModes));
            SelectedMode = mode;
            SelectedHand = hand;
            SelectedViewMode = FindViewModeOption(viewMode);
            OnPropertyChanged(nameof(SelectedMode));
            OnPropertyChanged(nameof(SelectedHand));
            OnPropertyChanged(nameof(SelectedViewMode));
        });

        if (!HasLoadedSong)
        {
            SongTitle = LocalizationService.GetString("Practice_NoSongLoaded");
        }
        FallSpeedText = $"{FallSpeed.ToString("F2", CultureInfo.CurrentCulture)}x";
        UpdateFingeringCapabilityFlags();
        SyncFromSnapshot(force: true);
    }

    /// <summary>Loads a song into the underlying <see cref="PracticeEngine"/> and resets HUD/loop ranges.</summary>
    public void LoadSong(SongModel song, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides = null, int? splitPoint = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        _fingeringCts.Cancel();
        int loadVersion = ++_fingeringLoadVersion;
        _fingeringGenerationEpoch++;
        IsGeneratingFingerings = false;
        _isSongUnloaded = false;
        _fingeringUndoState = null;
        _hasFingeringOverride = _isSidecarSaved = false;
        _savedSidecarHandSize = null;
        _savedSidecarDepth = null;
        _savedSidecarHandScope = null;
        _activeAutoBarStart = null;
        _activeAutoBarEnd = null;
        IsAutoFingeringTipOpen = false;
        DismissFingeringInfoBar();

        _engine.LoadSong(song, trackHandOverrides, splitPoint);
        HasLoadedSong = true;
        SongTitle = song.Title;
        int barCount = Math.Max(1, song.Bars.Count);
        WithSuppressedSync(() =>
        {
            MaxBarNumber = barCount;
            LoopStartBar = 1m;
            LoopEndBar = barCount;
        });

        bool asyncSidecarPending = false;
        if (_libraryService is not null && !string.IsNullOrWhiteSpace(song.Id))
        {
            if (UseAsyncBackgroundWork)
            {
                asyncSidecarPending = true;
                _ = LoadSavedFingeringsForSongAsync(song, loadVersion);
            }
            else
            {
                ApplyLoadedSidecar(_libraryService.LoadSongFingerings(song.Id), _libraryService.GetById(song.Id), resetWhenMissing: false);
            }
        }

        UpdateFingeringCapabilityFlags();
        RefreshNotation();
        SongLoaded?.Invoke(song);
        EffectiveFingeringsChanged?.Invoke(_engine.EffectiveNoteFingerings);
        SyncFromSnapshot(force: true);
        if (!asyncSidecarPending)
        {
            MaybeShowAutoFingeringTip();
        }
    }

    /// <summary>Stops playback and cleanly unloads the active song (for example when deleted from the Library or absent after backup restore).</summary>
    public void UnloadSong()
    {
        _fingeringCts.Cancel();
        _quantizeCts.Cancel();
        _fingeringLoadVersion++;
        _fingeringGenerationEpoch++;
        _quantizeVersion++;
        IsQuantizing = false;
        IsGeneratingFingerings = false;
        _engine.Stop();
        _engine.ClearLoop();
        _isSongUnloaded = true;
        HasLoadedSong = false;
        SongTitle = LocalizationService.GetString("Practice_NoSongLoaded");
        _fingeringUndoState = null;
        _hasFingeringOverride = _isSidecarSaved = false;
        _savedSidecarHandSize = null;
        _savedSidecarDepth = null;
        _savedSidecarHandScope = null;
        _activeAutoBarStart = null;
        _activeAutoBarEnd = null;
        IsAutoFingeringTipOpen = false;
        DismissFingeringInfoBar();
        ClearCurrentScore();
        WithSuppressedSync(() =>
        {
            MaxBarNumber = 1m;
            LoopStartBar = 1m;
            LoopEndBar = 1m;
            IsLoopEnabled = false;
            IsSpeedTrainerEnabled = false;
        });
        TimeReadout = "00:00 / 00:00";
        BarReadout = LocalizationService.Format("Practice_BarReadoutFormat", 1, 1);
        _lastDisplayedSecond = _lastDurationSecond = _lastBarNumber = _lastTotalBars = -1;
        UpdateFingeringCapabilityFlags();
        SongLoaded?.Invoke(null);
        EffectiveFingeringsChanged?.Invoke(null);
        SyncFromSnapshot(force: true);
        _requestWake();
    }

    /// <summary>Re-quantizes the currently loaded song using the active hand assignments and quantization grid.</summary>
    public void RefreshNotation()
    {
        if (RequiresQuantizedScore && ActiveLoadedSong is not null)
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
        PracticeMode previousSettingsMode = _settings.PracticeMode;
        _settings = settings.Normalize();
        _engine.ApplySettings(_settings);
        bool gridChanged = EffectiveQuantizationGrid != _settings.QuantizationGrid;
        bool viewModeChanged = EffectiveViewMode != _settings.ViewMode;
        bool practiceModeChanged = previousSettingsMode != _settings.PracticeMode && _engine.Mode != _settings.PracticeMode;

        WithSuppressedSync(() =>
        {
            FallSpeed = _settings.FallSpeed;
            ShowNoteNames = _settings.ShowNoteNames;
            ShowFingerings = _settings.ShowFingerings;
            RightHandColor = _settings.RightHandColor;
            LeftHandColor = _settings.LeftHandColor;
            SelectedViewMode = FindViewModeOption(_settings.ViewMode);
            SelectedQuantization = FindQuantizationOption(_settings.QuantizationGrid);
            ShowAllPracticeControls = _settings.ShowAllPracticeControls;
        });

        // MS-11: sync engine PracticeMode on Reset Defaults / Backup Restore so Practice toolbar stays in sync.
        if (practiceModeChanged)
        {
            _engine.SetMode(_settings.PracticeMode);
            SyncFromSnapshot(force: true);
        }

        if (RequiresQuantizedScore)
        {
            if (ActiveLoadedSong is not null && (gridChanged || !IsCurrentScoreUpToDate()))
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
            ViewModeChanged?.Invoke(EffectiveViewMode);
        }
        UpdateFingeringCapabilityFlags();
        VisualSettingsChanged?.Invoke();
    }

    /// <summary>Synchronizes observable HUD properties from <see cref="PracticeEngine.Snapshot"/>.</summary>
    public void SyncFromSnapshot(bool force = false)
    {
        PracticeRenderSnapshot snap = _engine.Snapshot;
        bool playing = !_isSongUnloaded && ViewModelHelpers.IsActivePlaybackState(snap.State);
        if (force || playing != _lastIsPlaying)
        {
            _lastIsPlaying = IsPlaying = playing;
            PlayPauseLabel = LocalizationService.GetString(playing ? "Practice_Pause" : "Practice_Play");
        }

        int curSec = _isSongUnloaded ? 0 : Math.Max(0, (int)(snap.CurrentSongMs / 1000.0));
        int totSec = _isSongUnloaded ? 0 : Math.Max(0, (int)(snap.SongDurationMs / 1000.0));
        if (force || curSec != _lastDisplayedSecond || totSec != _lastDurationSecond)
        {
            _lastDisplayedSecond = curSec;
            _lastDurationSecond = totSec;
            TimeReadout = string.Create(CultureInfo.CurrentCulture, $"{curSec / 60:D2}:{curSec % 60:D2} / {totSec / 60:D2}:{totSec % 60:D2}");
        }

        int totalBars = Math.Max(1, ActiveLoadedSong?.Bars.Count ?? 1);
        int currentBar = _isSongUnloaded ? 1 : Math.Clamp(snap.CurrentBarNumber, 1, totalBars);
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
            IsGradedMode = !IsListenMode;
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
            _lastIsSustain = IsSustainPressed = snap.IsSustainPressed;
        }

        if (force || snap.IsReadyCountdown != _lastIsReadyCountdown || snap.ReadyCountdownRemainingSeconds != _lastReadyCountdownRemainingSeconds
            || snap.IsWaitingForStartKey != _lastIsWaitingForStartKey || snap.WaitStartKeyPitch != _lastWaitStartKeyPitch || snap.WaitStartKeyTargetCount != _lastWaitStartKeyTargetCount)
        {
            _lastIsReadyCountdown = IsReadyCountdown = snap.IsReadyCountdown;
            _lastReadyCountdownRemainingSeconds = snap.ReadyCountdownRemainingSeconds;
            _lastIsWaitingForStartKey = IsWaitingForStartKey = snap.IsWaitingForStartKey;
            _lastWaitStartKeyPitch = snap.WaitStartKeyPitch;
            _lastWaitStartKeyTargetCount = snap.WaitStartKeyTargetCount;
            ReadinessBannerText = snap.IsReadyCountdown
                ? LocalizationService.Format("Practice_ReadyCountdownFormat", snap.ReadyCountdownRemainingSeconds)
                : snap.IsWaitingForStartKey
                    ? (snap.WaitStartKeyTargetCount == 1 && snap.WaitStartKeyPitch is >= 0 and < 128
                        ? LocalizationService.Format("Practice_WaitingForKeyFormat", ViewModelHelpers.FormatNoteName(snap.WaitStartKeyPitch))
                        : LocalizationService.GetString(snap.WaitStartKeyTargetCount > 1 ? "Practice_WaitingForChordStart" : "Practice_WaitingForFirstKey"))
                    : string.Empty;
        }

        bool metroActive = (snap.MetronomeEnabled || snap.IsCountingIn) && snap.MetronomeFlashIntensity > 0.25f;
        if (force || metroActive != _lastMetronomeBeatActive)
        {
            _lastMetronomeBeatActive = IsMetronomeBeatActive = metroActive;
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
            finally
            {
                _suppressEngineSync = false;
            }
        }

        int thresholdTenths = (int)Math.Round(snap.SpeedTrainerThresholdPercent * 10.0);
        int lastPassTenths = snap.LastPassAccuracyPercent.HasValue ? (int)Math.Round(snap.LastPassAccuracyPercent.Value * 10.0) : -1;
        if (force || snap.IsSpeedTrainerEnabled != _lastSpeedTrainerEnabled || snap.SpeedTrainerCleanPassCount != _lastSpeedTrainerCleanPassCount
            || lastPassTenths != _lastSpeedTrainerAccTenths || thresholdTenths != _lastSpeedTrainerThresholdTenths)
        {
            _lastSpeedTrainerEnabled = snap.IsSpeedTrainerEnabled;
            _lastSpeedTrainerCleanPassCount = SpeedTrainerCleanPassCount = snap.SpeedTrainerCleanPassCount;
            _lastSpeedTrainerAccTenths = lastPassTenths;
            _lastSpeedTrainerThresholdTenths = thresholdTenths;
            _suppressEngineSync = true;
            IsSpeedTrainerEnabled = snap.IsSpeedTrainerEnabled;
            _suppressEngineSync = false;
            SpeedTrainerStatusText = snap.LastPassAccuracyPercent.HasValue
                ? LocalizationService.Format("Practice_SpeedTrainerLastFormat", snap.SpeedTrainerCleanPassCount, snap.LastPassAccuracyPercent.Value.ToString("F1", CultureInfo.CurrentCulture))
                : LocalizationService.Format("Practice_SpeedTrainerGoalFormat", snap.SpeedTrainerCleanPassCount, snap.SpeedTrainerThresholdPercent.ToString("F0", CultureInfo.CurrentCulture));
        }

        if (snap.HandAssignmentVersion != _lastHandAssignmentVersion || snap.FingeringVersion != _lastFingeringVersion)
        {
            EnsureOrDeferScore();
        }
    }

    /// <summary>Seeks the engine to <paramref name="songMs"/> and wakes the render loop.</summary>
    public void SeekToMs(double songMs)
    {
        if (ActiveLoadedSong is null)
        {
            return;
        }
        _engine.SeekToMs(songMs);
        CommitEngineState();
    }

    /// <summary>Applies a bar-range loop selected via timeline drag.</summary>
    public void SetLoopFromTimeline(int startBar, int endBar)
    {
        if (ActiveLoadedSong is null)
        {
            return;
        }
        _engine.SetLoopBars(startBar, endBar);
        CommitEngineState();
    }

    /// <summary>Toggles between Play and Pause.</summary>
    [RelayCommand]
    public void TogglePlayPause()
    {
        if (!HasLoadedSong || ActiveLoadedSong is null)
        {
            return;
        }
        if (ViewModelHelpers.IsActivePlaybackState(_engine.Snapshot.State))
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
        if (HasLoadedSong && ActiveLoadedSong is not null)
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
        if (!HasLoadedSong || ActiveLoadedSong is null)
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
    public void SetLoopStartToCurrentBar() => SetLoopEdgeToCurrentBar(isStart: true);

    /// <summary>Sets the loop end bar to the current playhead bar and enables looping (<c>]</c> shortcut).</summary>
    [RelayCommand]
    public void SetLoopEndToCurrentBar() => SetLoopEdgeToCurrentBar(isStart: false);

    private void SetLoopEdgeToCurrentBar(bool isStart)
    {
        if (!HasLoadedSong || ActiveLoadedSong is not { } song)
        {
            return;
        }
        int maxBar = Math.Max(1, song.Bars.Count);
        int cur = Math.Clamp(_engine.Snapshot.CurrentBarNumber, 1, maxBar);
        int start = isStart ? cur : (_engine.Loop.IsEnabled ? Math.Min(cur, _engine.Loop.StartBar) : 1);
        int end = isStart ? (_engine.Loop.IsEnabled ? Math.Max(cur, _engine.Loop.EndBar) : maxBar) : cur;
        _engine.SetLoopBars(start, end);
        CommitEngineState();
    }

    private void CommitEngineAction(Action action)
    {
        action();
        CommitEngineState();
    }

    private void CommitEngineState()
    {
        SyncFromSnapshot(force: false);
        _requestWake();
    }

    private void IfNotSuppressed(Action action)
    {
        if (!_suppressEngineSync)
        {
            action();
        }
    }

    partial void OnSelectedModeChanged(PracticeMode value) => IfNotSuppressed(() =>
    {
        CommitEngineAction(() => _engine.SetMode(value));
        SaveSetting(s => s with { PracticeMode = value });
    });

    partial void OnShowAllPracticeControlsChanged(bool value) => IfNotSuppressed(() => SaveSetting(s => s with { ShowAllPracticeControls = value }));
    partial void OnSelectedHandChanged(PracticeHand value) => IfNotSuppressed(() => CommitEngineAction(() => _engine.SetHand(value)));
    partial void OnTempoPercentChanged(int value) => IfNotSuppressed(() => CommitEngineAction(() => _engine.SetTempoPercent(value)));
    partial void OnIsLoopEnabledChanged(bool value) => IfNotSuppressed(() =>
    {
        if (value)
        {
            ApplyLoop();
        }
        else
        {
            ClearLoop();
        }
    });

    partial void OnLoopStartBarChanged(decimal? value) => IfNotSuppressed(() =>
    {
        if (IsLoopEnabled && value.HasValue)
        {
            ApplyLoop();
        }
    });

    partial void OnLoopEndBarChanged(decimal? value) => IfNotSuppressed(() =>
    {
        if (IsLoopEnabled && value.HasValue)
        {
            ApplyLoop();
        }
    });

    partial void OnAutoPlayInactiveHandChanged(bool value) => IfNotSuppressed(() =>
    {
        _engine.SetAutoPlayInactiveHand(value);
        _requestWake();
    });

    partial void OnCountInEnabledChanged(bool value) => IfNotSuppressed(() =>
    {
        _engine.SetCountInEnabled(value);
        _requestWake();
    });

    partial void OnMetronomeEnabledChanged(bool value) => IfNotSuppressed(() =>
    {
        _engine.SetMetronomeEnabled(value);
        _requestWake();
    });

    partial void OnSelectedViewModeChanged(ViewModeOption value) => IfNotSuppressed(() =>
    {
        if (value is null)
        {
            WithSuppressedSync(() => SelectedViewMode = FindViewModeOption(_settings.ViewMode));
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedViewMode)));
            return;
        }
        SaveSetting(s => s with { ViewMode = value.Mode });
        EnsureOrDeferScore();
        ViewModeChanged?.Invoke(value.Mode);
        MaybeShowAutoFingeringTip();
        _requestWake();
    });

    partial void OnSelectedQuantizationChanged(QuantizationOption value) => IfNotSuppressed(() =>
    {
        if (value is null)
        {
            WithSuppressedSync(() => SelectedQuantization = FindQuantizationOption(_settings.QuantizationGrid));
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedQuantization)));
            return;
        }
        SaveSetting(s => s with { QuantizationGrid = value.Grid });
        RecomputeCurrentScore();
        _requestWake();
    });

    partial void OnFallSpeedChanged(double value)
    {
        double clamped = double.IsFinite(value) ? Math.Clamp(value, 0.25, 4.0) : 1.0;
        if (!double.IsFinite(value) || Math.Abs(clamped - value) > 1e-6)
        {
            FallSpeed = clamped;
            return;
        }
        FallSpeedText = $"{clamped.ToString("F2", CultureInfo.CurrentCulture)}x";
        IfNotSuppressed(() =>
        {
            SaveSetting(s => s with { FallSpeed = clamped });
            VisualSettingsChanged?.Invoke();
        });
    }

    partial void OnShowNoteNamesChanged(bool value) => IfNotSuppressed(() =>
    {
        SaveSetting(s => s with { ShowNoteNames = value });
        VisualSettingsChanged?.Invoke();
    });

    partial void OnShowFingeringsChanged(bool value) => IfNotSuppressed(() =>
    {
        SaveSetting(s => s with { ShowFingerings = value });
        UpdateFingeringCapabilityFlags();
        VisualSettingsChanged?.Invoke();
        _requestWake();
    });

    /// <summary>Creates an <see cref="AutoFingeringDialogViewModel"/> pre-populated for the currently loaded song.</summary>
    public AutoFingeringDialogViewModel? CreateAutoFingeringDialogViewModel() =>
        ActiveLoadedSong is not { } song
            ? null
            : new AutoFingeringDialogViewModel(
                song,
                _engine.Snapshot.NoteHands.ToArray(),
                _engine.EffectiveNoteFingerings,
                _settings.DefaultHandSize,
                _settings.DefaultAutoFingeringDepth,
                _engine.Loop.IsEnabled ? _engine.Loop.StartBar : null,
                _engine.Loop.IsEnabled ? _engine.Loop.EndBar : null,
                _settings.DefaultAutoFingeringHandScope,
                existingAreAutoGenerated: _hasFingeringOverride,
                currentAppliedSummary: BuildCurrentAppliedDialogSummary(),
                originalMusicXmlFingerings: _engine.EffectiveNoteFingerings is { Count: > 0 } ? song.NoteFingerings : null);

    /// <summary>Runs Auto Fingering immediately using the saved default hand size, search depth, and hand scope.</summary>
    [RelayCommand]
    public async Task QuickAutoFingeringAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || ActiveLoadedSong is not { } song || IsGeneratingFingerings)
        {
            return;
        }
        CancellationTokenSource cts = _fingeringCts.Begin(cancellationToken, out CancellationToken ct);
        int version = ++_fingeringLoadVersion;
        int generationEpoch = ++_fingeringGenerationEpoch;
        IsGeneratingFingerings = true;
        try
        {
            if (_disposed)
            {
                cts.Cancel();
                return;
            }
            HandAssignment[] handsCopy = _engine.Snapshot.NoteHands.ToArray();
            IReadOnlyDictionary<int, byte>? cur = _engine.EffectiveNoteFingerings;
            // AUD-P1-09: preserve original MusicXML anchors (when not explicitly cleared) without anchoring old auto-generated fingerings.
            bool preserveOriginalAnchors = song.NoteFingerings is { Count: > 0 } && cur is { Count: > 0 };
            var options = new AutoFingeringOptions
            {
                HandSize = _settings.DefaultHandSize,
                Depth = _settings.DefaultAutoFingeringDepth,
                HandScope = _settings.DefaultAutoFingeringHandScope,
                ExistingPolicy = preserveOriginalAnchors ? ExistingFingeringPolicy.KeepAsAnchors : ExistingFingeringPolicy.ReplaceAll,
                ExistingFingerings = preserveOriginalAnchors ? song.NoteFingerings! : (cur ?? EmptyFingerings)
            };

            AutoFingeringResult result = UseAsyncBackgroundWork
                ? await Task.Run(() => PianoPlayerAutoFingerer.Generate(song, handsCopy, options, null, ct), ct).ConfigureAwait(true)
                : PianoPlayerAutoFingerer.Generate(song, handsCopy, options, null, ct);

            if (_disposed || ct.IsCancellationRequested || version != _fingeringLoadVersion || !ReferenceEquals(ActiveLoadedSong, song))
            {
                return;
            }
            if (result.AnnotatedNoteCount == 0 && result.AnchoredNoteCount == 0)
            {
                ShowFingeringInfoBar(
                    LocalizationService.GetString("Practice_FingeringInfoTitleError"),
                    LocalizationService.GetString("AutoFingering_NoTargetNotesError"),
                    isError: true,
                    canUndo: false);
                return;
            }
            await ApplyAutoFingeringResultAsync(result, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn("PracticeViewModel", "Quick auto fingering generation failed.", ex);
            if (!_disposed && version == _fingeringLoadVersion)
            {
                ShowFingeringInfoBar(
                    LocalizationService.GetString("Practice_FingeringInfoTitleError"),
                    LocalizationService.Format("AutoFingering_ErrorFormat", ex.Message),
                    isError: true,
                    canUndo: false);
            }
        }
        finally
        {
            if (generationEpoch == _fingeringGenerationEpoch || _disposed)
            {
                IsGeneratingFingerings = false;
            }
            _fingeringCts.Complete(cts);
        }
    }

    /// <summary>Applies a completed <see cref="AutoFingeringResult"/> to the active song, persists the sidecar and last-applied settings, and enables Undo.</summary>
    public async Task ApplyAutoFingeringResultAsync(AutoFingeringResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_disposed || ActiveLoadedSong is null)
        {
            return;
        }
        IReadOnlyDictionary<int, byte>? previousFingerings = _engine.EffectiveNoteFingerings;
        bool hadPriorFingerings = previousFingerings is { Count: > 0 };
        int changedCount = AutoFingeringResult.CountChangedNotes(previousFingerings, result.Fingerings);
        string msg = AutoFingeringOptionLists.FormatAppliedInfoMessage(result, changedCount, hadPriorFingerings, out string title);

        bool committed = await CommitFingeringMutationAsync(
            captureUndo: true,
            applyToEngine: () => _engine.SetNoteFingerings(result.Fingerings),
            nextHasOverride: true,
            toSave: result.Fingerings,
            size: result.HandSize,
            depth: result.Depth,
            handScope: result.HandScope,
            nextBarStart: result.StartBar,
            nextBarEnd: result.EndBar,
            infoTitle: title,
            infoMessage: msg,
            canUndo: true,
            cancellationToken).ConfigureAwait(true);
        if (!committed)
        {
            return;
        }

        if (_settings.DefaultHandSize != result.HandSize
            || _settings.DefaultAutoFingeringDepth != result.Depth
            || _settings.DefaultAutoFingeringHandScope != result.HandScope
            || !_settings.ShowFingerings
            || !ShowFingerings)
        {
            SaveSetting(s => s with
            {
                DefaultHandSize = result.HandSize,
                DefaultAutoFingeringDepth = result.Depth,
                DefaultAutoFingeringHandScope = result.HandScope,
                ShowFingerings = true
            });
            if (!ShowFingerings)
            {
                WithSuppressedSync(() => ShowFingerings = true);
                VisualSettingsChanged?.Invoke();
            }
            UpdateFingeringCapabilityFlags();
            _requestWake();
        }
        if (IsAutoFingeringTipOpen)
        {
            DismissAutoFingeringTip();
        }
    }

    /// <summary>Clears all active fingerings for the loaded song (including MusicXML fingerings) and enables Undo.</summary>
    [RelayCommand]
    public Task ClearFingeringsAsync()
    {
        if (!HasActiveFingerings || ActiveLoadedSong is null)
        {
            return Task.CompletedTask;
        }
        return CommitFingeringMutationAsync(
            true,
            _engine.ClearNoteFingerings,
            true,
            null,
            null,
            null,
            null,
            null,
            null,
            LocalizationService.GetString("Practice_FingeringInfoTitleCleared"),
            LocalizationService.GetString("Practice_FingeringCleared"),
            true,
            CancellationToken.None);
    }

    /// <summary>Restores the original MusicXML fingerings embedded in the loaded song and enables Undo.</summary>
    [RelayCommand]
    public Task RestoreOriginalMusicXmlFingeringsAsync()
    {
        if (!CanRestoreOriginalFingerings || ActiveLoadedSong is null)
        {
            return Task.CompletedTask;
        }
        return CommitFingeringMutationAsync(
            true,
            () => _engine.SetNoteFingerings(null),
            false,
            null,
            null,
            null,
            null,
            null,
            null,
            LocalizationService.GetString("Practice_FingeringInfoTitleRestored"),
            LocalizationService.GetString("Practice_FingeringRestored"),
            true,
            CancellationToken.None);
    }

    /// <summary>Reverts the most recent Auto Fingering generation, clear, or restore action for the loaded song.</summary>
    [RelayCommand]
    public Task UndoFingeringChangeAsync()
    {
        if (_disposed || _fingeringUndoState is not { } undo || ActiveLoadedSong is not { } song || !string.Equals(undo.SongId, song.Id, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }
        _fingeringUndoState = null;
        bool saveSidecar = undo.WasSidecarSaved && undo.OverrideFingerings is not null;
        return CommitFingeringMutationAsync(
            captureUndo: false,
            () => _engine.SetNoteFingerings(undo.HasOverride ? undo.OverrideFingerings ?? EmptyFingerings : null),
            undo.HasOverride,
            saveSidecar ? undo.OverrideFingerings : null,
            saveSidecar ? undo.SavedHandSize ?? _settings.DefaultHandSize : null,
            saveSidecar ? undo.SavedDepth ?? _settings.DefaultAutoFingeringDepth : null,
            saveSidecar ? undo.SavedHandScope ?? _settings.DefaultAutoFingeringHandScope : null,
            undo.SavedBarStart,
            undo.SavedBarEnd,
            LocalizationService.GetString("Practice_FingeringInfoTitleUndone"),
            LocalizationService.GetString("Practice_FingeringUndone"),
            canUndo: false,
            CancellationToken.None);
    }

    private async Task<bool> CommitFingeringMutationAsync(
        bool captureUndo, Action applyToEngine, bool nextHasOverride,
        IReadOnlyDictionary<int, byte>? toSave, HandSize? size, int? depth, AutoFingeringHandScope? handScope,
        int? nextBarStart, int? nextBarEnd,
        string infoTitle, string infoMessage, bool canUndo, CancellationToken ct)
    {
        if (_disposed || ActiveLoadedSong is not { } song)
        {
            return false;
        }
        // MS-08: bump mutation version so switching songs or triggering another mutation mid-await cannot corrupt the new song's state or InfoBar.
        int mutationVersion = ++_fingeringLoadVersion;
        if (captureUndo)
        {
            _fingeringUndoState = CaptureCurrentUndoState(song.Id);
        }
        applyToEngine();
        _hasFingeringOverride = nextHasOverride;
        _activeAutoBarStart = nextBarStart;
        _activeAutoBarEnd = nextBarEnd;
        if (toSave is not null && size.HasValue && depth.HasValue)
        {
            _savedSidecarHandSize = size.Value;
            _savedSidecarDepth = depth.Value;
            _savedSidecarHandScope = handScope ?? AutoFingeringHandScope.BothHands;
        }
        else
        {
            _savedSidecarHandSize = null;
            _savedSidecarDepth = null;
            _savedSidecarHandScope = null;
        }

        SidecarPersistOutcome outcome = await PersistSidecarChangeAsync(song, mutationVersion, toSave, size, depth, handScope, ct).ConfigureAwait(true);
        if (_disposed || mutationVersion != _fingeringLoadVersion || !ReferenceEquals(ActiveLoadedSong, song))
        {
            return false;
        }
        NotifyFingeringsUpdated();
        if (outcome == SidecarPersistOutcome.Failed)
        {
            ShowFingeringInfoBar(
                LocalizationService.GetString("Practice_FingeringInfoTitleError"),
                LocalizationService.GetString("Storage_SaveErrorNotice"),
                isError: true,
                canUndo: false);
            return false;
        }
        ShowFingeringInfoBar(infoTitle, infoMessage, isError: false, canUndo: canUndo);
        return true;
    }

    private enum SidecarPersistOutcome
    {
        Succeeded,
        Failed,
        Superseded
    }

    private async Task<SidecarPersistOutcome> PersistSidecarChangeAsync(
        SongModel song, int mutationVersion, IReadOnlyDictionary<int, byte>? toSave,
        HandSize? size, int? depth, AutoFingeringHandScope? handScope, CancellationToken ct)
    {
        if (_libraryService is null || string.IsNullOrWhiteSpace(song.Id))
        {
            return SidecarPersistOutcome.Succeeded;
        }
        bool isSave = toSave is not null && size.HasValue && depth.HasValue;
        bool ok;
        try
        {
            ok = isSave
                ? (UseAsyncBackgroundWork
                    ? await _libraryService.SaveSongFingeringsAsync(song.Id, toSave!, size!.Value, depth!.Value, handScope, ct).ConfigureAwait(true)
                    : _libraryService.SaveSongFingerings(song.Id, toSave!, size!.Value, depth!.Value, handScope))
                : (UseAsyncBackgroundWork
                    ? await _libraryService.ClearSongFingeringsAsync(song.Id, ct).ConfigureAwait(true)
                    : _libraryService.ClearSongFingerings(song.Id));
        }
        catch (OperationCanceledException)
        {
            return SidecarPersistOutcome.Superseded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("PracticeViewModel", $"Persisting fingering sidecar for song '{song.Id}' failed.", ex);
            ok = false;
        }

        if (_disposed || mutationVersion != _fingeringLoadVersion || !ReferenceEquals(ActiveLoadedSong, song))
        {
            return SidecarPersistOutcome.Superseded;
        }

        if (isSave)
        {
            _isSidecarSaved = ok;
            _savedSidecarHandSize = ok ? size!.Value : null;
            _savedSidecarDepth = ok ? depth!.Value : null;
            _savedSidecarHandScope = ok ? (handScope ?? AutoFingeringHandScope.BothHands) : null;
        }
        else
        {
            _isSidecarSaved = false;
            _savedSidecarHandSize = null;
            _savedSidecarDepth = null;
            _savedSidecarHandScope = null;
        }
        if (ok)
        {
            _onSongFingeringsChanged?.Invoke(song.Id);
            return SidecarPersistOutcome.Succeeded;
        }
        return SidecarPersistOutcome.Failed;
    }

    /// <summary>Dismisses the Practice Auto Fingering status InfoBar.</summary>
    [RelayCommand]
    public void DismissFingeringInfoBar()
    {
        HasFingeringInfoBar = IsFingeringInfoBarError = CanUndoFingering = false;
        FingeringInfoBarTitle = string.Empty;
        FingeringInfoBarMessage = string.Empty;
    }

    partial void OnHasFingeringInfoBarChanged(bool value)
    {
        if (!value)
        {
            IsFingeringInfoBarError = CanUndoFingering = false;
            FingeringInfoBarTitle = string.Empty;
            FingeringInfoBarMessage = string.Empty;
        }
    }

    /// <summary>Dismisses the one-time Auto Fingering discovery TeachingTip and persists that it has been seen.</summary>
    [RelayCommand]
    public void DismissAutoFingeringTip()
    {
        IsAutoFingeringTipOpen = false;
        if (!_settings.HasSeenAutoFingeringTip)
        {
            SaveSetting(static s => s with { HasSeenAutoFingeringTip = true });
        }
    }

    /// <summary>Reloads saved fingerings when <paramref name="songId"/> was modified in the Library view.</summary>
    public void RefreshFingeringsFromLibrary(string songId)
    {
        if (_disposed || _libraryService is null || ActiveLoadedSong is not { } song || !string.Equals(song.Id, songId, StringComparison.Ordinal))
        {
            return;
        }
        // MS-08: clear stale Undo button / InfoBar when Library mutates the active song's fingerings.
        _fingeringUndoState = null;
        DismissFingeringInfoBar();
        if (UseAsyncBackgroundWork)
        {
            _ = LoadSavedFingeringsForSongAsync(song, ++_fingeringLoadVersion, resetWhenMissing: true);
        }
        else
        {
            ApplyLoadedSidecar(_libraryService.LoadSongFingerings(song.Id), _libraryService.GetById(song.Id), resetWhenMissing: true);
            NotifyFingeringsUpdated();
        }
    }

    private PracticeFingeringUndoState CaptureCurrentUndoState(string songId)
    {
        IReadOnlyDictionary<int, byte>? snapshot = null;
        if (_hasFingeringOverride)
        {
            IReadOnlyDictionary<int, byte>? current = _engine.EffectiveNoteFingerings;
            snapshot = current is { Count: > 0 } ? new Dictionary<int, byte>(current) : EmptyFingerings;
        }
        return new PracticeFingeringUndoState(
            songId,
            _hasFingeringOverride,
            snapshot,
            _isSidecarSaved,
            _savedSidecarHandSize,
            _savedSidecarDepth,
            _savedSidecarHandScope,
            _activeAutoBarStart,
            _activeAutoBarEnd);
    }

    private bool ApplyLoadedSidecar(IReadOnlyDictionary<int, byte>? saved, LibraryEntry? entry, bool resetWhenMissing)
    {
        if (saved is not null)
        {
            _engine.SetNoteFingerings(saved);
            _hasFingeringOverride = _isSidecarSaved = true;
            _savedSidecarHandSize = entry?.AutoFingeringHandSize ?? _settings.DefaultHandSize;
            _savedSidecarDepth = entry?.AutoFingeringDepth ?? _settings.DefaultAutoFingeringDepth;
            _savedSidecarHandScope = entry?.AutoFingeringHandScope ?? AutoFingeringHandScope.BothHands;
            _activeAutoBarStart = _activeAutoBarEnd = null;
            return true;
        }
        if (resetWhenMissing)
        {
            _engine.SetNoteFingerings(null);
            _hasFingeringOverride = _isSidecarSaved = false;
            _savedSidecarHandSize = null;
            _savedSidecarDepth = null;
            _savedSidecarHandScope = null;
            _activeAutoBarStart = _activeAutoBarEnd = null;
            return true;
        }
        return false;
    }

    private async Task LoadSavedFingeringsForSongAsync(SongModel song, int version, bool resetWhenMissing = false)
    {
        if (_disposed || _libraryService is null || string.IsNullOrWhiteSpace(song.Id))
        {
            return;
        }
        CancellationTokenSource cts = _fingeringCts.Begin(CancellationToken.None, out CancellationToken ct);
        try
        {
            IReadOnlyDictionary<int, byte>? saved = await _libraryService.LoadSongFingeringsAsync(song.Id, ct).ConfigureAwait(true);
            LibraryEntry? entry = await _libraryService.GetByIdAsync(song.Id, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || version != _fingeringLoadVersion || !ReferenceEquals(ActiveLoadedSong, song))
            {
                return;
            }
            if (ApplyLoadedSidecar(saved, entry, resetWhenMissing))
            {
                NotifyFingeringsUpdated();
            }
            else
            {
                UpdateFingeringCapabilityFlags();
            }
            MaybeShowAutoFingeringTip();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn("PracticeViewModel", $"Loading saved fingerings for song '{song.Id}' failed.", ex);
        }
        finally
        {
            _fingeringCts.Complete(cts);
        }
    }

    private void NotifyFingeringsUpdated()
    {
        UpdateFingeringCapabilityFlags();
        RefreshNotation();
        EffectiveFingeringsChanged?.Invoke(_engine.EffectiveNoteFingerings);
        _requestWake();
    }

    private void UpdateFingeringCapabilityFlags()
    {
        SongModel? song = ActiveLoadedSong;
        HasActiveFingerings = song is not null && _engine.EffectiveNoteFingerings is { Count: > 0 };
        CanRestoreOriginalFingerings = song?.NoteFingerings is { Count: > 0 } && _hasFingeringOverride;
        IsAutoFingeringApplied = HasActiveFingerings && _hasFingeringOverride;

        string coreBadge = IsAutoFingeringApplied
            ? AutoFingeringOptionLists.FormatAppliedSummary(
                _savedSidecarHandSize ?? _settings.DefaultHandSize,
                _savedSidecarDepth ?? _settings.DefaultAutoFingeringDepth,
                _savedSidecarHandScope ?? AutoFingeringHandScope.BothHands,
                _activeAutoBarStart,
                _activeAutoBarEnd)
            : HasActiveFingerings
                ? LocalizationService.GetString("Practice_AutoFingeringBadgeOriginal")
                : string.Empty;

        ActiveFingeringBadgeText = !string.IsNullOrEmpty(coreBadge) && !ShowFingerings
            ? LocalizationService.Format("Practice_AutoFingeringBadgeHiddenFormat", coreBadge)
            : coreBadge;
        HasActiveFingeringBadge = !string.IsNullOrEmpty(ActiveFingeringBadgeText);

        string defaultsSummary = AutoFingeringOptionLists.FormatAppliedSummary(
            _settings.DefaultHandSize,
            _settings.DefaultAutoFingeringDepth,
            _settings.DefaultAutoFingeringHandScope);

        AutoFingeringToolTip = HasActiveFingeringBadge
            ? LocalizationService.Format("Practice_AutoFingeringToolTipActiveFormat", ActiveFingeringBadgeText, defaultsSummary)
            : LocalizationService.Format("Practice_AutoFingeringToolTipWithDefaultsFormat", defaultsSummary);

        AutoFingeringAutomationName = HasActiveFingeringBadge
            ? LocalizationService.Format("Practice_AutoFingeringAutomationAppliedFormat", ActiveFingeringBadgeText, defaultsSummary)
            : LocalizationService.Format("Practice_AutoFingeringAutomationDefaultFormat", defaultsSummary);
    }

    private string BuildCurrentAppliedDialogSummary() =>
        IsAutoFingeringApplied
            ? LocalizationService.Format(
                "AutoFingering_CurrentStatusAutoFormat",
                AutoFingeringOptionLists.FormatAppliedSummary(
                    _savedSidecarHandSize ?? _settings.DefaultHandSize,
                    _savedSidecarDepth ?? _settings.DefaultAutoFingeringDepth,
                    _savedSidecarHandScope ?? AutoFingeringHandScope.BothHands,
                    _activeAutoBarStart,
                    _activeAutoBarEnd))
            : HasActiveFingerings
                ? LocalizationService.GetString("AutoFingering_CurrentStatusOriginal")
                : LocalizationService.GetString("AutoFingering_CurrentStatusNone");

    private void MaybeShowAutoFingeringTip()
    {
        if (!_settings.HasSeenAutoFingeringTip && HasLoadedSong && EffectiveViewMode is PracticeViewMode.SheetMusic or PracticeViewMode.SplitView && !HasActiveFingerings && !IsGeneratingFingerings)
        {
            IsAutoFingeringTipOpen = true;
        }
    }

    private void ShowFingeringInfoBar(string title, string message, bool isError, bool canUndo)
    {
        IsFingeringInfoBarError = isError;
        FingeringInfoBarTitle = title;
        FingeringInfoBarMessage = message;
        CanUndoFingering = canUndo;
        HasFingeringInfoBar = true;
        FingeringNotificationVersion++;
    }

    partial void OnIsSpeedTrainerEnabledChanged(bool value) => IfNotSuppressed(() =>
    {
        if (value && !IsLoopEnabled && HasLoadedSong && ActiveLoadedSong is not null)
        {
            int start = (int)Math.Round(LoopStartBar ?? 1m);
            _engine.SetLoopBars(start, (int)Math.Round(LoopEndBar ?? start));
        }
        int startTempo = SnapTempoTo5((int)Math.Round((double)(SpeedTrainerStartTempo ?? 75m)), 25, 100);
        double threshold = Math.Clamp((double)(SpeedTrainerThreshold ?? 90m), 1.0, 100.0);
        WithSuppressedSync(() =>
        {
            SpeedTrainerStartTempo = startTempo;
            SpeedTrainerThreshold = (decimal)threshold;
        });
        CommitEngineAction(() => _engine.SetSpeedTrainer(value, threshold, value ? startTempo : null));
    });

    partial void OnSpeedTrainerStartTempoChanged(decimal? value) => IfNotSuppressed(() =>
    {
        if (!value.HasValue)
        {
            return;
        }
        int startTempo = SnapTempoTo5((int)Math.Round((double)value.Value), 25, 100);
        if (startTempo != value.Value)
        {
            WithSuppressedSync(() => SpeedTrainerStartTempo = startTempo);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SpeedTrainerStartTempo)));
        }
        if (IsSpeedTrainerEnabled)
        {
            CommitEngineAction(() => _engine.SetSpeedTrainer(true, Math.Clamp((double)(SpeedTrainerThreshold ?? 90m), 1.0, 100.0), startTempo));
        }
    });

    partial void OnSpeedTrainerThresholdChanged(decimal? value) => IfNotSuppressed(() =>
    {
        if (!value.HasValue)
        {
            return;
        }
        double threshold = Math.Clamp((double)value.Value, 1.0, 100.0);
        if ((decimal)threshold != value.Value)
        {
            WithSuppressedSync(() => SpeedTrainerThreshold = (decimal)threshold);
            ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SpeedTrainerThreshold)));
        }
        if (IsSpeedTrainerEnabled)
        {
            CommitEngineAction(() => _engine.SetSpeedTrainer(true, threshold, null));
        }
    });

    private void SaveSetting(Func<AppSettings, AppSettings> mutator)
    {
        if (_updateSettings is not null)
        {
            _settings = _updateSettings(mutator);
            return;
        }
        if (UseAsyncBackgroundWork)
        {
            _settings = mutator(_settings).Normalize();
            _settingsStore.EnqueueUpdate(mutator);
            return;
        }
        try
        {
            _settings = _settingsStore.Update(mutator);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("PracticeViewModel", "Saving practice setting failed; retaining value in memory.", ex);
            _settings = mutator(_settings).Normalize();
        }
    }

    private bool IsCurrentScoreUpToDate() =>
        ActiveLoadedSong is { } song && CurrentQuantizedScore is not null && ReferenceEquals(_scoredSong, song)
        && _scoredGrid == EffectiveQuantizationGrid && _scoredHandVersion == _engine.Snapshot.HandAssignmentVersion && _scoredFingeringVersion == _engine.Snapshot.FingeringVersion;

    private void ClearCurrentScore()
    {
        _quantizeCts.Cancel();
        _quantizeVersion++;
        _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        _lastFingeringVersion = _engine.Snapshot.FingeringVersion;
        _scoredSong = null;
        _scoredHandVersion = _scoredFingeringVersion = -1;
        if (CurrentQuantizedScore is not null)
        {
            CurrentQuantizedScore = null;
            ScoreChanged?.Invoke(null);
        }
    }

    private void EnsureOrDeferScore()
    {
        _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        _lastFingeringVersion = _engine.Snapshot.FingeringVersion;
        if (!RequiresQuantizedScore || ActiveLoadedSong is null)
        {
            ClearCurrentScore();
        }
        else if (!IsCurrentScoreUpToDate())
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
        _scoredHandVersion = _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
        _scoredFingeringVersion = _lastFingeringVersion = _engine.Snapshot.FingeringVersion;
        _scoredSong = ActiveLoadedSong;
        _scoredGrid = EffectiveQuantizationGrid;
        CurrentQuantizedScore = _scoredSong is null ? null : SheetMusicQuantizer.QuantizeFromSpan(_scoredSong, _engine.Snapshot.NoteHands, _scoredGrid, _engine.EffectiveNoteFingerings);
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
            SongModel? song = ActiveLoadedSong;
            QuantizationGrid grid = EffectiveQuantizationGrid;
            int handVersion = _lastHandAssignmentVersion = _engine.Snapshot.HandAssignmentVersion;
            int fingeringVersion = _lastFingeringVersion = _engine.Snapshot.FingeringVersion;
            if (song is null || !RequiresQuantizedScore)
            {
                ClearCurrentScore();
                return;
            }
            IsQuantizing = true;
            HandAssignment[] handsCopy = _engine.Snapshot.NoteHands.ToArray();
            IReadOnlyDictionary<int, byte>? fingeringsSnapshot = _engine.EffectiveNoteFingerings;
            QuantizedScore score = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                return SheetMusicQuantizer.QuantizeFromSpan(song, handsCopy, grid, fingeringsSnapshot);
            }, ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested || version != _quantizeVersion || !ReferenceEquals(ActiveLoadedSong, song)
                || EffectiveQuantizationGrid != grid || _engine.Snapshot.HandAssignmentVersion != handVersion
                || _engine.Snapshot.FingeringVersion != fingeringVersion || !RequiresQuantizedScore)
            {
                return;
            }
            _scoredSong = song;
            _scoredGrid = grid;
            _scoredHandVersion = handVersion;
            _scoredFingeringVersion = fingeringVersion;
            CurrentQuantizedScore = score;
            ScoreChanged?.Invoke(score);
            _requestWake();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("PracticeViewModel", "Asynchronous sheet-music quantization failed.", ex);
            if (!_disposed && version == _quantizeVersion)
            {
                _scoredSong = null;
                _scoredHandVersion = _scoredFingeringVersion = -1;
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
            // QA-12 / MS-08: never hide the busy ring when a newer quantization pass has superseded this canceled pass.
            if (version == _quantizeVersion || _disposed)
            {
                IsQuantizing = false;
            }
            _quantizeCts.Complete(cts);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _quantizeCts.Dispose();
            _fingeringCts.Dispose();
        }
    }

    private ViewModeOption FindViewModeOption(PracticeViewMode mode) => AvailableViewModes.FirstOrDefault(m => m.Mode == mode) ?? AvailableViewModes[0];
    private QuantizationOption FindQuantizationOption(QuantizationGrid grid) => AvailableQuantizations.FirstOrDefault(q => q.Grid == grid) ?? AvailableQuantizations[2];
    private static int SnapTempoTo5(int percent, int min, int max) => Math.Clamp((int)(Math.Round(Math.Clamp(percent, min, max) / 5.0, MidpointRounding.AwayFromZero) * 5), min, max);
}
