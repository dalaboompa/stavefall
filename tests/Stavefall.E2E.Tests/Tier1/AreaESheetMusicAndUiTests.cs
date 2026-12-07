using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaESheetMusicAndUiTests
{
    private static readonly int[] RequiredSmuflCodepoints =
    [
        0xE000, // brace
        0xE050, // gClef
        0xE062, // fClef
        0xE080, 0xE081, 0xE082, 0xE083, 0xE084, 0xE085, 0xE086, 0xE087, 0xE088, 0xE089,
        0xE0A2, 0xE0A3, 0xE0A4,
        0xE1E7,
        0xE240, 0xE241, 0xE242, 0xE243, 0xE244, 0xE245,
        0xE260, 0xE261, 0xE262,
        0xE4E3, 0xE4E4, 0xE4E5, 0xE4E6, 0xE4E7, 0xE4E8
    ];

    [Fact]
    public void T1_E_01_SheetMusicQuantizerAndBravuraGrandStaff_RendersTrebleBassAndSmuflGlyphs()
    {
        string bravuraPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Assets", "Fonts", "Bravura.otf");
        Assert.True(File.Exists(bravuraPath), $"Missing Bravura font at '{bravuraPath}'.");
        using (SKData data = SKData.Create(bravuraPath))
        using (SKTypeface? typeface = SKTypeface.FromData(data))
        {
            Assert.NotNull(typeface);
            using var font = new SKFont(typeface, 28f);
            foreach (int codepoint in RequiredSmuflCodepoints)
            {
                Assert.True(font.GetGlyph(codepoint) != 0, $"Missing Bravura SMuFL glyph U+{codepoint:X4}");
            }
        }

        using var harness = new E2EAppHarness("t1_e_01");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        Assert.Equal(QuantizationGrid.Sixteenth, harness.ViewModel.Practice.SelectedQuantization.Grid);
        QuantizedScore? score = harness.ViewModel.Practice.CurrentQuantizedScore;
        Assert.NotNull(score);
        Assert.True(score!.Measures.Count >= 2);
        Assert.Contains(score.Measures, m => m.TrebleEvents.Any(e => !e.IsRest));
        Assert.Contains(score.Measures, m => m.BassEvents.Any(e => !e.IsRest));
        Assert.True(score.Measures[0].ShowTimeSignature);

        using E2ERendererHost renderers = harness.CreateRenderers();
        Assert.True(renderers.FallingNotes.IsKeyboardOnly);
        using SKBitmap frame = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, 1280, 360);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame));
    }

    [Fact]
    public void T1_E_02_ViewModeSwitcherMidPlaybackAndSheetMusicCursorWrongNoteHighlight_WorkCleanly()
    {
        using var harness = new E2EAppHarness("t1_e_02");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SetTempo(85);
        harness.ViewModel.Practice.LoopStartBar = 1m;
        harness.ViewModel.Practice.LoopEndBar = 2m;
        harness.ViewModel.Practice.ApplyLoopCommand.Execute(null);

        using E2ERendererHost renderers = harness.CreateRenderers();

        // Start in FallingNotes
        Assert.Equal(PracticeViewMode.FallingNotes, harness.ViewModel.Practice.SelectedViewMode.Mode);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(250.0);
        double t1 = harness.Engine.Snapshot.CurrentSongMs;
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        // Switch to SheetMusic mid-playback
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);
        harness.StepAndPump(200.0);
        renderers.SyncFromViewModel();
        double t2 = harness.Engine.Snapshot.CurrentSongMs;
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.Equal(85, harness.Engine.TempoPercent);
        Assert.True(harness.Engine.Loop.IsEnabled);
        Assert.True(t2 > t1);
        Assert.True(renderers.FallingNotes.IsKeyboardOnly);

        // Switch to SplitView mid-playback
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        renderers.SyncFromViewModel();
        Assert.False(renderers.FallingNotes.IsKeyboardOnly);

        using SKBitmap beforeWrongFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, 1280, 320);

        // Advance cursor and inject wrong note -> cursor + wrong-note highlights render in SheetMusicRenderer
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        harness.StepAndPump(250.0);
        renderers.SyncFromViewModel();
        Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);

        using SKBitmap afterWrongFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.SheetMusic.DrawFrame, 1280, 320);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(beforeWrongFrame, afterWrongFrame) > 20);
    }

    [Theory]
    [InlineData(1280, 720, "Light")]
    [InlineData(1280, 720, "Dark")]
    [InlineData(1024, 640, "Light")]
    [InlineData(1024, 640, "Dark")]
    public void T1_E_03_FluentThemesLightDarkSystemAndWinUiShellContracts_RenderDistinctPixels(
        int width,
        int height,
        string theme)
    {
        Assert.Equal("System", new AppSettings().Normalize().Theme);

        using var harness = new E2EAppHarness("t1_e_03");
        harness.ImportSample("simple_two_hands.mid");
        Assert.Equal("System", harness.ViewModel.SelectedTheme);

        harness.ViewModel.SelectedTheme = theme;
        Assert.Equal(theme == "Dark", harness.ViewModel.IsDarkTheme);

        var mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        foreach (string id in new[] { "RootNavView", "NavLibraryItem", "NavPracticeItem", "NavProgressItem", "NavSettingsItem", "HeaderInputDeviceComboBox", "InputBadgeBorder", "HeaderOutputModeComboBox", "PcPianoToggleButton", "NavHelpItem" })
        {
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, id));
        }

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;

        using E2ERendererHost renderers = harness.CreateRenderers();
        using SKBitmap practiceFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height / 2);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(practiceFrame));

        string oppositeTheme = theme == "Dark" ? "Light" : "Dark";
        harness.ViewModel.SelectedTheme = oppositeTheme;
        renderers.SyncFromViewModel();
        using SKBitmap oppositeFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height / 2);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(practiceFrame, oppositeFrame) > 10_000);
    }

    [Fact]
    public void T1_E_04_R5KeyboardShortcutsAndHelpOverlay_ExecuteAndToggleCleanly()
    {
        using var harness = new E2EAppHarness("t1_e_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;

        // Space -> Play, Space -> Pause
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, false, AppPhysicalKey.Space));
        Assert.True(harness.ViewModel.Practice.IsPlaying);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, false, AppPhysicalKey.Space));
        Assert.False(harness.ViewModel.Practice.IsPlaying);

        // + / - -> Tempo Up / Down (5% steps)
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemPlus, AppKeyModifiers.None, false, AppPhysicalKey.Equal));
        Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemMinus, AppKeyModifiers.None, false));
        Assert.Equal(100, harness.ViewModel.Practice.TempoPercent);

        // [ and ] -> Loop start and end
        harness.Engine.SeekToMs(1000.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemOpenBrackets, AppKeyModifiers.None, false));
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        int loopStart = harness.Engine.Loop.StartBar;
        harness.Engine.SeekToMs(2200.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemCloseBrackets, AppKeyModifiers.None, false));
        Assert.True(harness.Engine.Loop.EndBar >= loopStart);

        // With PC Piano ON, Ctrl+W / Ctrl+H / Ctrl+R work
        harness.ViewModel.IsKeyboardPianoEnabled = true;
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.Control, false, AppPhysicalKey.W));
        Assert.Equal(PracticeMode.Wait, harness.Engine.Mode);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.H, AppKeyModifiers.Control, false, AppPhysicalKey.H));
        Assert.Equal(PracticeHand.Right, harness.Engine.Hand);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(200.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.R, AppKeyModifiers.Control, false, AppPhysicalKey.R));
        Assert.Equal(harness.Engine.Loop.StartTimeMs, harness.Engine.Snapshot.CurrentSongMs, 1.0);

        // With PC Piano OFF, unmodified W / H / R execute shortcuts directly
        harness.ViewModel.IsKeyboardPianoEnabled = false;
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.None, false, AppPhysicalKey.W));
        Assert.Equal(PracticeMode.PlayAlong, harness.Engine.Mode);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.H, AppKeyModifiers.None, false, AppPhysicalKey.H));
        Assert.Equal(PracticeHand.Left, harness.Engine.Hand);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.R, AppKeyModifiers.None, false, AppPhysicalKey.R));
        Assert.Equal(harness.Engine.Loop.StartTimeMs, harness.Engine.Snapshot.CurrentSongMs, 1.0);

        // ? and F1 toggle HelpOverlay, Esc dismisses
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemQuestion, AppKeyModifiers.Shift, false, AppPhysicalKey.Slash));
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, false));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.F1, AppKeyModifiers.None, false));
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, false));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);
    }

    [Fact]
    public void T1_E_05_SettingsPageAndCalibrationLaunch_PersistAll13SettingsAcrossRestart()
    {
        using var harness1 = new E2EAppHarness("t1_e_05", withStandardDevices: false, includeGsSynth: true);
        harness1.MockInput.SetDevices("Generic USB Keyboard", "Secondary MIDI Keyboard");
        harness1.MockOutput.SetDevices("Generic USB Out", "Studio Synth Out", MockMidiOutput.GsWavetableSynthName);
        harness1.DeviceManager.RefreshDevices();

        harness1.ViewModel.NavigateToSettingsCommand.Execute(null);
        SettingsViewModel s = harness1.ViewModel.Settings;
        s.SelectedInputDevice = s.InputDeviceOptions.First(o => o.DeviceIndex == 1);
        s.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        s.SelectedOutputDevice = s.OutputDeviceOptions.First(o => o.DeviceIndex == 1);
        s.PerfectMs = 40m;
        s.GoodMs = 90m;
        s.OkMs = 140m;
        s.RightHandColor = "#EF4444";
        s.LeftHandColor = "#0D9488";
        s.SelectedTheme = "Dark";
        s.FallSpeed = 1.75;
        s.ShowNoteNames = false;
        s.DefaultSplitPoint = 64;

        // Launch Calibration from Settings and measure +20 ms latency offset
        s.OpenCalibrationCommand.Execute(null);
        Assert.True(harness1.ViewModel.IsCalibrationOpen);

        harness1.ViewModel.Calibration.Start(bpm: 120.0, leadInBeats: 2, targetBeats: 4, minRequiredTaps: 4);
        double startMs = harness1.Clock.TicksToMilliseconds(harness1.Clock.NowTicks);
        for (int beat = 0; beat < 6; beat++)
        {
            harness1.Clock.SetMs(startMs + beat * 500.0);
            harness1.ViewModel.Calibration.StepCalibration();
            if (beat >= 2)
            {
                harness1.Clock.SetMs(startMs + beat * 500.0 + 20.0);
                harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
                harness1.ViewModel.Calibration.StepCalibration();
            }
        }
        harness1.Clock.SetMs(startMs + 6 * 500.0);
        harness1.ViewModel.Calibration.StepCalibration();

        Assert.True(harness1.ViewModel.Calibration.CanSave);
        Assert.Equal(20.0, harness1.ViewModel.Calibration.ResultOffsetMs);
        harness1.ViewModel.Calibration.SaveAndApplyCommand.Execute(null);
        Assert.False(harness1.ViewModel.IsCalibrationOpen);
        Assert.Equal(20.0, harness1.Engine.GradingWindows.LatencyOffsetMs);

        // Restart into fresh harness pointing at the same temp directories
        using E2EAppHarness harness2 = harness1.RecreateForRestart(withStandardDevices: false, includeGsSynth: false);
        harness2.MockInput.SetDevices("Generic USB Keyboard", "Secondary MIDI Keyboard");
        harness2.MockOutput.SetDevices("Generic USB Out", "Studio Synth Out", MockMidiOutput.GsWavetableSynthName);
        harness2.DeviceManager.RefreshDevices();

        AppSettings reloaded = harness2.SettingsStore.Load();
        Assert.Equal("Secondary MIDI Keyboard", reloaded.LastInputDeviceName);
        Assert.Equal("Studio Synth Out", reloaded.LastOutputDeviceName);
        Assert.Equal("Secondary MIDI Keyboard", harness2.DeviceManager.CurrentInputDevice?.Name);
        Assert.Equal("Studio Synth Out", harness2.DeviceManager.CurrentOutputDevice?.Name);
        Assert.Equal(MidiOutputMode.PianoMidiOut, reloaded.OutputMode);
        Assert.Equal(20.0, reloaded.LatencyOffsetMs);
        Assert.Equal(40.0, reloaded.PerfectMs);
        Assert.Equal(90.0, reloaded.GoodMs);
        Assert.Equal(140.0, reloaded.OkMs);
        Assert.Equal("#EF4444", reloaded.RightHandColor);
        Assert.Equal("#0D9488", reloaded.LeftHandColor);
        Assert.Equal("Dark", reloaded.Theme);
        Assert.Equal(1.75, reloaded.FallSpeed);
        Assert.False(reloaded.ShowNoteNames);
        Assert.Equal(64, reloaded.SplitPoint);

        Assert.Equal(20.0, harness2.Engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(64, harness2.Engine.SplitPoint);
        Assert.Equal(64, harness2.ViewModel.Settings.DefaultSplitPoint);
        harness2.ImportSample("c_major_scale.mid");
        Assert.Equal(64, harness2.ViewModel.Library.SplitPoint);
        Assert.Equal("#EF4444", harness2.ViewModel.Practice.RightHandColor);
        Assert.False(harness2.ViewModel.Practice.ShowNoteNames);

        AppSettings defaults = new AppSettings().Normalize();
        harness2.ViewModel.Settings.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(defaults.LatencyOffsetMs, harness2.Engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(defaults.SplitPoint, harness2.ViewModel.Settings.DefaultSplitPoint);
        Assert.Equal(AppSettings.DefaultTheme, harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(AppSettings.DefaultRightHandColor, harness2.ViewModel.Practice.RightHandColor);
    }

    [Fact]
    public void T1_E_06_PostRunSummaryAndProgressPageChart_UpdateLiveAndPersistAcrossRestart()
    {
        byte[] twoBarMidi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (768, MidiFixtureBuilder.NoteOn(0, 62, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (576, MidiFixtureBuilder.TrackName("End"))));

        using var harness1 = new E2EAppHarness("t1_e_06");
        LibrarySongItemViewModel item = harness1.ImportFixture("two_bar_summary.mid", twoBarMidi);
        string songId = item.Id;

        harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness1.ViewModel.Practice.CountInEnabled = false;
        harness1.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Hit Bar 1 note 60, play wrong note 61 in Bar 2, miss Bar 2 note 62 -> complete
        harness1.StepAndPump(200.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness1.StepAndPump();

        harness1.StepAndPump(900.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        harness1.StepAndPump();

        harness1.StepAndPump(1400.0);

        Assert.True(harness1.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal(1, harness1.ViewModel.PostRunSummary.PerfectCount);
        Assert.Equal(1, harness1.ViewModel.PostRunSummary.MissCount);
        Assert.Equal(1, harness1.ViewModel.PostRunSummary.WrongNoteCount);
        Assert.True(harness1.ViewModel.PostRunSummary.HasMistakeBars);
        Assert.Equal(2, harness1.ViewModel.PostRunSummary.TopMistakeBars[0].BarNumber);

        // PracticeAgain button closes summary and restarts
        harness1.ViewModel.PostRunSummary.PracticeAgainCommand.Execute(null);
        Assert.False(harness1.ViewModel.IsPostRunSummaryOpen);
        Assert.True(harness1.ViewModel.IsPracticeActive);

        // Complete cleanly -> 100.0%
        harness1.StepAndPump(200.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness1.StepAndPump(1000.0);
        harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 62, 100, MidiEventKind.NoteOn));
        harness1.StepAndPump(1300.0);

        Assert.True(harness1.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal("100.0%", harness1.ViewModel.PostRunSummary.AccuracyText);

        // ViewProgress navigates to Progress filtered to songId; BackToLibrary returns to Library
        harness1.ViewModel.PostRunSummary.ViewProgressCommand.Execute(null);
        Assert.True(harness1.ViewModel.IsProgressActive);
        Assert.Equal(songId, harness1.ViewModel.Progress.SelectedSongFilter?.SongId);

        harness1.ViewModel.IsPostRunSummaryOpen = true;
        harness1.ViewModel.PostRunSummary.BackToLibraryCommand.Execute(null);
        Assert.True(harness1.ViewModel.IsLibraryActive);

        // Restart into fresh harness and verify ProgressView KPIs & AccuracyChart Light/Dark rendering
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        harness2.ViewModel.NavigateToProgressCommand.Execute(null);
        Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);
        Assert.Equal("100.0%", harness2.ViewModel.Progress.BestScoreText);
        Assert.Equal("100.0%", harness2.ViewModel.Progress.LatestScoreText);
        Assert.Equal(2, harness2.ViewModel.Progress.RunHistoryItems.Count);
        Assert.Equal(2, harness2.ViewModel.Progress.ChronologicalRuns.Count);

        using E2ERendererHost renderers = harness2.CreateRenderers();
        harness2.ViewModel.SelectedTheme = "Light";
        renderers.SyncFromViewModel();
        using SKBitmap lightFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.AccuracyChart.DrawFrame, 900, 220);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightFrame));

        harness2.ViewModel.SelectedTheme = "Dark";
        renderers.SyncFromViewModel();
        using SKBitmap darkFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.AccuracyChart.DrawFrame, 900, 220);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkFrame));
        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame) > 100);
    }
}
