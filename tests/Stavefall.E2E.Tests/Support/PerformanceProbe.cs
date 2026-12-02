using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Skia.Helpers;
using SkiaSharp;
using Xunit;

namespace Stavefall.E2E.Tests.Support;

[CollectionDefinition("MemoryAndPackagingSerial", DisableParallelization = true)]
public sealed class MemoryAndPackagingSerialCollectionDefinition;

internal readonly record struct LatencyStats(double P50Us, double P95Us, double MaxUs);

internal readonly record struct SurfacePixelStats(
    bool HasNonUniformPixels,
    int NonZeroAlphaPixelCount,
    ulong PixelHash);

internal readonly record struct RenderBenchmarkResult(
    LatencyStats LatencyStats,
    bool AllFramesNonUniform,
    int MinNonZeroAlphaPixelCount,
    int DistinctPixelHashCount);

internal readonly record struct OffscreenRenderResult(
    double ElapsedUs,
    long AllocBytes,
    bool HasNonUniformPixels,
    int NonZeroAlphaPixelCount,
    ulong PixelHash);

internal readonly record struct ProcessRunMetrics(
    double StartupMs,
    double SettledCpuPercentOfOneCore,
    double SettledCpuPercentSystem,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    int ExitCode,
    bool CleanClose,
    string CloseDiagnostic = "");

internal static class PerformanceProbe
{
    private static readonly SemaphoreSlim ProcessLaunchLock = new(1, 1);

    public static long MeasureSteadyStateAllocations(Action warmup, Action measuredIteration)
    {
        ArgumentNullException.ThrowIfNull(warmup);
        ArgumentNullException.ThrowIfNull(measuredIteration);

        warmup();
        long before = GC.GetAllocatedBytesForCurrentThread();
        measuredIteration();
        long after = GC.GetAllocatedBytesForCurrentThread();
        return after - before;
    }

    public static LatencyStats MeasureLatencyMicroseconds(int warmupRuns, int sampleRuns, Action body)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmupRuns);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRuns, 1);
        ArgumentNullException.ThrowIfNull(body);

        for (int i = 0; i < warmupRuns; i++)
        {
            body();
        }

        double[] samplesUs = new double[sampleRuns];
        double ticksToUs = 1_000_000.0 / Stopwatch.Frequency;
        for (int i = 0; i < sampleRuns; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            body();
            long t1 = Stopwatch.GetTimestamp();
            samplesUs[i] = (t1 - t0) * ticksToUs;
        }

        return Summarize(samplesUs);
    }

    public static async Task<LatencyStats> MeasureLatencyMicrosecondsAsync(
        int warmupRuns,
        int sampleRuns,
        Func<Task> body)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmupRuns);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRuns, 1);
        ArgumentNullException.ThrowIfNull(body);

        for (int i = 0; i < warmupRuns; i++)
        {
            await body().ConfigureAwait(false);
        }

        double[] samplesUs = new double[sampleRuns];
        double ticksToUs = 1_000_000.0 / Stopwatch.Frequency;
        for (int i = 0; i < sampleRuns; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            await body().ConfigureAwait(false);
            long t1 = Stopwatch.GetTimestamp();
            samplesUs[i] = (t1 - t0) * ticksToUs;
        }

        return Summarize(samplesUs);
    }

    public static long MeasureHeapDeltaBytes(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        ForceFullCollection();
        long before = GC.GetTotalMemory(forceFullCollection: true);

        action();

        ForceFullCollection();
        long after = GC.GetTotalMemory(forceFullCollection: true);
        return after - before;
    }

    public static SKSurface CreateOffscreenSurface(int width, int height)
    {
        int surfaceW = Math.Max(1, width);
        int surfaceH = Math.Max(1, height);
        return SKSurface.Create(new SKImageInfo(surfaceW, surfaceH, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException($"Failed to create SKSurface of size {surfaceW}x{surfaceH}.");
    }

    public static async Task<(double ElapsedUs, long AllocBytes)> RenderControlOnSurfaceAsync(
        Control control,
        SKSurface surface,
        int width,
        int height)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(surface);

        double layoutW = Math.Max(0, width);
        double layoutH = Math.Max(0, height);
        control.Measure(new Size(layoutW, layoutH));
        control.Arrange(new Rect(0, 0, layoutW, layoutH));

        surface.Canvas.Clear(SKColors.Transparent);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        await DrawingContextHelper.RenderAsync(surface.Canvas, control);
        surface.Canvas.Flush();
        long t1 = Stopwatch.GetTimestamp();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();

        double elapsedUs = (t1 - t0) * (1_000_000.0 / Stopwatch.Frequency);
        return (elapsedUs, Math.Max(0L, allocAfter - allocBefore));
    }

    public static SurfacePixelStats InspectSurfacePixels(SKSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);

        using SKImage snapshot = surface.Snapshot();
        using SKPixmap pixmap = snapshot.PeekPixels();
        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(pixmap.GetPixelSpan());

        bool nonUniform = false;
        int nonZeroAlpha = 0;
        ulong hash = 14695981039346656037UL;

        if (!pixels.IsEmpty)
        {
            uint firstPixel = pixels[0];
            for (int i = 0; i < pixels.Length; i++)
            {
                uint px = pixels[i];
                if (px != firstPixel)
                {
                    nonUniform = true;
                }

                if ((px & 0xFF000000U) != 0)
                {
                    nonZeroAlpha++;
                }

                hash ^= px;
                hash *= 1099511628211UL;
            }
        }

        return new SurfacePixelStats(
            HasNonUniformPixels: nonUniform,
            NonZeroAlphaPixelCount: nonZeroAlpha,
            PixelHash: hash);
    }

    public static async Task<OffscreenRenderResult> RenderControlOffscreenAsync(Control control, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(control);

        using SKSurface surface = CreateOffscreenSurface(width, height);
        (double elapsedUs, long allocBytes) = await RenderControlOnSurfaceAsync(control, surface, width, height);
        SurfacePixelStats pixels = InspectSurfacePixels(surface);

        return new OffscreenRenderResult(
            ElapsedUs: elapsedUs,
            AllocBytes: allocBytes,
            HasNonUniformPixels: pixels.HasNonUniformPixels,
            NonZeroAlphaPixelCount: pixels.NonZeroAlphaPixelCount,
            PixelHash: pixels.PixelHash);
    }

    public static async Task<RenderBenchmarkResult> BenchmarkControlRenderAsync(
        Control control,
        int width,
        int height,
        int warmupRuns,
        int sampleRuns,
        Action? beforeFrame = null)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentOutOfRangeException.ThrowIfNegative(warmupRuns);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRuns, 1);

        using SKSurface surface = CreateOffscreenSurface(width, height);

        for (int i = 0; i < warmupRuns; i++)
        {
            beforeFrame?.Invoke();
            await RenderControlOnSurfaceAsync(control, surface, width, height);
        }

        double[] samplesUs = new double[sampleRuns];
        double ticksToUs = 1_000_000.0 / Stopwatch.Frequency;
        bool allNonUniform = true;
        int minNonZeroAlpha = int.MaxValue;
        var distinctHashes = new HashSet<ulong>();

        for (int i = 0; i < sampleRuns; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            beforeFrame?.Invoke();
            await RenderControlOnSurfaceAsync(control, surface, width, height);
            long t1 = Stopwatch.GetTimestamp();
            samplesUs[i] = (t1 - t0) * ticksToUs;

            SurfacePixelStats stats = InspectSurfacePixels(surface);
            allNonUniform &= stats.HasNonUniformPixels;
            if (stats.NonZeroAlphaPixelCount < minNonZeroAlpha)
            {
                minNonZeroAlpha = stats.NonZeroAlphaPixelCount;
            }

            distinctHashes.Add(stats.PixelHash);
        }

        return new RenderBenchmarkResult(
            LatencyStats: Summarize(samplesUs),
            AllFramesNonUniform: allNonUniform,
            MinNonZeroAlphaPixelCount: minNonZeroAlpha == int.MaxValue ? 0 : minNonZeroAlpha,
            DistinctPixelHashCount: distinctHashes.Count);
    }

    public static ProcessRunMetrics LaunchAndMeasurePublishedApp(
        string exePath,
        string isolatedDataDir,
        int settleMs = 1500,
        int cpuSampleMs = 2000,
        int readinessTimeoutMs = 15_000)
    {
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Executable not found: '{exePath}'.", exePath);
        }

        Directory.CreateDirectory(isolatedDataDir);

        ProcessLaunchLock.Wait();
        try
        {
            return LaunchAndMeasurePublishedAppCore(
                exePath,
                isolatedDataDir,
                settleMs,
                cpuSampleMs,
                readinessTimeoutMs);
        }
        finally
        {
            ProcessLaunchLock.Release();
        }
    }

    private static ProcessRunMetrics LaunchAndMeasurePublishedAppCore(
        string exePath,
        string isolatedDataDir,
        int settleMs,
        int cpuSampleMs,
        int readinessTimeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        psi.Environment["LOCALAPPDATA"] = isolatedDataDir;
        psi.Environment["APPDATA"] = isolatedDataDir;
        psi.Environment["STAVEFALL_DATA_DIR"] = isolatedDataDir;

        long launchStart = Stopwatch.GetTimestamp();
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");

        bool cleanClose = false;
        int exitCode = -1;
        try
        {
            try
            {
                proc.WaitForInputIdle(Math.Min(10_000, readinessTimeoutMs));
            }
            catch (InvalidOperationException)
            {
                // Process may not have a graphical message loop yet; polling below handles readiness.
            }

            double? startupMs = null;
            IntPtr mainWindowHandle = IntPtr.Zero;
            var pollWatch = Stopwatch.StartNew();
            while (pollWatch.ElapsedMilliseconds < readinessTimeoutMs)
            {
                if (proc.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Process '{exePath}' exited prematurely during startup with ExitCode={proc.ExitCode}.");
                }

                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero &&
                    proc.MainWindowTitle.Contains("Stavefall", StringComparison.Ordinal))
                {
                    mainWindowHandle = proc.MainWindowHandle;
                    startupMs = (Stopwatch.GetTimestamp() - launchStart) * (1000.0 / Stopwatch.Frequency);
                    break;
                }

                Thread.Sleep(25);
            }

            if (!startupMs.HasValue)
            {
                proc.Refresh();
                throw new TimeoutException(
                    $"Timed out waiting {readinessTimeoutMs} ms for Stavefall MainWindow readiness (Handle={proc.MainWindowHandle}, Title='{proc.MainWindowTitle}').");
            }

            if (settleMs > 0)
            {
                Thread.Sleep(settleMs);
            }

            proc.Refresh();
            TimeSpan cpuStart = proc.TotalProcessorTime;
            long cpuWallStart = Stopwatch.GetTimestamp();

            Thread.Sleep(Math.Max(200, cpuSampleMs));

            proc.Refresh();
            TimeSpan cpuEnd = proc.TotalProcessorTime;
            long cpuWallEnd = Stopwatch.GetTimestamp();

            double wallMs = Math.Max(1.0, (cpuWallEnd - cpuWallStart) * (1000.0 / Stopwatch.Frequency));
            double cpuDeltaMs = Math.Max(0.0, (cpuEnd - cpuStart).TotalMilliseconds);
            double cpuOneCorePercent = (cpuDeltaMs / wallMs) * 100.0;
            double cpuSystemPercent = cpuOneCorePercent / Math.Max(1, Environment.ProcessorCount);

            long workingSet = proc.WorkingSet64;
            long privateMemory = proc.PrivateMemorySize64;

            string closeDiag;
            if (!proc.HasExited)
            {
                const uint wmClose = 0x0010;
                bool sentClose = OperatingSystem.IsWindows() && mainWindowHandle != IntPtr.Zero
                    ? PostMessageW(mainWindowHandle, wmClose, IntPtr.Zero, IntPtr.Zero)
                    : proc.CloseMainWindow();

                if (!sentClose)
                {
                    sentClose = proc.CloseMainWindow();
                }

                if (sentClose)
                {
                    cleanClose = proc.WaitForExit(5000);
                }

                proc.Refresh();
                closeDiag = $"sentClose={sentClose}, targetHandle={mainWindowHandle}, responding={proc.Responding}, hasExitedAfterWait={proc.HasExited}, currentHandle={proc.MainWindowHandle}, title='{proc.MainWindowTitle}'";
            }
            else
            {
                cleanClose = true;
                closeDiag = "alreadyExited";
            }

            if (!cleanClose && !proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }

            if (proc.HasExited)
            {
                exitCode = proc.ExitCode;
            }

            return new ProcessRunMetrics(
                StartupMs: startupMs.Value,
                SettledCpuPercentOfOneCore: cpuOneCorePercent,
                SettledCpuPercentSystem: cpuSystemPercent,
                WorkingSetBytes: workingSet,
                PrivateMemoryBytes: privateMemory,
                ExitCode: exitCode,
                CleanClose: cleanClose,
                CloseDiagnostic: closeDiag);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch
            {
                // Best-effort process cleanup.
            }
        }
    }

    private static LatencyStats Summarize(double[] samplesUs)
    {
        Array.Sort(samplesUs);
        double p50 = samplesUs[samplesUs.Length / 2];
        int p95Idx = Math.Clamp((int)Math.Ceiling(samplesUs.Length * 0.95) - 1, 0, samplesUs.Length - 1);
        double p95 = samplesUs[p95Idx];
        double max = samplesUs[^1];
        return new LatencyStats(p50, p95, max);
    }

    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
