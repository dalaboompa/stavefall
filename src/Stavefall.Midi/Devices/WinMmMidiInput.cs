using System.Collections.Concurrent;
using System.Diagnostics;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Windows Multimedia (<c>winmm.dll</c>) implementation of <see cref="IMidiInput"/>.</summary>
public sealed class WinMmMidiInput : IMidiInput, IMidiDeviceIndexUpdatable
{
    private const string LogCategory = "WinMmMidiInput";
    private const double CallbackDrainTimeoutMs = 250.0;
    private static readonly WaitCallback AsyncDisconnectCallback = static state => ((WinMmMidiInput)state!).HandleAsyncDeviceDisconnect();

    private readonly IPracticeClock _clock;
    private readonly WinMmInterop.MidiInProc _callback;
    private readonly ReentrantSpinGate _lifecycleLock = new();
    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<(IntPtr Handle, long Epoch, bool IsError)> _pendingDisconnects = new();

    private IntPtr _handle;
    private int _acceptingMessages;
    private IntPtr _activeCallbackHandle;
    private long _callbackEpoch;
    private int _inFlightCallbacks;
    private int _nativeOpenHandleBalance;
    private long _stateVersion;
    private bool _disposed;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private IReadOnlyList<MidiDeviceInfo>? _cachedDevices;

    /// <summary>Initializes a new instance of <see cref="WinMmMidiInput"/>.</summary>
    public WinMmMidiInput(IPracticeClock? clock = null)
    {
        _clock = clock ?? StopwatchClock.Shared;
        _callback = OnMidiInMessage;
    }
    /// <summary>Finalizes the <see cref="WinMmMidiInput"/> and releases any unclosed WinMM handle.</summary>
    ~WinMmMidiInput() => CloseInternal(disposing: false);

    /// <inheritdoc />
    public event Action<MidiInputEvent>? MessageReceived;
    /// <inheritdoc />
    public event Action<MidiConnectionState, string?>? StateChanged;
    /// <inheritdoc />
    public MidiConnectionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }
    /// <inheritdoc />
    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (_stateLock)
            {
                return _currentDevice;
            }
        }
    }

    /// <inheritdoc />
    public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
    {
        ArgumentNullException.ThrowIfNull(updatedDevice);
        lock (_stateLock)
        {
            if (!_disposed && _state == MidiConnectionState.Connected && _currentDevice is not null)
            {
                _currentDevice = updatedDevice;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices()
        => WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiInGetNumDevs(), isInput: true, ref _cachedDevices);

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (IsDisposedLocked())
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }

        IReadOnlyList<MidiDeviceInfo> devices = deviceIndex >= 0 ? GetDevices() : [];
        bool notifyPriorDisconnect, opened;
        (MidiConnectionState State, string? Message, long Version)? finalNotify;

        _lifecycleLock.Enter();
        try
        {
            opened = OpenLocked(deviceIndex, devices, out errorMessage, out notifyPriorDisconnect, out finalNotify);
        }
        finally { _lifecycleLock.Exit(); }

        if (notifyPriorDisconnect && !IsDisposedLocked())
        {
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }
        if (finalNotify is { } n && !IsDisposedLocked() && Volatile.Read(ref _stateVersion) == n.Version)
        {
            StateChanged?.Invoke(n.State, n.Message);
        }
        return opened;
    }

    private bool OpenLocked(
        int deviceIndex,
        IReadOnlyList<MidiDeviceInfo> devices,
        out string? errorMessage,
        out bool notifyPriorDisconnect,
        out (MidiConnectionState State, string? Message, long Version)? finalNotify)
    {
        notifyPriorDisconnect = false;
        finalNotify = null;
        if (IsDisposedLocked())
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }

        CloseInternalLocked(disposing: true, suppressNotifyIfAlreadyDisconnected: true, out notifyPriorDisconnect, out _);

        bool Fail(MidiConnectionState st, MidiDeviceInfo? dev, string msg, out string? err, out (MidiConnectionState State, string? Message, long Version)? notify)
        {
            err = msg;
            notify = SetStateLocked(st, dev, msg);
            return false;
        }

        if (deviceIndex < 0)
        {
            return Fail(MidiConnectionState.Error, null, $"Invalid MIDI input device index ({deviceIndex}).", out errorMessage, out finalNotify);
        }

        MidiDeviceInfo? targetDevice = null;
        for (int i = 0; i < devices.Count; i++)
        {
            if (devices[i].DeviceIndex == deviceIndex)
            {
                targetDevice = devices[i];
                break;
            }
        }
        if (targetDevice is null)
        {
            return Fail(MidiConnectionState.Error, null, $"MIDI input device at index {deviceIndex} is no longer available.", out errorMessage, out finalNotify);
        }
        if (!TrySetStateLocked(MidiConnectionState.Connecting, targetDevice, out _))
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }

        uint openResult = WinMmInterop.midiInOpen(out IntPtr handle, (uint)deviceIndex, _callback, IntPtr.Zero, WinMmInterop.CALLBACK_FUNCTION);
        if (openResult == WinMmInterop.MMSYSERR_ALLOCATED)
        {
            return Fail(MidiConnectionState.PortBusy, targetDevice, $"MIDI input device '{targetDevice.Name}' is already in use by another application. Close the other application and try again.", out errorMessage, out finalNotify);
        }

        if (openResult != WinMmInterop.MMSYSERR_NOERROR || handle == IntPtr.Zero)
        {
            return Fail(MidiConnectionState.Error, null, $"Could not open MIDI input '{targetDevice.Name}': {WinMmInterop.GetMidiInErrorText(openResult)}", out errorMessage, out finalNotify);
        }

        Interlocked.Increment(ref _nativeOpenHandleBalance);
        bool disposedBeforePublish;
        lock (_stateLock)
        {
            disposedBeforePublish = _disposed;
            if (!disposedBeforePublish)
            {
                _handle = handle;
                Volatile.Write(ref _activeCallbackHandle, handle);
                Interlocked.Increment(ref _callbackEpoch);
                Volatile.Write(ref _acceptingMessages, 1);
            }
        }

        if (disposedBeforePublish)
        {
            BestEffortCloseHandle(handle);
            errorMessage = "MIDI input was disposed while opening.";
            return false;
        }

        uint startResult = WinMmInterop.midiInStart(handle);
        if (startResult != WinMmInterop.MMSYSERR_NOERROR)
        {
            Volatile.Write(ref _acceptingMessages, 0);
            Volatile.Write(ref _activeCallbackHandle, IntPtr.Zero);
            Interlocked.Increment(ref _callbackEpoch);
            lock (_stateLock)
            {
                if (_handle == handle)
                {
                    _handle = IntPtr.Zero;
                }
            }
            WaitForInFlightCallbacks();
            BestEffortCloseHandle(handle);
            return Fail(MidiConnectionState.Error, null, $"Could not start MIDI input '{targetDevice.Name}': {WinMmInterop.GetMidiInErrorText(startResult)}", out errorMessage, out finalNotify);
        }

        if (!TrySetStateLocked(MidiConnectionState.Connected, targetDevice, out long ver))
        {
            CloseInternalLocked(disposing: false, suppressNotifyIfAlreadyDisconnected: true, out _, out _);
            errorMessage = "MIDI input was disposed while opening.";
            return false;
        }

        finalNotify = (MidiConnectionState.Connected, $"Connected to {targetDevice.Name}.", ver);
        errorMessage = null;
        return true;
    }

    /// <inheritdoc />
    public void Close() => CloseInternal(disposing: true);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        CloseInternal(disposing: true);
        GC.SuppressFinalize(this);
    }

    internal int NativeOpenHandleBalanceForTest => Volatile.Read(ref _nativeOpenHandleBalance);
    internal static bool TryParseShortMessage(uint rawMessage, long timestampTicks, out MidiInputEvent midiEvent)
        => MidiInputEvent.TryFromRawMessage(timestampTicks, rawMessage, out midiEvent);
    internal void SimulateNativeCallbackForTest(IntPtr hMidiIn, uint wMsg, UIntPtr dwParam1, UIntPtr dwParam2)
        => OnMidiInMessage(hMidiIn, wMsg, IntPtr.Zero, dwParam1, dwParam2);

    internal void SetSimulatedOpenStateForTest(IntPtr fakeHandle, MidiDeviceInfo device)
    {
        using ReentrantSpinGate.Scope lifecycleScope = _lifecycleLock.EnterScope();
        lock (_stateLock)
        {
            _handle = fakeHandle;
            _state = MidiConnectionState.Connected;
            _currentDevice = device;
            _stateVersion++;
            Volatile.Write(ref _activeCallbackHandle, fakeHandle);
            Interlocked.Increment(ref _callbackEpoch);
            Volatile.Write(ref _acceptingMessages, 1);
        }
    }

    private void OnMidiInMessage(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, UIntPtr dwParam1, UIntPtr dwParam2)
    {
        long epoch = Volatile.Read(ref _callbackEpoch);
        Interlocked.Increment(ref _inFlightCallbacks);
        try
        {
            if (wMsg == WinMmInterop.MIM_CLOSE || wMsg == WinMmInterop.MIM_ERROR)
            {
                IntPtr active = Volatile.Read(ref _activeCallbackHandle);
                if (active != IntPtr.Zero && hMidiIn == active && Volatile.Read(ref _callbackEpoch) == epoch
                    && Interlocked.CompareExchange(ref _acceptingMessages, 0, 1) == 1)
                {
                    _pendingDisconnects.Enqueue((hMidiIn, epoch, wMsg == WinMmInterop.MIM_ERROR));
                    ThreadPool.UnsafeQueueUserWorkItem(AsyncDisconnectCallback, this);
                }

                return;
            }

            if (wMsg != WinMmInterop.MIM_DATA)
            {
                return;
            }
            long timestampTicks = _clock.NowTicks;
            if (Volatile.Read(ref _acceptingMessages) == 0 || Volatile.Read(ref _callbackEpoch) != epoch)
            {
                return;
            }

            if (TryParseShortMessage(unchecked((uint)dwParam1.ToUInt64()), timestampTicks, out MidiInputEvent midiEvent)
                && Volatile.Read(ref _acceptingMessages) != 0 && Volatile.Read(ref _callbackEpoch) == epoch)
            {
                MessageReceived?.Invoke(midiEvent);
            }
        }
        catch (Exception ex) { AppLog.Error(LogCategory, "Unhandled exception in WinMM MIDI input callback.", ex); }
        finally { Interlocked.Decrement(ref _inFlightCallbacks); }
    }

    private void HandleAsyncDeviceDisconnect()
    {
        while (_pendingDisconnects.TryDequeue(out (IntPtr Handle, long Epoch, bool IsError) pending))
        {
            (MidiConnectionState State, string? Message, long Version)? notify = null;
            _lifecycleLock.Enter();
            try
            {
                if (IsDisposedLocked())
                {
                    _pendingDisconnects.Clear();
                    return;
                }
                lock (_stateLock)
                {
                    if (_disposed || _handle != pending.Handle || Volatile.Read(ref _callbackEpoch) != pending.Epoch)
                    {
                        continue;
                    }
                    Volatile.Write(ref _acceptingMessages, 0);
                    Volatile.Write(ref _activeCallbackHandle, IntPtr.Zero);
                    Interlocked.Increment(ref _callbackEpoch);
                    _handle = IntPtr.Zero;
                }

                WaitForInFlightCallbacks();
                BestEffortCloseHandle(pending.Handle);
                notify = SetStateLocked(
                    pending.IsError ? MidiConnectionState.Error : MidiConnectionState.Disconnected,
                    null,
                    pending.IsError ? "MIDI input encountered a driver error and was disconnected." : "MIDI input device was disconnected.");
            }
            finally { _lifecycleLock.Exit(); }

            if (notify is { } n && !IsDisposedLocked() && Volatile.Read(ref _stateVersion) == n.Version)
            {
                StateChanged?.Invoke(n.State, n.Message);
            }
        }
    }

    private void CloseInternal(bool disposing)
    {
        bool shouldNotify;
        long ver;
        _lifecycleLock.Enter();
        try
        {
            CloseInternalLocked(disposing, suppressNotifyIfAlreadyDisconnected: false, out shouldNotify, out ver);
        }
        finally { _lifecycleLock.Exit(); }
        if (shouldNotify && Volatile.Read(ref _stateVersion) == ver)
        {
            StateChanged?.Invoke(MidiConnectionState.Disconnected, null);
        }
    }

    private void CloseInternalLocked(bool disposing, bool suppressNotifyIfAlreadyDisconnected, out bool shouldNotify, out long version)
    {
        IntPtr handleToClose;
        shouldNotify = false;
        Volatile.Write(ref _acceptingMessages, 0);
        Volatile.Write(ref _activeCallbackHandle, IntPtr.Zero);
        Interlocked.Increment(ref _callbackEpoch);

        lock (_stateLock)
        {
            handleToClose = _handle;
            _handle = IntPtr.Zero;
            if (_state != MidiConnectionState.Disconnected || _currentDevice is not null)
            {
                _state = MidiConnectionState.Disconnected;
                _currentDevice = null;
                shouldNotify = disposing;
                _stateVersion++;
            }
            else if (!suppressNotifyIfAlreadyDisconnected)
            {
                shouldNotify = false;
            }
            version = _stateVersion;
        }

        if (handleToClose != IntPtr.Zero)
        {
            BestEffortCloseHandle(handleToClose);
        }
        WaitForInFlightCallbacks();
        _pendingDisconnects.Clear();
    }

    private void WaitForInFlightCallbacks()
    {
        if (Volatile.Read(ref _inFlightCallbacks) <= 0)
        {
            return;
        }
        long startTicks = Stopwatch.GetTimestamp();
        long timeoutTicks = (long)(Stopwatch.Frequency * (CallbackDrainTimeoutMs / 1000.0));
        var spin = default(SpinWait);
        while (Volatile.Read(ref _inFlightCallbacks) > 0 && Stopwatch.GetTimestamp() - startTicks < timeoutTicks)
        {
            spin.SpinOnce();
        }
    }

    private void BestEffortCloseHandle(IntPtr handle)
    {
        try
        {
            WarnOnError("midiInStop", WinMmInterop.midiInStop(handle));
            WarnOnError("midiInReset", WinMmInterop.midiInReset(handle));
            uint closeResult = WinMmInterop.midiInClose(handle);
            if (closeResult == WinMmInterop.MIDIERR_STILLPLAYING)
            {
                WarnOnError("Retry midiInReset", WinMmInterop.midiInReset(handle));
                closeResult = WinMmInterop.midiInClose(handle);
            }

            if (closeResult == WinMmInterop.MMSYSERR_NOERROR)
            {
                Interlocked.Decrement(ref _nativeOpenHandleBalance);
            }
            else
            {
                WarnOnError("midiInClose", closeResult);
            }
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Exception during best-effort WinMM MIDI input handle cleanup.", ex); }
    }

    private static void WarnOnError(string op, uint mmr)
    {
        if (mmr != WinMmInterop.MMSYSERR_NOERROR)
        {
            AppLog.Warn(LogCategory, $"{op} failed with MMRESULT {mmr} ({WinMmInterop.GetMidiInErrorText(mmr)}).");
        }
    }

    private bool IsDisposedLocked()
    {
        lock (_stateLock)
        {
            return _disposed;
        }
    }

    private (MidiConnectionState State, string? Message, long Version)? SetStateLocked(MidiConnectionState newState, MidiDeviceInfo? device, string? message)
        => TrySetStateLocked(newState, device, out long ver) ? (newState, message, ver) : null;

    private bool TrySetStateLocked(MidiConnectionState newState, MidiDeviceInfo? device, out long version)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                version = _stateVersion;
                return false;
            }
            _state = newState;
            _currentDevice = device;
            version = ++_stateVersion;
            return true;
        }
    }
}
