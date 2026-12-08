using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaDPracticeModesAndHistoryTests
{
    [Fact]
    public void T1_D_01_ListenMode_AutoPlaysBothHandsWithoutGradingOrPersistingHistory()
    {
        using var temp = new IsolatedTempDir("t1_d_01");
        var library = new LibraryService(temp.GetPath("library"));
        var history = new RunHistoryStore(temp.GetPath("history"), library);

        SongImportResult import = library.ImportFile(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(
            clock: clock,
            midiOutput: output,
            runHistoryStore: history,
            libraryService: library);

        PracticeRunResult? completedResult = null;
        engine.RunCompleted += result => completedResult = result;

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetHand(PracticeHand.Both);
        engine.SetCountInEnabled(false);

        engine.Play();

        bool sawActivePlaybackKey = false;
        for (int step = 0; step <= 170; step++)
        {
            engine.Update(clock.NowTicks);
            for (int key = 0; key < PracticeRenderSnapshot.MidiKeyCount; key++)
            {
                if (engine.Snapshot.ActivePlaybackKeys[key])
                {
                    sawActivePlaybackKey = true;
                    break;
                }
            }

            if (engine.Snapshot.State == PracticeState.Completed)
            {
                break;
            }

            clock.AdvanceMs(50.0);
        }

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.True(sawActivePlaybackKey);
        Assert.NotNull(completedResult);
        Assert.Equal(PracticeMode.Listen, completedResult.Mode);
        Assert.Equal(0, completedResult.TotalExpectedNotes);
        Assert.Equal(0, completedResult.PerfectCount);
        Assert.Equal(0, completedResult.GoodCount);
        Assert.Equal(0, completedResult.OkCount);
        Assert.Equal(0, completedResult.WrongNoteCount);
        Assert.Equal(0, completedResult.MaxCombo);
        Assert.Equal(0.0, completedResult.AccuracyPercent);

        Assert.True(output.NoteOns.Count >= song.Notes.Count);
        Assert.True(output.NoteOffs.Count >= song.Notes.Count);

        for (int key = 0; key < PracticeRenderSnapshot.MidiKeyCount; key++)
        {
            Assert.False(engine.Snapshot.ActivePlaybackKeys[key]);
        }

        Assert.Empty(history.GetAll());
        LibraryEntry? entry = library.GetById(song.Id);
        Assert.NotNull(entry);
        Assert.Null(entry.BestScore);
        Assert.Null(entry.LastPracticedUtc);
    }

    [Fact]
    public void T1_D_02_PlayAlongMode_GradesLatencyCompensatedTimingWindowsTracksComboAndCompletes()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)),   // tick 480 = 500 ms
                (240, MidiFixtureBuilder.NoteOff(0, 62)),
                (240, MidiFixtureBuilder.NoteOn(0, 64, 90)),   // tick 960 = 1000 ms
                (240, MidiFixtureBuilder.NoteOff(0, 64)),
                (240, MidiFixtureBuilder.NoteOn(0, 65, 90)),   // tick 1440 = 1500 ms
                (240, MidiFixtureBuilder.NoteOff(0, 65)),
                (240, MidiFixtureBuilder.NoteOn(0, 67, 90)),   // tick 1920 = 2000 ms
                (480, MidiFixtureBuilder.NoteOff(0, 67))));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Timing Windows Fixture");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(5, song.Notes.Count);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings { LatencyOffsetMs = 25.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 };
        var engine = new PracticeEngine(clock: clock, inputQueue: queue, settings: settings);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        // Note 0 @ 0 ms + 25 ms offset => tap at 25 ms => delta 0 => Perfect
        clock.SetMs(25.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.LastFeedbackGrade);
        Assert.True(engine.Snapshot.HitFlashIntensity > 0.9f);

        // Note 1 @ 500 ms + 25 ms offset => tap at 565 ms => delta +40 ms => Perfect
        clock.SetMs(565.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(2, engine.Snapshot.Combo);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.LastFeedbackGrade);

        // Note 2 @ 1000 ms + 25 ms offset => tap at 1105 ms => delta +80 ms => Good
        clock.SetMs(1105.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(3, engine.Snapshot.Combo);
        Assert.Equal(NoteGrade.Good, engine.Snapshot.LastFeedbackGrade);

        // Note 3 @ 1500 ms + 25 ms offset => tap at 1655 ms => delta +130 ms => OK
        clock.SetMs(1655.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(4, engine.Snapshot.Combo);
        Assert.Equal(4, engine.Snapshot.MaxCombo);
        Assert.Equal(NoteGrade.OK, engine.Snapshot.LastFeedbackGrade);

        // Note 4 @ 2000 ms + 25 ms offset => omit input, advance past 2175 ms => Miss
        clock.SetMs(2200.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(0, engine.Snapshot.Combo);
        Assert.Equal(4, engine.Snapshot.MaxCombo);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.LastFeedbackGrade);
        Assert.True(engine.Snapshot.MissFlashIntensity > 0.9f);

        clock.SetMs(2700.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        PracticeRunResult result = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(5, result.TotalExpectedNotes);
        Assert.Equal(2, result.PerfectCount);
        Assert.Equal(1, result.GoodCount);
        Assert.Equal(1, result.OkCount);
        Assert.Equal(1, result.MissCount);
        Assert.Equal(0, result.WrongNoteCount);
        Assert.Equal(4, result.MaxCombo);
        Assert.Equal(65.0, result.AccuracyPercent, precision: 3);

        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Good, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(NoteGrade.OK, engine.Snapshot.NoteGrades[3]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[4]);
    }

    [Fact]
    public void T1_D_03_WaitMode_PausesAtChordAcceptsKeysInAnyOrderAndAdvances()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                // Chord C4+E4+G4 at tick 0 (0 ms)
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (0, MidiFixtureBuilder.NoteOn(0, 64, 90)),
                (0, MidiFixtureBuilder.NoteOn(0, 67, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (0, MidiFixtureBuilder.NoteOff(0, 64)),
                (0, MidiFixtureBuilder.NoteOff(0, 67)),
                // Single note D4 at tick 480 (500 ms)
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)),
                (480, MidiFixtureBuilder.NoteOff(0, 62))));

        using var stream = new MemoryStream(midiBytes, writable: false);
        SongImportResult import = new MidiFileImporter().Import(stream, "Wait Chord Fixture");
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(4, song.Notes.Count);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.True(engine.Snapshot.IsWaitingForChord);
        Assert.Equal(3, engine.Snapshot.WaitRemainingPitchCount);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);
        Assert.True(engine.Snapshot.WaitTargetKeys[67]);

        // Playhead remains frozen while waiting.
        clock.AdvanceMs(3000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 3);

        // Press keys in reverse order: G4 (67), C4 (60), E4 (64).
        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 67, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(2, engine.Snapshot.WaitRemainingPitchCount);
        Assert.True(engine.Snapshot.WaitSatisfiedKeys[67]);

        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);

        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForChord);
        Assert.Equal(3, engine.Snapshot.PerfectCount);

        // Advance 500 ms to D4 at 500 ms.
        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(1, engine.Snapshot.WaitRemainingPitchCount);
        Assert.True(engine.Snapshot.WaitTargetKeys[62]);

        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        clock.AdvanceMs(600.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        PracticeRunResult result = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(4, result.TotalExpectedNotes);
        Assert.Equal(4, result.PerfectCount);
        Assert.Equal(100.0, result.AccuracyPercent, precision: 3);
    }

    [Fact]
    public void T1_D_04_HandsSelectionAutoPlayInactiveTrackOverridesAndPitchSplit()
    {
        SongImportResult twoHandImport = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("simple_two_hands.mid"));
        Assert.True(twoHandImport.IsSuccess);
        SongModel twoHandSong = Assert.IsType<SongModel>(twoHandImport.Song); // Track 0 = 15 RH, Track 1 = 17 LH

        var clock = new FakePracticeClock();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        var engine = new PracticeEngine(clock: clock, midiOutput: output);
        engine.LoadSong(twoHandSong);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);

        // Right hand active + AutoPlayInactiveHand = true => 15 RH graded, 17 LH auto-played.
        engine.SetHand(PracticeHand.Right);
        engine.SetAutoPlayInactiveHand(true);
        engine.Play();
        for (int i = 0; i <= 170; i++)
        {
            engine.Update(clock.NowTicks);
            if (engine.Snapshot.State == PracticeState.Completed)
            {
                break;
            }

            clock.AdvanceMs(50.0);
        }

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Equal(15, engine.LastRunResult?.TotalExpectedNotes);
        Assert.Equal(17, output.NoteOns.Count);

        // Left hand active + AutoPlayInactiveHand = false => 17 LH graded, 0 auto-played.
        engine.Stop();
        output.ClearRecorded();
        engine.SetHand(PracticeHand.Left);
        engine.SetAutoPlayInactiveHand(false);
        engine.Play();
        for (int i = 0; i <= 170; i++)
        {
            engine.Update(clock.NowTicks);
            if (engine.Snapshot.State == PracticeState.Completed)
            {
                break;
            }

            clock.AdvanceMs(50.0);
        }

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        Assert.Equal(17, engine.LastRunResult?.TotalExpectedNotes);
        Assert.Empty(output.NoteOns);

        // Override track assignments (swap Track 0 <-> Track 1).
        engine.Stop();
        engine.SetTrackAssignments(new Dictionary<int, HandAssignment>
        {
            [0] = HandAssignment.Left,
            [1] = HandAssignment.Right
        });

        Assert.Equal(HandAssignment.Left, engine.TrackAssignments[0]);
        Assert.Equal(HandAssignment.Right, engine.TrackAssignments[1]);

        int rightCount = 0;
        int leftCount = 0;
        for (int i = 0; i < engine.Snapshot.NoteHands.Length; i++)
        {
            if (engine.Snapshot.NoteHands[i] == HandAssignment.Right)
            {
                rightCount++;
            }
            else if (engine.Snapshot.NoteHands[i] == HandAssignment.Left)
            {
                leftCount++;
            }
        }

        Assert.Equal(17, rightCount);
        Assert.Equal(15, leftCount);

        // Single-track pitch split override on c_major_scale.mid (notes 60..72).
        SongImportResult scaleImport = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(scaleImport.IsSuccess);
        SongModel scaleSong = Assert.IsType<SongModel>(scaleImport.Song);

        engine.LoadSong(scaleSong);
        Assert.Equal(60, engine.SplitPoint);
        for (int i = 0; i < engine.Snapshot.NoteHands.Length; i++)
        {
            Assert.Equal(HandAssignment.Right, engine.Snapshot.NoteHands[i]);
        }

        engine.SetSplitPoint(65);
        Assert.Equal(65, engine.SplitPoint);
        for (int i = 0; i < scaleSong.Notes.Count; i++)
        {
            HandAssignment expected = scaleSong.Notes[i].NoteNumber >= 65
                ? HandAssignment.Right
                : HandAssignment.Left;
            Assert.Equal(expected, engine.Snapshot.NoteHands[i]);
        }
    }

    [Fact]
    public void T1_D_05_SectionLoopAndSpeedTrainer_AdvancesTempoBy5PercentOnCleanPass()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song); // 4 bars, 4/4 @ 120 BPM

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.SetLoopBars(1, 2); // 0..4000 song ms
        engine.SetSpeedTrainer(enabled: true, thresholdPercent: 90.0, startTempoPercent: 75);

        Assert.Equal(75, engine.TempoPercent);
        Assert.True(engine.SpeedTrainer.IsEnabled);
        Assert.Equal(1, engine.Loop.StartBar);
        Assert.Equal(2, engine.Loop.EndBar);

        PracticeRunResult? loopResult = null;
        PracticeRunResult? runCompletedResult = null;
        engine.LoopPassCompleted += r => loopResult = r;
        engine.RunCompleted += r => runCompletedResult = r;

        engine.Play();
        engine.Update(clock.NowTicks);

        // Enqueue exact hits for all notes inside loop bars 1..2 at 75% tempo.
        long baseTicks = clock.NowTicks;
        double tempoScale = 0.75;
        var loopNotes = song.Notes.Where(engine.Loop.ContainsNote).ToList();
        Assert.NotEmpty(loopNotes);

        foreach (SongNote note in loopNotes)
        {
            double realMs = (note.StartTimeMs - engine.Loop.StartTimeMs) / tempoScale;
            long eventTicks = baseTicks + clock.MillisecondsToTicks(realMs);
            queue.Enqueue(new MidiInputEvent(eventTicks, 0x90, (byte)note.NoteNumber, 90, MidiEventKind.NoteOn));
        }

        // Advance past loop end (4000 song ms / 0.75 = 5333.33 real ms).
        double wrapRealMs = (engine.Loop.EndTimeMs - engine.Loop.StartTimeMs) / tempoScale + 50.0;
        clock.SetMs(wrapRealMs);
        engine.Update(clock.NowTicks);

        Assert.NotNull(loopResult);
        Assert.Same(loopResult, runCompletedResult);
        Assert.True(loopResult.IsLoop);
        Assert.Equal(1, loopResult.LoopStartBar);
        Assert.Equal(2, loopResult.LoopEndBar);
        Assert.Equal(75, loopResult.TempoPercent);
        Assert.Equal(loopNotes.Count, loopResult.TotalExpectedNotes);
        Assert.Equal(loopNotes.Count, loopResult.PerfectCount);
        Assert.Equal(100.0, loopResult.AccuracyPercent, precision: 3);

        Assert.Equal(1, engine.SpeedTrainer.CleanPassCount);
        Assert.Equal(80, engine.TempoPercent);
        Assert.Equal(80, engine.Snapshot.TempoPercent);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.InRange(engine.Snapshot.CurrentSongMs, engine.Loop.StartTimeMs, engine.Loop.EndTimeMs);
    }

    [Fact]
    public void T1_D_06_PostRunSummaryBarMistakesAndRunHistoryStore_PersistsJsonAndUpdatesLibrary()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                // Bar 1 (ticks 0..1920): C4 @ 0, D4 @ 480
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 62)),
                // Bar 2 (ticks 1920..3840): E4 @ 1920, F4 @ 2400, G4 @ 2880
                (1200, MidiFixtureBuilder.NoteOn(0, 64, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 64)),
                (240, MidiFixtureBuilder.NoteOn(0, 65, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 65)),
                (240, MidiFixtureBuilder.NoteOn(0, 67, 90)),
                (960, MidiFixtureBuilder.NoteOff(0, 67))));

        using var temp = new IsolatedTempDir("t1_d_06");
        string sourceMidi = temp.WriteBytes("two_bars.mid", midiBytes);

        var library = new LibraryService(temp.GetPath("library"));
        var history = new RunHistoryStore(temp.GetPath("history"), library);

        SongImportResult import = library.ImportFile(sourceMidi);
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);
        Assert.Equal(5, song.Notes.Count);
        Assert.Equal(2, song.Bars.Count);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(
            clock: clock,
            inputQueue: queue,
            runHistoryStore: history,
            libraryService: library);

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);

        engine.Play();
        engine.Update(clock.NowTicks);

        // Bar 1: hit C4 (0 ms), miss D4 (500 ms) => 1 mistake in bar 1.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // Bar 2: hit E4 (2000 ms), press wrong note C#4 (61) @ 2100 ms, miss F4 & G4 => 3 mistakes in bar 2.
        clock.SetMs(2000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.SetMs(2100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.SetMs(4500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);

        PracticeRunResult result = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(5, result.TotalExpectedNotes);
        Assert.Equal(2, result.PerfectCount);
        Assert.Equal(3, result.MissCount);
        Assert.Equal(1, result.WrongNoteCount);

        IReadOnlyList<BarMistake> topBars = result.GetTopMistakeBars();
        Assert.Equal(2, topBars.Count);
        Assert.Equal(new BarMistake(2, 3), topBars[0]);
        Assert.Equal(new BarMistake(1, 1), topBars[1]);
        Assert.Equal([new BarMistake(2, 3)], result.GetTopMistakeBars(1));

        // Verify JSON format and fresh reload.
        Assert.True(File.Exists(history.RunsFilePath));
        string jsonText = File.ReadAllText(history.RunsFilePath);
        Assert.Contains("\"songId\":", jsonText);
        Assert.Contains("\"accuracyPercent\":", jsonText);
        Assert.Contains("\"PlayAlong\"", jsonText);

        var reloadedHistory = new RunHistoryStore(temp.GetPath("history"));
        PracticeRunResult stored = Assert.Single(reloadedHistory.GetAll());
        Assert.Equal(result.Id, stored.Id);
        Assert.Equal(result.AccuracyPercent, stored.AccuracyPercent, precision: 5);
        PracticeRunResult bySong = Assert.Single(reloadedHistory.GetBySong(song.Id));
        Assert.Equal(stored.Id, bySong.Id);
        Assert.Equal(stored.SongId, bySong.SongId);
        Assert.Equal(stored.AccuracyPercent, bySong.AccuracyPercent, precision: 5);
        Assert.Equal(stored.BarMistakeCounts, bySong.BarMistakeCounts);
        Assert.Equal(result.AccuracyPercent, reloadedHistory.GetBestScoreForSong(song.Id)!.Value, precision: 5);

        var reloadedLibrary = new LibraryService(temp.GetPath("library"));
        LibraryEntry reloadedEntry = Assert.IsType<LibraryEntry>(reloadedLibrary.GetById(song.Id));
        Assert.Equal(result.AccuracyPercent, reloadedEntry.BestScore!.Value, precision: 5);
        Assert.Equal(result.CompletedUtc, reloadedEntry.LastPracticedUtc);
    }
}
