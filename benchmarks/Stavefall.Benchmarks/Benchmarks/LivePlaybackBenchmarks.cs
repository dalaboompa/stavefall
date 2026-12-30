using System.Diagnostics;
using System.Text.Json;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class LivePlaybackBenchmarks
{
    private const long LegacyMemoryBudgetBytes = 200L * 1024 * 1024;
    private const long MaxMemoryBytes = 350L * 1024 * 1024;

    internal static LivePlaybackReport Run(string exePath, string denseMidiPath, string scratchRoot)
    {
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Executable not found for live_playback benchmark: '{exePath}'.", exePath);
        }

        Console.WriteLine("[Suite 8] Live Active Playback (live_playback: SplitView WS, CPU, Live FPS)...");

        string runDir = Path.Combine(scratchRoot, $"live_playback_{Guid.NewGuid():N}");
        string extractDir = Path.Combine(runDir, "bundle_extract");
        string dataDir = Path.Combine(runDir, "data");
        string telemetryPath = Path.Combine(runDir, "live_playback.json");
        Directory.CreateDirectory(extractDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            var settingsStore = new SettingsStore(dataDir);
            AppSettings settings = new AppSettings
            {
                ViewMode = PracticeViewMode.SplitView,
                OutputMode = MidiOutputMode.None,
                ShowNoteNames = true
            }.Normalize();
            settingsStore.Save(settings);
            settingsStore.Flush();

            var library = new LibraryService(Path.Combine(dataDir, "Library"));
            SongImportResult importRes = library.ImportFile(denseMidiPath);
            if (!importRes.IsSuccess)
            {
                throw new InvalidOperationException($"Failed to seed dense MIDI for live_playback: {importRes.ErrorMessage}");
            }

            library.Flush();

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            };
            BenchmarkProcessEnv.ApplyIsolatedDataAndExtractEnv(psi, dataDir, extractDir);
            psi.Environment["STAVEFALL_BENCHMARK_SCENARIO"] = "live_playback";
            psi.Environment["STAVEFALL_BENCHMARK_TELEMETRY_PATH"] = telemetryPath;
            psi.Environment.Remove("STAVEFALL_BENCHMARK_STARTUP_EXIT");

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                throw new InvalidOperationException($"Failed to start '{exePath}' for live_playback scenario.");
            }

            if (!proc.WaitForExit(60_000))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch { }
                throw new TimeoutException("live_playback scenario timed out after 60000 ms.");
            }

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"live_playback scenario exited with code {proc.ExitCode}.");
            }

            if (!File.Exists(telemetryPath))
            {
                throw new FileNotFoundException($"live_playback scenario did not write telemetry JSON to '{telemetryPath}'.");
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(telemetryPath));
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("error", out JsonElement err))
            {
                throw new InvalidOperationException($"live_playback scenario reported error: {err.GetString()}");
            }

            JsonElement memEl = root.GetProperty("memory");
            var memory = new MemorySnapshotReport
            {
                WorkingSetBytes = memEl.GetProperty("working_set_bytes").GetInt64(),
                PrivateBytes = memEl.GetProperty("private_bytes").GetInt64(),
                ManagedHeapBytes = memEl.GetProperty("managed_heap_bytes").GetInt64(),
                ManagedLiveBytes = memEl.GetProperty("managed_live_bytes").GetInt64(),
                GcHeapSizeBytes = memEl.GetProperty("gc_heap_size_bytes").GetInt64(),
                MemoryWorkingSetMb = memEl.GetProperty("memory_working_set_mb").GetDouble(),
                MemoryPrivateMb = memEl.GetProperty("memory_private_mb").GetDouble(),
                MemoryManagedHeapMb = memEl.GetProperty("memory_managed_heap_mb").GetDouble(),
                MemoryManagedLiveMb = memEl.GetProperty("memory_managed_live_mb").GetDouble(),
                MemoryGcHeapSizeMb = memEl.GetProperty("memory_gc_heap_size_mb").GetDouble()
            };

            long peakWs = root.GetProperty("peak_working_set_bytes").GetInt64();
            long peakPrivate = root.GetProperty("peak_private_bytes").GetInt64();
            double peakWsMb = root.GetProperty("memory_peak_working_set_mb").GetDouble();
            double peakPrivateMb = root.GetProperty("memory_peak_private_mb").GetDouble();
            double fps = root.GetProperty("live_render_frames_per_sec").GetDouble();
            double sysCpu = root.GetProperty("system_cpu_percent").GetDouble();
            double coreCpu = root.GetProperty("core_cpu_percent").GetDouble();

            Console.WriteLine(
                $"  - live_playback (SplitView): peak_WS={peakWsMb:F1} MB (<350MB={peakWs < MaxMemoryBytes}), " +
                $"peak_Private={peakPrivateMb:F1} MB, sys_cpu={sysCpu:F2}%, core_cpu={coreCpu:F2}%, fps={fps:F2}");

            return new LivePlaybackReport
            {
                Scenario = root.GetProperty("scenario").GetString() ?? "live_playback",
                ViewMode = root.GetProperty("view_mode").GetString() ?? "SplitView",
                SettleMs = root.GetProperty("settle_ms").GetInt32(),
                WindowMs = root.GetProperty("window_ms").GetDouble(),
                CpuDeltaMs = root.GetProperty("cpu_delta_ms").GetDouble(),
                SystemCpuPercent = sysCpu,
                CoreCpuPercent = coreCpu,
                FrameCount = root.GetProperty("frame_count").GetInt64(),
                LiveRenderFramesPerSec = fps,
                PeakWorkingSetBytes = peakWs,
                PeakPrivateBytes = peakPrivate,
                PeakWorkingSetMb = peakWsMb,
                PeakPrivateMb = peakPrivateMb,
                Under200Mb = peakWs < LegacyMemoryBudgetBytes,
                Under350Mb = peakWs < MaxMemoryBytes,
                Memory = memory
            };
        }
        finally
        {
            TryDeleteDirectory(runDir);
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
