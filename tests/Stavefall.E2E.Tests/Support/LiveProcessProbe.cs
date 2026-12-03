using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Storage;

namespace Stavefall.E2E.Tests.Support;

internal readonly record struct LiveProcessSample(
    double ElapsedMs,
    long WorkingSetBytes,
    long PrivateMemoryBytes,
    double CpuPercentOfOneCore,
    double CpuPercentSystem,
    Rect OuterWindowRectDips,
    Rect WorkingAreaDips);

internal static class LiveProcessProbe
{
    private static readonly SemaphoreSlim ProcessLaunchLock = new(1, 1);

    public static string ResolveAppExecutable(IsolatedTempDir? sandbox = null, bool preferPublishedZip = false)
    {
        string repoRoot = E2ERepoPaths.RepoRoot;
        string distZip = Path.Combine(repoRoot, "dist", "Stavefall-win-x64.zip");
        string distExe = Path.Combine(repoRoot, "dist", "Stavefall.App.exe");
        string baseDirExe = Path.Combine(AppContext.BaseDirectory, "Stavefall.App.exe");
        string debugExe = Path.Combine(repoRoot, "src", "Stavefall.App", "bin", "Debug", "net10.0", "Stavefall.App.exe");
        string releaseExe = Path.Combine(repoRoot, "src", "Stavefall.App", "bin", "Release", "net10.0", "Stavefall.App.exe");

        if (preferPublishedZip)
        {
            if (File.Exists(distZip))
            {
                if (sandbox is null)
                {
                    throw new ArgumentNullException(
                        nameof(sandbox),
                        "An IsolatedTempDir sandbox is required to extract dist/Stavefall-win-x64.zip.");
                }

                return PackagingProbe.ExtractExeFromZip(distZip, sandbox.GetPath("published-app"));
            }

            if (File.Exists(distExe))
            {
                return distExe;
            }
        }

        string[] candidates =
        [
            baseDirExe,
            distExe,
            debugExe,
            releaseExe
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (File.Exists(distZip) && sandbox is not null)
        {
            return PackagingProbe.ExtractExeFromZip(distZip, sandbox.GetPath("published-app"));
        }

        throw new FileNotFoundException(
            $"Could not locate Stavefall.App.exe in AppContext.BaseDirectory, dist/, or src/Stavefall.App/bin/ (checked '{baseDirExe}', '{distExe}', '{debugExe}', '{releaseExe}').");
    }

    public static string? ResolveDotNet10Root()
    {
        string? processPath = Environment.ProcessPath;
        string? processDir = !string.IsNullOrEmpty(processPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(processPath)
            : null;

        string? coreLibDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        string? coreLibRoot = !string.IsNullOrEmpty(coreLibDir)
            ? Path.GetFullPath(Path.Combine(coreLibDir, "..", "..", ".."))
            : null;

        string localAppDataDotNet = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "dotnet");

        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            GetDirectoryNameOrNull(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")),
            processDir,
            coreLibRoot,
            localAppDataDotNet
        ];

        foreach (string? candidate in candidates)
        {
            if (HasDotNet10Runtime(candidate))
            {
                return Path.GetFullPath(candidate!);
            }
        }

        return null;
    }

    private static string? GetDirectoryNameOrNull(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : Path.GetDirectoryName(path);

    private static bool HasDotNet10Runtime(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        try
        {
            string netCoreAppDir = Path.Combine(candidate, "shared", "Microsoft.NETCore.App");
            if (!Directory.Exists(netCoreAppDir))
            {
                return false;
            }

            return Directory.EnumerateDirectories(netCoreAppDir, "10.*").Any();
        }
        catch
        {
            return false;
        }
    }

    public static void SeedDataDirectory(
        string dataDir,
        AppSettings? settings = null,
        params string[] midiFilePaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);

        string fullDataDir = Path.GetFullPath(dataDir);
        string libraryDir = Path.Combine(fullDataDir, "Library");
        string historyDir = Path.Combine(fullDataDir, "History");
        Directory.CreateDirectory(fullDataDir);
        Directory.CreateDirectory(libraryDir);
        Directory.CreateDirectory(historyDir);

        AppSettings effectiveSettings = (settings ?? new AppSettings
        {
            ViewMode = PracticeViewMode.SplitView,
            OutputMode = MidiOutputMode.None
        }).Normalize();

        var settingsStore = new SettingsStore(fullDataDir);
        settingsStore.Save(effectiveSettings);
        settingsStore.Flush();

        if (midiFilePaths.Length > 0)
        {
            var libraryService = new LibraryService(libraryDir);
            foreach (string midiPath in midiFilePaths)
            {
                if (string.IsNullOrWhiteSpace(midiPath))
                {
                    continue;
                }

                SongImportResult result = libraryService.ImportFile(midiPath);
                if (!result.IsSuccess)
                {
                    throw new InvalidOperationException(
                        $"Failed to seed MIDI file '{midiPath}' into '{libraryDir}': {result.ErrorMessage}");
                }
            }

            libraryService.Flush();
        }
    }

    public static LiveProcessSession Launch(
        string exePath,
        string isolatedDataDir,
        int readinessTimeoutMs = 15_000)
    {
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Executable not found: '{exePath}'.", exePath);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(isolatedDataDir);
        string fullDataDir = Path.GetFullPath(isolatedDataDir);
        Directory.CreateDirectory(fullDataDir);

        ProcessLaunchLock.Wait();
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            };

            psi.Environment["STAVEFALL_DATA_DIR"] = fullDataDir;
            psi.Environment["LOCALAPPDATA"] = fullDataDir;
            psi.Environment["APPDATA"] = fullDataDir;
            psi.Environment.Remove("STAVEFALL_BENCHMARK_STARTUP_EXIT");
            psi.Environment.Remove("STAVEFALL_BENCHMARK_SCENARIO");
            psi.Environment.Remove("STAVEFALL_BENCHMARK_TELEMETRY_PATH");

            string? dotnetRoot = ResolveDotNet10Root();
            if (!string.IsNullOrEmpty(dotnetRoot))
            {
                psi.Environment["DOTNET_ROOT"] = dotnetRoot;
                if (!Environment.Is64BitProcess)
                {
                    psi.Environment["DOTNET_ROOT(x86)"] = dotnetRoot;
                }
                else if (psi.Environment.TryGetValue("DOTNET_ROOT_X64", out string? existingX64) &&
                    !HasDotNet10Runtime(existingX64))
                {
                    psi.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
                }
            }

            long launchStart = Stopwatch.GetTimestamp();
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");

            try
            {
                proc.WaitForInputIdle(Math.Min(10_000, readinessTimeoutMs));
            }
            catch (InvalidOperationException)
            {
                // Window handle polling below covers early startup before the message loop stabilizes.
            }

            IntPtr mainWindowHandle = IntPtr.Zero;
            double? startupMs = null;
            var pollWatch = Stopwatch.StartNew();
            while (pollWatch.ElapsedMilliseconds < readinessTimeoutMs)
            {
                proc.Refresh();
                if (proc.HasExited)
                {
                    throw new InvalidOperationException(
                        $"Process '{exePath}' exited prematurely during startup with ExitCode={proc.ExitCode}.");
                }

                string title = proc.MainWindowTitle;
                if (proc.MainWindowHandle != IntPtr.Zero &&
                    !string.IsNullOrWhiteSpace(title) &&
                    title.StartsWith("Stavefall", StringComparison.Ordinal) &&
                    !title.Contains(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (proc.HasExited)
                    {
                        throw new InvalidOperationException(
                            $"Process '{exePath}' exited prematurely during startup with ExitCode={proc.ExitCode}.");
                    }

                    mainWindowHandle = proc.MainWindowHandle;
                    startupMs = (Stopwatch.GetTimestamp() - launchStart) * (1000.0 / Stopwatch.Frequency);
                    break;
                }

                Thread.Sleep(25);
            }

            if (!startupMs.HasValue || mainWindowHandle == IntPtr.Zero)
            {
                proc.Refresh();
                throw new TimeoutException(
                    $"Timed out waiting {readinessTimeoutMs} ms for Stavefall MainWindow readiness (Handle={proc.MainWindowHandle}, Title='{proc.MainWindowTitle}').");
            }

            var session = new LiveProcessSession(
                proc,
                mainWindowHandle,
                startupMs.Value,
                fullDataDir,
                ProcessLaunchLock);
            proc = null; // Ownership transferred to session.
            return session;
        }
        catch
        {
            if (proc is not null)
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
                    // Best-effort process cleanup on failed launch.
                }

                proc.Dispose();
            }

            ProcessLaunchLock.Release();
            throw;
        }
    }
}

internal sealed partial class LiveProcessSession : IDisposable
{
    private static readonly Regex TimeReadoutRegex = new(@"^(\d{2}:\d{2})\s*/\s*(\d{2}:\d{2})$", RegexOptions.Compiled);

    private readonly SemaphoreSlim _launchLock;
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private int _disposed;

    internal LiveProcessSession(
        Process process,
        IntPtr mainWindowHandle,
        double startupMs,
        string dataDirectory,
        SemaphoreSlim launchLock)
    {
        Process = process;
        MainWindowHandle = mainWindowHandle;
        StartupMs = startupMs;
        DataDirectory = dataDirectory;
        _launchLock = launchLock;
    }

    public Process Process
    {
        get;
    }

    public IntPtr MainWindowHandle
    {
        get;
    }

    public double StartupMs
    {
        get;
    }

    public string DataDirectory
    {
        get;
    }

    public bool NavigateToPracticeAndStartPlayback(int timeoutMs = 10_000)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!WaitForAutomationId("PracticeSelectedSongButton", timeoutMs, requireEnabled: true))
        {
            return false;
        }

        if (!InvokeButton("PracticeSelectedSongButton"))
        {
            return false;
        }

        if (!WaitForAutomationId("PlayPauseButton", timeoutMs, requireEnabled: true))
        {
            return false;
        }

        return InvokeButton("PlayPauseButton");
    }

    public bool WaitForActivePlayback(int timeoutMs = 5_000)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Process.HasExited)
            {
                return false;
            }

            IReadOnlyList<WinUiaNodeInfo> textNodes =
                UiaAutomationProbe.FindNodesByControlType(MainWindowHandle, UiaAutomationProbe.TextControlTypeId);

            foreach (WinUiaNodeInfo node in textNodes)
            {
                Match match = TimeReadoutRegex.Match(node.Name.Trim());
                if (match.Success && !string.Equals(match.Groups[1].Value, "00:00", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            Thread.Sleep(50);
        }

        return false;
    }

    public bool InvokeButton(string automationId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(automationId);
        return UiaAutomationProbe.TryInvokeByAutomationId(MainWindowHandle, automationId);
    }

    public bool WaitForAutomationId(string automationId, int timeoutMs = 5_000, bool requireEnabled = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrEmpty(automationId);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Process.HasExited)
            {
                return false;
            }

            WinUiaNodeInfo? node = UiaAutomationProbe.TryFindByAutomationId(MainWindowHandle, automationId);
            if (node.HasValue && (!requireEnabled || node.Value.IsEnabled))
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }

    public LiveProcessSample SampleMetrics(int cpuWindowMs = 1_500)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        Process.Refresh();
        TimeSpan cpuStart = Process.TotalProcessorTime;
        long wallStart = Stopwatch.GetTimestamp();

        if (cpuWindowMs > 0)
        {
            Thread.Sleep(Math.Max(100, cpuWindowMs));
        }

        Process.Refresh();
        TimeSpan cpuEnd = Process.TotalProcessorTime;
        long wallEnd = Stopwatch.GetTimestamp();

        double wallMs = Math.Max(1.0, (wallEnd - wallStart) * (1000.0 / Stopwatch.Frequency));
        double cpuDeltaMs = Math.Max(0.0, (cpuEnd - cpuStart).TotalMilliseconds);
        double cpuOneCorePercent = (cpuDeltaMs / wallMs) * 100.0;
        double cpuSystemPercent = cpuOneCorePercent / Math.Max(1, Environment.ProcessorCount);

        return new LiveProcessSample(
            ElapsedMs: _sessionClock.Elapsed.TotalMilliseconds,
            WorkingSetBytes: Process.WorkingSet64,
            PrivateMemoryBytes: Process.PrivateMemorySize64,
            CpuPercentOfOneCore: cpuOneCorePercent,
            CpuPercentSystem: cpuSystemPercent,
            OuterWindowRectDips: UiaAutomationProbe.GetWindowRectDips(MainWindowHandle),
            WorkingAreaDips: UiaAutomationProbe.GetWindowWorkingAreaDips(MainWindowHandle));
    }

    public (IReadOnlyList<WinUiaNodeInfo> Edits, IReadOnlyList<WinUiaNodeInfo> ComboBoxes) InspectUiaEditAndComboBoxes()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IReadOnlyList<WinUiaNodeInfo> edits = UiaAutomationProbe.FindEditNodes(MainWindowHandle);
        IReadOnlyList<WinUiaNodeInfo> combos = UiaAutomationProbe.FindComboBoxNodes(MainWindowHandle);
        return (edits, combos);
    }

    public (bool CleanClose, int ExitCode) CloseCleanly(int timeoutMs = 5_000)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Process.HasExited)
        {
            return (true, Process.ExitCode);
        }

        const uint wmClose = 0x0010;
        bool sentClose = OperatingSystem.IsWindows() && MainWindowHandle != IntPtr.Zero
            ? PostMessageW(MainWindowHandle, wmClose, IntPtr.Zero, IntPtr.Zero)
            : Process.CloseMainWindow();

        if (!sentClose)
        {
            sentClose = Process.CloseMainWindow();
        }

        bool cleanClose = sentClose && Process.WaitForExit(Math.Max(200, timeoutMs));
        if (!cleanClose && !Process.HasExited)
        {
            Process.Kill(entireProcessTree: true);
            Process.WaitForExit(3000);
        }

        int exitCode = Process.HasExited ? Process.ExitCode : -1;
        return (cleanClose, exitCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit(3000);
            }
        }
        catch
        {
            // Best-effort cleanup of target process tree.
        }
        finally
        {
            Process.Dispose();
            _launchLock.Release();
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
