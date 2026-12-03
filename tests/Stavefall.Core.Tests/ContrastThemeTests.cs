using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>Windows contrast themes: the chrome and the canvases use the theme's system colours only.</summary>
public sealed partial class ContrastThemeTests
{
    [Fact]
    public void DesignedThemes_ReturnTheDesignedColours()
    {
        Assert.Equal(new SKColor(0xFF1B1B1B), CanvasTheme.Dark.Color(0xFF1B1B1B, 0xFFF4F5F7));
        Assert.Equal(new SKColor(0xFFF4F5F7), CanvasTheme.Light.Color(0xFF1B1B1B, 0xFFF4F5F7));
        var hand = new SKColor(0x25, 0x63, 0xEB);
        Assert.Equal(hand, CanvasTheme.Dark.Hand(hand, isLeft: false));
        Assert.Same(CanvasTheme.Dark, CanvasTheme.For(true, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ContrastTheme_MapsEveryRoleOntoSystemColours(bool nightSky)
    {
        ContrastColors c = nightSky ? ContrastColors.NightSky : ContrastColors.Desert;
        CanvasTheme t = CanvasTheme.For(isDark: false, c);
        uint lighter = c.IsDark ? c.WindowText : c.Window, darker = c.IsDark ? c.Window : c.WindowText;

        Assert.Equal(new SKColor(c.Window), t.Color(0xFF1B1B1B, 0xFFF4F5F7));     // canvas background
        Assert.Equal(new SKColor(c.WindowText), t.Color(0xFFE2E8F0, 0xFF0F172A)); // notation ink
        Assert.Equal(new SKColor(c.HotLight), t.Color(0xFFFCE100, 0xFF9D5D00));   // key to play
        Assert.Equal(new SKColor(c.Highlight), t.Color(0xFF6CCB5F, 0xFF0F7B0F));  // hit
        Assert.Equal(new SKColor(c.WindowText), t.Color(0xFFFF99A4, 0xFFC42B1C)); // miss
        Assert.Equal(new SKColor(lighter), t.Color(0xFFECEFF3, 0xFFFFFFFF));      // white key
        Assert.Equal(new SKColor(darker), t.Color(0xFF262629, 0xFF18181B));       // black key
        Assert.Equal(new SKColor(c.Highlight), t.Hand(new SKColor(0x25, 0x63, 0xEB), isLeft: false));
        Assert.Equal(new SKColor(c.HotLight), t.Hand(new SKColor(0x16, 0xA3, 0x4A), isLeft: true));
        Assert.Equal(0x80, t.Color(0x80FCE100, 0x809D5D00).Alpha);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void FallingNotes_DrawsInSystemColours_WithRealWorldKeyShading(bool nightSky)
    {
        ContrastColors c = nightSky ? ContrastColors.NightSky : ContrastColors.Desert;
        var engine = new PracticeEngine(new FakePracticeClock(), new MidiInputQueue());
        using var control = new FallingNotesControl { IsDarkTheme = c.IsDark, Contrast = c, ShowNoteNames = false };
        control.SetEngine(engine);
        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        control.DrawFrame(surface.Canvas, 1280f, 360f);
        using SKImage image = surface.Snapshot();
        using SKBitmap frame = SKBitmap.FromImage(image);

        (float x, float w, float hitLineY) = control.GetKeyColumnForTest(60);
        uint lighter = c.IsDark ? c.WindowText : c.Window;
        Assert.Equal(new SKColor(c.Window), frame.GetPixel(5, 5));
        Assert.Equal(new SKColor(lighter), frame.GetPixel((int)(x + w * 0.5f), (int)(hitLineY + (360f - hitLineY) * 0.85f)));
    }

    [AvaloniaFact]
    public void ContrastResources_CoverEveryFluentTokenBrush()
    {
        string tokens = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Styles", "Fluent2Tokens.axaml"));
        var keys = TokenBrushKey().Matches(tokens).Select(m => m.Groups["key"].Value).Distinct().ToList();
        Assert.NotEmpty(keys);

        var resources = ContrastThemeResources.Build(ContrastColors.NightSky);
        var missing = keys.Where(k => !resources.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, "No contrast colour for: " + string.Join(", ", missing));
        Assert.Equal(Color.FromUInt32(ContrastColors.NightSky.WindowText), ((ISolidColorBrush)resources["FluentTextPrimaryBrush"]!).Color);
    }

    [Fact]
    public void ContrastColors_IsDark_FollowsThePageColour()
    {
        Assert.True(ContrastColors.NightSky.IsDark);
        Assert.False(ContrastColors.Desert.IsDark);
        Assert.Null(ContrastColors.FromPlatform(null));
    }

    [GeneratedRegex(@"<SolidColorBrush x:Key=""(?<key>Fluent\w+Brush)""")]
    private static partial Regex TokenBrushKey();
}
