using SkiaSharp;
using Stavefall.App.Theming;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>A Windows contrast theme replaces the Theme setting while it is on, and the Theme setting returns after.</summary>
public sealed class ContrastThemeTests
{
    [Fact]
    public void ContrastTheme_RecolorsChromeAndCanvases_ThenHandsBackToTheThemeSetting()
    {
        using var harness = new E2EAppHarness("contrast_theme");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        using E2ERendererHost renderers = harness.CreateRenderers();

        try
        {
            using SKBitmap normalFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 900, 320);

            harness.ViewModel.ApplyContrastColors(ContrastColors.NightSky);
            renderers.SyncFromViewModel();

            Assert.True(harness.ViewModel.IsContrastThemeActive);
            Assert.True(harness.ViewModel.IsDarkTheme);

            using SKBitmap contrastFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 900, 320);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(normalFrame, contrastFrame) > 500, "High Contrast NightSky must visibly recolor canvas pixels.");

            var tokensXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Styles", "Fluent2Tokens.xaml"));
            Assert.Contains(tokensXaml.Descendants(), e => e.Attributes().Any(a => a.Name.LocalName == "Key" && a.Value == "HighContrast"));

            var settingsXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "SettingsView.xaml"));
            Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(settingsXaml, "SettingsContrastThemeNotice"));

            harness.ViewModel.ApplyContrastColors(null);
            renderers.SyncFromViewModel();
            Assert.False(harness.ViewModel.IsContrastThemeActive);
        }
        finally
        {
            harness.ViewModel.ApplyContrastColors(null);
        }
    }
}
