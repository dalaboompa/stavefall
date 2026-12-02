using System.Diagnostics;
using HandsFree.Core.Engine;
using HandsFree.Core.Midi;
using HandsFree.Core.Models;
using HandsFree.Core.Notation;

namespace HandsFree.Benchmarks.Benchmarks;

internal static class MidiPipelineBenchmarks
{
    internal static List<MidiWorkloadReport> Run(string repoRoot, string syntheticMidiPath)
    {
        Console.WriteLine("[Suite 4] MIDI Pipeline benchmarks (Import, HandSplitter, Quantize 1/16 & 1/32)...");

        var workloads = new List<(string Name, string Path, bool IsOptionalLocal, int Warmup, int Iterations)>
        {
            ("c_major_scale", Path.Combine(repoRoot, "samples", "c_major_scale.mid"), false, 15, 100),
            ("simple_two_hands", Path.Combine(repoRoot, "samples", "simple_two_hands.mid"), false, 15, 100),
            ("tempo_and_meter_changes", Path.Combine(repoRoot, "samples", "tempo_and_meter_changes.mid"), false, 15, 100),
            ("synthetic_dense_240bars", syntheticMidiPath, false, 5, 30)
        };

        // Include any optional local .mid/.midi files in repo root if present
        foreach (string ext in (string[])["*.mid", "*.midi"])
        {
            foreach (string rootMidi in Directory.GetFiles(repoRoot, ext, SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileNameWithoutExtension(rootMidi);
                workloads.Add((name, rootMidi, true, 5, 30));
            }
        }

        var results = new List<MidiWorkloadReport>(workloads.Count);
        var importer = new MidiFileImporter();

        foreach ((string name, string path, bool isOptionalLocal, int warmup, int iterations) in workloads)
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Workload MIDI file not found: '{path}'.", path);
            }

            SongImportResult initial = importer.Import(path);
            if (!initial.IsSuccess || initial.Song is null)
            {
                throw new InvalidOperationException($"Workload '{name}' failed import: {initial.ErrorMessage}");
            }

            SongModel song = initial.Song;
            HandSplitResult initialSplit = HandSplitter.Split(song);
            var noteHands = new HandAssignment[initialSplit.NoteHands.Count];
            for (int i = 0; i < noteHands.Length; i++)
            {
                noteHands[i] = initialSplit.NoteHands[i];
            }

            MidiOperationStats importStats = MeasureOperation(
                warmup,
                iterations,
                () =>
                {
                    SongImportResult res = importer.Import(path);
                    if (!res.IsSuccess)
                    {
                        throw new InvalidOperationException(res.ErrorMessage);
                    }
                });

            MidiOperationStats splitStats = MeasureOperation(
                warmup,
                iterations,
                () => HandSplitter.Split(song));

            MidiOperationStats q16Stats = MeasureOperation(
                warmup,
                iterations,
                () => SheetMusicQuantizer.QuantizeFromSpan(song, noteHands.AsSpan(), QuantizationGrid.Sixteenth));

            MidiOperationStats q32Stats = MeasureOperation(
                warmup,
                iterations,
                () => SheetMusicQuantizer.QuantizeFromSpan(song, noteHands.AsSpan(), QuantizationGrid.ThirtySecond));

            Console.WriteLine(
                $"  - {name} ({song.Notes.Count} notes, {song.Bars.Count} bars): " +
                $"Import={importStats.MedianMs:F2}ms ({importStats.AllocBytes / 1024.0:F1}KB) | " +
                $"Split={splitStats.MedianMs:F3}ms ({splitStats.AllocBytes / 1024.0:F1}KB) | " +
                $"Q16={q16Stats.MedianMs:F2}ms ({q16Stats.AllocBytes / 1024.0:F1}KB) | " +
                $"Q32={q32Stats.MedianMs:F2}ms ({q32Stats.AllocBytes / 1024.0:F1}KB)");

            results.Add(new MidiWorkloadReport
            {
                Workload = name,
                FilePath = Path.GetRelativePath(repoRoot, path),
                IsOptionalLocal = isOptionalLocal,
                NoteCount = song.Notes.Count,
                BarCount = song.Bars.Count,
                Iterations = iterations,
                MidiImport = importStats,
                HandSplit = splitStats,
                Quantize16 = q16Stats,
                Quantize32 = q32Stats
            });
        }

        return results;
    }

    private static MidiOperationStats MeasureOperation(int warmup, int iterations, Action action)
    {
        for (int w = 0; w < warmup; w++)
        {
            action();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var durationsMs = new double[iterations];
        var allocs = new double[iterations];

        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        for (int i = 0; i < iterations; i++)
        {
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            action();
            long t1 = Stopwatch.GetTimestamp();
            long alloc1 = GC.GetAllocatedBytesForCurrentThread();

            durationsMs[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            allocs[i] = Math.Max(0L, alloc1 - alloc0);
        }

        int gen0 = GC.CollectionCount(0) - gen0Before;
        int gen1 = GC.CollectionCount(1) - gen1Before;
        int gen2 = GC.CollectionCount(2) - gen2Before;

        return new MidiOperationStats
        {
            MedianMs = Math.Round(BenchmarkStats.Median(durationsMs), 4),
            P95Ms = Math.Round(BenchmarkStats.Percentile(durationsMs, 0.95), 4),
            MinMs = Math.Round(durationsMs.Min(), 4),
            MaxMs = Math.Round(durationsMs.Max(), 4),
            AllocBytes = (long)Math.Round(BenchmarkStats.Median(allocs)),
            GcGen0 = gen0,
            GcGen1 = gen1,
            GcGen2 = gen2
        };
    }
}
