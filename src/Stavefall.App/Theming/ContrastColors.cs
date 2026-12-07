using System.Runtime.InteropServices;
using SkiaSharp;

namespace Stavefall.App.Theming;

/// <summary>
/// The system colours of an active Windows contrast theme, as 0xAARRGGBB values. Stavefall draws its canvases with these
/// colours while a contrast theme is active so they match Windows High Contrast chrome.
/// </summary>
/// <param name="Window">Page background.</param>
/// <param name="WindowText">Text and outlines on the page background.</param>
/// <param name="Highlight">Selection and accent background.</param>
/// <param name="HighlightText">Text on <paramref name="Highlight"/>.</param>
/// <param name="HotLight">Hyperlinks; used for a second accent.</param>
/// <param name="GrayText">Disabled text and secondary lines.</param>
/// <param name="ButtonFace">Button background.</param>
/// <param name="ButtonText">Button text.</param>
public sealed record ContrastColors(uint Window, uint WindowText, uint Highlight, uint HighlightText, uint HotLight, uint GrayText, uint ButtonFace, uint ButtonText)
{
    /// <summary>Gets colours close to the Windows 11 "Night sky" contrast theme (used off Windows and in tests).</summary>
    public static ContrastColors NightSky { get; } = new(0xFF000000, 0xFFFFFFFF, 0xFFD6B4FD, 0xFF2B2B2B, 0xFF8080FF, 0xFFA6A6A6, 0xFF000000, 0xFFFFFFFF);

    /// <summary>Gets colours close to the Windows 11 "Desert" contrast theme (used in tests).</summary>
    public static ContrastColors Desert { get; } = new(0xFFFFFAEF, 0xFF3D3D3D, 0xFF903909, 0xFFFFF5E3, 0xFF1C5E75, 0xFF676767, 0xFFFFFAEF, 0xFF3D3D3D);

    private static readonly double[] SrgbToLinearLut = CreateSrgbToLinearLut();

    /// <summary>Gets a value indicating whether the page background is darker than the text.</summary>
    public bool IsDark => Luma(Window) < Luma(WindowText);

    /// <summary>Returns the perceived lightness (0 to 1) of an 0xAARRGGBB colour, ignoring alpha.</summary>
    public static float Luma(uint argb) => ((0.299f * ((argb >> 16) & 0xFF)) + (0.587f * ((argb >> 8) & 0xFF)) + (0.114f * (argb & 0xFF))) / 255f;

    /// <summary>Computes the WCAG 2.1 relative luminance (<c>0.0..1.0</c>) of <paramref name="color"/>, ignoring alpha.</summary>
    public static double RelativeLuminance(SKColor color) =>
        (0.2126 * SrgbToLinearLut[color.Red])
        + (0.7152 * SrgbToLinearLut[color.Green])
        + (0.0722 * SrgbToLinearLut[color.Blue]);

    /// <summary>
    /// Computes the WCAG 2.1 contrast ratio (<c>(L1 + 0.05) / (L2 + 0.05)</c>) between <paramref name="foreground"/>
    /// (alpha-composited over <paramref name="background"/> when translucent) and <paramref name="background"/>.
    /// </summary>
    public static double ContrastRatio(SKColor foreground, SKColor background)
    {
        SKColor bg = background.Alpha >= 255 ? background : AlphaBlend(background, SKColors.Black);
        SKColor fg = foreground.Alpha >= 255 ? foreground : AlphaBlend(foreground, bg);
        double l1 = RelativeLuminance(fg);
        double l2 = RelativeLuminance(bg);
        return l1 >= l2 ? (l1 + 0.05) / (l2 + 0.05) : (l2 + 0.05) / (l1 + 0.05);
    }

    /// <summary>
    /// Ensures <paramref name="foreground"/> achieves at least <paramref name="minRatio"/> WCAG 2.1 contrast against
    /// <paramref name="background"/> by preserving colors that already pass (including High Contrast system colors)
    /// and otherwise raising alpha / adjusting luminance away from <paramref name="background"/>.
    /// </summary>
    public static SKColor EnsureMinimumContrast(SKColor foreground, SKColor background, double minRatio = 4.5)
    {
        if (!double.IsFinite(minRatio) || minRatio <= 1.0)
        {
            return foreground;
        }

        SKColor bg = background.Alpha >= 255 ? background : AlphaBlend(background, SKColors.Black);
        if (ContrastRatio(foreground, bg) >= minRatio)
        {
            return foreground;
        }

        SKColor fgOpaque = foreground.WithAlpha(255);
        if (foreground.Alpha < 255 && ContrastRatio(fgOpaque, bg) >= minRatio)
        {
            int loA = foreground.Alpha;
            int hiA = 255;
            byte bestA = 255;
            while (loA <= hiA)
            {
                int midA = loA + ((hiA - loA) >> 1);
                SKColor candidate = foreground.WithAlpha((byte)midA);
                if (ContrastRatio(candidate, bg) >= minRatio)
                {
                    bestA = (byte)midA;
                    hiA = midA - 1;
                }
                else
                {
                    loA = midA + 1;
                }
            }
            return foreground.WithAlpha(bestA);
        }

        double bgLum = RelativeLuminance(bg);
        double fgLum = RelativeLuminance(fgOpaque);
        double whiteRatio = (1.0 + 0.05) / (bgLum + 0.05);
        double blackRatio = (bgLum + 0.05) / 0.05;

        bool preferLighten = fgLum >= bgLum
            ? (whiteRatio >= minRatio || whiteRatio >= blackRatio)
            : (blackRatio < minRatio && whiteRatio > blackRatio);

        SKColor target = preferLighten ? SKColors.White : SKColors.Black;
        double targetRatio = preferLighten ? whiteRatio : blackRatio;
        if (targetRatio < minRatio)
        {
            target = whiteRatio >= blackRatio ? SKColors.White : SKColors.Black;
            if (Math.Max(whiteRatio, blackRatio) < minRatio)
            {
                return target;
            }
        }

        double lo = 0.0;
        double hi = 1.0;
        SKColor best = target;
        for (int i = 0; i < 16; i++)
        {
            double mid = (lo + hi) * 0.5;
            byte r = (byte)Math.Clamp((int)Math.Round(fgOpaque.Red + ((target.Red - fgOpaque.Red) * mid)), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(fgOpaque.Green + ((target.Green - fgOpaque.Green) * mid)), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round(fgOpaque.Blue + ((target.Blue - fgOpaque.Blue) * mid)), 0, 255);
            var candidate = new SKColor(r, g, b, 255);
            if (ContrastRatio(candidate, bg) >= minRatio)
            {
                best = candidate;
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }

        return best;
    }

    private static SKColor AlphaBlend(SKColor fg, SKColor bg)
    {
        if (fg.Alpha >= 255)
        {
            return fg;
        }
        double a = fg.Alpha / 255.0;
        double invA = 1.0 - a;
        return new SKColor(
            (byte)Math.Clamp((int)Math.Round((fg.Red * a) + (bg.Red * invA)), 0, 255),
            (byte)Math.Clamp((int)Math.Round((fg.Green * a) + (bg.Green * invA)), 0, 255),
            (byte)Math.Clamp((int)Math.Round((fg.Blue * a) + (bg.Blue * invA)), 0, 255),
            255);
    }

    private static double[] CreateSrgbToLinearLut()
    {
        var lut = new double[256];
        for (int i = 0; i < 256; i++)
        {
            double s = i / 255.0;
            lut[i] = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    /// <summary>
    /// Returns the active Windows contrast theme's colours when <paramref name="isHighContrast"/> is <see langword="true"/>,
    /// or <see langword="null"/> otherwise.
    /// </summary>
    public static ContrastColors? FromHighContrastFlag(bool isHighContrast)
    {
        if (!isHighContrast)
        {
            return null;
        }
        return OperatingSystem.IsWindows() ? ReadWindowsSystemColors() : NightSky;
    }

    /// <summary>Reads the current Win32 system colours via <c>GetSysColor</c>.</summary>
    public static ContrastColors ReadWindowsSystemColors() => new(
        SysColor(ColorWindow), SysColor(ColorWindowText), SysColor(ColorHighlight), SysColor(ColorHighlightText),
        SysColor(ColorHotLight), SysColor(ColorGrayText), SysColor(ColorButtonFace), SysColor(ColorButtonText));

    private const int ColorWindow = 5, ColorWindowText = 8, ColorHighlight = 13, ColorHighlightText = 14, ColorButtonFace = 15, ColorGrayText = 17, ColorButtonText = 18, ColorHotLight = 26;

    // GetSysColor returns a COLORREF (0x00BBGGRR).
    private static uint SysColor(int index)
    {
        uint bgr = GetSysColor(index);
        return 0xFF000000u | ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetSysColor(int nIndex);
}
