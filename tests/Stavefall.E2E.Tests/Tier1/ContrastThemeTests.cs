using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Theming;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>A Windows contrast theme replaces the Theme setting while it is on, and the Theme setting returns after.</summary>
public sealed class ContrastThemeTests
{
    [AvaloniaFact]
    public void ContrastTheme_RecolorsChromeAndCanvases_ThenHandsBackToTheThemeSetting()
    {
        using var harness = new E2EAppHarness("contrast_theme");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        MainWindow window = harness.CreateWindow();
        try
        {
            harness.ViewModel.ApplyContrastColors(ContrastColors.NightSky);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal("ContrastDark", Application.Current!.ActualThemeVariant.Key);
            Assert.True(harness.ViewModel.IsDarkTheme);
            Assert.True(window.TryFindResource("FluentTextPrimaryBrush", window.ActualThemeVariant, out object? text));
            Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(text).Color);
            Assert.True(window.TryFindResource("FluentAccentBrush", window.ActualThemeVariant, out object? accent));
            Assert.Equal(Color.FromUInt32(ContrastColors.NightSky.Highlight), Assert.IsAssignableFrom<ISolidColorBrush>(accent).Color);

            harness.ViewModel.NavigateToSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var notice = window.FindControl<UserControl>("SettingsWorkspace")!.FindControl<TextBlock>("SettingsContrastThemeNotice")!;
            Assert.True(notice.IsEffectivelyVisible);

            harness.ViewModel.ApplyContrastColors(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.NotEqual("ContrastDark", Application.Current.ActualThemeVariant.Key);
            Assert.False(notice.IsEffectivelyVisible);
        }
        finally
        {
            harness.ViewModel.ApplyContrastColors(null);
            window.Close();
        }
    }
}
