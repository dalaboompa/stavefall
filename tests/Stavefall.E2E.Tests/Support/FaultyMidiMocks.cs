using System.Diagnostics;
using Stavefall.Core.Midi;

namespace Stavefall.E2E.Tests.Support;

internal sealed record FaultyDeviceIdentity(
    int DeviceIndex,
    string Name,
    ushort ManufacturerId = 0,
    ushort ProductId = 0,
    uint DriverVersion = 0,
    int DuplicateOrdinal = 0)
{
    public MidiDeviceInfo ToMidiDeviceInfo()
        => new(
            DeviceIndex,
            Name,
            MidiDeviceInfo.MatchesRolandOrFp10(Name),
            ManufacturerId,
            ProductId,
            DriverVersion,
            DuplicateOrdinal);
}

internal static class FaultyMidiMocks
{
    public static (FaultyDeviceIdentity First, FaultyDeviceIdentity Second) CreateIdenticalNamePair(
        string name = "USB MIDI Interface",
        int firstIndex = 0,
        int secondIndex = 1,
        ushort manufacturerId = 0x0582,
        ushort firstProductId = 0x0101,
        ushort secondProductId = 0x0102,
        uint driverVersion = 0x0100)
    {
        var first = new FaultyDeviceIdentity(firstIndex, name, manufacturerId, firstProductId, driverVersion, 0);
        var second = new FaultyDeviceIdentity(secondIndex, name, manufacturerId, secondProductId, driverVersion, 0);
        return (first, second);
    }

    public static (MidiDeviceInfo FirstInfo, MidiDeviceInfo SecondInfo) CreateIdenticalNameDeviceInfos(
        string name = "USB MIDI Interface",
        int firstIndex = 0,
        int secondIndex = 1,
        ushort manufacturerId = 0x0582,
        ushort firstProductId = 0x0101,
        ushort secondProductId = 0x0102,
        uint driverVersion = 0x0100)
    {
        (FaultyDeviceIdentity first, FaultyDeviceIdentity second) = CreateIdenticalNamePair(
            name,
            firstIndex,
            secondIndex,
            manufacturerId,
            firstProductId,
            secondProductId,
            driverVersion);
        return (first.ToMidiDeviceInfo(), second.ToMidiDeviceInfo());
    }

    public static (MidiDeviceInfo FirstInfo, MidiDeviceInfo SecondInfo) CreateIdenticalHardwareDuplicatePair(
        string name = "USB MIDI Interface",
        int firstIndex = 0,
        int secondIndex = 1,
        ushort manufacturerId = 0x0582,
        ushort productId = 0x0101,
        uint driverVersion = 0x0100)
    {
        var first = new MidiDeviceInfo(
            firstIndex,
            name,
            MidiDeviceInfo.MatchesRolandOrFp10(name),
            manufacturerId,
            productId,
            driverVersion,
            DuplicateOrdinal: 0);
        var second = new MidiDeviceInfo(
            secondIndex,
            name,
            MidiDeviceInfo.MatchesRolandOrFp10(name),
            manufacturerId,
            productId,
            driverVersion,
            DuplicateOrdinal: 1);
        return (first, second);
    }

    public static MidiDeviceInfo CreateRolandFp10Info(
        int deviceIndex = 0,
        string name = "Roland Digital Piano",
        ushort manufacturerId = 0x0041,
        ushort productId = 0x0168,
        uint driverVersion = 0x0100,
        int duplicateOrdinal = 0)
        => new(
            deviceIndex,
            name,
            MidiDeviceInfo.MatchesRolandOrFp10(name),
            manufacturerId,
            productId,
            driverVersion,
            duplicateOrdinal);
}

internal sealed class SlowFaultyMidiInput : IMidiInput
{
    private const double EmissionDrainTimeoutMs = 250.0;

    private readonly object _sync = new();
    private readonly Dictionary<string, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByIndex = [];
    private readonly List<int> _openedDeviceIndices = [];

    private List<MidiDeviceInfo> _devices = [];
    private List<FaultyDeviceIdentity> _identities = [];
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private bool _disposed;
    private int _getDevicesCount;
    private int _openCount;
    private int _closeCount;
    private int _activeOpenHandleCount;
    private int _peakActiveOpenHandleCount;
    private int _inFlightOpenCalls;
    private int _peakConcurrentOpenCalls;
    private int _concurrentOpenOverlapCount;
    private int _mimCloseCount;
    private int _mimErrorCount;
    private int _blockedEmissionCount;
    private int _inFlightEmissions;

    public event Action<MidiInputEvent>? MessageReceived;
    public event Action<MidiConnectionState, string?>? StateChanged;

    public TimeSpan GetDevicesDelay
    {
        get; set;
    }
    public TimeSpan OpenDelay
    {
        get; set;
    }
    public TimeSpan CloseDelay
    {
        get; set;
    }
    public ManualResetEventSlim? GetDevicesGate
    {
        get; set;
    }
    public ManualResetEventSlim? OpenGate
    {
        get; set;
    }
    public Action? OnBeforeGetDevices
    {
        get; set;
    }
    public Action? OnBeforeOpen
    {
        get; set;
    }
    public bool DropEmissionsWhenClosed { get; set; } = true;

    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
                return _currentDevice;
        }
    }

    public int GetDevicesCount
    {
        get
        {
            lock (_sync)
                return _getDevicesCount;
        }
    }

    public int OpenCount
    {
        get
        {
            lock (_sync)
                return _openCount;
        }
    }

    public int CloseCount
    {
        get
        {
            lock (_sync)
                return _closeCount;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_sync)
                return _disposed;
        }
    }

    public int ActiveOpenHandleCount
    {
        get
        {
            lock (_sync)
                return _activeOpenHandleCount;
        }
    }

    public int PeakActiveOpenHandleCount
    {
        get
        {
            lock (_sync)
                return _peakActiveOpenHandleCount;
        }
    }

    public int PeakConcurrentOpenCalls => Volatile.Read(ref _peakConcurrentOpenCalls);

    public int ConcurrentOpenOverlapCount => Volatile.Read(ref _concurrentOpenOverlapCount);

    public int MimCloseCount
    {
        get
        {
            lock (_sync)
                return _mimCloseCount;
        }
    }

    public int MimErrorCount
    {
        get
        {
            lock (_sync)
                return _mimErrorCount;
        }
    }

    public int BlockedEmissionCount
    {
        get
        {
            lock (_sync)
                return _blockedEmissionCount;
        }
    }

    public IReadOnlyList<int> OpenedDeviceIndices
    {
        get
        {
            lock (_sync)
                return [.. _openedDeviceIndices];
        }
    }

    public IReadOnlyList<FaultyDeviceIdentity> DeviceIdentities
    {
        get
        {
            lock (_sync)
                return [.. _identities];
        }
    }

    public void SetDevices(params string[] deviceNames)
    {
        var infos = new List<MidiDeviceInfo>(deviceNames.Length);
        var identities = new List<FaultyDeviceIdentity>(deviceNames.Length);
        var seenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < deviceNames.Length; i++)
        {
            string name = deviceNames[i];
            int ordinal = seenCounts.TryGetValue(name, out int existing) ? existing : 0;
            seenCounts[name] = ordinal + 1;

            var identity = new FaultyDeviceIdentity(i, name, DuplicateOrdinal: ordinal);
            identities.Add(identity);
            infos.Add(identity.ToMidiDeviceInfo());
        }

        lock (_sync)
        {
            _devices = infos;
            _identities = identities;
        }
    }

    public void SetDeviceInfos(params MidiDeviceInfo[] devices)
    {
        var identities = new List<FaultyDeviceIdentity>(devices.Length);
        foreach (MidiDeviceInfo d in devices)
        {
            identities.Add(new FaultyDeviceIdentity(
                d.DeviceIndex,
                d.Name,
                d.ManufacturerId,
                d.ProductId,
                d.DriverVersion,
                d.DuplicateOrdinal));
        }

        lock (_sync)
        {
            _devices = [.. devices];
            _identities = identities;
        }
    }

    public void SetDeviceIdentities(params FaultyDeviceIdentity[] identities)
    {
        var infos = new List<MidiDeviceInfo>(identities.Length);
        foreach (FaultyDeviceIdentity id in identities)
        {
            infos.Add(id.ToMidiDeviceInfo());
        }

        lock (_sync)
        {
            _identities = [.. identities];
            _devices = infos;
        }
    }

    public void ShiftDevices(params MidiDeviceInfo[] updatedDevices) => SetDeviceInfos(updatedDevices);

    public void SetOpenFailure(string deviceName, MidiConnectionState failureState, string? errorMessage = null)
    {
        if (failureState is not (MidiConnectionState.PortBusy or MidiConnectionState.Error))
        {
            throw new ArgumentOutOfRangeException(nameof(failureState), "Failure state must be PortBusy or Error.");
        }

        lock (_sync)
        {
            _openFailuresByName[deviceName] = (failureState, errorMessage);
        }
    }

    public void SetOpenFailureByIndex(int deviceIndex, MidiConnectionState failureState, string? errorMessage = null)
    {
        if (failureState is not (MidiConnectionState.PortBusy or MidiConnectionState.Error))
        {
            throw new ArgumentOutOfRangeException(nameof(failureState), "Failure state must be PortBusy or Error.");
        }

        lock (_sync)
        {
            _openFailuresByIndex[deviceIndex] = (failureState, errorMessage);
        }
    }

    public void ClearOpenFailures()
    {
        lock (_sync)
        {
            _openFailuresByName.Clear();
            _openFailuresByIndex.Clear();
        }
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        OnBeforeGetDevices?.Invoke();
        GetDevicesGate?.Wait();
        TimeSpan delay = GetDevicesDelay;
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }

        lock (_sync)
        {
            _getDevicesCount++;
            return [.. _devices];
        }
    }

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        int concurrent = Interlocked.Increment(ref _inFlightOpenCalls);
        if (concurrent > 1)
        {
            Interlocked.Increment(ref _concurrentOpenOverlapCount);
        }

        UpdatePeakConcurrent(concurrent);

        try
        {
            OnBeforeOpen?.Invoke();
            OpenGate?.Wait();
            TimeSpan delay = OpenDelay;
            if (delay > TimeSpan.Zero)
            {
                Thread.Sleep(delay);
            }

            MidiConnectionState nextState;
            string? statusMessage;

            lock (_sync)
            {
                _openCount++;

                if (_disposed)
                {
                    _state = MidiConnectionState.Error;
                    _currentDevice = null;
                    errorMessage = "SlowFaultyMidiInput has been disposed.";
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else
                {
                    MidiDeviceInfo? target = _devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
                    if (target is null)
                    {
                        _state = MidiConnectionState.Error;
                        _currentDevice = null;
                        errorMessage = $"MIDI input device index {deviceIndex} was not found.";
                        nextState = _state;
                        statusMessage = errorMessage;
                    }
                    else if (_openFailuresByIndex.TryGetValue(deviceIndex, out var indexFailure))
                    {
                        _state = indexFailure.State;
                        _currentDevice = target;
                        errorMessage = indexFailure.ErrorMessage ?? FormatFailureMessage(target.Name, indexFailure.State);
                        nextState = _state;
                        statusMessage = errorMessage;
                    }
                    else if (_openFailuresByName.TryGetValue(target.Name, out var nameFailure))
                    {
                        _state = nameFailure.State;
                        _currentDevice = target;
                        errorMessage = nameFailure.ErrorMessage ?? FormatFailureMessage(target.Name, nameFailure.State);
                        nextState = _state;
                        statusMessage = errorMessage;
                    }
                    else
                    {
                        _currentDevice = target;
                        _state = MidiConnectionState.Connected;
                        _openedDeviceIndices.Add(deviceIndex);
                        _activeOpenHandleCount++;
                        if (_activeOpenHandleCount > _peakActiveOpenHandleCount)
                        {
                            _peakActiveOpenHandleCount = _activeOpenHandleCount;
                        }

                        errorMessage = null;
                        nextState = _state;
                        statusMessage = null;
                    }
                }
            }

            StateChanged?.Invoke(nextState, statusMessage);
            return nextState == MidiConnectionState.Connected;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightOpenCalls);
        }
    }

    public void EmitEvent(MidiInputEvent midiEvent, bool forceWhileClosed = false)
    {
        Action<MidiInputEvent>? handler;
        lock (_sync)
        {
            if (!forceWhileClosed && DropEmissionsWhenClosed && (_disposed || _state != MidiConnectionState.Connected))
            {
                _blockedEmissionCount++;
                return;
            }

            handler = MessageReceived;
            if (handler is null)
            {
                return;
            }

            Interlocked.Increment(ref _inFlightEmissions);
        }

        try
        {
            handler.Invoke(midiEvent);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightEmissions);
        }
    }

    public bool EmitRawMessage(long timestampTicks, uint rawMessage, bool forceWhileClosed = false)
    {
        if (!MidiInputEvent.TryFromRawMessage(timestampTicks, rawMessage, out MidiInputEvent parsed))
        {
            return false;
        }

        EmitEvent(parsed, forceWhileClosed);
        return true;
    }

    public void EmitNoteOn(long timestampTicks, int note, int velocity = 90, int channel = 0)
    {
        byte status = (byte)(0x90 | (channel & 0x0F));
        byte d1 = (byte)(note & 0x7F);
        byte d2 = (byte)(velocity & 0x7F);
        MidiEventKind kind = d2 == 0 ? MidiEventKind.NoteOff : MidiEventKind.NoteOn;
        EmitEvent(new MidiInputEvent(timestampTicks, status, d1, d2, kind));
    }

    public void EmitNoteOff(long timestampTicks, int note, int channel = 0, int velocity = 0)
    {
        byte status = (byte)(0x80 | (channel & 0x0F));
        byte d1 = (byte)(note & 0x7F);
        byte d2 = (byte)(velocity & 0x7F);
        EmitEvent(new MidiInputEvent(timestampTicks, status, d1, d2, MidiEventKind.NoteOff));
    }

    public void EmitControlChange(long timestampTicks, int controller, int value, int channel = 0)
    {
        byte status = (byte)(0xB0 | (channel & 0x0F));
        byte d1 = (byte)(controller & 0x7F);
        byte d2 = (byte)(value & 0x7F);
        MidiEventKind kind = d1 == 64 ? MidiEventKind.Sustain : MidiEventKind.ControlChange;
        EmitEvent(new MidiInputEvent(timestampTicks, status, d1, d2, kind));
    }

    public void EmitSustain(long timestampTicks, int value, int channel = 0)
        => EmitControlChange(timestampTicks, 64, value, channel);

    public void EmitMultiChannelNoteOn(long timestampTicks, int note, int velocity = 90, params int[] channels)
    {
        foreach (int ch in channels)
        {
            EmitNoteOn(timestampTicks, note, velocity, ch);
        }
    }

    public void EmitMultiChannelNoteOff(long timestampTicks, int note, params int[] channels)
    {
        foreach (int ch in channels)
        {
            EmitNoteOff(timestampTicks, note, ch);
        }
    }

    public void EmitMultiChannelControlChange(long timestampTicks, int controller, int value, params int[] channels)
    {
        foreach (int ch in channels)
        {
            EmitControlChange(timestampTicks, controller, value, ch);
        }
    }

    public void SimulateMimClose(
        string? message = "WinMM MIM_CLOSE: MIDI input device removed.",
        bool raiseOffThread = false)
    {
        lock (_sync)
        {
            _mimCloseCount++;
            _currentDevice = null;
            _state = MidiConnectionState.Disconnected;
            if (_activeOpenHandleCount > 0)
            {
                _activeOpenHandleCount--;
            }
        }

        WaitForInFlightEmissions();
        RaiseStateChanged(MidiConnectionState.Disconnected, message, raiseOffThread);
    }

    public void SimulateMimError(
        string? message = "WinMM MIM_ERROR: MIDI input device error.",
        bool raiseOffThread = false)
    {
        lock (_sync)
        {
            _mimErrorCount++;
            _currentDevice = null;
            _state = MidiConnectionState.Error;
            if (_activeOpenHandleCount > 0)
            {
                _activeOpenHandleCount--;
            }
        }

        WaitForInFlightEmissions();
        RaiseStateChanged(MidiConnectionState.Error, message, raiseOffThread);
    }

    public void SimulateDisconnect(
        MidiConnectionState state = MidiConnectionState.Disconnected,
        string? message = null)
    {
        lock (_sync)
        {
            _currentDevice = null;
            _state = state;
            if (_activeOpenHandleCount > 0)
            {
                _activeOpenHandleCount--;
            }
        }

        WaitForInFlightEmissions();
        StateChanged?.Invoke(state, message);
    }

    public void Close()
    {
        TimeSpan delay = CloseDelay;
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }

        bool shouldNotify = false;
        lock (_sync)
        {
            _closeCount++;
            if (_activeOpenHandleCount > 0)
            {
                _activeOpenHandleCount--;
            }

            if (_state != MidiConnectionState.Disconnected || _currentDevice is not null)
            {
                _state = MidiConnectionState.Disconnected;
                _currentDevice = null;
                shouldNotify = true;
            }
        }

        WaitForInFlightEmissions();
        if (shouldNotify)
        {
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Close();
    }

    private void WaitForInFlightEmissions()
    {
        if (Volatile.Read(ref _inFlightEmissions) <= 0)
        {
            return;
        }

        long startTicks = Stopwatch.GetTimestamp();
        long timeoutTicks = (long)(Stopwatch.Frequency * (EmissionDrainTimeoutMs / 1000.0));
        var spin = default(SpinWait);
        while (Volatile.Read(ref _inFlightEmissions) > 0 && Stopwatch.GetTimestamp() - startTicks < timeoutTicks)
        {
            spin.SpinOnce();
        }
    }

    private void RaiseStateChanged(MidiConnectionState state, string? message, bool raiseOffThread)
    {
        Action<MidiConnectionState, string?>? handler = StateChanged;
        if (handler is null)
        {
            return;
        }

        if (raiseOffThread)
        {
            ThreadPool.QueueUserWorkItem(_ => handler.Invoke(state, message));
        }
        else
        {
            handler.Invoke(state, message);
        }
    }

    private void UpdatePeakConcurrent(int candidate)
    {
        while (true)
        {
            int current = Volatile.Read(ref _peakConcurrentOpenCalls);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _peakConcurrentOpenCalls, candidate, current) == current)
            {
                return;
            }
        }
    }

    private static string FormatFailureMessage(string deviceName, MidiConnectionState state)
        => state == MidiConnectionState.PortBusy
            ? $"MIDI input device '{deviceName}' is already in use by another application."
            : $"Failed to open MIDI input device '{deviceName}'.";
}

internal sealed class FaultyMidiOutput : IMidiOutput
{
    public readonly record struct RecordedNoteOn(int Channel, int Note, int Velocity);
    public readonly record struct RecordedNoteOff(int Channel, int Note);
    public readonly record struct RecordedControlChange(int Channel, int Controller, int Value);
    public readonly record struct FailedSendRecord(string Operation, int Channel, int Data1, int Data2, uint MmResult);
    public readonly record struct AllNotesOffSnapshot(int CallIndex, int[] TargetedChannels, int ShortMessageCount);

    public const string GsWavetableSynthName = "Microsoft GS Wavetable Synth";

    private readonly object _sync = new();
    private readonly Dictionary<string, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (MidiConnectionState State, string? ErrorMessage)> _openFailuresByIndex = [];

    private readonly List<RecordedNoteOn> _noteOns = [];
    private readonly List<RecordedNoteOff> _noteOffs = [];
    private readonly List<RecordedControlChange> _controlChanges = [];
    private readonly List<FailedSendRecord> _failedSends = [];
    private readonly List<AllNotesOffSnapshot> _allNotesOffSnapshots = [];
    private readonly HashSet<int> _channelsReceivingCc123 = [];
    private readonly HashSet<int> _channelsReceivingCc120 = [];
    private readonly HashSet<int> _channelsReceivingCc64 = [];
    private readonly int[] _activeNotesByChannel = new int[16];
    private readonly bool[] _sustainByChannel = new bool[16];

    private List<MidiDeviceInfo> _devices = [];
    private List<FaultyDeviceIdentity> _identities = [];
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private string? _lastErrorMessage;
    private bool _disposed;
    private int _getDevicesCount;
    private int _openCount;
    private int _closeCount;
    private int _allNotesOffCount;
    private int _failedSendCount;
    private long _totalSendCalls;

    private bool _sendFailureArmed;
    private uint _armedMmResult;
    private MidiConnectionState _armedStateOnFailure = MidiConnectionState.Disconnected;
    private string? _armedErrorMessage;
    private int _armedAfterSuccessCount;
    private int _successCountSinceArmed;

    public event Action<MidiConnectionState, string?>? StateChanged;

    public TimeSpan GetDevicesDelay
    {
        get; set;
    }
    public TimeSpan OpenDelay
    {
        get; set;
    }
    public TimeSpan CloseDelay
    {
        get; set;
    }
    public TimeSpan SendMessageDelay
    {
        get; set;
    }
    public TimeSpan SendAllNotesOffPerChannelDelay
    {
        get; set;
    }
    public ManualResetEventSlim? GetDevicesGate
    {
        get; set;
    }
    public ManualResetEventSlim? OpenGate
    {
        get; set;
    }
    public bool EmitPanicControlChangesOnSendAllNotesOff
    {
        get; set;
    }
    public bool PanicAll16Channels
    {
        get; set;
    }

    public MidiConnectionState State
    {
        get
        {
            lock (_sync)
                return _state;
        }
    }

    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_sync)
                return _currentDevice;
        }
    }

    public int GetDevicesCount
    {
        get
        {
            lock (_sync)
                return _getDevicesCount;
        }
    }

    public int OpenCount
    {
        get
        {
            lock (_sync)
                return _openCount;
        }
    }

    public int CloseCount
    {
        get
        {
            lock (_sync)
                return _closeCount;
        }
    }

    public int AllNotesOffCount
    {
        get
        {
            lock (_sync)
                return _allNotesOffCount;
        }
    }

    public int FailedSendCount
    {
        get
        {
            lock (_sync)
                return _failedSendCount;
        }
    }

    public int NoteOnCount
    {
        get
        {
            lock (_sync)
                return _noteOns.Count;
        }
    }

    public int NoteOffCount
    {
        get
        {
            lock (_sync)
                return _noteOffs.Count;
        }
    }

    public int ControlChangeCount
    {
        get
        {
            lock (_sync)
                return _controlChanges.Count;
        }
    }

    public long TotalSendCalls
    {
        get
        {
            lock (_sync)
                return _totalSendCalls;
        }
    }

    public uint? LastFailedMmResult
    {
        get
        {
            lock (_sync)
                return _failedSends.Count > 0 ? _failedSends[^1].MmResult : null;
        }
    }

    public string? LastErrorMessage
    {
        get
        {
            lock (_sync)
                return _lastErrorMessage;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_sync)
                return _disposed;
        }
    }

    public IReadOnlyList<RecordedNoteOn> NoteOns
    {
        get
        {
            lock (_sync)
                return [.. _noteOns];
        }
    }

    public IReadOnlyList<RecordedNoteOff> NoteOffs
    {
        get
        {
            lock (_sync)
                return [.. _noteOffs];
        }
    }

    public IReadOnlyList<RecordedControlChange> ControlChanges
    {
        get
        {
            lock (_sync)
                return [.. _controlChanges];
        }
    }

    public IReadOnlyList<FailedSendRecord> FailedSends
    {
        get
        {
            lock (_sync)
                return [.. _failedSends];
        }
    }

    public IReadOnlyList<AllNotesOffSnapshot> AllNotesOffSnapshots
    {
        get
        {
            lock (_sync)
                return [.. _allNotesOffSnapshots];
        }
    }

    public IReadOnlyList<int> ChannelsReceivingCc123
    {
        get
        {
            lock (_sync)
                return _channelsReceivingCc123.OrderBy(c => c).ToArray();
        }
    }

    public IReadOnlyList<int> ChannelsReceivingCc120
    {
        get
        {
            lock (_sync)
                return _channelsReceivingCc120.OrderBy(c => c).ToArray();
        }
    }

    public IReadOnlyList<int> ChannelsReceivingCc64
    {
        get
        {
            lock (_sync)
                return _channelsReceivingCc64.OrderBy(c => c).ToArray();
        }
    }

    public IReadOnlyList<int> DirtyChannelsSnapshot
    {
        get
        {
            lock (_sync)
            {
                return GetDirtyChannelsLocked();
            }
        }
    }

    public IReadOnlyList<FaultyDeviceIdentity> DeviceIdentities
    {
        get
        {
            lock (_sync)
                return [.. _identities];
        }
    }

    public void SetDevices(params string[] deviceNames)
    {
        var infos = new List<MidiDeviceInfo>(deviceNames.Length);
        var identities = new List<FaultyDeviceIdentity>(deviceNames.Length);
        var seenCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < deviceNames.Length; i++)
        {
            string name = deviceNames[i];
            int ordinal = seenCounts.TryGetValue(name, out int existing) ? existing : 0;
            seenCounts[name] = ordinal + 1;

            var identity = new FaultyDeviceIdentity(i, name, DuplicateOrdinal: ordinal);
            identities.Add(identity);
            infos.Add(identity.ToMidiDeviceInfo());
        }

        lock (_sync)
        {
            _devices = infos;
            _identities = identities;
        }
    }

    public void SetDeviceInfos(params MidiDeviceInfo[] devices)
    {
        var identities = new List<FaultyDeviceIdentity>(devices.Length);
        foreach (MidiDeviceInfo d in devices)
        {
            identities.Add(new FaultyDeviceIdentity(
                d.DeviceIndex,
                d.Name,
                d.ManufacturerId,
                d.ProductId,
                d.DriverVersion,
                d.DuplicateOrdinal));
        }

        lock (_sync)
        {
            _devices = [.. devices];
            _identities = identities;
        }
    }

    public void SetDeviceIdentities(params FaultyDeviceIdentity[] identities)
    {
        var infos = new List<MidiDeviceInfo>(identities.Length);
        foreach (FaultyDeviceIdentity id in identities)
        {
            infos.Add(id.ToMidiDeviceInfo());
        }

        lock (_sync)
        {
            _identities = [.. identities];
            _devices = infos;
        }
    }

    public void SetStandardDevices(bool includeFp10 = true, bool includeGeneric = true, bool includeGsSynth = true)
    {
        var names = new List<string>();
        if (includeGeneric)
        {
            names.Add("Generic USB MIDI Out");
        }

        if (includeFp10)
        {
            names.Add("Roland FP-10");
        }

        if (includeGsSynth)
        {
            names.Add(GsWavetableSynthName);
        }

        SetDevices([.. names]);
    }

    public void SetOpenFailure(string deviceName, MidiConnectionState failureState, string? errorMessage = null)
    {
        if (failureState is not (MidiConnectionState.PortBusy or MidiConnectionState.Error))
        {
            throw new ArgumentOutOfRangeException(nameof(failureState), "Failure state must be PortBusy or Error.");
        }

        lock (_sync)
        {
            _openFailuresByName[deviceName] = (failureState, errorMessage);
        }
    }

    public void SetOpenFailureByIndex(int deviceIndex, MidiConnectionState failureState, string? errorMessage = null)
    {
        if (failureState is not (MidiConnectionState.PortBusy or MidiConnectionState.Error))
        {
            throw new ArgumentOutOfRangeException(nameof(failureState), "Failure state must be PortBusy or Error.");
        }

        lock (_sync)
        {
            _openFailuresByIndex[deviceIndex] = (failureState, errorMessage);
        }
    }

    public void ClearOpenFailures()
    {
        lock (_sync)
        {
            _openFailuresByName.Clear();
            _openFailuresByIndex.Clear();
        }
    }

    public void ArmSendFailure(
        uint mmResult = 6 /* MMSYSERR_NODRIVER */,
        MidiConnectionState stateOnFailure = MidiConnectionState.Disconnected,
        string? errorMessage = null,
        int afterSuccessCount = 0)
    {
        lock (_sync)
        {
            _sendFailureArmed = true;
            _armedMmResult = mmResult;
            _armedStateOnFailure = stateOnFailure;
            _armedErrorMessage = errorMessage;
            _armedAfterSuccessCount = Math.Max(0, afterSuccessCount);
            _successCountSinceArmed = 0;
        }
    }

    public void ClearSendFailure()
    {
        lock (_sync)
        {
            _sendFailureArmed = false;
            _armedErrorMessage = null;
            _successCountSinceArmed = 0;
        }
    }

    public void ClearRecorded()
    {
        lock (_sync)
        {
            _noteOns.Clear();
            _noteOffs.Clear();
            _controlChanges.Clear();
            _failedSends.Clear();
            _allNotesOffSnapshots.Clear();
            _channelsReceivingCc123.Clear();
            _channelsReceivingCc120.Clear();
            _channelsReceivingCc64.Clear();
            Array.Clear(_activeNotesByChannel);
            Array.Clear(_sustainByChannel);
            _allNotesOffCount = 0;
            _failedSendCount = 0;
            _totalSendCalls = 0;
        }
    }

    public IReadOnlyList<MidiDeviceInfo> GetDevices()
    {
        GetDevicesGate?.Wait();
        TimeSpan delay = GetDevicesDelay;
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }

        lock (_sync)
        {
            _getDevicesCount++;
            return [.. _devices];
        }
    }

    public bool Open(int deviceIndex, out string? errorMessage)
    {
        OpenGate?.Wait();
        TimeSpan delay = OpenDelay;
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }

        MidiConnectionState nextState;
        string? statusMessage;

        lock (_sync)
        {
            _openCount++;

            if (_disposed)
            {
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                errorMessage = "FaultyMidiOutput has been disposed.";
                nextState = _state;
                statusMessage = errorMessage;
            }
            else
            {
                MidiDeviceInfo? target = _devices.FirstOrDefault(d => d.DeviceIndex == deviceIndex);
                if (target is null)
                {
                    _state = MidiConnectionState.Error;
                    _currentDevice = null;
                    errorMessage = $"MIDI output device index {deviceIndex} was not found.";
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else if (_openFailuresByIndex.TryGetValue(deviceIndex, out var indexFailure))
                {
                    _state = indexFailure.State;
                    _currentDevice = target;
                    errorMessage = indexFailure.ErrorMessage ?? FormatFailureMessage(target.Name, indexFailure.State);
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else if (_openFailuresByName.TryGetValue(target.Name, out var nameFailure))
                {
                    _state = nameFailure.State;
                    _currentDevice = target;
                    errorMessage = nameFailure.ErrorMessage ?? FormatFailureMessage(target.Name, nameFailure.State);
                    nextState = _state;
                    statusMessage = errorMessage;
                }
                else
                {
                    _currentDevice = target;
                    _state = MidiConnectionState.Connected;
                    errorMessage = null;
                    nextState = _state;
                    statusMessage = null;
                }
            }
        }

        StateChanged?.Invoke(nextState, statusMessage);
        return nextState == MidiConnectionState.Connected;
    }

    public void SendNoteOn(int channel, int note, int velocity)
    {
        SleepOutsideLock(SendMessageDelay);

        int clampedChannel = Math.Clamp(channel, 0, 15);
        int clampedNote = Math.Clamp(note, 0, 127);
        int clampedVelocity = Math.Clamp(velocity, 0, 127);

        MidiConnectionState? failureState = null;
        string? failureMessage = null;

        lock (_sync)
        {
            _totalSendCalls++;
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            if (TryTriggerArmedSendFailureLocked(
                nameof(SendNoteOn),
                clampedChannel,
                clampedNote,
                clampedVelocity,
                out failureState,
                out failureMessage))
            {
                _lastErrorMessage = failureMessage;
            }
            else
            {
                _noteOns.Add(new RecordedNoteOn(clampedChannel, clampedNote, clampedVelocity));
                if (clampedVelocity > 0)
                {
                    _activeNotesByChannel[clampedChannel]++;
                }
                else if (_activeNotesByChannel[clampedChannel] > 0)
                {
                    _activeNotesByChannel[clampedChannel]--;
                }
            }
        }

        if (failureState.HasValue)
        {
            StateChanged?.Invoke(failureState.Value, failureMessage);
        }
    }

    public void SendNoteOff(int channel, int note)
    {
        SleepOutsideLock(SendMessageDelay);

        int clampedChannel = Math.Clamp(channel, 0, 15);
        int clampedNote = Math.Clamp(note, 0, 127);

        MidiConnectionState? failureState = null;
        string? failureMessage = null;

        lock (_sync)
        {
            _totalSendCalls++;
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            if (TryTriggerArmedSendFailureLocked(
                nameof(SendNoteOff),
                clampedChannel,
                clampedNote,
                0,
                out failureState,
                out failureMessage))
            {
                _lastErrorMessage = failureMessage;
            }
            else
            {
                _noteOffs.Add(new RecordedNoteOff(clampedChannel, clampedNote));
                if (_activeNotesByChannel[clampedChannel] > 0)
                {
                    _activeNotesByChannel[clampedChannel]--;
                }
            }
        }

        if (failureState.HasValue)
        {
            StateChanged?.Invoke(failureState.Value, failureMessage);
        }
    }

    public void SendControlChange(int channel, int controller, int value)
    {
        SleepOutsideLock(SendMessageDelay);

        int clampedChannel = Math.Clamp(channel, 0, 15);
        int clampedController = Math.Clamp(controller, 0, 127);
        int clampedValue = Math.Clamp(value, 0, 127);

        MidiConnectionState? failureState = null;
        string? failureMessage = null;

        lock (_sync)
        {
            _totalSendCalls++;
            if (_disposed || _state != MidiConnectionState.Connected)
            {
                return;
            }

            if (TryTriggerArmedSendFailureLocked(
                nameof(SendControlChange),
                clampedChannel,
                clampedController,
                clampedValue,
                out failureState,
                out failureMessage))
            {
                _lastErrorMessage = failureMessage;
            }
            else
            {
                _controlChanges.Add(new RecordedControlChange(clampedChannel, clampedController, clampedValue));
                RecordCcChannelLocked(clampedChannel, clampedController, clampedValue);
            }
        }

        if (failureState.HasValue)
        {
            StateChanged?.Invoke(failureState.Value, failureMessage);
        }
    }

    public void SendAllNotesOff()
    {
        int[] targetChannels;
        lock (_sync)
        {
            targetChannels = PanicAll16Channels
                ? Enumerable.Range(0, 16).ToArray()
                : GetDirtyChannelsLocked();
        }

        TimeSpan perChannelDelay = SendAllNotesOffPerChannelDelay;
        if (perChannelDelay > TimeSpan.Zero && targetChannels.Length > 0)
        {
            Thread.Sleep(TimeSpan.FromTicks(perChannelDelay.Ticks * targetChannels.Length));
        }

        MidiConnectionState? failureState = null;
        string? failureMessage = null;

        lock (_sync)
        {
            _totalSendCalls++;
            _allNotesOffCount++;

            if (!_disposed && _state == MidiConnectionState.Connected &&
                TryTriggerArmedSendFailureLocked(
                    nameof(SendAllNotesOff),
                    targetChannels.Length > 0 ? targetChannels[0] : 0,
                    123,
                    0,
                    out failureState,
                    out failureMessage))
            {
                _lastErrorMessage = failureMessage;
            }
            else
            {
                int shortMessageCount = 0;
                if (EmitPanicControlChangesOnSendAllNotesOff)
                {
                    foreach (int ch in targetChannels)
                    {
                        _channelsReceivingCc64.Add(ch);
                        _channelsReceivingCc123.Add(ch);
                        _channelsReceivingCc120.Add(ch);
                        shortMessageCount += 3;
                    }
                }

                _allNotesOffSnapshots.Add(new AllNotesOffSnapshot(
                    CallIndex: _allNotesOffCount,
                    TargetedChannels: targetChannels,
                    ShortMessageCount: shortMessageCount));

                Array.Clear(_activeNotesByChannel);
                Array.Clear(_sustainByChannel);
            }
        }

        if (failureState.HasValue)
        {
            StateChanged?.Invoke(failureState.Value, failureMessage);
        }
    }

    public void Close()
    {
        SleepOutsideLock(CloseDelay);

        bool shouldNotify = false;
        lock (_sync)
        {
            _closeCount++;
            if (_state != MidiConnectionState.Disconnected || _currentDevice is not null)
            {
                _state = MidiConnectionState.Disconnected;
                _currentDevice = null;
                shouldNotify = true;
            }

            Array.Clear(_activeNotesByChannel);
            Array.Clear(_sustainByChannel);
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Close();
    }

    private bool TryTriggerArmedSendFailureLocked(
        string operation,
        int channel,
        int data1,
        int data2,
        out MidiConnectionState? failureState,
        out string? failureMessage)
    {
        if (!_sendFailureArmed)
        {
            failureState = null;
            failureMessage = null;
            return false;
        }

        if (_successCountSinceArmed < _armedAfterSuccessCount)
        {
            _successCountSinceArmed++;
            failureState = null;
            failureMessage = null;
            return false;
        }

        _sendFailureArmed = false;
        _failedSendCount++;
        _failedSends.Add(new FailedSendRecord(operation, channel, data1, data2, _armedMmResult));

        _state = _armedStateOnFailure;
        _currentDevice = null;
        failureState = _armedStateOnFailure;
        failureMessage = _armedErrorMessage ?? $"WinMM midiOutShortMsg failed (MMRESULT={_armedMmResult}).";
        return true;
    }

    private void RecordCcChannelLocked(int channel, int controller, int value)
    {
        switch (controller)
        {
            case 64:
                _channelsReceivingCc64.Add(channel);
                _sustainByChannel[channel] = value >= 64;
                break;
            case 120:
                _channelsReceivingCc120.Add(channel);
                _activeNotesByChannel[channel] = 0;
                break;
            case 123:
                _channelsReceivingCc123.Add(channel);
                _activeNotesByChannel[channel] = 0;
                break;
        }
    }

    private int[] GetDirtyChannelsLocked()
    {
        var dirty = new List<int>();
        for (int ch = 0; ch < 16; ch++)
        {
            if (_activeNotesByChannel[ch] > 0 || _sustainByChannel[ch])
            {
                dirty.Add(ch);
            }
        }

        return [.. dirty];
    }

    private static void SleepOutsideLock(TimeSpan delay)
    {
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }
    }

    private static string FormatFailureMessage(string deviceName, MidiConnectionState state)
        => state == MidiConnectionState.PortBusy
            ? $"MIDI output device '{deviceName}' is already in use by another application."
            : $"Failed to open MIDI output device '{deviceName}'.";
}
