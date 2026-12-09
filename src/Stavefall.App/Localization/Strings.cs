using System.Globalization;
using System.Resources;

namespace Stavefall.App.Localization;

/// <summary>
/// Provides strongly-documented <see cref="System.Resources.ResourceManager"/> access to Stavefall's
/// <c>Resources\Strings*.resx</c> localization tables without auto-generated <c>.Designer.cs</c> files.
/// </summary>
public static class Strings
{
    private static readonly Lazy<ResourceManager> Manager = new(
        static () => new ResourceManager("Stavefall.App.Resources.Strings", typeof(Strings).Assembly),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly CultureInfo ZhCnCulture = CultureInfo.GetCultureInfo("zh-CN");
    private static readonly CultureInfo JaJpCulture = CultureInfo.GetCultureInfo("ja-JP");
    private static readonly CultureInfo KoKrCulture = CultureInfo.GetCultureInfo("ko-KR");
    private static readonly CultureInfo EsEsCulture = CultureInfo.GetCultureInfo("es-ES");
    private static readonly CultureInfo FrFrCulture = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly CultureInfo DeDeCulture = CultureInfo.GetCultureInfo("de-DE");
    private static readonly CultureInfo ArSaCulture = CultureInfo.GetCultureInfo("ar-SA");

    /// <summary>Gets the underlying <see cref="System.Resources.ResourceManager"/> for <c>Strings.resx</c>.</summary>
    public static ResourceManager ResourceManager => Manager.Value;

    /// <summary>Gets a localized string for <paramref name="key"/> using <paramref name="culture"/> or the active UI culture.</summary>
    /// <param name="key">Resource key defined in <c>Strings.resx</c>.</param>
    /// <param name="culture">Optional culture override; defaults to <see cref="CultureInfo.CurrentUICulture"/>.</param>
    /// <returns>The localized string, or <paramref name="key"/> if the key is missing.</returns>
    public static string Get(string key, CultureInfo? culture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        CultureInfo effectiveCulture = ResolveResourceCulture(culture ?? CultureInfo.CurrentUICulture);
        return ResourceManager.GetString(key, effectiveCulture)
            ?? ResourceManager.GetString(key, CultureInfo.InvariantCulture)
            ?? key;
    }

    internal static CultureInfo ResolveResourceCulture(CultureInfo culture)
    {
        string name = culture.Name;
        if (string.IsNullOrEmpty(name))
        {
            return culture;
        }
        if (name.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "zh", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "zh-CN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "zh-SG", StringComparison.OrdinalIgnoreCase))
        {
            return ZhCnCulture;
        }
        return culture.TwoLetterISOLanguageName.ToLowerInvariant() switch
        {
            "ar" => ArSaCulture,
            "de" => DeDeCulture,
            "es" => EsEsCulture,
            "fr" => FrFrCulture,
            "ja" => JaJpCulture,
            "ko" => KoKrCulture,
            _ => culture
        };
    }

    /// <summary>Formats a localized composite format string using <see cref="CultureInfo.CurrentCulture"/>.</summary>
    /// <param name="key">Resource key whose value is a composite format string.</param>
    /// <param name="args">Arguments substituted into the format string.</param>
    /// <returns>The culture-formatted localized string.</returns>
    public static string Format(string key, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string template = Get(key);
        return string.Format(CultureInfo.CurrentCulture, template, args);
    }
}
