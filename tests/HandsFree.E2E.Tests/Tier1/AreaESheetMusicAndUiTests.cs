using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.Core.Storage;
using HandsFree.E2E.Tests.Support;
using SkiaSharp;
using Xunit;

namespace HandsFree.E2E.Tests.Tier1;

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

    [AvaloniaFact]
    public void T1_E_01_SheetMusicQuantizerAndBravuraGrandStaff_RendersTrebleBassAndSmuflGlyphs()
    {
        using (Stream stream = AssetLoader.Open(new Uri("avares://HandsFree.App/Assets/Fonts/Bravura.otf")))
        using (SKData data = SKData.Create(stream))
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

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Assert.True(sheetCanvas.IsVisible);
            Assert.True(fallingCanvas.IsKeyboardOnly);

            using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, sheetRect));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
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

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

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
            double t2 = harness.Engine.Snapshot.CurrentSongMs;
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
            Assert.Equal(85, harness.Engine.TempoPercent);
            Assert.True(harness.Engine.Loop.IsEnabled);
            Assert.True(t2 > t1);
            Assert.True(sheetCanvas.IsVisible);
            Assert.True(fallingCanvas.IsKeyboardOnly);

            // Switch to SplitView mid-playback
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(sheetCanvas.IsVisible);
            Assert.False(fallingCanvas.IsKeyboardOnly);

            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);
            using WriteableBitmap beforeWrongFrame = HeadlessUiProbe.CaptureFrame(window);

            // Advance cursor and inject wrong note -> cursor + wrong-note highlights render in SheetMusicCanvas
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
            harness.StepAndPump(250.0);
            Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);

            using WriteableBitmap afterWrongFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforeWrongFrame, afterWrongFrame, sheetRect) > 20);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(1280, 720, "Light")]
    [InlineData(1280, 720, "Dark")]
    [InlineData(1024, 640, "Light")]
    [InlineData(1024, 640, "Dark")]
    public void T1_E_03_FluentThemesLightDarkSystemAndResize1280x720_RenderWithoutOverlapOrClipping(
        double width,
        double height,
        string theme)
    {
        Assert.Equal("System", new AppSettings().Normalize().Theme);

        using var harness = new E2EAppHarness("t1_e_03");
        harness.ImportSample("simple_two_hands.mid");

        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            // Default System theme initializes cleanly
            Assert.Equal("System", harness.ViewModel.SelectedTheme);

            harness.ViewModel.SelectedTheme = theme;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(theme == "Dark", harness.ViewModel.IsDarkTheme);

            // HeaderBar overlap/clipping check
            var headerControls = new Control[]
            {
                window.FindControl<Control>("NavLibraryButton")!,
                window.FindControl<Control>("NavPracticeButton")!,
                window.FindControl<Control>("NavProgressButton")!,
                window.FindControl<Control>("NavSettingsButton")!,
                window.FindControl<Control>("InputDeviceComboBox")!,
                window.FindControl<Control>("InputBadgeBorder")!,
                window.FindControl<Control>("OutputModeComboBox")!,
                window.FindControl<Control>("PcPianoToggleButton")!,
                window.FindControl<Control>("ThemeComboBox")!,
                window.FindControl<Control>("HelpButton")!
            };
            HeadlessUiProbe.AssertNoOverlapOrClipping(window, headerControls, width, height);

            // PracticeWorkspace in SplitView + SpeedTrainer
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
            harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "PracticeWorkspace",
                ["PlayPauseButton", "ModeComboBox", "SpeedTrainerCheckBox", "ViewModeComboBox", "SheetMusicCanvas", "FallingNotesCanvas"],
                width,
                height);

            using WriteableBitmap practiceFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(practiceFrame));

            // Light vs Dark render produces distinct frame
            string oppositeTheme = theme == "Dark" ? "Light" : "Dark";
            harness.ViewModel.SelectedTheme = oppositeTheme;
            using WriteableBitmap oppositeFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(practiceFrame, oppositeFrame) > 10_000);

            // Restore target theme and check Progress + Settings
            harness.ViewModel.SelectedTheme = theme;
            harness.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "ProgressWorkspace",
                ["ProgressSongFilterComboBox", "ProgressRefreshButton", "ProgressTotalRunsTextBlock", "AccuracyChart"],
                width,
                height);

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            HeadlessUiProbe.AssertControlBoundsFitWindow(
                window,
                "SettingsWorkspace",
                ["ResetDefaultsButton", "SettingsInputDeviceComboBox", "SettingsOutputModeComboBox", "LatencyOffsetInput", "LaunchCalibrationButton", "SettingsThemeComboBox", "RightHandColorTextBox"],
                width,
                height);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_E_04_R5KeyboardShortcutsAndHelpOverlay_ExecuteAndToggleCleanly()
    {
        using var harness = new E2EAppHarness("t1_e_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;

        MainWindow window = harness.CreateWindow();
        try
        {
            window.Focus();
            Dispatcher.UIThread.RunJobs();

            // Space -> Play, Space -> Pause
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.True(harness.ViewModel.Practice.IsPlaying);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.False(harness.ViewModel.Practice.IsPlaying);

            // + / - -> Tempo Up / Down (5% steps)
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemMinus, RawInputModifiers.None, PhysicalKey.Minus, "-");
            Assert.Equal(100, harness.ViewModel.Practice.TempoPercent);

            // [ and ] -> Loop start and end
            harness.Engine.SeekToMs(1000.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemOpenBrackets, RawInputModifiers.None, PhysicalKey.BracketLeft, "[");
            Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
            int loopStart = harness.Engine.Loop.StartBar;
            harness.Engine.SeekToMs(2200.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemCloseBrackets, RawInputModifiers.None, PhysicalKey.BracketRight, "]");
            Assert.True(harness.Engine.Loop.EndBar >= loopStart);

            // With PC Piano ON (simulated by disabling MIDI or toggling IsKeyboardPianoEnabled), Ctrl+W / Ctrl+H / Ctrl+R work
            harness.ViewModel.IsKeyboardPianoEnabled = true;
            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.Control, PhysicalKey.W, null);
            Assert.Equal(PracticeMode.Wait, harness.Engine.Mode);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.H, RawInputModifiers.Control, PhysicalKey.H, null);
            Assert.Equal(PracticeHand.Right, harness.Engine.Hand);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(200.0);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.R, RawInputModifiers.Control, PhysicalKey.R, null);
            Assert.Equal(harness.Engine.Loop.StartTimeMs, harness.Engine.Snapshot.CurrentSongMs, 1.0);

            // With PC Piano OFF, unmodified W / H / R execute shortcuts directly
            harness.ViewModel.IsKeyboardPianoEnabled = false;
            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.None, PhysicalKey.W, "w");
            Assert.Equal(PracticeMode.PlayAlong, harness.Engine.Mode);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.H, RawInputModifiers.None, PhysicalKey.H, "h");
            Assert.Equal(PracticeHand.Left, harness.Engine.Hand);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.R, RawInputModifiers.None, PhysicalKey.R, "r");
            Assert.Equal(harness.Engine.Loop.StartTimeMs, harness.Engine.Snapshot.CurrentSongMs, 1.0);

            // ? and F1 toggle HelpOverlay, Esc dismisses
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemQuestion, RawInputModifiers.Shift, PhysicalKey.Slash, "?");
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
            Assert.True(harness.ViewModel.IsHelpOverlayOpen);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness.ViewModel.IsHelpOverlayOpen);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_E_05_SettingsPageAndCalibrationLaunch_PersistAll13SettingsAcrossRestart()
    {
        using var harness1 = new E2EAppHarness("t1_e_05", withStandardDevices: false, includeGsSynth: true);
        harness1.MockInput.SetDevices("Generic USB Keyboard", "Secondary MIDI Keyboard");
        harness1.MockOutput.SetDevices("Generic USB Out", "Studio Synth Out", MockMidiOutput.GsWavetableSynthName);
        harness1.DeviceManager.RefreshDevices();

        MainWindow window = harness1.CreateWindow();
        try
        {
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
            Dispatcher.UIThread.RunJobs();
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
            Dispatcher.UIThread.RunJobs();
            Assert.False(harness1.ViewModel.IsCalibrationOpen);
            Assert.Equal(20.0, harness1.Engine.GradingWindows.LatencyOffsetMs);
        }
        finally
        {
            window.Close();
        }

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

        // Reset to defaults restores all 13 settings cleanly
        AppSettings defaults = new AppSettings().Normalize();
        harness2.ViewModel.Settings.ResetToDefaultsCommand.Execute(null);
        Assert.Equal(defaults.LatencyOffsetMs, harness2.Engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(defaults.SplitPoint, harness2.ViewModel.Settings.DefaultSplitPoint);
        Assert.Equal(AppSettings.DefaultTheme, harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(AppSettings.DefaultRightHandColor, harness2.ViewModel.Practice.RightHandColor);
    }

    [AvaloniaFact]
    public void T1_E_06_PostRunSummaryAndProgressPageChart_UpdateLiveAndPersistAcrossRestart()
    {
        byte[] twoBarMidi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)), // 1 bar = 960 ticks = 1000ms
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (768, MidiFixtureBuilder.NoteOn(0, 62, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 62)),
                (576, MidiFixtureBuilder.TrackName("End"))));

        string songId;
        using var harness1 = new E2EAppHarness("t1_e_06");
        LibrarySongItemViewModel item = harness1.ImportFixture("two_bar_summary.mid", twoBarMidi);
        songId = item.Id;

        MainWindow window1 = harness1.CreateWindow();
        try
        {
            harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness1.ViewModel.Practice.CountInEnabled = false;
            harness1.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
            harness1.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Hit Bar 1 note 60, play wrong note 61 in Bar 2, miss Bar 2 note 62 -> complete
            harness1.StepAndPump(200.0);
            harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness1.StepAndPump();

            harness1.StepAndPump(900.0); // 1100ms (Bar 2)
            harness1.MockInput.EmitEvent(new MidiInputEvent(harness1.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
            harness1.StepAndPump();

            harness1.StepAndPump(1400.0); // 2500ms -> completed

            Assert.True(harness1.ViewModel.IsPostRunSummaryOpen);
            Assert.Equal(1, harness1.ViewModel.PostRunSummary.PerfectCount);
            Assert.Equal(1, harness1.ViewModel.PostRunSummary.MissCount);
            Assert.Equal(1, harness1.ViewModel.PostRunSummary.WrongNoteCount);
            Assert.True(harness1.ViewModel.PostRunSummary.HasMistakeBars);
            Assert.Equal(2, harness1.ViewModel.PostRunSummary.TopMistakeBars[0].BarNumber);

            // PracticeAgain button closes summary and restarts
            harness1.ViewModel.PostRunSummary.PracticeAgainCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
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
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness1.ViewModel.IsProgressActive);
            Assert.Equal(songId, harness1.ViewModel.Progress.SelectedSongFilter?.SongId);

            harness1.ViewModel.IsPostRunSummaryOpen = true;
            harness1.ViewModel.PostRunSummary.BackToLibraryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(harness1.ViewModel.IsLibraryActive);
        }
        finally
        {
            window1.Close();
        }

        // Restart into fresh harness and verify ProgressView KPIs & AccuracyChart Light/Dark rendering
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        MainWindow window2 = harness2.CreateWindow();
        try
        {
            harness2.ViewModel.NavigateToProgressCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window2.UpdateLayout();
            Assert.Equal("2", harness2.ViewModel.Progress.TotalRunsText);
            Assert.Equal("100.0%", harness2.ViewModel.Progress.BestScoreText);
            Assert.Equal("100.0%", harness2.ViewModel.Progress.LatestScoreText);
            Assert.Equal(2, harness2.ViewModel.Progress.RunHistoryItems.Count);
            Assert.Equal(2, harness2.ViewModel.Progress.ChronologicalRuns.Count);

            var chart = window2.FindControl<UserControl>("ProgressWorkspace")!
                .FindControl<AccuracyChartControl>("AccuracyChart")!;
            Rect chartRect = HeadlessUiProbe.GetControlRectInWindow(chart, window2);

            harness2.ViewModel.SelectedTheme = "Light";
            using WriteableBitmap lightFrame = HeadlessUiProbe.CaptureFrame(window2);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(lightFrame, chartRect));

            harness2.ViewModel.SelectedTheme = "Dark";
            using WriteableBitmap darkFrame = HeadlessUiProbe.CaptureFrame(window2);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(darkFrame, chartRect));
            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame, chartRect) > 100);
        }
        finally
        {
            window2.Close();
        }
    }
}
