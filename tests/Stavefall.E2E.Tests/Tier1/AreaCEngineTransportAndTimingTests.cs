using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaCEngineTransportAndTimingTests
{
    [Fact]
    public void T1_C_05_TempoScaling25To150In5PercentSteps_ScalesPlaybackAndPreservesPlayheadAnchor()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        // Verify full 25%..150% range in 5% increments.
        for (int pct = 25; pct <= 150; pct += 5)
        {
            Assert.Equal(pct, PracticeEngine.ClampAndSnapTempoPercent(pct));
        }

        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock: clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        // Start at 50% tempo (half speed: 1000 real ms => 500 song ms).
        engine.SetTempoPercent(50);
        Assert.Equal(50, engine.TempoPercent);
        Assert.Equal(50, engine.Snapshot.TempoPercent);

        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);

        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // Change tempo mid-playback to 150% without any playhead jump.
        engine.SetTempoPercent(150);
        Assert.Equal(150, engine.TempoPercent);
        Assert.Equal(150, engine.Snapshot.TempoPercent);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // 1000 real ms at 150% => +1500 song ms => 2000 song ms total.
        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(2000.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // Step back to 100% mid-playback, verify anchor preservation, then advance 500 real ms.
        engine.SetTempoPercent(100);
        Assert.Equal(2000.0, engine.Snapshot.CurrentSongMs, precision: 3);

        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(2500.0, engine.Snapshot.CurrentSongMs, precision: 3);
    }

    [Fact]
    public void T1_C_06_OneBarCountInAndMetronomeToggle_EmitsDownbeatAccentsAndVisualPulses()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song); // 4/4 @ 120 BPM => 500 ms/beat, 2000 ms/bar

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(true);
        engine.SetMetronomeEnabled(true);

        var emittedBeats = new List<MetronomeBeatEvent>();
        engine.MetronomeBeat += emittedBeats.Add;

        engine.Play();
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.True(engine.Snapshot.IsCountingIn);
        Assert.True(engine.Snapshot.MetronomeEnabled);
        Assert.Equal(4, engine.Snapshot.CountInTotalBeats);
        Assert.Equal(1, engine.Snapshot.CountInBeatIndex);
        Assert.Equal(0.0, engine.Snapshot.CountInProgress, precision: 3);
        Assert.Equal(1L, engine.Snapshot.MetronomePulseSequence);
        Assert.True(engine.Snapshot.IsMetronomeDownbeat);
        Assert.True(engine.Snapshot.MetronomeFlashIntensity > 0.9f);

        Assert.Single(emittedBeats);
        Assert.True(emittedBeats[0].IsCountIn);
        Assert.True(emittedBeats[0].IsDownbeat);
        Assert.Equal(1, emittedBeats[0].BeatInBar);
        Assert.Contains(output.NoteOns, n => n.Channel == 9 && n.Note == 76 && n.Velocity == 110);

        // Click note turns off after ~40 ms.
        clock.AdvanceMs(50.0);
        engine.Update(clock.NowTicks);
        Assert.Contains(output.NoteOffs, n => n.Channel == 9 && n.Note == 76);

        // Advance through count-in beats 2, 3, and 4 at 500, 1000, and 1500 ms.
        clock.AdvanceMs(450.0); // 500 ms
        engine.Update(clock.NowTicks);
        Assert.Equal(2, engine.Snapshot.CountInBeatIndex);
        Assert.Equal(0.25, engine.Snapshot.CountInProgress, precision: 3);
        Assert.Equal(2L, engine.Snapshot.MetronomePulseSequence);
        Assert.False(engine.Snapshot.IsMetronomeDownbeat);

        clock.AdvanceMs(500.0); // 1000 ms
        engine.Update(clock.NowTicks);
        Assert.Equal(3, engine.Snapshot.CountInBeatIndex);
        Assert.Equal(0.5, engine.Snapshot.CountInProgress, precision: 3);
        Assert.Equal(3L, engine.Snapshot.MetronomePulseSequence);

        clock.AdvanceMs(500.0); // 1500 ms
        engine.Update(clock.NowTicks);
        Assert.Equal(4, engine.Snapshot.CountInBeatIndex);
        Assert.Equal(0.75, engine.Snapshot.CountInProgress, precision: 3);
        Assert.Equal(4L, engine.Snapshot.MetronomePulseSequence);
        Assert.Equal(3, output.NoteOns.Count(n => n.Channel == 9 && n.Note == 77 && n.Velocity == 85));

        // Transition to Playing at 2000 ms and fire playback bar 1 beat 1.
        clock.AdvanceMs(500.0); // 2000 ms
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsCountingIn);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(5, emittedBeats.Count);
        Assert.False(emittedBeats[4].IsCountIn);
        Assert.True(emittedBeats[4].IsDownbeat);
        Assert.Equal(1, emittedBeats[4].BarNumber);
        Assert.Equal(1, emittedBeats[4].BeatInBar);

        // Advance 500 ms to playback beat 2.
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(6, emittedBeats.Count);
        Assert.False(emittedBeats[5].IsCountIn);
        Assert.Equal(2, emittedBeats[5].BeatInBar);

        // Toggle metronome off and confirm playback clicks stop.
        engine.SetMetronomeEnabled(false);
        Assert.False(engine.Snapshot.MetronomeEnabled);
        output.ClearRecorded();
        int beatCountBeforeSilence = emittedBeats.Count;
        long pulseBeforeSilence = engine.Snapshot.MetronomePulseSequence;

        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(beatCountBeforeSilence, emittedBeats.Count);
        Assert.Equal(pulseBeforeSilence, engine.Snapshot.MetronomePulseSequence);
        Assert.DoesNotContain(output.NoteOns, n => n.Channel == 9);
    }
}
