using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Windows Multimedia (<c>winmm.dll</c>) implementation of <see cref="IMidiOutput"/>.</summary>
public sealed class WinMmMidiOutput : IMidiOutput, IMidiOutputStatusNotifier, IMidiDeviceIndexUpdatable
{
    private const string LogCategory = "WinMmMidiOutput";

    private readonly ReentrantSpinGate _lifecycleLock = new();
    private readonly object _sendLock = new();
    private readonly object _stateLock = new();

    private IntPtr _handle;
    private ushort _dirtyChannelsMask;
    private long _openEpoch;
    private int _disposed;
    private MidiConnectionState _state = MidiConnectionState.Disconnected;
    private MidiDeviceInfo? _currentDevice;
    private IReadOnlyList<MidiDeviceInfo>? _cachedDevices;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Finalizes the <see cref="WinMmMidiOutput"/> and releases any unclosed WinMM handle.</summary>
    ~WinMmMidiOutput() => CloseInternal();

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
            if (!IsDisposed && _state == MidiConnectionState.Connected && _currentDevice is not null)
            {
                _currentDevice = updatedDevice;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices()
        => WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiOutGetNumDevs(), isInput: false, ref _cachedDevices);

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (IsDisposed)
        {
            errorMessage = "MIDI output has been disposed.";
            return false;
        }

        IReadOnlyList<MidiDeviceInfo> devices = deviceIndex >= 0 ? GetDevices() : [];
        using ReentrantSpinGate.Scope lifecycleScope = _lifecycleLock.EnterScope();
        CloseHandleLocked();

        bool Fail(MidiConnectionState st, MidiDeviceInfo? dev, string msg, out string? err, bool evenIfDisposed = false)
        {
            SetStateIfNotDisposed(st, dev, evenIfDisposed);
            err = msg;
            return false;
        }

        if (IsDisposed)
        {
            return Fail(MidiConnectionState.Disconnected, null, "MIDI output has been disposed.", out errorMessage, evenIfDisposed: true);
        }
        if (deviceIndex < 0)
        {
            return Fail(MidiConnectionState.Error, null, $"Invalid MIDI output device index ({deviceIndex}).", out errorMessage);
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
            return Fail(MidiConnectionState.Error, null, $"MIDI output device at index {deviceIndex} is no longer available.", out errorMessage);
        }
        if (!SetStateIfNotDisposed(MidiConnectionState.Connecting, targetDevice))
        {
            errorMessage = "MIDI output has been disposed.";
            return false;
        }

        uint openResult = WinMmInterop.midiOutOpen(out IntPtr handle, (uint)deviceIndex, IntPtr.Zero, IntPtr.Zero, WinMmInterop.CALLBACK_NULL);
        if (openResult == WinMmInterop.MMSYSERR_ALLOCATED)
        {
            return Fail(MidiConnectionState.PortBusy, targetDevice, $"MIDI output device '{targetDevice.Name}' is already in use by another application. Close the other application and try again.", out errorMessage);
        }

        if (openResult != WinMmInterop.MMSYSERR_NOERROR || handle == IntPtr.Zero)
        {
            return Fail(MidiConnectionState.Error, null, $"Could not open MIDI output '{targetDevice.Name}': {WinMmInterop.GetMidiOutErrorText(openResult)}", out errorMessage);
        }

        if (IsDisposed)
        {
            CloseOutputHandleBestEffort(handle, "concurrent dispose during open");
            errorMessage = "MIDI output was disposed while opening.";
            return false;
        }

        lock (_sendLock)
        {
            _handle = handle;
            _dirtyChannelsMask = 0;
            Interlocked.Increment(ref _openEpoch);
        }

        if (!SetStateIfNotDisposed(MidiConnectionState.Connected, targetDevice))
        {
            SetStateIfNotDisposed(MidiConnectionState.Disconnected, null, evenIfDisposed: true);
            CloseHandleLocked();
            errorMessage = "MIDI output was disposed while opening.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    /// <inheritdoc />
    public void SendNoteOn(int channel, int note, int velocity)
        => SendShortMessage((byte)(0x90 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(note, 0, 127), (byte)Math.Clamp(velocity, 0, 127));
    /// <inheritdoc />
    public void SendNoteOff(int channel, int note)
        => SendShortMessage((byte)(0x80 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(note, 0, 127), 0);
    /// <inheritdoc />
    public void SendControlChange(int channel, int controller, int value)
        => SendShortMessage((byte)(0xB0 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(controller, 0, 127), (byte)Math.Clamp(value, 0, 127));

    /// <inheritdoc />
    public void SendAllNotesOff()
    {
        IntPtr failedHandle = IntPtr.Zero;
        long failedEpoch = 0;
        uint failedMmr = WinMmInterop.MMSYSERR_NOERROR;

        lock (_sendLock)
        {
            if (IsDisposed || _handle == IntPtr.Zero || _dirtyChannelsMask == 0)
            {
                return;
            }
            ushort mask = _dirtyChannelsMask;
            _dirtyChannelsMask = 0;

            for (int ch = 0; ch < 16; ch++)
            {
                if ((mask & (1 << ch)) == 0)
                {
                    continue;
                }
                uint mmr = SendCleanupCcs(_handle, (byte)(0xB0 | ch));
                if (mmr != WinMmInterop.MMSYSERR_NOERROR)
                {
                    failedHandle = _handle;
                    failedEpoch = Volatile.Read(ref _openEpoch);
                    _handle = IntPtr.Zero;
                    failedMmr = mmr;
                    break;
                }
            }
        }

        if (failedHandle != IntPtr.Zero)
        {
            HandleSendFailure(failedHandle, failedEpoch, failedMmr);
        }
    }

    /// <inheritdoc />
    public void Close() => CloseInternal();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            CloseInternal();
            GC.SuppressFinalize(this);
        }
    }

    internal static uint PackShortMessage(byte status, byte data1, byte data2) => (uint)(status | ((data1 & 0x7F) << 8) | ((data2 & 0x7F) << 16));

    internal void SetSimulatedOpenHandleForTest(IntPtr fakeHandle, MidiDeviceInfo device)
    {
        using ReentrantSpinGate.Scope lifecycleScope = _lifecycleLock.EnterScope();
        lock (_sendLock)
        {
            _handle = fakeHandle;
            _dirtyChannelsMask = 0;
            Interlocked.Increment(ref _openEpoch);
        }
        lock (_stateLock)
        {
            _state = MidiConnectionState.Connected;
            _currentDevice = device;
        }
    }

    internal ushort DirtyChannelsMaskForTest
    {
        get
        {
            lock (_sendLock)
            {
                return _dirtyChannelsMask;
            }
        }
    }

    private void SendShortMessage(byte status, byte data1, byte data2)
    {
        IntPtr failedHandle = IntPtr.Zero;
        long failedEpoch = 0;
        uint mmr = WinMmInterop.MMSYSERR_NOERROR;

        lock (_sendLock)
        {
            if (IsDisposed || _handle == IntPtr.Zero)
            {
                return;
            }
            if ((status & 0xF0) is 0x90 or 0xB0)
            {
                _dirtyChannelsMask |= (ushort)(1 << (status & 0x0F));
            }
            mmr = WinMmInterop.midiOutShortMsg(_handle, PackShortMessage(status, data1, data2));
            if (mmr != WinMmInterop.MMSYSERR_NOERROR)
            {
                failedHandle = _handle;
                failedEpoch = Volatile.Read(ref _openEpoch);
                _handle = IntPtr.Zero;
                _dirtyChannelsMask = 0;
            }
        }

        if (failedHandle != IntPtr.Zero)
        {
            HandleSendFailure(failedHandle, failedEpoch, mmr);
        }
    }

    private void HandleSendFailure(IntPtr failedHandle, long failedEpoch, uint mmr)
    {
        string deviceName = "MIDI output";
        bool shouldNotify = false;
        lock (_stateLock)
        {
            if (!IsDisposed && Volatile.Read(ref _openEpoch) == failedEpoch)
            {
                deviceName = _currentDevice?.Name ?? "MIDI output";
                _state = MidiConnectionState.Error;
                _currentDevice = null;
                shouldNotify = true;
            }
        }

        CloseOutputHandleBestEffort(failedHandle, "send failure cleanup");
        if (shouldNotify)
        {
            StateChanged?.Invoke(MidiConnectionState.Error, $"MIDI output '{deviceName}' failed ({WinMmInterop.GetMidiOutErrorText(mmr)}); using PCM metronome fallback.");
        }
    }

    private static uint SendCleanupCcs(IntPtr handle, byte ccStatus)
    {
        uint mmr = WinMmInterop.midiOutShortMsg(handle, PackShortMessage(ccStatus, 64, 0));
        if (mmr == WinMmInterop.MMSYSERR_NOERROR)
        {
            mmr = WinMmInterop.midiOutShortMsg(handle, PackShortMessage(ccStatus, 123, 0));
        }
        if (mmr == WinMmInterop.MMSYSERR_NOERROR)
        {
            mmr = WinMmInterop.midiOutShortMsg(handle, PackShortMessage(ccStatus, 120, 0));
        }
        return mmr;
    }

    private static void SendAllNotesOffDirtyChannelsBestEffort(IntPtr handle, ushort dirtyMask)
    {
        for (int ch = 0; ch < 16; ch++)
        {
            if ((dirtyMask & (1 << ch)) == 0)
            {
                continue;
            }
            byte ccStatus = (byte)(0xB0 | ch);
            if (!TrySendCleanupCc(handle, ccStatus, 64, ch) || !TrySendCleanupCc(handle, ccStatus, 123, ch) || !TrySendCleanupCc(handle, ccStatus, 120, ch))
            {
                break;
            }
        }
    }

    private static bool TrySendCleanupCc(IntPtr handle, byte ccStatus, byte cc, int channel)
    {
        uint mmr = WinMmInterop.midiOutShortMsg(handle, PackShortMessage(ccStatus, cc, 0));
        if (mmr == WinMmInterop.MMSYSERR_NOERROR)
        {
            return true;
        }
        AppLog.Warn(LogCategory, $"Best-effort cleanup CC {cc} on channel {channel} failed with MMRESULT {mmr} ({WinMmInterop.GetMidiOutErrorText(mmr)}).");
        return mmr != WinMmInterop.MMSYSERR_INVALHANDLE;
    }

    private static void CloseOutputHandleBestEffort(IntPtr handle, string context)
    {
        try
        {
            uint closeResult = WinMmInterop.midiOutClose(handle);
            if (closeResult == WinMmInterop.MIDIERR_STILLPLAYING)
            {
                uint resetResult = WinMmInterop.midiOutReset(handle);
                if (resetResult != WinMmInterop.MMSYSERR_NOERROR)
                {
                    AppLog.Warn(LogCategory, $"Retry midiOutReset during {context} failed with MMRESULT {resetResult} ({WinMmInterop.GetMidiOutErrorText(resetResult)}).");
                }
                closeResult = WinMmInterop.midiOutClose(handle);
            }

            if (closeResult != WinMmInterop.MMSYSERR_NOERROR)
            {
                AppLog.Warn(LogCategory, $"midiOutClose during {context} failed with MMRESULT {closeResult} ({WinMmInterop.GetMidiOutErrorText(closeResult)}).");
            }
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, $"Exception during midiOutClose ({context}).", ex); }
    }

    private void CloseInternal()
    {
        using ReentrantSpinGate.Scope lifecycleScope = _lifecycleLock.EnterScope();
        CloseHandleLocked();
        SetStateIfNotDisposed(MidiConnectionState.Disconnected, null, evenIfDisposed: true);
    }

    private void CloseHandleLocked()
    {
        IntPtr handle;
        ushort dirtyMask;
        lock (_sendLock)
        {
            handle = _handle;
            _handle = IntPtr.Zero;
            dirtyMask = _dirtyChannelsMask;
            _dirtyChannelsMask = 0;
            Interlocked.Increment(ref _openEpoch);
        }
        if (handle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (dirtyMask != 0)
            {
                SendAllNotesOffDirtyChannelsBestEffort(handle, dirtyMask);
            }
            uint resetResult = WinMmInterop.midiOutReset(handle);
            if (resetResult != WinMmInterop.MMSYSERR_NOERROR)
            {
                AppLog.Warn(LogCategory, $"midiOutReset during close failed with MMRESULT {resetResult} ({WinMmInterop.GetMidiOutErrorText(resetResult)}).");
            }
            CloseOutputHandleBestEffort(handle, "close");
        }
        catch (Exception ex) { AppLog.Warn(LogCategory, "Exception during best-effort WinMM MIDI output handle cleanup.", ex); }
    }

    private bool SetStateIfNotDisposed(MidiConnectionState state, MidiDeviceInfo? device, bool evenIfDisposed = false)
    {
        lock (_stateLock)
        {
            if (!evenIfDisposed && IsDisposed)
            {
                return false;
            }
            _state = state;
            _currentDevice = device;
            return true;
        }
    }
}
