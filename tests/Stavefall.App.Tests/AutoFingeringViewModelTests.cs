using System.Xml.Linq;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.Platform;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class AutoFingeringViewModelTests : IDisposable
{
    private readonly string _scratchRoot;

    public AutoFingeringViewModelTests()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_auto_fingering_vm",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task AutoFingeringDialogViewModel_OptionsBuildExecuteProgressAndPartialPreservationWork()
    {
        SongModel song = CreateTwoHandScaleSong("dialog-test", includeMusicXmlFingerings: false);
        HandAssignment[] hands = song.Notes.Select(static n => n.DefaultHand).ToArray();

        var vm = new AutoFingeringDialogViewModel(
            song,
            hands,
            currentFingerings: null,
            defaultHandSize: HandSize.S,
            defaultDepth: 7,
            initialLoopStartBar: 1,
            initialLoopEndBar: 2);

        Assert.False(vm.HasExistingFingerings);
        Assert.Equal(HandSize.S, vm.SelectedHandSize.Size);
        Assert.Contains("13.4", vm.HandSizeSpanText, StringComparison.Ordinal);
        Assert.Equal(7, vm.SelectedDepth.Depth);
        Assert.Equal(1.0, vm.StartBar);
        Assert.Equal(2.0, vm.EndBar);

        vm.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(vm.HandSizeOptions, HandSize.L);
        Assert.Contains("21.0", vm.HandSizeSpanText, StringComparison.Ordinal);

        // Reversed bar range normalizes cleanly when Bar Range mode is selected.
        vm.SelectedRangeModeIndex = 1;
        Assert.True(vm.IsBarRangeEnabled);
        vm.StartBar = 2.0;
        vm.EndBar = 1.0;
        vm.SelectedHandScopeIndex = 1; // RightOnly

        AutoFingeringOptions built = vm.BuildOptions();
        Assert.Equal(HandSize.L, built.HandSize);
        Assert.Equal(7, built.Depth);
        Assert.Equal(AutoFingeringHandScope.RightOnly, built.HandScope);
        Assert.Equal(1, built.StartBar);
        Assert.Equal(2, built.EndBar);

        AutoFingeringResult? rightResult = await vm.ExecuteAsync();
        Assert.NotNull(rightResult);
        Assert.False(vm.IsRunning);
        Assert.False(vm.HasError);
        Assert.Equal(100.0, vm.ProgressPercent);
        Assert.True(rightResult!.RightHandCount > 0);
        Assert.Equal(0, rightResult.LeftHandCount);

        // Partial second pass (LeftOnly) with active rightResult fingerings must preserve right-hand fingerings.
        var secondPass = new AutoFingeringDialogViewModel(
            song,
            hands,
            currentFingerings: rightResult.Fingerings,
            defaultHandSize: HandSize.M,
            defaultDepth: 0)
        {
            SelectedHandScopeIndex = 2 // LeftOnly
        };
        Assert.True(secondPass.HasExistingFingerings);

        AutoFingeringResult? combinedResult = await secondPass.ExecuteAsync();
        Assert.NotNull(combinedResult);
        Assert.True(combinedResult!.LeftHandCount > 0);
        Assert.Equal(song.Notes.Count, combinedResult.Fingerings.Count);
        foreach (KeyValuePair<int, byte> kvp in rightResult.Fingerings)
        {
            Assert.Equal(kvp.Value, combinedResult.Fingerings[kvp.Key]);
        }
    }

    [Fact]
    public async Task AutoFingeringDialogViewModel_ClearedMusicXmlDoesNotResurrectOriginalFingerings_AndHandlesEmptyTargetAndCancellation()
    {
        SongModel song = CreateTwoHandScaleSong("cleared-xml", includeMusicXmlFingerings: true);
        HandAssignment[] hands = song.Notes.Select(static n => n.DefaultHand).ToArray();

        // Explicit empty active fingerings (simulating post-Clear) with RightOnly must NOT resurrect Left MusicXML fingerings.
        var vm = new AutoFingeringDialogViewModel(
            song,
            hands,
            currentFingerings: new Dictionary<int, byte>(0),
            defaultHandSize: HandSize.M,
            defaultDepth: 0)
        {
            SelectedHandScopeIndex = 1 // RightOnly
        };
        Assert.False(vm.HasExistingFingerings);

        AutoFingeringResult? rightOnly = await vm.ExecuteAsync();
        Assert.NotNull(rightOnly);
        Assert.Equal(rightOnly!.RightHandCount, rightOnly.Fingerings.Count);

        // Pre-canceled token throws OperationCanceledException without setting HasError or mutating Result.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => vm.ExecuteAsync(cts.Token));
        Assert.False(vm.IsRunning);
        Assert.False(vm.HasError);
        Assert.Null(vm.Result);

        // LeftOnly on a Right-hand-only song surfaces an actionable inline error.
        HandAssignment[] allRight = Enumerable.Repeat(HandAssignment.Right, song.Notes.Count).ToArray();
        var emptyScopeVm = new AutoFingeringDialogViewModel(song, allRight, currentFingerings: null)
        {
            SelectedHandScopeIndex = 2 // LeftOnly
        };
        AutoFingeringResult? none = await emptyScopeVm.ExecuteAsync();
        Assert.Null(none);
        Assert.True(emptyScopeVm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(emptyScopeVm.ErrorMessage));
    }

    [Fact]
    public async Task PracticeViewModel_QuickGenerateUndoClearRestoreSidecarShowFingeringsAndTeachingTipWork()
    {
        string settingsDir = Path.Combine(_scratchRoot, "settings");
        string libDir = Path.Combine(_scratchRoot, "library");
        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libDir);
        string musicXmlPath = WriteSimpleMusicXmlWithFingerings(Path.Combine(_scratchRoot, "scale.musicxml"));
        SongImportResult imported = libraryService.ImportFile(musicXmlPath);
        Assert.True(imported.IsSuccess);
        SongModel song = imported.Song!;

        AppSettings initial = settingsStore.Save(new AppSettings
        {
            ViewMode = PracticeViewMode.SheetMusic,
            DefaultHandSize = HandSize.S,
            DefaultAutoFingeringDepth = 6,
            ShowFingerings = true,
            HasSeenAutoFingeringTip = false
        });

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        var changedSongIds = new List<string>();
        using var vm = new PracticeViewModel(
            engine,
            settingsStore,
            initial,
            requestWake: static () => { },
            updateSettings: mutator => settingsStore.Update(mutator),
            libraryService: libraryService,
            onSongFingeringsChanged: changedSongIds.Add);

        IReadOnlyDictionary<int, byte>? lastEmittedFingerings = null;
        vm.EffectiveFingeringsChanged += f => lastEmittedFingerings = f;

        // Loading a MusicXML song with original fingerings must NOT trigger the un-fingered discovery tip.
        vm.LoadSong(song);
        Assert.True(vm.HasActiveFingerings);
        Assert.False(vm.CanRestoreOriginalFingerings);
        Assert.False(vm.IsAutoFingeringTipOpen);
        Assert.NotNull(lastEmittedFingerings);

        // Quick generate uses saved defaults, persists sidecar, updates quantized score, and enables Undo & Restore.
        await vm.QuickAutoFingeringAsync();
        Assert.True(vm.HasFingeringInfoBar);
        Assert.False(vm.IsFingeringInfoBarError);
        Assert.True(vm.CanUndoFingering);
        Assert.True(vm.HasActiveFingerings);
        Assert.True(vm.CanRestoreOriginalFingerings);
        Assert.Contains(song.Id, changedSongIds);
        LibraryEntry? entryAfterGen = libraryService.GetById(song.Id);
        Assert.NotNull(entryAfterGen);
        Assert.True(entryAfterGen!.HasAutoFingerings);
        Assert.Equal(HandSize.S, entryAfterGen.AutoFingeringHandSize);
        Assert.Equal(6, entryAfterGen.AutoFingeringDepth);
        Assert.NotNull(libraryService.LoadSongFingerings(song.Id));
        Assert.NotNull(vm.CurrentQuantizedScore);
        Assert.True(CountQuantizedFingerings(vm.CurrentQuantizedScore!) > 0);

        // Reloading the song automatically restores the saved sidecar fingerings into engine & quantized score.
        vm.LoadSong(song);
        Assert.True(vm.HasActiveFingerings);
        Assert.True(vm.CanRestoreOriginalFingerings);

        // Clear removes all active fingerings (suppressing MusicXML too) and deletes sidecar; Undo restores sidecar!
        await vm.ClearFingeringsAsync();
        Assert.False(vm.HasActiveFingerings);
        Assert.True(vm.CanRestoreOriginalFingerings);
        Assert.True(vm.CanUndoFingering);
        Assert.Equal(0, CountQuantizedFingerings(vm.CurrentQuantizedScore!));
        Assert.Null(libraryService.LoadSongFingerings(song.Id));

        await vm.UndoFingeringChangeAsync();
        Assert.True(vm.HasActiveFingerings);
        Assert.False(vm.CanUndoFingering);
        Assert.NotNull(libraryService.LoadSongFingerings(song.Id));
        Assert.True(CountQuantizedFingerings(vm.CurrentQuantizedScore!) > 0);

        // Restore Original MusicXML clears sidecar and restores original fingerings; Undo returns auto fingerings.
        await vm.RestoreOriginalMusicXmlFingeringsAsync();
        Assert.True(vm.HasActiveFingerings);
        Assert.False(vm.CanRestoreOriginalFingerings);
        Assert.True(vm.CanUndoFingering);
        Assert.Null(libraryService.LoadSongFingerings(song.Id));

        await vm.UndoFingeringChangeAsync();
        Assert.True(vm.CanRestoreOriginalFingerings);
        Assert.NotNull(libraryService.LoadSongFingerings(song.Id));

        // ShowFingerings persists and raises VisualSettingsChanged.
        bool visualNotified = false;
        vm.VisualSettingsChanged += () => visualNotified = true;
        vm.ShowFingerings = false;
        Assert.True(visualNotified);
        Assert.False(settingsStore.Load().ShowFingerings);

        // One-time TeachingTip opens for an un-fingered song in Sheet Music view and persists on dismissal.
        SongModel unfingered = CreateTwoHandScaleSong("unfingered-song", includeMusicXmlFingerings: false);
        vm.LoadSong(unfingered);
        Assert.True(vm.IsAutoFingeringTipOpen);
        vm.DismissAutoFingeringTip();
        Assert.False(vm.IsAutoFingeringTipOpen);
        Assert.True(settingsStore.Load().HasSeenAutoFingeringTip);

        // Does not re-open once seen.
        vm.LoadSong(unfingered);
        Assert.False(vm.IsAutoFingeringTipOpen);

        // Dialog VM picks up active loop bar bounds.
        vm.SetLoopFromTimeline(1, 2);
        AutoFingeringDialogViewModel? dlgVm = vm.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlgVm);
        Assert.Equal(1.0, dlgVm!.StartBar);
        Assert.Equal(2.0, dlgVm.EndBar);
    }

    [Fact]
    public async Task LibraryAndSettingsViewModels_IntegrateWithMainViewModelForAutoFingeringAndUndo()
    {
        string settingsDir = Path.Combine(_scratchRoot, "main_settings");
        string libDir = Path.Combine(_scratchRoot, "main_lib");
        string histDir = Path.Combine(_scratchRoot, "main_hist");
        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libDir);
        var historyStore = new RunHistoryStore(histDir, libraryService);
        string midiPath = WriteSimpleTwoTrackMidi(Path.Combine(_scratchRoot, "demo.mid"));
        Assert.True(libraryService.ImportFile(midiPath).IsSuccess);

        var clock = new FakePracticeClock();
        using var midiIn = new FakeMidiInput();
        using var midiOut = new FakeMidiOutput();
        using var deviceManager = new MidiDeviceManager(midiIn, midiOut, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
        using var engine = new PracticeEngine(clock, deviceManager.InputQueue, midiOut, settingsStore.Load(), historyStore, libraryService);
        using var mainVm = new MainViewModel(
            libraryService,
            settingsStore,
            historyStore,
            deviceManager,
            engine,
            clock,
            new KeyboardMidiMapper(clock),
            NullMetronomeClickPlayer.Instance);

        // Settings changes persist and propagate to Library defaults and PracticeViewModel.
        mainVm.Settings.ShowFingerings = false;
        mainVm.Settings.SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(mainVm.Settings.HandSizeOptions, HandSize.L);
        mainVm.Settings.SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(mainVm.Settings.FingeringDepthOptions, 8);

        AppSettings saved = settingsStore.Load();
        Assert.False(saved.ShowFingerings);
        Assert.Equal(HandSize.L, saved.DefaultHandSize);
        Assert.Equal(8, saved.DefaultAutoFingeringDepth);
        Assert.False(mainVm.Practice.ShowFingerings);

        // Library inspector status starts as None, then generates, persists, syncs active Practice song, clears, and undoes!
        Assert.NotNull(mainVm.Library.SelectedSong);
        Assert.Equal("None", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.False(mainVm.Library.SelectedSongHasAutoFingerings);

        await mainVm.Library.PracticeSelectedSongCommand.ExecuteAsync(null);
        Assert.True(mainVm.IsPracticeActive);
        Assert.False(mainVm.Practice.HasActiveFingerings);

        mainVm.NavigateToLibraryCommand.Execute(null);
        AutoFingeringDialogViewModel? libDialogVm = await mainVm.Library.CreateAutoFingeringDialogViewModelAsync();
        Assert.NotNull(libDialogVm);
        Assert.Equal(HandSize.L, libDialogVm!.SelectedHandSize.Size);
        Assert.Equal(8, libDialogVm.SelectedDepth.Depth);

        AutoFingeringResult? libResult = await libDialogVm.ExecuteAsync();
        Assert.NotNull(libResult);
        await mainVm.Library.ApplyAutoFingeringResultAsync(libDialogVm.SongId, libResult!);

        Assert.True(mainVm.Library.SelectedSongHasAutoFingerings);
        Assert.Equal("Auto (Hand L)", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.True(mainVm.Library.HasBanner);
        Assert.True(mainVm.Library.CanUndoBannerAction);
        Assert.True(mainVm.Practice.HasActiveFingerings);

        await mainVm.Library.ClearSelectedSongFingeringsAsync();
        Assert.False(mainVm.Library.SelectedSongHasAutoFingerings);
        Assert.Equal("None", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.True(mainVm.Library.CanUndoBannerAction);
        Assert.False(mainVm.Practice.HasActiveFingerings);

        await mainVm.Library.UndoLastFingeringChangeAsync();
        Assert.True(mainVm.Library.SelectedSongHasAutoFingerings);
        Assert.Equal("Auto (Hand L)", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.False(mainVm.Library.CanUndoBannerAction);
        Assert.True(mainVm.Practice.HasActiveFingerings);

        // Ctrl+Shift+F routes to AutoFingeringDialogRequested in both Library and Practice even with PC Piano ON.
        int shortcutRequests = 0;
        mainVm.AutoFingeringDialogRequested += () => shortcutRequests++;
        mainVm.IsKeyboardPianoEnabled = true;

        Assert.True(mainVm.HandleKeyDown(AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.None));
        Assert.Equal(1, shortcutRequests);

        mainVm.NavigateToPracticeCommand.Execute(null);
        Assert.True(mainVm.HandleKeyDown(AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.None));
        Assert.Equal(2, shortcutRequests);

        // Settings localized refresh preserves selected HandSize and Depth.
        mainVm.Settings.RefreshLocalizedStrings();
        Assert.Equal(HandSize.L, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(8, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
    }

    [Fact]
    public void KeyboardInputRouter_CtrlShiftF_RoutesSafelyWithAndWithoutPcPiano_AndRespectsTextAndModals()
    {
        KeyboardRouteResult practiceWithPiano = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.AutoFingering, practiceWithPiano.Action);
        Assert.True(practiceWithPiano.Handled);

        KeyboardRouteResult practiceWithoutPiano = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: false,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.AutoFingering, practiceWithoutPiano.Action);
        Assert.True(practiceWithoutPiano.Handled);

        KeyboardRouteResult libraryRoute = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: false, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.AutoFingering, libraryRoute.Action);
        Assert.True(libraryRoute.Handled);

        KeyboardRouteResult suppressedInTextBox = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: true, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.None, suppressedInTextBox.Action);
        Assert.False(suppressedInTextBox.Handled);

        KeyboardRouteResult suppressedInHelp = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: true, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.None, suppressedInHelp.Action);
    }

    [Fact]
    public async Task UiDialogGate_PreventsConcurrentReentrancy_AndReleasesAfterCompletion()
    {
        var gate = new UiDialogGate();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int?> first = gate.RunExclusiveAsync(async () =>
        {
            started.SetResult();
            await release.Task;
            return 42;
        });

        await started.Task;
        Assert.True(gate.IsDialogOpen);

        int? blocked = await gate.RunExclusiveAsync(() => Task.FromResult(99));
        Assert.Null(blocked);

        release.SetResult();
        Assert.Equal(42, await first);
        Assert.False(gate.IsDialogOpen);

        int? afterRelease = await gate.RunExclusiveAsync(() => Task.FromResult(7));
        Assert.Equal(7, afterRelease);
    }

    [Fact]
    public void WinUi3AutoFingeringXaml_AndAuditFixes_MeetFluentAndAccessibilityContracts()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");

        // AutoFingeringDialog.xaml: 100% compiled x:Bind, zero reflection Binding, localized a11y, HeadingLevel, Raw FontIcon, MinHeight.
        string dialogXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "AutoFingeringDialog.xaml"));
        Assert.DoesNotContain("{Binding", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.HeadingLevel=\"Level2\"", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.LabeledBy=", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AccessibilityView=\"Raw\"", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"36\"", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("<ProgressBar", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("<ProgressRing", dialogXaml, StringComparison.Ordinal);

        XDocument dialogDoc = XDocument.Load(Path.Combine(appRoot, "Views", "AutoFingeringDialog.xaml"));
        foreach (XElement input in dialogDoc.Descendants().Where(static e => e.Name.LocalName is "ComboBox" or "NumberBox" or "RadioButtons"))
        {
            Assert.False(string.IsNullOrWhiteSpace(input.Attribute("AutomationProperties.Name")?.Value));
        }

        // MainWindow.xaml audit fix: TabIndex="99" removed.
        string mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        Assert.DoesNotContain("TabIndex=\"99\"", mainXaml, StringComparison.Ordinal);

        // PracticeView.xaml: SplitButton + TeachingTip + InfoBar Undo + BusyRing + ShowFingeringsCheckBox; no LiveSetting on ComboText/AccuracyText.
        string practiceXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        Assert.Contains("AutoFingeringSplitButton", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("AutoFingeringTeachingTip", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeFingeringInfoBar", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeUndoFingeringButton", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("ShowFingeringsCheckBox", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeBusyRing", practiceXaml, StringComparison.Ordinal);

        XDocument practiceDoc = XDocument.Load(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        XElement comboText = practiceDoc.Descendants().Single(e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "{Binding ComboText}");
        XElement accText = practiceDoc.Descendants().Single(e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "{Binding AccuracyText}");
        Assert.Null(comboText.Attribute("AutomationProperties.LiveSetting"));
        Assert.Null(accText.Attribute("AutomationProperties.LiveSetting"));

        // SettingsView.xaml: Auto Fingering controls & embedded notices include pianoplayer attribution.
        string settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsView.xaml"));
        Assert.Contains("SettingsShowFingeringsToggle", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsDefaultHandSizeComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsDefaultFingeringDepthComboBox", settingsXaml, StringComparison.Ordinal);

        string notices = AppLinks.ReadThirdPartyNotices();
        Assert.Contains("pianoplayer", notices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Marco Musy", notices, StringComparison.Ordinal);
    }

    private static int CountQuantizedFingerings(QuantizedScore score)
    {
        int count = 0;
        foreach (QuantizedMeasure m in score.Measures)
        {
            foreach (QuantizedChordEvent ev in m.TrebleEvents)
            {
                foreach (QuantizedNotehead nh in ev.Noteheads)
                {
                    if (nh.Fingering is >= 1 and <= 5)
                    {
                        count++;
                    }
                }
            }
            foreach (QuantizedChordEvent ev in m.BassEvents)
            {
                foreach (QuantizedNotehead nh in ev.Noteheads)
                {
                    if (nh.Fingering is >= 1 and <= 5)
                    {
                        count++;
                    }
                }
            }
        }
        return count;
    }

    private static SongModel CreateTwoHandScaleSong(string id, bool includeMusicXmlFingerings)
    {
        int[] rhPitches = [60, 62, 64, 65, 67, 69, 71, 72];
        int[] lhPitches = [48, 50, 52, 53, 55, 57, 59, 60];
        var notes = new List<SongNote>(16);
        int idx = 0;
        for (int i = 0; i < 8; i++)
        {
            long tick = i * 480L;
            double ms = i * 500.0;
            notes.Add(new SongNote(idx++, 0, 0, rhPitches[i], 90, tick, 480, ms, 500.0, HandAssignment.Right));
            notes.Add(new SongNote(idx++, 1, 0, lhPitches[i], 90, tick, 480, ms, 500.0, HandAssignment.Left));
        }

        IReadOnlyDictionary<int, byte>? fingerings = includeMusicXmlFingerings
            ? new Dictionary<int, byte> { [0] = 1, [1] = 5, [2] = 2, [3] = 4 }
            : null;

        return new SongModel(
            Id: id,
            Title: "Two Hand Scale",
            FilePath: $"{id}.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "Right", 8, 0, 66.0, 60, 72, HandAssignment.Right),
                new SongTrack(1, "Left", 8, 0, 54.0, 48, 60, HandAssignment.Left)
            ],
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
            NoteFingerings = fingerings
        };
    }

    private static string WriteSimpleMusicXmlWithFingerings(string path)
    {
        const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<score-partwise version="4.0">
  <work><work-title>Fingered Scale</work-title></work>
  <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
  <part id="P1">
    <measure number="1">
      <attributes>
        <divisions>1</divisions>
        <key><fifths>0</fifths></key>
        <time><beats>4</beats><beat-type>4</beat-type></time>
        <staves>2</staves>
        <clef number="1"><sign>G</sign><line>2</line></clef>
        <clef number="2"><sign>F</sign><line>4</line></clef>
      </attributes>
      <note>
        <pitch><step>C</step><octave>4</octave></pitch>
        <duration>1</duration><staff>1</staff>
        <notations><technical><fingering>1</fingering></technical></notations>
      </note>
      <note>
        <pitch><step>D</step><octave>4</octave></pitch>
        <duration>1</duration><staff>1</staff>
        <notations><technical><fingering>2</fingering></technical></notations>
      </note>
      <note>
        <pitch><step>E</step><octave>4</octave></pitch>
        <duration>1</duration><staff>1</staff>
        <notations><technical><fingering>3</fingering></technical></notations>
      </note>
      <note>
        <pitch><step>F</step><octave>4</octave></pitch>
        <duration>1</duration><staff>1</staff>
        <notations><technical><fingering>1</fingering></technical></notations>
      </note>
      <backup><duration>4</duration></backup>
      <note>
        <pitch><step>C</step><octave>3</octave></pitch>
        <duration>2</duration><staff>2</staff>
        <notations><technical><fingering>5</fingering></technical></notations>
      </note>
      <note>
        <pitch><step>G</step><octave>3</octave></pitch>
        <duration>2</duration><staff>2</staff>
        <notations><technical><fingering>1</fingering></technical></notations>
      </note>
    </measure>
  </part>
</score-partwise>
""";
        File.WriteAllText(path, xml);
        return path;
    }

    private static string WriteSimpleTwoTrackMidi(string path)
    {
        using var ms = new MemoryStream();
        // MThd: format 1, 2 tracks, 480 ppqn
        ms.Write("MThd"u8);
        ms.Write([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);

        static void WriteTrack(Stream s, byte[] data)
        {
            s.Write("MTrk"u8);
            int len = data.Length;
            s.Write([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            s.Write(data);
        }

        // Track 0 (Right hand C4, D4, E4, F4)
        byte[] rh =
        [
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, // 120 BPM
            0x00, 0x90, 60, 90, 0x83, 0x60, 0x80, 60, 0,
            0x00, 0x90, 62, 90, 0x83, 0x60, 0x80, 62, 0,
            0x00, 0x90, 64, 90, 0x83, 0x60, 0x80, 64, 0,
            0x00, 0x90, 65, 90, 0x83, 0x60, 0x80, 65, 0,
            0x00, 0xFF, 0x2F, 0x00
        ];
        // Track 1 (Left hand C3, G3)
        byte[] lh =
        [
            0x00, 0x90, 48, 90, 0x87, 0x40, 0x80, 48, 0,
            0x00, 0x90, 55, 90, 0x87, 0x40, 0x80, 55, 0,
            0x00, 0xFF, 0x2F, 0x00
        ];

        WriteTrack(ms, rh);
        WriteTrack(ms, lh);
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }
}
