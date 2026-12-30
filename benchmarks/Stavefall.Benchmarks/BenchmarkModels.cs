using System.Globalization;
using System.Text.Json.Serialization;

namespace Stavefall.Benchmarks;

internal static class BenchmarkRepoPaths
{
    internal static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Stavefall.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        dir = Directory.GetCurrentDirectory();
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "Stavefall.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate Stavefall.sln from current or base directory.");
    }
}

internal static class BenchmarkStats
{
    internal static double Median(IReadOnlyList<double> sortedOrRaw)
    {
        if (sortedOrRaw.Count == 0)
        {
            return 0.0;
        }

        double[] copy = [.. sortedOrRaw];
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return copy.Length % 2 == 1
            ? copy[mid]
            : (copy[mid - 1] + copy[mid]) * 0.5;
    }

    internal static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double[] copy = [.. values];
        Array.Sort(copy);
        if (copy.Length == 1)
        {
            return copy[0];
        }

        double rank = Math.Clamp(percentile, 0.0, 1.0) * (copy.Length - 1);
        int low = (int)Math.Floor(rank);
        int high = (int)Math.Ceiling(rank);
        if (low == high)
        {
            return copy[low];
        }

        double frac = rank - low;
        return copy[low] + (copy[high] - copy[low]) * frac;
    }

    internal static double Mean(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double sum = 0.0;
        for (int i = 0; i < values.Count; i++)
        {
            sum += values[i];
        }

        return sum / values.Count;
    }

    internal static string FormatDouble(double value, string fmt = "F2")
        => value.ToString(fmt, CultureInfo.InvariantCulture);
}

public sealed record BenchmarkReport
{
    [JsonPropertyName("schema_version")]
    public string SchemaVersion { get; init; } = "1.0";

    [JsonPropertyName("metadata")]
    public required BenchmarkMetadata Metadata
    {
        get; init;
    }

    [JsonPropertyName("targets")]
    public required BenchmarkTargets Targets
    {
        get; init;
    }

    [JsonPropertyName("startup")]
    public StartupReport? Startup
    {
        get; init;
    }

    [JsonPropertyName("idle")]
    public IdleReport? Idle
    {
        get; init;
    }

    [JsonPropertyName("memory")]
    public MemoryReport? Memory
    {
        get; init;
    }

    [JsonPropertyName("midi_pipeline")]
    public List<MidiWorkloadReport> MidiPipeline { get; init; } = [];

    [JsonPropertyName("render_and_engine")]
    public RenderAndEngineReport? RenderAndEngine
    {
        get; init;
    }

    [JsonPropertyName("packaging")]
    public PackagingReport? Packaging
    {
        get; init;
    }

    [JsonPropertyName("live_loop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LiveLoopReport? LiveLoop
    {
        get; init;
    }

    [JsonPropertyName("live_playback")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LivePlaybackReport? LivePlayback
    {
        get; init;
    }

    [JsonPropertyName("resize_thrash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResizeThrashReport? ResizeThrash
    {
        get; init;
    }

    [JsonPropertyName("output_jitter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OutputJitterReport? OutputJitter
    {
        get; init;
    }

    [JsonPropertyName("multicore")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MulticoreReport? Multicore
    {
        get; init;
    }
}

public sealed record BenchmarkMetadata
{
    [JsonPropertyName("timestamp_utc")]
    public required string TimestampUtc
    {
        get; init;
    }

    [JsonPropertyName("git_commit")]
    public required string GitCommit
    {
        get; init;
    }

    [JsonPropertyName("dotnet_runtime")]
    public required string DotnetRuntime
    {
        get; init;
    }

    [JsonPropertyName("dotnet_sdk")]
    public required string DotnetSdk
    {
        get; init;
    }

    [JsonPropertyName("os")]
    public required string Os
    {
        get; init;
    }

    [JsonPropertyName("architecture")]
    public required string Architecture
    {
        get; init;
    }

    [JsonPropertyName("cpu")]
    public required string Cpu
    {
        get; init;
    }

    [JsonPropertyName("logical_cores")]
    public int LogicalCores
    {
        get; init;
    }

    [JsonPropertyName("configuration")]
    public required string Configuration
    {
        get; init;
    }
}

public sealed record BenchmarkTargets
{
    [JsonPropertyName("startup_max_ms")]
    public double StartupMaxMs { get; init; } = 3500.0;

    [JsonPropertyName("memory_max_mb")]
    public double MemoryMaxMb { get; init; } = 350.0;

    [JsonPropertyName("binary_max_bytes")]
    public long BinaryMaxBytes { get; init; } = 157_286_400L;

    [JsonPropertyName("frame_alloc_bytes_target")]
    public long FrameAllocBytesTarget { get; init; } = 0L;
}

public sealed record LatencyStatsMs
{
    [JsonPropertyName("median_ms")]
    public double MedianMs
    {
        get; init;
    }

    [JsonPropertyName("p95_ms")]
    public double P95Ms
    {
        get; init;
    }

    [JsonPropertyName("min_ms")]
    public double MinMs
    {
        get; init;
    }

    [JsonPropertyName("max_ms")]
    public double MaxMs
    {
        get; init;
    }

    [JsonPropertyName("samples_ms")]
    public List<double> SamplesMs { get; init; } = [];
}

public sealed record StartupHookProbeResult
{
    [JsonPropertyName("wall_ms")]
    public required LatencyStatsMs WallMs
    {
        get; init;
    }

    [JsonPropertyName("init_ms")]
    public required LatencyStatsMs InitMs
    {
        get; init;
    }

    [JsonPropertyName("loaded_ms")]
    public required LatencyStatsMs LoadedMs
    {
        get; init;
    }

    [JsonPropertyName("first_frame_ms")]
    public required LatencyStatsMs FirstFrameMs
    {
        get; init;
    }
}

public sealed record StartupReport
{
    [JsonPropertyName("exe_path")]
    public required string ExePath
    {
        get; init;
    }

    [JsonPropertyName("cold_methodology")]
    public required string ColdMethodology
    {
        get; init;
    }

    [JsonPropertyName("unmodified_external_warm_ms")]
    public required LatencyStatsMs UnmodifiedExternalWarmMs
    {
        get; init;
    }

    [JsonPropertyName("startup_cold")]
    public required StartupHookProbeResult StartupCold
    {
        get; init;
    }

    [JsonPropertyName("startup_warm")]
    public required StartupHookProbeResult StartupWarm
    {
        get; init;
    }

    [JsonPropertyName("startup_cold_ms")]
    public required LatencyStatsMs StartupColdMs
    {
        get; init;
    }

    [JsonPropertyName("startup_warm_ms")]
    public required LatencyStatsMs StartupWarmMs
    {
        get; init;
    }
}

public sealed record IdleScenarioReport
{
    [JsonPropertyName("scenario")]
    public required string Scenario
    {
        get; init;
    }

    [JsonPropertyName("settle_ms")]
    public int SettleMs
    {
        get; init;
    }

    [JsonPropertyName("window_ms")]
    public double WindowMs
    {
        get; init;
    }

    [JsonPropertyName("cpu_delta_ms")]
    public double CpuDeltaMs
    {
        get; init;
    }

    [JsonPropertyName("system_cpu_percent")]
    public double SystemCpuPercent
    {
        get; init;
    }

    [JsonPropertyName("core_cpu_percent")]
    public double CoreCpuPercent
    {
        get; init;
    }

    [JsonPropertyName("frame_count")]
    public long FrameCount
    {
        get; init;
    }

    [JsonPropertyName("idle_render_frames_per_sec")]
    public double IdleRenderFramesPerSec
    {
        get; init;
    }
}

public sealed record IdleReport
{
    [JsonPropertyName("idle_library")]
    public required IdleScenarioReport IdleLibrary
    {
        get; init;
    }

    [JsonPropertyName("idle_practice")]
    public required IdleScenarioReport IdlePractice
    {
        get; init;
    }
}

public sealed record MemorySnapshotReport
{
    [JsonPropertyName("working_set_bytes")]
    public long WorkingSetBytes
    {
        get; init;
    }

    [JsonPropertyName("private_bytes")]
    public long PrivateBytes
    {
        get; init;
    }

    [JsonPropertyName("managed_heap_bytes")]
    public long ManagedHeapBytes
    {
        get; init;
    }

    [JsonPropertyName("managed_live_bytes")]
    public long ManagedLiveBytes
    {
        get; init;
    }

    [JsonPropertyName("gc_heap_size_bytes")]
    public long GcHeapSizeBytes
    {
        get; init;
    }

    [JsonPropertyName("memory_working_set_mb")]
    public double MemoryWorkingSetMb
    {
        get; init;
    }

    [JsonPropertyName("memory_private_mb")]
    public double MemoryPrivateMb
    {
        get; init;
    }

    [JsonPropertyName("memory_managed_heap_mb")]
    public double MemoryManagedHeapMb
    {
        get; init;
    }

    [JsonPropertyName("memory_managed_live_mb")]
    public double MemoryManagedLiveMb
    {
        get; init;
    }

    [JsonPropertyName("memory_gc_heap_size_mb")]
    public double MemoryGcHeapSizeMb
    {
        get; init;
    }
}

public sealed record MemoryReport
{
    [JsonPropertyName("idle")]
    public required MemorySnapshotReport Idle
    {
        get; init;
    }

    [JsonPropertyName("sample_loaded")]
    public required MemorySnapshotReport SampleLoaded
    {
        get; init;
    }

    [JsonPropertyName("dense_falling_notes")]
    public required MemorySnapshotReport DenseFallingNotes
    {
        get; init;
    }

    [JsonPropertyName("dense_sheet_music")]
    public required MemorySnapshotReport DenseSheetMusic
    {
        get; init;
    }

    [JsonPropertyName("dense_split_view")]
    public required MemorySnapshotReport DenseSplitView
    {
        get; init;
    }

    [JsonPropertyName("after_10_switches")]
    public required MemorySnapshotReport After10Switches
    {
        get; init;
    }
}

public sealed record MidiOperationStats
{
    [JsonPropertyName("median_ms")]
    public double MedianMs
    {
        get; init;
    }

    [JsonPropertyName("p95_ms")]
    public double P95Ms
    {
        get; init;
    }

    [JsonPropertyName("min_ms")]
    public double MinMs
    {
        get; init;
    }

    [JsonPropertyName("max_ms")]
    public double MaxMs
    {
        get; init;
    }

    [JsonPropertyName("alloc_bytes")]
    public long AllocBytes
    {
        get; init;
    }

    [JsonPropertyName("gc_gen0")]
    public int GcGen0
    {
        get; init;
    }

    [JsonPropertyName("gc_gen1")]
    public int GcGen1
    {
        get; init;
    }

    [JsonPropertyName("gc_gen2")]
    public int GcGen2
    {
        get; init;
    }
}

public sealed record MidiWorkloadReport
{
    [JsonPropertyName("workload")]
    public required string Workload
    {
        get; init;
    }

    [JsonPropertyName("file_path")]
    public required string FilePath
    {
        get; init;
    }

    [JsonPropertyName("is_optional_local")]
    public bool IsOptionalLocal
    {
        get; init;
    }

    [JsonPropertyName("note_count")]
    public int NoteCount
    {
        get; init;
    }

    [JsonPropertyName("bar_count")]
    public int BarCount
    {
        get; init;
    }

    [JsonPropertyName("iterations")]
    public int Iterations
    {
        get; init;
    }

    [JsonPropertyName("midi_import")]
    public required MidiOperationStats MidiImport
    {
        get; init;
    }

    [JsonPropertyName("hand_split")]
    public required MidiOperationStats HandSplit
    {
        get; init;
    }

    [JsonPropertyName("quantize_16")]
    public required MidiOperationStats Quantize16
    {
        get; init;
    }

    [JsonPropertyName("quantize_32")]
    public required MidiOperationStats Quantize32
    {
        get; init;
    }
}

public sealed record FrameOperationStats
{
    [JsonPropertyName("p50_us")]
    public double P50Us
    {
        get; init;
    }

    [JsonPropertyName("p95_us")]
    public double P95Us
    {
        get; init;
    }

    [JsonPropertyName("max_us")]
    public double MaxUs
    {
        get; init;
    }

    [JsonPropertyName("alloc_bytes_per_frame")]
    public double AllocBytesPerFrame
    {
        get; init;
    }

    [JsonPropertyName("max_single_frame_alloc_bytes")]
    public long MaxSingleFrameAllocBytes
    {
        get; init;
    }

    [JsonPropertyName("gc_gen0")]
    public int GcGen0
    {
        get; init;
    }

    [JsonPropertyName("gc_gen1")]
    public int GcGen1
    {
        get; init;
    }

    [JsonPropertyName("gc_gen2")]
    public int GcGen2
    {
        get; init;
    }

    [JsonPropertyName("cold_first_frame_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ColdFirstFrameMs
    {
        get; init;
    }

    [JsonPropertyName("cold_first_frame_alloc_bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ColdFirstFrameAllocBytes
    {
        get; init;
    }
}

public sealed record ResolutionRenderReport
{
    [JsonPropertyName("frame_falling_notes")]
    public required FrameOperationStats FrameFallingNotes
    {
        get; init;
    }

    [JsonPropertyName("frame_sheet_music")]
    public required FrameOperationStats FrameSheetMusic
    {
        get; init;
    }

    [JsonPropertyName("frame_timeline")]
    public required FrameOperationStats FrameTimeline
    {
        get; init;
    }

    [JsonPropertyName("frame_accuracy")]
    public required FrameOperationStats FrameAccuracy
    {
        get; init;
    }
}

public sealed record RenderAndEngineReport
{
    [JsonPropertyName("workload")]
    public required string Workload
    {
        get; init;
    }

    [JsonPropertyName("engine_update")]
    public required FrameOperationStats EngineUpdate
    {
        get; init;
    }

    [JsonPropertyName("1280x720")]
    public required ResolutionRenderReport Resolution1280x720
    {
        get; init;
    }

    [JsonPropertyName("1920x1080")]
    public required ResolutionRenderReport Resolution1920x1080
    {
        get; init;
    }
}

public sealed record ManagedAssemblyInspection
{
    [JsonPropertyName("name")]
    public required string Name
    {
        get; init;
    }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes
    {
        get; init;
    }

    [JsonPropertyName("pe_machine")]
    public required string PeMachine
    {
        get; init;
    }

    [JsonPropertyName("cor_flags")]
    public required string CorFlags
    {
        get; init;
    }

    [JsonPropertyName("is_ready_to_run")]
    public bool IsReadyToRun
    {
        get; init;
    }

    [JsonPropertyName("managed_native_header_size")]
    public int ManagedNativeHeaderSize
    {
        get; init;
    }
}

public sealed record NativeDllInspection
{
    [JsonPropertyName("name")]
    public required string Name
    {
        get; init;
    }

    [JsonPropertyName("size_bytes")]
    public long SizeBytes
    {
        get; init;
    }

    [JsonPropertyName("pe_machine")]
    public required string PeMachine
    {
        get; init;
    }

    [JsonPropertyName("machine_matches_rid")]
    public bool MachineMatchesRid
    {
        get; init;
    }
}

public sealed record RidPublishInspection
{
    [JsonPropertyName("rid")]
    public required string Rid
    {
        get; init;
    }

    [JsonPropertyName("expected_pe_machine")]
    public required string ExpectedPeMachine
    {
        get; init;
    }

    [JsonPropertyName("zip_path")]
    public required string ZipPath
    {
        get; init;
    }

    [JsonPropertyName("zip_bytes")]
    public long ZipBytes
    {
        get; init;
    }

    [JsonPropertyName("exe_bytes")]
    public long ExeBytes
    {
        get; init;
    }

    [JsonPropertyName("under_80_mb")]
    public bool Under80Mb
    {
        get; init;
    }

    [JsonPropertyName("host_pe_machine")]
    public required string HostPeMachine
    {
        get; init;
    }

    [JsonPropertyName("bundle_major")]
    public uint BundleMajor
    {
        get; init;
    }

    [JsonPropertyName("bundle_minor")]
    public uint BundleMinor
    {
        get; init;
    }

    [JsonPropertyName("bundle_file_count")]
    public int BundleFileCount
    {
        get; init;
    }

    [JsonPropertyName("contains_benchmarks_assembly")]
    public bool ContainsBenchmarksAssembly
    {
        get; init;
    }

    [JsonPropertyName("contains_drywetmidi_native")]
    public bool ContainsDryWetMidiNative
    {
        get; init;
    }

    [JsonPropertyName("native_dlls")]
    public List<NativeDllInspection> NativeDlls { get; init; } = [];

    [JsonPropertyName("key_managed_assemblies")]
    public List<ManagedAssemblyInspection> KeyManagedAssemblies { get; init; } = [];

    [JsonPropertyName("r2r_verified")]
    public bool R2RVerified
    {
        get; init;
    }
}

public sealed record PackagingReport
{
    [JsonPropertyName("publish_x64_exe_bytes")]
    public long PublishX64ExeBytes
    {
        get; init;
    }

    [JsonPropertyName("publish_x64_zip_bytes")]
    public long PublishX64ZipBytes
    {
        get; init;
    }

    [JsonPropertyName("publish_arm64_exe_bytes")]
    public long PublishArm64ExeBytes
    {
        get; init;
    }

    [JsonPropertyName("publish_arm64_zip_bytes")]
    public long PublishArm64ZipBytes
    {
        get; init;
    }

    [JsonPropertyName("x64_pe_machine")]
    public required string X64PeMachine
    {
        get; init;
    }

    [JsonPropertyName("arm64_pe_machine")]
    public required string Arm64PeMachine
    {
        get; init;
    }

    [JsonPropertyName("x64_r2r_verified")]
    public bool X64R2RVerified
    {
        get; init;
    }

    [JsonPropertyName("arm64_r2r_verified")]
    public bool Arm64R2RVerified
    {
        get; init;
    }

    [JsonPropertyName("arm64_native_dlls_parity")]
    public bool Arm64NativeDllsParity
    {
        get; init;
    }

    [JsonPropertyName("native_dlls_x64")]
    public List<string> NativeDllsX64 { get; init; } = [];

    [JsonPropertyName("native_dlls_arm64")]
    public List<string> NativeDllsArm64 { get; init; } = [];

    [JsonPropertyName("win_x64")]
    public required RidPublishInspection WinX64
    {
        get; init;
    }

    [JsonPropertyName("win_arm64")]
    public required RidPublishInspection WinArm64
    {
        get; init;
    }
}

public sealed record LiveLoopReport
{
    [JsonPropertyName("workload")]
    public required string Workload
    {
        get; init;
    }

    [JsonPropertyName("frame_count")]
    public int FrameCount
    {
        get; init;
    }

    [JsonPropertyName("step_frame")]
    public required FrameOperationStats StepFrame
    {
        get; init;
    }

    [JsonPropertyName("dispatcher_pump")]
    public required FrameOperationStats DispatcherPump
    {
        get; init;
    }

    [JsonPropertyName("composite_720p")]
    public required FrameOperationStats Composite720p
    {
        get; init;
    }

    [JsonPropertyName("composite_1080p")]
    public required FrameOperationStats Composite1080p
    {
        get; init;
    }

    [JsonPropertyName("theoretical_max_fps_720p")]
    public double TheoreticalMaxFps720p
    {
        get; init;
    }

    [JsonPropertyName("theoretical_max_fps_1080p")]
    public double TheoreticalMaxFps1080p
    {
        get; init;
    }
}

public sealed record LivePlaybackReport
{
    [JsonPropertyName("scenario")]
    public required string Scenario
    {
        get; init;
    }

    [JsonPropertyName("view_mode")]
    public required string ViewMode
    {
        get; init;
    }

    [JsonPropertyName("settle_ms")]
    public int SettleMs
    {
        get; init;
    }

    [JsonPropertyName("window_ms")]
    public double WindowMs
    {
        get; init;
    }

    [JsonPropertyName("cpu_delta_ms")]
    public double CpuDeltaMs
    {
        get; init;
    }

    [JsonPropertyName("system_cpu_percent")]
    public double SystemCpuPercent
    {
        get; init;
    }

    [JsonPropertyName("core_cpu_percent")]
    public double CoreCpuPercent
    {
        get; init;
    }

    [JsonPropertyName("frame_count")]
    public long FrameCount
    {
        get; init;
    }

    [JsonPropertyName("live_render_frames_per_sec")]
    public double LiveRenderFramesPerSec
    {
        get; init;
    }

    [JsonPropertyName("peak_working_set_bytes")]
    public long PeakWorkingSetBytes
    {
        get; init;
    }

    [JsonPropertyName("peak_private_bytes")]
    public long PeakPrivateBytes
    {
        get; init;
    }

    [JsonPropertyName("memory_peak_working_set_mb")]
    public double PeakWorkingSetMb
    {
        get; init;
    }

    [JsonPropertyName("memory_peak_private_mb")]
    public double PeakPrivateMb
    {
        get; init;
    }

    [JsonPropertyName("under_200_mb")]
    public bool Under200Mb
    {
        get; init;
    }

    [JsonPropertyName("under_350_mb")]
    public bool Under350Mb
    {
        get; init;
    }

    [JsonPropertyName("memory")]
    public required MemorySnapshotReport Memory
    {
        get; init;
    }
}

public sealed record ResizeSweepStats
{
    [JsonPropertyName("control")]
    public required string Control
    {
        get; init;
    }

    [JsonPropertyName("regime")]
    public required string Regime
    {
        get; init;
    }

    [JsonPropertyName("width_range")]
    public required string WidthRange
    {
        get; init;
    }

    [JsonPropertyName("height_range")]
    public required string HeightRange
    {
        get; init;
    }

    [JsonPropertyName("steps")]
    public int Steps
    {
        get; init;
    }

    [JsonPropertyName("p50_us")]
    public double P50Us
    {
        get; init;
    }

    [JsonPropertyName("p95_us")]
    public double P95Us
    {
        get; init;
    }

    [JsonPropertyName("max_us")]
    public double MaxUs
    {
        get; init;
    }

    [JsonPropertyName("alloc_bytes_per_step")]
    public double AllocBytesPerStep
    {
        get; init;
    }

    [JsonPropertyName("max_single_step_alloc_bytes")]
    public long MaxSingleStepAllocBytes
    {
        get; init;
    }

    [JsonPropertyName("heap_delta_bytes")]
    public long HeapDeltaBytes
    {
        get; init;
    }

    [JsonPropertyName("layout_rebuilds")]
    public int LayoutRebuilds
    {
        get; init;
    }

    [JsonPropertyName("chunk_cache_rebuilds")]
    public int ChunkCacheRebuilds
    {
        get; init;
    }
}

public sealed record ResizeThrashReport
{
    [JsonPropertyName("workload")]
    public required string Workload
    {
        get; init;
    }

    [JsonPropertyName("sheet_music_clamped_720p")]
    public required ResizeSweepStats SheetMusicClamped720p
    {
        get; init;
    }

    [JsonPropertyName("sheet_music_clamped_1080p")]
    public required ResizeSweepStats SheetMusicClamped1080p
    {
        get; init;
    }

    [JsonPropertyName("sheet_music_unclamped_split_view")]
    public required ResizeSweepStats SheetMusicUnclampedSplitView
    {
        get; init;
    }

    [JsonPropertyName("falling_notes_1px")]
    public required ResizeSweepStats FallingNotes1Px
    {
        get; init;
    }

    [JsonPropertyName("top_timeline_1px")]
    public required ResizeSweepStats TopTimeline1Px
    {
        get; init;
    }

    [JsonPropertyName("accuracy_chart_1px")]
    public required ResizeSweepStats AccuracyChart1Px
    {
        get; init;
    }
}

public sealed record LatencyStatsUs
{
    [JsonPropertyName("median_us")]
    public double MedianUs
    {
        get; init;
    }

    [JsonPropertyName("p95_us")]
    public double P95Us
    {
        get; init;
    }

    [JsonPropertyName("min_us")]
    public double MinUs
    {
        get; init;
    }

    [JsonPropertyName("max_us")]
    public double MaxUs
    {
        get; init;
    }

    [JsonPropertyName("samples_us")]
    public List<double> SamplesUs { get; init; } = [];
}

public sealed record OutputJitterReport
{
    [JsonPropertyName("wake_trials")]
    public int WakeTrials
    {
        get; init;
    }

    [JsonPropertyName("wake_latency_us")]
    public required LatencyStatsUs WakeLatencyUs
    {
        get; init;
    }

    [JsonPropertyName("hitch_ms")]
    public int HitchMs
    {
        get; init;
    }

    [JsonPropertyName("hitch_count")]
    public int HitchCount
    {
        get; init;
    }

    [JsonPropertyName("hitch_dispatched_note_count")]
    public int HitchDispatchedNoteCount
    {
        get; init;
    }

    [JsonPropertyName("scheduler_note_error_ms")]
    public required LatencyStatsMs SchedulerNoteErrorMs
    {
        get; init;
    }

    [JsonPropertyName("metronome_beat_count")]
    public int MetronomeBeatCount
    {
        get; init;
    }

    [JsonPropertyName("scheduler_metronome_error_ms")]
    public required LatencyStatsMs SchedulerMetronomeErrorMs
    {
        get; init;
    }
}

public sealed record Mc1BatchImportReport
{
    [JsonPropertyName("file_count")]
    public int FileCount
    {
        get; init;
    }

    [JsonPropertyName("sequential_ms")]
    public double SequentialMs
    {
        get; init;
    }

    [JsonPropertyName("parallel_ms")]
    public double ParallelMs
    {
        get; init;
    }

    [JsonPropertyName("speedup")]
    public double Speedup
    {
        get; init;
    }
}

public sealed record Mc2SheetChunkReport
{
    [JsonPropertyName("measure_count")]
    public int MeasureCount
    {
        get; init;
    }

    [JsonPropertyName("chunk_count")]
    public int ChunkCount
    {
        get; init;
    }

    [JsonPropertyName("cold_first_frame_ms")]
    public double ColdFirstFrameMs
    {
        get; init;
    }

    [JsonPropertyName("cold_first_frame_alloc_kb")]
    public double ColdFirstFrameAllocKb
    {
        get; init;
    }

    [JsonPropertyName("background_all_chunks_ms")]
    public double BackgroundAllChunksMs
    {
        get; init;
    }

    [JsonPropertyName("recorded_chunks")]
    public int RecordedChunks
    {
        get; init;
    }
}

public sealed record Mc3AsyncQuantizeReport
{
    [JsonPropertyName("measure_count")]
    public int MeasureCount
    {
        get; init;
    }

    [JsonPropertyName("iterations")]
    public int Iterations
    {
        get; init;
    }

    [JsonPropertyName("median_ms")]
    public double MedianMs
    {
        get; init;
    }

    [JsonPropertyName("p95_ms")]
    public double P95Ms
    {
        get; init;
    }

    [JsonPropertyName("max_ms")]
    public double MaxMs
    {
        get; init;
    }
}

public sealed record Mc4ParallelParseReport
{
    [JsonPropertyName("track_count")]
    public int TrackCount
    {
        get; init;
    }

    [JsonPropertyName("note_count")]
    public int NoteCount
    {
        get; init;
    }

    [JsonPropertyName("event_count")]
    public int EventCount
    {
        get; init;
    }

    [JsonPropertyName("iterations")]
    public int Iterations
    {
        get; init;
    }

    [JsonPropertyName("median_ms")]
    public double MedianMs
    {
        get; init;
    }

    [JsonPropertyName("p95_ms")]
    public double P95Ms
    {
        get; init;
    }

    [JsonPropertyName("alloc_kb")]
    public double AllocKb
    {
        get; init;
    }
}

public sealed record Mc5AsyncPersistenceReport
{
    [JsonPropertyName("run_count")]
    public int RunCount
    {
        get; init;
    }

    [JsonPropertyName("enqueue_median_ms")]
    public double EnqueueMedianMs
    {
        get; init;
    }

    [JsonPropertyName("enqueue_p95_ms")]
    public double EnqueueP95Ms
    {
        get; init;
    }

    [JsonPropertyName("flush_total_ms")]
    public double FlushTotalMs
    {
        get; init;
    }
}

public sealed record MulticoreReport
{
    [JsonPropertyName("mc1_batch_import")]
    public required Mc1BatchImportReport Mc1BatchImport
    {
        get; init;
    }

    [JsonPropertyName("mc2_sheet_chunk_recording")]
    public required Mc2SheetChunkReport Mc2SheetChunkRecording
    {
        get; init;
    }

    [JsonPropertyName("mc3_async_load_quantize")]
    public required Mc3AsyncQuantizeReport Mc3AsyncLoadQuantize
    {
        get; init;
    }

    [JsonPropertyName("mc4_parallel_type1_parse")]
    public required Mc4ParallelParseReport Mc4ParallelType1Parse
    {
        get; init;
    }

    [JsonPropertyName("mc5_async_persistence")]
    public required Mc5AsyncPersistenceReport Mc5AsyncPersistence
    {
        get; init;
    }
}
