using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class LibrarySortSettingsTests : IDisposable
{
    private readonly string _tempDir;

    public LibrarySortSettingsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_LibrarySortSettingsTests_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void AppSettings_DefaultLibrarySortOrder_IsDefault()
    {
        var settings = new AppSettings();

        Assert.Equal(LibrarySortOrder.Default, AppSettings.DefaultLibrarySortOrder);
        Assert.Equal(LibrarySortOrder.Default, settings.LibrarySortOrder);

        var store = new SettingsStore(_tempDir);
        Assert.Equal(LibrarySortOrder.Default, store.Load().LibrarySortOrder);
    }

    [Theory]
    [MemberData(nameof(AllDefinedSortOrders))]
    public void Normalize_PreservesDefinedLibrarySortOrder(LibrarySortOrder sortOrder)
    {
        var settings = new AppSettings { LibrarySortOrder = sortOrder };

        AppSettings normalized = settings.Normalize();

        Assert.Equal(sortOrder, normalized.LibrarySortOrder);
    }

    [Theory]
    [InlineData((LibrarySortOrder)(-1))]
    [InlineData((LibrarySortOrder)8)]
    [InlineData((LibrarySortOrder)999)]
    public void Normalize_ResetsUndefinedLibrarySortOrderToDefault(LibrarySortOrder invalidOrder)
    {
        var settings = new AppSettings { LibrarySortOrder = invalidOrder };

        AppSettings normalized = settings.Normalize();

        Assert.Equal(AppSettings.DefaultLibrarySortOrder, normalized.LibrarySortOrder);
    }

    [Theory]
    [MemberData(nameof(AllDefinedSortOrders))]
    public void SettingsStore_SaveAndLoad_RoundTripsEveryLibrarySortOrder(LibrarySortOrder sortOrder)
    {
        string isolatedDir = Path.Combine(_tempDir, sortOrder.ToString());
        var store = new SettingsStore(isolatedDir);

        AppSettings saved = store.Save(new AppSettings { LibrarySortOrder = sortOrder });
        AppSettings reloaded = new SettingsStore(isolatedDir).Load();

        Assert.Equal(sortOrder, saved.LibrarySortOrder);
        Assert.Equal(sortOrder, reloaded.LibrarySortOrder);
        Assert.Equal(saved, reloaded);
    }

    [Fact]
    public void SettingsStore_Reset_RestoresDefaultLibrarySortOrder()
    {
        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { LibrarySortOrder = LibrarySortOrder.BestScoreDescending });

        AppSettings reset = store.Reset();

        Assert.Equal(LibrarySortOrder.Default, reset.LibrarySortOrder);
        Assert.Equal(LibrarySortOrder.Default, new SettingsStore(_tempDir).Load().LibrarySortOrder);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"theme\":\"Dark\"}")]
    public void Load_PartialJsonMissingLibrarySortOrder_DefaultsToDefault(string partialJson)
    {
        Directory.CreateDirectory(_tempDir);
        var store = new SettingsStore(_tempDir);
        File.WriteAllText(store.SettingsFilePath, partialJson);

        AppSettings loaded = store.Load();
        AppSettings deserialized = JsonSerializer.Deserialize(partialJson, StavefallJsonContext.Default.AppSettings)!;

        Assert.Equal(LibrarySortOrder.Default, loaded.LibrarySortOrder);
        Assert.Equal(LibrarySortOrder.Default, deserialized.LibrarySortOrder);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.corrupt.*"));
    }

    [Theory]
    [InlineData("{\"librarySortOrder\":1}", LibrarySortOrder.TitleAscending)]
    [InlineData("{\"librarySortOrder\":7}", LibrarySortOrder.RecentlyAdded)]
    [InlineData("{\"librarySortOrder\":\"TitleDescending\"}", LibrarySortOrder.TitleDescending)]
    [InlineData("{\"librarySortOrder\":\"recentlyPracticed\"}", LibrarySortOrder.RecentlyPracticed)]
    public void Deserialize_ValidStringOrNumericLibrarySortOrder_ParsesExpectedValue(string json, LibrarySortOrder expected)
    {
        AppSettings parsed = JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings)!;

        Assert.Equal(expected, parsed.LibrarySortOrder);
    }

    [Theory]
    [InlineData("{\"librarySortOrder\":\"NotARealSortOrder\"}")]
    [InlineData("{\"librarySortOrder\":\"999\"}")]
    [InlineData("{\"librarySortOrder\":\"\"}")]
    [InlineData("{\"librarySortOrder\":999}")]
    [InlineData("{\"librarySortOrder\":-1}")]
    [InlineData("{\"librarySortOrder\":true}")]
    public void Load_InvalidLibrarySortOrderJson_ThrowsOnDeserializeAndRecoversSafelyInSettingsStore(string invalidJson)
    {
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize(invalidJson, StavefallJsonContext.Default.AppSettings));

        string isolatedDir = Path.Combine(_tempDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedDir);
        var store = new SettingsStore(isolatedDir);
        File.WriteAllText(store.SettingsFilePath, invalidJson);

        AppSettings loaded = store.Load();

        Assert.Equal(AppSettings.DefaultLibrarySortOrder, loaded.LibrarySortOrder);
        Assert.Single(Directory.GetFiles(isolatedDir, "settings.json.corrupt.*.bak"));
    }

    [Theory]
    [MemberData(nameof(AllDefinedSortOrders))]
    public void StavefallJsonContext_MatchesLegacyReflectionWireFormat_ForAllLibrarySortOrders(LibrarySortOrder sortOrder)
    {
        var legacyOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        var settings = new AppSettings { LibrarySortOrder = sortOrder };

        string sourceGenJson = JsonSerializer.Serialize(settings, StavefallJsonContext.Default.AppSettings);
        string legacyJson = JsonSerializer.Serialize(settings, legacyOptions);

        Assert.Equal(legacyJson, sourceGenJson);
        Assert.Contains($"\"librarySortOrder\": \"{sortOrder}\"", sourceGenJson, StringComparison.Ordinal);

        AppSettings fromSourceGen = JsonSerializer.Deserialize(legacyJson, StavefallJsonContext.Default.AppSettings)!;
        AppSettings fromLegacy = JsonSerializer.Deserialize<AppSettings>(sourceGenJson, legacyOptions)!;
        Assert.Equal(sortOrder, fromSourceGen.LibrarySortOrder);
        Assert.Equal(sortOrder, fromLegacy.LibrarySortOrder);
        Assert.Equal(settings, fromSourceGen);
        Assert.Equal(settings, fromLegacy);
    }

    public static TheoryData<LibrarySortOrder> AllDefinedSortOrders()
    {
        var data = new TheoryData<LibrarySortOrder>();
        foreach (LibrarySortOrder sortOrder in Enum.GetValues<LibrarySortOrder>())
        {
            data.Add(sortOrder);
        }
        return data;
    }
}
