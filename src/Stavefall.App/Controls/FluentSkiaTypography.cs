using SkiaSharp;

namespace Stavefall.App.Controls;

/// <summary>Process-static Fluent 2 UI and Bravura SMuFL typeface resolvers shared across SkiaSharp controls.</summary>
internal static class FluentSkiaTypography
{
    private static readonly string[] UiFontFamilies = ["Segoe UI Variable", "Segoe UI"];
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
        string? path = FindBravuraFontPath();
        if (path is not null)
        {
            SKTypeface? loaded = SKTypeface.FromFile(path);
            if (loaded is not null)
            {
                return loaded;
            }
        }
        return SKTypeface.Default;
    }

    internal static string? FindBravuraFontPath()
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "Bravura.otf");
        if (File.Exists(direct))
        {
            return direct;
        }
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; dir is not null && depth < 8; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Stavefall.App", "Assets", "Fonts", "Bravura.otf");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
