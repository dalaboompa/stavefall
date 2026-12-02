using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using HandsFree.App.Audio;
using HandsFree.App.Input;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Storage;
using HandsFree.Midi.Devices;
using Xunit;

namespace HandsFree.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class ViewModelAndInputRegressionTests : IDisposable
{
    private readonly string _scratchRoot;

    public ViewModelAndInputRegressionTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_vm_input_bugs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public void BUG40_CalibrationViewModel_StepCalibrationWhileIdle_DoesNotDrainInputQueue()
    {
        string dir = Path.Combine(_scratchRoot, "bug40");
        Directory.CreateDirectory(dir);
        var settingsStore = new SettingsStore(dir);
        var clock = new FakePracticeClock();
        using var midiIn = new FakeMidiInput();
        using var midiOut = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(
            midiIn,
            midiOut,
            settingsStore,
            enableBackgroundPolling: false,
            ownsDevices: false);
        using var calVm = new CalibrationViewModel(
            clock,
            deviceManager,
            NullMetronomeClickPlayer.Instance,
            _ => { },
            () => { },
            () => { });

        calVm.OpenSession();
        deviceManager.InputQueue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));

        calVm.StepCalibration();

        Assert.False(deviceManager.InputQueue.IsEmpty);
    }

    [AvaloniaFact]
    public async Task BUG41_ProgressViewModel_RapidAsyncSelectSongAndDispose_NeverThrowsOrShowsErrorText()
    {
        string libDir = Path.Combine(_scratchRoot, "bug41_lib");
        string histDir = Path.Combine(_scratchRoot, "bug41_hist");
        var library = new LibraryService(libDir);
        string sampleA = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        string sampleB = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel songA = library.ImportFile(sampleA).Song!;
        SongModel songB = library.ImportFile(sampleB).Song!;

        var history = new RunHistoryStore(histDir, library);
        DateTime baseUtc = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 10; i++)
        {
            history.RecordRun(MakeRun($"r-{i}", i % 2 == 0 ? songA.Id : songB.Id, baseUtc.AddMinutes(i), 85.0 + i));
        }

        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using var vm = new ProgressViewModel(history, library) { UseAsyncBackgroundWork = true };
            var tasks = new List<Task>(30);
            for (int i = 0; i < 30; i++)
            {
                tasks.Add(vm.SelectSongAsync(i % 2 == 0 ? songA.Id : songB.Id));
            }

            await Task.WhenAll(tasks);

            Task tail = vm.SelectSongAsync(songA.Id);
            vm.Dispose();
            await tail;
            Dispatcher.UIThread.RunJobs();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.DoesNotContain("could not be loaded", vm.EmptyStateText, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [AvaloniaFact]
    public void BUG42_MainViewModel_SelectedOutputModeChange_SyncsSettingsViewModel()
    {
        using MainViewModelHarness harness = CreateMainHarness("bug42");
        MainViewModel vm = harness.ViewModel;

        Assert.Equal(MidiOutputMode.PianoMidiOut, vm.SelectedOutputMode);
        Assert.Equal(MidiOutputMode.PianoMidiOut, vm.Settings.SelectedOutputMode);

        vm.SelectedOutputMode = MidiOutputMode.None;

        Assert.Equal(MidiOutputMode.None, vm.Settings.SelectedOutputMode);
        Assert.Equal(MidiOutputMode.None, harness.SettingsStore.Load().OutputMode);

        var observedSettingsModes = new List<MidiOutputMode>();
        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.SelectedOutputMode))
            {
                observedSettingsModes.Add(vm.Settings.SelectedOutputMode);
            }
        };

        vm.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;

        Assert.Equal(MidiOutputMode.GsWavetableSynth, vm.Settings.SelectedOutputMode);
        Assert.DoesNotContain(MidiOutputMode.PianoMidiOut, observedSettingsModes);
        Assert.Equal([MidiOutputMode.GsWavetableSynth], observedSettingsModes);
        Assert.Equal(MidiOutputMode.GsWavetableSynth, harness.SettingsStore.Load().OutputMode);

        vm.NavigateToSettings();
        Assert.Equal(MidiOutputMode.GsWavetableSynth, vm.Settings.SelectedOutputMode);
    }

    [AvaloniaFact]
    public async Task BUG42_SettingsViewModel_SelectedOutputModeChange_PersistsOnce()
    {
        using MainViewModelHarness harness = CreateMainHarness("bug42_persist");
        MainViewModel vm = harness.ViewModel;

        vm.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
        Assert.Equal(MidiOutputMode.GsWavetableSynth, harness.SettingsStore.Load().OutputMode);

        int settingsJsonWrites = 0;
        using var watcher = new FileSystemWatcher(harness.SettingsStore.SettingsDirectory)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            InternalBufferSize = 65536
        };
        watcher.Created += (_, e) =>
        {
            if (string.Equals(e.Name, "settings.json", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref settingsJsonWrites);
            }
        };
        watcher.Renamed += (_, e) =>
        {
            if (string.Equals(e.Name, "settings.json", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref settingsJsonWrites);
            }
        };
        watcher.EnableRaisingEvents = true;

        vm.Settings.SelectedOutputMode = MidiOutputMode.None;

        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref settingsJsonWrites) < 2 && sw.ElapsedMilliseconds < 150)
        {
            await Task.Delay(15);
        }

        Assert.Equal(MidiOutputMode.None, vm.SelectedOutputMode);
        Assert.Equal(MidiOutputMode.None, vm.Settings.SelectedOutputMode);
        Assert.Equal(MidiOutputMode.None, harness.SettingsStore.Load().OutputMode);
        Assert.Equal(1, Volatile.Read(ref settingsJsonWrites));
    }

    [AvaloniaFact]
    public async Task BUG43_LibraryViewModel_RapidAsyncSelectionChurn_NeverSurfacesDisposedBanner()
    {
        string libDir = Path.Combine(_scratchRoot, "bug43_lib");
        var library = new LibraryService(libDir);
        string sampleA = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        string sampleB = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.True(library.ImportFile(sampleA).IsSuccess);
        Assert.True(library.ImportFile(sampleB).IsSuccess);

        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using var vm = new LibraryViewModel(library) { UseAsyncBackgroundWork = true };
            for (int i = 0; i < 40; i++)
            {
                vm.SelectedSong = vm.Songs[i % 2];
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(150);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.HasBanner, vm.BannerMessage);

            vm.SelectedSong = vm.Songs[0];
            vm.Dispose();
            await Task.Delay(50);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [AvaloniaFact]
    public async Task BUG44_LibraryViewModel_PracticeSongAsync_RapidDoubleSelection_NeverEmitsSupersededSong()
    {
        string libDir = Path.Combine(_scratchRoot, "bug44_lib");
        var library = new LibraryService(libDir);
        string densePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "benchmarks", "generated", "synthetic_dense_240bars.mid");
        string smallPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel denseSong = library.ImportFile(densePath).Song!;
        SongModel smallSong = library.ImportFile(smallPath).Song!;

        using var vm = new LibraryViewModel(library) { UseAsyncBackgroundWork = true };
        LibrarySongItemViewModel itemDense = vm.Songs.Single(s => s.Id == denseSong.Id);
        LibrarySongItemViewModel itemSmall = vm.Songs.Single(s => s.Id == smallSong.Id);

        var emittedIds = new List<string>();
        vm.PracticeRequested += (_, entry) => emittedIds.Add(entry.Id);

        for (int round = 0; round < 5; round++)
        {
            emittedIds.Clear();
            Task tDense = vm.PracticeSongAsync(itemDense);
            Task tSmall = vm.PracticeSongAsync(itemSmall);
            await Task.WhenAll(tDense, tSmall);

            Assert.NotEmpty(emittedIds);
            Assert.Equal(itemSmall.Id, emittedIds[^1]);
        }
    }

    [AvaloniaFact]
    public async Task BUG45_LibraryViewModel_RapidSplitPointDrag_CoalescesPersistenceWhenAsyncEnabled()
    {
        string libDir = Path.Combine(_scratchRoot, "bug45_lib");
        var library = new LibraryService(libDir);
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = library.ImportFile(samplePath).Song!;

        using var vm = new LibraryViewModel(library) { UseAsyncBackgroundWork = true };
        vm.SelectedSong = vm.Songs.Single(s => s.Id == song.Id);

        var sw = Stopwatch.StartNew();
        while (!vm.IsSelectedSongHydrated && sw.ElapsedMilliseconds < 2000)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Assert.True(vm.IsSelectedSongHydrated);

        int prefEvents = 0;
        vm.PreferencesUpdated += (_, _, _) => prefEvents++;

        for (int p = 50; p <= 65; p++)
        {
            vm.SplitPoint = p;
        }

        Assert.Equal("F4 (MIDI 65)", vm.SplitPointLabel);

        sw.Restart();
        while ((library.GetById(song.Id)?.SplitPoint ?? 0) != 65 && sw.ElapsedMilliseconds < 2000)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }

        Assert.Equal(65, library.GetById(song.Id)!.SplitPoint);
        Assert.True(prefEvents < 16, $"Expected coalesced split-point persistence, observed {prefEvents} synchronous events.");
    }

    [AvaloniaFact]
    public async Task BUG46_PracticeViewModel_RapidAsyncQuantizeAndDispose_NeverLeaksUnobservedTaskException()
    {
        string dir = Path.Combine(_scratchRoot, "bug46");
        Directory.CreateDirectory(dir);
        var settingsStore = new SettingsStore(dir);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);

        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        engine.LoadSong(song);

        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            using var vm = new PracticeViewModel(engine, settingsStore, settingsStore.Load(), () => { })
            {
                UseAsyncBackgroundWork = true
            };
            vm.SelectedViewMode = vm.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SheetMusic);

            var tasks = new List<Task>(30);
            for (int i = 0; i < 30; i++)
            {
                tasks.Add(vm.RecomputeCurrentScoreAsync());
            }

            await Task.WhenAll(tasks);

            Task tail = vm.RecomputeCurrentScoreAsync();
            vm.Dispose();
            await tail;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [AvaloniaFact]
    public void BUG47_PracticeViewModel_FallSpeed_NaNAndInfinity_ClampsToDefaultOne()
    {
        string dir = Path.Combine(_scratchRoot, "bug47");
        Directory.CreateDirectory(dir);
        var settingsStore = new SettingsStore(dir);
        using var engine = new PracticeEngine(new FakePracticeClock());
        using var vm = new PracticeViewModel(engine, settingsStore, settingsStore.Load(), () => { });

        vm.FallSpeed = double.NaN;
        Assert.Equal(1.0, vm.FallSpeed);
        Assert.Equal("1.00x", vm.FallSpeedText);

        vm.FallSpeed = double.PositiveInfinity;
        Assert.Equal(1.0, vm.FallSpeed);
        Assert.Equal("1.00x", vm.FallSpeedText);
    }

    [AvaloniaFact]
    public void BUG49_MainViewModel_HandleKeyUpDuringActiveCalibration_DoesNotSwallowKeyUp()
    {
        using MainViewModelHarness harness = CreateMainHarness("bug49");
        MainViewModel vm = harness.ViewModel;

        vm.OpenCalibrationCommand.Execute(null);
        vm.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);

        bool handled = vm.HandleKeyUp(Key.Space, isTextInputFocused: false);

        Assert.False(handled);
    }

    [AvaloniaFact]
    public void BUG50_SettingsViewModel_And_PracticeViewModel_OutOfRangeAssign_NeverBroadcastsTransientInvalidValue()
    {
        using MainViewModelHarness harness = CreateMainHarness("bug50");
        MainViewModel vm = harness.ViewModel;

        var observedLatency = new List<decimal?>();
        var observedThreshold = new List<decimal?>();
        vm.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.LatencyOffsetMs))
            {
                observedLatency.Add(vm.Settings.LatencyOffsetMs);
            }
        };
        vm.Practice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PracticeViewModel.SpeedTrainerThreshold))
            {
                observedThreshold.Add(vm.Practice.SpeedTrainerThreshold);
            }
        };

        vm.Settings.LatencyOffsetMs = 9999m;
        observedLatency.Clear();
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(9999m, observedLatency);

        vm.Practice.SpeedTrainerThreshold = 999m;
        observedThreshold.Clear();
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(999m, observedThreshold);
    }

    [Theory]
    [InlineData(Key.Tab, KeyModifiers.Control)]
    [InlineData(Key.Enter, KeyModifiers.Control)]
    [InlineData(Key.Space, KeyModifiers.Control)]
    [InlineData(Key.Tab, KeyModifiers.Alt)]
    [InlineData(Key.Enter, KeyModifiers.Alt)]
    [InlineData(Key.Space, KeyModifiers.Alt)]
    public void BUG53_KeyboardInputRouter_PostRunSummaryOpen_WithCtrlOrAltModifiers_SwallowsTabEnterSpace(
        Key key,
        KeyModifiers modifiers)
    {
        KeyboardRouteResult res = KeyboardInputRouter.RouteKeyDown(
            key,
            modifiers,
            isHelpOverlayOpen: false,
            isTextInputFocused: false,
            isKeyboardPianoEnabled: false,
            isPracticeActive: true,
            isCalibrationOpen: false,
            isPostRunSummaryOpen: true);

        Assert.Equal(KeyboardShortcutAction.None, res.Action);
        Assert.True(res.Handled);
    }

    private MainViewModelHarness CreateMainHarness(string tag)
    {
        string dir = Path.Combine(_scratchRoot, tag);
        var settingsStore = new SettingsStore(Path.Combine(dir, "Settings"));
        var library = new LibraryService(Path.Combine(dir, "Library"));
        var history = new RunHistoryStore(Path.Combine(dir, "History"), library);
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        var deviceManager = new MidiDeviceManager(
            midiIn,
            midiOut,
            settingsStore,
            enableBackgroundPolling: false,
            ownsDevices: false);
        var engine = new PracticeEngine(clock, deviceManager.InputQueue, midiOut, settingsStore.Load(), history, library);
        var vm = new MainViewModel(
            library,
            settingsStore,
            history,
            deviceManager,
            engine,
            clock,
            keyboardMapper: null,
            clickPlayer: NullMetronomeClickPlayer.Instance);
        return new MainViewModelHarness(vm, settingsStore, engine, deviceManager, midiIn, midiOut);
    }

    private static PracticeRunResult MakeRun(string id, string songId, DateTime completedUtc, double accuracy)
        => new(
            Id: id,
            SongId: songId,
            SongTitle: "VM Regression Test",
            CompletedUtc: completedUtc,
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: false,
            LoopStartBar: null,
            LoopEndBar: null,
            TempoPercent: 100,
            AccuracyPercent: accuracy,
            TotalExpectedNotes: 10,
            PerfectCount: 9,
            GoodCount: 0,
            OkCount: 0,
            MissCount: 1,
            WrongNoteCount: 0,
            MaxCombo: 9,
            BarMistakeCounts: new Dictionary<int, int>());

    private sealed class MainViewModelHarness(
        MainViewModel viewModel,
        SettingsStore settingsStore,
        PracticeEngine engine,
        MidiDeviceManager deviceManager,
        FakeMidiInput midiInput,
        FakeMidiOutput midiOutput) : IDisposable
    {
        public MainViewModel ViewModel { get; } = viewModel;
        public SettingsStore SettingsStore { get; } = settingsStore;

        public void Dispose()
        {
            ViewModel.Dispose();
            engine.Dispose();
            deviceManager.Dispose();
            midiInput.Dispose();
            midiOutput.Dispose();
        }
    }
}

[Collection("WinMmSerialHardware")]
public sealed class MainViewModelStartupRegressionTests : IDisposable
{
    private const string DataDirEnvVar = "HANDSFREE_DATA_DIR";

    private readonly string _dataDir;
    private readonly string? _previousDataDir;

    public MainViewModelStartupRegressionTests()
    {
        _dataDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_mvm_startup_reg",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        _previousDataDir = Environment.GetEnvironmentVariable(DataDirEnvVar);
        Environment.SetEnvironmentVariable(DataDirEnvVar, _dataDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DataDirEnvVar, _previousDataDir);
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task BUG48_MainViewModel_CreateForDesktopStartupAndImmediateDispose_NeverThrowsOrLeaksUnobservedExceptions()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            for (int i = 0; i < 15; i++)
            {
                using MainViewModel vm = MainViewModel.CreateForDesktopStartup();
                vm.CompleteDeferredStartupOnUiThread();
            }

            await Task.Delay(100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }
}
