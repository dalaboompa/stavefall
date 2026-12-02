using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HandsFree.App;
using HandsFree.App.Controls;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier1;

public sealed class AreaCUiPracticeScreenTests
{
    [AvaloniaFact]
    public void T1_C_01_88KeyKeyboardAlignmentLiveKeyHighlightAndSustainBadge_RendersInPracticeView()
    {
        using var harness = new E2EAppHarness("t1_c_01");
        harness.ImportSample("c_major_scale.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace");
            Assert.NotNull(practiceView);
            var fallingCanvas = practiceView!.FindControl<FallingNotesControl>("FallingNotesCanvas");
            Assert.NotNull(fallingCanvas);

            int c4WhiteIndex = HeadlessUiProbe.GetWhiteKeyIndexForPitch(60);
            Assert.Equal(23, c4WhiteIndex);
            Rect c4KeyRect = HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas!, window, c4WhiteIndex);
            Rect fullCanvasRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas!, window);

            using WriteableBitmap baselineFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(baselineFrame, fullCanvasRect));

            // Emit live MIDI NoteOn C4 (60) + Sustain CC64=127
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            harness.MockInput.EmitEvent(new MidiInputEvent(
                harness.Clock.NowTicks,
                0xB0,
                MidiInputEvent.SustainControllerNumber,
                127,
                MidiEventKind.Sustain));
            harness.StepAndPump();

            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.True(harness.Engine.Snapshot.IsSustainPressed);
            Assert.True(harness.ViewModel.Practice.IsSustainPressed);
            Assert.True(harness.ViewModel.ShouldContinueRendering());

            using WriteableBitmap activeFrame = HeadlessUiProbe.CaptureFrame(window);
            int keyColumnDiff = HeadlessUiProbe.CountDifferingPixels(baselineFrame, activeFrame, c4KeyRect);
            int totalCanvasDiff = HeadlessUiProbe.CountDifferingPixels(baselineFrame, activeFrame, fullCanvasRect);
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

            Assert.False(harness.Engine.Snapshot.ActiveInputKeys[60]);
            Assert.False(harness.Engine.Snapshot.IsSustainPressed);
            Assert.False(harness.ViewModel.Practice.IsSustainPressed);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            using WriteableBitmap releasedFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.Equal(0, HeadlessUiProbe.CountDifferingPixels(baselineFrame, releasedFrame, c4KeyRect));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_C_02_FallingNoteBlocksHandColorsNoteNamesAndFallSpeedZoom_UpdateRenderedPixels()
    {
        using var harness = new E2EAppHarness("t1_c_02");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
        harness.ViewModel.Practice.ShowNoteNames = true;
        harness.ViewModel.Practice.FallSpeed = 1.0;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(fallingCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(100.0);

            using WriteableBitmap baseFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(baseFrame, upperRect));

            // 1. Toggle note names off -> upper falling blocks & keyboard text change
            harness.ViewModel.Practice.ShowNoteNames = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(fallingCanvas.ShowNoteNames);
            using WriteableBitmap noNamesFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(baseFrame, noNamesFrame, HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window)) > 20);

            // 2. Customize hand colors -> propagates to FallingNotesControl & updates block pixels
            harness.ViewModel.Practice.ShowNoteNames = true;
            harness.ViewModel.Settings.RightHandColor = "#EF4444";
            harness.ViewModel.Settings.LeftHandColor = "#A855F7";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("#EF4444", fallingCanvas.RightHandHexColor);
            Assert.Equal("#A855F7", fallingCanvas.LeftHandHexColor);
            using WriteableBitmap customColorFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(baseFrame, customColorFrame, upperRect) > 20);

            // 3. Adjust fall speed (zoom) 0.5 vs 2.5 -> block vertical geometry/length changes
            harness.ViewModel.Practice.FallSpeed = 0.5;
            Dispatcher.UIThread.RunJobs();
            using WriteableBitmap slowZoomFrame = HeadlessUiProbe.CaptureFrame(window);

            harness.ViewModel.Practice.FallSpeed = 2.5;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2.5, fallingCanvas.FallSpeed);
            using WriteableBitmap fastZoomFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(slowZoomFrame, fastZoomFrame, upperRect) > 40);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_C_03_FallingNotesBarLinesAndBarNumbers_ScrollSynchronizedWithTempoMap()
    {
        using var harness = new E2EAppHarness("t1_c_03");
        harness.ImportSample("tempo_and_meter_changes.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(fallingCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(200.0);

            int initialBar = harness.Engine.Snapshot.CurrentBarNumber;
            string initialBarText = harness.ViewModel.Practice.BarReadout;
            using WriteableBitmap bar1Frame = HeadlessUiProbe.CaptureFrame(window);

            // Advance across tempo/meter boundary into later bars
            harness.StepAndPump(2500.0);
            int laterBar = harness.Engine.Snapshot.CurrentBarNumber;
            string laterBarText = harness.ViewModel.Practice.BarReadout;

            Assert.True(laterBar > initialBar, $"Expected bar number to advance beyond {initialBar}, got {laterBar}.");
            Assert.NotEqual(initialBarText, laterBarText);

            using WriteableBitmap laterFrame = HeadlessUiProbe.CaptureFrame(window);
            int upperDiff = HeadlessUiProbe.CountDifferingPixels(bar1Frame, laterFrame, upperRect);
            Assert.True(upperDiff > 50, $"Expected bar lines/numbers & falling blocks to scroll, got {upperDiff} differing pixels.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T1_C_04_TopTimelineClickDragSeekShiftLoopAndTransportButtons_DrivePlayback()
    {
        using var harness = new E2EAppHarness("t1_c_04");
        harness.ImportSample("simple_two_hands.mid");
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var timeline = practiceView.FindControl<TopTimelineControl>("TimelineControl")!;
            var playPauseBtn = practiceView.FindControl<Button>("PlayPauseButton")!;
            var restartBtn = practiceView.FindControl<Button>("RestartButton")!;
            var stopBtn = practiceView.FindControl<Button>("StopButton")!;

            Rect timelineRect = HeadlessUiProbe.GetControlRectInWindow(timeline, window);
            using WriteableBitmap initialTimeline = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(initialTimeline, timelineRect));

            // 1. Transport buttons: Play -> Pause -> Play -> Restart -> Stop (sends AllNotesOff)
            playPauseBtn.Command!.Execute(playPauseBtn.CommandParameter);
            harness.StepAndPump(300.0);
            Assert.True(harness.ViewModel.Practice.IsPlaying);
            Assert.True(harness.Engine.Snapshot.CurrentSongMs >= 250.0);

            restartBtn.Command!.Execute(restartBtn.CommandParameter);
            harness.StepAndPump();
            Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, 0.0, 50.0);

            int allNotesOffBeforeStop = harness.MockOutput.AllNotesOffCount;
            stopBtn.Command!.Execute(stopBtn.CommandParameter);
            harness.StepAndPump();
            Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);
            Assert.True(harness.MockOutput.AllNotesOffCount > allNotesOffBeforeStop);

            // 2. Click / drag seek on TopTimelineControl
            HeadlessUiProbe.ClickTimelineSeek(window, timeline, 0.5);
            double expectedMidMs = harness.Engine.CurrentSong!.DurationMs * 0.5;
            Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, expectedMidMs - 100.0, expectedMidMs + 100.0);

            using WriteableBitmap seekedTimeline = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(initialTimeline, seekedTimeline, timelineRect) > 5);

            // 3. Shift+drag on TopTimelineControl selects section loop
            HeadlessUiProbe.DragTimelineLoop(window, timeline, 0.15, 0.75, useRightButton: false);
            Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
            Assert.True(harness.Engine.Loop.IsEnabled);
            Assert.True(harness.Engine.Loop.StartBar >= 1);
            Assert.True(harness.Engine.Loop.EndBar >= harness.Engine.Loop.StartBar);

            using WriteableBitmap loopedTimeline = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(seekedTimeline, loopedTimeline, timelineRect) > 10);
        }
        finally
        {
            window.Close();
        }
    }
}
