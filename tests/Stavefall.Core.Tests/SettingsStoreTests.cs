using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _tempDir;

    public SettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_SettingsTests_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Load_WhenMissing_ReturnsExpectedDefaults()
    {
        var store = new SettingsStore(_tempDir);

        AppSettings settings = store.Load();

        Assert.Null(settings.LastInputDeviceName);
        Assert.Null(settings.LastOutputDeviceName);
        Assert.Equal(MidiOutputMode.BuiltInPiano, settings.OutputMode);
        Assert.True(settings.MidiThruEnabled);
        Assert.Null(settings.LanguageTag);
        Assert.Equal(0.0, settings.LatencyOffsetMs);
        Assert.Equal(50, settings.PerfectMs);
        Assert.Equal(100, settings.GoodMs);
        Assert.Equal(150, settings.OkMs);
        Assert.Equal(60, settings.SplitPoint);
        Assert.Equal("System", settings.Theme);
        Assert.Equal(1.0, settings.FallSpeed);
        Assert.True(settings.ShowNoteNames);
        Assert.Equal(AppSettings.DefaultRightHandColor, settings.RightHandColor);
        Assert.Equal(AppSettings.DefaultLeftHandColor, settings.LeftHandColor);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsAllPropertiesAndResetRestoresDefaults()
    {
        var store = new SettingsStore(_tempDir);
        var custom = new AppSettings
        {
            LastInputDeviceName = "Roland FP-10",
            LastOutputDeviceName = "Roland FP-10",
            OutputMode = MidiOutputMode.GsWavetableSynth,
            LatencyOffsetMs = -18.5,
            PerfectMs = 40,
            GoodMs = 90,
            OkMs = 140,
            SplitPoint = 64,
            Theme = "dark",
            FallSpeed = 1.75,
            ShowNoteNames = false,
            RightHandColor = "#1d4ed8",
            LeftHandColor = "#15803d",
            PracticeMode = PracticeMode.Listen,
            ShowAllPracticeControls = true,
            TextScalePercent = 125,
            StarterSongsOffered = true,
            MidiThruEnabled = false,
            LanguageTag = "ar-SA"
        };

        AppSettings saved = store.Save(custom);
        AppSettings reloaded = store.Load();

        Assert.Equal("Dark", saved.Theme);
        Assert.Equal("#1D4ED8", saved.RightHandColor);
        Assert.Equal(saved, reloaded);

        AppSettings reset = store.Reset();
        Assert.Equal(new AppSettings { StarterSongsOffered = true }, reset);
        Assert.True(reset.StarterSongsOffered);
        Assert.Equal(PracticeMode.Wait, reset.PracticeMode);
        Assert.False(reset.ShowAllPracticeControls);
        Assert.Equal(0, reset.TextScalePercent);
        Assert.Equal(MidiOutputMode.BuiltInPiano, reset.OutputMode);
        Assert.True(reset.MidiThruEnabled);
        Assert.Null(reset.LanguageTag);
        Assert.Equal(reset, store.Load());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 100)]
    [InlineData(125, 125)]
    [InlineData(150, 150)]
    [InlineData(37, 0)]
    [InlineData(400, 0)]
    [InlineData(-125, 0)]
    public void TextScalePercent_KeepsOfferedSizes_AndFallsBackToWindowsSetting(int stored, int expected)
    {
        var store = new SettingsStore(_tempDir);
        Assert.Equal(expected, store.Save(new AppSettings { TextScalePercent = stored }).TextScalePercent);
        Assert.Equal(expected, store.Load().TextScalePercent);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"theme\":\"light\"}")]
    [InlineData("{\"latencyOffsetMs\":24.5}")]
    public void Load_PartialJson_PreservesOmittedDefaults(string partialJson)
    {
        Directory.CreateDirectory(_tempDir);
        var store = new SettingsStore(_tempDir);
        File.WriteAllText(store.SettingsFilePath, partialJson);

        AppSettings loaded = store.Load();

        Assert.Equal(50, loaded.PerfectMs);
        Assert.Equal(100, loaded.GoodMs);
        Assert.Equal(150, loaded.OkMs);
        Assert.Equal(60, loaded.SplitPoint);
        Assert.Equal(MidiOutputMode.BuiltInPiano, loaded.OutputMode);
        Assert.True(loaded.MidiThruEnabled);
        Assert.Null(loaded.LanguageTag);
        Assert.Equal(1.0, loaded.FallSpeed);
        Assert.True(loaded.ShowNoteNames);
        Assert.Equal(AppSettings.DefaultRightHandColor, loaded.RightHandColor);
        Assert.Equal(AppSettings.DefaultLeftHandColor, loaded.LeftHandColor);
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("null")]
    public void Load_CorruptOrNullJson_RecoversToDefaultsAndBacksUpFile(string badJson)
    {
        Directory.CreateDirectory(_tempDir);
        var store = new SettingsStore(_tempDir);
        File.WriteAllText(store.SettingsFilePath, badJson);

        AppSettings loaded = store.Load();

        Assert.Equal(new AppSettings(), loaded);
        string[] backups = Directory.GetFiles(_tempDir, "settings.json.corrupt.*.bak");
        Assert.Single(backups);
    }

    [Fact]
    public void Normalize_ClampsOutOfRangeWindowsColorsAndNonFiniteValues()
    {
        var invalid = new AppSettings
        {
            LastInputDeviceName = "   ",
            LastOutputDeviceName = "  Roland FP-10  ",
            OutputMode = (MidiOutputMode)999,
            LatencyOffsetMs = double.NaN,
            PerfectMs = 120,
            GoodMs = 80,
            OkMs = 50,
            SplitPoint = 200,
            Theme = "Neon",
            FallSpeed = double.PositiveInfinity,
            RightHandColor = "blue",
            LeftHandColor = "#12Z",
            LanguageTag = "  en-us  "
        };

        AppSettings normalized = invalid.Normalize();

        Assert.Null(normalized.LastInputDeviceName);
        Assert.Equal("Roland FP-10", normalized.LastOutputDeviceName);
        Assert.Equal(MidiOutputMode.BuiltInPiano, normalized.OutputMode);
        Assert.Equal("en-US", normalized.LanguageTag);
        Assert.Null((new AppSettings { LanguageTag = "bad tag!@#" }).Normalize().LanguageTag);
        Assert.Equal(0.0, normalized.LatencyOffsetMs);
        Assert.Equal(120, normalized.PerfectMs);
        Assert.Equal(120, normalized.GoodMs);
        Assert.Equal(120, normalized.OkMs);
        Assert.Equal(127, normalized.SplitPoint);
        Assert.Equal("System", normalized.Theme);
        Assert.Equal(1.0, normalized.FallSpeed);
        Assert.Equal(AppSettings.DefaultRightHandColor, normalized.RightHandColor);
        Assert.Equal(AppSettings.DefaultLeftHandColor, normalized.LeftHandColor);
    }

    [Fact]
    public async Task ConcurrentSaveLoadAndReset_ProduceZeroExceptionsAndZeroOrphanedTempFiles()
    {
        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { LastInputDeviceName = "Initial" });

        const int writerCount = 4;
        const int readerCount = 4;
        const int iterations = 150;
        using var startGate = new ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Task[] writers = Enumerable.Range(0, writerCount)
            .Select(w => Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try
                    {
                        if (i % 25 == 0)
                        {
                            store.Reset();
                        }
                        else
                        {
                            store.Save(new AppSettings
                            {
                                LastInputDeviceName = $"Roland FP-10 #{w}-{i}",
                                OutputMode = (i % 2 == 0) ? MidiOutputMode.PianoMidiOut : MidiOutputMode.GsWavetableSynth,
                                LatencyOffsetMs = (i % 41) - 20,
                                Theme = (i % 3) switch { 0 => "System", 1 => "Light", _ => "Dark" },
                                SplitPoint = 48 + (i % 25)
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            }))
            .ToArray();

        Task[] readers = Enumerable.Range(0, readerCount)
            .Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                for (int i = 0; i < iterations; i++)
                {
                    try
                    {
                        AppSettings loaded = store.Load();
                        Assert.NotNull(loaded);
                        Assert.InRange(loaded.SplitPoint, 0, 127);
                        Assert.True(loaded.PerfectMs <= loaded.GoodMs && loaded.GoodMs <= loaded.OkMs);
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                }
            }))
            .ToArray();

        startGate.Set();
        await Task.WhenAll([.. writers, .. readers]);

        Assert.Empty(errors);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        AppSettings finalLoaded = store.Load();
        Assert.NotNull(finalLoaded);
    }

    [Fact]
    public void Save_WhenTargetFileIsLocked_CleansUpTemporaryFile()
    {
        var store = new SettingsStore(_tempDir);
        store.Save(new AppSettings { LastInputDeviceName = "FP-10" });

        using (var exclusiveLock = new FileStream(store.SettingsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Exception ex = Assert.ThrowsAny<Exception>(() => store.Save(new AppSettings { LastInputDeviceName = "Locked" }));
            Assert.True(ex is IOException or UnauthorizedAccessException);

            // Persistent lock on Load() must NOT destroy valid settings via corrupt backup
            // and must preserve last-known-good state instead of resetting to defaults.
            AppSettings preserved = store.Load();
            Assert.Equal("FP-10", preserved.LastInputDeviceName);

            // Persistent lock on Update() must abort rather than overwrite settings.json with defaults.
            Assert.Throws<IOException>(() => store.Update(s => s with { Theme = "Light" }));
        }

        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.corrupt.*"));
        Assert.Equal("FP-10", new SettingsStore(_tempDir).Load().LastInputDeviceName);
    }

    [Fact]
    public async Task LoadAndSave_ConcurrentSeparateInstancesOnSameDirectory_PreserveSettingsWithoutExceptionsOrCorruptBackups()
    {
        var initialStore = new SettingsStore(_tempDir);
        initialStore.Save(new AppSettings
        {
            LastInputDeviceName = "Roland FP-10",
            LatencyOffsetMs = 12.5,
            SplitPoint = 64
        });

        const int iterations = 400;
        using var startGate = new ManualResetEventSlim(false);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Task writer = Task.Run(() =>
        {
            var writerStore = new SettingsStore(_tempDir);
            startGate.Wait();
            for (int i = 0; i < iterations; i++)
            {
                try
                {
                    writerStore.Save(new AppSettings
                    {
                        LastInputDeviceName = "Roland FP-10",
                        LatencyOffsetMs = 12.5 + (i % 5),
                        SplitPoint = 64
                    });
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        Task reader = Task.Run(() =>
        {
            var readerStore = new SettingsStore(_tempDir);
            startGate.Wait();
            for (int i = 0; i < iterations; i++)
            {
                try
                {
                    AppSettings loaded = readerStore.Load();
                    Assert.Equal("Roland FP-10", loaded.LastInputDeviceName);
                    Assert.Equal(64, loaded.SplitPoint);
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        startGate.Set();
        await Task.WhenAll(writer, reader);

        Assert.Empty(errors);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.corrupt.*"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        AppSettings finalLoaded = new SettingsStore(_tempDir).Load();
        Assert.Equal("Roland FP-10", finalLoaded.LastInputDeviceName);
        Assert.Equal(64, finalLoaded.SplitPoint);
    }

    [Fact]
    public void StavefallJsonContext_MatchesLegacyReflectionWireFormatAndHandlesEdgeCases()
    {
        var legacyOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        var settings = new AppSettings
        {
            LastInputDeviceName = "FP-10",
            LastOutputDeviceName = null,
            OutputMode = MidiOutputMode.None,
            LatencyOffsetMs = -12.5,
            PerfectMs = 45,
            GoodMs = 95,
            OkMs = 145,
            SplitPoint = 62,
            Theme = "Dark",
            FallSpeed = 1.5,
            ShowNoteNames = false,
            RightHandColor = "#112233",
            LeftHandColor = "#445566",
            QuantizationGrid = QuantizationGrid.ThirtySecond,
            ViewMode = PracticeViewMode.SplitView,
            MidiThruEnabled = false,
            LanguageTag = "ar-SA"
        };

        string sourceGenSettingsJson = JsonSerializer.Serialize(settings, StavefallJsonContext.Default.AppSettings);
        string legacySettingsJson = JsonSerializer.Serialize(settings, legacyOptions);
        Assert.Equal(legacySettingsJson, sourceGenSettingsJson);

        // Numeric enum token works like JsonStringEnumConverter; numeric string token fails cleanly as JsonException.
        AppSettings numericEnumParsed = JsonSerializer.Deserialize(
            "{\"outputMode\":1,\"theme\":\"Light\"}",
            StavefallJsonContext.Default.AppSettings)!;
        Assert.Equal(MidiOutputMode.GsWavetableSynth, numericEnumParsed.OutputMode);
        Assert.Equal("Light", numericEnumParsed.Theme);
        Assert.True(numericEnumParsed.ShowNoteNames);
        Assert.Equal(50, numericEnumParsed.PerfectMs);

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"outputMode\":\"999\"}", StavefallJsonContext.Default.AppSettings));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"perfectMs\":\"bad\"}", StavefallJsonContext.Default.AppSettings));

        // LibraryEntry list wire-format parity
        IReadOnlyList<LibraryEntry> libraryEntries =
        [
            new LibraryEntry(
                "id1",
                "Song 1",
                "song1.mid",
                1234.5,
                2,
                100,
                new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc),
                null,
                98.5,
                new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right, [1] = HandAssignment.Left },
                64)
        ];
        Assert.Equal(
            JsonSerializer.Serialize(libraryEntries, legacyOptions),
            JsonSerializer.Serialize(libraryEntries, StavefallJsonContext.Default.IReadOnlyListLibraryEntry));

        // PracticeRunResult list wire-format parity + empty array
        IReadOnlyList<PracticeRunResult> runs =
        [
            new PracticeRunResult(
                "r1",
                "id1",
                "Song 1",
                new DateTime(2026, 11, 27, 1, 0, 0, DateTimeKind.Utc),
                PracticeMode.PlayAlong,
                PracticeHand.Both,
                true,
                1,
                4,
                95,
                92.5,
                20,
                15,
                3,
                1,
                1,
                0,
                12,
                new Dictionary<int, int> { [2] = 1 })
        ];
        Assert.Equal(
            JsonSerializer.Serialize(runs, legacyOptions),
            JsonSerializer.Serialize(runs, StavefallJsonContext.Default.IReadOnlyListPracticeRunResult));
        Assert.Equal("[]", JsonSerializer.Serialize([], StavefallJsonContext.Default.IReadOnlyListPracticeRunResult));
    }

    [Fact]
    public async Task Update_ConcurrentMutatorsOnDistinctFields_PreserveAllUpdates()
    {
        var store = new SettingsStore(_tempDir);
        Assert.Throws<ArgumentNullException>(() => store.Update(null!));
        Assert.Throws<InvalidOperationException>(() => store.Update(_ => null!));

        const int iterations = 200;
        for (int i = 0; i < iterations; i++)
        {
            store.Save(new AppSettings
            {
                Theme = "System",
                FallSpeed = 1.0,
                LastInputDeviceName = null
            });

            using var barrier = new Barrier(2);
            Task t1 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                store.Update(s => s with { Theme = "Dark", FallSpeed = 2.5 });
            });
            Task t2 = Task.Run(() =>
            {
                barrier.SignalAndWait();
                store.Update(s => s with { LastInputDeviceName = "Roland FP-10" });
            });

            await Task.WhenAll(t1, t2);

            AppSettings persisted = store.Load();
            Assert.Equal("Dark", persisted.Theme);
            Assert.Equal(2.5, persisted.FallSpeed);
            Assert.Equal("Roland FP-10", persisted.LastInputDeviceName);
        }

        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }
}
