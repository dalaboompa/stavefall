using SkiaSharp;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaCUiPracticeScreenTests
{
    [Fact]
    public void T1_C_01_88KeyKeyboardAlignmentLiveKeyHighlightAndSustainBadge_RendersInPracticeView()
    {
        using var harness = new E2EAppHarness("t1_c_01");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        using E2ERendererHost renderers = harness.CreateRenderers();

        const int width = 1280;
        const int height = 560;
        int c4WhiteIndex = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
        Assert.Equal(23, c4WhiteIndex);
        SKRect c4KeyRect = HeadlessUiProbe.GetWhiteKeyRect(renderers.FallingNotes, width, height, c4WhiteIndex);

        using SKBitmap baselineFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(baselineFrame));

        // Emit live MIDI NoteOn C4 (60) + Sustain CC64=127
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        harness.MockInput.EmitEvent(new MidiInputEvent(
            harness.Clock.NowTicks,
            0xB0,
            MidiInputEvent.SustainControllerNumber,
            127,
            MidiEventKind.Sustain));
        harness.StepAndPump();
        renderers.SyncFromViewModel();

        Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(harness.Engine.Snapshot.IsSustainPressed);
        Assert.True(harness.ViewModel.Practice.IsSustainPressed);
        Assert.True(harness.ViewModel.ShouldContinueRendering());

        using SKBitmap activeFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        int keyColumnDiff = HeadlessUiProbe.CountDifferingPixels(baselineFrame, activeFrame, c4KeyRect);
        int totalCanvasDiff = HeadlessUiProbe.CountDifferingPixels(baselineFrame, activeFrame);
        Assert.True(keyColumnDiff > 10, $"Expected C4 white-key highlight pixels to change, got {keyColumnDiff}.");
        Assert.True(totalCanvasDiff > keyColumnDiff, "Expected sustain badge/hit indicators to also update pixels.");

        // Release note & sustain and decay flashes -> returns to idle
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        harness.MockInput.EmitEvent(new MidiInputEvent(
            harness.Clock.NowTicks,
            0xB0,
            MidiInputEvent.SustainControllerNumber,
            0,
            MidiEventKind.Sustain));
        harness.StepAndPump(500.0);
        renderers.SyncFromViewModel();

        Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
        Assert.False(harness.Engine.Snapshot.IsSustainPressed);
        Assert.False(harness.ViewModel.Practice.IsSustainPressed);
        Assert.False(harness.ViewModel.ShouldContinueRendering());

        using SKBitmap releasedFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(baselineFrame, releasedFrame, c4KeyRect));
    }

    [Fact]
    public void T1_C_02_FallingNoteBlocksHandColorsNoteNamesAndFallSpeedZoom_UpdateRenderedPixels()
    {
        using var harness = new E2EAppHarness("t1_c_02");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.ShowNoteNames = true;
        harness.ViewModel.Practice.FallSpeed = 1.0;

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int width = 1280;
        const int height = 560;
        SKRect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(renderers.FallingNotes, width, height);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(100.0);
        renderers.SyncFromViewModel();

        using SKBitmap baseFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(baseFrame, upperRect));

        // 1. Toggle note names off -> upper falling blocks & keyboard text change
        harness.ViewModel.Practice.ShowNoteNames = false;
        renderers.SyncFromViewModel();
        Assert.False(renderers.FallingNotes.ShowNoteNames);
        using SKBitmap noNamesFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(baseFrame, noNamesFrame) > 20);

        // 2. Customize hand colors -> propagates to FallingNotesRenderer & updates block pixels
        harness.ViewModel.Practice.ShowNoteNames = true;
        harness.ViewModel.Settings.RightHandColor = "#EF4444";
        harness.ViewModel.Settings.LeftHandColor = "#A855F7";
        renderers.SyncFromViewModel();
        Assert.Equal("#EF4444", renderers.FallingNotes.RightHandHexColor);
        Assert.Equal("#A855F7", renderers.FallingNotes.LeftHandHexColor);
        using SKBitmap customColorFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(baseFrame, customColorFrame, upperRect) > 20);

        // 3. Adjust fall speed (zoom) 0.5 vs 2.5 -> block vertical geometry/length changes
        harness.ViewModel.Practice.FallSpeed = 0.5;
        renderers.SyncFromViewModel();
        using SKBitmap slowZoomFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);

        harness.ViewModel.Practice.FallSpeed = 2.5;
        renderers.SyncFromViewModel();
        Assert.Equal(2.5, renderers.FallingNotes.FallSpeed);
        using SKBitmap fastZoomFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(slowZoomFrame, fastZoomFrame, upperRect) > 40);
    }

    [Fact]
    public void T1_C_03_FallingNotesBarLinesAndBarNumbers_ScrollSynchronizedWithTempoMap()
    {
        using var harness = new E2EAppHarness("t1_c_03");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int width = 1280;
        const int height = 560;
        SKRect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(renderers.FallingNotes, width, height);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(200.0);
        renderers.SyncFromViewModel();

        int initialBar = harness.Engine.Snapshot.CurrentBarNumber;
        string initialBarText = harness.ViewModel.Practice.BarReadout;
        using SKBitmap bar1Frame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);

        harness.StepAndPump(2500.0);
        renderers.SyncFromViewModel();
        int laterBar = harness.Engine.Snapshot.CurrentBarNumber;
        string laterBarText = harness.ViewModel.Practice.BarReadout;

        Assert.True(laterBar > initialBar, $"Expected bar number to advance beyond {initialBar}, got {laterBar}.");
        Assert.NotEqual(initialBarText, laterBarText);

        using SKBitmap laterFrame = HeadlessUiProbe.CaptureRendererFrame(renderers.FallingNotes.DrawFrame, width, height);
        int upperDiff = HeadlessUiProbe.CountDifferingPixels(bar1Frame, laterFrame, upperRect);
        Assert.True(upperDiff > 50, $"Expected bar lines/numbers & falling blocks to scroll, got {upperDiff} differing pixels.");
    }

    [Fact]
    public void T1_C_04_TopTimelineClickDragSeekShiftLoopAndTransportButtons_DrivePlayback()
    {
        using var harness = new E2EAppHarness("t1_c_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.SelectedOutputMode = MidiOutputMode.PianoMidiOut;
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        using E2ERendererHost renderers = harness.CreateRenderers();
        const int timelineWidth = 1200;
        const int timelineHeight = 44;

        using SKBitmap initialTimeline = HeadlessUiProbe.CaptureRendererFrame(renderers.TopTimeline.DrawFrame, timelineWidth, timelineHeight);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(initialTimeline));

        // 1. Transport commands: Play -> Restart -> Stop (sends AllNotesOff)
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(300.0);
        Assert.True(harness.ViewModel.Practice.IsPlaying);
        Assert.True(harness.Engine.Snapshot.CurrentSongMs >= 250.0);

        harness.ViewModel.Practice.RestartCommand.Execute(null);
        harness.StepAndPump();
        Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, 0.0, 50.0);

        int allNotesOffBeforeStop = harness.MockOutput.AllNotesOffCount;
        harness.ViewModel.Practice.StopCommand.Execute(null);
        harness.StepAndPump();
        Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);
        Assert.True(harness.MockOutput.AllNotesOffCount > allNotesOffBeforeStop);

        // 2. Click / drag seek on TopTimelineRenderer
        TouchUiProbe.DragTimelineSeek(renderers.TopTimeline, pointerId: 1, startNormX: 0.5, endNormX: 0.5, timelineWidth);
        double expectedMidMs = harness.Engine.CurrentSong!.DurationMs * 0.5;
        Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, expectedMidMs - 100.0, expectedMidMs + 100.0);

        using SKBitmap seekedTimeline = HeadlessUiProbe.CaptureRendererFrame(renderers.TopTimeline.DrawFrame, timelineWidth, timelineHeight);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(initialTimeline, seekedTimeline) > 5);

        // 3. Shift+drag on TopTimelineRenderer selects section loop
        TouchUiProbe.DragTimelineLoop(renderers.TopTimeline, pointerId: 2, startNormX: 0.15, endNormX: 0.75, timelineWidth, useRightButton: false);
        Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
        Assert.True(harness.Engine.Loop.IsEnabled);
        Assert.True(harness.Engine.Loop.StartBar >= 1);
        Assert.True(harness.Engine.Loop.EndBar >= harness.Engine.Loop.StartBar);

        using SKBitmap loopedTimeline = HeadlessUiProbe.CaptureRendererFrame(renderers.TopTimeline.DrawFrame, timelineWidth, timelineHeight);
        Assert.True(HeadlessUiProbe.CountDifferingPixels(seekedTimeline, loopedTimeline) > 10);
    }
}
