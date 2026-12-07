using System.Xml.Linq;
using SkiaSharp;
using Stavefall.App.Input;
using Stavefall.App.ViewModels;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

public sealed class PairwiseLibraryProgressAndWorkflowTests
{
    [Fact]
    public async Task T3_15_LibraryDragDrop_PracticeRun_StatsRefresh_AndDeleteSong()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.TrackName("End"))));

        // Confirm WinUI 3 LibraryView and MainWindow wire AllowDrop + Drop handlers for MIDI drag-and-drop.
        XDocument libraryXaml = HeadlessUiProbe.LoadAppXaml(Path.Combine("Views", "LibraryView.xaml"));
        Assert.Equal("True", libraryXaml.Root?.Attribute("AllowDrop")?.Value);
        Assert.False(string.IsNullOrWhiteSpace(libraryXaml.Root?.Attribute("Drop")?.Value));

        XDocument mainWindowXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        XElement? rootGrid = HeadlessUiProbe.FindXamlElementByName(mainWindowXaml, "RootLayoutGrid");
        Assert.NotNull(rootGrid);
        Assert.Equal("True", rootGrid!.Attribute("AllowDrop")?.Value);

        using var harness = new E2EAppHarness("t3_15");
        string sourceMidiPath = harness.TempDir.WriteBytes(Path.Combine("drop", "dnd_song.mid"), midi);

        int imported = await harness.ViewModel.Library.ImportFilesAsync([sourceMidiPath]);
        Assert.Equal(1, imported);

        Assert.Single(harness.ViewModel.Library.Songs);
        LibrarySongItemViewModel item = harness.ViewModel.Library.Songs[0];
        Assert.Equal("—", item.BestScoreText);
        Assert.Equal("Not practiced yet", item.LastPracticedText);
        string copiedPath = harness.LibraryService.GetSongFilePath(item.Entry);
        Assert.True(File.Exists(copiedPath));

        // Practice and complete cleanly
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(200.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.StepAndPump(1000.0);

        Assert.Equal("100.0%", item.BestScoreText);
        Assert.NotEqual("Not practiced yet", item.LastPracticedText);

        // Delete song from library -> removes item and copied file
        harness.ViewModel.PostRunSummary.BackToLibraryCommand.Execute(null);
        harness.ViewModel.Library.RemoveSelectedSongCommand.Execute(null);
        Assert.Empty(harness.ViewModel.Library.Songs);
        Assert.False(File.Exists(copiedPath));
    }

    [Fact]
    public void T3_16_BracketShortcuts_TimelineLoopDrag_AndSpeedTrainer()
    {
        using var harness = new E2EAppHarness("t3_16");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;

        using E2ERendererHost renderers = harness.CreateRenderers();

        // 1. Set loop via [ and ] keyboard shortcuts
        harness.Engine.SeekToMs(0.0);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemOpenBrackets, AppKeyModifiers.None, isTextInputFocused: false));
        harness.ViewModel.HandleKeyUp(AppKey.OemOpenBrackets, isTextInputFocused: false);
        Assert.True(harness.ViewModel.HandleKeyDown(AppKey.OemCloseBrackets, AppKeyModifiers.None, isTextInputFocused: false));
        harness.ViewModel.HandleKeyUp(AppKey.OemCloseBrackets, isTextInputFocused: false);
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);

        // 2. Refine loop to Bar 1 via Shift+drag on TopTimelineRenderer
        TouchUiProbe.DragTimelineLoop(renderers.TopTimeline, pointerId: 1, startNormX: 0.02, endNormX: 0.15, width: 1200.0, useRightButton: false);
        Assert.True(harness.Engine.Loop.IsEnabled);
        Assert.Equal(1, harness.Engine.Loop.StartBar);

        // 3. Enable SpeedTrainer (50% start, 90% threshold) and play loop notes cleanly
        harness.ViewModel.Practice.SpeedTrainerStartTempo = 50m;
        harness.ViewModel.Practice.SpeedTrainerThreshold = 90m;
        harness.ViewModel.Practice.IsSpeedTrainerEnabled = true;
        Assert.Equal(50, harness.Engine.TempoPercent);

        double loopStartMs = harness.Engine.Loop.StartTimeMs;
        double loopEndMs = harness.Engine.Loop.EndTimeMs;
        List<SongNote> loopNotes = harness.Engine.CurrentSong!.Notes
            .Where(n => n.StartTimeMs >= loopStartMs - 0.1 && n.StartTimeMs < loopEndMs - 0.1)
            .OrderBy(n => n.StartTimeMs)
            .ToList();
        Assert.NotEmpty(loopNotes);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        double currentSongMs = loopStartMs;
        foreach (SongNote note in loopNotes)
        {
            double deltaSongMs = Math.Max(0.0, note.StartTimeMs - currentSongMs);
            if (deltaSongMs > 0.0)
            {
                harness.StepAndPump(deltaSongMs / 0.5);
                currentSongMs = note.StartTimeMs;
            }

            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
        }

        double finishDelta = Math.Max(0.0, loopEndMs - currentSongMs) + 20.0;
        harness.StepAndPump(finishDelta / 0.5);

        Assert.Equal(55, harness.Engine.TempoPercent);
        Assert.Equal(1, harness.ViewModel.Practice.SpeedTrainerCleanPassCount);
    }

    [Fact]
    public void T3_18_PostRunSummary_PracticeAgainRestart_AndProgressChartUpdate()
    {
        byte[] midi = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(2, 2)),
                (192, MidiFixtureBuilder.NoteOn(0, 60, 100)),
                (192, MidiFixtureBuilder.NoteOff(0, 60)),
                (576, MidiFixtureBuilder.TrackName("End"))));

        using var harness = new E2EAppHarness("t3_18");
        harness.ImportFixture("summary_again_chart.mid", midi);

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

        // Run 1: miss note -> 0.0%
        harness.StepAndPump(1200.0);
        Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal("0.0%", harness.ViewModel.PostRunSummary.AccuracyText);

        // Click Practice Again -> restarts immediately
        harness.ViewModel.PostRunSummary.PracticeAgainCommand.Execute(null);
        Assert.False(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        // Run 2: hit note -> 100.0%
        harness.StepAndPump(200.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.StepAndPump(1000.0);
        Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.Equal("100.0%", harness.ViewModel.PostRunSummary.AccuracyText);

        // Click View Progress -> AccuracyChart renders upward trend across 2 runs
        harness.ViewModel.PostRunSummary.ViewProgressCommand.Execute(null);
        renderers.SyncFromViewModel();

        Assert.True(harness.ViewModel.IsProgressActive);
        Assert.Equal("2", harness.ViewModel.Progress.TotalRunsText);
        Assert.Equal("100.0%", harness.ViewModel.Progress.BestScoreText);
        Assert.Equal(0.0, harness.ViewModel.Progress.ChronologicalRuns[0].AccuracyPercent);
        Assert.Equal(100.0, harness.ViewModel.Progress.ChronologicalRuns[1].AccuracyPercent);

        using SKBitmap chartFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.AccuracyChart.DrawFrame, 1180, 220);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(chartFrame));
    }

    [Fact]
    public void T3_22_LibraryHandPrefsPersistence_AppRestartReload_AndSheetMusic()
    {
        using var harness1 = new E2EAppHarness("t3_22");
        harness1.ImportSample("simple_two_hands.mid");
        Assert.True(harness1.ViewModel.Library.TrackConfigs.Count >= 2);
        harness1.ViewModel.Library.TrackConfigs[0].SelectedHand = HandAssignment.Left;
        harness1.ViewModel.Library.TrackConfigs[1].SelectedHand = HandAssignment.Right;

        // Restart into fresh app instance
        using E2EAppHarness harness2 = harness1.RecreateForRestart();
        Assert.Single(harness2.ViewModel.Library.Songs);
        Assert.Equal(HandAssignment.Left, harness2.ViewModel.Library.TrackConfigs[0].SelectedHand);
        Assert.Equal(HandAssignment.Right, harness2.ViewModel.Library.TrackConfigs[1].SelectedHand);

        using E2ERendererHost renderers = harness2.CreateRenderers();

        harness2.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness2.ViewModel.Practice.SelectedViewMode =
            harness2.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SheetMusic);
        renderers.SyncFromViewModel();

        Assert.Equal(HandAssignment.Left, harness2.Engine.TrackAssignments[harness2.ViewModel.Library.TrackConfigs[0].TrackIndex]);
        Assert.Equal(HandAssignment.Right, harness2.Engine.TrackAssignments[harness2.ViewModel.Library.TrackConfigs[1].TrackIndex]);

        QuantizedScore score = harness2.ViewModel.Practice.CurrentQuantizedScore!;
        Assert.Contains(score.Measures, m => m.TrebleEvents.Any(e => !e.IsRest));
        Assert.Contains(score.Measures, m => m.BassEvents.Any(e => !e.IsRest));

        using SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1200,
            360);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));
    }
}
