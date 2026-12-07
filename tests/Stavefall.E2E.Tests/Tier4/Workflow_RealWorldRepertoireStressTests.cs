using SkiaSharp;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier4;

public sealed class Workflow_RealWorldRepertoireStressTests
{
    [Fact]
    public void T4_07_RealWorldRepertoireStress_SampleBaselineAndConditionalRootMidiFiles()
    {
        // Always exercise deterministic self-generated sample baseline first (never skipped).
        RunRepertoireStressForFile(E2ERepoPaths.GetSamplePath("tempo_and_meter_changes.mid"), "baseline_tempo_meter");

        // Conditionally stress-test root verification MIDI files when present locally.
        string[] optionalRootFiles =
        [
            E2ERepoPaths.DearlyBelovedFileName,
            E2ERepoPaths.AliciaFileName
        ];

        foreach (string fileName in optionalRootFiles)
        {
            string fullPath = E2ERepoPaths.GetLocalVerificationFilePath(fileName);
            if (!File.Exists(fullPath))
            {
                continue;
            }

            RunRepertoireStressForFile(fullPath, Path.GetFileNameWithoutExtension(fileName));
        }
    }

    private static void RunRepertoireStressForFile(string midiPath, string tag)
    {
        Assert.True(File.Exists(midiPath), $"Missing MIDI stress input '{midiPath}'.");

        SongImportResult importResult = new MidiFileImporter().Import(midiPath);
        Assert.True(importResult.IsSuccess, $"Import failed for '{midiPath}': {importResult.ErrorMessage}");
        SongModel song = Assert.IsType<SongModel>(importResult.Song);
        Assert.NotEmpty(song.Notes);
        Assert.NotEmpty(song.Bars);

        using var harness = new E2EAppHarness($"t4_07_{tag}");
        Assert.Equal(1, harness.ViewModel.Library.ImportFiles([midiPath]));

        using E2ERendererHost renderers = harness.CreateRenderers();

        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.SelectedViewMode =
            harness.ViewModel.Practice.AvailableViewModes.First(v => v.Mode == PracticeViewMode.SplitView);
        renderers.SyncFromViewModel();

        QuantizedScore? score = harness.ViewModel.Practice.CurrentQuantizedScore;
        Assert.NotNull(score);
        Assert.Equal(QuantizationGrid.Sixteenth, score!.Grid);
        Assert.Equal(song.Bars.Count, score.Measures.Count);
        Assert.True(score.TotalNoteheadCount > 0);

        // Run Listen mode across opening section (up to 6 seconds) in SplitView without crashing or leaking
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        double maxSampleMs = Math.Min(6000.0, song.DurationMs);
        for (double elapsed = 0.0; elapsed < maxSampleMs; elapsed += 500.0)
        {
            harness.StepAndPump(500.0);
        }

        using (SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(
                   (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
                   1240,
                   260))
        using (SKBitmap fallingFrame = HeadlessUiProbe.CaptureRendererFrame(
                   renderers.FallingNotes.DrawFrame,
                   1240,
                   300))
        {
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(fallingFrame));
        }

        // Also switch to PlayAlong and finish gracefully cleanly
        harness.ViewModel.Practice.SelectedMode = PracticeMode.PlayAlong;
        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.StepAndPump(200.0);
        Assert.False(harness.ViewModel.ShouldContinueRendering());
    }
}
