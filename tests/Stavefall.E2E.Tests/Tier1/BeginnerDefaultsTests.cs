using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>First-launch defaults aimed at beginners: Wait mode, BuiltInPiano audio, and a single essentials toolbar row.</summary>
public sealed class BeginnerDefaultsTests
{
    [Fact]
    public void FreshSettings_StartInWaitMode_WithBuiltInPianoAndOptionsCollapsed()
    {
        using var harness = new E2EAppHarness("beginner_defaults", initialSettings: new AppSettings());
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        Assert.Equal(PracticeMode.Wait, harness.ViewModel.Practice.SelectedMode);
        Assert.Equal(PracticeMode.Wait, harness.Engine.Mode);
        Assert.Equal(MidiOutputMode.BuiltInPiano, new AppSettings().OutputMode);
        Assert.Equal(MidiOutputMode.BuiltInPiano, harness.DeviceManager.OutputMode);
        Assert.Equal(MidiOutputMode.BuiltInPiano, harness.ViewModel.SelectedOutputMode);
        Assert.False(harness.ViewModel.Practice.ShowAllPracticeControls);

        var practiceXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "PracticeView.xaml"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "PlayPauseButton"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "ModeComboBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "ViewModeComboBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "LoopStartNumberBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "SpeedTrainerCheckBox"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(practiceXaml, "MoreOptionsToggle"));
    }

    [Fact]
    public void OptionsToggle_AndModeChoice_ArePersistedAcrossRestart()
    {
        var harness = new E2EAppHarness("beginner_persist", initialSettings: new AppSettings());
        try
        {
            harness.ViewModel.Practice.ShowAllPracticeControls = true;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;

            AppSettings saved = harness.SettingsStore.Load();
            Assert.True(saved.ShowAllPracticeControls);
            Assert.Equal(PracticeMode.PlayAlong, saved.PracticeMode);

            harness = harness.RecreateForRestart();
            Assert.True(harness.ViewModel.Practice.ShowAllPracticeControls);
            Assert.Equal(PracticeMode.PlayAlong, harness.ViewModel.Practice.SelectedMode);

            // The Ctrl+W shortcut path persists too.
            harness.ViewModel.Practice.ToggleWaitModeCommand.Execute(null);
            Assert.Equal(PracticeMode.Wait, harness.SettingsStore.Load().PracticeMode);
        }
        finally
        {
            harness.Dispose();
        }
    }
}
