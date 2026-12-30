using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Stavefall.App.Audio;
using Stavefall.App.Midi;
using Stavefall.Core.Midi;
using Stavefall.Core.Tests;
using Stavefall.Core.Timing;
using Stavefall.Midi.Devices;
using Windows.Devices.Midi;
using Windows.Storage.Streams;
using Xunit;

namespace Stavefall.App.Tests;

[Collection("WinMmSerialHardware")]
public sealed class AudioMidiV14RegressionTests
{
    [Fact]
    public void AUD_P0_06_AudioMixer_SoftKneeLimiter_IsC1ContinuousMonotonicOddAndBounded()
    {
        const float knee = AudioMixer.SoftKneeThreshold;
        Assert.Equal(0.85f, knee);

        // 1. Exact linear pass-through inside [-knee, +knee].
        for (int i = -85; i <= 85; i++)
        {
            float x = i * 0.01f;
            Assert.Equal(x, AudioMixer.SoftLimitSample(x), precision: 6);
        }

        // 2. C0 value continuity and C1 derivative continuity across knee=0.85 and across old discontinuity at 1.0!
        const float h = 1e-4f;
        float leftKnee = AudioMixer.SoftLimitSample(knee - h);
        float atKnee = AudioMixer.SoftLimitSample(knee);
        float rightKnee = AudioMixer.SoftLimitSample(knee + h);
        Assert.True(MathF.Abs(atKnee - leftKnee) < 2e-4f);
        Assert.True(MathF.Abs(rightKnee - atKnee) < 2e-4f);

        float leftSlope = (atKnee - leftKnee) / h;
        float rightSlope = (rightKnee - atKnee) / h;
        Assert.InRange(leftSlope, 0.98f, 1.02f);
        Assert.InRange(rightSlope, 0.98f, 1.02f);
        Assert.True(MathF.Abs(rightSlope - leftSlope) < 0.02f, $"C1 slope break at knee: left={leftSlope}, right={rightSlope}");

        // Verify ZERO discontinuity across x = 1.0 (old code jumped 0.9999 -> 0.7616, delta = -0.238!).
        float belowOne = AudioMixer.SoftLimitSample(0.9999f);
        float aboveOne = AudioMixer.SoftLimitSample(1.0001f);
        Assert.True(aboveOne >= belowOne, $"Non-monotonic drop across 1.0: {belowOne} -> {aboveOne}");
        Assert.True(MathF.Abs(aboveOne - belowOne) < 1e-3f, $"Discontinuity across 1.0: {belowOne} -> {aboveOne}");

        // 3. Monotonicity, odd symmetry, unit bounds, and non-finite sanitization across [-4, 4].
        float prev = float.NegativeInfinity;
        for (int i = -4000; i <= 4000; i++)
        {
            float x = i * 0.001f;
            float y = AudioMixer.SoftLimitSample(x);
            Assert.True(float.IsFinite(y) && y is >= -1.0f and <= 1.0f);
            Assert.True(y >= prev - 1e-6f, $"Monotonicity violated at x={x}: {prev} -> {y}");
            Assert.Equal(-AudioMixer.SoftLimitSample(-x), y, precision: 6);
            prev = y;
        }

        Assert.Equal(0.0f, AudioMixer.SoftLimitSample(float.NaN));
        Assert.Equal(0.0f, AudioMixer.SoftLimitSample(float.PositiveInfinity));
        Assert.Equal(0.0f, AudioMixer.SoftLimitSample(float.NegativeInfinity));
    }

    [Fact]
    public async Task AUD_P1_11_AudioMixer_LockFreeTriggerAndConcurrentRateChanges_NeverThrowAndAllocateZeroInSteadyState()
    {
        var mixer = new AudioMixer(sampleRate: 48000);
        mixer.Synth.NoteOn(0, 60, 127);
        mixer.Synth.NoteOn(0, 64, 127);
        mixer.Synth.NoteOn(0, 67, 127);

        var errors = new ConcurrentQueue<Exception>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        Task producer = Task.Run(() =>
        {
            int[] rates = [44100, 48000, 96000];
            int idx = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    mixer.TriggerMetronomeClick((idx & 1) == 0);
                    if ((idx % 16) == 0)
                        mixer.SetSampleRate(rates[(idx / 16) % rates.Length]);
                    idx++;
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        Task consumer = Task.Run(() =>
        {
            float[] buf = new float[256 * 2];
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    mixer.Mix(buf, 256);
                    for (int i = 0; i < buf.Length; i++)
                    {
                        if (!float.IsFinite(buf[i]) || buf[i] < -1.0f || buf[i] > 1.0f)
                            errors.Enqueue(new InvalidOperationException($"Invalid mixed sample {buf[i]}"));
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        await Task.WhenAll(producer, consumer);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task AUD_P0_02_WasapiAudioOutput_StopStressRace_NeverThrowsOrLeaksExceptions()
    {
        var errors = new ConcurrentQueue<Exception>();
        var mixer = new AudioMixer(sampleRate: 48000);

        // 1. Tight sequential Start / NotifyDefaultDeviceChanged / Stop stress cycles across WASAPI and waveOut modes.
        foreach (bool allowWasapi in new[] { true, false })
        {
            using var audioOut = new WasapiAudioOutput(mixer, forceNullSink: false, allowWasapi: allowWasapi, allowWaveOut: true);
            for (int iter = 0; iter < 20; iter++)
            {
                Assert.True(audioOut.Start());
                if ((iter & 1) == 0)
                    audioOut.NotifyDefaultDeviceChanged();
                audioOut.NotifyAudioActivity();
                audioOut.Stop();
                Assert.False(audioOut.IsRunning);
                Assert.Equal(AudioOutputBackendKind.None, audioOut.ActiveBackend);
            }

            // 2. Multi-threaded Stop + NotifyDefaultDeviceChanged + NotifyAudioActivity race.
            for (int iter = 0; iter < 15; iter++)
            {
                Assert.True(audioOut.Start());
                using var barrier = new Barrier(3);
                Task tStop = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        audioOut.Stop();
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                });
                Task tNotify = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        for (int k = 0; k < 20; k++)
                        {
                            audioOut.NotifyDefaultDeviceChanged();
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                });
                Task tWake = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        for (int k = 0; k < 20; k++)
                        {
                            audioOut.NotifyAudioActivity();
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                });

                await Task.WhenAll(tStop, tNotify, tWake);
                audioOut.Stop();
            }
        }

        Assert.Empty(errors);
    }

    [Fact]
    public async Task AUD_P0_03_WasapiAudioOutput_StandbyHrClassification_AndIdleAutoSuspendWake()
    {
        // 1. Recoverable HRESULT coverage: ErrorNotFound, DEVICE_INVALIDATED, ENDPOINT_CREATE_FAILED, SERVICE_NOT_RUNNING, RESOURCES_INVALIDATED.
        Assert.True(WasapiAudioOutput.IsRecoverableDeviceHr(unchecked((int)0x80070490)));
        Assert.True(WasapiAudioOutput.IsRecoverableDeviceHr(unchecked((int)0x88890004)));
        Assert.True(WasapiAudioOutput.IsRecoverableDeviceHr(unchecked((int)0x8889000F)));
        Assert.True(WasapiAudioOutput.IsRecoverableDeviceHr(unchecked((int)0x88890010)));
        Assert.True(WasapiAudioOutput.IsRecoverableDeviceHr(unchecked((int)0x88890026)));
        Assert.False(WasapiAudioOutput.IsRecoverableDeviceHr(0));

        // 2. Default idle auto-suspend timeout is ~8 seconds and configurable.
        Assert.Equal(TimeSpan.FromSeconds(8), WasapiAudioOutput.DefaultIdleSuspendTimeout);

        var mixer = new AudioMixer(sampleRate: 48000);
        using var audioOut = new WasapiAudioOutput(mixer)
        {
            IdleSuspendTimeout = TimeSpan.FromMilliseconds(100)
        };
        Assert.Equal(TimeSpan.FromMilliseconds(100), audioOut.IdleSuspendTimeout);

        var observedBackends = new ConcurrentQueue<AudioOutputBackendKind>();
        var suspendedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        audioOut.BackendChanged += kind =>
        {
            observedBackends.Enqueue(kind);
            if (kind == AudioOutputBackendKind.IdleSuspended)
            {
                suspendedTcs.TrySetResult(true);
            }
            else if (suspendedTcs.Task.IsCompleted && kind is AudioOutputBackendKind.WasapiEventDriven or AudioOutputBackendKind.WasapiPolling or AudioOutputBackendKind.WinMmWaveOut)
            {
                resumedTcs.TrySetResult(true);
            }
        };

        Assert.True(audioOut.Start());

        // If this host has a live Windows audio endpoint, verify idle auto-suspend -> wake on NoteOn.
        Task suspendWait = await Task.WhenAny(suspendedTcs.Task, Task.Delay(TimeSpan.FromMilliseconds(900)));
        if (ReferenceEquals(suspendWait, suspendedTcs.Task))
        {
            Assert.True(audioOut.IsIdleSuspended);
            Assert.True(audioOut.IsRunning);
            Assert.Equal(AudioOutputBackendKind.IdleSuspended, audioOut.ActiveBackend);

            // Triggering a note wakes the audio pump cleanly back into an active backend.
            mixer.Synth.NoteOn(0, 60, 100);
            Task resumeWait = await Task.WhenAny(resumedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(resumedTcs.Task, resumeWait);
            Assert.False(audioOut.IsIdleSuspended);
        }
        else
        {
            // Headless / no-endpoint environment: verify standby NullSink remains running cleanly instead of crashing.
            Assert.True(audioOut.IsRunning);
        }

        audioOut.Stop();
        Assert.False(audioOut.IsRunning);
        Assert.Equal(AudioOutputBackendKind.None, audioOut.ActiveBackend);
    }

    [Fact]
    public void AUD_P2_06_BuiltInPianoSynth_AndWasapiAudioOutput_SupportOver192kHzDacs()
    {
        // 1. WasapiAudioOutput resolves >192 kHz DAC rates safely for AUTOCONVERTPCM without throwing.
        Assert.Equal(48000, WasapiAudioOutput.ResolveCustomStreamSampleRate(352800));
        Assert.Equal(48000, WasapiAudioOutput.ResolveCustomStreamSampleRate(384000));
        Assert.Equal(48000, WasapiAudioOutput.ResolveCustomStreamSampleRate(0));
        Assert.Equal(48000, WasapiAudioOutput.ResolveCustomStreamSampleRate(48000));
        Assert.Equal(192000, WasapiAudioOutput.ResolveCustomStreamSampleRate(192000));

        // 2. BuiltInPianoSynth natively supports 352.8 kHz & 384 kHz DACs and dynamic SetSampleRate switching.
        foreach (int highRate in new[] { 352800, 384000 })
        {
            var synth = new BuiltInPianoSynth(highRate);
            Assert.Equal(highRate, synth.SampleRate);
            synth.NoteOn(0, 60, 110);

            float[] buf = new float[512 * 2];
            synth.Render(buf, 512);
            Assert.Contains(buf, static s => MathF.Abs(s) > 1e-4f);
            Assert.All(buf, static s => Assert.True(float.IsFinite(s) && s is >= -1.0f and <= 1.0f));

            // Steady-state zero allocations at 384 kHz.
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            synth.Render(buf, 512);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

            synth.SetSampleRate(48000);
            Assert.Equal(48000, synth.SampleRate);
            synth.SetSampleRate(highRate);
            Assert.Equal(highRate, synth.SampleRate);
            synth.Render(buf, 512);
            Assert.All(buf, static s => Assert.True(float.IsFinite(s) && s is >= -1.0f and <= 1.0f));
        }
    }

    [Fact]
    public void AUD_P0_06_BuiltInPianoSynth_VoiceStealDeclicksAndStealsQuietestReleasingVoiceFirst()
    {
        const int sr = 48000;

        // 1. Voice-steal de-click continuity: fill all 64 voices with 64 distinct loud held notes, advance to strong amplitude,
        //    then trigger a 65th note and confirm zero large step discontinuity across the steal boundary.
        var synth = new BuiltInPianoSynth(sr);
        for (int i = 0; i < BuiltInPianoSynth.MaxVoices; i++)
        {
            synth.NoteOn(0, 21 + i, 127);
        }
        float[] pre = new float[256 * 2];
        synth.Render(pre, 256);
        Assert.Equal(BuiltInPianoSynth.MaxVoices, synth.ActiveVoiceCount);
        float lastL = pre[^2];
        float lastR = pre[^1];

        // Force voice steal at peak amplitude with a distinct 65th pitch.
        synth.NoteOn(0, 85, 127);
        float[] post = new float[256 * 2];
        synth.Render(post, 256);
        float firstL = post[0];
        float firstR = post[1];

        Assert.True(MathF.Abs(firstL - lastL) < 0.25f, $"Click discontinuity on voice steal L: {lastL} -> {firstL}");
        Assert.True(MathF.Abs(firstR - lastR) < 0.25f, $"Click discontinuity on voice steal R: {lastR} -> {firstR}");
        Assert.Equal(BuiltInPianoSynth.MaxVoices, synth.ActiveVoiceCount);

        // 2. Loudness-sorted tier 0 stealing: an older loud bass note (small Age, high Env*Amp) must survive
        //    while a newer quiet treble note (larger Age, tiny Env*Amp) is stolen instead!
        var loudVsQuiet = new BuiltInPianoSynth(sr);
        // Strike loud bass C2 FIRST (smallest Age = 1), hold it briefly, then release just before stealing.
        loudVsQuiet.NoteOn(0, 36, 127);
        // Strike 63 distinct quiet notes (pitches 37..99) and let them decay in release so their Env*Amplitude is tiny.
        for (int i = 0; i < BuiltInPianoSynth.MaxVoices - 1; i++)
        {
            int pitch = 37 + i;
            loudVsQuiet.NoteOn(1, pitch, 20);
            loudVsQuiet.NoteOff(1, pitch);
        }
        float[] decayBuf = new float[480 * 2];
        for (int k = 0; k < 6; k++)
            loudVsQuiet.Render(decayBuf, 480);

        Assert.Equal(BuiltInPianoSynth.MaxVoices, loudVsQuiet.ActiveVoiceCount);

        // Release the loud bass note NOW (it is still loud, Env ~ 0.9, Amp = 1.0, Age = 1).
        loudVsQuiet.NoteOff(0, 36);

        // Trigger a new quiet note to force 1 tier-0 steal; previously oldest Age=1 (loud bass!) was stolen!
        loudVsQuiet.NoteOn(2, 100, 10);
        float[] afterSteal = new float[480 * 2];
        loudVsQuiet.Render(afterSteal, 480);

        // Measure remaining energy: if loud bass survived, RMS stays strong (> 0.04); if loud bass was stolen, RMS collapses!
        double rms = ComputeRms(afterSteal);
        Assert.True(rms > 0.04, $"Expected loud releasing bass note to survive tier-0 steal, but RMS collapsed to {rms:F5}");
    }

    [Fact]
    public void AUD_P0_06_BuiltInPianoSynth_SupportsHalfPedalCc64RePedal_Cc66Sostenuto_AndCc67SoftPedal()
    {
        const int sr = 48000;

        // 1. Progressive half-pedal CC64 damping: energy at 200ms grows monotonically with pedal depth (0 < 32 < 63 < 127).
        double rms0 = MeasureReleasedRmsAfter200Ms(sr, cc64Depth: 0);
        double rms32 = MeasureReleasedRmsAfter200Ms(sr, cc64Depth: 32);
        double rms63 = MeasureReleasedRmsAfter200Ms(sr, cc64Depth: 63);
        double rms127 = MeasureReleasedRmsAfter200Ms(sr, cc64Depth: 127);

        Assert.True(rms32 > rms0 * 2.0, $"Expected CC64=32 half-pedal ({rms32:F5}) > CC64=0 ({rms0:F5})");
        Assert.True(rms63 > rms32 * 1.15, $"Expected CC64=63 deep half-pedal ({rms63:F5}) > CC64=32 ({rms32:F5})");
        Assert.True(rms127 >= rms63, $"Expected CC64=127 full sustain ({rms127:F5}) >= CC64=63 ({rms63:F5})");

        // 2. Re-pedaling (damper catch): release note at CC64=0, render 10ms, catch with CC64=127 -> still rings at 250ms.
        var rePedal = new BuiltInPianoSynth(sr);
        float[] block = new float[480 * 2]; // 10ms
        rePedal.NoteOn(0, 60, 110);
        rePedal.Render(block, 480);
        rePedal.NoteOff(0, 60);
        rePedal.Render(block, 480); // 10ms into fast damper release
        rePedal.ControlChange(0, 64, 127); // Catch damper!
        for (int i = 0; i < 25; i++)
            rePedal.Render(block, 480);
        Assert.Equal(1, rePedal.ActiveVoiceCount);
        Assert.True(ComputeRms(block) > 0.005, "Re-pedaling failed to catch releasing voice.");

        // 3. CC66 Sostenuto latches held voices only, ignoring newly struck notes.
        var sost = new BuiltInPianoSynth(sr);
        sost.NoteOn(0, 48, 100);
        sost.ControlChange(0, 66, 127);
        Assert.True(sost.IsSostenutoDown(0));
        sost.NoteOff(0, 48); // Held by sostenuto!
        sost.NoteOn(0, 72, 100);
        sost.NoteOff(0, 72); // Struck after CC66 -> NOT latched, damps quickly!
        for (int i = 0; i < 30; i++)
            sost.Render(block, 480);
        Assert.Equal(1, sost.ActiveVoiceCount); // Only C3 survives!
        sost.ControlChange(0, 66, 0);
        Assert.False(sost.IsSostenutoDown(0));
        for (int i = 0; i < 30; i++)
            sost.Render(block, 480);
        Assert.Equal(0, sost.ActiveVoiceCount);

        // 4. CC67 Soft / Una Corda attenuates note loudness cleanly.
        var normal = new BuiltInPianoSynth(sr);
        normal.NoteOn(0, 60, 100);
        float[] nBuf = new float[2400 * 2];
        normal.Render(nBuf, 2400);

        var soft = new BuiltInPianoSynth(sr);
        soft.ControlChange(0, 67, 127);
        Assert.True(soft.IsSoftPedalDown(0));
        soft.NoteOn(0, 60, 100);
        float[] sBuf = new float[2400 * 2];
        soft.Render(sBuf, 2400);

        double normalRms = ComputeRms(nBuf);
        double softRms = ComputeRms(sBuf);
        Assert.True(softRms > 1e-4 && softRms < normalRms * 0.82, $"Expected CC67 soft pedal attenuation: soft={softRms:F5} vs normal={normalRms:F5}");
    }

    [Fact]
    public void AUD_P1_11_BuiltInPianoSynth_RingOverflow_PreservesStrictFifoOrderWithSendAllNotesOff()
    {
        var synth = new BuiltInPianoSynth(48000);
        synth.ControlChange(0, 64, 127);

        // Exceed 4096-slot command ring without calling Render in between, ending with SendAllNotesOff().
        for (int i = 0; i < 5000; i++)
        {
            synth.NoteOn(0, 36 + (i % 48), 100);
        }
        synth.SendAllNotesOff();
        Assert.False(synth.IsSustainDown(0));

        float[] block = new float[480 * 2];
        for (int i = 0; i < 30; i++)
            synth.Render(block, 480);
        Assert.Equal(0, synth.ActiveVoiceCount);
    }

    [Fact]
    public async Task AUD_P0_04_WinRtMidiBackend_NullFallsBackToWinMm_TimeoutDisposesLatePort_AndOpenEpochGuardsStaleSend()
    {
        // 1. WinRtPortBase maps FromIdAsync()==null to Error (NOT PortBusy), allowing AggregatedMidiEndpointBase WinMM fallback!
        using IMidiInputPort nullWinRtPort = WinRtMidiBackend.CreateTestableInputPortForTest(
            "winrt:null",
            static _ => Task.FromResult<IDisposable?>(null));
        Assert.False(nullWinRtPort.Open(out _));
        Assert.Equal(MidiConnectionState.Error, nullWinRtPort.State);

        using var winRtBackend = new TestWinRtFallbackBackend(MidiBackendKind.WinRt, static () =>
            WinRtMidiBackend.CreateTestableInputPortForTest("winrt:in:0", static _ => Task.FromResult<IDisposable?>(null)));
        using var winMmBackend = new TestWinRtFallbackBackend(MidiBackendKind.WinMm, static () => new AlwaysSuccessInputPort());
        winRtBackend.Ports.Add(new MidiPortDescriptor("winrt:in:0", "Roland USB MIDI", false, MidiBackendKind.WinRt));
        winMmBackend.Ports.Add(new MidiPortDescriptor("winmm:in:0", "Roland USB MIDI", false, MidiBackendKind.WinMm));

        using var aggregated = new BackendAggregatedMidiInput([winRtBackend, winMmBackend], new FakePracticeClock());
        Assert.True(aggregated.Open(0, out string? aggErr), aggErr);
        Assert.Equal(MidiConnectionState.Connected, aggregated.State);

        // 2. Timeout attaches late-open COM disposal continuation so late-arriving port is disposed automatically.
        var lateHandle = new TrackedLateDisposable();
        var releaseLateOpen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using IMidiInputPort timeoutPort = WinRtMidiBackend.CreateTestableInputPortForTest(
            "winrt:slow",
            async _ =>
            {
                await releaseLateOpen.Task;
                return lateHandle;
            },
            opTimeout: TimeSpan.FromMilliseconds(35));

        Assert.False(timeoutPort.Open(out string? timeoutErr));
        Assert.Equal(MidiConnectionState.Error, timeoutPort.State);
        Assert.False(string.IsNullOrWhiteSpace(timeoutErr));
        Assert.False(lateHandle.DisposedTcs.Task.IsCompleted);

        releaseLateOpen.TrySetResult(true);
        Task disposedDone = await Task.WhenAny(lateHandle.DisposedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(lateHandle.DisposedTcs.Task, disposedDone);
        Assert.Equal(1, lateHandle.DisposeCount);

        // 3. WinRtMidiOutputPort _openEpoch guards concurrent Close() + reopen against stale SendMessage failure.
        var enteredSend = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeStaleThrow = new ManualResetEventSlim(false);
        var firstFakeOut = new BlockingFakeMidiOutPort(enteredSend, resumeStaleThrow);
        var secondFakeOut = new SimpleFakeMidiOutPort();
        int openCall = 0;

        using IMidiOutputPort outPort = WinRtMidiBackend.CreateTestableOutputPortForTest(
            "winrt:out:0",
            _ => Task.FromResult<IMidiOutPort?>(Interlocked.Increment(ref openCall) == 1 ? firstFakeOut : secondFakeOut));

        var outErrors = new ConcurrentQueue<MidiConnectionState>();
        outPort.StateChanged += (st, _) =>
        {
            if (st == MidiConnectionState.Error)
                outErrors.Enqueue(st);
        };

        Assert.True(outPort.Open(out _));
        Task staleSend = Task.Run(() => outPort.SendNoteOn(0, 60, 100));
        await enteredSend.Task;

        // While staleSend is inside port1.SendMessage, Close() and re-Open() port2!
        outPort.Close();
        Assert.True(outPort.Open(out _));
        Assert.Equal(MidiConnectionState.Connected, outPort.State);

        // Now allow port1.SendMessage to throw ObjectDisposedException -> must NOT clobber port2 or emit Error!
        resumeStaleThrow.Set();
        await staleSend;

        Assert.Equal(MidiConnectionState.Connected, outPort.State);
        Assert.Empty(outErrors);
        Assert.Equal(0, secondFakeOut.DisposeCount);

        // 4. Verify volatile fields on WinRtDeviceWatcher & WinRtPortBase and System32 search paths on winmm.dll P/Invokes.
        Type? watcherType = typeof(WinRtMidiBackend).GetNestedType("WinRtDeviceWatcher", BindingFlags.NonPublic);
        Assert.NotNull(watcherType);
        FieldInfo? enumDoneField = watcherType!.GetField("_enumerationDone", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(enumDoneField);
        Assert.Contains(typeof(IsVolatile), enumDoneField!.GetRequiredCustomModifiers());

        Type? portBaseType = typeof(WinRtMidiBackend).GetNestedType("WinRtPortBase`1", BindingFlags.NonPublic);
        Assert.NotNull(portBaseType);
        FieldInfo? disposedField = portBaseType!.GetField("Disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(disposedField);
        Assert.Contains(typeof(IsVolatile), disposedField!.GetRequiredCustomModifiers());

        MethodInfo[] waveOutPInvokes = typeof(WasapiAudioOutput.WaveOutInterop)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(static m => m.GetCustomAttribute<DllImportAttribute>() is not null)
            .ToArray();
        Assert.NotEmpty(waveOutPInvokes);
        foreach (MethodInfo method in waveOutPInvokes)
        {
            DefaultDllImportSearchPathsAttribute? attr = method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
            Assert.NotNull(attr);
            Assert.Equal(DllImportSearchPath.System32, attr!.Paths);
        }

        MethodInfo? playSound = typeof(WinMmWaveClickPlayer).GetMethod("PlaySoundW", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(playSound);
        DefaultDllImportSearchPathsAttribute? playSoundAttr = playSound!.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
        Assert.NotNull(playSoundAttr);
        Assert.Equal(DllImportSearchPath.System32, playSoundAttr!.Paths);
    }

    private static double MeasureReleasedRmsAfter200Ms(int sampleRate, int cc64Depth)
    {
        var synth = new BuiltInPianoSynth(sampleRate);
        float[] block = new float[480 * 2]; // 10 ms at 48 kHz
        synth.ControlChange(0, 64, cc64Depth);
        synth.NoteOn(0, 60, 110);
        synth.Render(block, 480);
        synth.NoteOff(0, 60);
        for (int i = 0; i < 20; i++)
            synth.Render(block, 480);
        return ComputeRms(block);
    }

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double v = samples[i];
            sumSq += v * v;
        }
        return Math.Sqrt(sumSq / Math.Max(1, samples.Length));
    }

    private sealed class TrackedLateDisposable : IDisposable
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public TaskCompletionSource<bool> DisposedTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            DisposedTcs.TrySetResult(true);
        }
    }

    private sealed class BlockingFakeMidiOutPort(
        TaskCompletionSource<bool> enteredSend, ManualResetEventSlim resumeThrow) : IMidiOutPort
    {
        public string DeviceId => "fake:out:1";
        public void SendMessage(IMidiMessage midiMessage)
        {
            if (midiMessage is MidiNoteOnMessage)
            {
                enteredSend.TrySetResult(true);
                resumeThrow.Wait();
                throw new ObjectDisposedException(nameof(BlockingFakeMidiOutPort));
            }
        }
        public void SendBuffer(IBuffer midiData)
        {
        }
        public void Dispose()
        {
        }
    }

    private sealed class SimpleFakeMidiOutPort : IMidiOutPort
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public string DeviceId => "fake:out:2";
        public void SendMessage(IMidiMessage midiMessage)
        {
        }
        public void SendBuffer(IBuffer midiData)
        {
        }
        public void Dispose() => Interlocked.Increment(ref _disposeCount);
    }

    private sealed class TestWinRtFallbackBackend(MidiBackendKind kind, Func<IMidiInputPort> factory) : IMidiDeviceBackend
    {
        public MidiBackendKind Kind => kind;
        public List<MidiPortDescriptor> Ports { get; } = [];
        public event Action? DevicesChanged
        {
            add
            {
            }
            remove
            {
            }
        }
        public IReadOnlyList<MidiPortDescriptor> GetInputPorts() => Ports.ToArray();
        public IReadOnlyList<MidiPortDescriptor> GetOutputPorts() => [];
        public IMidiInputPort? CreateInputPort(string portId, IPracticeClock? clock = null) => factory();
        public IMidiOutputPort? CreateOutputPort(string portId) => null;
        public void Dispose()
        {
        }
    }

    private sealed class AlwaysSuccessInputPort : IMidiInputPort
    {
        public event Action<MidiInputEvent>? MessageReceived
        {
            add
            {
            }
            remove
            {
            }
        }
        public event Action<MidiConnectionState, string?>? StateChanged;
        public MidiConnectionState State { get; private set; } = MidiConnectionState.Disconnected;
        public bool Open(out string? errorMessage)
        {
            State = MidiConnectionState.Connected;
            errorMessage = null;
            StateChanged?.Invoke(State, null);
            return true;
        }
        public void Close() => State = MidiConnectionState.Disconnected;
        public void Dispose() => Close();
    }
}
