using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Stavefall.Benchmarks.Benchmarks;
using Stavefall.Benchmarks.Reporting;
using Stavefall.Benchmarks.Workloads;

namespace Stavefall.Benchmarks;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            PrintUsage();
            return 0;
        }

        string repoRoot = BenchmarkRepoPaths.FindRepoRoot();
        string outputJson = Path.Combine(repoRoot, "benchmarks", "baseline_win_x64_arm64.json");
        string outputMd = Path.Combine(repoRoot, "benchmarks", "BASELINE.md");
        string? exeOverride = null;
        string? compareJson = null;
        HashSet<string>? suitesFilter = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--output-json" when i + 1 < args.Length:
                    outputJson = Path.GetFullPath(args[++i]);
                    break;
                case "--output-md" when i + 1 < args.Length:
                    outputMd = Path.GetFullPath(args[++i]);
                    break;
                case "--exe" when i + 1 < args.Length:
                    exeOverride = Path.GetFullPath(args[++i]);
                    break;
                case "--compare" when i + 1 < args.Length:
                    compareJson = Path.GetFullPath(args[++i]);
                    break;
                case "--suites" when i + 1 < args.Length:
                    suitesFilter = new HashSet<string>(
                        args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                        StringComparer.OrdinalIgnoreCase);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument: '{args[i]}'");
                    PrintUsage();
                    return 2;
            }
        }

        bool RunSuite(string id) => suitesFilter is null || suitesFilter.Contains("all") || suitesFilter.Contains(id);

        string syntheticMidiPath = SyntheticDenseMidiGenerator.EnsureGeneratedFile(
            Path.Combine(repoRoot, "benchmarks", "generated", "synthetic_dense_240bars.mid"));
        string sampleTwoHandsPath = Path.Combine(repoRoot, "samples", "simple_two_hands.mid");

        string scratchRoot = ResolveScratchRoot(repoRoot);
        Directory.CreateDirectory(scratchRoot);

        string? extractedExeTempDir = null;
        try
        {
            string? resolvedExePath = exeOverride;
            bool needGuiExe = RunSuite("startup") || RunSuite("idle") || RunSuite("memory") || RunSuite("live_playback");
            if (needGuiExe && string.IsNullOrEmpty(resolvedExePath))
            {
                string x64Zip = Path.Combine(repoRoot, "dist", "Stavefall-win-x64.zip");
                extractedExeTempDir = Path.Combine(scratchRoot, $"exe_x64_{Guid.NewGuid():N}");
                resolvedExePath = PublishAndStaticInspector.ExtractExeFromZip(x64Zip, extractedExeTempDir);
            }

            if (needGuiExe && !HasBenchmarkHookCompiled(resolvedExePath!))
            {
                Console.Error.WriteLine(
                    $"ERROR: Target executable '{resolvedExePath}' was built without BenchmarkHook (EnableBenchmarkHook=false).\n" +
                    "Shipping archives such as dist/Stavefall-win-x64.zip intentionally omit STAVEFALL_BENCHMARK_* hooks and would hang until timeout.\n" +
                    "Publish a dedicated hooked binary to a scratch folder and pass --exe:\n" +
                    "  dotnet publish src/Stavefall.App/Stavefall.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -p:EnableBenchmarkHook=true -o artifacts/bench-hooked\n" +
                    "  dotnet run --project benchmarks/Stavefall.Benchmarks -c Release -p:Platform=x64 -- --exe artifacts/bench-hooked/Stavefall.App.exe");
                return 2;
            }

            StartupReport? startup = RunSuite("startup")
                ? StartupBenchmarks.Run(resolvedExePath!, scratchRoot)
                : null;

            IdleReport? idle = null;
            MemoryReport? memory = null;
            if (RunSuite("idle") || RunSuite("memory"))
            {
                (IdleReport idleRes, MemoryReport memRes) = IdleAndMemoryBenchmarks.Run(
                    resolvedExePath!,
                    sampleTwoHandsPath,
                    syntheticMidiPath,
                    scratchRoot);
                if (RunSuite("idle"))
                {
                    idle = idleRes;
                }

                if (RunSuite("memory"))
                {
                    memory = memRes;
                }
            }

            List<MidiWorkloadReport> midi = RunSuite("midi")
                ? MidiPipelineBenchmarks.Run(repoRoot, syntheticMidiPath)
                : [];

            RenderAndEngineReport? render = RunSuite("render")
                ? RenderAndEngineBenchmarks.Run(syntheticMidiPath)
                : null;

            PackagingReport? packaging = RunSuite("packaging")
                ? PublishAndStaticInspector.Run(repoRoot, scratchRoot)
                : null;

            LiveLoopReport? liveLoop = RunSuite("live_loop")
                ? LiveLoopBenchmarks.Run(syntheticMidiPath, scratchRoot)
                : null;

            LivePlaybackReport? livePlayback = RunSuite("live_playback")
                ? LivePlaybackBenchmarks.Run(resolvedExePath!, syntheticMidiPath, scratchRoot)
                : null;

            ResizeThrashReport? resizeThrash = RunSuite("resize_thrash")
                ? ResizeThrashBenchmarks.Run(syntheticMidiPath)
                : null;

            OutputJitterReport? outputJitter = RunSuite("output_jitter")
                ? OutputJitterBenchmarks.Run(sampleTwoHandsPath, scratchRoot)
                : null;

            MulticoreReport? multicore = RunSuite("multicore")
                ? MulticoreBenchmarks.Run(syntheticMidiPath, scratchRoot)
                : null;

            BenchmarkMetadata metadata = CollectMetadata(repoRoot);
            var report = new BenchmarkReport
            {
                Metadata = metadata,
                Targets = new BenchmarkTargets(),
                Startup = startup,
                Idle = idle,
                Memory = memory,
                MidiPipeline = midi,
                RenderAndEngine = render,
                Packaging = packaging,
                LiveLoop = liveLoop,
                LivePlayback = livePlayback,
                ResizeThrash = resizeThrash,
                OutputJitter = outputJitter,
                Multicore = multicore
            };

            BenchmarkReport? baseline = !string.IsNullOrEmpty(compareJson)
                ? ReportWriter.ReadJson(compareJson)
                : null;

            ReportWriter.WriteJson(outputJson, report);
            ReportWriter.WriteMarkdown(outputMd, report, baseline);

            Console.WriteLine();
            Console.WriteLine($"JSON report written to: {outputJson}");
            Console.WriteLine($"Markdown report written to: {outputMd}");
            return 0;
        }
        finally
        {
            if (!string.IsNullOrEmpty(extractedExeTempDir))
            {
                try
                {
                    if (Directory.Exists(extractedExeTempDir))
                    {
                        Directory.Delete(extractedExeTempDir, recursive: true);
                    }
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            try
            {
                if (Directory.Exists(scratchRoot) && Directory.GetFileSystemEntries(scratchRoot).Length == 0)
                {
                    Directory.Delete(scratchRoot, recursive: false);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static bool HasBenchmarkHookCompiled(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        string? dir = Path.GetDirectoryName(exePath);
        string appDll = !string.IsNullOrEmpty(dir)
            ? Path.Combine(dir, "Stavefall.App.dll")
            : string.Empty;
        string targetPath = File.Exists(appDll) ? appDll : exePath;

        byte[] bytes = File.ReadAllBytes(targetPath);
        string latin1 = Encoding.Latin1.GetString(bytes);
        if (!latin1.Contains("BenchmarkHook", StringComparison.Ordinal))
        {
            return false;
        }

        string utf16 = Encoding.Unicode.GetString(bytes);
        string utf16Shifted = bytes.Length > 1
            ? Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1)
            : string.Empty;
        return utf16.Contains("STAVEFALL_BENCHMARK_", StringComparison.Ordinal) ||
            utf16Shifted.Contains("STAVEFALL_BENCHMARK_", StringComparison.Ordinal);
    }

    private static string ResolveScratchRoot(string repoRoot)
        => Path.Combine(repoRoot, "benchmarks", ".scratch");

    private static BenchmarkMetadata CollectMetadata(string repoRoot)
    {
        string gitCommit = RunQuickTool("git", "rev-parse --short HEAD", repoRoot) ?? "unknown";
        string dotnetSdk = RunQuickTool(ResolveDotnetExe(), "--version", repoRoot) ?? "10.0";
        string cpu = ReadCpuName() ?? RuntimeInformation.ProcessArchitecture.ToString();

#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif

        return new BenchmarkMetadata
        {
            TimestampUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            GitCommit = gitCommit,
            DotnetRuntime = RuntimeInformation.FrameworkDescription,
            DotnetSdk = dotnetSdk,
            Os = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            Cpu = cpu,
            LogicalCores = Environment.ProcessorCount,
            Configuration = config
        };
    }

    private static string ResolveDotnetExe()
    {
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            string fromRoot = Path.Combine(dotnetRoot, "dotnet.exe");
            if (File.Exists(fromRoot))
            {
                return fromRoot;
            }
        }

        string userCandidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData",
            "Local",
            "Microsoft",
            "dotnet",
            "dotnet.exe");
        if (File.Exists(userCandidate))
        {
            return userCandidate;
        }

        string localCandidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "dotnet",
            "dotnet.exe");
        return File.Exists(localCandidate) ? localCandidate : "dotnet";
    }

    private static string? ReadCpuName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString")?.ToString()?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string? RunQuickTool(string fileName, string arguments, string workingDir)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            string output = proc.StandardOutput.ReadToEnd().Trim();
            proc.WaitForExit(5_000);
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            "Stavefall.Benchmarks — Reproducible Performance Harness\n" +
            "Options:\n" +
            "  --output-json <path>   Output JSON report path (default: benchmarks/baseline_win_x64_arm64.json)\n" +
            "  --output-md <path>     Output Markdown report path (default: benchmarks/BASELINE.md)\n" +
            "  --exe <path>           Path to published win-x64 Stavefall.App.exe (GUI suites require -p:EnableBenchmarkHook=true)\n" +
            "  --compare <path>       Baseline JSON path for comparison report\n" +
            "  --suites <list>        Comma-separated subset: startup,idle,memory,midi,render,packaging,live_loop,live_playback,resize_thrash,output_jitter,multicore\n");
    }
}
