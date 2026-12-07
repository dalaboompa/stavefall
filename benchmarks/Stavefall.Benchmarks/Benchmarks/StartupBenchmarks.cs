using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class StartupBenchmarks
{
    internal static StartupReport Run(string exePath, string scratchRoot)
    {
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Published executable not found for startup benchmark: '{exePath}'.", exePath);
        }

        Console.WriteLine($"[Suite 1] Startup benchmarks against: {exePath}");

        // (a) Unmodified external launch (1 warmup + 5 measured warm trials, no STAVEFALL_* env vars)
        Console.WriteLine("  - Unmodified external probe (1 warmup + 5 trials)...");
        _ = RunUnmodifiedProbeOnce(exePath);
        List<double> unmodifiedSamples = [];
        for (int i = 0; i < 5; i++)
        {
            double ms = RunUnmodifiedProbeOnce(exePath);
            unmodifiedSamples.Add(Math.Round(ms, 2));
            Console.WriteLine($"    unmodified[{i + 1}/5]: {ms:F1} ms");
        }

        // (b) Cold STAVEFALL_BENCHMARK_STARTUP_EXIT=1 (5 runs with fresh DOTNET_BUNDLE_EXTRACT_BASE_DIR + fresh STAVEFALL_DATA_DIR)
        Console.WriteLine("  - Cold startup_exit probe (5 trials, fresh bundle extract + fresh data dir)...");
        List<double> coldWall = [];
        List<double> coldInit = [];
        List<double> coldLoaded = [];
        List<double> coldFirstFrame = [];

        for (int i = 0; i < 5; i++)
        {
            string runDir = Path.Combine(scratchRoot, $"startup_cold_{i}_{Guid.NewGuid():N}");
            string extractDir = Path.Combine(runDir, "bundle_extract");
            string dataDir = Path.Combine(runDir, "data");
            string telemetryPath = Path.Combine(runDir, "telemetry.json");
            Directory.CreateDirectory(extractDir);
            Directory.CreateDirectory(dataDir);

            try
            {
                (double wallMs, double initMs, double loadedMs, double firstFrameMs) =
                    RunStartupExitProbeOnce(exePath, extractDir, dataDir, telemetryPath);

                coldWall.Add(Math.Round(wallMs, 2));
                coldInit.Add(Math.Round(initMs, 2));
                coldLoaded.Add(Math.Round(loadedMs, 2));
                coldFirstFrame.Add(Math.Round(firstFrameMs, 2));
                Console.WriteLine($"    cold[{i + 1}/5]: wall={wallMs:F1} ms, init={initMs:F1} ms, loaded={loadedMs:F1} ms, first_frame={firstFrameMs:F1} ms");
            }
            finally
            {
                TryDeleteDirectory(runDir);
            }
        }

        // (c) Warm STAVEFALL_BENCHMARK_STARTUP_EXIT=1 (2 warmup + 10 measured, reusing dirs)
        Console.WriteLine("  - Warm startup_exit probe (2 warmup + 10 trials, reused dirs)...");
        string warmDir = Path.Combine(scratchRoot, $"startup_warm_{Guid.NewGuid():N}");
        string warmExtractDir = Path.Combine(warmDir, "bundle_extract");
        string warmDataDir = Path.Combine(warmDir, "data");
        Directory.CreateDirectory(warmExtractDir);
        Directory.CreateDirectory(warmDataDir);

        List<double> warmWall = [];
        List<double> warmInit = [];
        List<double> warmLoaded = [];
        List<double> warmFirstFrame = [];

        try
        {
            for (int w = 0; w < 2; w++)
            {
                string tel = Path.Combine(warmDir, $"warmup_{w}.json");
                _ = RunStartupExitProbeOnce(exePath, warmExtractDir, warmDataDir, tel);
            }

            for (int i = 0; i < 10; i++)
            {
                string tel = Path.Combine(warmDir, $"warm_{i}.json");
                (double wallMs, double initMs, double loadedMs, double firstFrameMs) =
                    RunStartupExitProbeOnce(exePath, warmExtractDir, warmDataDir, tel);

                warmWall.Add(Math.Round(wallMs, 2));
                warmInit.Add(Math.Round(initMs, 2));
                warmLoaded.Add(Math.Round(loadedMs, 2));
                warmFirstFrame.Add(Math.Round(firstFrameMs, 2));
                Console.WriteLine($"    warm[{i + 1}/10]: wall={wallMs:F1} ms, init={initMs:F1} ms, loaded={loadedMs:F1} ms, first_frame={firstFrameMs:F1} ms");
            }
        }
        finally
        {
            TryDeleteDirectory(warmDir);
        }

        LatencyStatsMs coldWallStats = BuildStats(coldWall);
        LatencyStatsMs warmWallStats = BuildStats(warmWall);

        return new StartupReport
        {
            ExePath = exePath,
            ColdMethodology = "Published self-contained WinUI 3 Stavefall.App.exe invoked with fresh STAVEFALL_DATA_DIR per trial (OS standby file cache on binaries may remain warm).",
            UnmodifiedExternalWarmMs = BuildStats(unmodifiedSamples),
            StartupCold = new StartupHookProbeResult
            {
                WallMs = coldWallStats,
                InitMs = BuildStats(coldInit),
                LoadedMs = BuildStats(coldLoaded),
                FirstFrameMs = BuildStats(coldFirstFrame)
            },
            StartupWarm = new StartupHookProbeResult
            {
                WallMs = warmWallStats,
                InitMs = BuildStats(warmInit),
                LoadedMs = BuildStats(warmLoaded),
                FirstFrameMs = BuildStats(warmFirstFrame)
            },
            StartupColdMs = coldWallStats,
            StartupWarmMs = warmWallStats
        };
    }

    private static double RunUnmodifiedProbeOnce(string exePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        // Ensure no benchmark env vars leak into the unmodified probe
        psi.Environment.Remove("STAVEFALL_DATA_DIR");
        psi.Environment.Remove("STAVEFALL_BENCHMARK_STARTUP_EXIT");
        psi.Environment.Remove("STAVEFALL_BENCHMARK_SCENARIO");
        psi.Environment.Remove("STAVEFALL_BENCHMARK_TELEMETRY_PATH");
        BenchmarkProcessEnv.ApplyDotNetRootIfNeeded(psi);

        using var proc = new Process { StartInfo = psi };
        long startTicks = Stopwatch.GetTimestamp();
        if (!proc.Start())
        {
            throw new InvalidOperationException($"Failed to start '{exePath}'.");
        }

        try
        {
            proc.WaitForInputIdle(15_000);
            var deadline = TimeSpan.FromSeconds(20);
            while (Stopwatch.GetElapsedTime(startTicks) < deadline)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException($"Unmodified Stavefall.App.exe exited unexpectedly with code {proc.ExitCode}.");
                }

                proc.Refresh();
                IntPtr hwnd = FindVisibleStavefallWindow(proc.Id);
                if (hwnd != IntPtr.Zero)
                {
                    return Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                }

                Thread.Sleep(5);
            }

            throw new TimeoutException("Timed out waiting for unmodified Stavefall.App.exe MainWindowHandle to become visible.");
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(5_000);
                }
            }
            catch
            {
                // Best-effort process cleanup.
            }
        }
    }

    private static (double WallMs, double InitMs, double LoadedMs, double FirstFrameMs) RunStartupExitProbeOnce(
        string exePath,
        string extractDir,
        string dataDir,
        string telemetryPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        BenchmarkProcessEnv.ApplyIsolatedDataAndExtractEnv(psi, dataDir, extractDir);
        psi.Environment["STAVEFALL_BENCHMARK_STARTUP_EXIT"] = "1";
        psi.Environment["STAVEFALL_BENCHMARK_TELEMETRY_PATH"] = telemetryPath;
        psi.Environment.Remove("STAVEFALL_BENCHMARK_SCENARIO");

        using var proc = new Process { StartInfo = psi };
        long startTicks = Stopwatch.GetTimestamp();
        if (!proc.Start())
        {
            throw new InvalidOperationException($"Failed to start '{exePath}'.");
        }

        if (!proc.WaitForExit(30_000))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw new TimeoutException("Timed out waiting for STAVEFALL_BENCHMARK_STARTUP_EXIT=1 process to exit.");
        }

        double wallMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Startup probe exited with code {proc.ExitCode}.");
        }

        if (!File.Exists(telemetryPath))
        {
            throw new FileNotFoundException($"Expected startup telemetry JSON not found at '{telemetryPath}'.");
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(telemetryPath));
        JsonElement root = doc.RootElement;
        double initMs = root.GetProperty("init_ms").GetDouble();
        double loadedMs = root.GetProperty("loaded_ms").GetDouble();
        double firstFrameMs = root.GetProperty("first_frame_ms").GetDouble();
        return (wallMs, initMs, loadedMs, firstFrameMs);
    }

    private static LatencyStatsMs BuildStats(List<double> samples)
    {
        return new LatencyStatsMs
        {
            MedianMs = Math.Round(BenchmarkStats.Median(samples), 2),
            P95Ms = Math.Round(BenchmarkStats.Percentile(samples, 0.95), 2),
            MinMs = samples.Count > 0 ? Math.Round(samples.Min(), 2) : 0.0,
            MaxMs = samples.Count > 0 ? Math.Round(samples.Max(), 2) : 0.0,
            SamplesMs = samples
        };
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        char[] buffer = new char[len + 1];
        int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied) : string.Empty;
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
            // Best-effort cleanup of temp directories.
        }
    }

    private static IntPtr FindVisibleStavefallWindow(int processId)
    {
        IntPtr matched = IntPtr.Zero;
        _ = EnumWindows((hWnd, lParam) =>
        {
            _ = GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == (uint)processId && IsWindowVisible(hWnd))
            {
                string title = GetWindowTitle(hWnd);
                if (title.Contains("Stavefall", StringComparison.OrdinalIgnoreCase))
                {
                    matched = hWnd;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return matched;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, [Out] char[] lpString, int nMaxCount);
}
