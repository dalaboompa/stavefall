namespace Stavefall.App.Audio;

/// <summary>Thread-safe, zero-allocation audio mixer combining <see cref="BuiltInPianoSynth"/> and metronome clicks.</summary>
public sealed class AudioMixer
{
    private const int Int16ChunkFrames = 256;

    private readonly Lock _sync = new();
    private int _sampleRate, _activeClickFrame;
    private float[] _downbeatClick, _regularClick;
    private float[]? _activeClick;
    private float _metronomeVolume = 0.75f;

    /// <summary>Initializes a new <see cref="AudioMixer"/> with a dedicated or provided <see cref="BuiltInPianoSynth"/>.</summary>
    public AudioMixer(BuiltInPianoSynth? synth = null, int sampleRate = BuiltInPianoSynth.DefaultSampleRate)
    {
        BuiltInPianoSynth.ValidateSampleRate(sampleRate);
        Synth = synth ?? new BuiltInPianoSynth(sampleRate);
        if (Synth.SampleRate != sampleRate)
            Synth.SetSampleRate(sampleRate);
        _sampleRate = sampleRate;
        _downbeatClick = BuildClickSamples(sampleRate, 1200.0, 36, 0.55f);
        _regularClick = BuildClickSamples(sampleRate, 880.0, 30, 0.42f);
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

    /// <summary>Gets a value indicating whether a metronome click is currently playing through the mixer.</summary>
    public bool IsMetronomeClickActive
    {
        get
        {
            lock (_sync)
                return _activeClick is not null && _activeClickFrame < _activeClick.Length;
        }
    }

    /// <summary>Updates the sample rate of the mixer, synthesizer, and metronome click buffers.</summary>
    public void SetSampleRate(int sampleRate)
    {
        BuiltInPianoSynth.ValidateSampleRate(sampleRate);
        Synth.SetSampleRate(sampleRate);
        lock (_sync)
        {
            if (_sampleRate == sampleRate)
                return;
            Volatile.Write(ref _sampleRate, sampleRate);
            _downbeatClick = BuildClickSamples(sampleRate, 1200.0, 36, 0.55f);
            _regularClick = BuildClickSamples(sampleRate, 880.0, 30, 0.42f);
            (_activeClick, _activeClickFrame) = (null, 0);
        }
    }

    /// <summary>Triggers an audible metronome click mixed into the shared audio stream.</summary>
    public void TriggerMetronomeClick(bool isDownbeat)
    {
        lock (_sync)
            (_activeClick, _activeClickFrame) = (isDownbeat ? _downbeatClick : _regularClick, 0);
    }

    /// <summary>Renders <paramref name="frameCount"/> mixed interleaved stereo float frames in [-1, 1] without steady-state allocations.</summary>
    public void Mix(Span<float> interleavedStereo, int frameCount)
    {
        int sampleCount = BuiltInPianoSynth.ValidateRenderArgs(interleavedStereo, frameCount);
        if (sampleCount == 0)
            return;
        Span<float> dst = interleavedStereo.Slice(0, sampleCount);
        Synth.Render(dst, frameCount);

        bool mixedClick = false;
        lock (_sync)
        {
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
        }

        // CE-22a: sanitize any non-finite samples and soft-clip peaks exceeding [-1, 1].
        if (mixedClick)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                float x = dst[i];
                if (!float.IsFinite(x))
                    dst[i] = 0.0f;
                else if (x > 1.0f || x < -1.0f)
                    dst[i] = Math.Clamp(MathF.Tanh(x), -1.0f, 1.0f);
            }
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
}
