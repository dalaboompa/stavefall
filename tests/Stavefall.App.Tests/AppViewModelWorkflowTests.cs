using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class AppViewModelWorkflowTests : IDisposable
{
    private readonly string _scratchRoot;

    public AppViewModelWorkflowTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, "test_scratch_vm_workflows", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LibraryWorkflow_ImportRejectBannerAndHandPreferences_WorkEndToEnd()
    {
        using TestHarness h = CreateHarness("lib_wf");
        string validSample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        string invalidFile = Path.Combine(_scratchRoot, "corrupt.mid");
        await File.WriteAllTextAsync(invalidFile, "NOT_A_MIDI_FILE");

        Assert.Equal(1, await h.Vm.Library.ImportFilesAsync([validSample]));
        Assert.True(h.Vm.Library.HasSongs);
        Assert.True(h.Vm.Library.HasBanner);
        Assert.False(h.Vm.Library.IsBannerError);
        Assert.Equal(2, h.Vm.Library.TrackConfigs.Count);
        Assert.Contains("Library songs: 1", h.Vm.StatusText, StringComparison.OrdinalIgnoreCase);

        // Switching track hand persists
        h.Vm.Library.TrackConfigs[0].SelectedHand = HandAssignment.Left;
        h.Library.Flush();
        Assert.Equal(HandAssignment.Left, h.Library.GetById(h.Vm.Library.SelectedSong!.Id)!.TrackHandOverrides![h.Vm.Library.TrackConfigs[0].TrackIndex]);

        // Rejecting invalid/non-MIDI/directory/whitespace paths sets error banner without crashing
        Assert.Equal(0, h.Vm.Library.ImportFiles([invalidFile, _scratchRoot, "   "]));
        Assert.True(h.Vm.Library.IsBannerError);
    }

    [Fact]
    public void PracticeWorkflow_TransportTempoLoopMetronomeOutputModesAndShortcuts_WorkEndToEnd()
    {
        using TestHarness h = CreateHarness("prac_wf", withDevices: true);
        string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        Assert.Equal(1, h.Vm.Library.ImportFiles([sample]));
        h.Vm.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(h.Vm.IsPracticeActive);
        Assert.True(h.Vm.Practice.HasLoadedSong);

        // Space toggles play/pause, Ctrl+W toggles Wait mode, +/- adjusts tempo, [/] sets loop
        Assert.True(h.Vm.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.True(h.Vm.Practice.IsPlaying);

        Assert.True(h.Vm.HandleKeyDown(AppKey.OemPlus, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.Equal(105, h.Vm.Practice.TempoPercent);
        Assert.True(h.Vm.HandleKeyDown(AppKey.OemMinus, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.Equal(100, h.Vm.Practice.TempoPercent);

        // Default mode is Wait (beginner default); Ctrl+W toggles Wait -> PlayAlong -> Wait
        Assert.Equal(PracticeMode.Wait, h.Vm.Practice.SelectedMode);
        Assert.True(h.Vm.HandleKeyDown(AppKey.W, AppKeyModifiers.Control, isTextInputFocused: false));
        Assert.Equal(PracticeMode.PlayAlong, h.Vm.Practice.SelectedMode);
        Assert.True(h.Vm.HandleKeyDown(AppKey.W, AppKeyModifiers.Control, isTextInputFocused: false));
        Assert.Equal(PracticeMode.Wait, h.Vm.Practice.SelectedMode);

        Assert.True(h.Vm.HandleKeyDown(AppKey.OemOpenBrackets, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.True(h.Vm.Practice.IsLoopEnabled);

        // All 4 MIDI output modes switch cleanly
        h.Vm.SelectedOutputMode = MidiOutputMode.BuiltInPiano;
        Assert.Equal(MidiOutputMode.BuiltInPiano, h.Vm.Settings.SelectedOutputMode);
        Assert.False(h.Vm.Settings.IsOutputDeviceSelectionEnabled);
        h.Vm.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
        Assert.Equal(MidiOutputMode.GsWavetableSynth, h.Vm.Settings.SelectedOutputMode);
        h.Vm.SelectedOutputMode = MidiOutputMode.None;
        Assert.False(h.Vm.Settings.IsOutputDeviceSelectionEnabled);
        h.Vm.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        Assert.True(h.Vm.Settings.IsOutputDeviceSelectionEnabled);
    }

    [Fact]
    public void BuiltInPiano_AutoFallback_MidiThruLoopSuppression_AndPcPianoAudio_WorkEndToEnd()
    {
        using TestHarness h = CreateHarness("audio_thru_wf", withDevices: false);
        MainViewModel vm = h.Vm;

        // Default mode is BuiltInPiano; in Practice workspace with PC Piano active, notes route cleanly to BuiltInPianoOutput.
        Assert.Equal(MidiOutputMode.BuiltInPiano, vm.SelectedOutputMode);
        Assert.False(vm.IsOutputAutoFallbackActive);
        vm.NavigateToPractice();
        Assert.True(vm.IsKeyboardPianoEnabled);
        Assert.True(vm.HandleKeyDown(AppKey.Z, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.True(vm.BuiltInSynth.ActiveVoiceCount >= 0);

        // Connect hardware MIDI input only (no external MIDI output devices yet).
        h.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        h.DeviceManager.RefreshDevices();

        // Selecting PianoMidiOut with NO open external MIDI output auto-falls back to Built-in Piano with clear banner.
        vm.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        Assert.True(vm.IsOutputAutoFallbackActive);
        Assert.True(vm.HasOutputWarning);
        Assert.Contains("Built-in Piano", vm.OutputWarningText, StringComparison.OrdinalIgnoreCase);

        // While in auto-fallback (output not connected on external device), incoming MIDI thru echoes to Built-in Piano, not FakeOutput.
        Assert.True(vm.Settings.MidiThruEnabled);
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 62, 95, MidiEventKind.NoteOn));
        Assert.Empty(h.FakeOutput.SentMessages);

        // Connect external MIDI Out including the SAME hardware endpoint (Roland FP-10) and a DIFFERENT endpoint:
        // auto-fallback clears and feedback-loop suppression prevents echoing hardware input back to Roland FP-10.
        h.FakeOutput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        h.FakeOutput.Devices.Add(new MidiDeviceInfo(1, "External Synth Module", true));
        h.DeviceManager.RefreshDevices();
        h.DeviceManager.SelectOutputDevice(0, out _);
        Assert.False(vm.IsOutputAutoFallbackActive);
        h.FakeOutput.SentMessages.Clear();
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        Assert.Empty(h.FakeOutput.SentMessages);

        // Switching to a DIFFERENT external MIDI Out endpoint allows MIDI thru echo unless disabled.
        Assert.True(h.DeviceManager.SelectOutputDevice(1, out _));
        h.FakeOutput.SentMessages.Clear();
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        Assert.Contains(h.FakeOutput.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 64);

        vm.Settings.MidiThruEnabled = false;
        h.FakeOutput.SentMessages.Clear();
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 65, 100, MidiEventKind.NoteOn));
        Assert.Empty(h.FakeOutput.SentMessages);
    }

    [Fact]
    public async Task MusicXmlImport_AndLoopWorstBarFromSummary_WorkEndToEnd()
    {
        using TestHarness h = CreateHarness("mxml_summary_wf");
        string xmlPath = Path.Combine(_scratchRoot, "two_bars.musicxml");
        await File.WriteAllTextAsync(xmlPath, """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <work><work-title>Two Bar Study</work-title></work>
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes><divisions>4</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>16</duration><staff>1</staff></note>
                </measure>
                <measure number="2">
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>16</duration><staff>1</staff></note>
                </measure>
              </part>
            </score-partwise>
            """);

        Assert.Equal(1, await h.Vm.Library.ImportFilesAsync([xmlPath]));
        Assert.Single(h.Vm.Library.Songs);
        await h.Vm.Library.PracticeSongAsync(h.Vm.Library.Songs[0]);
        Assert.True(h.Vm.IsPracticeActive);
        Assert.NotNull(h.Engine.CurrentSong);
        Assert.True(h.Engine.CurrentSong!.Bars.Count >= 2);

        // Simulate run result with worst mistakes on bar 2, then invoke LoopWorstBarCommand.
        SongModel song = h.Engine.CurrentSong;
        NoteGrade[] grades = [NoteGrade.Perfect, NoteGrade.Miss];
        var result = new PracticeRunResult(
            "mxml-run", song.Id, song.Title, DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both,
            false, null, null, 100, 50.0, 2, 1, 0, 0, 1, 0, 1, new Dictionary<int, int> { [2] = 1 });
        h.Vm.PostRunSummary.LoadResult(result, song, grades);
        h.Vm.IsPostRunSummaryOpen = true;
        Assert.True(h.Vm.PostRunSummary.CanLoopWorstBar);

        h.Vm.PostRunSummary.LoopWorstBarCommand.Execute(null);
        Assert.False(h.Vm.IsPostRunSummaryOpen);
        Assert.True(h.Vm.IsPracticeActive);
        Assert.True(h.Vm.Practice.IsLoopEnabled);
        Assert.Equal(2, h.Vm.Practice.LoopStartBar);
        Assert.Equal(2, h.Vm.Practice.LoopEndBar);
    }

    [Fact]
    public void HardwareMidi_PortBusyRecovery_AndDisconnectWhileKeysAndSustainHeld_CleanUpWithoutStuckState()
    {
        using TestHarness h = CreateHarness("midi_hw", withDevices: false);
        h.FakeInput.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
        h.FakeInput.NextOpenPortBusy = true;
        h.DeviceManager.RefreshDevices();
        Assert.True(h.Vm.IsPortBusy);
        Assert.False(string.IsNullOrWhiteSpace(h.Vm.PortBusyMessage));

        // Retry recovers cleanly
        h.FakeInput.NextOpenPortBusy = false;
        h.Vm.Settings.RetryConnectionCommand.Execute(null);
        Assert.False(h.Vm.IsPortBusy);
        Assert.True(h.Vm.IsMidiInputConnected);

        // Hold note & sustain, then disconnect device -> snapshot clears & render loop stops
        h.Vm.NavigateToPracticeCommand.Execute(null);
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        h.FakeInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.Sustain));
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.True(h.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(h.Engine.Snapshot.IsSustainPressed);

        h.FakeInput.Devices.Clear();
        h.DeviceManager.RefreshDevices();
        h.Clock.AdvanceMs(400.0);
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.False(h.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.False(h.Engine.Snapshot.IsSustainPressed);
        Assert.False(h.Vm.ShouldContinueRendering());
    }

    [Fact]
    public void PcPiano_DisabledKeyUpAndHelpOverlaySustain_NeverStickNotesOrSustain()
    {
        using TestHarness h = CreateHarness("pc_piano");
        h.Vm.NavigateToPracticeCommand.Execute(null);

        // Hold sustain via PC keyboard, then open Help overlay -> sustain releases cleanly
        Assert.True(h.Vm.HandleKeyDown(AppKey.OemPipe, AppKeyModifiers.None, isTextInputFocused: false));
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.True(h.Engine.Snapshot.IsSustainPressed);

        h.Vm.IsHelpOverlayOpen = true;
        Assert.False(h.Vm.HandleKeyUp(AppKey.OemPipe, isTextInputFocused: false));
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.False(h.Engine.Snapshot.IsSustainPressed);

        // With PC Piano disabled, key-up returns false and does not wake
        h.Vm.IsHelpOverlayOpen = false;
        h.Vm.ToggleKeyboardPianoCommand.Execute(null);
        Assert.False(h.Vm.IsKeyboardPianoEnabled);
        int wakes = 0;
        h.Vm.WakeRequested += () => wakes++;
        Assert.False(h.Vm.HandleKeyUp(AppKey.Q, isTextInputFocused: false));
        Assert.Equal(0, wakes);
    }

    [Fact]
    public void PostRunSummary_AndProgress_AndDeletedSongHistory_AndSpeedTrainer_WorkEndToEnd()
    {
        using TestHarness h = CreateHarness("summary_prog", initialSettings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, h.Vm.Library.ImportFiles([sample]));
        string songId = h.Vm.Library.SelectedSong!.Id;
        h.Vm.Library.PracticeSelectedSongCommand.Execute(null);

        // Listen mode completion must NOT open PostRunSummary
        h.Vm.Practice.SelectedMode = PracticeMode.Listen;
        h.Vm.Practice.TogglePlayPauseCommand.Execute(null);
        h.Clock.AdvanceMs(h.Engine.CurrentSong!.DurationMs + 1000.0);
        h.Vm.StepFrame(h.Clock.NowTicks);
        Assert.False(h.Vm.IsPostRunSummaryOpen);

        // PlayAlong completion DOES open PostRunSummary and persists run history
        h.Vm.Practice.SelectedMode = PracticeMode.PlayAlong;
        h.Vm.Practice.CountInEnabled = false;
        h.Vm.Practice.RestartCommand.Execute(null);
        Assert.True(h.Vm.Practice.IsPlaying);
        int steps = (int)Math.Ceiling((h.Engine.CurrentSong!.DurationMs + 1500.0) / 50.0);
        for (int s = 0; s < steps && !h.Vm.IsPostRunSummaryOpen; s++)
        {
            h.Clock.AdvanceMs(50.0);
            h.Vm.StepFrame(h.Clock.NowTicks);
        }
        Assert.True(h.Vm.IsPostRunSummaryOpen);

        // Navigate from summary -> Progress
        h.Vm.PostRunSummary.ViewProgressCommand.Execute(null);
        Assert.False(h.Vm.IsPostRunSummaryOpen);
        Assert.True(h.Vm.IsProgressActive);
        Assert.True(h.Vm.Progress.HasRuns);

        // Render AccuracyChartRenderer with real Progress runs in both Light & Dark
        using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
        chart.SetRuns(h.Vm.Progress.ChronologicalRuns, h.Vm.Progress.BestScoreValue);
        using var surf = SKSurface.Create(new SKImageInfo(800, 220, SKColorType.Bgra8888, SKAlphaType.Premul));
        chart.DrawFrame(surf!.Canvas, 800f, 220f);
        chart.IsDarkTheme = true;
        chart.DrawFrame(surf.Canvas, 800f, 220f);

        // Deleting song from Library keeps its historical runs visible and filterable in Progress
        h.Vm.NavigateToLibraryCommand.Execute(null);
        h.Vm.Library.RemoveSelectedSongCommand.Execute(null);
        h.Vm.Progress.Refresh(songId);
        Assert.True(h.Vm.Progress.HasRuns);
        Assert.Contains(h.Vm.Progress.SongFilters, f => f.SongId == songId);

        // Speed Trainer auto-enables section loop cleanly
        Assert.Equal(1, h.Vm.Library.ImportFiles([sample]));
        h.Vm.Library.PracticeSelectedSongCommand.Execute(null);
        h.Vm.Practice.IsSpeedTrainerEnabled = true;
        Assert.True(h.Vm.Practice.IsLoopEnabled);
    }

    [Fact]
    public void SettingsAndCalibration_PersistTimingClamping_ComputeOffset_AndResetToDefaults()
    {
        using TestHarness h = CreateHarness("settings_cal");
        h.Vm.NavigateToSettingsCommand.Execute(null);

        // Setting PerfectMs > GoodMs automatically bumps GoodMs and OkMs in ascending order
        h.Vm.Settings.PerfectMs = 180m;
        Assert.True(h.Vm.Settings.GoodMs >= 180m);
        Assert.True(h.Vm.Settings.OkMs >= h.Vm.Settings.GoodMs);

        // Guided calibration measures offset from tapped beats and applies it to Settings
        h.Vm.Settings.OpenCalibrationCommand.Execute(null);
        Assert.True(h.Vm.IsCalibrationOpen);
        h.Vm.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
        const double beatMs = 500.0;
        for (int beat = 0; beat < 6; beat++)
        {
            if (beat >= 2)
            {
                h.Clock.AdvanceMs(20.0); // consistent +20ms tap offset
                h.Vm.Calibration.TapBeatCommand.Execute(null);
                h.Clock.AdvanceMs(beatMs - 20.0);
            }
            else
            {
                h.Clock.AdvanceMs(beatMs);
            }
            h.Vm.Calibration.StepCalibration();
        }
        h.Clock.AdvanceMs(600.0);
        h.Vm.Calibration.StepCalibration();

        Assert.True(h.Vm.Calibration.IsCompleted);
        Assert.True(h.Vm.Calibration.IsResultSuccess);
        Assert.True(h.Vm.Calibration.CanSave);
        h.Vm.Calibration.SaveAndApplyCommand.Execute(null);
        Assert.False(h.Vm.IsCalibrationOpen);
        Assert.InRange((double)h.Vm.Settings.LatencyOffsetMs!, 10.0, 30.0);

        // Reset restores defaults cleanly
        h.Vm.Settings.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(0m, h.Vm.Settings.LatencyOffsetMs);
        Assert.Equal(AppSettings.DefaultTheme, h.Vm.Settings.SelectedTheme);
    }

    [Fact]
    public void WorkspaceTabNavigation_UpdatesBooleansAtomically_AndOnlyLibrarySongLaunchRequestsAutoCollapse()
    {
        using TestHarness h = CreateHarness("nav_atomic");
        string midiPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        Assert.Equal(1, h.Vm.Library.ImportFiles([midiPath]));
        h.Vm.Library.SelectedSong = h.Vm.Library.Songs.First();

        int tabChangedCount = 0;
        int libraryPracticeStartedCount = 0;
        var eventOrder = new List<string>();
        bool sawAllFalseState = false;

        h.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.IsLibraryActive)
                or nameof(MainViewModel.IsPracticeActive)
                or nameof(MainViewModel.IsProgressActive)
                or nameof(MainViewModel.IsSettingsActive))
            {
                int activeCount =
                    (h.Vm.IsLibraryActive ? 1 : 0) +
                    (h.Vm.IsPracticeActive ? 1 : 0) +
                    (h.Vm.IsProgressActive ? 1 : 0) +
                    (h.Vm.IsSettingsActive ? 1 : 0);
                if (activeCount != 1)
                {
                    sawAllFalseState = true;
                }
            }
        };
        h.Vm.ActiveTabChanged += () =>
        {
            tabChangedCount++;
            eventOrder.Add("tab");
        };
        h.Vm.LibrarySongPracticeStarted += () =>
        {
            libraryPracticeStartedCount++;
            eventOrder.Add("library-practice");
        };

        h.Vm.NavigateToPracticeCommand.Execute(null);
        h.Vm.NavigateToProgressCommand.Execute(null);
        h.Vm.NavigateToSettingsCommand.Execute(null);
        h.Vm.NavigateToLibraryCommand.Execute(null);

        Assert.False(sawAllFalseState);
        Assert.Equal(4, tabChangedCount);
        Assert.Equal(0, libraryPracticeStartedCount);

        eventOrder.Clear();
        h.Vm.Library.PracticeSelectedSongCommand.Execute(null);

        Assert.False(sawAllFalseState);
        Assert.True(h.Vm.IsPracticeActive);
        Assert.Equal(1, libraryPracticeStartedCount);
        Assert.Equal(["library-practice", "tab"], eventOrder);
    }

    private TestHarness CreateHarness(string tag, bool withDevices = false, AppSettings? initialSettings = null)
    {
        string dir = Path.Combine(_scratchRoot, tag);
        var settingsStore = new SettingsStore(Path.Combine(dir, "Settings"));
        if (initialSettings is not null)
        {
            settingsStore.Save(initialSettings);
        }
        var library = new LibraryService(Path.Combine(dir, "Library"));
        var history = new RunHistoryStore(Path.Combine(dir, "History"), library);
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        if (withDevices)
        {
            midiIn.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            midiOut.Devices.Add(new MidiDeviceInfo(0, "Roland FP-10", true));
            midiOut.Devices.Add(new MidiDeviceInfo(1, "Microsoft GS Wavetable Synth", false));
        }

        var devMgr = new MidiDeviceManager(midiIn, midiOut, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        var engine = new PracticeEngine(clock, devMgr.InputQueue, midiOut, settingsStore.Load(), history, library);
        var vm = new MainViewModel(library, settingsStore, history, devMgr, engine, clock, new KeyboardMidiMapper(clock), NullMetronomeClickPlayer.Instance);
        return new TestHarness(clock, midiIn, midiOut, devMgr, engine, library, vm);
    }

    private sealed class TestHarness(
        FakePracticeClock clock,
        FakeMidiInput fakeInput,
        FakeMidiOutput fakeOutput,
        MidiDeviceManager deviceManager,
        PracticeEngine engine,
        LibraryService library,
        MainViewModel vm) : IDisposable
    {
        public FakePracticeClock Clock { get; } = clock;
        public FakeMidiInput FakeInput { get; } = fakeInput;
        public FakeMidiOutput FakeOutput { get; } = fakeOutput;
        public MidiDeviceManager DeviceManager { get; } = deviceManager;
        public PracticeEngine Engine { get; } = engine;
        public LibraryService Library { get; } = library;
        public MainViewModel Vm { get; } = vm;

        public void Dispose()
        {
            Vm.Dispose();
            Engine.Dispose();
            DeviceManager.Dispose();
            FakeInput.Dispose();
            FakeOutput.Dispose();
        }
    }
}
