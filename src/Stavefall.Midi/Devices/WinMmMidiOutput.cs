using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Midi.Interop;

namespace Stavefall.Midi.Devices;

/// <summary>Windows Multimedia (<c>winmm.dll</c>) implementation of <see cref="IMidiOutput"/>.</summary>
public sealed class WinMmMidiOutput : WinMmMidiEndpointBase, IMidiOutput, IMidiOutputStatusNotifier
{
    private const string LogCategory = "WinMmMidiOutput";

    private readonly Lock _sendLock = new();
    private IntPtr _handle;
    private ushort _dirtyChannelsMask;
    private long _openEpoch;

    /// <summary>Finalizes the <see cref="WinMmMidiOutput"/> and releases any unclosed WinMM handle.</summary>
    ~WinMmMidiOutput() => CloseInternal();

    /// <inheritdoc />
    public IReadOnlyList<MidiDeviceInfo> GetDevices() =>
        WinMmDeviceListHelper.EnumerateWinMmDevices(WinMmInterop.midiOutGetNumDevs(), isInput: false, ref CachedDevices);

    /// <inheritdoc />
    public bool Open(int deviceIndex, out string? errorMessage)
    {
        if (IsDisposed)
        {
            errorMessage = "MIDI output has been disposed.";
            return false;
        }

        IReadOnlyList<MidiDeviceInfo> devices = deviceIndex >= 0 ? GetDevices() : [];
        using ReentrantSpinGate.Scope scope = LifecycleLock.EnterScope();
        CloseHandleLocked();

        bool Fail(MidiConnectionState st, MidiDeviceInfo? dev, string msg, out string? err, bool evenIfDisposed = false)
        {
            SetStateIfNotDisposed(st, dev, evenIfDisposed);
            err = msg;
            return false;
        }

        if (IsDisposed)
            return Fail(MidiConnectionState.Disconnected, null, "MIDI output has been disposed.", out errorMessage, evenIfDisposed: true);
        if (deviceIndex < 0)
            return Fail(MidiConnectionState.Error, null, $"Invalid MIDI output device index ({deviceIndex}).", out errorMessage);
        if (WinMmDeviceListHelper.FindByIndex(devices, deviceIndex) is not { } target)
            return Fail(MidiConnectionState.Error, null, $"MIDI output device at index {deviceIndex} is no longer available.", out errorMessage);
        if (!SetStateIfNotDisposed(MidiConnectionState.Connecting, target))
        {
            errorMessage = "MIDI output has been disposed.";
            return false;
        }

        uint openResult = WinMmInterop.midiOutOpen(out IntPtr handle, (uint)deviceIndex, IntPtr.Zero, IntPtr.Zero, WinMmInterop.CALLBACK_NULL);
        if (openResult == WinMmInterop.MMSYSERR_ALLOCATED)
            return Fail(MidiConnectionState.PortBusy, target, $"MIDI output device '{target.Name}' is already in use by another application. Close the other application and try again.", out errorMessage);
        if (openResult != WinMmInterop.MMSYSERR_NOERROR || handle == IntPtr.Zero)
            return Fail(MidiConnectionState.Error, null, $"Could not open MIDI output '{target.Name}': {WinMmInterop.GetMidiOutErrorText(openResult)}", out errorMessage);
        if (IsDisposed)
        {
            CloseOutputHandleBestEffort(handle, "concurrent dispose during open");
            errorMessage = "MIDI output was disposed while opening.";
            return false;
        }

        lock (_sendLock)
        {
            (_handle, _dirtyChannelsMask) = (handle, 0);
            Interlocked.Increment(ref _openEpoch);
        }
        if (!SetStateIfNotDisposed(MidiConnectionState.Connected, target))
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
    public void SendNoteOn(int channel, int note, int velocity) =>
        SendShortMessage((byte)(0x90 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(note, 0, 127), (byte)Math.Clamp(velocity, 0, 127));
    /// <inheritdoc />
    public void SendNoteOff(int channel, int note) =>
        SendShortMessage((byte)(0x80 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(note, 0, 127), 0);
    /// <inheritdoc />
    public void SendControlChange(int channel, int controller, int value) =>
        SendShortMessage((byte)(0xB0 | Math.Clamp(channel, 0, 15)), (byte)Math.Clamp(controller, 0, 127), (byte)Math.Clamp(value, 0, 127));

    /// <inheritdoc />
    public void SendAllNotesOff()
    {
        IntPtr failedHandle = IntPtr.Zero;
        long failedEpoch = 0;
        uint failedMmr = WinMmInterop.MMSYSERR_NOERROR;

        lock (_sendLock)
        {
            if (IsDisposed || _handle == IntPtr.Zero || _dirtyChannelsMask == 0)
                return;
            ushort mask = _dirtyChannelsMask;
            _dirtyChannelsMask = 0;
            for (int ch = 0; ch < 16; ch++)
            {
                if ((mask & (1 << ch)) == 0)
                    continue;
                uint mmr = SendCleanupCcs(_handle, (byte)(0xB0 | ch));
                if (mmr != WinMmInterop.MMSYSERR_NOERROR)
                {
                    (failedHandle, failedEpoch, _handle, failedMmr) = (_handle, Volatile.Read(ref _openEpoch), IntPtr.Zero, mmr);
                    break;
                }
            }
        }
        if (failedHandle != IntPtr.Zero)
            HandleSendFailure(failedHandle, failedEpoch, failedMmr);
    }

    /// <inheritdoc />
    public void Close() => CloseInternal();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref DisposedFlag, 1) == 0)
        {
            CloseInternal();
            GC.SuppressFinalize(this);
        }
    }

    internal static uint PackShortMessage(byte status, byte data1, byte data2) => (uint)(status | ((data1 & 0x7F) << 8) | ((data2 & 0x7F) << 16));

    internal void SetSimulatedOpenHandleForTest(IntPtr fakeHandle, MidiDeviceInfo device)
    {
        using ReentrantSpinGate.Scope scope = LifecycleLock.EnterScope();
        lock (_sendLock)
        {
            (_handle, _dirtyChannelsMask) = (fakeHandle, 0);
            Interlocked.Increment(ref _openEpoch);
        }
        lock (StateLock)
            (EndpointState, EndpointDevice) = (MidiConnectionState.Connected, device);
    }

    internal ushort DirtyChannelsMaskForTest
    {
        get
        {
            lock (_sendLock)
                return _dirtyChannelsMask;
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
                return;
            if ((status & 0xF0) is 0x90 or 0xB0)
                _dirtyChannelsMask |= (ushort)(1 << (status & 0x0F));
            mmr = WinMmInterop.midiOutShortMsg(_handle, PackShortMessage(status, data1, data2));
            if (mmr != WinMmInterop.MMSYSERR_NOERROR)
                (failedHandle, failedEpoch, _handle, _dirtyChannelsMask) = (_handle, Volatile.Read(ref _openEpoch), IntPtr.Zero, 0);
        }
        if (failedHandle != IntPtr.Zero)
            HandleSendFailure(failedHandle, failedEpoch, mmr);
    }

    private void HandleSendFailure(IntPtr failedHandle, long failedEpoch, uint mmr)
    {
        string deviceName = "MIDI output";
        bool shouldNotify = false;
        lock (StateLock)
        {
            if (!IsDisposed && Volatile.Read(ref _openEpoch) == failedEpoch)
            {
                deviceName = EndpointDevice?.Name ?? "MIDI output";
                (EndpointState, EndpointDevice, shouldNotify) = (MidiConnectionState.Error, null, true);
            }
        }
        CloseOutputHandleBestEffort(failedHandle, "send failure cleanup");
        if (shouldNotify)
            RaiseStateChanged(MidiConnectionState.Error, $"MIDI output '{deviceName}' failed ({WinMmInterop.GetMidiOutErrorText(mmr)}); using PCM metronome fallback.");
    }

    private static uint SendCleanupCcs(IntPtr handle, byte ccStatus, bool bestEffortLog = false)
    {
        ReadOnlySpan<byte> ccs = [64, 123, 120];
        for (int i = 0; i < ccs.Length; i++)
        {
            uint mmr = WinMmInterop.midiOutShortMsg(handle, PackShortMessage(ccStatus, ccs[i], 0));
            if (mmr != WinMmInterop.MMSYSERR_NOERROR)
            {
                if (!bestEffortLog)
                    return mmr;
                AppLog.Warn(LogCategory, $"Best-effort cleanup CC {ccs[i]} on channel {ccStatus & 0x0F} failed with MMRESULT {mmr} ({WinMmInterop.GetMidiOutErrorText(mmr)}).");
                if (mmr == WinMmInterop.MMSYSERR_INVALHANDLE)
                    return mmr;
            }
        }
        return WinMmInterop.MMSYSERR_NOERROR;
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
                    AppLog.Warn(LogCategory, $"Retry midiOutReset during {context} failed with MMRESULT {resetResult} ({WinMmInterop.GetMidiOutErrorText(resetResult)}).");
                closeResult = WinMmInterop.midiOutClose(handle);
            }
            if (closeResult != WinMmInterop.MMSYSERR_NOERROR)
                AppLog.Warn(LogCategory, $"midiOutClose during {context} failed with MMRESULT {closeResult} ({WinMmInterop.GetMidiOutErrorText(closeResult)}).");
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, $"Exception during midiOutClose ({context}).", ex);
        }
    }

    private void CloseInternal()
    {
        using ReentrantSpinGate.Scope scope = LifecycleLock.EnterScope();
        CloseHandleLocked();
        SetStateIfNotDisposed(MidiConnectionState.Disconnected, null, evenIfDisposed: true);
    }

    private void CloseHandleLocked()
    {
        IntPtr handle;
        ushort dirtyMask;
        lock (_sendLock)
        {
            (handle, _handle, dirtyMask, _dirtyChannelsMask) = (_handle, IntPtr.Zero, _dirtyChannelsMask, 0);
            Interlocked.Increment(ref _openEpoch);
        }
        if (handle == IntPtr.Zero)
            return;
        try
        {
            for (int ch = 0; ch < 16 && dirtyMask != 0; ch++)
            {
                if ((dirtyMask & (1 << ch)) != 0 && SendCleanupCcs(handle, (byte)(0xB0 | ch), bestEffortLog: true) == WinMmInterop.MMSYSERR_INVALHANDLE)
                    break;
            }
            uint resetResult = WinMmInterop.midiOutReset(handle);
            if (resetResult != WinMmInterop.MMSYSERR_NOERROR)
                AppLog.Warn(LogCategory, $"midiOutReset during close failed with MMRESULT {resetResult} ({WinMmInterop.GetMidiOutErrorText(resetResult)}).");
            CloseOutputHandleBestEffort(handle, "close");
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Exception during best-effort WinMM MIDI output handle cleanup.", ex);
        }
    }

    private bool SetStateIfNotDisposed(MidiConnectionState state, MidiDeviceInfo? device, bool evenIfDisposed = false)
    {
        lock (StateLock)
        {
            if (!evenIfDisposed && IsDisposed)
                return false;
            (EndpointState, EndpointDevice) = (state, device);
            return true;
        }
    }
}
