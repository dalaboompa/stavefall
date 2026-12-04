using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Stavefall.App.Theming;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// The keyboard focus ring: the Windows 11 two-tone ring, drawn outside the control and not clipped to it (a clipped
/// ring sits entirely outside the clip and does not show), with contrast-theme colours.
/// </summary>
public sealed class FocusVisualTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeyboardFocus_ShowsAnUnclippedTwoToneRing(bool isDark)
    {
        ThemeVariant theme = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        var button = new Button { Content = "Play", Classes = { "accent" } };
        var window = new Window { Content = button, Width = 300, Height = 200, RequestedThemeVariant = theme };
        window.Show();
        try
        {
            Assert.Null(button.FocusAdorner); // Only set while focused from the keyboard (:focus-visible).
            button.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(button.FocusAdorner);

            var outer = (Border)button.FocusAdorner!.Build();
            var inner = Assert.IsType<Border>(outer.Child);
            Assert.Equal(new Thickness(2), outer.BorderThickness);
            Assert.Equal(new Thickness(1), inner.BorderThickness);
            Assert.Equal(new Thickness(-3), outer.Margin);
            Assert.False(AdornerLayer.GetIsClipEnabled(outer));

            Assert.True(window.TryFindResource("FluentFocusStrokeOuterBrush", theme, out object? outerBrush));
            Assert.True(window.TryFindResource("FluentFocusStrokeInnerBrush", theme, out object? innerBrush));
            Assert.Equal(Color.Parse(isDark ? "#FFFFFF" : "#E4000000"), ((ISolidColorBrush)outerBrush!).Color);
            Assert.Equal(Color.Parse(isDark ? "#B3000000" : "#B3FFFFFF"), ((ISolidColorBrush)innerBrush!).Color);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ContrastThemes_DrawTheRingInTextAndPageColours()
    {
        ContrastColors colors = ContrastColors.NightSky;
        ResourceDictionary contrast = ContrastThemeResources.Build(colors);
        Assert.Equal(Color.FromUInt32(colors.WindowText), ((ISolidColorBrush)contrast["FluentFocusStrokeOuterBrush"]!).Color);
        Assert.Equal(Color.FromUInt32(colors.Window), ((ISolidColorBrush)contrast["FluentFocusStrokeInnerBrush"]!).Color);
    }
}
