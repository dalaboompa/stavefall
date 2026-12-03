using System.Runtime.InteropServices;
using Avalonia.Platform;

namespace Stavefall.App.Theming;

/// <summary>
/// The system colours of an active Windows contrast theme, as 0xAARRGGBB values. Stavefall draws its chrome and its
/// canvases with these colours only while a contrast theme is on.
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

    /// <summary>Gets a value indicating whether the page background is darker than the text.</summary>
    public bool IsDark => Luma(Window) < Luma(WindowText);

    /// <summary>Returns the perceived lightness (0 to 1) of an 0xAARRGGBB colour, ignoring alpha.</summary>
    public static float Luma(uint argb) => ((0.299f * ((argb >> 16) & 0xFF)) + (0.587f * ((argb >> 8) & 0xFF)) + (0.114f * (argb & 0xFF))) / 255f;

    /// <summary>
    /// Returns the active contrast theme's colours, or <see langword="null"/> when the platform reports no contrast
    /// preference. On Windows the colours come from <c>GetSysColor</c>; elsewhere <see cref="NightSky"/> stands in.
    /// </summary>
    public static ContrastColors? FromPlatform(PlatformColorValues? values)
    {
        if (values?.ContrastPreference != ColorContrastPreference.High)
        {
            return null;
        }
        if (!OperatingSystem.IsWindows())
        {
            return NightSky;
        }
        return new ContrastColors(
            SysColor(ColorWindow), SysColor(ColorWindowText), SysColor(ColorHighlight), SysColor(ColorHighlightText),
            SysColor(ColorHotLight), SysColor(ColorGrayText), SysColor(ColorButtonFace), SysColor(ColorButtonText));
    }

    private const int ColorWindow = 5, ColorWindowText = 8, ColorHighlight = 13, ColorHighlightText = 14, ColorButtonFace = 15, ColorGrayText = 17, ColorButtonText = 18, ColorHotLight = 26;

    // GetSysColor returns a COLORREF (0x00BBGGRR).
    private static uint SysColor(int index)
    {
        uint bgr = GetSysColor(index);
        return 0xFF000000u | ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern uint GetSysColor(int nIndex);
}
