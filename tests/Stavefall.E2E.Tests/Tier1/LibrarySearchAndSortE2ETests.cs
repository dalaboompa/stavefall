using System.Diagnostics;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class LibrarySearchAndSortE2ETests
{
    [Fact]
    public void T1_LibrarySearchAndSort_01_SearchSortCombined_AndPersistsAcrossRestart()
    {
        byte[] alphaMidi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (960, MidiFixtureBuilder.NoteOff(0, 60))));

        byte[] zetaMidi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.NoteOn(0, 62, 90)),
                (480, MidiFixtureBuilder.NoteOff(0, 62))));

        byte[] bachMidi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.NoteOn(0, 64, 90)),
                (1920, MidiFixtureBuilder.NoteOff(0, 64))));

        using var initialHarness = new E2EAppHarness("t1_lib_search_sort_01");
        LibrarySongItemViewModel zeta = initialHarness.ImportFixture("zeta_prelude.mid", zetaMidi, selectInLibrary: false);
        LibrarySongItemViewModel alpha = initialHarness.ImportFixture("alpha_waltz.mid", alphaMidi, selectInLibrary: false);
        LibrarySongItemViewModel bach = initialHarness.ImportFixture("bach_bwv846.mid", bachMidi, selectInLibrary: true);

        Assert.Equal([zeta.Id, alpha.Id, bach.Id], initialHarness.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());

        // Sort by TitleAscending, then search by filename/title tokens
        initialHarness.ViewModel.Library.SelectedSortOrder = LibrarySortOrder.TitleAscending;
        Assert.Equal([alpha.Id, bach.Id, zeta.Id], initialHarness.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());

        initialHarness.ViewModel.Library.SearchQuery = "bwv846";
        Assert.Equal([bach.Id], initialHarness.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());
        Assert.Equal(3, initialHarness.ViewModel.Library.TotalSongCount);

        initialHarness.ViewModel.Library.SearchQuery = "missing_song_query";
        Assert.Empty(initialHarness.ViewModel.Library.Songs);
        Assert.True(initialHarness.ViewModel.Library.IsSearchEmpty);
        Assert.True(initialHarness.ViewModel.Library.HasSongs);

        initialHarness.ViewModel.Library.ClearSearchCommand.Execute(null);
        Assert.Equal([alpha.Id, bach.Id, zeta.Id], initialHarness.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());

        // Switch to DurationDescending and restart harness to verify persistence
        initialHarness.ViewModel.Library.SelectedSortOrder = LibrarySortOrder.DurationDescending;
        Assert.Equal([bach.Id, alpha.Id, zeta.Id], initialHarness.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());
        Assert.Equal(LibrarySortOrder.DurationDescending, initialHarness.SettingsStore.Load().LibrarySortOrder);

        using E2EAppHarness restarted = initialHarness.RecreateForRestart();
        Assert.Equal(LibrarySortOrder.DurationDescending, restarted.ViewModel.Library.SelectedSortOrder);
        Assert.Equal([bach.Id, alpha.Id, zeta.Id], restarted.ViewModel.Library.Songs.Select(static s => s.Id).ToArray());
    }
}

[Collection("MemoryAndPackagingSerial")]
public sealed class LibrarySearchAndSortLiveUiaE2ETests
{
    [Fact]
    public void T1_LibrarySearchAndSort_02_LiveProcess_SearchSortUiaNamesAndInteractiveFilterClearWork()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var sandbox = new IsolatedTempDir("t1_lib_search_sort_live_uia");
        string exePath = LiveProcessProbe.ResolveAppExecutable(sandbox);
        string dataDir = sandbox.GetPath("data");

        string alphaPath = sandbox.WriteBytes(
            Path.Combine("fixtures", "alpha_sonata.mid"),
            MidiFixtureBuilder.BuildSmf(
                0,
                480,
                MidiFixtureBuilder.BuildTrackPayload(
                    (0, MidiFixtureBuilder.SetTempo(500_000)),
                    (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                    (480, MidiFixtureBuilder.NoteOff(0, 60)))));

        string zetaPath = sandbox.WriteBytes(
            Path.Combine("fixtures", "zeta_etude.mid"),
            MidiFixtureBuilder.BuildSmf(
                0,
                480,
                MidiFixtureBuilder.BuildTrackPayload(
                    (0, MidiFixtureBuilder.SetTempo(500_000)),
                    (0, MidiFixtureBuilder.NoteOn(0, 64, 90)),
                    (480, MidiFixtureBuilder.NoteOff(0, 64)))));

        var settings = new AppSettings
        {
            ViewMode = PracticeViewMode.SplitView,
            OutputMode = MidiOutputMode.None,
            LanguageTag = "en-US"
        };
        LiveProcessProbe.SeedDataDirectory(dataDir, settings, alphaPath, zetaPath);

        using LiveProcessSession session = LiveProcessProbe.Launch(exePath, dataDir);

        Assert.True(session.WaitForAutomationId("LibrarySearchTextBox", timeoutMs: 10_000), "LibrarySearchTextBox did not appear.");
        Assert.True(session.WaitForAutomationId("LibrarySortComboBox", timeoutMs: 10_000), "LibrarySortComboBox did not appear.");

        WinUiaNodeInfo? searchBox = UiaAutomationProbe.TryFindByAutomationId(session.MainWindowHandle, "LibrarySearchTextBox");
        WinUiaNodeInfo? sortCombo = UiaAutomationProbe.TryFindByAutomationId(session.MainWindowHandle, "LibrarySortComboBox");
        Assert.NotNull(searchBox);
        Assert.NotNull(sortCombo);
        Assert.False(string.IsNullOrWhiteSpace(searchBox!.Value.Name), "LibrarySearchTextBox UIA Name must not be empty.");
        Assert.False(string.IsNullOrWhiteSpace(sortCombo!.Value.Name), "LibrarySortComboBox UIA Name must not be empty.");

        // Both songs are initially visible in the library UIA tree
        Assert.True(WaitForVisibleSongTitles(session, expectAlpha: true, expectZeta: true), "Initial seeded songs did not appear in UIA tree.");

        // Filter to "alpha" via UIA ValuePattern -> zeta disappears, clear button appears
        Assert.True(
            UiaAutomationProbe.TrySetValueByAutomationId(session.MainWindowHandle, "LibrarySearchTextBox", "alpha"),
            "Failed to set search query via UIA ValuePattern.");
        Assert.True(WaitForVisibleSongTitles(session, expectAlpha: true, expectZeta: false), "Search filter 'alpha' did not hide zeta song.");
        Assert.True(session.WaitForAutomationId("LibraryClearSearchButton", timeoutMs: 5_000), "LibraryClearSearchButton did not appear.");

        // Filter to non-matching query -> EmptySearchStateCard's LibraryEmptyClearSearchButton appears
        Assert.True(
            UiaAutomationProbe.TrySetValueByAutomationId(session.MainWindowHandle, "LibrarySearchTextBox", "nonexistent_opus_xyz"),
            "Failed to set non-matching search query via UIA ValuePattern.");
        Assert.True(
            session.WaitForAutomationId("LibraryEmptyClearSearchButton", timeoutMs: 5_000),
            "LibraryEmptyClearSearchButton did not appear when search results were empty.");

        // Invoke EmptyState clear button -> both songs reappear
        Assert.True(session.InvokeButton("LibraryEmptyClearSearchButton"), "Failed to invoke LibraryEmptyClearSearchButton.");
        Assert.True(WaitForVisibleSongTitles(session, expectAlpha: true, expectZeta: true), "Clearing search did not restore both songs.");

        var (cleanClose, exitCode) = session.CloseCleanly();
        Assert.True(cleanClose, "Stavefall.App.exe did not close cleanly.");
        Assert.Equal(0, exitCode);
    }

    private static bool WaitForVisibleSongTitles(LiveProcessSession session, bool expectAlpha, bool expectZeta, int timeoutMs = 5_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (session.Process.HasExited)
            {
                return false;
            }

            IReadOnlyList<WinUiaNodeInfo> textNodes = UiaAutomationProbe.FindNodesByControlType(
                session.MainWindowHandle,
                UiaAutomationProbe.TextControlTypeId);

            bool hasAlpha = textNodes.Any(static n => !n.IsOffscreen && n.Name.Contains("alpha_sonata", StringComparison.OrdinalIgnoreCase));
            bool hasZeta = textNodes.Any(static n => !n.IsOffscreen && n.Name.Contains("zeta_etude", StringComparison.OrdinalIgnoreCase));
            if (hasAlpha == expectAlpha && hasZeta == expectZeta)
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }
}
