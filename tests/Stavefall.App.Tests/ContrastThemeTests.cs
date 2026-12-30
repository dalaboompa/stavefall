using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>Windows contrast themes: the WinUI 3 HighContrast ThemeDictionary and the Skia canvases use system colours only.</summary>
[Collection("WinMmSerialHardware")]
public sealed class ContrastThemeTests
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FallingNotes_DrawsInSystemColours_WithRealWorldKeyShading(bool nightSky)
    {
        ContrastColors c = nightSky ? ContrastColors.NightSky : ContrastColors.Desert;
        var engine = new PracticeEngine(new FakePracticeClock(), new MidiInputQueue());
        using var control = new FallingNotesRenderer { IsDarkTheme = c.IsDark, Contrast = c, ShowNoteNames = false };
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

    [Fact]
    public void HighContrastThemeDictionary_CoversEveryFluentTokenBrushWithSystemColors()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Styles", "Fluent2Tokens.xaml");
        XDocument doc = XDocument.Load(path);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        Dictionary<string, XElement> dicts = doc.Descendants(p + "ResourceDictionary")
            .Where(d => d.Attribute(x + "Key") is not null)
            .ToDictionary(d => d.Attribute(x + "Key")!.Value, StringComparer.Ordinal);

        Assert.True(dicts.ContainsKey("Light"));
        Assert.True(dicts.ContainsKey("Dark"));
        Assert.True(dicts.ContainsKey("HighContrast"));

        HashSet<string> lightKeys = dicts["Light"].Elements(p + "SolidColorBrush").Select(e => e.Attribute(x + "Key")!.Value).ToHashSet(StringComparer.Ordinal);
        HashSet<string> darkKeys = dicts["Dark"].Elements(p + "SolidColorBrush").Select(e => e.Attribute(x + "Key")!.Value).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, string> hcEntries = dicts["HighContrast"].Elements(p + "SolidColorBrush")
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Attribute("Color")?.Value ?? string.Empty, StringComparer.Ordinal);

        Assert.NotEmpty(lightKeys);
        Assert.Equal(lightKeys, darkKeys);

        List<string> missing = lightKeys.Where(k => !hcEntries.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, "Missing in HighContrast ThemeDictionary: " + string.Join(", ", missing));
        Assert.All(hcEntries, kvp => Assert.Contains("SystemColor", kvp.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void ContrastColors_IsDark_FollowsThePageColour()
    {
        Assert.True(ContrastColors.NightSky.IsDark);
        Assert.False(ContrastColors.Desert.IsDark);
        Assert.Null(ContrastColors.FromHighContrastFlag(false));
    }
}
