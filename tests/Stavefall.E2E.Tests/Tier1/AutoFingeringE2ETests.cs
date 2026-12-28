using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Input;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AutoFingeringE2ETests
{
    private const int SheetWidth = 1280;
    private const int SheetHeight = 360;
    private const int FallingWidth = 1280;
    private const int FallingHeight = 420;

    [Fact]
    public async Task T1_AF_01_StarterSongMidi_AutoFingeringLifecycle_GeneratesQuantizesRendersPersistsUndoesAndClears()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        var initialSettings = E2EAppHarness.FullToolbarPlayAlongSettings with
        {
            ViewMode = PracticeViewMode.SplitView,
            ShowNoteNames = false,
            ShowFingerings = true,
            DefaultHandSize = HandSize.M,
            DefaultAutoFingeringDepth = AutoFingeringOptions.DefaultDepth,
            HasSeenAutoFingeringTip = false
        };

        using var harness = new E2EAppHarness("t1_af_01", initialSettings: initialSettings);
        LibrarySongItemViewModel starterItem = ImportEmbeddedStarterSong(harness, "05. Ode to Joy (Beethoven).mid");
        Assert.False(harness.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.Equal(LocalizationService.GetString("Library_FingeringsStatusNone"), harness.ViewModel.Library.SelectedSongFingeringStatusText);

        // Open StarterSong in Practice SplitView -> unfingered baseline + first-run discovery TeachingTip.
        await harness.ViewModel.Library.PracticeSongAsync(starterItem);
        PracticeViewModel practice = harness.ViewModel.Practice;
        SongModel? loadedSong = harness.Engine.CurrentSong;
        Assert.NotNull(loadedSong);
        Assert.Equal(PracticeViewMode.SplitView, practice.SelectedViewMode.Mode);
        Assert.False(practice.HasActiveFingerings);
        Assert.False(practice.CanRestoreOriginalFingerings);
        Assert.True(practice.IsAutoFingeringTipOpen);
        Assert.NotNull(practice.CurrentQuantizedScore);
        Assert.Equal(0, CountQuantizedFingerings(practice.CurrentQuantizedScore!));

        // Dismiss tip and verify persistence flag.
        practice.DismissAutoFingeringTip();
        Assert.False(practice.IsAutoFingeringTipOpen);
        Assert.True(harness.SettingsStore.Load().HasSeenAutoFingeringTip);

        // Capture unfingered baseline frames on SheetMusic & FallingNotes.
        harness.Engine.SetMode(PracticeMode.Listen);
        harness.Engine.SetCountInEnabled(false);
        harness.Engine.Play();
        harness.StepAndPump(0.0);

        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap sheetBefore = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap fallingBefore = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);

        // Quick Auto Fingering -> generates fingerings, quantizes score, saves sidecar, updates Library status, enables Undo.
        await practice.QuickAutoFingeringAsync();
        Assert.True(practice.HasActiveFingerings);
        Assert.False(practice.CanRestoreOriginalFingerings);
        Assert.True(practice.HasFingeringInfoBar);
        Assert.False(practice.IsFingeringInfoBarError);
        Assert.True(practice.CanUndoFingering);

        IReadOnlyDictionary<int, byte>? generated = harness.Engine.EffectiveNoteFingerings;
        Assert.NotNull(generated);
        Assert.Equal(loadedSong!.Notes.Count, generated!.Count);
        Assert.All(generated.Values, static f => Assert.InRange(f, (byte)1, (byte)5));

        int quantizedCount = CountQuantizedFingerings(practice.CurrentQuantizedScore!);
        Assert.True(quantizedCount >= 8, $"Expected fingered events in quantized StarterSong score, got {quantizedCount}.");

        string sidecarPath = harness.LibraryService.GetSongFingeringsFilePath(loadedSong.Id);
        Assert.True(File.Exists(sidecarPath), $"Expected fingering sidecar file at '{sidecarPath}'.");
        LibraryEntry? entryAfterGen = harness.LibraryService.GetById(loadedSong.Id);
        Assert.NotNull(entryAfterGen);
        Assert.True(entryAfterGen!.HasAutoFingerings);
        Assert.Equal(HandSize.M, entryAfterGen.AutoFingeringHandSize);
        Assert.Equal(AutoFingeringOptions.DefaultDepth, entryAfterGen.AutoFingeringDepth);
        Assert.True(harness.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.Contains("M", harness.ViewModel.Library.SelectedSongFingeringStatusText, StringComparison.Ordinal);

        // Render both SheetMusic and FallingNotes -> distinct fingering pixels vs baseline & vs ShowFingerings=false.
        renderers.SyncFromViewModel();
        using SKBitmap sheetWithFingerings = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap fallingWithFingerings = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(sheetBefore, sheetWithFingerings) >= 40);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(fallingBefore, fallingWithFingerings) >= 20);

        practice.ShowFingerings = false;
        renderers.SyncFromViewModel();
        using SKBitmap sheetHidden = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap fallingHidden = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(sheetBefore, sheetHidden));
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(fallingBefore, fallingHidden));
        practice.ShowFingerings = true;
        renderers.SyncFromViewModel();

        // Undo immediately after generation -> reverts to unfingered state & removes sidecar.
        await practice.UndoFingeringChangeAsync();
        Assert.False(practice.HasActiveFingerings);
        Assert.False(practice.CanUndoFingering);
        Assert.False(File.Exists(sidecarPath));
        Assert.Equal(0, CountQuantizedFingerings(practice.CurrentQuantizedScore!));
        renderers.SyncFromViewModel();
        using SKBitmap sheetAfterUndo = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap fallingAfterUndo = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(sheetBefore, sheetAfterUndo));
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(fallingBefore, fallingAfterUndo));

        // Regenerate via AutoFingeringDialogViewModel with HandSize.S & Depth 6 so we verify sidecar persistence across restart!
        AutoFingeringDialogViewModel? dialogVm = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(dialogVm);
        dialogVm!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(dialogVm.HandSizeOptions, HandSize.S);
        dialogVm.SelectedDepth = AutoFingeringOptionLists.FindDepthOption(dialogVm.DepthOptions, 6);
        AutoFingeringResult? dialogResult = await dialogVm.ExecuteAsync();
        Assert.NotNull(dialogResult);
        await practice.ApplyAutoFingeringResultAsync(dialogResult!);
        Assert.True(File.Exists(sidecarPath));
        var expectedPersisted = new Dictionary<int, byte>(dialogResult!.Fingerings);

        // Restart app against the same TempDir -> sidecar automatically restores into Library, Engine, Quantizer, and Renderers.
        using E2EAppHarness restarted = harness.RecreateForRestart();
        LibrarySongItemViewModel restartedItem = Assert.Single(restarted.ViewModel.Library.Songs);
        restarted.ViewModel.Library.SelectedSong = restartedItem;
        Assert.True(restarted.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.Contains("S", restarted.ViewModel.Library.SelectedSongFingeringStatusText, StringComparison.Ordinal);

        await restarted.ViewModel.Library.PracticeSongAsync(restartedItem);
        PracticeViewModel restartedPractice = restarted.ViewModel.Practice;
        Assert.True(restartedPractice.HasActiveFingerings);
        Assert.False(restartedPractice.IsAutoFingeringTipOpen);
        Assert.NotNull(restarted.Engine.EffectiveNoteFingerings);
        Assert.Equal(expectedPersisted.Count, restarted.Engine.EffectiveNoteFingerings!.Count);
        foreach (KeyValuePair<int, byte> kvp in expectedPersisted)
        {
            Assert.Equal(kvp.Value, restarted.Engine.EffectiveNoteFingerings[kvp.Key]);
        }
        Assert.True(CountQuantizedFingerings(restartedPractice.CurrentQuantizedScore!) >= 8);

        restarted.Engine.SetMode(PracticeMode.Listen);
        restarted.Engine.SetCountInEnabled(false);
        restarted.Engine.Play();
        restarted.StepAndPump(0.0);

        using E2ERendererHost restartedRenderers = restarted.CreateRenderers();
        using SKBitmap restartedSheet = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap restartedFalling = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);

        // Clear removes all active fingerings & sidecar, rendering identically to ShowFingerings=false.
        await restartedPractice.ClearFingeringsAsync();
        Assert.False(restartedPractice.HasActiveFingerings);
        Assert.True(restartedPractice.CanUndoFingering);
        Assert.False(File.Exists(sidecarPath));
        Assert.Equal(0, CountQuantizedFingerings(restartedPractice.CurrentQuantizedScore!));

        restartedRenderers.SyncFromViewModel();
        using SKBitmap clearedSheet = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap clearedFalling = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(restartedSheet, clearedSheet) >= 40);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(restartedFalling, clearedFalling) >= 20);

        // Undo after Clear restores the saved sidecar & rendered fingerings cleanly.
        await restartedPractice.UndoFingeringChangeAsync();
        Assert.True(restartedPractice.HasActiveFingerings);
        Assert.True(File.Exists(sidecarPath));
        restartedRenderers.SyncFromViewModel();
        using SKBitmap restoredAfterClearSheet = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap restoredAfterClearFalling = HeadlessUiProbe.CaptureRendererFrame(restartedRenderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(restartedSheet, restoredAfterClearSheet));
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(restartedFalling, restoredAfterClearFalling));
    }

    [Fact]
    public async Task T1_AF_02_MusicXmlWithOriginalFingerings_AnchorReplaceClearPartialScopeUndoAndRestoreWorkEndToEnd()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        var initialSettings = E2EAppHarness.FullToolbarPlayAlongSettings with
        {
            ViewMode = PracticeViewMode.SplitView,
            ShowNoteNames = false,
            ShowFingerings = true,
            HasSeenAutoFingeringTip = true
        };

        using var harness = new E2EAppHarness("t1_af_02", initialSettings: initialSettings);
        string musicXmlPath = harness.TempDir.WriteText(
            Path.Combine("fixtures", "grand_staff_anchors.musicxml"),
            BuildGrandStaffMusicXmlWithPartialFingerings());

        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([musicXmlPath]));
        LibrarySongItemViewModel xmlItem = Assert.Single(harness.ViewModel.Library.Songs);
        harness.ViewModel.Library.SelectedSong = xmlItem;
        Assert.False(harness.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.Equal(LocalizationService.GetString("Library_FingeringsStatusOriginal"), harness.ViewModel.Library.SelectedSongFingeringStatusText);

        await harness.ViewModel.Library.PracticeSongAsync(xmlItem);
        PracticeViewModel practice = harness.ViewModel.Practice;
        SongModel? song = harness.Engine.CurrentSong;
        Assert.NotNull(song);
        Assert.NotNull(song!.NoteFingerings);
        Assert.True(song.NoteFingerings!.Count > 0 && song.NoteFingerings.Count < song.Notes.Count);
        var originalAnchors = new Dictionary<int, byte>(song.NoteFingerings);

        Assert.True(practice.HasActiveFingerings);
        Assert.False(practice.CanRestoreOriginalFingerings);
        Assert.Equal(originalAnchors.Count, CountQuantizedFingerings(practice.CurrentQuantizedScore!));

        harness.Engine.SetMode(PracticeMode.Listen);
        harness.Engine.SetCountInEnabled(false);
        harness.Engine.Play();
        harness.StepAndPump(0.0);

        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap originalSheet = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap originalFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);

        // 1. Run dialog with KeepAsAnchors -> preserves original MusicXML anchors & fills unfingered notes.
        AutoFingeringDialogViewModel? anchorDialog = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(anchorDialog);
        Assert.True(anchorDialog!.HasExistingFingerings);
        anchorDialog.SelectedExistingPolicyIndex = 0; // KeepAsAnchors
        AutoFingeringResult? anchoredResult = await anchorDialog.ExecuteAsync();
        Assert.NotNull(anchoredResult);
        Assert.Equal(originalAnchors.Count, anchoredResult!.AnchoredNoteCount);
        Assert.Equal(song.Notes.Count, anchoredResult.Fingerings.Count);
        foreach (KeyValuePair<int, byte> anchor in originalAnchors)
        {
            Assert.Equal(anchor.Value, anchoredResult.Fingerings[anchor.Key]);
        }

        await practice.ApplyAutoFingeringResultAsync(anchoredResult);
        Assert.True(practice.CanRestoreOriginalFingerings);
        Assert.Equal(song.Notes.Count, CountQuantizedFingerings(practice.CurrentQuantizedScore!));
        renderers.SyncFromViewModel();
        using SKBitmap anchoredSheet = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap anchoredFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(originalSheet, anchoredSheet) >= 20);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(originalFalling, anchoredFalling) >= 10);

        // 2. Clear suppresses ALL fingerings (including built-in MusicXML) in Engine, Quantizer, and both Renderers.
        await practice.ClearFingeringsAsync();
        Assert.False(practice.HasActiveFingerings);
        Assert.True(practice.CanRestoreOriginalFingerings);
        Assert.Equal(0, CountQuantizedFingerings(practice.CurrentQuantizedScore!));
        renderers.SyncFromViewModel();
        using SKBitmap clearedSheet = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap clearedFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);

        practice.ShowFingerings = false;
        renderers.SyncFromViewModel();
        using SKBitmap hiddenSheet = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap hiddenFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(clearedSheet, hiddenSheet));
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(clearedFalling, hiddenFalling));
        practice.ShowFingerings = true;
        renderers.SyncFromViewModel();

        // 3. Multi-step partial scope after Clear using AutoFingeringOptions.ExistingFingerings:
        //    RightOnly must NOT resurrect cleared Left-hand MusicXML fingerings; subsequent LeftOnly preserves Right-hand!
        AutoFingeringDialogViewModel? rightDialog = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(rightDialog);
        Assert.False(rightDialog!.HasExistingFingerings);
        rightDialog.SelectedHandScopeIndex = 1; // RightOnly
        AutoFingeringResult? rightOnlyResult = await rightDialog.ExecuteAsync();
        Assert.NotNull(rightOnlyResult);
        Assert.True(rightOnlyResult!.RightHandCount > 0);
        Assert.Equal(0, rightOnlyResult.LeftHandCount);
        Assert.Equal(rightOnlyResult.RightHandCount, rightOnlyResult.Fingerings.Count);
        await practice.ApplyAutoFingeringResultAsync(rightOnlyResult);

        AutoFingeringDialogViewModel? leftDialog = practice.CreateAutoFingeringDialogViewModel();
        Assert.NotNull(leftDialog);
        Assert.True(leftDialog!.HasExistingFingerings);
        leftDialog.SelectedHandScopeIndex = 2; // LeftOnly
        AutoFingeringResult? combinedResult = await leftDialog.ExecuteAsync();
        Assert.NotNull(combinedResult);
        Assert.True(combinedResult!.LeftHandCount > 0);
        Assert.Equal(song.Notes.Count, combinedResult.Fingerings.Count);
        foreach (KeyValuePair<int, byte> rh in rightOnlyResult.Fingerings)
        {
            Assert.Equal(rh.Value, combinedResult.Fingerings[rh.Key]);
        }
        await practice.ApplyAutoFingeringResultAsync(combinedResult);

        string sidecarPath = harness.LibraryService.GetSongFingeringsFilePath(song.Id);
        Assert.True(File.Exists(sidecarPath));

        // 4. Restore Original MusicXML deletes sidecar, reverts Engine/Quantizer/Renderers to exact MusicXML fingerings; Undo brings auto back.
        await practice.RestoreOriginalMusicXmlFingeringsAsync();
        Assert.True(practice.HasActiveFingerings);
        Assert.False(practice.CanRestoreOriginalFingerings);
        Assert.True(practice.CanUndoFingering);
        Assert.False(File.Exists(sidecarPath));
        Assert.Equal(originalAnchors.Count, CountQuantizedFingerings(practice.CurrentQuantizedScore!));
        renderers.SyncFromViewModel();
        using SKBitmap restoredSheet = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, SheetWidth, SheetHeight);
        using SKBitmap restoredFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, FallingWidth, FallingHeight);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(originalSheet, restoredSheet));
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(originalFalling, restoredFalling));

        await practice.UndoFingeringChangeAsync();
        Assert.True(practice.CanRestoreOriginalFingerings);
        Assert.True(File.Exists(sidecarPath));
        Assert.Equal(song.Notes.Count, CountQuantizedFingerings(practice.CurrentQuantizedScore!));
    }

    [Fact]
    public async Task T1_AF_03_LibraryInspectorSettingsPersistenceKeyboardShortcutAndXamlContracts_StaySynchronized()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        var initialSettings = E2EAppHarness.FullToolbarPlayAlongSettings with
        {
            ViewMode = PracticeViewMode.SplitView,
            ShowFingerings = true,
            DefaultHandSize = HandSize.M,
            DefaultAutoFingeringDepth = AutoFingeringOptions.DefaultDepth,
            HasSeenAutoFingeringTip = true
        };

        using var harness = new E2EAppHarness("t1_af_03", initialSettings: initialSettings);
        LibrarySongItemViewModel item = ImportEmbeddedStarterSong(harness, "13. Minuet in G (Petzold).mid");

        // Open in Practice first, then navigate back to Library so Practice keeps the song loaded while Library edits fingerings.
        await harness.ViewModel.Library.PracticeSongAsync(item);
        Assert.False(harness.ViewModel.Practice.HasActiveFingerings);
        harness.ViewModel.NavigateToLibraryCommand.Execute(null);
        harness.ViewModel.Library.SelectedSong = item;

        // Generate via Library inspector -> updates Library status & banner, and immediately synchronizes active Practice engine/score.
        AutoFingeringDialogViewModel? libDialog = await harness.ViewModel.Library.CreateAutoFingeringDialogViewModelAsync();
        Assert.NotNull(libDialog);
        libDialog!.SelectedHandSize = AutoFingeringOptionLists.FindHandSizeOption(libDialog.HandSizeOptions, HandSize.L);
        AutoFingeringResult? libResult = await libDialog.ExecuteAsync();
        Assert.NotNull(libResult);

        await harness.ViewModel.Library.ApplyAutoFingeringResultAsync(item.Id, libResult!);
        Assert.True(harness.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.True(harness.ViewModel.Library.HasBanner);
        Assert.True(harness.ViewModel.Library.CanUndoBannerAction);
        Assert.True(harness.ViewModel.Practice.HasActiveFingerings);
        Assert.True(CountQuantizedFingerings(harness.ViewModel.Practice.CurrentQuantizedScore!) > 0);

        // Library Undo reverts both Library sidecar and live Practice state.
        await harness.ViewModel.Library.UndoLastFingeringChangeAsync();
        Assert.False(harness.ViewModel.Library.SelectedSongHasAutoFingerings);
        Assert.False(harness.ViewModel.Practice.HasActiveFingerings);

        // Settings updates propagate immediately and survive restart.
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        SettingsViewModel settings = harness.ViewModel.Settings;
        settings.ShowFingerings = false;
        settings.SelectedDefaultHandSize = AutoFingeringOptionLists.FindHandSizeOption(settings.HandSizeOptions, HandSize.XL);
        settings.SelectedDefaultFingeringDepth = AutoFingeringOptionLists.FindDepthOption(settings.FingeringDepthOptions, 8);
        Assert.False(harness.ViewModel.Practice.ShowFingerings);

        // Ctrl+Shift+F routes to AutoFingering regardless of PC Piano state.
        KeyboardRouteResult routeWithoutPiano = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: false,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.AutoFingering, routeWithoutPiano.Action);
        Assert.True(routeWithoutPiano.Handled);

        KeyboardRouteResult routeWithPiano = KeyboardInputRouter.RouteKeyDown(
            AppKey.F, AppKeyModifiers.Control | AppKeyModifiers.Shift,
            isHelpOverlayOpen: false, isTextInputFocused: false, isKeyboardPianoEnabled: true,
            isPracticeActive: true, isCalibrationOpen: false, isPostRunSummaryOpen: false,
            physicalKey: AppPhysicalKey.None);
        Assert.Equal(KeyboardShortcutAction.AutoFingering, routeWithPiano.Action);
        Assert.True(routeWithPiano.Handled);

        // Verify WinUI 3 XAML surface contracts for Auto Fingering controls.
        XDocument dialogXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "AutoFingeringDialog.xaml"));
        foreach (string id in new[] { "DialogErrorInfoBar", "HandSizeComboBox", "HandScopeRadioButtons", "ExistingPolicyRadioButtons", "AdvancedOptionsExpander", "SearchDepthComboBox", "MeasureRangeRadioButtons", "RangeStartNumberBox", "RangeEndNumberBox" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(dialogXaml, id));
        }

        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        foreach (string id in new[] { "AutoFingeringSplitButton", "FingeringInfoBar", "AutoFingeringTeachingTip", "PracticeUndoFingeringButton", "ShowFingeringsCheckBox", "PracticeBusyRing" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, id));
        }

        // Restart persists Auto Fingering settings cleanly.
        using E2EAppHarness restarted = harness.RecreateForRestart();
        Assert.False(restarted.ViewModel.Settings.ShowFingerings);
        Assert.False(restarted.ViewModel.Practice.ShowFingerings);
        Assert.NotNull(restarted.ViewModel.Settings.SelectedDefaultHandSize);
        Assert.NotNull(restarted.ViewModel.Settings.SelectedDefaultFingeringDepth);
        Assert.Equal(HandSize.XL, restarted.ViewModel.Settings.SelectedDefaultHandSize!.Size);
        Assert.Equal(8, restarted.ViewModel.Settings.SelectedDefaultFingeringDepth!.Depth);
    }

    private static LibrarySongItemViewModel ImportEmbeddedStarterSong(E2EAppHarness harness, string starterFileName)
    {
        string resourceName = StarterSongs.ResourcePrefix + starterFileName;
        using Stream? stream = typeof(StarterSongs).Assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);
        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        return harness.ImportFixture(starterFileName, ms.ToArray(), selectInLibrary: true);
    }

    private static int CountQuantizedFingerings(QuantizedScore score)
    {
        int count = 0;
        for (int i = 0; i < score.Measures.Count; i++)
        {
            QuantizedMeasure m = score.Measures[i];
            for (int t = 0; t < m.TrebleEvents.Count; t++)
            {
                IReadOnlyList<QuantizedNotehead> heads = m.TrebleEvents[t].Noteheads;
                for (int n = 0; n < heads.Count; n++)
                {
                    if (heads[n].Fingering is >= 1 and <= 5)
                    {
                        count++;
                    }
                }
            }
            for (int b = 0; b < m.BassEvents.Count; b++)
            {
                IReadOnlyList<QuantizedNotehead> heads = m.BassEvents[b].Noteheads;
                for (int n = 0; n < heads.Count; n++)
                {
                    if (heads[n].Fingering is >= 1 and <= 5)
                    {
                        count++;
                    }
                }
            }
        }
        return count;
    }

    private static string BuildGrandStaffMusicXmlWithPartialFingerings() =>
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <score-partwise version="4.0">
          <work><work-title>Grand Staff Anchor Fixture</work-title></work>
          <part-list>
            <score-part id="P1"><part-name>Piano</part-name></score-part>
          </part-list>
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
              <direction><sound tempo="120"/></direction>
              <note>
                <pitch><step>C</step><octave>4</octave></pitch>
                <duration>1</duration><voice>1</voice><type>quarter</type><staff>1</staff>
                <notations><technical><fingering>1</fingering></technical></notations>
              </note>
              <note>
                <pitch><step>D</step><octave>4</octave></pitch>
                <duration>1</duration><voice>1</voice><type>quarter</type><staff>1</staff>
              </note>
              <note>
                <pitch><step>E</step><octave>4</octave></pitch>
                <duration>1</duration><voice>1</voice><type>quarter</type><staff>1</staff>
                <notations><technical><fingering>3</fingering></technical></notations>
              </note>
              <note>
                <pitch><step>F</step><octave>4</octave></pitch>
                <duration>1</duration><voice>1</voice><type>quarter</type><staff>1</staff>
              </note>
              <backup><duration>4</duration></backup>
              <note>
                <pitch><step>C</step><octave>3</octave></pitch>
                <duration>2</duration><voice>2</voice><type>half</type><staff>2</staff>
                <notations><technical><fingering>5</fingering></technical></notations>
              </note>
              <note>
                <pitch><step>G</step><octave>3</octave></pitch>
                <duration>2</duration><voice>2</voice><type>half</type><staff>2</staff>
              </note>
            </measure>
            <measure number="2">
              <note>
                <pitch><step>G</step><octave>4</octave></pitch>
                <duration>2</duration><voice>1</voice><type>half</type><staff>1</staff>
              </note>
              <note>
                <pitch><step>E</step><octave>4</octave></pitch>
                <duration>2</duration><voice>1</voice><type>half</type><staff>1</staff>
              </note>
              <backup><duration>4</duration></backup>
              <note>
                <pitch><step>E</step><octave>3</octave></pitch>
                <duration>2</duration><voice>2</voice><type>half</type><staff>2</staff>
              </note>
              <note>
                <pitch><step>C</step><octave>3</octave></pitch>
                <duration>2</duration><voice>2</voice><type>half</type><staff>2</staff>
              </note>
            </measure>
          </part>
        </score-partwise>
        """;
}
