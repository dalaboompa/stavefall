using System.Reflection;
using System.Text.Json;
using Stavefall.App.ViewModels;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Practice;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.E2E.Tests.Support;
using Stavefall.Midi.Devices;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

public sealed class AreaFShellAndArchitectureTests
{
    [Fact]
    public void T1_F_01_StavefallCore_HasNoUiSkiaOrWinmmDependencies()
    {
        Assembly coreAssembly = typeof(MidiFileImporter).Assembly;
        AssemblyName[] references = coreAssembly.GetReferencedAssemblies();

        string[] forbiddenPrefixes =
        [
            "Avalonia",
            "SkiaSharp",
            "HarfBuzzSharp",
            "Stavefall.Midi",
            "Stavefall.App",
            "winmm"
        ];

        foreach (AssemblyName reference in references)
        {
            string name = reference.Name ?? string.Empty;
            foreach (string forbidden in forbiddenPrefixes)
            {
                Assert.False(
                    name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"Stavefall.Core must stay UI/platform-free, but referenced '{name}'.");
            }
        }
    }

    [Fact]
    public void E2E_M1_15_MainViewModelAndWinUiShell_InitializeWithWinMmBackendAndFluentChrome()
    {
        using var harness = new E2EAppHarness("e2e_m1_15");
        Assert.Contains("WinMM", harness.ViewModel.StatusText);

        var mainXaml = HeadlessUiProbe.LoadAppXaml("MainWindow.xaml");
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "RootNavView"));
        Assert.NotNull(HeadlessUiProbe.FindXamlElementByName(mainXaml, "InputBadgeBorder"));

        string mainXamlText = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "MainWindow.xaml"));
        Assert.Contains("MicaBackdrop", mainXamlText, StringComparison.Ordinal);

        string mainCs = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "MainWindow.xaml.cs"));
        Assert.Contains("ExtendsContentIntoTitleBar", mainCs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T1_F_02_StopwatchClockAndMidiInputQueue_MonotonicTimestampsRoundtripAndMultiThreadPipeline()
    {
        StopwatchClock clock = StopwatchClock.Shared;
        long previousTick = clock.NowTicks;
        for (int i = 0; i < 200; i++)
        {
            long currentTick = clock.NowTicks;
            Assert.True(currentTick >= previousTick, "StopwatchClock.NowTicks must be monotonic.");
            previousTick = currentTick;
        }

        // Roundtrip ticks <-> milliseconds and guard non-finite / saturating inputs.
        long ticksFor250Ms = clock.MillisecondsToTicks(250.0);
        double roundtripMs = clock.TicksToMilliseconds(ticksFor250Ms);
        Assert.InRange(roundtripMs, 249.9, 250.1);

        Assert.Throws<ArgumentOutOfRangeException>(() => clock.MillisecondsToTicks(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.MillisecondsToTicks(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.MillisecondsToTicks(double.NegativeInfinity));
        Assert.Equal(long.MaxValue, clock.MillisecondsToTicks(1e30));
        Assert.Equal(long.MinValue, clock.MillisecondsToTicks(-1e30));

        // Multi-threaded producer-consumer pipeline with monotonic timestamps.
        const int totalEvents = 1000;
        var queue = new MidiInputQueue(maxCapacity: 2048);
        var received = new List<MidiInputEvent>(totalEvents);
        using var producerDone = new ManualResetEventSlim(false);

        Task producer = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < totalEvents; i++)
                {
                    long ts = clock.NowTicks;
                    byte note = (byte)(21 + (i % 88));
                    queue.Enqueue(new MidiInputEvent(ts, 0x90, note, 80, MidiEventKind.NoteOn));
                }
            }
            finally
            {
                producerDone.Set();
            }
        });

        Task consumer = Task.Run(() =>
        {
            var batch = new List<MidiInputEvent>(64);
            while (!producerDone.IsSet || !queue.IsEmpty)
            {
                batch.Clear();
                if (queue.DrainTo(batch, 64) > 0)
                {
                    received.AddRange(batch);
                }
                else
                {
                    Thread.Yield();
                }
            }
        });

        await Task.WhenAll(producer, consumer);

        Assert.Equal(0, queue.DroppedCount);
        Assert.Equal(totalEvents, received.Count);

        long lastTs = long.MinValue;
        for (int i = 0; i < received.Count; i++)
        {
            Assert.True(received[i].TimestampTicks >= lastTs);
            Assert.Equal(21 + (i % 88), received[i].NoteNumber);
            lastTs = received[i].TimestampTicks;
        }
    }

    [Fact]
    public void T1_F_03_PracticeEngineUpdate_ZeroHeapAllocationsAcrossPlayAlongListenAndWait()
    {
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var output = new MockMidiOutput();
        output.SetStandardDevices();
        Assert.True(output.Open(0, out _));

        // Pre-size MockMidiOutput internal lists so test-double recording never triggers list growth during measurement.
        for (int i = 0; i < 128; i++)
        {
            output.SendNoteOn(0, 60, 80);
            output.SendNoteOff(0, 60);
        }
        output.ClearRecorded();

        var engine = new PracticeEngine(clock: clock, inputQueue: queue, midiOutput: output);
        engine.LoadSong(song);
        engine.SetCountInEnabled(false);
        engine.SetMetronomeEnabled(true);

        // 1. PlayAlong steady-state zero-alloc (draining inputs, metronome beats, flash decay).
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        engine.Update(clock.NowTicks);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(20.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0xB0, 64, 127, MidiEventKind.ControlChange));

        long allocBeforePlayAlong = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceMs(25.0);
            engine.Update(clock.NowTicks);
        }
        long allocAfterPlayAlong = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfterPlayAlong - allocBeforePlayAlong);

        // 2. Listen steady-state zero-alloc (auto-play NoteOn/NoteOff + metronome).
        engine.Stop();
        clock.SetMs(0.0);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(clock.NowTicks); // warmup

        long allocBeforeListen = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceMs(25.0);
            engine.Update(clock.NowTicks);
        }
        long allocAfterListen = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfterListen - allocBeforeListen);

        // 3. Wait steady-state zero-alloc (entering wait, draining hits, advancing).
        engine.Stop();
        clock.SetMs(0.0);
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks); // enters WaitingForChord on note 0 (pitch 60)

        // Warm up Wait-mode satisfaction path once before measuring.
        clock.AdvanceMs(25.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 90, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);

        clock.AdvanceMs(25.0);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, 60, 0, MidiEventKind.NoteOff));

        long allocBeforeWait = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            clock.AdvanceMs(25.0);
            engine.Update(clock.NowTicks);
        }
        long allocAfterWait = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, allocAfterWait - allocBeforeWait);
    }

    [Fact]
    public void T1_F_04_StavefallCore_AssemblyIsolation_ZeroUiFrameworkAndPlatformReferences()
    {
        Assembly coreAssembly = typeof(PracticeEngine).Assembly;
        Assert.Same(typeof(RunHistoryStore).Assembly, coreAssembly);
        Assert.Same(typeof(HandSplitter).Assembly, coreAssembly);

        string[] forbiddenPrefixes =
        [
            "Avalonia",
            "SkiaSharp",
            "HarfBuzzSharp",
            "System.Windows.Forms",
            "PresentationFramework",
            "PresentationCore",
            "WindowsBase",
            "Stavefall.Midi",
            "Stavefall.App",
            "NAudio",
            "winmm"
        ];

        foreach (AssemblyName reference in coreAssembly.GetReferencedAssemblies())
        {
            string name = reference.Name ?? string.Empty;
            foreach (string forbidden in forbiddenPrefixes)
            {
                Assert.False(
                    name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"Stavefall.Core must stay UI/platform-free, but referenced '{name}'.");
            }
        }
    }

    [Fact]
    public void T1_F_05_StopwatchClockAndPracticeEngine_DeterministicClockAndQueueIsolation()
    {
        // PracticeEngine timing depends exclusively on IPracticeClock + MidiInputQueue, never wall-clock timers.
        SongImportResult import = new MidiFileImporter().Import(E2ERepoPaths.GetSamplePath("c_major_scale.mid"));
        Assert.True(import.IsSuccess);
        SongModel song = Assert.IsType<SongModel>(import.Song);

        var clock = new FakePracticeClock(initialTicks: 100_000L);
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock: clock, inputQueue: queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(true);

        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CountInProgress, precision: 5);

        // Sleep real wall-clock time while FakePracticeClock remains frozen: progress must stay zero.
        Thread.Sleep(30);
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
        Assert.Equal(0.0, engine.Snapshot.CountInProgress, precision: 5);
        Assert.Equal(0.0, engine.Snapshot.CurrentSongMs, precision: 5);

        // Verify PracticeEngine has no UI/system timer fields (ITimerResolutionProvider only configures OS timer period).
        FieldInfo[] engineFields = typeof(PracticeEngine).GetFields(
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (FieldInfo field in engineFields)
        {
            if (field.FieldType == typeof(ITimerResolutionProvider))
            {
                continue;
            }

            string typeName = field.FieldType.FullName ?? string.Empty;
            Assert.DoesNotContain("Timer", typeName, StringComparison.OrdinalIgnoreCase);
        }

        // Verify StopwatchClock satisfies IPracticeClock cleanly.
        IPracticeClock sharedClock = StopwatchClock.Shared;
        Assert.True(sharedClock.MillisecondsToTicks(1.0) > 0);
    }

    [Fact]
    public void T1_F_06_CoreAndMidiDependencies_ManagedOnlyAndWinArm64Ready()
    {
        // Stavefall.Core uses Melanchall.DryWetMidi.Nativeless (managed-only, zero native DLLs).
        // Stavefall.Midi relies only on Stavefall.Core + Windows built-in winmm.dll P/Invoke (available on x64 and arm64).
        Assembly midiAssembly = typeof(MidiDeviceManager).Assembly;
        foreach (AssemblyName reference in midiAssembly.GetReferencedAssemblies())
        {
            string name = reference.Name ?? string.Empty;
            Assert.False(name.StartsWith("NAudio", StringComparison.OrdinalIgnoreCase));
            Assert.False(name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
            Assert.False(name.StartsWith("SkiaSharp", StringComparison.OrdinalIgnoreCase));
        }

        string[] depsCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Stavefall.App.deps.json"),
            Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "Stavefall.App.deps.json"),
            Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "win-x64", "Stavefall.App.deps.json")
        ];
        string? appDepsPath = depsCandidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        Assert.NotNull(appDepsPath);

        using JsonDocument depsDoc = JsonDocument.Parse(File.ReadAllText(appDepsPath!));
        JsonElement targets = depsDoc.RootElement.GetProperty("targets");
        JsonProperty firstTarget = targets.EnumerateObject()
            .OrderByDescending(p => p.Value.EnumerateObject().Count())
            .First();

        // Confirm Melanchall.DryWetMidi (including Nativeless and Native) is absent from Stavefall.App runtime dependencies.
        Assert.DoesNotContain(
            firstTarget.Value.EnumerateObject(),
            p => p.Name.StartsWith("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase));
        if (depsDoc.RootElement.TryGetProperty("libraries", out JsonElement libraries))
        {
            Assert.DoesNotContain(
                libraries.EnumerateObject(),
                p => p.Name.StartsWith("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase));
        }

        // Confirm every package carrying win-x64 native assets also carries win-arm64 native assets.
        foreach (JsonProperty pkg in firstTarget.Value.EnumerateObject())
        {
            if (!pkg.Value.TryGetProperty("runtimeTargets", out JsonElement runtimeTargets))
            {
                continue;
            }

            bool hasWinX64 = false;
            bool hasWinArm64 = false;
            foreach (JsonProperty asset in runtimeTargets.EnumerateObject())
            {
                if (asset.Value.TryGetProperty("rid", out JsonElement ridElement))
                {
                    string? rid = ridElement.GetString();
                    if (string.Equals(rid, "win-x64", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWinX64 = true;
                    }
                    else if (string.Equals(rid, "win-arm64", StringComparison.OrdinalIgnoreCase))
                    {
                        hasWinArm64 = true;
                    }
                }
            }

            if (hasWinX64)
            {
                Assert.True(hasWinArm64, $"Package '{pkg.Name}' ships win-x64 native assets without win-arm64 support.");
            }
        }
    }
}
