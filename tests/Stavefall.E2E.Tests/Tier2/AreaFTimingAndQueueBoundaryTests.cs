using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Stavefall.App;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaFTimingAndQueueBoundaryTests
{
    [Fact]
    public async Task T2_F_01_MidiInputQueue_HighRate5000EventBurstOverflowBoundsAndZeroAllocDrain()
    {
        const int maxCapacity = 512;
        const int producerCount = 4;
        const int eventsPerProducer = 1250; // 5,000 total events
        const int totalEvents = producerCount * eventsPerProducer;

        var queue = new MidiInputQueue(maxCapacity: maxCapacity);

        Task[] producers = new Task[producerCount];
        for (int p = 0; p < producerCount; p++)
        {
            int producerId = p;
            producers[p] = Task.Run(() =>
            {
                for (int i = 0; i < eventsPerProducer; i++)
                {
                    byte note = (byte)(21 + ((producerId * 17 + i) % 88));
                    byte velocity = (byte)(1 + (i % 127));
                    queue.Enqueue(new MidiInputEvent(
                        TimestampTicks: producerId * 100_000L + i,
                        Status: 0x90,
                        Data1: note,
                        Data2: velocity,
                        Kind: MidiEventKind.NoteOn));
                }
            });
        }

        await Task.WhenAll(producers);

        Assert.InRange(queue.Count, 1, maxCapacity);
        Assert.True(queue.DroppedCount >= totalEvents - maxCapacity);
        Assert.Equal(totalEvents, queue.Count + queue.DroppedCount);

        // Pre-sized destination buffer reused across warm-up + steady-state DrainTo must allocate zero bytes.
        var destination = new List<MidiInputEvent>(maxCapacity);

        // Warm up JIT/capacity paths once.
        queue.Enqueue(new MidiInputEvent(999_999, 0x90, 60, 100, MidiEventKind.NoteOn));
        int warmupDrained = queue.DrainTo(destination, maxEvents: 16);
        Assert.Equal(16, warmupDrained);
        destination.Clear();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        int steadyDrained = queue.DrainTo(destination, maxEvents: maxCapacity);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.True(steadyDrained > 0);
        Assert.Equal(steadyDrained, destination.Count);
        Assert.Equal(0L, allocAfter - allocBefore);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void T2_F_02_PracticeEngine_OutOfOrder1000EventBurst_SortsChronologicallyAndRemainsConsistent()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock(initialTicks: 2_000_000L);
        var queue = new MidiInputQueue(maxCapacity: 2048);
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);
        engine.LoadSong(song);

        // Build 1,000 events with strictly increasing chronological timestamps.
        // Key 60 ends ON, Key 64 ends OFF, Sustain (CC 64) ends PRESSED (127).
        var chronological = new List<MidiInputEvent>(1000);
        for (int i = 0; i < 996; i++)
        {
            long ts = 1000L + i * 10L;
            byte pitch = (byte)(21 + (i % 80));
            bool isOn = (i % 2) == 0;
            chronological.Add(new MidiInputEvent(
                ts,
                (byte)(isOn ? 0x90 : 0x80),
                pitch,
                (byte)(isOn ? 80 : 0),
                isOn ? MidiEventKind.NoteOn : MidiEventKind.NoteOff));
        }

        // Deterministic final events at highest timestamps:
        chronological.Add(new MidiInputEvent(1_000_000L, 0x90, 64, 90, MidiEventKind.NoteOn));
        chronological.Add(new MidiInputEvent(1_000_100L, 0x80, 64, 0, MidiEventKind.NoteOff));
        chronological.Add(new MidiInputEvent(1_000_200L, 0x90, 60, 90, MidiEventKind.NoteOn));
        chronological.Add(new MidiInputEvent(1_000_300L, 0xB0, 64, 127, MidiEventKind.ControlChange));
        Assert.Equal(1000, chronological.Count);

        // Shuffle enqueue order deterministically so events arrive out-of-order.
        var shuffled = new List<MidiInputEvent>(chronological);
        var rng = new Random(42);
        for (int i = shuffled.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        foreach (MidiInputEvent evt in shuffled)
        {
            queue.Enqueue(evt);
        }

        Assert.Equal(0, queue.DroppedCount);
        Assert.Equal(1000, queue.Count);

        engine.Update(clock.NowTicks);

        Assert.True(queue.IsEmpty);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.False(engine.Snapshot.ActiveInputKeys[64]);
        Assert.True(engine.Snapshot.IsSustainPressed);
    }

    [Fact]
    public void T2_F_03_PracticeEngine_HighRateDenseMidiPlusMetronomeBurst_ZeroAllocSteadyStateAndCleanStop()
    {
        // Build a dense fixture with 80 overlapping notes across 2 beats (> 64 simultaneous voices).
        var trackEvents = new List<(long DeltaTicks, byte[] EventBytes)>
        {
            (0, MidiFixtureBuilder.SetTempo(500_000)),
            (0, MidiFixtureBuilder.TimeSignature(4, 2))
        };

        for (int i = 0; i < 80; i++)
        {
            int pitch = 24 + i;
            trackEvents.Add((i == 0 ? 0 : 10, MidiFixtureBuilder.NoteOn(0, pitch, 95)));
        }

        trackEvents.Add((1120, MidiFixtureBuilder.NoteOff(0, 24)));
        for (int i = 1; i < 80; i++)
        {
            trackEvents.Add((0, MidiFixtureBuilder.NoteOff(0, 24 + i)));
        }

        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(trackEvents.ToArray()));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Dense Chord Burst");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(80, song.Notes.Count);

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        // Pre-size MockMidiOutput internal buffers so test double does not allocate during measurement.
        for (int i = 0; i < 256; i++)
        {
            output.SendNoteOn(0, 60, 80);
            output.SendNoteOff(0, 60);
        }
        output.ClearRecorded();

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.SetMetronomeEnabled(true);

        engine.Play();
        engine.Update(clock.NowTicks); // warmup JIT and first note + beat 1

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int step = 0; step < 30; step++)
        {
            clock.AdvanceMs(30.0); // 900 ms total across all 80 overlapping notes + beat 2
            engine.Update(clock.NowTicks);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, allocAfter - allocBefore);
        Assert.True(output.NoteOns.Count > 64);

        int allNotesOffBeforeStop = output.AllNotesOffCount;
        engine.Stop();
        Assert.True(output.AllNotesOffCount > allNotesOffBeforeStop);
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        for (int key = 0; key < PracticeRenderSnapshot.MidiKeyCount; key++)
        {
            Assert.False(engine.Snapshot.ActivePlaybackKeys[key]);
        }
    }

    [Fact]
    public async Task T2_F_04_MidiInputQueueAndPracticeEngine_ConcurrentMultiProducerSingleConsumer_NoDataLossOrExceptions()
    {
        // Song with 1 note on pitch 21 at 60 seconds; producers send NoteOn on pitch 108 at tick=0
        // so every single drained NoteOn deterministically increments WrongNoteCount by 1.
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (57600, MidiFixtureBuilder.NoteOn(0, 21, 90)),
                (480, MidiFixtureBuilder.NoteOff(0, 21))));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Long Concurrent Target");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        const int producerCount = 4;
        const int eventsPerProducer = 400;
        const int totalEvents = producerCount * eventsPerProducer;

        var clock = new FakePracticeClock(initialTicks: 10_000L);
        var queue = new MidiInputQueue(maxCapacity: 4096);
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(clock.NowTicks);

        using var producersDone = new ManualResetEventSlim(false);
        Task[] producers = new Task[producerCount];
        for (int p = 0; p < producerCount; p++)
        {
            int producerId = p;
            producers[p] = Task.Run(() =>
            {
                for (int i = 0; i < eventsPerProducer; i++)
                {
                    long ts = clock.NowTicks;
                    byte pitch = (byte)(100 + (producerId % 8)); // 100..103 (all unmatched vs note 21 @ 60s)
                    queue.Enqueue(new MidiInputEvent(ts, 0x90, pitch, 80, MidiEventKind.NoteOn));
                }
            });
        }

        Task consumer = Task.Run(() =>
        {
            while (!producersDone.IsSet || !queue.IsEmpty)
            {
                engine.Update(clock.NowTicks);
                Thread.Yield();
            }

            engine.Update(clock.NowTicks);
        });

        await Task.WhenAll(producers);
        producersDone.Set();
        await consumer;

        Assert.Equal(0, queue.DroppedCount);
        Assert.True(queue.IsEmpty);
        Assert.Equal(totalEvents, engine.Snapshot.WrongNoteCount);
    }

    [Fact]
    public async Task T2_F_05_RunHistoryStore_ConcurrentRecordAndReadStress_NoTmpLeaksOrCorruption()
    {
        using var temp = new IsolatedTempDir("t2_f_05");
        var store = new RunHistoryStore(temp.RootPath);

        const int writerCount = 4;
        const int runsPerWriter = 15;
        const int totalRuns = writerCount * runsPerWriter;

        Task[] writers = new Task[writerCount];
        for (int w = 0; w < writerCount; w++)
        {
            int writerId = w;
            writers[w] = Task.Run(() =>
            {
                for (int i = 0; i < runsPerWriter; i++)
                {
                    var run = new PracticeRunResult(
                        Id: $"w{writerId}_r{i}",
                        SongId: $"song-{writerId % 2}",
                        SongTitle: $"Song {writerId % 2}",
                        CompletedUtc: new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc).AddSeconds(writerId * 100 + i),
                        Mode: PracticeMode.PlayAlong,
                        Hand: PracticeHand.Both,
                        IsLoop: false,
                        LoopStartBar: null,
                        LoopEndBar: null,
                        TempoPercent: 100,
                        AccuracyPercent: 80.0 + (i % 20),
                        TotalExpectedNotes: 10,
                        PerfectCount: 8,
                        GoodCount: 2,
                        OkCount: 0,
                        MissCount: 0,
                        WrongNoteCount: 0,
                        MaxCombo: 10,
                        BarMistakeCounts: new Dictionary<int, int>());
                    store.RecordRun(run);
                }
            });
        }

        Task reader = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                _ = store.GetAll();
                _ = store.GetBySong("song-0");
                _ = store.GetBestScoreForSong("song-1");
                Thread.Yield();
            }
        });

        await Task.WhenAll([.. writers, reader]);

        Assert.Empty(Directory.GetFiles(temp.RootPath, "*.tmp"));
        Assert.Empty(Directory.GetFiles(temp.RootPath, "*.corrupt.*.bak"));

        IReadOnlyList<PracticeRunResult> all = store.GetAll();
        Assert.Equal(totalRuns, all.Count);

        var reloaded = new RunHistoryStore(temp.RootPath);
        Assert.Equal(totalRuns, reloaded.GetAll().Count);
        Assert.Equal(totalRuns / 2, reloaded.GetBySong("song-0").Count);
        Assert.Equal(totalRuns / 2, reloaded.GetBySong("song-1").Count);
    }

    [AvaloniaFact]
    public void T2_F_06_SkiaHeadlessFramesAndStepFrame_ZeroAllocUpdateIdleStopAndLeakFreeEmptyDenseRender()
    {
        using var harness = new E2EAppHarness("t2_f_06");
        MainWindow window = harness.CreateWindow();
        try
        {
            // Switch to SplitView so SheetMusicCanvas + FallingNotesCanvas + TimelineControl all render together
            harness.ViewModel.NavigateToPractice();
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var practiceView = window.FindControl<UserControl>("PracticeWorkspace")!;
            var sheetCanvas = practiceView.FindControl<SheetMusicControl>("SheetMusicCanvas")!;
            var fallingCanvas = practiceView.FindControl<FallingNotesControl>("FallingNotesCanvas")!;
            var timeline = practiceView.FindControl<TopTimelineControl>("TimelineControl")!;

            // Phase 1: Empty SplitView warm-up, 0-alloc StepFrame, and idle frame-stop
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            Assert.False(harness.ViewModel.ShouldContinueRendering());

            long emptyAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            }
            long emptyAllocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, emptyAllocAfter - emptyAllocBefore);

            using (WriteableBitmap emptyFrame = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(
                    emptyFrame,
                    HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window)));
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(
                    emptyFrame,
                    HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window)));
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(
                    emptyFrame,
                    HeadlessUiProbe.GetControlRectInWindow(timeline, window)));
            }

            // Phase 2: Dense 80-note chord burst in SplitView
            harness.ImportFixture("dense_burst_80.mid", MidiFixtureBuilder.BuildDenseChordBurstMidi(80));
            harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
            harness.ViewModel.Practice.CountInEnabled = false;
            harness.ViewModel.Practice.SelectedMode = PracticeMode.Listen;
            harness.ViewModel.Practice.SelectedViewMode =
                harness.ViewModel.Practice.AvailableViewModes.First(m => m.Mode == PracticeViewMode.SplitView);
            harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);

            // Warm up JIT + HUD caches + Skia resources across initial frames
            harness.StepAndPump(50.0);
            using (WriteableBitmap warmDense = HeadlessUiProbe.CaptureFrame(window))
            {
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(
                    warmDense,
                    HeadlessUiProbe.GetControlRectInWindow(sheetCanvas, window)));
                Assert.True(HeadlessUiProbe.HasNonUniformPixels(
                    warmDense,
                    HeadlessUiProbe.GetControlRectInWindow(fallingCanvas, window)));
            }

            // Steady-state StepFrame + SyncFromSnapshot within the same second/bar allocates 0 managed bytes
            long denseStepAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 15; i++)
            {
                harness.Clock.AdvanceMs(2.0);
                harness.ViewModel.StepFrame(harness.Clock.NowTicks);
            }
            long denseStepAllocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, denseStepAllocAfter - denseStepAllocBefore);

            // Repeated headless Skia SplitView frames do not leak managed memory
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memBefore = GC.GetTotalMemory(forceFullCollection: true);

            for (int frameIdx = 0; frameIdx < 30; frameIdx++)
            {
                harness.StepAndPump(15.0);
                using WriteableBitmap frame = HeadlessUiProbe.CaptureFrame(window);
                Assert.Equal(1280, frame.PixelSize.Width);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memAfter = GC.GetTotalMemory(forceFullCollection: true);
            long memDelta = memAfter - memBefore;
            Assert.True(memDelta < 2 * 1024 * 1024, $"Expected bounded zero-leak heap delta across 30 SplitView frames, got {memDelta} bytes.");

            // Stopping playback returns ShouldContinueRendering to false once active keys/flashes settle
            harness.ViewModel.Practice.StopCommand.Execute(null);
            harness.StepAndPump(500.0);
            Assert.False(harness.ViewModel.ShouldContinueRendering());
        }
        finally
        {
            window.Close();
        }
    }
}
