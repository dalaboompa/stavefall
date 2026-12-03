using System.Diagnostics;
using System.Text.Json;
using Stavefall.Core.Storage;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class IdleAndMemoryBenchmarks
{
    internal static (IdleReport Idle, MemoryReport Memory) Run(
        string exePath,
        string sampleMidiPath,
        string denseMidiPath,
        string scratchRoot)
    {
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Published executable not found: '{exePath}'.", exePath);
        }

        string runDir = Path.Combine(scratchRoot, $"gui_scenarios_{Guid.NewGuid():N}");
        string extractDir = Path.Combine(runDir, "bundle_extract");
        Directory.CreateDirectory(extractDir);

        try
        {
            Console.WriteLine("[Suite 2] Idle CPU & Render FPS benchmarks...");
            IdleScenarioReport idleLibrary = RunIdleScenario(
                exePath,
                extractDir,
                Path.Combine(runDir, "idle_library_data"),
                Path.Combine(runDir, "idle_library.json"),
                scenario: "idle_library",
                seedSampleMidiPath: null);
            Console.WriteLine($"  - idle_library: sys_cpu={idleLibrary.SystemCpuPercent:F3}%, core_cpu={idleLibrary.CoreCpuPercent:F3}%, fps={idleLibrary.IdleRenderFramesPerSec:F2}");

            IdleScenarioReport idlePractice = RunIdleScenario(
                exePath,
                extractDir,
                Path.Combine(runDir, "idle_practice_data"),
                Path.Combine(runDir, "idle_practice.json"),
                scenario: "idle_practice",
                seedSampleMidiPath: sampleMidiPath);
            Console.WriteLine($"  - idle_practice: sys_cpu={idlePractice.SystemCpuPercent:F3}%, core_cpu={idlePractice.CoreCpuPercent:F3}%, fps={idlePractice.IdleRenderFramesPerSec:F2}");

            Console.WriteLine("[Suite 3] Memory footprint benchmark...");
            MemoryReport memory = RunMemoryScenario(
                exePath,
                extractDir,
                Path.Combine(runDir, "memory_data"),
                Path.Combine(runDir, "memory.json"),
                sampleMidiPath,
                denseMidiPath);

            Console.WriteLine($"  - idle WS={memory.Idle.MemoryWorkingSetMb:F1} MB | sample WS={memory.SampleLoaded.MemoryWorkingSetMb:F1} MB | dense SplitView WS={memory.DenseSplitView.MemoryWorkingSetMb:F1} MB | after 10 switches WS={memory.After10Switches.MemoryWorkingSetMb:F1} MB");

            return (
                new IdleReport
                {
                    IdleLibrary = idleLibrary,
                    IdlePractice = idlePractice
                },
                memory);
        }
        finally
        {
            TryDeleteDirectory(runDir);
        }
    }

    private static IdleScenarioReport RunIdleScenario(
        string exePath,
        string extractDir,
        string dataDir,
        string telemetryPath,
        string scenario,
        string? seedSampleMidiPath)
    {
        Directory.CreateDirectory(dataDir);
        if (!string.IsNullOrEmpty(seedSampleMidiPath))
        {
            var library = new LibraryService(Path.Combine(dataDir, "Library"));
            var result = library.ImportFile(seedSampleMidiPath);
            if (!result.IsSuccess)
            {
                throw new InvalidOperationException($"Failed to seed sample MIDI for {scenario}: {result.ErrorMessage}");
            }
        }

        RunScenarioProcess(exePath, extractDir, dataDir, scenario, telemetryPath, timeoutMs: 45_000);

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(telemetryPath));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("error", out JsonElement err))
        {
            throw new InvalidOperationException($"Scenario '{scenario}' reported error: {err.GetString()}");
        }

        return new IdleScenarioReport
        {
            Scenario = root.GetProperty("scenario").GetString() ?? scenario,
            SettleMs = root.GetProperty("settle_ms").GetInt32(),
            WindowMs = root.GetProperty("window_ms").GetDouble(),
            CpuDeltaMs = root.GetProperty("cpu_delta_ms").GetDouble(),
            SystemCpuPercent = root.GetProperty("system_cpu_percent").GetDouble(),
            CoreCpuPercent = root.GetProperty("core_cpu_percent").GetDouble(),
            FrameCount = root.GetProperty("frame_count").GetInt64(),
            IdleRenderFramesPerSec = root.GetProperty("idle_render_frames_per_sec").GetDouble()
        };
    }

    private static MemoryReport RunMemoryScenario(
        string exePath,
        string extractDir,
        string dataDir,
        string telemetryPath,
        string sampleMidiPath,
        string denseMidiPath)
    {
        Directory.CreateDirectory(dataDir);
        var library = new LibraryService(Path.Combine(dataDir, "Library"));

        var sampleImport = library.ImportFile(sampleMidiPath);
        if (!sampleImport.IsSuccess)
        {
            throw new InvalidOperationException($"Failed to seed sample MIDI for memory scenario: {sampleImport.ErrorMessage}");
        }

        var denseImport = library.ImportFile(denseMidiPath);
        if (!denseImport.IsSuccess)
        {
            throw new InvalidOperationException($"Failed to seed dense MIDI for memory scenario: {denseImport.ErrorMessage}");
        }

        RunScenarioProcess(exePath, extractDir, dataDir, "memory", telemetryPath, timeoutMs: 90_000);

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(telemetryPath));
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("error", out JsonElement err))
        {
            throw new InvalidOperationException($"Memory scenario reported error: {err.GetString()}");
        }

        return new MemoryReport
        {
            Idle = ParseMemorySample(root.GetProperty("idle")),
            SampleLoaded = ParseMemorySample(root.GetProperty("sample_loaded")),
            DenseFallingNotes = ParseMemorySample(root.GetProperty("dense_falling_notes")),
            DenseSheetMusic = ParseMemorySample(root.GetProperty("dense_sheet_music")),
            DenseSplitView = ParseMemorySample(root.GetProperty("dense_split_view")),
            After10Switches = ParseMemorySample(root.GetProperty("after_10_switches"))
        };
    }

    private static MemorySnapshotReport ParseMemorySample(JsonElement el)
    {
        return new MemorySnapshotReport
        {
            WorkingSetBytes = el.GetProperty("working_set_bytes").GetInt64(),
            PrivateBytes = el.GetProperty("private_bytes").GetInt64(),
            ManagedHeapBytes = el.GetProperty("managed_heap_bytes").GetInt64(),
            ManagedLiveBytes = el.GetProperty("managed_live_bytes").GetInt64(),
            GcHeapSizeBytes = el.GetProperty("gc_heap_size_bytes").GetInt64(),
            MemoryWorkingSetMb = el.GetProperty("memory_working_set_mb").GetDouble(),
            MemoryPrivateMb = el.GetProperty("memory_private_mb").GetDouble(),
            MemoryManagedHeapMb = el.GetProperty("memory_managed_heap_mb").GetDouble(),
            MemoryManagedLiveMb = el.GetProperty("memory_managed_live_mb").GetDouble(),
            MemoryGcHeapSizeMb = el.GetProperty("memory_gc_heap_size_mb").GetDouble()
        };
    }

    private static void RunScenarioProcess(
        string exePath,
        string extractDir,
        string dataDir,
        string scenario,
        string telemetryPath,
        int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        BenchmarkProcessEnv.ApplyIsolatedDataAndExtractEnv(psi, dataDir, extractDir);
        psi.Environment["STAVEFALL_BENCHMARK_SCENARIO"] = scenario;
        psi.Environment["STAVEFALL_BENCHMARK_TELEMETRY_PATH"] = telemetryPath;
        psi.Environment.Remove("STAVEFALL_BENCHMARK_STARTUP_EXIT");

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            throw new InvalidOperationException($"Failed to start '{exePath}' for scenario '{scenario}'.");
        }

        if (!proc.WaitForExit(timeoutMs))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw new TimeoutException($"Scenario '{scenario}' timed out after {timeoutMs} ms.");
        }

        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Scenario '{scenario}' exited with code {proc.ExitCode}.");
        }

        if (!File.Exists(telemetryPath))
        {
            throw new FileNotFoundException($"Scenario '{scenario}' did not write telemetry JSON to '{telemetryPath}'.");
        }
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
