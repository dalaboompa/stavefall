using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class TouchAndPenGestureRendererTests
{
    [Fact]
    public void TopTimelineRenderer_TouchAndPenTapMoveHold_DistinguishesSeekFromLoopAndCleansOnCaptureLoss()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        int timerStarts = 0, timerStops = 0;
        using var timeline = new TopTimelineRenderer(
            onInvalidate: null,
            onStartHoldTimer: () => timerStarts++,
            onStopHoldTimer: () => timerStops++);
        timeline.SetEngine(engine);

        var seeks = new List<double>();
        var loops = new List<(int Start, int End)>();
        timeline.SeekRequested += seeks.Add;
        timeline.LoopRangeSelected += (s, e) => loops.Add((s, e));

        // 1. Short touch/pen tap -> seeks on release
        Assert.True(timeline.HandlePointerPressed(10u, 200, 20, 800, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.Equal(1, timerStarts);
        Assert.True(timeline.HandlePointerReleased(10u, 200, 800, isTouchOrPen: true));
        Assert.Single(seeks);
        Assert.Empty(loops);

        // 2. Touch/pen drag past move slop -> switches to seek immediately and stops hold timer
        seeks.Clear();
        Assert.True(timeline.HandlePointerPressed(11u, 100, 20, 800, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.True(timeline.HandlePointerMoved(11u, 140, 20, 800, isTouchOrPen: true));
        Assert.Single(seeks);
        Assert.True(timeline.HandlePointerReleased(11u, 140, 800, isTouchOrPen: true));
        Assert.Empty(loops);

        // 3. Touch/pen press + hold timer elapse -> promotes to loop selection and emits LoopRangeSelected on release
        seeks.Clear();
        Assert.True(timeline.HandlePointerPressed(12u, 120, 20, 800, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        timeline.HandleTouchHoldElapsed(800);
        Assert.True(timeline.HandlePointerMoved(12u, 600, 20, 800, isTouchOrPen: true));
        Assert.True(timeline.HandlePointerReleased(12u, 600, 800, isTouchOrPen: true));
        Assert.Empty(seeks);
        Assert.Single(loops);
        Assert.True(loops[0].Start < loops[0].End);

        // 4. Secondary touch finger ignored while primary touch active, and capture loss clears cleanly
        Assert.True(timeline.HandlePointerPressed(13u, 100, 20, 800, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        Assert.False(timeline.HandlePointerPressed(14u, 300, 20, 800, isTouchOrPen: true, isLeftPressed: false, isRightPressed: false, isShiftDown: false));
        timeline.HandlePointerCaptureLost();
        Assert.False(timeline.HandlePointerReleased(13u, 100, 800, isTouchOrPen: true));
        Assert.True(timerStops >= 3);
    }

    [Fact]
    public void FallingNotesRenderer_MultiTouchAndPenGlissando_ZeroAllocDrawFrameAndCleanRelease()
    {
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        var events = new List<(int Pitch, bool IsPressed)>();
        falling.PianoKeyTouched += (p, pressed) => events.Add((p, pressed));

        using var surface = SKSurface.Create(new SKImageInfo(1280, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        falling.DrawFrame(surface.Canvas, 1280f, 480f);

        // Touch/Pen press near bottom keyboard band
        Assert.True(falling.HandlePointerPressed(1u, 600, 450, 1280, 480, isTouchOrPen: true, isPrimaryButtonPressed: false));
        Assert.True(falling.HandlePointerPressed(2u, 700, 450, 1280, 480, isTouchOrPen: true, isPrimaryButtonPressed: false));
        Assert.Equal(2, falling.GetTouchStateForTest().ActiveTouchSlots);

        // Glissando finger 1 across keys
        Assert.True(falling.HandlePointerMoved(1u, 640, 450, 1280, 480));
        Assert.Contains(events, e => !e.IsPressed);

        // Zero-alloc steady-state frame while keys held
        falling.DrawFrame(surface.Canvas, 1280f, 480f);
        long before = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(surface.Canvas, 1280f, 480f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        Assert.True(falling.HandlePointerReleased(1u));
        Assert.True(falling.HandlePointerCaptureLost(2u));
        Assert.Equal((0, 0), falling.GetTouchStateForTest());
    }

    [Fact]
    public void SheetMusicRenderer_TouchPenPanAndPinchZoom_ZeroRebuildsAndZeroAllocDrawFrame()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);

        int layoutsBefore = sheet.LayoutRebuildCountForTest;
        int chunksBefore = sheet.ChunkCacheRebuildCountForTest;

        // 1-finger horizontal pan
        Assert.True(sheet.HandlePointerPressed(1, 500, 180, isTouchOrPen: true, isLeftPressed: false));
        Assert.True(sheet.HandlePointerMoved(1, 380, 180));
        Assert.True(sheet.ManualScrollOffsetXForTest > 10f);

        // 2-finger pinch-out zoom
        Assert.True(sheet.HandlePointerPressed(2, 600, 180, isTouchOrPen: true, isLeftPressed: false));
        Assert.True(sheet.HandlePointerMoved(2, 750, 180));
        Assert.True(sheet.UserZoomForTest > 1.05f);

        Assert.True(sheet.HandlePointerReleased(1));
        Assert.True(sheet.HandlePointerReleased(2));

        // Zero rebuilds and zero steady-state allocations after pan + zoom
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        Assert.Equal(layoutsBefore, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunksBefore, sheet.ChunkCacheRebuildCountForTest);

        // Ctrl+Wheel zoom and ResetUserPan
        float zoomBeforeWheel = sheet.UserZoomForTest;
        Assert.True(sheet.HandlePointerWheel(0.0, 1.0, isCtrlDown: true, isShiftDown: false));
        Assert.True(sheet.UserZoomForTest >= zoomBeforeWheel);
        sheet.ResetUserPan();
        Assert.Equal(0f, sheet.ManualScrollOffsetXForTest);
    }
}
