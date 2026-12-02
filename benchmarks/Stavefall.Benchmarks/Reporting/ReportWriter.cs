using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Stavefall.Benchmarks.Reporting;

internal static class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    internal static void WriteJson(string outputPath, BenchmarkReport report)
    {
        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(report, JsonOptions);
        File.WriteAllText(fullPath, json, Encoding.UTF8);
    }

    internal static BenchmarkReport ReadJson(string inputPath)
    {
        string fullPath = Path.GetFullPath(inputPath);
        string json = File.ReadAllText(fullPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<BenchmarkReport>(json, JsonOptions)
            ?? throw new InvalidDataException($"Failed to deserialize benchmark JSON from '{fullPath}'.");
    }

    internal static void WriteMarkdown(string outputPath, BenchmarkReport current, BenchmarkReport? baseline = null)
    {
        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine(baseline is null
            ? "# Stavefall Performance Baseline (`win-x64` & `win-arm64`)"
            : "# Stavefall Performance Comparison (`Baseline` vs `Current`)");
        sb.AppendLine();
        sb.AppendLine("## Environment & Configuration");
        sb.AppendLine();
        sb.AppendLine("| Property | Value |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Timestamp (UTC) | `{current.Metadata.TimestampUtc}` |");
        sb.AppendLine($"| Git Commit | `{current.Metadata.GitCommit}` |");
        sb.AppendLine($"| Configuration | `{current.Metadata.Configuration}` |");
        sb.AppendLine($"| .NET SDK / Runtime | `{current.Metadata.DotnetSdk}` / `{current.Metadata.DotnetRuntime}` |");
        sb.AppendLine($"| OS | `{current.Metadata.Os}` |");
        sb.AppendLine($"| Architecture | `{current.Metadata.Architecture}` |");
        sb.AppendLine($"| CPU | `{current.Metadata.Cpu}` ({current.Metadata.LogicalCores} logical cores) |");
        if (baseline is not null)
        {
            sb.AppendLine($"| Baseline Commit / Time | `{baseline.Metadata.GitCommit}` (`{baseline.Metadata.TimestampUtc}`) |");
        }
        sb.AppendLine();

        if (current.Startup is not null)
        {
            AppendStartupSection(sb, current.Startup, baseline?.Startup);
        }

        if (current.Idle is not null)
        {
            AppendIdleSection(sb, current.Idle, baseline?.Idle);
        }

        if (current.Memory is not null)
        {
            AppendMemorySection(sb, current.Memory, baseline?.Memory);
        }

        if (current.MidiPipeline.Count > 0)
        {
            AppendMidiSection(sb, current.MidiPipeline, baseline?.MidiPipeline);
        }

        if (current.RenderAndEngine is not null)
        {
            AppendRenderSection(sb, current.RenderAndEngine, baseline?.RenderAndEngine);
        }

        if (current.Packaging is not null)
        {
            AppendPackagingSection(sb, current.Packaging, baseline?.Packaging);
        }

        if (current.LiveLoop is not null)
        {
            AppendLiveLoopSection(sb, current.LiveLoop, baseline?.LiveLoop);
        }

        if (current.LivePlayback is not null)
        {
            AppendLivePlaybackSection(sb, current.LivePlayback, baseline?.LivePlayback);
        }

        if (current.ResizeThrash is not null)
        {
            AppendResizeThrashSection(sb, current.ResizeThrash, baseline?.ResizeThrash);
        }

        if (current.OutputJitter is not null)
        {
            AppendOutputJitterSection(sb, current.OutputJitter, baseline?.OutputJitter);
        }

        if (current.Multicore is not null)
        {
            AppendMulticoreSection(sb, current.Multicore, baseline?.Multicore);
        }

        File.WriteAllText(fullPath, sb.ToString(), Encoding.UTF8);
    }

    private static void AppendStartupSection(StringBuilder sb, StartupReport cur, StartupReport? baseRep)
    {
        sb.AppendLine("## 1. Startup Time (`win-x64`, Target < 2000 ms)");
        sb.AppendLine();
        sb.AppendLine($"> Cold methodology: {cur.ColdMethodology}");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Probe | Median (ms) | P95 (ms) | Min (ms) | Max (ms) | Samples |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            WriteLatencyRow(sb, "Unmodified external (warm)", cur.UnmodifiedExternalWarmMs);
            WriteLatencyRow(sb, "Cold wall (`STARTUP_EXIT=1`)", cur.StartupCold.WallMs);
            WriteLatencyRow(sb, "Cold internal `init_ms`", cur.StartupCold.InitMs);
            WriteLatencyRow(sb, "Cold internal `loaded_ms`", cur.StartupCold.LoadedMs);
            WriteLatencyRow(sb, "Cold internal `first_frame_ms`", cur.StartupCold.FirstFrameMs);
            WriteLatencyRow(sb, "Warm wall (`STARTUP_EXIT=1`)", cur.StartupWarm.WallMs);
            WriteLatencyRow(sb, "Warm internal `init_ms`", cur.StartupWarm.InitMs);
            WriteLatencyRow(sb, "Warm internal `loaded_ms`", cur.StartupWarm.LoadedMs);
            WriteLatencyRow(sb, "Warm internal `first_frame_ms`", cur.StartupWarm.FirstFrameMs);
        }
        else
        {
            sb.AppendLine("| Probe | Baseline Median (ms) | Current Median (ms) | Delta | Baseline P95 (ms) | Current P95 (ms) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            WriteLatencyCompareRow(sb, "Unmodified external (warm)", baseRep.UnmodifiedExternalWarmMs, cur.UnmodifiedExternalWarmMs);
            WriteLatencyCompareRow(sb, "Cold wall (`STARTUP_EXIT=1`)", baseRep.StartupCold.WallMs, cur.StartupCold.WallMs);
            WriteLatencyCompareRow(sb, "Cold `first_frame_ms`", baseRep.StartupCold.FirstFrameMs, cur.StartupCold.FirstFrameMs);
            WriteLatencyCompareRow(sb, "Warm wall (`STARTUP_EXIT=1`)", baseRep.StartupWarm.WallMs, cur.StartupWarm.WallMs);
            WriteLatencyCompareRow(sb, "Warm `first_frame_ms`", baseRep.StartupWarm.FirstFrameMs, cur.StartupWarm.FirstFrameMs);
        }

        sb.AppendLine();
    }

    private static void AppendIdleSection(StringBuilder sb, IdleReport cur, IdleReport? baseRep)
    {
        sb.AppendLine("## 2. Idle CPU & Render Frame Rate (`win-x64`, 12s Settled Window)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Scenario | Window (ms) | CPU Delta (ms) | System CPU (%) | Core CPU (%) | Frames | Idle Render FPS |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            WriteIdleRow(sb, cur.IdleLibrary);
            WriteIdleRow(sb, cur.IdlePractice);
        }
        else
        {
            sb.AppendLine("| Scenario | Base Sys CPU (%) | Cur Sys CPU (%) | Base Core CPU (%) | Cur Core CPU (%) | Base FPS | Cur FPS |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            WriteIdleCompareRow(sb, baseRep.IdleLibrary, cur.IdleLibrary);
            WriteIdleCompareRow(sb, baseRep.IdlePractice, cur.IdlePractice);
        }

        sb.AppendLine();
    }

    private static void AppendMemorySection(StringBuilder sb, MemoryReport cur, MemoryReport? baseRep)
    {
        sb.AppendLine("## 3. Memory Footprint (`win-x64`, Target < 200 MB Typical)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Stage | Working Set (MB) | Private Bytes (MB) | Managed Before GC (MB) | Managed Live (MB) | GC Heap Size (MB) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            WriteMemRow(sb, "Idle Library", cur.Idle);
            WriteMemRow(sb, "Sample Loaded (`simple_two_hands`)", cur.SampleLoaded);
            WriteMemRow(sb, "Dense (`FallingNotes`)", cur.DenseFallingNotes);
            WriteMemRow(sb, "Dense (`SheetMusic`)", cur.DenseSheetMusic);
            WriteMemRow(sb, "Dense (`SplitView`)", cur.DenseSplitView);
            WriteMemRow(sb, "After 10 Song Switches + GC", cur.After10Switches);
        }
        else
        {
            sb.AppendLine("| Stage | Base WS (MB) | Cur WS (MB) | Delta | Base Private (MB) | Cur Private (MB) | Base Live Heap (MB) | Cur Live Heap (MB) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            WriteMemCompareRow(sb, "Idle Library", baseRep.Idle, cur.Idle);
            WriteMemCompareRow(sb, "Sample Loaded", baseRep.SampleLoaded, cur.SampleLoaded);
            WriteMemCompareRow(sb, "Dense (`FallingNotes`)", baseRep.DenseFallingNotes, cur.DenseFallingNotes);
            WriteMemCompareRow(sb, "Dense (`SheetMusic`)", baseRep.DenseSheetMusic, cur.DenseSheetMusic);
            WriteMemCompareRow(sb, "Dense (`SplitView`)", baseRep.DenseSplitView, cur.DenseSplitView);
            WriteMemCompareRow(sb, "After 10 Switches + GC", baseRep.After10Switches, cur.After10Switches);
        }

        sb.AppendLine();
    }

    private static void AppendMidiSection(StringBuilder sb, List<MidiWorkloadReport> curList, List<MidiWorkloadReport>? baseList)
    {
        sb.AppendLine("## 4. MIDI Loading, Hand Splitting & Quantization Pipeline");
        sb.AppendLine();

        if (baseList is null)
        {
            sb.AppendLine("| Workload | Notes | Bars | Import Median (ms) | Import Alloc (KB) | Split Median (ms) | Split Alloc (KB) | Q1/16 Median (ms) | Q1/16 Alloc (KB) | Q1/32 Median (ms) | Q1/32 Alloc (KB) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (MidiWorkloadReport w in curList)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| `{w.Workload}` | {w.NoteCount} | {w.BarCount} | {w.MidiImport.MedianMs:F3} | {w.MidiImport.AllocBytes / 1024.0:F1} | {w.HandSplit.MedianMs:F3} | {w.HandSplit.AllocBytes / 1024.0:F1} | {w.Quantize16.MedianMs:F3} | {w.Quantize16.AllocBytes / 1024.0:F1} | {w.Quantize32.MedianMs:F3} | {w.Quantize32.AllocBytes / 1024.0:F1} |"));
            }
        }
        else
        {
            sb.AppendLine("| Workload | Op | Base Median (ms) | Cur Median (ms) | Delta | Base Alloc (KB) | Cur Alloc (KB) | Alloc Delta |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
            foreach (MidiWorkloadReport cur in curList)
            {
                MidiWorkloadReport? b = baseList.FirstOrDefault(x => string.Equals(x.Workload, cur.Workload, StringComparison.Ordinal));
                if (b is null)
                {
                    continue;
                }

                WriteMidiOpCompare(sb, cur.Workload, "Import", b.MidiImport, cur.MidiImport);
                WriteMidiOpCompare(sb, cur.Workload, "HandSplit", b.HandSplit, cur.HandSplit);
                WriteMidiOpCompare(sb, cur.Workload, "Quantize 1/16", b.Quantize16, cur.Quantize16);
                WriteMidiOpCompare(sb, cur.Workload, "Quantize 1/32", b.Quantize32, cur.Quantize32);
            }
        }

        sb.AppendLine();
    }

    private static void AppendRenderSection(StringBuilder sb, RenderAndEngineReport cur, RenderAndEngineReport? baseRep)
    {
        sb.AppendLine($"## 5. Engine & SkiaSharp Frame Timing + Allocations (`{cur.Workload}`)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Path | Resolution | P50 (us) | P95 (us) | Max (us) | Alloc/Frame (B) | Max Single Alloc (B) | Cold 1st Frame (ms / KB) |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
            WriteFrameRow(sb, "`PracticeEngine.Update`", "—", cur.EngineUpdate);
            WriteResolutionRows(sb, "1280x720", cur.Resolution1280x720);
            WriteResolutionRows(sb, "1920x1080", cur.Resolution1920x1080);
        }
        else
        {
            sb.AppendLine("| Path | Resolution | Base P50 (us) | Cur P50 (us) | Delta | Base Alloc/Frame (B) | Cur Alloc/Frame (B) | Base Cold 1st Frame (ms / KB) | Cur Cold 1st Frame (ms / KB) |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");
            WriteFrameCompareRow(sb, "`PracticeEngine.Update`", "—", baseRep.EngineUpdate, cur.EngineUpdate);
            WriteResolutionCompareRows(sb, "1280x720", baseRep.Resolution1280x720, cur.Resolution1280x720);
            WriteResolutionCompareRows(sb, "1920x1080", baseRep.Resolution1920x1080, cur.Resolution1920x1080);
        }

        sb.AppendLine();
    }

    private static void AppendPackagingSection(StringBuilder sb, PackagingReport cur, PackagingReport? baseRep)
    {
        sb.AppendLine("## 6. `win-x64` & `win-arm64` Single-File Publish & Static/IL/R2R Inspection (< 80 MB Target)");
        sb.AppendLine();

        sb.AppendLine("| RID | `.exe` Size (bytes / MB) | `.zip` Size (bytes / MB) | Under 80 MB | Host PE Machine | Bundle Files | R2R Verified | Native DLLs & Parity |");
        sb.AppendLine("|---|---:|---:|---|---|---:|---|---|");
        WriteRidRow(sb, cur.WinX64, cur.Arm64NativeDllsParity);
        WriteRidRow(sb, cur.WinArm64, cur.Arm64NativeDllsParity);
        sb.AppendLine();

        if (baseRep is not null)
        {
            sb.AppendLine("| RID | Base `.exe` (MB) | Cur `.exe` (MB) | Base `.zip` (MB) | Cur `.zip` (MB) | Base R2R | Cur R2R |");
            sb.AppendLine("|---|---:|---:|---:|---:|---|---|");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `win-x64` | {baseRep.PublishX64ExeBytes / 1048576.0:F2} | {cur.PublishX64ExeBytes / 1048576.0:F2} | {baseRep.PublishX64ZipBytes / 1048576.0:F2} | {cur.PublishX64ZipBytes / 1048576.0:F2} | {baseRep.X64R2RVerified} | {cur.X64R2RVerified} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `win-arm64` | {baseRep.PublishArm64ExeBytes / 1048576.0:F2} | {cur.PublishArm64ExeBytes / 1048576.0:F2} | {baseRep.PublishArm64ZipBytes / 1048576.0:F2} | {cur.PublishArm64ZipBytes / 1048576.0:F2} | {baseRep.Arm64R2RVerified} | {cur.Arm64R2RVerified} |"));
            sb.AppendLine();
        }

        sb.AppendLine("### Key Managed Assemblies & Native DLL Inspection");
        sb.AppendLine();
        sb.AppendLine("| RID | File | Type | Size (B) | PE Machine | Flags / Parity | R2R |");
        sb.AppendLine("|---|---|---|---:|---|---|---|");
        foreach (RidPublishInspection rid in new[] { cur.WinX64, cur.WinArm64 })
        {
            foreach (NativeDllInspection n in rid.NativeDlls)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| `{rid.Rid}` | `{n.Name}` | Native | {n.SizeBytes:N0} | `{n.PeMachine}` | Match={n.MachineMatchesRid} | — |"));
            }

            foreach (ManagedAssemblyInspection m in rid.KeyManagedAssemblies)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"| `{rid.Rid}` | `{m.Name}` | Managed | {m.SizeBytes:N0} | `{m.PeMachine}` | `{m.CorFlags}` (R2R dir={m.ManagedNativeHeaderSize} B) | {m.IsReadyToRun} |"));
            }
        }

        sb.AppendLine();
        sb.AppendLine($"- `Stavefall.Benchmarks` absent in bundle/deps.json: `x64={!cur.WinX64.ContainsBenchmarksAssembly}`, `arm64={!cur.WinArm64.ContainsBenchmarksAssembly}`");
        sb.AppendLine($"- `DryWetMidi.Native` absent in bundle/deps.json: `x64={!cur.WinX64.ContainsDryWetMidiNative}`, `arm64={!cur.WinArm64.ContainsDryWetMidiNative}`");
        sb.AppendLine();
    }

    private static void WriteLatencyRow(StringBuilder sb, string label, LatencyStatsMs s)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | {s.MedianMs:F1} | {s.P95Ms:F1} | {s.MinMs:F1} | {s.MaxMs:F1} | {s.SamplesMs.Count} |"));
    }

    private static void WriteLatencyCompareRow(StringBuilder sb, string label, LatencyStatsMs b, LatencyStatsMs c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | {b.MedianMs:F1} | {c.MedianMs:F1} | {FormatDeltaPct(b.MedianMs, c.MedianMs)} | {b.P95Ms:F1} | {c.P95Ms:F1} |"));
    }

    private static void WriteIdleRow(StringBuilder sb, IdleScenarioReport s)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{s.Scenario}` | {s.WindowMs:F0} | {s.CpuDeltaMs:F1} | {s.SystemCpuPercent:F3}% | {s.CoreCpuPercent:F3}% | {s.FrameCount} | {s.IdleRenderFramesPerSec:F2} |"));
    }

    private static void WriteIdleCompareRow(StringBuilder sb, IdleScenarioReport b, IdleScenarioReport c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{c.Scenario}` | {b.SystemCpuPercent:F3}% | {c.SystemCpuPercent:F3}% | {b.CoreCpuPercent:F3}% | {c.CoreCpuPercent:F3}% | {b.IdleRenderFramesPerSec:F2} | {c.IdleRenderFramesPerSec:F2} |"));
    }

    private static void WriteMemRow(StringBuilder sb, string stage, MemorySnapshotReport m)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {stage} | {m.MemoryWorkingSetMb:F2} | {m.MemoryPrivateMb:F2} | {m.MemoryManagedHeapMb:F2} | {m.MemoryManagedLiveMb:F2} | {m.MemoryGcHeapSizeMb:F2} |"));
    }

    private static void WriteMemCompareRow(StringBuilder sb, string stage, MemorySnapshotReport b, MemorySnapshotReport c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {stage} | {b.MemoryWorkingSetMb:F2} | {c.MemoryWorkingSetMb:F2} | {FormatDeltaPct(b.MemoryWorkingSetMb, c.MemoryWorkingSetMb)} | {b.MemoryPrivateMb:F2} | {c.MemoryPrivateMb:F2} | {b.MemoryManagedLiveMb:F2} | {c.MemoryManagedLiveMb:F2} |"));
    }

    private static void WriteMidiOpCompare(StringBuilder sb, string workload, string op, MidiOperationStats b, MidiOperationStats c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{workload}` | {op} | {b.MedianMs:F3} | {c.MedianMs:F3} | {FormatDeltaPct(b.MedianMs, c.MedianMs)} | {b.AllocBytes / 1024.0:F1} | {c.AllocBytes / 1024.0:F1} | {FormatDeltaPct(b.AllocBytes, c.AllocBytes)} |"));
    }

    private static void WriteResolutionRows(StringBuilder sb, string res, ResolutionRenderReport r)
    {
        WriteFrameRow(sb, "`FallingNotesControl.DrawFrame`", res, r.FrameFallingNotes);
        WriteFrameRow(sb, "`SheetMusicControl.DrawFrame`", res, r.FrameSheetMusic);
        WriteFrameRow(sb, "`TopTimelineControl.DrawFrame`", res, r.FrameTimeline);
        WriteFrameRow(sb, "`AccuracyChartControl.DrawFrame`", res, r.FrameAccuracy);
    }

    private static void WriteResolutionCompareRows(StringBuilder sb, string res, ResolutionRenderReport b, ResolutionRenderReport c)
    {
        WriteFrameCompareRow(sb, "`FallingNotesControl.DrawFrame`", res, b.FrameFallingNotes, c.FrameFallingNotes);
        WriteFrameCompareRow(sb, "`SheetMusicControl.DrawFrame`", res, b.FrameSheetMusic, c.FrameSheetMusic);
        WriteFrameCompareRow(sb, "`TopTimelineControl.DrawFrame`", res, b.FrameTimeline, c.FrameTimeline);
        WriteFrameCompareRow(sb, "`AccuracyChartControl.DrawFrame`", res, b.FrameAccuracy, c.FrameAccuracy);
    }

    private static void WriteFrameRow(StringBuilder sb, string name, string res, FrameOperationStats s)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {name} | {res} | {s.P50Us:F1} | {s.P95Us:F1} | {s.MaxUs:F1} | {s.AllocBytesPerFrame:F1} | {s.MaxSingleFrameAllocBytes} | {FormatColdFirstFrame(s)} |"));
    }

    private static void WriteFrameCompareRow(StringBuilder sb, string name, string res, FrameOperationStats b, FrameOperationStats c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {name} | {res} | {b.P50Us:F1} | {c.P50Us:F1} | {FormatDeltaPct(b.P50Us, c.P50Us)} | {b.AllocBytesPerFrame:F1} | {c.AllocBytesPerFrame:F1} | {FormatColdFirstFrame(b)} | {FormatColdFirstFrame(c)} |"));
    }

    private static string FormatColdFirstFrame(FrameOperationStats s)
        => s.ColdFirstFrameMs.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{s.ColdFirstFrameMs.Value:F2} ms / {(s.ColdFirstFrameAllocBytes ?? 0) / 1024.0:F1} KB")
            : "—";

    private static void AppendLiveLoopSection(StringBuilder sb, LiveLoopReport cur, LiveLoopReport? baseRep)
    {
        sb.AppendLine($"## 7. Live UI Loop (`live_loop`, `{cur.Workload}`, {cur.FrameCount} frames)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Stage | P50 (us) | P95 (us) | Max (us) | Alloc/Frame (B) | Max Single Alloc (B) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            WriteSimpleFrameRow(sb, "`MainViewModel.StepFrame`", cur.StepFrame);
            WriteSimpleFrameRow(sb, "`Dispatcher.UIThread.RunJobs`", cur.DispatcherPump);
            WriteSimpleFrameRow(sb, "`SplitView` Composite (1280x720)", cur.Composite720p);
            WriteSimpleFrameRow(sb, "`SplitView` Composite (1920x1080)", cur.Composite1080p);
        }
        else
        {
            sb.AppendLine("| Stage | Base P50 (us) | Cur P50 (us) | Delta | Base Alloc/Frame (B) | Cur Alloc/Frame (B) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            WriteSimpleFrameCompareRow(sb, "`MainViewModel.StepFrame`", baseRep.StepFrame, cur.StepFrame);
            WriteSimpleFrameCompareRow(sb, "`Dispatcher.UIThread.RunJobs`", baseRep.DispatcherPump, cur.DispatcherPump);
            WriteSimpleFrameCompareRow(sb, "`SplitView` Composite (1280x720)", baseRep.Composite720p, cur.Composite720p);
            WriteSimpleFrameCompareRow(sb, "`SplitView` Composite (1920x1080)", baseRep.Composite1080p, cur.Composite1080p);
        }

        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"- Theoretical max composite FPS: `720p = {cur.TheoreticalMaxFps720p:F1} FPS`, `1080p = {cur.TheoreticalMaxFps1080p:F1} FPS`"));
        sb.AppendLine();
    }

    private static void AppendLivePlaybackSection(StringBuilder sb, LivePlaybackReport cur, LivePlaybackReport? baseRep)
    {
        sb.AppendLine("## 8. Live Active Playback (`live_playback`, `SplitView`, Target < 200 MB WS)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Scenario | Mode | Window (ms) | Live FPS | System CPU (%) | Core CPU (%) | Peak WS (MB) | Peak Private (MB) | Managed Live (MB) | Under 200 MB |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---|");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `{cur.Scenario}` | `{cur.ViewMode}` | {cur.WindowMs:F0} | {cur.LiveRenderFramesPerSec:F2} | {cur.SystemCpuPercent:F3}% | {cur.CoreCpuPercent:F3}% | {cur.PeakWorkingSetMb:F2} | {cur.PeakPrivateMb:F2} | {cur.Memory.MemoryManagedLiveMb:F2} | {cur.Under200Mb} |"));
        }
        else
        {
            sb.AppendLine("| Metric | Baseline | Current | Delta |");
            sb.AppendLine("|---|---:|---:|---:|");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| Peak Working Set (MB) | {baseRep.PeakWorkingSetMb:F2} | {cur.PeakWorkingSetMb:F2} | {FormatDeltaPct(baseRep.PeakWorkingSetMb, cur.PeakWorkingSetMb)} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| Peak Private Bytes (MB) | {baseRep.PeakPrivateMb:F2} | {cur.PeakPrivateMb:F2} | {FormatDeltaPct(baseRep.PeakPrivateMb, cur.PeakPrivateMb)} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| Live Render FPS | {baseRep.LiveRenderFramesPerSec:F2} | {cur.LiveRenderFramesPerSec:F2} | {FormatDeltaPct(baseRep.LiveRenderFramesPerSec, cur.LiveRenderFramesPerSec)} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| System CPU (%) | {baseRep.SystemCpuPercent:F3}% | {cur.SystemCpuPercent:F3}% | {FormatDeltaPct(baseRep.SystemCpuPercent, cur.SystemCpuPercent)} |"));
        }

        sb.AppendLine();
    }

    private static void AppendResizeThrashSection(StringBuilder sb, ResizeThrashReport cur, ResizeThrashReport? baseRep)
    {
        sb.AppendLine($"## 9. 1px Resize Thrash (`resize_thrash`, `{cur.Workload}`)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Control | Regime | Width x Height | Steps | P50 (us) | P95 (us) | Alloc/Step (B) | Heap Delta (KB) | Layout Rebuilds | Chunk Rebuilds |");
            sb.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|");
            WriteResizeRow(sb, cur.SheetMusicClamped720p);
            WriteResizeRow(sb, cur.SheetMusicClamped1080p);
            WriteResizeRow(sb, cur.SheetMusicUnclampedSplitView);
            WriteResizeRow(sb, cur.FallingNotes1Px);
            WriteResizeRow(sb, cur.TopTimeline1Px);
            WriteResizeRow(sb, cur.AccuracyChart1Px);
        }
        else
        {
            sb.AppendLine("| Control | Regime | Base P95 (us) | Cur P95 (us) | Base Alloc/Step (B) | Cur Alloc/Step (B) | Cur Layout Rebuilds | Cur Chunk Rebuilds |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
            WriteResizeCompareRow(sb, baseRep.SheetMusicClamped720p, cur.SheetMusicClamped720p);
            WriteResizeCompareRow(sb, baseRep.SheetMusicClamped1080p, cur.SheetMusicClamped1080p);
            WriteResizeCompareRow(sb, baseRep.SheetMusicUnclampedSplitView, cur.SheetMusicUnclampedSplitView);
            WriteResizeCompareRow(sb, baseRep.FallingNotes1Px, cur.FallingNotes1Px);
            WriteResizeCompareRow(sb, baseRep.TopTimeline1Px, cur.TopTimeline1Px);
            WriteResizeCompareRow(sb, baseRep.AccuracyChart1Px, cur.AccuracyChart1Px);
        }

        sb.AppendLine();
    }

    private static void AppendOutputJitterSection(StringBuilder sb, OutputJitterReport cur, OutputJitterReport? baseRep)
    {
        sb.AppendLine("## 10. Wake Latency & Output Jitter (`output_jitter`)");
        sb.AppendLine();

        if (baseRep is null)
        {
            sb.AppendLine("| Metric | Samples | Median | P95 | Min | Max |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| MIDI `NoteOn` -> `WakeRequested` (us) | {cur.WakeTrials} | {cur.WakeLatencyUs.MedianUs:F2} us | {cur.WakeLatencyUs.P95Us:F2} us | {cur.WakeLatencyUs.MinUs:F2} us | {cur.WakeLatencyUs.MaxUs:F2} us |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `StopwatchOutputScheduler` Note Error under {cur.HitchMs}ms Hitches (ms) | {cur.SchedulerNoteErrorMs.SamplesMs.Count} | {cur.SchedulerNoteErrorMs.MedianMs:F3} ms | {cur.SchedulerNoteErrorMs.P95Ms:F3} ms | {cur.SchedulerNoteErrorMs.MinMs:F3} ms | {cur.SchedulerNoteErrorMs.MaxMs:F3} ms |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `StopwatchOutputScheduler` Metronome Beat Error (ms) | {cur.SchedulerMetronomeErrorMs.SamplesMs.Count} | {cur.SchedulerMetronomeErrorMs.MedianMs:F3} ms | {cur.SchedulerMetronomeErrorMs.P95Ms:F3} ms | {cur.SchedulerMetronomeErrorMs.MinMs:F3} ms | {cur.SchedulerMetronomeErrorMs.MaxMs:F3} ms |"));
        }
        else
        {
            sb.AppendLine("| Metric | Base Median | Cur Median | Base P95 | Cur P95 |");
            sb.AppendLine("|---|---:|---:|---:|---:|");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| MIDI `NoteOn` -> `WakeRequested` (us) | {baseRep.WakeLatencyUs.MedianUs:F2} | {cur.WakeLatencyUs.MedianUs:F2} | {baseRep.WakeLatencyUs.P95Us:F2} | {cur.WakeLatencyUs.P95Us:F2} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `StopwatchOutputScheduler` Note Error (ms) | {baseRep.SchedulerNoteErrorMs.MedianMs:F3} | {cur.SchedulerNoteErrorMs.MedianMs:F3} | {baseRep.SchedulerNoteErrorMs.P95Ms:F3} | {cur.SchedulerNoteErrorMs.P95Ms:F3} |"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| `StopwatchOutputScheduler` Metronome Error (ms) | {baseRep.SchedulerMetronomeErrorMs.MedianMs:F3} | {cur.SchedulerMetronomeErrorMs.MedianMs:F3} | {baseRep.SchedulerMetronomeErrorMs.P95Ms:F3} | {cur.SchedulerMetronomeErrorMs.P95Ms:F3} |"));
        }

        sb.AppendLine();
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"- Notes dispatched during {cur.HitchCount} x {cur.HitchMs}ms UI thread stalls: `{cur.HitchDispatchedNoteCount}` (metronome beats=`{cur.MetronomeBeatCount}`)"));
        sb.AppendLine();
    }

    private static void AppendMulticoreSection(StringBuilder sb, MulticoreReport cur, MulticoreReport? baseRep)
    {
        sb.AppendLine("## 11. Multicore Throughput (`multicore`: `MC-1`..`MC-5`)");
        sb.AppendLine();

        sb.AppendLine("| Opportunity | Workload | Primary Result | Secondary Detail |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `MC-1` Batch MIDI Import | {cur.Mc1BatchImport.FileCount} files | `Parallel = {cur.Mc1BatchImport.ParallelMs:F1} ms` vs `Sequential = {cur.Mc1BatchImport.SequentialMs:F1} ms` | `Speedup = {cur.Mc1BatchImport.Speedup:F2}x` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `MC-2` Lazy + Parallel `SKPicture` Chunks | {cur.Mc2SheetChunkRecording.MeasureCount} bars ({cur.Mc2SheetChunkRecording.ChunkCount} chunks) | `Cold 1st Frame = {cur.Mc2SheetChunkRecording.ColdFirstFrameMs:F2} ms` ({cur.Mc2SheetChunkRecording.ColdFirstFrameAllocKb:F1} KB) | `Background All Chunks = {cur.Mc2SheetChunkRecording.BackgroundAllChunksMs:F1} ms` ({cur.Mc2SheetChunkRecording.RecordedChunks}/{cur.Mc2SheetChunkRecording.ChunkCount}) |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `MC-3` Async Song Quantize | {cur.Mc3AsyncLoadQuantize.MeasureCount} bars ({cur.Mc3AsyncLoadQuantize.Iterations} runs) | `Median = {cur.Mc3AsyncLoadQuantize.MedianMs:F2} ms` | `P95 = {cur.Mc3AsyncLoadQuantize.P95Ms:F2} ms`, `Max = {cur.Mc3AsyncLoadQuantize.MaxMs:F2} ms` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `MC-4` Parallel Type-1 Parse | {cur.Mc4ParallelType1Parse.TrackCount} tracks, {cur.Mc4ParallelType1Parse.NoteCount} notes ({cur.Mc4ParallelType1Parse.EventCount} events) | `Median = {cur.Mc4ParallelType1Parse.MedianMs:F2} ms` | `P95 = {cur.Mc4ParallelType1Parse.P95Ms:F2} ms`, `Alloc = {cur.Mc4ParallelType1Parse.AllocKb:F1} KB` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `MC-5` Async Persistence | {cur.Mc5AsyncPersistence.RunCount} runs + settings saves | `Enqueue Median = {cur.Mc5AsyncPersistence.EnqueueMedianMs:F3} ms` | `Enqueue P95 = {cur.Mc5AsyncPersistence.EnqueueP95Ms:F3} ms`, `Flush = {cur.Mc5AsyncPersistence.FlushTotalMs:F1} ms` |"));

        if (baseRep is not null)
        {
            sb.AppendLine();
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"- Baseline comparison: `MC-1` {baseRep.Mc1BatchImport.ParallelMs:F1} -> {cur.Mc1BatchImport.ParallelMs:F1} ms, " +
                $"`MC-4` {baseRep.Mc4ParallelType1Parse.MedianMs:F2} -> {cur.Mc4ParallelType1Parse.MedianMs:F2} ms"));
        }

        sb.AppendLine();
    }

    private static void WriteSimpleFrameRow(StringBuilder sb, string stage, FrameOperationStats s)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {stage} | {s.P50Us:F1} | {s.P95Us:F1} | {s.MaxUs:F1} | {s.AllocBytesPerFrame:F1} | {s.MaxSingleFrameAllocBytes} |"));
    }

    private static void WriteSimpleFrameCompareRow(StringBuilder sb, string stage, FrameOperationStats b, FrameOperationStats c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| {stage} | {b.P50Us:F1} | {c.P50Us:F1} | {FormatDeltaPct(b.P50Us, c.P50Us)} | {b.AllocBytesPerFrame:F1} | {c.AllocBytesPerFrame:F1} |"));
    }

    private static void WriteResizeRow(StringBuilder sb, ResizeSweepStats s)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{s.Control}` | `{s.Regime}` | `{s.WidthRange} x {s.HeightRange}` | {s.Steps} | {s.P50Us:F1} | {s.P95Us:F1} | {s.AllocBytesPerStep:F1} | {s.HeapDeltaBytes / 1024.0:F1} | {s.LayoutRebuilds} | {s.ChunkCacheRebuilds} |"));
    }

    private static void WriteResizeCompareRow(StringBuilder sb, ResizeSweepStats b, ResizeSweepStats c)
    {
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{c.Control}` | `{c.Regime}` | {b.P95Us:F1} | {c.P95Us:F1} | {b.AllocBytesPerStep:F1} | {c.AllocBytesPerStep:F1} | {c.LayoutRebuilds} | {c.ChunkCacheRebuilds} |"));
    }

    private static void WriteRidRow(StringBuilder sb, RidPublishInspection r, bool parity)
    {
        string nativeNames = string.Join(", ", r.NativeDlls.Select(n => n.Name));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"| `{r.Rid}` | {r.ExeBytes:N0} ({r.ExeBytes / 1048576.0:F2} MB) | {r.ZipBytes:N0} ({r.ZipBytes / 1048576.0:F2} MB) | {r.Under80Mb} | `{r.HostPeMachine}` | {r.BundleFileCount} | {r.R2RVerified} | {nativeNames} (parity={parity}) |"));
    }

    private static string FormatDeltaPct(double baseline, double current)
    {
        if (baseline <= 0.0)
        {
            return current <= 0.0 ? "0.0%" : "+inf";
        }

        double pct = ((current - baseline) / baseline) * 100.0;
        return string.Create(CultureInfo.InvariantCulture, $"{(pct >= 0 ? "+" : "")}{pct:F1}%");
    }
}
