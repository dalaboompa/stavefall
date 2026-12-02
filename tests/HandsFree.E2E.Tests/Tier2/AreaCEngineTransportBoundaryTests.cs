using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.E2E.Tests.Support;
using Xunit;

namespace HandsFree.E2E.Tests.Tier2;

public sealed class AreaCEngineTransportBoundaryTests
{
    [Fact]
    public void T2_C_01_TempoClampingSnappingAndMidCountInTempoChange_NoPlayheadJump()
    {
        // Out-of-bounds clamping and mid-step rounding.
        Assert.Equal(25, PracticeEngine.ClampAndSnapTempoPercent(-50));
        Assert.Equal(25, PracticeEngine.ClampAndSnapTempoPercent(0));
        Assert.Equal(25, PracticeEngine.ClampAndSnapTempoPercent(24));
        Assert.Equal(150, PracticeEngine.ClampAndSnapTempoPercent(151));
        Assert.Equal(150, PracticeEngine.ClampAndSnapTempoPercent(300));
        Assert.Equal(50, PracticeEngine.ClampAndSnapTempoPercent(52));
        Assert.Equal(55, PracticeEngine.ClampAndSnapTempoPercent(53));
        Assert.Equal(25, PracticeEngine.ClampAndSnapTempoPercent(27));
        Assert.Equal(30, PracticeEngine.ClampAndSnapTempoPercent(28));
        Assert.Equal(145, PracticeEngine.ClampAndSnapTempoPercent(147));
        Assert.Equal(150, PracticeEngine.ClampAndSnapTempoPercent(148));

        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song); // 4/4 @ 120 BPM => 2000 song-ms count-in

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock: clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);

        engine.SetTempoPercent(10);
        Assert.Equal(25, engine.TempoPercent);
        engine.SetTempoPercent(999);
        Assert.Equal(150, engine.TempoPercent);
        engine.SetTempoPercent(53);
        Assert.Equal(55, engine.TempoPercent);

        engine.SetTempoPercent(100);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);

        // Advance 500 real ms at 100% => 500 song-ms elapsed (25% of 2000 ms count-in).
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(0.25, engine.Snapshot.CountInProgress, precision: 4);

        // Change tempo to 50% mid-count-in: progress must not jump.
        engine.SetTempoPercent(50);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(0.25, engine.Snapshot.CountInProgress, precision: 4);

        // Advance 500 real ms at 50% => +250 song-ms => 750/2000 = 0.375, then pause.
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(0.375, engine.Snapshot.CountInProgress, precision: 4);

        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(0.375, engine.Snapshot.CountInProgress, precision: 4);

        // Advancing clock while paused must not drift count-in.
        clock.AdvanceMs(5000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(0.375, engine.Snapshot.CountInProgress, precision: 4);

        // Resume: remaining 1250 song-ms at 50% tempo requires 2500 real ms.
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(0.375, engine.Snapshot.CountInProgress, precision: 4);

        clock.AdvanceMs(2490.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);

        clock.AdvanceMs(10.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsCountingIn);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
    }

    [Fact]
    public void T2_C_02_CountInAtLoopBarInMixedMeters_MatchesBarTimeSigAndTempo()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("tempo_and_meter_changes.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(6, song.Bars.Count);

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(true);

        var countInBeats = new List<MetronomeBeatEvent>();
        engine.MetronomeBeat += beat =>
        {
            if (beat.IsCountIn)
            {
                countInBeats.Add(beat);
            }
        };

        // Bar 3: 3/4 at 90 BPM (duration = 3 * 60000/90 = 2000 ms).
        BarMarker bar3 = song.Bars[2];
        Assert.Equal(3, bar3.Numerator);
        Assert.Equal(4, bar3.Denominator);
        double bar3DurationMs = bar3.EndTimeMs - bar3.StartTimeMs;

        engine.SetLoopBars(3, 4);
        engine.Play();
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(3, engine.Snapshot.CountInTotalBeats);

        clock.AdvanceMs(bar3DurationMs - 20.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(3, countInBeats.Count);
        Assert.All(countInBeats, b =>
        {
            Assert.Equal(3, b.BarNumber);
            Assert.Equal(3, b.BeatsInBar);
        });
        Assert.True(countInBeats[0].IsDownbeat);
        Assert.False(countInBeats[1].IsDownbeat);
        Assert.False(countInBeats[2].IsDownbeat);

        clock.AdvanceMs(25.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CurrentSongMs, bar3.StartTimeMs, bar3.StartTimeMs + 10.0);

        // Bar 5: 6/8 at 135 BPM (6 eighth-note beats).
        engine.Stop();
        countInBeats.Clear();
        BarMarker bar5 = song.Bars[4];
        Assert.Equal(6, bar5.Numerator);
        Assert.Equal(8, bar5.Denominator);
        double bar5DurationMs = bar5.EndTimeMs - bar5.StartTimeMs;

        engine.SetLoopBars(5, 6);
        engine.Play();
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(6, engine.Snapshot.CountInTotalBeats);

        // Step in small increments through bar 5 count-in so all 6 beats fire before completion.
        double stepped = 0.0;
        while (stepped < bar5DurationMs - 20.0)
        {
            double dt = Math.Min(100.0, (bar5DurationMs - 20.0) - stepped);
            clock.AdvanceMs(dt);
            stepped += dt;
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(6, countInBeats.Count);
        Assert.All(countInBeats, b =>
        {
            Assert.Equal(5, b.BarNumber);
            Assert.Equal(6, b.BeatsInBar);
        });
        Assert.True(countInBeats[0].IsDownbeat);
        Assert.Equal(5, countInBeats.Count(b => !b.IsDownbeat));

        clock.AdvanceMs(25.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CurrentSongMs, bar5.StartTimeMs, bar5.StartTimeMs + 10.0);
    }

    [Fact]
    public void T2_C_03_TransportSeekBoundsLoopConfinementAndStopRestart_SilencesOutputCleanly()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song); // 4 bars, 8000 ms

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        // Seek out of bounds without loop.
        engine.SeekToMs(-500.0);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.SeekToMs(double.NaN);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.SeekToMs(double.PositiveInfinity);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.SeekToMs(999_999.0);
        Assert.Equal(song.DurationMs, engine.Snapshot.CurrentSongMs, precision: 3);

        // Seek confinement inside active SectionLoop (bars 2..3 => 2000..6000 ms).
        engine.SetLoopBars(2, 3);
        engine.SeekToMs(500.0);
        Assert.Equal(engine.Loop.StartTimeMs, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.SeekToMs(7500.0);
        Assert.Equal(engine.Loop.EndTimeMs, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.SeekToMs(3500.0);
        Assert.Equal(3500.0, engine.Snapshot.CurrentSongMs, precision: 3);

        engine.ClearLoop();
        engine.Stop();
        output.ClearRecorded();

        // Pause during CountingIn.
        engine.SetCountInEnabled(true);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);

        // Stop resets playhead and calls SendAllNotesOff.
        int allNotesOffBeforeStop = output.AllNotesOffCount;
        engine.Stop();
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.True(output.AllNotesOffCount > allNotesOffBeforeStop);

        // Play in Listen mode until playback keys are actively sounding, then Pause and verify silence.
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.True(HasAnyTrue(engine.Snapshot.ActivePlaybackKeys));

        int allNotesOffBeforePause = output.AllNotesOffCount;
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.True(output.AllNotesOffCount > allNotesOffBeforePause);
        Assert.False(HasAnyTrue(engine.Snapshot.ActivePlaybackKeys));

        // Pause during WaitingForChord clears wait keys cleanly.
        engine.SetMode(PracticeMode.Wait);
        engine.Restart();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.IsWaitingForChord);

        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForChord);

        // Restart inside a loop resets to loop start and triggers count-in when enabled.
        engine.SetLoopBars(2, 3);
        engine.SetCountInEnabled(true);
        int allNotesOffBeforeRestart = output.AllNotesOffCount;
        engine.Restart();
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(engine.Loop.StartTimeMs, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.True(output.AllNotesOffCount > allNotesOffBeforeRestart);
    }

    private static bool HasAnyTrue(ReadOnlySpan<bool> keys)
    {
        for (int i = 0; i < keys.Length; i++)
        {
            if (keys[i])
            {
                return true;
            }
        }

        return false;
    }
}
