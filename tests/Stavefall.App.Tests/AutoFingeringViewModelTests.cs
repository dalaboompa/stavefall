using System.Globalization;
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
        Assert.Equal("Auto (Hand L · Depth 8)", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.True(mainVm.Library.HasBanner);
        Assert.True(mainVm.Library.CanUndoBannerAction);
        Assert.True(mainVm.Practice.HasActiveFingerings);
        Assert.True(mainVm.Practice.ShowFingerings);
        Assert.True(settingsStore.Load().ShowFingerings);

        await mainVm.Library.ClearSelectedSongFingeringsAsync();
        Assert.False(mainVm.Library.SelectedSongHasAutoFingerings);
        Assert.Equal("None", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.True(mainVm.Library.CanUndoBannerAction);
        Assert.False(mainVm.Practice.HasActiveFingerings);

        await mainVm.Library.UndoLastFingeringChangeAsync();
        Assert.True(mainVm.Library.SelectedSongHasAutoFingerings);
        Assert.Equal("Auto (Hand L · Depth 8)", mainVm.Library.SelectedSongFingeringStatusText);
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

        // Settings localized refresh preserves selected HandSize, Depth, and HandScope.
        mainVm.Settings.SelectedDefaultFingeringHandScope = AutoFingeringOptionLists.FindHandScopeOption(
            mainVm.Settings.FingeringHandScopeOptions,
            AutoFingeringHandScope.RightOnly);
        mainVm.Settings.RefreshLocalizedStrings();
        Assert.Equal(HandSize.L, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(8, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
        Assert.Equal(AutoFingeringHandScope.RightOnly, mainVm.Settings.SelectedDefaultFingeringHandScope!.Scope);
    }

    [Fact]
    public async Task ReapplyingDifferentSettings_RecomputesInsteadOfAnchoringOldAutoFingerings_UpdatesSettingsAndInfoBarVersion()
    {
        string settingsDir = Path.Combine(_scratchRoot, "reapply_settings");
        string libDir = Path.Combine(_scratchRoot, "reapply_lib");
        string histDir = Path.Combine(_scratchRoot, "reapply_hist");
        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libDir);
        var historyStore = new RunHistoryStore(histDir, libraryService);
        string midiPath = WriteWideIntervalMidi(Path.Combine(_scratchRoot, "wide_intervals.mid"));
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

        await mainVm.Library.PracticeSelectedSongCommand.ExecuteAsync(null);
        PracticeViewModel practice = mainVm.Practice;

        // 1. Apply HandSize.XXS + Depth 6 from Practice dialog.
        AutoFingeringDialogViewModel? dlg1 = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlg1);
        Assert.True(dlg1!.HasCurrentAppliedSummary);
        Assert.Contains("None", dlg1.CurrentAppliedSummary, StringComparison.Ordinal);
        dlg1.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg1.HandSizeOptions, HandSize.XXS);
        dlg1.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(dlg1.DepthOptions, 6);
        AutoFingeringResult? res1 = await dlg1.ExecuteAsync();
        Assert.NotNull(res1);

        int v0 = practice.FingeringNotificationVersion;
        await practice.ApplyAutoFingeringResultAsync(res1!);
        var xxsFingerings = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);

        Assert.Equal(v0 + 1, practice.FingeringNotificationVersion);
        Assert.Equal("Auto Fingering applied", practice.FingeringInfoBarTitle);
        Assert.Contains("Hand XXS", practice.FingeringInfoBarMessage, StringComparison.Ordinal);
        Assert.Contains("Depth 6", practice.FingeringInfoBarMessage, StringComparison.Ordinal);
        Assert.True(practice.IsAutoFingeringApplied);
        Assert.Equal("Hand XXS · Depth 6", practice.ActiveFingeringBadgeText);

        // Last applied setting MUST immediately appear in SettingsViewModel and AppSettings!
        Assert.Equal(HandSize.XXS, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(6, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
        Assert.Equal(AutoFingeringHandScope.BothHands, mainVm.Settings.SelectedDefaultFingeringHandScope!.Scope);
        AppSettings saved1 = settingsStore.Load();
        Assert.Equal(HandSize.XXS, saved1.DefaultHandSize);
        Assert.Equal(6, saved1.DefaultAutoFingeringDepth);

        // 2. Re-open dialog: must remember XXS, Depth 6 (Advanced expanded), default to ReplaceAll (index 1), and show current summary!
        mainVm.Settings.ShowFingerings = false;
        Assert.False(practice.ShowFingerings);
        Assert.Contains("(Hidden)", practice.ActiveFingeringBadgeText, StringComparison.Ordinal);

        AutoFingeringDialogViewModel? dlg2 = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlg2);
        Assert.Equal(HandSize.XXS, dlg2!.SelectedHandSize.Size);
        Assert.Equal(6, dlg2.SelectedDepth.Depth);
        Assert.True(dlg2.IsAdvancedExpanded);
        Assert.Equal(1, dlg2.SelectedExistingPolicyIndex);
        Assert.Contains("Hand XXS · Depth 6", dlg2.CurrentAppliedSummary, StringComparison.Ordinal);

        // Change to XXL + Depth 8 -> MUST recompute notes (not keep old XXS notes anchored!) and auto-enable ShowFingerings!
        dlg2.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg2.HandSizeOptions, HandSize.XXL);
        dlg2.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(dlg2.DepthOptions, 8);
        AutoFingeringResult? res2 = await dlg2.ExecuteAsync();
        Assert.NotNull(res2);
        Assert.Equal(0, res2!.AnchoredNoteCount);
        Assert.True(AutoFingeringResult.CountChangedNotes(xxsFingerings, res2.Fingerings) > 0);

        await practice.ApplyAutoFingeringResultAsync(res2);
        Assert.Equal(v0 + 2, practice.FingeringNotificationVersion);
        Assert.Equal("Auto Fingering updated", practice.FingeringInfoBarTitle);
        Assert.Contains("Updated", practice.FingeringInfoBarMessage, StringComparison.Ordinal);
        Assert.Contains("Hand XXL · Depth 8", practice.FingeringInfoBarMessage, StringComparison.Ordinal);
        Assert.Equal("Hand XXL · Depth 8", practice.ActiveFingeringBadgeText);
        Assert.True(practice.ShowFingerings);
        Assert.True(settingsStore.Load().ShowFingerings);
        Assert.Equal(HandSize.XXL, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(8, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);

        // 3. Re-apply identical setting via QuickAutoFingering -> bumps notification version and clearly reports unchanged.
        await practice.QuickAutoFingeringAsync();
        Assert.Equal(v0 + 3, practice.FingeringNotificationVersion);
        Assert.Equal("Auto Fingering unchanged", practice.FingeringInfoBarTitle);
        Assert.Contains("Hand XXL · Depth 8", practice.FingeringInfoBarMessage, StringComparison.Ordinal);

        // 4. Change Settings to HandSize.XXS + RightOnly -> QuickAutoFingering recomputes instead of anchoring old XXL fingerings!
        mainVm.Settings.SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(mainVm.Settings.HandSizeOptions, HandSize.XXS);
        mainVm.Settings.SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(mainVm.Settings.FingeringDepthOptions, 0);
        mainVm.Settings.SelectedDefaultFingeringHandScope = AutoFingeringOptionLists.FindHandScopeOption(mainVm.Settings.FingeringHandScopeOptions, AutoFingeringHandScope.RightOnly);
        var xxlFingerings = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);

        await practice.QuickAutoFingeringAsync();
        Assert.Equal(v0 + 4, practice.FingeringNotificationVersion);
        Assert.True(AutoFingeringResult.CountChangedNotes(xxlFingerings, engine.EffectiveNoteFingerings) > 0);
        Assert.Equal("Hand XXS · Auto · RH", practice.ActiveFingeringBadgeText);

        // 5. Applying from Library ALSO persists last-applied settings into AppSettings & SettingsViewModel!
        mainVm.NavigateToLibraryCommand.Execute(null);
        AutoFingeringDialogViewModel? libDlg = await mainVm.Library.CreateAutoFingeringDialogViewModelAsync();
        Assert.NotNull(libDlg);
        Assert.Equal(HandSize.XXS, libDlg!.SelectedHandSize.Size);
        Assert.Equal(1, libDlg.SelectedHandScopeIndex); // RightOnly
        Assert.Equal(1, libDlg.SelectedExistingPolicyIndex); // ReplaceAll because song has auto fingerings
        libDlg.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(libDlg.HandSizeOptions, HandSize.S);
        libDlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(libDlg.DepthOptions, 7);
        libDlg.SelectedHandScopeIndex = 2; // LeftOnly
        AutoFingeringResult? libRes = await libDlg.ExecuteAsync();
        Assert.NotNull(libRes);

        int libVerBefore = mainVm.Library.BannerNotificationVersion;
        await mainVm.Library.ApplyAutoFingeringResultAsync(libDlg.SongId, libRes!);
        Assert.Equal(libVerBefore + 1, mainVm.Library.BannerNotificationVersion);
        Assert.Equal(HandSize.S, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(7, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
        Assert.Equal(AutoFingeringHandScope.LeftOnly, mainVm.Settings.SelectedDefaultFingeringHandScope!.Scope);
        Assert.Equal("Auto (Hand S · Depth 7 · LH)", mainVm.Library.SelectedSongFingeringStatusText);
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

        // AutoFingeringDialog.xaml: 100% compiled x:Bind, zero reflection Binding, responsive sizing (no MinWidth="360" or MaxColumns="3" overflow), current status badge.
        string dialogXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "AutoFingeringDialog.xaml"));
        Assert.DoesNotContain("{Binding", dialogXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MinWidth=\"360\"", dialogXaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MaxColumns=\"3\"", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("HorizontalScrollBarVisibility=\"Disabled\"", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("AutoFingeringCurrentStatusBadge", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("BarRangeGrid", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("IsExpanded=\"{x:Bind ViewModel.IsAdvancedExpanded, Mode=TwoWay}\"", dialogXaml, StringComparison.Ordinal);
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

        // MainWindow.xaml audit fixes: TabIndex="99" removed; StatusNoticeInfoBar IsOpen TwoWay.
        string mainXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        Assert.DoesNotContain("TabIndex=\"99\"", mainXaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding HasStatusNotice, Mode=TwoWay}\"", mainXaml, StringComparison.Ordinal);

        // LibraryView.xaml: LibraryInfoBar uses Mode=TwoWay so closing X never detaches binding.
        string libraryXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "LibraryView.xaml"));
        Assert.Contains("IsOpen=\"{Binding HasBanner, Mode=TwoWay}\"", libraryXaml, StringComparison.Ordinal);

        // PracticeView.xaml: SplitButton + AttentionDotInfoBadgeStyle + wrapping status pill with ellipsis + RTL flyout/TeachingTip + TwoWay InfoBar.
        string practiceXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        Assert.Contains("AutoFingeringSplitButton", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("AutoFingeringActiveBadge", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("AttentionDotInfoBadgeStyle", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeAutoFingeringStatusPill", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("AutoFingeringMenuFlyout", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanRunAutoFingering}\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding HasFingeringInfoBar, Mode=TwoWay}\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("Title=\"{Binding FingeringInfoBarTitle}\"", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("AutoFingeringTeachingTip", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeFingeringInfoBar", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeUndoFingeringButton", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("ShowFingeringsCheckBox", practiceXaml, StringComparison.Ordinal);
        Assert.Contains("PracticeBusyRing", practiceXaml, StringComparison.Ordinal);

        XDocument practiceDoc = XDocument.Load(Path.Combine(appRoot, "Views", "PracticeView.xaml"));
        XElement fingeringInfoBar = practiceDoc.Descendants().Single(e => e.Name.LocalName == "InfoBar");
        Assert.Null(fingeringInfoBar.Attribute("AutomationProperties.LiveSetting"));
        XElement teachingTip = practiceDoc.Descendants().Single(e => e.Name.LocalName == "TeachingTip");
        Assert.Contains("CurrentFlowDirection", teachingTip.Attribute("FlowDirection")?.Value ?? string.Empty, StringComparison.Ordinal);
        XElement comboText = practiceDoc.Descendants().Single(e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "{Binding ComboText}");
        XElement accText = practiceDoc.Descendants().Single(e => e.Name.LocalName == "TextBlock" && e.Attribute("Text")?.Value == "{Binding AccuracyText}");
        Assert.Null(comboText.Attribute("AutomationProperties.LiveSetting"));
        Assert.Null(accText.Attribute("AutomationProperties.LiveSetting"));

        // SettingsView.xaml: immediate root Grid VisualStateManager, aligned MinWindowWidth="728", HeadingLevel L1/L2, Auto Fingering controls.
        string settingsXaml = File.ReadAllText(Path.Combine(appRoot, "Views", "SettingsView.xaml"));
        Assert.Contains("SettingsShowFingeringsToggle", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsDefaultHandSizeComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsDefaultFingeringDepthComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SettingsDefaultHandScopeComboBox", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("AdaptiveTrigger", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("MinWindowWidth=\"728\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.HeadingLevel=\"Level1\"", settingsXaml, StringComparison.Ordinal);

        XDocument settingsDoc = XDocument.Load(Path.Combine(appRoot, "Views", "SettingsView.xaml"));
        XElement settingsRootChild = settingsDoc.Root!.Elements().First();
        Assert.Equal("Grid", settingsRootChild.Name.LocalName);
        Assert.Contains(settingsRootChild.Elements(), e => e.Name.LocalName == "VisualStateManager.VisualStateGroups");

        string controlsXaml = File.ReadAllText(Path.Combine(appRoot, "Styles", "Fluent2Controls.xaml"));
        Assert.Contains("AutomationProperties.HeadingLevel", controlsXaml, StringComparison.Ordinal);

        string notices = AppLinks.ReadThirdPartyNotices();
        Assert.Contains("pianoplayer", notices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Marco Musy", notices, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PracticeViewModel_BarRangeUndo_RestoresBarRangeBadge_AndTwoWayInfoBarCloseClearsState()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        var settingsStore = new SettingsStore(_scratchRoot);
        var library = new LibraryService(_scratchRoot);
        using var engine = new PracticeEngine(new FakePracticeClock());
        using var vm = new PracticeViewModel(engine, settingsStore, new AppSettings(), static () => { }, null, library);

        SongModel song = CreateTwoHandScaleSong("song-bar-undo", includeMusicXmlFingerings: false);
        vm.LoadSong(song);

        AutoFingeringDialogViewModel? dlg = vm.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dlg);
        dlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg.HandSizeOptions, HandSize.L);
        dlg.SelectedRangeModeIndex = 1; // BarRange
        dlg.StartBar = 1;
        dlg.EndBar = 1;
        AutoFingeringResult? rangeResult = await dlg.ExecuteAsync();
        Assert.NotNull(rangeResult);
        Assert.Equal(1, rangeResult!.StartBar);
        Assert.Equal(1, rangeResult.EndBar);

        await vm.ApplyAutoFingeringResultAsync(rangeResult);
        Assert.Contains("Bars 1–1", vm.ActiveFingeringBadgeText, StringComparison.Ordinal);

        await vm.ClearFingeringsAsync();
        Assert.False(vm.HasActiveFingerings);
        Assert.Equal(string.Empty, vm.ActiveFingeringBadgeText);

        await vm.UndoFingeringChangeAsync();
        Assert.True(vm.HasActiveFingerings);
        Assert.Contains("Bars 1–1", vm.ActiveFingeringBadgeText, StringComparison.Ordinal);

        // Simulating WinUI TwoWay InfoBar X close resets state cleanly without detaching future opens.
        Assert.True(vm.HasFingeringInfoBar);
        vm.HasFingeringInfoBar = false;
        Assert.Equal(string.Empty, vm.FingeringInfoBarTitle);
        Assert.Equal(string.Empty, vm.FingeringInfoBarMessage);
        Assert.False(vm.CanUndoFingering);

        await vm.QuickAutoFingeringAsync();
        Assert.True(vm.HasFingeringInfoBar);
        Assert.False(string.IsNullOrWhiteSpace(vm.FingeringInfoBarMessage));
    }

    [Fact]
    public async Task MusicXmlReapplyTransitions_HandSizeDepthScopeBarRange_UndoBetweenSettings_AndResetDefaults_StaySynchronized()
    {
        string settingsDir = Path.Combine(_scratchRoot, "xml_reapply_settings");
        string libDir = Path.Combine(_scratchRoot, "xml_reapply_lib");
        string histDir = Path.Combine(_scratchRoot, "xml_reapply_hist");
        var settingsStore = new SettingsStore(settingsDir);
        var libraryService = new LibraryService(libDir);
        var historyStore = new RunHistoryStore(histDir, libraryService);
        string xmlPath = WriteWideThreeBarMusicXmlWithPartialFingerings(Path.Combine(_scratchRoot, "wide_3bar.musicxml"));
        SongImportResult imported = libraryService.ImportFile(xmlPath);
        Assert.True(imported.IsSuccess, imported.ErrorMessage);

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

        Assert.Equal("Original (MusicXML)", mainVm.Library.SelectedSongFingeringStatusText);
        await mainVm.Library.PracticeSelectedSongCommand.ExecuteAsync(null);
        PracticeViewModel practice = mainVm.Practice;
        SongModel song = engine.CurrentSong!;
        var originalAnchors = new Dictionary<int, byte>(song.NoteFingerings!);
        Assert.True(originalAnchors.Count >= 3 && originalAnchors.Count < song.Notes.Count);

        // Fresh MusicXML load: badge is MusicXML, dialog defaults to KeepAsAnchors (0) and shows MusicXML summary.
        Assert.True(practice.HasActiveFingerings);
        Assert.False(practice.IsAutoFingeringApplied);
        Assert.Equal("MusicXML", practice.ActiveFingeringBadgeText);
        Assert.Contains("MusicXML", practice.AutoFingeringToolTip, StringComparison.Ordinal);
        Assert.Contains("MusicXML", practice.AutoFingeringAutomationName, StringComparison.Ordinal);

        AutoFingeringDialogViewModel? freshDlg = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(freshDlg);
        Assert.Equal(0, freshDlg!.SelectedExistingPolicyIndex);
        Assert.False(freshDlg.IsAdvancedExpanded);
        Assert.Contains("MusicXML", freshDlg.CurrentAppliedSummary, StringComparison.Ordinal);

        // 1. Fresh MusicXML QuickAutoFingering preserves original anchors and enables auto-applied state.
        int v = practice.FingeringNotificationVersion;
        await practice.QuickAutoFingeringAsync();
        Assert.Equal(v + 1, practice.FingeringNotificationVersion);
        Assert.True(practice.IsAutoFingeringApplied);
        Assert.True(practice.CanRestoreOriginalFingerings);
        foreach (KeyValuePair<int, byte> anchor in originalAnchors)
        {
            Assert.Equal(anchor.Value, engine.EffectiveNoteFingerings![anchor.Key]);
        }

        // 2. HandSize chain XXS -> M -> XXL on MusicXML: defaults to ReplaceAll (1), zero KeepAsAnchors no-op, real diffs!
        var mapsBySize = new Dictionary<HandSize, Dictionary<int, byte>>();
        foreach (HandSize size in new[] { HandSize.XXS, HandSize.M, HandSize.XXL })
        {
            AutoFingeringDialogViewModel? dlg = practice.CreateAutoFingeringDialogViewModel();
            Assert.NotNull(dlg);
            Assert.Equal(1, dlg!.SelectedExistingPolicyIndex);
            dlg.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg.HandSizeOptions, size);
            dlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(dlg.DepthOptions, 0);
            dlg.SelectedHandScopeIndex = 0; // BothHands
            AutoFingeringResult? res = await dlg.ExecuteAsync();
            Assert.NotNull(res);
            Assert.Equal(0, res!.AnchoredNoteCount);
            int prevVer = practice.FingeringNotificationVersion;
            await practice.ApplyAutoFingeringResultAsync(res);
            Assert.Equal(prevVer + 1, practice.FingeringNotificationVersion);
            Assert.Equal($"Hand {size} · Auto", practice.ActiveFingeringBadgeText);
            Assert.Equal($"Auto (Hand {size} · Auto)", mainVm.Library.SelectedSongFingeringStatusText);
            Assert.Equal(size, mainVm.Settings.SelectedDefaultHandSize!.Size);
            Assert.Equal(size, settingsStore.Load().DefaultHandSize);
            mapsBySize[size] = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        }
        Assert.True(AutoFingeringResult.CountChangedNotes(mapsBySize[HandSize.XXS], mapsBySize[HandSize.M]) > 0);
        Assert.True(AutoFingeringResult.CountChangedNotes(mapsBySize[HandSize.XXS], mapsBySize[HandSize.XXL]) > 0);

        // 3. Depth chain Auto (0) -> 5 -> 9: IsAdvancedExpanded collapses for Auto and expands for 5/9, badge updates each step.
        foreach (int depth in new[] { 0, 5, 9 })
        {
            AutoFingeringDialogViewModel? dlg = practice.CreateAutoFingeringDialogViewModel();
            Assert.NotNull(dlg);
            if (depth == 0)
            {
                Assert.False(dlg!.IsAdvancedExpanded);
            }
            dlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dlg.HandSizeOptions, HandSize.M);
            dlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(dlg.DepthOptions, depth);
            AutoFingeringResult? res = await dlg.ExecuteAsync();
            Assert.NotNull(res);
            int prevVer = practice.FingeringNotificationVersion;
            await practice.ApplyAutoFingeringResultAsync(res!);
            Assert.Equal(prevVer + 1, practice.FingeringNotificationVersion);
            string expectedDepthToken = depth == 0 ? "Auto" : $"Depth {depth}";
            Assert.Equal($"Hand M · {expectedDepthToken}", practice.ActiveFingeringBadgeText);
            Assert.Equal(depth, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
            Assert.Equal(depth, settingsStore.Load().DefaultAutoFingeringDepth);
        }
        AutoFingeringDialogViewModel? afterDepth9Dlg = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(afterDepth9Dlg);
        Assert.True(afterDepth9Dlg!.IsAdvancedExpanded);
        Assert.Equal(9, afterDepth9Dlg.SelectedDepth.Depth);

        // 4. HandScope chain BothHands -> RightOnly -> LeftOnly -> BothHands: non-targeted hand stays intact while targeted hand recomputes.
        AutoFingeringDialogViewModel? bothXxsDlg = practice.CreateAutoFingeringDialogViewModel();
        bothXxsDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(bothXxsDlg.HandSizeOptions, HandSize.XXS);
        bothXxsDlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(bothXxsDlg.DepthOptions, 0);
        bothXxsDlg.SelectedHandScopeIndex = 0; // BothHands
        await practice.ApplyAutoFingeringResultAsync((await bothXxsDlg.ExecuteAsync())!);
        var afterBothXxs = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);

        AutoFingeringDialogViewModel? rhXxlDlg = practice.CreateAutoFingeringDialogViewModel();
        rhXxlDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(rhXxlDlg.HandSizeOptions, HandSize.XXL);
        rhXxlDlg.SelectedHandScopeIndex = 1; // RightOnly
        await practice.ApplyAutoFingeringResultAsync((await rhXxlDlg.ExecuteAsync())!);
        var afterRhXxl = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        Assert.Equal("Hand XXL · Auto · RH", practice.ActiveFingeringBadgeText);
        // LH notes stayed identical to XXS while RH notes recomputed.
        int rhChanged = 0;
        for (int i = 0; i < song.Notes.Count; i++)
        {
            if (song.Notes[i].DefaultHand == HandAssignment.Left)
            {
                Assert.Equal(afterBothXxs[i], afterRhXxl[i]);
            }
            else if (afterBothXxs[i] != afterRhXxl[i])
            {
                rhChanged++;
            }
        }
        Assert.True(rhChanged > 0);

        AutoFingeringDialogViewModel? lhXxlDlg = practice.CreateAutoFingeringDialogViewModel();
        lhXxlDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(lhXxlDlg.HandSizeOptions, HandSize.XXL);
        lhXxlDlg.SelectedHandScopeIndex = 2; // LeftOnly
        await practice.ApplyAutoFingeringResultAsync((await lhXxlDlg.ExecuteAsync())!);
        var afterLhXxl = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        Assert.Equal("Hand XXL · Auto · LH", practice.ActiveFingeringBadgeText);
        int lhChanged = 0;
        for (int i = 0; i < song.Notes.Count; i++)
        {
            if (song.Notes[i].DefaultHand == HandAssignment.Right)
            {
                Assert.Equal(afterRhXxl[i], afterLhXxl[i]);
            }
            else if (afterRhXxl[i] != afterLhXxl[i])
            {
                lhChanged++;
            }
        }
        Assert.True(lhChanged > 0);

        // 5. Measure Range chain Whole Song (XXS) -> Bar Range 2–3 (XXL) -> Whole Song (M).
        AutoFingeringDialogViewModel? wholeXxsDlg = practice.CreateAutoFingeringDialogViewModel();
        wholeXxsDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(wholeXxsDlg.HandSizeOptions, HandSize.XXS);
        wholeXxsDlg.SelectedHandScopeIndex = 0; // BothHands
        wholeXxsDlg.SelectedRangeModeIndex = 0; // Whole Song
        await practice.ApplyAutoFingeringResultAsync((await wholeXxsDlg.ExecuteAsync())!);
        var wholeXxsMap = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        Assert.DoesNotContain("Bars", practice.ActiveFingeringBadgeText, StringComparison.Ordinal);

        AutoFingeringDialogViewModel? rangeDlg = practice.CreateAutoFingeringDialogViewModel();
        rangeDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(rangeDlg.HandSizeOptions, HandSize.XXL);
        rangeDlg.SelectedRangeModeIndex = 1; // Bar Range
        rangeDlg.StartBar = 2;
        rangeDlg.EndBar = 3;
        await practice.ApplyAutoFingeringResultAsync((await rangeDlg.ExecuteAsync())!);
        var rangeXxlMap = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        Assert.Contains("Bars 2–3", practice.ActiveFingeringBadgeText, StringComparison.Ordinal);
        Assert.Contains("Bars 2–3", practice.FingeringInfoBarMessage, StringComparison.Ordinal);

        long bar2Start = song.Bars[1].StartTick;
        int outerChanged = 0, innerChanged = 0;
        for (int i = 0; i < song.Notes.Count; i++)
        {
            bool inRange = song.Notes[i].StartTick >= bar2Start;
            if (!inRange && wholeXxsMap[i] != rangeXxlMap[i])
            {
                outerChanged++;
            }
            if (inRange && wholeXxsMap[i] != rangeXxlMap[i])
            {
                innerChanged++;
            }
        }
        Assert.Equal(0, outerChanged);
        Assert.True(innerChanged > 0);

        AutoFingeringDialogViewModel? wholeBackDlg = practice.CreateAutoFingeringDialogViewModel();
        wholeBackDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(wholeBackDlg.HandSizeOptions, HandSize.M);
        wholeBackDlg.SelectedRangeModeIndex = 0; // Whole Song
        await practice.ApplyAutoFingeringResultAsync((await wholeBackDlg.ExecuteAsync())!);
        Assert.DoesNotContain("Bars", practice.ActiveFingeringBadgeText, StringComparison.Ordinal);
        Assert.Equal("Hand M · Auto", practice.ActiveFingeringBadgeText);

        // 6. Undo after re-applying a second setting reverts badge, Library status, sidecar & increments FingeringNotificationVersion.
        AutoFingeringDialogViewModel? stepADlg = practice.CreateAutoFingeringDialogViewModel();
        stepADlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(stepADlg.HandSizeOptions, HandSize.XXS);
        stepADlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(stepADlg.DepthOptions, 6);
        stepADlg.SelectedHandScopeIndex = 1; // RightOnly
        await practice.ApplyAutoFingeringResultAsync((await stepADlg.ExecuteAsync())!);
        var stepAMap = new Dictionary<int, byte>(engine.EffectiveNoteFingerings!);
        Assert.Equal("Hand XXS · Depth 6 · RH", practice.ActiveFingeringBadgeText);

        AutoFingeringDialogViewModel? stepBDlg = practice.CreateAutoFingeringDialogViewModel();
        stepBDlg!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(stepBDlg.HandSizeOptions, HandSize.XXL);
        stepBDlg.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(stepBDlg.DepthOptions, 9);
        stepBDlg.SelectedHandScopeIndex = 0; // BothHands
        await practice.ApplyAutoFingeringResultAsync((await stepBDlg.ExecuteAsync())!);
        Assert.Equal("Hand XXL · Depth 9", practice.ActiveFingeringBadgeText);

        int verBeforeUndo = practice.FingeringNotificationVersion;
        await practice.UndoFingeringChangeAsync();
        Assert.Equal(verBeforeUndo + 1, practice.FingeringNotificationVersion);
        Assert.Equal("Hand XXS · Depth 6 · RH", practice.ActiveFingeringBadgeText);
        Assert.Equal("Auto (Hand XXS · Depth 6 · RH)", mainVm.Library.SelectedSongFingeringStatusText);
        Assert.Equal(0, AutoFingeringResult.CountChangedNotes(stepAMap, engine.EffectiveNoteFingerings));

        // Notification version bumps monotonically across Clear, Restore, Undo, and Library Clear/Undo.
        int verBeforeClear = practice.FingeringNotificationVersion;
        await practice.ClearFingeringsAsync();
        Assert.Equal(verBeforeClear + 1, practice.FingeringNotificationVersion);

        await practice.RestoreOriginalMusicXmlFingeringsAsync();
        Assert.Equal(verBeforeClear + 2, practice.FingeringNotificationVersion);
        Assert.Equal("MusicXML", practice.ActiveFingeringBadgeText);

        await practice.UndoFingeringChangeAsync();
        Assert.Equal(verBeforeClear + 3, practice.FingeringNotificationVersion);

        // Library Clear & Undo bump BannerNotificationVersion.
        mainVm.NavigateToLibraryCommand.Execute(null);
        await practice.QuickAutoFingeringAsync();
        int libVer = mainVm.Library.BannerNotificationVersion;
        await mainVm.Library.ClearSelectedSongFingeringsAsync();
        Assert.Equal(libVer + 1, mainVm.Library.BannerNotificationVersion);
        await mainVm.Library.UndoLastFingeringChangeAsync();
        Assert.Equal(libVer + 2, mainVm.Library.BannerNotificationVersion);

        // 7. Error case (LeftOnly on RH-only song) bumps FingeringNotificationVersion and sets IsFingeringInfoBarError.
        SongModel rhOnlySong = CreateSingleHandSong("rh-only-error", HandAssignment.Right, noteCount: 8);
        practice.LoadSong(rhOnlySong);
        mainVm.Settings.SelectedDefaultFingeringHandScope = AutoFingeringOptionLists.FindHandScopeOption(
            mainVm.Settings.FingeringHandScopeOptions, AutoFingeringHandScope.LeftOnly);
        int verBeforeErr = practice.FingeringNotificationVersion;
        await practice.QuickAutoFingeringAsync();
        Assert.Equal(verBeforeErr + 1, practice.FingeringNotificationVersion);
        Assert.True(practice.HasFingeringInfoBar);
        Assert.True(practice.IsFingeringInfoBarError);

        // 8. Settings.ResetToDefaultsCommand resets HandSize, Depth, HandScope, ShowFingerings, and updates Practice tooltip!
        mainVm.Settings.ShowFingerings = false;
        mainVm.Settings.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(HandSize.M, mainVm.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(0, mainVm.Settings.SelectedDefaultFingeringDepth!.Depth);
        Assert.Equal(AutoFingeringHandScope.BothHands, mainVm.Settings.SelectedDefaultFingeringHandScope!.Scope);
        Assert.True(mainVm.Settings.ShowFingerings);
        Assert.True(practice.ShowFingerings);
        Assert.Contains("Hand M · Auto", practice.AutoFingeringToolTip, StringComparison.Ordinal);

        // 9. Legacy v1.3.0 library.json entry (null AutoFingeringHandScope) formats cleanly in Library & Practice.
        string legacyLibDir = Path.Combine(_scratchRoot, "legacy_ui_lib");
        Directory.CreateDirectory(legacyLibDir);
        string legacyMidi = WriteSimpleTwoTrackMidi(Path.Combine(legacyLibDir, "legacy.mid"));
        Assert.True(File.Exists(legacyMidi));
        File.WriteAllText(Path.Combine(legacyLibDir, "library.json"), """
            [
              {
                "id": "legacyui01",
                "title": "Legacy UI Song",
                "fileName": "legacy.mid",
                "durationMs": 2000.0,
                "trackCount": 2,
                "noteCount": 6,
                "importedUtc": "2026-01-01T00:00:00Z",
                "hasAutoFingerings": true,
                "autoFingeringHandSize": "L",
                "autoFingeringDepth": 7,
                "autoFingeringNoteCount": 6
              }
            ]
            """);
        Directory.CreateDirectory(Path.Combine(legacyLibDir, "Fingerings"));
        File.WriteAllText(Path.Combine(legacyLibDir, "Fingerings", "legacyui01.fingerings.json"), """{"0":1,"1":2,"2":3,"3":1,"4":5,"5":1}""");

        var legacyLibSvc = new LibraryService(legacyLibDir);
        using var legacyLibVm = new LibraryViewModel(legacyLibSvc);
        Assert.Equal("Auto (Hand L · Depth 7)", legacyLibVm.SelectedSongFingeringStatusText);
        SongModel parsedLegacy = legacyLibSvc.ParseSongFile(legacyMidi).Song! with
        {
            Id = "legacyui01"
        };
        using var legacyEngine = new PracticeEngine(new FakePracticeClock());
        using var legacyPractice = new PracticeViewModel(legacyEngine, new SettingsStore(Path.Combine(_scratchRoot, "legacy_ui_settings")), new AppSettings(), static () => { }, null, legacyLibSvc);
        legacyPractice.LoadSong(parsedLegacy);
        Assert.Equal("Hand L · Depth 7", legacyPractice.ActiveFingeringBadgeText);
    }

    [Fact]
    public async Task CanRunAutoFingering_GatesReentrancyDuringAsyncGeneration_AndBlocksCtrlShiftF()
    {
        string settingsDir = Path.Combine(_scratchRoot, "reentrancy_settings");
        string libDir = Path.Combine(_scratchRoot, "reentrancy_lib");
        string histDir = Path.Combine(_scratchRoot, "reentrancy_hist");
        var settingsStore = new SettingsStore(settingsDir);
        settingsStore.Save(new AppSettings { DefaultAutoFingeringDepth = 8 });
        var libraryService = new LibraryService(libDir);
        var historyStore = new RunHistoryStore(histDir, libraryService);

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

        PracticeViewModel practice = mainVm.Practice;
        practice.UseAsyncBackgroundWork = true;

        // Before loading any song, CanRunAutoFingering must be false and Ctrl+Shift+F must not fire.
        int dialogRequests = 0;
        mainVm.AutoFingeringDialogRequested += () => dialogRequests++;
        mainVm.NavigateToPracticeCommand.Execute(null);
        Assert.False(practice.CanRunAutoFingering);
        Assert.False(mainVm.HandleKeyDown(AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.None));
        Assert.Equal(0, dialogRequests);

        // Load a song large enough for an async background Task.Run pass at Depth 8.
        SongModel song = CreateSingleHandSong("async-reentrancy", HandAssignment.Right, noteCount: 256);
        practice.LoadSong(song);
        Assert.True(practice.CanRunAutoFingering);

        var canRunHistory = new List<bool>();
        bool observedGenerating = false;
        bool observedBusy = false;
        bool shortcutBlockedDuringGen = false;
        Task? reentrantQuickTask = null;

        practice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PracticeViewModel.CanRunAutoFingering))
            {
                canRunHistory.Add(practice.CanRunAutoFingering);
                if (!practice.CanRunAutoFingering)
                {
                    observedGenerating = practice.IsGeneratingFingerings;
                    observedBusy = practice.IsBusyIndicatorVisible;
                    shortcutBlockedDuringGen = !mainVm.HandleKeyDown(AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.None);
                    reentrantQuickTask = practice.QuickAutoFingeringAsync();
                }
            }
        };

        int notifyBefore = practice.FingeringNotificationVersion;
        await practice.QuickAutoFingeringAsync();
        if (reentrantQuickTask is not null)
        {
            await reentrantQuickTask;
        }

        Assert.True(observedGenerating);
        Assert.True(observedBusy);
        Assert.True(shortcutBlockedDuringGen);
        Assert.Equal(0, dialogRequests);
        Assert.Equal([false, true], canRunHistory);
        Assert.False(practice.IsGeneratingFingerings);
        Assert.True(practice.CanRunAutoFingering);
        Assert.Equal(notifyBefore + 1, practice.FingeringNotificationVersion);

        // After completion, Ctrl+Shift+F routes cleanly again.
        Assert.True(mainVm.HandleKeyDown(AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.None));
        Assert.Equal(1, dialogRequests);

        // Cancellation also cleanly restores CanRunAutoFingering = true.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await practice.QuickAutoFingeringAsync(cts.Token);
        Assert.False(practice.IsGeneratingFingerings);
        Assert.True(practice.CanRunAutoFingering);
    }

    [Fact]
    public void AutoFingeringFormatting_AndSettingsCombos_WorkAcrossAllEightLocales_IncludingTwoWayReset()
    {
        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        CultureInfo prevUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            string settingsDir = Path.Combine(_scratchRoot, "l10n_af_settings");
            var settingsStore = new SettingsStore(settingsDir);
            settingsStore.Save(new AppSettings
            {
                DefaultHandSize = HandSize.XL,
                DefaultAutoFingeringDepth = 7,
                DefaultAutoFingeringHandScope = AutoFingeringHandScope.LeftOnly
            });
            using var midiIn = new FakeMidiInput();
            using var midiOut = new FakeMidiOutput();
            using var devMgr = new MidiDeviceManager(midiIn, midiOut, settingsStore, debounceDelay: TimeSpan.FromMilliseconds(10), enableBackgroundPolling: false, ownsDevices: false);
            var settingsVm = new SettingsViewModel(devMgr, settingsStore.Load(), settingsStore.Update, () => settingsStore.Reset(), static () => { });

            // Simulate WinUI ComboBox TwoWay binding clearing SelectedItem when ItemsSource resets during language change.
            settingsVm.PropertyChanged += (_, e) =>
            {
                switch (e.PropertyName)
                {
                    case nameof(SettingsViewModel.HandSizeOptions):
                        settingsVm.SelectedDefaultHandSize = null;
                        break;
                    case nameof(SettingsViewModel.FingeringDepthOptions):
                        settingsVm.SelectedDefaultFingeringDepth = null;
                        break;
                    case nameof(SettingsViewModel.FingeringHandScopeOptions):
                        settingsVm.SelectedDefaultFingeringHandScope = null;
                        break;
                }
            };

            string[] locales = ["en-US", "zh-CN", "ja-JP", "ko-KR", "es-ES", "fr-FR", "de-DE", "ar-SA"];
            var dummyResult = new AutoFingeringResult(
                new Dictionary<int, byte> { [0] = 1, [1] = 2 },
                AnnotatedNoteCount: 24,
                AnchoredNoteCount: 4,
                RightHandCount: 12,
                LeftHandCount: 12,
                HandSize: HandSize.L,
                Depth: 7,
                HandScope: AutoFingeringHandScope.RightOnly,
                ExistingPolicy: ExistingFingeringPolicy.KeepAsAnchors,
                StartBar: 2,
                EndBar: 4);

            foreach (string tag in locales)
            {
                LocalizationService.Instance.ApplyLanguage(tag);
                settingsVm.RefreshLocalizedStrings();

                Assert.Equal(HandSize.XL, settingsVm.SelectedDefaultHandSize?.Size);
                Assert.Equal(7, settingsVm.SelectedDefaultFingeringDepth?.Depth);
                Assert.Equal(AutoFingeringHandScope.LeftOnly, settingsVm.SelectedDefaultFingeringHandScope?.Scope);

                string summaryBoth = AutoFingeringOptionLists.FormatAppliedSummary(HandSize.M, 0, AutoFingeringHandScope.BothHands);
                string summaryScopedRange = AutoFingeringOptionLists.FormatAppliedSummary(HandSize.XXL, 9, AutoFingeringHandScope.RightOnly, 2, 4);
                string appliedMsg = AutoFingeringOptionLists.FormatAppliedInfoMessage(dummyResult, changedNoteCount: 10, hadPriorFingerings: false, out string appliedTitle);
                string updatedMsg = AutoFingeringOptionLists.FormatAppliedInfoMessage(dummyResult, changedNoteCount: 10, hadPriorFingerings: true, out string updatedTitle);
                string unchangedMsg = AutoFingeringOptionLists.FormatAppliedInfoMessage(dummyResult, changedNoteCount: 0, hadPriorFingerings: true, out string unchangedTitle);

                foreach (string text in new[] { summaryBoth, summaryScopedRange, appliedTitle, appliedMsg, updatedTitle, updatedMsg, unchangedTitle, unchangedMsg })
                {
                    Assert.False(string.IsNullOrWhiteSpace(text), $"Blank localized output for '{tag}'.");
                    Assert.DoesNotContain("{0}", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("{1}", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("{2}", text, StringComparison.Ordinal);
                    Assert.DoesNotContain("{3}", text, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            CultureInfo.CurrentUICulture = prevUiCulture;
            LocalizationService.Instance.ApplyLanguage("en-US");
        }
    }

    private static SongModel CreateSingleHandSong(string id, HandAssignment hand, int noteCount)
    {
        int[] pattern = hand == HandAssignment.Right ? [60, 64, 67, 72, 69, 65, 62, 67] : [36, 43, 48, 52, 48, 43, 40, 45];
        var notes = new SongNote[noteCount];
        for (int i = 0; i < noteCount; i++)
        {
            long tick = i * 240L;
            notes[i] = new SongNote(i, 0, 0, pattern[i % pattern.Length], 90, tick, 240, tick, 240.0, hand);
        }
        long totalTicks = Math.Max(1920L, noteCount * 240L);
        int barCount = (int)((totalTicks + 1919) / 1920);
        var bars = new BarMarker[barCount];
        for (int b = 0; b < barCount; b++)
        {
            bars[b] = new BarMarker(b + 1, b * 1920L, 1920L, b * 1920.0, (b + 1) * 1920.0, 4, 4);
        }
        return new SongModel(
            id, "Single Hand Test", $"{id}.mid", 1, 480, totalTicks, totalTicks, 0,
            [new SongTrack(0, "Track 1", noteCount, 0, pattern.Average(), pattern.Min(), pattern.Max(), hand)],
            notes,
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            bars);
    }

    private static string WriteWideThreeBarMusicXmlWithPartialFingerings(string path)
    {
        const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<score-partwise version="4.0">
  <work><work-title>Wide 3-Bar Anchored Arpeggio</work-title></work>
  <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
  <part id="P1">
    <measure number="1">
      <attributes>
        <divisions>2</divisions>
        <key><fifths>0</fifths></key>
        <time><beats>4</beats><beat-type>4</beat-type></time>
        <staves>2</staves>
        <clef number="1"><sign>G</sign><line>2</line></clef>
        <clef number="2"><sign>F</sign><line>4</line></clef>
      </attributes>
      <direction><sound tempo="120"/></direction>
      <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff><notations><technical><fingering>1</fingering></technical></notations></note>
      <note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>G</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff><notations><technical><fingering>3</fingering></technical></notations></note>
      <note><pitch><step>C</step><octave>5</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>G</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>A</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <backup><duration>8</duration></backup>
      <note><pitch><step>C</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff><notations><technical><fingering>5</fingering></technical></notations></note>
      <note><pitch><step>G</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>C</step><octave>3</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>E</step><octave>3</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
    </measure>
    <measure number="2">
      <note><pitch><step>D</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>F</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>A</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>D</step><octave>5</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>B</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>G</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>E</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>C</step><octave>5</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <backup><duration>8</duration></backup>
      <note><pitch><step>G</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>C</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>A</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>E</step><octave>3</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
    </measure>
    <measure number="3">
      <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>G</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>E</step><octave>5</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>C</step><octave>5</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>A</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>F</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>D</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration><voice>1</voice><type>eighth</type><staff>1</staff></note>
      <backup><duration>8</duration></backup>
      <note><pitch><step>F</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>C</step><octave>3</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>G</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
      <note><pitch><step>C</step><octave>2</octave></pitch><duration>2</duration><voice>2</voice><type>quarter</type><staff>2</staff></note>
    </measure>
  </part>
</score-partwise>
""";
        File.WriteAllText(path, xml);
        return path;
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

    private static string WriteWideIntervalMidi(string path)
    {
        using var ms = new MemoryStream();
        ms.Write("MThd"u8);
        ms.Write([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);

        static void WriteTrack(Stream s, byte[] data)
        {
            s.Write("MTrk"u8);
            int len = data.Length;
            s.Write([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            s.Write(data);
        }

        // Wide arpeggiated intervals (C4-E4-G4-C5-G4-E4-C4-A4) where XXS vs XXL hand spans yield distinct fingerings.
        var rhBytes = new List<byte> { 0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20 };
        byte[] rhPitches = [60, 64, 67, 72, 67, 64, 60, 69, 62, 65, 69, 74, 71, 67, 64, 60];
        foreach (byte pitch in rhPitches)
        {
            rhBytes.AddRange([0x00, 0x90, pitch, 90, 0x81, 0x70, 0x80, pitch, 0]);
        }
        rhBytes.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var lhBytes = new List<byte>();
        byte[] lhPitches = [36, 43, 48, 52, 48, 43, 36, 45];
        foreach (byte pitch in lhPitches)
        {
            lhBytes.AddRange([0x00, 0x90, pitch, 90, 0x83, 0x60, 0x80, pitch, 0]);
        }
        lhBytes.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        WriteTrack(ms, [.. rhBytes]);
        WriteTrack(ms, [.. lhBytes]);
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }
}
