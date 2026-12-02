using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class Tier5HardeningTests : IDisposable
{
    private readonly string _scratchRoot;

    public Tier5HardeningTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, $"test_scratch_t5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [AvaloniaFact]
    public void BUG_T5_01_SheetMusicControl_Over160Chunks_EvictsDistantChunksAndNeverLeaksClaimStates()
    {
        SongModel song = CreateSongWithBars(360);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);
        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        for (int k = 0; k < 45; k++)
        {
            engine.SeekToMs((k * 17_000.0) % (360 * 2000.0));
            sheet.DrawFrame(surface.Canvas, 1280f, 360f);
            Thread.Yield();
        }

        object cache = typeof(SheetMusicControl).GetField("_chunkCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sheet)!;
        Type cacheType = cache.GetType();
        FieldInfo activeWorkersField = cacheType.GetField("ActiveWorkers")!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while ((int)activeWorkersField.GetValue(cache)! > 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        var pics = (SKPicture?[])cacheType.GetField("Pictures")!.GetValue(cache)!;
        var claims = (int[])cacheType.GetField("ClaimStates")!.GetValue(cache)!;
        int resident = (int)cacheType.GetField("ResidentCount")!.GetValue(cache)!;
        int activeWorkers = (int)activeWorkersField.GetValue(cache)!;

        Assert.Equal(0, activeWorkers);
        Assert.InRange(resident, 1, 160);
        Assert.Equal(resident, pics.Count(p => p is not null));
        for (int i = 0; i < claims.Length; i++)
        {
            Assert.False(claims[i] == 1 && pics[i] is null, $"Leaked claim state at chunk {i}.");
        }

        // Seek across all chunks sequentially after worker drain to verify evicted slots remain re-recordable.
        for (int b = 0; b < 360; b += 12)
        {
            engine.SeekToMs(b * 2000.0);
            sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        }

        resident = (int)cacheType.GetField("ResidentCount")!.GetValue(cache)!;
        Assert.InRange(resident, 1, 160);
        for (int i = 0; i < claims.Length; i++)
        {
            Assert.False(claims[i] == 1 && pics[i] is null, $"Leaked claim state after sequential seek at chunk {i}.");
        }
    }

    [AvaloniaFact]
    public async Task BUG_T5_02_LibraryViewModel_ResetSplitPointDuringSlowHydration_CancelledBySongSwitch_DoesNotOverwriteNewSong()
    {
        var lib = new LibraryService(Path.Combine(_scratchRoot, "bug_t5_02"));
        string songAId = lib.ImportFile(WriteMidiFile("heavyA.mid", noteCount: 40_000, pitch: 60)).Song!.Id;
        string songBId = lib.ImportFile(WriteMidiFile("lightB.mid", noteCount: 4, pitch: 72)).Song!.Id;
        Assert.True(lib.UpdateHandPreferences(songAId, null, 65));
        Assert.True(lib.UpdateHandPreferences(songBId, null, 72));

        using var vm = new LibraryViewModel(lib) { UseAsyncBackgroundWork = true };
        vm.SelectedSong = vm.Songs.First(s => s.Id == songBId);
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(72, vm.SplitPoint);

        vm.SelectedSong = vm.Songs.First(s => s.Id == songAId);
        vm.ResetSplitPointToMiddleCCommand.Execute(null);
        vm.SelectedSong = vm.Songs.First(s => s.Id == songBId);

        await Task.Delay(350);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(72, vm.SplitPoint);
        Assert.Equal(72, lib.GetById(songBId)!.SplitPoint);
        Assert.Equal(65, lib.GetById(songAId)!.SplitPoint);
    }

    [Fact]
    public void BUG_T5_03_SheetMusicQuantizer_EmptyBarsWithExtremeTotalTicks_DoesNotOverflowIntCount()
    {
        var song = new SongModel(
            Id: "extreme-ticks",
            Title: "Extreme Ticks",
            FilePath: "extreme.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 10_000_000.0,
            TotalTicks: 4_200_000_000_000L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: []);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        Assert.NotEmpty(score.Measures);
        Assert.InRange(score.Measures.Count, 1, 100_000);
        Assert.Equal(1, score.TotalNoteheadCount);
    }

    [Fact]
    public async Task GAP_T5_05_IdleAwareRenderTimer_PulsesStopsOnIdleAndHandlesPostDisposeSafely()
    {
        Assembly appAsm = typeof(SheetMusicControl).Assembly;
        Type timerType = appAsm.GetType("Stavefall.App.IdleAwareRenderTimer")!;
        Type renderTimerInterface = typeof(Dispatcher).Assembly.GetType("Avalonia.Rendering.IRenderTimer")!;
        MethodInfo createProxy = typeof(DispatchProxy).GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!
            .MakeGenericMethod(renderTimerInterface, timerType);
        var renderTimer = (IDisposable)createProxy.Invoke(null, null)!;
        MethodInfo pulse = timerType.GetMethod("Pulse", BindingFlags.Instance | BindingFlags.NonPublic)!;
        PropertyInfo runsInBg = renderTimerInterface.GetProperty("RunsInBackground")!;
        EventInfo tickEvent = renderTimerInterface.GetEvent("Tick")!;

        Assert.True((bool)runsInBg.GetValue(renderTimer)!);

        int ticks = 0;
        Action<TimeSpan> onTick = _ => Interlocked.Increment(ref ticks);

        try
        {
            tickEvent.AddEventHandler(renderTimer, onTick);

            // Wait for constructor's initial 700 ms startup pulse to fire and then auto-stop on idle.
            await Task.Delay(850);
            int afterStartup = Volatile.Read(ref ticks);
            Assert.True(afterStartup >= 2, $"Expected startup pulse ticks >= 2, got {afterStartup}.");

            await Task.Delay(120);
            Assert.Equal(afterStartup, Volatile.Read(ref ticks));

            // Pulse again for 80 ms, confirm ticks resume, then confirm idle auto-stop.
            pulse.Invoke(renderTimer, [80]);
            await Task.Delay(200);
            int afterPulse = Volatile.Read(ref ticks);
            Assert.True(afterPulse > afterStartup, $"Expected ticks to resume after Pulse(80); before={afterStartup}, after={afterPulse}.");

            await Task.Delay(120);
            Assert.Equal(afterPulse, Volatile.Read(ref ticks));

            tickEvent.RemoveEventHandler(renderTimer, onTick);
        }
        finally
        {
            renderTimer.Dispose();
        }

        int countAtDispose = Volatile.Read(ref ticks);
        pulse.Invoke(renderTimer, [50]);
        tickEvent.AddEventHandler(renderTimer, onTick);
        tickEvent.RemoveEventHandler(renderTimer, onTick);
        await Task.Delay(80);
        Assert.Equal(countAtDispose, Volatile.Read(ref ticks));
    }

    [Fact]
    public void GAP_T5_06_Win32WindowHelper_TrimWorkingSet_ExecutesWithoutThrowing()
    {
        MethodInfo trim = typeof(SheetMusicControl).Assembly
            .GetType("Stavefall.App.Win32WindowHelper")!
            .GetMethod("TrimWorkingSet", BindingFlags.Static | BindingFlags.NonPublic)!;
        trim.Invoke(null, null);
    }

    [Fact]
    public void GAP_T5_08_JsonIndexStore_TryProbeStamp_TracksMissingPopulatedRewriteAndDelete()
    {
        Type storeType = typeof(LibraryService).Assembly.GetType("Stavefall.Core.Storage.JsonIndexStore")!;
        Type stampType = typeof(LibraryService).Assembly.GetType("Stavefall.Core.Storage.FileStamp")!;
        MethodInfo tryProbe = storeType.GetMethod("TryProbeStamp", BindingFlags.Static | BindingFlags.NonPublic)!;
        PropertyInfo existsProp = stampType.GetProperty("Exists")!;
        PropertyInfo lengthProp = stampType.GetProperty("Length")!;

        string dir = Path.Combine(_scratchRoot, "stamp_probe");
        var lib = new LibraryService(dir);
        string indexPath = Path.Combine(dir, "library.json");

        object?[] missingArgs = [indexPath, null];
        Assert.True((bool)tryProbe.Invoke(null, missingArgs)!);
        Assert.False((bool)existsProp.GetValue(missingArgs[1])!);

        string midiPath = WriteMidiFile("stamp.mid", noteCount: 2, pitch: 60);
        SongModel imported = lib.ImportFile(midiPath).Song!;

        object?[] populatedArgs = [indexPath, null];
        Assert.True((bool)tryProbe.Invoke(null, populatedArgs)!);
        Assert.True((bool)existsProp.GetValue(populatedArgs[1])!);
        long initialLen = (long)lengthProp.GetValue(populatedArgs[1])!;
        Assert.True(initialLen > 0);

        // External rewrite with different length triggers cache reload.
        string raw = File.ReadAllText(indexPath);
        string updated = raw.Replace($"\"{imported.Title}\"", $"\"{imported.Title}_EXT\"", StringComparison.Ordinal);
        File.WriteAllText(indexPath, updated);
        File.SetLastWriteTimeUtc(indexPath, DateTime.UtcNow.AddSeconds(2));

        object?[] rewrittenArgs = [indexPath, null];
        Assert.True((bool)tryProbe.Invoke(null, rewrittenArgs)!);
        Assert.NotEqual(initialLen, (long)lengthProp.GetValue(rewrittenArgs[1])!);
        IReadOnlyList<LibraryEntry> reloaded = lib.GetAll();
        Assert.Single(reloaded);
        Assert.Equal($"{imported.Title}_EXT", reloaded[0].Title);

        // External delete invalidates cached index.
        File.Delete(indexPath);
        object?[] deletedArgs = [indexPath, null];
        Assert.True((bool)tryProbe.Invoke(null, deletedArgs)!);
        Assert.False((bool)existsProp.GetValue(deletedArgs[1])!);
        Assert.Empty(lib.GetAll());
    }

    [AvaloniaFact]
    public async Task GAP_T5_08_LibraryViewModel_SplitPointDebounce_CoalescesRapidChangesAndDisposesCleanly()
    {
        var lib = new LibraryService(Path.Combine(_scratchRoot, "split_debounce"));
        string songId = lib.ImportFile(WriteMidiFile("debounce.mid", noteCount: 4, pitch: 60)).Song!.Id;

        using var vm = new LibraryViewModel(lib) { UseAsyncBackgroundWork = true };
        vm.SelectedSong = vm.Songs.First(s => s.Id == songId);
        await Task.Delay(100);
        Dispatcher.UIThread.RunJobs();

        vm.SplitPoint = 61;
        vm.SplitPoint = 62;
        vm.SplitPoint = 67;

        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        lib.Flush();
        Assert.Equal(67, lib.GetById(songId)!.SplitPoint);

        // Disposing mid-debounce cancels cleanly with zero unhandled exceptions and does not persist stale change.
        vm.SplitPoint = 71;
        vm.Dispose();
        await Task.Delay(150);
        Dispatcher.UIThread.RunJobs();
        lib.Flush();
        Assert.Equal(67, lib.GetById(songId)!.SplitPoint);
    }

    [Fact]
    public void BUG_T5_09_SparseNotePlayback_80msLookahead1000msGaps_DispatchesAllNotesOnSchedule()
    {
        ITimerResolutionProvider timerProvider = OperatingSystem.IsWindows()
            ? WinMmTimerResolutionProvider.Instance
            : NullTimerResolutionProvider.Instance;

        var notes = new[]
        {
            new SongNote(0, 0, 0, 60, 96, 0L, 120L, 0.0, 250.0, HandAssignment.Right),
            new SongNote(1, 0, 0, 62, 96, 480L, 120L, 1000.0, 250.0, HandAssignment.Right),
            new SongNote(2, 0, 0, 64, 96, 960L, 120L, 2000.0, 250.0, HandAssignment.Right),
            new SongNote(3, 0, 0, 65, 96, 1440L, 120L, 3000.0, 250.0, HandAssignment.Right)
        };

        var song = new SongModel(
            Id: "sparse-t5-09",
            Title: "Sparse T5-09",
            FilePath: "sparse_t5_09.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 4, 0, 62.75, 60, 65, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0L, 0.0, 1_000_000L, 60.0)],
            TimeSignatures: [new TimeSignatureChange(0L, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0L, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0L, 1920L, 0.0, 4000.0, 4, 4)]);

        var recorded = new List<(int Pitch, long TimestampTicks)>();
        var output = new TimestampRecordingMidiOutput(recorded);

        using (var scheduler = new StopwatchOutputScheduler(
            StopwatchClock.Shared,
            output,
            lookaheadMs: 80.0,
            startBackgroundThread: true,
            timerResolutionProvider: timerProvider))
        using (var engine = new PracticeEngine(
            StopwatchClock.Shared,
            midiOutput: output,
            timerResolutionProvider: timerProvider))
        {
            engine.LoadSong(song);
            engine.SetMode(PracticeMode.Listen);
            engine.SetCountInEnabled(false);
            engine.SetMetronomeEnabled(false);
            engine.SetOutputScheduler(scheduler);

            engine.Play();
            long startTicks = StopwatchClock.Shared.NowTicks;
            while (StopwatchClock.Shared.TicksToMilliseconds(StopwatchClock.Shared.NowTicks - startTicks) < 3250.0)
            {
                engine.Update(StopwatchClock.Shared.NowTicks);
                Thread.Sleep(15);
            }

            engine.Stop();
        }

        Assert.Equal([60, 62, 64, 65], recorded.Select(r => r.Pitch).ToArray());
        for (int i = 1; i < recorded.Count; i++)
        {
            double gapMs = StopwatchClock.Shared.TicksToMilliseconds(recorded[i].TimestampTicks - recorded[i - 1].TimestampTicks);
            Assert.InRange(gapMs, 940.0, 1060.0);
        }
    }

    [Fact]
    public void BUG_T5_09_SchedulerIdleHysteresisAndEngineSessionScope_RetainBrieflyAndReleaseCleanly()
    {
        // 1. StopwatchOutputScheduler retains timer resolution across brief (< 2 s) idle gaps and releases after sustained idle or Dispose().
        var schedulerProvider = new CountingTimerResolutionProvider();
        using var firstDispatched = new ManualResetEventSlim(false);
        using var secondDispatched = new ManualResetEventSlim(false);
        using var thirdDispatched = new ManualResetEventSlim(false);
        int dispatchSeq = 0;
        var schedulerOutput = new TimestampRecordingMidiOutput([], () =>
        {
            int seq = Interlocked.Increment(ref dispatchSeq);
            if (seq == 1)
            {
                firstDispatched.Set();
            }
            else if (seq == 2)
            {
                secondDispatched.Set();
            }
            else if (seq == 3)
            {
                thirdDispatched.Set();
            }
        });

        using (var scheduler = new StopwatchOutputScheduler(
            StopwatchClock.Shared,
            schedulerOutput,
            lookaheadMs: 80.0,
            startBackgroundThread: true,
            timerResolutionProvider: schedulerProvider))
        {
            long gen = scheduler.CancelPending();
            scheduler.ScheduleNoteOn(StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(20.0), 0, 60, 90, gen);
            Assert.True(firstDispatched.Wait(TimeSpan.FromSeconds(3)), "Expected first scheduled NoteOn to dispatch.");
            Assert.Equal(1, schedulerProvider.ActiveScopeCount);

            // Brief idle (< 2000 ms hysteresis) must retain scope without churn.
            Thread.Sleep(250);
            Assert.Equal(1, schedulerProvider.ActiveScopeCount);
            Assert.Equal(0, schedulerProvider.ReleaseCount);

            scheduler.ScheduleNoteOn(StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(20.0), 0, 62, 90, gen);
            Assert.True(secondDispatched.Wait(TimeSpan.FromSeconds(3)), "Expected second scheduled NoteOn to dispatch.");
            Assert.Equal(1, schedulerProvider.AcquireCount);
            Assert.Equal(0, schedulerProvider.ReleaseCount);

            // Sustained idle (>= 2000 ms) must release the timer resolution scope cleanly.
            DateTime releaseDeadline = DateTime.UtcNow.AddSeconds(5);
            while (schedulerProvider.ActiveScopeCount > 0 && DateTime.UtcNow < releaseDeadline)
            {
                Thread.Sleep(25);
            }

            Assert.Equal(0, schedulerProvider.ActiveScopeCount);
            Assert.Equal(1, schedulerProvider.ReleaseCount);

            // Scheduling new work after sustained idle re-acquires, and Dispose() releases immediately inside hysteresis window.
            scheduler.ScheduleNoteOn(StopwatchClock.Shared.NowTicks + StopwatchClock.Shared.MillisecondsToTicks(20.0), 0, 64, 90, gen);
            Assert.True(thirdDispatched.Wait(TimeSpan.FromSeconds(3)), "Expected third scheduled NoteOn to dispatch.");
            Assert.Equal(2, schedulerProvider.AcquireCount);
            Assert.Equal(1, schedulerProvider.ActiveScopeCount);
        }

        Assert.Equal(0, schedulerProvider.ActiveScopeCount);
        Assert.Equal(2, schedulerProvider.ReleaseCount);

        // 2. PracticeEngine acquires on Play/Restart before advancing clock and releases on Pause/Stop/Dispose.
        var engineProvider = new CountingTimerResolutionProvider();
        var clock = new FakePracticeClock();
        SongModel song = CreateSongWithBars(2);
        using var engine = new PracticeEngine(clock, timerResolutionProvider: engineProvider);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        Assert.Equal(0, engineProvider.AcquireCount);

        engine.Play();
        Assert.Equal(1, engineProvider.AcquireCount);
        Assert.Equal(1, engineProvider.ActiveScopeCount);

        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(1, engineProvider.AcquireCount);
        Assert.Equal(1, engineProvider.ActiveScopeCount);

        engine.Pause();
        Assert.Equal(0, engineProvider.ActiveScopeCount);
        Assert.Equal(1, engineProvider.ReleaseCount);

        engine.Play();
        Assert.Equal(2, engineProvider.AcquireCount);
        Assert.Equal(1, engineProvider.ActiveScopeCount);

        engine.Stop();
        Assert.Equal(0, engineProvider.ActiveScopeCount);
        Assert.Equal(2, engineProvider.ReleaseCount);

        engine.Restart();
        Assert.Equal(3, engineProvider.AcquireCount);
        Assert.Equal(1, engineProvider.ActiveScopeCount);

        engine.Dispose();
        Assert.Equal(0, engineProvider.ActiveScopeCount);
        Assert.Equal(3, engineProvider.ReleaseCount);
    }

    private sealed class CountingTimerResolutionProvider : ITimerResolutionProvider
    {
        private int _acquireCount;
        private int _releaseCount;
        private int _activeScopeCount;

        public int AcquireCount => Volatile.Read(ref _acquireCount);
        public int ReleaseCount => Volatile.Read(ref _releaseCount);
        public int ActiveScopeCount => Volatile.Read(ref _activeScopeCount);

        public IDisposable AcquireHighResolution(uint periodMs = 1)
        {
            Interlocked.Increment(ref _acquireCount);
            Interlocked.Increment(ref _activeScopeCount);
            return new Scope(this);
        }

        private sealed class Scope(CountingTimerResolutionProvider owner) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._releaseCount);
                    Interlocked.Decrement(ref owner._activeScopeCount);
                }
            }
        }
    }

    private sealed class TimestampRecordingMidiOutput : IMidiOutput
    {
        private readonly List<(int Pitch, long TimestampTicks)> _noteOns;
        private readonly Action? _onNoteOn;
        private readonly object _sync = new();

        public TimestampRecordingMidiOutput(List<(int Pitch, long TimestampTicks)> noteOns, Action? onNoteOn = null)
        {
            _noteOns = noteOns;
            _onNoteOn = onNoteOn;
        }

        public MidiConnectionState State => MidiConnectionState.Connected;
        public MidiDeviceInfo? CurrentDevice => null;
        public IReadOnlyList<MidiDeviceInfo> GetDevices() => [];

        public bool Open(int deviceIndex, out string? errorMessage)
        {
            errorMessage = null;
            return true;
        }

        public void SendNoteOn(int channel, int note, int velocity)
        {
            lock (_sync)
            {
                _noteOns.Add((note, StopwatchClock.Shared.NowTicks));
            }

            _onNoteOn?.Invoke();
        }

        public void SendNoteOff(int channel, int note)
        {
        }

        public void SendControlChange(int channel, int controller, int value)
        {
        }

        public void SendAllNotesOff()
        {
        }

        public void Close()
        {
        }

        public void Dispose()
        {
        }
    }

    private static SongModel CreateSongWithBars(int barCount)
    {
        var bars = new BarMarker[barCount];
        var notes = new SongNote[barCount];
        for (int b = 0; b < barCount; b++)
        {
            long startTick = b * 1920L;
            double startMs = b * 2000.0;
            bars[b] = new BarMarker(b + 1, startTick, 1920L, startMs, startMs + 2000.0, 4, 4);
            notes[b] = new SongNote(b, 0, 0, 60 + (b % 12), 90, startTick, 480L, startMs, 500.0, HandAssignment.Right);
        }

        return new SongModel(
            Id: $"song-{barCount}",
            Title: $"Song {barCount}",
            FilePath: $"song_{barCount}.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", barCount, 0, 65, 60, 71, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);
    }

    private string WriteMidiFile(string fileName, int noteCount, int pitch)
    {
        string path = Path.Combine(_scratchRoot, fileName);
        using var trk = new MemoryStream();
        for (int i = 0; i < noteCount; i++)
        {
            byte note = (byte)Math.Clamp(pitch + (i % 12), 21, 108);
            WriteVarLen(trk, i == 0 ? 0u : 20u);
            trk.WriteByte(0x90);
            trk.WriteByte(note);
            trk.WriteByte(80);
            WriteVarLen(trk, 15u);
            trk.WriteByte(0x80);
            trk.WriteByte(note);
            trk.WriteByte(0);
        }

        trk.Write([0x00, 0xFF, 0x2F, 0x00]);
        byte[] trkBytes = trk.ToArray();

        using var full = new MemoryStream();
        full.Write([0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 6, 0, 0, 0, 1, 0x01, 0xE0]);
        full.Write([0x4D, 0x54, 0x72, 0x6B, (byte)(trkBytes.Length >> 24), (byte)(trkBytes.Length >> 16), (byte)(trkBytes.Length >> 8), (byte)trkBytes.Length]);
        full.Write(trkBytes);
        File.WriteAllBytes(path, full.ToArray());
        return path;
    }

    private static void WriteVarLen(Stream s, uint val)
    {
        uint buf = val & 0x7F;
        while ((val >>= 7) > 0)
        {
            buf <<= 8;
            buf |= (val & 0x7F) | 0x80;
        }

        while (true)
        {
            s.WriteByte((byte)buf);
            if ((buf & 0x80) != 0)
            {
                buf >>= 8;
            }
            else
            {
                break;
            }
        }
    }
}
