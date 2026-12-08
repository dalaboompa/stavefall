using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Stavefall.App.Audio;
using Stavefall.App.Localization;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed partial class LibrarySearchAndSortTests : IDisposable
{
    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _scratchRoot;

    public LibrarySearchAndSortTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_lib_search_sort",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        LocalizationService.Instance.ApplyLanguage("en-US");
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void SearchQuery_FiltersByTitleAndFileNameTokens_AndClearRestoresAll()
    {
        string libDir = Path.Combine(_scratchRoot, "search_filter");
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        LibraryService library = SeedLibrary(
            libDir,
            [
                new LibraryEntry("s1", "26. Für Elise (Beethoven)", "elise_beethoven.mid", 120_000, 2, 300, baseUtc),
                new LibraryEntry("s2", "01. Prelude in C Major (Bach)", "bwv846_prelude.mid", 90_000, 2, 200, baseUtc.AddMinutes(1)),
                new LibraryEntry("s3", "02. C Major Scale", "c_major_scale.mid", 30_000, 1, 16, baseUtc.AddMinutes(2))
            ]);

        using var vm = new LibraryViewModel(library, deferInitialSelectionHydration: true);

        Assert.True(vm.HasSongs);
        Assert.True(vm.HasMatchingSongs);
        Assert.False(vm.HasSearchQuery);
        Assert.False(vm.IsSearchEmpty);
        Assert.Equal(3, vm.TotalSongCount);
        Assert.Equal(["s1", "s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());

        // Single token matching Title (case-insensitive)
        vm.SearchQuery = "elise";
        Assert.True(vm.HasSearchQuery);
        Assert.Equal(["s1"], vm.Songs.Select(static s => s.Id).ToArray());
        Assert.True(vm.HasMatchingSongs);
        Assert.False(vm.IsSearchEmpty);
        Assert.Equal(3, vm.TotalSongCount);

        // Token matching FileName (not in Title)
        vm.SearchQuery = "BWV846";
        Assert.Equal(["s2"], vm.Songs.Select(static s => s.Id).ToArray());

        // Multi-token AND across Title and FileName with mixed whitespace
        vm.SearchQuery = "  bach\t846 \nprelude ";
        Assert.Equal(["s2"], vm.Songs.Select(static s => s.Id).ToArray());

        // Token present in Title + FileName across two songs narrows via AND
        vm.SearchQuery = "c major";
        Assert.Equal(["s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());

        // Non-matching query sets empty state without altering HasSongs or TotalSongCount
        vm.SearchQuery = "nonexistent opus 999";
        Assert.Empty(vm.Songs);
        Assert.True(vm.HasSongs);
        Assert.False(vm.HasMatchingSongs);
        Assert.True(vm.IsSearchEmpty);
        Assert.Null(vm.SelectedSong);
        Assert.Equal(3, vm.TotalSongCount);

        // Whitespace-only query keeps HasSearchQuery true (so clear button remains usable) and matches all songs
        vm.SearchQuery = "   ";
        Assert.True(vm.HasSearchQuery);
        Assert.True(vm.HasMatchingSongs);
        Assert.False(vm.IsSearchEmpty);
        Assert.Equal(["s1", "s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());

        // ClearSearchCommand restores empty SearchQuery and unfiltered list
        vm.SearchQuery = "elise";
        vm.ClearSearchCommand.Execute(null);
        Assert.Equal(string.Empty, vm.SearchQuery);
        Assert.False(vm.HasSearchQuery);
        Assert.Equal(["s1", "s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());
    }

    [Fact]
    public void SortOrders_AllEightModesAndDeterministicTieBreakers_OrderAccurately()
    {
        string libDir = Path.Combine(_scratchRoot, "sort_all");
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        LibraryService library = SeedLibrary(
            libDir,
            [
                // OriginalIndex 0
                new LibraryEntry("id-b", "Beta Waltz", "b.mid", 60_000, 1, 40, baseUtc.AddHours(1),
                    LastPracticedUtc: baseUtc.AddDays(1), BestScore: 80.0),
                // OriginalIndex 1 — ties on Title, Duration, ImportedUtc with id-a
                new LibraryEntry("id-c", "Alpha Etude", "c.mid", 30_000, 1, 20, baseUtc.AddHours(3),
                    LastPracticedUtc: null, BestScore: null),
                // OriginalIndex 2 — ties on Title, Duration, ImportedUtc with id-c
                new LibraryEntry("id-a", "Alpha Etude", "a.mid", 30_000, 1, 20, baseUtc.AddHours(3),
                    LastPracticedUtc: baseUtc.AddDays(3), BestScore: 95.0),
                // OriginalIndex 3 — unpracticed/unscored, longest duration
                new LibraryEntry("id-d", "Gamma Nocturne", "d.mid", 180_000, 1, 120, baseUtc.AddHours(2),
                    LastPracticedUtc: null, BestScore: 95.0)
            ]);

        var persistedOrders = new List<LibrarySortOrder>();
        using var vm = new LibraryViewModel(
            library,
            importer: null,
            deferInitialSelectionHydration: true,
            initialSortOrder: LibrarySortOrder.Default,
            onSortOrderChanged: persistedOrders.Add);

        // 1. Default: insertion order (OriginalIndex asc)
        Assert.Equal(["id-b", "id-c", "id-a", "id-d"], vm.Songs.Select(static s => s.Id).ToArray());

        // 2. TitleAscending: Alpha Etude (idx 1 before idx 2), Beta Waltz, Gamma Nocturne
        vm.SelectedSortOrder = LibrarySortOrder.TitleAscending;
        Assert.Equal(["id-c", "id-a", "id-b", "id-d"], vm.Songs.Select(static s => s.Id).ToArray());

        // 3. TitleDescending: Gamma, Beta, Alpha Etude (tie broken by OriginalIndex asc: idx 1 before idx 2)
        vm.SelectedSortOrder = LibrarySortOrder.TitleDescending;
        Assert.Equal(["id-d", "id-b", "id-c", "id-a"], vm.Songs.Select(static s => s.Id).ToArray());

        // 4. RecentlyPracticed: practiced desc (id-a day 3, id-b day 1), then unpracticed in OriginalIndex asc (id-c, id-d)
        vm.SelectedSortOrder = LibrarySortOrder.RecentlyPracticed;
        Assert.Equal(["id-a", "id-b", "id-c", "id-d"], vm.Songs.Select(static s => s.Id).ToArray());

        // 5. BestScoreDescending: scored desc (95 tie broken by OriginalIndex asc: id-a before id-d, then id-b 80), then unscored (id-c)
        vm.SelectedSortOrder = LibrarySortOrder.BestScoreDescending;
        Assert.Equal(["id-a", "id-d", "id-b", "id-c"], vm.Songs.Select(static s => s.Id).ToArray());

        // 6. DurationAscending: 30s (tie broken by OriginalIndex asc: id-c, id-a), 60s (id-b), 180s (id-d)
        vm.SelectedSortOrder = LibrarySortOrder.DurationAscending;
        Assert.Equal(["id-c", "id-a", "id-b", "id-d"], vm.Songs.Select(static s => s.Id).ToArray());

        // 7. DurationDescending: 180s (id-d), 60s (id-b), 30s (OriginalIndex asc: id-c, id-a)
        vm.SelectedSortOrder = LibrarySortOrder.DurationDescending;
        Assert.Equal(["id-d", "id-b", "id-c", "id-a"], vm.Songs.Select(static s => s.Id).ToArray());

        // 8. RecentlyAdded: ImportedUtc desc; identical timestamp tie breaks by OriginalIndex desc (id-a idx 2 before id-c idx 1)
        vm.SelectedSortOrder = LibrarySortOrder.RecentlyAdded;
        Assert.Equal(["id-a", "id-c", "id-d", "id-b"], vm.Songs.Select(static s => s.Id).ToArray());

        // Returning to Default restores insertion order
        vm.SelectedSortOrder = LibrarySortOrder.Default;
        Assert.Equal(["id-b", "id-c", "id-a", "id-d"], vm.Songs.Select(static s => s.Id).ToArray());

        // Invalid enum value reverts to Default without invoking persistence callback
        int countBeforeInvalid = persistedOrders.Count;
        vm.SelectedSortOrder = LibrarySortOrder.TitleAscending;
        int countAfterTitle = persistedOrders.Count;
        vm.SelectedSortOrder = (LibrarySortOrder)999;
        Assert.Equal(LibrarySortOrder.Default, vm.SelectedSortOrder);
        Assert.Equal(countAfterTitle, persistedOrders.Count);
        Assert.True(countAfterTitle > countBeforeInvalid);
    }

    [Fact]
    public void CombinedSearchAndSort_AndApplyUpdatedEntry_KeepOrderAndSelectionAccurate()
    {
        string libDir = Path.Combine(_scratchRoot, "combined_update");
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        LibraryService library = SeedLibrary(
            libDir,
            [
                new LibraryEntry("s1", "Sonata in C", "sonata_c.mid", 100_000, 1, 50, baseUtc, LastPracticedUtc: baseUtc.AddHours(1), BestScore: 70.0),
                new LibraryEntry("s2", "Sonata in G", "sonata_g.mid", 140_000, 1, 70, baseUtc.AddMinutes(1), LastPracticedUtc: baseUtc.AddHours(3), BestScore: 90.0),
                new LibraryEntry("s3", "Waltz in A", "waltz_a.mid", 80_000, 1, 40, baseUtc.AddMinutes(2), LastPracticedUtc: baseUtc.AddHours(2), BestScore: 85.0)
            ]);

        using var vm = new LibraryViewModel(library, deferInitialSelectionHydration: true);

        // Search + Sort combined
        vm.SearchQuery = "sonata";
        vm.SelectedSortOrder = LibrarySortOrder.DurationDescending;
        Assert.Equal(["s2", "s1"], vm.Songs.Select(static s => s.Id).ToArray());

        vm.SelectedSortOrder = LibrarySortOrder.BestScoreDescending;
        Assert.Equal(["s2", "s1"], vm.Songs.Select(static s => s.Id).ToArray());

        // Clearing search keeps BestScoreDescending across all 3 songs
        vm.ClearSearchCommand.Execute(null);
        Assert.Equal(["s2", "s3", "s1"], vm.Songs.Select(static s => s.Id).ToArray());

        // ApplyUpdatedEntry updates s1 BestScore -> 99.0 in place and re-sorts live
        LibrarySongItemViewModel s1Ref = vm.Songs.Single(static s => s.Id == "s1");
        vm.SelectedSong = s1Ref;
        LibraryEntry updatedS1 = s1Ref.Entry with
        {
            BestScore = 99.0,
            LastPracticedUtc = baseUtc.AddHours(5)
        };
        vm.ApplyUpdatedEntry(updatedS1);

        Assert.Equal(["s1", "s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());
        Assert.Same(s1Ref, vm.Songs[0]);
        Assert.Same(s1Ref, vm.SelectedSong);
        Assert.Equal(99.0, s1Ref.Entry.BestScore);

        // Under TitleAscending, ApplyUpdatedEntry updates stats without changing order or emitting CollectionChanged
        vm.SelectedSortOrder = LibrarySortOrder.TitleAscending;
        Assert.Equal(["s1", "s2", "s3"], vm.Songs.Select(static s => s.Id).ToArray());
        int collectionEvents = 0;
        ((INotifyCollectionChanged)vm.Songs).CollectionChanged += (_, _) => collectionEvents++;
        vm.ApplyUpdatedEntry(updatedS1 with
        {
            BestScore = 100.0
        });
        Assert.Equal(0, collectionEvents);
    }

    [Fact]
    public async Task MainViewModel_PersistsSortAcrossRestart_ResetsToDefault_TracksTotalSongCount_AndClearsSearchOnExternalOpen()
    {
        string libDir = Path.Combine(_scratchRoot, "mvm_lib");
        string settingsDir = Path.Combine(_scratchRoot, "mvm_settings");
        string historyDir = Path.Combine(_scratchRoot, "mvm_history");
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        LibraryService seededLibrary = SeedLibrary(
            libDir,
            [
                new LibraryEntry("s1", "Zebra Etude", "zebra.mid", 60_000, 1, 20, baseUtc),
                new LibraryEntry("s2", "Alpha Prelude", "alpha.mid", 60_000, 1, 20, baseUtc.AddMinutes(1))
            ]);
        var settingsStore = new SettingsStore(settingsDir);
        settingsStore.Save(new AppSettings { OutputMode = MidiOutputMode.None });

        using (MainViewModel vm1 = CreateMainViewModel(seededLibrary, settingsStore, new RunHistoryStore(historyDir, seededLibrary)))
        {
            Assert.Equal(LibrarySortOrder.Default, vm1.Library.SelectedSortOrder);
            Assert.Equal(["s1", "s2"], vm1.Library.Songs.Select(static s => s.Id).ToArray());
            Assert.Contains("Library songs: 2", vm1.StatusText, StringComparison.Ordinal);

            // Filtering Library.Songs must NOT alter StatusText total song count or raise PropertyChanged(StatusText)
            int statusChangedCount = 0;
            vm1.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.StatusText))
                {
                    statusChangedCount++;
                }
            };

            vm1.Library.SelectedSortOrder = LibrarySortOrder.TitleAscending;
            Assert.Equal(["s2", "s1"], vm1.Library.Songs.Select(static s => s.Id).ToArray());
            vm1.Library.SearchQuery = "nonexistent";
            Assert.Empty(vm1.Library.Songs);
            Assert.Equal(2, vm1.Library.TotalSongCount);
            Assert.Contains("Library songs: 2", vm1.StatusText, StringComparison.Ordinal);
            Assert.Equal(0, statusChangedCount);
            vm1.FlushPersistence();
        }

        // Restart MainViewModel on same stores -> TitleAscending persists and sorts automatically
        var reloadedLibrary = new LibraryService(libDir);
        var reloadedSettings = new SettingsStore(settingsDir);
        using (MainViewModel vm2 = CreateMainViewModel(reloadedLibrary, reloadedSettings, new RunHistoryStore(historyDir, reloadedLibrary)))
        {
            Assert.Equal(LibrarySortOrder.TitleAscending, vm2.Library.SelectedSortOrder);
            Assert.Equal(["s2", "s1"], vm2.Library.Songs.Select(static s => s.Id).ToArray());

            // ApplyExternalSortOrder updates without overwriting saved setting when suppressed
            vm2.Library.ApplyExternalSortOrder(LibrarySortOrder.DurationDescending);
            Assert.Equal(LibrarySortOrder.DurationDescending, vm2.Library.SelectedSortOrder);
            Assert.Equal(LibrarySortOrder.TitleAscending, reloadedSettings.Load().LibrarySortOrder);

            // ResetSettingsToDefaults restores Default sort order
            vm2.ResetSettingsToDefaults();
            Assert.Equal(LibrarySortOrder.Default, vm2.Library.SelectedSortOrder);
            Assert.Equal(LibrarySortOrder.Default, reloadedSettings.Load().LibrarySortOrder);
            Assert.Equal(["s1", "s2"], vm2.Library.Songs.Select(static s => s.Id).ToArray());

            // OpenExternalSongFileAsync clears active non-matching SearchQuery so opened song is visible & selected
            vm2.Library.SearchQuery = "nothing_matches_this";
            Assert.Empty(vm2.Library.Songs);
            string externalMidi = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
            await vm2.OpenExternalSongFileAsync(externalMidi);
            Assert.Equal(string.Empty, vm2.Library.SearchQuery);
            Assert.Equal(3, vm2.Library.TotalSongCount);
            Assert.Equal(3, vm2.Library.Songs.Count);
            Assert.Contains("Library songs: 3", vm2.StatusText, StringComparison.Ordinal);
            Assert.NotNull(vm2.Library.SelectedSong);
            Assert.True(vm2.IsPracticeActive);
        }
    }

    [Fact]
    public void Localization_EnAndArStrings_Converter_Rtl_AndCultureCollationRefresh_WorkCleanly()
    {
        string resDir = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Resources");
        Dictionary<string, string> enKeys = LoadResxEntries(Path.Combine(resDir, "Strings.resx"));
        Dictionary<string, string> arKeys = LoadResxEntries(Path.Combine(resDir, "Strings.ar-SA.resx"));

        string[] requiredKeys =
        [
            "Library_SearchPlaceholder",
            "Library_SearchAutomationName",
            "Library_ClearSearch",
            "Library_SortAutomationName",
            "Library_SearchEmptyTitle",
            "Library_SearchEmptySubtitle",
            "LibrarySort_Default",
            "LibrarySort_TitleAsc",
            "LibrarySort_TitleDesc",
            "LibrarySort_RecentlyPracticed",
            "LibrarySort_BestScoreDesc",
            "LibrarySort_DurationAsc",
            "LibrarySort_DurationDesc",
            "LibrarySort_RecentlyAdded"
        ];
        foreach (string key in requiredKeys)
        {
            Assert.True(enKeys.TryGetValue(key, out string? enVal) && !string.IsNullOrWhiteSpace(enVal), $"Missing/empty en-US key: {key}");
            Assert.True(arKeys.TryGetValue(key, out string? arVal) && !string.IsNullOrWhiteSpace(arVal), $"Missing/empty ar-SA key: {key}");
        }

        string libDir = Path.Combine(_scratchRoot, "l10n_collation");
        DateTime baseUtc = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        LibraryService library = SeedLibrary(
            libDir,
            [
                new LibraryEntry("s1", "Alpha", "a.mid", 60_000, 1, 10, baseUtc),
                new LibraryEntry("s2", "Zeta", "z.mid", 60_000, 1, 10, baseUtc.AddMinutes(1))
            ]);

        int persistCalls = 0;
        using var vm = new LibraryViewModel(library, null, deferInitialSelectionHydration: true, LibrarySortOrder.TitleAscending, _ => persistCalls++);
        var converter = new LibrarySortOrderDisplayConverter();
        LocalizationService loc = LocalizationService.Instance;

        loc.ApplyLanguage("en-US");
        Assert.False(loc.IsRightToLeft);
        Assert.Equal(FlowDirection.LeftToRight, loc.CurrentFlowDirection);
        Assert.Equal("Search songs...", loc.LibrarySearchPlaceholder);
        var enLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (LibrarySortOrder order in Enum.GetValues<LibrarySortOrder>())
        {
            string label = Assert.IsType<string>(converter.Convert(order, typeof(string), null!, string.Empty));
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.True(enLabels.Add(label), $"Duplicate English sort label '{label}'.");
        }

        loc.ApplyLanguage("ar-SA");
        Assert.True(loc.IsRightToLeft);
        Assert.Equal(FlowDirection.RightToLeft, loc.CurrentFlowDirection);
        Assert.Equal(arKeys["Library_SearchPlaceholder"], loc.LibrarySearchPlaceholder);
        Assert.Equal(arKeys["Library_ClearSearch"], loc.LibraryClearSearch);
        Assert.Equal(arKeys["Library_SearchAutomationName"], loc.LibrarySearchAutomationName);
        Assert.Equal(arKeys["Library_SortAutomationName"], loc.LibrarySortAutomationName);

        var arLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (LibrarySortOrder order in Enum.GetValues<LibrarySortOrder>())
        {
            string label = Assert.IsType<string>(converter.Convert(order, typeof(string), null!, string.Empty));
            Assert.False(string.IsNullOrWhiteSpace(label));
            Assert.True(arLabels.Add(label), $"Duplicate Arabic sort label '{label}'.");
            Assert.NotEqual(
                Strings.Get($"LibrarySort_{GetKeySuffix(order)}", CultureInfo.GetCultureInfo("en-US")),
                label);
        }

        // RefreshLocalizedStrings preserves SelectedSortOrder without invoking persistence callback
        int callsBeforeRefresh = persistCalls;
        vm.RefreshLocalizedStrings();
        Assert.Equal(LibrarySortOrder.TitleAscending, vm.SelectedSortOrder);
        Assert.Equal(callsBeforeRefresh, persistCalls);
        Assert.Equal(Enum.GetValues<LibrarySortOrder>(), vm.SortOptions);

        // Culture-sensitive collation re-sorts cleanly on RefreshLocalizedStrings when culture changes (e.g., sv-SE sorts 'z' before 'ä', en-US sorts 'ä' before 'z')
        string collationDir = Path.Combine(_scratchRoot, "sv_collation");
        LibraryService collationLib = SeedLibrary(
            collationDir,
            [
                new LibraryEntry("s-z", "z", "z.mid", 60_000, 1, 10, baseUtc),
                new LibraryEntry("s-ae", "ä", "ae.mid", 60_000, 1, 10, baseUtc.AddMinutes(1))
            ]);
        CultureInfo prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            using var collationVm = new LibraryViewModel(collationLib, null, deferInitialSelectionHydration: true, LibrarySortOrder.TitleAscending, _ => persistCalls++);
            Assert.Equal(["s-ae", "s-z"], collationVm.Songs.Select(static s => s.Id).ToArray());

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("sv-SE");
            collationVm.RefreshLocalizedStrings();
            Assert.Equal(["s-z", "s-ae"], collationVm.Songs.Select(static s => s.Id).ToArray());
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }
    }

    [Fact]
    public void LibraryViewXaml_PreservesFlushHeaderAndRemovesLegacyLabels_AndExposesSearchSortUia()
    {
        string appRoot = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App");
        string xamlPath = Path.Combine(appRoot, "Views", "LibraryView.xaml");
        string codeBehindPath = Path.Combine(appRoot, "Views", "LibraryView.xaml.cs");

        string xaml = File.ReadAllText(xamlPath);
        string codeBehind = File.ReadAllText(codeBehindPath);
        XDocument doc = XDocument.Parse(xaml);

        // R3: Preserve flush header/card alignment, keep removed subtitle & "SELECTED PIECE" absent, zero hex literals, single InfoBar
        Assert.Contains("Padding=\"28,22,28,20\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OpticalMarginAlignment=\"TrimSideBearings\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("LibrarySubtitle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SELECTED PIECE", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(HexColorRegex().Matches(xaml));
        Assert.Single(doc.Descendants(), static e => e.Name.LocalName == "InfoBar");

        // Interactive search/sort controls and empty-search card with AutomationId + non-empty AutomationProperties.Name
        string[] expectedIds =
        [
            "LibrarySearchTextBox",
            "LibraryClearSearchButton",
            "LibrarySortComboBox",
            "LibraryEmptyClearSearchButton"
        ];
        foreach (string id in expectedIds)
        {
            XElement? el = doc.Descendants().FirstOrDefault(e =>
                string.Equals(e.Attribute("AutomationProperties.AutomationId")?.Value, id, StringComparison.Ordinal));
            Assert.NotNull(el);
            string? name = el!.Attribute("AutomationProperties.Name")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(name), $"Control '{id}' missing AutomationProperties.Name.");
        }

        Assert.NotNull(doc.Descendants().FirstOrDefault(static e =>
            string.Equals(e.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name")?.Value, "LibraryFilterBar", StringComparison.Ordinal)));
        Assert.NotNull(doc.Descendants().FirstOrDefault(static e =>
            string.Equals(e.Attribute(XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml") + "Name")?.Value, "EmptySearchStateCard", StringComparison.Ordinal)));

        // Code-behind handles Escape clear and LanguageChanged ComboBox ItemTemplate refresh
        Assert.Contains("LanguageChanged", codeBehind, StringComparison.Ordinal);
        Assert.Contains("LibrarySortComboBox", codeBehind, StringComparison.Ordinal);
        Assert.Contains("VirtualKey.Escape", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void R2Optimization_ZeroAllocSteadyState_MinimalCollectionDiffs_IdentityAndHydrationPreservation()
    {
        // 1. MatchesQuery zero heap allocations across empty, single-token, multi-token, match & non-match
        var sampleEntry = new LibraryEntry("id1", "26. Für Elise (Beethoven)", "elise_beethoven.mid", 120_000, 2, 300, DateTime.UtcNow);
        Assert.True(LibraryViewModel.MatchesQuery(sampleEntry, string.Empty));
        Assert.True(LibraryViewModel.MatchesQuery(sampleEntry, "elise"));
        Assert.True(LibraryViewModel.MatchesQuery(sampleEntry, "elise beethoven mid"));
        Assert.False(LibraryViewModel.MatchesQuery(sampleEntry, "bach 846"));

        long beforeMatch = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            _ = LibraryViewModel.MatchesQuery(sampleEntry, string.Empty);
            _ = LibraryViewModel.MatchesQuery(sampleEntry, "elise");
            _ = LibraryViewModel.MatchesQuery(sampleEntry, "  elise\tbeethoven  ");
            _ = LibraryViewModel.MatchesQuery(sampleEntry, "bach 846");
        }
        long matchAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeMatch;
        Assert.Equal(0L, matchAlloc);

        // 2. Cached comparers + List<LibrarySongItemViewModel>.Sort zero allocations across all 8 sort orders
        var items = new List<LibrarySongItemViewModel>
        {
            new(new LibraryEntry("a", "Delta", "d.mid", 40_000, 1, 10, DateTime.UtcNow.AddMinutes(-4), DateTime.UtcNow.AddMinutes(-2), 88.0)) { OriginalIndex = 0 },
            new(new LibraryEntry("b", "Alpha", "a.mid", 20_000, 1, 10, DateTime.UtcNow.AddMinutes(-1), null, null)) { OriginalIndex = 1 },
            new(new LibraryEntry("c", "Charlie", "c.mid", 60_000, 1, 10, DateTime.UtcNow.AddMinutes(-3), DateTime.UtcNow.AddMinutes(-1), 95.0)) { OriginalIndex = 2 },
            new(new LibraryEntry("d", "Bravo", "b.mid", 30_000, 1, 10, DateTime.UtcNow.AddMinutes(-2), null, 72.0)) { OriginalIndex = 3 }
        };
        foreach (LibrarySortOrder sortOrder in Enum.GetValues<LibrarySortOrder>())
        {
            IComparer<LibrarySongItemViewModel> comparer = LibraryViewModel.GetComparer(sortOrder);
            Comparison<LibrarySongItemViewModel> comparison = LibraryViewModel.GetComparison(sortOrder);
            Assert.Same(comparer, LibraryViewModel.GetComparer(sortOrder));
            Assert.Same(comparison, LibraryViewModel.GetComparison(sortOrder));

            _ = comparer.Compare(items[0], items[1]);
            long beforeCompare = GC.GetAllocatedBytesForCurrentThread();
            _ = comparer.Compare(items[0], items[1]);
            long compareAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeCompare;
            Assert.True(compareAlloc == 0L, $"Expected 0 allocated bytes for {sortOrder}.Compare, got {compareAlloc}.");

            items.Sort(comparison);
            long beforeSort = GC.GetAllocatedBytesForCurrentThread();
            items.Sort(comparison);
            long sortAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeSort;
            Assert.True(sortAlloc == 0L, $"Expected 0 allocated bytes for {sortOrder} List.Sort, got {sortAlloc}.");
        }

        // 3. BatchObservableCollection.SyncTo zero-alloc no-op, single Move, small delta Remove/Add, and single Reset fallback
        var batch = new BatchObservableCollection<LibrarySongItemViewModel>();
        batch.ReplaceAll(items);
        var events = new List<NotifyCollectionChangedAction>();
        int propEvents = 0;
        batch.CollectionChanged += (_, e) => events.Add(e.Action);
        ((System.ComponentModel.INotifyPropertyChanged)batch).PropertyChanged += (_, _) => propEvents++;

        // No-op SyncTo
        batch.SyncTo(items); // warmup
        events.Clear();
        propEvents = 0;
        long beforeSyncNoop = GC.GetAllocatedBytesForCurrentThread();
        batch.SyncTo(items);
        long syncNoopAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeSyncNoop;
        Assert.Equal(0L, syncNoopAlloc);
        Assert.Empty(events);
        Assert.Equal(0, propEvents);

        // Single-item Move -> single Move event, 0 Reset
        LibrarySongItemViewModel[] movedTarget = [items[1], items[2], items[0], items[3]];
        events.Clear();
        batch.SyncTo(movedTarget);
        Assert.Equal([NotifyCollectionChangedAction.Move], events);
        Assert.Equal(movedTarget, batch);

        // Small narrowing (<= 8 removals) -> Remove events only, 0 Reset
        LibrarySongItemViewModel[] narrowedTarget = [movedTarget[0], movedTarget[2]];
        events.Clear();
        batch.SyncTo(narrowedTarget);
        Assert.Equal([NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Remove], events);
        Assert.Equal(narrowedTarget, batch);

        // Small widening (<= 8 insertions) -> Add events only, 0 Reset
        events.Clear();
        batch.SyncTo(movedTarget);
        Assert.Equal([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add], events);
        Assert.Equal(movedTarget, batch);

        // Bulk reorder -> single Reset
        LibrarySongItemViewModel[] reversedTarget = [movedTarget[3], movedTarget[2], movedTarget[1], movedTarget[0]];
        events.Clear();
        batch.SyncTo(reversedTarget);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(reversedTarget, batch);

        // 4. LibraryViewModel steady-state no-op ApplyFilterAndSort, item identity preservation, and zero hydration churn
        string libDir = Path.Combine(_scratchRoot, "r2_vm");
        DateTime now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        LibraryService library = SeedLibrary(
            libDir,
            [
                new LibraryEntry("s1", "Alpha Piece", "alpha.mid", 60_000, 2, 20, now, LastPracticedUtc: now.AddMinutes(1), BestScore: 80.0),
                new LibraryEntry("s2", "Beta Piece", "beta.mid", 90_000, 2, 30, now.AddMinutes(1), LastPracticedUtc: now.AddMinutes(2), BestScore: 90.0),
                new LibraryEntry("s3", "Gamma Piece", "gamma.mid", 120_000, 2, 40, now.AddMinutes(2))
            ]);

        using var vm = new LibraryViewModel(library, deferInitialSelectionHydration: false);
        LibrarySongItemViewModel originalS1 = vm.Songs[0];
        LibrarySongItemViewModel originalS2 = vm.Songs[1];
        LibrarySongItemViewModel originalS3 = vm.Songs[2];
        Assert.Same(originalS1, vm.SelectedSong);
        Assert.True(vm.IsSelectedSongHydrated);
        Assert.Equal(2, vm.TrackConfigs.Count);
        TrackHandItemViewModel track0Ref = vm.TrackConfigs[0];

        int songCollectionEvents = 0;
        int trackCollectionEvents = 0;
        int selectedSongChanges = 0;
        ((INotifyCollectionChanged)vm.Songs).CollectionChanged += (_, _) => songCollectionEvents++;
        ((INotifyCollectionChanged)vm.TrackConfigs).CollectionChanged += (_, _) => trackCollectionEvents++;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.SelectedSong))
            {
                selectedSongChanges++;
            }
        };

        // No-op ApplyFilterAndSort allocates 0 bytes and emits 0 notifications (both Default and non-Default live sort paths)
        vm.ApplyFilterAndSort();
        songCollectionEvents = 0;
        trackCollectionEvents = 0;
        selectedSongChanges = 0;
        long beforeNoopApply = GC.GetAllocatedBytesForCurrentThread();
        vm.ApplyFilterAndSort();
        long noopApplyAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeNoopApply;
        Assert.Equal(0L, noopApplyAlloc);
        Assert.Equal(0, songCollectionEvents);
        Assert.Equal(0, trackCollectionEvents);
        Assert.Equal(0, selectedSongChanges);

        vm.SelectedSortOrder = LibrarySortOrder.TitleAscending;
        vm.ApplyFilterAndSort();
        songCollectionEvents = 0;
        long beforeTitleApply = GC.GetAllocatedBytesForCurrentThread();
        vm.ApplyFilterAndSort();
        long titleApplyAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeTitleApply;
        Assert.Equal(0L, titleApplyAlloc);
        Assert.Equal(0, songCollectionEvents);
        vm.SelectedSortOrder = LibrarySortOrder.Default;

        // Filtering while SelectedSong ("s1") stays visible preserves item identity and TrackConfigs without re-hydration
        vm.SearchQuery = "Piece";
        vm.SearchQuery = "Alpha";
        Assert.Same(originalS1, vm.Songs[0]);
        Assert.Same(originalS1, vm.SelectedSong);
        Assert.Same(track0Ref, vm.TrackConfigs[0]);
        Assert.Equal(0, trackCollectionEvents);

        // Clearing search and sorting preserves exact LibrarySongItemViewModel instances and TrackConfigs
        vm.ClearSearchCommand.Execute(null);
        vm.SelectedSortOrder = LibrarySortOrder.TitleDescending;
        Assert.Same(originalS3, vm.Songs[0]);
        Assert.Same(originalS2, vm.Songs[1]);
        Assert.Same(originalS1, vm.Songs[2]);
        Assert.Same(originalS1, vm.SelectedSong);
        Assert.Same(track0Ref, vm.TrackConfigs[0]);
        Assert.Equal(0, trackCollectionEvents);

        // ApplyUpdatedEntry when visible order does not change emits 0 CollectionChanged events
        songCollectionEvents = 0;
        vm.ApplyUpdatedEntry(originalS2.Entry with
        {
            BestScore = 92.0
        });
        Assert.Equal(0, songCollectionEvents);
        vm.SelectedSortOrder = LibrarySortOrder.BestScoreDescending;
        songCollectionEvents = 0;
        vm.ApplyUpdatedEntry(originalS2.Entry with
        {
            BestScore = 93.0
        }); // still highest score at index 0
        Assert.Equal(0, songCollectionEvents);
    }

    private static LibraryService SeedLibrary(string libraryDir, IReadOnlyList<LibraryEntry> entries)
    {
        Directory.CreateDirectory(libraryDir);
        string sampleMidi = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        foreach (LibraryEntry entry in entries)
        {
            string dest = Path.Combine(libraryDir, entry.FileName);
            if (!File.Exists(dest))
            {
                File.Copy(sampleMidi, dest);
            }
        }
        File.WriteAllText(
            Path.Combine(libraryDir, "library.json"),
            JsonSerializer.Serialize(entries, LegacyJsonOptions));
        return new LibraryService(libraryDir);
    }

    private static MainViewModel CreateMainViewModel(LibraryService library, SettingsStore settingsStore, RunHistoryStore runHistoryStore)
    {
        var clock = new FakePracticeClock();
        var midiIn = new FakeMidiInput();
        var midiOut = new FakeMidiOutput();
        var deviceManager = new MidiDeviceManager(
            midiIn,
            midiOut,
            settingsStore,
            debounceDelay: TimeSpan.FromMilliseconds(10),
            enableBackgroundPolling: false,
            ownsDevices: true);
        return new MainViewModel(
            library,
            settingsStore,
            runHistoryStore,
            deviceManager,
            engine: null,
            clock,
            keyboardMapper: null,
            NullMetronomeClickPlayer.Instance);
    }

    private static Dictionary<string, string> LoadResxEntries(string path)
    {
        XDocument doc = XDocument.Load(path);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XElement data in doc.Root?.Elements("data") ?? [])
        {
            string? name = data.Attribute("name")?.Value;
            if (!string.IsNullOrWhiteSpace(name))
            {
                entries[name] = data.Element("value")?.Value ?? string.Empty;
            }
        }
        return entries;
    }

    private static string GetKeySuffix(LibrarySortOrder order) => order switch
    {
        LibrarySortOrder.Default => "Default",
        LibrarySortOrder.TitleAscending => "TitleAsc",
        LibrarySortOrder.TitleDescending => "TitleDesc",
        LibrarySortOrder.RecentlyPracticed => "RecentlyPracticed",
        LibrarySortOrder.BestScoreDescending => "BestScoreDesc",
        LibrarySortOrder.DurationAscending => "DurationAsc",
        LibrarySortOrder.DurationDescending => "DurationDesc",
        LibrarySortOrder.RecentlyAdded => "RecentlyAdded",
        _ => order.ToString()
    };

    [GeneratedRegex("#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})\\b")]
    private static partial Regex HexColorRegex();
}
