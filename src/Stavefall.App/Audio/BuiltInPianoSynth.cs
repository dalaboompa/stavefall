namespace Stavefall.App.Audio;

/// <summary>
/// Pure-managed, zero-allocation polyphonic piano synthesizer with velocity-sensitive harmonic
/// timbre, pitch-dependent string decay, CC64 sustain pedal modeling, smooth same-note re-strike
/// crossfading, deterministic voice stealing, and soft-clipped stereo output.
/// </summary>
public sealed class BuiltInPianoSynth
{
    /// <summary>Maximum simultaneous polyphony.</summary>
    public const int MaxVoices = 64;

    /// <summary>Default output sample rate in Hz.</summary>
    public const int DefaultSampleRate = 48000;

    /// <summary>Minimum supported output sample rate in Hz.</summary>
    public const int MinSampleRate = 8000;

    /// <summary>Maximum supported output sample rate in Hz.</summary>
    public const int MaxSampleRate = 192000;

    private const int MidiChannelCount = 16;
    private const int MidiNoteCount = 128;
    private const int SineTableBits = 11;
    private const int SineTableSize = 1 << SineTableBits;
    private const int SineTableMask = SineTableSize - 1;
    private const int HammerNoiseSize = 1024;
    private const int HammerNoiseMask = HammerNoiseSize - 1;
    private const int Int16ChunkFrames = 2048;

    private const float AttackTimeSeconds = 0.0020f;
    private const float DamperReleaseTimeSeconds = 0.080f;
    private const float CrossfadeStealSeconds = 0.0035f;
    private const float Decay60DbFactor = 6.907755f; // ln(1000)
    private const float BaseHeadroomGain = 0.38f;
    private const float VoiceCutoffThreshold = 1e-5f;

    private const byte VoiceFree = 0;
    private const byte VoiceActive = 1;
    private const byte VoiceFastRelease = 2;
    private const byte VoiceCrossfadeSteal = 3;

    private static readonly float[] SineTable = BuildSineTable();
    private static readonly float[] HammerNoiseTable = BuildHammerNoiseTable();
    private static readonly float[] NoteFrequencies = BuildNoteFrequencies();
    private static readonly float[] NoteInharmonicity = BuildNoteInharmonicity();
    private static readonly float[] NoteDecaySeconds = BuildNoteDecaySeconds();

    private readonly Lock _sync = new();
    private readonly PianoVoice[] _voices = new PianoVoice[MaxVoices];
    private readonly bool[] _sustainPedalDown = new bool[MidiChannelCount];
    private readonly float[] _int16Scratch = new float[Int16ChunkFrames * 2];

    private int _sampleRate;
    private float _masterVolume = 0.85f;
    private float _releaseMul;
    private float _stealMul;
    private float _hammerDecayMul;
    private float _hammerLowPassAlpha;
    private float _attackStep;
    private uint _voiceAgeCounter;
    private long _clipEvents;

    /// <summary>Initializes a new <see cref="BuiltInPianoSynth"/> at the specified <paramref name="sampleRate"/>.</summary>
    /// <param name="sampleRate">Output sample rate in Hz (typically 44100 or 48000).</param>
    public BuiltInPianoSynth(int sampleRate = DefaultSampleRate)
    {
        if (sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Sample rate must be between {MinSampleRate} and {MaxSampleRate} Hz.");
        }

        _sampleRate = sampleRate;
        RecomputeRateCoefficients();
    }

    /// <summary>Gets the current output sample rate in Hz.</summary>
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

    /// <summary>Gets the number of voices currently sounding or releasing.</summary>
    public int ActiveVoiceCount
    {
        get
        {
            lock (_sync)
            {
                int count = 0;
                for (int i = 0; i < _voices.Length; i++)
                {
                    if (_voices[i].State != VoiceFree)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    /// <summary>Gets the total count of rendered stereo frames where pre-soft-clip headroom exceeded 1.0.</summary>
    public long ClipEvents => Interlocked.Read(ref _clipEvents);

    /// <summary>Gets or sets the master output gain multiplier clamped to [0.0, 1.5].</summary>
    public float MasterVolume
    {
        get
        {
            lock (_sync)
            {
                return _masterVolume;
            }
        }
        set
        {
            float clamped = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.5f) : 0.85f;
            lock (_sync)
            {
                _masterVolume = clamped;
            }
        }
    }

    /// <summary>Updates the synthesizer sample rate and recalculates active voice phase increments without dropping held notes.</summary>
    /// <param name="sampleRate">New output sample rate in Hz.</param>
    public void SetSampleRate(int sampleRate)
    {
        if (sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Sample rate must be between {MinSampleRate} and {MaxSampleRate} Hz.");
        }

        lock (_sync)
        {
            if (_sampleRate == sampleRate)
            {
                return;
            }

            _sampleRate = sampleRate;
            RecomputeRateCoefficients();

            for (int i = 0; i < _voices.Length; i++)
            {
                if (_voices[i].State != VoiceFree)
                {
                    PopulateVoiceFrequencyCoefficients(ref _voices[i], _voices[i].Note, sampleRate);
                }
            }
        }
    }

    /// <summary>Returns whether CC64 sustain pedal is currently held down on <paramref name="channel"/>.</summary>
    /// <param name="channel">MIDI channel index (0–15).</param>
    public bool IsSustainDown(int channel)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1);
        lock (_sync)
        {
            return _sustainPedalDown[ch];
        }
    }

    /// <summary>Triggers a piano note onset, or releases the note when <paramref name="velocity"/> is 0 or less.</summary>
    /// <param name="channel">MIDI channel (0–15).</param>
    /// <param name="note">MIDI note number (0–127).</param>
    /// <param name="velocity">Note velocity (0–127).</param>
    public void NoteOn(int channel, int note, int velocity)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1);
        int n = Math.Clamp(note, 0, MidiNoteCount - 1);
        int vel = Math.Clamp(velocity, 0, 127);

        if (vel <= 0)
        {
            NoteOff(ch, n);
            return;
        }

        lock (_sync)
        {
            // Crossfade any already-sounding voice on the same (channel, note) in <= 4ms to avoid clicks/voice explosion.
            for (int i = 0; i < _voices.Length; i++)
            {
                ref PianoVoice existing = ref _voices[i];
                if (existing.State != VoiceFree && existing.Channel == ch && existing.Note == n)
                {
                    existing.IsKeyDown = false;
                    existing.IsSustained = false;
                    existing.State = VoiceCrossfadeSteal;
                }
            }

            int slotIndex = AllocateVoiceSlotLocked();
            InitializeVoiceLocked(ref _voices[slotIndex], (byte)ch, (byte)n, (byte)vel);
        }
    }

    /// <summary>Releases a held key on <paramref name="channel"/>, holding in slow sustain decay if CC64 is active.</summary>
    /// <param name="channel">MIDI channel (0–15).</param>
    /// <param name="note">MIDI note number (0–127).</param>
    public void NoteOff(int channel, int note)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1);
        int n = Math.Clamp(note, 0, MidiNoteCount - 1);

        lock (_sync)
        {
            bool pedalDown = _sustainPedalDown[ch];
            for (int i = 0; i < _voices.Length; i++)
            {
                ref PianoVoice voice = ref _voices[i];
                if (voice.State == VoiceActive && voice.Channel == ch && voice.Note == n && voice.IsKeyDown)
                {
                    voice.IsKeyDown = false;
                    if (pedalDown)
                    {
                        voice.IsSustained = true;
                    }
                    else
                    {
                        voice.IsSustained = false;
                        voice.State = VoiceFastRelease;
                    }
                }
            }
        }
    }

    /// <summary>Processes a MIDI Control Change message (CC64 damper sustain, CC120/123 silence, CC121 reset).</summary>
    /// <param name="channel">MIDI channel (0–15).</param>
    /// <param name="controller">MIDI controller number (0–127).</param>
    /// <param name="value">Controller value (0–127).</param>
    public void ControlChange(int channel, int controller, int value)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1);
        int cc = Math.Clamp(controller, 0, 127);
        int val = Math.Clamp(value, 0, 127);

        lock (_sync)
        {
            if (cc == 64)
            {
                bool pedalDown = val >= 64;
                if (_sustainPedalDown[ch] == pedalDown)
                {
                    return;
                }

                _sustainPedalDown[ch] = pedalDown;
                if (!pedalDown)
                {
                    for (int i = 0; i < _voices.Length; i++)
                    {
                        ref PianoVoice voice = ref _voices[i];
                        if (voice.State == VoiceActive && voice.Channel == ch && !voice.IsKeyDown && voice.IsSustained)
                        {
                            voice.IsSustained = false;
                            voice.State = VoiceFastRelease;
                        }
                    }
                }
            }
            else if (cc is 120 or 123)
            {
                ReleaseChannelVoicesLocked(ch, immediate: cc == 120);
            }
            else if (cc == 121)
            {
                _sustainPedalDown[ch] = false;
                for (int i = 0; i < _voices.Length; i++)
                {
                    ref PianoVoice voice = ref _voices[i];
                    if (voice.State == VoiceActive && voice.Channel == ch && !voice.IsKeyDown && voice.IsSustained)
                    {
                        voice.IsSustained = false;
                        voice.State = VoiceFastRelease;
                    }
                }
            }
        }
    }

    /// <summary>Transitions all active voices across all channels to fast damper release and clears sustain pedals.</summary>
    public void SendAllNotesOff()
    {
        lock (_sync)
        {
            Array.Clear(_sustainPedalDown);
            for (int i = 0; i < _voices.Length; i++)
            {
                ref PianoVoice voice = ref _voices[i];
                if (voice.State == VoiceActive)
                {
                    voice.IsKeyDown = false;
                    voice.IsSustained = false;
                    voice.State = VoiceFastRelease;
                }
            }
        }
    }

    /// <summary>Immediately clears all voices, sustain state, and diagnostic counters.</summary>
    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_voices);
            Array.Clear(_sustainPedalDown);
            _voiceAgeCounter = 0;
        }

        Interlocked.Exchange(ref _clipEvents, 0);
    }

    /// <summary>Renders <paramref name="frameCount"/> interleaved stereo float samples in [-1, 1] without heap allocations.</summary>
    /// <param name="interleavedStereo">Destination buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to synthesize.</param>
    public void Render(Span<float> interleavedStereo, int frameCount)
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

        Span<float> target = interleavedStereo.Slice(0, sampleCount);
        target.Clear();

        lock (_sync)
        {
            float masterGain = BaseHeadroomGain * _masterVolume;
            float releaseMul = _releaseMul;
            float stealMul = _stealMul;
            float hammerDecayMul = _hammerDecayMul;
            float hammerLpAlpha = _hammerLowPassAlpha;
            float attackStep = _attackStep;
            float[] sine = SineTable;
            float[] noise = HammerNoiseTable;

            for (int v = 0; v < _voices.Length; v++)
            {
                ref PianoVoice voice = ref _voices[v];
                if (voice.State == VoiceFree)
                {
                    continue;
                }

                for (int frame = 0; frame < frameCount; frame++)
                {
                    if (voice.AttackProgress < 1.0f)
                    {
                        voice.AttackProgress = Math.Min(1.0f, voice.AttackProgress + attackStep);
                    }

                    float envMul = voice.State switch
                    {
                        VoiceActive => voice.DecayMul,
                        VoiceFastRelease => releaseMul,
                        _ => stealMul
                    };
                    voice.Env *= envMul;

                    if (voice.Env < VoiceCutoffThreshold && voice.AttackProgress >= 1.0f)
                    {
                        voice.State = VoiceFree;
                        voice.IsKeyDown = false;
                        voice.IsSustained = false;
                        voice.Env = 0.0f;
                        break;
                    }

                    // Upper harmonics decay slightly faster than the fundamental string vibration.
                    voice.UpperHarmonicEnv *= voice.UpperDecayMul;

                    float s1 = LookupSine(sine, voice.Phase1);
                    float s2 = LookupSine(sine, voice.Phase2) * voice.Gain2;
                    float s3 = LookupSine(sine, voice.Phase3) * voice.Gain3;
                    float s4 = LookupSine(sine, voice.Phase4) * voice.Gain4;
                    float s5 = LookupSine(sine, voice.Phase5) * voice.Gain5;

                    voice.Phase1 = WrapPhase(voice.Phase1 + voice.PhaseInc1);
                    voice.Phase2 = WrapPhase(voice.Phase2 + voice.PhaseInc2);
                    voice.Phase3 = WrapPhase(voice.Phase3 + voice.PhaseInc3);
                    voice.Phase4 = WrapPhase(voice.Phase4 + voice.PhaseInc4);
                    voice.Phase5 = WrapPhase(voice.Phase5 + voice.PhaseInc5);

                    float tone = s1 + (s2 + s3 + s4 + s5) * voice.UpperHarmonicEnv;

                    float hammer = 0.0f;
                    if (voice.HammerEnv > 1e-4f)
                    {
                        float rawNoise = noise[voice.HammerNoiseIndex & HammerNoiseMask];
                        voice.HammerNoiseIndex++;
                        voice.HammerFilterState += hammerLpAlpha * (rawNoise - voice.HammerFilterState);
                        hammer = voice.HammerFilterState * voice.HammerEnv;
                        voice.HammerEnv *= hammerDecayMul;
                    }

                    float sample = (tone + hammer) * voice.Amplitude * voice.Env * voice.AttackProgress;
                    int idx = frame * 2;
                    target[idx] += sample * voice.PanLeft;
                    target[idx + 1] += sample * voice.PanRight;
                }
            }

            long localClips = 0;
            for (int frame = 0; frame < frameCount; frame++)
            {
                int idx = frame * 2;
                float rawL = target[idx] * masterGain;
                float rawR = target[idx + 1] * masterGain;

                if (MathF.Abs(rawL) > 1.0f || MathF.Abs(rawR) > 1.0f)
                {
                    localClips++;
                }

                target[idx] = Math.Clamp(MathF.Tanh(rawL), -1.0f, 1.0f);
                target[idx + 1] = Math.Clamp(MathF.Tanh(rawR), -1.0f, 1.0f);
            }

            if (localClips > 0)
            {
                Interlocked.Add(ref _clipEvents, localClips);
            }
        }
    }

    /// <summary>Renders <paramref name="frameCount"/> interleaved stereo 16-bit PCM samples without heap allocations.</summary>
    /// <param name="interleavedStereo">Destination buffer of length at least <c>frameCount * 2</c>.</param>
    /// <param name="frameCount">Number of stereo frames to synthesize.</param>
    public void RenderInt16(Span<short> interleavedStereo, int frameCount)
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
            int chunkFrames = Math.Min(Int16ChunkFrames, frameCount - offsetFrames);
            Span<float> floatChunk = _int16Scratch.AsSpan(0, chunkFrames * 2);
            Render(floatChunk, chunkFrames);

            Span<short> dstChunk = interleavedStereo.Slice(offsetFrames * 2, chunkFrames * 2);
            for (int i = 0; i < floatChunk.Length; i++)
            {
                float scaled = floatChunk[i] * 32767.0f;
                dstChunk[i] = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
            }

            offsetFrames += chunkFrames;
        }
    }

    private void RecomputeRateCoefficients()
    {
        _releaseMul = MathF.Exp(-Decay60DbFactor / (DamperReleaseTimeSeconds * _sampleRate));
        _stealMul = MathF.Exp(-Decay60DbFactor / (CrossfadeStealSeconds * _sampleRate));
        _hammerDecayMul = MathF.Exp(-Decay60DbFactor / (0.009f * _sampleRate));
        _hammerLowPassAlpha = Math.Clamp(2.0f * MathF.PI * 1800.0f / _sampleRate, 0.05f, 0.85f);
        _attackStep = 1.0f / Math.Max(1.0f, AttackTimeSeconds * _sampleRate);
    }

    private int AllocateVoiceSlotLocked()
    {
        for (int i = 0; i < _voices.Length; i++)
        {
            if (_voices[i].State == VoiceFree)
            {
                return i;
            }
        }

        // Priority 1: oldest releasing or crossfading voice.
        int bestReleasing = -1;
        uint oldestReleaseAge = uint.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref readonly PianoVoice v = ref _voices[i];
            if (!v.IsKeyDown && !v.IsSustained && v.Age <= oldestReleaseAge)
            {
                oldestReleaseAge = v.Age;
                bestReleasing = i;
            }
        }
        if (bestReleasing >= 0)
        {
            return bestReleasing;
        }

        // Priority 2: lowest-amplitude sustained (non-held) voice.
        int bestSustained = -1;
        float lowestSustainedLevel = float.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref readonly PianoVoice v = ref _voices[i];
            if (!v.IsKeyDown && v.IsSustained)
            {
                float level = v.Env * v.Amplitude;
                if (level < lowestSustainedLevel)
                {
                    lowestSustainedLevel = level;
                    bestSustained = i;
                }
            }
        }
        if (bestSustained >= 0)
        {
            return bestSustained;
        }

        // Priority 3: lowest-amplitude active held voice.
        int bestHeld = 0;
        float lowestHeldLevel = float.MaxValue;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref readonly PianoVoice v = ref _voices[i];
            float level = v.Env * v.Amplitude;
            if (level < lowestHeldLevel)
            {
                lowestHeldLevel = level;
                bestHeld = i;
            }
        }

        return bestHeld;
    }

    private void InitializeVoiceLocked(ref PianoVoice voice, byte channel, byte note, byte velocity)
    {
        float velNorm = velocity / 127.0f;
        float amplitude = MathF.Pow(velNorm, 1.6f);
        float brightness = 0.20f + 0.80f * velNorm;

        voice.Channel = channel;
        voice.Note = note;
        voice.Velocity = velocity;
        voice.State = VoiceActive;
        voice.IsKeyDown = true;
        voice.IsSustained = false;
        voice.Age = ++_voiceAgeCounter;

        voice.Amplitude = amplitude;
        voice.Env = 1.0f;
        voice.AttackProgress = 0.0f;
        voice.UpperHarmonicEnv = 1.0f;

        voice.Phase1 = 0.0f;
        voice.Phase2 = 0.0f;
        voice.Phase3 = 0.0f;
        voice.Phase4 = 0.0f;
        voice.Phase5 = 0.0f;

        // Higher notes naturally have fewer audible upper partials before Nyquist and warmer balance.
        float registerBright = Math.Clamp(1.0f - (note - 36) / 96.0f, 0.25f, 1.0f);
        voice.Gain2 = 0.42f * (0.45f + 0.55f * brightness);
        voice.Gain3 = 0.24f * brightness * registerBright;
        voice.Gain4 = 0.14f * brightness * brightness * registerBright;
        voice.Gain5 = 0.08f * brightness * brightness * registerBright;

        voice.HammerEnv = 0.22f * velNorm;
        voice.HammerFilterState = 0.0f;
        voice.HammerNoiseIndex = (note * 31 + velocity * 17) & HammerNoiseMask;

        // Stereo piano soundboard image: bass gently left, treble gently right.
        float pan = Math.Clamp((note - 60) / 110.0f, -0.35f, 0.35f);
        float angle = (pan + 1.0f) * (MathF.PI * 0.25f);
        voice.PanLeft = MathF.Cos(angle);
        voice.PanRight = MathF.Sin(angle);

        PopulateVoiceFrequencyCoefficients(ref voice, note, _sampleRate);
    }

    private static void PopulateVoiceFrequencyCoefficients(ref PianoVoice voice, int note, int sampleRate)
    {
        float f0 = NoteFrequencies[note];
        float b = NoteInharmonicity[note];
        float nyquistGuard = sampleRate * 0.46f;
        float tablePerHz = (float)SineTableSize / sampleRate;

        voice.PhaseInc1 = ComputePartialIncrement(f0, 1, b, nyquistGuard, tablePerHz);
        voice.PhaseInc2 = ComputePartialIncrement(f0, 2, b, nyquistGuard, tablePerHz);
        voice.PhaseInc3 = ComputePartialIncrement(f0, 3, b, nyquistGuard, tablePerHz);
        voice.PhaseInc4 = ComputePartialIncrement(f0, 4, b, nyquistGuard, tablePerHz);
        voice.PhaseInc5 = ComputePartialIncrement(f0, 5, b, nyquistGuard, tablePerHz);

        // Zero out any partials that would alias above Nyquist.
        if (voice.PhaseInc2 <= 0.0f)
        {
            voice.Gain2 = 0.0f;
        }
        if (voice.PhaseInc3 <= 0.0f)
        {
            voice.Gain3 = 0.0f;
        }
        if (voice.PhaseInc4 <= 0.0f)
        {
            voice.Gain4 = 0.0f;
        }
        if (voice.PhaseInc5 <= 0.0f)
        {
            voice.Gain5 = 0.0f;
        }

        float decaySeconds = NoteDecaySeconds[note];
        voice.DecayMul = MathF.Exp(-Decay60DbFactor / (decaySeconds * sampleRate));
        voice.UpperDecayMul = MathF.Exp(-Decay60DbFactor / (Math.Max(0.12f, decaySeconds * 0.42f) * sampleRate));
    }

    private static float ComputePartialIncrement(float f0, int harmonic, float inharmonicity, float nyquistGuard, float tablePerHz)
    {
        float freq = f0 * harmonic * MathF.Sqrt(1.0f + inharmonicity * harmonic * harmonic);
        return freq < nyquistGuard ? freq * tablePerHz : 0.0f;
    }

    private void ReleaseChannelVoicesLocked(int channel, bool immediate)
    {
        _sustainPedalDown[channel] = false;
        for (int i = 0; i < _voices.Length; i++)
        {
            ref PianoVoice voice = ref _voices[i];
            if (voice.State != VoiceFree && voice.Channel == channel)
            {
                voice.IsKeyDown = false;
                voice.IsSustained = false;
                voice.State = immediate ? VoiceCrossfadeSteal : VoiceFastRelease;
            }
        }
    }

    private static float LookupSine(float[] sine, float phase)
    {
        int i0 = (int)phase;
        float frac = phase - i0;
        int idx = i0 & SineTableMask;
        float a = sine[idx];
        float b = sine[idx + 1];
        return a + (b - a) * frac;
    }

    private static float WrapPhase(float phase)
    {
        if (phase >= SineTableSize)
        {
            phase -= SineTableSize * MathF.Floor(phase / SineTableSize);
        }
        return phase;
    }

    private static float[] BuildSineTable()
    {
        var table = new float[SineTableSize + 1];
        for (int i = 0; i < SineTableSize; i++)
        {
            table[i] = MathF.Sin(2.0f * MathF.PI * i / SineTableSize);
        }
        table[SineTableSize] = table[0];
        return table;
    }

    private static float[] BuildHammerNoiseTable()
    {
        var table = new float[HammerNoiseSize];
        uint state = 0x6D2B79F5u;
        for (int i = 0; i < HammerNoiseSize; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            table[i] = ((state & 0xFFFFu) / 32767.5f) - 1.0f;
        }
        return table;
    }

    private static float[] BuildNoteFrequencies()
    {
        var freqs = new float[MidiNoteCount];
        for (int n = 0; n < MidiNoteCount; n++)
        {
            freqs[n] = (float)(440.0 * Math.Pow(2.0, (n - 69) / 12.0));
        }
        return freqs;
    }

    private static float[] BuildNoteInharmonicity()
    {
        var coeffs = new float[MidiNoteCount];
        for (int n = 0; n < MidiNoteCount; n++)
        {
            coeffs[n] = Math.Clamp(0.00008f * MathF.Pow(2.0f, (n - 48) / 24.0f), 0.00003f, 0.0025f);
        }
        return coeffs;
    }

    private static float[] BuildNoteDecaySeconds()
    {
        // C2 (36) -> ~4.50s, C7 (96) -> ~0.45s, smooth exponential pitch scaling.
        var decays = new float[MidiNoteCount];
        float slope = MathF.Log(0.1f) / 60.0f;
        for (int n = 0; n < MidiNoteCount; n++)
        {
            float raw = 4.5f * MathF.Exp((n - 36) * slope);
            decays[n] = Math.Clamp(raw, 0.25f, 6.5f);
        }
        return decays;
    }

    private struct PianoVoice
    {
        public byte Channel;
        public byte Note;
        public byte Velocity;
        public byte State;
        public bool IsKeyDown;
        public bool IsSustained;
        public uint Age;
        public float Amplitude;
        public float Env;
        public float AttackProgress;
        public float DecayMul;
        public float UpperHarmonicEnv;
        public float UpperDecayMul;
        public float Phase1, Phase2, Phase3, Phase4, Phase5;
        public float PhaseInc1, PhaseInc2, PhaseInc3, PhaseInc4, PhaseInc5;
        public float Gain2, Gain3, Gain4, Gain5;
        public float HammerEnv;
        public float HammerFilterState;
        public int HammerNoiseIndex;
        public float PanLeft, PanRight;
    }
}
