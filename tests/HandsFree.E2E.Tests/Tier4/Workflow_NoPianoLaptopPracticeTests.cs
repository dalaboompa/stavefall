using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.Core.Engine;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier4;

public sealed class Workflow_NoPianoLaptopPracticeTests
{
    [AvaloniaFact]
    public void T4_04_NoPianoLaptopPractice_QwertyFallbackShortcutsHelpAndSettingsPersistence()
    {
        using var harness1 = new E2EAppHarness("t4_04", withStandardDevices: false, includeGsSynth: false);
        Assert.False(harness1.ViewModel.IsMidiInputConnected);
        Assert.True(harness1.ViewModel.IsKeyboardPianoEnabled);

        harness1.ImportSample("c_major_scale.mid");

        MainWindow window = harness1.CreateWindow();
        try
        {
            // Open and close HelpOverlay via '?' and 'Esc'
            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemQuestion, RawInputModifiers.Shift, PhysicalKey.Slash, "?");
            Assert.True(harness1.ViewModel.IsHelpOverlayOpen);
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.False(harness1.ViewModel.IsHelpOverlayOpen);

            // Customize settings on Settings page
            harness1.ViewModel.NavigateToSettingsCommand.Execute(null);
            harness1.ViewModel.Settings.SelectedTheme = "Dark";
            harness1.ViewModel.Settings.FallSpeed = 1.5;
            harness1.ViewModel.Settings.ShowNoteNames = false;

            // Practice using QWERTY fallback + shortcuts
            harness1.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness1.ViewModel.Practice.CountInEnabled = false;
            window.Focus();
            Dispatcher.UIThread.RunJobs();

            HeadlessUiProbe.PressAndReleaseKey(window, Key.W, RawInputModifiers.Control, PhysicalKey.W, null);
            Assert.Equal(PracticeMode.Wait, harness1.Engine.Mode);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "+");
            Assert.Equal(105, harness1.ViewModel.Practice.TempoPercent);

            HeadlessUiProbe.PressAndReleaseKey(window, Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            Assert.Equal(PracticeState.WaitingForChord, harness1.Engine.Snapshot.State);

            // Press virtual sustain ('\') and Q (C4 = MIDI 60) via QWERTY fallback -> satisfies Wait chord!
            HeadlessUiProbe.PressKey(window, Key.Oem5, RawInputModifiers.None, PhysicalKey.Backslash, "\\");
            HeadlessUiProbe.PressAndReleaseKey(window, Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
            harness1.StepAndPump();

            Assert.True(harness1.Engine.Snapshot.IsSustainPressed);
            Assert.Equal(PracticeState.Playing, harness1.Engine.Snapshot.State);
            HeadlessUiProbe.ReleaseKey(window, Key.Oem5, RawInputModifiers.None, PhysicalKey.Backslash, "\\");
        }
        finally
        {
            window.Close();
        }

        // Restart confirms Dark theme, FallSpeed=1.5, ShowNoteNames=false persisted
        using E2EAppHarness harness2 = harness1.RecreateForRestart(withStandardDevices: false, includeGsSynth: false);
        Assert.Equal("Dark", harness2.ViewModel.Settings.SelectedTheme);
        Assert.Equal(1.5, harness2.ViewModel.Settings.FallSpeed);
        Assert.False(harness2.ViewModel.Settings.ShowNoteNames);
    }
}
