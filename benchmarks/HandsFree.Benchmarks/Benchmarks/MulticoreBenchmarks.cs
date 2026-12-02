using System.Diagnostics;
using Avalonia.Threading;
using HandsFree.App.Controls;
using HandsFree.App.ViewModels;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;
using HandsFree.Core.Storage;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using SkiaSharp;

namespace HandsFree.Benchmarks.Benchmarks;

internal static class MulticoreBenchmarks
{
    internal static MulticoreReport Run(string syntheticMidiPath, string scratchRoot)
    {
        Console.WriteLine("[Suite 11] Multicore Throughput (multicore: MC-1..MC-5)...");
        BenchmarkAvaloniaHost.EnsureSetup();

        string runDir = Path.Combine(scratchRoot, $"multicore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(runDir);

        try
        {
            Mc1BatchImportReport mc1 = MeasureMc1BatchImport(syntheticMidiPath, runDir);
            Console.WriteLine(
                $"  - MC-1 BatchImport ({mc1.FileCount} files): seq={mc1.SequentialMs:F1} ms vs par={mc1.ParallelMs:F1} ms ({mc1.Speedup:F2}x)");

            Mc2SheetChunkReport mc2 = MeasureMc2SheetChunks(syntheticMidiPath);
            Console.WriteLine(
                $"  - MC-2 SheetChunks ({mc2.ChunkCount} chunks): cold_1st={mc2.ColdFirstFrameMs:F2} ms ({mc2.ColdFirstFrameAllocKb:F1} KB), " +
                $"bg_all={mc2.BackgroundAllChunksMs:F1} ms ({mc2.RecordedChunks}/{mc2.ChunkCount})");

            Mc3AsyncQuantizeReport mc3 = MeasureMc3AsyncQuantize(syntheticMidiPath, runDir);
            Console.WriteLine(
                $"  - MC-3 AsyncQuantize ({mc3.MeasureCount} bars): median={mc3.MedianMs:F2} ms, p95={mc3.P95Ms:F2} ms");

            Mc4ParallelParseReport mc4 = MeasureMc4ParallelParse(runDir);
            Console.WriteLine(
                $"  - MC-4 ParallelType1 ({mc4.TrackCount} tracks, {mc4.NoteCount} notes): median={mc4.MedianMs:F2} ms, alloc={mc4.AllocKb:F1} KB");

            Mc5AsyncPersistenceReport mc5 = MeasureMc5AsyncPersistence(syntheticMidiPath, runDir);
            Console.WriteLine(
                $"  - MC-5 AsyncPersist ({mc5.RunCount} runs): enqueue_p50={mc5.EnqueueMedianMs:F3} ms, flush={mc5.FlushTotalMs:F1} ms");

            return new MulticoreReport
            {
                Mc1BatchImport = mc1,
                Mc2SheetChunkRecording = mc2,
                Mc3AsyncLoadQuantize = mc3,
                Mc4ParallelType1Parse = mc4,
                Mc5AsyncPersistence = mc5
            };
        }
        finally
        {
            TryDeleteDirectory(runDir);
        }
    }

    private static Mc1BatchImportReport MeasureMc1BatchImport(string sourceMidiPath, string runDir)
    {
        const int fileCount = 16;
        string inputDir = Path.Combine(runDir, "mc1_inputs");
        Directory.CreateDirectory(inputDir);

        byte[] bytes = File.ReadAllBytes(sourceMidiPath);
        var paths = new string[fileCount];
        for (int i = 0; i < fileCount; i++)
        {
            string p = Path.Combine(inputDir, $"batch_{i:D2}.mid");
            File.WriteAllBytes(p, bytes);
            paths[i] = p;
        }

        // Warmup once
        string warmDir = Path.Combine(runDir, "mc1_warm");
        var warmLib = new LibraryService(warmDir);
        _ = warmLib.ImportFilesAsync(paths).GetAwaiter().GetResult();
        warmLib.Flush();

        // Sequential import (file-by-file + individual index writes)
        string seqDir = Path.Combine(runDir, "mc1_seq");
        var seqLib = new LibraryService(seqDir);
        long t0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < paths.Length; i++)
        {
            SongImportResult r = seqLib.ImportFile(paths[i]);
            if (!r.IsSuccess)
            {
                throw new InvalidOperationException($"MC-1 sequential import failed: {r.ErrorMessage}");
            }
        }
        seqLib.Flush();
        double seqMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

        // Parallel MC-1 batch import + single index commit
        string parDir = Path.Combine(runDir, "mc1_par");
        var parLib = new LibraryService(parDir);
        long t1 = Stopwatch.GetTimestamp();
        IReadOnlyList<SongImportResult> parResults = parLib.ImportFilesAsync(paths).GetAwaiter().GetResult();
        parLib.Flush();
        double parMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;

        if (parResults.Count != fileCount || parResults.Any(r => !r.IsSuccess))
        {
            throw new InvalidOperationException("MC-1 parallel import did not succeed for all files.");
        }

        double speedup = parMs > 0.001 ? seqMs / parMs : 1.0;
        return new Mc1BatchImportReport
        {
            FileCount = fileCount,
            SequentialMs = Math.Round(seqMs, 2),
            ParallelMs = Math.Round(parMs, 2),
            Speedup = Math.Round(speedup, 2)
        };
    }

    private static Mc2SheetChunkReport MeasureMc2SheetChunks(string syntheticMidiPath)
    {
        SongModel song = new MidiFileImporter().Import(syntheticMidiPath).Song
            ?? throw new InvalidOperationException("Failed to import synthetic MIDI for MC-2.");
        HandSplitResult split = HandSplitter.Split(song);
        var noteHands = new HandAssignment[split.NoteHands.Count];
        for (int i = 0; i < noteHands.Length; i++)
        {
            noteHands[i] = split.NoteHands[i];
        }

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, noteHands.AsSpan(), QuantizationGrid.Sixteenth);
        var clock = new BenchmarkPracticeClock();
        var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(clock.NowTicks);

        var sheet = new SheetMusicControl { ShowNoteNames = true, IsDarkTheme = true };
        sheet.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 720, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Failed to create SKSurface for MC-2.");

        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        sheet.NotifyScoreChanged(score);
        sheet.DrawFrame(surface.Canvas, 1280f, 720f);
        long t1 = Stopwatch.GetTimestamp();
        long alloc1 = GC.GetAllocatedBytesForCurrentThread();

        double coldMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
        double coldKb = Math.Max(0L, alloc1 - alloc0) / 1024.0;

        int expectedChunks = (score.Measures.Count + 1) / 2;
        var bgWait = Stopwatch.StartNew();
        while (sheet.RecordedChunkCountForTest < expectedChunks && bgWait.ElapsedMilliseconds < 5_000)
        {
            Thread.Sleep(2);
        }

        double bgMs = bgWait.Elapsed.TotalMilliseconds;
        return new Mc2SheetChunkReport
        {
            MeasureCount = score.Measures.Count,
            ChunkCount = expectedChunks,
            ColdFirstFrameMs = Math.Round(coldMs, 2),
            ColdFirstFrameAllocKb = Math.Round(coldKb, 1),
            BackgroundAllChunksMs = Math.Round(bgMs, 2),
            RecordedChunks = sheet.RecordedChunkCountForTest
        };
    }

    private static Mc3AsyncQuantizeReport MeasureMc3AsyncQuantize(string syntheticMidiPath, string runDir)
    {
        string mc3Dir = Path.Combine(runDir, "mc3");
        Directory.CreateDirectory(mc3Dir);

        SongModel song = new MidiFileImporter().Import(syntheticMidiPath).Song
            ?? throw new InvalidOperationException("Failed to import synthetic MIDI for MC-3.");

        var settingsStore = new SettingsStore(mc3Dir);
        AppSettings settings = new AppSettings { ViewMode = PracticeViewMode.SplitView }.Normalize();
        var clock = new BenchmarkPracticeClock();
        var engine = new PracticeEngine(clock);
        using var practiceVm = new PracticeViewModel(engine, settingsStore, settings, static () => { })
        {
            UseAsyncBackgroundWork = true
        };

        practiceVm.LoadSong(song);

        // Warmup once
        AwaitOnUiThread(practiceVm.RecomputeCurrentScoreAsync());

        const int iterations = 5;
        var samplesMs = new double[iterations];
        for (int i = 0; i < iterations; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            AwaitOnUiThread(practiceVm.RecomputeCurrentScoreAsync());
            samplesMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }

        return new Mc3AsyncQuantizeReport
        {
            MeasureCount = practiceVm.CurrentQuantizedScore?.Measures.Count ?? song.Bars.Count,
            Iterations = iterations,
            MedianMs = Math.Round(BenchmarkStats.Median(samplesMs), 2),
            P95Ms = Math.Round(BenchmarkStats.Percentile(samplesMs, 0.95), 2),
            MaxMs = Math.Round(samplesMs.Max(), 2)
        };
    }

    private static Mc4ParallelParseReport MeasureMc4ParallelParse(string runDir)
    {
        string path = Path.Combine(runDir, "mc4_4track_160bars.mid");
        (int tracks, int notes, int events) = WriteLargeMultiTrackMidi(path, bars: 160, trackCount: 4);

        var importer = new MidiFileImporter();
        for (int w = 0; w < 2; w++)
        {
            SongImportResult warm = importer.Import(path);
            if (!warm.IsSuccess)
            {
                throw new InvalidOperationException($"MC-4 warmup import failed: {warm.ErrorMessage}");
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        const int iterations = 10;
        var samplesMs = new double[iterations];
        var allocs = new double[iterations];
        for (int i = 0; i < iterations; i++)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            SongImportResult res = importer.Import(path);
            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();

            if (!res.IsSuccess)
            {
                throw new InvalidOperationException($"MC-4 import failed: {res.ErrorMessage}");
            }

            samplesMs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            allocs[i] = Math.Max(0L, a1 - a0);
        }

        return new Mc4ParallelParseReport
        {
            TrackCount = tracks,
            NoteCount = notes,
            EventCount = events,
            Iterations = iterations,
            MedianMs = Math.Round(BenchmarkStats.Median(samplesMs), 2),
            P95Ms = Math.Round(BenchmarkStats.Percentile(samplesMs, 0.95), 2),
            AllocKb = Math.Round(BenchmarkStats.Median(allocs) / 1024.0, 1)
        };
    }

    private static Mc5AsyncPersistenceReport MeasureMc5AsyncPersistence(string syntheticMidiPath, string runDir)
    {
        string mc5Dir = Path.Combine(runDir, "mc5");
        string libDir = Path.Combine(mc5Dir, "Library");
        string histDir = Path.Combine(mc5Dir, "History");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(histDir);

        var libraryService = new LibraryService(libDir);
        SongImportResult imported = libraryService.ImportFile(syntheticMidiPath);
        if (!imported.IsSuccess || imported.Song is null)
        {
            throw new InvalidOperationException($"Failed to seed song for MC-5: {imported.ErrorMessage}");
        }

        libraryService.Flush();
        var historyStore = new RunHistoryStore(histDir, libraryService);
        var settingsStore = new SettingsStore(mc5Dir);

        const int runCount = 20;
        var enqueueTimesMs = new double[runCount];
        DateTime baseUtc = new(2026, 11, 28, 8, 0, 0, DateTimeKind.Utc);
        var mistakes = new Dictionary<int, int> { [1] = 1 };

        for (int i = 0; i < runCount; i++)
        {
            var run = new PracticeRunResult(
                Id: $"mc5-run-{i + 1}",
                SongId: imported.Song.Id,
                SongTitle: imported.Song.Title,
                CompletedUtc: baseUtc.AddSeconds(i),
                Mode: PracticeMode.PlayAlong,
                Hand: PracticeHand.Both,
                IsLoop: false,
                LoopStartBar: null,
                LoopEndBar: null,
                TempoPercent: 100,
                AccuracyPercent: 90.0 + (i * 0.4),
                TotalExpectedNotes: 200,
                PerfectCount: 180,
                GoodCount: 15,
                OkCount: 5,
                MissCount: 0,
                WrongNoteCount: 0,
                MaxCombo: 200,
                BarMistakeCounts: mistakes);

            long t0 = Stopwatch.GetTimestamp();
            historyStore.EnqueueRecordRun(run);
            settingsStore.EnqueueSave(new AppSettings { Theme = (i % 2 == 0) ? "Dark" : "Light" }.Normalize());
            enqueueTimesMs[i] = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }

        long flushT0 = Stopwatch.GetTimestamp();
        historyStore.FlushAsync().GetAwaiter().GetResult();
        settingsStore.FlushAsync().GetAwaiter().GetResult();
        double flushMs = Stopwatch.GetElapsedTime(flushT0).TotalMilliseconds;

        return new Mc5AsyncPersistenceReport
        {
            RunCount = runCount,
            EnqueueMedianMs = Math.Round(BenchmarkStats.Median(enqueueTimesMs), 3),
            EnqueueP95Ms = Math.Round(BenchmarkStats.Percentile(enqueueTimesMs, 0.95), 3),
            FlushTotalMs = Math.Round(flushMs, 2)
        };
    }

    private static (int TrackCount, int NoteCount, int EventCount) WriteLargeMultiTrackMidi(
        string outputPath,
        int bars,
        int trackCount)
    {
        const int ppqn = 480;
        const int notesPerBarPerTrack = 6;
        const long stepTicks = 320;
        const long durTicks = 240;

        var chunks = new TrackChunk[trackCount];
        int totalNotes = 0;
        int totalEvents = 0;

        for (int t = 0; t < trackCount; t++)
        {
            var chunk = new TrackChunk();
            if (t == 0)
            {
                chunk.Events.Add(new TimeSignatureEvent(4, 4));
                chunk.Events.Add(new SetTempoEvent(500_000));
                totalEvents += 2;
            }

            chunk.Events.Add(new SequenceTrackNameEvent($"Track {t + 1}"));
            totalEvents++;

            var channel = (FourBitNumber)(t % 16);
            int basePitch = 36 + (t * 12);

            for (int b = 0; b < bars; b++)
            {
                for (int n = 0; n < notesPerBarPerTrack; n++)
                {
                    byte pitch = (byte)Math.Clamp(basePitch + ((b + n) % 12), 21, 108);
                    long gap = (b == 0 && n == 0) ? 0 : (stepTicks - durTicks);
                    var on = new NoteOnEvent((SevenBitNumber)pitch, (SevenBitNumber)88)
                    {
                        Channel = channel,
                        DeltaTime = gap
                    };
                    var off = new NoteOffEvent((SevenBitNumber)pitch, (SevenBitNumber)0)
                    {
                        Channel = channel,
                        DeltaTime = durTicks
                    };
                    chunk.Events.Add(on);
                    chunk.Events.Add(off);
                    totalNotes++;
                    totalEvents += 2;
                }
            }

            chunks[t] = chunk;
        }

        var midi = new MidiFile(chunks)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(ppqn)
        };
        midi.Write(outputPath, overwriteFile: true, format: MidiFileFormat.MultiTrack);
        return (trackCount, totalNotes, totalEvents);
    }

    private static void AwaitOnUiThread(Task task)
    {
        while (!task.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            if (!task.IsCompleted)
            {
                ((IAsyncResult)task).AsyncWaitHandle.WaitOne(1);
            }
        }

        Dispatcher.UIThread.RunJobs();
        task.GetAwaiter().GetResult();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
