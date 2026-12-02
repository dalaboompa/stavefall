using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>First-launch defaults aimed at beginners: Wait mode and a single essentials toolbar row.</summary>
public sealed class BeginnerDefaultsTests
{
    [AvaloniaFact]
    public void FreshSettings_StartInWaitMode_WithOptionsCollapsed()
    {
        using var harness = new E2EAppHarness("beginner_defaults", initialSettings: new AppSettings());
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        MainWindow window = harness.CreateWindow();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;

            Assert.Equal(PracticeMode.Wait, harness.ViewModel.Practice.SelectedMode);
            Assert.Equal(PracticeMode.Wait, harness.Engine.Mode);
            Assert.False(harness.ViewModel.Practice.ShowAllPracticeControls);

            Assert.True(practiceView.FindControl<Button>("PlayPauseButton")!.IsEffectivelyVisible);
            Assert.True(practiceView.FindControl<ComboBox>("ModeComboBox")!.IsEffectivelyVisible);
            Assert.True(practiceView.FindControl<ComboBox>("ViewModeComboBox")!.IsEffectivelyVisible);
            Assert.False(practiceView.FindControl<NumericUpDown>("LoopStartInput")!.IsEffectivelyVisible);
            Assert.False(practiceView.FindControl<CheckBox>("SpeedTrainerCheckBox")!.IsEffectivelyVisible);

            var toggle = practiceView.FindControl<ToggleButton>("MoreOptionsToggle")!;
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.True(toggle.Bounds.Width >= 40 && toggle.Bounds.Height >= 40);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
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

            // The W shortcut path persists too.
            harness.ViewModel.Practice.ToggleWaitModeCommand.Execute(null);
            Assert.Equal(PracticeMode.Wait, harness.SettingsStore.Load().PracticeMode);
        }
        finally
        {
            harness.Dispose();
        }
    }
}
