using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Settings &gt; Display &gt; Text size scales the whole window, within the space the window has.</summary>
public sealed class TextSizeScalingTests
{
    [AvaloniaTheory]
    [InlineData(1920.0, 1080.0, 150, 1.5)]
    [InlineData(1920.0, 1080.0, 125, 1.25)]
    [InlineData(1280.0, 720.0, 150, 1.38)]
    [InlineData(1280.0, 720.0, 100, 1.0)]
    public void TextSize_ScalesWholeWindow_ButNeverBelowTheWindowMinimumLayout(double width, double height, int percent, double expectedScale)
    {
        using var harness = new E2EAppHarness($"text_size_{percent}", initialSettings: new AppSettings { TextScalePercent = percent });
        MainWindow window = harness.CreateWindow(width, height);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(expectedScale, ReadScale(window), 2);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ChangingTextSizeInSettings_AppliesAtOnce_AndIsSaved()
    {
        using var harness = new E2EAppHarness("text_size_live", initialSettings: new AppSettings());
        MainWindow window = harness.CreateWindow(1920, 1080);
        try
        {
            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(1.0, ReadScale(window), 2);

            var combo = window.FindControl<UserControl>("SettingsWorkspace")!.FindControl<ComboBox>("SettingsTextSizeComboBox")!;
            Assert.True(combo.IsEffectivelyVisible);
            Assert.StartsWith("Windows setting", combo.SelectedItem!.ToString(), StringComparison.Ordinal);

            combo.SelectedItem = harness.ViewModel.Settings.TextSizeOptions.Single(o => o.Percent == 125);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(1.25, ReadScale(window), 2);
            Assert.Equal(125, harness.SettingsStore.Load().TextScalePercent);
        }
        finally
        {
            window.Close();
        }
    }

    private static double ReadScale(MainWindow window)
    {
        var host = window.FindControl<LayoutTransformControl>("AppZoomHost")!;
        return host.LayoutTransform switch
        {
            null => 1.0,
            ScaleTransform s => s.ScaleX,
            var other => throw new Xunit.Sdk.XunitException($"Unexpected transform {other.GetType().Name}."),
        };
    }
}
