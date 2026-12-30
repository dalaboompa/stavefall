using SkiaSharp;
using Stavefall.App.Theming;

namespace Stavefall.App.Controls;

/// <summary>
/// Colours for the Skia canvases. In the light and dark themes each call returns the designed value. While a Windows
/// contrast theme is on, every colour is mapped by its role onto the theme's system colours, so the canvases follow
/// the contrast theme like the rest of the window; semantic pill surfaces and high-contrast key fills stay opaque.
/// </summary>
internal sealed class CanvasTheme
{
    /// <summary>The designed light-theme colours.</summary>
    public static readonly CanvasTheme Light = new(isDark: false, contrast: null);
    /// <summary>The designed dark-theme colours.</summary>
    public static readonly CanvasTheme Dark = new(isDark: true, contrast: null);

    // Lightness of the designed canvas backgrounds (#1B1B1B and #F4F5F7): neutral colours are sorted by their distance from it.
    private const float DarkCanvasLuma = 0.106f, LightCanvasLuma = 0.960f;

    private readonly SKColor _window, _windowText, _highlight, _highlightText, _hotLight, _grayText, _buttonFace, _buttonText, _lighter, _darker;

    private CanvasTheme(bool isDark, ContrastColors? contrast)
    {
        IsDark = isDark;
        Contrast = contrast;
        if (contrast is not null)
        {
            _window = new SKColor(contrast.Window);
            _windowText = new SKColor(contrast.WindowText);
            _highlight = new SKColor(contrast.Highlight);
            _highlightText = new SKColor(contrast.HighlightText);
            _hotLight = new SKColor(contrast.HotLight);
            _grayText = new SKColor(contrast.GrayText);
            _buttonFace = new SKColor(contrast.ButtonFace);
            _buttonText = new SKColor(contrast.ButtonText);
            // Piano keys keep their real-world look in every contrast theme: white keys take the lighter system colour.
            (_lighter, _darker) = contrast.IsDark ? (_windowText, _window) : (_window, _windowText);
        }
    }

    /// <summary>Gets a value indicating whether the canvas background is dark.</summary>
    public bool IsDark
    {
        get;
    }

    /// <summary>Gets the active contrast theme, or <see langword="null"/> for the designed themes.</summary>
    public ContrastColors? Contrast
    {
        get;
    }

    /// <summary>Gets a value indicating whether a Windows High Contrast palette is active.</summary>
    public bool IsHighContrast => Contrast is not null;

    /// <summary>Gets the High Contrast window surface colour (opaque).</summary>
    public SKColor HighContrastWindow => _window.WithAlpha(255);

    /// <summary>Gets the High Contrast window foreground colour (opaque).</summary>
    public SKColor HighContrastWindowText => _windowText.WithAlpha(255);

    /// <summary>Gets the High Contrast highlight accent colour (opaque).</summary>
    public SKColor HighContrastHighlight => _highlight.WithAlpha(255);

    /// <summary>Gets the High Contrast foreground colour paired with <see cref="HighContrastHighlight"/> (opaque).</summary>
    public SKColor HighContrastHighlightText => _highlightText.WithAlpha(255);

    /// <summary>Gets the High Contrast hotlight accent colour (opaque).</summary>
    public SKColor HighContrastHotLight => _hotLight.WithAlpha(255);

    /// <summary>Gets the High Contrast disabled/inactive foreground colour (opaque).</summary>
    public SKColor HighContrastGrayText => _grayText.WithAlpha(255);

    /// <summary>Returns the shared designed theme, or a contrast theme built from <paramref name="contrast"/>.</summary>
    public static CanvasTheme For(bool isDark, ContrastColors? contrast) => contrast is null ? (isDark ? Dark : Light) : new CanvasTheme(contrast.IsDark, contrast);

    /// <summary>Returns the colour for this theme from its designed dark and light values (0xAARRGGBB).</summary>
    public SKColor Color(uint darkArgb, uint lightArgb)
    {
        if (Contrast is null)
        {
            return new SKColor(IsDark ? darkArgb : lightArgb);
        }
        uint darkRgb = darkArgb & 0xFFFFFFu;
        if (IsStatusPillSurfaceRgb(darkRgb))
        {
            // Status pill surfaces must never collapse onto SystemColorGrayTextColor or translucent alpha in High Contrast.
            return _buttonFace.WithAlpha(255);
        }
        uint designed = IsDark ? darkArgb : lightArgb;
        return MapRole(darkRgb, designed).WithAlpha((byte)(designed >> 24));
    }

    /// <summary>Returns an opaque status pill background colour guaranteed to pair cleanly with <see cref="PillForeground"/> in High Contrast.</summary>
    public SKColor PillBackground(uint darkArgb, uint lightArgb) =>
        Contrast is null ? new SKColor(IsDark ? darkArgb : lightArgb) : _buttonFace.WithAlpha(255);

    /// <summary>Returns a status pill foreground text colour achieving &gt;= 7:1 contrast against <see cref="PillBackground"/> in High Contrast themes.</summary>
    public SKColor PillForeground(uint darkArgb, uint lightArgb) =>
        Contrast is null ? new SKColor(IsDark ? darkArgb : lightArgb) : _buttonText.WithAlpha(255);

    /// <summary>Returns an opaque status pill border colour preserving semantic accent distinction in High Contrast.</summary>
    public SKColor PillBorder(uint darkArgb, uint lightArgb)
    {
        if (Contrast is null)
        {
            return new SKColor(IsDark ? darkArgb : lightArgb);
        }
        SKColor mapped = MapRole(darkArgb & 0xFFFFFFu, IsDark ? darkArgb : lightArgb);
        if (mapped == _window || mapped == _grayText)
        {
            mapped = _windowText;
        }
        return mapped.WithAlpha(255);
    }

    /// <summary>
    /// Returns the wrong-key fill colour. In High Contrast themes, inverts against the resting key colour
    /// so wrong white keys never collapse onto resting white <c>SystemColorWindowTextColor</c>.
    /// </summary>
    public SKColor WrongKeyFill(bool isBlack, uint darkArgb, uint lightArgb) =>
        Contrast is null
            ? Color(darkArgb, lightArgb)
            : (isBlack ? _lighter : _darker).WithAlpha(255);

    /// <summary>Returns a hand colour: the user's colour normally, the two accent system colours in a contrast theme.</summary>
    public SKColor Hand(SKColor handColor, bool isLeft) => Contrast is null ? handColor : (isLeft ? _hotLight : _highlight).WithAlpha(handColor.Alpha);

    private static bool IsStatusPillSurfaceRgb(uint darkRgb) =>
        darkRgb is 0x433519 or 0x2C2C2C or 0x442726;

    private SKColor MapRole(uint darkRgb, uint designed) => darkRgb switch
    {
        0xFCE100 => _hotLight,                            // caution: key to play, Perfect, waiting, sustain, downbeat
        0x6CCB5F or 0x60CDFF or 0x0078D4 => _highlight,   // success and accent: hits, pressed and playing keys
        0xFF99A4 => _windowText,                          // danger: misses and wrong notes (each also has a cross)
        0xECEFF3 => _lighter,                             // white key
        0x262629 => _darker,                              // black key
        0x3C3C3C => _darker,                              // dividers between white keys
        0x3E3E42 => _darker,                              // black-key outline
        0x475569 => _darker,                              // resting key labels (drawn on white keys)
        _ => Neutral(designed),
    };

    private SKColor Neutral(uint designed)
    {
        float distance = Math.Abs(ContrastColors.Luma(designed) - (IsDark ? DarkCanvasLuma : LightCanvasLuma));
        return distance < 0.05f ? _window : distance < 0.25f ? _grayText : _windowText;
    }
}
