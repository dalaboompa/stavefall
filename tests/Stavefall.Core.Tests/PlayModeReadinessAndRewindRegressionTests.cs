using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class PlayModeReadinessAndRewindRegressionTests
{
    [Fact]
    public void WaitingForStartKey_ChordWithPositiveLatencyOffsetAboveOkWindow_GradesBothChordNotesWithoutWrongNoteOrMiss()
    {
        SongModel song = CreateSong(
            "wait-start-pos-latency-chord",
            durationMs: 2000.0,
            totalTicks: 1920,
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 67, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(
            clock,
            queue,
            settings: new AppSettings
            {
                PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey,
                LatencyOffsetMs = 200.0,
                PerfectMs = 50,
                GoodMs = 100,
                OkMs = 150
            });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);

        clock.AdvanceMs(1000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(5.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
    }

    [Fact]
    public void WaitingForStartKey_ChordWithNegativeLatencyOffsetBelowMinusOkWindow_DoesNotPrematurelyExpireCompanionNote()
    {
        SongModel song = CreateSong(
            "wait-start-neg-latency-chord",
            durationMs: 2000.0,
            totalTicks: 1920,
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 90, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 67, 90, 960, 240, 1000.0, 250.0, HandAssignment.Right)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(
            clock,
            queue,
            settings: new AppSettings
            {
                PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey,
                LatencyOffsetMs = -200.0,
                PerfectMs = 50,
                GoodMs = 100,
                OkMs = 150
            });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);

        clock.AdvanceMs(1000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(0, engine.Snapshot.MissCount);

        clock.AdvanceMs(10.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
    }

    [Fact]
    public void WaitingForStartKey_RolledChordAtSlowTempoAndTightWindows_PressingLatestChordKeyFirstGradesWithoutWrongNote()
    {
        SongModel song = CreateSong(
            "wait-start-rolled-chord",
            durationMs: 2500.0,
            totalTicks: 2400,
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 480, 120, 500.0, 125.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 90, 497, 120, 518.0, 125.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 67, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(
            clock,
            queue,
            settings: new AppSettings
            {
                PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
                PlayModeCountdownSeconds = 0,
                PerfectMs = 20,
                GoodMs = 40,
                OkMs = 60
            });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetTempoPercent(25);

        engine.Play();
        clock.AdvanceMs(4000.0); // 1000 song ms at 25% tempo -> misses rolled chord at 500..518ms
        engine.Update(clock.NowTicks);
        Assert.Equal(2, engine.Snapshot.MissCount);

        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.Equal(0, engine.Snapshot.MissCount);

        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.WaitForFirstKey, 0);
        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);

        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.True(engine.Snapshot.NoteGrades[1] is NoteGrade.Perfect or NoteGrade.Good or NoteGrade.OK);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
    }

    [Fact]
    public void PauseRewind_AfterEarlierAbsorbedUnison_DoesNotInflateComboOrMaxCombo()
    {
        SongModel song = CreateSong(
            "pause-rewind-unison-combo",
            durationMs: 2500.0,
            totalTicks: 2400,
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 96, 120, 100.0, 125.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 90, 106, 120, 110.0, 125.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 62, 90, 480, 120, 500.0, 125.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 64, 90, 1440, 240, 1500.0, 250.0, HandAssignment.Right)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(
            clock,
            queue,
            settings: new AppSettings
            {
                PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
                PlayModeCountdownSeconds = 0
            });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.Equal(1, engine.Snapshot.MaxCombo);

        clock.AdvanceMs(650.0); // 750ms -> Note 2 @ 500ms expires as Miss
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(0, engine.Snapshot.Combo);
        Assert.Equal(1, engine.Snapshot.MaxCombo);

        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 2);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(2, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.Equal(1, engine.Snapshot.MaxCombo);
    }

    private static SongModel CreateSong(string id, double durationMs, long totalTicks, SongNote[] notes) => new(
        Id: id,
        Title: id,
        FilePath: $"{id}.mid",
        MidiFormat: 0,
        Ppqn: 480,
        DurationMs: durationMs,
        TotalTicks: totalTicks,
        ExcludedDrumNoteCount: 0,
        Tracks: [new SongTrack(0, "RH", notes.Length, 0, 63, 60, 67, HandAssignment.Right)],
        Notes: notes,
        TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
        TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
        KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
        Bars:
        [
            new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
            new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
        ]);
}
