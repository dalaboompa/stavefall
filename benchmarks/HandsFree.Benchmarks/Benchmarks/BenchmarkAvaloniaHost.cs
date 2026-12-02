using System.Diagnostics;
using HandsFree.Core.Midi;
using HandsFree.Core.Timing;

namespace HandsFree.Benchmarks.Benchmarks;

internal static class BenchmarkAvaloniaHost
{
    private static readonly Lock SetupLock = new();
    private static bool _initialized;

    internal static void EnsureSetup()
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        lock (SetupLock)
        {
            if (!_initialized)
            {
                global::HandsFree.App.Program.BuildAvaloniaApp().SetupWithoutStarting();
                Volatile.Write(ref _initialized, true);
            }
        }
    }
}

internal static class BenchmarkProcessEnv
{
    internal static void ApplyDotNetRootIfNeeded(ProcessStartInfo psi)
    {
        string? dotnetRoot = ResolveDotNet10Root();
        if (string.IsNullOrEmpty(dotnetRoot))
        {
            return;
        }

        if (!psi.Environment.TryGetValue("DOTNET_ROOT", out string? existingRoot) || !HasDotNet10Runtime(existingRoot))
        {
            psi.Environment["DOTNET_ROOT"] = dotnetRoot;
        }

        if (!Environment.Is64BitProcess)
        {
            psi.Environment["DOTNET_ROOT(x86)"] = dotnetRoot;
        }
        else if (psi.Environment.TryGetValue("DOTNET_ROOT_X64", out string? existingX64) && !HasDotNet10Runtime(existingX64))
        {
            psi.Environment["DOTNET_ROOT_X64"] = dotnetRoot;
        }
    }

    internal static void ApplyIsolatedDataAndExtractEnv(ProcessStartInfo psi, string dataDir, string extractDir)
    {
        psi.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extractDir;
        psi.Environment["HANDSFREE_DATA_DIR"] = dataDir;
        psi.Environment["LOCALAPPDATA"] = dataDir;
        psi.Environment["APPDATA"] = dataDir;
        ApplyDotNetRootIfNeeded(psi);
    }

    internal static string? ResolveDotNet10Root()
    {
        string? processPath = Environment.ProcessPath;
        string? processDir = !string.IsNullOrEmpty(processPath)
            && string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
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
}

internal sealed class BenchmarkPracticeClock : IPracticeClock
{
    private const long TicksPerMillisecond = 10_000L;
    private long _nowTicks = 1_000_000L;

    public long NowTicks => _nowTicks;

    public void AdvanceMs(double ms)
    {
        _nowTicks += (long)Math.Round(ms * TicksPerMillisecond);
    }

    public double TicksToMilliseconds(long deltaTicks)
        => (double)deltaTicks / TicksPerMillisecond;

    public long MillisecondsToTicks(double milliseconds)
        => (long)Math.Round(milliseconds * TicksPerMillisecond);
}

internal sealed class BenchmarkMidiInput : IMidiInput
{
    private readonly List<MidiDeviceInfo> _devices = [];
    private MidiDeviceInfo? _currentDevice;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;

    public event Action<MidiInputEvent>? MessageReceived;
    public event Action<MidiConnectionState, string?>? StateChanged;

    public MidiConnectionState State => _state;
    public MidiDeviceInfo? CurrentDevice => _currentDevice;

    public void SetDevices(params string[] names)
    {
        _devices.Clear();
        for (int i = 0; i < names.Length; i++)
        {
            _devices.Add(new MidiDeviceInfo(i, names[i], MidiDeviceInfo.MatchesRolandOrFp10(names[i])));
        }
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices() => _devices;

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (deviceIndex < 0 || deviceIndex >= _devices.Count)
        {
            errorMessage = "Invalid MIDI input device index.";
            return false;
        }

        _currentDevice = _devices[deviceIndex];
        _state = MidiConnectionState.Connected;
        errorMessage = null;
        StateChanged?.Invoke(_state, null);
        return true;
    }

    public void Close()
    {
        _currentDevice = null;
        _state = MidiConnectionState.Disconnected;
        StateChanged?.Invoke(_state, null);
    }

    public void EmitEvent(MidiInputEvent evt) => MessageReceived?.Invoke(evt);

    public void Dispose()
    {
    }
}

internal sealed class BenchmarkMidiOutput : IMidiOutput
{
    private readonly List<MidiDeviceInfo> _devices = [];
    private MidiDeviceInfo? _currentDevice;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;

    public MidiConnectionState State => _state;
    public MidiDeviceInfo? CurrentDevice => _currentDevice;

    public void SetDevices(params string[] names)
    {
        _devices.Clear();
        for (int i = 0; i < names.Length; i++)
        {
            _devices.Add(new MidiDeviceInfo(i, names[i], MidiDeviceInfo.MatchesRolandOrFp10(names[i])));
        }
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices() => _devices;

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (deviceIndex < 0 || deviceIndex >= _devices.Count)
        {
            errorMessage = "Invalid MIDI output device index.";
            return false;
        }

        _currentDevice = _devices[deviceIndex];
        _state = MidiConnectionState.Connected;
        errorMessage = null;
        return true;
    }

    public void SendNoteOn(int channel, int note, int velocity)
    {
    }

    public void SendNoteOff(int channel, int note)
    {
    }

    public void SendControlChange(int channel, int controller, int value)
    {
    }

    public void SendAllNotesOff()
    {
    }

    public void Close()
    {
        _currentDevice = null;
        _state = MidiConnectionState.Disconnected;
    }

    public void Dispose()
    {
    }
}
