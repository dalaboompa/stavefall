using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaCUiBoundaryTests
{
    [AvaloniaFact]
    public void T2_C_04_BoundaryPitchesA0AndC8RenderCleanly_OutOfRangePitches12And120SkippedSafely()
    {
        using var harness = new E2EAppHarness("t2_c_04");
        harness.ImportFixture("out_of_range_pitches.mid", MidiFixtureBuilder.BuildOutOfRangePitchMidi());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;

            Rect a0Rect = HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas, window, HeadlessUiProbe.GetWhiteKeyIndexForPitch(21));
            Rect c8Rect = HeadlessUiProbe.GetWhiteKeyRect(fallingCanvas, window, HeadlessUiProbe.GetWhiteKeyIndexForPitch(108));
            Rect fullRect = HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window);

            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(100.0);

            using WriteableBitmap songOnlyFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(songOnlyFrame, fullRect));

            // Emit boundary 88-key notes (A0=21, C8=108) alongside out-of-range pitches (12, 120)
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 12, 90, MidiEventKind.NoteOn));
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 21, 90, MidiEventKind.NoteOn));
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 108, 90, MidiEventKind.NoteOn));
            harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 120, 90, MidiEventKind.NoteOn));
            harness.StepAndPump();

            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[21]);
            Assert.True(harness.Engine.Snapshot.ActiveInputKeys[108]);

            using WriteableBitmap boundaryKeysFrame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(songOnlyFrame, boundaryKeysFrame, a0Rect) > 5);
            Assert.True(HeadlessUiProbe.CountDifferingPixels(songOnlyFrame, boundaryKeysFrame, c8Rect) > 5);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_C_05_ZeroTickStaccatoBlockMinHeightAndFallSpeedClamping_RenderSafely()
    {
        using var harness = new E2EAppHarness("t2_c_05");
        harness.ImportFixture("zero_tick_staccato.mid", MidiFixtureBuilder.BuildNoteOnVelZeroAndZeroTickStaccatoWithoutMeta());
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.CountInEnabled = false;
        harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;

        MainWindow window = harness.CreateWindow();
        try
        {
            var fallingCanvas = window.FindControl<UserControl>("PracticeWorkspace")!
                .FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            Rect upperRect = HeadlessUiProbe.GetUpperFallingAreaRect(fallingCanvas, window);

            // Clamping checks on FallingNotesControl directly
            fallingCanvas.FallSpeed = 0.01;
            Assert.Equal(FallingNotesControl.MinFallSpeed, fallingCanvas.FallSpeed);
            fallingCanvas.FallSpeed = 10.0;
            Assert.Equal(FallingNotesControl.MaxFallSpeed, fallingCanvas.FallSpeed);
            fallingCanvas.FallSpeed = double.NaN;
            Assert.Equal(1.0, fallingCanvas.FallSpeed);
            fallingCanvas.FallSpeed = double.PositiveInfinity;
            Assert.Equal(1.0, fallingCanvas.FallSpeed);

            // Clamping checks through PracticeViewModel -> Settings -> Control
            harness.ViewModel.Practice.FallSpeed = 0.05;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FallingNotesControl.MinFallSpeed, harness.ViewModel.Practice.FallSpeed);
            Assert.Equal(FallingNotesControl.MinFallSpeed, fallingCanvas.FallSpeed);

            harness.ViewModel.Practice.FallSpeed = 9.0;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(FallingNotesControl.MaxFallSpeed, harness.ViewModel.Practice.FallSpeed);
            Assert.Equal(FallingNotesControl.MaxFallSpeed, fallingCanvas.FallSpeed);

            // Zero-tick staccato note at tick 0 renders with minimum visible block height
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
            harness.StepAndPump(10.0);

            using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);
            Assert.True(HeadlessUiProbe.HasNonUniformPixels(frame, upperRect));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void T2_C_06_TimelineOutOfBoundsDragAndInvertedShiftDrag_ClampSeekAndNormalizeLoop()
    {
        using var harness = new E2EAppHarness("t2_c_06");
        harness.ViewModel.NavigateToPractice();

        MainWindow window = harness.CreateWindow();
        try
        {
            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var timeline = practiceView.FindControl<TopTimelineControl>("TimelineControl")!;
            var playPauseBtn = practiceView.FindControl<Button>("PlayPauseButton")!;
            var restartBtn = practiceView.FindControl<Button>("RestartButton")!;
            var stopBtn = practiceView.FindControl<Button>("StopButton")!;

            // 1. No-song loaded safety: timeline drags & transport buttons do not throw
            Assert.False(harness.ViewModel.Practice.HasLoadedSong);
            HeadlessUiProbe.ClickTimelineSeek(window, timeline, 0.5);
            HeadlessUiProbe.DragTimelineLoop(window, timeline, 0.2, 0.8);
            playPauseBtn.Command!.Execute(playPauseBtn.CommandParameter);
            restartBtn.Command!.Execute(restartBtn.CommandParameter);
            stopBtn.Command!.Execute(stopBtn.CommandParameter);
            Assert.Equal(PracticeState.Stopped, harness.Engine.Snapshot.State);

            // 2. Load multi-bar song and test out-of-bounds drag clamping
            harness.ImportSample("simple_two_hands.mid");
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            double durationMs = harness.Engine.CurrentSong!.DurationMs;
            Assert.True(durationMs > 0);

            // Drag left past x < 0 -> clamps to 0 ms
            HeadlessUiProbe.DragTimelineSeek(window, timeline, 0.4, -0.5);
            Assert.Equal(0.0, harness.Engine.Snapshot.CurrentSongMs, 1.0);

            // Drag right past x > Width -> clamps to <= DurationMs
            HeadlessUiProbe.DragTimelineSeek(window, timeline, 0.5, 1.6);
            Assert.InRange(harness.Engine.Snapshot.CurrentSongMs, durationMs - 25.0, durationMs);

            // Inverted right-to-left Shift+drag normalizes startBar <= endBar
            HeadlessUiProbe.DragTimelineLoop(window, timeline, 0.90, 0.15, useRightButton: false);
            Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
            Assert.True(harness.Engine.Loop.StartBar >= 1);
            Assert.True(harness.Engine.Loop.EndBar >= harness.Engine.Loop.StartBar);
            Assert.True(harness.Engine.Loop.EndBar <= harness.Engine.CurrentSong.Bars.Count);

            // Right-button inverted drag also works and normalizes
            harness.ViewModel.Practice.ClearLoopCommand.Execute(null);
            Assert.False(harness.ViewModel.Practice.IsLoopEnabled);
            HeadlessUiProbe.DragTimelineLoop(window, timeline, 0.80, 0.25, useRightButton: true);
            Assert.True(harness.ViewModel.Practice.IsLoopEnabled);
            Assert.True(harness.Engine.Loop.StartBar <= harness.Engine.Loop.EndBar);
        }
        finally
        {
            window.Close();
        }
    }
}
