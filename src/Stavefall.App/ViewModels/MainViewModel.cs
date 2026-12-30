using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Stavefall.App.Audio;
using Stavefall.App.Diagnostics;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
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
    private const float DefaultPianoMasterVolume = 0.85f;
    private const float DefaultMetronomeVolume = 0.75f;

    private enum WorkspaceTab
    {
        Library,
        Practice,
        Progress,
        Settings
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
    private readonly ConcurrentQueue<(IMidiOutput Target, MidiInputEvent Event)> _externalMidiThruQueue = new();
    private readonly Action _onDeviceManagerUpdatedUiAction;
    private readonly Action<PracticeRunResult> _onRunCompletedUiAction;
    private readonly Action<AudioOutputBackendKind> _onAudioBackendChangedUiAction;
    private readonly CancellationTokenSource _startupCts = new();
    private readonly bool _ownsDeviceManager;
    private readonly bool _ownsClickPlayer;
    private readonly bool _ownsEngine;
    private readonly bool _deferStartupWork;
    private readonly bool _isForcedNullAudioSink;

    private AppSettings _settings;
    private bool _addStarterSongsPending;
    private bool _suppressDeviceSync;
    private bool _suppressThemeSync;
    private bool _suppressInitCallbacks;
    private bool _suppressAutoKeyboardToggle;
    private bool _userToggledKeyboardPiano;
    private bool _hasPassiveKeyActivity;
    private bool _isSteppingFrame;
    private AudioOutputBackendKind _lastReportedAudioNoticeKind = AudioOutputBackendKind.None;
    private volatile bool _initialAsyncDeviceSyncPending;
    private volatile bool _disposed;
    private volatile bool _midiThruEnabled = true;
    private volatile IMidiOutput? _activeMidiThruOutput;
    private int _wakePending;
    private int _deferredWakeRequested;
    private int _externalMidiThruDrainScheduled;
    private ulong _lastPassiveInputLo;
    private ulong _lastPassiveInputHi;
    private ulong _lastPassivePlaybackLo;
    private ulong _lastPassivePlaybackHi;
    private long _lastPassiveKeyChangeTicks;
    private WorkspaceTab _activeTab = WorkspaceTab.Library;

    /// <summary>Initializes a production <see cref="MainViewModel"/> using default local stores and WinMM devices.</summary>
    public MainViewModel() : this(null, null, null, null, null, null, null, null, false)
    {
    }

    /// <summary>Initializes a <see cref="MainViewModel"/> with optional injected dependencies for testing.</summary>
    public MainViewModel(LibraryService? libraryService, SettingsStore? settingsStore, RunHistoryStore? runHistoryStore, MidiDeviceManager? deviceManager, PracticeEngine? engine, IPracticeClock? clock, KeyboardMidiMapper? keyboardMapper, IMetronomeClickPlayer? clickPlayer)
        : this(libraryService, settingsStore, runHistoryStore, deviceManager, engine, clock, keyboardMapper, clickPlayer, false)
    {
    }

    internal MainViewModel(LibraryService? libraryService, SettingsStore? settingsStore, RunHistoryStore? runHistoryStore, MidiDeviceManager? deviceManager, PracticeEngine? engine, IPracticeClock? clock, KeyboardMidiMapper? keyboardMapper, IMetronomeClickPlayer? clickPlayer, bool deferStartupWork, bool addStarterSongs = false)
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
        _onAudioBackendChangedUiAction = HandleAudioBackendChangedOnUiThread;

        _libraryService = libraryService ?? new LibraryService();
        _runHistoryStore = runHistoryStore ?? new RunHistoryStore(libraryService: _libraryService);
        _addStarterSongsPending = addStarterSongs && !_settings.StarterSongsOffered;
        if (_addStarterSongsPending && !deferStartupWork)
        {
            _addStarterSongsPending = false;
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
        _isForcedNullAudioSink = clickPlayer is NullMetronomeClickPlayer || _clock is not StopwatchClock;
        _audioOutput = new WasapiAudioOutput(_audioMixer, forceNullSink: _isForcedNullAudioSink);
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
        Library = new LibraryViewModel(_libraryService, null, deferStartupWork, _settings.LibrarySortOrder, order => ApplyAndPersistSettings(s => s with { LibrarySortOrder = order }))
        {
            UseAsyncBackgroundWork = UseAsyncBackgroundWork
        };
        Library.SetDefaultSplitPoint(_settings.SplitPoint);
        Library.SetAutoFingeringDefaults(_settings.DefaultHandSize, _settings.DefaultAutoFingeringDepth, _settings.DefaultAutoFingeringHandScope);
        Practice = new PracticeViewModel(_engine, _settingsStore, _settings, RequestWake, ApplyAndPersistSettings, _libraryService, OnPracticeSongFingeringsChanged, NavigateToLibrary)
        {
            UseAsyncBackgroundWork = UseAsyncBackgroundWork
        };
        Progress = new ProgressViewModel(_runHistoryStore, _libraryService, OnPracticeHotspotBarRequested, NavigateToLibrary)
        {
            UseAsyncBackgroundWork = UseAsyncBackgroundWork
        };
        Settings = new SettingsViewModel(
            _deviceManager,
            _settings,
            ApplyAndPersistSettings,
            ResetSettingsToDefaults,
            OpenCalibration,
            getPianoVolumePercent: () => _audioMixer.Synth.MasterVolume * 100.0,
            setPianoVolumePercent: pct => _audioMixer.Synth.MasterVolume = (float)(pct / 100.0),
            getMetronomeVolumePercent: () => _audioMixer.MetronomeVolume * 100.0,
            setMetronomeVolumePercent: pct => _audioMixer.MetronomeVolume = (float)(pct / 100.0))
        {
            UseAsyncBackgroundWork = UseAsyncBackgroundWork
        };
        PostRunSummary = new PostRunSummaryViewModel(PracticeAgainFromSummary, ViewProgressFromSummary, BackToLibraryFromSummary, DismissPostRunSummary, LoopWorstBarFromSummary);
        Calibration = new CalibrationViewModel(_clock, _deviceManager, _clickPlayer, offsetMs => ApplyAndPersistSettings(s => s with { LatencyOffsetMs = offsetMs }), CloseCalibration, RequestWake);

        _suppressInitCallbacks = true;
        _suppressThemeSync = true;
        try
        {
            SelectedTheme = _settings.Theme;
            IsKeyboardPianoEnabled = _deviceManager.InputState != MidiConnectionState.Connected;
        }
        finally
        {
            _suppressThemeSync = false;
            _suppressInitCallbacks = false;
        }
        ApplyThemeVariant(_settings.Theme);
        UiScale = UiPlatformServices.ResolveUiScale(_settings.TextScalePercent);
        UpdateKeyboardPianoLabels();
        Title = LocalizationService.GetString("AppTitle");

        WireEvents(subscribe: true);
        _suppressDeviceSync = true;
        SelectedOutputMode = _deviceManager.OutputMode;
        _suppressDeviceSync = false;
        SyncDeviceState(reloadSettings: false, syncSettingsVm: false);
        CheckStorageRecoveryNotices();
    }

    private void WireEvents(bool subscribe)
    {
        if (subscribe)
        {
            LocalizationService.Instance.LanguageChanged += OnLocalizationLanguageChanged;
            _deviceManager.DevicesChanged += OnDeviceManagerUpdated;
            _deviceManager.StatusChanged += OnDeviceManagerUpdated;
            _deviceManager.OutputSilenceRequested += OnOutputSilenceRequested;
            _deviceManager.Input.MessageReceived += OnHardwareMidiMessageReceived;
            _audioOutput.BackendChanged += OnAudioOutputBackendChanged;
            _settingsStore.PersistenceFailed += OnSettingsPersistenceFailed;
            _keyboardMapper.MessageGenerated += OnKeyboardMidiGenerated;
            _engine.MetronomeBeat += OnEngineMetronomeBeat;
            _engine.RunCompleted += OnEngineRunCompleted;
            Practice.VirtualPianoKeyTriggered += OnVirtualPianoKeyTriggered;
            Library.PracticeRequested += OnLibraryPracticeRequested;
            Library.PreferencesUpdated += OnLibraryPreferencesUpdated;
            Library.SongFingeringsChanged += OnLibrarySongFingeringsChanged;
            Library.SongRemoved += OnLibrarySongRemoved;
            Library.AutoFingeringSettingsApplied += OnLibraryAutoFingeringSettingsApplied;
            Library.PropertyChanged += OnLibraryPropertyChanged;
        }
        else
        {
            LocalizationService.Instance.LanguageChanged -= OnLocalizationLanguageChanged;
            _deviceManager.DevicesChanged -= OnDeviceManagerUpdated;
            _deviceManager.StatusChanged -= OnDeviceManagerUpdated;
            _deviceManager.OutputSilenceRequested -= OnOutputSilenceRequested;
            _deviceManager.Input.MessageReceived -= OnHardwareMidiMessageReceived;
            _audioOutput.BackendChanged -= OnAudioOutputBackendChanged;
            _settingsStore.PersistenceFailed -= OnSettingsPersistenceFailed;
            _keyboardMapper.MessageGenerated -= OnKeyboardMidiGenerated;
            _engine.MetronomeBeat -= OnEngineMetronomeBeat;
            _engine.RunCompleted -= OnEngineRunCompleted;
            Practice.VirtualPianoKeyTriggered -= OnVirtualPianoKeyTriggered;
            Library.PracticeRequested -= OnLibraryPracticeRequested;
            Library.PreferencesUpdated -= OnLibraryPreferencesUpdated;
            Library.SongFingeringsChanged -= OnLibrarySongFingeringsChanged;
            Library.SongRemoved -= OnLibrarySongRemoved;
            Library.AutoFingeringSettingsApplied -= OnLibraryAutoFingeringSettingsApplied;
            Library.PropertyChanged -= OnLibraryPropertyChanged;
        }
    }

    private static MidiDeviceManager CreateDefaultDeviceManager(SettingsStore settingsStore, IPracticeClock clock, AppSettings initialSettings, bool deferStartupWork) =>
        OperatingSystem.IsWindows()
            ? new MidiDeviceManager([new Stavefall.App.Midi.WinRtMidiBackend(enableWatchers: true), new WinMmMidiBackend()], settingsStore, clock, null, null, false, true, initialSettings, deferStartupWork)
            : new MidiDeviceManager(settingsStore, clock, null, false, initialSettings, deferStartupWork);

    internal static MainViewModel CreateForDesktopStartup() => new(null, null, null, null, null, null, null, null, deferStartupWork: true, addStarterSongs: true);

    internal void CompleteDeferredStartupOnUiThread()
    {
        if (_disposed || !_deferStartupWork)
        {
            return;
        }
        if (_addStarterSongsPending)
        {
            _addStarterSongsPending = false;
            if (UseAsyncBackgroundWork)
            {
                _ = SeedStarterSongsAsync(_startupCts.Token);
            }
            else
            {
                try
                {
                    if (StarterSongs.AddOnFirstLaunch(_libraryService, _settingsStore) > 0)
                    {
                        _settings = _settings with
                        {
                            StarterSongsOffered = true
                        };
                        Library.RefreshSongs();
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn(LogCategory, "Starter song import failed on launch and will retry next launch.", ex);
                }
            }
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
            _ = RunInitialDeviceRefreshAsync(_startupCts.Token);
        }
        ShowCrashNoticeIfNeeded(AppDiagnostics.Sink?.LogDirectory);
        CheckStorageRecoveryNotices();
    }

    private async Task SeedStarterSongsAsync(CancellationToken ct)
    {
        try
        {
            int added = await StarterSongs.AddOnFirstLaunchAsync(_libraryService, _settingsStore, starterSongsAlreadyOffered: _settings.StarterSongsOffered, cancellationToken: ct).ConfigureAwait(true);
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }
            _settings = _settings with
            {
                StarterSongsOffered = true
            };
            if (added > 0)
            {
                await Library.RefreshSongsAsync(cancellationToken: ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Async starter song seeding failed on launch and will retry next launch.", ex);
        }
    }

    internal void ShowCrashNoticeIfNeeded(string? logDirectory)
    {
        if (CrashReporter.TakeNewestUnseenCrash(logDirectory) is DateTime crashedUtc)
        {
            Library.ShowWarningBanner(
                LocalizationService.Format("Crash_UnexpectedNotice", crashedUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)));
        }
    }

    /// <summary>Inspects storage stores for any corrupt-file recovery notice and displays an actionable shell banner.</summary>
    public void CheckStorageRecoveryNotices()
    {
        if (_disposed)
        {
            return;
        }
        if (_settingsStore.LastRecoveryNotice is not null
            || _libraryService.LastRecoveryNotice is not null
            || _runHistoryStore.LastRecoveryNotice is not null)
        {
            StorageRecoveryNotice = LocalizationService.GetString("Storage_RecoveryNotice");
            IsStorageRecoveryNoticeOpen = true;
            _settingsStore.ClearRecoveryNotice();
            _libraryService.ClearRecoveryNotice();
            _runHistoryStore.ClearRecoveryNotice();
        }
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

    /// <summary>Reloads settings, device mode, library, active practice song, and progress history after a backup restore.</summary>
    public async Task ReloadFromRestoredStorageAsync()
    {
        if (_disposed)
        {
            return;
        }
        string? activeSongId = Practice.HasLoadedSong ? _engine.CurrentSong?.Id : null;
        if (Practice.HasLoadedSong)
        {
            _engine.Stop();
        }

        AppSettings restored = await _settingsStore.LoadAsync().ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }
        PropagateSavedSettings(restored);
        if (UseAsyncBackgroundWork)
        {
            await _deviceManager.SetOutputModeAsync(restored.OutputMode).ConfigureAwait(true);
            await _deviceManager.RefreshDevicesAsync().ConfigureAwait(true);
        }
        else
        {
            _deviceManager.SetOutputMode(restored.OutputMode);
            _deviceManager.RefreshDevices();
        }
        if (_disposed)
        {
            return;
        }
        SyncDeviceState(reloadSettings: false, syncSettingsVm: true);
        await Library.RefreshSongsAsync().ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }

        // MS-11: keep Practice synchronized with restored storage by reloading or unloading any previously active song.
        if (!string.IsNullOrWhiteSpace(activeSongId))
        {
            LibraryEntry? restoredEntry = await _libraryService.GetByIdAsync(activeSongId).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }
            if (restoredEntry is null)
            {
                Practice.UnloadSong();
            }
            else
            {
                string songPath = _libraryService.GetSongFilePath(restoredEntry);
                SongImportResult parsed = await Task.Run(() => _libraryService.ParseSongFile(songPath)).ConfigureAwait(true);
                if (!_disposed)
                {
                    if (parsed.IsSuccess && parsed.Song is not null)
                    {
                        Practice.LoadSong(parsed.Song with
                        {
                            Id = restoredEntry.Id,
                            FilePath = songPath
                        }, restoredEntry.TrackHandOverrides, restoredEntry.SplitPoint);
                    }
                    else
                    {
                        Practice.UnloadSong();
                    }
                }
            }
        }

        await Progress.RefreshAsync().ConfigureAwait(true);
        CheckStorageRecoveryNotices();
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
            Library.ReportImportError(LocalizationService.Format("Library_ImportErrorFileNotFoundFormat", Path.GetFileName(filePath)));
            return;
        }
        Library.SearchQuery = string.Empty;
        int imported = await Library.ImportFilesAsync([filePath]).ConfigureAwait(true);
        if (!_disposed && imported > 0 && Library.SelectedSong is { } songItem)
        {
            await Library.PracticeSongAsync(songItem).ConfigureAwait(true);
        }
    }

    private async Task RunInitialDeviceRefreshAsync(CancellationToken ct)
    {
        try
        {
            await Task.Run(() =>
            {
                if (!_disposed && !ct.IsCancellationRequested)
                {
                    _deviceManager.EnsureInitialDevicesRefreshed();
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _initialAsyncDeviceSyncPending = false;
            if (!_disposed)
            {
                AppLog.Warn(LogCategory, "Initial background MIDI device refresh failed; devices can be rescanned via Retry.", ex);
                ViewModelHelpers.DispatchToUi(ApplyStatusNotice, LocalizationService.Format("Midi_ScanFailedFormat", ex.Message));
            }
        }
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

    internal bool HasPassiveKeyActivity => _hasPassiveKeyActivity;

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
    internal event Action? ActiveTabChanged;
    internal event Action? LibrarySongPracticeStarted;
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
        get;
        private set;
    }
    /// <summary>Gets the observable list of selectable MIDI input devices.</summary>
    public ObservableCollection<MidiDeviceOption> InputDeviceOptions => _inputDeviceOptions;
    /// <summary>Gets a value indicating whether any modal overlay is currently open.</summary>
    public bool IsAnyModalOpen => IsPostRunSummaryOpen || IsCalibrationOpen || IsHelpOverlayOpen;
    /// <summary>Gets a value indicating whether the MIDI input is in a retryable <see cref="MidiConnectionState.PortBusy"/> or <see cref="MidiConnectionState.Error"/> state.</summary>
    public bool IsMidiErrorOrBusy => IsPortBusy || IsMidiError;
    /// <summary>Gets a value indicating whether the Library workspace is active.</summary>
    public bool IsLibraryActive => _activeTab == WorkspaceTab.Library;
    /// <summary>Gets a value indicating whether the Practice workspace is active.</summary>
    public bool IsPracticeActive => _activeTab == WorkspaceTab.Practice;
    /// <summary>Gets a value indicating whether the Progress workspace is active.</summary>
    public bool IsProgressActive => _activeTab == WorkspaceTab.Progress;
    /// <summary>Gets a value indicating whether the Settings workspace is active.</summary>
    public bool IsSettingsActive => _activeTab == WorkspaceTab.Settings;
    /// <summary>Gets the active Windows contrast theme colours, or <see langword="null"/> when no contrast theme is on.</summary>
    public ContrastColors? ActiveContrast
    {
        get;
        private set;
    }
    /// <summary>Gets a value indicating whether a Windows contrast theme is overriding the Theme and hand colour settings.</summary>
    public bool IsContrastThemeActive => ActiveContrast is not null;

    /// <summary>Gets or sets the primary window title.</summary>
    [ObservableProperty]
    public partial string Title { get; set; } = "Stavefall — Piano Practice";
    /// <summary>Gets the requested interface scale from the text size setting (1.0 = 100 %).</summary>
    [ObservableProperty]
    public partial double UiScale { get; set; } = 1.0;
    /// <summary>Gets or sets the bottom status bar text.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = $"MIDI Backend: {MidiBackendInfo.BackendName}";
    /// <summary>Gets a value indicating whether an actionable runtime notice should be displayed in an InfoBar.</summary>
    [ObservableProperty]
    public partial bool HasStatusNotice
    {
        get; set;
    }
    /// <summary>Gets the actionable runtime notice message displayed in the shell InfoBar.</summary>
    [ObservableProperty]
    public partial string StatusNoticeMessage { get; set; } = string.Empty;
    /// <summary>Gets or sets whether an audio fallback or standby notice InfoBar is open.</summary>
    [ObservableProperty]
    public partial bool IsAudioFallbackNoticeOpen
    {
        get; set;
    }
    /// <summary>Gets the localized audio fallback or standby notice message.</summary>
    [ObservableProperty]
    public partial string AudioFallbackNotice { get; set; } = string.Empty;
    /// <summary>Gets or sets whether a corrupt-storage recovery notice InfoBar is open.</summary>
    [ObservableProperty]
    public partial bool IsStorageRecoveryNoticeOpen
    {
        get; set;
    }
    /// <summary>Gets the localized corrupt-storage recovery notice message.</summary>
    [ObservableProperty]
    public partial string StorageRecoveryNotice { get; set; } = string.Empty;
    /// <summary>Gets or sets whether the post-run summary overlay is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    public partial bool IsPostRunSummaryOpen
    {
        get; set;
    }
    /// <summary>Gets or sets whether the latency calibration modal is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    public partial bool IsCalibrationOpen
    {
        get; set;
    }
    /// <summary>Gets or sets the selected MIDI input device option.</summary>
    [ObservableProperty]
    public partial MidiDeviceOption? SelectedInputDevice
    {
        get; set;
    }
    /// <summary>Gets or sets the selected MIDI playback output mode.</summary>
    [ObservableProperty]
    public partial MidiOutputMode SelectedOutputMode { get; set; } = MidiOutputMode.BuiltInPiano;
    /// <summary>Gets the current MIDI input connection status badge text.</summary>
    [ObservableProperty]
    public partial string InputBadgeText { get; set; } = "No MIDI Input";
    /// <summary>Gets the tooltip shown for the MIDI input status badge.</summary>
    [ObservableProperty]
    public partial string InputBadgeToolTip { get; set; } = "No MIDI Input";
    /// <summary>Gets a value indicating whether the MIDI input device is connected.</summary>
    [ObservableProperty]
    public partial bool IsMidiInputConnected
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the MIDI input port is busy.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMidiErrorOrBusy))]
    public partial bool IsPortBusy
    {
        get; set;
    }
    /// <summary>Gets a value indicating whether the MIDI input port encountered an error.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMidiErrorOrBusy))]
    public partial bool IsMidiError
    {
        get; set;
    }
    /// <summary>Gets a friendly port-busy or connection error message.</summary>
    [ObservableProperty]
    public partial string PortBusyMessage { get; set; } = string.Empty;
    private readonly record struct OutputWarningKey(MidiOutputMode Mode, bool IsAutoFallback, string RawWarning);
    private OutputWarningKey? _activeOutputWarningKey;
    private OutputWarningKey? _dismissedOutputWarningKey;

    /// <summary>Gets a value indicating whether an output warning is active.</summary>
    [ObservableProperty]
    public partial bool HasOutputWarning
    {
        get; set;
    }
    /// <summary>Gets the output warning text displayed in the header.</summary>
    [ObservableProperty]
    public partial string OutputWarningText { get; set; } = string.Empty;
    /// <summary>Gets or sets whether computer-keyboard piano input is enabled.</summary>
    [ObservableProperty]
    public partial bool IsKeyboardPianoEnabled { get; set; } = true;
    /// <summary>Gets the toggle button label for PC Piano mode.</summary>
    [ObservableProperty]
    public partial string KeyboardPianoButtonText { get; set; } = "PC Piano: ON";
    /// <summary>Gets the formatted PC keyboard octave range indicator.</summary>
    [ObservableProperty]
    public partial string OctaveStatusText { get; set; } = "PC Piano Octave: C3–E5";
    /// <summary>Gets or sets the active theme name.</summary>
    [ObservableProperty]
    public partial string SelectedTheme { get; set; } = AppSettings.DefaultTheme;
    /// <summary>Gets a value indicating whether the effective theme is dark.</summary>
    [ObservableProperty]
    public partial bool IsDarkTheme
    {
        get; set;
    }
    /// <summary>Gets or sets whether the keyboard shortcuts help overlay is visible.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyModalOpen))]
    public partial bool IsHelpOverlayOpen
    {
        get; set;
    }

    [RelayCommand]
    private void DismissStatusNotice()
    {
        HasStatusNotice = false;
        StatusNoticeMessage = string.Empty;
    }

    [RelayCommand]
    private void DismissOutputWarning()
    {
        _dismissedOutputWarningKey = _activeOutputWarningKey;
        HasOutputWarning = false;
    }

    partial void OnHasOutputWarningChanged(bool value)
    {
        if (!value && _activeOutputWarningKey is { } activeKey)
        {
            _dismissedOutputWarningKey = activeKey;
        }
    }

    [RelayCommand]
    private void DismissAudioFallbackNotice()
    {
        IsAudioFallbackNoticeOpen = false;
        AudioFallbackNotice = string.Empty;
    }

    [RelayCommand]
    private void DismissStorageRecoveryNotice()
    {
        IsStorageRecoveryNoticeOpen = false;
        StorageRecoveryNotice = string.Empty;
    }

    partial void OnHasStatusNoticeChanged(bool value)
    {
        if (!value)
        {
            StatusNoticeMessage = string.Empty;
        }
    }

    partial void OnIsAudioFallbackNoticeOpenChanged(bool value)
    {
        if (!value)
        {
            AudioFallbackNotice = string.Empty;
        }
    }

    partial void OnIsStorageRecoveryNoticeOpenChanged(bool value)
    {
        if (!value)
        {
            StorageRecoveryNotice = string.Empty;
        }
    }

    /// <summary>Advances <see cref="PracticeEngine"/> to <paramref name="nowTicks"/> and syncs HUD observables without permitting synchronous re-entrancy.</summary>
    public void StepFrame(long nowTicks)
    {
        // AUD-P0-01: prevent synchronous re-entry into PracticeEngine.Update() when MetronomeBeat or RunCompleted triggers RequestWake().
        if (_disposed || _isSteppingFrame)
        {
            return;
        }
        _isSteppingFrame = true;
        try
        {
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
        finally
        {
            _isSteppingFrame = false;
            if (Interlocked.Exchange(ref _deferredWakeRequested, 0) != 0)
            {
                RequestWake();
            }
        }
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
        inMask = pbMask = 0;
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
        if ((IsCalibrationOpen && Calibration.IsActive)
            || _engine.Snapshot.State is PracticeState.Playing or PracticeState.CountingIn or PracticeState.ReadyCountdown
            || !_deviceManager.InputQueue.IsEmpty)
        {
            return true;
        }
        return IsPracticeActive
            && (_engine.TryGetNextWakeTicks(_clock.NowTicks, out _)
                || (_hasPassiveKeyActivity && _clock.TicksToMilliseconds(Math.Max(0L, _clock.NowTicks - _lastPassiveKeyChangeTicks)) < 250.0));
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
    public bool HandleKeyDown(AppKey key, AppKeyModifiers modifiers, bool isTextInputFocused, AppPhysicalKey physicalKey = AppPhysicalKey.None, bool isInteractiveControlFocused = false, bool isCalibrationCancelOrSaveFocused = false, bool isSliderFocused = false)
    {
        KeyboardRouteResult route = KeyboardInputRouter.RouteKeyDown(
            key, modifiers, IsHelpOverlayOpen, isTextInputFocused, IsKeyboardPianoEnabled, IsPracticeActive, IsCalibrationOpen, IsPostRunSummaryOpen,
            physicalKey, isInteractiveControlFocused, isCalibrationActive: IsCalibrationOpen && Calibration.IsActive, isCalibrationCancelOrSaveFocused: isCalibrationCancelOrSaveFocused, isSliderFocused: isSliderFocused);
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
                return true;
            case KeyboardShortcutAction.DismissModal:
                if (IsCalibrationOpen)
                {
                    Calibration.Cancel();
                }
                else if (IsPostRunSummaryOpen)
                {
                    DismissPostRunSummary();
                }
                return true;
            case KeyboardShortcutAction.CalibrationTap when IsCalibrationOpen && Calibration.IsActive:
                Calibration.HandleTapKeyDown(key);
                return true;
            case KeyboardShortcutAction.CalibrationTap:
                return false;
            case KeyboardShortcutAction.AutoFingering when (IsPracticeActive && Practice.CanRunAutoFingering) || (IsLibraryActive && Library.HasSelectedSong):
                AutoFingeringDialogRequested?.Invoke();
                return true;
            case KeyboardShortcutAction.AutoFingering:
                return false;
            case KeyboardShortcutAction.PlayPause:
                Practice.TogglePlayPause();
                return true;
            case KeyboardShortcutAction.Restart:
                Practice.Restart();
                return true;
            case KeyboardShortcutAction.SetLoopStart:
                Practice.SetLoopStartToCurrentBar();
                return true;
            case KeyboardShortcutAction.SetLoopEnd:
                Practice.SetLoopEndToCurrentBar();
                return true;
            case KeyboardShortcutAction.TempoUp:
                Practice.TempoUp();
                return true;
            case KeyboardShortcutAction.TempoDown:
                Practice.TempoDown();
                return true;
            case KeyboardShortcutAction.ToggleWaitMode:
                Practice.ToggleWaitMode();
                return true;
            case KeyboardShortcutAction.CycleHand:
                Practice.CycleHand();
                return true;
            case KeyboardShortcutAction.SustainHold:
                _keyboardMapper.SetSustainHold(true);
                RequestWake();
                return true;
            case KeyboardShortcutAction.OctaveUp:
            case KeyboardShortcutAction.OctaveDown:
                _keyboardMapper.ShiftOctave(route.Action == KeyboardShortcutAction.OctaveUp ? 1 : -1);
                UpdateKeyboardPianoLabels();
                return true;
            case KeyboardShortcutAction.PianoKey when route.PianoKey.HasValue:
                _keyboardMapper.HandleKeyDown(route.PianoKey.Value);
                RequestWake();
                return true;
            default:
                return true;
        }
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
        if (!UseAsyncBackgroundWork)
        {
            _settings = _settingsStore.Load();
        }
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

    /// <summary>Atomically updates settings, queues coalesced background persistence on desktop hosts, and propagates changes across workspaces.</summary>
    public AppSettings ApplyAndPersistSettings(Func<AppSettings, AppSettings> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        AppSettings updated;
        if (UseAsyncBackgroundWork)
        {
            // AUD-P0-10: update in memory immediately and coalesce disk writes off the UI thread so slider drags never block or throw IOException on UI thread.
            updated = mutator(_settings).Normalize();
            _settingsStore.EnqueueUpdate(mutator);
        }
        else
        {
            try
            {
                updated = _settingsStore.Update(mutator);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn(LogCategory, "Persisting settings to disk failed; retaining changes in memory.", ex);
                updated = mutator(_settings).Normalize();
                ApplyStatusNotice(LocalizationService.GetString("Storage_SaveErrorNotice"));
            }
        }
        PropagateSavedSettings(updated);
        return updated;
    }

    /// <summary>Resets all persisted settings to factory defaults (preserving onboarding flags), resets audio volumes, and updates MIDI output mode.</summary>
    public void ResetSettingsToDefaults()
    {
        AppSettings defaults;
        try
        {
            defaults = _settingsStore.Reset();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn(LogCategory, "Resetting settings on disk failed; applying defaults in memory.", ex);
            defaults = new AppSettings
            {
                StarterSongsOffered = _settings.StarterSongsOffered,
                HasSeenAutoFingeringTip = _settings.HasSeenAutoFingeringTip
            }.Normalize();
            ApplyStatusNotice(LocalizationService.GetString("Storage_SaveErrorNotice"));
        }

        _audioMixer.Synth.MasterVolume = DefaultPianoMasterVolume;
        _audioMixer.MetronomeVolume = DefaultMetronomeVolume;
        Settings.SyncVolumes(DefaultPianoMasterVolume * 100.0, DefaultMetronomeVolume * 100.0);

        if (UseAsyncBackgroundWork)
        {
            PropagateSavedSettings(defaults);
            _ = SetOutputModeSafeAsync(defaults.OutputMode);
        }
        else
        {
            _deviceManager.SetOutputMode(defaults.OutputMode);
            PropagateSavedSettings(_settingsStore.Load());
            SyncDeviceState(reloadSettings: true, syncSettingsVm: true);
        }
    }

    [RelayCommand]
    private void ToggleKeyboardPiano()
    {
        _userToggledKeyboardPiano = true;
        IsKeyboardPianoEnabled = !IsKeyboardPianoEnabled;
    }

    [RelayCommand]
    private void RetryMidiConnection()
    {
        if (UseAsyncBackgroundWork)
        {
            _ = RetryMidiConnectionSafeAsync();
            return;
        }
        _deviceManager.RetryConnection();
    }

    [RelayCommand] private void ToggleHelpOverlay() => IsHelpOverlayOpen = !IsHelpOverlayOpen;
    [RelayCommand] private void CloseHelpOverlay() => IsHelpOverlayOpen = false;

    private async Task RetryMidiConnectionSafeAsync()
    {
        try
        {
            _ = await _deviceManager.RetryConnectionAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Async MIDI connection retry failed.", ex);
        }
    }

    private async Task SetOutputModeSafeAsync(MidiOutputMode mode)
    {
        try
        {
            await _deviceManager.SetOutputModeAsync(mode).ConfigureAwait(true);
            if (!_disposed)
            {
                SyncDeviceState(reloadSettings: false, syncSettingsVm: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Async MIDI output mode switch failed.", ex);
        }
    }

    private async Task SelectInputDeviceSafeAsync(int deviceIndex)
    {
        try
        {
            _ = await _deviceManager.SelectInputAsync(deviceIndex).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Async MIDI input selection failed.", ex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        // MS-11: flush any pending debounced Library split-point edit BEFORE setting _disposed or canceling CTS slots.
        Library.FlushPendingSplitPoint();
        _disposed = true;
        _activeMidiThruOutput = null;
        try
        {
            _startupCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _startupCts.Dispose();
        WireEvents(subscribe: false);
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
            RunSafely("Disposing practice engine failed during shutdown.", _engine.Dispose);
        }
        RunSafely("Disposing built-in piano output failed during shutdown.", _builtInPianoOutput.Dispose);
        if (_ownsClickPlayer)
        {
            RunSafely("Disposing metronome click player failed during shutdown.", _clickPlayer.Dispose);
        }
        RunSafely("Disposing WASAPI audio output failed during shutdown.", _audioOutput.Dispose);
        if (_ownsDeviceManager)
        {
            RunSafely("Disposing MIDI device manager failed during shutdown.", _deviceManager.Dispose);
        }
        AppDiagnostics.Flush();
    }

    /// <summary>Synchronously flushes queued split-point edits, practice-run history, library statistics and settings writes to disk.</summary>
    public void FlushPersistence()
    {
        // AUD-P2-03 & MS-11: flush pending Library split point and avoid double-flushing RunHistoryStore/LibraryService so SettingsStore is never starved on crash teardown.
        RunSafely("Flushing pending split-point edits failed; pending changes may be lost.", Library.FlushPendingSplitPoint);
        RunSafely("Flushing settings failed; pending changes may be lost.", _settingsStore.Flush);
        RunSafely("Flushing practice engine persistence failed; pending changes may be lost.", _engine.FlushPersistence);
        if (!_ownsEngine)
        {
            RunSafely("Flushing run history failed; pending changes may be lost.", _runHistoryStore.Flush);
            RunSafely("Flushing library failed; pending changes may be lost.", _libraryService.Flush);
        }
    }

    private static void RunSafely(string errorMessage, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Error(LogCategory, errorMessage, ex);
        }
    }

    partial void OnSelectedInputDeviceChanged(MidiDeviceOption? value)
    {
        if (!_suppressDeviceSync && value is { IsPlaceholder: false })
        {
            if (UseAsyncBackgroundWork)
            {
                _ = SelectInputDeviceSafeAsync(value.DeviceIndex);
            }
            else
            {
                _deviceManager.SelectInputDevice(value.DeviceIndex, out _);
            }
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
        if (UseAsyncBackgroundWork)
        {
            _ = SetOutputModeSafeAsync(value);
            return;
        }
        _deviceManager.SetOutputMode(value);
        MidiDeviceStateSnapshot snap = _deviceManager.CurrentSnapshot;
        IMidiOutput? effective = ResolveEffectiveOutput(snap, out _);
        _engine.SetMidiOutput(effective);
        _outputScheduler?.SetMidiOutput(effective);
        RefreshActiveMidiThruOutput(snap, effective);
    }

    partial void OnIsKeyboardPianoEnabledChanged(bool value)
    {
        if (_suppressInitCallbacks)
        {
            return;
        }
        if (!_suppressAutoKeyboardToggle)
        {
            _userToggledKeyboardPiano = true;
        }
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

    /// <summary>Follows a Windows contrast theme while <paramref name="colors"/> is set; <see langword="null"/> returns to the Theme setting.</summary>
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

    private void ApplyThemeVariant(string themeSetting) => SyncEffectiveDarkTheme(UiPlatformServices.ThemeService.ApplyTheme(themeSetting, ActiveContrast));

    private void UpdateKeyboardPianoLabels()
    {
        KeyboardPianoButtonText = LocalizationService.GetString(IsKeyboardPianoEnabled ? "PcPianoOn" : "PcPianoOff");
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
                _suppressAutoKeyboardToggle = true;
                try
                {
                    IsKeyboardPianoEnabled = snapshot.InputState != MidiConnectionState.Connected;
                }
                finally
                {
                    _suppressAutoKeyboardToggle = false;
                }
            }
        }
        _suppressDeviceSync = true;
        try
        {
            bool replaced = SettingsViewModel.ReconcileDeviceOptions(_inputDeviceOptions, snapshot.InputDevices, snapshot.CurrentInputDevice?.DeviceIndex ?? -1, LocalizationService.GetString("NoMidiInputDetected"), out MidiDeviceOption? selIn);
            if (!Equals(SelectedInputDevice, selIn))
            {
                SelectedInputDevice = selIn;
            }
            if (replaced)
            {
                OnPropertyChanged(nameof(SelectedInputDevice));
                ViewModelHelpers.PostResync(() => OnPropertyChanged(nameof(SelectedInputDevice)));
            }
            SelectedOutputMode = snapshot.OutputMode;
        }
        finally
        {
            _suppressDeviceSync = false;
        }

        IMidiOutput? effectiveOutput = ResolveEffectiveOutput(snapshot, out bool isAutoFallback);
        IsOutputAutoFallbackActive = isAutoFallback;
        _engine.SetMidiOutput(effectiveOutput);
        _outputScheduler?.SetMidiOutput(effectiveOutput);
        RefreshActiveMidiThruOutput(snapshot, effectiveOutput);

        MidiConnectionState state = snapshot.InputState;
        IsMidiInputConnected = state == MidiConnectionState.Connected;
        IsPortBusy = state == MidiConnectionState.PortBusy;
        IsMidiError = state == MidiConnectionState.Error;
        PortBusyMessage = IsMidiErrorOrBusy ? snapshot.StatusMessage : string.Empty;
        InputBadgeText = state switch
        {
            MidiConnectionState.Connected => LocalizationService.Format("ConnectedFormat", snapshot.CurrentInputDevice?.DisambiguatedName ?? "MIDI IN"),
            MidiConnectionState.PortBusy => LocalizationService.GetString("PortBusyRetry"),
            MidiConnectionState.Connecting => LocalizationService.GetString("Connecting"),
            MidiConnectionState.Error => LocalizationService.GetString("MidiError"),
            _ => LocalizationService.GetString(snapshot.InputDevices.Count > 0 ? "ChooseYourPiano" : "NoPianoConnected")
        };
        InputBadgeToolTip = IsMidiErrorOrBusy && !string.IsNullOrWhiteSpace(PortBusyMessage) ? PortBusyMessage : InputBadgeText;
        string fallback = isAutoFallback ? LocalizationService.GetString("AutoFallbackBuiltInPianoBanner") : string.Empty;
        string warningText = isAutoFallback
            ? (!string.IsNullOrWhiteSpace(snapshot.WarningMessage) ? $"{snapshot.WarningMessage} {fallback}" : fallback)
            : (snapshot.WarningMessage ?? string.Empty);
        OutputWarningText = warningText;
        bool hasRawWarning = isAutoFallback || !string.IsNullOrWhiteSpace(warningText);
        if (!hasRawWarning)
        {
            _activeOutputWarningKey = null;
            _dismissedOutputWarningKey = null;
            HasOutputWarning = false;
        }
        else
        {
            var warningKey = new OutputWarningKey(snapshot.OutputMode, isAutoFallback, snapshot.WarningMessage ?? string.Empty);
            _activeOutputWarningKey = warningKey;
            bool isSameDismissed = _dismissedOutputWarningKey == warningKey;
            if (!isSameDismissed)
            {
                _dismissedOutputWarningKey = null;
            }
            HasOutputWarning = !isSameDismissed;
        }

        _settings = reloadSettings ? _settingsStore.Load() : _settings with
        {
            OutputMode = snapshot.OutputMode
        };
        _midiThruEnabled = _settings.MidiThruEnabled;
        if (syncSettingsVm)
        {
            // MS-13: avoid calling Settings.SyncFromSettings on routine device hotplug updates so in-progress HexTextBox input is never overwritten.
            if (reloadSettings)
            {
                Settings.SyncFromSettings(_settings);
            }
            Settings.SyncFromDevices();
        }
        UpdateStatusText(snapshot);
    }

    private void RefreshActiveMidiThruOutput(MidiDeviceStateSnapshot snapshot, IMidiOutput? effectiveOutput)
    {
        if (_disposed || !_midiThruEnabled || effectiveOutput is null)
        {
            _activeMidiThruOutput = null;
            return;
        }
        if (ReferenceEquals(effectiveOutput, _deviceManager.Output)
            && snapshot.OutputMode == MidiOutputMode.PianoMidiOut
            && IsSameHardwareEndpoint(snapshot.CurrentInputDevice, snapshot.CurrentOutputDevice))
        {
            _activeMidiThruOutput = null;
            return;
        }
        _activeMidiThruOutput = effectiveOutput;
    }

    private IMidiOutput? ResolveEffectiveOutput(MidiDeviceStateSnapshot snapshot, out bool isAutoFallback)
    {
        isAutoFallback = false;
        if (snapshot.OutputMode == MidiOutputMode.None)
        {
            return null;
        }
        if (snapshot.OutputMode == MidiOutputMode.GsWavetableSynth
            || (snapshot.OutputMode == MidiOutputMode.PianoMidiOut && snapshot.OutputState == MidiConnectionState.Connected))
        {
            return _deviceManager.Output;
        }
        isAutoFallback = snapshot.OutputMode == MidiOutputMode.PianoMidiOut;
        if (!_disposed && _builtInPianoOutput.State != MidiConnectionState.Connected)
        {
            _ = _builtInPianoOutput.Open(0, out _);
        }
        return _builtInPianoOutput;
    }

    internal static bool IsSameHardwareEndpoint(MidiDeviceInfo? input, MidiDeviceInfo? output) =>
        input is not null && output is not null
        && (input.MatchesIdentity(output)
            || (input.HasHardwareIds && output.HasHardwareIds && input.ManufacturerId == output.ManufacturerId && input.ProductId == output.ProductId && input.ManufacturerId != 0)
            || string.Equals(input.Name.Trim(), output.Name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static void SendMidiEventToOutput(IMidiOutput? target, MidiInputEvent evt)
    {
        if (target is null)
        {
            return;
        }
        if (evt.IsNoteOn)
        {
            target.SendNoteOn(evt.Channel, evt.NoteNumber, evt.Velocity);
        }
        else if (evt.IsNoteOff)
        {
            target.SendNoteOff(evt.Channel, evt.NoteNumber);
        }
        else if (evt.IsSustain)
        {
            target.SendControlChange(evt.Channel, MidiInputEvent.SustainControllerNumber, evt.Velocity);
        }
        else if (evt.Kind == MidiEventKind.ControlChange && evt.Controller == MidiInputEvent.AllSoundOffControllerNumber)
        {
            target.SendControlChange(evt.Channel, MidiInputEvent.AllSoundOffControllerNumber, evt.Velocity);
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
        if (!_disposed)
        {
            ViewModelHelpers.DispatchToUi(_onDeviceManagerUpdatedUiAction);
        }
    }

    private void OnDeviceManagerUpdatedOnUiThread()
    {
        if (!_disposed)
        {
            SyncDeviceState(reloadSettings: false);
            RequestWake();
        }
    }

    // AUD-P0-05: silence held notes & CC64 sustain on built-in synth/active output whenever MIDI input disconnects or resets.
    private void OnOutputSilenceRequested()
    {
        if (_disposed)
        {
            return;
        }
        SilenceActiveMidiThruOutputs();
    }

    private void SilenceActiveMidiThruOutputs()
    {
        IMidiOutput? thru = _activeMidiThruOutput;
        if (thru is not null && !ReferenceEquals(thru, _builtInPianoOutput))
        {
            thru.SendControlChange(0, MidiInputEvent.SustainControllerNumber, 0);
            thru.SendAllNotesOff();
        }
        _builtInPianoOutput.SendControlChange(0, MidiInputEvent.SustainControllerNumber, 0);
        _builtInPianoOutput.SendAllNotesOff();
        _audioMixer.Synth.ControlChange(0, MidiInputEvent.SustainControllerNumber, 0);
        _audioMixer.Synth.SendAllNotesOff();
    }

    private void OnAudioOutputBackendChanged(AudioOutputBackendKind kind)
    {
        if (!_disposed)
        {
            ViewModelHelpers.DispatchToUi(_onAudioBackendChangedUiAction, kind);
        }
    }

    private void HandleAudioBackendChangedOnUiThread(AudioOutputBackendKind kind)
    {
        if (_disposed)
        {
            return;
        }
        if (kind == AudioOutputBackendKind.WinMmWaveOut)
        {
            _lastReportedAudioNoticeKind = kind;
            AudioFallbackNotice = LocalizationService.GetString("Audio_FallbackNotice");
            IsAudioFallbackNoticeOpen = true;
        }
        else if (kind == AudioOutputBackendKind.NullSink && !_isForcedNullAudioSink)
        {
            _lastReportedAudioNoticeKind = kind;
            AudioFallbackNotice = LocalizationService.GetString("Audio_StandbyNotice");
            IsAudioFallbackNoticeOpen = true;
        }
        else if (kind is AudioOutputBackendKind.WasapiEventDriven or AudioOutputBackendKind.WasapiPolling)
        {
            _lastReportedAudioNoticeKind = AudioOutputBackendKind.None;
            IsAudioFallbackNoticeOpen = false;
            AudioFallbackNotice = string.Empty;
        }
    }

    private void OnSettingsPersistenceFailed(Exception ex)
    {
        if (!_disposed)
        {
            ViewModelHelpers.DispatchToUi(ApplyStatusNotice, LocalizationService.GetString("Storage_SaveErrorNotice"));
        }
    }

    // AUD-P0-05: runs directly inside native WinMM midiInProc — NEVER lazily open WASAPI, lock, or call midiOutShortMsg synchronously here on desktop!
    private void OnHardwareMidiMessageReceived(MidiInputEvent evt)
    {
        if (!_disposed && _midiThruEnabled)
        {
            IMidiOutput? target = _activeMidiThruOutput;
            if (target is not null)
            {
                if (ReferenceEquals(target, _builtInPianoOutput) || _clock is not StopwatchClock)
                {
                    // BuiltInPianoMidiOutput pushes into BuiltInPianoSynth's lock-free command ring; non-StopwatchClock unit tests dispatch synchronously.
                    SendMidiEventToOutput(target, evt);
                }
                else
                {
                    // Offload external WinMM/WinRT midiOutShortMsg off the native midiInProc callback thread.
                    _externalMidiThruQueue.Enqueue((target, evt));
                    if (Interlocked.CompareExchange(ref _externalMidiThruDrainScheduled, 1, 0) == 0)
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(static state => ((MainViewModel)state!).DrainExternalMidiThruQueue(), this);
                    }
                }
            }
        }
        if (evt.Kind != MidiEventKind.ControlChange || evt.IsSustain || evt.IsAllNotesOrSoundOff)
        {
            RequestWake();
        }
    }

    private void DrainExternalMidiThruQueue()
    {
        try
        {
            while (!_disposed && _externalMidiThruQueue.TryDequeue(out (IMidiOutput Target, MidiInputEvent Event) item))
            {
                if (_midiThruEnabled)
                {
                    SendMidiEventToOutput(item.Target, item.Event);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Warn(LogCategory, "External MIDI-thru dispatch failed.", ex);
        }
        finally
        {
            Volatile.Write(ref _externalMidiThruDrainScheduled, 0);
            if (!_disposed && !_externalMidiThruQueue.IsEmpty && Interlocked.CompareExchange(ref _externalMidiThruDrainScheduled, 1, 0) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static state => ((MainViewModel)state!).DrainExternalMidiThruQueue(), this);
            }
        }
    }

    private void OnKeyboardMidiGenerated(MidiInputEvent evt)
    {
        _deviceManager.InputQueue.Enqueue(evt);
        if (!_disposed)
        {
            SendMidiEventToOutput(ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _), evt);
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
        SendMidiEventToOutput(ResolveEffectiveOutput(_deviceManager.CurrentSnapshot, out _), evt);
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
        if (!_disposed)
        {
            ViewModelHelpers.DispatchToUi(_onRunCompletedUiAction, result);
        }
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
        // MS-12: do not layer PostRunSummaryOverlay underneath/over an open ContentDialog (e.g., AutoFingeringDialog).
        if (_engine.Snapshot.State == PracticeState.Completed && result.Mode != PracticeMode.Listen && !UiDialogGate.Shared.IsDialogOpen)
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
            ApplyStatusNotice(LocalizationService.Format("Main_HistoryUpdateFailedFormat", ex.Message));
        }
    }

    private void PauseActivePracticeWhenLeaving()
    {
        _keyboardMapper.ReleaseAll();
        if (IsPracticeActive && ViewModelHelpers.IsActivePlaybackState(_engine.Snapshot.State))
        {
            _engine.Pause();
            Practice.SyncFromSnapshot(force: true);
        }
    }

    private void PropagateSavedSettings(AppSettings updated)
    {
        bool wasMidiThruEnabled = _midiThruEnabled;
        _settings = updated.Normalize();
        _midiThruEnabled = _settings.MidiThruEnabled;
        if (wasMidiThruEnabled && !_midiThruEnabled)
        {
            // AUD-P0-05: turning MIDI-Thru off immediately silences any sustained/held live MIDI-thru notes.
            SilenceActiveMidiThruOutputs();
        }
        MidiDeviceStateSnapshot snap = _deviceManager.CurrentSnapshot;
        RefreshActiveMidiThruOutput(snap, ResolveEffectiveOutput(snap, out _));

        LocalizationService.Instance.ApplyLanguage(_settings.LanguageTag);
        Practice.ApplyExternalSettings(_settings);
        Library.SetDefaultSplitPoint(_settings.SplitPoint);
        Library.SetAutoFingeringDefaults(_settings.DefaultHandSize, _settings.DefaultAutoFingeringDepth, _settings.DefaultAutoFingeringHandScope);
        Library.ApplyExternalSortOrder(_settings.LibrarySortOrder);
        _suppressThemeSync = true;
        try
        {
            SelectedTheme = _settings.Theme;
        }
        finally
        {
            _suppressThemeSync = false;
        }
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
        finally
        {
            _suppressDeviceSync = false;
        }

        Title = LocalizationService.GetString("AppTitle");
        UpdateKeyboardPianoLabels();
        Library.RefreshLocalizedStrings();
        Practice.RefreshLocalizedStrings();
        Progress.RefreshLocalizedStrings();
        Settings.RefreshLocalizedStrings();
        Calibration.RefreshLocalizedStrings();
        if (IsAudioFallbackNoticeOpen)
        {
            AudioFallbackNotice = LocalizationService.GetString(
                _lastReportedAudioNoticeKind == AudioOutputBackendKind.NullSink ? "Audio_StandbyNotice" : "Audio_FallbackNotice");
        }
        if (IsStorageRecoveryNoticeOpen)
        {
            StorageRecoveryNotice = LocalizationService.GetString("Storage_RecoveryNotice");
        }
        SyncDeviceState(reloadSettings: false, syncSettingsVm: false);
    }

    private void OnPracticeHotspotBarRequested(string? songId, int barNumber)
    {
        if (_disposed || barNumber < 1)
        {
            return;
        }
        _ = PracticeHotspotBarAsync(songId, barNumber);
    }

    private async Task PracticeHotspotBarAsync(string? songId, int barNumber)
    {
        try
        {
            string? targetSongId = !string.IsNullOrWhiteSpace(songId)
                ? songId
                : (Practice.HasLoadedSong ? _engine.CurrentSong?.Id : null);

            if (!string.IsNullOrWhiteSpace(targetSongId)
                && (!Practice.HasLoadedSong || !string.Equals(_engine.CurrentSong?.Id, targetSongId, StringComparison.Ordinal)))
            {
                LibrarySongItemViewModel? item = Library.Songs.FirstOrDefault(s => string.Equals(s.Id, targetSongId, StringComparison.Ordinal));
                if (item is not null)
                {
                    await Library.PracticeSongAsync(item).ConfigureAwait(true);
                }
            }
            if (_disposed || !Practice.HasLoadedSong || _engine.CurrentSong is not { } loaded)
            {
                return;
            }
            int clampedBar = Math.Clamp(barNumber, 1, Math.Max(1, loaded.Bars.Count));
            NavigateToPractice();
            _engine.SetLoopBars(clampedBar, clampedBar);
            _engine.SeekToMs(_engine.Loop.StartTimeMs);
            Practice.SyncFromSnapshot(force: true);
            RequestWake();
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Opening Practice on hotspot bar {barNumber} failed.", ex);
        }
    }

    private void LoopWorstBarFromSummary(int barNumber, long startTick)
    {
        IsPostRunSummaryOpen = false;
        NavigateToPractice();
        _engine.SetLoopBars(barNumber, barNumber);
        _engine.SeekToMs(_engine.CurrentSong?.TickToTimeMs(startTick) ?? _engine.Loop.StartTimeMs);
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

    private void OnLibrarySongRemoved(string removedSongId)
    {
        if (!_disposed && Practice.HasLoadedSong && _engine.CurrentSong is { } active && string.Equals(active.Id, removedSongId, StringComparison.Ordinal))
        {
            Practice.UnloadSong();
        }
    }

    private void OnLibraryPreferencesUpdated(string entryId, IReadOnlyDictionary<int, HandAssignment>? overrides, int? splitPoint)
    {
        if (!Practice.HasLoadedSong || _engine.CurrentSong is not { } active || !string.Equals(active.Id, entryId, StringComparison.Ordinal))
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

    private void OnLibrarySongFingeringsChanged(string entryId) => Practice.RefreshFingeringsFromLibrary(entryId);
    private void OnLibraryAutoFingeringSettingsApplied(HandSize handSize, int depth, AutoFingeringHandScope handScope)
        => ApplyAndPersistSettings(s => s with
        {
            DefaultHandSize = handSize,
            DefaultAutoFingeringDepth = depth,
            DefaultAutoFingeringHandScope = handScope,
            ShowFingerings = true
        });
    private void OnPracticeSongFingeringsChanged(string entryId) => Library.RefreshSongEntry(entryId);

    private void RequestWake()
    {
        if (_disposed)
        {
            return;
        }
        if (_isSteppingFrame)
        {
            Volatile.Write(ref _deferredWakeRequested, 1);
            return;
        }
        if (WakeRequested is { } handler && Interlocked.CompareExchange(ref _wakePending, 1, 0) == 0)
        {
            handler();
        }
    }
}
