using System.Reflection;
using SkiaSharp;
using Stavefall.App;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class M6Tier5AdversarialTests : IDisposable
{
    private readonly string _scratchRoot;

    public M6Tier5AdversarialTests()
    {
        _scratchRoot = Path.Combine(AppContext.BaseDirectory, $"test_scratch_m6_t5_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            Directory.Delete(_scratchRoot, recursive: true);
        }
    }

    [Fact]
    public async Task T5_Storage_SettingsStoreSave_ConcurrentReaders_SurvivesTransientLocks()
    {
        string dir = Path.Combine(_scratchRoot, "settings_lock");
        var store = new SettingsStore(dir);
        AppSettings initial = store.Load();
        store.Save(initial);

        using var stopCts = new CancellationTokenSource();
        Task readerTask = Task.Run(() =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                try
                {
                    if (File.Exists(store.SettingsFilePath))
                    {
                        using var fs = new FileStream(store.SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var sr = new StreamReader(fs);
                        _ = sr.ReadToEnd();
                    }
                }
                catch
                {
                    // Transient contention is expected during concurrent saves.
                }
            }
        });

        try
        {
            for (int i = 0; i < 150; i++)
            {
                store.Save(initial);
            }
        }
        finally
        {
            stopCts.Cancel();
            await readerTask;
        }
    }

    [Fact]
    public async Task T5_Storage_RunHistoryStore_ConcurrentSaveAndClear_ZeroLostRuns()
    {
        string histDir = Path.Combine(_scratchRoot, "hist_lock");
        string libDir = Path.Combine(_scratchRoot, "lib_lock");
        var lib = new LibraryService(libDir);
        var store = new RunHistoryStore(histDir, lib);

        var template = new PracticeRunResult(
            Id: "r0",
            SongId: "song-t5",
            SongTitle: "Scale",
            CompletedUtc: DateTime.UtcNow,
            Mode: PracticeMode.PlayAlong,
            Hand: PracticeHand.Both,
            IsLoop: false,
            LoopStartBar: null,
            LoopEndBar: null,
            TempoPercent: 100,
            AccuracyPercent: 100.0,
            TotalExpectedNotes: 10,
            PerfectCount: 10,
            GoodCount: 0,
            OkCount: 0,
            MissCount: 0,
            WrongNoteCount: 0,
            MaxCombo: 10,
            BarMistakeCounts: new Dictionary<int, int>());

        const int runCount = 50;
        for (int i = 0; i < runCount; i++)
        {
            _ = await store.RecordRunAsync(template with
            {
                Id = $"r{i}"
            });
        }

        // Simulate transient external reader lock released after 50ms -> bounded retry must succeed.
        var holdLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task releaseTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            holdLock.Dispose();
        });

        _ = await store.RecordRunAsync(template with
        {
            Id = "r_retry"
        });
        await releaseTask;

        var reloaded = new RunHistoryStore(histDir, lib);
        Assert.Equal(runCount + 1, reloaded.GetBySong("song-t5").Count);

        var clearLock = new FileStream(store.RunsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task releaseClearLock = Task.Run(async () =>
        {
            await Task.Delay(50);
            clearLock.Dispose();
        });

        store.Clear();
        await releaseClearLock;
        Assert.Empty(new RunHistoryStore(histDir, lib).GetBySong("song-t5"));
    }

    [Fact]
    public async Task T5_Storage_CoordinatorEnqueueAsync_CanceledWhileGateHeld_NeverHangs()
    {
        string coordPath = Path.Combine(_scratchRoot, "coord", "state.json");
        StoragePathCoordinator coordinator = StoragePathCoordinator.ForPath(coordPath);

        using var gateEntered = new ManualResetEventSlim(false);
        using var releaseGate = new ManualResetEventSlim(false);

        Task holder = Task.Run(() =>
        {
            coordinator.ExecuteSync(() =>
            {
                gateEntered.Set();
                releaseGate.Wait(TimeSpan.FromSeconds(5));
            });
        });

        Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(2)));
        using var cts = new CancellationTokenSource();
        Task pending = coordinator.EnqueueAsync(() => { }, cts.Token);

        await Task.Delay(50);
        cts.Cancel();
        await Task.Delay(50);
        releaseGate.Set();
        await holder;

        Task finished = await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.Same(pending, finished);
        Assert.True(pending.IsCanceled);
    }

    [Fact]
    public void T5_Ui_SheetMusicAndKeyboardRenderers_ResizeTransitions_StayValidWithoutCrushOrStaleState()
    {
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock);
        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        using var kb = new FallingNotesRenderer { IsDarkTheme = false, IsKeyboardOnly = true, ShowNoteNames = true };
        sheet.SetEngine(engine);
        kb.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(900, 650, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Rapid height transitions (normal -> cramped -> recovered -> degenerate tiny) must never throw or corrupt layout.
        foreach ((float sh, float kh) in new (float, float)[] { (540f, 112f), (45f, 35f), (92f, 88f), (45f, 35f), (1.5f, 0f), (540f, 112f) })
        {
            sheet.DrawFrame(surface.Canvas, 900f, sh);
            kb.DrawFrame(surface.Canvas, 900f, kh);
        }

        Assert.InRange(kb.HitTestPianoKey(450, 56, 900, 112), FallingNotesRenderer.MinPianoPitch, FallingNotesRenderer.MaxPianoPitch);
    }

    [Fact]
    public async Task T5_WinMmAndEngine_DualTwinChannelIsolation_AndCleanOutputPanic()
    {
        // 1. WinMmMidiInput 150x concurrent Open(-1)/Close must leave native handle balance at 0.
        FieldInfo balField = typeof(WinMmMidiInput).GetField("_nativeOpenHandleBalance", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tasks = Enumerable.Range(0, 150).Select(_i => Task.Run(() =>
        {
            using var inp = new WinMmMidiInput();
            _ = inp.Open(-1, out string? _);
            inp.Close();
            Assert.Equal(0L, Convert.ToInt64(balField.GetValue(inp)));
        })).ToArray();
        await Task.WhenAll(tasks);

        // 2. WinMmMidiOutput dirty-channel panic check on first available host output (if any).
        using (var midiOut = new WinMmMidiOutput())
        {
            IReadOnlyList<MidiDeviceInfo> outs = midiOut.GetDevices();
            if (outs.Count > 0 && midiOut.Open(outs[0].DeviceIndex, out string? _))
            {
                FieldInfo maskField = typeof(WinMmMidiOutput).GetField("_dirtyChannelsMask", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.Equal((ushort)0, Convert.ToUInt16(maskField.GetValue(midiOut)));
                midiOut.SendAllNotesOff();
                Assert.Equal((ushort)0, Convert.ToUInt16(maskField.GetValue(midiOut)));
                midiOut.SendNoteOn(0, 60, 64);
                Assert.NotEqual((ushort)0, Convert.ToUInt16(maskField.GetValue(midiOut)));
                midiOut.SendAllNotesOff();
                Assert.Equal((ushort)0, Convert.ToUInt16(maskField.GetValue(midiOut)));
            }
        }

        // 3. PracticeEngine Dual/Twin Piano Wait-mode + PlayAlong multi-channel grading.
        byte[] midi = BuildSimpleMidi((0, 60, 500), (1000, 64, 500));
        var importer = new MidiFileImporter();
        using var ms = new MemoryStream(midi);
        SongModel song = importer.Import(ms, "DualTwin").Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetHand(PracticeHand.Both);
        engine.SetCountInEnabled(false);
        engine.Play();

        clock.AdvanceMs(20);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 80, MidiEventKind.NoteOn));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x92, 60, 75, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(180);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x82, 60, 0, MidiEventKind.NoteOff));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);

        clock.AdvanceMs(820);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x9F, 64, 80, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(600);
        engine.Update(clock.NowTicks);

        Assert.NotNull(engine.LastRunResult);
        Assert.Equal(2, engine.LastRunResult!.PerfectCount);
        Assert.Equal(0, engine.LastRunResult.WrongNoteCount);
        Assert.Equal(100.0, engine.LastRunResult.AccuracyPercent);
    }

    private static byte[] BuildSimpleMidi(params (double ms, int pitch, int durMs)[] notes)
    {
        const int ppqn = 500;
        var events = new List<(long tick, byte status, byte d1, byte d2)>();
        foreach (var (ms, pitch, durMs) in notes)
        {
            long t0 = (long)Math.Round(ms);
            events.Add((t0, 0x90, (byte)pitch, 80));
            events.Add((t0 + Math.Max(1, durMs), 0x80, (byte)pitch, 0));
        }
        events.Sort((a, b) => a.tick.CompareTo(b.tick));

        using var trk = new MemoryStream();
        long prev = 0;
        foreach (var e in events)
        {
            WriteVarLen(trk, (uint)(e.tick - prev));
            prev = e.tick;
            trk.WriteByte(e.status);
            trk.WriteByte(e.d1);
            trk.WriteByte(e.d2);
        }
        trk.Write([0x00, 0xFF, 0x2F, 0x00]);
        byte[] trkBytes = trk.ToArray();

        using var full = new MemoryStream();
        full.Write([0x4D, 0x54, 0x68, 0x64, 0, 0, 0, 6, 0, 0, 0, 1, (byte)(ppqn >> 8), (byte)(ppqn & 0xFF)]);
        full.Write([0x4D, 0x54, 0x72, 0x6B, (byte)(trkBytes.Length >> 24), (byte)(trkBytes.Length >> 16), (byte)(trkBytes.Length >> 8), (byte)trkBytes.Length]);
        full.Write(trkBytes);
        return full.ToArray();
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
                buf >>= 8;
            else
                break;
        }
    }

    private sealed class NullClickPlayer : IMetronomeClickPlayer
    {
        public void PlayClick(bool isDownbeat)
        {
        }
        public void Dispose()
        {
        }
    }
}
