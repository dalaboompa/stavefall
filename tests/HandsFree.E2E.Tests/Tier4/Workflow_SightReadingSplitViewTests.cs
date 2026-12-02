using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier4;

public sealed class Workflow_SightReadingSplitViewTests
{
    [AvaloniaFact]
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

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect sheetRect = HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window);
            Rect fallingRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);

            int beatCount = 0;
            harness.Engine.MetronomeBeat += _ => beatCount++;

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            Assert.Equal(PracticeState.CountingIn, harness.Engine.Snapshot.State);

            using (WriteableBitmap countInFrame = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(countInFrame, fallingRect));
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(countInFrame, sheetRect));
            }

            // Advance through count-in until playback begins
            for (int i = 0; i < 100 && harness.Engine.Snapshot.State == PracticeState.CountingIn; i++)
            {
                harness.StepAndPump(40.0);
            }
            Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
            Assert.True(beatCount >= harness.Engine.CurrentSong!.Bars[0].Numerator);

            using WriteableBitmap beforePlayFrame = HeadlessUiProbe.CaptureFrame(window);

            // Inject 1 intentional wrong note in Bar 1, then hit subsequent notes on time across tempo/meter changes
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 22, 95, MidiEventKind.NoteOn));
            harness.StepAndPump();
            Assert.True(harness.Engine.Snapshot.WrongNoteCount >= 1);

            SongModel song = harness.Engine.CurrentSong!;
            int noteIdx = 0;
            double currentMs = harness.Engine.Snapshot.CurrentSongMs;
            var orderedNotes = song.Notes.OrderBy(n => n.StartTimeMs).ToList();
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

            // Capture mid-run SplitView frame and verify sheet music cursor + highlights updated pixels
            using WriteableBitmap midRunFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforePlayFrame, midRunFrame, sheetRect) > 20);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(beforePlayFrame, midRunFrame, fallingRect) > 20);

            // Advance to natural completion
            double finishDelta = Math.Max(0.0, song.DurationMs - harness.Engine.Snapshot.CurrentSongMs) + 300.0;
            harness.StepAndPump(finishDelta);

            Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
            Assert.True(harness.ViewModel.IsPostRunSummaryOpen);
            Assert.True(harness.ViewModel.PostRunSummary.WrongNoteCount >= 1);
            Assert.True(harness.ViewModel.PostRunSummary.HasMistakeBars);
            Assert.True(harness.ViewModel.PostRunSummary.PerfectCount >= 1);
        }
        finally
        {
            window.Close();
        }
    }
}
