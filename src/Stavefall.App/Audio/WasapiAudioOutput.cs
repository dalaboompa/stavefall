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
    /// <summary>Headless / no-endpoint standby null audio sink (auto-recovers when an endpoint reconnects).</summary>
    NullSink = 4,
    /// <summary>Audio stream is suspended after extended silence to save battery and wakes immediately on next sound.</summary>
    IdleSuspended = 5
}

/// <summary>
/// Manages low-latency shared-mode WASAPI audio output with automatic fallback to
/// WASAPI polling, <c>winmm.dll</c> <c>waveOut</c>, and a recoverable standby null sink,
/// including transparent recovery on device unplug/replug and idle auto-suspend after silence.
/// </summary>
public sealed class WasapiAudioOutput : IDisposable
{
    /// <summary>Default continuous silence duration before suspending the active audio stream to eliminate idle CPU/battery drain.</summary>
    public static readonly TimeSpan DefaultIdleSuspendTimeout = TimeSpan.FromSeconds(8);

    private const string LogCategory = "WasapiAudioOutput";
    private const int DataFlowRender = 0, RoleConsole = 0, RoleMultimedia = 1, AudioClientShareModeShared = 0;
    private const uint DeviceStateActive = 0x00000001u;
    private const uint StreamFlagsEvent = 0x00040000u, StreamFlagsNoPersist = 0x00080000u, StreamFlagsAutoConvert = 0x88000000u, ClsCtxAll = 23;
    private const int AudclntEInvalidate = unchecked((int)0x88890004);
    private const int AudclntEEndpointCreateFailed = unchecked((int)0x8889000F);
    private const int AudclntEServiceNotRunning = unchecked((int)0x88890010);
    private const int AudclntEResourcesInvalidated = unchecked((int)0x88890026);
    private const int ErrorNotFound = unchecked((int)0x80070490);
    private const long TargetBufferDuration100Ns = 200_000;
    private const int FallbackSampleRate = 48000, MaxAutoConvertRate = 192000;
    private const int WaveOutBufferCount = 3, WaveOutBufferFrames = 512;
    private const ushort WaveFormatTagPcm = 1, WaveFormatTagIeeeFloat = 3, WaveFormatTagExtensible = 0xFFFE;
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private readonly AudioMixer _mixer;
    private readonly bool _forceNullSink, _allowWasapi, _allowWaveOut;
    private readonly Lock _lifecycleLock = new();
    private PumpRunState? _runState;
    private Thread? _audioThread;
    private int _deviceInvalidated, _endpointAvailabilityChanged, _audioActivityPending, _isIdleSuspended;
    private int _sampleRate, _channels = 2;
    private long _idleSuspendTimeoutMs = (long)DefaultIdleSuspendTimeout.TotalMilliseconds;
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
        _mixer.SetActivityCallback(NotifyAudioActivity);
    }

    /// <summary>Raised when the active backend or running state changes (including standby recovery and idle suspend/wake).</summary>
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

    /// <summary>Gets a value indicating whether audio output is currently started (including idle-suspended or standby states).</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _activeBackend != AudioOutputBackendKind.None && !_disposed;
        }
    }

    /// <summary>Gets a value indicating whether the audio pump is currently suspended due to extended silence.</summary>
    public bool IsIdleSuspended => Volatile.Read(ref _isIdleSuspended) != 0;

    /// <summary>Gets or sets the silence duration before suspending the active audio stream; <see cref="TimeSpan.Zero"/> disables auto-suspend.</summary>
    public TimeSpan IdleSuspendTimeout
    {
        get => TimeSpan.FromMilliseconds(Volatile.Read(ref _idleSuspendTimeoutMs));
        set => Volatile.Write(ref _idleSuspendTimeoutMs, value <= TimeSpan.Zero ? 0L : (long)Math.Min(value.TotalMilliseconds, int.MaxValue));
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

    /// <summary>Starts audio output with automatic fallback from WASAPI to waveOut to recoverable standby null sink.</summary>
    public bool Start()
    {
        AudioOutputBackendKind published;
        bool alreadyRunning = false;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return false;
            if (_activeBackend != AudioOutputBackendKind.None)
            {
                alreadyRunning = true;
                published = _activeBackend;
            }
            else
            {
                Interlocked.Exchange(ref _deviceInvalidated, 0);
                Interlocked.Exchange(ref _endpointAvailabilityChanged, 0);
                Interlocked.Exchange(ref _audioActivityPending, 1);
                Interlocked.Exchange(ref _isIdleSuspended, 0);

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
                    var runState = new PumpRunState();
                    CancellationToken token = runState.Cts.Token;
                    EventWaitHandle wakeEvent = runState.WakeEvent;
                    _runState = runState;
                    _activeBackend = published = selected;
                    _channels = 2;
                    _sampleRate = _mixer.SampleRate;
                    _audioThread = new Thread(() => RunAudioPump(runState, wakeEvent, token))
                    {
                        Name = "Stavefall.AudioOutput",
                        IsBackground = true,
                        Priority = ThreadPriority.Highest
                    };
                    try
                    {
                        _audioThread.Start();
                    }
                    catch
                    {
                        _runState = null;
                        _audioThread = null;
                        _activeBackend = AudioOutputBackendKind.None;
                        runState.Dispose();
                        runState.Dispose();
                        throw;
                    }
                }
            }
        }

        if (alreadyRunning)
        {
            NotifyAudioActivity();
            return true;
        }

        BackendChanged?.Invoke(published);
        return true;
    }

    /// <summary>Stops audio output cleanly and releases native audio handles without racing the worker thread.</summary>
    public void Stop()
    {
        PumpRunState? runState;
        Thread? thread;
        bool changed;
        lock (_lifecycleLock)
        {
            runState = _runState;
            thread = _audioThread;
            // AUD-P0-02: cancel CTS and signal wake BEFORE clearing lifecycle fields.
            TryCancelCts(runState);
            TrySetWakeEvent(runState);
            (_runState, _audioThread) = (null, null);
            changed = _activeBackend != AudioOutputBackendKind.None;
            _activeBackend = AudioOutputBackendKind.None;
            Volatile.Write(ref _isIdleSuspended, 0);
        }

        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
            thread.Join(TimeSpan.FromSeconds(2));
        runState?.Dispose();
        if (changed)
            BackendChanged?.Invoke(AudioOutputBackendKind.None);
    }

    /// <summary>Signals that new piano or metronome audio is queued so an idle-suspended stream wakes immediately.</summary>
    public void NotifyAudioActivity()
    {
        Interlocked.Exchange(ref _audioActivityPending, 1);
        if (Volatile.Read(ref _isIdleSuspended) == 0)
            return;
        SignalWakeEvent();
    }

    /// <summary>Simulates a default-device change or <c>AUDCLNT_E_DEVICE_INVALIDATED</c> event for deterministic testing.</summary>
    public void NotifyDefaultDeviceChanged()
    {
        Interlocked.Exchange(ref _deviceInvalidated, 1);
        SignalWakeEvent();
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
        _mixer.SetActivityCallback(null);
        Stop();
    }

    internal static int ResolveCustomStreamSampleRate(uint deviceMixSampleRate)
    {
        if (deviceMixSampleRate == 0 || deviceMixSampleRate > MaxAutoConvertRate)
            return FallbackSampleRate;
        return Math.Clamp((int)deviceMixSampleRate, BuiltInPianoSynth.MinSampleRate, BuiltInPianoSynth.MaxSampleRate);
    }

    internal static bool IsRecoverableDeviceHr(int hr) => IsDeviceInvalidatedHr(hr) || hr == ErrorNotFound;

    private void NotifyEndpointAvailabilityChanged()
    {
        Interlocked.Exchange(ref _endpointAvailabilityChanged, 1);
        SignalWakeEvent();
    }

    private void SignalWakeEvent()
    {
        PumpRunState? state;
        lock (_lifecycleLock)
            state = _runState;
        TrySetWakeEvent(state);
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

    private void RunAudioPump(PumpRunState runState, EventWaitHandle wakeEvent, CancellationToken token)
    {
        IMMDeviceEnumerator? enumerator = null;
        DeviceNotificationClient? notificationClient = null;
        try
        {
            if (_allowWasapi && OperatingSystem.IsWindows())
                TryCreateNotificationEnumerator(out enumerator, out notificationClient);

            int[] backoffMs = [50, 100, 250, 500];
            int[] standbyBackoffMs = [250, 500, 1000, 2000];
            int failIdx = 0, standbyIdx = 0;
            WaitHandle[] waitHandles = [token.WaitHandle, wakeEvent];

            while (!token.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _deviceInvalidated, 0);
                Interlocked.Exchange(ref _endpointAvailabilityChanged, 0);

                if (_allowWasapi)
                {
                    if (enumerator is null && OperatingSystem.IsWindows())
                        TryCreateNotificationEnumerator(out enumerator, out notificationClient);

                    bool sessionStarted = false;
                    WasapiLoopOutcome outcome = TryRunWasapiSession(enumerator, eventDriven: true, runState, wakeEvent, ref sessionStarted, token);
                    if (!token.IsCancellationRequested && outcome == WasapiLoopOutcome.EventModeUnsupported)
                        outcome = TryRunWasapiSession(enumerator, eventDriven: false, runState, wakeEvent, ref sessionStarted, token);
                    if (sessionStarted)
                        failIdx = standbyIdx = 0;
                    if (token.IsCancellationRequested)
                        break;
                    if (outcome == WasapiLoopOutcome.IdleSuspended)
                    {
                        WaitWhileIdleSuspended(runState, wakeEvent, token);
                        continue;
                    }
                    if (outcome == WasapiLoopOutcome.DeviceInvalidated)
                    {
                        Interlocked.Increment(ref _reinitCount);
                        if (WaitForCancelOrWake(waitHandles, backoffMs[failIdx], token))
                            break;
                        failIdx = Math.Min(failIdx + 1, backoffMs.Length - 1);
                        continue;
                    }
                }

                if (_allowWaveOut)
                {
                    WaveOutOutcome waveOutcome = TryRunWaveOutSession(runState, wakeEvent, token);
                    if (token.IsCancellationRequested)
                        break;
                    if (waveOutcome == WaveOutOutcome.IdleSuspended)
                    {
                        WaitWhileIdleSuspended(runState, wakeEvent, token);
                        continue;
                    }
                    if (waveOutcome == WaveOutOutcome.DeviceInvalidated)
                    {
                        Interlocked.Increment(ref _reinitCount);
                        failIdx = standbyIdx = 0;
                        if (WaitForCancelOrWake(waitHandles, backoffMs[0], token))
                            break;
                        continue;
                    }
                }

                // AUD-P0-03: No active audio endpoint right now — enter recoverable standby NullSink and wait for reconnect.
                bool notifyNull = false;
                lock (_lifecycleLock)
                {
                    if (!_disposed && ReferenceEquals(_runState, runState)
                        && _activeBackend is not (AudioOutputBackendKind.None or AudioOutputBackendKind.NullSink))
                    {
                        EnterNullSinkLocked("No active Windows audio endpoint available; waiting for audio device reconnection.");
                        notifyNull = true;
                    }
                }
                if (notifyNull)
                    BackendChanged?.Invoke(AudioOutputBackendKind.NullSink);

                int waitResult = WaitHandle.WaitAny(waitHandles, standbyBackoffMs[standbyIdx]);
                if (waitResult == 0 || token.IsCancellationRequested)
                    break;
                standbyIdx = waitResult == 1 ? 0 : Math.Min(standbyIdx + 1, standbyBackoffMs.Length - 1);
                Interlocked.Increment(ref _reinitCount);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error(LogCategory, "Unhandled exception in audio output pump thread.", ex);
        }
        finally
        {
            Volatile.Write(ref _isIdleSuspended, 0);
            if (enumerator is not null && notificationClient is not null)
                IgnoreExternal(() => _ = enumerator.UnregisterEndpointNotificationCallback(notificationClient));
            ReleaseComObject(enumerator);
            runState.Dispose();
        }
    }

    private void WaitWhileIdleSuspended(PumpRunState runState, EventWaitHandle wakeEvent, CancellationToken token)
    {
        Interlocked.Exchange(ref _isIdleSuspended, 1);
        PublishActiveBackend(runState, AudioOutputBackendKind.IdleSuspended, SampleRate, clearWarning: false);
        WaitHandle[] idleWaits = [token.WaitHandle, wakeEvent];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _audioActivityPending) != 0 || _mixer.HasActiveAudio)
                    break;
                if (WaitHandle.WaitAny(idleWaits, 250) == 0 || token.IsCancellationRequested)
                    break;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isIdleSuspended, 0);
        }
    }

    private static bool WaitForCancelOrWake(WaitHandle[] waitHandles, int timeoutMs, CancellationToken token) =>
        WaitHandle.WaitAny(waitHandles, timeoutMs) == 0 || token.IsCancellationRequested;

    private void TryCreateNotificationEnumerator(out IMMDeviceEnumerator? enumerator, out DeviceNotificationClient? notificationClient)
    {
        enumerator = null;
        notificationClient = null;
        try
        {
            if (Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: false) is not { } enumType
                || Activator.CreateInstance(enumType) is not IMMDeviceEnumerator createdEnum)
                return;
            var client = new DeviceNotificationClient(this);
            _ = createdEnum.RegisterEndpointNotificationCallback(client);
            enumerator = createdEnum;
            notificationClient = client;
        }
        catch (Exception ex)
        {
            AppLog.Warn(LogCategory, "Could not create WASAPI IMMDeviceEnumerator for endpoint notifications.", ex);
            ReleaseComObject(enumerator);
            enumerator = null;
            notificationClient = null;
        }
    }

    private void PublishActiveBackend(PumpRunState ownerRunState, AudioOutputBackendKind kind, int sampleRate, string? warning = null, bool clearWarning = true)
    {
        bool changed = false;
        lock (_lifecycleLock)
        {
            if (!_disposed && ReferenceEquals(_runState, ownerRunState) && _activeBackend != AudioOutputBackendKind.None)
            {
                changed = _activeBackend != kind;
                _activeBackend = kind;
                _sampleRate = sampleRate;
                _channels = 2;
                if (warning is not null)
                    _lastWarning = warning;
                else if (clearWarning && kind is AudioOutputBackendKind.WasapiEventDriven or AudioOutputBackendKind.WasapiPolling)
                    _lastWarning = null;
            }
        }
        if (changed)
            BackendChanged?.Invoke(kind);
    }

    private WasapiLoopOutcome TryRunWasapiSession(
        IMMDeviceEnumerator? enumerator, bool eventDriven, PumpRunState runState,
        EventWaitHandle wakeEvent, ref bool sessionStarted, CancellationToken token)
    {
        if (enumerator is null)
            return WasapiLoopOutcome.Unavailable;

        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioRenderClient? renderClient = null;
        EventWaitHandle? renderEvent = null;
        IntPtr mixFormatPtr = IntPtr.Zero, customFormatPtr = IntPtr.Zero;
        bool started = false;

        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(DataFlowRender, RoleConsole, out device);
            if (hr == ErrorNotFound)
                return WasapiLoopOutcome.NoEndpoint;
            if (hr != 0 || device is null)
                return OutcomeFromHr(hr);

            Guid iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out object clientObj);
            if (hr != 0 || clientObj is not IAudioClient client)
                return OutcomeFromHr(hr);
            audioClient = client;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr != 0 || mixFormatPtr == IntPtr.Zero)
                return OutcomeFromHr(hr);

            WaveFormatEx mixFmt = Marshal.PtrToStructure<WaveFormatEx>(mixFormatPtr);
            int targetRate = ResolveCustomStreamSampleRate(mixFmt.nSamplesPerSec);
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
                int fallbackRate = mixFmt.nSamplesPerSec > 0 ? (int)mixFmt.nSamplesPerSec : FallbackSampleRate;
                if (fallbackRate < BuiltInPianoSynth.MinSampleRate || fallbackRate > BuiltInPianoSynth.MaxSampleRate)
                    return WasapiLoopOutcome.Unavailable;
                targetRate = fallbackRate;
                streamChannels = Math.Max(1, (int)mixFmt.nChannels);
                useFloat = IsFloatFormat(mixFormatPtr, mixFmt);
                if (!useFloat && !IsPcm16Format(mixFormatPtr, mixFmt))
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
            PublishActiveBackend(runState, eventDriven ? AudioOutputBackendKind.WasapiEventDriven : AudioOutputBackendKind.WasapiPolling, targetRate);

            var stereoScratch = new float[bufferFrameCount * 2];
            float[]? multiScratch = streamChannels == 2 ? null : new float[bufferFrameCount * streamChannels];
            short[]? pcm16Scratch = useFloat ? null : new short[bufferFrameCount * streamChannels];

            int prefillHr = FillWasapiBuffer(audioClient, renderClient, bufferFrameCount, streamChannels, useFloat, stereoScratch, multiScratch, pcm16Scratch, out _);
            if (prefillHr != 0)
                return OutcomeFromHr(prefillHr);
            hr = audioClient.Start();
            if (hr != 0)
                return OutcomeFromHr(hr);
            started = true;
            sessionStarted = true;

            long silentFrames = 0;
            WaitHandle[]? waits = renderEvent is not null ? [renderEvent, token.WaitHandle, wakeEvent] : null;
            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _deviceInvalidated) != 0)
                    return WasapiLoopOutcome.DeviceInvalidated;
                if ((waits is not null ? WaitHandle.WaitAny(waits, 100) == 1 : token.WaitHandle.WaitOne(10)) || token.IsCancellationRequested)
                    break;
                if (Volatile.Read(ref _deviceInvalidated) != 0)
                    return WasapiLoopOutcome.DeviceInvalidated;
                int renderHr = FillWasapiBuffer(audioClient, renderClient, bufferFrameCount, streamChannels, useFloat, stereoScratch, multiScratch, pcm16Scratch, out int framesWritten);
                if (renderHr != 0)
                    return OutcomeFromHr(renderHr);

                if (ShouldIdleSuspend(ref silentFrames, framesWritten, targetRate))
                    return WasapiLoopOutcome.IdleSuspended;
            }
            return WasapiLoopOutcome.Stopped;
        }
        catch (COMException ex) when (IsDeviceInvalidatedHr(ex.HResult))
        {
            return WasapiLoopOutcome.DeviceInvalidated;
        }
        catch (OperationCanceledException)
        {
            return WasapiLoopOutcome.Stopped;
        }
        catch (ObjectDisposedException)
        {
            return WasapiLoopOutcome.Stopped;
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
            if (customFormatPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(customFormatPtr);
            if (mixFormatPtr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(mixFormatPtr);
            renderEvent?.Dispose();
            ReleaseComObject(renderClient);
            ReleaseComObject(audioClient);
            ReleaseComObject(device);
        }
    }

    private bool ShouldIdleSuspend(ref long silentFrames, int framesWritten, int sampleRate)
    {
        if (Interlocked.Exchange(ref _audioActivityPending, 0) != 0 || _mixer.HasActiveAudio)
        {
            silentFrames = 0;
            return false;
        }
        long timeoutMs = Volatile.Read(ref _idleSuspendTimeoutMs);
        if (timeoutMs <= 0)
            return false;
        silentFrames += framesWritten;
        long thresholdFrames = Math.Max(1L, (long)sampleRate * timeoutMs / 1000L);
        return silentFrames >= thresholdFrames;
    }

    private int FillWasapiBuffer(
        IAudioClient audioClient, IAudioRenderClient renderClient, uint bufferFrameCount, int streamChannels, bool useFloat,
        float[] stereoScratch, float[]? multiScratch, short[]? pcm16Scratch, out int framesWritten)
    {
        framesWritten = 0;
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

        framesWritten = frameCount;
        return renderClient.ReleaseBuffer(framesAvailable, 0);
    }

    private WaveOutOutcome TryRunWaveOutSession(PumpRunState runState, EventWaitHandle wakeEvent, CancellationToken token)
    {
        if (WaveOutInterop.waveOutGetNumDevs() == 0)
            return WaveOutOutcome.Unavailable;

        const int sampleRate = 44100;
        var format = new WaveFormatEx(WaveFormatTagPcm, 2, sampleRate, sampleRate * 4, 4, 16, 0);
        using var doneEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        if (WaveOutInterop.waveOutOpen(out IntPtr hWaveOut, WaveOutInterop.WaveMapper, ref format, doneEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WaveOutInterop.CallbackEvent) != 0 || hWaveOut == IntPtr.Zero)
            return WaveOutOutcome.Unavailable;

        var buffers = new short[WaveOutBufferCount][];
        var bufferHandles = new GCHandle[WaveOutBufferCount];
        var headerPtrs = new IntPtr[WaveOutBufferCount];
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        try
        {
            _mixer.SetSampleRate(sampleRate);
            PublishActiveBackend(runState, AudioOutputBackendKind.WinMmWaveOut, sampleRate, "Using WinMM waveOut fallback audio.", clearWarning: false);
            for (int i = 0; i < WaveOutBufferCount; i++)
            {
                buffers[i] = new short[WaveOutBufferFrames * 2];
                bufferHandles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                headerPtrs[i] = Marshal.AllocHGlobal(hdrSize);
                Marshal.StructureToPtr(new WaveHdr(bufferHandles[i].AddrOfPinnedObject(), (uint)(buffers[i].Length * sizeof(short))), headerPtrs[i], false);
                if (WaveOutInterop.waveOutPrepareHeader(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                    return WaveOutOutcome.Unavailable;
                _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                if (WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                    return WaveOutOutcome.Unavailable;
            }

            long silentFrames = 0;
            WaitHandle[] waits = [doneEvent, token.WaitHandle, wakeEvent];
            while (!token.IsCancellationRequested)
            {
                if (Volatile.Read(ref _deviceInvalidated) != 0 || Volatile.Read(ref _endpointAvailabilityChanged) != 0)
                    return WaveOutOutcome.DeviceInvalidated;
                if (WaitHandle.WaitAny(waits, 50) == 1 || token.IsCancellationRequested)
                    break;
                if (Volatile.Read(ref _deviceInvalidated) != 0 || Volatile.Read(ref _endpointAvailabilityChanged) != 0)
                    return WaveOutOutcome.DeviceInvalidated;

                int framesWrittenThisTick = 0;
                for (int i = 0; i < WaveOutBufferCount; i++)
                {
                    if ((Marshal.PtrToStructure<WaveHdr>(headerPtrs[i]).dwFlags & WaveOutInterop.WhdrDone) != 0)
                    {
                        _mixer.MixInt16(buffers[i], WaveOutBufferFrames);
                        if (WaveOutInterop.waveOutWrite(hWaveOut, headerPtrs[i], (uint)hdrSize) != 0)
                            return WaveOutOutcome.DeviceInvalidated;
                        framesWrittenThisTick += WaveOutBufferFrames;
                    }
                }
                if (framesWrittenThisTick > 0 && ShouldIdleSuspend(ref silentFrames, framesWrittenThisTick, sampleRate))
                    return WaveOutOutcome.IdleSuspended;
            }
            return WaveOutOutcome.Stopped;
        }
        catch (OperationCanceledException)
        {
            return WaveOutOutcome.Stopped;
        }
        catch (ObjectDisposedException)
        {
            return WaveOutOutcome.Stopped;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            AppLog.Warn(LogCategory, "WinMM waveOut session failed.", ex);
            return WaveOutOutcome.Unavailable;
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

    private static bool IsDeviceInvalidatedHr(int hr) =>
        hr is AudclntEInvalidate or AudclntEServiceNotRunning or AudclntEEndpointCreateFailed or AudclntEResourcesInvalidated;

    private static WasapiLoopOutcome OutcomeFromHr(int hr) =>
        hr == ErrorNotFound ? WasapiLoopOutcome.NoEndpoint
        : IsDeviceInvalidatedHr(hr) ? WasapiLoopOutcome.DeviceInvalidated
        : WasapiLoopOutcome.Unavailable;

    private static bool IsFloatFormat(IntPtr formatPtr, WaveFormatEx baseFmt) =>
        baseFmt.wFormatTag == WaveFormatTagIeeeFloat
        || (baseFmt.wFormatTag == WaveFormatTagExtensible && baseFmt.cbSize >= 22 && Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr).SubFormat == SubtypeIeeeFloat);

    private static bool IsPcm16Format(IntPtr formatPtr, WaveFormatEx baseFmt) =>
        baseFmt.wBitsPerSample == 16
        && (baseFmt.wFormatTag == WaveFormatTagPcm
            || (baseFmt.wFormatTag == WaveFormatTagExtensible && baseFmt.cbSize >= 22 && Marshal.PtrToStructure<WaveFormatExtensible>(formatPtr).SubFormat == SubtypePcm));

    private static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
            IgnoreExternal(() => _ = Marshal.FinalReleaseComObject(obj));
    }

    private static void TryCancelCts(PumpRunState? state)
    {
        if (state is null)
            return;
        try
        {
            state.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void TrySetWakeEvent(PumpRunState? state)
    {
        if (state is null)
            return;
        try
        {
            state.WakeEvent.Set();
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

    private sealed class PumpRunState : IDisposable
    {
        public readonly CancellationTokenSource Cts = new();
        public readonly EventWaitHandle WakeEvent = new(false, EventResetMode.AutoReset);
        private int _refCount = 2;

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                Cts.Dispose();
                WakeEvent.Dispose();
            }
        }
    }

    private enum WasapiLoopOutcome
    {
        Stopped,
        DeviceInvalidated,
        EventModeUnsupported,
        NoEndpoint,
        Unavailable,
        IdleSuspended
    }

    private enum WaveOutOutcome
    {
        Stopped,
        DeviceInvalidated,
        Unavailable,
        IdleSuspended
    }

    private sealed class DeviceNotificationClient(WasapiAudioOutput owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
        {
            if ((dwNewState & DeviceStateActive) != 0)
                owner.NotifyEndpointAvailabilityChanged();
            return 0;
        }
        public int OnDeviceAdded(string pwstrDeviceId)
        {
            owner.NotifyEndpointAvailabilityChanged();
            return 0;
        }
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
        public int OnDefaultDeviceChanged(int flow, int role, string? pwstrDefaultDeviceId)
        {
            if (flow == DataFlowRender && role is RoleConsole or RoleMultimedia)
                owner.NotifyDefaultDeviceChanged();
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WaveFormatEx(ushort tag, ushort ch, uint rate, uint avgBytes, ushort align, ushort bits, ushort cb)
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

    internal static class WaveOutInterop
    {
        internal const uint WaveMapper = 0xFFFFFFFFu, CallbackEvent = 0x00050000u, WhdrDone = 0x00000001u;

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutGetNumDevs();

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutOpen(out IntPtr phwo, uint uDeviceID, ref WaveFormatEx pwfx, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint waveOutClose(IntPtr hwo);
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
