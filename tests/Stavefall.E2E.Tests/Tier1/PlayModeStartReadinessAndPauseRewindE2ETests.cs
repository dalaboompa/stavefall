using SkiaSharp;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class PlayModeStartReadinessAndPauseRewindE2ETests
{
    [Fact]
    public void T1_Readiness_01_CountdownMode_DefaultAndPersistedDuration_WaitsOnStartAndResumeAcrossRestart()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 62))));

        var defaultSettings = new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            ShowAllPracticeControls = true
        };

        using var initialHarness = new E2EAppHarness("t1_readiness_01", initialSettings: defaultSettings);
        Assert.Equal(PlayModeStartReadiness.Countdown, initialHarness.ViewModel.Settings.SelectedPlayModeStartReadiness);
        Assert.Equal(3m, initialHarness.ViewModel.Settings.PlayModeCountdownSeconds);
        Assert.True(initialHarness.ViewModel.Settings.IsPlayModeCountdownEnabled);

        initialHarness.ImportFixture("countdown_melody.mid", midiBytes);
        initialHarness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        Assert.True(initialHarness.ViewModel.IsPracticeActive);

        using E2ERendererHost renderers = initialHarness.CreateRenderers();

        // Start playback -> default 3-second countdown holds CurrentSongMs at 0 and renders Skia overlay.
        initialHarness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.ReadyCountdown, initialHarness.Engine.Snapshot.State);
        Assert.True(initialHarness.ViewModel.Practice.IsPlaying);
        Assert.True(initialHarness.ViewModel.Practice.IsReadyCountdown);
        Assert.True(initialHarness.ViewModel.Practice.IsReadinessActive);
        Assert.Contains("3", initialHarness.ViewModel.Practice.ReadinessBannerText, StringComparison.Ordinal);
        Assert.True(initialHarness.ViewModel.ShouldContinueRendering());

        using SKBitmap stoppedOrStartOverlay = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.FallingNotes.DrawFrame(canvas, w, h),
            1000,
            440);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(stoppedOrStartOverlay));

        initialHarness.StepAndPump(1000.0);
        Assert.Equal(PracticeState.ReadyCountdown, initialHarness.Engine.Snapshot.State);
        Assert.Contains("2", initialHarness.ViewModel.Practice.ReadinessBannerText, StringComparison.Ordinal);
        Assert.Equal(0.0, initialHarness.Engine.Snapshot.CurrentSongMs, precision: 3);

        initialHarness.StepAndPump(1999.0);
        Assert.Equal(PracticeState.ReadyCountdown, initialHarness.Engine.Snapshot.State);
        Assert.Contains("1", initialHarness.ViewModel.Practice.ReadinessBannerText, StringComparison.Ordinal);
        Assert.Equal(0.0, initialHarness.Engine.Snapshot.CurrentSongMs, precision: 3);

        initialHarness.StepAndPump(1.0);
        Assert.Equal(PracticeState.Playing, initialHarness.Engine.Snapshot.State);
        Assert.False(initialHarness.ViewModel.Practice.IsReadinessActive);

        // Configure 2-second countdown in Settings, recreate harness to simulate restart, and verify resume countdown.
        initialHarness.ViewModel.NavigateToSettingsCommand.Execute(null);
        Assert.Equal(PracticeState.Paused, initialHarness.Engine.Snapshot.State);
        initialHarness.ViewModel.Settings.PlayModeCountdownSeconds = 2m;
        Assert.Equal(2, initialHarness.SettingsStore.Load().PlayModeCountdownSeconds);

        using E2EAppHarness restarted = initialHarness.RecreateForRestart();
        Assert.Equal(2m, restarted.ViewModel.Settings.PlayModeCountdownSeconds);
        Assert.Single(restarted.ViewModel.Library.Songs);
        restarted.ViewModel.Library.SelectedSong = restarted.ViewModel.Library.Songs[0];
        restarted.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        restarted.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.ReadyCountdown, restarted.Engine.Snapshot.State);
        Assert.Contains("2", restarted.ViewModel.Practice.ReadinessBannerText, StringComparison.Ordinal);

        restarted.StepAndPump(2000.0);
        Assert.Equal(PracticeState.Playing, restarted.Engine.Snapshot.State);

        // Play first note, advance slightly, pause, then resume -> 2s countdown runs again before advancing.
        restarted.MockInput.EmitEvent(new MidiInputEvent(restarted.Clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        restarted.StepAndPump(200.0);
        restarted.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.Paused, restarted.Engine.Snapshot.State);
        double pausedMs = restarted.Engine.Snapshot.CurrentSongMs;

        restarted.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.ReadyCountdown, restarted.Engine.Snapshot.State);
        Assert.Contains("2", restarted.ViewModel.Practice.ReadinessBannerText, StringComparison.Ordinal);

        restarted.StepAndPump(1999.0);
        Assert.Equal(PracticeState.ReadyCountdown, restarted.Engine.Snapshot.State);
        Assert.Equal(pausedMs, restarted.Engine.Snapshot.CurrentSongMs, precision: 3);

        restarted.StepAndPump(1.0);
        Assert.Equal(PracticeState.Playing, restarted.Engine.Snapshot.State);
    }

    [Fact]
    public void T1_Readiness_02_WaitForFirstKey_PersistsAcrossRestart_HoldsOnWrongKeys_AndHighlightsWaitTargets()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                // Chord C4 + E4 at 0 ms, then G4 at 500 ms
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (0, MidiFixtureBuilder.NoteOn(0, 64, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (0, MidiFixtureBuilder.NoteOff(0, 64)),
                (240, MidiFixtureBuilder.NoteOn(0, 67, 90)),
                (480, MidiFixtureBuilder.NoteOff(0, 67))));

        using var initialHarness = new E2EAppHarness("t1_readiness_02", initialSettings: new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            ViewMode = PracticeViewMode.SheetMusic,
            ShowAllPracticeControls = true
        });
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, initialHarness.ViewModel.Settings.SelectedPlayModeStartReadiness);
        Assert.False(initialHarness.ViewModel.Settings.IsPlayModeCountdownEnabled);
        initialHarness.ImportFixture("wait_first_key.mid", midiBytes);

        // Switch Countdown -> WaitForFirstKey via SettingsViewModel and persist across restart.
        initialHarness.ViewModel.NavigateToSettingsCommand.Execute(null);
        initialHarness.ViewModel.Settings.SelectedPlayModeStartReadiness = PlayModeStartReadiness.Countdown;
        Assert.True(initialHarness.ViewModel.Settings.IsPlayModeCountdownEnabled);
        initialHarness.ViewModel.Settings.SelectedPlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey;
        Assert.False(initialHarness.ViewModel.Settings.IsPlayModeCountdownEnabled);

        using E2EAppHarness restarted = initialHarness.RecreateForRestart();
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, restarted.ViewModel.Settings.SelectedPlayModeStartReadiness);
        restarted.ViewModel.Library.SelectedSong = restarted.ViewModel.Library.Songs[0];
        restarted.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        using E2ERendererHost renderers = restarted.CreateRenderers();

        restarted.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.WaitingForStartKey, restarted.Engine.Snapshot.State);
        Assert.True(restarted.ViewModel.Practice.IsWaitingForStartKey);
        Assert.True(restarted.ViewModel.Practice.IsReadinessActive);
        Assert.True(restarted.Engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(restarted.Engine.Snapshot.WaitTargetKeys[64]);

        // Render both FallingNotes (keyboard strip) and SheetMusic with readiness overlay.
        using SKBitmap sheetFrame = HeadlessUiProbe.CaptureRendererFrame(
            (canvas, w, h) => renderers.SheetMusic.DrawFrame(canvas, w, h),
            1000,
            300);
        Assert.True(HeadlessUiProbe.HasNonUniformPixels(sheetFrame));

        // Wrong key does not start song or count as wrong note.
        restarted.StepAndPump(2500.0);
        restarted.MockInput.EmitEvent(new MidiInputEvent(restarted.Clock.NowTicks, 0x90, 61, 90, MidiEventKind.NoteOn));
        restarted.MockInput.EmitEvent(new MidiInputEvent(restarted.Clock.NowTicks, 0x80, 61, 0, MidiEventKind.NoteOff));
        restarted.StepAndPump(0.0);
        Assert.Equal(PracticeState.WaitingForStartKey, restarted.Engine.Snapshot.State);
        Assert.Equal(0.0, restarted.Engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(0, restarted.Engine.Snapshot.WrongNoteCount);

        // Press C4 (60) followed immediately by E4 (64) -> song starts and grades both chord notes Perfect.
        restarted.StepAndPump(100.0);
        restarted.MockInput.EmitEvent(new MidiInputEvent(restarted.Clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        restarted.StepAndPump(10.0);
        restarted.MockInput.EmitEvent(new MidiInputEvent(restarted.Clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        restarted.StepAndPump(0.0);

        Assert.Equal(PracticeState.Playing, restarted.Engine.Snapshot.State);
        Assert.False(restarted.ViewModel.Practice.IsReadinessActive);
        Assert.Equal(NoteGrade.Perfect, restarted.Engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, restarted.Engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, restarted.Engine.Snapshot.Combo);
    }

    [Fact]
    public void T1_Rewind_01_MidSongPauseAfterMissedNotesAndChord_RewindsAndCompletesCleanlyOnResume()
    {
        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(
            0,
            480,
            MidiFixtureBuilder.BuildTrackPayload(
                (0, MidiFixtureBuilder.SetTempo(500_000)),
                (0, MidiFixtureBuilder.TimeSignature(4, 2)),
                // C4 at 0ms, D4+F#4 chord at 500ms, G4 at 1200ms
                (0, MidiFixtureBuilder.NoteOn(0, 60, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 60)),
                (240, MidiFixtureBuilder.NoteOn(0, 62, 90)),
                (0, MidiFixtureBuilder.NoteOn(0, 66, 90)),
                (240, MidiFixtureBuilder.NoteOff(0, 62)),
                (0, MidiFixtureBuilder.NoteOff(0, 66)),
                (432, MidiFixtureBuilder.NoteOn(0, 67, 90)),
                (480, MidiFixtureBuilder.NoteOff(0, 67))));

        using var harness = new E2EAppHarness("t1_rewind_01", initialSettings: new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 1,
            ShowAllPracticeControls = true
        });
        harness.ImportFixture("rewind_chord.mid", midiBytes);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);

        // Start (1s countdown), hit C4 at 0ms.
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(1000.0);
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(0.0);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[0]);

        // Hit only D4 (62) at 500ms, miss F#4 (66), advance to 800ms -> F#4 is Miss.
        harness.StepAndPump(500.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(300.0);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Miss, harness.Engine.Snapshot.NoteGrades[2]);
        Assert.Equal(1, harness.Engine.Snapshot.MissCount);

        // Pause at 800ms -> rewinds to 500ms and resets both chord notes to Pending.
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.Paused, harness.Engine.Snapshot.State);
        Assert.Equal(500.0, harness.Engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(NoteGrade.Pending, harness.Engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Pending, harness.Engine.Snapshot.NoteGrades[2]);
        Assert.Equal(0, harness.Engine.Snapshot.MissCount);
        Assert.Equal(1, harness.Engine.Snapshot.Combo);

        // Switch to WaitForFirstKey before resuming -> resume awaits chord at 500ms, accepts D4+F#4, then finishes song.
        harness.ViewModel.ApplyAndPersistSettings(s => s with { PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey });
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.WaitingForStartKey, harness.Engine.Snapshot.State);
        Assert.True(harness.Engine.Snapshot.WaitTargetKeys[62]);
        Assert.True(harness.Engine.Snapshot.WaitTargetKeys[66]);

        harness.StepAndPump(400.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x80, 62, 0, MidiEventKind.NoteOff));
        harness.StepAndPump(10.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(10.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 66, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(0.0);
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);
        Assert.Equal(3, harness.Engine.Snapshot.Combo);

        // Play final G4 at 1200ms (700ms after 500ms resume point minus 10ms).
        harness.StepAndPump(690.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 67, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(0.0);
        Assert.Equal(4, harness.Engine.Snapshot.Combo);

        harness.StepAndPump(1200.0);
        Assert.Equal(PracticeState.Completed, harness.Engine.Snapshot.State);
        PracticeRunResult result = Assert.IsType<PracticeRunResult>(harness.Engine.LastRunResult);
        Assert.Equal(4, result.PerfectCount);
        Assert.Equal(0, result.MissCount);
        Assert.Equal(100.0, result.AccuracyPercent, precision: 3);
        Assert.Single(harness.RunHistoryStore.GetAll());
    }

    [Fact]
    public void T1_Rewind_02_InactiveHandInterleavedAndMultiplePauses_RewindsToActiveHandAndPreservesEarlierGrades()
    {
        byte[] trackRh = MidiFixtureBuilder.BuildTrackPayload(
            (0, MidiFixtureBuilder.TrackName("Right Hand")),
            (0, MidiFixtureBuilder.SetTempo(500_000)),
            (0, MidiFixtureBuilder.TimeSignature(4, 2)),
            (0, MidiFixtureBuilder.NoteOn(0, 64, 90)),     // RH 0 @ 0ms
            (240, MidiFixtureBuilder.NoteOff(0, 64)),
            (240, MidiFixtureBuilder.NoteOn(0, 67, 90)),   // RH 1 @ 500ms
            (240, MidiFixtureBuilder.NoteOff(0, 67)),
            (480, MidiFixtureBuilder.NoteOn(0, 72, 90)),   // RH 2 @ 1250ms
            (240, MidiFixtureBuilder.NoteOff(0, 72)));

        byte[] trackLh = MidiFixtureBuilder.BuildTrackPayload(
            (0, MidiFixtureBuilder.TrackName("Left Hand")),
            (720, MidiFixtureBuilder.NoteOn(1, 48, 85)),   // LH @ 750ms (between RH 1 and pause)
            (240, MidiFixtureBuilder.NoteOff(1, 48)));

        byte[] midiBytes = MidiFixtureBuilder.BuildSmf(1, 480, trackRh, trackLh);

        using var harness = new E2EAppHarness("t1_rewind_02", initialSettings: new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            OutputMode = MidiOutputMode.PianoMidiOut,
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 1,
            ShowAllPracticeControls = true
        });
        harness.ImportFixture("two_hand_rewind.mid", midiBytes);
        harness.ViewModel.Library.PracticeSelectedSongCommand.Execute(null);
        harness.ViewModel.Practice.SelectedHand = PracticeHand.Right;

        // Start (1s countdown), play RH 0 (64) at 0ms, miss RH 1 (67) at 500ms, let LH (48) auto-play at 750ms, pause at 900ms.
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(1000.0);
        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(900.0);

        Assert.Contains(harness.MockOutput.NoteOns, n => n.Channel == 1 && n.Note == 48);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Miss, harness.Engine.Snapshot.NoteGrades[1]);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.Paused, harness.Engine.Snapshot.State);
        Assert.Equal(500.0, harness.Engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, harness.Engine.Snapshot.NoteGrades[1]);

        // Clear output log, resume -> 1s countdown, hit RH 1 (67) at 500ms, verify LH (48) replays at 750ms, miss RH 2 (72) at 1250ms, pause at 1450ms.
        harness.MockOutput.ClearRecorded();
        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        harness.StepAndPump(1000.0);
        Assert.Equal(PracticeState.Playing, harness.Engine.Snapshot.State);

        harness.MockInput.EmitEvent(new MidiInputEvent(harness.Clock.NowTicks, 0x90, 67, 90, MidiEventKind.NoteOn));
        harness.StepAndPump(350.0); // reaches 850ms song time (inside LH 750ms..1000ms window)
        harness.StepAndPump(600.0); // reaches 1450ms song time (RH 2 @ 1250ms expires)
        Assert.Contains(harness.MockOutput.NoteOns, n => n.Channel == 1 && n.Note == 48);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Miss, harness.Engine.Snapshot.NoteGrades[3]);

        harness.ViewModel.Practice.TogglePlayPauseCommand.Execute(null);
        Assert.Equal(PracticeState.Paused, harness.Engine.Snapshot.State);
        Assert.Equal(1250.0, harness.Engine.Snapshot.CurrentSongMs, precision: 3);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Perfect, harness.Engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Pending, harness.Engine.Snapshot.NoteGrades[3]);
    }
}
