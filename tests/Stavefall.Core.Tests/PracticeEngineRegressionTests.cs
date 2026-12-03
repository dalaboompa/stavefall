using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Timing;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class PracticeEngineRegressionTests
{
    [Fact]
    public void BUG07_WaitMode_WhenAnchorSongMsExceedsChordAnchorWithinTolerance_ClampsChordReachTicksNonNegative()
    {
        var clock = new HighResolutionFakeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue, asyncPersistence: false);

        var song = new SongModel(
            Id: "bug07-wait-drift",
            Title: "Wait Drift Test",
            FilePath: "bug07.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 62.0, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);

        clock.AdvanceMs(100.0);
        long playAnchorTicks = clock.NowTicks;

        const double seekPosMs = 500.0 + 5e-7;
        engine.SeekToMs(seekPosMs);
        engine.Play();

        // A pre-Play() NoteOn must NOT satisfy Wait mode entered at playAnchorTicks.
        queue.Enqueue(new MidiInputEvent(playAnchorTicks - 200, 0x90, 60, 100, MidiEventKind.NoteOn));
        clock.AdvanceMs(1.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
        Assert.True(
            engine.Snapshot.CurrentSongMs >= 500.0,
            $"Playhead jumped backward to {engine.Snapshot.CurrentSongMs:R} ms.");
        Assert.True(engine.Snapshot.WaitChordTimeMs >= 500.0);

        // Satisfy first chord at or after Play() and verify strictly monotonic forward progression.
        double beforeReleaseMs = engine.Snapshot.CurrentSongMs;
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        clock.AdvanceMs(10.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.True(
            engine.Snapshot.CurrentSongMs >= beforeReleaseMs,
            $"Playhead jumped backward after chord release: {engine.Snapshot.CurrentSongMs:R} < {beforeReleaseMs:R}.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void BUG19_MetronomeScheduler_LoadSongWithNonPositiveDenominator_DoesNotEmitCollapsedOrCorruptBeats(int denominator)
    {
        var song = new SongModel(
            Id: "bug19-nonpos-denom",
            Title: "Non-Positive Denominator Bar",
            FilePath: "bug19.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, denominator)]);

        var scheduler = new MetronomeScheduler();
        scheduler.LoadSong(song);
        scheduler.ResetPlaybackCursor(0.0);

        var beats = new List<MetronomeBeatEvent>();
        while (scheduler.TryConsumeNextPlaybackBeatUpTo(2000.0, isLoopEnabled: false, loopEndMs: 0.0, out MetronomeBeatEvent beat))
        {
            Assert.True(double.IsFinite(beat.SongTimeMs) && beat.SongTimeMs >= 0.0);
            beats.Add(beat);
        }

        Assert.Equal(4, beats.Count);

        for (int i = 1; i < beats.Count; i++)
        {
            Assert.True(
                beats[i].SongTimeMs > beats[i - 1].SongTimeMs,
                $"Collapsed metronome beat {i}: {beats[i].SongTimeMs:R} <= {beats[i - 1].SongTimeMs:R} ms.");
        }

        var clock = new HighResolutionFakeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.SetMetronomeEnabled(true);
        engine.Play();
        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);
        Assert.True(double.IsFinite(engine.Snapshot.CurrentSongMs));
    }

    private sealed class HighResolutionFakeClock : IPracticeClock
    {
        private const long TicksPerMs = 1_000_000_000L;

        public long NowTicks
        {
            get; private set;
        }

        public void AdvanceMs(double milliseconds)
            => NowTicks += MillisecondsToTicks(milliseconds);

        public double TicksToMilliseconds(long deltaTicks)
            => (double)deltaTicks / TicksPerMs;

        public long MillisecondsToTicks(double milliseconds)
            => (long)Math.Round(milliseconds * TicksPerMs, MidpointRounding.AwayFromZero);
    }
}
