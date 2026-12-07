using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Settings &gt; Display &gt; Text size scales typography via WinUI native scaling and persists cleanly.</summary>
public sealed class TextSizeScalingTests
{
    [Theory]
    [InlineData(100, 1.0)]
    [InlineData(125, 1.25)]
    [InlineData(150, 1.5)]
    public void TextSize_ResolvesExpectedUiScale_FromSettings(int percent, double expectedScale)
    {
        using var harness = new E2EAppHarness($"text_size_{percent}", initialSettings: new AppSettings { TextScalePercent = percent });
        Assert.Equal(expectedScale, harness.ViewModel.UiScale, 2);
    }

    [Fact]
    public void ChangingTextSizeInSettings_AppliesAtOnce_AndIsSaved()
    {
        using var harness = new E2EAppHarness("text_size_live", initialSettings: new AppSettings());
        harness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.Equal(1.0, harness.ViewModel.UiScale, 2);

        var settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsTextSizeComboBox"));
        Assert.StartsWith("Windows setting", harness.ViewModel.Settings.SelectedTextSize!.ToString(), StringComparison.Ordinal);

        harness.ViewModel.Settings.SelectedTextSize = harness.ViewModel.Settings.TextSizeOptions.Single(o => o.Percent == 125);

        Assert.Equal(1.25, harness.ViewModel.UiScale, 2);
        Assert.Equal(125, harness.SettingsStore.Load().TextScalePercent);
    }
}
