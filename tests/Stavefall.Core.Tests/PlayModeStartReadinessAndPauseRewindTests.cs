using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class PlayModeStartReadinessAndPauseRewindTests : IDisposable
{
    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _tempDir;

    public PlayModeStartReadinessAndPauseRewindTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Stavefall_PlayReadiness_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void AppSettings_PlayModeReadinessDefaults_NormalizeAndRoundTripPersistCorrectly()
    {
        var defaults = new AppSettings();
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, defaults.PlayModeStartReadiness);
        Assert.Equal(3, defaults.PlayModeCountdownSeconds);
        Assert.Equal(0, AppSettings.MinPlayModeCountdownSeconds);
        Assert.Equal(10, AppSettings.MaxPlayModeCountdownSeconds);

        AppSettings normalizedInvalid = (new AppSettings
        {
            PlayModeStartReadiness = (PlayModeStartReadiness)99,
            PlayModeCountdownSeconds = -4
        }).Normalize();
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, normalizedInvalid.PlayModeStartReadiness);
        Assert.Equal(0, normalizedInvalid.PlayModeCountdownSeconds);

        AppSettings normalizedHigh = (new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 42
        }).Normalize();
        Assert.Equal(PlayModeStartReadiness.Countdown, normalizedHigh.PlayModeStartReadiness);
        Assert.Equal(10, normalizedHigh.PlayModeCountdownSeconds);

        var store = new SettingsStore(_tempDir);
        AppSettings initialLoaded = store.Load();
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, initialLoaded.PlayModeStartReadiness);
        Assert.Equal(3, initialLoaded.PlayModeCountdownSeconds);

        AppSettings saved = store.Save(new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 7
        });
        AppSettings reloaded = store.Load();
        Assert.Equal(PlayModeStartReadiness.Countdown, saved.PlayModeStartReadiness);
        Assert.Equal(7, saved.PlayModeCountdownSeconds);
        Assert.Equal(saved, reloaded);

        AppSettings reset = store.Reset();
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, reset.PlayModeStartReadiness);
        Assert.Equal(3, reset.PlayModeCountdownSeconds);
        Assert.Equal(reset, store.Load());
    }

    [Theory]
    [InlineData("{}", PlayModeStartReadiness.WaitForFirstKey, 3)]
    [InlineData("{\"theme\":\"Dark\"}", PlayModeStartReadiness.WaitForFirstKey, 3)]
    [InlineData("{\"playModeStartReadiness\":\"Countdown\"}", PlayModeStartReadiness.Countdown, 3)]
    [InlineData("{\"playModeStartReadiness\":\"WaitForFirstKey\"}", PlayModeStartReadiness.WaitForFirstKey, 3)]
    [InlineData("{\"playModeCountdownSeconds\":5}", PlayModeStartReadiness.WaitForFirstKey, 5)]
    [InlineData("{\"playModeCountdownSeconds\":0}", PlayModeStartReadiness.WaitForFirstKey, 0)]
    public void SettingsStore_PartialJson_PreservesReadinessDefaultsAndSpecifiedFields(
        string json,
        PlayModeStartReadiness expectedReadiness,
        int expectedSeconds)
    {
        Directory.CreateDirectory(_tempDir);
        var store = new SettingsStore(_tempDir);
        File.WriteAllText(store.SettingsFilePath, json);

        AppSettings loaded = store.Load();

        Assert.Equal(expectedReadiness, loaded.PlayModeStartReadiness);
        Assert.Equal(expectedSeconds, loaded.PlayModeCountdownSeconds);
    }

    [Fact]
    public void StavefallJsonContext_PlayModeReadiness_MatchesLegacyWireFormatAndValidatesTokens()
    {
        var settings = new AppSettings
        {
            PracticeMode = PracticeMode.PlayAlong,
            PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey,
            PlayModeCountdownSeconds = 6
        };

        string sourceGenJson = JsonSerializer.Serialize(settings, StavefallJsonContext.Default.AppSettings);
        string legacyJson = JsonSerializer.Serialize(settings, LegacyJsonOptions);
        Assert.Equal(legacyJson, sourceGenJson);
        Assert.Contains("\"playModeStartReadiness\": \"WaitForFirstKey\"", sourceGenJson, StringComparison.Ordinal);
        Assert.Contains("\"playModeCountdownSeconds\": 6", sourceGenJson, StringComparison.Ordinal);

        AppSettings roundTripped = JsonSerializer.Deserialize(sourceGenJson, StavefallJsonContext.Default.AppSettings)!;
        Assert.Equal(settings, roundTripped);

        AppSettings numericEnum = JsonSerializer.Deserialize(
            "{\"playModeStartReadiness\":1,\"playModeCountdownSeconds\":4}",
            StavefallJsonContext.Default.AppSettings)!;
        Assert.Equal(PlayModeStartReadiness.WaitForFirstKey, numericEnum.PlayModeStartReadiness);
        Assert.Equal(4, numericEnum.PlayModeCountdownSeconds);

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"playModeStartReadiness\":\"999\"}", StavefallJsonContext.Default.AppSettings));
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize("{\"playModeCountdownSeconds\":\"abc\"}", StavefallJsonContext.Default.AppSettings));
    }

    [Fact]
    public void CountdownMode_DefaultThreeSeconds_WaitsExactDurationOnStartAndResumeRegardlessOfTempo()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (1000.0, 62)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue, settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetTempoPercent(50);

        Assert.Equal(PlayModeStartReadiness.Countdown, engine.PlayModeStartReadiness);
        Assert.Equal(3, engine.PlayModeCountdownSeconds);

        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.True(engine.Snapshot.IsReadyCountdown);
        Assert.Equal(3, engine.Snapshot.ReadyCountdownTotalSeconds);
        Assert.Equal(3, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.Equal(0.0, engine.Snapshot.ReadyCountdownProgress, precision: 4);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        Assert.True(engine.TryGetNextWakeTicks(clock.NowTicks, out long wake1));
        Assert.Equal(clock.MillisecondsToTicks(1000.0), wake1);

        // Input before countdown completes updates live key state passively without grading or wrong-note penalty.
        clock.AdvanceMs(1000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 65, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 65, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(2, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.InRange(engine.Snapshot.ReadyCountdownProgress, 0.33, 0.34);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);

        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // 1ms before deadline: still in ReadyCountdown.
        clock.AdvanceMs(999.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // Crossing 3000ms wall-clock deadline enters Playing and accepts exact-deadline NoteOn.
        clock.AdvanceMs(1.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 95, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsReadyCountdown);
        Assert.Equal(0, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.Equal(0, engine.Snapshot.ReadyCountdownTotalSeconds);
        Assert.Equal(0.0, engine.Snapshot.ReadyCountdownProgress, precision: 4);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(1, engine.Snapshot.PerfectCount);

        // Advance to 500ms song time (1000ms real time at 50% tempo), pause, then resume -> countdown runs again.
        clock.AdvanceMs(1000.0);
        engine.Update(clock.NowTicks);
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        double pausedSongMs = engine.Snapshot.CurrentSongMs;

        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(3, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.Equal(pausedSongMs, engine.Snapshot.CurrentSongMs, precision: 4);

        clock.AdvanceMs(2999.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(pausedSongMs, engine.Snapshot.CurrentSongMs, precision: 4);

        clock.AdvanceMs(1.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(pausedSongMs, engine.Snapshot.CurrentSongMs, precision: 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void CountdownMode_ConfiguredDurations_WaitExpectedSecondsAndZeroStartsImmediately(int seconds)
    {
        SongModel song = CreateSequentialSong([(0.0, 60)], durationMs: 1500.0);
        var clock = new FakePracticeClock();
        var settings = new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = seconds
        };
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        if (seconds == 0)
        {
            Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
            Assert.False(engine.Snapshot.IsReadyCountdown);
            return;
        }

        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(seconds, engine.Snapshot.ReadyCountdownTotalSeconds);
        Assert.Equal(seconds, engine.Snapshot.ReadyCountdownRemainingSeconds);

        clock.AdvanceMs(seconds * 1000.0 - 1.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(1, engine.Snapshot.ReadyCountdownRemainingSeconds);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        clock.AdvanceMs(1.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);
    }

    [Fact]
    public void CountdownMode_SteadyStateUpdate_AllocatesZeroManagedBytes()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (500.0, 62)], durationMs: 2000.0);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 5 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();

        // Warm up JIT / internal buffers.
        clock.AdvanceMs(16.0);
        engine.Update(clock.NowTicks);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 60; i++)
        {
            clock.AdvanceMs(16.0);
            engine.Update(clock.NowTicks);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
    }

    [Fact]
    public void CountdownMode_SupportsPauseStopRestartSeekModeSwitchAndLiveReadinessChanges()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (1000.0, 62)], durationMs: 3000.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue, settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 4 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        // Pause during ReadyCountdown -> Paused without advancing song time.
        engine.Play();
        clock.AdvanceMs(1200.0);
        engine.Update(clock.NowTicks);
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsReadyCountdown);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // Stop during ReadyCountdown -> Stopped.
        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        engine.Stop();
        Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsReadyCountdown);

        // SeekToMs during ReadyCountdown preserves ReadyCountdown at target ms instead of escaping directly to Playing.
        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        engine.SeekToMs(600.0);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(600.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // Restart re-enters ReadyCountdown from 0ms.
        engine.Restart();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // Live switch to 1s after 1500ms elapsed transitions cleanly to Playing.
        clock.AdvanceMs(1500.0);
        engine.Update(clock.NowTicks);
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 1);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        // Live switch from ReadyCountdown to WaitForFirstKey.
        engine.Stop();
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 3);
        engine.Play();
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.WaitForFirstKey, 3);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);

        // SetMode away from PlayAlong during readiness exits cleanly into Playing.
        engine.SetMode(PracticeMode.Listen);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForStartKey);
    }

    [Fact]
    public void Readiness_AppliesOnlyToPlayAlongAndPreservesCountInPrecedence()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (1000.0, 62)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var settings = new AppSettings
        {
            PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey,
            PlayModeCountdownSeconds = 4
        };
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: settings);
        engine.LoadSong(song);

        // Listen mode enters Playing directly.
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        // Wait mode enters WaitingForChord on Update, never WaitingForStartKey.
        engine.Stop();
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForStartKey);

        // CountInEnabled takes precedence on initial start, while resume from non-count-in pause uses readiness.
        engine.Stop();
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(true);
        engine.Play();
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);

        clock.AdvanceMs(2000.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);

        clock.AdvanceMs(100.0);
        engine.Update(clock.NowTicks);
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);

        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
    }

    [Fact]
    public void WaitForFirstKey_HoldsOnWrongAndPreHeldKeys_AdvancesAndGradesOnFreshExpectedKeyEvenWithLatencyOffset()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (500.0, 62)], durationMs: 2000.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings
        {
            LatencyOffsetMs = 40.0,
            PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey
        };
        using var engine = new PracticeEngine(clock, queue, settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        // Pre-hold expected key 60 before pressing Play -> must be released and re-pressed.
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.True(engine.Snapshot.IsWaitingForStartKey);
        Assert.Equal(0.0, engine.Snapshot.WaitStartKeyTimeMs, precision: 4);
        Assert.Equal(60, engine.Snapshot.WaitStartKeyPitch);
        Assert.Equal(1, engine.Snapshot.WaitStartKeyTargetCount);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.False(engine.TryGetNextWakeTicks(clock.NowTicks, out _));

        // Pressing wrong keys does not advance playhead or penalize WrongNoteCount.
        clock.AdvanceMs(3000.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 90, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 61, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

        // Releasing pre-held key 60 keeps waiting.
        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);

        // Fresh NoteOn for expected key 60 starts playback and grades Perfect despite non-zero LatencyOffsetMs.
        clock.AdvanceMs(100.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForStartKey);
        Assert.False(engine.Snapshot.WaitTargetKeys[60]);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
    }

    [Fact]
    public void WaitForFirstKey_LeadingRest_LeavesFutureNotePendingAndAvoidsWrongNote()
    {
        SongModel song = CreateSequentialSong([(1000.0, 64), (1500.0, 67)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey };
        using var engine = new PracticeEngine(clock, queue, settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(1000.0, engine.Snapshot.WaitStartKeyTimeMs, precision: 4);
        Assert.Equal(64, engine.Snapshot.WaitStartKeyPitch);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);

        // Pressing E4 (64) begins playback from 0ms without marking a wrong note or consuming the 1000ms note early.
        clock.AdvanceMs(500.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(0, engine.Snapshot.WrongNoteCount);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

        // Release and play E4 at 1000ms song time -> graded Perfect.
        clock.AdvanceMs(50.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 64, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(950.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
    }

    [Fact]
    public void WaitForFirstKey_ChordStartHandFilterLoopBoundsAndEmptyActiveNotes_WorkCleanly()
    {
        // Notes: LH 48 @ 0ms, RH chord 60+64 @ 0ms, RH 67 @ 1000ms (Bar 2).
        SongModel song = new(
            Id: "wait-start-complex",
            Title: "Wait Start Complex",
            FilePath: "wait-start-complex.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 3, 0, 64, 60, 67, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 48, 48, 48, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 1, 1, 48, 90, 0, 480, 0.0, 500.0, HandAssignment.Left),
                new SongNote(1, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 90, 10, 480, 10.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 67, 90, 1920, 2400, 1000.0, 1500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 1000.0, 4, 4),
                new BarMarker(2, 1920, 3840, 1000.0, 2000.0, 4, 4)
            ]);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey };
        using var engine = new PracticeEngine(clock, queue, settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);

        // RH chord start: WaitStartKeyTargetCount == 2, WaitStartKeyPitch == -1, LH 48 is NOT awaited.
        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.Equal(-1, engine.Snapshot.WaitStartKeyPitch);
        Assert.Equal(2, engine.Snapshot.WaitStartKeyTargetCount);
        Assert.False(engine.Snapshot.WaitTargetKeys[48]);
        Assert.True(engine.Snapshot.WaitTargetKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64]);

        // Switching hand live to Left updates awaited key to 48; switching back to Right restores 60+64.
        engine.SetHand(PracticeHand.Left);
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.Equal(48, engine.Snapshot.WaitStartKeyPitch);
        Assert.Equal(1, engine.Snapshot.WaitStartKeyTargetCount);
        Assert.True(engine.Snapshot.WaitTargetKeys[48]);
        Assert.False(engine.Snapshot.WaitTargetKeys[60]);

        engine.SetHand(PracticeHand.Right);
        Assert.Equal(2, engine.Snapshot.WaitStartKeyTargetCount);

        // Loop on Bar 2 in Left-hand mode has 0 active-hand notes -> enters Playing immediately without hanging.
        engine.SetHand(PracticeHand.Left);
        engine.SetLoopBars(2, 2);
        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForStartKey);

        // Loop on Bar 2 in Right-hand mode -> awaits RH 67 at 1000ms.
        engine.Stop();
        engine.SetHand(PracticeHand.Right);
        engine.Play();
        Assert.Equal(PracticeState.WaitingForStartKey, engine.Snapshot.State);
        Assert.Equal(1000.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(67, engine.Snapshot.WaitStartKeyPitch);

        // Live switch to Countdown during WaitingForStartKey clears wait keys and enters ReadyCountdown.
        engine.SetPlayModeStartReadiness(PlayModeStartReadiness.Countdown, 2);
        Assert.Equal(PracticeState.ReadyCountdown, engine.Snapshot.State);
        Assert.False(engine.Snapshot.IsWaitingForStartKey);
        Assert.False(engine.Snapshot.WaitTargetKeys[67]);
    }

    [Theory]
    [InlineData(PlayModeStartReadiness.Countdown, 2)]
    [InlineData(PlayModeStartReadiness.WaitForFirstKey, 0)]
    public void PauseRewind_SingleMissedNote_RewindsRevertsMissAndAcceptsExpectedKeyOnResume(
        PlayModeStartReadiness readiness,
        int countdownSeconds)
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (500.0, 62), (1200.0, 64)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings
        {
            PlayModeStartReadiness = readiness,
            PlayModeCountdownSeconds = countdownSeconds
        };
        using var engine = new PracticeEngine(clock, queue, settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        AdvanceReadinessToPlaying(engine, clock, queue, readiness, countdownSeconds, expectedFirstPitch: 60);

        // Hit note 0 at 0ms if Countdown started cleanly; WaitForFirstKey already graded note 0.
        if (readiness == PlayModeStartReadiness.Countdown)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
        }
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(1, engine.Snapshot.Combo);

        // Advance to 750ms without playing note 1 (at 500ms) -> note 1 expires as Miss.
        clock.AdvanceMs(750.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(1, engine.Snapshot.MissCount);
        Assert.Equal(0, engine.Snapshot.Combo);
        Assert.Equal(1, engine.Snapshot.MaxCombo);

        // Pause at 750ms -> rewinds to 500ms, reverts Miss and restores Combo to 1.
        engine.Pause();
        Assert.Equal(PracticeState.Paused, engine.Snapshot.State);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.Combo);
        Assert.Equal(0.0f, engine.Snapshot.MissFlashIntensity);

        // Resume -> applies active readiness at 500ms, then accepts key 62 for rewound note 1!
        engine.Play();
        AdvanceReadinessToPlaying(engine, clock, queue, readiness, countdownSeconds, expectedFirstPitch: 62);
        if (readiness == PlayModeStartReadiness.Countdown)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 62, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
        }
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, engine.Snapshot.Combo);

        // Play note 2 at 1200ms and complete run with 100% accuracy and 0 bar mistakes.
        clock.AdvanceMs(700.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        clock.AdvanceMs(1400.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(PracticeState.Completed, engine.Snapshot.State);
        PracticeRunResult result = Assert.IsType<PracticeRunResult>(engine.LastRunResult);
        Assert.Equal(3, result.PerfectCount);
        Assert.Equal(0, result.MissCount);
        Assert.Equal(100.0, result.AccuracyPercent, precision: 3);
        Assert.Empty(result.GetTopMistakeBars());
    }

    [Fact]
    public void PauseRewind_MultipleConsecutiveMissedNotes_RewindsOnlyToLastPosition()
    {
        SongModel song = CreateSequentialSong([(0.0, 60), (500.0, 62), (1200.0, 64)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        clock.AdvanceMs(750.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(2, engine.Snapshot.MissCount);

        engine.Pause();

        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(1, engine.Snapshot.MissCount);
    }

    [Fact]
    public void PauseRewind_MissedOrPartiallyHitChordWithinTolerance_RewindsToChordStartAndResetsWholeChord()
    {
        SongModel song = CreateSequentialSong(
            [(0.0, 60), (500.0, 64), (512.0, 67), (1200.0, 72)],
            durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue, settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        engine.Play();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        // Hit 64 at 500ms, miss 67 at 512ms, pause at 800ms.
        clock.AdvanceMs(500.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 64, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(300.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[2]);

        engine.Pause();

        // Rewound to chord start 500ms with BOTH chord notes reset to Pending and combo restored to 1.
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[2]);
        Assert.Equal(1, engine.Snapshot.PerfectCount);
        Assert.Equal(0, engine.Snapshot.MissCount);
        Assert.Equal(1, engine.Snapshot.Combo);
    }

    [Fact]
    public void PauseRewind_WithInactiveHandNotesBetweenActiveNoteAndPause_RewindsToLastActiveHandAndReplaysAccompaniment()
    {
        SongModel song = new(
            Id: "rewind-hand-filter",
            Title: "Rewind Hand Filter",
            FilePath: "rewind-hand-filter.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 64, 64, 64, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 48, 48, 48, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 64, 90, 480, 720, 500.0, 750.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 720, 960, 750.0, 1000.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 2400, 0.0, 2500.0, 4, 4)]);

        var clock = new FakePracticeClock();
        var output = new FakeMidiOutput();
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), output, new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Right);
        engine.SetAutoPlayInactiveHand(true);

        engine.Play();
        clock.AdvanceMs(900.0);
        engine.Update(clock.NowTicks);

        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 1, 48, 90));

        engine.Pause();
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

        output.SentMessages.Clear();
        engine.Play();
        clock.AdvanceMs(300.0);
        engine.Update(clock.NowTicks);
        Assert.Contains(output.SentMessages, m => m == ("NoteOn", 1, 48, 90));
    }

    [Fact]
    public void PauseRewind_EdgeCases_ExactOnset_BeforeFirstNoteWithNegativeLatency_AndMultiplePauses()
    {
        SongModel song = CreateSequentialSong([(500.0, 60), (1200.0, 62)], durationMs: 2500.0);
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var settings = new AppSettings
        {
            LatencyOffsetMs = -200.0,
            PlayModeStartReadiness = PlayModeStartReadiness.Countdown,
            PlayModeCountdownSeconds = 0
        };
        using var engine = new PracticeEngine(clock, queue, settings: settings);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);

        // Before first active note (470ms < 500ms), note 0 expired early because OkMs (150) + LatencyOffset (-200) = -50ms -> expires at 450ms.
        engine.Play();
        clock.AdvanceMs(470.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);

        // Pausing before first active note holds 470ms without jumping negative and reverts early-expired note 0 back to Pending.
        engine.Pause();
        Assert.Equal(470.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(0, engine.Snapshot.MissCount);

        // Second Pause while already Paused is a no-op.
        engine.Pause();
        Assert.Equal(470.0, engine.Snapshot.CurrentSongMs, precision: 4);

        // Switch to 0ms latency, resume and advance exactly onto 500ms onset -> Pause holds 500ms and resets note 0 to Pending.
        engine.ApplySettings(new AppSettings { LatencyOffsetMs = 0.0, PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.Play();
        clock.AdvanceMs(30.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        engine.Pause();
        Assert.Equal(500.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[0]);

        // Play note 0 cleanly, miss note 1 at 1200ms, pause at 1400ms -> rewinds to 1200ms preserving note 0.
        engine.Play();
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);

        clock.AdvanceMs(900.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[1]);

        engine.Pause();
        Assert.Equal(1200.0, engine.Snapshot.CurrentSongMs, precision: 4);
        Assert.Equal(NoteGrade.Perfect, engine.Snapshot.NoteGrades[0]);
        Assert.Equal(NoteGrade.Pending, engine.Snapshot.NoteGrades[1]);
    }

    [Fact]
    public void PauseRewind_RespectsLoopBoundsAndAllocatesZeroManagedBytes()
    {
        SongModel song = CreateSequentialSong(
            [(0.0, 60), (2000.0, 62), (2400.0, 64), (4200.0, 67)],
            durationMs: 6000.0,
            barCount: 3);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.Countdown, PlayModeCountdownSeconds = 0 });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetLoopBars(2, 2); // Bar 2: [2000ms, 4000ms)

        engine.Play();
        clock.AdvanceMs(600.0);
        engine.Update(clock.NowTicks);

        // Warm up Pause once, then assert zero managed allocations on subsequent Pause rewind.
        engine.Pause();
        engine.Play();
        clock.AdvanceMs(700.0);
        engine.Update(clock.NowTicks);

        long before = GC.GetAllocatedBytesForCurrentThread();
        engine.Pause();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
        Assert.Equal(2400.0, engine.Snapshot.CurrentSongMs, precision: 4);
    }

    private static void AdvanceReadinessToPlaying(
        PracticeEngine engine,
        FakePracticeClock clock,
        MidiInputQueue queue,
        PlayModeStartReadiness readiness,
        int countdownSeconds,
        int expectedFirstPitch)
    {
        if (readiness == PlayModeStartReadiness.Countdown)
        {
            if (countdownSeconds > 0)
            {
                clock.AdvanceMs(countdownSeconds * 1000.0);
                engine.Update(clock.NowTicks);
            }
        }
        else
        {
            if (engine.Snapshot.ActiveInputKeys[expectedFirstPitch])
            {
                clock.AdvanceMs(10.0);
                queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, (byte)expectedFirstPitch, 0, MidiEventKind.NoteOff));
                engine.Update(clock.NowTicks);
            }
            clock.AdvanceMs(10.0);
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)expectedFirstPitch, 90, MidiEventKind.NoteOn));
            engine.Update(clock.NowTicks);
        }

        Assert.Equal(PracticeState.Playing, engine.Snapshot.State);
    }

    private static SongModel CreateSequentialSong(
        IReadOnlyList<(double StartMs, int Pitch)> notesSpec,
        double durationMs,
        int barCount = 1)
    {
        var notes = new SongNote[notesSpec.Count];
        for (int i = 0; i < notesSpec.Count; i++)
        {
            double startMs = notesSpec[i].StartMs;
            long startTick = (long)Math.Round(startMs * 480.0 / 500.0, MidpointRounding.AwayFromZero);
            notes[i] = new SongNote(i, 0, 0, notesSpec[i].Pitch, 90, startTick, startTick + 240, startMs, startMs + 250.0, HandAssignment.Right);
        }

        var bars = new BarMarker[barCount];
        for (int b = 0; b < barCount; b++)
        {
            long startTick = b * 1920L;
            bars[b] = new BarMarker(b + 1, startTick, 1920L, b * 2000.0, (b + 1) * 2000.0, 4, 4);
        }

        return new SongModel(
            Id: "seq-song",
            Title: "Sequential Song",
            FilePath: "seq.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: durationMs,
            TotalTicks: Math.Max(1920L, barCount * 1920L),
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", notesSpec.Count, 0, 62, 60, 72, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);
    }
}
