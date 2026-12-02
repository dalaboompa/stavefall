using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class FallingNotesThreadSafetyTests
{
    [AvaloniaFact]
    public async Task FallingNotesControl_ConcurrentTouchAndPropertyMutationsWithRenderThreadDrawFrame_RemainConsistent()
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

        using var control = new FallingNotesControl
        {
            Width = 1280,
            Height = 520,
            ShowNoteNames = true,
            IsDarkTheme = false
        };
        control.Measure(new Size(1280, 520));
        control.Arrange(new Rect(0, 0, 1280, 520));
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

        // Hammer UI-side touch slots, layout flags, and visual properties while renderTask calls DrawFrame concurrently.
        for (int i = 0; i < 200; i++)
        {
            int pitchA = FallingNotesControl.MinPianoPitch + (i % 88);
            int pitchB = FallingNotesControl.MinPianoPitch + ((i * 7 + 12) % 88);

            control.AssignTouchSlot(pointerId: 1, pitch: pitchA);
            control.AssignTouchSlot(pointerId: 2, pitch: pitchB);
            control.AssignTouchSlot(pointerId: 1, pitch: FallingNotesControl.MinPianoPitch + ((i + 3) % 88));

            _ = control.HitTestPianoKey(new Point(200 + (i % 800), 460));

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
                control.ReleaseTouchSlot(pointerId: 1);
                control.ReleaseTouchSlot(pointerId: 2);
            }
            else if (i % 11 == 0)
            {
                control.ReleaseAllTouchKeys();
            }

            if (i == 100)
            {
                // Ensure render thread gets plenty of overlap before finishing.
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

        // Dispose must clean up cleanly and remain idempotent.
        control.Dispose();
        control.Dispose();
    }

    [AvaloniaFact]
    public void FallingNotesControl_ReleaseAllTouchKeys_SpansBothBitmaskHalvesAndHandlesReentrancy()
    {
        using var control = new FallingNotesControl();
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

        control.AssignTouchSlot(pointerId: 10, pitch: 21);  // A0 (low mask)
        control.AssignTouchSlot(pointerId: 11, pitch: 60);  // C4 (low mask)
        control.AssignTouchSlot(pointerId: 12, pitch: 64);  // E4 (high mask boundary)
        control.AssignTouchSlot(pointerId: 13, pitch: 108); // C8 (high mask)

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

    [AvaloniaFact]
    public void MainWindow_RapidModalOpenCloseCycles_CoalesceDeferredCompactionIntoSinglePass()
    {
        string scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_modal_gc",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratchDir);

        try
        {
            var clock = new FakePracticeClock();
            var settingsStore = new SettingsStore(Path.Combine(scratchDir, "Settings"));
            var libraryService = new LibraryService(Path.Combine(scratchDir, "Library"));
            var runHistoryStore = new RunHistoryStore(Path.Combine(scratchDir, "History"), libraryService);
            using var deviceManager = new MidiDeviceManager(
                new FakeMidiInput(),
                new FakeMidiOutput(),
                settingsStore,
                enableBackgroundPolling: false);

            var vm = new MainViewModel(
                libraryService,
                settingsStore,
                runHistoryStore,
                deviceManager,
                engine: null,
                clock: clock,
                keyboardMapper: null,
                clickPlayer: NullMetronomeClickPlayer.Instance);

            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1280,
                Height = 720
            };

            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                int baseline = window.DeferredCompactionCount;

                // Rapid burst of modal opens and closes before background jobs execute.
                for (int i = 0; i < 4; i++)
                {
                    vm.IsHelpOverlayOpen = true;
                    vm.IsHelpOverlayOpen = false;
                }

                // Nothing should have blocked synchronously during the modal open/close burst.
                Assert.Equal(baseline, window.DeferredCompactionCount);

                // Pumping background jobs runs exactly one coalesced deferred pass for the entire burst.
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(baseline + 1, window.DeferredCompactionCount);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(scratchDir))
            {
                Directory.Delete(scratchDir, recursive: true);
            }
        }
    }
}
