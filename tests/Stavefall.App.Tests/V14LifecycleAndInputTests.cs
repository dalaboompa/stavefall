using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Windows.System;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed partial class V14LifecycleAndInputTests : IDisposable
{
    private readonly string _scratchRoot;

    public V14LifecycleAndInputTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_v14_lifecycle_input",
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

    [Fact]
    public void WinUiKeyMapper_ToAppKey_MapsStandardAndOemKeys_AndReturnsNoneForImeProcessKey()
    {
        Assert.Equal(AppKey.Space, WinUiKeyMapper.ToAppKey(VirtualKey.Space));
        Assert.Equal(AppKey.Enter, WinUiKeyMapper.ToAppKey(VirtualKey.Enter));
        Assert.Equal(AppKey.Escape, WinUiKeyMapper.ToAppKey(VirtualKey.Escape));
        Assert.Equal(AppKey.F1, WinUiKeyMapper.ToAppKey(VirtualKey.F1));
        Assert.Equal(AppKey.PageUp, WinUiKeyMapper.ToAppKey(VirtualKey.PageUp));
        Assert.Equal(AppKey.PageDown, WinUiKeyMapper.ToAppKey(VirtualKey.PageDown));
        Assert.Equal(AppKey.OemPlus, WinUiKeyMapper.ToAppKey((VirtualKey)0xBB));
        Assert.Equal(AppKey.OemMinus, WinUiKeyMapper.ToAppKey((VirtualKey)0xBD));
        Assert.Equal(AppKey.OemOpenBrackets, WinUiKeyMapper.ToAppKey((VirtualKey)0xDB));
        Assert.Equal(AppKey.OemCloseBrackets, WinUiKeyMapper.ToAppKey((VirtualKey)0xDD));
        Assert.Equal(AppKey.OemSemicolon, WinUiKeyMapper.ToAppKey((VirtualKey)0xBA));
        Assert.Equal(AppKey.OemQuestion, WinUiKeyMapper.ToAppKey((VirtualKey)0xBF));
        Assert.Equal(AppKey.OemPipe, WinUiKeyMapper.ToAppKey((VirtualKey)0xDC));
        Assert.Equal(AppKey.OemBackslash, WinUiKeyMapper.ToAppKey((VirtualKey)0xE2));
        Assert.Equal(AppKey.D0, WinUiKeyMapper.ToAppKey(VirtualKey.Number0));
        Assert.Equal(AppKey.D9, WinUiKeyMapper.ToAppKey(VirtualKey.Number9));
        Assert.Equal(AppKey.A, WinUiKeyMapper.ToAppKey(VirtualKey.A));
        Assert.Equal(AppKey.Z, WinUiKeyMapper.ToAppKey(VirtualKey.Z));

        // VK_PROCESSKEY (0xE5) emitted by zh-CN / ja-JP / ko-KR IMEs maps to AppKey.None
        // so MainWindow must check Win32 scan-code physical keys before bailing out.
        Assert.Equal(AppKey.None, WinUiKeyMapper.ToAppKey((VirtualKey)0xE5));
        Assert.Equal(AppKey.None, WinUiKeyMapper.ToAppKey((VirtualKey)0xC0));
    }

    [Fact]
    public void PhysicalScanCodes_RouteInternationalAndCjkImeKeysWhenLogicalAppKeyIsNone()
    {
        // German Ö (0x27 -> Semicolon), French ! (0x35 -> Slash), UK # (0x2B -> Backslash).
        Assert.Equal(AppPhysicalKey.Semicolon, Win32ScanCodeMapper.FromScanCode(0x27, isExtendedKey: false));
        Assert.Equal(AppPhysicalKey.Slash, Win32ScanCodeMapper.FromScanCode(0x35, isExtendedKey: false));
        Assert.Equal(AppPhysicalKey.Backslash, Win32ScanCodeMapper.FromScanCode(0x2B, isExtendedKey: false));
        Assert.Equal(AppPhysicalKey.None, Win32ScanCodeMapper.FromScanCode(0x35, isExtendedKey: true));

        using MainHarness h = CreateHarness("ime_physical");
        h.ViewModel.IsKeyboardPianoEnabled = true;
        h.ViewModel.NavigateToPracticeCommand.Execute(null);

        // Verify all 34 physical PC piano keys route on BOTH KeyDown and KeyUp when logical key == AppKey.None (CJK IME).
        AppPhysicalKey[] all34PhysicalPianoKeys =
        [
            AppPhysicalKey.Z, AppPhysicalKey.S, AppPhysicalKey.X, AppPhysicalKey.D, AppPhysicalKey.C,
            AppPhysicalKey.V, AppPhysicalKey.G, AppPhysicalKey.B, AppPhysicalKey.H, AppPhysicalKey.N,
            AppPhysicalKey.J, AppPhysicalKey.M, AppPhysicalKey.Comma, AppPhysicalKey.L, AppPhysicalKey.Period,
            AppPhysicalKey.Semicolon, AppPhysicalKey.Slash,
            AppPhysicalKey.Q, AppPhysicalKey.Digit2, AppPhysicalKey.W, AppPhysicalKey.Digit3, AppPhysicalKey.E,
            AppPhysicalKey.R, AppPhysicalKey.Digit5, AppPhysicalKey.T, AppPhysicalKey.Digit6, AppPhysicalKey.Y,
            AppPhysicalKey.Digit7, AppPhysicalKey.U, AppPhysicalKey.I, AppPhysicalKey.Digit9, AppPhysicalKey.O,
            AppPhysicalKey.Digit0, AppPhysicalKey.P
        ];
        Assert.Equal(34, all34PhysicalPianoKeys.Length);

        foreach (AppPhysicalKey physical in all34PhysicalPianoKeys)
        {
            Assert.True(
                h.ViewModel.HandleKeyDown(AppKey.None, AppKeyModifiers.None, isTextInputFocused: false, physical),
                $"Expected physical key {physical} to handle KeyDown under AppKey.None.");
            Assert.True(
                h.ViewModel.HandleKeyUp(AppKey.None, isTextInputFocused: false, physical),
                $"Expected physical key {physical} to handle KeyUp under AppKey.None.");
        }

        // UK # / physical Backslash sustains and releases under AppKey.None.
        KeyboardRouteResult ukSustainDown = KeyboardInputRouter.RouteKeyDown(
            AppKey.None, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.Backslash);
        Assert.Equal(KeyboardShortcutAction.SustainHold, ukSustainDown.Action);
        Assert.True(ukSustainDown.Handled);

        KeyboardRouteResult ukSustainUp = KeyboardInputRouter.RouteKeyUp(
            AppKey.None, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            physicalKey: AppPhysicalKey.Backslash);
        Assert.Equal(KeyboardShortcutAction.SustainHold, ukSustainUp.Action);
        Assert.True(ukSustainUp.Handled);
    }

    [Fact]
    public void KeyboardInputRouter_PageUpAndPageDown_DoNotHijackFocusedSlider()
    {
        KeyboardRouteResult sliderUp = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageUp, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            isSliderFocused: true);
        KeyboardRouteResult sliderDown = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageDown, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            isSliderFocused: true);

        Assert.False(sliderUp.Handled);
        Assert.Equal(KeyboardShortcutAction.None, sliderUp.Action);
        Assert.False(sliderDown.Handled);
        Assert.Equal(KeyboardShortcutAction.None, sliderDown.Action);

        KeyboardRouteResult normalUp = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageUp, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            isSliderFocused: false);
        KeyboardRouteResult normalDown = KeyboardInputRouter.RouteKeyDown(
            AppKey.PageDown, AppKeyModifiers.None,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            isSliderFocused: false);

        Assert.True(normalUp.Handled);
        Assert.Equal(KeyboardShortcutAction.OctaveUp, normalUp.Action);
        Assert.True(normalDown.Handled);
        Assert.Equal(KeyboardShortcutAction.OctaveDown, normalDown.Action);
    }

    [Fact]
    public void MainViewModel_StepFrame_GuardsSynchronousReentrantWakeWithoutCrashingOrDoubleStepping()
    {
        using MainHarness h = CreateHarness("stepframe_reentrancy");
        SongModel song = CreateTwoBarTestSong("reentrancy-song");
        h.ViewModel.Settings.SelectedPlayModeStartReadiness = PlayModeStartReadiness.Countdown;
        h.ViewModel.Settings.PlayModeCountdownSeconds = 0;
        h.ViewModel.Practice.LoadSong(song, null, null);
        h.ViewModel.Practice.MetronomeEnabled = true;
        h.ViewModel.Practice.CountInEnabled = false;
        h.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        h.ViewModel.Practice.TogglePlayPause();

        int wakeCalls = 0;
        int engineUpdatesObserved = 0;
        h.ViewModel.WakeRequested += () =>
        {
            wakeCalls++;
            if (wakeCalls <= 3)
            {
                // Simulate a synchronous re-entrant StepFrame() triggered from WakeRequested.
                h.ViewModel.StepFrame(h.Clock.NowTicks);
            }
        };
        h.Engine.MetronomeBeat += _ => engineUpdatesObserved++;

        // Enqueue a simultaneous NoteOn right on beat 1 while metronome beat fires inside Engine.Update().
        h.DeviceManager.InputQueue.Enqueue(new MidiInputEvent(h.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        h.Clock.AdvanceMs(20.0);
        h.ViewModel.StepFrame(h.Clock.NowTicks);

        // Advance across beat boundary to fire metronome beat -> RequestWake() deferred until StepFrame finishes.
        h.Clock.AdvanceMs(500.0);
        h.ViewModel.StepFrame(h.Clock.NowTicks);

        Assert.True(engineUpdatesObserved >= 1);
        Assert.True(wakeCalls >= 1);
        Assert.Equal(PracticeState.Playing, h.Engine.Snapshot.State);
    }

    [Fact]
    public void MainViewModel_MidiThruDisableAndInputDisconnect_SilenceHeldNotesAndSustain()
    {
        using MainHarness h = CreateHarness("midi_thru_panic");
        h.MidiInput.Devices.Add(new MidiDeviceInfo(0, "USB MIDI Controller", false));
        h.MidiOutput.Devices.Add(new MidiDeviceInfo(0, "External Tone Module", false));
        h.DeviceManager.RefreshDevices();
        h.DeviceManager.SetOutputMode(MidiOutputMode.PianoMidiOut);
        Assert.True(h.DeviceManager.SelectInputDevice(0, out _));
        Assert.True(h.DeviceManager.SelectOutputDevice(0, out _));

        // Play a note + sustain via hardware MIDI input -> forwarded via MIDI-Thru.
        h.MidiInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        h.MidiInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0xB0, MidiInputEvent.SustainControllerNumber, 127, MidiEventKind.ControlChange));
        Assert.Contains(h.MidiOutput.SentMessages, static m => m.Kind == "NoteOn" && m.Data1 == 60);

        int allNotesOffBeforeToggle = h.MidiOutput.SendAllNotesOffCount;
        int cc64OffBeforeToggle = h.MidiOutput.SentMessages.Count(static m => m.Kind == "CC" && m.Data1 == MidiInputEvent.SustainControllerNumber && m.Data2 == 0);

        // Toggling MIDI-Thru off must immediately panic/release CC64=0 + AllNotesOff.
        h.ViewModel.Settings.MidiThruEnabled = false;
        Assert.True(h.MidiOutput.SendAllNotesOffCount > allNotesOffBeforeToggle);
        Assert.True(h.MidiOutput.SentMessages.Count(static m => m.Kind == "CC" && m.Data1 == MidiInputEvent.SustainControllerNumber && m.Data2 == 0) > cc64OffBeforeToggle);

        // Re-enable MIDI-Thru, hold a note, then disconnect input -> OutputSilenceRequested must silence held notes/sustain.
        h.ViewModel.Settings.MidiThruEnabled = true;
        h.MidiInput.Emit(new MidiInputEvent(h.Clock.NowTicks, 0x90, 64, 96, MidiEventKind.NoteOn));
        int allNotesOffBeforeDisconnect = h.MidiOutput.SendAllNotesOffCount;
        int cc64OffBeforeDisconnect = h.MidiOutput.SentMessages.Count(static m => m.Kind == "CC" && m.Data1 == MidiInputEvent.SustainControllerNumber && m.Data2 == 0);

        h.DeviceManager.DisconnectInput();
        Assert.True(h.MidiOutput.SendAllNotesOffCount > allNotesOffBeforeDisconnect);
        Assert.True(h.MidiOutput.SentMessages.Count(static m => m.Kind == "CC" && m.Data1 == MidiInputEvent.SustainControllerNumber && m.Data2 == 0) > cc64OffBeforeDisconnect);
    }

    [Fact]
    public void MainViewModel_UiScale_FollowsExplicitTextSizeAndLiveSystemTextScale()
    {
        IAppThemeService previousTheme = UiPlatformServices.ThemeService;
        var fakeTheme = new FakeAppThemeService { SystemTextScaleFactor = 1.0 };
        UiPlatformServices.ThemeService = fakeTheme;
        try
        {
            using MainHarness h = CreateHarness("uiscale");
            Assert.Equal(1.0, h.ViewModel.UiScale, precision: 3);

            // Explicit text scale setting updates MainViewModel.UiScale immediately.
            h.ViewModel.Settings.SelectedTextSize = h.ViewModel.Settings.TextSizeOptions.First(static o => o.Percent == 150);
            Assert.Equal(1.5, h.ViewModel.UiScale, precision: 3);

            // Switching back to Follow Windows (0%) responds to live SystemTextScaleFactor notifications.
            h.ViewModel.Settings.SelectedTextSize = h.ViewModel.Settings.TextSizeOptions.First(static o => o.Percent == 0);
            fakeTheme.SystemTextScaleFactor = 1.75;
            h.ViewModel.OnSystemTextScaleChanged(1.75);
            Assert.Equal(1.75, h.ViewModel.UiScale, precision: 3);
        }
        finally
        {
            UiPlatformServices.ThemeService = previousTheme;
        }
    }

    [Fact]
    public void ProgramAndApp_SingleInstanceKeyAndCliExtraction_AndPlatformHardening_WorkAsSpecified()
    {
        // AUD-P0-09: Default instance key vs isolated canonical STAVEFALL_DATA_DIR keys.
        Assert.Equal("Stavefall.MainInstance", Program.BuildInstanceKey(null));
        Assert.Equal("Stavefall.MainInstance", Program.BuildInstanceKey("   "));

        string dirA = Path.Combine(_scratchRoot, "DataA");
        string dirAWithSlash = dirA + Path.DirectorySeparatorChar;
        string dirB = Path.Combine(_scratchRoot, "DataB");
        string keyA1 = Program.BuildInstanceKey(dirA);
        string keyA2 = Program.BuildInstanceKey(dirAWithSlash.ToLowerInvariant());
        string keyB = Program.BuildInstanceKey(dirB);
        Assert.StartsWith("Stavefall.DataDir.", keyA1, StringComparison.Ordinal);
        Assert.Equal(keyA1, keyA2);
        Assert.NotEqual(keyA1, keyB);

        // CLI / redirected file extraction handles quoted spaces, executable prefix, flags, and unsupported files.
        Assert.Equal(@"C:\My Songs\prelude.mid", global::Stavefall.App.App.TryExtractSupportedSongPathFromCommandLine(@"""C:\My Songs\prelude.mid"""));
        Assert.Equal(@"C:\My Songs\prelude.mid", global::Stavefall.App.App.TryExtractSupportedSongPathFromCommandLine(@"Stavefall.exe ""C:\My Songs\prelude.mid"""));
        Assert.Equal(@"C:\My Songs\piece.musicxml", global::Stavefall.App.App.TryExtractSupportedSongPathFromCommandLine(@"--verbose ""C:\My Songs\piece.musicxml"""));
        Assert.Equal(@"C:\My Songs\etude.mxl", global::Stavefall.App.App.TryExtractSupportedSongPathFromCommandLine(@"C:\My Songs\etude.mxl"));
        Assert.Null(global::Stavefall.App.App.TryExtractSupportedSongPathFromCommandLine(@"--flag C:\My Songs\readme.txt"));

        // V14-REG-02: Activation redirect handles success, COM/InvalidOperation/unexpected faults (no uncaught AggregateException), and timeouts cleanly.
        Assert.True(Program.WaitForActivationRedirect(static () => Task.CompletedTask, TimeSpan.FromSeconds(1)));
        Assert.False(Program.WaitForActivationRedirect(static () => Task.FromException(Marshal.GetExceptionForHR(unchecked((int)0x800706BA))!), TimeSpan.FromSeconds(1)));
        Assert.False(Program.WaitForActivationRedirect(static () => Task.FromException(new InvalidOperationException("Primary instance exiting")), TimeSpan.FromSeconds(1)));
        Assert.False(Program.WaitForActivationRedirect(static () => Task.FromException(new IOException("Unexpected redirect failure")), TimeSpan.FromSeconds(1)));
        var delayedFault = new TaskCompletionSource();
        Assert.True(Program.WaitForActivationRedirect(() => delayedFault.Task, TimeSpan.FromMilliseconds(20)));
        delayedFault.SetException(new InvalidOperationException("Late redirect failure after timeout"));

        // AUD-P2-03: PackagedStoragePaths honors STAVEFALL_DATA_DIR override instead of redirecting to MSIX LocalCache.
        string customLogs = Path.Combine(_scratchRoot, "custom_logs");
        string? resolvedWithEnv = PackagedStoragePaths.ResolveOpenLogFolderPath(
            fallbackLogDirectory: customLogs,
            packageFamilyNameProvider: static () => "Stavefall.TestPackage_1234",
            localAppDataOverride: _scratchRoot,
            directoryExistsOverride: static _ => true,
            dataDirEnvOverride: _scratchRoot);
        Assert.Equal(customLogs, resolvedWithEnv);

        // AUD-P2-05: Win32WindowSubclass filters WM_SETTINGCHANGE areas.
        Assert.True(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange(null));
        Assert.True(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("ImmersiveColorSet"));
        Assert.True(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("HighContrast"));
        Assert.True(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("VisualEffects"));
        Assert.True(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("Accessibility"));
        Assert.False(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("Environment"));
        Assert.False(Win32WindowSubclass.IsThemeOrAccessibilitySettingChange("intl"));

        // AUD-P2-03: Verify every DllImport on Win32WindowSubclass & PackagedStoragePaths pins System32 DLL search path.
        foreach (Type platformType in new[] { typeof(Win32WindowSubclass), typeof(PackagedStoragePaths) })
        {
            MethodInfo[] pinvokes = platformType
                .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(static m => m.GetCustomAttribute<DllImportAttribute>() is not null)
                .ToArray();
            Assert.NotEmpty(pinvokes);
            foreach (MethodInfo method in pinvokes)
            {
                DefaultDllImportSearchPathsAttribute? attr = method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
                Assert.NotNull(attr);
                Assert.Equal(DllImportSearchPath.System32, attr!.Paths);
            }
        }
    }

    [Fact]
    public async Task ProgressViewModel_MistakeHotspots_ModeFilters_Callbacks_AndDeletedSongFallback()
    {
        string libDir = Path.Combine(_scratchRoot, "prog_lib");
        string histDir = Path.Combine(_scratchRoot, "prog_hist");
        var library = new LibraryService(libDir);
        string sampleA = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        string sampleB = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel songA = library.ImportFile(sampleA).Song!;
        SongModel songB = library.ImportFile(sampleB).Song!;

        var history = new RunHistoryStore(histDir, library);
        DateTime baseUtc = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        history.RecordRun(MakeRun("r1", songA.Id, baseUtc, 80.0, PracticeMode.PlayAlong, isLoop: false, new Dictionary<int, int> { [3] = 4, [1] = 2 }));
        history.RecordRun(MakeRun("r2", songA.Id, baseUtc.AddMinutes(5), 90.0, PracticeMode.Wait, isLoop: false, new Dictionary<int, int> { [3] = 3, [2] = 5 }));
        history.RecordRun(MakeRun("r3", songA.Id, baseUtc.AddMinutes(10), 85.0, PracticeMode.PlayAlong, isLoop: true, new Dictionary<int, int> { [4] = 6 }));

        string? practicedSongId = null;
        int practicedBar = -1;
        bool wentToLibrary = false;
        using var vm = new ProgressViewModel(
            history,
            library,
            onPracticeHotspotBar: (sid, bar) => (practicedSongId, practicedBar) = (sid, bar),
            onNavigateToLibrary: () => wentToLibrary = true);
        vm.Refresh();

        // All runs: Bar 3 has 7 mistakes (4+3), Bar 4 has 6, Bar 2 has 5, Bar 1 has 2.
        Assert.Equal(4, vm.ModeFilterOptions.Count);
        Assert.True(vm.HasMistakeHotspots);
        Assert.Equal(4, vm.MistakeHotspots.Count);
        Assert.Equal(3, vm.MistakeHotspots[0].BarNumber);
        Assert.Equal(7, vm.MistakeHotspots[0].MistakeCount);
        Assert.Equal(4, vm.MistakeHotspots[1].BarNumber);

        // Mode filter 1 = Play Along (r1 + r3 -> 2 runs; Bar 4=6, Bar 3=4, Bar 1=2).
        vm.SelectedModeFilterIndex = 1;
        Assert.Equal(2, vm.RunHistoryItems.Count);
        Assert.Equal(4, vm.MistakeHotspots[0].BarNumber);

        // Mode filter 2 = Wait Mode (r2 -> 1 run; Bar 2=5, Bar 3=3).
        vm.SelectedModeFilterIndex = 2;
        Assert.Single(vm.RunHistoryItems);
        Assert.Equal(2, vm.MistakeHotspots[0].BarNumber);

        // Mode filter 3 = Full Song (r1 + r2 -> 2 non-loop runs).
        vm.SelectedModeFilterIndex = 3;
        Assert.Equal(2, vm.RunHistoryItems.Count);

        // Reset to All, invoke hotspot & GoToLibrary commands.
        vm.SelectedModeFilterIndex = 0;
        vm.SelectSong(songA.Id);
        vm.PracticeHotspotBarCommand.Execute(3);
        Assert.Equal(songA.Id, practicedSongId);
        Assert.Equal(3, practicedBar);

        vm.GoToLibraryCommand.Execute(null);
        Assert.True(wentToLibrary);

        // MS-10: Selecting a 0-run song that gets deleted must fall back to "All Songs" (showing all 3 runs, NOT 0).
        vm.SelectSong(songB.Id);
        Assert.Equal(songB.Id, vm.SelectedSongFilter?.SongId);
        Assert.Equal("0", vm.TotalRunsText);

        Assert.True(library.Remove(songB.Id));
        vm.UseAsyncBackgroundWork = true;
        await vm.SelectSongAsync(songB.Id);

        Assert.NotNull(vm.SelectedSongFilter);
        Assert.Null(vm.SelectedSongFilter!.SongId);
        Assert.Equal("3", vm.TotalRunsText);
        Assert.Equal(3, vm.RunHistoryItems.Count);
    }

    [Fact]
    public void PostRunSummaryViewModel_WorstBarNumber_MatchesTopMistakeBar()
    {
        SongModel song = CreateTwoBarTestSong("worst-bar-song");
        // Bar 1 has 1 note (Miss -> 0% accuracy, 1 mistake).
        // Bar 2 has 4 notes (1 Perfect + 3 Misses -> 25% accuracy, 3 mistakes).
        NoteGrade[] grades = [NoteGrade.Miss, NoteGrade.Perfect, NoteGrade.Miss, NoteGrade.Miss, NoteGrade.Miss];
        PracticeRunResult run = MakeRun(
            "run-worst",
            song.Id,
            DateTime.UtcNow,
            20.0,
            PracticeMode.PlayAlong,
            isLoop: false,
            new Dictionary<int, int> { [1] = 1, [2] = 3 });

        var summary = new PostRunSummaryViewModel(() => { }, _ => { }, () => { }, () => { });
        summary.LoadResult(run, song, grades);

        Assert.True(summary.HasMistakeBars);
        Assert.Equal(2, summary.TopMistakeBars[0].BarNumber);
        Assert.Equal(2, summary.WorstBarNumber);
        Assert.True(summary.CanLoopWorstBar);
    }

    [Fact]
    public async Task PracticeViewModel_AutoFingering_KeepAsAnchorsPreservesOriginalMusicXmlAnchorsAcrossReruns()
    {
        using MainHarness h = CreateHarness("mxml_anchors");
        // Build a right-hand song with 8 ascending notes where ONLY notes 0 and 1 have original MusicXML fingerings.
        var notes = new List<SongNote>(8);
        int[] pitches = [60, 62, 64, 65, 67, 69, 71, 72];
        for (int i = 0; i < pitches.Length; i++)
        {
            notes.Add(new SongNote(i, 0, 0, pitches[i], 90, i * 480L, 440L, i * 500.0, 450.0, HandAssignment.Right));
        }
        var originalMusicXml = new Dictionary<int, byte> { [0] = 2, [1] = 3 };
        var song = new SongModel(
            Id: "mxml-anchor-song",
            Title: "Anchor Preservation Test",
            FilePath: Path.Combine(_scratchRoot, "anchor.musicxml"),
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 8 * 480L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano RH", notes.Count, 0, 66.0, 60, 72, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ])
        {
            NoteFingerings = originalMusicXml
        };

        h.ViewModel.Practice.LoadSong(song, null, null);

        // First auto-fingering run fills notes 2..7 while keeping original anchors 0 & 1.
        AutoFingeringDialogViewModel? dlg1 = h.ViewModel.Practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlg1);
        Assert.Equal(0, dlg1!.SelectedExistingPolicyIndex); // KeepAsAnchors default for untouched MusicXML
        AutoFingeringResult? res1 = await dlg1.ExecuteAsync();
        Assert.NotNull(res1);
        Assert.Equal(2, res1!.AnchoredNoteCount);
        Assert.Equal(8, res1.Fingerings.Count);
        await h.ViewModel.Practice.ApplyAutoFingeringResultAsync(res1);

        // Second auto-fingering run switching back to KeepAsAnchors MUST anchor ONLY original MusicXML notes (2),
        // NOT all 8 previously auto-generated notes!
        AutoFingeringDialogViewModel? dlg2 = h.ViewModel.Practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlg2);
        dlg2!.SelectedExistingPolicyIndex = 0; // KeepAsAnchors
        dlg2.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg2.HandSizeOptions, HandSize.XXL);
        AutoFingeringResult? res2 = await dlg2.ExecuteAsync();
        Assert.NotNull(res2);
        Assert.Equal(2, res2!.AnchoredNoteCount);
        Assert.Equal((byte)2, res2.Fingerings[0]);
        Assert.Equal((byte)3, res2.Fingerings[1]);
    }

    [Fact]
    public async Task RemoveSelectedSong_UnloadsActivePracticeSong_AndLibraryDisposeFlushesPendingSplitPoint()
    {
        using MainHarness h = CreateHarness("remove_and_split_flush");
        string sample = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongImportResult imported = h.Library.ImportFile(sample);
        Assert.True(imported.IsSuccess);
        h.ViewModel.Library.RefreshSongs();

        // Open the imported song in Practice.
        h.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(h.ViewModel.IsPracticeActive);
        Assert.True(h.ViewModel.Practice.HasLoadedSong);
        Assert.NotNull(h.Engine.CurrentSong);

        // Practice GoToLibraryCommand navigates back to Library.
        h.ViewModel.Practice.GoToLibraryCommand.Execute(null);
        Assert.True(h.ViewModel.IsLibraryActive);

        // Removing the active song in Library cleanly unloads Practice, stops playback, and blocks restarting the deleted song.
        h.ViewModel.Library.RemoveSelectedSongCommand.Execute(null);
        Assert.False(h.ViewModel.Practice.HasLoadedSong);
        Assert.False(h.ViewModel.Practice.CanRunAutoFingering);
        Assert.Null(h.ViewModel.Practice.CurrentQuantizedScore);
        Assert.Equal(PracticeState.Stopped, h.Engine.Snapshot.State);
        h.ViewModel.Practice.TogglePlayPause();
        Assert.Equal(PracticeState.Stopped, h.Engine.Snapshot.State);

        // MS-11: Re-import a single-track song, change split point with async debounce enabled, then Dispose immediately.
        SongImportResult imported2 = h.Library.ImportFile(sample);
        Assert.True(imported2.IsSuccess);
        string songId2 = imported2.Song!.Id;

        using (var libVm = new LibraryViewModel(h.Library) { UseAsyncBackgroundWork = true })
        {
            await libVm.HydrateSelectedSongAsync();
            Assert.True(libVm.UsesPitchSplit);
            libVm.SplitPoint = 67; // G4, queued behind 250ms debounce
            // Dispose immediately without waiting 250ms -> must flush pending split point BEFORE canceling CTS!
        }

        LibraryEntry? persisted = h.Library.GetById(songId2);
        Assert.NotNull(persisted);
        Assert.Equal(67, persisted!.SplitPoint);
    }

    [Fact]
    public void SettingsViewModel_Volumes_NotConnectedSentinel_AndHexCaretPreservation()
    {
        using MainHarness h = CreateHarness("settings_v14");
        h.MidiInput.Devices.Add(new MidiDeviceInfo(0, "Digital Piano A", false));
        h.MidiInput.Devices.Add(new MidiDeviceInfo(1, "Digital Piano B", false));
        h.MidiInput.NextOpenError = "Simulated disconnected startup";
        h.DeviceManager.RefreshDevices();
        h.DeviceManager.DisconnectInput();

        // AUD-P1-11: With disconnected devices present, ComboBox must show "Not connected" sentinel instead of pre-selecting device 0.
        Assert.True(h.ViewModel.Settings.InputDeviceOptions.Count >= 3);
        Assert.True(h.ViewModel.Settings.InputDeviceOptions[0].IsPlaceholder);
        Assert.Equal(-1, h.ViewModel.Settings.InputDeviceOptions[0].DeviceIndex);
        Assert.Equal(h.ViewModel.Settings.InputDeviceOptions[0], h.ViewModel.Settings.SelectedInputDevice);

        // Audio volume sliders propagate live to BuiltInPianoSynth and reset cleanly on ResetSettingsToDefaults.
        h.ViewModel.Settings.PianoVolumePercent = 40.0;
        Assert.Equal(0.40f, h.ViewModel.BuiltInSynth.MasterVolume, precision: 3);
        h.ViewModel.Settings.MetronomeVolumePercent = 30.0;
        Assert.Equal(30.0, h.ViewModel.Settings.MetronomeVolumePercent, precision: 2);

        h.ViewModel.ResetSettingsToDefaults();
        Assert.Equal(85.0, h.ViewModel.Settings.PianoVolumePercent, precision: 2);
        Assert.Equal(75.0, h.ViewModel.Settings.MetronomeVolumePercent, precision: 2);
        Assert.Equal(0.85f, h.ViewModel.BuiltInSynth.MasterVolume, precision: 3);

        // MS-13: Typing lowercase hex persists normalized uppercase hex WITHOUT rewriting RightHandColor mid-type.
        h.ViewModel.Settings.RightHandColor = "#1a2b3c";
        Assert.Equal("#1a2b3c", h.ViewModel.Settings.RightHandColor);
        Assert.Equal("#1A2B3C", h.ViewModel.Settings.RightHandPreviewHex);
        Assert.Equal("#1A2B3C", h.SettingsStore.Load().RightHandColor);

        // Explicit lost-focus normalization uppercases the live text.
        h.ViewModel.Settings.NormalizeHexInputs();
        Assert.Equal("#1A2B3C", h.ViewModel.Settings.RightHandColor);
    }

    [Fact]
    public void CalibrationLocalization_AndMainShellBanners_ExposeExpectedV14Contract()
    {
        try
        {
            using MainHarness h = CreateHarness("cal_and_banners");

            LocalizationService.Instance.ApplyLanguage("en-US");
            h.ViewModel.Calibration.RefreshLocalizedStrings();
            string enPhase = h.ViewModel.Calibration.PhaseText;
            string enStart = h.ViewModel.Calibration.StartButtonText;

            LocalizationService.Instance.ApplyLanguage("fr-FR");
            h.ViewModel.Calibration.RefreshLocalizedStrings();
            Assert.NotEqual(enPhase, h.ViewModel.Calibration.PhaseText);
            Assert.NotEqual(enStart, h.ViewModel.Calibration.StartButtonText);

            LocalizationService.Instance.ApplyLanguage("ar-SA");
            h.ViewModel.Calibration.RefreshLocalizedStrings();
            Assert.NotEqual(enPhase, h.ViewModel.Calibration.PhaseText);
            Assert.Equal(LocalizationService.GetString("Calibration_ReadyPhase"), h.ViewModel.Calibration.PhaseText);

            LocalizationService.Instance.ApplyLanguage("en-US");

            // Dismissing the MIDI output warning must stay dismissed across live language switches and reopen if cleared and re-triggered.
            h.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            Assert.True(h.ViewModel.HasOutputWarning);
            h.ViewModel.DismissOutputWarningCommand.Execute(null);
            Assert.False(h.ViewModel.HasOutputWarning);
            LocalizationService.Instance.ApplyLanguage("ja-JP");
            Assert.False(h.ViewModel.HasOutputWarning);
            LocalizationService.Instance.ApplyLanguage("en-US");
            Assert.False(h.ViewModel.HasOutputWarning);
            h.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.BuiltInPiano;
            h.ViewModel.Settings.SelectedOutputMode = MidiOutputMode.GsWavetableSynth;
            Assert.True(h.ViewModel.HasOutputWarning);

            // IsMidiErrorOrBusy must be true on BOTH PortBusy AND Error, false when Connected.
            h.MidiInput.Devices.Add(new MidiDeviceInfo(0, "Test Piano", false));
            h.MidiInput.NextOpenPortBusy = true;
            h.DeviceManager.RefreshDevices();
            Assert.False(h.DeviceManager.SelectInputDevice(0, out _));
            Assert.True(h.ViewModel.IsPortBusy);
            Assert.True(h.ViewModel.IsMidiErrorOrBusy);

            h.MidiInput.NextOpenPortBusy = false;
            h.MidiInput.NextOpenError = "Hardware open failure";
            Assert.False(h.DeviceManager.SelectInputDevice(0, out _));
            Assert.True(h.ViewModel.IsMidiError);
            Assert.True(h.ViewModel.IsMidiErrorOrBusy);

            h.MidiInput.NextOpenError = null;
            Assert.True(h.DeviceManager.SelectInputDevice(0, out _));
            Assert.False(h.ViewModel.IsMidiErrorOrBusy);

            // Corrupt settings.json triggers StorageRecoveryNotice on startup.
            string corruptDir = Path.Combine(_scratchRoot, "corrupt_recovery");
            string corruptSettingsDir = Path.Combine(corruptDir, "Settings");
            Directory.CreateDirectory(corruptSettingsDir);
            File.WriteAllText(Path.Combine(corruptSettingsDir, "settings.json"), "{ invalid-json");

            var corruptSettingsStore = new SettingsStore(corruptSettingsDir);
            var corruptLib = new LibraryService(Path.Combine(corruptDir, "Library"));
            var corruptHistory = new RunHistoryStore(Path.Combine(corruptDir, "History"), corruptLib);
            var clock = new FakePracticeClock();
            using var midiIn = new FakeMidiInput();
            using var midiOut = new FakeMidiOutput();
            using var dm = new MidiDeviceManager(midiIn, midiOut, corruptSettingsStore, enableBackgroundPolling: false, ownsDevices: false);
            using var engine = new PracticeEngine(clock, dm.InputQueue, midiOut, corruptSettingsStore.Load(), corruptHistory, corruptLib);
            using var recoveryVm = new MainViewModel(corruptLib, corruptSettingsStore, corruptHistory, dm, engine, clock, null, NullMetronomeClickPlayer.Instance);

            Assert.True(recoveryVm.IsStorageRecoveryNoticeOpen);
            Assert.False(string.IsNullOrWhiteSpace(recoveryVm.StorageRecoveryNotice));
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    [Fact]
    public void ViewModelsAndPlatform_MeetWinUIAnalyzerZeroWarningContracts()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        string vmDir = Path.Combine(appRoot, "ViewModels");
        string platformDir = Path.Combine(appRoot, "Platform");

        int partialObservableCount = 0;
        int fieldBackedObservableCount = 0;
        foreach (string file in Directory.GetFiles(vmDir, "*.cs"))
        {
            string source = File.ReadAllText(file);
            partialObservableCount += PartialObservablePropertyRegex().Count(source);
            fieldBackedObservableCount += FieldBackedObservablePropertyRegex().Count(source);
        }

        Assert.Equal(0, fieldBackedObservableCount);
        Assert.True(partialObservableCount >= 200, $"Expected >= 200 partial [ObservableProperty] declarations, found {partialObservableCount}.");

        string platformServicesSource = File.ReadAllText(Path.Combine(platformDir, "WinUiPlatformServices.cs"));
        Assert.DoesNotContain("AccessibilitySettings", platformServicesSource, StringComparison.Ordinal);
        Assert.Contains("ThemeSettings.CreateForWindowId", platformServicesSource, StringComparison.Ordinal);
        Assert.Contains(".Changed +=", platformServicesSource, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\[ObservableProperty\](?:\s*\[[^\]]+\])*\s*public\s+partial\s+", RegexOptions.CultureInvariant)]
    private static partial Regex PartialObservablePropertyRegex();

    [GeneratedRegex(@"\[ObservableProperty\](?:\s*\[[^\]]+\])*\s*private\s+", RegexOptions.CultureInvariant)]
    private static partial Regex FieldBackedObservablePropertyRegex();

    private MainHarness CreateHarness(string tag)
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
        return new MainHarness(vm, settingsStore, library, engine, deviceManager, clock, midiIn, midiOut);
    }

    private static SongModel CreateTwoBarTestSong(string id)
    {
        SongNote[] notes =
        [
            new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new SongNote(1, 0, 0, 62, 90, 1920, 440, 2000.0, 450.0, HandAssignment.Right),
            new SongNote(2, 0, 0, 64, 90, 2400, 440, 2500.0, 450.0, HandAssignment.Right),
            new SongNote(3, 0, 0, 65, 90, 2880, 440, 3000.0, 450.0, HandAssignment.Right),
            new SongNote(4, 0, 0, 67, 90, 3360, 440, 3500.0, 450.0, HandAssignment.Right)
        ];
        return new SongModel(
            Id: id,
            Title: "Two Bar Test Song",
            FilePath: "test.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", notes.Length, 0, 63.6, 60, 67, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);
    }

    private static PracticeRunResult MakeRun(
        string id,
        string songId,
        DateTime completedUtc,
        double accuracy,
        PracticeMode mode,
        bool isLoop,
        IReadOnlyDictionary<int, int> barMistakes) =>
        new(
            Id: id,
            SongId: songId,
            SongTitle: "Progress Test Song",
            CompletedUtc: completedUtc,
            Mode: mode,
            Hand: PracticeHand.Both,
            IsLoop: isLoop,
            LoopStartBar: isLoop ? 2 : null,
            LoopEndBar: isLoop ? 4 : null,
            TempoPercent: 100,
            AccuracyPercent: accuracy,
            TotalExpectedNotes: 10,
            PerfectCount: 7,
            GoodCount: 1,
            OkCount: 0,
            MissCount: 2,
            WrongNoteCount: 0,
            MaxCombo: 6,
            BarMistakeCounts: barMistakes);

    private sealed class FakeAppThemeService : IAppThemeService
    {
        public bool IsDesktopSessionActive => false;
        public double SystemTextScaleFactor { get; set; } = 1.0;
        public bool ApplyTheme(string themeSetting, ContrastColors? contrast) =>
            contrast is not null ? contrast.IsDark : string.Equals(themeSetting, "Dark", StringComparison.Ordinal);
    }

    private sealed class MainHarness(
        MainViewModel viewModel,
        SettingsStore settingsStore,
        LibraryService library,
        PracticeEngine engine,
        MidiDeviceManager deviceManager,
        FakePracticeClock clock,
        FakeMidiInput midiInput,
        FakeMidiOutput midiOutput) : IDisposable
    {
        public MainViewModel ViewModel { get; } = viewModel;
        public SettingsStore SettingsStore { get; } = settingsStore;
        public LibraryService Library { get; } = library;
        public PracticeEngine Engine { get; } = engine;
        public MidiDeviceManager DeviceManager { get; } = deviceManager;
        public FakePracticeClock Clock { get; } = clock;
        public FakeMidiInput MidiInput { get; } = midiInput;
        public FakeMidiOutput MidiOutput { get; } = midiOutput;

        public void Dispose()
        {
            ViewModel.Dispose();
            Engine.Dispose();
            DeviceManager.Dispose();
            MidiInput.Dispose();
            MidiOutput.Dispose();
        }
    }
}
