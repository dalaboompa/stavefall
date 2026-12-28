using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;

namespace Stavefall.E2E.Tests.Support;

internal sealed class E2EAppHarness : IDisposable
{
    /// <summary>Settings used when a test passes none: PlayAlong mode with every Practice toolbar option visible.</summary>
    public static AppSettings FullToolbarPlayAlongSettings { get; } = new() { PracticeMode = PracticeMode.PlayAlong, ShowAllPracticeControls = true, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 };

    private bool _ownsTempDir;
    private bool _disposed;

    public E2EAppHarness(
        string prefix = "e2e",
        bool withStandardDevices = true,
        bool portBusyInitially = false,
        bool includeGsSynth = true,
        AppSettings? initialSettings = null)
        : this(
            new IsolatedTempDir(prefix),
            ownsTempDir: true,
            withStandardDevices: withStandardDevices,
            portBusyInitially: portBusyInitially,
            includeGsSynth: includeGsSynth,
            initialSettings: initialSettings ?? FullToolbarPlayAlongSettings)
    {
    }

    private E2EAppHarness(
        IsolatedTempDir tempDir,
        bool ownsTempDir,
        bool withStandardDevices,
        bool portBusyInitially,
        bool includeGsSynth,
        AppSettings? initialSettings)
    {
        TempDir = tempDir;
        _ownsTempDir = ownsTempDir;

        LibraryDirectory = tempDir.GetPath("Library");
        SettingsDirectory = tempDir.GetPath("Settings");
        HistoryDirectory = tempDir.GetPath("History");
        Directory.CreateDirectory(LibraryDirectory);
        Directory.CreateDirectory(SettingsDirectory);
        Directory.CreateDirectory(HistoryDirectory);

        Clock = new FakePracticeClock();
        SettingsStore = new SettingsStore(SettingsDirectory);
        if (initialSettings is not null)
        {
            SettingsStore.Save(initialSettings.Normalize());
        }

        LibraryService = new LibraryService(LibraryDirectory);
        RunHistoryStore = new RunHistoryStore(HistoryDirectory, LibraryService);

        MockInput = new MockMidiInput();
        MockOutput = new MockMidiOutput();

        if (withStandardDevices)
        {
            MockInput.SetDevices("Roland FP-10");
            if (portBusyInitially)
            {
                MockInput.SetOpenFailure("Roland FP-10", MidiConnectionState.PortBusy);
            }

            MockOutput.SetStandardDevices(includeFp10: true, includeGeneric: true, includeGsSynth: includeGsSynth);
        }
        else if (includeGsSynth)
        {
            MockOutput.SetDevices(MockMidiOutput.GsWavetableSynthName);
        }

        DeviceManager = new MidiDeviceManager(
            MockInput,
            MockOutput,
            SettingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: false);

        AppSettings loadedSettings = SettingsStore.Load();
        Engine = new PracticeEngine(
            clock: Clock,
            inputQueue: DeviceManager.InputQueue,
            midiOutput: DeviceManager.OutputMode == MidiOutputMode.None ? null : DeviceManager.Output,
            settings: loadedSettings,
            runHistoryStore: RunHistoryStore,
            libraryService: LibraryService);

        KeyboardMapper = new KeyboardMidiMapper(Clock);
        ClickPlayer = new RecordingMetronomeClickPlayer();

        ViewModel = new MainViewModel(
            LibraryService,
            SettingsStore,
            RunHistoryStore,
            DeviceManager,
            Engine,
            Clock,
            KeyboardMapper,
            ClickPlayer);
    }

    public IsolatedTempDir TempDir
    {
        get;
    }
    public string LibraryDirectory
    {
        get;
    }
    public string SettingsDirectory
    {
        get;
    }
    public string HistoryDirectory
    {
        get;
    }
    public FakePracticeClock Clock
    {
        get;
    }
    public SettingsStore SettingsStore
    {
        get;
    }
    public LibraryService LibraryService
    {
        get;
    }
    public RunHistoryStore RunHistoryStore
    {
        get;
    }
    public MockMidiInput MockInput
    {
        get;
    }
    public MockMidiOutput MockOutput
    {
        get;
    }
    public MidiDeviceManager DeviceManager
    {
        get;
    }
    public PracticeEngine Engine
    {
        get;
    }
    public KeyboardMidiMapper KeyboardMapper
    {
        get;
    }
    public RecordingMetronomeClickPlayer ClickPlayer
    {
        get;
    }
    public MainViewModel ViewModel
    {
        get;
    }

    public E2ERendererHost CreateRenderers()
    {
        var host = new E2ERendererHost(ViewModel);
        host.SyncFromViewModel();
        return host;
    }

    public LibrarySongItemViewModel ImportSample(string sampleFileName, bool selectInLibrary = true)
    {
        string path = E2ERepoPaths.GetSamplePath(sampleFileName);
        int imported = ViewModel.Library.ImportFiles([path]);
        if (imported != 1)
        {
            throw new InvalidOperationException(
                $"Expected sample '{sampleFileName}' to import cleanly, got count={imported}, banner='{ViewModel.Library.BannerMessage}'.");
        }

        LibrarySongItemViewModel item = ViewModel.Library.Songs[^1];
        if (selectInLibrary)
        {
            ViewModel.Library.SelectedSong = item;
        }

        return item;
    }

    public LibrarySongItemViewModel ImportFixture(string fileName, byte[] midiBytes, bool selectInLibrary = true)
    {
        string path = TempDir.WriteBytes(Path.Combine("fixtures", fileName), midiBytes);
        int imported = ViewModel.Library.ImportFiles([path]);
        if (imported != 1)
        {
            throw new InvalidOperationException(
                $"Expected fixture '{fileName}' to import cleanly, got count={imported}, banner='{ViewModel.Library.BannerMessage}'.");
        }

        LibrarySongItemViewModel item = ViewModel.Library.Songs[^1];
        if (selectInLibrary)
        {
            ViewModel.Library.SelectedSong = item;
        }

        return item;
    }

    public void StepAndPump(double advanceMs = 0.0)
    {
        if (advanceMs > 0.0)
        {
            Clock.AdvanceMs(advanceMs);
        }

        ViewModel.StepFrame(Clock.NowTicks);
    }

    public E2EAppHarness RecreateForRestart(
        bool withStandardDevices = true,
        bool portBusyInitially = false,
        bool includeGsSynth = true)
    {
        bool transferOwnership = _ownsTempDir;
        _ownsTempDir = false;
        DisposeRuntimeOnly();
        return new E2EAppHarness(
            TempDir,
            ownsTempDir: transferOwnership,
            withStandardDevices: withStandardDevices,
            portBusyInitially: portBusyInitially,
            includeGsSynth: includeGsSynth,
            initialSettings: null);
    }

    private void DisposeRuntimeOnly()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ViewModel.Dispose();
        DeviceManager.Dispose();
        MockInput.Dispose();
        MockOutput.Dispose();
        ClickPlayer.Dispose();
    }

    public void Dispose()
    {
        DisposeRuntimeOnly();
        if (_ownsTempDir)
        {
            TempDir.Dispose();
        }
    }
}

internal sealed class E2ERendererHost : IDisposable
{
    private readonly MainViewModel _viewModel;
    private SongModel? _lastSong;
    private Stavefall.Core.Notation.QuantizedScore? _lastScore;
    private int _lastFingeringVersion = -1;

    public E2ERendererHost(MainViewModel viewModel)
    {
        _viewModel = viewModel;
        FallingNotes = new FallingNotesRenderer();
        SheetMusic = new SheetMusicRenderer();
        TopTimeline = new TopTimelineRenderer();
        AccuracyChart = new AccuracyChartRenderer();

        FallingNotes.SetEngine(viewModel.Practice.Engine);
        SheetMusic.SetEngine(viewModel.Practice.Engine);
        TopTimeline.SetEngine(viewModel.Practice.Engine);

        FallingNotes.PianoKeyTouched += (pitch, isPressed) => _viewModel.Practice.HandleVirtualPianoKey(pitch, isPressed);
        TopTimeline.SeekRequested += songMs => _viewModel.Practice.SeekToMs(songMs);
        TopTimeline.LoopRangeSelected += (startBar, endBar) => _viewModel.Practice.SetLoopFromTimeline(startBar, endBar);
    }

    public FallingNotesRenderer FallingNotes
    {
        get;
    }
    public SheetMusicRenderer SheetMusic
    {
        get;
    }
    public TopTimelineRenderer TopTimeline
    {
        get;
    }
    public AccuracyChartRenderer AccuracyChart
    {
        get;
    }

    public void SyncFromViewModel()
    {
        PracticeViewModel p = _viewModel.Practice;
        bool dark = _viewModel.IsDarkTheme;
        Stavefall.App.Theming.ContrastColors? contrast = _viewModel.ActiveContrast;

        if (!ReferenceEquals(_lastSong, p.Engine.CurrentSong))
        {
            _lastSong = p.Engine.CurrentSong;
            _lastFingeringVersion = p.Engine.FingeringVersion;
            FallingNotes.NotifySongChanged(_lastSong);
            TopTimeline.NotifySongChanged(_lastSong);
        }
        else if (_lastFingeringVersion != p.Engine.FingeringVersion)
        {
            _lastFingeringVersion = p.Engine.FingeringVersion;
            FallingNotes.SetEffectiveNoteFingerings(p.Engine.EffectiveNoteFingerings);
        }

        if (!ReferenceEquals(_lastScore, p.CurrentQuantizedScore))
        {
            _lastScore = p.CurrentQuantizedScore;
            SheetMusic.NotifyScoreChanged(_lastScore);
        }

        FallingNotes.FallSpeed = p.FallSpeed;
        FallingNotes.ShowNoteNames = p.ShowNoteNames;
        FallingNotes.ShowFingerings = p.ShowFingerings;
        FallingNotes.IsKeyboardOnly = p.SelectedViewMode.Mode == PracticeViewMode.SheetMusic;
        FallingNotes.RightHandHexColor = p.RightHandColor;
        FallingNotes.LeftHandHexColor = p.LeftHandColor;
        FallingNotes.IsDarkTheme = dark;
        FallingNotes.Contrast = contrast;

        SheetMusic.ShowsWaitingPill = p.SelectedViewMode.Mode == PracticeViewMode.SheetMusic;
        SheetMusic.ShowNoteNames = p.ShowNoteNames;
        SheetMusic.ShowFingerings = p.ShowFingerings;
        SheetMusic.RightHandHexColor = p.RightHandColor;
        SheetMusic.LeftHandHexColor = p.LeftHandColor;
        SheetMusic.IsDarkTheme = dark;
        SheetMusic.Contrast = contrast;

        TopTimeline.IsDarkTheme = dark;
        TopTimeline.Contrast = contrast;

        AccuracyChart.IsDarkTheme = dark;
        AccuracyChart.Contrast = contrast;
        AccuracyChart.SetRuns(_viewModel.Progress.ChronologicalRuns, _viewModel.Progress.BestScoreValue);
    }

    public void Dispose()
    {
        FallingNotes.Dispose();
        SheetMusic.Dispose();
        TopTimeline.Dispose();
        AccuracyChart.Dispose();
    }
}
