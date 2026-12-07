using Stavefall.App.Input;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_NoPianoLaptopPracticeTests
{
    [Fact]
    public void T4_04_NoPianoLaptopPractice_QwertyFallbackShortcutsHelpAndSettingsPersistence()
    {
        using var harness1 = new E2EAppHarness("t4_04", withStandardDevices: false, includeGsSynth: false);
        Assert.False(harness1.ViewModel.IsMidiInputConnected);
        Assert.True(harness1.ViewModel.IsKeyboardPianoEnabled);

        harness1.ImportSample("c_major_scale.mid");

        // Open and close HelpOverlay via '?' and 'Esc'
        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.OemQuestion, AppKeyModifiers.Shift, isTextInputFocused: false, AppPhysicalKey.Slash));
        Assert.True(harness1.ViewModel.IsHelpOverlayOpen);
        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.Escape, AppKeyModifiers.None, isTextInputFocused: false));
        Assert.False(harness1.ViewModel.IsHelpOverlayOpen);

        // Customize settings on Settings page
        harness1.ViewModel.NavigateToSettingsCommand.Execute(null);
        harness1.ViewModel.Settings.SelectedTheme = "Dark";
        harness1.ViewModel.Settings.FallSpeed = 1.5;
        harness1.ViewModel.Settings.ShowNoteNames = false;

        // Practice using QWERTY fallback + shortcuts
        harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness1.ViewModel.Practice.CountInEnabled = false;

        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.W, AppKeyModifiers.Control, isTextInputFocused: false, AppPhysicalKey.W));
        harness1.ViewModel.HandleKeyUp(AppKey.W, isTextInputFocused: false, AppPhysicalKey.W);
        Assert.Equal(PracticeMode.Wait, harness1.Engine.Mode);

        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.OemPlus, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Equal));
        harness1.ViewModel.HandleKeyUp(AppKey.OemPlus, isTextInputFocused: false, AppPhysicalKey.Equal);
        Assert.Equal(105, harness1.ViewModel.Practice.TempoPercent);

        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.Space, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Space));
        harness1.ViewModel.HandleKeyUp(AppKey.Space, isTextInputFocused: false, AppPhysicalKey.Space);
        harness1.StepAndPump(20.0);
        Assert.Equal(PracticeState.WaitingForChord, harness1.Engine.Snapshot.State);

        // Press virtual sustain ('\') and Q (C4 = MIDI 60) via QWERTY fallback -> satisfies Wait chord!
        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.OemPipe, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Backslash));
        Assert.True(harness1.ViewModel.HandleKeyDown(AppKey.Q, AppKeyModifiers.None, isTextInputFocused: false, AppPhysicalKey.Q));
        harness1.ViewModel.HandleKeyUp(AppKey.Q, isTextInputFocused: false, AppPhysicalKey.Q);
        harness1.StepAndPump();

        Assert.True(harness1.Engine.Snapshot.IsSustainPressed);
        Assert.Equal(PracticeState.Playing, harness1.Engine.Snapshot.State);
        harness1.ViewModel.HandleKeyUp(AppKey.OemPipe, isTextInputFocused: false, AppPhysicalKey.Backslash);

        // Restart confirms Dark theme, FallSpeed=1.5, ShowNoteNames=false persisted
        using E2EAppHarness harness2 = harness1.RecreateForRestart(withStandardDevices: false, includeGsSynth: false);
        Assert.Equal("Dark", harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(1.5, harness2.ViewModel.Settings.FallSpeed);
        Assert.False(harness2.ViewModel.Settings.ShowNoteNames);
    }
}
