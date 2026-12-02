using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class SectionLoopAndSpeedTrainerTests
{
    [Fact]
    public void SectionLoop_TempoAndMeterChangesSample_MapsExactBarBounds()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        // Bars 3..4 are 3/4 at 90 BPM: StartTimeMs = 4000.0, EndTimeMs = 4000 + 2880*666667/480000
        SectionLoop loop = SectionLoop.Create(song, 3, 4);

        Assert.True(loop.IsEnabled);
        Assert.Equal(3, loop.StartBar);
        Assert.Equal(4, loop.EndBar);
        Assert.Equal(3840L, loop.StartTick);
        Assert.Equal(6720L, loop.EndTick);
        Assert.Equal(4000.0, loop.StartTimeMs, precision: 3);
        Assert.Equal(song.TickToTimeMs(6720L), loop.EndTimeMs, precision: 3);
    }

    [Fact]
    public void SectionLoop_ClampsOutOfRangeAndNormalizesInvertedBarBounds()
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        SectionLoop clamped = SectionLoop.Create(song, -3, 99);
        Assert.Equal(1, clamped.StartBar);
        Assert.Equal(4, clamped.EndBar);

        SectionLoop inverted = SectionLoop.Create(song, 4, 2);
        Assert.Equal(2, inverted.StartBar);
        Assert.Equal(4, inverted.EndBar);

        SectionLoop highOnly = SectionLoop.Create(song, 10, 20);
        Assert.Equal(4, highOnly.StartBar);
        Assert.Equal(4, highOnly.EndBar);
    }

    [Theory]
    [InlineData(25)]
    [InlineData(100)]
    [InlineData(150)]
    public void PracticeEngine_LoopWrapAtArbitraryTempos_WrapsCleanlyAndSendsAllNotesOff(int tempoPercent)
    {
        string path = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        SongModel song = new MidiFileImporter().Import(path).Song!;

        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetTempoPercent(tempoPercent);
        engine.SetLoopBars(1, 2); // 0..4000 song ms

        int loopPassCount = 0;
        engine.LoopPassCompleted += _ => loopPassCount++;

        engine.Play();
        engine.Update(clock.NowTicks);

        // Advance slightly past 1 loop pass in real milliseconds: (4000 + 250) / (tempoPercent / 100)
        double scale = tempoPercent / 100.0;
        double advanceRealMs = 4250.0 / scale;
        clock.AdvanceMs(advanceRealMs);
        engine.Update(clock.NowTicks);

        Assert.Equal(1, loopPassCount);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CurrentSongMs, 240.0, 260.0);
        Assert.True(output.SendAllNotesOffCount >= 1);
    }

    [Fact]
    public void SpeedTrainer_EvaluatesThresholdsAndCapsAt100Percent()
    {
        var trainer = new SpeedTrainer();
        trainer.Configure(enabled: true, thresholdPercent: 90.0, startTempoPercent: 85);

        // Below threshold -> holds tempo
        bool raisedLow = trainer.EvaluatePass(89.9, gradedNoteCount: 8, out int next1);
        Assert.False(raisedLow);
        Assert.Equal(85, next1);
        Assert.Equal(0, trainer.CleanPassCount);

        // Zero graded notes -> never advances
        bool raisedZero = trainer.EvaluatePass(100.0, gradedNoteCount: 0, out int nextZero);
        Assert.False(raisedZero);
        Assert.Equal(85, nextZero);

        // Clean passes -> +5% each up to 100%
        Assert.True(trainer.EvaluatePass(90.0, 8, out int next2));
        Assert.Equal(90, next2);
        Assert.True(trainer.EvaluatePass(95.0, 8, out int next3));
        Assert.Equal(95, next3);
        Assert.True(trainer.EvaluatePass(100.0, 8, out int next4));
        Assert.Equal(100, next4);
        Assert.Equal(3, trainer.CleanPassCount);

        // Already at 100% -> remains 100%
        Assert.False(trainer.EvaluatePass(100.0, 8, out int next5));
        Assert.Equal(100, next5);
        Assert.Equal(4, trainer.CleanPassCount);
    }

    [Fact]
    public void PracticeEngine_SpeedTrainerWithLoop_RaisesTempoOnCleanPassAndHoldsOnDirtyPass()
    {
        SongModel song = CreateTwoBarLoopSong();
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(1, 1); // 0..2000 song ms, 2 notes at 0 and 1000 song ms
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 90.0, startTempoPercent: 50);

        Assert.Equal(50, engine.TempoPercent);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Pass 1 @ 50% tempo: notes occur at 0 real ms and 2000 real ms; loop wraps at 4000 real ms.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(2000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        clock.AdvanceMs(2050.0); // wrap past 4000 real ms
        engine.Update(clock.NowTicks);

        Assert.Equal(55, engine.TempoPercent);
        Assert.Equal(1, engine.Snapshot.SpeedTrainerCleanPassCount);
        Assert.Equal(100.0, engine.Snapshot.LastPassAccuracyPercent!.Value, precision: 3);

        // Pass 2 @ 55% tempo: intentionally miss notes -> accuracy 0% -> tempo stays 55%
        double loopRealMsAt55 = 2000.0 / 0.55;
        clock.AdvanceMs(loopRealMsAt55 + 100.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(55, engine.TempoPercent);
        Assert.Equal(1, engine.Snapshot.SpeedTrainerCleanPassCount);
        Assert.Equal(0.0, engine.Snapshot.LastPassAccuracyPercent!.Value, precision: 3);
    }

    private static SongModel CreateTwoBarLoopSong()
    {
        return new SongModel(
            Id: "loop-test",
            Title: "Loop Test",
            FilePath: "loop.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 4, 0, 62, 60, 65, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 80, 960, 480, 1000.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 80, 1920, 480, 2000.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 65, 80, 2880, 480, 3000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ]);
    }
}
