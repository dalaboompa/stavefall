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

    private const int DataFlowRender = 0;
    private const int RoleConsole = 0;
    private const int AudioClientShareModeShared = 0;
    private const uint AudioClientStreamFlagsEventCallback = 0x00040000u;
    private const uint AudioClientStreamFlagsNoPersist = 0x00080000u;
    private const uint AudioClientStreamFlagsAutoConvertPcm = 0x80000000u;
    private const uint AudioClientStreamFlagsSrcDefaultQuality = 0x08000000u;

    private const int AudclntEInvalidate = unchecked((int)0x88890004);
    private const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    private const int ErrorNotFound = unchecked((int)0x80070490);

    private const uint ClsCtxAll = 23;
    private const long TargetBufferDuration100Ns = 200_000; // 20 ms
    private const int FallbackSampleRate = 48000;
    private const int WaveOutBufferCount = 3;
    private const int WaveOutBufferFrames = 1024; // ~21.3 ms at 48 kHz

    private const ushort WaveFormatTagPcm = 1;
    private const ushort WaveFormatTagIeeeFloat = 3;
    private const ushort WaveFormatTagExtensible = 0xFFFE;
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private readonly AudioMixer _mixer;
    private readonly bool _forceNullSink;
    private readonly bool _allowWasapi;
    private readonly bool _allowWaveOut;
    private readonly Lock _lifecycleLock = new();

    private CancellationTokenSource? _cts;
    private Thread? _audioThread;
    private EventWaitHandle? _audioWakeEvent;
    private int _deviceInvalidated;
    private volatile bool _disposed;
    private bool _loggedFallbackWarning;

    private AudioOutputBackendKind _activeBackend = AudioOutputBackendKind.None;
    private int _sampleRate;
    private int _channels = 2;
    private string? _lastWarning;
    private long _reinitCount;

    /// <summary>Initializes a new <see cref="WasapiAudioOutput"/> bound to <paramref name="mixer"/>.</summary>
    /// <param name="mixer">Shared audio mixer supplying rendered PCM samples.</param>
    /// <param name="forceNullSink">Forces the headless-safe null sink regardless of OS audio endpoints (for tests/CI).</param>
    /// <param name="allowWasapi">Whether WASAPI shared-mode output may be attempted.</param>
    /// <param name="allowWaveOut">Whether <c>winmm.dll</c> <c>waveOut</c> fallback may be attempted.</param>
    public WasapiAudioOutput(
        AudioMixer mixer,
        bool forceNullSink = false,
        bool allowWasapi = true,
        bool allowWaveOut = true)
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
            {
                return _activeBackend;
            }
        }
    }

    /// <summary>Gets a value indicating whether audio output is currently active.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _activeBackend != AudioOutputBackendKind.None && !_disposed;
            }
        }
    }

    /// <summary>Gets the active sample rate in Hz.</summary>
    public int SampleRate
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _sampleRate;
            }
        }
    }

    /// <summary>Gets the active channel count (always stereo = 2).</summary>
    public int Channels
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _channels;
            }
        }
    }

    /// <summary>Gets the most recent non-fatal fallback or device warning, if any.</summary>
    public string? LastWarning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _lastWarning;
            }
        }
    }

    /// <summary>Gets the number of transparent device reinitializations performed since startup.</summary>
    public long ReinitializeCount => Interlocked.Read(ref _reinitCount);

    /// <summary>
    /// Starts audio output, trying WASAPI event-driven, WASAPI polling, <c>winmm.dll</c> <c>waveOut</c>,
    /// and finally the headless-safe null sink. Never throws when zero endpoints exist.
    /// </summary>
    /// <returns><c>true</c> if running (including Safe Null Sink); <c>false</c> if already disposed.</returns>
    public bool Start()
    {
        AudioOutputBackendKind publishedBackend;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_activeBackend != AudioOutputBackendKind.None)
            {
                return true;
            }

            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            Interlocked.Exchange(ref _deviceInvalidated, 0);

            if (_forceNullSink || !OperatingSystem.IsWindows())
            {
                EnterNullSinkLocked("Headless/null audio sink active.");
                publishedBackend = _activeBackend;
            }
            else
            {
                AudioOutputBackendKind selected = DetermineInitialBackend();
                if (selected == AudioOutputBackendKind.NullSink)
                {
                    EnterNullSinkLocked("No usable Windows audio endpoint detected; using safe null audio sink.");
                    publishedBackend = _activeBackend;
                }
                else
                {
                    _activeBackend = selected;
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
                    publishedBackend = selected;
                }
            }
        }

        BackendChanged?.Invoke(publishedBackend);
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
            cts = _cts;
            _cts = null;
            thread = _audioThread;
            _audioThread = null;
            wakeEvent = _audioWakeEvent;
            _audioWakeEvent = null;
            changed = _activeBackend != AudioOutputBackendKind.None;
            _activeBackend = AudioOutputBackendKind.None;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            wakeEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        cts?.Dispose();
        wakeEvent?.Dispose();

        if (changed)
        {
            BackendChanged?.Invoke(AudioOutputBackendKind.None);
        }
    }

    /// <summary>
    /// Simulates a default-device change or <c>AUDCLNT_E_DEVICE_INVALIDATED</c> event for deterministic testing.
    /// </summary>
    public void NotifyDefaultDeviceChanged()
    {
        Interlocked.Exchange(ref _deviceInvalidated, 1);
        try
        {
            _audioWakeEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Renders <paramref name="frameCount"/> frames from the shared <see cref="AudioMixer"/> into
    /// <paramref name="destination"/> (useful for deterministic null-sink verification).
    /// </summary>
    /// <param name="destination">Interleaved stereo buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to render.</param>
    public void RenderFrames(Span<float> destination, int frameCount)
        => _mixer.Mix(destination, frameCount);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }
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

    private AudioOutputBackendKind DetermineInitialBackend()
    {
        if (_allowWasapi)
        {
            return AudioOutputBackendKind.WasapiEventDriven;
        }
        if (_allowWaveOut)
        {
            return AudioOutputBackendKind.WinMmWaveOut;
        }
        return AudioOutputBackendKind.NullSink;
    }

    private void RunAudioPump(CancellationToken token)
    {
        int[] backoffMs = [50, 100, 250, 500];
        int consecutiveFailures = 0;

        while (!token.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _deviceInvalidated, 0);

            if (_allowWasapi)
            {
                WasapiLoopOutcome eventOutcome = TryRunWasapiSession(eventDriven: true, token);
                if (token.IsCancellationRequested)
                {
                    break;
                }

                if (eventOutcome == WasapiLoopOutcome.DeviceInvalidated)
                {
                    Interlocked.Increment(ref _reinitCount);
                    WaitBackoff(backoffMs[Math.Min(consecutiveFailures, backoffMs.Length - 1)], token);
                    consecutiveFailures = Math.Min(consecutiveFailures + 1, backoffMs.Length - 1);
                    continue;
                }

                if (eventOutcome == WasapiLoopOutcome.EventModeUnsupported)
                {
                    WasapiLoopOutcome pollOutcome = TryRunWasapiSession(eventDriven: false, token);
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }
                    if (pollOutcome == WasapiLoopOutcome.DeviceInvalidated)
                    {
                        Interlocked.Increment(ref _reinitCount);
                        WaitBackoff(backoffMs[Math.Min(consecutiveFailures, backoffMs.Length - 1)], token);
                        consecutiveFailures = Math.Min(consecutiveFailures + 1, backoffMs.Length - 1);
                        continue;
                    }
                }
            }

            if (_allowWaveOut)
            {
                bool waveRan = TryRunWaveOutSession(token);
                if (token.IsCancellationRequested)
                {
                    break;
                }
                if (waveRan && Interlocked.Exchange(ref _deviceInvalidated, 0) != 0)
                {
                    Interlocked.Increment(ref _reinitCount);
                    WaitBackoff(backoffMs[0], token);
                    continue;
                }
            }

            // Neither WASAPI nor waveOut could open an endpoint -> transition cleanly to NullSink.
            TransitionToNullSinkOnWorker("No active Windows audio endpoint available; running with safe null audio sink.");
            break;
        }
    }

    private static void WaitBackoff(int delayMs, CancellationToken token)
    {
        try
        {
            token.WaitHandle.WaitOne(delayMs);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void TransitionToNullSinkOnWorker(string warning)
    {
        bool notify = false;
        lock (_lifecycleLock)
        {
            if (!_disposed && _activeBackend != AudioOutputBackendKind.None && _activeBackend != AudioOutputBackendKind.NullSink)
            {
                EnterNullSinkLocked(warning);
                notify = true;
            }
        }

        if (notify)
        {
            BackendChanged?.Invoke(AudioOutputBackendKind.NullSink);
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
                {
                    _lastWarning = warning;
                }
            }
        }

        if (changed)
        {
            BackendChanged?.Invoke(kind);
        }
    }

    private WasapiLoopOutcome TryRunWasapiSession(bool eventDriven, CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        DeviceNotificationClient? notificationClient = null;
        EventWaitHandle? renderEvent = null;
        IntPtr mixFormatPtr = IntPtr.Zero;
        IntPtr customFormatPtr = IntPtr.Zero;
        bool started = false;

        try
        {
            Type? enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: false);
            if (enumType is null)
            {
                return WasapiLoopOutcome.Unavailable;
            }

            enumerator = Activator.CreateInstance(enumType) as IMMDeviceEnumerator;
            if (enumerator is null)
            {
                return WasapiLoopOutcome.Unavailable;
            }

            notificationClient = new DeviceNotificationClient(this);
            _ = enumerator.RegisterEndpointNotificationCallback(notificationClient);

            int hr = enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device);
            if (hr == ErrorNotFound || hr != 0 || device is null)
            {
                return WasapiLoopOutcome.Unavailable;
            }

            Guid iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out object clientObj);
            if (hr != 0 || clientObj is not IAudioClient client)
            {
                return hr == AudclntEInvalidate ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }
            audioClient = client;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr != 0 || mixFormatPtr == IntPtr.Zero)
            {
                return hr == AudclntEInvalidate ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }

            WaveFormatEx mixFmt = Marshal.PtrToStructure<WaveFormatEx>(mixFormatPtr);
            int targetRate = mixFmt.nSamplesPerSec > 0 ? (int)mixFmt.nSamplesPerSec : FallbackSampleRate;
            bool useFloat;
            int streamChannels;

            // Request stereo 32-bit float with AUTOCONVERTPCM so surround/odd-channel endpoints convert cleanly.
            var stereoFloat = new WaveFormatEx
            {
                wFormatTag = WaveFormatTagIeeeFloat,
                nChannels = 2,
                nSamplesPerSec = (uint)targetRate,
                nAvgBytesPerSec = (uint)(targetRate * 2 * 4),
                nBlockAlign = 8,
                wBitsPerSample = 32,
                cbSize = 0
            };
            customFormatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WaveFormatEx>());
            Marshal.StructureToPtr(stereoFloat, customFormatPtr, fDeleteOld: false);

            uint flags = AudioClientStreamFlagsAutoConvertPcm | AudioClientStreamFlagsSrcDefaultQuality | AudioClientStreamFlagsNoPersist;
            if (eventDriven)
            {
                flags |= AudioClientStreamFlagsEventCallback;
            }

            hr = audioClient.Initialize(AudioClientShareModeShared, flags, TargetBufferDuration100Ns, 0, customFormatPtr, IntPtr.Zero);
            if (hr == 0)
            {
                useFloat = true;
                streamChannels = 2;
            }
            else
            {
                // Fall back to the native mix format if AUTOCONVERTPCM failed.
                uint fallbackFlags = AudioClientStreamFlagsNoPersist | (eventDriven ? AudioClientStreamFlagsEventCallback : 0u);
                hr = audioClient.Initialize(AudioClientShareModeShared, fallbackFlags, TargetBufferDuration100Ns, 0, mixFormatPtr, IntPtr.Zero);
                if (hr != 0)
                {
                    if (eventDriven)
                    {
                        return WasapiLoopOutcome.EventModeUnsupported;
                    }
                    return hr == AudclntEInvalidate ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
                }

                streamChannels = Math.Max(1, (int)mixFmt.nChannels);
                useFloat = IsFloatFormat(mixFormatPtr, mixFmt);
                if (!useFloat && mixFmt.wBitsPerSample != 16)
                {
                    return WasapiLoopOutcome.Unavailable;
                }
            }

            if (eventDriven)
            {
                renderEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                hr = audioClient.SetEventHandle(renderEvent.SafeWaitHandle.DangerousGetHandle());
                if (hr != 0)
                {
                    return WasapiLoopOutcome.EventModeUnsupported;
                }
            }

            hr = audioClient.GetBufferSize(out uint bufferFrameCount);
            if (hr != 0 || bufferFrameCount == 0)
            {
                return hr == AudclntEInvalidate ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }

            Guid iidRender = IidAudioRenderClient;
            hr = audioClient.GetService(ref iidRender, out object renderObj);
            if (hr != 0 || renderObj is not IAudioRenderClient render)
            {
                return hr == AudclntEInvalidate ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }
            renderClient = render;

            _mixer.SetSampleRate(targetRate);
            PublishActiveBackend(eventDriven ? AudioOutputBackendKind.WasapiEventDriven : AudioOutputBackendKind.WasapiPolling, targetRate);

            var stereoFloatScratch = new float[bufferFrameCount * 2];
            float[]? multiChannelFloatScratch = streamChannels == 2 ? null : new float[bufferFrameCount * streamChannels];
            short[]? pcm16Scratch = useFloat ? null : new short[bufferFrameCount * streamChannels];

            // Pre-fill initial buffer before starting stream.
            int prefillError = FillWasapiBuffer(
                audioClient,
                renderClient,
                bufferFrameCount,
                streamChannels,
                useFloat,
                stereoFloatScratch,
                multiChannelFloatScratch,
                pcm16Scratch);
            if (prefillError != 0)
            {
                return IsDeviceInvalidatedHr(prefillError) ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }

            hr = audioClient.Start();
            if (hr != 0)
            {
                return IsDeviceInvalidatedHr(hr) ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
            }
            started = true;

            WaitHandle[]? eventHandles = eventDriven && renderEvent is not null
                ? [renderEvent, token.WaitHandle, _audioWakeEvent!]
                : null;

            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _deviceInvalidated) != 0)
                {
                    return WasapiLoopOutcome.DeviceInvalidated;
                }

                if (eventHandles is not null)
                {
                    int waitIdx = WaitHandle.WaitAny(eventHandles, 100);
                    if (waitIdx == 1 || token.IsCancellationRequested)
                    {
                        break;
                    }
                    if (Volatile.Read(ref _deviceInvalidated) != 0)
                    {
                        return WasapiLoopOutcome.DeviceInvalidated;
                    }
                }
                else
                {
                    if (token.WaitHandle.WaitOne(10))
                    {
                        break;
                    }
                    if (Volatile.Read(ref _deviceInvalidated) != 0)
                    {
                        return WasapiLoopOutcome.DeviceInvalidated;
                    }
                }

                int renderHr = FillWasapiBuffer(
                    audioClient,
                    renderClient,
                    bufferFrameCount,
                    streamChannels,
                    useFloat,
                    stereoFloatScratch,
                    multiChannelFloatScratch,
                    pcm16Scratch);

                if (renderHr != 0)
                {
                    return IsDeviceInvalidatedHr(renderHr) ? WasapiLoopOutcome.DeviceInvalidated : WasapiLoopOutcome.Unavailable;
                }
            }

            return WasapiLoopOutcome.Stopped;
        }
        catch (COMException ex) when (IsDeviceInvalidatedHr(ex.HResult))
        {
            return WasapiLoopOutcome.DeviceInvalidated;
        }
        catch (COMException ex)
        {
            AppLog.Warn(LogCategory, $"WASAPI {(eventDriven ? "event" : "polling")} mode failed (HR=0x{ex.HResult:X8}).");
            return eventDriven ? WasapiLoopOutcome.EventModeUnsupported : WasapiLoopOutcome.Unavailable;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AppLog.Warn(LogCategory, $"WASAPI {(eventDriven ? "event" : "polling")} initialization failed.", ex);
            return eventDriven ? WasapiLoopOutcome.EventModeUnsupported : WasapiLoopOutcome.Unavailable;
        }
        finally
        {
            if (started && audioClient is not null)
            {
                try
                {
                    _ = audioClient.Stop();
                }
                catch (COMException)
                {
                }
            }

            if (enumerator is not null && notificationClient is not null)
            {
                try
                {
                    _ = enumerator.UnregisterEndpointNotificationCallback(notificationClient);
                }
                catch (COMException)
                {
                }
            }

            if (customFormatPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(customFormatPtr);
            }
            if (mixFormatPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(mixFormatPtr);
            }
            renderEvent?.Dispose();

            ReleaseComObject(renderClient);
            ReleaseComObject(audioClient);
            ReleaseComObject(device);
            ReleaseComObject(enumerator);
        }
    }

    private int FillWasapiBuffer(
        IAudioClient audioClient,
        IAudioRenderClient renderClient,
        uint bufferFrameCount,
        int streamChannels,
        bool useFloat,
        float[] stereoScratch,
        float[]? multiChannelScratch,
        short[]? pcm16Scratch)
    {
        int hr = audioClient.GetCurrentPadding(out uint paddingFrames);
        if (hr != 0)
        {
            return hr;
        }

        if (paddingFrames >= bufferFrameCount)
        {
            return 0;
        }

        uint framesAvailable = bufferFrameCount - paddingFrames;
        hr = renderClient.GetBuffer(framesAvailable, out IntPtr dataPtr);
        if (hr != 0)
        {
            return hr;
        }

        int frameCount = (int)framesAvailable;
        _mixer.Mix(stereoScratch.AsSpan(0, frameCount * 2), frameCount);

        if (useFloat)
        {
            if (streamChannels == 2)
            {
                Marshal.Copy(stereoScratch, 0, dataPtr, frameCount * 2);
            }
            else if (multiChannelScratch is not null)
            {
                ConvertStereoToChannels(stereoScratch, multiChannelScratch, frameCount, streamChannels);
                Marshal.Copy(multiChannelScratch, 0, dataPtr, frameCount * streamChannels);
            }
        }
        else if (pcm16Scratch is not null)
        {
            ConvertStereoFloatToInt16(stereoScratch, pcm16Scratch, frameCount, streamChannels);
            Marshal.Copy(pcm16Scratch, 0, dataPtr, frameCount * streamChannels);
        }

        return renderClient.ReleaseBuffer(framesAvailable, 0);
    }

    private static void ConvertStereoToChannels(float[] stereo, float[] dest, int frameCount, int channels)
    {
        Array.Clear(dest, 0, frameCount * channels);
        if (channels == 1)
        {
            for (int f = 0; f < frameCount; f++)
            {
                dest[f] = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
            }
            return;
        }

        for (int f = 0; f < frameCount; f++)
        {
            int dstIdx = f * channels;
            dest[dstIdx] = stereo[f * 2];
            dest[dstIdx + 1] = stereo[f * 2 + 1];
        }
    }

    private static void ConvertStereoFloatToInt16(float[] stereo, short[] dest, int frameCount, int channels)
    {
        if (channels == 1)
        {
            for (int f = 0; f < frameCount; f++)
            {
                float mono = 0.5f * (stereo[f * 2] + stereo[f * 2 + 1]);
                dest[f] = (short)Math.Clamp((int)MathF.Round(mono * 32767.0f), short.MinValue, short.MaxValue);
            }
            return;
        }

        Array.Clear(dest, 0, frameCount * channels);
        for (int f = 0; f < frameCount; f++)
        {
            int dstIdx = f * channels;
            dest[dstIdx] = (short)Math.Clamp((int)MathF.Round(stereo[f * 2] * 32767.0f), short.MinValue, short.MaxValue);
            dest[dstIdx + 1] = (short)Math.Clamp((int)MathF.Round(stereo[f * 2 + 1] * 32767.0f), short.MinValue, short.MaxValue);
        }
    }

    private bool TryRunWaveOutSession(CancellationToken token)
    {
        if (WaveOutInterop.waveOutGetNumDevs() == 0)
        {
            return false;
        }

        const int sampleRate = 44100;
        var format = new WaveFormatEx
        {
            wFormatTag = WaveFormatTagPcm,
            nChannels = 2,
            nSamplesPerSec = sampleRate,
            nAvgBytesPerSec = sampleRate * 4,
            nBlockAlign = 4,
            wBitsPerSample = 16,
            cbSize = 0
        };

        using var doneEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        uint mmr = WaveOutInterop.waveOutOpen(
            out IntPtr hWaveOut,
            WaveOutInterop.WaveMapper,
            ref format,
            doneEvent.SafeWaitHandle.DangerousGetHandle(),
            IntPtr.Zero,
            WaveOutInterop.CallbackEvent);

        if (mmr != 0 || hWaveOut == IntPtr.Zero)
        {
            return false;
        }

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

                var hdr = new WaveHdr
                {
                    lpData = bufferHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)(buffers[i].Length * sizeof(short)),
                    dwFlags = 0
                };
                Marshal.StructureToPtr(hdr, headerPtrs[i], fDeleteOld: false);

                if (WaveOutInterop.waveOutPrepareHeader(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                {
                    return false;
                }

                _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                if (WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                {
                    return false;
                }
            }

            WaitHandle[] waits = [doneEvent, token.WaitHandle, _audioWakeEvent!];
            while (!token.IsCancellationRequested && Volatile.Read(ref _deviceInvalidated) == 0)
            {
                int signaled = WaitHandle.WaitAny(waits, 50);
                if (signaled == 1 || token.IsCancellationRequested)
                {
                    break;
                }

                for (int i = 0; i < WaveOutBufferCount; i++)
                {
                    WaveHdr hdr = Marshal.PtrToStructure<WaveHdr>(headerPtrs[i]);
                    if ((hdr.dwFlags & WaveOutInterop.WhdrDone) != 0)
                    {
                        _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                        uint writeMmr = WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize);
                        if (writeMmr != 0)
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
            try
            {
                _ = WaveOutInterop.waveOutReset(hWaveOut);
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
            }
            for (int i = 0; i < WaveOutBufferCount; i++)
            {
                if (headerPtrs[i] != IntPtr.Zero)
                {
                    try
                    {
                        _ = WaveOutInterop.waveOutUnprepareHeader(hWaveOut, headerPtrs[i], (uint)hdrSize);
                    }
                    catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
                    {
                    }
                    Marshal.FreeHGlobal(headerPtrs[i]);
                }
                if (bufferHandles[i].IsAllocated)
                {
                    bufferHandles[i].Free();
                }
            }
            try
            {
                _ = WaveOutInterop.waveOutClose(hWaveOut);
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
            }
        }
    }

    private static bool IsDeviceInvalidatedHr(int hr) => hr == AudclntEInvalidate || hr == AudclntEServiceNotRunning;

    private static bool IsFloatFormat(IntPtr formatPtr, WaveFormatEx baseFmt)
    {
        if (baseFmt.wFormatTag == WaveFormatTagIeeeFloat)
        {
            return true;
        }
        if (baseFmt.wFormatTag == WaveFormatTagExtensible && baseFmt.cbSize >= 22)
        {
            WaveFormatExtensible ext = Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr);
            return ext.SubFormat == SubtypeIeeeFloat;
        }
        return false;
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.FinalReleaseComObject(obj);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
            }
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

        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            if (flow == DataFlowRender && role == RoleConsole)
            {
                owner.NotifyDefaultDeviceChanged();
            }
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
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
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    private static class WaveOutInterop
    {
        internal const uint WaveMapper = 0xFFFFFFFFu;
        internal const uint CallbackEvent = 0x00050000u;
        internal const uint WhdrDone = 0x00000001u;

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll", ExactSpelling = true)]
        internal static extern uint waveOutClose(IntPtr hwo);
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IntPtr ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback([MarshalAs(UnmanagedType.Interface)] IMMNotificationClient pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.Interface)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig]
        int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

        [PreserveSig]
        int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

        [PreserveSig]
        int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

        [PreserveSig]
        int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    }

    [ComImport]
    [Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig]
        int GetBuffer(uint numFramesRequested, out IntPtr ppData);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }
}
