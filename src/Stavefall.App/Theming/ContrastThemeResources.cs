using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Stavefall.App.Theming;

/// <summary>
/// Builds the theme used while a Windows contrast theme is on: every Fluent token brush, and the Fluent accent and
/// base colours the stock control templates read, are set to the theme's system colours.
/// </summary>
internal static class ContrastThemeResources
{
    /// <summary>The contrast variant for themes with a dark page (inherits the dark Fluent resources).</summary>
    public static readonly ThemeVariant ContrastDark = new("ContrastDark", ThemeVariant.Dark);
    /// <summary>The contrast variant for themes with a light page (inherits the light Fluent resources).</summary>
    public static readonly ThemeVariant ContrastLight = new("ContrastLight", ThemeVariant.Light);

    /// <summary>Installs the resources for <paramref name="colors"/> on <paramref name="app"/> and returns the variant to request.</summary>
    public static ThemeVariant Install(Application app, ContrastColors colors)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(colors);
        ThemeVariant variant = colors.IsDark ? ContrastDark : ContrastLight;
        app.Resources.ThemeDictionaries[variant] = Build(colors);
        return variant;
    }

    /// <summary>Returns the resource dictionary for <paramref name="c"/> (exposed for tests).</summary>
    internal static ResourceDictionary Build(ContrastColors c)
    {
        Color window = Color.FromUInt32(c.Window), text = Color.FromUInt32(c.WindowText), highlight = Color.FromUInt32(c.Highlight);
        Color highlightText = Color.FromUInt32(c.HighlightText), hotLight = Color.FromUInt32(c.HotLight), gray = Color.FromUInt32(c.GrayText);
        Color buttonFace = Color.FromUInt32(c.ButtonFace), buttonText = Color.FromUInt32(c.ButtonText);
        var d = new ResourceDictionary();

        // Surfaces: page and cards share the page colour; outlines carry the structure instead of tints and shadows.
        foreach (string key in (string[])["FluentBaseBackgroundBrush", "FluentNavPaneBackgroundBrush", "FluentHeaderBackgroundBrush", "FluentLayerBackgroundBrush",
                     "FluentCardBackgroundBrush", "FluentCardSecondaryBrush", "FluentCardHoverBrush", "FluentDialogBackgroundBrush", "FluentDialogFooterBrush",
                     "FluentSubtleHoverBrush", "FluentSubtlePressedBrush", "FluentSubtleSelectedBrush", "FluentSubtleSelectedHoverBrush",
                     "FluentAccentSubtleFillBrush", "FluentAccentSubtleHoverBrush", "FluentAccentSubtlePressedBrush",
                     "FluentSuccessFillBrush", "FluentWarningFillBrush", "FluentDangerFillBrush", "FluentInfoFillBrush"])
        {
            d[key] = new SolidColorBrush(window);
        }

        foreach (string key in (string[])["FluentControlFillBrush", "FluentControlHoverBrush", "FluentControlPressedBrush", "FluentKeycapFillBrush"])
        {
            d[key] = new SolidColorBrush(buttonFace);
        }

        foreach (string key in (string[])["FluentLayerBorderBrush", "FluentCardStrokeBrush", "FluentCardElevationBottomBrush", "FluentDividerBrush",
                     "FluentControlStrokeBrush", "FluentControlStrokeSecondaryBrush", "FluentDialogBorderBrush", "FluentKeycapBorderBrush",
                     "FluentTextPrimaryBrush", "FluentTextSecondaryBrush", "FluentTextTertiaryBrush",
                     "FluentSuccessTextBrush", "FluentSuccessBorderBrush", "FluentWarningTextBrush", "FluentWarningBorderBrush",
                     "FluentDangerTextBrush", "FluentDangerBorderBrush", "FluentInfoTextBrush", "FluentInfoBorderBrush"])
        {
            d[key] = new SolidColorBrush(text);
        }

        d["FluentTextDisabledBrush"] = new SolidColorBrush(gray);
        foreach (string key in (string[])["FluentAccentBrush", "FluentAccentHoverBrush", "FluentAccentPressedBrush", "FluentAccentSubtleBorderBrush"])
        {
            d[key] = new SolidColorBrush(highlight);
        }

        d["FluentTextOnAccentBrush"] = new SolidColorBrush(highlightText);
        d["FluentFocusStrokeOuterBrush"] = new SolidColorBrush(text);
        d["FluentFocusStrokeInnerBrush"] = new SolidColorBrush(window);
        d["FluentSmokeOverlayBrush"] = new SolidColorBrush(Color.FromArgb(0xB3, window.R, window.G, window.B));
        d["FluentCardShadow"] = default(BoxShadows);
        d["FluentDialogShadow"] = default(BoxShadows);

        // Colours read by the stock Fluent templates (check boxes, sliders, combo box pop-ups, scroll bars).
        foreach (string key in (string[])["SystemAccentColor", "SystemAccentColorDark1", "SystemAccentColorDark2", "SystemAccentColorDark3",
                     "SystemAccentColorLight1", "SystemAccentColorLight2", "SystemAccentColorLight3"])
        {
            d[key] = highlight;
        }

        d["SystemBaseHighColor"] = text;
        d["SystemBaseMediumHighColor"] = text;
        d["SystemBaseMediumColor"] = text;
        d["SystemBaseMediumLowColor"] = gray;
        d["SystemBaseLowColor"] = gray;
        d["SystemAltHighColor"] = window;
        d["SystemAltMediumHighColor"] = window;
        d["SystemAltMediumColor"] = window;
        d["SystemAltMediumLowColor"] = window;
        d["SystemAltLowColor"] = window;
        d["SystemChromeLowColor"] = window;
        d["SystemChromeMediumLowColor"] = window;
        d["SystemChromeMediumColor"] = buttonFace;
        d["SystemChromeHighColor"] = text;
        d["SystemChromeAltLowColor"] = text;
        d["SystemChromeDisabledLowColor"] = gray;
        d["SystemChromeDisabledHighColor"] = gray;
        d["SystemListLowColor"] = window;
        d["SystemListMediumColor"] = window;
        d["SystemRegionColor"] = window;
        d["SystemErrorTextColor"] = text;
        // Stock templates that bind accent brushes directly: checked boxes, slider values and selected pop-up items.
        foreach (string key in (string[])["CheckBoxCheckBackgroundFillChecked", "CheckBoxCheckBackgroundFillCheckedPointerOver", "CheckBoxCheckBackgroundFillCheckedPressed",
                     "CheckBoxCheckBackgroundFillIndeterminate", "CheckBoxCheckBackgroundFillIndeterminatePointerOver", "CheckBoxCheckBackgroundFillIndeterminatePressed",
                     "CheckBoxCheckBackgroundStrokeCheckedPointerOver", "CheckBoxCheckBackgroundStrokeCheckedPressed",
                     "SliderThumbBackground", "SliderThumbBackgroundPointerOver", "SliderThumbBackgroundPressed",
                     "SliderTrackValueFill", "SliderTrackValueFillPointerOver", "SliderTrackValueFillPressed",
                     "ComboBoxItemBackgroundSelected", "ComboBoxItemBackgroundSelectedPointerOver", "ComboBoxItemBackgroundSelectedPressed", "ComboBoxItemBackgroundPointerOver"])
        {
            d[key] = new SolidColorBrush(highlight);
        }

        foreach (string key in (string[])["CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundCheckedPointerOver", "CheckBoxCheckGlyphForegroundCheckedPressed",
                     "CheckBoxCheckGlyphForegroundIndeterminate", "ComboBoxItemForegroundSelected", "ComboBoxItemForegroundSelectedPointerOver", "ComboBoxItemForegroundSelectedPressed"])
        {
            d[key] = new SolidColorBrush(highlightText);
        }

        foreach (string key in (string[])["CheckBoxCheckBackgroundStrokeUnchecked", "CheckBoxCheckBackgroundStrokeUncheckedPointerOver", "SliderTrackFill", "SliderTrackFillPointerOver"])
        {
            d[key] = new SolidColorBrush(text);
        }

        foreach (string key in (string[])["CheckBoxCheckBackgroundFillCheckedDisabled", "SliderTrackValueFillDisabled", "SliderThumbBackgroundDisabled", "SliderTrackFillDisabled"])
        {
            d[key] = new SolidColorBrush(gray);
        }

        d["HyperlinkForeground"] = new SolidColorBrush(hotLight);
        d["ButtonForeground"] = new SolidColorBrush(buttonText);
        return d;
    }
}
