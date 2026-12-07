using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Storage;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Immutable, tear-free snapshot of <see cref="MidiDeviceManager"/> device lists and connection state.</summary>
public sealed record MidiDeviceStateSnapshot(
    IReadOnlyList<MidiDeviceInfo> InputDevices,
    IReadOnlyList<MidiDeviceInfo> OutputDevices,
    MidiConnectionState InputState,
    MidiConnectionState OutputState,
    MidiDeviceInfo? CurrentInputDevice,
    MidiDeviceInfo? CurrentOutputDevice,
    MidiOutputMode OutputMode,
    string StatusMessage,
    string? WarningMessage,
    bool HasPerformedInitialRefresh);

/// <summary>Coordinates MIDI input/output discovery, neutral device selection, output routing, port-busy reporting, and staged hotplug handling.</summary>
public sealed class MidiDeviceManager : IDisposable
{
    /// <summary>Default initial debounce delay used to coalesce bursts of OS device-change notifications.</summary>
    public static readonly TimeSpan DefaultDebounceDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Default staged USB hotplug retry delays (250 ms, 1000 ms, 2500 ms) from device-change notification.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultHotplugRetryDelays =
    [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(1000),
        TimeSpan.FromMilliseconds(2500)
    ];

    /// <summary>Default interval for optional background device-list polling.</summary>
    public static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromSeconds(2);
    private const string GsWavetableName = "Microsoft GS Wavetable Synth";

    [ThreadStatic] private static int t_internalDeviceTransitionDepth;

    private readonly IMidiInput _input;
    private readonly IMidiOutput _output;
    private readonly SettingsStore _settingsStore;
    private readonly MidiInputQueue _inputQueue;
    private readonly TimeSpan _debounceDelay;
    private readonly IReadOnlyList<TimeSpan> _hotplugRetryDelays;
    private readonly IReadOnlyList<IMidiDeviceBackend>? _backends;
    private readonly bool _ownsDevices;
    private readonly bool _ownsBackends;
    private readonly object _operationLock = new();
    private readonly object _sync = new();

    private AppSettings _settings;
    private MidiDeviceInfo? _desiredInputDevice, _desiredOutputDevice, _activeInputDevice, _activeOutputDevice;
    private bool _manualInputDisconnect, _manualOutputDisconnect, _hasPerformedInitialRefresh, _disposed;
    private string? _lastInputError, _lastOutputWarning;
    private MidiOutputMode _outputMode;
    private CancellationTokenSource? _hotplugCts;
    private long _hotplugGeneration;
    private int _hotplugExecutedStageCount;
    private Timer? _pollTimer;
    private int _clearBarrierDepth, _inFlightInputEnqueues;
    private MidiDeviceStateSnapshot _snapshot;

    /// <summary>Initializes a production <see cref="MidiDeviceManager"/> backed by WinMM devices.</summary>
    public MidiDeviceManager(
        SettingsStore settingsStore, IPracticeClock? clock = null, MidiInputQueue? inputQueue = null,
        bool enableBackgroundPolling = false, AppSettings? initialSettings = null, bool deferInitialRefresh = false)
        : this(new WinMmMidiInput(clock), new WinMmMidiOutput(), settingsStore, inputQueue, DefaultDebounceDelay, enableBackgroundPolling, ownsDevices: true, initialSettings, deferInitialRefresh) { }

    /// <summary>
    /// Initializes a <see cref="MidiDeviceManager"/> aggregating one or more <see cref="IMidiDeviceBackend"/>
    /// providers (such as WinRT BLE/multi-client and WinMM).
    /// </summary>
    public MidiDeviceManager(
        IReadOnlyList<IMidiDeviceBackend> backends,
        SettingsStore settingsStore,
        IPracticeClock? clock = null,
        MidiInputQueue? inputQueue = null,
        TimeSpan? debounceDelay = null,
        bool enableBackgroundPolling = false,
        bool ownsBackends = true,
        AppSettings? initialSettings = null,
        bool deferInitialRefresh = false,
        IReadOnlyList<TimeSpan>? hotplugRetryDelays = null)
        : this(
            new BackendAggregatedMidiInput(backends ?? throw new ArgumentNullException(nameof(backends)), clock),
            new BackendAggregatedMidiOutput(backends),
            settingsStore,
            inputQueue,
            debounceDelay,
            enableBackgroundPolling,
            ownsDevices: true,
            initialSettings,
            deferInitialRefresh,
            hotplugRetryDelays)
    {
        _backends = backends;
        _ownsBackends = ownsBackends;
        for (int i = 0; i < _backends.Count; i++)
        {
            _backends[i].DevicesChanged += OnBackendDevicesChanged;
        }
    }

    /// <summary>Initializes a <see cref="MidiDeviceManager"/> with injectable <see cref="IMidiInput"/> and <see cref="IMidiOutput"/> instances.</summary>
    public MidiDeviceManager(
        IMidiInput input, IMidiOutput output, SettingsStore settingsStore, MidiInputQueue? inputQueue = null,
        TimeSpan? debounceDelay = null, bool enableBackgroundPolling = false, bool ownsDevices = true,
        AppSettings? initialSettings = null, bool deferInitialRefresh = false,
        IReadOnlyList<TimeSpan>? hotplugRetryDelays = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _inputQueue = inputQueue ?? new MidiInputQueue();
        _debounceDelay = debounceDelay ?? DefaultDebounceDelay;
        if (_debounceDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay), "Debounce delay cannot be negative.");
        }
        _hotplugRetryDelays = ResolveHotplugRetryDelays(_debounceDelay, hotplugRetryDelays);

        _ownsDevices = ownsDevices;
        _settings = initialSettings?.Normalize() ?? _settingsStore.Load();
        _outputMode = _settings.OutputMode;
        _snapshot = new MidiDeviceStateSnapshot([], [], _input.State, _output.State, _input.CurrentDevice, _output.CurrentDevice,
            _outputMode, deferInitialRefresh ? "Scanning MIDI devices..." : "No MIDI piano connected.", null, false);

        _input.MessageReceived += OnInputMessageReceived;
        _input.StateChanged += OnInputStateChanged;
        if (_output is IMidiOutputStatusNotifier outputNotifier)
        {
            outputNotifier.StateChanged += OnOutputStateChanged;
        }

        if (!deferInitialRefresh)
        {
            RefreshDevicesInternal(skipReloadBeforePersist: true);
        }
        if (enableBackgroundPolling)
        {
            _pollTimer = new Timer(OnPollTimerTick, null, DefaultPollingInterval, DefaultPollingInterval);
        }
    }

    /// <summary>Raised whenever enumerated input or output devices change.</summary>
    public event Action? DevicesChanged;
    /// <summary>Raised whenever connection status, warning text, or active devices change.</summary>
    public event Action? StatusChanged;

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

    /// <summary>Gets the current hotplug retry generation counter for diagnostics and tests.</summary>
    internal long HotplugGenerationForTest => Interlocked.Read(ref _hotplugGeneration);

    /// <summary>Gets the number of staged hotplug refresh attempts executed for diagnostics and tests.</summary>
    internal int HotplugExecutedStageCountForTest => Volatile.Read(ref _hotplugExecutedStageCount);

    /// <summary>
    /// Selects the MIDI device to open automatically in neutral priority order:
    /// the device the user last chose (<paramref name="savedDeviceName"/>), then the first eligible physical
    /// (non-virtual, non-loopback) device on first run. When a saved device exists but is unplugged, the fallback
    /// is used only if exactly one eligible physical device remains, so a multi-device setup is never switched silently.
    /// </summary>
    public static MidiDeviceInfo? SelectPreferredDevice(IReadOnlyList<MidiDeviceInfo> devices, string? savedDeviceName, bool excludeGsWavetable = false)
        => SelectPreferredDeviceCore(devices, savedDeviceName, excludeGsWavetable, allowGenericFallback: true);

    /// <summary>
    /// Determines whether <paramref name="name"/> identifies a known virtual loopback driver or software
    /// synthesizer (such as <c>loopMIDI</c>, <c>LoopBe</c>, <c>MIDI Yoke</c>, <c>Maple</c>,
    /// <c>Microsoft GS Wavetable Synth</c>, or <c>VirtualMIDISynth</c>) that should be excluded from automatic
    /// physical-device selection.
    /// </summary>
    public static bool IsVirtualOrLoopbackPort(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        return name.Contains("loopback", StringComparison.OrdinalIgnoreCase)
            || name.Contains("loopMIDI", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LoopBe", StringComparison.OrdinalIgnoreCase)
            || name.Contains("MIDI Yoke", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Maple", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Microsoft GS Wavetable", StringComparison.OrdinalIgnoreCase)
            || name.Contains("GS Wavetable", StringComparison.OrdinalIgnoreCase)
            || name.Contains("VirtualMIDISynth", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Core of <see cref="SelectPreferredDevice"/>. <paramref name="allowGenericFallback"/> is false while a previously
    /// connected device is missing (hot-unplug), so a look-alike device is never picked up in its place.
    /// </summary>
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
            {
                continue;
            }
            if (trimmedSaved is not null && string.Equals(d.Name, trimmedSaved, StringComparison.OrdinalIgnoreCase))
            {
                return d;
            }
            if (IsAutoSelectableGenericDevice(d.Name))
            {
                firstEligible ??= d;
                eligibleCount++;
            }
        }

        if (!allowGenericFallback)
        {
            return null;
        }
        return trimmedSaved is null || eligibleCount == 1 ? firstEligible : null;
    }

    /// <summary>Excludes software synths and virtual/loopback endpoints from the generic auto-select fallback.</summary>
    private static bool IsAutoSelectableGenericDevice(string? name)
        => !string.IsNullOrWhiteSpace(name) && !IsVirtualOrLoopbackPort(name);

    /// <summary>Schedules staged hotplug device rescans (250 ms -> 1000 ms -> 2500 ms) in response to an OS device-change notification.</summary>
    public void NotifyDeviceChanged()
    {
        long generation;
        CancellationTokenSource cts;
        CancellationToken token;
        CancellationTokenSource? previousCts;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            generation = Interlocked.Increment(ref _hotplugGeneration);
            previousCts = _hotplugCts;
            cts = new CancellationTokenSource();
            token = cts.Token;
            _hotplugCts = cts;
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _ = RunStagedHotplugRetriesAsync(generation, cts, token);
    }

    /// <summary>Performs the initial device scan if construction used <c>deferInitialRefresh: true</c>.</summary>
    public void EnsureInitialDevicesRefreshed()
    {
        if (!HasPerformedInitialRefresh && !IsDisposed())
        {
            RefreshDevicesInternal(skipReloadBeforePersist: false);
        }
    }

    /// <summary>Synchronously enumerates MIDI devices and reconciles disconnects, index shifts, and auto-reconnects.</summary>
    public void RefreshDevices() => RefreshDevicesInternal(skipReloadBeforePersist: false);

    private void RefreshDevicesInternal(bool skipReloadBeforePersist)
    {
        bool devicesChanged = false, statusChanged = false;
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                return;
            }
            MidiDeviceStateSnapshot snap = CurrentSnapshot;
            IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), snap.InputDevices);
            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), snap.OutputDevices);

            bool inputShift = false, outputShift = false;
            ReconcileEndpoint(isInput: true, inputs, skipReloadBeforePersist, ref inputShift);
            ReconcileOutput(outputs, skipReloadBeforePersist, ref outputShift);

            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _hasPerformedInitialRefresh = true;
                MidiDeviceStateSnapshot prev = _snapshot;
                devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.InputDevices, inputs) || !WinMmDeviceListHelper.DeviceListsEqual(prev.OutputDevices, outputs);
                MidiDeviceStateSnapshot next = BuildSnapshotLocked(inputs, outputs);
                PublishSnapshotLocked(next);
                statusChanged = devicesChanged || inputShift || outputShift || prev.InputState != next.InputState || prev.OutputState != next.OutputState
                    || prev.OutputMode != next.OutputMode || !Equals(prev.CurrentInputDevice, next.CurrentInputDevice) || !Equals(prev.CurrentOutputDevice, next.CurrentOutputDevice)
                    || !string.Equals(prev.StatusMessage, next.StatusMessage, StringComparison.Ordinal) || !string.Equals(prev.WarningMessage, next.WarningMessage, StringComparison.Ordinal);
            }
        }

        if (devicesChanged)
        {
            DevicesChanged?.Invoke();
        }
        if (statusChanged)
        {
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Changes the active <see cref="MidiOutputMode"/>, persists it to settings, and switches output routing immediately.</summary>
    public void SetOutputMode(MidiOutputMode mode)
    {
        bool devicesChanged = false, shouldNotifyStatus = false;
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                return;
            }
            bool needPersist;
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _outputMode = mode;
                _manualOutputDisconnect = false;
                needPersist = _settings.OutputMode != mode;
            }
            if (needPersist)
            {
                UpdateSettings(s => s with { OutputMode = mode });
            }

            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), CurrentSnapshot.OutputDevices);
            if (mode is MidiOutputMode.None or MidiOutputMode.BuiltInPiano)
            {
                SilenceAndCloseOutput();
                lock (_sync)
                {
                    _activeOutputDevice = null;
                    _lastOutputWarning = null;
                }
            }
            else
            {
                MidiDeviceInfo? current = _output.CurrentDevice;
                if (current is not null && IsGsWavetableDevice(current.Name) != (mode == MidiOutputMode.GsWavetableSynth))
                {
                    SilenceAndCloseOutput();
                    lock (_sync)
                    {
                        _activeOutputDevice = null;
                    }
                }

                bool ignored = false;
                ReconcileOutput(outputs, skipReloadBeforePersist: false, ref ignored);
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                MidiDeviceStateSnapshot prev = _snapshot;
                devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.OutputDevices, outputs);
                PublishSnapshotLocked(BuildSnapshotLocked(prev.InputDevices, outputs));
                shouldNotifyStatus = true;
            }
        }

        if (devicesChanged)
        {
            DevicesChanged?.Invoke();
        }
        if (shouldNotifyStatus)
        {
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Manually selects and opens a specific MIDI input device by its enumerated index.</summary>
    public bool SelectInputDevice(int deviceIndex, out string? errorMessage)
    {
        bool opened, devicesChanged;
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                errorMessage = "Device manager has been disposed.";
                return false;
            }
            IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), CurrentSnapshot.InputDevices);
            MidiDeviceInfo? target = FindDeviceByIndex(inputs, deviceIndex);
            lock (_sync)
            {
                if (_disposed)
                {
                    errorMessage = "Device manager has been disposed.";
                    return false;
                }
                _manualInputDisconnect = false;
                _desiredInputDevice = target;
            }

            if (_input.State != MidiConnectionState.Disconnected)
            {
                CloseDevice(isInput: true);
            }
            ClearInputQueueWithBarrier(resetSustainState: true);

            opened = OpenDevice(isInput: true, deviceIndex, out errorMessage);
            MidiDeviceInfo? openedDevice = opened ? (target ?? _input.CurrentDevice) : null;
            if (openedDevice is not null)
            {
                (_input as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(openedDevice);
                string devName = openedDevice.Name;
                UpdateSettings(s => s with { LastInputDeviceName = devName });
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    return opened;
                }
                _activeInputDevice = opened ? openedDevice : (_input.State == MidiConnectionState.PortBusy ? target ?? _input.CurrentDevice : null);
                if (opened)
                {
                    _desiredInputDevice = openedDevice;
                    _lastInputError = null;
                }
                else
                {
                    _lastInputError = errorMessage;
                }
                MidiDeviceStateSnapshot prev = _snapshot;
                devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.InputDevices, inputs);
                PublishSnapshotLocked(BuildSnapshotLocked(inputs, prev.OutputDevices, explicitInputError: errorMessage));
            }
        }

        if (devicesChanged)
        {
            DevicesChanged?.Invoke();
        }
        StatusChanged?.Invoke();
        return opened;
    }

    /// <summary>Manually selects and opens a specific MIDI output device by its enumerated index.</summary>
    public bool SelectOutputDevice(int deviceIndex, out string? errorMessage)
    {
        bool opened, devicesChanged;
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                errorMessage = "Device manager has been disposed.";
                return false;
            }
            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), CurrentSnapshot.OutputDevices);
            MidiDeviceInfo? target = FindDeviceByIndex(outputs, deviceIndex);
            MidiOutputMode? newModeToPersist = null;

            lock (_sync)
            {
                if (_disposed)
                {
                    errorMessage = "Device manager has been disposed.";
                    return false;
                }
                _manualOutputDisconnect = false;
                if (target is not null)
                {
                    bool isGs = IsGsWavetableDevice(target.Name);
                    MidiOutputMode newMode = isGs ? MidiOutputMode.GsWavetableSynth : MidiOutputMode.PianoMidiOut;
                    if (_outputMode != newMode)
                    {
                        _outputMode = newMode;
                        newModeToPersist = newMode;
                    }
                    if (!isGs)
                    {
                        _desiredOutputDevice = target;
                    }
                }
            }

            if (newModeToPersist is { } modeVal)
            {
                UpdateSettings(s => s with { OutputMode = modeVal });
            }
            if (_output.State != MidiConnectionState.Disconnected)
            {
                SilenceAndCloseOutput();
            }

            opened = OpenDevice(isInput: false, deviceIndex, out errorMessage);
            MidiDeviceInfo? openedDevice = opened ? (target ?? _output.CurrentDevice) : null;
            if (openedDevice is not null)
            {
                (_output as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(openedDevice);
                if (!IsGsWavetableDevice(openedDevice.Name))
                {
                    string devName = openedDevice.Name;
                    UpdateSettings(s => s with { LastOutputDeviceName = devName });
                }
            }

            lock (_sync)
            {
                if (_disposed)
                {
                    return opened;
                }
                if (opened)
                {
                    if (openedDevice is not null && !IsGsWavetableDevice(openedDevice.Name))
                    {
                        _desiredOutputDevice = openedDevice;
                    }
                    _activeOutputDevice = openedDevice;
                    _lastOutputWarning = null;
                }
                else
                {
                    _activeOutputDevice = _output.State == MidiConnectionState.PortBusy ? target ?? _output.CurrentDevice : null;
                    if (!string.IsNullOrWhiteSpace(errorMessage))
                    {
                        _lastOutputWarning = errorMessage;
                    }
                }
                MidiDeviceStateSnapshot prev = _snapshot;
                devicesChanged = !WinMmDeviceListHelper.DeviceListsEqual(prev.OutputDevices, outputs);
                PublishSnapshotLocked(BuildSnapshotLocked(prev.InputDevices, outputs));
            }
        }

        if (devicesChanged)
        {
            DevicesChanged?.Invoke();
        }
        StatusChanged?.Invoke();
        return opened;
    }

    /// <summary>Explicitly retries opening disconnected or port-busy MIDI input and output devices.</summary>
    public bool RetryConnection()
    {
        bool inputConnected;
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                return false;
            }
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }
                _manualInputDisconnect = false;
                _manualOutputDisconnect = false;
            }

            if (_input.State == MidiConnectionState.PortBusy)
            {
                if (_input.CurrentDevice is { } busyIn)
                {
                    lock (_sync)
                    {
                        _desiredInputDevice ??= busyIn;
                    }
                }
                CloseDevice(isInput: true);
            }
            if (_output.State == MidiConnectionState.PortBusy)
            {
                if (_output.CurrentDevice is { } busyOut && !IsGsWavetableDevice(busyOut.Name))
                {
                    lock (_sync)
                    {
                        _desiredOutputDevice ??= busyOut;
                    }
                }
                CloseDevice(isInput: false);
            }

            MidiDeviceStateSnapshot snap = CurrentSnapshot;
            IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), snap.InputDevices);
            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), snap.OutputDevices);
            bool ignored = false;
            ReconcileEndpoint(isInput: true, inputs, skipReloadBeforePersist: false, ref ignored);
            ReconcileOutput(outputs, skipReloadBeforePersist: false, ref ignored);
            inputConnected = _input.State == MidiConnectionState.Connected;

            lock (_sync)
            {
                if (_disposed)
                {
                    return inputConnected;
                }
                _hasPerformedInitialRefresh = true;
                PublishSnapshotLocked(BuildSnapshotLocked(inputs, outputs));
            }
        }

        DevicesChanged?.Invoke();
        StatusChanged?.Invoke();
        return inputConnected;
    }

    /// <summary>Manually disconnects the active MIDI input and suppresses automatic reconnect until retry or selection.</summary>
    public void DisconnectInput()
    {
        lock (_operationLock)
        {
            if (IsDisposed())
            {
                return;
            }
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _manualInputDisconnect = true;
                _activeInputDevice = null;
                _lastInputError = null;
            }
            CloseDevice(isInput: true);
            ClearInputQueueWithBarrier(resetSustainState: true);
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                MidiDeviceStateSnapshot prev = _snapshot;
                PublishSnapshotLocked(BuildSnapshotLocked(prev.InputDevices, prev.OutputDevices));
            }
        }

        StatusChanged?.Invoke();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CancellationTokenSource? hotplugToCancel;
        Timer? pollToDispose;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            Interlocked.Increment(ref _hotplugGeneration);
            hotplugToCancel = _hotplugCts;
            _hotplugCts = null;
            pollToDispose = _pollTimer;
            _pollTimer = null;
        }

        if (hotplugToCancel is not null)
        {
            try
            {
                hotplugToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        pollToDispose?.Dispose();
        if (_backends is not null)
        {
            for (int i = 0; i < _backends.Count; i++)
            {
                _backends[i].DevicesChanged -= OnBackendDevicesChanged;
            }
        }
        _input.MessageReceived -= OnInputMessageReceived;
        _input.StateChanged -= OnInputStateChanged;
        if (_output is IMidiOutputStatusNotifier outputNotifier)
        {
            outputNotifier.StateChanged -= OnOutputStateChanged;
        }

        lock (_operationLock)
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
                {
                    _backends[i].Dispose();
                }
            }
        }
    }

    private void ReconcileOutput(IReadOnlyList<MidiDeviceInfo> outputs, bool skipReloadBeforePersist, ref bool indexShifted)
    {
        MidiOutputMode outputMode;
        lock (_sync)
        {
            outputMode = _outputMode;
        }
        if (outputMode is MidiOutputMode.None or MidiOutputMode.BuiltInPiano)
        {
            if (_output.State != MidiConnectionState.Disconnected)
            {
                SilenceAndCloseOutput();
            }
            lock (_sync)
            {
                _activeOutputDevice = null;
                _lastOutputWarning = null;
            }
            return;
        }

        if (outputMode != MidiOutputMode.GsWavetableSynth)
        {
            ReconcileEndpoint(isInput: false, outputs, skipReloadBeforePersist, ref indexShifted);
            return;
        }

        MidiDeviceInfo? current = _output.CurrentDevice;
        MidiConnectionState state = _output.State;
        MidiDeviceInfo? gsSynth = FindGsWavetableDevice(outputs);
        if (state == MidiConnectionState.Connected && current is not null)
        {
            if (IsGsWavetableDevice(current.Name) && gsSynth is not null)
            {
                if (gsSynth.DeviceIndex != current.DeviceIndex)
                {
                    (_output as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(gsSynth);
                    indexShifted = true;
                }
                lock (_sync)
                {
                    _activeOutputDevice = gsSynth;
                    _lastOutputWarning = null;
                }
                return;
            }

            SilenceAndCloseOutput();
            lock (_sync)
            {
                _activeOutputDevice = null;
            }
        }
        else if (state == MidiConnectionState.PortBusy)
        {
            if (current is not null && IsGsWavetableDevice(current.Name) && gsSynth is not null)
            {
                return;
            }
            CloseDevice(isInput: false);
        }

        if (gsSynth is null)
        {
            CloseDevice(isInput: false);
            lock (_sync)
            {
                _activeOutputDevice = null;
                _lastOutputWarning = "Microsoft GS Wavetable Synth is not available on this system; continuing with no audio output.";
            }
            return;
        }

        if (OpenDevice(isInput: false, gsSynth.DeviceIndex, out string? gsError))
        {
            (_output as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(gsSynth);
            lock (_sync)
            {
                _activeOutputDevice = gsSynth;
                _lastOutputWarning = null;
            }
        }
        else
        {
            lock (_sync)
            {
                _activeOutputDevice = _output.State == MidiConnectionState.PortBusy ? gsSynth : null;
                _lastOutputWarning = gsError;
            }
        }
    }

    private void ReconcileEndpoint(bool isInput, IReadOnlyList<MidiDeviceInfo> devices, bool skipReloadBeforePersist, ref bool indexShifted)
    {
        MidiDeviceInfo? desired, active;
        bool manualDisconnect;
        string? savedName;
        lock (_sync)
        {
            (desired, active, manualDisconnect, savedName) = isInput
                ? (_desiredInputDevice, _activeInputDevice, _manualInputDisconnect, _settings.LastInputDeviceName)
                : (_desiredOutputDevice, _activeOutputDevice, _manualOutputDisconnect, _settings.LastOutputDeviceName);
        }

        MidiDeviceInfo? current = isInput ? _input.CurrentDevice : _output.CurrentDevice;
        MidiConnectionState state = isInput ? _input.State : _output.State;

        if (state == MidiConnectionState.Connected && current is not null)
        {
            MidiDeviceInfo identityRef = active is not null && string.Equals(active.Name, current.Name, StringComparison.OrdinalIgnoreCase) ? active : current;
            if (isInput || !IsGsWavetableDevice(identityRef.Name))
            {
                if (FindMatchingDevice(devices, identityRef) is { } matched)
                {
                    if (matched.DeviceIndex != current.DeviceIndex)
                    {
                        ((isInput ? (object)_input : _output) as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(matched);
                        indexShifted = true;
                    }

                    lock (_sync)
                    {
                        if (isInput)
                        {
                            _desiredInputDevice = matched;
                            _activeInputDevice = matched;
                            _lastInputError = null;
                        }
                        else
                        {
                            _desiredOutputDevice = matched;
                            _activeOutputDevice = matched;
                            _lastOutputWarning = null;
                        }
                    }

                    return;
                }

                desired = identityRef;
                lock (_sync)
                {
                    if (isInput)
                    {
                        _desiredInputDevice = identityRef;
                    }
                    else
                    {
                        _desiredOutputDevice = identityRef;
                    }
                }
            }

            if (isInput)
            {
                CloseDevice(isInput: true);
                ClearInputQueueWithBarrier(resetSustainState: true);
            }
            else
            {
                SilenceAndCloseOutput();
            }
            lock (_sync)
            {
                if (isInput)
                {
                    _activeInputDevice = null;
                }
                else
                {
                    _activeOutputDevice = null;
                }
            }
        }
        else if (state == MidiConnectionState.PortBusy)
        {
            MidiDeviceInfo? busyTarget = active ?? current ?? desired;
            if (isInput)
            {
                if ((busyTarget is not null && FindMatchingDevice(devices, busyTarget) is not null)
                    || (busyTarget is null && !string.IsNullOrWhiteSpace(savedName) && FindDeviceByName(devices, savedName) is not null))
                {
                    return;
                }
                desired = busyTarget;
                lock (_sync)
                {
                    _desiredInputDevice = busyTarget;
                    _activeInputDevice = null;
                }
                CloseDevice(isInput: true);
            }
            else
            {
                if (busyTarget is not null && !IsGsWavetableDevice(busyTarget.Name) && FindMatchingDevice(devices, busyTarget) is not null)
                {
                    return;
                }
                CloseDevice(isInput: false);
                lock (_sync)
                {
                    _activeOutputDevice = null;
                }
            }
        }

        MidiConnectionState postCloseState = isInput ? _input.State : _output.State;
        if (manualDisconnect || postCloseState is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
        {
            return;
        }

        if (SelectPreferredDeviceWithIdentity(devices, desired, savedName, excludeGsWavetable: !isInput) is { } preferred)
        {
            if (OpenDevice(isInput, preferred.DeviceIndex, out string? errorMessage))
            {
                ((isInput ? (object)_input : _output) as IMidiDeviceIndexUpdatable)?.UpdateCurrentDeviceInfo(preferred);

                // An automatic stand-in for an unplugged saved device must not overwrite the user's choice.
                bool isStandInForSavedDevice = !string.IsNullOrWhiteSpace(savedName) && !string.Equals(savedName.Trim(), preferred.Name, StringComparison.OrdinalIgnoreCase);
                if (!isStandInForSavedDevice && (!skipReloadBeforePersist || !string.Equals(savedName, preferred.Name, StringComparison.Ordinal)))
                {
                    UpdateSettings(s => isInput ? s with { LastInputDeviceName = preferred.Name } : s with { LastOutputDeviceName = preferred.Name });
                }

                lock (_sync)
                {
                    if (isInput)
                    {
                        _desiredInputDevice = preferred;
                        _activeInputDevice = preferred;
                        _lastInputError = null;
                    }
                    else
                    {
                        _desiredOutputDevice = preferred;
                        _activeOutputDevice = preferred;
                        _lastOutputWarning = null;
                    }
                }
            }
            else if (isInput)
            {
                if (_input.State == MidiConnectionState.PortBusy)
                {
                    lock (_sync)
                    {
                        _desiredInputDevice = preferred;
                        _activeInputDevice = preferred;
                        _lastInputError = errorMessage ?? $"MIDI input device '{preferred.Name}' is busy.";
                    }
                }
                else if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    lock (_sync)
                    {
                        _activeInputDevice = null;
                        _lastInputError = errorMessage;
                    }
                }
            }
            else
            {
                lock (_sync)
                {
                    _activeOutputDevice = _output.State == MidiConnectionState.PortBusy ? preferred : null;
                    _lastOutputWarning = errorMessage;
                }
            }
        }
        else if (!isInput)
        {
            lock (_sync)
            {
                _activeOutputDevice = null;
                if (_output.State != MidiConnectionState.Error)
                {
                    _lastOutputWarning = null;
                }
            }
        }
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> updater)
    {
        AppSettings updated = _settingsStore.Update(updater);
        lock (_sync)
        {
            _settings = updated;
        }
    }
    private void SilenceAndCloseOutput()
    {
        if (_output.State == MidiConnectionState.Connected || _outputMode != MidiOutputMode.None)
        {
            _output.SendAllNotesOff();
        }
        CloseDevice(isInput: false);
    }
    private void PublishSnapshotLocked(MidiDeviceStateSnapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);

    private MidiDeviceStateSnapshot BuildSnapshotLocked(IReadOnlyList<MidiDeviceInfo> inputDevices, IReadOnlyList<MidiDeviceInfo> outputDevices, string? explicitInputError = null)
    {
        MidiConnectionState inputState = _input.State, outputState = _output.State;
        MidiDeviceInfo? currentInput = inputState == MidiConnectionState.Disconnected ? null : (_activeInputDevice ?? _input.CurrentDevice);
        MidiDeviceInfo? currentOutput = outputState == MidiConnectionState.Disconnected ? null : (_activeOutputDevice ?? _output.CurrentDevice);
        string status = BuildStatusMessage(inputState, outputState, currentInput, _desiredInputDevice, _outputMode, explicitInputError ?? _lastInputError);
        return new MidiDeviceStateSnapshot(inputDevices, outputDevices, inputState, outputState, currentInput, currentOutput, _outputMode, status, _lastOutputWarning, _hasPerformedInitialRefresh);
    }

    private static string BuildStatusMessage(MidiConnectionState inputState, MidiConnectionState outputState, MidiDeviceInfo? currentInput, MidiDeviceInfo? desiredInput, MidiOutputMode outputMode, string? errorDetail)
    {
        if (inputState == MidiConnectionState.PortBusy)
        {
            return !string.IsNullOrWhiteSpace(errorDetail) ? errorDetail : $"MIDI input device '{currentInput?.Name ?? desiredInput?.Name ?? "MIDI input device"}' is already in use by another application. Close the other application and retry.";
        }
        if (inputState == MidiConnectionState.Connected && currentInput is not null)
        {
            return $"Connected: {currentInput.Name}";
        }
        if (inputState == MidiConnectionState.Error && !string.IsNullOrWhiteSpace(errorDetail))
        {
            return errorDetail;
        }
        if (outputMode == MidiOutputMode.GsWavetableSynth && outputState == MidiConnectionState.Connected)
        {
            return "No MIDI input connected (using Microsoft GS Wavetable Synth output).";
        }
        return "No MIDI piano connected.";
    }

    private void OnInputMessageReceived(MidiInputEvent midiEvent)
    {
        if (midiEvent.Kind == MidiEventKind.ControlChange && !midiEvent.IsSustain && !midiEvent.IsAllNotesOrSoundOff)
        {
            return;
        }
        Interlocked.Increment(ref _inFlightInputEnqueues);
        try
        {
            if (Volatile.Read(ref _clearBarrierDepth) == 0)
            {
                _inputQueue.Enqueue(midiEvent);
            }
        }
        finally { Interlocked.Decrement(ref _inFlightInputEnqueues); }
    }

    private void ClearInputQueueWithBarrier(bool resetSustainState)
    {
        Interlocked.Increment(ref _clearBarrierDepth);
        try
        {
            var spin = default(SpinWait);
            while (Volatile.Read(ref _inFlightInputEnqueues) > 0)
            {
                spin.SpinOnce();
            }
            _inputQueue.Clear(resetSustainState);
        }
        finally { Interlocked.Decrement(ref _clearBarrierDepth); }
    }

    private void OnInputStateChanged(MidiConnectionState state, string? message)
    {
        if (state is not (MidiConnectionState.Disconnected or MidiConnectionState.Error))
        {
            return;
        }
        ClearInputQueueWithBarrier(resetSustainState: true);
        if (t_internalDeviceTransitionDepth > 0)
        {
            return;
        }
        PublishAsyncStateChange(() => { _activeInputDevice = null; _lastInputError = state == MidiConnectionState.Error ? message : null; });
    }

    private void OnOutputStateChanged(MidiConnectionState state, string? message)
    {
        if (t_internalDeviceTransitionDepth > 0)
        {
            return;
        }
        PublishAsyncStateChange(() => { if (state == MidiConnectionState.Error) { _activeOutputDevice = null; _lastOutputWarning = message; } else if (state == MidiConnectionState.Disconnected) { _activeOutputDevice = null; } else if (state == MidiConnectionState.Connected) { _lastOutputWarning = null; } });
    }

    private void PublishAsyncStateChange(Action mutateLocked)
    {
        bool shouldNotify;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            mutateLocked();
            MidiDeviceStateSnapshot prev = _snapshot;
            PublishSnapshotLocked(BuildSnapshotLocked(prev.InputDevices, prev.OutputDevices));
            shouldNotify = true;
        }

        if (shouldNotify)
        {
            StatusChanged?.Invoke();
            NotifyDeviceChanged();
        }
    }

    private void OnPollTimerTick(object? state)
    {
        try
        {
            MidiDeviceStateSnapshot current = CurrentSnapshot;
            if (IsDisposed())
            {
                return;
            }
            IReadOnlyList<MidiDeviceInfo> inputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_input.GetDevices(), current.InputDevices);
            IReadOnlyList<MidiDeviceInfo> outputs = WinMmDeviceListHelper.NormalizeDeviceOrdinals(_output.GetDevices(), current.OutputDevices);
            if (!IsDisposed() && (!WinMmDeviceListHelper.DeviceListsEqual(inputs, current.InputDevices) || !WinMmDeviceListHelper.DeviceListsEqual(outputs, current.OutputDevices)))
            {
                RefreshDevices();
            }
        }
        catch (Exception ex) { AppLog.Warn("MidiDeviceManager", "Transient error during background MIDI device poll.", ex); }
    }

    private void OnBackendDevicesChanged() => NotifyDeviceChanged();

    private async Task RunStagedHotplugRetriesAsync(long generation, CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            TimeSpan elapsed = TimeSpan.Zero;
            for (int stage = 0; stage < _hotplugRetryDelays.Count; stage++)
            {
                TimeSpan targetDelay = _hotplugRetryDelays[stage];
                TimeSpan stepDelay = targetDelay > elapsed ? targetDelay - elapsed : TimeSpan.Zero;
                elapsed = targetDelay;

                if (stepDelay > TimeSpan.Zero)
                {
                    await Task.Delay(stepDelay, token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested || IsDisposed() || Interlocked.Read(ref _hotplugGeneration) != generation)
                {
                    return;
                }

                Interlocked.Increment(ref _hotplugExecutedStageCount);
                RefreshDevices();

                if (HasSettledAfterHotplugStage())
                {
                    return;
                }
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
                {
                    _hotplugCts = null;
                }
            }
            cts.Dispose();
        }
    }

    private bool HasSettledAfterHotplugStage()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return true;
            }

            bool inputSettled = _manualInputDisconnect || _input.State == MidiConnectionState.Connected;
            bool needsPhysicalOutput = _outputMode is MidiOutputMode.PianoMidiOut or MidiOutputMode.GsWavetableSynth;
            bool outputSettled = !needsPhysicalOutput
                || _manualOutputDisconnect
                || _output.State == MidiConnectionState.Connected
                || _desiredOutputDevice is null;

            return inputSettled && outputSettled;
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
                {
                    throw new ArgumentOutOfRangeException(nameof(explicitDelays), "Hotplug retry delay cannot be negative.");
                }
                copy[i] = explicitDelays[i];
            }
            return copy;
        }

        if (debounceDelay == DefaultDebounceDelay)
        {
            return DefaultHotplugRetryDelays;
        }

        return
        [
            debounceDelay,
            TimeSpan.FromTicks(debounceDelay.Ticks * 4),
            TimeSpan.FromTicks(debounceDelay.Ticks * 10)
        ];
    }

    private bool OpenDevice(bool isInput, int deviceIndex, out string? errorMessage)
    {
        t_internalDeviceTransitionDepth++;
        try
        {
            return isInput ? _input.Open(deviceIndex, out errorMessage) : _output.Open(deviceIndex, out errorMessage);
        }
        finally { t_internalDeviceTransitionDepth--; }
    }

    private void CloseDevice(bool isInput)
    {
        t_internalDeviceTransitionDepth++;
        try
        {
            if (isInput)
            {
                _input.Close();
            }
            else
            {
                _output.Close();
            }
        }
        finally { t_internalDeviceTransitionDepth--; }
    }

    private bool IsDisposed()
    {
        lock (_sync)
        {
            return _disposed;
        }
    }

    private static MidiDeviceInfo? SelectPreferredDeviceWithIdentity(IReadOnlyList<MidiDeviceInfo> devices, MidiDeviceInfo? desiredDevice, string? savedDeviceName, bool excludeGsWavetable = false)
    {
        if (desiredDevice is not null)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                MidiDeviceInfo candidate = devices[i];
                if (!(excludeGsWavetable && IsGsWavetableDevice(candidate.Name)) && desiredDevice.MatchesIdentity(candidate))
                {
                    return candidate;
                }
            }

            if (desiredDevice.DuplicateOrdinal > 0 || desiredDevice.HasHardwareIds)
            {
                return SelectPreferredDeviceCore(devices, savedDeviceName: null, excludeGsWavetable, allowGenericFallback: false);
            }
        }

        return SelectPreferredDeviceCore(devices, desiredDevice?.Name ?? savedDeviceName, excludeGsWavetable, allowGenericFallback: desiredDevice is null);
    }

    private static MidiDeviceInfo? FindMatchingDevice(IReadOnlyList<MidiDeviceInfo> devices, MidiDeviceInfo? target)
    {
        if (target is null)
        {
            return null;
        }
        for (int i = 0; i < devices.Count; i++)
        {
            if (target.MatchesIdentity(devices[i]))
            {
                return devices[i];
            }
        }
        return null;
    }

    private static MidiDeviceInfo? FindDeviceByName(IReadOnlyList<MidiDeviceInfo> devices, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        for (int i = 0; i < devices.Count; i++)
        {
            if (string.Equals(devices[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return devices[i];
            }
        }
        return null;
    }

    private static MidiDeviceInfo? FindDeviceByIndex(IReadOnlyList<MidiDeviceInfo> devices, int deviceIndex)
    {
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].DeviceIndex == deviceIndex)
            {
                return devices[i];
            }
        }
        return null;
    }

    private static MidiDeviceInfo? FindGsWavetableDevice(IReadOnlyList<MidiDeviceInfo> devices)
    {
        MidiDeviceInfo? partial = null;
        for (int i = 0; i < devices.Count; i++)
        {
            MidiDeviceInfo d = devices[i];
            if (d.Name.Contains(GsWavetableName, StringComparison.OrdinalIgnoreCase))
            {
                return d;
            }
            if (partial is null && IsGsWavetableDevice(d.Name))
            {
                partial = d;
            }
        }

        return partial;
    }

    private static bool IsGsWavetableDevice(string? name) => !string.IsNullOrWhiteSpace(name) && name.Contains("GS Wavetable", StringComparison.OrdinalIgnoreCase);
}
