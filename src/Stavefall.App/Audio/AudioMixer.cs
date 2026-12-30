namespace Stavefall.App.Audio;

/// <summary>Lock-free, zero-allocation audio mixer combining <see cref="BuiltInPianoSynth"/> and metronome clicks with a C1-continuous soft-knee limiter.</summary>
public sealed class AudioMixer
{
    /// <summary>Soft-knee limiter onset threshold (C1-continuous into unit headroom).</summary>
    public const float SoftKneeThreshold = 0.85f;

    private const int Int16ChunkFrames = 256;

    private ClickBank _clickBank;
    private int _sampleRate;
    private int _pendingClickKind;
    private int _activeClickPlaying;
    private float[]? _activeClick;
    private int _activeClickFrame;
    private int _activeClickSampleRate;
    private float _metronomeVolume = 0.75f;
    private Action? _activityCallback;

    /// <summary>Initializes a new <see cref="AudioMixer"/> with a dedicated or provided <see cref="BuiltInPianoSynth"/>.</summary>
    public AudioMixer(BuiltInPianoSynth? synth = null, int sampleRate = BuiltInPianoSynth.DefaultSampleRate)
    {
        BuiltInPianoSynth.ValidateSampleRate(sampleRate);
        Synth = synth ?? new BuiltInPianoSynth(sampleRate);
        if (Synth.SampleRate != sampleRate)
            Synth.SetSampleRate(sampleRate);
        _sampleRate = sampleRate;
        _clickBank = CreateClickBank(sampleRate);
        Synth.SetActivityCallback(NotifyAudioActivity);
    }

    /// <summary>Gets the shared built-in piano synthesizer instance.</summary>
    public BuiltInPianoSynth Synth
    {
        get;
    }

    /// <summary>Gets the current mixer output sample rate in Hz.</summary>
    public int SampleRate => Volatile.Read(ref _sampleRate);

    /// <summary>Gets or sets the metronome click gain multiplier clamped to [0.0, 1.5].</summary>
    public float MetronomeVolume
    {
        get => Volatile.Read(ref _metronomeVolume);
        set => Volatile.Write(ref _metronomeVolume, float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.5f) : 0.75f);
    }

    /// <summary>Gets a value indicating whether a metronome click is currently pending or playing through the mixer.</summary>
    public bool IsMetronomeClickActive => Volatile.Read(ref _pendingClickKind) != 0 || Volatile.Read(ref _activeClickPlaying) != 0;

    internal bool HasActiveAudio => Synth.HasAudioActivity || IsMetronomeClickActive;

    internal void SetActivityCallback(Action? callback) => Volatile.Write(ref _activityCallback, callback);

    /// <summary>Updates the sample rate of the mixer, synthesizer, and metronome click buffers without blocking the audio thread.</summary>
    public void SetSampleRate(int sampleRate)
    {
        BuiltInPianoSynth.ValidateSampleRate(sampleRate);
        Synth.SetSampleRate(sampleRate);
        if (Volatile.Read(ref _clickBank).SampleRate == sampleRate)
            return;
        ClickBank nextBank = CreateClickBank(sampleRate);
        Volatile.Write(ref _clickBank, nextBank);
        Volatile.Write(ref _sampleRate, sampleRate);
    }

    /// <summary>Triggers an audible metronome click mixed into the shared audio stream without locking.</summary>
    public void TriggerMetronomeClick(bool isDownbeat)
    {
        Interlocked.Exchange(ref _pendingClickKind, isDownbeat ? 2 : 1);
        NotifyAudioActivity();
    }

    /// <summary>Renders <paramref name="frameCount"/> mixed interleaved stereo float frames in [-1, 1] without steady-state allocations or locks.</summary>
    public void Mix(Span<float> interleavedStereo, int frameCount)
    {
        int sampleCount = BuiltInPianoSynth.ValidateRenderArgs(interleavedStereo, frameCount);
        if (sampleCount == 0)
            return;
        Span<float> dst = interleavedStereo.Slice(0, sampleCount);
        Synth.Render(dst, frameCount);

        ClickBank bank = Volatile.Read(ref _clickBank);
        int pending = Interlocked.Exchange(ref _pendingClickKind, 0);
        if (pending != 0)
        {
            _activeClick = pending == 2 ? bank.Downbeat : bank.Regular;
            _activeClickFrame = 0;
            _activeClickSampleRate = bank.SampleRate;
        }
        else if (_activeClick is not null && _activeClickSampleRate != bank.SampleRate)
        {
            _activeClick = null;
            _activeClickFrame = 0;
            _activeClickSampleRate = bank.SampleRate;
        }

        bool mixedClick = false;
        if (_activeClick is { } click && _activeClickFrame < click.Length)
        {
            int framesToMix = Math.Min(frameCount, click.Length - _activeClickFrame);
            float vol = Volatile.Read(ref _metronomeVolume);
            for (int f = 0; f < framesToMix; f++)
            {
                float s = click[_activeClickFrame + f] * vol;
                dst[f * 2] += s;
                dst[(f * 2) + 1] += s;
            }
            mixedClick = true;
            _activeClickFrame += framesToMix;
            if (_activeClickFrame >= click.Length)
                (_activeClick, _activeClickFrame) = (null, 0);
        }
        Volatile.Write(ref _activeClickPlaying, _activeClick is not null ? 1 : 0);

        // CE-22a / AUD-P0-06: sanitize non-finite samples and apply a C1-continuous soft-knee limiter above 0.85f.
        if (mixedClick)
        {
            for (int i = 0; i < dst.Length; i++)
                dst[i] = SoftLimitSample(dst[i]);
        }
    }

    /// <summary>Renders <paramref name="frameCount"/> mixed interleaved stereo 16-bit PCM frames without heap allocations.</summary>
    public void MixInt16(Span<short> interleavedStereo, int frameCount)
    {
        if (BuiltInPianoSynth.ValidateRenderArgs(interleavedStereo, frameCount) == 0)
            return;
        Span<float> floatChunk = stackalloc float[Int16ChunkFrames * 2];
        for (int offset = 0; offset < frameCount;)
        {
            int chunk = Math.Min(Int16ChunkFrames, frameCount - offset);
            Span<float> fSpan = floatChunk.Slice(0, chunk * 2);
            Mix(fSpan, chunk);
            BuiltInPianoSynth.ConvertFloatToInt16(fSpan, interleavedStereo.Slice(offset * 2, chunk * 2));
            offset += chunk;
        }
    }

    /// <summary>Applies a C1-continuous soft-knee limiter above <see cref="SoftKneeThreshold"/> and sanitizes non-finite values.</summary>
    public static float SoftLimitSample(float x)
    {
        if (!float.IsFinite(x))
            return 0.0f;
        const float knee = SoftKneeThreshold;
        const float headroom = 1.0f - knee;
        float ax = MathF.Abs(x);
        if (ax <= knee)
            return x;
        float limited = knee + (headroom * MathF.Tanh((ax - knee) / headroom));
        return MathF.CopySign(MathF.Min(limited, 1.0f), x);
    }

    internal static float[] BuildClickSamples(int sampleRate, double frequencyHz, int durationMs, double amplitude)
    {
        int sampleCount = Math.Max(1, sampleRate * Math.Max(1, durationMs) / 1000);
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double wave = (Math.Sin(2.0 * Math.PI * frequencyHz * t) * 0.75) + (Math.Sin(3.0 * Math.PI * frequencyHz * t) * 0.25);
            samples[i] = (float)(wave * Math.Exp(-7.5 * i / sampleCount) * amplitude);
        }
        return samples;
    }

    private void NotifyAudioActivity() => Volatile.Read(ref _activityCallback)?.Invoke();

    private static ClickBank CreateClickBank(int sampleRate) =>
        new(sampleRate, BuildClickSamples(sampleRate, 1200.0, 36, 0.55f), BuildClickSamples(sampleRate, 880.0, 30, 0.42f));

    private sealed class ClickBank(int sampleRate, float[] downbeat, float[] regular)
    {
        public int SampleRate { get; } = sampleRate;
        public float[] Downbeat { get; } = downbeat;
        public float[] Regular { get; } = regular;
    }
}
