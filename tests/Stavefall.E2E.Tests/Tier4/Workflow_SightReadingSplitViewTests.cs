using SkiaSharp;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_SightReadingSplitViewTests
{
    [Fact]
    public void T4_03_MixedTempoMeterSightReadingInSplitView_WithCountInMetronomeAndHighlights()
    {
        using var harness = new E2EAppHarness("t4_03");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        harness.ViewModel.Practice.CountInEnabled = true;
        harness.ViewModel.Practice.MetronomeEnabled = true;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);

        using E2ERendererHost renderers = harness.CreateRenderers();
        renderers.SyncFromViewModel();

        int beatCount = 0;
        harness.Engine.MetronomeBeat += _ => beatCount++;

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.CountingIn, harness.Engine.Snapshot.State);

        using (SKBitmap countInFalling = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, 1240, 300))
        using (SKBitmap countInSheet = HeadlessUiProbe.CaptureRendererFrame(
                   (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
                   1240,
                   260))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(countInFalling));
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(countInSheet));
        }

        // Advance through count-in until playback begins
        for (int i = 0; i < 100 && harness.Engine.Snapshot.State == PracticeState.CountingIn; i++)
        {
            harness.StepAndPump(40.0);
        }
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.True(beatCount >= harness.Engine.CurrentSong!.Bars[0].Numerator);

        using SKBitmap beforePlaySheet = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1240,
            260);
        using SKBitmap beforePlayFalling = HeadlessUiProbe.CaptureRendererFrame(
            renderers.FallingNotes.DrawFrame,
            1240,
            300);

        // Inject 1 intentional wrong note in Bar 1, then hit subsequent notes on time across tempo/meter changes
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 22, 95, MidiEventKind.NoteOn));
        harness.StepAndPump();
        Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);

        SongModel song = harness.Engine.CurrentSong!;
        int noteIdx = 0;
        double currentMs = harness.Engine.Snapshot.CurrentSongMs;
        List<SongNote> orderedNotes = song.Notes.OrderBy(n => n.StartTimeMs).ToList();
        while (noteIdx < orderedNotes.Count)
        {
            SongNote note = orderedNotes[noteIdx++];
            if (note.StartTimeMs > currentMs)
            {
                harness.StepAndPump(note.StartTimeMs - currentMs);
                currentMs = harness.Engine.Snapshot.CurrentSongMs;
            }

            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, (byte)note.NoteNumber, 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
        }

        // Capture mid-run SplitView frames and verify sheet music cursor + highlights updated pixels
        using (SKBitmap midRunSheet = HeadlessUiProbe.CaptureRendererFrame(
                   (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
                   1240,
                   260))
        using (SKBitmap midRunFalling = HeadlessUiProbe.CaptureRendererFrame(
                   renderers.FallingNotes.DrawFrame,
                   1240,
                   300))
        {
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforePlaySheet, midRunSheet) > 20);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforePlayFalling, midRunFalling) > 20);
        }

        // Advance to natural completion
        double finishDelta = Math.Max(0.0, song.DurationMs - harness.Engine.Snapshot.CurrentSongMs) + 300.0;
        harness.StepAndPump(finishDelta);

        Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
        Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
        Assert.True(harness.ViewModel.PostRunSummary.WrongNoteCount >= 1);
        Assert.True(harness.ViewModel.PostRunSummary.HasMistakeBars);
        Assert.True(harness.ViewModel.PostRunSummary.PerfectCount >= 1);
    }
}
