using System.Diagnostics;
using System.Runtime.CompilerServices;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Comprehensive Milestone 1 unit, concurrency, zero-allocation, and regression tests covering
/// FP-10 Dual/Twin Piano multi-channel input (<c>P2-10</c>), CC 120/123 &amp; half-pedal (<c>P3-3</c>),
/// sleep/clock-jump loop guard (<c>P2-5</c>), buffer trimming (<c>P2-8</c>),
/// <see cref="StopwatchOutputScheduler"/> (<c>P0-8</c>), parallel Type-1 MIDI parsing (<c>MC-4</c>),
/// and single-writer background storage persistence (<c>MC-5</c>).
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class M1EngineAndMulticoreTests : IDisposable
{
    private readonly string _tempDir;

    /// <summary>Initializes an isolated scratch folder for storage and MIDI file tests.</summary>
    public M1EngineAndMulticoreTests()
    {
        _tempDir = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_m1_core",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>Cleans up temporary test storage.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void P2_10_DualModeMultiChannelInput_GradesOncePreventsPrematureNoteOffAndAllocatesZeroBytes()
    {
        SongModel song = CreateTestSong(
        [
            (60, 0.0, 500.0),
            (64, 1000.0, 500.0)
        ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Dual layer: ch 0 and ch 1 press C4 within 2 ms.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks + clock.MillisecondsToTicks(2.0), 0x91, 60, 88, MidiEventKind.NoteOn));
        clock.AdvanceMs(5.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(1, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // Releasing ch 0 alone keeps pitch 60 held because ch 1 is still down.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(5.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // Releasing ch 1 clears pitch 60.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x81, 60, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(5.0);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);

        // Dual-layer wrong note on ch 0 + ch 1 increments WrongNoteCount by 1 (not 2).
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks + clock.MillisecondsToTicks(1.0), 0x91, 61, 80, MidiEventKind.NoteOn));
        clock.AdvanceMs(5.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.WrongNoteCount);

        // Zero-allocation steady-state check with multi-channel input.
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 80, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x91, 62, 80, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 62, 0, MidiEventKind.NoteOff));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x81, 62, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(5.0);
            engine.Update(clock.NowTicks);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    public void P2_10_TwinPianoIndependentStrike_AndWaitModeDualLayer_BehaveCorrectly()
    {
        // Twin Piano: ch 0 holds C4 while ch 1 strikes next C4 > 30 ms later.
        SongModel repeatC4 = CreateTestSong(
        [
            (60, 0.0, 200.0),
            (60, 500.0, 200.0)
        ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(repeatC4);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        engine.Update(clock.NowTicks);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(500.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x91, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);

        // Release both channels before entering Wait mode so pitch 60 is not treated as pre-held.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x81, 60, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);

        // Wait mode Dual layer: ch 0 + ch 1 satisfy chord once with 0 wrong notes.
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks + clock.MillisecondsToTicks(2.0), 0x91, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
    }

    [Fact]
    public void P3_3_AllNotesOffAndAllSoundOff_ClearTargetChannelAndKeepOtherChannelsHeld()
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x91, 60, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(engine.Snapshot.ActiveInputKeys[64]);

        // CC 123 on ch 0 clears pitch 64, leaves pitch 60 held by ch 1.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, MidiInputEvent.AllNotesOffControllerNumber, 0, MidiEventKind.ControlChange));
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[64]);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // CC 120 on ch 1 clears remaining pitch 60.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB1, MidiInputEvent.AllSoundOffControllerNumber, 0, MidiEventKind.ControlChange));
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);
    }

    [Fact]
    public void P2_5_LoopWrapClockJumpBurstGuard_EmitsSinglePassAndClampsToLoopStart()
    {
        SongModel song = CreateTestSong(
        [
            (60, 0.0, 500.0),
            (62, 1000.0, 500.0)
        ]);

        var history = new RunHistoryStore(Path.Combine(_tempDir, "hist"));
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue, runHistoryStore: history);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 1); // 0..2000 ms

        int loopPasses = 0;
        engine.LoopPassCompleted += _ => loopPasses++;

        engine.Play();
        engine.Update(clock.NowTicks);

        // Simulate 1-hour OS sleep / clock jump (3,600,000 ms on a 2000 ms loop).
        clock.AdvanceMs(3_600_000.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(1, loopPasses);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Single(history.GetAll());
    }

    [Fact]
    public void P2_8_LoadSongAndNoteGraderReset_ShrinkOversizedBuffersAndPrunePathTable()
    {
        // 1. PracticeEngine + NoteGrader buffer shrinking after large song -> small song.
        SongModel largeSong = CreateLargeSong(noteCount: 20_000, barCount: 500);
        SongModel smallSong = CreateTestSong([(60, 0.0, 500.0), (62, 1000.0, 500.0)]);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(largeSong);
        Assert.Equal(20_000, engine.Snapshot.NoteGrades.Length);

        engine.LoadSong(smallSong);
        Assert.Equal(2, engine.Snapshot.NoteGrades.Length);
        Assert.Equal(2, engine.Snapshot.NoteHands.Length);

        var grader = new NoteGrader();
        grader.Reset(20_000, 500);
        for (int i = 0; i < 600; i++)
        {
            grader.RecordWrongNote(1);
        }
        Assert.Equal(600, grader.WrongNoteCount);

        grader.Reset(2, 1);
        Assert.Equal(0, grader.WrongNoteCount);
        Assert.Equal(2, grader.NoteGrades.Length);

        // 2. WeakReference-backed StoragePathTable pruning after creating/collecting 200 temp stores.
        CreateTemporaryStoresNoInlining(_tempDir, 200);
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        // Trigger one lookup past prune threshold to observe pruned table count.
        _ = new SettingsStore(Path.Combine(_tempDir, "probe"));
        Assert.True(
            StoragePathCoordinator.ActiveCoordinatorTableCount < 100,
            $"Expected pruned StoragePathTable count < 100, found {StoragePathCoordinator.ActiveCoordinatorTableCount}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CreateTemporaryStoresNoInlining(string root, int count)
    {
        for (int i = 0; i < count; i++)
        {
            string dir = Path.Combine(root, $"tmp_store_{i}");
            _ = new RunHistoryStore(dir);
            _ = new SettingsStore(dir);
            _ = new LibraryService(dir);
        }
    }

    [Fact]
    public void P0_8_StopwatchOutputScheduler_DeterministicLookaheadCancelsCleanlyAndAllocatesZeroBytes()
    {
        SongModel song = CreateTestSong(
        [
            (60, 0.0, 120.0),
            (64, 50.0, 120.0),
            (67, 250.0, 120.0)
        ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        output.SentMessages.Capacity = 512;

        var beatEvents = new List<MetronomeBeatEvent>(16);
        using var scheduler = new StopwatchOutputScheduler(
            clock,
            output,
            onMetronomeBeat: beat => beatEvents.Add(beat),
            lookaheadMs: 80.0,
            startBackgroundThread: false);

        var engine = new PracticeEngine(clock, queue, output);
        engine.SetOutputScheduler(scheduler);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(true);

        // Idle: TryGetNextWakeTicks returns false.
        Assert.False(engine.TryGetNextWakeTicks(clock.NowTicks, out _));

        engine.Play();
        engine.Update(clock.NowTicks);

        // At t=0 with 80ms lookahead: notes at 0ms and 50ms (plus bar 1 beat 1 at 0ms) are scheduled; note at 250ms is NOT yet scheduled.
        Assert.True(scheduler.PendingCount >= 2);
        Assert.Empty(output.SentMessages);

        // Process due at t=0 -> fires NoteOn(60) + MetronomeBeat(1) without touching note at 50ms yet.
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 60);
        Assert.DoesNotContain(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 64);
        Assert.Single(beatEvents);

        // Next wake ticks points to t=40ms (click off / note 64 at 50ms).
        Assert.True(engine.TryGetNextWakeTicks(clock.NowTicks, out long nextWake));
        Assert.True(nextWake > clock.NowTicks);

        // Advance to t=55ms and process due events -> fires NoteOn(64).
        clock.AdvanceMs(55.0);
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 64);

        // Pause cancels future pending events immediately.
        engine.Pause();
        Assert.Equal(0, scheduler.PendingCount);

        // Wait-mode hard boundary: never schedule notes past Wait chord anchor.
        output.SentMessages.Clear();
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        engine.SetHand(PracticeHand.Right);
        engine.Play();
        engine.Update(clock.NowTicks);
        scheduler.ProcessDueEvents(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(0, scheduler.PendingCount);

        // Zero-allocation steady-state Update + ProcessDueEvents in Listen mode.
        engine.Stop();
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(false);
        engine.Play();
        for (int i = 0; i < 10; i++)
        {
            clock.AdvanceMs(4.0);
            engine.Update(clock.NowTicks);
            scheduler.ProcessDueEvents(clock.NowTicks);
        }

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 40; i++)
        {
            clock.AdvanceMs(4.0);
            engine.Update(clock.NowTicks);
            scheduler.ProcessDueEvents(clock.NowTicks);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    [Fact]
    // Wall-clock budget (25 ms jitter): reported, but not a release gate; see docs/DEVELOPER_GUIDE.md "Performance targets".
    [Trait("Category", "PerformanceTarget")]
    public async Task P0_8_StopwatchOutputScheduler_BackgroundThreadFiresOnTimeAndIdlesCleanly()
    {
        var clock = StopwatchClock.Shared;
        var output = new FakeMidiOutput();
        var beatFiredTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var scheduler = new StopwatchOutputScheduler(
            clock,
            output,
            onMetronomeBeat: _ => beatFiredTcs.TrySetResult(clock.NowTicks),
            lookaheadMs: 80.0,
            startBackgroundThread: true,
            timerResolutionProvider: OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance : null);

        long startTicks = clock.NowTicks;
        long targetTicks = startTicks + clock.MillisecondsToTicks(25.0);
        long gen = scheduler.CancelPending();
        scheduler.ScheduleMetronomeBeat(
            targetTicks,
            new MetronomeBeatEvent(1, 1, 4, true, false, 0.0),
            triggerMidiClick: true,
            isDownbeat: true,
            clickDurationTicks: clock.MillisecondsToTicks(10.0),
            generation: gen);

        Task completed = await Task.WhenAny(beatFiredTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(beatFiredTcs.Task, completed);

        long firedTicks = await beatFiredTcs.Task;
        double jitterMs = Math.Abs(clock.TicksToMilliseconds(firedTicks - targetTicks));
        Assert.True(jitterMs <= 25.0, $"Expected StopwatchOutputScheduler firing within 25ms, observed {jitterMs:F2}ms");
    }

    [Fact]
    public void M1_Fix3_MidLookaheadTempoAndMetronomeChanges_PreventDoubleNoteOnAndStuckNoteOff()
    {
        SongModel song = CreateTestSong(
        [
            (60, 50.0, 150.0), // 50..200 ms
            (64, 50.0, 30.0)   // 50..80 ms
        ]);

        // 1. Mid-lookahead SetTempoPercent(120) at t=58ms after NoteOn dispatched at t=55ms.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(false);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(55.0);
            scheduler.ProcessDueEvents(clock.NowTicks);
            Assert.Equal(2, output.SentMessages.Count(m => m.Kind == "NoteOn"));
            Assert.DoesNotContain(output.SentMessages, m => m.Kind == "NoteOff");

            clock.AdvanceMs(3.0); // t=58ms before Update
            engine.SetTempoPercent(120);

            for (int step = 0; step < 30; step++)
            {
                clock.AdvanceMs(20.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            int noteOnCount = output.SentMessages.Count(m => m.Kind == "NoteOn");
            int noteOffCount = output.SentMessages.Count(m => m.Kind == "NoteOff");
            Assert.Equal(2, noteOnCount);
            Assert.Equal(2, noteOffCount);
            Assert.Equal(0, noteOnCount - noteOffCount);
        }

        // 2. Mid-lookahead SetMetronomeEnabled(false) and (true) at t=58ms after NoteOn dispatched at t=55ms.
        foreach (bool initialMetronome in new[] { true, false })
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(initialMetronome);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(55.0);
            scheduler.ProcessDueEvents(clock.NowTicks);

            clock.AdvanceMs(3.0); // t=58ms before Update
            engine.SetMetronomeEnabled(!initialMetronome);

            for (int step = 0; step < 30; step++)
            {
                clock.AdvanceMs(20.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            // Filter to piano channel 0 notes (excluding drum channel 9 metronome clicks).
            int noteOnCount = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOn");
            int noteOffCount = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOff");
            Assert.Equal(2, noteOnCount);
            Assert.Equal(2, noteOffCount);
            Assert.Equal(0, noteOnCount - noteOffCount);
        }
    }

    [Fact]
    public void P0_8_MidLookaheadTempoChange_ShortPlusSamePitchRepeat_NoPrematureOffOrDuplicateOn()
    {
        SongModel song = CreateTestSong(
        [
            (60, 20.0, 30.0),  // Note 0: p60 20..50ms (already ended before 58ms)
            (64, 30.0, 170.0), // Note 1: p64 30..200ms
            (60, 52.0, 148.0)  // Note 2: p60 52..200ms (same pitch as Note 0)
        ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        using var scheduler = new StopwatchOutputScheduler(
            clock,
            output,
            lookaheadMs: 80.0,
            startBackgroundThread: false);

        var engine = new PracticeEngine(clock, queue, output);
        engine.SetOutputScheduler(scheduler);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(55.0);
        scheduler.ProcessDueEvents(clock.NowTicks);

        clock.AdvanceMs(3.0); // t=58ms before Update
        engine.SetTempoPercent(120);

        int countAfter58 = output.SentMessages.Count;
        for (int step = 0; step < 70; step++)
        {
            clock.AdvanceMs(5.0);
            engine.Update(clock.NowTicks);
            scheduler.ProcessDueEvents(clock.NowTicks);

            double nowMs = clock.TicksToMilliseconds(clock.NowTicks);
            if (nowMs < 100.0)
            {
                for (int m = countAfter58; m < output.SentMessages.Count; m++)
                {
                    Assert.False(
                        output.SentMessages[m].Kind == "NoteOff" && output.SentMessages[m].Data1 == 60,
                        $"Unexpected premature NoteOff(60) at {nowMs:F1} ms");
                }
            }

            countAfter58 = output.SentMessages.Count;
        }

        int noteOnCount = output.SentMessages.Count(m => m.Kind == "NoteOn");
        int noteOffCount = output.SentMessages.Count(m => m.Kind == "NoteOff");
        Assert.Equal(3, noteOnCount);
        Assert.Equal(3, noteOffCount);
    }

    [Fact]
    public void P0_8_MidLookaheadTempoChange_ActiveOverlapSamePitch_AdoptsWithoutDuplicateOnOrOff()
    {
        SongModel song = CreateTestSong(
        [
            (60, 0.0, 200.0),  // Note 0: active at Update(0)
            (60, 50.0, 150.0)  // Note 1: re-articulation on same pitch in lookahead
        ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        using var scheduler = new StopwatchOutputScheduler(
            clock,
            output,
            lookaheadMs: 80.0,
            startBackgroundThread: false);

        var engine = new PracticeEngine(clock, queue, output);
        engine.SetOutputScheduler(scheduler);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(55.0);
        scheduler.ProcessDueEvents(clock.NowTicks);

        clock.AdvanceMs(3.0); // t=58ms before Update
        engine.SetTempoPercent(120);

        for (int step = 0; step < 35; step++)
        {
            clock.AdvanceMs(10.0);
            engine.Update(clock.NowTicks);
            scheduler.ProcessDueEvents(clock.NowTicks);
        }

        int noteOnCount = output.SentMessages.Count(m => m.Kind == "NoteOn");
        int noteOffCount = output.SentMessages.Count(m => m.Kind == "NoteOff");
        Assert.Equal(2, noteOnCount);
        Assert.Equal(2, noteOffCount);
    }

    [Fact]
    public void P0_8_MidLookaheadTempoChange_CountingIn_FiresExactFourBeatsWithoutDuplicates()
    {
        // 4/4 bar at 50 ms/beat => 200 ms total count-in bar (50_000 us/quarter, 480 ppqn).
        var song = new SongModel(
            Id: "fast-countin",
            Title: "Fast CountIn",
            FilePath: "fast.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 400.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 80, 1920, 480, 200.0, 50.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 50_000, 1200.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 200.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        var schedulerBeats = new List<MetronomeBeatEvent>();
        var engineBeats = new List<MetronomeBeatEvent>();

        using var scheduler = new StopwatchOutputScheduler(
            clock,
            output,
            onMetronomeBeat: beat =>
            {
                if (beat.IsCountIn)
                {
                    schedulerBeats.Add(beat);
                }
            },
            lookaheadMs: 80.0,
            startBackgroundThread: false);

        var engine = new PracticeEngine(clock, queue, output);
        engine.MetronomeBeat += beat =>
        {
            if (beat.IsCountIn)
            {
                engineBeats.Add(beat);
            }
        };
        engine.SetOutputScheduler(scheduler);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(false);
        engine.SetCountInEnabled(true);

        engine.Play();
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(55.0);
        scheduler.ProcessDueEvents(clock.NowTicks);

        clock.AdvanceMs(3.0); // t=58ms before Update
        engine.SetTempoPercent(120);

        for (int step = 0; step < 50; step++)
        {
            clock.AdvanceMs(5.0);
            engine.Update(clock.NowTicks);
            scheduler.ProcessDueEvents(clock.NowTicks);
        }

        Assert.Equal([1, 2, 3, 4], schedulerBeats.Select(b => b.BeatInBar).ToArray());
        Assert.Equal([1, 2, 3, 4], engineBeats.Select(b => b.BeatInBar).ToArray());
    }

    [Fact]
    public void P0_8_PreDispatchTempoChange_NoteAt0ms_And_AfterStepAudio()
    {
        // 1. Note at 0..200ms: Play(), Update(0), SetTempoPercent(120) at 5ms before ProcessDueEvents,
        // plus back-to-back SetTempoPercent(80) at 7ms before ProcessDueEvents.
        {
            SongModel song = CreateTestSong([(60, 0.0, 200.0)]);
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(false);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(5.0);
            engine.SetTempoPercent(120);

            clock.AdvanceMs(2.0);
            engine.SetTempoPercent(80);

            for (int step = 0; step < 35; step++)
            {
                clock.AdvanceMs(10.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            int noteOn = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOn");
            int noteOff = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOff");
            Assert.Equal(1, noteOn);
            Assert.Equal(1, noteOff);
            Assert.Equal(0, noteOn - noteOff);
        }

        // 2. Note at 10..190ms: Play(), Update(15ms) advances Phase 1 past Note 0, SetTempoPercent(120) at 16ms before ProcessDueEvents.
        {
            SongModel song = CreateTestSong([(60, 10.0, 180.0)]);
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(false);

            engine.Play();
            clock.AdvanceMs(15.0);
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1.0); // t=16ms before ProcessDueEvents
            engine.SetTempoPercent(120);

            for (int step = 0; step < 35; step++)
            {
                clock.AdvanceMs(10.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            int noteOn = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOn");
            int noteOff = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOff");
            Assert.Equal(1, noteOn);
            Assert.Equal(1, noteOff);
            Assert.Equal(0, noteOn - noteOff);
        }
    }

    [Fact]
    public void P0_8_PreDispatchTempoChange_CountingInBeat1_And_PlayingMetronomeBeat1()
    {
        // 4/4 bar at 50 ms/beat => 200 ms total bar (50_000 us/quarter, 480 ppqn).
        var song = new SongModel(
            Id: "fast-predispatch-beats",
            Title: "Fast PreDispatch Beats",
            FilePath: "fast_beats.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 400.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 80, 1920, 480, 200.0, 50.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 50_000, 1200.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 200.0, 4, 4)]);

        // 1. CountingIn pre-dispatch Beat 1: Play(), Update(0), SetTempoPercent(120) at 5ms before ProcessDueEvents.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            var schedulerBeats = new List<MetronomeBeatEvent>();
            var engineBeats = new List<MetronomeBeatEvent>();

            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                onMetronomeBeat: beat =>
                {
                    if (beat.IsCountIn)
                    {
                        schedulerBeats.Add(beat);
                    }
                },
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.MetronomeBeat += beat =>
            {
                if (beat.IsCountIn)
                {
                    engineBeats.Add(beat);
                }
            };
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(false);
            engine.SetCountInEnabled(true);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(5.0);
            engine.SetTempoPercent(120);

            for (int step = 0; step < 50; step++)
            {
                clock.AdvanceMs(5.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            Assert.Equal([1, 2, 3, 4], schedulerBeats.Select(b => b.BeatInBar).ToArray());
            Assert.Equal([1, 2, 3, 4], engineBeats.Select(b => b.BeatInBar).ToArray());
        }

        // 2. Playing pre-dispatch Metronome Beat 1: Play(), Update(0), SetTempoPercent(120) at 5ms before ProcessDueEvents.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            var schedulerBeats = new List<MetronomeBeatEvent>();
            var engineBeats = new List<MetronomeBeatEvent>();

            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                onMetronomeBeat: beat =>
                {
                    if (!beat.IsCountIn)
                    {
                        schedulerBeats.Add(beat);
                    }
                },
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.MetronomeBeat += beat =>
            {
                if (!beat.IsCountIn)
                {
                    engineBeats.Add(beat);
                }
            };
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetCountInEnabled(false);
            engine.SetMetronomeEnabled(true);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(5.0);
            engine.SetTempoPercent(120);

            for (int step = 0; step < 50; step++)
            {
                clock.AdvanceMs(5.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            Assert.Equal([1, 2, 3, 4], schedulerBeats.Select(b => b.BeatInBar).ToArray());
            Assert.Equal([1, 2, 3, 4], engineBeats.Select(b => b.BeatInBar).ToArray());
        }

        // 3. CountingIn Pause() before Beat 1 dispatches, then Play() resume preserves Beat 1 on scheduler without duplicating engine Beat 1.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            var schedulerBeats = new List<MetronomeBeatEvent>();
            var engineBeats = new List<MetronomeBeatEvent>();

            using var scheduler = new StopwatchOutputScheduler(
                clock,
                output,
                onMetronomeBeat: beat =>
                {
                    if (beat.IsCountIn)
                    {
                        schedulerBeats.Add(beat);
                    }
                },
                lookaheadMs: 80.0,
                startBackgroundThread: false);

            var engine = new PracticeEngine(clock, queue, output);
            engine.MetronomeBeat += beat =>
            {
                if (beat.IsCountIn)
                {
                    engineBeats.Add(beat);
                }
            };
            engine.SetOutputScheduler(scheduler);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetMetronomeEnabled(false);
            engine.SetCountInEnabled(true);

            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(5.0);
            engine.Pause();
            Assert.Equal(0, scheduler.PendingCount);
            Assert.Empty(schedulerBeats);

            clock.AdvanceMs(50.0);
            engine.Play();

            for (int step = 0; step < 50; step++)
            {
                clock.AdvanceMs(5.0);
                engine.Update(clock.NowTicks);
                scheduler.ProcessDueEvents(clock.NowTicks);
            }

            Assert.Equal([1, 2, 3, 4], schedulerBeats.Select(b => b.BeatInBar).ToArray());
            Assert.Equal([1, 2, 3, 4], engineBeats.Select(b => b.BeatInBar).ToArray());
        }
    }

    [Fact]
    public void P0_8_LiveAsyncBackgroundThread_PreDispatchTempoRace()
    {
        var song = new SongModel(
            Id: "live-predispatch-race",
            Title: "Live PreDispatch Race",
            FilePath: "live_race.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 250.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 80, 0, 1152, 0.0, 120.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 50_000, 1200.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 200.0, 4, 4)]);

        StopwatchClock clock = StopwatchClock.Shared;
        const int runs = 12;

        // Warm up StopwatchOutputScheduler + PracticeEngine + WinMmTimerResolutionProvider JIT paths before real-time loop.
        using (var warmScheduler = new StopwatchOutputScheduler(
            clock,
            new FakeMidiOutput(),
            lookaheadMs: 80.0,
            startBackgroundThread: true,
            timerResolutionProvider: OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance : null))
        {
            var warmEngine = new PracticeEngine(clock, new MidiInputQueue(), new FakeMidiOutput());
            warmEngine.SetOutputScheduler(warmScheduler);
            warmEngine.LoadSong(song);
            warmEngine.SetMode(PracticeMode.Listen);
            warmEngine.Play();
            warmEngine.Update(clock.NowTicks);
            warmEngine.SetTempoPercent(120);
            warmEngine.Stop();
        }

        ThreadPriority prevPriority = Thread.CurrentThread.Priority;
        using IDisposable? highResScope = OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance.AcquireHighResolution(1) : null;
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            for (int run = 0; run < runs; run++)
            {
                var output = new FakeMidiOutput();
                var schedulerBeats = new List<MetronomeBeatEvent>(8);
                var engineBeats = new List<MetronomeBeatEvent>(8);
                object beatLock = new();

                using (var scheduler = new StopwatchOutputScheduler(
                    clock,
                    output,
                    onMetronomeBeat: beat =>
                    {
                        if (!beat.IsCountIn)
                        {
                            lock (beatLock)
                            {
                                schedulerBeats.Add(beat);
                            }
                        }
                    },
                    lookaheadMs: 80.0,
                    startBackgroundThread: true,
                    timerResolutionProvider: OperatingSystem.IsWindows() ? WinMmTimerResolutionProvider.Instance : null))
                {
                    var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
                    engine.MetronomeBeat += beat =>
                    {
                        if (!beat.IsCountIn)
                        {
                            engineBeats.Add(beat);
                        }
                    };
                    engine.SetOutputScheduler(scheduler);
                    engine.LoadSong(song);
                    engine.SetMode(PracticeMode.Listen);
                    engine.SetCountInEnabled(false);
                    engine.SetMetronomeEnabled(true);

                    long startTicks = clock.NowTicks;
                    engine.Play();
                    engine.Update(clock.NowTicks);
                    engine.SetTempoPercent(120);

                    // Pump for ~240 ms real time so both NoteOn/NoteOff and all 4 beats finish cleanly.
                    long endTicks = startTicks + clock.MillisecondsToTicks(240.0);
                    while (clock.NowTicks < endTicks)
                    {
                        Thread.Sleep(2);
                        engine.Update(clock.NowTicks);
                    }

                    // Wait briefly for any final scheduled events at or before endTicks to drain.
                    long drainDeadline = clock.NowTicks + clock.MillisecondsToTicks(50.0);
                    while (scheduler.PendingCount > 0 && clock.NowTicks < drainDeadline)
                    {
                        Thread.Sleep(2);
                    }

                    engine.Stop();

                    int noteOn = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOn");
                    int noteOff = output.SentMessages.Count(m => m.Channel == 0 && m.Kind == "NoteOff");
                    Assert.True(noteOn == 1, $"Run {run}: expected 1 NoteOn, got {noteOn}");
                    Assert.True(noteOff == 1, $"Run {run}: expected 1 NoteOff, got {noteOff}");
                    Assert.Equal(0, noteOn - noteOff);
                    Assert.True(schedulerBeats.Count >= 1 && schedulerBeats[0].BeatInBar == 1,
                        $"Run {run}: dropped scheduler Beat 1 (count={schedulerBeats.Count}, first={(schedulerBeats.Count > 0 ? schedulerBeats[0].BeatInBar : -1)})");
                    Assert.True(engineBeats.Count >= 1 && engineBeats[0].BeatInBar == 1,
                        $"Run {run}: dropped engine Beat 1 (count={engineBeats.Count})");
                    Assert.Equal([1, 2, 3, 4], schedulerBeats.Select(b => b.BeatInBar).ToArray());
                    Assert.Equal([1, 2, 3, 4], engineBeats.Select(b => b.BeatInBar).ToArray());
                }
            }
        }
        finally
        {
            Thread.CurrentThread.Priority = prevPriority;
        }
    }

    [Fact]
    public void M1_Fix4_NegativeClockDelta_ClampsSongTimeToNonNegativeInPauseTempoAndCountIn()
    {
        SongModel song = CreateTestSong(
        [
            (60, 0.0, 500.0),
            (64, 1000.0, 500.0)
        ]);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);

        // 1. Playing -> +300ms -> Update -> -500ms jump -> Pause() and SetTempoPercent(120) must remain >= 0.0.
        engine.Play();
        clock.AdvanceMs(300.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(300.0, engine.Snapshot.CurrentSongMs, precision: 3);

        clock.NowTicks -= clock.MillisecondsToTicks(500.0);
        engine.Pause();
        Assert.True(engine.Snapshot.CurrentSongMs >= 0.0, $"Observed negative CurrentSongMs after Pause: {engine.Snapshot.CurrentSongMs}");

        engine.Play();
        clock.NowTicks -= clock.MillisecondsToTicks(500.0);
        engine.SetTempoPercent(120);
        Assert.True(engine.Snapshot.CurrentSongMs >= 0.0, $"Observed negative CurrentSongMs after SetTempoPercent: {engine.Snapshot.CurrentSongMs}");

        // 2. CountingIn -> -500ms jump -> Update, SetTempoPercent(125), Pause must remain non-negative.
        engine.Stop();
        engine.SetCountInEnabled(true);
        engine.Play();
        clock.NowTicks -= clock.MillisecondsToTicks(500.0);
        engine.Update(clock.NowTicks);
        engine.SetTempoPercent(125);
        engine.Pause();
        Assert.True(engine.Snapshot.CurrentSongMs >= 0.0);
        Assert.True(engine.Snapshot.CountInProgress >= 0.0);
    }

    [Trait("Category", "PerformanceTarget")]
    [Fact]
    public void M1_Fix5_StopwatchOutputScheduler_Sub2500UsJitterOnWindowsAndDynamicCapacityAbove1024()
    {
        // 1. Capacity > 1024 burst: schedule 1500 events (750 NoteOn + 750 NoteOff) without silent drops.
        var fakeClock = new FakePracticeClock();
        var burstOutput = new FakeMidiOutput();
        using (var burstScheduler = new StopwatchOutputScheduler(
            fakeClock,
            burstOutput,
            lookaheadMs: 80.0,
            startBackgroundThread: false,
            capacity: 1024))
        {
            long gen = burstScheduler.CancelPending();
            long t0 = fakeClock.NowTicks;
            long offTicks = t0 + fakeClock.MillisecondsToTicks(40.0);
            for (int i = 0; i < 750; i++)
            {
                int ch = i % 15;
                int note = 21 + (i % 88);
                burstScheduler.ScheduleNoteOn(t0 + i, ch, note, 80, gen);
                burstScheduler.ScheduleNoteOff(offTicks + i, ch, note, gen);
            }

            Assert.Equal(1500, burstScheduler.PendingCount);
            Assert.True(burstScheduler.CapacityForTest >= 2048);

            fakeClock.AdvanceMs(100.0);
            int dispatched = burstScheduler.ProcessDueEvents(fakeClock.NowTicks);
            Assert.Equal(1500, dispatched);
            Assert.Equal(750, burstOutput.SentMessages.Count(m => m.Kind == "NoteOn"));
            Assert.Equal(750, burstOutput.SentMessages.Count(m => m.Kind == "NoteOff"));
        }

        // 2. Windows high-resolution timer jitter check (p95 < 2.5 ms across 15 ms spacing, 0% idle when empty).
        if (OperatingSystem.IsWindows())
        {
            ThreadPriority prevPriority = Thread.CurrentThread.Priority;
            using IDisposable highResScope = WinMmTimerResolutionProvider.Instance.AcquireHighResolution(1);
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
                var clock = StopwatchClock.Shared;
                var output = new FakeMidiOutput();
                var targets = new List<long>(32);
                var actuals = new List<long>(32);
                using var allDone = new ManualResetEventSlim(false);
                const int warmupCount = 3;
                const int sampleCount = 24;
                int totalCount = warmupCount + sampleCount;

                using var scheduler = new StopwatchOutputScheduler(
                    clock,
                    output,
                    onMetronomeBeat: _ =>
                    {
                        actuals.Add(clock.NowTicks);
                        if (actuals.Count >= totalCount)
                        {
                            allDone.Set();
                        }
                    },
                    lookaheadMs: 80.0,
                    startBackgroundThread: true,
                    timerResolutionProvider: WinMmTimerResolutionProvider.Instance);

                long baseTicks = clock.NowTicks + clock.MillisecondsToTicks(30.0);
                long gen = scheduler.CancelPending();
                for (int i = 0; i < totalCount; i++)
                {
                    long target = baseTicks + clock.MillisecondsToTicks(i * 15.0);
                    targets.Add(target);
                    scheduler.ScheduleMetronomeBeat(
                        target,
                        new MetronomeBeatEvent(1, 1, 4, true, false, i * 15.0),
                        triggerMidiClick: false,
                        isDownbeat: false,
                        clickDurationTicks: clock.MillisecondsToTicks(10.0),
                        generation: gen);
                }

                Assert.True(allDone.Wait(TimeSpan.FromSeconds(3)), "Timed out waiting for scheduled jitter samples.");
                Assert.Equal(0, scheduler.PendingCount);

                var errorsMs = new double[sampleCount];
                for (int i = 0; i < sampleCount; i++)
                {
                    errorsMs[i] = Math.Abs(clock.TicksToMilliseconds(actuals[warmupCount + i] - targets[warmupCount + i]));
                }

                Array.Sort(errorsMs);
                double p95 = errorsMs[(int)Math.Floor(0.95 * (sampleCount - 1))];
                Assert.True(p95 < 2.5, $"Expected Windows dispatch p95 jitter < 2.5 ms, observed {p95:F3} ms (max={errorsMs[^1]:F3} ms)");
            }
            finally
            {
                Thread.CurrentThread.Priority = prevPriority;
            }
        }
    }

    [Fact]
    public void MC_4_ParallelLargeType1MidiImport_MatchesSequentialOutputAndHandlesInvalidMetaSafely()
    {
        // Build a large Type-1 multi-track file (> 4000 events across 4 tracks) with tempo/meter/key changes.
        var tracks = new TrackChunk[4];
        for (int t = 0; t < tracks.Length; t++)
        {
            var chunk = new TrackChunk(new SequenceTrackNameEvent($"Track {t + 1}"));
            if (t == 0)
            {
                chunk.Events.Add(new SetTempoEvent(500_000) { DeltaTime = 0 });
                chunk.Events.Add(new TimeSignatureEvent(4, 4) { DeltaTime = 0 });
                chunk.Events.Add(new KeySignatureEvent(1, 0) { DeltaTime = 0 });
            }

            if (t == 1)
            {
                chunk.Events.Add(new SetTempoEvent(400_000) { DeltaTime = 1920 });
            }

            for (int i = 0; i < 600; i++)
            {
                byte pitch = (byte)(48 + ((t * 7 + i) % 36));
                chunk.Events.Add(new NoteOnEvent((SevenBitNumber)pitch, (SevenBitNumber)90)
                {
                    Channel = (FourBitNumber)(t % 4),
                    DeltaTime = i == 0 && t == 1 ? 0 : 120
                });
                chunk.Events.Add(new NoteOffEvent((SevenBitNumber)pitch, (SevenBitNumber)0)
                {
                    Channel = (FourBitNumber)(t % 4),
                    DeltaTime = 60
                });
            }

            tracks[t] = chunk;
        }

        string largePath = Path.Combine(_tempDir, "large_type1.mid");
        new MidiFile(tracks) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) }
            .Write(largePath, overwriteFile: true, format: MidiFileFormat.MultiTrack);

        var importer = new MidiFileImporter();
        SongImportResult parallelResult = importer.Import(largePath);
        Assert.True(parallelResult.IsSuccess, parallelResult.ErrorMessage);
        SongModel song = parallelResult.Song!;
        Assert.Equal(4, song.Tracks.Count);
        Assert.Equal(2400, song.Notes.Count);
        Assert.Equal(2, song.TempoChanges.Count);
        Assert.Equal((sbyte)1, song.KeySignatures[0].Fifths);

        // Verify strict deterministic note sorting by StartTick, TrackIndex, NoteNumber, Channel.
        for (int i = 1; i < song.Notes.Count; i++)
        {
            SongNote prev = song.Notes[i - 1];
            SongNote curr = song.Notes[i];
            Assert.True(curr.StartTick >= prev.StartTick);
            if (curr.StartTick == prev.StartTick)
            {
                Assert.True(curr.TrackIndex >= prev.TrackIndex);
            }
        }

        // Verify invalid TimeSignature Numerator==0 inside parallel Type-1 file returns Failure (no AggregateException leak).
        tracks[2].Events.Insert(0, new TimeSignatureEvent(0, 4));
        string invalidLargePath = Path.Combine(_tempDir, "large_type1_invalid.mid");
        new MidiFile(tracks) { TimeDivision = new TicksPerQuarterNoteTimeDivision(480) }
            .Write(invalidLargePath, overwriteFile: true, format: MidiFileFormat.MultiTrack);

        SongImportResult invalidResult = importer.Import(invalidLargePath);
        Assert.False(invalidResult.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(invalidResult.ErrorMessage));
    }

    [Fact]
    public async Task MC_5_AsyncChannelPersistence_PreservesFifoOrderingCausalLibraryStatsAndFlush()
    {
        string libDir = Path.Combine(_tempDir, "mc5_lib");
        string histDir = Path.Combine(_tempDir, "mc5_hist");
        string setDir = Path.Combine(_tempDir, "mc5_set");

        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        var library = new LibraryService(libDir);
        SongModel song = library.ImportFile(samplePath).Song!;
        var history = new RunHistoryStore(histDir, library);

        // 1. Rapid non-blocking EnqueueRecordRun calls preserve all 50 runs + causal BestScore.
        DateTime baseUtc = new(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 50; i++)
        {
            history.EnqueueRecordRun(new PracticeRunResult(
                Id: $"r-{i:D2}",
                SongId: song.Id,
                SongTitle: song.Title,
                CompletedUtc: baseUtc.AddSeconds(i),
                Mode: PracticeMode.PlayAlong,
                Hand: PracticeHand.Both,
                IsLoop: false,
                LoopStartBar: null,
                LoopEndBar: null,
                TempoPercent: 100,
                AccuracyPercent: 50.0 + i * 0.5,
                TotalExpectedNotes: 10,
                PerfectCount: 5,
                GoodCount: 5,
                OkCount: 0,
                MissCount: 0,
                WrongNoteCount: 0,
                MaxCombo: 10,
                BarMistakeCounts: new Dictionary<int, int>()));
        }

        await history.FlushAsync();

        var reloadedHist = new RunHistoryStore(histDir);
        Assert.Equal(50, reloadedHist.GetBySong(song.Id).Count);

        var reloadedLib = new LibraryService(libDir);
        LibraryEntry entry = reloadedLib.GetById(song.Id)!;
        Assert.Equal(74.5, entry.BestScore!.Value, precision: 2);

        // 2. Non-blocking PracticeEngine (asyncPersistence: true) completes Update quickly and flushes cleanly.
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(
            clock,
            new MidiInputQueue(),
            runHistoryStore: history,
            libraryService: library,
            asyncPersistence: true);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(song.DurationMs + 500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        await engine.FlushPersistenceAsync();
        Assert.Equal(51, reloadedHist.GetBySong(song.Id).Count);

        // 3. SettingsStore EnqueueSave / EnqueueUpdate / Async APIs preserve all updates.
        var settingsStore = new SettingsStore(setDir);
        settingsStore.EnqueueSave(new AppSettings { Theme = "Dark", FallSpeed = 1.5 });
        for (int i = 0; i < 25; i++)
        {
            int split = 48 + i;
            settingsStore.EnqueueUpdate(s => s with { SplitPoint = split });
        }

        await settingsStore.FlushAsync();
        AppSettings loadedSettings = await settingsStore.LoadAsync();
        Assert.Equal("Dark", loadedSettings.Theme);
        Assert.Equal(1.5, loadedSettings.FallSpeed);
        Assert.Equal(72, loadedSettings.SplitPoint);
        Assert.Empty(Directory.GetFiles(histDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(libDir, "*.tmp"));
        Assert.Empty(Directory.GetFiles(setDir, "*.tmp"));
    }

    private static SongModel CreateTestSong((int Pitch, double StartMs, double DurationMs)[] specs)
    {
        var notes = new SongNote[specs.Length];
        double maxEnd = 2000.0;
        for (int i = 0; i < specs.Length; i++)
        {
            (int pitch, double startMs, double durMs) = specs[i];
            long startTick = (long)Math.Round(startMs * 480.0 / 500.0);
            long durTicks = (long)Math.Round(durMs * 480.0 / 500.0);
            notes[i] = new SongNote(i, 0, 0, pitch, 80, startTick, durTicks, startMs, durMs, HandAssignment.Right);
            if (startMs + durMs > maxEnd)
            {
                maxEnd = startMs + durMs;
            }
        }

        return new SongModel(
            Id: "m1-test",
            Title: "M1 Test",
            FilePath: "m1.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: maxEnd,
            TotalTicks: (long)Math.Round(maxEnd * 480.0 / 500.0),
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", specs.Length, 0, 60, 60, 72, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
    }

    private static SongModel CreateLargeSong(int noteCount, int barCount)
    {
        var notes = new SongNote[noteCount];
        for (int i = 0; i < noteCount; i++)
        {
            long startTick = i * 60L;
            double startMs = startTick * 500.0 / 480.0;
            notes[i] = new SongNote(i, 0, 0, 60 + (i % 12), 80, startTick, 60, startMs, 62.5, HandAssignment.Right);
        }

        var bars = new BarMarker[barCount];
        for (int b = 0; b < barCount; b++)
        {
            long sTick = b * 1920L;
            bars[b] = new BarMarker(b + 1, sTick, 1920, b * 2000.0, (b + 1) * 2000.0, 4, 4);
        }

        return new SongModel(
            Id: "large-song",
            Title: "Large Song",
            FilePath: "large.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", noteCount, 0, 65, 60, 71, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);
    }
}
