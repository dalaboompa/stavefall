using Avalonia.Platform;
using SkiaSharp;

namespace Stavefall.App.Controls;

/// <summary>Process-static Fluent 2 UI and Bravura SMuFL typeface resolvers shared across SkiaSharp controls.</summary>
internal static class FluentSkiaTypography
{
    private static readonly string[] UiFontFamilies = ["Segoe UI Variable", "Segoe UI", "Inter"];
    private static readonly Uri BravuraFontUri = new("avares://Stavefall.App/Assets/Fonts/Bravura.otf");
    private static readonly Lazy<SKTypeface> LazyBravuraTypeface = new(ResolveBravuraTypeface, LazyThreadSafetyMode.ExecutionAndPublication);

    public static SKTypeface SharedUiTypeface { get; } = ResolveUiTypeface();
    public static SKTypeface SharedBravuraTypeface => LazyBravuraTypeface.Value;

    private static SKTypeface ResolveUiTypeface()
    {
        SKFontManager fm = SKFontManager.Default;
        foreach (string family in UiFontFamilies)
        {
            SKTypeface? matched = fm.MatchFamily(family, SKFontStyle.Normal);
            if (matched is null)
            {
                continue;
            }
            if (matched.FamilyName.Contains(family, StringComparison.OrdinalIgnoreCase))
            {
                return matched;
            }
            if (!ReferenceEquals(matched, SKTypeface.Default))
            {
                matched.Dispose();
            }
        }

        return SKTypeface.Default;
    }

    private static SKTypeface ResolveBravuraTypeface()
    {
        using Stream fontStream = AssetLoader.Open(BravuraFontUri);
        using SKData fontData = SKData.Create(fontStream);
        return SKTypeface.FromData(fontData) ?? SKTypeface.Default;
    }
}
