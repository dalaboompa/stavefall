using System.Runtime.InteropServices;
using Stavefall.Core.Diagnostics;

namespace Stavefall.App.Audio;

/// <summary>Identifies the active audio output backend used by <see cref="WasapiAudioOutput"/>.</summary>
public enum AudioOutputBackendKind
{
    /// <summary>Audio output is stopped.</summary>
    None = 0,
    /// <summary>Windows WASAPI shared-mode event-driven (~20 ms) output.</summary>
    WasapiEventDriven = 1,
    /// <summary>Windows WASAPI shared-mode timer/polling output.</summary>
    WasapiPolling = 2,
    /// <summary>Windows Multimedia (<c>winmm.dll</c>) <c>waveOut</c> fallback output.</summary>
    WinMmWaveOut = 3,
    /// <summary>Headless / no-endpoint safe null audio sink.</summary>
    NullSink = 4
}

/// <summary>
/// Manages low-latency shared-mode WASAPI audio output with automatic fallback to
/// WASAPI polling, <c>winmm.dll</c> <c>waveOut</c>, and a headless-safe null sink,
/// including transparent recovery on default-device changes or device invalidation.
/// </summary>
public sealed class WasapiAudioOutput : IDisposable
{
    private const string LogCategory = "WasapiAudioOutput";
    private const int DataFlowRender = 0, RoleConsole = 0, AudioClientShareModeShared = 0;
    private const uint StreamFlagsEvent = 0x00040000u, StreamFlagsNoPersist = 0x00080000u, StreamFlagsAutoConvert = 0x88000000u, ClsCtxAll = 23;
    private const int AudclntEInvalidate = unchecked((int)0x88890004), AudclntEServiceNotRunning = unchecked((int)0x88890010), ErrorNotFound = unchecked((int)0x80070490);
    private const long TargetBufferDuration100Ns = 200_000;
    private const int FallbackSampleRate = 48000, WaveOutBufferCount = 3, WaveOutBufferFrames = 1024;
    private const ushort WaveFormatTagPcm = 1, WaveFormatTagIeeeFloat = 3, WaveFormatTagExtensible = 0xFFFE;
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private readonly AudioMixer _mixer;
    private readonly bool _forceNullSink, _allowWasapi, _allowWaveOut;
    private readonly Lock _lifecycleLock = new();
    private CancellationTokenSource? _cts;
    private Thread? _audioThread;
    private EventWaitHandle? _audioWakeEvent;
    private int _deviceInvalidated, _sampleRate, _channels = 2;
    private volatile bool _disposed;
    private bool _loggedFallbackWarning;
    private AudioOutputBackendKind _activeBackend = AudioOutputBackendKind.None;
    private string? _lastWarning;
    private long _reinitCount;

    /// <summary>Initializes a new <see cref="WasapiAudioOutput"/> bound to <paramref name="mixer"/>.</summary>
    public WasapiAudioOutput(AudioMixer mixer, bool forceNullSink = false, bool allowWasapi = true, bool allowWaveOut = true)
    {
        _mixer = mixer ?? throw new ArgumentNullException(nameof(mixer));
        _forceNullSink = forceNullSink;
        _allowWasapi = allowWasapi;
        _allowWaveOut = allowWaveOut;
        _sampleRate = mixer.SampleRate;
    }

    /// <summary>Raised when the active backend or running state changes.</summary>
    public event Action<AudioOutputBackendKind>? BackendChanged;
    /// <summary>Gets the currently active audio backend.</summary>
    public AudioOutputBackendKind ActiveBackend
    {
        get
        {
            lock (_lifecycleLock)
                return _activeBackend;
        }
    }

    /// <summary>Gets a value indicating whether audio output is currently active.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _activeBackend != AudioOutputBackendKind.None && !_disposed;
        }
    }

    /// <summary>Gets the active sample rate in Hz.</summary>
    public int SampleRate
    {
        get
        {
            lock (_lifecycleLock)
                return _sampleRate;
        }
    }

    /// <summary>Gets the active channel count (always stereo = 2).</summary>
    public int Channels
    {
        get
        {
            lock (_lifecycleLock)
                return _channels;
        }
    }

    /// <summary>Gets the most recent non-fatal fallback or device warning, if any.</summary>
    public string? LastWarning
    {
        get
        {
            lock (_lifecycleLock)
                return _lastWarning;
        }
    }
    /// <summary>Gets the number of transparent device reinitializations performed since startup.</summary>
    public long ReinitializeCount => Interlocked.Read(ref _reinitCount);

    /// <summary>Starts audio output with automatic fallback from WASAPI to waveOut to headless null sink.</summary>
    public bool Start()
    {
        AudioOutputBackendKind published;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return false;
            if (_activeBackend != AudioOutputBackendKind.None)
                return true;

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            Interlocked.Exchange(ref _deviceInvalidated, 0);

            AudioOutputBackendKind selected = _forceNullSink || !OperatingSystem.IsWindows()
                ? AudioOutputBackendKind.NullSink
                : _allowWasapi ? AudioOutputBackendKind.WasapiEventDriven
                : _allowWaveOut ? AudioOutputBackendKind.WinMmWaveOut : AudioOutputBackendKind.NullSink;

            if (selected == AudioOutputBackendKind.NullSink)
            {
                EnterNullSinkLocked(_forceNullSink || !OperatingSystem.IsWindows()
                    ? "Headless/null audio sink active."
                    : "No usable Windows audio endpoint detected; using safe null audio sink.");
                published = _activeBackend;
            }
            else
            {
                _activeBackend = published = selected;
                _channels = 2;
                _sampleRate = _mixer.SampleRate;
                _audioWakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                _audioThread = new Thread(() => RunAudioPump(token))
                {
                    Name = "Stavefall.AudioOutput",
                    IsBackground = true,
                    Priority = ThreadPriority.Highest
                };
                _audioThread.Start();
            }
        }

        BackendChanged?.Invoke(published);
        return true;
    }

    /// <summary>Stops audio output cleanly and releases native audio handles.</summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        EventWaitHandle? wakeEvent;
        bool changed;
        lock (_lifecycleLock)
        {
            (cts, _cts, thread, _audioThread, wakeEvent, _audioWakeEvent) = (_cts, null, _audioThread, null, _audioWakeEvent, null);
            changed = _activeBackend != AudioOutputBackendKind.None;
            _activeBackend = AudioOutputBackendKind.None;
        }

        IgnoreDisposed(() => cts?.Cancel());
        IgnoreDisposed(() => wakeEvent?.Set());
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(TimeSpan.FromSeconds(2));
        cts?.Dispose();
        wakeEvent?.Dispose();
        if (changed)
            BackendChanged?.Invoke(AudioOutputBackendKind.None);
    }

    /// <summary>Simulates a default-device change or <c>AUDCLNT_E_DEVICE_INVALIDATED</c> event for deterministic testing.</summary>
    public void NotifyDefaultDeviceChanged()
    {
        Interlocked.Exchange(ref _deviceInvalidated, 1);
        IgnoreDisposed(() => _audioWakeEvent?.Set());
    }

    /// <summary>Renders <paramref name="frameCount"/> frames from the shared <see cref="AudioMixer"/> into <paramref name="destination"/>.</summary>
    public void RenderFrames(Span<float> destination, int frameCount) => _mixer.Mix(destination, frameCount);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Stop();
    }

    private void EnterNullSinkLocked(string warning)
    {
        _activeBackend = AudioOutputBackendKind.NullSink;
        _sampleRate = _mixer.SampleRate;
        _channels = 2;
        _lastWarning = warning;
        if (!_loggedFallbackWarning)
        {
            _loggedFallbackWarning = true;
            AppLog.Warn(LogCategory, warning);
        }
    }

    private void RunAudioPump(CancellationToken token)
    {
        int[] backoffMs = [50, 100, 250, 500];
        int failIdx = 0;
        while (!token.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _deviceInvalidated, 0);
            if (_allowWasapi)
            {
                WasapiLoopOutcome outcome = TryRunWasapiSession(eventDriven: true, token);
                if (!token.IsCancellationRequested && outcome == WasapiLoopOutcome.EventModeUnsupported)
                    outcome = TryRunWasapiSession(eventDriven: false, token);
                if (token.IsCancellationRequested)
                    break;
                if (outcome == WasapiLoopOutcome.DeviceInvalidated)
                {
                    Interlocked.Increment(ref _reinitCount);
                    IgnoreDisposed(() => token.WaitHandle.WaitOne(backoffMs[failIdx]));
                    failIdx = Math.Min(failIdx + 1, backoffMs.Length - 1);
                    continue;
                }
            }

            if (_allowWaveOut && TryRunWaveOutSession(token))
            {
                if (token.IsCancellationRequested)
                    break;
                if (Interlocked.Exchange(ref _deviceInvalidated, 0) != 0)
                {
                    Interlocked.Increment(ref _reinitCount);
                    IgnoreDisposed(() => token.WaitHandle.WaitOne(backoffMs[0]));
                    continue;
                }
            }

            bool notify = false;
            lock (_lifecycleLock)
            {
                if (!_disposed && _activeBackend is not (AudioOutputBackendKind.None or AudioOutputBackendKind.NullSink))
                {
                    EnterNullSinkLocked("No active Windows audio endpoint available; running with safe null audio sink.");
                    notify = true;
                }
            }
            if (notify)
                BackendChanged?.Invoke(AudioOutputBackendKind.NullSink);
            break;
        }
    }

    private void PublishActiveBackend(AudioOutputBackendKind kind, int sampleRate, string? warning = null)
    {
        bool changed = false;
        lock (_lifecycleLock)
        {
            if (!_disposed && _activeBackend != AudioOutputBackendKind.None)
            {
                changed = _activeBackend != kind;
                _activeBackend = kind;
                _sampleRate = sampleRate;
                _channels = 2;
                if (warning is not null)
                    _lastWarning = warning;
            }
        }
        if (changed)
            BackendChanged?.Invoke(kind);
    }

    private WasapiLoopOutcome TryRunWasapiSession(bool eventDriven, CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        DeviceNotificationClient? notificationClient = null;
        EventWaitHandle? renderEvent = null;
        IntPtr mixFormatPtr = IntPtr.Zero, customFormatPtr = IntPtr.Zero;
        bool started = false;

        try
        {
            if (Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: false) is not { } enumType
                || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator createdEnum)
                return WasapiLoopOutcome.Unavailable;
            enumerator = createdEnum;
            notificationClient = new DeviceNotificationClient(this);
            _ = enumerator.RegisterEndpointNotificationCallback(notificationClient);

            int hr = enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device);
            if (hr == ErrorNotFound || hr != 0 || device is null)
                return WasapiLoopOutcome.Unavailable;

            Guid iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out object clientObj);
            if (hr != 0 || clientObj is not IAudioClient client)
                return OutcomeFromHr(hr);
            audioClient = client;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr != 0 || mixFormatPtr == IntPtr.Zero)
                return OutcomeFromHr(hr);

            WaveFormatEx mixFmt = Marshal.PtrToStructure<WaveFormatEx>(mixFormatPtr);
            int targetRate = mixFmt.nSamplesPerSec > 0 ? (int)mixFmt.nSamplesPerSec : FallbackSampleRate;
            customFormatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(new WaveFormatEx(WaveFormatTagIeeeFloat, 2, (uint)targetRate, (uint)(targetRate * 8), 8, 32, 0), customFormatPtr, false);

            uint evFlag = eventDriven ? StreamFlagsEvent : 0u;
            bool useFloat = true;
            int streamChannels = 2;
            hr = audioClient.Initialize(AudioClientShareModeShared, StreamFlagsAutoConvert | StreamFlagsNoPersist | evFlag, TargetBufferDuration100Ns, 0, customFormatPtr, IntPtr.Zero);
            if (hr != 0)
            {
                hr = audioClient.Initialize(AudioClientShareModeShared, StreamFlagsNoPersist | evFlag, TargetBufferDuration100Ns, 0, mixFormatPtr, IntPtr.Zero);
                if (hr != 0)
                    return eventDriven ? WasapiLoopOutcome.EventModeUnsupported : OutcomeFromHr(hr);
                streamChannels = Math.Max(1, (int)mixFmt.nChannels);
                useFloat = IsFloatFormat(mixFormatPtr, mixFmt);
                if (!useFloat && mixFmt.wBitsPerSample != 16)
                    return WasapiLoopOutcome.Unavailable;
            }

            if (eventDriven)
            {
                renderEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                if (audioClient.SetEventHandle(renderEvent.SafeWaitHandle.DangerousGetHandle()) != 0)
                    return WasapiLoopOutcome.EventModeUnsupported;
            }

            hr = audioClient.GetBufferSize(out uint bufferFrameCount);
            if (hr != 0 || bufferFrameCount == 0)
                return OutcomeFromHr(hr);

            Guid iidRender = IidAudioRenderClient;
            hr = audioClient.GetService(ref iidRender, out object renderObj);
            if (hr != 0 || renderObj is not IAudioRenderClient render)
                return OutcomeFromHr(hr);
            renderClient = render;

            _mixer.SetSampleRate(targetRate);
            PublishActiveBackend(eventDriven ? AudioOutputBackendKind.WasapiEventDriven : AudioOutputBackendKind.WasapiPolling, targetRate);

            var stereoScratch = new float[bufferFrameCount * 2];
            float[]? multiScratch = streamChannels == 2 ? null : new float[bufferFrameCount * streamChannels];
            short[]? pcm16Scratch = useFloat ? null : new short[bufferFrameCount * streamChannels];

            int prefillHr = FillWasapiBuffer(audioClient, renderClient, bufferFrameCount, streamChannels, useFloat, stereoScratch, multiScratch, pcm16Scratch);
            if (prefillHr != 0)
                return OutcomeFromHr(prefillHr);
            hr = audioClient.Start();
            if (hr != 0)
                return OutcomeFromHr(hr);
            started = true;

            WaitHandle[]? waits = renderEvent is not null ? [renderEvent, token.WaitHandle, _audioWakeEvent!] : null;
            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _deviceInvalidated) != 0)
                    return WasapiLoopOutcome.DeviceInvalidated;
                if ((waits is not null ? WaitHandle.WaitAny(waits, 100) == 1 : token.WaitHandle.WaitOne(10)) || token.IsCancellationRequested)
                    break;
                if (Volatile.Read(ref _deviceInvalidated) != 0)
                    return WasapiLoopOutcome.DeviceInvalidated;
                int renderHr = FillWasapiBuffer(audioClient, renderClient, bufferFrameCount, streamChannels, useFloat, stereoScratch, multiScratch, pcm16Scratch);
                if (renderHr != 0)
                    return OutcomeFromHr(renderHr);
            }
            return WasapiLoopOutcome.Stopped;
        }
        catch (COMException ex) when (IsDeviceInvalidatedHr(ex.HResult))
        {
            return WasapiLoopOutcome.DeviceInvalidated;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AppLog.Warn(LogCategory, $"WASAPI {(eventDriven ? "event" : "polling")} session failed.", ex);
            return eventDriven ? WasapiLoopOutcome.EventModeUnsupported : WasapiLoopOutcome.Unavailable;
        }
        finally
        {
            if (started && audioClient is not null)
                IgnoreExternal(() => _ = audioClient.Stop());
            if (enumerator is not null && notificationClient is not null)
                IgnoreExternal(() => _ = enumerator.UnregisterEndpointNotificationCallback(notificationClient));
            if (customFormatPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(customFormatPtr);
            if (mixFormatPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(mixFormatPtr);
            renderEvent?.Dispose();
            ReleaseComObject(renderClient);
            ReleaseComObject(audioClient);
            ReleaseComObject(device);
            ReleaseComObject(enumerator);
        }
    }

    private int FillWasapiBuffer(
        IAudioClient audioClient, IAudioRenderClient renderClient, uint bufferFrameCount, int streamChannels, bool useFloat,
        float[] stereoScratch, float[]? multiScratch, short[]? pcm16Scratch)
    {
        int hr = audioClient.GetCurrentPadding(out uint paddingFrames);
        if (hr != 0 || paddingFrames >= bufferFrameCount)
            return hr;
        uint framesAvailable = bufferFrameCount - paddingFrames;
        hr = renderClient.GetBuffer(framesAvailable, out IntPtr dataPtr);
        if (hr != 0)
            return hr;

        int frameCount = (int)framesAvailable;
        _mixer.Mix(stereoScratch.AsSpan(0, frameCount * 2), frameCount);
        if (useFloat && streamChannels == 2)
            Marshal.Copy(stereoScratch, 0, dataPtr, frameCount * 2);
        else if (useFloat && multiScratch is not null)
        {
            Array.Clear(multiScratch, 0, frameCount * streamChannels);
            for (int f = 0; f < frameCount; f++)
            {
                if (streamChannels == 1)
                    multiScratch[f] = 0.5f * (stereoScratch[f * 2] + stereoScratch[(f * 2) + 1]);
                else
                {
                    multiScratch[f * streamChannels] = stereoScratch[f * 2];
                    multiScratch[(f * streamChannels) + 1] = stereoScratch[(f * 2) + 1];
                }
            }
            Marshal.Copy(multiScratch, 0, dataPtr, frameCount * streamChannels);
        }
        else if (pcm16Scratch is not null)
        {
            Array.Clear(pcm16Scratch, 0, frameCount * streamChannels);
            for (int f = 0; f < frameCount; f++)
            {
                if (streamChannels == 1)
                    pcm16Scratch[f] = FloatToInt16(0.5f * (stereoScratch[f * 2] + stereoScratch[(f * 2) + 1]));
                else
                {
                    pcm16Scratch[f * streamChannels] = FloatToInt16(stereoScratch[f * 2]);
                    pcm16Scratch[(f * streamChannels) + 1] = FloatToInt16(stereoScratch[(f * 2) + 1]);
                }
            }
            Marshal.Copy(pcm16Scratch, 0, dataPtr, frameCount * streamChannels);
        }

        return renderClient.ReleaseBuffer(framesAvailable, 0);
    }

    private bool TryRunWaveOutSession(CancellationToken token)
    {
        if (WaveOutInterop.waveOutGetNumDevs() == 0)
            return false;

        const int sampleRate = 44100;
        var format = new WaveFormatEx(WaveFormatTagPcm, 2, sampleRate, sampleRate * 4, 4, 16, 0);
        using var doneEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        if (WaveOutInterop.waveOutOpen(out IntPtr hWaveOut, WaveOutInterop.WaveMapper, ref format, doneEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WaveOutInterop.CallbackEvent) != 0 || hWaveOut == IntPtr.Zero)
            return false;

        var buffers = new short[WaveOutBufferCount][];
        var bufferHandles = new GCHandle[WaveOutBufferCount];
        var headerPtrs = new IntPtr[WaveOutBufferCount];
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        try
        {
            _mixer.SetSampleRate(sampleRate);
            PublishActiveBackend(AudioOutputBackendKind.WinMmWaveOut, sampleRate, "Using WinMM waveOut fallback audio.");
            for (int i = 0; i < WaveOutBufferCount; i++)
            {
                buffers[i] = new short[WaveOutBufferFrames * 2];
                bufferHandles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                headerPtrs[i] = Marshal.AllocHGlobal(hdrSize);
                Marshal.StructureToPtr(new WaveHdr(bufferHandles[i].AddrOfPinnedObject(), (uint)(buffers[i].Length * sizeof(short))), headerPtrs[i], false);
                if (WaveOutInterop.waveOutPrepareHeader(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                    return false;
                _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                if (WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                    return false;
            }

            WaitHandle[] waits = [doneEvent, token.WaitHandle, _audioWakeEvent!];
            while (!token.IsCancellationRequested && Volatile.Read(ref _deviceInvalidated) == 0)
            {
                if (WaitHandle.WaitAny(waits, 50) == 1 || token.IsCancellationRequested)
                    break;
                for (int i = 0; i < WaveOutBufferCount; i++)
                {
                    if ((Marshal.PtrToStructure<WaveHdr>(headerPtrs[i]).dwFlags & WaveOutInterop.WhdrDone) != 0)
                    {
                        _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                        if (WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                        {
                            Interlocked.Exchange(ref _deviceInvalidated, 1);
                            return true;
                        }
                    }
                }
            }
            return true;
        }
        finally
        {
            IgnoreExternal(() => _ = WaveOutInterop.waveOutReset(hWaveOut));
            for (int i = 0; i < WaveOutBufferCount; i++)
            {
                if (headerPtrs[i] != IntPtr.Zero)
                {
                    IgnoreExternal(() => _ = WaveOutInterop.waveOutUnprepareHeader(hWaveOut, headerPtrs[i], (uint)hdrSize));
                    Marshal.FreeHGlobal(headerPtrs[i]);
                }
                if (bufferHandles[i].IsAllocated)
                    bufferHandles[i].Free();
            }
            IgnoreExternal(() => _ = WaveOutInterop.waveOutClose(hWaveOut));
        }
    }

    private static short FloatToInt16(float value) => (short)Math.Clamp((int)MathF.Round(value * 32767.0f), short.MinValue, short.MaxValue);
    private static bool IsDeviceInvalidatedHr(int hr) => hr is AudclntEInvalidate or AudclntEServiceNotRunning;
    private static WasapiLoopOutcome OutcomeFromHr(int hr) => IsDeviceInvalidatedHr(hr) ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
    private static bool IsFloatFormat(IntPtr formatPtr, WaveFormatEx baseFmt) =>
        baseFmt.wFormatTag == WaveFormatTagIeeeFloat || (baseFmt.wFormatTag == WaveFormatTagExtensible && baseFmt.cbSize >= 22 && Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr).SubFormat == SubtypeIeeeFloat);
    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            IgnoreExternal(() => _ = Marshal.FinalReleaseComObject(obj));
    }

    private static void IgnoreDisposed(Action action)
    {
        try
        {
            action();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void IgnoreExternal(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
        }
    }

    private enum WasapiLoopOutcome
    {
        Stopped,
        DeviceInvalidated,
        EventModeUnsupported,
        Unavailable
    }

    private sealed class DeviceNotificationClient(WasapiAudioOutput owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            if (flow == DataFlowRender && role == RoleConsole)
                owner.NotifyDefaultDeviceChanged();
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx(ushort tag, ushort ch, uint rate, uint avgBytes, ushort align, ushort bits, ushort cb)
    {
        public ushort wFormatTag = tag, nChannels = ch;
        public uint nSamplesPerSec = rate, nAvgBytesPerSec = avgBytes;
        public ushort nBlockAlign = align, wBitsPerSample = bits, cbSize = cb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr(IntPtr data, uint len)
    {
        public IntPtr lpData = data;
        public uint dwBufferLength = len, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    private static class WaveOutInterop
    {
        internal const uint WaveMapper = 0xFFFFFFFFu, CallbackEvent = 0x00050000u, WhdrDone = 0x00000001u;
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutGetNumDevs();
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutReset(IntPtr hwo);
        [DllImport("winmm.dll", ExactSpelling = true)] internal static extern uint waveOutClose(IntPtr hwo);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IntPtr ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.Interface)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }
}
