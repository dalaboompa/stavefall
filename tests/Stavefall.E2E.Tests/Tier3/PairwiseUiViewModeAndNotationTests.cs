using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

public sealed class PairwiseUiViewModeAndNotationTests
{
    [Fact]
    public void T3_04_SplitView_LightDarkThemes_Shortcuts_AndTextBoxSuppression()
    {
        using var harness = new E2EAppHarness("t3_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.SelectedTheme = "Light";
        renderers.SyncFromViewModel();
        using SKBitmap lightSheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);
        using SKBitmap lightFalling = HeadlessUiProbe.CaptureRendererFrame(
            renderers.FallingNotes.DrawFrame,
            1240,
            300);

        harness.ViewModel.SelectedTheme = "Dark";
        renderers.SyncFromViewModel();
        using SKBitmap darkSheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);
        using SKBitmap darkFalling = HeadlessUiProbe.CaptureRendererFrame(
            renderers.FallingNotes.DrawFrame,
            1240,
            300);

        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightSheet, darkSheet) > 1000);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFalling, darkFalling) > 1000);

        // Shortcuts work when canvas/window is focused
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Space));
        harness.ViewModel.HandleKeyUp(AppKey.Space, isTextInputFocused: false, AppPhysicalKey.Space);
        Assert.True(harness.ViewModel.Practice.IsPlaying);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemPlus, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Equal));
        harness.ViewModel.HandleKeyUp(AppKey.OemPlus, isTextInputFocused: false, AppPhysicalKey.Equal);
        Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);

        // Confirm WinUI 3 PracticeView exposes LoopStartNumberBox and focusing a text/number input suppresses shortcuts
        XDocument practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "LoopStartNumberBox"));

        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: true, AppPhysicalKey.Space));
        Assert.False(harness.ViewModel.HandleKeyDown(AppKey.OemMinus, AppKeyModifiers.None, isTextInputFocused: true));
        Assert.True(harness.ViewModel.Practice.IsPlaying);
        Assert.Equal(105, harness.ViewModel.Practice.TempoPercent);
        Assert.Equal(PracticeViewMode.SplitView, harness.ViewModel.Practice.SelectedViewMode.Mode);
        Assert.False(renderers.FallingNotes.IsKeyboardOnly);
    }

    [Fact]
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

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();
        using SKBitmap highSplitFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            400);

        // Reset split point back to Middle C (60) -> live preference callback updates Practice notation & pixels
        harness.ViewModel.Library.SplitPoint = 60;
        renderers.SyncFromViewModel();

        QuantizedScore c4SplitScore = harness.ViewModel.Practice.CurrentQuantizedScore!;
        Assert.DoesNotContain(c4SplitScore.Measures, m => m.BassEvents.Any(e => !e.IsRest));

        using SKBitmap c4SplitFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            400);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(highSplitFrame, c4SplitFrame) > 100);
    }

    [Fact]
    public void T3_12_WrongNotes_ComboReset_AndSheetMusicWrongNoteHighlight()
    {
        using var harness = new E2EAppHarness("t3_12");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump();

        // Hit C4 (60) -> Combo = 1
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.StepAndPump();
        Assert.Equal(1, harness.Engine.Snapshot.Combo);
        Assert.Equal("1x", harness.ViewModel.Practice.ComboText);

        using SKBitmap beforeWrongFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            400);

        // Inject wrong note C#4 (61) -> Combo resets to 0, WrongNoteCount = 1, SheetMusic renders highlight
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        harness.StepAndPump();
        Assert.Equal(0, harness.Engine.Snapshot.Combo);
        Assert.Equal("0x", harness.ViewModel.Practice.ComboText);
        Assert.Equal(1, harness.Engine.Snapshot.WrongNoteCount);

        using SKBitmap afterWrongFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            400);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(beforeWrongFrame, afterWrongFrame) > 15);
    }

    [Fact]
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

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(100.0);

        foreach (QuantizationOption option in harness.ViewModel.Practice.AvailableQuantizations)
        {
            harness.ViewModel.Practice.SelectedQuantization = option;
            harness.StepAndPump(80.0);
            renderers.SyncFromViewModel();

            Assert.Equal(option.Grid, harness.ViewModel.Practice.CurrentQuantizedScore!.Grid);
            Assert.Equal(50, harness.Engine.TempoPercent);
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

            using SKBitmap frame = HeadlessUiProbe.CaptureRendererFrame(
                (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
                1240,
                260);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame));
        }
    }

    [Fact]
    public void T3_14_CustomHandColors_NoteNamesToggle_AcrossLightAndDarkThemes()
    {
        using var harness = new E2EAppHarness("t3_14");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.Settings.RightHandColor = "#E11D48";
        harness.ViewModel.Settings.LeftHandColor = "#0284C7";
        harness.ViewModel.Practice.ShowNoteNames = true;
        harness.ViewModel.SelectedTheme = "Light";
        renderers.SyncFromViewModel();

        Assert.Equal("#E11D48", renderers.FallingNotes.RightHandHexColor);
        Assert.Equal("#0284C7", renderers.FallingNotes.LeftHandHexColor);
        Assert.Equal("#E11D48", renderers.SheetMusic.RightHandHexColor);
        Assert.Equal("#0284C7", renderers.SheetMusic.LeftHandHexColor);

        using SKBitmap lightFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 320);
        using SKBitmap lightSheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);

        harness.ViewModel.Practice.ShowNoteNames = false;
        harness.ViewModel.SelectedTheme = "Dark";
        renderers.SyncFromViewModel();
        Assert.False(renderers.SheetMusic.ShowNoteNames);
        Assert.False(renderers.FallingNotes.ShowNoteNames);

        using SKBitmap darkFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 320);
        using SKBitmap darkSheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);

        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightFalling, darkFalling) > 10_000);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(lightSheet, darkSheet) > 10_000);
    }

    [Fact]
    public void T3_17_Resize1280x720And1024x640_HelpOverlay_AndNoClipping()
    {
        using var harness = new E2EAppHarness("t3_17");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        // Toggle help overlay via F1 and Esc
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.F1, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.True(harness.ViewModel.IsHelpOverlayOpen);

        // Verify WinUI 3 ShortcutsHelpOverlay XAML bounds and scroll container fit both 1280x720 and 1024x640
        XDocument helpXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "ShortcutsHelpOverlay.xaml"));
        XElement? dialogBorder = helpXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Border" && e.Attribute("MaxWidth") is not null && e.Attribute("MaxHeight") is not null);
        Assert.NotNull(dialogBorder);
        Assert.True(double.Parse(dialogBorder!.Attribute("MaxWidth")!.Value) <= 1024.0);
        Assert.True(double.Parse(dialogBorder.Attribute("MaxHeight")!.Value) <= 720.0);

        XElement? scrollViewer = helpXaml.Descendants().FirstOrDefault(e => e.Name.LocalName == "ScrollViewer");
        Assert.NotNull(scrollViewer);
        Assert.Equal("Auto", scrollViewer!.Attribute("VerticalScrollBarVisibility")?.Value);

        XElement? closeButton = helpXaml.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Button" &&
                                 string.Equals(e.Attribute("AutomationProperties.AutomationId")?.Value, "CloseHelpOverlayButton", StringComparison.Ordinal));
        Assert.NotNull(closeButton);
        Assert.DoesNotContain(closeButton, scrollViewer.Descendants());

        List<XElement> shortcutGrids = scrollViewer.Descendants()
            .Where(e => e.Name.LocalName == "Grid" && e.Elements().Any(c => c.Name.LocalName == "Grid.RowDefinitions"))
            .ToList();
        Assert.True(shortcutGrids.Count >= 2, "Expected Practice Transport and PC Keyboard Piano shortcut grids.");

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness.ViewModel.IsHelpOverlayOpen);

        // Render SplitView canvases at both 1280x720 and 1024x640 proportions
        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();
        foreach ((int w, int sheetH, int fallingH) in new[] { (1200, 240, 260), (960, 180, 200) })
        {
            using SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(
                (canvas, width, height) => renderers.SheetMusic.DrawFrame(canvas, width, height),
                w,
                sheetH);
            using SKBitmap fallingFrame = HeadlessUiProbe.CaptureRendererFrame(
                renderers.FallingNotes.DrawFrame,
                w,
                fallingH);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame));
        }
    }

    [Fact]
    public void T3_21_HandCycleShortcutH_AutoPlayInactive_AndFallingNotes()
    {
        using var harness = new E2EAppHarness("t3_21");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.AutoPlayInactiveHand = true;
        harness.ViewModel.IsKeyboardPianoEnabled = false;

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();

        Assert.Equal(PracticeHand.Both, harness.Engine.Hand);
        using SKBitmap bothFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 480);

        // H cycles Both -> Right -> Left -> Both
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.H, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.H));
        harness.ViewModel.HandleKeyUp(AppKey.H, isTextInputFocused: false, AppPhysicalKey.H);
        Assert.Equal(PracticeHand.Right, harness.Engine.Hand);

        using SKBitmap rightFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 480);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(bothFrame, rightFrame) > 10);

        // Playing in Right mode with AutoPlayInactiveHand auto-plays Left-hand notes to MockOutput
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        harness.MockOutput.ClearRecorded();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        for (int i = 0; i < 30; i++)
        {
            harness.StepAndPump(40.0);
        }
        Assert.NotEmpty(harness.MockOutput.NoteOns);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.H, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.H));
        harness.ViewModel.HandleKeyUp(AppKey.H, isTextInputFocused: false, AppPhysicalKey.H);
        Assert.Equal(PracticeHand.Left, harness.Engine.Hand);

        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.H, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.H));
        harness.ViewModel.HandleKeyUp(AppKey.H, isTextInputFocused: false, AppPhysicalKey.H);
        Assert.Equal(PracticeHand.Both, harness.Engine.Hand);
    }
}
