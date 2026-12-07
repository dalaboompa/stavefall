using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class FallingNotesThreadSafetyTests
{
    [Fact]
    public async Task FallingNotesRenderer_ConcurrentTouchAndPropertyMutationsWithRenderThreadDrawFrame_RemainConsistent()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);

        using var control = new FallingNotesRenderer
        {
            ShowNoteNames = true,
            IsDarkTheme = false
        };
        control.SetEngine(engine);

        int keyEventsObserved = 0;
        control.PianoKeyTouched += (_, _) => Interlocked.Increment(ref keyEventsObserved);

        using var startGate = new ManualResetEventSlim(false);
        using var stopCts = new CancellationTokenSource();
        Exception? renderFailure = null;
        int renderedFrames = 0;

        Task renderTask = Task.Run(() =>
        {
            try
            {
                using var surface = SKSurface.Create(new SKImageInfo(1280, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
                Assert.NotNull(surface);
                SKCanvas canvas = surface!.Canvas;

                startGate.Wait(stopCts.Token);
                while (!stopCts.IsCancellationRequested)
                {
                    control.DrawFrame(canvas, 1280f, 520f);
                    Interlocked.Increment(ref renderedFrames);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                renderFailure = ex;
            }
        });

        startGate.Set();

        for (int i = 0; i < 200; i++)
        {
            int pitchA = FallingNotesRenderer.MinPianoPitch + (i % 88);
            int pitchB = FallingNotesRenderer.MinPianoPitch + ((i * 7 + 12) % 88);

            control.AssignTouchSlot(pointerId: 1u, pitch: pitchA);
            control.AssignTouchSlot(pointerId: 2u, pitch: pitchB);
            control.AssignTouchSlot(pointerId: 1u, pitch: FallingNotesRenderer.MinPianoPitch + ((i + 3) % 88));

            _ = control.HitTestPianoKey(200 + (i % 800), 460, 1280, 520);

            if (i % 5 == 0)
            {
                control.IsKeyboardOnly = (i % 10) == 0;
            }

            if (i % 7 == 0)
            {
                control.IsDarkTheme = !control.IsDarkTheme;
                control.ShowNoteNames = !control.ShowNoteNames;
                control.FallSpeed = 0.75 + ((i % 4) * 0.5);
                control.RightHandHexColor = (i % 14 == 0) ? "#2563EB" : "#7C3AED";
                control.LeftHandHexColor = (i % 14 == 0) ? "#16A34A" : "#0D9488";
            }

            if (i % 3 == 0)
            {
                control.ReleaseTouchSlot(pointerId: 1u);
                control.ReleaseTouchSlot(pointerId: 2u);
            }
            else if (i % 11 == 0)
            {
                control.ReleaseAllTouchKeys();
            }

            if (i == 100)
            {
                await Task.Delay(15);
            }
        }

        stopCts.Cancel();
        await renderTask;

        Assert.Null(renderFailure);
        Assert.True(Volatile.Read(ref renderedFrames) > 0, "Expected render thread to execute DrawFrame concurrently.");
        Assert.True(Volatile.Read(ref keyEventsObserved) > 0);

        control.ReleaseAllTouchKeys();
        (int activeTouchSlots, int totalTouchedKeys) = control.GetTouchStateForTest();
        Assert.Equal(0, activeTouchSlots);
        Assert.Equal(0, totalTouchedKeys);

        control.Dispose();
        control.Dispose();
    }

    [Fact]
    public void FallingNotesRenderer_ReleaseAllTouchKeys_SpansBothBitmaskHalvesAndHandlesReentrancy()
    {
        using var control = new FallingNotesRenderer();
        var released = new List<int>();
        bool reentered = false;

        control.PianoKeyTouched += (pitch, isPressed) =>
        {
            if (!isPressed)
            {
                released.Add(pitch);
                if (!reentered)
                {
                    reentered = true;
                    control.ReleaseAllTouchKeys();
                }
            }
        };

        control.AssignTouchSlot(pointerId: 10u, pitch: 21);  // A0 (low mask)
        control.AssignTouchSlot(pointerId: 11u, pitch: 60);  // C4 (low mask)
        control.AssignTouchSlot(pointerId: 12u, pitch: 64);  // E4 (high mask boundary)
        control.AssignTouchSlot(pointerId: 13u, pitch: 108); // C8 (high mask)

        (int activeBefore, int keysBefore) = control.GetTouchStateForTest();
        Assert.Equal(4, activeBefore);
        Assert.Equal(4, keysBefore);

        control.ReleaseAllTouchKeys();

        (int activeAfter, int keysAfter) = control.GetTouchStateForTest();
        Assert.Equal(0, activeAfter);
        Assert.Equal(0, keysAfter);
        Assert.True(reentered);
        Assert.Equal(new[] { 21, 60, 64, 108 }, released);
    }
}
