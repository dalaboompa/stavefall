using System.Collections.Concurrent;
using System.Diagnostics;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Timing;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Shared state-lock, lifecycle-gate, and device-enumeration base for WinMM MIDI input and output endpoints.</summary>
public abstract class WinMmMidiEndpointBase : IMidiDeviceIndexUpdatable
{
    private protected readonly ReentrantSpinGate LifecycleLock = new();
    private protected readonly Lock StateLock = new();
    private protected MidiConnectionState EndpointState = MidiConnectionState.Disconnected;
    private protected MidiDeviceInfo? EndpointDevice;
    private protected IReadOnlyList<MidiDeviceInfo>? CachedDevices;
    private protected int DisposedFlag;

    private protected bool IsDisposed => Volatile.Read(ref DisposedFlag) != 0;

    /// <summary>Raised when the endpoint connection state changes.</summary>
    public event Action<MidiConnectionState, string?>? StateChanged;

    /// <summary>Gets the current connection state of this endpoint.</summary>
    public MidiConnectionState State
    {
        get
        {
            lock (StateLock)
                return EndpointState;
        }
    }

    /// <summary>Gets the currently selected or open MIDI device, if any.</summary>
    public MidiDeviceInfo? CurrentDevice
    {
        get
        {
            lock (StateLock)
                return EndpointDevice;
        }
    }

    /// <inheritdoc />
    public void UpdateCurrentDeviceInfo(MidiDeviceInfo updatedDevice)
    {
        ArgumentNullException.ThrowIfNull(updatedDevice);
        lock (StateLock)
        {
            if (!IsDisposed && EndpointState == MidiConnectionState.Connected && EndpointDevice is not null)
                EndpointDevice = updatedDevice;
        }
    }

    private protected void RaiseStateChanged(MidiConnectionState state, string? message) => StateChanged?.Invoke(state, message);
}

/// <summary>Windows Multimedia (<c>winmm.dll</c>) implementation of <see cref="IMidiInput"/>.</summary>
public sealed class WinMmMidiInput : WinMmMidiEndpointBase, IMidiInput
{
    /// <summary>Number of consecutive <c>MIM_ERROR</c> callbacks without valid data before tearing down the port.</summary>
    public const int ConsecutiveErrorThreshold = 16;

    private const string LogCategory = "WinMmMidiInput";
    private const double CallbackDrainTimeoutMs = 250.0;
    private static readonly WaitCallback AsyncDisconnectCallback = static state => ((WinMmMidiInput)state!).HandleAsyncDeviceDisconnect();

    private readonly IPracticeClock _clock;
    private readonly WinMmInterop.MidiInProc _callback;
    private readonly ConcurrentQueue<(IntPtr Handle, long Epoch, bool IsError)> _pendingDisconnects = new();
    private IntPtr _handle, _activeCallbackHandle;
    private int _acceptingMessages, _inFlightCallbacks, _nativeOpenHandleBalance, _consecutiveMimErrors;
    private long _callbackEpoch, _stateVersion;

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
    public IReadOnlyList<MidiDeviceInfo> GetDevices() =>
        WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiInGetNumDevs(), isInput: true, ref CachedDevices);

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (IsDisposed)
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }

        IReadOnlyList<MidiDeviceInfo> devices = deviceIndex >= 0 ? GetDevices() : [];
        bool notifyPriorDisconnect, opened;
        (MidiConnectionState State, string? Message, long Version)? finalNotify;
        using (LifecycleLock.EnterScope())
            opened = OpenLocked(deviceIndex, devices, out errorMessage, out notifyPriorDisconnect, out finalNotify);

        if (notifyPriorDisconnect && !IsDisposed)
            RaiseStateChanged(MidiConnectionState.Disconnected, null);
        if (finalNotify is { } n && !IsDisposed && Volatile.Read(ref _stateVersion) == n.Version)
            RaiseStateChanged(n.State, n.Message);
        return opened;
    }

    /// <inheritdoc />
    public void Close() => CloseInternal(disposing: true);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref DisposedFlag, 1) == 0)
        {
            CloseInternal(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    internal int NativeOpenHandleBalanceForTest => Volatile.Read(ref _nativeOpenHandleBalance);
    internal static bool TryParseShortMessage(uint rawMessage, long timestampTicks, out MidiInputEvent midiEvent) =>
        MidiInputEvent.TryFromRawMessage(timestampTicks, rawMessage, out midiEvent);
    internal void SimulateNativeCallbackForTest(IntPtr hMidiIn, uint wMsg, UIntPtr dwParam1, UIntPtr dwParam2) =>
        OnMidiInMessage(hMidiIn, wMsg, IntPtr.Zero, dwParam1, dwParam2);

    internal void SetSimulatedOpenStateForTest(IntPtr fakeHandle, MidiDeviceInfo device)
    {
        using ReentrantSpinGate.Scope scope = LifecycleLock.EnterScope();
        lock (StateLock)
        {
            (_handle, EndpointState, EndpointDevice) = (fakeHandle, MidiConnectionState.Connected, device);
            _stateVersion++;
            Volatile.Write(ref _activeCallbackHandle, fakeHandle);
            Interlocked.Increment(ref _callbackEpoch);
            Volatile.Write(ref _consecutiveMimErrors, 0);
            Volatile.Write(ref _acceptingMessages, 1);
        }
    }

    private bool OpenLocked(
        int deviceIndex, IReadOnlyList<MidiDeviceInfo> devices, out string? errorMessage,
        out bool notifyPriorDisconnect, out (MidiConnectionState State, string? Message, long Version)? finalNotify)
    {
        notifyPriorDisconnect = false;
        finalNotify = null;
        if (IsDisposed)
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }
        CloseInternalLocked(disposing: true, out notifyPriorDisconnect, out _);

        bool Fail(MidiConnectionState st, MidiDeviceInfo? dev, string msg, out string? err, out (MidiConnectionState State, string? Message, long Version)? notify)
        {
            err = msg;
            notify = SetStateLocked(st, dev, msg);
            return false;
        }

        if (deviceIndex < 0)
            return Fail(MidiConnectionState.Error, null, $"Invalid MIDI input device index ({deviceIndex}).", out errorMessage, out finalNotify);
        if (WinMmDeviceListHelper.FindByIndex(devices, deviceIndex) is not { } target)
            return Fail(MidiConnectionState.Error, null, $"MIDI input device at index {deviceIndex} is no longer available.", out errorMessage, out finalNotify);
        if (!TrySetStateLocked(MidiConnectionState.Connecting, target, out _))
        {
            errorMessage = "MIDI input has been disposed.";
            return false;
        }

        uint openResult = WinMmInterop.midiInOpen(out IntPtr handle, (uint)deviceIndex, _callback, IntPtr.Zero, WinMmInterop.CALLBACK_FUNCTION);
        if (openResult == WinMmInterop.MMSYSERR_ALLOCATED)
            return Fail(MidiConnectionState.PortBusy, target, $"MIDI input device '{target.Name}' is already in use by another application. Close the other application and try again.", out errorMessage, out finalNotify);
        if (openResult != WinMmInterop.MMSYSERR_NOERROR || handle == IntPtr.Zero)
            return Fail(MidiConnectionState.Error, null, $"Could not open MIDI input '{target.Name}': {WinMmInterop.GetMidiInErrorText(openResult)}", out errorMessage, out finalNotify);

        Interlocked.Increment(ref _nativeOpenHandleBalance);
        bool disposedBeforePublish;
        lock (StateLock)
        {
            disposedBeforePublish = IsDisposed;
            if (!disposedBeforePublish)
            {
                _handle = handle;
                Volatile.Write(ref _activeCallbackHandle, handle);
                Interlocked.Increment(ref _callbackEpoch);
                Volatile.Write(ref _consecutiveMimErrors, 0);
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
            InvalidateCallbacks();
            lock (StateLock)
            {
                if (_handle == handle)
                    _handle = IntPtr.Zero;
            }
            WaitForInFlightCallbacks();
            BestEffortCloseHandle(handle);
            return Fail(MidiConnectionState.Error, null, $"Could not start MIDI input '{target.Name}': {WinMmInterop.GetMidiInErrorText(startResult)}", out errorMessage, out finalNotify);
        }

        if (!TrySetStateLocked(MidiConnectionState.Connected, target, out long ver))
        {
            CloseInternalLocked(disposing: false, out _, out _);
            errorMessage = "MIDI input was disposed while opening.";
            return false;
        }

        finalNotify = (MidiConnectionState.Connected, $"Connected to {target.Name}.", ver);
        errorMessage = null;
        return true;
    }

    private void OnMidiInMessage(IntPtr hMidiIn, uint wMsg, IntPtr dwInstance, UIntPtr dwParam1, UIntPtr dwParam2)
    {
        long epoch = Volatile.Read(ref _callbackEpoch);
        Interlocked.Increment(ref _inFlightCallbacks);
        try
        {
            if (wMsg == WinMmInterop.MIM_CLOSE)
            {
                IntPtr active = Volatile.Read(ref _activeCallbackHandle);
                if (active != IntPtr.Zero && hMidiIn == active && Volatile.Read(ref _callbackEpoch) == epoch
                    && Interlocked.CompareExchange(ref _acceptingMessages, 0, 1) == 1)
                {
                    _pendingDisconnects.Enqueue((hMidiIn, epoch, false));
                    ThreadPool.UnsafeQueueUserWorkItem(AsyncDisconnectCallback, this);
                }
                return;
            }
            if (wMsg == WinMmInterop.MIM_ERROR)
            {
                IntPtr active = Volatile.Read(ref _activeCallbackHandle);
                if (active != IntPtr.Zero && hMidiIn == active && Volatile.Read(ref _callbackEpoch) == epoch
                    && Volatile.Read(ref _acceptingMessages) != 0)
                {
                    int consecutive = Interlocked.Increment(ref _consecutiveMimErrors);
                    if (consecutive == 1)
                        AppLog.Warn(LogCategory, "Transient WinMM MIM_ERROR received; keeping MIDI input open unless errors persist.");
                    if (consecutive >= ConsecutiveErrorThreshold
                        && Interlocked.CompareExchange(ref _acceptingMessages, 0, 1) == 1)
                    {
                        _pendingDisconnects.Enqueue((hMidiIn, epoch, true));
                        ThreadPool.UnsafeQueueUserWorkItem(AsyncDisconnectCallback, this);
                    }
                }
                return;
            }
            if (wMsg != WinMmInterop.MIM_DATA)
                return;

            if (Volatile.Read(ref _consecutiveMimErrors) != 0)
                Volatile.Write(ref _consecutiveMimErrors, 0);

            long timestampTicks = _clock.NowTicks;
            if (Volatile.Read(ref _acceptingMessages) != 0 && Volatile.Read(ref _callbackEpoch) == epoch
                && TryParseShortMessage(unchecked((uint)dwParam1.ToUInt64()), timestampTicks, out MidiInputEvent evt)
                && Volatile.Read(ref _acceptingMessages) != 0 && Volatile.Read(ref _callbackEpoch) == epoch)
                MessageReceived?.Invoke(evt);
        }
        catch (Exception ex)
        {
            AppLog.Error(LogCategory, "Unhandled exception in WinMM MIDI input callback.", ex);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightCallbacks);
        }
    }

    private void HandleAsyncDeviceDisconnect()
    {
        while (_pendingDisconnects.TryDequeue(out (IntPtr Handle, long Epoch, bool IsError) pending))
        {
            (MidiConnectionState State, string? Message, long Version)? notify = null;
            using (LifecycleLock.EnterScope())
            {
                if (IsDisposed)
                {
                    _pendingDisconnects.Clear();
                    return;
                }
                lock (StateLock)
                {
                    if (IsDisposed || _handle != pending.Handle || Volatile.Read(ref _callbackEpoch) != pending.Epoch)
                        continue;
                    InvalidateCallbacks();
                    _handle = IntPtr.Zero;
                }
                WaitForInFlightCallbacks();
                BestEffortCloseHandle(pending.Handle);
                notify = SetStateLocked(
                    pending.IsError ? MidiConnectionState.Error : MidiConnectionState.Disconnected, null,
                    pending.IsError ? "MIDI input encountered a driver error and was disconnected." : "MIDI input device was disconnected.");
            }
            if (notify is { } n && !IsDisposed && Volatile.Read(ref _stateVersion) == n.Version)
                RaiseStateChanged(n.State, n.Message);
        }
    }

    private void CloseInternal(bool disposing)
    {
        bool shouldNotify;
        long ver;
        using (LifecycleLock.EnterScope())
            CloseInternalLocked(disposing, out shouldNotify, out ver);
        if (shouldNotify && Volatile.Read(ref _stateVersion) == ver)
            RaiseStateChanged(MidiConnectionState.Disconnected, null);
    }

    private void CloseInternalLocked(bool disposing, out bool shouldNotify, out long version)
    {
        IntPtr handleToClose;
        shouldNotify = false;
        InvalidateCallbacks();
        lock (StateLock)
        {
            (handleToClose, _handle) = (_handle, IntPtr.Zero);
            if (EndpointState != MidiConnectionState.Disconnected || EndpointDevice is not null)
            {
                (EndpointState, EndpointDevice, shouldNotify) = (MidiConnectionState.Disconnected, null, disposing);
                _stateVersion++;
            }
            version = _stateVersion;
        }
        if (handleToClose != IntPtr.Zero)
            BestEffortCloseHandle(handleToClose);
        WaitForInFlightCallbacks();
        _pendingDisconnects.Clear();
    }

    private void InvalidateCallbacks()
    {
        Volatile.Write(ref _acceptingMessages, 0);
        Volatile.Write(ref _activeCallbackHandle, IntPtr.Zero);
        Volatile.Write(ref _consecutiveMimErrors, 0);
        Interlocked.Increment(ref _callbackEpoch);
    }

    private void WaitForInFlightCallbacks()
    {
        if (Volatile.Read(ref _inFlightCallbacks) <= 0)
            return;
        long startTicks = Stopwatch.GetTimestamp(), timeoutTicks = (long)(Stopwatch.Frequency * (CallbackDrainTimeoutMs / 1000.0));
        var spin = default(SpinWait);
        while (Volatile.Read(ref _inFlightCallbacks) > 0 && Stopwatch.GetTimestamp() - startTicks < timeoutTicks)
            spin.SpinOnce();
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
                Interlocked.Decrement(ref _nativeOpenHandleBalance);
            else
                WarnOnError("midiInClose", closeResult);
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Exception during best-effort WinMM MIDI input handle cleanup.", ex);
        }
    }

    private static void WarnOnError(string op, uint mmr)
    {
        if (mmr != WinMmInterop.MMSYSERR_NOERROR)
            AppLog.Warn(LogCategory, $"{op} failed with MMRESULT {mmr} ({WinMmInterop.GetMidiInErrorText(mmr)}).");
    }

    private (MidiConnectionState State, string? Message, long Version)? SetStateLocked(MidiConnectionState newState, MidiDeviceInfo? device, string? message) =>
        TrySetStateLocked(newState, device, out long ver) ? (newState, message, ver) : null;

    private bool TrySetStateLocked(MidiConnectionState newState, MidiDeviceInfo? device, out long version)
    {
        lock (StateLock)
        {
            if (IsDisposed)
            {
                version = _stateVersion;
                return false;
            }
            (EndpointState, EndpointDevice, version) = (newState, device, ++_stateVersion);
            return true;
        }
    }
}
