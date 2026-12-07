namespace Stavefall.App.Audio;

/// <summary>Produces interleaved stereo float PCM audio samples into a caller-provided span.</summary>
public interface IAudioSampleSource
{
    /// <summary>Renders <paramref name="frameCount"/> interleaved stereo frames in [-1, 1].</summary>
    /// <param name="interleavedStereo">Destination buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to render.</param>
    void Render(Span<float> interleavedStereo, int frameCount);
}

/// <summary>
/// Thread-safe, zero-allocation audio mixer combining <see cref="BuiltInPianoSynth"/>,
/// unified metronome clicks, and optional auxiliary <see cref="IAudioSampleSource"/> streams
/// into a single shared stereo output stream.
/// </summary>
public sealed class AudioMixer
{
    private const int ScratchChunkFrames = 2048;

    private readonly Lock _sync = new();
    private readonly List<IAudioSampleSource> _extraSources = [];
    private readonly float[] _scratch = new float[ScratchChunkFrames * 2];
    private readonly float[] _int16Scratch = new float[ScratchChunkFrames * 2];

    private int _sampleRate;
    private float[] _downbeatClick;
    private float[] _regularClick;
    private float[]? _activeClick;
    private int _activeClickFrame;
    private float _metronomeVolume = 0.75f;

    /// <summary>Initializes a new <see cref="AudioMixer"/> with a dedicated or provided <see cref="BuiltInPianoSynth"/>.</summary>
    /// <param name="synth">Optional piano synthesizer instance; creates a new instance when <c>null</c>.</param>
    /// <param name="sampleRate">Initial output sample rate in Hz.</param>
    public AudioMixer(BuiltInPianoSynth? synth = null, int sampleRate = BuiltInPianoSynth.DefaultSampleRate)
    {
        if (sampleRate < BuiltInPianoSynth.MinSampleRate || sampleRate > BuiltInPianoSynth.MaxSampleRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Sample rate must be between {BuiltInPianoSynth.MinSampleRate} and {BuiltInPianoSynth.MaxSampleRate} Hz.");
        }

        Synth = synth ?? new BuiltInPianoSynth(sampleRate);
        _sampleRate = Synth.SampleRate;
        if (_sampleRate != sampleRate)
        {
            Synth.SetSampleRate(sampleRate);
            _sampleRate = sampleRate;
        }

        _downbeatClick = BuildClickSamples(_sampleRate, 1200.0, 36, 0.55f);
        _regularClick = BuildClickSamples(_sampleRate, 880.0, 30, 0.42f);
    }

    /// <summary>Gets the shared built-in piano synthesizer instance.</summary>
    public BuiltInPianoSynth Synth
    {
        get;
    }

    /// <summary>Gets the current mixer output sample rate in Hz.</summary>
    public int SampleRate
    {
        get
        {
            lock (_sync)
            {
                return _sampleRate;
            }
        }
    }

    /// <summary>Gets or sets the metronome click gain multiplier clamped to [0.0, 1.5].</summary>
    public float MetronomeVolume
    {
        get
        {
            lock (_sync)
            {
                return _metronomeVolume;
            }
        }
        set
        {
            float clamped = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.5f) : 0.75f;
            lock (_sync)
            {
                _metronomeVolume = clamped;
            }
        }
    }

    /// <summary>Gets a value indicating whether a metronome click is currently playing through the mixer.</summary>
    public bool IsMetronomeClickActive
    {
        get
        {
            lock (_sync)
            {
                return _activeClick is not null && _activeClickFrame < _activeClick.Length;
            }
        }
    }

    /// <summary>Updates the sample rate of the mixer, synthesizer, and metronome click buffers.</summary>
    /// <param name="sampleRate">Target sample rate in Hz.</param>
    public void SetSampleRate(int sampleRate)
    {
        if (sampleRate < BuiltInPianoSynth.MinSampleRate || sampleRate > BuiltInPianoSynth.MaxSampleRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Sample rate must be between {BuiltInPianoSynth.MinSampleRate} and {BuiltInPianoSynth.MaxSampleRate} Hz.");
        }

        Synth.SetSampleRate(sampleRate);

        lock (_sync)
        {
            if (_sampleRate == sampleRate)
            {
                return;
            }

            _sampleRate = sampleRate;
            _downbeatClick = BuildClickSamples(sampleRate, 1200.0, 36, 0.55f);
            _regularClick = BuildClickSamples(sampleRate, 880.0, 30, 0.42f);
            _activeClick = null;
            _activeClickFrame = 0;
        }
    }

    /// <summary>Registers an auxiliary <see cref="IAudioSampleSource"/> to be summed with piano and metronome audio.</summary>
    /// <param name="source">Audio source to add.</param>
    public void AddSource(IAudioSampleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_sync)
        {
            if (!_extraSources.Contains(source))
            {
                _extraSources.Add(source);
            }
        }
    }

    /// <summary>Removes a previously registered auxiliary <see cref="IAudioSampleSource"/>.</summary>
    /// <param name="source">Audio source to remove.</param>
    public void RemoveSource(IAudioSampleSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_sync)
        {
            _extraSources.Remove(source);
        }
    }

    /// <summary>Triggers an audible metronome click mixed into the shared audio stream without opening a second device.</summary>
    /// <param name="isDownbeat"><c>true</c> for an accented bar downbeat click; otherwise <c>false</c>.</param>
    public void TriggerMetronomeClick(bool isDownbeat)
    {
        lock (_sync)
        {
            _activeClick = isDownbeat ? _downbeatClick : _regularClick;
            _activeClickFrame = 0;
        }
    }

    /// <summary>Renders <paramref name="frameCount"/> mixed interleaved stereo float frames in [-1, 1] without steady-state allocations.</summary>
    /// <param name="interleavedStereo">Destination buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to render.</param>
    public void Mix(Span<float> interleavedStereo, int frameCount)
    {
        if (frameCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "Frame count cannot be negative.");
        }

        int sampleCount = checked(frameCount * 2);
        if (interleavedStereo.Length < sampleCount)
        {
            throw new ArgumentException("Destination buffer is smaller than frameCount * 2.", nameof(interleavedStereo));
        }

        if (frameCount == 0)
        {
            return;
        }

        Span<float> dst = interleavedStereo.Slice(0, sampleCount);
        Synth.Render(dst, frameCount);

        lock (_sync)
        {
            if (_activeClick is { } click && _activeClickFrame < click.Length)
            {
                int remaining = click.Length - _activeClickFrame;
                int framesToMix = Math.Min(frameCount, remaining);
                float vol = _metronomeVolume;
                for (int f = 0; f < framesToMix; f++)
                {
                    float s = click[_activeClickFrame + f] * vol;
                    int idx = f * 2;
                    dst[idx] += s;
                    dst[idx + 1] += s;
                }

                _activeClickFrame += framesToMix;
                if (_activeClickFrame >= click.Length)
                {
                    _activeClick = null;
                    _activeClickFrame = 0;
                }
            }

            if (_extraSources.Count > 0)
            {
                for (int sIdx = 0; sIdx < _extraSources.Count; sIdx++)
                {
                    IAudioSampleSource src = _extraSources[sIdx];
                    int offsetFrames = 0;
                    while (offsetFrames < frameCount)
                    {
                        int chunkFrames = Math.Min(ScratchChunkFrames, frameCount - offsetFrames);
                        Span<float> scratchSpan = _scratch.AsSpan(0, chunkFrames * 2);
                        src.Render(scratchSpan, chunkFrames);

                        Span<float> dstChunk = dst.Slice(offsetFrames * 2, chunkFrames * 2);
                        for (int i = 0; i < scratchSpan.Length; i++)
                        {
                            dstChunk[i] += scratchSpan[i];
                        }

                        offsetFrames += chunkFrames;
                    }
                }
            }
        }

        for (int i = 0; i < dst.Length; i++)
        {
            float x = dst[i];
            if (x > 1.0f || x < -1.0f)
            {
                dst[i] = Math.Clamp(MathF.Tanh(x), -1.0f, 1.0f);
            }
        }
    }

    /// <summary>Renders <paramref name="frameCount"/> mixed interleaved stereo 16-bit PCM frames without heap allocations.</summary>
    /// <param name="interleavedStereo">Destination buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to render.</param>
    public void MixInt16(Span<short> interleavedStereo, int frameCount)
    {
        if (frameCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "Frame count cannot be negative.");
        }

        int sampleCount = checked(frameCount * 2);
        if (interleavedStereo.Length < sampleCount)
        {
            throw new ArgumentException("Destination buffer is smaller than frameCount * 2.", nameof(interleavedStereo));
        }

        int offsetFrames = 0;
        while (offsetFrames < frameCount)
        {
            int chunkFrames = Math.Min(ScratchChunkFrames, frameCount - offsetFrames);
            Span<float> floatChunk = _int16Scratch.AsSpan(0, chunkFrames * 2);
            Mix(floatChunk, chunkFrames);

            Span<short> dstChunk = interleavedStereo.Slice(offsetFrames * 2, chunkFrames * 2);
            for (int i = 0; i < floatChunk.Length; i++)
            {
                dstChunk[i] = (short)Math.Clamp((int)MathF.Round(floatChunk[i] * 32767.0f), short.MinValue, short.MaxValue);
            }

            offsetFrames += chunkFrames;
        }
    }

    private static float[] BuildClickSamples(int sampleRate, double frequencyHz, int durationMs, float amplitude)
    {
        int sampleCount = Math.Max(1, sampleRate * Math.Max(1, durationMs) / 1000);
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double wave = Math.Sin(2.0 * Math.PI * frequencyHz * t) * 0.75 + Math.Sin(3.0 * Math.PI * frequencyHz * t) * 0.25;
            double env = Math.Exp(-7.5 * i / sampleCount);
            samples[i] = (float)(wave * env * amplitude);
        }
        return samples;
    }
}
