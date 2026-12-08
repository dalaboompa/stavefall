using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier2;

public sealed class AreaDPracticeEngineBoundaryTests
{
    [Fact]
    public void T2_D_01_WaitMode_RejectsPreHeldKeysCountsWrongNotesAndExitsOnHandSwitch()
    {
        byte[] track0 = MidiFixtureBuilder.BuildTrackPayload(
            (0, MidiFixtureBuilder.TrackName("Right")),
            (0, MidiFixtureBuilder.SetTempo(500_000)),
            (0, MidiFixtureBuilder.TimeSignature(4, 2)),
            // C4 at tick 480 (500 ms), E4 at tick 960 (1000 ms)
            (480, MidiFixtureBuilder.NoteOn(0, 60, 90)),
            (240, MidiFixtureBuilder.NoteOff(0, 60)),
            (240, MidiFixtureBuilder.NoteOn(0, 64, 90)),
            (480, MidiFixtureBuilder.NoteOff(0, 64)));

        byte[] track1 = MidiFixtureBuilder.BuildTrackPayload(
            (0, MidiFixtureBuilder.TrackName("Left")),
            // G3 at tick 1440 (1500 ms)
            (1440, MidiFixtureBuilder.NoteOn(0, 55, 90)),
            (480, MidiFixtureBuilder.NoteOff(0, 55)));

        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(1, 480, track0, track1);
        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Wait Boundary Fixture");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        // Press and hold C4 BEFORE reaching the 500 ms Wait chord.
        clock.SetMs(200.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        // Reach C4 at 500 ms: pre-held key must NOT satisfy Wait mode.
        clock.SetMs(600.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);

        // Press wrong note F#4 (66) while waiting: increments WrongNoteCount, resets combo, stays WaitingForChord.
        clock.AdvanceMs(50.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 66, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);
        Assert.Equal(1, engine.Snapshot.WrongNoteCount);
        Assert.Equal(0, engine.Snapshot.Combo);
        Assert.True(engine.Snapshot.MissFlashIntensity > 0.9f);

        // Release C4 and press fresh NoteOn(60) => satisfies Wait chord and advances.
        clock.AdvanceMs(50.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        clock.AdvanceMs(20.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.PerfectCount);

        // Advance 500 ms to Right-hand E4 at 1000 ms => enters WaitingForChord.
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);

        // Switching to Left hand while waiting on a Right-hand note exits Wait cleanly.
        engine.SetHand(PracticeHand.Left);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForChord);

        PracticeRunResult? result = engine.CompleteRun();
        Assert.NotNull(result);
        Assert.Equal(1, result.WrongNoteCount);
        Assert.True(result.BarMistakeCounts.TryGetValue(1, out int bar1Mistakes) && bar1Mistakes >= 1);
    }

    [Fact]
    public void T2_D_02_SectionLoopBoundariesAt25And150PercentTempos_ClampsInvertedBarsAndWrapsCleanly()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song); // 4 bars

        // Direct SectionLoop edge cases.
        SectionLoop inverted = SectionLoop.Create(song, 4, 2);
        Assert.True(inverted.IsEnabled);
        Assert.Equal(2, inverted.StartBar);
        Assert.Equal(4, inverted.EndBar);

        SectionLoop clamped = SectionLoop.Create(song, -10, 999);
        Assert.Equal(1, clamped.StartBar);
        Assert.Equal(song.Bars.Count, clamped.EndBar);

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);
        engine.SetAutoPlayInactiveHand(true);
        engine.SetCountInEnabled(false);

        // Inverted + out-of-range calls via engine.
        engine.SetLoopBars(4, 2);
        Assert.Equal(2, engine.Loop.StartBar);
        Assert.Equal(4, engine.Loop.EndBar);

        engine.SetLoopBars(-5, 999);
        Assert.Equal(1, engine.Loop.StartBar);
        Assert.Equal(4, engine.Loop.EndBar);

        var passResults = new List<PracticeRunResult>();
        engine.LoopPassCompleted += passResults.Add;

        // Single-bar loop (bar 2: 2000..4000 song ms = 2000 song ms) at 25% tempo (8000 real ms per pass).
        engine.SetLoopBars(2, 2);
        engine.SetTempoPercent(25);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Mid-loop: inactive hand notes should be playing.
        clock.AdvanceMs(4000.0); // +1000 song ms => 3000 ms
        engine.Update(clock.NowTicks);
        Assert.Empty(passResults);

        int allNotesOffBeforeWrap = output.AllNotesOffCount;
        // Advance past wrap boundary (remaining 1000 song ms / 0.25 = 4000 real ms).
        clock.AdvanceMs(4100.0);
        engine.Update(clock.NowTicks);

        Assert.Single(passResults);
        Assert.True(passResults[0].MissCount > 0);
        Assert.True(output.AllNotesOffCount > allNotesOffBeforeWrap);
        Assert.InRange(engine.Snapshot.CurrentSongMs, engine.Loop.StartTimeMs, engine.Loop.EndTimeMs);

        // Switch to 150% tempo (2000 song ms / 1.5 = 1333.33 real ms per pass) and wrap again.
        engine.SetTempoPercent(150);
        clock.AdvanceMs(1400.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(2, passResults.Count);
        Assert.True(passResults[1].MissCount > 0);
        Assert.Equal(150, passResults[1].TempoPercent);
        Assert.InRange(engine.Snapshot.CurrentSongMs, engine.Loop.StartTimeMs, engine.Loop.EndTimeMs);
    }

    [Fact]
    public void T2_D_03_SpeedTrainer_89Point9DoesNotAdvance90AdvancesAndCapsAt100()
    {
        // Direct boundary verification on SpeedTrainer.
        var trainer = new SpeedTrainer();
        trainer.Configure(enabled: true, thresholdPercent: 90.0, startTempoPercent: 75);

        Assert.False(trainer.EvaluatePass(89.9, gradedNoteCount: 10, out int next));
        Assert.Equal(75, next);
        Assert.Equal(0, trainer.CleanPassCount);
        Assert.Equal(1, trainer.EvaluatedPassCount);

        Assert.True(trainer.EvaluatePass(90.0, gradedNoteCount: 10, out next));
        Assert.Equal(80, next);
        Assert.Equal(1, trainer.CleanPassCount);

        Assert.True(trainer.EvaluatePass(100.0, gradedNoteCount: 10, currentTempoPercent: 95, out next));
        Assert.Equal(100, next);

        // At 100%, further clean passes stay capped at 100%.
        Assert.False(trainer.EvaluatePass(100.0, gradedNoteCount: 10, currentTempoPercent: 100, out next));
        Assert.Equal(100, next);
        Assert.Equal(3, trainer.CleanPassCount);

        // Full PracticeEngine integration with a 10-note 1-bar fixture.
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)), (120, MidiFixtureBuilder.NoteOff(0, 60)),
                (60, MidiFixtureBuilder.NoteOn(0, 62, 90)), (120, MidiFixtureBuilder.NoteOff(0, 62)),
                (60, MidiFixtureBuilder.NoteOn(0, 64, 90)), (120, MidiFixtureBuilder.NoteOff(0, 64)),
                (60, MidiFixtureBuilder.NoteOn(0, 65, 90)), (120, MidiFixtureBuilder.NoteOff(0, 65)),
                (60, MidiFixtureBuilder.NoteOn(0, 67, 90)), (120, MidiFixtureBuilder.NoteOff(0, 67)),
                (60, MidiFixtureBuilder.NoteOn(0, 69, 90)), (120, MidiFixtureBuilder.NoteOff(0, 69)),
                (60, MidiFixtureBuilder.NoteOn(0, 71, 90)), (120, MidiFixtureBuilder.NoteOff(0, 71)),
                (60, MidiFixtureBuilder.NoteOn(0, 72, 90)), (120, MidiFixtureBuilder.NoteOff(0, 72)),
                (60, MidiFixtureBuilder.NoteOn(0, 74, 90)), (120, MidiFixtureBuilder.NoteOff(0, 74)),
                (60, MidiFixtureBuilder.NoteOn(0, 76, 90)), (120, MidiFixtureBuilder.NoteOff(0, 76))));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Ten Note Bar");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(10, song.Notes.Count);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 1);
        engine.SetSpeedTrainer(true, thresholdPercent: 90.0, startTempoPercent: 90);

        var passes = new List<PracticeRunResult>();
        engine.LoopPassCompleted += passes.Add;

        engine.Play();
        engine.Update(clock.NowTicks);

        // Pass 1 @ 90%: 8 Perfect + 1 Good + 1 Miss = 87.5% (< 90%) => must NOT advance.
        long anchor = clock.NowTicks;
        for (int i = 0; i < 9; i++)
        {
            double realMs = song.Notes[i].StartTimeMs / 0.90 + (i == 8 ? 80.0 : 0.0);
            queue.Enqueue(new MidiInputEvent(anchor + clock.MillisecondsToTicks(realMs), 0x90, (byte)song.Notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
        }

        clock.AdvanceMs(2000.0 / 0.90 + 20.0);
        engine.Update(clock.NowTicks);
        Assert.Single(passes);
        Assert.Equal(87.5, passes[0].AccuracyPercent, precision: 3);
        Assert.Equal(90, engine.TempoPercent);
        Assert.Equal(0, engine.SpeedTrainer.CleanPassCount);

        // Pass 2 @ 90%: 8 Perfect + 2 OK = 90.0% exact threshold => advances 90% -> 95%.
        anchor = clock.NowTicks - clock.MillisecondsToTicks(engine.Snapshot.CurrentSongMs / 0.90);
        for (int i = 0; i < 10; i++)
        {
            double realMs = song.Notes[i].StartTimeMs / 0.90 + (i >= 8 ? 120.0 : 0.0);
            queue.Enqueue(new MidiInputEvent(anchor + clock.MillisecondsToTicks(realMs), 0x90, (byte)song.Notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
        }

        clock.AdvanceMs(2000.0 / 0.90);
        engine.Update(clock.NowTicks);
        Assert.Equal(2, passes.Count);
        Assert.Equal(90.0, passes[1].AccuracyPercent, precision: 3);
        Assert.Equal(95, engine.TempoPercent);
        Assert.Equal(1, engine.SpeedTrainer.CleanPassCount);

        // Pass 3 @ 95%: 100% => advances 95% -> 100%.
        anchor = clock.NowTicks - clock.MillisecondsToTicks(engine.Snapshot.CurrentSongMs / 0.95);
        for (int i = 0; i < 10; i++)
        {
            double realMs = song.Notes[i].StartTimeMs / 0.95;
            queue.Enqueue(new MidiInputEvent(anchor + clock.MillisecondsToTicks(realMs), 0x90, (byte)song.Notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
        }

        clock.AdvanceMs(2000.0 / 0.95);
        engine.Update(clock.NowTicks);
        Assert.Equal(100, engine.TempoPercent);

        // Pass 4 @ 100%: 100% => stays capped at 100%.
        anchor = clock.NowTicks - clock.MillisecondsToTicks(engine.Snapshot.CurrentSongMs);
        for (int i = 0; i < 10; i++)
        {
            queue.Enqueue(new MidiInputEvent(anchor + clock.MillisecondsToTicks(song.Notes[i].StartTimeMs), 0x90, (byte)song.Notes[i].NoteNumber, 90, MidiEventKind.NoteOn));
        }

        clock.AdvanceMs(2000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(100, engine.TempoPercent);
        Assert.Equal(3, engine.SpeedTrainer.CleanPassCount);
    }

    [Fact]
    public void T2_D_04_TimingWindowExactBoundariesLatencyOffsetWrongNotesAndZeroNoteAccuracy()
    {
        // GradingWindows normalization boundaries.
        GradingWindows normalized = new GradingWindows(PerfectMs: 0, GoodMs: 10, OkMs: 50, LatencyOffsetMs: double.NaN).Normalize();
        Assert.Equal(1, normalized.PerfectMs);
        Assert.Equal(10, normalized.GoodMs);
        Assert.Equal(50, normalized.OkMs);
        Assert.Equal(0.0, normalized.LatencyOffsetMs);

        GradingWindows inverted = new GradingWindows(PerfectMs: 80, GoodMs: 40, OkMs: 60, LatencyOffsetMs: 999.0).Normalize();
        Assert.Equal(80, inverted.PerfectMs);
        Assert.Equal(80, inverted.GoodMs);
        Assert.Equal(80, inverted.OkMs);
        Assert.Equal(500.0, inverted.LatencyOffsetMs);

        // Zero-note accuracy safety.
        Assert.Equal(0.0, NoteGrader.ComputeAccuracyPercent(0, 0, 0, 0, 3));

        // 6-note fixture spaced 500 ms apart (0, 500, 1000, 1500, 2000, 2500 ms).
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)), (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)), (240, MidiFixtureBuilder.NoteOff(0, 62)),
                (240, MidiFixtureBuilder.NoteOn(0, 64, 90)), (240, MidiFixtureBuilder.NoteOff(0, 64)),
                (240, MidiFixtureBuilder.NoteOn(0, 65, 90)), (240, MidiFixtureBuilder.NoteOff(0, 65)),
                (240, MidiFixtureBuilder.NoteOn(0, 67, 90)), (240, MidiFixtureBuilder.NoteOff(0, 67)),
                (240, MidiFixtureBuilder.NoteOn(0, 69, 90)), (480, MidiFixtureBuilder.NoteOff(0, 69))));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Boundary Windows");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        // Positive LatencyOffsetMs = +30.0 ms; test exact +/-50.0, 50.01, 100.0, 100.01, 150.0, 150.01 ms.
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: queue,
            settings: new AppSettings { LatencyOffsetMs = 30.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(clock.NowTicks);

        // 0 ms + 30 + 50.0 = 80.0 => Perfect
        clock.SetMs(80.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // 500 ms + 30 - 50.01 = 479.99 => Good
        clock.SetMs(479.99);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // 1000 ms + 30 + 100.0 = 1130.0 => Good
        clock.SetMs(1130.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // 1500 ms + 30 - 100.01 = 1429.99 => OK
        clock.SetMs(1429.99);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // 2000 ms + 30 + 150.0 = 2180.0 => OK
        clock.SetMs(2180.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // 2500 ms + 30 + 150.01 = 2680.01 => slightly late on pitch 69 expires as Miss without double WrongNote penalty.
        clock.SetMs(2680.01);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 69, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.SetMs(3300.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(NoteGrade.OK, engine.Snapshot.NoteGrades[3]);
        Assert.Equal(NoteGrade.OK, engine.Snapshot.NoteGrades[4]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[5]);

        PracticeRunResult posResult = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(1, posResult.PerfectCount);
        Assert.Equal(2, posResult.GoodCount);
        Assert.Equal(2, posResult.OkCount);
        Assert.Equal(1, posResult.MissCount);
        Assert.Equal(0, posResult.WrongNoteCount);

        double expectedAccuracy = (1 * 1.0 + 2 * 0.75 + 2 * 0.5) / 6.0 * 100.0;
        Assert.Equal(expectedAccuracy, posResult.AccuracyPercent, precision: 5);

        // Negative LatencyOffsetMs = -30.0 ms check on exact -50.0 vs +50.01 boundaries.
        clock.SetMs(0.0);
        engine.ApplySettings(new AppSettings { LatencyOffsetMs = -30.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.Restart();
        engine.Update(clock.NowTicks);

        // Note 1 @ 500 ms - 30 - 50.0 = 420.0 => Perfect
        clock.SetMs(420.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);

        // Note 2 @ 1000 ms - 30 + 50.01 = 1020.01 => Good
        clock.SetMs(1020.01);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[2]);
    }

    [Fact]
    public void T2_D_05_RunHistoryStore_RecoversCorruptNullAndPartialCorruptJsonAndSupportsDelete()
    {
        using var temp = new IsolatedTempDir("t2_d_05");
        var store = new RunHistoryStore(temp.RootPath);

        // 1. Corrupt JSON recovery with .corrupt.*.bak backup.
        File.WriteAllText(store.RunsFilePath, "{corrupt json");
        Assert.Empty(store.GetAll());
        Assert.Single(Directory.GetFiles(temp.RootPath, "runs.json.corrupt.*.bak"));

        // 2. Literal "null" JSON recovery with backup.
        File.WriteAllText(store.RunsFilePath, "null");
        Assert.Empty(store.GetAll());
        Assert.True(Directory.GetFiles(temp.RootPath, "runs.json.corrupt.*.bak").Length >= 2);

        // 3. Partial corrupt array (1 valid + 1 invalid with empty songId).
        string partialJson =
            """
            [
              {
                "id": "valid1",
                "songId": "song-a",
                "songTitle": "Valid Song",
                "completedUtc": "2026-11-25T10:00:00Z",
                "mode": "PlayAlong",
                "hand": "Both",
                "isLoop": false,
                "tempoPercent": 100,
                "accuracyPercent": 95.0,
                "totalExpectedNotes": 10,
                "perfectCount": 9,
                "goodCount": 1,
                "okCount": 0,
                "missCount": 0,
                "wrongNoteCount": 0,
                "maxCombo": 10,
                "barMistakeCounts": {}
              },
              {
                "id": "bad1",
                "songId": "",
                "songTitle": "Broken",
                "completedUtc": "2026-11-25T10:01:00Z",
                "mode": "PlayAlong",
                "hand": "Both",
                "tempoPercent": 100,
                "accuracyPercent": 50.0,
                "totalExpectedNotes": 2
              }
            ]
            """;
        File.WriteAllText(store.RunsFilePath, partialJson);

        IReadOnlyList<PracticeRunResult> recovered = store.GetAll();
        PracticeRunResult valid = Assert.Single(recovered);
        Assert.Equal("valid1", valid.Id);
        Assert.Equal("song-a", valid.SongId);

        // 4. Input validation on RecordRun.
        Assert.Throws<ArgumentNullException>(() => store.RecordRun(null!));
        Assert.Throws<ArgumentException>(() => store.RecordRun(valid with { SongId = "   " }));

        // 5. RemoveRunsForSong and Clear.
        store.RecordRun(valid with
        {
            Id = "run-b1",
            SongId = "song-b",
            SongTitle = "Song B",
            CompletedUtc = new DateTime(2026, 11, 25, 11, 0, 0, DateTimeKind.Utc),
            AccuracyPercent = 88.0
        });

        Assert.Equal(2, store.GetAll().Count);
        Assert.Equal(1, store.RemoveRunsForSong("song-a"));
        Assert.Empty(store.GetBySong("song-a"));
        Assert.Single(store.GetBySong("song-b"));

        store.Clear();
        Assert.Empty(new RunHistoryStore(temp.RootPath).GetAll());
    }

    [Fact]
    public void T2_D_06_ModeTransitionsAndTempoChangeSong_PreserveAccuracyWithoutFalseMisses()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("tempo_and_meter_changes.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        // Play bars 1-2 (0..4000 ms) in Listen mode.
        clock.SetMs(4000.0);
        engine.Update(clock.NowTicks);

        // Switch mid-playback to PlayAlong at bar 3 (3/4 @ 90 BPM).
        engine.SetMode(PracticeMode.PlayAlong);
        Assert.Equal(PracticeMode.PlayAlong, engine.Mode);
        Assert.Equal(4000.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // Play every remaining note in bars 3-6 on time.
        long switchTicks = clock.NowTicks;
        var remainingNotes = song.Notes.Where(n => n.StartTimeMs >= 4000.0 - 1e-6).ToList();
        Assert.NotEmpty(remainingNotes);

        foreach (SongNote note in remainingNotes)
        {
            double realMsSinceSwitch = note.StartTimeMs - 4000.0;
            long hitTicks = switchTicks + clock.MillisecondsToTicks(realMsSinceSwitch);
            queue.Enqueue(new MidiInputEvent(hitTicks, 0x90, (byte)note.NoteNumber, 90, MidiEventKind.NoteOn));
        }

        clock.SetMs(song.DurationMs + 300.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        PracticeRunResult result = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(0, result.MissCount);
        Assert.Equal(remainingNotes.Count, result.TotalExpectedNotes);
        Assert.Equal(remainingNotes.Count, result.PerfectCount);
        Assert.Equal(100.0, result.AccuracyPercent, precision: 3);

        // Verify NoteOn(vel=0) raw message normalizes to NoteOff and never triggers Wait or wrong notes.
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, 0x90u | (60u << 8), out MidiInputEvent normalizedOff));
        Assert.Equal(MidiEventKind.NoteOff, normalizedOff.Kind);
        Assert.True(normalizedOff.IsNoteOff);

        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        int firstPitch = song.Notes[0].NoteNumber;
        uint rawNoteOnZero = 0x90u | ((uint)firstPitch << 8); // velocity = 0
        Assert.True(MidiInputEvent.TryFromRawMessage(clock.NowTicks, rawNoteOnZero, out MidiInputEvent waitNormalizedOff));
        queue.Enqueue(waitNormalizedOff);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
    }
}
