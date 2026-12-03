using Avalonia.Threading;
using Stavefall.App;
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
    public static AppSettings FullToolbarPlayAlongSettings { get; } = new() { PracticeMode = PracticeMode.PlayAlong, ShowAllPracticeControls = true };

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
            // Unless a test supplies its own settings, exercise the full Practice toolbar in PlayAlong mode: most E2E
            // tests check layout, hit-testing and automation of every control. Fresh-user defaults (Wait mode,
            // options collapsed) are covered by tests that pass `new AppSettings()` explicitly.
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

    public MainWindow CreateWindow(double width = 1280, double height = 720, bool show = true)
    {
        var window = new MainWindow
        {
            DataContext = ViewModel,
            Width = width,
            Height = height
        };

        if (show)
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        return window;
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
        Dispatcher.UIThread.RunJobs();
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
