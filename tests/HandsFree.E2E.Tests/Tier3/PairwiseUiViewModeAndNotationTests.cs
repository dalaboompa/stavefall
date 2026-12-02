using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier3;

public sealed class PairwiseUiViewModeAndNotationTests
{
    [AvaloniaFact]
    public void T3_04_SplitView_LightDarkThemes_Shortcuts_AndTextBoxSuppression()
    {
        using var harness = new E2EAppHarness("t3_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            var loopStartInput = practiceView.FindControl<NumericUpDown>("LoopStartInput")!;

            harness.ViewModel.SelectedTheme = "Light";
            using WriteableBitmap lightFrame = HeadlessUiProbe.CaptureFrame(window);
            harness.ViewModel.SelectedTheme = "Dark";
            using WriteableBitmap darkFrame = HeadlessUiProbe.CaptureFrame(window);

            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame, HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window)) > 1000);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFrame, darkFrame, HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window)) > 1000);

            // Shortcuts work when canvas/window is focused
            window.Focus();
            Dispatcher.UIThread.RunJobs();
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.True(harness.ViewModel.Practice.IsPlaying);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);

            // Focusing NumericUpDown suppresses shortcuts without breaking SplitView
            loopStartInput.Focus();
            Dispatcher.UIThread.RunJobs();
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemMinus, RawInputModifiers.None, PhysicalKey.Minus, "-");
            Assert.True(harness.ViewModel.Practice.IsPlaying);
            Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);
            Assert.True(sheetCanvas.IsVisible);
            Assert.False(fallingCanvas.IsKeyboardOnly);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_06_PitchSplitOverride_ReflectedInGrandStaffNotationAndRender()
    {
        using var harness = new E2EAppHarness("t3_06");
        harness.ImportSample("c_major_scale.mid");

        // Raise split point to G4 (67): C4..F4 go to Bass staff, G4..C5 stay on Treble staff
        Assert.True(harness.ViewModel.Library.UsesPitchSplit);
        harness.ViewModel.Library.SplitPoint = 67;
        Assert.Equal(67, harness.ViewModel.Library.SelectedSong?.Entry.SplitPoint);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.Equal(67, harness.Engine.SplitPoint);
        Assert.Contains(harness.Engine.Snapshot.NoteHands.ToArray(), h => h == HandAssignment.Left);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        QuantizedScore highSplitScore = harness.ViewModel.Practice.CurrentQuantizedScore!;
        Assert.Contains(highSplitScore.Measures, m => m.BassEvents.Any(e => !e.IsRest));
        Assert.Contains(highSplitScore.Measures, m => m.TrebleEvents.Any(e => !e.IsRest));

        MainWindow window = harness.CreateWindow();
        try
        {
            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);

            using WriteableBitmap highSplitFrame = HeadlessUiProbe.CaptureFrame(window);

            // Reset split point back to Middle C (60) -> live preference callback updates Practice notation & pixels
            harness.ViewModel.Library.SplitPoint = 60;
            Dispatcher.UIThread.RunJobs();

            QuantizedScore c4SplitScore = harness.ViewModel.Practice.CurrentQuantizedScore!;
            Assert.DoesNotContain(c4SplitScore.Measures, m => m.BassEvents.Any(e => !e.IsRest));

            using WriteableBitmap c4SplitFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(highSplitFrame, c4SplitFrame, sheetRect) > 100);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_12_WrongNotes_ComboReset_AndSheetMusicWrongNoteHighlight()
    {
        using var harness = new E2EAppHarness("t3_12");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        MainWindow window = harness.CreateWindow();
        try
        {
            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump();

            // Hit C4 (60) -> Combo = 1
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.Equal(1, harness.Engine.Snapshot.Combo);
            Assert.Equal("1x", harness.ViewModel.Practice.ComboText);

            using WriteableBitmap beforeWrongFrame = HeadlessUiProbe.CaptureFrame(window);

            // Inject wrong note C#4 (61) -> Combo resets to 0, WrongNoteCount = 1, SheetMusic renders highlight
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.Equal(0, harness.Engine.Snapshot.Combo);
            Assert.Equal("0x", harness.ViewModel.Practice.ComboText);
            Assert.Equal(1, harness.Engine.Snapshot.WrongNoteCount);

            using WriteableBitmap afterWrongFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforeWrongFrame, afterWrongFrame, sheetRect) > 15);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_13_QuantizationGridSwitch_SplitView_At50PercentTempo()
    {
        using var harness = new E2EAppHarness("t3_13");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.SetTempo(50);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        MainWindow window = harness.CreateWindow();
        try
        {
            var sheetCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(100.0);

            foreach (QuantizationOption option in harness.ViewModel.Practice.AvailableQuantizations)
            {
                harness.ViewModel.Practice.SelectedQuantization = option;
                harness.StepAndPump(80.0);

                Assert.Equal(option.Grid, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
                Assert.Equal(50, harness.Engine.TempoPercent);
                Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

                using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, sheetRect));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_14_CustomHandColors_NoteNamesToggle_AcrossLightAndDarkThemes()
    {
        using var harness = new E2EAppHarness("t3_14");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            harness.ViewModel.Settings.RightHandColor = "#E11D48";
            harness.ViewModel.Settings.LeftHandColor = "#0284C7";
            harness.ViewModel.Practice.ShowNoteNames = true;
            harness.ViewModel.SelectedTheme = "Light";
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("#E11D48", fallingCanvas.RightHandHexColor);
            Assert.Equal("#0284C7", fallingCanvas.LeftHandHexColor);
            Assert.Equal("#E11D48", sheetCanvas.RightHandHexColor);
            Assert.Equal("#0284C7", sheetCanvas.LeftHandHexColor);
            using WriteableBitmap lightNamesOn = HeadlessUiProbe.CaptureFrame(window);

            harness.ViewModel.Practice.ShowNoteNames = false;
            harness.ViewModel.SelectedTheme = "Dark";
            Dispatcher.UIThread.RunJobs();
            Assert.False(sheetCanvas.ShowNoteNames);
            Assert.False(fallingCanvas.ShowNoteNames);

            using WriteableBitmap darkNamesOff = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(lightNamesOn, darkNamesOff) > 10_000);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_17_Resize1280x720And1024x640_HelpOverlay_AndNoClipping()
    {
        using var harness = new E2EAppHarness("t3_17");
        MainWindow window = harness.CreateWindow(1280, 720);
        try
        {
            harness.ViewModel.IsHelpOverlayOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            AssertHelpOverlayFitsWindow(window, 1280, 720);

            // Resize down to MinWidth x MinHeight (1024 x 640) while overlay is open
            window.Width = 1024;
            window.Height = 640;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            AssertHelpOverlayFitsWindow(window, 1024, 640);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T3_21_HandCycleShortcutH_AutoPlayInactive_AndFallingNotes()
    {
        using var harness = new E2EAppHarness("t3_21");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.AutoPlayInactiveHand = true;
        harness.ViewModel.IsKeyboardPianoEnabled = false;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect canvasRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);

            window.Focus();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(PracticeHand.Both, harness.Engine.Hand);
            using WriteableBitmap bothFrame = HeadlessUiProbe.CaptureFrame(window);

            // H cycles Both -> Right -> Left -> Both
            HeadlessUiProbe.PressAndReleaseKey(window, Key.H, RawInputModifiers.None, PhysicalKey.H, "h");
            Assert.Equal(PracticeHand.Right, harness.Engine.Hand);

            using WriteableBitmap rightFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(bothFrame, rightFrame, canvasRect) > 10);

            // Playing in Right mode with AutoPlayInactiveHand auto-plays Left-hand notes to MockOutput
            harness.MockOutput.ClearRecorded();
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            for (int i = 0; i < 30; i++)
            {
                harness.StepAndPump(40.0);
            }
            Assert.NotEmpty(harness.MockOutput.NoteOns);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.H, RawInputModifiers.None, PhysicalKey.H, "h");
            Assert.Equal(PracticeHand.Left, harness.Engine.Hand);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.H, RawInputModifiers.None, PhysicalKey.H, "h");
            Assert.Equal(PracticeHand.Both, harness.Engine.Hand);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertHelpOverlayFitsWindow(Window window, double width, double height)
    {
        var overlay = window.FindControl<UserControl>("HelpOverlay")!;
        var card = overlay.FindControl<Border>("HelpOverlayCard")!;
        var practiceGrid = overlay.FindControl<Grid>("PracticeShortcutsGrid")!;
        var pcGrid = overlay.FindControl<Grid>("PcPianoShortcutsGrid")!;

        Rect cardRect = HeadlessUiProbe.GetControlRectInWindow(card, window);
        Assert.True(cardRect.Left >= -0.5 && cardRect.Right <= width + 0.5 && cardRect.Top >= -0.5 && cardRect.Bottom <= height + 0.5);

        foreach (Grid grid in new[] { practiceGrid, pcGrid })
        {
            foreach (IGrouping<int, TextBlock> row in grid.GetVisualDescendants().OfType<TextBlock>().GroupBy(Grid.GetRow))
            {
                TextBlock? keyBlock = row.FirstOrDefault(tb => Grid.GetColumn(tb) == 0);
                TextBlock? descBlock = row.FirstOrDefault(tb => Grid.GetColumn(tb) == 1);
                Assert.NotNull(keyBlock);
                Assert.NotNull(descBlock);
                HeadlessUiProbe.AssertTextNotClipped(keyBlock!);
                HeadlessUiProbe.AssertTextNotClipped(descBlock!);
            }
        }
    }
}
