using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Immutable, tear-free snapshot of <see cref="MidiDeviceManager"/> device lists and connection state.</summary>
public sealed record MidiDeviceStateSnapshot(
    IReadOnlyList<MidiDeviceInfo> InputDevices, IReadOnlyList<MidiDeviceInfo> OutputDevices,
    MidiConnectionState InputState, MidiConnectionState OutputState,
    MidiDeviceInfo? CurrentInputDevice, MidiDeviceInfo? CurrentOutputDevice,
    MidiOutputMode OutputMode, string StatusMessage, string? WarningMessage, bool HasPerformedInitialRefresh);

/// <summary>Coordinates MIDI input/output discovery, neutral device selection, output routing, port-busy reporting, and staged hotplug handling.</summary>
public sealed class MidiDeviceManager : IDisposable
{
    /// <summary>Default initial debounce delay used to coalesce bursts of OS device-change notifications.</summary>
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(250);
    /// <summary>Default staged USB hotplug retry delays (250 ms, 1000 ms, 2500 ms) from device-change notification.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultHotplugRetryDelays =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(1000), TimeSpan.FromMilliseconds(2500)];
    /// <summary>Default interval for optional background device-list polling.</summary>
    public static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromSeconds(2);

    private const string GsWavetableName = "Microsoft GS Wavetable Synth";
    private static readonly string[] VirtualPortTokens =
        ["loopback", "loopMIDI", "LoopBe", "MIDI Yoke", "Maple", "Microsoft GS Wavetable", "GS Wavetable", "VirtualMIDISynth"];

    [ThreadStatic] private static int t_internalDeviceTransitionDepth;

    private readonly IMidiInput _input;
    private readonly IMidiOutput _output;
    private readonly SettingsStore _settingsStore;
    private readonly MidiInputQueue _inputQueue;
    private readonly IReadOnlyList<TimeSpan> _hotplugRetryDelays;
    private readonly IReadOnlyList<IMidiDeviceBackend>? _backends;
    private readonly bool _ownsDevices, _ownsBackends;
    private readonly OperationGate _operationGate = new();
    private readonly Lock _sync = new();
    private readonly EndpointSlot _inSlot = new(), _outSlot = new();

    private AppSettings _settings;
    private bool _hasPerformedInitialRefresh, _disposed;
    private MidiOutputMode _outputMode;
    private CancellationTokenSource? _hotplugCts;
    private long _hotplugGeneration;
    private int _hotplugExecutedStageCount, _clearBarrierDepth, _inFlightInputEnqueues;
    private Timer? _pollTimer;
    private MidiDeviceStateSnapshot _snapshot;

    /// <summary>Initializes a production <see cref="MidiDeviceManager"/> backed by WinMM devices.</summary>
    public MidiDeviceManager(
        SettingsStore settingsStore, IPracticeClock? clock = null, MidiInputQueue? inputQueue = null,
        bool enableBackgroundPolling = false, AppSettings? initialSettings = null, bool deferInitialRefresh = false)
        : this(new WinMmMidiInput(clock), new WinMmMidiOutput(), settingsStore, inputQueue, DefaultDebounceDelay, enableBackgroundPolling, ownsDevices: true, initialSettings, deferInitialRefresh)
    {
    }

    /// <summary>Initializes a <see cref="MidiDeviceManager"/> aggregating one or more <see cref="IMidiDeviceBackend"/> providers.</summary>
    public MidiDeviceManager(
        IReadOnlyList<IMidiDeviceBackend> backends, SettingsStore settingsStore, IPracticeClock? clock = null,
        MidiInputQueue? inputQueue = null, TimeSpan? debounceDelay = null, bool enableBackgroundPolling = false,
        bool ownsBackends = true, AppSettings? initialSettings = null, bool deferInitialRefresh = false,
        IReadOnlyList<TimeSpan>? hotplugRetryDelays = null)
        : this(
            new BackendAggregatedMidiInput(backends ?? throw new ArgumentNullException(nameof(backends)), clock),
            new BackendAggregatedMidiOutput(backends), settingsStore, inputQueue, debounceDelay, enableBackgroundPolling,
            ownsDevices: true, initialSettings, deferInitialRefresh, hotplugRetryDelays)
    {
        _backends = backends;
        _ownsBackends = ownsBackends;
        for (int i = 0; i < _backends.Count; i++)
            _backends[i].DevicesChanged += OnBackendDevicesChanged;
    }

    /// <summary>Initializes a <see cref="MidiDeviceManager"/> with injectable <see cref="IMidiInput"/> and <see cref="IMidiOutput"/> instances.</summary>
    public MidiDeviceManager(
        IMidiInput input, IMidiOutput output, SettingsStore settingsStore, MidiInputQueue? inputQueue = null,
        TimeSpan? debounceDelay = null, bool enableBackgroundPolling = false, bool ownsDevices = true,
        AppSettings? initialSettings = null, bool deferInitialRefresh = false, IReadOnlyList<TimeSpan>? hotplugRetryDelays = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _inputQueue = inputQueue ?? new MidiInputQueue();
        TimeSpan resolvedDebounce = debounceDelay ?? DefaultDebounceDelay;
        if (resolvedDebounce < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(debounceDelay), "Debounce delay cannot be negative.");
        _hotplugRetryDelays = ResolveHotplugRetryDelays(resolvedDebounce, hotplugRetryDelays);

        _ownsDevices = ownsDevices;
        _settings = initialSettings?.Normalize() ?? _settingsStore.Load();
        _outputMode = _settings.OutputMode;
        _snapshot = new MidiDeviceStateSnapshot([], [], _input.State, _output.State, _input.CurrentDevice, _output.CurrentDevice,
            _outputMode, deferInitialRefresh ? "Scanning MIDI devices..." : "No MIDI piano connected.", null, false);

        _input.MessageReceived += OnInputMessageReceived;
        _input.StateChanged += OnInputStateChanged;
        if (_output is IMidiOutputStatusNotifier outputNotifier)
            outputNotifier.StateChanged += OnOutputStateChanged;
        if (!deferInitialRefresh)
            RefreshDevicesInternal(skipReloadBeforePersist: true);
        if (enableBackgroundPolling)
            _pollTimer = new Timer(OnPollTimerTick, null, DefaultPollingInterval, DefaultPollingInterval);
    }

    /// <summary>Raised whenever enumerated input or output devices change.</summary>
    public event Action? DevicesChanged;
    /// <summary>Raised whenever connection status, warning text, or active devices change.</summary>
    public event Action? StatusChanged;
    /// <summary>Raised when active outputs (including software synths) should immediately silence notes and release sustain (CC 64 = 0).</summary>
    public event Action? OutputSilenceRequested;

    /// <summary>Gets the underlying MIDI input implementation.</summary>
    public IMidiInput Input => _input;
    /// <summary>Gets the underlying MIDI output implementation.</summary>
    public IMidiOutput Output => _output;
    /// <summary>Gets the lock-free queue receiving timestamped input events.</summary>
    public MidiInputQueue InputQueue => _inputQueue;
    /// <summary>Gets an atomic, tear-free snapshot of the current MIDI device state.</summary>
    public MidiDeviceStateSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);
    /// <summary>Gets the latest enumerated MIDI input devices.</summary>
    public IReadOnlyList<MidiDeviceInfo> InputDevices => CurrentSnapshot.InputDevices;
    /// <summary>Gets the latest enumerated MIDI output devices.</summary>
    public IReadOnlyList<MidiDeviceInfo> OutputDevices => CurrentSnapshot.OutputDevices;
    /// <summary>Gets the current connection state of the MIDI input.</summary>
    public MidiConnectionState InputState => CurrentSnapshot.InputState;
    /// <summary>Gets the current connection state of the MIDI output.</summary>
    public MidiConnectionState OutputState => CurrentSnapshot.OutputState;
    /// <summary>Gets the currently active MIDI input device, if any.</summary>
    public MidiDeviceInfo? CurrentInputDevice => CurrentSnapshot.CurrentInputDevice;
    /// <summary>Gets the currently active MIDI output device, if any.</summary>
    public MidiDeviceInfo? CurrentOutputDevice => CurrentSnapshot.CurrentOutputDevice;
    /// <summary>Gets the active playback output mode.</summary>
    public MidiOutputMode OutputMode => CurrentSnapshot.OutputMode;
    /// <summary>Gets the current human-readable connection status message.</summary>
    public string StatusMessage => CurrentSnapshot.StatusMessage;
    /// <summary>Gets the current non-fatal warning message, if any.</summary>
    public string? WarningMessage => CurrentSnapshot.WarningMessage;
    /// <summary>Gets a value indicating whether the initial device scan has completed.</summary>
    public bool HasPerformedInitialRefresh => CurrentSnapshot.HasPerformedInitialRefresh;

    internal long HotplugGenerationForTest => Interlocked.Read(ref _hotplugGeneration);
    internal int HotplugExecutedStageCountForTest => Volatile.Read(ref _hotplugExecutedStageCount);

    /// <summary>Selects the MIDI device to open automatically: saved device first, then first eligible physical port.</summary>
    public static MidiDeviceInfo? SelectPreferredDevice(IReadOnlyList<MidiDeviceInfo> devices, string? savedDeviceName, bool excludeGsWavetable = false) =>
        SelectPreferredDeviceCore(devices, savedDeviceName, excludeGsWavetable, allowGenericFallback: true);

    /// <summary>Determines whether <paramref name="name"/> identifies a known virtual loopback driver or software synthesizer.</summary>
    public static bool IsVirtualOrLoopbackPort(string? name) =>
        string.IsNullOrWhiteSpace(name) || VirtualPortTokens.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase));

    /// <summary>Schedules staged hotplug device rescans in response to an OS device-change notification.</summary>
    public void NotifyDeviceChanged()
    {
        long generation;
        CancellationTokenSource cts;
        CancellationToken token;
        CancellationTokenSource? previousCts;
        lock (_sync)
        {
            if (_disposed)
                return;
            generation = Interlocked.Increment(ref _hotplugGeneration);
            previousCts = _hotplugCts;
            _hotplugCts = cts = new CancellationTokenSource();
            token = cts.Token;
        }
        SafeCancel(previousCts);
        _ = RunStagedHotplugRetriesAsync(generation, cts, token);
    }

    /// <summary>Performs the initial device scan if construction used <c>deferInitialRefresh: true</c>.</summary>
    public void EnsureInitialDevicesRefreshed()
    {
        if (!HasPerformedInitialRefresh && !IsDisposed())
            RefreshDevicesInternal(skipReloadBeforePersist: false);
    }

    /// <summary>Synchronously enumerates MIDI devices and reconciles disconnects, index shifts, and auto-reconnects.</summary>
    public void RefreshDevices() => RefreshDevicesInternal(skipReloadBeforePersist: false);

    /// <summary>Asynchronously enumerates MIDI devices and reconciles state off the caller thread without blocking the UI.</summary>
    public async Task RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed() || !await _operationGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            return;
        bool devicesChanged, statusChanged, silenceRequested;
        try
        {
            (devicesChanged, statusChanged, silenceRequested) = await Task.Run(
                () => RefreshDevicesCoreLocked(skipReloadBeforePersist: false),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (devicesChanged)
            DevicesChanged?.Invoke();
        if (statusChanged)
            StatusChanged?.Invoke();
    }

    /// <summary>Changes the active <see cref="MidiOutputMode"/>, persists it to settings, and switches output routing immediately.</summary>
    public void SetOutputMode(MidiOutputMode mode)
    {
        if (!_operationGate.TryEnter())
            return;
        bool devicesChanged, shouldNotifyStatus;
        try
        {
            (devicesChanged, shouldNotifyStatus) = SetOutputModeCoreLocked(mode);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (devicesChanged)
            DevicesChanged?.Invoke();
        if (shouldNotifyStatus)
            StatusChanged?.Invoke();
    }

    /// <summary>Asynchronously changes the active <see cref="MidiOutputMode"/> off the caller thread.</summary>
    public async Task SetOutputModeAsync(MidiOutputMode mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed() || !await _operationGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            return;
        bool devicesChanged, shouldNotifyStatus;
        try
        {
            (devicesChanged, shouldNotifyStatus) = await Task.Run(
                () => SetOutputModeCoreLocked(mode),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (devicesChanged)
            DevicesChanged?.Invoke();
        if (shouldNotifyStatus)
            StatusChanged?.Invoke();
    }

    /// <summary>Manually selects and opens a specific MIDI input device by its enumerated index.</summary>
    public bool SelectInputDevice(int deviceIndex, out string? errorMessage) => SelectEndpointDevice(isInput: true, deviceIndex, out errorMessage);

    /// <summary>Asynchronously selects and opens a specific MIDI input device off the caller thread.</summary>
    public Task<(bool Opened, string? ErrorMessage)> SelectInputAsync(int deviceIndex, CancellationToken cancellationToken = default)
        => SelectEndpointDeviceAsync(isInput: true, deviceIndex, cancellationToken);

    /// <summary>Manually selects and opens a specific MIDI output device by its enumerated index.</summary>
    public bool SelectOutputDevice(int deviceIndex, out string? errorMessage) => SelectEndpointDevice(isInput: false, deviceIndex, out errorMessage);

    /// <summary>Asynchronously selects and opens a specific MIDI output device off the caller thread.</summary>
    public Task<(bool Opened, string? ErrorMessage)> SelectOutputAsync(int deviceIndex, CancellationToken cancellationToken = default)
        => SelectEndpointDeviceAsync(isInput: false, deviceIndex, cancellationToken);

    /// <summary>Explicitly retries opening disconnected or port-busy MIDI input and output devices.</summary>
    public bool RetryConnection()
    {
        if (!_operationGate.TryEnter())
            return false;
        bool inputConnected, shouldNotify, silenceRequested;
        try
        {
            (inputConnected, shouldNotify, silenceRequested) = RetryConnectionCoreLocked();
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (shouldNotify)
        {
            DevicesChanged?.Invoke();
            StatusChanged?.Invoke();
        }
        return inputConnected;
    }

    /// <summary>Asynchronously retries opening disconnected or port-busy MIDI devices off the caller thread.</summary>
    public async Task<bool> RetryConnectionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed() || !await _operationGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            return false;
        bool inputConnected, shouldNotify, silenceRequested;
        try
        {
            (inputConnected, shouldNotify, silenceRequested) = await Task.Run(
                RetryConnectionCoreLocked,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (shouldNotify)
        {
            DevicesChanged?.Invoke();
            StatusChanged?.Invoke();
        }
        return inputConnected;
    }

    /// <summary>Manually disconnects the active MIDI input, silences held notes/sustain, and suppresses automatic reconnect until retry or selection.</summary>
    public void DisconnectInput()
    {
        if (!_operationGate.TryEnter())
            return;
        bool notify;
        try
        {
            notify = DisconnectInputCoreLocked();
        }
        finally
        {
            _operationGate.Exit();
        }
        if (notify)
        {
            OutputSilenceRequested?.Invoke();
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Asynchronously disconnects the active MIDI input off the caller thread.</summary>
    public async Task DisconnectInputAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed() || !await _operationGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            return;
        bool notify;
        try
        {
            notify = await Task.Run(DisconnectInputCoreLocked, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (notify)
        {
            OutputSilenceRequested?.Invoke();
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Panic helper that clears queued sustain state, sends CC 64 = 0 and All Notes Off to connected MIDI outputs, and notifies listeners.</summary>
    public void SendAllNotesOffPanic(IMidiOutput? additionalOutput = null)
    {
        if (IsDisposed())
            return;
        ClearInputQueueWithBarrier(resetSustainState: true);
        SilenceConnectedOutput();
        if (additionalOutput is not null && !ReferenceEquals(additionalOutput, _output))
        {
            additionalOutput.SendControlChange(0, MidiInputEvent.SustainControllerNumber, 0);
            additionalOutput.SendAllNotesOff();
        }
        OutputSilenceRequested?.Invoke();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CancellationTokenSource? hotplugToCancel;
        Timer? pollToDispose;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            Interlocked.Increment(ref _hotplugGeneration);
            (hotplugToCancel, _hotplugCts, pollToDispose, _pollTimer) = (_hotplugCts, null, _pollTimer, null);
        }

        SafeCancel(hotplugToCancel);
        pollToDispose?.Dispose();
        if (_backends is not null)
        {
            for (int i = 0; i < _backends.Count; i++)
                _backends[i].DevicesChanged -= OnBackendDevicesChanged;
        }
        _input.MessageReceived -= OnInputMessageReceived;
        _input.StateChanged -= OnInputStateChanged;
        if (_output is IMidiOutputStatusNotifier outputNotifier)
            outputNotifier.StateChanged -= OnOutputStateChanged;

        if (_operationGate.TryEnter())
        {
            try
            {
                if (_ownsDevices)
                {
                    _output.SendAllNotesOff();
                    _input.Dispose();
                    _output.Dispose();
                }
                if (_ownsBackends && _backends is not null)
                {
                    for (int i = 0; i < _backends.Count; i++)
                        _backends[i].Dispose();
                }
            }
            finally
            {
                _operationGate.Exit();
            }
        }
        _operationGate.Dispose();
    }

    private void RefreshDevicesInternal(bool skipReloadBeforePersist)
    {
        if (!_operationGate.TryEnter())
            return;
        bool devicesChanged, statusChanged, silenceRequested;
        try
        {
            (devicesChanged, statusChanged, silenceRequested) = RefreshDevicesCoreLocked(skipReloadBeforePersist);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (devicesChanged)
            DevicesChanged?.Invoke();
        if (statusChanged)
            StatusChanged?.Invoke();
    }

    private (bool DevicesChanged, bool StatusChanged, bool SilenceRequested) RefreshDevicesCoreLocked(bool skipReloadBeforePersist)
    {
        if (IsDisposed())
            return (false, false, false);
        MidiDeviceStateSnapshot snap = CurrentSnapshot;
        IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), snap.InputDevices);
        IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), snap.OutputDevices);

        bool inputShift = false, outputShift = false, inputDisconnected = false;
        ReconcileEndpoint(isInput: true, inputs, skipReloadBeforePersist, ref inputShift, ref inputDisconnected);
        ReconcileOutput(outputs, skipReloadBeforePersist, ref outputShift);

        lock (_sync)
        {
            if (_disposed)
                return (false, false, false);
            _hasPerformedInitialRefresh = true;
            MidiDeviceStateSnapshot prev = _snapshot, next = BuildSnapshotLocked(inputs, outputs);
            bool devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.InputDevices, inputs) || !WinMmDeviceListHelper.DeviceListsEqual(prev.OutputDevices, outputs);
            PublishSnapshotLocked(next);
            bool statusChanged = devicesChanged || inputShift || outputShift || prev.InputState != next.InputState || prev.OutputState != next.OutputState
                || prev.OutputMode != next.OutputMode || !Equals(prev.CurrentInputDevice, next.CurrentInputDevice) || !Equals(prev.CurrentOutputDevice, next.CurrentOutputDevice)
                || !string.Equals(prev.StatusMessage, next.StatusMessage, StringComparison.Ordinal) || !string.Equals(prev.WarningMessage, next.WarningMessage, StringComparison.Ordinal);
            return (devicesChanged, statusChanged, inputDisconnected);
        }
    }

    private (bool DevicesChanged, bool ShouldNotifyStatus) SetOutputModeCoreLocked(MidiOutputMode mode)
    {
        bool needPersist;
        lock (_sync)
        {
            if (_disposed)
                return (false, false);
            _outputMode = mode;
            _outSlot.ManualDisconnect = false;
            needPersist = _settings.OutputMode != mode;
        }
        if (needPersist)
            UpdateSettings(s => s with { OutputMode = mode });

        IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), CurrentSnapshot.OutputDevices);
        if (mode is MidiOutputMode.None or MidiOutputMode.BuiltInPiano)
        {
            SilenceAndCloseOutput();
            lock (_sync)
                (_outSlot.Active, _outSlot.LastDiagnostic) = (null, null);
        }
        else
        {
            if (_output.CurrentDevice is { } cur && IsGsWavetableDevice(cur.Name) != (mode == MidiOutputMode.GsWavetableSynth))
            {
                SilenceAndCloseOutput();
                lock (_sync)
                    _outSlot.Active = null;
            }
            bool ignored = false;
            ReconcileOutput(outputs, skipReloadBeforePersist: false, ref ignored);
        }

        lock (_sync)
        {
            if (_disposed)
                return (false, false);
            MidiDeviceStateSnapshot prev = _snapshot;
            bool devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.OutputDevices, outputs);
            PublishSnapshotLocked(BuildSnapshotLocked(prev.InputDevices, outputs));
            return (devicesChanged, true);
        }
    }

    private (bool InputConnected, bool ShouldNotify, bool SilenceRequested) RetryConnectionCoreLocked()
    {
        lock (_sync)
        {
            if (_disposed)
                return (false, false, false);
            _inSlot.ManualDisconnect = _outSlot.ManualDisconnect = false;
        }
        ReleaseBusyEndpoint(isInput: true);
        ReleaseBusyEndpoint(isInput: false);

        MidiDeviceStateSnapshot snap = CurrentSnapshot;
        IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), snap.InputDevices);
        IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), snap.OutputDevices);
        bool ignored = false, inputDisconnected = false;
        ReconcileEndpoint(isInput: true, inputs, skipReloadBeforePersist: false, ref ignored, ref inputDisconnected);
        ReconcileOutput(outputs, skipReloadBeforePersist: false, ref ignored);
        bool inputConnected = _input.State == MidiConnectionState.Connected;

        lock (_sync)
        {
            if (_disposed)
                return (inputConnected, false, false);
            _hasPerformedInitialRefresh = true;
            PublishSnapshotLocked(BuildSnapshotLocked(inputs, outputs));
            return (inputConnected, true, inputDisconnected);
        }
    }

    private bool DisconnectInputCoreLocked()
    {
        lock (_sync)
        {
            if (_disposed)
                return false;
            (_inSlot.ManualDisconnect, _inSlot.Active, _inSlot.ActiveHasUniqueHardwareId, _inSlot.LastDiagnostic) = (true, null, false, null);
        }
        CloseDevice(isInput: true);
        ClearInputQueueWithBarrier(resetSustainState: true);
        SilenceConnectedOutput();
        lock (_sync)
        {
            if (_disposed)
                return false;
            PublishSnapshotLocked(BuildSnapshotLocked(_snapshot.InputDevices, _snapshot.OutputDevices));
            return true;
        }
    }

    private bool SelectEndpointDevice(bool isInput, int deviceIndex, out string? errorMessage)
    {
        if (!_operationGate.TryEnter())
        {
            errorMessage = "Device manager has been disposed.";
            return false;
        }
        bool opened, devicesChanged, silenceRequested;
        try
        {
            (opened, errorMessage, devicesChanged, silenceRequested) = SelectEndpointDeviceCoreLocked(isInput, deviceIndex);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (devicesChanged)
            DevicesChanged?.Invoke();
        StatusChanged?.Invoke();
        return opened;
    }

    private async Task<(bool Opened, string? ErrorMessage)> SelectEndpointDeviceAsync(bool isInput, int deviceIndex, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsDisposed() || !await _operationGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            return (false, "Device manager has been disposed.");
        bool opened, devicesChanged, silenceRequested;
        string? errorMessage;
        try
        {
            (opened, errorMessage, devicesChanged, silenceRequested) = await Task.Run(
                () => SelectEndpointDeviceCoreLocked(isInput, deviceIndex),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Exit();
        }
        if (silenceRequested)
            OutputSilenceRequested?.Invoke();
        if (devicesChanged)
            DevicesChanged?.Invoke();
        StatusChanged?.Invoke();
        return (opened, errorMessage);
    }

    private (bool Opened, string? ErrorMessage, bool DevicesChanged, bool SilenceRequested) SelectEndpointDeviceCoreLocked(bool isInput, int deviceIndex)
    {
        EndpointSlot slot = isInput ? _inSlot : _outSlot;
        if (IsDisposed())
            return (false, "Device manager has been disposed.", false, false);

        IReadOnlyList<MidiDeviceInfo> list = WinMmDeviceListHelper.NormalizeDeviceOrdinals(
            isInput ? _input.GetDevices() : _output.GetDevices(),
            isInput ? CurrentSnapshot.InputDevices : CurrentSnapshot.OutputDevices);
        MidiDeviceInfo? target = WinMmDeviceListHelper.FindByIndex(list, deviceIndex);
        MidiOutputMode? newModeToPersist = null;

        lock (_sync)
        {
            if (_disposed)
                return (false, "Device manager has been disposed.", false, false);
            slot.ManualDisconnect = false;
            if (isInput)
                slot.Desired = target;
            else if (target is not null)
            {
                bool isGs = IsGsWavetableDevice(target.Name);
                MidiOutputMode newMode = isGs ? MidiOutputMode.GsWavetableSynth : MidiOutputMode.PianoMidiOut;
                if (_outputMode != newMode)
                    (_outputMode, newModeToPersist) = (newMode, newMode);
                if (!isGs)
                    slot.Desired = target;
            }
        }
        if (newModeToPersist is { } modeVal)
            UpdateSettings(s => s with { OutputMode = modeVal });

        bool silenceRequested = false;
        if (isInput)
        {
            if (_input.State != MidiConnectionState.Disconnected)
            {
                CloseDevice(isInput: true);
                SilenceConnectedOutput();
                silenceRequested = true;
            }
            ClearInputQueueWithBarrier(resetSustainState: true);
        }
        else if (_output.State != MidiConnectionState.Disconnected)
            SilenceAndCloseOutput();

        bool opened = OpenDevice(isInput, deviceIndex, out string? errorMessage);
        MidiDeviceInfo? openedDevice = opened ? (target ?? (isInput ? _input.CurrentDevice : _output.CurrentDevice)) : null;
        if (openedDevice is not null)
        {
            UpdateDeviceInfo(isInput, openedDevice);
            if (isInput || !IsGsWavetableDevice(openedDevice.Name))
            {
                string devName = openedDevice.Name;
                UpdateSettings(s => isInput ? s with { LastInputDeviceName = devName } : s with { LastOutputDeviceName = devName });
            }
        }

        bool devicesChanged;
        lock (_sync)
        {
            if (_disposed)
                return (opened, errorMessage, false, false);
            MidiConnectionState epState = isInput ? _input.State : _output.State;
            MidiDeviceInfo? epCur = isInput ? _input.CurrentDevice : _output.CurrentDevice;
            if (opened)
            {
                if (isInput || (openedDevice is not null && !IsGsWavetableDevice(openedDevice.Name)))
                    slot.Desired = openedDevice;
                (slot.Active, slot.ActiveHasUniqueHardwareId, slot.LastDiagnostic) = (openedDevice, HasUniqueHardwareId(list, openedDevice), null);
            }
            else
            {
                slot.Active = epState == MidiConnectionState.PortBusy ? target ?? epCur : null;
                slot.ActiveHasUniqueHardwareId = false;
                if (isInput || !string.IsNullOrWhiteSpace(errorMessage))
                    slot.LastDiagnostic = errorMessage;
            }
            MidiDeviceStateSnapshot prev = _snapshot;
            devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(isInput ? prev.InputDevices : prev.OutputDevices, list);
            PublishSnapshotLocked(BuildSnapshotLocked(isInput ? list : prev.InputDevices, isInput ? prev.OutputDevices : list, explicitInputError: isInput ? errorMessage : null));
        }
        return (opened, errorMessage, devicesChanged, silenceRequested);
    }

    private void ReleaseBusyEndpoint(bool isInput)
    {
        if ((isInput ? _input.State : _output.State) != MidiConnectionState.PortBusy)
            return;
        MidiDeviceInfo? busy = isInput ? _input.CurrentDevice : _output.CurrentDevice;
        if (busy is not null && (isInput || !IsGsWavetableDevice(busy.Name)))
        {
            lock (_sync)
                (isInput ? _inSlot : _outSlot).Desired ??= busy;
        }
        CloseDevice(isInput);
    }

    private void ReconcileOutput(IReadOnlyList<MidiDeviceInfo> outputs, bool skipReloadBeforePersist, ref bool indexShifted)
    {
        MidiOutputMode outputMode;
        lock (_sync)
            outputMode = _outputMode;
        if (outputMode is MidiOutputMode.None or MidiOutputMode.BuiltInPiano)
        {
            if (_output.State != MidiConnectionState.Disconnected)
                SilenceAndCloseOutput();
            lock (_sync)
                (_outSlot.Active, _outSlot.LastDiagnostic) = (null, null);
            return;
        }
        if (outputMode != MidiOutputMode.GsWavetableSynth)
        {
            bool ignoredDisconnect = false;
            ReconcileEndpoint(isInput: false, outputs, skipReloadBeforePersist, ref indexShifted, ref ignoredDisconnect);
            return;
        }

        MidiDeviceInfo? current = _output.CurrentDevice, gsSynth = FindGsWavetableDevice(outputs);
        MidiConnectionState state = _output.State;
        if (state == MidiConnectionState.Connected && current is not null)
        {
            if (IsGsWavetableDevice(current.Name) && gsSynth is not null)
            {
                if (gsSynth.DeviceIndex != current.DeviceIndex)
                {
                    UpdateDeviceInfo(isInput: false, gsSynth);
                    indexShifted = true;
                }
                lock (_sync)
                    (_outSlot.Active, _outSlot.LastDiagnostic) = (gsSynth, null);
                return;
            }
            SilenceAndCloseOutput();
            lock (_sync)
                _outSlot.Active = null;
        }
        else if (state == MidiConnectionState.PortBusy)
        {
            if (current is not null && IsGsWavetableDevice(current.Name) && gsSynth is not null)
                return;
            CloseDevice(isInput: false);
        }

        if (gsSynth is null)
        {
            CloseDevice(isInput: false);
            lock (_sync)
                (_outSlot.Active, _outSlot.LastDiagnostic) = (null, "Microsoft GS Wavetable Synth is not available on this system; continuing with no audio output.");
            return;
        }

        if (OpenDevice(isInput: false, gsSynth.DeviceIndex, out string? gsError))
        {
            UpdateDeviceInfo(isInput: false, gsSynth);
            lock (_sync)
                (_outSlot.Active, _outSlot.LastDiagnostic) = (gsSynth, null);
        }
        else
        {
            lock (_sync)
                (_outSlot.Active, _outSlot.LastDiagnostic) = (_output.State == MidiConnectionState.PortBusy ? gsSynth : null, gsError);
        }
    }

    private void ReconcileEndpoint(bool isInput, IReadOnlyList<MidiDeviceInfo> devices, bool skipReloadBeforePersist, ref bool indexShifted, ref bool disconnectedActiveInput)
    {
        EndpointSlot slot = isInput ? _inSlot : _outSlot;
        MidiDeviceInfo? desired, active;
        bool manualDisconnect, activeHasUniqueHwId;
        string? savedName;
        lock (_sync)
            (desired, active, activeHasUniqueHwId, manualDisconnect, savedName) = (slot.Desired, slot.Active, slot.ActiveHasUniqueHardwareId, slot.ManualDisconnect, isInput ? _settings.LastInputDeviceName : _settings.LastOutputDeviceName);

        MidiDeviceInfo? current = isInput ? _input.CurrentDevice : _output.CurrentDevice;
        MidiConnectionState state = isInput ? _input.State : _output.State;

        if (state == MidiConnectionState.Connected && current is not null)
        {
            MidiDeviceInfo identityRef = active is not null && string.Equals(active.Name, current.Name, StringComparison.OrdinalIgnoreCase) ? active : current;
            if (isInput || !IsGsWavetableDevice(identityRef.Name))
            {
                if (FindMatchingDevice(devices, identityRef, allowUniqueHardwareIdFallback: activeHasUniqueHwId) is { } matched)
                {
                    if (matched.DeviceIndex != current.DeviceIndex)
                    {
                        UpdateDeviceInfo(isInput, matched);
                        indexShifted = true;
                    }
                    lock (_sync)
                        (slot.Desired, slot.Active, slot.ActiveHasUniqueHardwareId, slot.LastDiagnostic) = (matched, matched, HasUniqueHardwareId(devices, matched), null);
                    return;
                }
                desired = identityRef;
                lock (_sync)
                    slot.Desired = identityRef;
            }
            if (isInput)
            {
                CloseDevice(isInput: true);
                ClearInputQueueWithBarrier(resetSustainState: true);
                SilenceConnectedOutput();
                disconnectedActiveInput = true;
            }
            else
                SilenceAndCloseOutput();
            lock (_sync)
                (slot.Active, slot.ActiveHasUniqueHardwareId) = (null, false);
        }
        else if (state == MidiConnectionState.PortBusy)
        {
            MidiDeviceInfo? busyTarget = active ?? current ?? desired;
            bool stillPresent = isInput
                ? (busyTarget is not null && FindMatchingDevice(devices, busyTarget) is not null)
                  || (busyTarget is null && !string.IsNullOrWhiteSpace(savedName) && FindDeviceByName(devices, savedName) is not null)
                : busyTarget is not null && !IsGsWavetableDevice(busyTarget.Name) && FindMatchingDevice(devices, busyTarget) is not null;
            if (stillPresent)
                return;
            if (isInput)
                desired = busyTarget;
            lock (_sync)
            {
                if (isInput)
                    slot.Desired = busyTarget;
                slot.Active = null;
            }
            CloseDevice(isInput);
        }

        if (manualDisconnect || (isInput ? _input.State : _output.State) is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
            return;

        if (SelectPreferredDeviceWithIdentity(devices, desired, savedName, excludeGsWavetable: !isInput) is { } preferred)
        {
            if (OpenDevice(isInput, preferred.DeviceIndex, out string? errorMessage))
            {
                UpdateDeviceInfo(isInput, preferred);
                bool isStandIn = !string.IsNullOrWhiteSpace(savedName) && !string.Equals(savedName.Trim(), preferred.Name, StringComparison.OrdinalIgnoreCase);
                if (!isStandIn && (!skipReloadBeforePersist || !string.Equals(savedName, preferred.Name, StringComparison.Ordinal)))
                    UpdateSettings(s => isInput ? s with { LastInputDeviceName = preferred.Name } : s with { LastOutputDeviceName = preferred.Name });
                lock (_sync)
                    (slot.Desired, slot.Active, slot.ActiveHasUniqueHardwareId, slot.LastDiagnostic) = (preferred, preferred, HasUniqueHardwareId(devices, preferred), null);
            }
            else if (isInput)
            {
                if (_input.State == MidiConnectionState.PortBusy)
                {
                    lock (_sync)
                        (slot.Desired, slot.Active, slot.LastDiagnostic) = (preferred, preferred, errorMessage ?? $"MIDI input device '{preferred.Name}' is busy.");
                }
                else if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    lock (_sync)
                        (slot.Active, slot.LastDiagnostic) = (null, errorMessage);
                }
            }
            else
            {
                lock (_sync)
                    (slot.Active, slot.LastDiagnostic) = (_output.State == MidiConnectionState.PortBusy ? preferred : null, errorMessage);
            }
        }
        else if (!isInput)
        {
            lock (_sync)
            {
                slot.Active = null;
                if (_output.State != MidiConnectionState.Error)
                    slot.LastDiagnostic = null;
            }
        }
    }

    private void UpdateDeviceInfo(bool isInput, MidiDeviceInfo updated) => ((isInput ? (object)_input : _output) as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(updated);
    private void UpdateSettings(Func<AppSettings, AppSettings> updater)
    {
        try
        {
            AppSettings updated = _settingsStore.Update(updater);
            lock (_sync)
                _settings = updated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("MidiDeviceManager", "Could not persist MIDI device settings; retaining updated state in memory.", ex);
            lock (_sync)
                _settings = updater(_settings).Normalize();
        }
    }
    private void SilenceConnectedOutput()
    {
        if (_output.State == MidiConnectionState.Connected)
        {
            _output.SendControlChange(0, MidiInputEvent.SustainControllerNumber, 0);
            _output.SendAllNotesOff();
        }
    }
    private void SilenceAndCloseOutput()
    {
        if (_output.State == MidiConnectionState.Connected || _outputMode != MidiOutputMode.None)
            _output.SendAllNotesOff();
        CloseDevice(isInput: false);
    }
    private void PublishSnapshotLocked(MidiDeviceStateSnapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);
    private bool IsDisposed()
    {
        lock (_sync)
            return _disposed;
    }

    private MidiDeviceStateSnapshot BuildSnapshotLocked(IReadOnlyList<MidiDeviceInfo> inputDevices, IReadOnlyList<MidiDeviceInfo> outputDevices, string? explicitInputError = null)
    {
        MidiConnectionState inputState = _input.State, outputState = _output.State;
        MidiDeviceInfo? curIn = inputState == MidiConnectionState.Disconnected ? null : (_inSlot.Active ?? _input.CurrentDevice);
        MidiDeviceInfo? curOut = outputState == MidiConnectionState.Disconnected ? null : (_outSlot.Active ?? _output.CurrentDevice);
        string status = BuildStatusMessage(inputState, outputState, curIn, _inSlot.Desired, _outputMode, explicitInputError ?? _inSlot.LastDiagnostic);
        return new MidiDeviceStateSnapshot(inputDevices, outputDevices, inputState, outputState, curIn, curOut, _outputMode, status, _outSlot.LastDiagnostic, _hasPerformedInitialRefresh);
    }

    private static string BuildStatusMessage(MidiConnectionState inputState, MidiConnectionState outputState, MidiDeviceInfo? curIn, MidiDeviceInfo? desiredIn, MidiOutputMode mode, string? err) =>
        inputState switch
        {
            MidiConnectionState.PortBusy => !string.IsNullOrWhiteSpace(err) ? err : $"MIDI input device '{curIn?.Name ?? desiredIn?.Name ?? "MIDI input device"}' is already in use by another application. Close the other application and retry.",
            MidiConnectionState.Connected when curIn is not null => $"Connected: {curIn.Name}",
            MidiConnectionState.Error when !string.IsNullOrWhiteSpace(err) => err,
            _ => mode == MidiOutputMode.GsWavetableSynth && outputState == MidiConnectionState.Connected
                ? "No MIDI input connected (using Microsoft GS Wavetable Synth output)."
                : "No MIDI piano connected."
        };

    private void OnInputMessageReceived(MidiInputEvent midiEvent)
    {
        if (midiEvent.Kind == MidiEventKind.ControlChange && !midiEvent.IsSustain && !midiEvent.IsAllNotesOrSoundOff)
            return;
        Interlocked.Increment(ref _inFlightInputEnqueues);
        try
        {
            if (Volatile.Read(ref _clearBarrierDepth) == 0)
                _inputQueue.Enqueue(midiEvent);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightInputEnqueues);
        }
    }

    private void ClearInputQueueWithBarrier(bool resetSustainState)
    {
        Interlocked.Increment(ref _clearBarrierDepth);
        try
        {
            var spin = default(SpinWait);
            while (Volatile.Read(ref _inFlightInputEnqueues) > 0)
                spin.SpinOnce();
            _inputQueue.Clear(resetSustainState);
        }
        finally
        {
            Interlocked.Decrement(ref _clearBarrierDepth);
        }
    }

    private void OnInputStateChanged(MidiConnectionState state, string? message)
    {
        if (state is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
            return;
        ClearInputQueueWithBarrier(resetSustainState: true);
        if (t_internalDeviceTransitionDepth == 0)
        {
            SilenceConnectedOutput();
            OutputSilenceRequested?.Invoke();
            PublishAsyncStateChange(() => (_inSlot.Active, _inSlot.ActiveHasUniqueHardwareId, _inSlot.LastDiagnostic) = (null, false, state == MidiConnectionState.Error ? message : null));
        }
    }

    private void OnOutputStateChanged(MidiConnectionState state, string? message)
    {
        if (t_internalDeviceTransitionDepth != 0)
            return;
        PublishAsyncStateChange(() =>
        {
            if (state == MidiConnectionState.Error)
                (_outSlot.Active, _outSlot.ActiveHasUniqueHardwareId, _outSlot.LastDiagnostic) = (null, false, message);
            else if (state == MidiConnectionState.Disconnected)
                (_outSlot.Active, _outSlot.ActiveHasUniqueHardwareId) = (null, false);
            else if (state == MidiConnectionState.Connected)
                _outSlot.LastDiagnostic = null;
        });
    }

    private void PublishAsyncStateChange(Action mutateLocked)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            mutateLocked();
            PublishSnapshotLocked(BuildSnapshotLocked(_snapshot.InputDevices, _snapshot.OutputDevices));
        }
        StatusChanged?.Invoke();
        NotifyDeviceChanged();
    }

    private void OnPollTimerTick(object? state)
    {
        try
        {
            MidiDeviceStateSnapshot current = CurrentSnapshot;
            if (IsDisposed())
                return;
            IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), current.InputDevices);
            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), current.OutputDevices);
            if (!IsDisposed() && (!WinMmDeviceListHelper.DeviceListsEqual(inputs, current.InputDevices) || !WinMmDeviceListHelper.DeviceListsEqual(outputs, current.OutputDevices)))
                RefreshDevices();
        }
        catch (Exception ex)
        {
            AppLog.Warn("MidiDeviceManager", "Transient error during background MIDI device poll.", ex);
        }
    }

    private void OnBackendDevicesChanged() => NotifyDeviceChanged();

    private async Task RunStagedHotplugRetriesAsync(long generation, CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            TimeSpan elapsed = TimeSpan.Zero;
            for (int stage = 0; stage < _hotplugRetryDelays.Count; stage++)
            {
                TimeSpan targetDelay = _hotplugRetryDelays[stage], stepDelay = targetDelay > elapsed ? targetDelay - elapsed : TimeSpan.Zero;
                elapsed = targetDelay;
                if (stepDelay > TimeSpan.Zero)
                    await Task.Delay(stepDelay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || IsDisposed() || Interlocked.Read(ref _hotplugGeneration) != generation)
                    return;
                await RefreshDevicesAsync(token).ConfigureAwait(false);
                Interlocked.Increment(ref _hotplugExecutedStageCount);
                if (HasSettledAfterHotplugStage())
                    return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("MidiDeviceManager", "Unhandled error during staged MIDI device refresh.", ex);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_hotplugCts, cts))
                    _hotplugCts = null;
            }
            cts.Dispose();
        }
    }

    private bool HasSettledAfterHotplugStage()
    {
        lock (_sync)
        {
            if (_disposed)
                return true;
            bool inputSettled = _inSlot.ManualDisconnect || _input.State == MidiConnectionState.Connected;
            bool needsPhysicalOutput = _outputMode is MidiOutputMode.PianoMidiOut or MidiOutputMode.GsWavetableSynth;
            return inputSettled && (!needsPhysicalOutput || _outSlot.ManualDisconnect || _output.State == MidiConnectionState.Connected);
        }
    }

    private bool OpenDevice(bool isInput, int deviceIndex, out string? errorMessage)
    {
        t_internalDeviceTransitionDepth++;
        try
        {
            return isInput ? _input.Open(deviceIndex, out errorMessage) : _output.Open(deviceIndex, out errorMessage);
        }
        finally
        {
            t_internalDeviceTransitionDepth--;
        }
    }

    private void CloseDevice(bool isInput)
    {
        t_internalDeviceTransitionDepth++;
        try
        {
            if (isInput)
                _input.Close();
            else
                _output.Close();
        }
        finally
        {
            t_internalDeviceTransitionDepth--;
        }
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static IReadOnlyList<TimeSpan> ResolveHotplugRetryDelays(TimeSpan debounceDelay, IReadOnlyList<TimeSpan>? explicitDelays)
    {
        if (explicitDelays is { Count: > 0 })
        {
            var copy = new TimeSpan[explicitDelays.Count];
            for (int i = 0; i < explicitDelays.Count; i++)
            {
                if (explicitDelays[i] < TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(explicitDelays), "Hotplug retry delay cannot be negative.");
                copy[i] = explicitDelays[i];
            }
            return copy;
        }
        return debounceDelay == DefaultDebounceDelay
            ? DefaultHotplugRetryDelays
            : [debounceDelay, TimeSpan.FromTicks(debounceDelay.Ticks * 4), TimeSpan.FromTicks(debounceDelay.Ticks * 10)];
    }

    private static MidiDeviceInfo? SelectPreferredDeviceCore(IReadOnlyList<MidiDeviceInfo> devices, string? savedDeviceName, bool excludeGsWavetable, bool allowGenericFallback)
    {
        ArgumentNullException.ThrowIfNull(devices);
        string? trimmedSaved = string.IsNullOrWhiteSpace(savedDeviceName) ? null : savedDeviceName.Trim();
        MidiDeviceInfo? firstEligible = null;
        int eligibleCount = 0;
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            if (excludeGsWavetable && IsGsWavetableDevice(d.Name))
                continue;
            if (trimmedSaved is not null && string.Equals(d.Name, trimmedSaved, StringComparison.OrdinalIgnoreCase))
                return d;
            if (!IsVirtualOrLoopbackPort(d.Name))
            {
                firstEligible ??= d;
                eligibleCount++;
            }
        }
        return allowGenericFallback && (trimmedSaved is null || eligibleCount == 1) ? firstEligible : null;
    }

    private static MidiDeviceInfo? SelectPreferredDeviceWithIdentity(IReadOnlyList<MidiDeviceInfo> devices, MidiDeviceInfo? desired, string? savedName, bool excludeGsWavetable)
    {
        if (desired is not null)
        {
            MidiDeviceInfo? matched = devices.FirstOrDefault(d => !(excludeGsWavetable && IsGsWavetableDevice(d.Name)) && desired.MatchesIdentity(d));
            if (matched is not null)
                return matched;
            if (desired.DuplicateOrdinal > 0 || desired.HasHardwareIds)
                return SelectPreferredDeviceCore(devices, null, excludeGsWavetable, allowGenericFallback: false);
        }
        return SelectPreferredDeviceCore(devices, desired?.Name ?? savedName, excludeGsWavetable, allowGenericFallback: desired is null);
    }

    private static bool HasUniqueHardwareId(IReadOnlyList<MidiDeviceInfo> devices, MidiDeviceInfo? target)
    {
        if (target is null || !target.HasHardwareIds)
            return false;
        int matches = 0;
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            if (d.HasHardwareIds
                && d.ManufacturerId == target.ManufacturerId
                && d.ProductId == target.ProductId
                && d.DriverVersion == target.DriverVersion
                && string.Equals(d.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (++matches > 1)
                    return false;
            }
        }
        return matches == 1;
    }

    private static MidiDeviceInfo? FindMatchingDevice(IReadOnlyList<MidiDeviceInfo> devices, MidiDeviceInfo? target, bool allowUniqueHardwareIdFallback = false)
    {
        if (target is null)
            return null;
        MidiDeviceInfo? exact = devices.FirstOrDefault(target.MatchesIdentity);
        if (exact is not null || !allowUniqueHardwareIdFallback || !target.HasHardwareIds)
            return exact;

        MidiDeviceInfo? uniqueHwMatch = null;
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            if (d.HasHardwareIds
                && d.ManufacturerId == target.ManufacturerId
                && d.ProductId == target.ProductId
                && d.DriverVersion == target.DriverVersion
                && string.Equals(d.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (uniqueHwMatch is not null)
                    return null;
                uniqueHwMatch = d;
            }
        }
        return uniqueHwMatch;
    }

    private static MidiDeviceInfo? FindDeviceByName(IReadOnlyList<MidiDeviceInfo> devices, string name) =>
        devices.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    private static MidiDeviceInfo? FindGsWavetableDevice(IReadOnlyList<MidiDeviceInfo> devices) =>
        devices.FirstOrDefault(d => d.Name.Contains(GsWavetableName, StringComparison.OrdinalIgnoreCase))
        ?? devices.FirstOrDefault(d => IsGsWavetableDevice(d.Name));

    private static bool IsGsWavetableDevice(string? name) => !string.IsNullOrWhiteSpace(name) && name.Contains("GS Wavetable", StringComparison.OrdinalIgnoreCase);

    private sealed class OperationGate : IDisposable
    {
        private readonly SemaphoreSlim _sem = new(1, 1);
        private int _activeUsers = 1;
        private int _disposed;

        public bool TryEnter()
        {
            if (!TryAcquireUser())
                return false;
            try
            {
                _sem.Wait();
                return true;
            }
            catch
            {
                ReleaseUser();
                throw;
            }
        }

        public async Task<bool> TryEnterAsync(CancellationToken cancellationToken)
        {
            if (!TryAcquireUser())
                return false;
            try
            {
                await _sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch
            {
                ReleaseUser();
                throw;
            }
        }

        public void Exit()
        {
            _sem.Release();
            ReleaseUser();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Interlocked.Decrement(ref _activeUsers) == 0)
                _sem.Dispose();
        }

        private bool TryAcquireUser()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _activeUsers);
                if (cur <= 0)
                    return false;
                if (Interlocked.CompareExchange(ref _activeUsers, cur + 1, cur) == cur)
                    return true;
            }
        }

        private void ReleaseUser()
        {
            if (Interlocked.Decrement(ref _activeUsers) == 0)
                _sem.Dispose();
        }
    }

    private sealed class EndpointSlot
    {
        public MidiDeviceInfo? Desired;
        public MidiDeviceInfo? Active;
        public bool ActiveHasUniqueHardwareId;
        public bool ManualDisconnect;
        public string? LastDiagnostic;
    }
}
