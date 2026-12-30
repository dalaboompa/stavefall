using System.Collections.Concurrent;
using SkiaSharp;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Controls;

/// <summary>Process-static Fluent 2 UI and Bravura SMuFL typeface resolvers shared across SkiaSharp controls.</summary>
internal static class FluentSkiaTypography
{
    /// <summary>Minimum supported UI scale multiplier for Skia canvas typography.</summary>
    public const double MinUiScale = 0.75;

    /// <summary>Maximum supported UI scale multiplier for Skia canvas typography.</summary>
    public const double MaxUiScale = 2.5;

    private static readonly string[] UiFontFamilies = ["Segoe UI Variable", "Segoe UI"];
    private static readonly string[] ZhFontFamilies = ["Microsoft YaHei UI", "Microsoft YaHei", "SimSun"];
    private static readonly string[] JaFontFamilies = ["Yu Gothic UI", "Meiryo UI", "Yu Gothic", "MS UI Gothic"];
    private static readonly string[] KoFontFamilies = ["Malgun Gothic", "Gulim"];
    private static readonly string[] ArabicFallbackFamilies = ["Segoe UI", "Tahoma", "Arial"];
    private static readonly Lazy<SKTypeface> LazyBravuraTypeface = new(ResolveBravuraTypeface, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentDictionary<string, SKTypeface?> NamedFallbackCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(int Codepoint, string Lang), SKTypeface?> CharacterFallbackCache = new();
    private static readonly ConcurrentDictionary<SKTypeface, SKFont> ProbeFontCache = new();

    private static double s_uiScale = 1.0;
    private static int s_uiScaleVersion;

    public static SKTypeface SharedUiTypeface { get; } = ResolveUiTypeface();
    public static SKTypeface SharedBravuraTypeface => LazyBravuraTypeface.Value;

    /// <summary>Gets or sets the effective UI typography scale multiplier (<c>0.75..2.5</c>) applied to Skia canvas text and overlays.</summary>
    public static double UiScale
    {
        get => Volatile.Read(ref s_uiScale);
        set
        {
            double clamped = double.IsFinite(value) ? Math.Clamp(value, MinUiScale, MaxUiScale) : 1.0;
            double previous = Volatile.Read(ref s_uiScale);
            if (Math.Abs(previous - clamped) > 1e-4)
            {
                Volatile.Write(ref s_uiScale, clamped);
                Interlocked.Increment(ref s_uiScaleVersion);
            }
        }
    }

    internal static int UiScaleVersion => Volatile.Read(ref s_uiScaleVersion);

    internal static float ScaleFontSize(float baseSize, float maxSize)
    {
        double scale = UiScale;
        float ceiling = Math.Max(10f, maxSize);
        if (Math.Abs(scale - 1.0) <= 1e-4)
        {
            return Math.Clamp(baseSize, 10f, ceiling);
        }
        return Math.Clamp(baseSize * (float)scale, 10f, ceiling);
    }

    internal static ushort GetGlyph(SKTypeface typeface, int codepoint) =>
        ProbeFontCache.GetOrAdd(typeface, static tf => new SKFont(tf)).GetGlyph(codepoint);

    internal static SKTypeface ResolveFallbackTypeface(int codepoint, string? languageTag)
    {
        string normalizedLang = string.IsNullOrWhiteSpace(languageTag) ? string.Empty : languageTag.Trim().ToLowerInvariant();
        if (CharacterFallbackCache.TryGetValue((codepoint, normalizedLang), out SKTypeface? cached) && cached is not null)
        {
            return cached;
        }

        // 1. Prefer Windows Fluent locale-appropriate UI fonts first (preserves correct CJK Han glyph variants and Arabic Presentation Forms).
        string[] preferred = codepoint is (>= 0x0600 and <= 0x06FF) or (>= 0xFB50 and <= 0xFEFF)
            ? ArabicFallbackFamilies
            : normalizedLang.StartsWith("ja", StringComparison.Ordinal)
                ? JaFontFamilies
                : normalizedLang.StartsWith("ko", StringComparison.Ordinal)
                    ? KoFontFamilies
                    : normalizedLang.StartsWith("zh", StringComparison.Ordinal)
                        ? ZhFontFamilies
                        : codepoint is >= 0xAC00 and <= 0xD7AF or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F
                            ? KoFontFamilies
                            : codepoint is >= 0x3040 and <= 0x30FF
                                ? JaFontFamilies
                                : ZhFontFamilies;

        foreach (string family in preferred)
        {
            SKTypeface? candidate = GetCachedFamilyTypeface(family);
            if (candidate is not null && GetGlyph(candidate, codepoint) != 0)
            {
                CharacterFallbackCache[(codepoint, normalizedLang)] = candidate;
                return candidate;
            }
        }

        // 2. Ask DirectWrite/Skia system font manager for any remaining script or symbol.
        string[]? bcp47 = normalizedLang.Length > 0 ? [normalizedLang] : null;
        SKTypeface? matched = SKFontManager.Default.MatchCharacter(null, SKFontStyle.Normal, bcp47, codepoint);
        if (matched is not null)
        {
            using var probe = new SKFont(matched);
            if (probe.GetGlyph(codepoint) != 0)
            {
                string familyKey = matched.FamilyName ?? string.Empty;
                if (!string.IsNullOrEmpty(familyKey))
                {
                    SKTypeface? canonical = NamedFallbackCache.GetOrAdd(familyKey, matched);
                    if (!ReferenceEquals(canonical, matched) && !ReferenceEquals(matched, SKTypeface.Default))
                    {
                        matched.Dispose();
                    }
                    if (canonical is not null)
                    {
                        CharacterFallbackCache[(codepoint, normalizedLang)] = canonical;
                        return canonical;
                    }
                }
                CharacterFallbackCache[(codepoint, normalizedLang)] = matched;
                return matched;
            }
        }
        if (matched is not null && !ReferenceEquals(matched, SKTypeface.Default))
        {
            matched.Dispose();
        }

        return SharedUiTypeface;
    }

    private static SKTypeface? GetCachedFamilyTypeface(string family) =>
        NamedFallbackCache.GetOrAdd(family, static fam =>
        {
            SKTypeface? matched = SKFontManager.Default.MatchFamily(fam, SKFontStyle.Normal);
            if (matched is null)
            {
                return null;
            }
            if (matched.FamilyName.Contains(fam, StringComparison.OrdinalIgnoreCase))
            {
                return matched;
            }
            if (!ReferenceEquals(matched, SKTypeface.Default))
            {
                matched.Dispose();
            }
            return null;
        });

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
        AppLog.Warn("SheetMusic", "Bravura SMuFL font could not be loaded; falling back to default typeface.");
        return SKTypeface.Default;
    }

    internal static string? FindBravuraFontPath()
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "Bravura.otf");
        if (File.Exists(direct))
        {
            return direct;
        }
#if DEBUG
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int depth = 0; dir is not null && depth < 8; depth++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "Stavefall.App", "Assets", "Fonts", "Bravura.otf");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
#endif
        return null;
    }
}
