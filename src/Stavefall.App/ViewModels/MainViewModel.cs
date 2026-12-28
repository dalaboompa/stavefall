using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Audio;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi;
using Stavefall.Midi.Devices;

namespace Stavefall.App.ViewModels;

/// <summary>Display option representing a selectable MIDI input device or placeholder row.</summary>
public sealed record MidiDeviceOption(int DeviceIndex, string DisplayName, bool IsPlaceholder = false)
{
    /// <inheritdoc />
    public override string ToString() => DisplayName;
}

/// <summary>Root view model for <see cref="MainWindow"/>, coordinating navigation, theme, MIDI, and scheduling.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const string LogCategory = "MainViewModel";
    private enum WorkspaceTab
    {
        Library, Practice, Progress, Settings
    }

    private readonly IPracticeClock _clock;
    private readonly SettingsStore _settingsStore;
    private readonly LibraryService _libraryService;
    private readonly RunHistoryStore _runHistoryStore;
    private readonly MidiDeviceManager _deviceManager;
    private readonly PracticeEngine _engine;
    private readonly KeyboardMidiMapper _keyboardMapper;
    private readonly AudioMixer _audioMixer;
    private readonly WasapiAudioOutput _audioOutput;
    private readonly BuiltInPianoMidiOutput _builtInPianoOutput;
    private readonly IMetronomeClickPlayer _clickPlayer;
    private readonly StopwatchOutputScheduler? _outputScheduler;
    private readonly BatchObservableCollection<MidiDeviceOption> _inputDeviceOptions = [];
    private readonly Action _onDeviceManagerUpdatedUiAction;
    private readonly Action<PracticeRunResult> _onRunCompletedUiAction;
    private readonly bool _ownsDeviceManager, _ownsClickPlayer, _ownsEngine, _deferStartupWork;

    private AppSettings _settings;
    private Task? _initialDeviceRefreshTask;
    private bool _suppressDeviceSync, _suppressThemeSync, _userToggledKeyboardPiano, _hasPassiveKeyActivity;
    private volatile bool _initialAsyncDeviceSyncPending, _disposed, _midiThruEnabled = true;
    private int _wakePending;
    private ulong _lastPassiveInputLo, _lastPassiveInputHi, _lastPassivePlaybackLo, _lastPassivePlaybackHi;
    private long _lastPassiveKeyChangeTicks;

    /// <summary>Initializes a production <see cref="MainViewModel"/> using default local stores and WinMM devices.</summary>
    public MainViewModel() : this(null, null, null, null, null, null, null, null, false) { }

    /// <summary>Initializes a <see cref="MainViewModel"/> with optional injected dependencies for testing.</summary>
    public MainViewModel(
        LibraryService? libraryService, SettingsStore? settingsStore, RunHistoryStore? runHistoryStore,
        MidiDeviceManager? deviceManager, PracticeEngine? engine, IPracticeClock? clock,
        KeyboardMidiMapper? keyboardMapper, IMetronomeClickPlayer? clickPlayer)
        : this(libraryService, settingsStore, runHistoryStore, deviceManager, engine, clock, keyboardMapper, clickPlayer, false) { }

    internal MainViewModel(
        LibraryService? libraryService, SettingsStore? settingsStore, RunHistoryStore? runHistoryStore,
        MidiDeviceManager? deviceManager, PracticeEngine? engine, IPracticeClock? clock,
        KeyboardMidiMapper? keyboardMapper, IMetronomeClickPlayer? clickPlayer, bool deferStartupWork, bool addStarterSongs = false)
    {
        _clock = clock ?? StopwatchClock.Shared;
        _settingsStore = settingsStore ?? new SettingsStore();
        _settings = _settingsStore.Load();
        _midiThruEnabled = _settings.MidiThruEnabled;
        LocalizationService.Instance.ApplyLanguage(_settings.LanguageTag);
        _deferStartupWork = deferStartupWork;
        _initialAsyncDeviceSyncPending = deferStartupWork && deviceManager is null;
        UseAsyncBackgroundWork = _clock is StopwatchClock && UiPlatformServices.ThemeService.IsDesktopSessionActive;
        _onDeviceManagerUpdatedUiAction = OnDeviceManagerUpdatedOnUiThread;
        _onRunCompletedUiAction = HandleEngineRunCompletedOnUiThread;

        _libraryService = libraryService ?? new LibraryService();
        _runHistoryStore = runHistoryStore ?? new RunHistoryStore(libraryService: _libraryService);
        if (addStarterSongs)
        {
            try
            {
                _ = StarterSongs.AddOnFirstLaunch(_libraryService, _settingsStore);
            }
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, "Starter song import failed on launch and will retry next launch.", ex);
            }
        }
        _ownsDeviceManager = deviceManager is null;
        _deviceManager = deviceManager ?? CreateDefaultDeviceManager(_settingsStore, _clock, _settings, deferStartupWork);

        _audioMixer = new AudioMixer();
        bool useNullAudioSink = clickPlayer is NullMetronomeClickPlayer || _clock is not StopwatchClock;
        _audioOutput = new WasapiAudioOutput(_audioMixer, forceNullSink: useNullAudioSink);
        _builtInPianoOutput = new BuiltInPianoMidiOutput(_audioMixer, _audioOutput, ownsAudioOutput: false);
        _ownsClickPlayer = clickPlayer is null;
        _clickPlayer = clickPlayer ?? new MixerMetronomeClickPlayer(_audioMixer, _audioOutput);

        IMidiOutput? initialOutput = ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _);
        ITimerResolutionProvider timerProvider = OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance : NullTimerResolutionProvider.Instance;
        _ownsEngine = engine is null;
        _engine = engine ?? new PracticeEngine(_clock, _deviceManager.InputQueue, initialOutput, _settings, _runHistoryStore, _libraryService, timerResolutionProvider: timerProvider);
        if (engine is not null && engine.CurrentSong is null)
        {
            _engine.SetDefaultSplitPoint(_settings.SplitPoint);
        }
        if (_clock is StopwatchClock)
        {
            _outputScheduler = StopwatchOutputScheduler.CreateWithoutStartupTimerWarmup(_clock, initialOutput, OnScheduledMetronomeBeat, lookaheadMs: 80.0, timerResolutionProvider: timerProvider);
            _engine.SetOutputScheduler(_outputScheduler);
        }

        _keyboardMapper = keyboardMapper ?? new KeyboardMidiMapper(_clock);
        Library = new LibraryViewModel(
            _libraryService,
            null,
            deferStartupWork,
            _settings.LibrarySortOrder,
            order => ApplyAndPersistSettings(s => s with { LibrarySortOrder = order }))
        {
            UseAsyncBackgroundWork = UseAsyncBackgroundWork
        };
        Library.SetDefaultSplitPoint(_settings.SplitPoint);
        Library.SetAutoFingeringDefaults(_settings.DefaultHandSize, _settings.DefaultAutoFingeringDepth);
        Practice = new PracticeViewModel(_engine, _settingsStore, _settings, RequestWake, ApplyAndPersistSettings, _libraryService, OnPracticeSongFingeringsChanged) { UseAsyncBackgroundWork = UseAsyncBackgroundWork };
        Progress = new ProgressViewModel(_runHistoryStore, _libraryService) { UseAsyncBackgroundWork = UseAsyncBackgroundWork };
        Settings = new SettingsViewModel(_deviceManager, _settings, ApplyAndPersistSettings, ResetSettingsToDefaults, OpenCalibration);
        PostRunSummary = new PostRunSummaryViewModel(PracticeAgainFromSummary, ViewProgressFromSummary, BackToLibraryFromSummary, DismissPostRunSummary, LoopWorstBarFromSummary);
        Calibration = new CalibrationViewModel(_clock, _deviceManager, _clickPlayer, offsetMs => ApplyAndPersistSettings(s => s with { LatencyOffsetMs = offsetMs }), CloseCalibration, RequestWake);

        _suppressThemeSync = true;
        SelectedTheme = _settings.Theme;
        _suppressThemeSync = false;
        ApplyThemeVariant(_settings.Theme);
        UiScale = UiPlatformServices.ResolveUiScale(_settings.TextScalePercent);
        _isKeyboardPianoEnabled = _deviceManager.InputState != MidiConnectionState.Connected;
        UpdateKeyboardPianoLabels();
        Title = LocalizationService.GetString("AppTitle");

        LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
        _deviceManager.DevicesChanged += OnDeviceManagerUpdated;
        _deviceManager.StatusChanged += OnDeviceManagerUpdated;
        _deviceManager.Input.MessageReceived += OnHardwareMidiMessageReceived;
        _keyboardMapper.MessageGenerated += OnKeyboardMidiGenerated;
        _engine.MetronomeBeat += OnEngineMetronomeBeat;
        _engine.RunCompleted += OnEngineRunCompleted;
        Practice.VirtualPianoKeyTriggered += OnVirtualPianoKeyTriggered;
        Library.PracticeRequested += OnLibraryPracticeRequested;
        Library.PreferencesUpdated += OnLibraryPreferencesUpdated;
        Library.SongFingeringsChanged += OnLibrarySongFingeringsChanged;
        Library.PropertyChanged += OnLibraryPropertyChanged;

        _suppressDeviceSync = true;
        SelectedOutputMode = _deviceManager.OutputMode;
        _suppressDeviceSync = false;
        SyncDeviceState(reloadSettings: false, syncSettingsVm: false);
    }

    private static MidiDeviceManager CreateDefaultDeviceManager(
        SettingsStore settingsStore, IPracticeClock clock, AppSettings initialSettings, bool deferStartupWork)
    {
        if (OperatingSystem.IsWindows())
        {
            return new MidiDeviceManager(
                [new Stavefall.App.Midi.WinRtMidiBackend(enableWatchers: true), new WinMmMidiBackend()],
                settingsStore,
                clock,
                inputQueue: null,
                debounceDelay: null,
                enableBackgroundPolling: false,
                ownsBackends: true,
                initialSettings: initialSettings,
                deferInitialRefresh: deferStartupWork);
        }
        return new MidiDeviceManager(settingsStore, clock, null, false, initialSettings, deferStartupWork);
    }

    internal static MainViewModel CreateForDesktopStartup() => new(null, null, null, null, null, null, null, null, deferStartupWork: true, addStarterSongs: true);

    internal void CompleteDeferredStartupOnUiThread()
    {
        if (_disposed || !_deferStartupWork)
        {
            return;
        }
        if (UseAsyncBackgroundWork)
        {
            if (Library.SelectedSong is not null && !Library.IsSelectedSongHydrated)
            {
                _ = Library.HydrateSelectedSongAsync();
            }
        }
        else
        {
            Library.EnsureSelectedSongHydrated();
        }

        if (_initialAsyncDeviceSyncPending)
        {
            _initialDeviceRefreshTask = RunInitialDeviceRefreshAsync();
        }
        ShowCrashNoticeIfNeeded(AppDiagnostics.Sink?.LogDirectory);
    }

    /// <summary>Shows a one-time Library notice when a crash report was written since the last launch.</summary>
    internal void ShowCrashNoticeIfNeeded(string? logDirectory)
    {
        if (CrashReporter.TakeNewestUnseenCrash(logDirectory) is not DateTime crashedUtc)
        {
            return;
        }
        Library.ShowWarningBanner(
            $"Stavefall closed unexpectedly on {crashedUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)}. Your library, settings and practice history are saved. " +
            "If it happens again, please report it and attach the newest crash file from Settings > About > Open log folder.");
    }

    /// <summary>Saves pending changes, then writes a zip backup of the library, practice history and settings. Returns the number of files.</summary>
    public int WriteDataBackup(Stream destination)
    {
        FlushPersistence();
        return DataExport.WriteBackup(destination, _settingsStore.SettingsFilePath, _libraryService.LibraryDirectory, _runHistoryStore.HistoryDirectory);
    }

    /// <summary>Saves pending changes, then writes all practice runs as CSV. Returns the number of runs.</summary>
    public int WriteHistoryCsv(TextWriter writer)
    {
        FlushPersistence();
        IReadOnlyList<PracticeRunResult> runs = _runHistoryStore.GetAll();
        DataExport.WriteHistoryCsv(writer, runs);
        return runs.Count;
    }

    /// <summary>Flushes pending writes and restores a Stavefall backup zip archive into the local data root.</summary>
    public RestoreResult RestoreDataBackupFromZip(string zipPath)
    {
        FlushPersistence();
        RestoreResult result = DataExport.RestoreDataBackup(zipPath, _settingsStore.SettingsDirectory, overwriteExisting: true);
        _libraryService.InvalidateCache();
        return result;
    }

    /// <summary>Reloads settings, device mode, library, and progress history after a backup restore.</summary>
    public async Task ReloadFromRestoredStorageAsync()
    {
        if (_disposed)
        {
            return;
        }
        AppSettings restored = await _settingsStore.LoadAsync().ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }
        PropagateSavedSettings(restored);
        _deviceManager.SetOutputMode(restored.OutputMode);
        _deviceManager.RefreshDevices();
        SyncDeviceState(reloadSettings: false, syncSettingsVm: true);
        await Library.RefreshSongsAsync().ConfigureAwait(true);
        await Progress.RefreshAsync().ConfigureAwait(true);
        RequestWake();
    }

    /// <summary>Imports and opens an external MIDI or MusicXML song file passed via CLI or OS file activation.</summary>
    public async Task OpenExternalSongFileAsync(string filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }
        NavigateToLibrary();
        if (!File.Exists(filePath))
        {
            Library.ReportImportError($"Could not open file '{Path.GetFileName(filePath)}': file not found.");
            return;
        }
        Library.SearchQuery = string.Empty;
        int imported = await Library.ImportFilesAsync([filePath]).ConfigureAwait(true);
        if (!_disposed && imported > 0 && Library.SelectedSong is { } songItem)
        {
            await Library.PracticeSongAsync(songItem).ConfigureAwait(true);
        }
    }

    private async Task RunInitialDeviceRefreshAsync()
    {
        try
        {
            await Task.Run(() => { if (!_disposed) { _deviceManager.EnsureInitialDevicesRefreshed(); } }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _initialAsyncDeviceSyncPending = false;
            if (_disposed)
            {
                return;
            }
            AppLog.Warn(LogCategory, "Initial background MIDI device refresh failed; devices can be rescanned via Retry.", ex);
            PostStatusNotice($"MIDI device scan failed ({ex.Message}). Use Retry to scan again.");
        }
    }

    private void PostStatusNotice(string notice)
    {
        if (_disposed)
        {
            return;
        }
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            dispatcher.Post(() => ApplyStatusNotice(notice));
            return;
        }
        ApplyStatusNotice(notice);
    }

    private void ApplyStatusNotice(string notice)
    {
        if (!_disposed)
        {
            StatusText = $"MIDI Backend: {MidiBackendInfo.BackendName} | {notice}";
            StatusNoticeMessage = notice;
            HasStatusNotice = !string.IsNullOrWhiteSpace(notice);
        }
    }

    internal bool UseAsyncBackgroundWork
    {
        get;
    }

    /// <summary>Computes the earliest upcoming clock timestamp requiring a frame wake or lookahead feed.</summary>
    public bool TryGetNextWakeTicks(long nowTicks, out long nextWakeTicks)
    {
        if (_disposed)
        {
            nextWakeTicks = 0L;
            return false;
        }
        return _engine.TryGetNextWakeTicks(nowTicks, out nextWakeTicks);
    }

    /// <summary>Raised when a background input or UI action requires the render loop to wake up.</summary>
    public event Action? WakeRequested;
    /// <summary>Raised when the active theme or dark-mode state changes.</summary>
    public event Action? ThemeChanged;
    /// <summary>Raised once after the active workspace tab changes cleanly.</summary>
    internal event Action? ActiveTabChanged;
    /// <summary>Raised when the user chooses a song from the Library to practice.</summary>
    internal event Action? LibrarySongPracticeStarted;
    /// <summary>Raised when the <c>Ctrl+Shift+F</c> keyboard shortcut requests opening Auto Fingering options.</summary>
    internal event Action? AutoFingeringDialogRequested;

    /// <summary>Gets the Library workspace view model.</summary>
    public LibraryViewModel Library
    {
        get;
    }
    /// <summary>Gets the Practice workspace view model.</summary>
    public PracticeViewModel Practice
    {
        get;
    }
    /// <summary>Gets the Progress workspace view model.</summary>
    public ProgressViewModel Progress
    {
        get;
    }
    /// <summary>Gets the Settings workspace view model.</summary>
    public SettingsViewModel Settings
    {
        get;
    }
    /// <summary>Gets the Post-Run Summary modal view model.</summary>
    public PostRunSummaryViewModel PostRunSummary
    {
        get;
    }
    /// <summary>Gets the Latency Calibration modal view model.</summary>
    public CalibrationViewModel Calibration
    {
        get;
    }
    /// <summary>Gets the underlying <see cref="PracticeEngine"/> instance.</summary>
    public PracticeEngine Engine => _engine;
    /// <summary>Gets the underlying <see cref="MidiDeviceManager"/> instance.</summary>
    public MidiDeviceManager DeviceManager => _deviceManager;
    /// <summary>Gets the high-resolution clock used to drive frame updates.</summary>
    public IPracticeClock Clock => _clock;
    /// <summary>Gets the available Fluent theme choices.</summary>
    public IReadOnlyList<string> ThemeOptions { get; } = ["System", "Light", "Dark"];
    /// <summary>Gets the available MIDI playback output modes.</summary>
    public IReadOnlyList<MidiOutputMode> OutputModes { get; private set; } = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
    /// <summary>Gets the built-in piano synthesizer instance backing <see cref="MidiOutputMode.BuiltInPiano"/> and auto-fallback.</summary>
    public BuiltInPianoSynth BuiltInSynth => _audioMixer.Synth;
    /// <summary>Gets the built-in piano <see cref="IMidiOutput"/> adapter.</summary>
    public BuiltInPianoMidiOutput BuiltInPianoOutput => _builtInPianoOutput;
    /// <summary>Gets the shared audio output backend.</summary>
    public WasapiAudioOutput AudioOutput => _audioOutput;
    /// <summary>Gets a value indicating whether physical Piano MIDI Out is currently falling back to <see cref="BuiltInPianoOutput"/>.</summary>
    public bool IsOutputAutoFallbackActive
    {
        get; private set;
    }
    /// <summary>Gets the observable list of selectable MIDI input devices.</summary>
    public ObservableCollection<MidiDeviceOption> InputDeviceOptions => _inputDeviceOptions;
    /// <summary>Gets a value indicating whether any modal overlay is currently open.</summary>
    public bool IsAnyModalOpen => IsPostRunSummaryOpen || IsCalibrationOpen || IsHelpOverlayOpen;

    /// <summary>Gets or sets the primary window title.</summary>
    [ObservableProperty] private string _title = "Stavefall — Piano Practice";
    /// <summary>Gets the requested interface scale from the text size setting (1.0 = 100 %); the window may lower it to fit.</summary>
    [ObservableProperty] private double _uiScale = 1.0;
    /// <summary>Gets or sets the bottom status bar text.</summary>
    [ObservableProperty] private string _statusText = $"MIDI Backend: {MidiBackendInfo.BackendName}";
    /// <summary>Gets a value indicating whether an actionable runtime notice should be displayed in an InfoBar.</summary>
    [ObservableProperty] private bool _hasStatusNotice;
    /// <summary>Gets the actionable runtime notice message displayed in the shell InfoBar.</summary>
    [ObservableProperty] private string _statusNoticeMessage = string.Empty;

    /// <summary>Dismisses the active runtime notice InfoBar.</summary>
    [RelayCommand]
    private void DismissStatusNotice()
    {
        HasStatusNotice = false;
        StatusNoticeMessage = string.Empty;
    }
    private WorkspaceTab _activeTab = WorkspaceTab.Library;
    /// <summary>Gets a value indicating whether the Library workspace is active.</summary>
    public bool IsLibraryActive => _activeTab == WorkspaceTab.Library;
    /// <summary>Gets a value indicating whether the Practice workspace is active.</summary>
    public bool IsPracticeActive => _activeTab == WorkspaceTab.Practice;
    /// <summary>Gets a value indicating whether the Progress workspace is active.</summary>
    public bool IsProgressActive => _activeTab == WorkspaceTab.Progress;
    /// <summary>Gets a value indicating whether the Settings workspace is active.</summary>
    public bool IsSettingsActive => _activeTab == WorkspaceTab.Settings;
    /// <summary>Gets or sets whether the post-run summary overlay is open.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAnyModalOpen))] private bool _isPostRunSummaryOpen;
    /// <summary>Gets or sets whether the latency calibration modal is open.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAnyModalOpen))] private bool _isCalibrationOpen;
    /// <summary>Gets or sets the selected MIDI input device option.</summary>
    [ObservableProperty] private MidiDeviceOption? _selectedInputDevice;
    /// <summary>Gets or sets the selected MIDI playback output mode.</summary>
    [ObservableProperty] private MidiOutputMode _selectedOutputMode = MidiOutputMode.BuiltInPiano;
    /// <summary>Gets the current MIDI input connection status badge text.</summary>
    [ObservableProperty] private string _inputBadgeText = "No MIDI Input";
    /// <summary>Gets the tooltip shown for the MIDI input status badge.</summary>
    [ObservableProperty] private string _inputBadgeToolTip = "No MIDI Input";
    /// <summary>Gets a value indicating whether the MIDI input device is connected.</summary>
    [ObservableProperty] private bool _isMidiInputConnected;
    /// <summary>Gets a value indicating whether the MIDI input port is busy.</summary>
    [ObservableProperty] private bool _isPortBusy;
    /// <summary>Gets a friendly port-busy or connection error message.</summary>
    [ObservableProperty] private string _portBusyMessage = string.Empty;
    /// <summary>Gets a value indicating whether an output warning is active.</summary>
    [ObservableProperty] private bool _hasOutputWarning;
    /// <summary>Gets the output warning text displayed in the header.</summary>
    [ObservableProperty] private string _outputWarningText = string.Empty;
    /// <summary>Gets or sets whether computer-keyboard piano input is enabled.</summary>
    [ObservableProperty] private bool _isKeyboardPianoEnabled = true;
    /// <summary>Gets the toggle button label for PC Piano mode.</summary>
    [ObservableProperty] private string _keyboardPianoButtonText = "PC Piano: ON";
    /// <summary>Gets the formatted PC keyboard octave range indicator.</summary>
    [ObservableProperty] private string _octaveStatusText = "PC Piano Octave: C3–E5";
    /// <summary>Gets or sets the active theme name.</summary>
    [ObservableProperty] private string _selectedTheme = AppSettings.DefaultTheme;
    /// <summary>Gets a value indicating whether the effective theme is dark.</summary>
    [ObservableProperty] private bool _isDarkTheme;
    /// <summary>Gets or sets whether the keyboard shortcuts help overlay is visible.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAnyModalOpen))] private bool _isHelpOverlayOpen;

    /// <summary>Advances <see cref="PracticeEngine"/> to <paramref name="nowTicks"/> and syncs HUD observables.</summary>
    public void StepFrame(long nowTicks)
    {
        if (_disposed)
        {
            return;
        }
        Interlocked.Exchange(ref _wakePending, 0);
        if (IsCalibrationOpen)
        {
            Calibration.StepCalibration();
            return;
        }
        _engine.Update(nowTicks);
        UpdatePassiveKeyActivity(nowTicks);
        Practice.SyncFromSnapshot();
    }

    private void UpdatePassiveKeyActivity(long nowTicks)
    {
        PracticeRenderSnapshot snap = _engine.Snapshot;
        PackHalf(snap.ActiveInputKeys, snap.ActivePlaybackKeys, 0, 64, out ulong inLo, out ulong pbLo);
        PackHalf(snap.ActiveInputKeys, snap.ActivePlaybackKeys, 64, PracticeRenderSnapshot.MidiKeyCount, out ulong inHi, out ulong pbHi);
        if (inLo != _lastPassiveInputLo || inHi != _lastPassiveInputHi || pbLo != _lastPassivePlaybackLo || pbHi != _lastPassivePlaybackHi)
        {
            _lastPassiveInputLo = inLo;
            _lastPassiveInputHi = inHi;
            _lastPassivePlaybackLo = pbLo;
            _lastPassivePlaybackHi = pbHi;
            _hasPassiveKeyActivity = (inLo | inHi | pbLo | pbHi) != 0;
            if (_hasPassiveKeyActivity)
            {
                _lastPassiveKeyChangeTicks = nowTicks;
            }
        }
    }

    private static void PackHalf(ReadOnlySpan<bool> input, ReadOnlySpan<bool> playback, int start, int end, out ulong inMask, out ulong pbMask)
    {
        inMask = 0;
        pbMask = 0;
        for (int i = start; i < end; i++)
        {
            ulong bit = 1UL << (i - start);
            if (input[i])
            {
                inMask |= bit;
            }
            if (playback[i])
            {
                pbMask |= bit;
            }
        }
    }

    /// <summary>Returns <see langword="true"/> only while active work or flashes require animation frames.</summary>
    public bool ShouldContinueRendering()
    {
        if (_disposed)
        {
            return false;
        }
        if (IsCalibrationOpen && Calibration.IsActive)
        {
            return true;
        }
        PracticeRenderSnapshot snap = _engine.Snapshot;
        if (snap.State is PracticeState.Playing or PracticeState.CountingIn or PracticeState.ReadyCountdown || !_deviceManager.InputQueue.IsEmpty)
        {
            return true;
        }
        if (!IsPracticeActive)
        {
            return false;
        }
        if (_engine.TryGetNextWakeTicks(_clock.NowTicks, out _))
        {
            return true;
        }
        return _hasPassiveKeyActivity && _clock.TicksToMilliseconds(Math.Max(0L, _clock.NowTicks - _lastPassiveKeyChangeTicks)) < 250.0;
    }

    /// <summary>Notifies <see cref="MidiDeviceManager"/> that a Windows device change occurred.</summary>
    public void NotifyMidiDeviceChanged()
    {
        if (!_disposed)
        {
            _deviceManager.NotifyDeviceChanged();
        }
    }
    /// <summary>Releases any currently held computer-keyboard piano notes and virtual sustain.</summary>
    public void ReleaseKeyboardNotes()
    {
        _keyboardMapper.ReleaseAll();
        RequestWake();
    }

    /// <summary>Handles a logical key-down event via <see cref="KeyboardInputRouter"/>.</summary>
    public bool HandleKeyDown(
        AppKey key, AppKeyModifiers modifiers, bool isTextInputFocused,
        AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false,
        bool isCalibrationCancelOrSaveFocused = false)
    {
        KeyboardRouteResult route = KeyboardInputRouter.RouteKeyDown(
            key, modifiers, IsHelpOverlayOpen, isTextInputFocused, IsKeyboardPianoEnabled, IsPracticeActive, IsCalibrationOpen, IsPostRunSummaryOpen,
            physicalKey, isInteractiveControlFocused, isCalibrationActive: IsCalibrationOpen && Calibration.IsActive, isCalibrationCancelOrSaveFocused: isCalibrationCancelOrSaveFocused);
        if (isTextInputFocused && route.Action == KeyboardShortcutAction.None)
        {
            _keyboardMapper.ReleaseAll();
            return false;
        }
        if (!route.Handled)
        {
            return false;
        }
        switch (route.Action)
        {
            case KeyboardShortcutAction.ToggleHelpOverlay:
                IsHelpOverlayOpen = !IsHelpOverlayOpen;
                break;
            case KeyboardShortcutAction.DismissModal:
                if (IsCalibrationOpen)
                {
                    Calibration.Cancel();
                }
                else if (IsPostRunSummaryOpen)
                {
                    DismissPostRunSummary();
                }
                break;
            case KeyboardShortcutAction.CalibrationTap:
                if (IsCalibrationOpen && Calibration.IsActive)
                {
                    Calibration.HandleTapKeyDown(key);
                    break;
                }
                return false;
            case KeyboardShortcutAction.PlayPause:
                Practice.TogglePlayPause();
                break;
            case KeyboardShortcutAction.Restart:
                Practice.Restart();
                break;
            case KeyboardShortcutAction.SetLoopStart:
                Practice.SetLoopStartToCurrentBar();
                break;
            case KeyboardShortcutAction.SetLoopEnd:
                Practice.SetLoopEndToCurrentBar();
                break;
            case KeyboardShortcutAction.TempoUp:
                Practice.TempoUp();
                break;
            case KeyboardShortcutAction.TempoDown:
                Practice.TempoDown();
                break;
            case KeyboardShortcutAction.ToggleWaitMode:
                Practice.ToggleWaitMode();
                break;
            case KeyboardShortcutAction.CycleHand:
                Practice.CycleHand();
                break;
            case KeyboardShortcutAction.AutoFingering:
                if ((IsPracticeActive && Practice.HasLoadedSong) || (IsLibraryActive && Library.HasSelectedSong))
                {
                    AutoFingeringDialogRequested?.Invoke();
                    break;
                }
                return false;
            case KeyboardShortcutAction.SustainHold:
                _keyboardMapper.SetSustainHold(true);
                RequestWake();
                break;
            case KeyboardShortcutAction.OctaveUp:
                _keyboardMapper.ShiftOctave(1);
                UpdateKeyboardPianoLabels();
                break;
            case KeyboardShortcutAction.OctaveDown:
                _keyboardMapper.ShiftOctave(-1);
                UpdateKeyboardPianoLabels();
                break;
            case KeyboardShortcutAction.PianoKey when route.PianoKey.HasValue:
                _keyboardMapper.HandleKeyDown(route.PianoKey.Value);
                RequestWake();
                break;
        }
        return true;
    }

    /// <summary>Handles a logical key-up event via <see cref="KeyboardInputRouter"/>.</summary>
    public bool HandleKeyUp(AppKey key, bool isTextInputFocused, AppPhysicalKey physicalKey = AppPhysicalKey.None)
    {
        if (IsCalibrationOpen)
        {
            ReleaseHeldMapperKey(key, physicalKey);
            Calibration.HandleTapKeyUp(key);
            return false;
        }
        if (!IsPracticeActive || IsHelpOverlayOpen || IsPostRunSummaryOpen)
        {
            ReleaseHeldMapperKey(key, physicalKey);
            return false;
        }
        KeyboardRouteResult route = KeyboardInputRouter.RouteKeyUp(key, isTextInputFocused, IsKeyboardPianoEnabled, physicalKey);
        if (ApplyMapperKeyUp(route))
        {
            return route.Handled;
        }
        if (!IsKeyboardPianoEnabled)
        {
            ReleaseHeldMapperKey(key, physicalKey);
        }
        return false;
    }

    private void ReleaseHeldMapperKey(AppKey key, AppPhysicalKey physicalKey)
    {
        if (_keyboardMapper.HeldNoteCount > 0 || _keyboardMapper.IsSustainPressed)
        {
            ApplyMapperKeyUp(KeyboardInputRouter.RouteKeyUp(key, false, true, physicalKey));
        }
    }

    private bool ApplyMapperKeyUp(KeyboardRouteResult route)
    {
        if (route.Action == KeyboardShortcutAction.SustainHold)
        {
            if (_keyboardMapper.SetSustainHold(false).HasValue)
            {
                RequestWake();
            }
            return true;
        }
        if (route.Action == KeyboardShortcutAction.PianoKey && route.PianoKey.HasValue)
        {
            if (_keyboardMapper.HandleKeyUp(route.PianoKey.Value).HasValue)
            {
                RequestWake();
            }
            return true;
        }
        return false;
    }

    /// <summary>Updates <see cref="IsDarkTheme"/> from the host window's resolved theme polarity.</summary>
    public void SyncEffectiveDarkTheme(bool isDark)
    {
        if (IsDarkTheme != isDark)
        {
            IsDarkTheme = isDark;
            ThemeChanged?.Invoke();
        }
    }

    /// <summary>Refreshes <see cref="UiScale"/> and Settings labels after a live Windows <c>TextScaleFactorChanged</c> notification.</summary>
    public void OnSystemTextScaleChanged(double systemScaleFactor)
    {
        Settings.RefreshSystemTextScaleLabel(systemScaleFactor);
        UiScale = UiPlatformServices.ResolveUiScale(_settings.TextScalePercent);
    }

    private void SetActiveTab(WorkspaceTab tab)
    {
        if (tab == WorkspaceTab.Practice)
        {
            _keyboardMapper.ReleaseAll();
        }
        else
        {
            PauseActivePracticeWhenLeaving();
        }
        WorkspaceTab previous = _activeTab;
        if (previous != tab)
        {
            // Commit the single active tab before raising notifications so listeners never observe a
            // transient all-false tab state that would bounce NavigationView.SelectedItem mid-animation.
            _activeTab = tab;
            OnPropertyChanged(GetTabPropertyName(previous));
            OnPropertyChanged(GetTabPropertyName(tab));
            ActiveTabChanged?.Invoke();
        }
        if (tab == WorkspaceTab.Practice)
        {
            RequestWake();
        }
    }

    private static string GetTabPropertyName(WorkspaceTab tab) => tab switch
    {
        WorkspaceTab.Practice => nameof(IsPracticeActive),
        WorkspaceTab.Progress => nameof(IsProgressActive),
        WorkspaceTab.Settings => nameof(IsSettingsActive),
        _ => nameof(IsLibraryActive)
    };

    /// <summary>Switches to the Library view.</summary>
    [RelayCommand] public void NavigateToLibrary() => SetActiveTab(WorkspaceTab.Library);
    /// <summary>Switches to the Practice view.</summary>
    [RelayCommand] public void NavigateToPractice() => SetActiveTab(WorkspaceTab.Practice);
    /// <summary>Switches to the Progress view and refreshes run history.</summary>
    [RelayCommand] public void NavigateToProgress() => NavigateToProgressForSong(null);
    /// <summary>Switches to the Progress view optionally filtered to <paramref name="songId"/>.</summary>
    public void NavigateToProgressForSong(string? songId)
    {
        SetActiveTab(WorkspaceTab.Progress);
        Progress.SelectSong(songId);
    }

    /// <summary>Switches to the Settings view and syncs current settings and devices.</summary>
    [RelayCommand]
    public void NavigateToSettings()
    {
        SetActiveTab(WorkspaceTab.Settings);
        _settings = _settingsStore.Load();
        Settings.SyncFromSettings(_settings);
        Settings.SyncFromDevices();
    }

    /// <summary>Opens the guided tap-along latency calibration modal.</summary>
    [RelayCommand]
    public void OpenCalibration()
    {
        _engine.Stop();
        _keyboardMapper.ReleaseAll();
        _deviceManager.InputQueue.Clear(resetSustainState: false);
        IsPostRunSummaryOpen = false;
        Calibration.OpenSession();
        IsCalibrationOpen = true;
        RequestWake();
    }

    /// <summary>Closes the latency calibration modal and clears buffered calibration taps.</summary>
    public void CloseCalibration()
    {
        IsCalibrationOpen = false;
        _deviceManager.InputQueue.Clear(resetSustainState: false);
        RequestWake();
    }
    /// <summary>Dismisses the post-run summary overlay.</summary>
    public void DismissPostRunSummary()
    {
        IsPostRunSummaryOpen = false;
        RequestWake();
    }

    /// <summary>Atomically reloads, applies <paramref name="mutator"/>, persists, and propagates settings.</summary>
    public AppSettings ApplyAndPersistSettings(Func<AppSettings, AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        AppSettings updated = _settingsStore.Update(mutator);
        PropagateSavedSettings(updated);
        return updated;
    }

    /// <summary>Resets all persisted settings to factory defaults and updates MIDI output mode.</summary>
    public void ResetSettingsToDefaults()
    {
        AppSettings defaults = _settingsStore.Reset();
        _deviceManager.SetOutputMode(defaults.OutputMode);
        PropagateSavedSettings(_settingsStore.Load());
        SyncDeviceState();
    }

    [RelayCommand]
    private void ToggleKeyboardPiano()
    {
        _userToggledKeyboardPiano = true;
        IsKeyboardPianoEnabled = !IsKeyboardPianoEnabled;
    }
    [RelayCommand] private void RetryMidiConnection() => _deviceManager.RetryConnection();
    [RelayCommand] private void ToggleHelpOverlay() => IsHelpOverlayOpen = !IsHelpOverlayOpen;
    [RelayCommand] private void CloseHelpOverlay() => IsHelpOverlayOpen = false;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_initialDeviceRefreshTask is { IsCompleted: false } initRefresh)
        {
            try
            {
                initRefresh.Wait(TimeSpan.FromSeconds(2));
            }
            catch { }
        }

        LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
        _deviceManager.DevicesChanged -= OnDeviceManagerUpdated;
        _deviceManager.StatusChanged -= OnDeviceManagerUpdated;
        _deviceManager.Input.MessageReceived -= OnHardwareMidiMessageReceived;
        _keyboardMapper.MessageGenerated -= OnKeyboardMidiGenerated;
        _engine.MetronomeBeat -= OnEngineMetronomeBeat;
        _engine.RunCompleted -= OnEngineRunCompleted;
        Practice.VirtualPianoKeyTriggered -= OnVirtualPianoKeyTriggered;
        Library.PracticeRequested -= OnLibraryPracticeRequested;
        Library.PreferencesUpdated -= OnLibraryPreferencesUpdated;
        Library.SongFingeringsChanged -= OnLibrarySongFingeringsChanged;
        Library.PropertyChanged -= OnLibraryPropertyChanged;

        _keyboardMapper.ReleaseAll();
        _engine.Stop();
        _engine.SetOutputScheduler(null);
        _outputScheduler?.Dispose();
        Calibration.Dispose();
        Practice.Dispose();
        Library.Dispose();
        Progress.Dispose();
        FlushPersistence();

        if (_ownsEngine)
        {
            DisposeSafely("practice engine", _engine);
        }
        DisposeSafely("built-in piano output", _builtInPianoOutput);
        if (_ownsClickPlayer)
        {
            DisposeSafely("metronome click player", _clickPlayer);
        }
        DisposeSafely("WASAPI audio output", _audioOutput);
        if (_ownsDeviceManager)
        {
            DisposeSafely("MIDI device manager", _deviceManager);
        }
        AppDiagnostics.Flush();
    }

    /// <summary>Synchronously flushes queued practice-run history, library statistics and settings writes to disk.</summary>
    public void FlushPersistence()
    {
        FlushSafely("practice engine persistence", _engine.FlushPersistence);
        FlushSafely("run history", _runHistoryStore.Flush);
        FlushSafely("library", _libraryService.Flush);
        FlushSafely("settings", _settingsStore.Flush);
    }

    private static void FlushSafely(string name, Action flush)
    {
        try
        {
            flush();
        }
        catch (Exception ex) { AppLog.Error(LogCategory, $"Flushing {name} failed; pending changes may be lost.", ex); }
    }

    private static void DisposeSafely(string name, IDisposable resource)
    {
        try
        {
            resource.Dispose();
        }
        catch (Exception ex) { AppLog.Error(LogCategory, $"Disposing {name} failed during shutdown.", ex); }
    }

    partial void OnSelectedInputDeviceChanged(MidiDeviceOption? value)
    {
        if (!_suppressDeviceSync && value is { IsPlaceholder: false })
        {
            _deviceManager.SelectInputDevice(value.DeviceIndex, out _);
        }
    }

    partial void OnSelectedOutputModeChanged(MidiOutputMode value)
    {
        if (_suppressDeviceSync)
        {
            return;
        }
        _settings = _settings with
        {
            OutputMode = value
        };
        _deviceManager.SetOutputMode(value);
        IMidiOutput? effective = ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _);
        _engine.SetMidiOutput(effective);
        _outputScheduler?.SetMidiOutput(effective);
    }

    partial void OnIsKeyboardPianoEnabledChanged(bool value)
    {
        if (!value)
        {
            _keyboardMapper.ReleaseAll();
            RequestWake();
        }
        UpdateKeyboardPianoLabels();
        UpdateStatusText(_deviceManager.CurrentSnapshot);
    }

    partial void OnIsHelpOverlayOpenChanged(bool value)
    {
        if (value && _keyboardMapper.ReleaseAll().Count > 0)
        {
            RequestWake();
        }
    }
    partial void OnSelectedThemeChanged(string value)
    {
        if (!_suppressThemeSync)
        {
            ApplyAndPersistSettings(s => s with { Theme = value });
        }
    }

    /// <summary>Gets the active Windows contrast theme colours, or <see langword="null"/> when no contrast theme is on.</summary>
    public ContrastColors? ActiveContrast
    {
        get; private set;
    }

    /// <summary>Gets a value indicating whether a Windows contrast theme is overriding the Theme and hand colour settings.</summary>
    public bool IsContrastThemeActive => ActiveContrast is not null;

    /// <summary>
    /// Follows a Windows contrast theme: while <paramref name="colors"/> is set, the chrome and the canvases use its system
    /// colours instead of the Theme setting; <see langword="null"/> returns to the Theme setting.
    /// </summary>
    public void ApplyContrastColors(ContrastColors? colors)
    {
        if (Equals(ActiveContrast, colors))
        {
            return;
        }
        ActiveContrast = colors;
        OnPropertyChanged(nameof(ActiveContrast));
        OnPropertyChanged(nameof(IsContrastThemeActive));
        ApplyThemeVariant(_settings.Theme);
        ThemeChanged?.Invoke();
        RequestWake();
    }

    private void ApplyThemeVariant(string themeSetting)
    {
        bool dark = UiPlatformServices.ThemeService.ApplyTheme(themeSetting, ActiveContrast);
        SyncEffectiveDarkTheme(dark);
    }

    private void UpdateKeyboardPianoLabels()
    {
        KeyboardPianoButtonText = IsKeyboardPianoEnabled
            ? LocalizationService.GetString("PcPianoOn")
            : LocalizationService.GetString("PcPianoOff");
        int low = _keyboardMapper.BaseOctave + _keyboardMapper.OctaveShift;
        OctaveStatusText = LocalizationService.Format("PcPianoOctaveFormat", low, low + 2);
    }

    private void SyncDeviceState(bool reloadSettings = true, bool syncSettingsVm = true)
    {
        MidiDeviceStateSnapshot snapshot = _deviceManager.CurrentSnapshot;
        if (_initialAsyncDeviceSyncPending && snapshot.HasPerformedInitialRefresh)
        {
            _initialAsyncDeviceSyncPending = false;
            if (!_userToggledKeyboardPiano)
            {
                IsKeyboardPianoEnabled = snapshot.InputState != MidiConnectionState.Connected;
            }
        }

        _suppressDeviceSync = true;
        try
        {
            SettingsViewModel.ReconcileDeviceOptions(_inputDeviceOptions, snapshot.InputDevices, snapshot.CurrentInputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiInputDetected"), out MidiDeviceOption? selIn);
            if (!Equals(SelectedInputDevice, selIn))
            {
                SelectedInputDevice = selIn;
            }
            SelectedOutputMode = snapshot.OutputMode;
        }
        finally { _suppressDeviceSync = false; }

        IMidiOutput? effectiveOutput = ResolveEffectiveOutput(snapshot, out bool isAutoFallback);
        IsOutputAutoFallbackActive = isAutoFallback;
        _engine.SetMidiOutput(effectiveOutput);
        _outputScheduler?.SetMidiOutput(effectiveOutput);

        MidiConnectionState state = snapshot.InputState;
        IsMidiInputConnected = state == MidiConnectionState.Connected;
        IsPortBusy = state == MidiConnectionState.PortBusy;
        PortBusyMessage = IsPortBusy ? snapshot.StatusMessage : string.Empty;
        InputBadgeText = state switch
        {
            MidiConnectionState.Connected => LocalizationService.Format("ConnectedFormat", snapshot.CurrentInputDevice?.DisambiguatedName ?? "MIDI IN"),
            MidiConnectionState.PortBusy => LocalizationService.GetString("PortBusyRetry"),
            MidiConnectionState.Connecting => LocalizationService.GetString("Connecting"),
            MidiConnectionState.Error => LocalizationService.GetString("MidiError"),
            _ => snapshot.InputDevices.Count > 0 ? LocalizationService.GetString("ChooseYourPiano") : LocalizationService.GetString("NoPianoConnected")
        };
        InputBadgeToolTip = IsPortBusy && !string.IsNullOrWhiteSpace(PortBusyMessage) ? PortBusyMessage : InputBadgeText;
        if (isAutoFallback)
        {
            string fallbackNotice = LocalizationService.GetString("AutoFallbackBuiltInPianoBanner");
            HasOutputWarning = true;
            OutputWarningText = !string.IsNullOrWhiteSpace(snapshot.WarningMessage)
                ? $"{snapshot.WarningMessage} {fallbackNotice}"
                : fallbackNotice;
        }
        else
        {
            HasOutputWarning = !string.IsNullOrWhiteSpace(snapshot.WarningMessage);
            OutputWarningText = snapshot.WarningMessage ?? string.Empty;
        }

        _settings = reloadSettings ? _settingsStore.Load() : _settings with
        {
            OutputMode = snapshot.OutputMode
        };
        _midiThruEnabled = _settings.MidiThruEnabled;
        if (syncSettingsVm)
        {
            Settings.SyncFromSettings(_settings);
            Settings.SyncFromDevices();
        }
        UpdateStatusText(snapshot);
    }

    private IMidiOutput? ResolveEffectiveOutput(MidiDeviceStateSnapshot snapshot, out bool isAutoFallback)
    {
        switch (snapshot.OutputMode)
        {
            case MidiOutputMode.None:
                isAutoFallback = false;
                return null;

            case MidiOutputMode.BuiltInPiano:
                isAutoFallback = false;
                EnsureBuiltInPianoOpened();
                return _builtInPianoOutput;

            case MidiOutputMode.PianoMidiOut:
                if (snapshot.OutputState == MidiConnectionState.Connected)
                {
                    isAutoFallback = false;
                    return _deviceManager.Output;
                }
                isAutoFallback = true;
                EnsureBuiltInPianoOpened();
                return _builtInPianoOutput;

            case MidiOutputMode.GsWavetableSynth:
                isAutoFallback = false;
                return _deviceManager.Output;

            default:
                isAutoFallback = false;
                EnsureBuiltInPianoOpened();
                return _builtInPianoOutput;
        }
    }

    private void EnsureBuiltInPianoOpened()
    {
        if (!_disposed && _builtInPianoOutput.State != MidiConnectionState.Connected)
        {
            _ = _builtInPianoOutput.Open(0, out _);
        }
    }

    internal static bool IsSameHardwareEndpoint(MidiDeviceInfo? input, MidiDeviceInfo? output)
    {
        if (input is null || output is null)
        {
            return false;
        }
        if (input.MatchesIdentity(output))
        {
            return true;
        }
        if (input.HasHardwareIds && output.HasHardwareIds
            && input.ManufacturerId == output.ManufacturerId
            && input.ProductId == output.ProductId
            && input.ManufacturerId != 0)
        {
            return true;
        }
        return string.Equals(input.Name.Trim(), output.Name.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void SendMidiEventToOutput(IMidiOutput? target, MidiInputEvent evt)
    {
        if (target is null)
        {
            return;
        }
        int channel = evt.Channel;
        if (evt.IsNoteOn)
        {
            target.SendNoteOn(channel, evt.NoteNumber, evt.Velocity);
        }
        else if (evt.IsNoteOff)
        {
            target.SendNoteOff(channel, evt.NoteNumber);
        }
        else if (evt.IsSustain)
        {
            target.SendControlChange(channel, MidiInputEvent.SustainControllerNumber, evt.Velocity);
        }
        else if (evt.Kind == MidiEventKind.ControlChange && evt.Controller == MidiInputEvent.AllSoundOffControllerNumber)
        {
            target.SendControlChange(channel, MidiInputEvent.AllSoundOffControllerNumber, evt.Velocity);
        }
        else if (evt.Kind == MidiEventKind.ControlChange && evt.Controller == MidiInputEvent.AllNotesOffControllerNumber)
        {
            target.SendAllNotesOff();
        }
    }

    private void UpdateStatusText(MidiDeviceStateSnapshot snapshot)
    {
        string suffix = snapshot.InputState != MidiConnectionState.Connected && IsKeyboardPianoEnabled ? " (computer keyboard fallback active)" : string.Empty;
        string next = $"MIDI Backend: {MidiBackendInfo.BackendName} | {snapshot.StatusMessage}{suffix} | Library songs: {Library.TotalSongCount}";
        if (!string.Equals(StatusText, next, StringComparison.Ordinal))
        {
            StatusText = next;
        }
    }

    private void OnLibraryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed && string.Equals(e.PropertyName, nameof(LibraryViewModel.TotalSongCount), StringComparison.Ordinal))
        {
            UpdateStatusText(_deviceManager.CurrentSnapshot);
        }
    }

    private void OnDeviceManagerUpdated()
    {
        if (_disposed)
        {
            return;
        }
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            dispatcher.Post(_onDeviceManagerUpdatedUiAction);
            return;
        }
        OnDeviceManagerUpdatedOnUiThread();
    }

    private void OnDeviceManagerUpdatedOnUiThread()
    {
        if (!_disposed)
        {
            SyncDeviceState(reloadSettings: false);
            RequestWake();
        }
    }
    private void OnHardwareMidiMessageReceived(MidiInputEvent evt)
    {
        if (!_disposed && _midiThruEnabled)
        {
            MidiDeviceStateSnapshot snapshot = _deviceManager.CurrentSnapshot;
            IMidiOutput? effective = ResolveEffectiveOutput(snapshot, out _);
            bool suppressFeedback = effective is not null
                && ReferenceEquals(effective, _deviceManager.Output)
                && snapshot.OutputMode == MidiOutputMode.PianoMidiOut
                && IsSameHardwareEndpoint(snapshot.CurrentInputDevice, snapshot.CurrentOutputDevice);
            if (!suppressFeedback)
            {
                SendMidiEventToOutput(effective, evt);
            }
        }
        if (evt.Kind != MidiEventKind.ControlChange || evt.IsSustain || evt.IsAllNotesOrSoundOff)
        {
            RequestWake();
        }
    }
    private void OnKeyboardMidiGenerated(MidiInputEvent evt)
    {
        _deviceManager.InputQueue.Enqueue(evt);
        if (!_disposed)
        {
            IMidiOutput? effective = ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _);
            SendMidiEventToOutput(effective, evt);
        }
        RequestWake();
    }

    private void OnVirtualPianoKeyTriggered(int pitch, bool isPressed)
    {
        if (_disposed || pitch is < 0 or > 127)
        {
            return;
        }
        var evt = new MidiInputEvent(_clock.NowTicks, isPressed ? (byte)0x90 : (byte)0x80, (byte)pitch, isPressed ? (byte)96 : (byte)0, isPressed ? MidiEventKind.NoteOn : MidiEventKind.NoteOff);
        _deviceManager.InputQueue.Enqueue(evt);
        IMidiOutput? effective = ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _);
        SendMidiEventToOutput(effective, evt);
        RequestWake();
    }

    private void OnScheduledMetronomeBeat(MetronomeBeatEvent beat)
    {
        if (_disposed)
        {
            return;
        }
        IMidiOutput? effective = ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _);
        if (effective is null || effective.State != MidiConnectionState.Connected)
        {
            _clickPlayer.PlayClick(beat.IsDownbeat);
        }
        RequestWake();
    }

    private void OnEngineMetronomeBeat(MetronomeBeatEvent beat)
    {
        if (_outputScheduler is null)
        {
            OnScheduledMetronomeBeat(beat);
        }
        else
        {
            RequestWake();
        }
    }

    private void OnEngineRunCompleted(PracticeRunResult result)
    {
        if (_disposed)
        {
            return;
        }
        IUiDispatcher dispatcher = UiPlatformServices.Dispatcher;
        if (dispatcher.IsActive && !dispatcher.HasThreadAccess)
        {
            dispatcher.Post(_onRunCompletedUiAction, result);
            return;
        }
        HandleEngineRunCompletedOnUiThread(result);
    }

    private void HandleEngineRunCompletedOnUiThread(PracticeRunResult result)
    {
        if (_disposed)
        {
            return;
        }
        if (UseAsyncBackgroundWork)
        {
            _ = RefreshRunCompletionAsync(result);
        }
        else
        {
            Library.RefreshSongEntry(result.SongId);
            if (IsProgressActive)
            {
                Progress.Refresh();
            }
        }

        if (_engine.Snapshot.State == PracticeState.Completed && result.Mode != PracticeMode.Listen)
        {
            _keyboardMapper.ReleaseAll();
            PostRunSummary.LoadResult(result, _engine.CurrentSong, _engine.Snapshot.NoteGrades);
            IsPostRunSummaryOpen = true;
            RequestWake();
        }
    }

    private async Task RefreshRunCompletionAsync(PracticeRunResult result)
    {
        try
        {
            await _runHistoryStore.FlushAsync().ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(result.SongId) && await _libraryService.GetByIdAsync(result.SongId).ConfigureAwait(true) is { } updated && !_disposed)
            {
                Library.ApplyUpdatedEntry(updated);
            }
            if (!_disposed && IsProgressActive)
            {
                await Progress.RefreshAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Persisting/refreshing practice history after run completion failed (song '{result.SongId}').", ex);
            ApplyStatusNotice($"Practice history could not be updated after the run ({ex.Message}).");
        }
    }

    private void PauseActivePracticeWhenLeaving()
    {
        _keyboardMapper.ReleaseAll();
        if (IsPracticeActive && _engine.Snapshot.State is PracticeState.Playing or PracticeState.CountingIn or PracticeState.WaitingForChord or PracticeState.ReadyCountdown or PracticeState.WaitingForStartKey)
        {
            _engine.Pause();
            Practice.SyncFromSnapshot(force: true);
        }
    }

    private void PropagateSavedSettings(AppSettings updated)
    {
        _settings = updated.Normalize();
        _midiThruEnabled = _settings.MidiThruEnabled;
        LocalizationService.Instance.ApplyLanguage(_settings.LanguageTag);
        Practice.ApplyExternalSettings(_settings);
        Library.SetDefaultSplitPoint(_settings.SplitPoint);
        Library.SetAutoFingeringDefaults(_settings.DefaultHandSize, _settings.DefaultAutoFingeringDepth);
        Library.ApplyExternalSortOrder(_settings.LibrarySortOrder);
        _suppressThemeSync = true;
        try
        {
            SelectedTheme = _settings.Theme;
        }
        finally { _suppressThemeSync = false; }
        ApplyThemeVariant(_settings.Theme);
        UiScale = UiPlatformServices.ResolveUiScale(_settings.TextScalePercent);
        Settings.SyncFromSettings(_settings);
        RequestWake();
    }

    private void OnLocalizationLanguageChanged()
    {
        if (_disposed)
        {
            return;
        }
        MidiOutputMode currentOutputMode = SelectedOutputMode;
        _suppressDeviceSync = true;
        try
        {
            OutputModes = [MidiOutputMode.BuiltInPiano, MidiOutputMode.PianoMidiOut, MidiOutputMode.GsWavetableSynth, MidiOutputMode.None];
            OnPropertyChanged(nameof(OutputModes));
            SelectedOutputMode = currentOutputMode;
            OnPropertyChanged(nameof(SelectedOutputMode));
        }
        finally { _suppressDeviceSync = false; }

        Title = LocalizationService.GetString("AppTitle");
        UpdateKeyboardPianoLabels();
        Library.RefreshLocalizedStrings();
        Practice.RefreshLocalizedStrings();
        Progress.RefreshLocalizedStrings();
        Settings.RefreshLocalizedStrings();
        SyncDeviceState(reloadSettings: false, syncSettingsVm: false);
    }

    private void LoopWorstBarFromSummary(int barNumber, long startTick)
    {
        IsPostRunSummaryOpen = false;
        NavigateToPractice();
        _engine.SetLoopBars(barNumber, barNumber);
        double startMs = _engine.CurrentSong?.TickToTimeMs(startTick) ?? _engine.Loop.StartTimeMs;
        _engine.SeekToMs(startMs);
        Practice.SyncFromSnapshot(force: true);
        RequestWake();
    }

    private void PracticeAgainFromSummary()
    {
        IsPostRunSummaryOpen = false;
        NavigateToPractice();
        Practice.Restart();
    }
    private void ViewProgressFromSummary(string songId)
    {
        IsPostRunSummaryOpen = false;
        NavigateToProgressForSong(string.IsNullOrWhiteSpace(songId) ? null : songId);
    }
    private void BackToLibraryFromSummary()
    {
        IsPostRunSummaryOpen = false;
        NavigateToLibrary();
    }
    private void OnLibraryPracticeRequested(SongModel song, LibraryEntry entry)
    {
        Practice.LoadSong(song, entry.TrackHandOverrides, entry.SplitPoint);
        LibrarySongPracticeStarted?.Invoke();
        NavigateToPractice();
    }

    private void OnLibraryPreferencesUpdated(string entryId, IReadOnlyDictionary<int, HandAssignment>? overrides, int? splitPoint)
    {
        if (_engine.CurrentSong is not { } active || !string.Equals(active.Id, entryId, StringComparison.Ordinal))
        {
            return;
        }
        _engine.SetTrackAssignments(overrides);
        if (splitPoint.HasValue)
        {
            _engine.SetSplitPoint(splitPoint.Value);
        }
        Practice.RefreshNotation();
        RequestWake();
    }

    private void OnLibrarySongFingeringsChanged(string entryId)
        => Practice.RefreshFingeringsFromLibrary(entryId);

    private void OnPracticeSongFingeringsChanged(string entryId)
        => Library.RefreshSongEntry(entryId);

    private void RequestWake()
    {
        if (!_disposed && Interlocked.CompareExchange(ref _wakePending, 1, 0) == 0)
        {
            WakeRequested?.Invoke();
        }
    }
}
