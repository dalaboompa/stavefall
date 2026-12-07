using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaCUiBoundaryTests
{
    [Fact]
    public void T2_C_04_BoundaryPitchesA0AndC8RenderCleanly_OutOfRangePitches12And120SkippedSafely()
    {
        using var harness = new E2EAppHarness("t2_c_04");
        harness.ImportFixture("out_of_range_pitches.mid", MidiFixtureBuilder.BuildOutOfRangePitchMidi());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int width = 1280;
        const int height = 420;

        SKRect a0Rect = HeadlessUiProbe.GetWhiteKeyRect(renderers.FallingNotes, width, height, HeadlessUiProbe.GetWhiteKeyIndexForPitch(21));
        SKRect c8Rect = HeadlessUiProbe.GetWhiteKeyRect(renderers.FallingNotes, width, height, HeadlessUiProbe.GetWhiteKeyIndexForPitch(108));
        SKRect fullRect = SKRect.Create(0f, 0f, width, height);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(100.0);
        renderers.SyncFromViewModel();

        using SKBitmap songOnlyFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(songOnlyFrame, fullRect));

        // Emit boundary 88-key notes (A0=21, C8=108) alongside out-of-range pitches (12, 120)
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 12, 90, MidiEventKind.NoteOn));
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 21, 90, MidiEventKind.NoteOn));
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 108, 90, MidiEventKind.NoteOn));
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 120, 90, MidiEventKind.NoteOn));
        harness.StepAndPump();

        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[21]);
        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[108]);

        using SKBitmap boundaryKeysFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(songOnlyFrame, boundaryKeysFrame, a0Rect) > 5);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(songOnlyFrame, boundaryKeysFrame, c8Rect) > 5);
    }

    [Fact]
    public void T2_C_05_ZeroTickStaccatoBlockMinHeightAndFallSpeedClamping_RenderSafely()
    {
        using var harness = new E2EAppHarness("t2_c_05");
        harness.ImportFixture("zero_tick_staccato.mid", MidiFixtureBuilder.BuildNoteOnVelZeroAndZeroTickStaccatoWithoutMeta());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        using E2ERendererHost renderers = harness.CreateRenderers();
        FallingNotesRenderer falling = renderers.FallingNotes;
        const int width = 1280;
        const int height = 420;
        SKRect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(falling, width, height);

        // Clamping checks on FallingNotesRenderer directly
        falling.FallSpeed = 0.01;
        Assert.Equal(FallingNotesRenderer.MinFallSpeed, falling.FallSpeed);
        falling.FallSpeed = 10.0;
        Assert.Equal(FallingNotesRenderer.MaxFallSpeed, falling.FallSpeed);
        falling.FallSpeed = double.NaN;
        Assert.Equal(1.0, falling.FallSpeed);
        falling.FallSpeed = double.PositiveInfinity;
        Assert.Equal(1.0, falling.FallSpeed);

        // Clamping checks through PracticeViewModel -> Settings -> Renderer
        harness.ViewModel.Practice.FallSpeed = 0.05;
        renderers.SyncFromViewModel();
        Assert.Equal(FallingNotesRenderer.MinFallSpeed, harness.ViewModel.Practice.FallSpeed);
        Assert.Equal(FallingNotesRenderer.MinFallSpeed, falling.FallSpeed);

        harness.ViewModel.Practice.FallSpeed = 9.0;
        renderers.SyncFromViewModel();
        Assert.Equal(FallingNotesRenderer.MaxFallSpeed, harness.ViewModel.Practice.FallSpeed);
        Assert.Equal(FallingNotesRenderer.MaxFallSpeed, falling.FallSpeed);

        // Zero-tick staccato note at tick 0 renders with minimum visible block height
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(10.0);
        renderers.SyncFromViewModel();

        using SKBitmap frame = HeadlessUiProbe.CaptureRendererFrame(falling.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, upperRect));
    }

    [Fact]
    public void T2_C_06_TimelineOutOfBoundsDragAndInvertedShiftDrag_ClampSeekAndNormalizeLoop()
    {
        using var harness = new E2EAppHarness("t2_c_06");
        harness.ViewModel.NavigateToPractice();

        using E2ERendererHost renderers = harness.CreateRenderers();
        TopTimelineRenderer timeline = renderers.TopTimeline;
        const double width = 1200.0;

        // 1. No-song loaded safety: timeline drags & transport commands do not throw
        Assert.False(harness.ViewModel.Practice.HasLoadedSong);
        timeline.HandlePointerPressed(1u, width * 0.5, 16.0, width, isTouchOrPen: false, isLeftPressed: true, isRightPressed: false, isShiftDown: false);
        timeline.HandlePointerReleased(1u, width * 0.5, width, isTouchOrPen: false);
        TouchUiProbe.DragTimelineLoop(timeline, 2u, 0.2, 0.8, width);
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.ViewModel.Practice.RestartCommand.Execute(null);
        harness.ViewModel.Practice.StopCommand.Execute(null);
        Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);

        // 2. Load multi-bar song and test out-of-bounds drag clamping
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        renderers.SyncFromViewModel();

        double durationMs = harness.Engine.CurrentSong!.DurationMs;
        Assert.True(durationMs > 0);

        // Drag left past x < 0 -> clamps to 0 ms
        DragTimelineSeekUnclamped(timeline, 3u, 0.4, -0.5, width);
        Assert.Equal(0.0, harness.Engine.Snapshot.CurrentSongMs, 1.0);

        // Drag right past x > Width -> clamps to <= DurationMs
        DragTimelineSeekUnclamped(timeline, 4u, 0.5, 1.6, width);
        Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, durationMs - 25.0, durationMs);

        // Inverted right-to-left Shift+drag normalizes startBar <= endBar
        TouchUiProbe.DragTimelineLoop(timeline, 5u, 0.90, 0.15, width, useRightButton: false);
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.True(harness.Engine.Loop.StartBar >= 1);
        Assert.True(harness.Engine.Loop.EndBar >= harness.Engine.Loop.StartBar);
        Assert.True(harness.Engine.Loop.EndBar <= harness.Engine.CurrentSong.Bars.Count);

        // Right-button inverted drag also works and normalizes
        harness.ViewModel.Practice.ClearLoopCommand.Execute(null);
        Assert.False(harness.ViewModel.Practice.IsLoopEnabled);
        TouchUiProbe.DragTimelineLoop(timeline, 6u, 0.80, 0.25, width, useRightButton: true);
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.True(harness.Engine.Loop.StartBar <= harness.Engine.Loop.EndBar);
    }

    private static void DragTimelineSeekUnclamped(TopTimelineRenderer timeline, uint pointerId, double startNormX, double endNormX, double width)
    {
        double x0 = startNormX * width;
        double x1 = endNormX * width;
        timeline.HandlePointerPressed(pointerId, x0, 16.0, width, isTouchOrPen: false, isLeftPressed: true, isRightPressed: false, isShiftDown: false);
        timeline.HandlePointerMoved(pointerId, x1, 16.0, width, isTouchOrPen: false);
        timeline.HandlePointerReleased(pointerId, x1, width, isTouchOrPen: false);
    }
}
