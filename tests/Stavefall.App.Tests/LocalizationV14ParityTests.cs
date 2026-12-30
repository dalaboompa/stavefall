using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stavefall.App.Localization;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed partial class LocalizationV14ParityTests : IDisposable
{
    private const char LeftToRightIsolate = '\u2066';
    private const char PopDirectionalIsolate = '\u2069';

    private static readonly string[] AllLocaleTags =
    [
        "en-US", "zh-CN", "ja-JP", "ko-KR", "es-ES", "fr-FR", "de-DE", "ar-SA"
    ];

    private static readonly string[] PrunedDeadKeys =
    [
        "NoMidiInput",
        "Practice_FingeringGeneratedFormat",
        "Practice_FingeringGeneratedAnchoredFormat",
        "Library_FingeringsStatusAutoFormat",
        "Library_FingeringsGeneratedFormat"
    ];

    private static readonly string[] TechnicalExtensions =
    [
        ".mid", ".midi", ".musicxml", ".mxl", ".xml", ".zip"
    ];

    public void Dispose()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
    }

    [Fact]
    public void AllEightResxCatalogs_HaveExactKeyAndPlaceholderParity_AndPrunedDeadKeysAbsent()
    {
        string resDir = GetResourcesDirectory();
        Dictionary<string, string> enEntries = LoadResxEntries(Path.Combine(resDir, "Strings.resx"));
        Assert.NotEmpty(enEntries);

        foreach (string deadKey in PrunedDeadKeys)
        {
            if (enEntries.ContainsKey(deadKey))
            {
                Assert.Fail($"Dead key '{deadKey}' must stay pruned from Strings.resx.");
            }
        }

        foreach (string tag in AllLocaleTags)
        {
            string filePath = Path.Combine(resDir, tag == "en-US" ? "Strings.resx" : $"Strings.{tag}.resx");
            Assert.True(File.Exists(filePath), $"Missing resource catalog '{filePath}'.");

            (Dictionary<string, string> entries, int rawCount) = LoadResxEntriesWithCount(filePath);
            Assert.Equal(rawCount, entries.Count);

            string[] missing = enEntries.Keys.Where(k => !entries.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
            string[] extra = entries.Keys.Where(k => !enEntries.ContainsKey(k)).Order(StringComparer.Ordinal).ToArray();
            Assert.True(missing.Length == 0, $"{tag} missing keys: {string.Join(", ", missing)}");
            Assert.True(extra.Length == 0, $"{tag} extra keys: {string.Join(", ", extra)}");

            foreach ((string key, string value) in entries)
            {
                Assert.False(string.IsNullOrWhiteSpace(value), $"{tag}:{key} must not be empty.");
                string[] expectedPlaceholders = ExtractPlaceholders(enEntries[key]);
                string[] actualPlaceholders = ExtractPlaceholders(value);
                Assert.Equal(expectedPlaceholders, actualPlaceholders);
            }
        }
    }

    [Fact]
    public void ArabicCatalog_HasNoCleanMistranslation_ProperBiDiIsolates_AndCorrectPlurals()
    {
        string arPath = Path.Combine(GetResourcesDirectory(), "Strings.ar-SA.resx");
        Dictionary<string, string> arEntries = LoadResxEntries(arPath);

        foreach ((string key, string value) in arEntries)
        {
            Assert.DoesNotContain("نظيف", value, StringComparison.Ordinal);
            Assert.DoesNotContain("أغنية", value, StringComparison.Ordinal);
            Assert.DoesNotContain("أغاني", value, StringComparison.Ordinal);

            if ((value.Contains('≥') || value.Contains(">=", StringComparison.Ordinal))
                && !(value.Contains(LeftToRightIsolate) && value.Contains(PopDirectionalIsolate)))
            {
                Assert.Fail($"Arabic key '{key}' contains comparison operator without Unicode LRI/PDI BiDi isolate: {value}");
            }

            foreach (string ext in TechnicalExtensions)
            {
                if (value.Contains(ext, StringComparison.Ordinal))
                {
                    string isolated = $"{LeftToRightIsolate}{ext}{PopDirectionalIsolate}";
                    if (!value.Contains(isolated, StringComparison.Ordinal))
                    {
                        Assert.Fail($"Arabic key '{key}' contains '{ext}' without LRI/PDI isolate: {value}");
                    }
                }
            }
        }

        Assert.Contains("متقنة", arEntries["Practice_SpeedTrainerLastFormat"], StringComparison.Ordinal);
        Assert.Contains("متقنة", arEntries["Practice_SpeedTrainerGoalFormat"], StringComparison.Ordinal);
        Assert.Equal("{0} نغمات", arEntries["AutoFingering_DepthNotesFormat"]);
        Assert.Equal("المقطوعة كاملة", arEntries["ProgressScopeFullSong"]);
        Assert.Equal("كل المقطوعات", arEntries["ProgressFilterAllSongs"]);
    }

    [Fact]
    public void ArabicPluralHelper_SelectsCorrectFormsAcrossAllFourBands()
    {
        CultureInfo ar = CultureInfo.GetCultureInfo("ar-SA");
        CultureInfo en = CultureInfo.GetCultureInfo("en-US");

        Assert.Equal("نغمة واحدة", LocalizationService.FormatCount(1, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal("نغمتان", LocalizationService.FormatCount(2, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} نغمات", 5), LocalizationService.FormatCount(5, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} نغمات", 10), LocalizationService.FormatCount(10, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} نغمة", 12), LocalizationService.FormatCount(12, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} نغمات", 105), LocalizationService.FormatCount(105, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} نغمة", 0), LocalizationService.FormatCount(0, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", ar));

        Assert.Equal("مسار واحد", LocalizationService.FormatCount(1, "Count_Tracks_One", "Count_Tracks_Two", "Count_Tracks_Few", "Count_Tracks_Many", ar));
        Assert.Equal("مساران", LocalizationService.FormatCount(2, "Count_Tracks_One", "Count_Tracks_Two", "Count_Tracks_Few", "Count_Tracks_Many", ar));
        Assert.Equal(string.Format(ar, "{0} مسارات", 4), LocalizationService.FormatCount(4, "Count_Tracks_One", "Count_Tracks_Two", "Count_Tracks_Few", "Count_Tracks_Many", ar));
        Assert.Equal(string.Format(ar, "{0} مساراً", 12), LocalizationService.FormatCount(12, "Count_Tracks_One", "Count_Tracks_Two", "Count_Tracks_Few", "Count_Tracks_Many", ar));

        Assert.Equal("خطأ واحد", LocalizationService.FormatCount(1, "Count_Mistakes_One", "Count_Mistakes_Two", "Count_Mistakes_Few", "Count_Mistakes_Many", ar));
        Assert.Equal("خطآن", LocalizationService.FormatCount(2, "Count_Mistakes_One", "Count_Mistakes_Two", "Count_Mistakes_Few", "Count_Mistakes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} أخطاء", 7), LocalizationService.FormatCount(7, "Count_Mistakes_One", "Count_Mistakes_Two", "Count_Mistakes_Few", "Count_Mistakes_Many", ar));
        Assert.Equal(string.Format(ar, "{0} خطأً", 15), LocalizationService.FormatCount(15, "Count_Mistakes_One", "Count_Mistakes_Two", "Count_Mistakes_Few", "Count_Mistakes_Many", ar));

        Assert.Equal("1 note", LocalizationService.FormatCount(1, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", en));
        Assert.Equal("2 notes", LocalizationService.FormatCount(2, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", en));
        Assert.Equal("5 notes", LocalizationService.FormatCount(5, "Count_Notes_One", "Count_Notes_Two", "Count_Notes_Few", "Count_Notes_Many", en));
    }

    [Fact]
    public void FrenchAndSpanishGradingTerms_AndCrashNoticePath_AreConsistent()
    {
        CultureInfo fr = CultureInfo.GetCultureInfo("fr-FR");
        CultureInfo es = CultureInfo.GetCultureInfo("es-ES");
        CultureInfo en = CultureInfo.GetCultureInfo("en-US");

        Assert.Equal("Correct", Strings.Get("Summary_Ok", fr));
        Assert.Contains("Correct", Strings.Get("Settings_TimingOkMs", fr), StringComparison.Ordinal);
        Assert.Contains("Correct", Strings.Get("Settings_TimingWindowsDesc", fr), StringComparison.Ordinal);

        Assert.Equal("Aceptable", Strings.Get("Summary_Ok", es));
        Assert.Contains("Aceptable", Strings.Get("Settings_TimingOkMs", es), StringComparison.Ordinal);
        Assert.Contains("Aceptable", Strings.Get("Settings_TimingWindowsDesc", es), StringComparison.Ordinal);
        Assert.Equal("Pedal", Strings.Get("Practice_Sustain", es));

        string enCrash = Strings.Get("Crash_UnexpectedNotice", en);
        Assert.Contains("Settings > Data & About > Open Logs", enCrash, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings > About > Open log folder", enCrash, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalizationService_EveryPropertyResolvesNonEmpty_AcrossAllEightLocales_AndPrunedPropertiesAbsent()
    {
        Type serviceType = typeof(LocalizationService);
        Assert.Null(serviceType.GetProperty("PracticeAutoFingeringAutomationName"));
        Assert.Null(serviceType.GetProperty("PracticeAutoFingeringToolTip"));

        PropertyInfo[] stringProperties = serviceType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static p => p.PropertyType == typeof(string)
                && p.GetIndexParameters().Length == 0
                && !string.Equals(p.Name, nameof(LocalizationService.CurrentLanguageTag), StringComparison.Ordinal))
            .ToArray();

        Assert.True(stringProperties.Length >= 400, $"Expected >= 400 LocalizationService string properties, found {stringProperties.Length}.");

        Dictionary<string, string> enKeys = LoadResxEntries(Path.Combine(GetResourcesDirectory(), "Strings.resx"));
        LocalizationService loc = LocalizationService.Instance;

        try
        {
            foreach (string tag in AllLocaleTags)
            {
                loc.ApplyLanguage(tag);
                LanguageOption systemOption = loc.SupportedLanguages[0];
                Assert.Null(systemOption.Tag);
                Assert.Equal(loc.SettingsSystemDefaultLanguage, systemOption.ToString());

                foreach (PropertyInfo prop in stringProperties)
                {
                    string? value = prop.GetValue(loc) as string;
                    Assert.False(string.IsNullOrWhiteSpace(value), $"LocalizationService.{prop.Name} returned empty for '{tag}'.");
                    if (enKeys.ContainsKey(value!))
                    {
                        Assert.Fail($"LocalizationService.{prop.Name} fell back to raw resource key '{value}' for '{tag}'.");
                    }
                }
            }
        }
        finally
        {
            loc.ApplyLanguage("en-US");
        }
    }

    private static string GetResourcesDirectory() =>
        Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Resources");

    private static Dictionary<string, string> LoadResxEntries(string path) =>
        LoadResxEntriesWithCount(path).Entries;

    private static (Dictionary<string, string> Entries, int RawCount) LoadResxEntriesWithCount(string path)
    {
        XDocument doc = XDocument.Load(path);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        int rawCount = 0;
        foreach (XElement data in doc.Root?.Elements("data") ?? [])
        {
            string? name = data.Attribute("name")?.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                rawCount++;
                entries[name] = data.Element("value")?.Value ?? string.Empty;
            }
        }

        return (entries, rawCount);
    }

    private static string[] ExtractPlaceholders(string value) =>
        PlaceholderRegex().Matches(value)
            .Select(static m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();
}
