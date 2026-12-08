using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class PracticeEngineTests
{
    [Fact]
    public void Update_DrainsLiveKeysAndSustainInAllLifecycleStates()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);

        // Stopped state
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(engine.Snapshot.IsSustainPressed);

        // CountingIn state
        engine.SetCountInEnabled(true);
        engine.Play();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(engine.Snapshot.ActiveInputKeys[64]);

        // Paused state
        engine.Pause();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 0, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsSustainPressed);

        // Completed state
        engine.Stop();
        engine.SetCountInEnabled(false);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        clock.AdvanceMs(song.DurationMs + 50.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[67]);
    }

    [Fact]
    public void SetTempoPercent_PreservesAnchorWithoutJumpDuringPlayingAndCountingIn()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);

        // 1. Mid-count-in tempo change: 100% for 1000ms (half of 2000ms 4/4 bar @120BPM), then 50%
        engine.Play();
        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CountInProgress, 0.49, 0.51);

        engine.SetTempoPercent(53); // snaps to 55%
        Assert.Equal(55, engine.TempoPercent);
        engine.Update(clock.NowTicks);
        Assert.InRange(engine.Snapshot.CountInProgress, 0.49, 0.51);

        // Remaining 1000 song-ms at 55% = 1818.18 real ms
        clock.AdvanceMs(1820.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        // 2. Mid-playback tempo change: advance to ~2000ms, then change tempo to 150% -> zero jump
        double targetAdvance = (2000.0 - engine.Snapshot.CurrentSongMs) / 0.55;
        clock.AdvanceMs(targetAdvance);
        engine.Update(clock.NowTicks);
        double beforeChange = engine.Snapshot.CurrentSongMs;

        engine.SetTempoPercent(150);
        engine.Update(clock.NowTicks);
        Assert.Equal(beforeChange, engine.Snapshot.CurrentSongMs, precision: 3);

        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(beforeChange + 1500.0, engine.Snapshot.CurrentSongMs, precision: 3);
    }

    [Theory]
    [InlineData(1, 4, 2000.0)]  // Bar 1: 4/4 @ 120 BPM
    [InlineData(3, 3, 2000.001)] // Bar 3: 3/4 @ 90 BPM
    [InlineData(5, 6, 1333.332)] // Bar 5: 6/8 @ 135 BPM
    public void CountIn_ComputesExactBarDurationAndBeatsAcrossMetersAndSupportsPauseCancel(
        int startBar,
        int expectedBeats,
        double expectedSongMs)
    {
        SongModel song = LoadSample("tempo_and_meter_changes.mid");
        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);
        if (startBar > 1)
        {
            engine.SetLoopBars(startBar, startBar);
        }

        var countInBeats = new List<MetronomeBeatEvent>();
        engine.MetronomeBeat += evt =>
        {
            if (evt.IsCountIn)
            {
                countInBeats.Add(evt);
            }
        };

        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(expectedBeats, engine.Snapshot.CountInTotalBeats);
        Assert.Single(countInBeats);
        Assert.True(countInBeats[0].IsDownbeat);

        // Pause mid-count-in, advance wall clock, resume -> should not advance during pause
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        clock.AdvanceMs(5000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);

        engine.Play();
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);

        // Step across the bar in 50ms increments; preserve overshoot into Playing
        double totalSteps = expectedSongMs + 100.0;
        for (double elapsed = 0.0; elapsed < totalSteps; elapsed += 50.0)
        {
            clock.AdvanceMs(50.0);
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(expectedBeats, countInBeats.Count);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Channel == 9 && m.Data1 == 76);
        if (expectedBeats > 1)
        {
            Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Channel == 9 && m.Data1 == 77);
        }

        // SeekToMs cancels count-in cleanly
        engine.Stop();
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        engine.SeekToMs(song.Bars[startBar - 1].StartTimeMs + 100.0);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsCountingIn);
    }

    [Fact]
    public void Metronome_EmitsChannel10ClicksWith40MsNoteOffAndEventPulse()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetMetronomeEnabled(true);

        var beats = new List<MetronomeBeatEvent>();
        engine.MetronomeBeat += beats.Add;

        engine.Play();
        engine.Update(clock.NowTicks); // Beat 1 at 0 ms (accent 76)

        Assert.Single(beats);
        Assert.True(beats[0].IsDownbeat);
        Assert.Equal(1, beats[0].BeatInBar);
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 9, 76, 110));
        Assert.DoesNotContain(output.SentMessages, m => m.Kind == "NoteOff" && m.Channel == 9);

        // After 40ms real-time -> NoteOff for click 76
        clock.AdvanceMs(45.0);
        engine.Update(clock.NowTicks);
        Assert.Contains(output.SentMessages, m => m == ("NoteOff", 9, 76, 0));

        // Advance past 500ms -> Beat 2 (regular 77)
        clock.AdvanceMs(460.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(2, beats.Count);
        Assert.False(beats[1].IsDownbeat);
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 9, 77, 85));
    }

    [Fact]
    public void ListenMode_PlaysNotesAndSendsAllNotesOffOnTransportAndSettingsChanges()
    {
        // Include a zero-length staccato note to verify 30ms minimum audible output duration.
        SongModel song = new(
            Id: "listen-staccato",
            Title: "Listen Staccato",
            FilePath: "listen.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 62, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 0, 0.0, 0.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);

        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 0, 60, 90));
        Assert.True(engine.Snapshot.ActivePlaybackKeys[60]);

        // At 20ms, staccato note is still held (minimum 30ms)
        clock.AdvanceMs(20.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActivePlaybackKeys[60]);

        // At 35ms, staccato note turns off
        clock.AdvanceMs(15.0);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActivePlaybackKeys[60]);
        Assert.Contains(output.SentMessages, m => m == ("NoteOff", 0, 60, 0));

        // Verify SendAllNotesOff across Pause, Restart, SeekToMs, SetMode, SetHand, SetAutoPlayInactiveHand, Stop
        int prevOffCount = output.SendAllNotesOffCount;
        engine.Pause();
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.Restart();
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.SeekToMs(500.0);
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.SetMode(PracticeMode.PlayAlong);
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.SetHand(PracticeHand.Right);
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.SetAutoPlayInactiveHand(false);
        Assert.True(output.SendAllNotesOffCount > prevOffCount);

        prevOffCount = output.SendAllNotesOffCount;
        engine.Stop();
        Assert.True(output.SendAllNotesOffCount > prevOffCount);
    }

    [Fact]
    public void WaitMode_EnforcesChordGrouping_NewPressOnly_AnyOrder_OctaveDuplicates_Unison_AndMultiChordBatch()
    {
        // Notes:
        // 0: C3 (48) @ 0ms
        // 1: C4 (60) @ 15ms (within <=20ms chord tolerance -> grouped with C3!)
        // 2: E4 (64) @ 15ms (within <=20ms -> grouped with C3!)
        // 3: E4 (64) @ 18ms (same-pitch unison within chord -> satisfied once!)
        // 4: G4 (67) @ 25ms (25ms > 20ms from 0ms -> SEPARATE second chord!)
        // 5: A4 (69) @ 500ms (third chord)
        SongModel song = new(
            Id: "wait-chords",
            Title: "Wait Chords",
            FilePath: "wait.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 6, 0, 60, 48, 69, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 48, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 14, 240, 15.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 80, 14, 240, 15.0, 250.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 64, 80, 17, 240, 18.0, 250.0, HandAssignment.Right),
                new SongNote(4, 0, 0, 67, 80, 24, 240, 25.0, 250.0, HandAssignment.Right),
                new SongNote(5, 0, 0, 69, 80, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine.SetMode(PracticeMode.Wait);
        engine.SetHand(PracticeHand.Right);

        // Pre-hold C4 (60) BEFORE calling Play()
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        clock.AdvanceMs(100.0);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Must be waiting for chord 1 (48, 60, 64) at 0ms; pre-held 60 MUST NOT satisfy it!
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.True(engine.Snapshot.WaitTargetKeys[48]);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);
        Assert.False(engine.Snapshot.WaitTargetKeys[67]); // 25ms > 20ms -> separate chord
        Assert.Equal(3, engine.Snapshot.WaitRemainingPitchCount);

        // Wrong note (62) while waiting increments WrongNoteCount without advancing
        clock.AdvanceMs(50.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WrongNoteCount);

        // Play E4 (64) and C3 (48) out of order; C4 (60) still required (octave duplicate 48!=60)
        clock.AdvanceMs(50.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount); // only 60 remains; unison 64 satisfied once!
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[3]);

        // Release and re-press C4 (60), PLUS in the same Update batch reach chord 2 (G4 @ 25ms) and satisfy it,
        // then advance 100ms past chord 2!
        clock.AdvanceMs(50.0);
        long tChord1Done = clock.NowTicks;
        queue.Enqueue(new MidiInputEvent(tChord1Done - 10, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(tChord1Done, 0x90, 60, 80, MidiEventKind.NoteOn));

        clock.AdvanceMs(30.0); // reaches chord 2 (25ms) at tChord1Done + 25ms, press G4 at +30ms
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 80, MidiEventKind.NoteOn));

        clock.AdvanceMs(100.0); // should advance to 25 + 100 = 125ms without dropping ticks!
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(125.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[4]);

        // Advancing past 500ms stops at chord 3 (A4 @ 500ms)
        clock.AdvanceMs(600.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.True(engine.Snapshot.WaitTargetKeys[69]);
    }

    [Fact]
    public void Update_SteadyStatePlayback_PerformsZeroHeapAllocations()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        output.SentMessages.Capacity = 4096;

        var engine = new PracticeEngine(clock, queue, output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetMetronomeEnabled(true);
        engine.Play();

        // Warmup ticks to complete JIT / tiering before measuring
        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceMs(4.0);
            engine.Update(clock.NowTicks);
        }

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            clock.AdvanceMs(4.0);
            engine.Update(clock.NowTicks);
        }

        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
        Assert.Equal(0L, allocatedBytes);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
    }

    [Fact]
    public void SimpleTwoHandsType1_ExecutesCleanlyAcrossListenPlayAlongWaitHandsAndLoop()
    {
        SongModel song = LoadSample("simple_two_hands.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, queue, output);
        engine.LoadSong(song);

        // 1. Listen mode end-to-end
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        while (engine.Snapshot.State != PracticeState.Completed)
        {
            clock.AdvanceMs(20.0);
            engine.Update(clock.NowTicks);
        }
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn");

        // 2. PlayAlong Right-hand only with AutoPlayInactiveHand (Left hand auto-played)
        output.SentMessages.Clear();
        engine.Stop();
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);
        engine.SetAutoPlayInactiveHand(true);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Feed exact right-hand notes as playback progresses
        var rightNotes = song.Notes.Where(n => n.TrackIndex == 0).OrderBy(n => n.StartTimeMs).ToList();
        int nextIdx = 0;
        while (engine.Snapshot.State != PracticeState.Completed)
        {
            while (nextIdx < rightNotes.Count && rightNotes[nextIdx].StartTimeMs <= engine.Snapshot.CurrentSongMs + 1.0)
            {
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)rightNotes[nextIdx].NoteNumber, 90, MidiEventKind.NoteOn));
                nextIdx++;
            }

            clock.AdvanceMs(10.0);
            engine.Update(clock.NowTicks);
        }

        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(rightNotes.Count, engine.LastRunResult!.TotalExpectedNotes);
        Assert.Equal(100.0, engine.LastRunResult.AccuracyPercent, precision: 2);
        // Left hand notes (Track 1) were auto-played
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 < 60);

        // 3. Wait mode with SectionLoop on bars 1..2 (Right hand)
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        engine.SetLoopBars(1, 2);
        engine.Play();
        engine.Update(clock.NowTicks);

        var loopRightNotes = rightNotes.Where(n => n.StartTick < engine.Loop.EndTick).ToList();
        int satisfiedCount = 0;
        int safety = 0;
        while (satisfiedCount < loopRightNotes.Count && safety++ < 1000)
        {
            if (engine.Snapshot.State == PracticeState.WaitingForChord)
            {
                for (int p = 0; p < 128; p++)
                {
                    if (engine.Snapshot.WaitTargetKeys[p] && !engine.Snapshot.WaitSatisfiedKeys[p])
                    {
                        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, (byte)p, 0, MidiEventKind.NoteOff));
                        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)p, 90, MidiEventKind.NoteOn));
                        satisfiedCount++;
                    }
                }
            }

            clock.AdvanceMs(10.0);
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(loopRightNotes.Count, satisfiedCount);
    }

    [Fact]
    public void WaitMode_SectionLoopWrap_ProcessesPostWrapNoteOnInSameUpdateBatch()
    {
        SongModel song = new(
            Id: "wait-loop-wrap",
            Title: "Wait Loop Wrap",
            FilePath: "wait-loop.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 61, 60, 62, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine.SetMode(PracticeMode.Wait);
        engine.SetHand(PracticeHand.Right);
        engine.SetLoopBars(1, 1);

        // Pass 1: satisfy note 0 (60) at 0ms, then note 1 (62) at 1000ms
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks + 10, 0x80, 60, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[62]);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks + 10, 0x80, 62, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        // Cross loop end (2000ms) and press Pass 2's initial note (60) at 2010ms in the SAME Update(2050ms) batch
        long loopWrapAnchorTicks = clock.NowTicks;
        queue.Enqueue(new MidiInputEvent(loopWrapAnchorTicks + clock.MillisecondsToTicks(1010.0), 0x90, 60, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(1050.0);
        engine.Update(clock.NowTicks);

        // Post-wrap keypress at 2010ms must satisfy Pass 2 note 0 and advance to 40ms instead of stalling in WaitingForChord
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(40.0, engine.Snapshot.CurrentSongMs, precision: 2);
    }

    [Fact]
    public void SetMode_MidSongTransitions_DoNotJumpBackwardOrBulkMissListenedNotes()
    {
        SongModel song = new(
            Id: "mid-song-mode",
            Title: "Mid-Song Mode Switch",
            FilePath: "mode.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 3000.0,
            TotalTicks: 2880,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 3, 0, 62, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 960, 2000.0, 3000.0, 2, 4)
            ]);

        // 1. Listen -> Wait at 1500ms must NOT jump backward to 0ms; must wait at note 2 (2000ms)
        var clock1 = new FakePracticeClock();
        var queue1 = new MidiInputQueue();
        var engine1 = new PracticeEngine(clock1, queue1);
        engine1.LoadSong(song);
        engine1.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine1.SetMode(PracticeMode.Listen);
        engine1.Play();

        clock1.AdvanceMs(1500.0);
        engine1.Update(clock1.NowTicks);
        Assert.Equal(1500.0, engine1.Snapshot.CurrentSongMs, precision: 2);

        engine1.SetMode(PracticeMode.Wait);
        engine1.Update(clock1.NowTicks);
        Assert.Equal(PracticeState.Playing, engine1.Snapshot.State);
        Assert.Equal(1500.0, engine1.Snapshot.CurrentSongMs, precision: 2);

        clock1.AdvanceMs(600.0);
        engine1.Update(clock1.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine1.Snapshot.State);
        Assert.Equal(2000.0, engine1.Snapshot.CurrentSongMs, precision: 2);
        Assert.True(engine1.Snapshot.WaitTargetKeys[64]);

        // Wait -> Listen cleanly exits WaitingForChord and plays remaining note
        var output1 = new FakeMidiOutput();
        engine1.SetMidiOutput(output1);
        engine1.SetMode(PracticeMode.Listen);
        Assert.Equal(PracticeState.Playing, engine1.Snapshot.State);
        Assert.False(engine1.Snapshot.IsWaitingForChord);
        engine1.Update(clock1.NowTicks);
        Assert.Contains(output1.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 64);

        // 2. Listen -> PlayAlong at 1500ms must NOT bulk-miss notes 0 & 1 (neither immediately nor at natural completion)
        var clock2 = new FakePracticeClock();
        var queue2 = new MidiInputQueue();
        var engine2 = new PracticeEngine(clock2, queue2);
        engine2.LoadSong(song);
        engine2.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine2.SetMode(PracticeMode.Listen);
        engine2.Play();

        clock2.AdvanceMs(1500.0);
        engine2.Update(clock2.NowTicks);
        engine2.SetMode(PracticeMode.PlayAlong);
        engine2.Update(clock2.NowTicks);
        Assert.Equal(0, engine2.Snapshot.MissCount);
        Assert.Equal(NoteGrade.Pending, engine2.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine2.Snapshot.NoteGrades[1]);

        // Hit note 2 (64) at 2000ms and finish song -> only note 2 is graded (100%, 0 misses)
        clock2.AdvanceMs(500.0);
        queue2.Enqueue(new MidiInputEvent(clock2.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine2.Update(clock2.NowTicks);

        clock2.AdvanceMs(1050.0);
        engine2.Update(clock2.NowTicks);
        Assert.Equal(PracticeState.Completed, engine2.Snapshot.State);
        Assert.Equal(0, engine2.Snapshot.MissCount);
        Assert.Equal(1, engine2.Snapshot.PerfectCount);
        Assert.Equal(100.0, engine2.LastRunResult!.AccuracyPercent, precision: 2);

        // 3. Wait -> PlayAlong cleanly exits WaitingForChord and allows hitting the awaited note
        var clock3 = new FakePracticeClock();
        var queue3 = new MidiInputQueue();
        var engine3 = new PracticeEngine(clock3, queue3);
        engine3.LoadSong(song);
        engine3.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine3.SetMode(PracticeMode.Wait);
        engine3.Play();
        engine3.Update(clock3.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine3.Snapshot.State);

        engine3.SetMode(PracticeMode.PlayAlong);
        Assert.Equal(PracticeState.Playing, engine3.Snapshot.State);
        Assert.False(engine3.Snapshot.IsWaitingForChord);
        queue3.Enqueue(new MidiInputEvent(clock3.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine3.Update(clock3.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine3.Snapshot.NoteGrades[0]);
    }

    [Fact]
    public void PlayAlong_FinalNoteAtExactOkBoundary_GradesOk_AndPastBoundaryExpiresAsMiss()
    {
        static SongModel BuildSingleNoteEndSong() => new(
            Id: "end-ok-boundary",
            Title: "End OK Boundary",
            FilePath: "end-ok.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 1050.0,
            TotalTicks: 1008,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 960, 48, 1000.0, 50.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        // Exact +150.0 ms (OkMs) -> must grade as OK, not Miss
        var clockOk = new FakePracticeClock();
        var queueOk = new MidiInputQueue();
        var engineOk = new PracticeEngine(clockOk, queueOk);
        engineOk.LoadSong(BuildSingleNoteEndSong());
        engineOk.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engineOk.SetMode(PracticeMode.PlayAlong);
        engineOk.Play();

        clockOk.AdvanceMs(1150.0);
        queueOk.Enqueue(new MidiInputEvent(clockOk.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engineOk.Update(clockOk.NowTicks);

        Assert.Equal(PracticeState.Completed, engineOk.Snapshot.State);
        Assert.Equal(NoteGrade.OK, engineOk.Snapshot.NoteGrades[0]);
        Assert.Equal(1, engineOk.Snapshot.OkCount);
        Assert.Equal(0, engineOk.Snapshot.MissCount);

        // +150.1 ms (> OkMs) -> must expire as Miss
        var clockMiss = new FakePracticeClock();
        var queueMiss = new MidiInputQueue();
        var engineMiss = new PracticeEngine(clockMiss, queueMiss);
        engineMiss.LoadSong(BuildSingleNoteEndSong());
        engineMiss.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engineMiss.SetMode(PracticeMode.PlayAlong);
        engineMiss.Play();

        clockMiss.AdvanceMs(1150.1);
        queueMiss.Enqueue(new MidiInputEvent(clockMiss.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engineMiss.Update(clockMiss.NowTicks);

        Assert.Equal(PracticeState.Completed, engineMiss.Snapshot.State);
        Assert.Equal(NoteGrade.Miss, engineMiss.Snapshot.NoteGrades[0]);
        Assert.Equal(0, engineMiss.Snapshot.OkCount);
        Assert.Equal(1, engineMiss.Snapshot.MissCount);
    }

    [Fact]
    public void SetLoopBars_DuringCountingIn_FinishesCountInAtLoopStartMs()
    {
        SongModel song = new(
            Id: "countin-loop-change",
            Title: "Count-In Loop Change",
            FilePath: "countin-loop.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 6000.0,
            TotalTicks: 5760,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures:
            [
                new TimeSignatureChange(0, 0.0, 4, 4),
                new TimeSignatureChange(1920, 2000.0, 3, 4)
            ],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1440, 2000.0, 3500.0, 3, 4),
                new BarMarker(3, 3360, 1440, 3500.0, 4940.0, 3, 4)
            ]);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);

        engine.Play();
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);

        // Relocate loop to bars 2..3 (LoopStartMs = 2000.0, 3/4 bar = 1500ms) mid-count-in
        engine.SetLoopBars(2, 3);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(3, engine.Snapshot.CountInTotalBeats);

        // Advance 1500ms (new bar 2 count-in) + 100ms overshoot -> lands at 2100ms inside [2000, 4940)
        clock.AdvanceMs(1600.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(2100.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.True(engine.Snapshot.CurrentSongMs >= engine.Loop.StartTimeMs);
        Assert.True(engine.Snapshot.CurrentSongMs < engine.Loop.EndTimeMs);
    }

    [Fact]
    public void Update_LargeClockJumpCatchUp_DoesNotDispatchStaleAutoPlayNoteOn()
    {
        SongModel song = new(
            Id: "catchup-skip-stale",
            Title: "Catch-Up Skip Stale",
            FilePath: "catchup.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 62, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 96, 48, 100.0, 50.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();

        // Single large clock jump to 1100ms: note 0 (100..150ms) already ended, note 1 (1000..1500ms) is still sounding
        clock.AdvanceMs(1100.0);
        engine.Update(clock.NowTicks);

        Assert.DoesNotContain(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 60);
        Assert.Contains(output.SentMessages, m => m.Kind == "NoteOn" && m.Data1 == 64);
    }

    [Fact]
    public void ListenMode_LoopWrapAndNaturalCompletion_NeverMarkPendingNotesAsMiss()
    {
        SongModel song = LoadSample("simple_two_hands.mid");
        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);

        // 1. Loop wrap in Listen mode
        engine.SetLoopBars(1, 1);
        engine.Play();
        clock.AdvanceMs((song.Bars[0].EndTimeMs - song.Bars[0].StartTimeMs) + 50.0);
        engine.Update(clock.NowTicks);

        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(0, engine.LastRunResult!.MissCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
        for (int i = 0; i < engine.Snapshot.NoteCount; i++)
        {
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[i]);
        }

        // 2. Natural completion in Listen mode
        engine.ClearLoop();
        engine.Restart();
        clock.AdvanceMs(song.DurationMs + 250.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(0, engine.LastRunResult!.MissCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
        for (int i = 0; i < engine.Snapshot.NoteCount; i++)
        {
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[i]);
        }
    }

    [Fact]
    public void ApplySettings_PreservesPerSongSplitOverride_AcrossUnrelatedAndGlobalSplitChanges()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, settings: new AppSettings { SplitPoint = 60 });

        // 1. Load with explicit per-song splitPoint = 67
        engine.LoadSong(song, splitPoint: 67);
        int initialVersion = engine.Snapshot.HandAssignmentVersion;
        Assert.Equal(67, engine.SplitPoint);
        HandAssignment[] expectedHands = new HandAssignment[song.Notes.Count];
        for (int i = 0; i < song.Notes.Count; i++)
        {
            expectedHands[i] = song.Notes[i].NoteNumber < 67 ? HandAssignment.Left : HandAssignment.Right;
            Assert.Equal(expectedHands[i], engine.Snapshot.NoteHands[i]);
        }

        // 2. Unrelated setting change (e.g. ViewMode / LatencyOffsetMs with default SplitPoint=60) must not clobber 67
        engine.ApplySettings(new AppSettings
        {
            LatencyOffsetMs = -25.0,
            ViewMode = PracticeViewMode.SheetMusic,
            SplitPoint = 60
        });
        Assert.Equal(67, engine.SplitPoint);
        Assert.Equal(-25.0, engine.GradingWindows.LatencyOffsetMs);
        Assert.Equal(initialVersion, engine.Snapshot.HandAssignmentVersion);
        for (int i = 0; i < song.Notes.Count; i++)
        {
            Assert.Equal(expectedHands[i], engine.Snapshot.NoteHands[i]);
        }

        // 3. Changing global AppSettings.SplitPoint must still preserve active per-song override 67
        engine.ApplySettings(new AppSettings { SplitPoint = 64 });
        Assert.Equal(67, engine.SplitPoint);
        Assert.Equal(initialVersion, engine.Snapshot.HandAssignmentVersion);

        // 4. Direct SetSplitPoint on a loaded song pins a per-song override across subsequent ApplySettings
        engine.LoadSong(song, splitPoint: null);
        Assert.Equal(64, engine.SplitPoint);
        engine.SetSplitPoint(68);
        Assert.Equal(68, engine.SplitPoint);
        engine.ApplySettings(new AppSettings { LatencyOffsetMs = 10.0, SplitPoint = 55 });
        Assert.Equal(68, engine.SplitPoint);

        // 5. Loading a subsequent song with splitPoint: null must not leak 68; it inherits updated global default 55
        engine.LoadSong(song, splitPoint: null);
        Assert.Equal(55, engine.SplitPoint);
    }

    [Fact]
    public void ApplySettings_UpdatesSplitPoint_WhenSongUsesGlobalDefaultOrNoSongLoaded()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, settings: new AppSettings { SplitPoint = 60 });
        Assert.Equal(60, engine.SplitPoint);

        // With no song loaded, ApplySettings updates SplitPoint
        engine.ApplySettings(new AppSettings { SplitPoint = 64 });
        Assert.Equal(64, engine.SplitPoint);

        // Loading a song with splitPoint: null inherits global default 64
        engine.LoadSong(song, splitPoint: null);
        Assert.Equal(64, engine.SplitPoint);
        for (int i = 0; i < song.Notes.Count; i++)
        {
            HandAssignment expected = song.Notes[i].NoteNumber < 64 ? HandAssignment.Left : HandAssignment.Right;
            Assert.Equal(expected, engine.Snapshot.NoteHands[i]);
        }

        // Updating global AppSettings.SplitPoint updates active song when no per-song override is set
        int versionBefore = engine.Snapshot.HandAssignmentVersion;
        engine.ApplySettings(new AppSettings { SplitPoint = 67 });
        Assert.Equal(67, engine.SplitPoint);
        Assert.True(engine.Snapshot.HandAssignmentVersion > versionBefore);
        for (int i = 0; i < song.Notes.Count; i++)
        {
            HandAssignment expected = song.Notes[i].NoteNumber < 67 ? HandAssignment.Left : HandAssignment.Right;
            Assert.Equal(expected, engine.Snapshot.NoteHands[i]);
        }
    }

    [Fact]
    public void ApplySettings_PreservesTrackHandOverrides_OnMultiTrackSong()
    {
        SongModel song = LoadSample("simple_two_hands.mid");
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, settings: new AppSettings { SplitPoint = 60 });
        var overrides = new Dictionary<int, HandAssignment>
        {
            [0] = HandAssignment.Left,
            [1] = HandAssignment.Right
        };

        engine.LoadSong(song, trackHandOverrides: overrides);
        int versionBefore = engine.Snapshot.HandAssignmentVersion;
        Assert.Equal(HandAssignment.Left, engine.TrackAssignments[0]);
        Assert.Equal(HandAssignment.Right, engine.TrackAssignments[1]);
        HandAssignment[] expectedHands = engine.Snapshot.NoteHands.ToArray();

        engine.ApplySettings(new AppSettings { LatencyOffsetMs = 15.0, SplitPoint = 67 });

        Assert.Equal(HandAssignment.Left, engine.TrackAssignments[0]);
        Assert.Equal(HandAssignment.Right, engine.TrackAssignments[1]);
        Assert.Equal(versionBefore, engine.Snapshot.HandAssignmentVersion);
        Assert.Equal(expectedHands, engine.Snapshot.NoteHands.ToArray());
    }

    [Fact]
    public void WaitMode_MidSongSetHandTrackAndSplitChanges_NeverJumpBackward_DoNotSkipFutureNotes_AndAllocateZeroBytes()
    {
        // Track 0 (Right): 200ms (E4=64), 2000ms (G4=67)
        // Track 1 (Left):  200ms (C3=48), 1000ms (D3=50)
        SongModel twoTrackSong = new(
            Id: "wait-hand-switch",
            Title: "Wait Hand Switch",
            FilePath: "wait-hand.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 3000.0,
            TotalTicks: 2880,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "Right", 2, 0, 65, 64, 67, HandAssignment.Right),
                new SongTrack(1, "Left", 2, 1, 49, 48, 50, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 64, 90, 192, 240, 200.0, 250.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 192, 240, 200.0, 250.0, HandAssignment.Left),
                new SongNote(2, 1, 1, 50, 90, 960, 240, 1000.0, 250.0, HandAssignment.Left),
                new SongNote(3, 0, 0, 67, 90, 1920, 240, 2000.0, 250.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 960, 2000.0, 3000.0, 2, 4)
            ]);

        // 1. Switch Right -> Left during Playing at 600ms: no jump back to 200ms, and Left note at 1000ms is NOT skipped.
        foreach (bool autoPlayInactive in new[] { true, false })
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var output = new FakeMidiOutput();
            var engine = new PracticeEngine(clock, queue, output);
            engine.LoadSong(twoTrackSong);
            engine.SetMode(PracticeMode.Wait);
            engine.SetHand(PracticeHand.Right);
            engine.SetAutoPlayInactiveHand(autoPlayInactive);

            engine.Play();
            clock.AdvanceMs(250.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(200.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Satisfy Right note (64) at 200ms; Left note (48) at 200ms stays Pending
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            clock.AdvanceMs(400.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(600.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Switch to Left hand at 600ms
            engine.SetHand(PracticeHand.Left);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(600.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Advance to 1200ms -> must wait for upcoming Left note (50) at 1000ms
            clock.AdvanceMs(600.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(1000.0, engine.Snapshot.CurrentSongMs, precision: 2);
            Assert.True(engine.Snapshot.WaitTargetKeys[50]);

            // Satisfy Left note (50), then finish song -> passed note 1 (48 @ 200ms) must NOT become Miss!
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 50, 90, MidiEventKind.NoteOn));
            clock.AdvanceMs(2100.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(2, engine.Snapshot.PerfectCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        }

        // 2. Switch Right -> Left WHILE WaitingForChord at 500ms (with a note at 200ms already passed)
        {
            SongModel waitSwapSong = new(
                Id: "wait-mid-swap",
                Title: "Wait Mid Swap",
                FilePath: "wait-mid-swap.mid",
                MidiFormat: 1,
                Ppqn: 480,
                DurationMs: 2500.0,
                TotalTicks: 2400,
                ExcludedDrumNoteCount: 0,
                Tracks:
                [
                    new SongTrack(0, "Right", 2, 0, 65, 64, 67, HandAssignment.Right),
                    new SongTrack(1, "Left", 2, 1, 51, 48, 52, HandAssignment.Left)
                ],
                Notes:
                [
                    new SongNote(0, 1, 1, 48, 90, 192, 240, 200.0, 250.0, HandAssignment.Left),
                    new SongNote(1, 0, 0, 64, 90, 480, 240, 500.0, 250.0, HandAssignment.Right),
                    new SongNote(2, 1, 1, 52, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Left)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(waitSwapSong);
            engine.SetMode(PracticeMode.Wait);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            // Wait at 500ms for Right note (64)
            clock.AdvanceMs(600.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Switch to Left while waiting at 500ms -> exits wait without snapping back to 200ms, then waits at 1500ms
            engine.SetHand(PracticeHand.Left);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.False(engine.Snapshot.IsWaitingForChord);
            Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Warmup & zero-alloc verification on Update after hand switch
            clock.AdvanceMs(100.0);
            engine.Update(clock.NowTicks);
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                clock.AdvanceMs(10.0);
                engine.Update(clock.NowTicks);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeBytes);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.True(engine.Snapshot.CurrentSongMs >= 699.0);

            clock.AdvanceMs(900.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(1500.0, engine.Snapshot.CurrentSongMs, precision: 2);
            Assert.True(engine.Snapshot.WaitTargetKeys[52]);
        }

        // 3. SetTrackAssignments & SetSplitPoint mid-song in Wait mode must also advance cursors
        {
            SongModel singleTrack = new(
                Id: "split-mid-wait",
                Title: "Split Mid Wait",
                FilePath: "split-mid-wait.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 2500.0,
                TotalTicks: 2400,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "Piano", 3, 0, 60, 48, 67, HandAssignment.Right)],
                Notes:
                [
                    new SongNote(0, 0, 0, 62, 90, 192, 240, 200.0, 250.0, HandAssignment.Right), // >= 60 Right, < 65 Left
                    new SongNote(1, 0, 0, 67, 90, 192, 240, 200.0, 250.0, HandAssignment.Right),
                    new SongNote(2, 0, 0, 48, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Left)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(singleTrack, splitPoint: 60);
            engine.SetMode(PracticeMode.Wait);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(250.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 90, MidiEventKind.NoteOn));
            clock.AdvanceMs(400.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(600.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Raise split point to 65 (note 0 at 200ms becomes Left) and switch to Left
            engine.SetSplitPoint(65);
            engine.SetHand(PracticeHand.Left);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(600.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // SetTrackAssignments mid-song on multi-track song at 600ms
            var clockMt = new FakePracticeClock();
            var queueMt = new MidiInputQueue();
            var engineMt = new PracticeEngine(clockMt, queueMt);
            engineMt.LoadSong(twoTrackSong);
            engineMt.SetMode(PracticeMode.Wait);
            engineMt.SetHand(PracticeHand.Right);
            engineMt.Play();
            clockMt.AdvanceMs(250.0);
            engineMt.Update(clockMt.NowTicks);
            queueMt.Enqueue(new MidiInputEvent(clockMt.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            clockMt.AdvanceMs(400.0);
            engineMt.Update(clockMt.NowTicks);
            Assert.Equal(600.0, engineMt.Snapshot.CurrentSongMs, precision: 2);

            // Flip track 1 (left note @ 200ms and 1000ms) to Right! Must NOT jump back to 200ms, must stop at 1000ms!
            engineMt.SetTrackAssignments(new Dictionary<int, HandAssignment>
            {
                [0] = HandAssignment.Left,
                [1] = HandAssignment.Right
            });
            engineMt.Update(clockMt.NowTicks);
            Assert.Equal(PracticeState.Playing, engineMt.Snapshot.State);
            Assert.Equal(600.0, engineMt.Snapshot.CurrentSongMs, precision: 2);

            clockMt.AdvanceMs(500.0);
            engineMt.Update(clockMt.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engineMt.Snapshot.State);
            Assert.Equal(1000.0, engineMt.Snapshot.CurrentSongMs, precision: 2);
            Assert.True(engineMt.Snapshot.WaitTargetKeys[50]);
        }
    }

    [Fact]
    public void PlayAlong_MidSongSetHand_DoesNotRetroactivelyExpirePassedInactiveNotes()
    {
        SongModel song = LoadSample("simple_two_hands.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);

        var rightNotes = song.Notes.Where(n => n.TrackIndex == 0).OrderBy(n => n.StartTimeMs).ToList();
        var leftNotes = song.Notes.Where(n => n.TrackIndex == 1).OrderBy(n => n.StartTimeMs).ToList();
        double switchMs = leftNotes[1].StartTimeMs + 250.0;

        engine.Play();
        int rIdx = 0;
        while (engine.Snapshot.CurrentSongMs < switchMs)
        {
            while (rIdx < rightNotes.Count && rightNotes[rIdx].StartTimeMs <= engine.Snapshot.CurrentSongMs + 1.0)
            {
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)rightNotes[rIdx].NoteNumber, 90, MidiEventKind.NoteOn));
                rIdx++;
            }

            clock.AdvanceMs(20.0);
            engine.Update(clock.NowTicks);
        }

        // Switch from Right to Left mid-song: passed Left notes must NOT expire as Miss!
        engine.SetHand(PracticeHand.Left);
        int lIdx = leftNotes.FindIndex(n => n.StartTimeMs >= engine.Snapshot.CurrentSongMs - 1e-6);
        while (engine.Snapshot.State != PracticeState.Completed)
        {
            while (lIdx >= 0 && lIdx < leftNotes.Count && leftNotes[lIdx].StartTimeMs <= engine.Snapshot.CurrentSongMs + 1.0)
            {
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)leftNotes[lIdx].NoteNumber, 90, MidiEventKind.NoteOn));
                lIdx++;
            }

            clock.AdvanceMs(20.0);
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
    }

    [Fact]
    public void SeekToMs_BackwardToStartAndMidSong_RewindsGradesWrongNotesAndCombo_WithZeroAllocations()
    {
        SongModel song = new(
            Id: "seek-rewind",
            Title: "Seek Rewind",
            FilePath: "seek-rewind.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 3000.0,
            TotalTicks: 2880,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 3, 0, 62, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 90, 1920, 240, 2000.0, 250.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 960, 2000.0, 3000.0, 2, 4)
            ]);

        // 1. PlayAlong: miss note 0 + hit wrong note -> SeekToMs(0.0) without Restart() -> clean replay = 100%
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(song);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            clock.AdvanceMs(300.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn)); // wrong note
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.MissCount);
            Assert.Equal(1, engine.Snapshot.WrongNoteCount);
            Assert.Equal(1, engine.Snapshot.WrongNoteMarkers.Length);

            // Warmup rewind path and verify zero-alloc backward SeekToMs(0.0)
            engine.SeekToMs(0.0);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteMarkers.Length);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

            // Replay all 3 notes cleanly
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            clock.AdvanceMs(1000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            clock.AdvanceMs(1000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(3, engine.Snapshot.PerfectCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        }

        // 2. PlayAlong mid-song backward seek to 900ms: keeps note 0 (Perfect), resets note 1 (Miss) & wrong note >= 900ms
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(song);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);

            clock.AdvanceMs(1250.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(1, engine.Snapshot.MissCount);
            Assert.Equal(1, engine.Snapshot.WrongNoteCount);

            engine.SeekToMs(900.0);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(1, engine.Snapshot.Combo);
            Assert.Equal(0, engine.Snapshot.WrongNoteMarkers.Length);
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            // Zero-alloc steady-state Update after backward seek
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5; i++)
            {
                clock.AdvanceMs(10.0);
                engine.Update(clock.NowTicks);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeBytes);

            // Play note 1 cleanly at 1000ms
            clock.AdvanceMs(50.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(2, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }

        // 3. Wait mode: backward SeekToMs(0.0) re-awaits note 0 instead of skipping it
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(song);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.Wait);
            engine.Play();

            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 60, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(1200.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(1000.0, engine.Snapshot.CurrentSongMs, precision: 2);

            engine.SeekToMs(0.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 2);
            Assert.True(engine.Snapshot.WaitTargetKeys[60]);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(0, engine.Snapshot.PerfectCount);
        }

        // 4. Wait mode mid-song rewind: verifies Combo, MaxCombo, BarMistakeCounts, and same-ms wrong-note ordering
        {
            SongModel fourNoteSong = new(
                Id: "seek-combo-bar",
                Title: "Seek Combo Bar",
                FilePath: "seek-combo-bar.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 4000.0,
                TotalTicks: 3840,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "Piano", 4, 0, 62, 60, 65, HandAssignment.Right)],
                Notes:
                [
                    new SongNote(0, 0, 0, 60, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                    new SongNote(1, 0, 0, 62, 90, 480, 240, 500.0, 250.0, HandAssignment.Right),
                    new SongNote(2, 0, 0, 64, 90, 1920, 240, 2000.0, 250.0, HandAssignment.Right),
                    new SongNote(3, 0, 0, 65, 90, 2400, 240, 2500.0, 250.0, HandAssignment.Right)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars:
                [
                    new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                    new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
                ]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(fourNoteSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.Wait);
            engine.Play();

            // Satisfy Note 0 (0ms) -> Combo=1
            engine.Update(clock.NowTicks);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 60, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(500.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Wrong note at 500ms (Bar 1) BEFORE satisfying Note 1 (500ms) -> Combo=1 after Note 1
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 70, 0, MidiEventKind.NoteOff));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 2, 0x90, 62, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 3, 0x80, 62, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(1501.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.Equal(2000.0, engine.Snapshot.CurrentSongMs, precision: 2);

            // Satisfy Note 2 (2000ms) -> Combo=2, MaxCombo=2, then wrong note at 2500ms (Bar 2) -> Combo=0
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 64, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(500.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(2500.0, engine.Snapshot.CurrentSongMs, precision: 2);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 71, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 71, 0, MidiEventKind.NoteOff));
            engine.Update(clock.NowTicks);
            Assert.Equal(2, engine.Snapshot.WrongNoteCount);
            Assert.Equal(0, engine.Snapshot.Combo);
            Assert.Equal(2, engine.Snapshot.MaxCombo);

            // Seek backward to 1900ms (keeps Bar 1 notes + Bar 1 wrong note @500ms; removes Note 2 & Bar 2 wrong note @2500ms)
            engine.SeekToMs(1900.0);
            Assert.Equal(2, engine.Snapshot.PerfectCount);
            Assert.Equal(1, engine.Snapshot.WrongNoteCount);
            Assert.Equal(1, engine.Snapshot.Combo);
            Assert.Equal(1, engine.Snapshot.MaxCombo);
            Assert.Equal(1, engine.Snapshot.WrongNoteMarkers.Length);

            // Replay Note 2 (2000ms) and Note 3 (2500ms) cleanly -> CompleteRun reflects only Bar 1's 1 wrong note!
            clock.AdvanceMs(200.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 64, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(501.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
            Assert.True(engine.Snapshot.WaitTargetKeys[65]);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
            queue.Enqueue(new MidiInputEvent(clock.NowTicks + 1, 0x80, 65, 0, MidiEventKind.NoteOff));
            clock.AdvanceMs(1600.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            PracticeRunResult result = engine.LastRunResult!;
            Assert.Equal(4, result.PerfectCount);
            Assert.Equal(1, result.WrongNoteCount);
            Assert.Equal(3, result.MaxCombo);
            IReadOnlyList<BarMistake> mistakes = result.GetTopMistakeBars();
            Assert.Single(mistakes);
            Assert.Equal(new BarMistake(1, 1), mistakes[0]);
        }
    }

    [Fact]
    public void SeekToMs_BackwardRewind_ReplaysEarlyHitLateHitAndOutOfOrderNotesByEventSequence_WithZeroAllocations()
    {
        SongModel threeNoteSong = new(
            Id: "seek-sequence-replay",
            Title: "Seek Sequence Replay",
            FilePath: "seek-sequence.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 3, 0, 62, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 480, 240, 500.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 480, 2000.0, 2500.0, 1, 4)
            ]);

        // Warmup SeekToMs & Update paths before measuring thread allocations.
        {
            var warmClock = new FakePracticeClock();
            var warmQueue = new MidiInputQueue();
            var warmEngine = new PracticeEngine(warmClock, warmQueue);
            warmEngine.LoadSong(threeNoteSong);
            warmEngine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            warmEngine.SetMode(PracticeMode.PlayAlong);
            warmEngine.Play();
            warmClock.AdvanceMs(450.0);
            warmQueue.Enqueue(new MidiInputEvent(warmClock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            warmEngine.Update(warmClock.NowTicks);
            warmClock.AdvanceMs(10.0);
            warmQueue.Enqueue(new MidiInputEvent(warmClock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
            warmEngine.Update(warmClock.NowTicks);
            warmClock.AdvanceMs(740.0);
            warmEngine.Update(warmClock.NowTicks);
            warmEngine.SeekToMs(800.0);
            warmClock.AdvanceMs(10.0);
            warmEngine.Update(warmClock.NowTicks);
        }

        // 1. P4a / P4c: Early hit (450ms) on Note 0 (500ms) followed by wrong note (460ms) -> SeekToMs(800ms)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(threeNoteSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            clock.AdvanceMs(450.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.Combo);

            clock.AdvanceMs(10.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(0, engine.Snapshot.Combo);
            Assert.Equal(1, engine.Snapshot.MaxCombo);

            clock.AdvanceMs(740.0); // 1200ms -> Note 1 expires as Miss
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.MissCount);

            long beforeSeekBytes = GC.GetAllocatedBytesForCurrentThread();
            engine.SeekToMs(800.0);
            long afterSeekBytes = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, afterSeekBytes - beforeSeekBytes);
            Assert.Equal(0, engine.Snapshot.Combo);
            Assert.Equal(1, engine.Snapshot.MaxCombo);

            long beforeUpdateBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5; i++)
            {
                clock.AdvanceMs(10.0);
                engine.Update(clock.NowTicks);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeUpdateBytes);

            clock.AdvanceMs(150.0); // 1000ms -> Note 1
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(500.0); // 1500ms -> Note 2
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(2, engine.Snapshot.Combo);
            Assert.Equal(2, engine.Snapshot.MaxCombo);
            Assert.Equal(2, engine.LastRunResult!.MaxCombo);
        }

        // 2. P4b: Wrong note (550ms) followed by late hit (600ms) on Note 0 (500ms) -> SeekToMs(800ms)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(threeNoteSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            clock.AdvanceMs(550.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(0, engine.Snapshot.Combo);

            clock.AdvanceMs(50.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(1, engine.Snapshot.Combo);

            clock.AdvanceMs(600.0); // 1200ms -> Note 1 expires as Miss
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.MissCount);

            engine.SeekToMs(800.0);
            Assert.Equal(1, engine.Snapshot.Combo);
            Assert.Equal(1, engine.Snapshot.MaxCombo);

            clock.AdvanceMs(200.0); // 1000ms -> Note 1
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(500.0); // 1500ms -> Note 2
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(3, engine.LastRunResult!.MaxCombo);
        }

        // 3. Out-of-order note grading: Note 1 (520ms) hit early at 500ms before Note 0 (500ms) expires as Miss at 651ms
        {
            SongModel outOfOrderSong = new(
                Id: "seek-out-of-order",
                Title: "Seek Out Of Order",
                FilePath: "seek-out-of-order.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 2500.0,
                TotalTicks: 2400,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "Piano", 3, 0, 62, 60, 64, HandAssignment.Right)],
                Notes:
                [
                    new SongNote(0, 0, 0, 60, 90, 480, 240, 500.0, 250.0, HandAssignment.Right),
                    new SongNote(1, 0, 0, 62, 90, 499, 240, 520.0, 250.0, HandAssignment.Right),
                    new SongNote(2, 0, 0, 64, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars:
                [
                    new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                    new BarMarker(2, 1920, 480, 2000.0, 2500.0, 1, 4)
                ]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(outOfOrderSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            clock.AdvanceMs(500.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn)); // Note 1 hit first
            engine.Update(clock.NowTicks);
            Assert.Equal(1, engine.Snapshot.Combo);

            clock.AdvanceMs(160.0); // 660ms -> Note 0 expires as Miss AFTER Note 1 was hit
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(0, engine.Snapshot.Combo);

            clock.AdvanceMs(500.0); // 1160ms -> Note 2 expires as Miss
            engine.Update(clock.NowTicks);
            Assert.Equal(2, engine.Snapshot.MissCount);

            engine.SeekToMs(800.0);
            Assert.Equal(0, engine.Snapshot.Combo);
            Assert.Equal(1, engine.Snapshot.MaxCombo);

            clock.AdvanceMs(200.0); // 1000ms -> Note 2 hit cleanly
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1600.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(1, engine.Snapshot.Combo);
            Assert.Equal(1, engine.LastRunResult!.MaxCombo);
        }

        // 4. Large replay (>32 events) exercises heapsort path with 0 allocations on SeekToMs
        {
            const int noteCount = 40;
            var notes = new SongNote[noteCount];
            for (int i = 0; i < noteCount; i++)
            {
                notes[i] = new SongNote(i, 0, 0, 60 + (i % 12), 90, i * 240, 120, i * 250.0, 125.0, HandAssignment.Right);
            }

            SongModel largeSong = new(
                Id: "seek-large-replay",
                Title: "Seek Large Replay",
                FilePath: "seek-large.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: noteCount * 250.0 + 500.0,
                TotalTicks: noteCount * 240 + 480,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "Piano", noteCount, 0, 65, 60, 71, HandAssignment.Right)],
                Notes: notes,
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(largeSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            for (int i = 0; i < 36; i++)
            {
                if (i == 20)
                {
                    // Wrong note right before note 20's timestamp
                    queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 80, 90, MidiEventKind.NoteOn));
                    engine.Update(clock.NowTicks);
                }

                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);
                clock.AdvanceMs(250.0);
            }

            engine.Update(clock.NowTicks);
            long beforeLargeSeek = GC.GetAllocatedBytesForCurrentThread();
            engine.SeekToMs(34 * 250.0);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeLargeSeek);
            Assert.Equal(14, engine.Snapshot.Combo);
            Assert.Equal(20, engine.Snapshot.MaxCombo);
        }
    }

    [Fact]
    public void InputQueueClear_ClearsHeldInputKeysAndSustainImmediatelyInAllStates_WithoutClearingHeldKeysWhileConnected()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);

        // 1. Stopped & connected: holding NoteOn(60) + sustain keeps ActiveInputKeys[60] true across updates.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(engine.Snapshot.IsSustainPressed);

        clock.AdvanceMs(50.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.True(engine.Snapshot.IsSustainPressed);

        // Queue clear while Stopped -> clears ActiveInputKeys and IsSustainPressed with 0 allocations.
        queue.Clear(resetSustainState: true);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        engine.Update(clock.NowTicks);
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfter - allocBefore);
        Assert.False(engine.Snapshot.ActiveInputKeys[60]);
        Assert.False(engine.Snapshot.IsSustainPressed);

        // 2. Playing & Paused: Clear immediately clears held keys without requiring Stop().
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 100, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 127, MidiEventKind.Sustain));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.True(engine.Snapshot.ActiveInputKeys[64]);

        queue.Clear(resetSustainState: true);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.ActiveInputKeys[64]);
        Assert.False(engine.Snapshot.IsSustainPressed);

        engine.Pause();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.True(engine.Snapshot.ActiveInputKeys[67]);

        // Clear followed by a post-clear NoteOn (e.g. QWERTY fallback) clears old key 67 and preserves new key 62.
        queue.Clear(resetSustainState: true);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 96, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[67]);
        Assert.True(engine.Snapshot.ActiveInputKeys[62]);

        // 3. WaitingForChord: disconnecting while pre-holding the target pitch clears ActiveInputKeys so re-plugging accepts a fresh NoteOn.
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        int awaitedPitch = song.Notes[0].NoteNumber;
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)awaitedPitch, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[awaitedPitch]);

        engine.Play();
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.ActiveInputKeys[awaitedPitch]);

        queue.Clear(resetSustainState: true);
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.ActiveInputKeys[awaitedPitch]);

        // Fresh NoteOn after reconnect satisfies the awaited Wait chord.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)awaitedPitch, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
    }

    [Fact]
    public void ConcurrentClearAndEnqueue_WithEngineUpdate_NeverLeaksPreClearOrDropsPostClearEvents_ZeroAlloc()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var liveClock = StopwatchClock.Shared;
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(liveClock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 1);

        // Stress Stopped and Playing states (>= 25,000 iterations total).
        RunClearRaceStress(engine, queue, liveClock, iterations: 5_000);

        engine.Play();
        RunClearRaceStress(engine, queue, liveClock, iterations: 25_000);

        // Verify zero managed heap allocations during steady-state PracticeEngine.Update (deterministic FakePracticeClock).
        var detClock = new FakePracticeClock();
        var detQueue = new MidiInputQueue();
        var detEngine = new PracticeEngine(detClock, detQueue);
        detEngine.LoadSong(song);
        detEngine.SetMode(PracticeMode.Listen);
        detEngine.SetCountInEnabled(false);
        detEngine.Play();

        // Warm up JIT and internal buffers.
        detQueue.Enqueue(new MidiInputEvent(detClock.NowTicks, 0x90, 48, 100, MidiEventKind.NoteOn));
        detQueue.Clear(resetSustainState: true);
        detQueue.Enqueue(new MidiInputEvent(detClock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        detEngine.Update(detClock.NowTicks);

        bool failed = false;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++)
        {
            detClock.AdvanceMs(2.0);
            detQueue.Enqueue(new MidiInputEvent(detClock.NowTicks, 0x90, 48, 100, MidiEventKind.NoteOn));
            detQueue.Clear(resetSustainState: true);
            detQueue.Enqueue(new MidiInputEvent(detClock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
            detEngine.Update(detClock.NowTicks);
            if (detEngine.Snapshot.ActiveInputKeys[48] || !detEngine.Snapshot.ActiveInputKeys[60])
            {
                failed = true;
            }
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.False(failed);
        Assert.Equal(0L, allocAfter - allocBefore);
    }

    private static void RunClearRaceStress(
        PracticeEngine engine,
        MidiInputQueue queue,
        IPracticeClock clock,
        int iterations)
    {
        int phase = 0; // 0 = idle, 1 = spin Update, 2 = settle one Update then return to 0
        bool stop = false;
        int leakedPreClear = 0;
        int lostPostClear = 0;

        var consumer = new Thread(() =>
        {
            while (true)
            {
                int currentPhase = Volatile.Read(ref phase);
                if (currentPhase == 1)
                {
                    engine.Update(clock.NowTicks);
                }
                else if (currentPhase == 2)
                {
                    engine.Update(clock.NowTicks);
                    Volatile.Write(ref phase, 0);
                }
                else if (Volatile.Read(ref stop))
                {
                    break;
                }
                else
                {
                    Thread.SpinWait(1);
                }
            }
        })
        {
            IsBackground = true
        };

        consumer.Start();
        try
        {
            for (int i = 0; i < iterations; i++)
            {
                Volatile.Write(ref phase, 1);

                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 100, MidiEventKind.NoteOn));
                queue.Clear(resetSustainState: true);
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));

                Volatile.Write(ref phase, 2);
                while (Volatile.Read(ref phase) != 0)
                {
                    Thread.SpinWait(1);
                }

                if (engine.Snapshot.ActiveInputKeys[48])
                {
                    leakedPreClear++;
                }

                if (!engine.Snapshot.ActiveInputKeys[60])
                {
                    lostPostClear++;
                }
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            consumer.Join();
        }

        Assert.Equal(0, leakedPreClear);
        Assert.Equal(0, lostPostClear);
    }

    [Fact]
    public void CountIn_PositiveLatencyOffset_EarlyTapOutsideShiftedWindow_IsIgnoredWithoutWrongNote()
    {
        SongModel song = new(
            Id: "countin-pos-latency",
            Title: "Count-In Positive Latency",
            FilePath: "countin-pos-latency.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);

        // Positive LatencyOffsetMs = +100ms, OkMs = 150ms -> earliest valid pre-Beat-1 tap is 50ms before Beat 1.
        var settings = new AppSettings { LatencyOffsetMs = 100.0, PerfectMs = 50, GoodMs = 100, OkMs = 150 };

        // 1. Tap 100ms before Beat 1 -> effective deltaRealMs = -200ms (outside -150ms) -> ignored during count-in (no WrongNote).
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: settings);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetCountInEnabled(true);
            engine.Play();

            clock.AdvanceMs(1900.0); // remainingRealMs = 100ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
        }

        // 2. Tap 30ms before Beat 1 -> effective deltaRealMs = -130ms (inside [-150, +150]) -> grades as OK cleanly.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: settings);
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetCountInEnabled(true);
            engine.Play();

            clock.AdvanceMs(1970.0); // remainingRealMs = 30ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(NoteGrade.OK, engine.Snapshot.NoteGrades[0]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeekToMs_WhileStoppedThenPlay_StartsPlaybackAtSeekedPosition(bool countInEnabled)
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(countInEnabled);

        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        engine.SeekToMs(2000.0);
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        Assert.Equal(2000.0, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.Play();
        if (countInEnabled)
        {
            Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
            clock.AdvanceMs(2000.0); // 1-bar count-in at 120 BPM 4/4
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CurrentSongMs, 1999.0, 2001.0);

        // Stop clears seeked-while-stopped position and returns to 0 ms.
        engine.Stop();
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
        engine.Play();
        if (countInEnabled)
        {
            clock.AdvanceMs(2000.0);
            engine.Update(clock.NowTicks);
        }
        Assert.InRange(engine.Snapshot.CurrentSongMs, 0.0, 1.0);
    }

    [Fact]
    public void SetLoopBars_WhilePlayingInsideNewLoopRange_ResetsPreLoopMissesAndGrades()
    {
        SongModel song = new(
            Id: "loop-inside-reset",
            Title: "Loop Inside Reset",
            FilePath: "loop-inside-reset.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 6000.0,
            TotalTicks: 5760,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 61, 60, 62, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),       // Bar 1
                new SongNote(1, 0, 0, 62, 90, 2400, 480, 2500.0, 500.0, HandAssignment.Right)  // Bar 2
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, 3840, 1920, 4000.0, 6000.0, 4, 4)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 90.0, startTempoPercent: 75);
        engine.Play();

        // Advance into Bar 2 (2100ms), missing Bar 1 note 0 and playing a wrong note.
        clock.AdvanceMs(2100.0 / 0.75);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 70, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.WrongNoteCount);

        // Enable loop covering Bars 2..3 while already at 2100ms inside Bar 2.
        engine.SetLoopBars(2, 3);
        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(2000.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // Play Bar 2 note (2500ms) cleanly and finish the loop pass -> 100% accuracy and SpeedTrainer advances +5%.
        clock.AdvanceMs(500.0 / 0.75);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(3600.0 / 0.75);
        engine.Update(clock.NowTicks);
        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        Assert.Equal(80, engine.TempoPercent);
    }

    [Fact]
    public void CompleteRun_WithPendingNotes_ReportsOnlyGradedNotesAndCompletesCleanly()
    {
        SongModel song = LoadSample("c_major_scale.mid");
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();

        // Hit only the first note, leaving all remaining notes Pending.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)song.Notes[0].NoteNumber, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        PracticeRunResult? completedRun = null;
        engine.RunCompleted += r => completedRun = r;

        PracticeRunResult? result = engine.CompleteRun();
        Assert.NotNull(result);
        Assert.Same(result, completedRun);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Equal(1, result!.PerfectCount);
        Assert.Equal(0, result.MissCount);
        Assert.Equal(1, result.TotalExpectedNotes);
        Assert.Equal(100.0, result.AccuracyPercent, precision: 2);
    }

    [Fact]
    public void AutoPlayInactiveHand_Over256SimultaneousNotes_EvictsEarliestWithoutThrowingOrLeaking()
    {
        const int noteCount = 300;
        var notes = new SongNote[noteCount];
        for (int i = 0; i < noteCount; i++)
        {
            notes[i] = new SongNote(
                i,
                0,
                0,
                21 + (i % 88),
                80,
                0,
                480 + (i * 2),
                0.0,
                500.0 + (i * 2.0),
                HandAssignment.Left);
        }

        SongModel denseSong = new(
            Id: "dense-autoplay",
            Title: "Dense Autoplay",
            FilePath: "dense.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "LH", noteCount, 0, 60, 21, 108, HandAssignment.Left)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, midiOutput: output);
        engine.LoadSong(denseSong);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();

        clock.AdvanceMs(10.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(300, output.SentMessages.Count(m => m.Kind == "NoteOn"));

        clock.AdvanceMs(2500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.True(output.SendAllNotesOffCount > 0);
    }

    [Fact]
    public void WaitMode_ZeroDurationSong_CompletesCleanlyAfterChordSatisfied()
    {
        // Wait-mode zero-duration song: TrackId=0, Channel=0
        SongModel zeroDurationSong = new(
            Id: "zero-duration-wait",
            Title: "Zero Duration Wait",
            FilePath: "zero-wait.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 0.0,
            TotalTicks: 0,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, (byte)90, 0, 0, 0.0, 0.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(zeroDurationSong);
        engine.SetMode(PracticeMode.Wait);
        engine.Play();

        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        clock.AdvanceMs(10.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(1, engine.LastRunResult!.PerfectCount);
    }

    [Fact]
    public void PlayAlong_ZeroActiveHandNotes_CompletesWithZeroExpectedNotes()
    {
        SongModel leftOnlySong = new(
            Id: "zero-active-hand",
            Title: "Left Only",
            FilePath: "left-only.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 1000.0,
            TotalTicks: 960,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "LH", 1, 0, 48, 48, 48, HandAssignment.Left)],
            Notes: [new SongNote(0, 0, 0, 48, 90, 0, 480, 0.0, 500.0, HandAssignment.Left)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(leftOnlySong);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);
        engine.Play();

        clock.AdvanceMs(1050.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(0, engine.LastRunResult!.TotalExpectedNotes);
        Assert.Equal(0, engine.LastRunResult.MissCount);
        Assert.Equal(0.0, engine.LastRunResult.AccuracyPercent, precision: 2);
    }

    [Fact]
    public void SeekToMs_WhileStoppedOrForwardMidSong_DoesNotExpireSkippedPreSeekNotesAsMiss()
    {
        SongModel fourBarSong = new(
            Id: "seek-forward-skip",
            Title: "Seek Forward Skip",
            FilePath: "seek-forward-skip.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 8000.0,
            TotalTicks: 7680,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 4, 0, 62, 60, 65, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),          // Bar 1
                new SongNote(1, 0, 0, 62, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right),    // Bar 2
                new SongNote(2, 0, 0, 64, 90, 3840, 480, 4000.0, 500.0, HandAssignment.Right),    // Bar 3
                new SongNote(3, 0, 0, 65, 90, 5760, 480, 6000.0, 500.0, HandAssignment.Right)     // Bar 4
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, 3840, 1920, 4000.0, 6000.0, 4, 4),
                new BarMarker(4, 5760, 1920, 6000.0, 8000.0, 4, 4)
            ]);

        // 1. Seek while Stopped to Bar 3 (4000ms), then Play() and play Bars 3-4 cleanly -> 100%, MissCount == 0.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(fourBarSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);

            engine.SeekToMs(4000.0);
            engine.Play();

            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(2000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(2100.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(2, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        }

        // 2. Forward SeekToMs mid-song while Playing, then backward SeekToMs(0) re-enables Bar 1 grading.
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(fourBarSong);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
            engine.SetMode(PracticeMode.PlayAlong);
            engine.Play();

            // Hit Bar 1 note cleanly, then seek forward to 3900ms (skipping Bar 2 note at 2000ms).
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            engine.SeekToMs(3900.0);
            clock.AdvanceMs(100.0); // 4000ms -> Bar 3
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(2000.0); // 6000ms -> Bar 4
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(2100.0); // complete
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(3, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);

            // Backward seek to 0ms re-enables grading on Bar 1..4
            engine.SeekToMs(0.0);
            engine.Play();
            for (int i = 0; i < fourBarSong.Notes.Count; i++)
            {
                if (i > 0)
                {
                    clock.AdvanceMs(2000.0);
                }

                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)fourBarSong.Notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
                engine.Update(clock.NowTicks);
            }

            clock.AdvanceMs(2100.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(4, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        }
    }

    [Fact]
    public void SetMode_PlayAlongToWait_WithPendingNoteInOkWindow_DoesNotExpireSkippedNoteAsMiss()
    {
        SongModel song = new(
            Id: "playalong-to-wait",
            Title: "PlayAlong To Wait",
            FilePath: "playalong-to-wait.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 2, 0, 61, 60, 62, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 90, 480, 240, 500.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 480, 2000.0, 2500.0, 1, 4)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();

        // Advance to 550ms: note 0 (500ms) is still Pending inside the 150ms OK window.
        clock.AdvanceMs(550.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

        // Switch PlayAlong -> Wait at 550ms; note 0 is skipped by Wait mode and must NOT expire as Miss later.
        engine.SetMode(PracticeMode.Wait);
        clock.AdvanceMs(1000.0); // 1550ms -> Wait stops at note 1 (1500ms)
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[62]);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(1200.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.PerfectCount);
        Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
    }

    [Fact]
    public void SetHand_DuringPlayingAfterClockAdvance_RefreshesSongTimeAndDoesNotMissPassedInactiveNotes()
    {
        // Two-track song: Track 1 (Left) at 200ms, Track 0 (Right) at 1500ms
        SongModel twoTrackSong = new(
            Id: "sethand-clock-advance",
            Title: "SetHand Clock Advance",
            FilePath: "sethand-clock.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 64, 64, 64, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 1, 49, 48, 50, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 1, 1, 48, 90, 192, 240, 200.0, 250.0, HandAssignment.Left),
                new SongNote(1, 0, 0, 64, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right),
                new SongNote(2, 1, 1, 50, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 480, 2000.0, 2500.0, 1, 4)
            ]);

        // 1. SetHand after clock advance before Update()
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(twoTrackSong);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();
            engine.Update(clock.NowTicks);

            // Advance clock past Left note (200ms + 150ms OK window) WITHOUT calling Update first.
            clock.AdvanceMs(500.0);
            engine.SetHand(PracticeHand.Left);
            engine.Update(clock.NowTicks);

            // Play remaining Left note at 1500ms cleanly
            clock.AdvanceMs(1000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 50, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(100.0, engine.LastRunResult!.AccuracyPercent, precision: 2);
        }

        // 2. SetTrackAssignments after clock advance before Update()
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(twoTrackSong);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(500.0);
            engine.SetTrackAssignments(new Dictionary<int, HandAssignment>
            {
                [0] = HandAssignment.Left,
                [1] = HandAssignment.Right
            });
            engine.Update(clock.NowTicks);

            // Track 1 (now Right) note at 1500ms
            clock.AdvanceMs(1000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 50, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
        }

        // 3. SetSplitPoint on single-track song after clock advance before Update()
        {
            SongModel singleTrack = new(
                Id: "split-clock-advance",
                Title: "Split Clock Advance",
                FilePath: "split-clock.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 2500.0,
                TotalTicks: 2400,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "Piano", 2, 0, 62, 60, 64, HandAssignment.Right)],
                Notes:
                [
                    new SongNote(0, 0, 0, 60, 90, 192, 240, 200.0, 250.0, HandAssignment.Left),   // <62 Left, >=60 Right
                    new SongNote(1, 0, 0, 64, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars:
                [
                    new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                    new BarMarker(2, 1920, 480, 2000.0, 2500.0, 1, 4)
                ]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(singleTrack, splitPoint: 62); // note 0 (60) starts Left
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(500.0);
            engine.SetSplitPoint(58); // note 0 (60) becomes Right in the past
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1000.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
        }
    }

    [Fact]
    public void LoadSong_AfterSpeedTrainerPasses_ResetsSpeedTrainerEnabledAndPassCounters()
    {
        SongModel songA = new(
            Id: "speed-song-a",
            Title: "Speed Song A",
            FilePath: "speed-a.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        SongModel songB = LoadSample("c_major_scale.mid");

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(songA);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 1);
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 85.0, startTempoPercent: 75);
        engine.Play();

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(2100.0 / 0.75);
        engine.Update(clock.NowTicks);

        Assert.True(engine.SpeedTrainer.IsEnabled);
        Assert.Equal(1, engine.SpeedTrainer.CleanPassCount);
        Assert.Equal(100.0, engine.SpeedTrainer.LastPassAccuracyPercent);
        Assert.Equal(80, engine.TempoPercent);

        engine.LoadSong(songB);

        Assert.False(engine.SpeedTrainer.IsEnabled);
        Assert.Equal(0, engine.SpeedTrainer.CleanPassCount);
        Assert.Equal(0, engine.SpeedTrainer.EvaluatedPassCount);
        Assert.Null(engine.SpeedTrainer.LastPassAccuracyPercent);
        Assert.Equal(85.0, engine.SpeedTrainer.ThresholdPercent);
        Assert.False(engine.Snapshot.IsSpeedTrainerEnabled);
        Assert.Equal(0, engine.Snapshot.SpeedTrainerCleanPassCount);
        Assert.Null(engine.Snapshot.LastPassAccuracyPercent);
    }

    [Fact]
    public void SyncSnapshot_MonotonicBarCursor_MatchesBinarySearchAcrossPlaybackSeekLoopRestartAndSongSwitch()
    {
        SongModel tempoMeterSong = LoadSample("tempo_and_meter_changes.mid");
        SongModel shortSong = LoadSample("c_major_scale.mid");

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(tempoMeterSong);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();

        void AssertBarMatchesBinarySearch()
        {
            BarMarker expected = MetronomeScheduler.FindBarAtSongMs(tempoMeterSong.BarsSpan, engine.Snapshot.CurrentSongMs);
            Assert.Equal(expected.BarNumber, engine.Snapshot.CurrentBarNumber);
            Assert.Equal(expected.Numerator, engine.Snapshot.ActiveTimeSignatureNumerator);
            Assert.Equal(expected.Denominator, engine.Snapshot.ActiveTimeSignatureDenominator);
        }

        // Forward playback through all meter changes + 0-alloc check
        engine.Update(clock.NowTicks);
        double stepMs = Math.Max(50.0, (tempoMeterSong.DurationMs - 100.0) / 30.0);
        long allocBytes = 0;
        for (int step = 0; step < 30; step++)
        {
            clock.AdvanceMs(stepMs);
            long before = GC.GetAllocatedBytesForCurrentThread();
            engine.Update(clock.NowTicks);
            allocBytes += GC.GetAllocatedBytesForCurrentThread() - before;
            AssertBarMatchesBinarySearch();
        }

        Assert.Equal(0L, allocBytes);

        // Forward and backward seeks
        engine.SeekToMs(tempoMeterSong.Bars[^1].StartTimeMs + 50.0);
        AssertBarMatchesBinarySearch();
        engine.SeekToMs(tempoMeterSong.Bars[1].StartTimeMs + 50.0);
        AssertBarMatchesBinarySearch();

        // 1-bar loop wrap and Restart
        engine.SetLoopBars(3, 3);
        clock.AdvanceMs(5000.0);
        engine.Update(clock.NowTicks);
        AssertBarMatchesBinarySearch();

        engine.Restart();
        AssertBarMatchesBinarySearch();

        engine.Stop();
        AssertBarMatchesBinarySearch();

        // Switching to a different song resets bar cursor cleanly
        engine.LoadSong(shortSong);
        Assert.Equal(1, engine.Snapshot.CurrentBarNumber);
        engine.SeekToMs(shortSong.Bars[^1].StartTimeMs + 10.0);
        Assert.Equal(shortSong.Bars[^1].BarNumber, engine.Snapshot.CurrentBarNumber);
    }

    [Fact]
    public void PracticeRenderSnapshot_DecayFlashes_ActiveFlagFastPathHandlesAllEdgeCases()
    {
        var snapshot = new PracticeRenderSnapshot();

        // Idle no-op + <= 0 + NaN delta safety
        snapshot.DecayFlashes(50.0);
        snapshot.DecayFlashes(0.0);
        snapshot.DecayFlashes(-10.0);
        snapshot.DecayFlashes(double.NaN);
        Assert.Equal(0.0f, snapshot.HitFlashIntensity);
        Assert.Equal(0.0f, snapshot.MissFlashIntensity);

        // Out-of-range pitch does not mark active key flash or throw
        snapshot.TriggerHitFlash(-1, NoteGrade.Perfect);
        snapshot.TriggerMissFlash(128);
        Assert.Equal(1.0f, snapshot.HitFlashIntensity);
        Assert.Equal(1.0f, snapshot.MissFlashIntensity);
        snapshot.DecayFlashes(100.0);
        Assert.InRange(snapshot.HitFlashIntensity, 0.49f, 0.51f);
        Assert.InRange(snapshot.MissFlashIntensity, 0.49f, 0.51f);

        // Trigger valid keys, partial decay, re-trigger, full decay to 0, then clear
        snapshot.TriggerHitFlash(60, NoteGrade.Good);
        snapshot.TriggerMissFlash(64);
        Assert.Equal(1.0f, snapshot.KeyHitFlash[60]);
        Assert.Equal(1.0f, snapshot.KeyHitFlash[64]);

        snapshot.DecayFlashes(100.0); // step = 0.5
        Assert.InRange(snapshot.KeyHitFlash[60], 0.49f, 0.51f);
        Assert.InRange(snapshot.KeyHitFlash[64], 0.49f, 0.51f);

        snapshot.TriggerHitFlash(60, NoteGrade.Perfect);
        Assert.Equal(1.0f, snapshot.KeyHitFlash[60]);

        snapshot.DecayFlashes(250.0); // decays both 60 and 64 completely to 0
        Assert.Equal(0.0f, snapshot.KeyHitFlash[60]);
        Assert.Equal(0.0f, snapshot.KeyHitFlash[64]);

        // Subsequent decay with no active flashes leaves everything at 0
        snapshot.DecayFlashes(50.0);
        Assert.Equal(0.0f, snapshot.KeyHitFlash[60]);

        // ClearTransientFeedback / ResetRunVisualFeedback clears active flashes
        snapshot.TriggerHitFlash(72, NoteGrade.OK);
        snapshot.ResetRunVisualFeedback();
        Assert.Equal(0.0f, snapshot.KeyHitFlash[72]);
        snapshot.DecayFlashes(50.0);
        Assert.Equal(0.0f, snapshot.KeyHitFlash[72]);
    }

    [Fact]
    public void PlayAlong_MidSongSetHand_FutureNewlyActiveNoteRemainsGradableAndHonorsCompletionOkWindow()
    {
        static SongModel BuildTwoHandSwitchSong() => new(
            Id: "mid-song-sethand",
            Title: "Mid-Song SetHand",
            FilePath: "mid-song-sethand.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 1010.0,
            TotalTicks: 970,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 72, 72, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 48, 48, 48, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 72, 90, 0, 10, 0.0, 10.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 960, 10, 1000.0, 10.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        // Scenario A: future newly-active Left note remains gradable on exact hit after SetHand(Left) at 950ms
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(BuildTwoHandSwitchSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            clock.AdvanceMs(50.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
            Assert.Equal(1, engine.Snapshot.MissCount);
        }

        // Scenario B (100% tempo): song stays Playing inside Note 1's [850, 1150] OK window and completes only after 1150ms
        {
            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock);
            engine.LoadSong(BuildTwoHandSwitchSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            clock.AdvanceMs(70.0); // 1020 ms song (< 1150 ms)
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            clock.AdvanceMs(140.0); // 1160 ms song (> 1150 ms)
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(2, engine.Snapshot.MissCount);
        }

        // Scenario B (25% tempo): windowSlackMs = 150 * 0.25 = 37.5 ms -> completion at 1037.5 ms song
        {
            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock);
            engine.LoadSong(BuildTwoHandSwitchSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.SetTempoPercent(25);
            engine.Play();

            clock.AdvanceMs(3800.0); // 950 ms song
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            clock.AdvanceMs(280.0); // 1020 ms song (< 1037.5 ms)
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            clock.AdvanceMs(80.0); // 1040 ms song (> 1037.5 ms)
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
        }
    }

    [Fact]
    public void PlayAlong_MidSongSetTrackAssignmentsAndSetSplitPoint_FutureNewlyActiveNotesRemainGradableAndAllocZeroBytes()
    {
        static SongModel BuildTwoTrackSong() => new(
            Id: "mid-song-track-swap",
            Title: "Mid-Song Track Swap",
            FilePath: "mid-song-track-swap.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 1010.0,
            TotalTicks: 970,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 72, 72, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 48, 48, 48, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 72, 90, 0, 10, 0.0, 10.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 960, 10, 1000.0, 10.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        static SongModel BuildSingleTrackSong() => new(
            Id: "mid-song-split",
            Title: "Mid-Song Split",
            FilePath: "mid-song-split.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 1010.0,
            TotalTicks: 970,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 67, 62, 72, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 72, 90, 0, 10, 0.0, 10.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 960, 10, 1000.0, 10.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var swappedTracks = new Dictionary<int, HandAssignment>
        {
            [0] = HandAssignment.Left,
            [1] = HandAssignment.Right
        };

        // 1. SetTrackAssignments Scenario A
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(BuildTwoTrackSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetTrackAssignments(swappedTracks);

            clock.AdvanceMs(50.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }

        // 2. SetTrackAssignments Scenario B + 0 B/frame allocation check
        {
            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock);
            engine.LoadSong(BuildTwoTrackSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetTrackAssignments(swappedTracks);

            // 1 warmup frame
            clock.AdvanceMs(10.0); // 960 ms
            engine.Update(clock.NowTicks);

            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                clock.AdvanceMs(6.0); // reaches 1020 ms
                engine.Update(clock.NowTicks);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

            Assert.Equal(0L, allocBytes);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            clock.AdvanceMs(140.0); // 1160 ms
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
        }

        // 3. SetSplitPoint Scenario A
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue);
            engine.LoadSong(BuildSingleTrackSong(), splitPoint: 65);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetSplitPoint(60);

            clock.AdvanceMs(50.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }

        // 4. SetSplitPoint Scenario B + 0 B/frame allocation check
        {
            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock);
            engine.LoadSong(BuildSingleTrackSong(), splitPoint: 65);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetSplitPoint(60);

            // 1 warmup frame
            clock.AdvanceMs(10.0); // 960 ms
            engine.Update(clock.NowTicks);

            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
            {
                clock.AdvanceMs(6.0); // reaches 1020 ms
                engine.Update(clock.NowTicks);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

            Assert.Equal(0L, allocBytes);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            clock.AdvanceMs(140.0); // 1160 ms
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
        }
    }

    [Fact]
    public void PlayAlong_MidSongSetHand_WithPositiveAndNegativeLatencyOffset_PreservesValidWindowAndNoRetroactiveMiss()
    {
        static SongModel BuildTwoHandLatencySong() => new(
            Id: "mid-song-latency",
            Title: "Mid-Song Latency",
            FilePath: "mid-song-latency.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 1010.0,
            TotalTicks: 970,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 72, 72, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 48, 48, 48, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 72, 90, 0, 10, 0.0, 10.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 960, 10, 1000.0, 10.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        // Positive LatencyOffsetMs = +100.0 (OkMs=150 -> shifted OK window [950, 1250] for Note 1 @ 1000ms)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = 100.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildTwoHandLatencySong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            // At 1200ms without input (> 1150ms unshifted, < 1250ms shifted) -> still Playing and Pending
            clock.AdvanceMs(250.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            // Hit at 1200ms (delta = +100ms <= GoodMs) -> Good, 0 wrong notes
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }

        // Negative LatencyOffsetMs = -200.0 (OkMs=150, lateWindow=-50ms -> shifted OK window [650, 950])
        // Switch at 960ms (after shifted window closed, before 1000ms nominal time) -> no retroactive Miss on Note 1
        {
            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock, settings: new AppSettings { LatencyOffsetMs = -200.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildTwoHandLatencySong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(960.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            clock.AdvanceMs(90.0); // 1050 ms
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.MissCount);
        }

        // Negative LatencyOffsetMs = -200.0: switch at 900ms (inside [650, 950]), hit at 910ms (delta=+110ms -> OK)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = -200.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildTwoHandLatencySong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(900.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left);

            clock.AdvanceMs(10.0); // 910 ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
            Assert.Equal(NoteGrade.OK, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }
    }

    [Fact]
    public void SeekToMs_BackwardInsideActiveOkWindow_SkipsPreSeekPendingNotesConsistentlyAndAllocatesZeroBytes()
    {
        // 1. Edge F: default 0ms latency, 100% tempo, backward seek 1100 -> 1050ms after Note 0 @ 1000ms
        {
            SongModel singleNoteSong = new(
                Id: "edge-f-backward-seek",
                Title: "Edge F Backward Seek",
                FilePath: "edge-f.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 1060.0,
                TotalTicks: 1018,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "LH", 1, 0, 48, 48, 48, HandAssignment.Left)],
                Notes: [new SongNote(0, 0, 0, 48, 90, 960, 10, 1000.0, 10.0, HandAssignment.Left)],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

            var clock = new FakePracticeClock();
            var engine = new PracticeEngine(clock);
            engine.LoadSong(singleNoteSong);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Left);
            engine.Play();

            clock.AdvanceMs(1100.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

            // Warmup backward seek and steady-state Update, then verify 0 B allocation on Update & SeekToMs
            engine.SeekToMs(1050.0);
            Assert.Equal(1050.0, engine.Snapshot.CurrentSongMs, precision: 2);

            clock.AdvanceMs(2.0);
            engine.Update(clock.NowTicks);

            long beforeUpdate = GC.GetAllocatedBytesForCurrentThread();
            clock.AdvanceMs(3.0); // 1055ms (< DurationMs 1060ms)
            engine.Update(clock.NowTicks);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeUpdate);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

            long beforeSeek = GC.GetAllocatedBytesForCurrentThread();
            engine.SeekToMs(1050.0);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeSeek);

            clock.AdvanceMs(10.0); // 1060ms (== DurationMs 1060ms); pre-seek Note 0 must stay skipped, not false Miss
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(0, engine.LastRunResult!.TotalExpectedNotes);
        }

        // 2. Seed 189-style: positive LatencyOffsetMs (+245ms) + 130% tempo + Paused backward SeekToMs(1170ms)
        //    Note 0 @ 1029ms (< 1170ms) is skipped; Note 1 @ 1222ms (> 1170ms) remains gradable & keeps OK window open.
        {
            SongModel seed189Song = new(
                Id: "seed-189-backward-seek",
                Title: "Seed 189 Backward Seek",
                FilePath: "seed-189.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 1235.0,
                TotalTicks: 1186,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "LH", 2, 0, 49, 48, 50, HandAssignment.Left)],
                Notes:
                [
                    new SongNote(0, 0, 0, 48, 90, 988, 10, 1029.0, 10.0, HandAssignment.Left),
                    new SongNote(1, 0, 0, 50, 90, 1173, 10, 1222.0, 10.0, HandAssignment.Left)
                ],
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
                Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = 245.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(seed189Song);
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Left);
            engine.SetTempoPercent(130);
            engine.Play();

            // Advance 910ms real time * 1.3 = 1183ms song time; both notes remain Pending inside shifted OK windows
            clock.AdvanceMs(910.0);
            engine.Update(clock.NowTicks);
            engine.Pause();
            Assert.Equal(PracticeState.Paused, engine.Snapshot.State);

            engine.SeekToMs(1170.0);
            engine.Play();

            // +50ms real * 1.3 = 1235ms song (>= DurationMs), must remain Playing for Note 1's window [1222..1735.5]
            clock.AdvanceMs(50.0);
            engine.Update(clock.NowTicks);
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);

            // Hit Note 1 at +285ms total real from Play() (1540.5ms song: delta = (285 - 245) - (1222 - 1170)/1.3 = 0ms)
            clock.AdvanceMs(235.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 50, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.MissCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }
    }

    [Fact]
    public void NegativeLatencySetHand_ThenWidenLatencyAndSeekOrSwitchHand_ClearsStaleSkippedNotesAndAllocatesZeroBytes()
    {
        static SongModel BuildEdgeBSong() => new(
            Id: "edge-b-stale-skip",
            Title: "Edge B Stale Skip",
            FilePath: "edge-b.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2050.0,
            TotalTicks: 1968,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 72, 72, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 1, 49, 48, 50, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 72, 90, 0, 10, 0.0, 10.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 941, 10, 980.0, 10.0, HandAssignment.Left),
                new SongNote(2, 1, 1, 50, 90, 1920, 10, 2000.0, 10.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 960, 2000.0, 3000.0, 2, 4)
            ]);

        // 1. Edge B via SeekToMs(950ms) after ApplySettings(0ms)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = -200.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildEdgeBSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left); // lateWindow = -50ms => skips Note 1 @ 980ms, sets SearchStart = 2

            engine.ApplySettings(new AppSettings { LatencyOffsetMs = 0.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            long beforeSeek = GC.GetAllocatedBytesForCurrentThread();
            engine.SeekToMs(950.0); // non-backward, no graded notes >= 1 => must clear _skipExpiration[1..]
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeSeek);

            // Warmup 1 frame, then verify 0 B allocation across steady-state Update
            clock.AdvanceMs(5.0);
            engine.Update(clock.NowTicks);
            long beforeUpdate = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 4; i++)
            {
                clock.AdvanceMs(5.0);
                engine.Update(clock.NowTicks);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeUpdate); // at 975ms

            clock.AdvanceMs(5.0); // 980ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);

            clock.AdvanceMs(1020.0); // 2000ms -> Note 2
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 50, 90, MidiEventKind.NoteOn));
            clock.AdvanceMs(200.0); // 2200ms -> Completed
            engine.Update(clock.NowTicks);

            Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
            Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]); // Right-hand Note 0 @ 0ms missed prior to SetHand(Left) at 950ms
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[2]);
            Assert.Equal(2, engine.Snapshot.PerfectCount);
            Assert.Equal(1, engine.Snapshot.MissCount);
        }

        // 2. Edge B via AdvanceCursorsForHandFilterChange (SetHand without SeekToMs)
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = -200.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildEdgeBSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left); // skips Note 1 @ 980ms

            engine.ApplySettings(new AppSettings { LatencyOffsetMs = 0.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            long beforeSetHand = GC.GetAllocatedBytesForCurrentThread();
            engine.SetHand(PracticeHand.Both); // widens search start back to Note 1 -> must clear _skipExpiration[1..]
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeSetHand);

            clock.AdvanceMs(5.0); // warmup frame at 955ms
            engine.Update(clock.NowTicks);
            long beforeUpdate = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 4; i++)
            {
                clock.AdvanceMs(5.0);
                engine.Update(clock.NowTicks);
            }
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeUpdate); // at 975ms

            clock.AdvanceMs(5.0); // 980ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }

        // 3. Edge B via Listen -> PlayAlong transition after negative-latency SetHand
        {
            var clock = new FakePracticeClock();
            var queue = new MidiInputQueue();
            var engine = new PracticeEngine(clock, queue, settings: new AppSettings { LatencyOffsetMs = -200.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.LoadSong(BuildEdgeBSong());
            engine.SetMode(PracticeMode.PlayAlong);
            engine.SetHand(PracticeHand.Right);
            engine.Play();

            clock.AdvanceMs(950.0);
            engine.Update(clock.NowTicks);
            engine.SetHand(PracticeHand.Left); // skips Note 1 @ 980ms

            engine.SetMode(PracticeMode.Listen);
            engine.ApplySettings(new AppSettings { LatencyOffsetMs = 0.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
            engine.SetMode(PracticeMode.PlayAlong); // must clear stale _skipExpiration[1..] from Listen -> PlayAlong

            clock.AdvanceMs(30.0); // 980ms
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 48, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);

            Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
            Assert.Equal(1, engine.Snapshot.PerfectCount);
            Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        }
    }

    [Fact]
    public void WaitMode_AnticipatedHoldSatisfies_StaleRepeatedHoldRejected_SimultaneousChordEnforced_AndRestrikeUnpenalized()
    {
        // Notes:
        // 0: C4 (60) @ 300ms (single note - satisfied by anticipated hold pressed at 200ms after Play())
        // 1: C4 (60) @ 500ms (repeated pitch - stale hold from 200ms MUST NOT satisfy!)
        // 2: E4 (64) @ 1000ms + 3: G4 (67) @ 1000ms (multi-note chord: NoteOff(64) un-satisfies, restrike(64) unpenalized)
        SongModel song = new(
            Id: "wait-pedagogy",
            Title: "Wait Pedagogy",
            FilePath: "wait-pedagogy.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 4, 0, 63, 60, 67, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 80, 288, 120, 300.0, 125.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 480, 120, 500.0, 125.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 80, 960, 480, 1000.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 67, 80, 960, 480, 1000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetTrackAssignments(new Dictionary<int, HandAssignment> { [0] = HandAssignment.Right });
        engine.SetMode(PracticeMode.Wait);
        engine.Play();

        // Advance to 200ms and hold C4 (100ms before Note 0 @ 300ms -> within 150ms WaitAnticipationMs).
        clock.AdvanceMs(200.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // Advance to 350ms -> Note 0 @ 300ms is satisfied smoothly by anticipated hold without pausing in Wait!
        clock.AdvanceMs(150.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);

        // Advance to 550ms -> C4 is STILL held from 200ms (consumed + stale > 150ms): MUST wait at Note 1 (500ms)!
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.False(engine.Snapshot.WaitSatisfiedKeys[60]);

        // Release and re-press C4 to satisfy Note 1, then advance to chord at 1000ms (E4 + G4).
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 80, MidiEventKind.NoteOn));
        clock.AdvanceMs(600.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1000.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.Equal(2, engine.Snapshot.WaitRemainingPitchCount);

        // Press E4 (64), then re-strike E4 (64) while still held -> zero WrongNoteCount!
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);
        Assert.True(engine.Snapshot.WaitSatisfiedKeys[64]);

        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);

        // Release E4 (64) BEFORE pressing G4 (67) -> E4 un-satisfies so pecking one finger at a time cannot advance!
        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 64, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.False(engine.Snapshot.WaitSatisfiedKeys[64]);
        Assert.Equal(2, engine.Snapshot.WaitRemainingPitchCount);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[2]);

        // Press G4 (67) -> still waiting for E4 (64).
        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);

        // Now press E4 (64) while holding G4 (67) -> chord completes and grades cleanly with 0 WrongNotes!
        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(4, engine.Snapshot.PerfectCount);
    }

    [Fact]
    public void ListenMode_DispatchesCc64AndStopSendsPerNoteOffCc64ZeroAndResetsInputState()
    {
        SongModel song = new(
            Id: "cc64-silence",
            Title: "CC64 Silence",
            FilePath: "cc64.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 0, 960, 0.0, 1000.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)])
        {
            ControlChanges =
            [
                new SongControlChange(0, 0.0, 0, 64, 127),
                new SongControlChange(960, 1000.0, 0, 64, 0)
            ]
        };

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var output = new FakeMidiOutput();
        using var engine = new PracticeEngine(clock, queue, output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();

        // Hold an input key and pedal too, then advance 100ms while note 60 and CC64=127 are sounding.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 127, MidiEventKind.Sustain));
        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);

        Assert.Contains(output.SentMessages, m => m == ("CC", 0, 64, 127));
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 0, 60, 90));
        Assert.True(engine.Snapshot.ActiveInputKeys[64]);
        Assert.True(engine.Snapshot.IsSustainPressed);

        // Stop mid-note -> sends CC64=0, per-note NoteOff(0, 60), SendAllNotesOff(), and resets held input/sustain/playback keys.
        output.SentMessages.Clear();
        engine.Stop();

        Assert.Contains(output.SentMessages, m => m == ("CC", 0, 64, 0));
        Assert.Contains(output.SentMessages, m => m == ("NoteOff", 0, 60, 0));
        Assert.True(output.SendAllNotesOffCount > 0);
        Assert.False(engine.Snapshot.ActiveInputKeys[64]);
        Assert.False(engine.Snapshot.ActivePlaybackKeys[60]);
        Assert.False(engine.Snapshot.IsSustainPressed);
        Assert.Equal(0, engine.Snapshot.SustainPedalValue);
    }

    private static SongModel LoadSample(string fileName)
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", fileName);
        return new MidiFileImporter().Import(path).Song!;
    }
}
