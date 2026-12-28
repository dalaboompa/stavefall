using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Stavefall.App.Audio;

/// <summary>
/// Pure-managed, zero-allocation polyphonic piano synthesizer with velocity-sensitive harmonic
/// timbre, pitch-dependent string decay, CC64 sustain pedal modeling, smooth same-note re-strike
/// crossfading, deterministic voice stealing, SIMD quadrature synthesis, and soft-clipped stereo output.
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

    private const int MidiChannelCount = 16, MidiNoteCount = 128, PartialCount = 5;
    private const int ZeroVoicePartialIdx = MaxVoices * PartialCount, ZeroNotePartialIdx = MidiNoteCount * PartialCount;
    private const int HammerNoiseSize = 1024, HammerNoiseMask = HammerNoiseSize - 1, DspChunkFrames = 512;
    private const int CommandRingSize = 1024, CommandRingMask = CommandRingSize - 1;
    private const float AttackTimeSeconds = 0.0020f, DamperReleaseTimeSeconds = 0.080f, CrossfadeStealSeconds = 0.0035f;
    private const float Decay60DbFactor = 6.907755f, BaseHeadroomGain = 0.38f, VoiceCutoffThreshold = 1e-5f;
    private const byte VoiceFree = 0, VoiceActive = 1, VoiceFastRelease = 2, VoiceCrossfadeSteal = 3;
    private const uint CmdNoteOn = 1u << 24, CmdNoteOff = 2u << 24, CmdControlChange = 3u << 24, CmdAllNotesOff = 4u << 24;

    private readonly record struct ExpRamp(float Mul, float StepW, float ChunkMul, Vector<float> Lane);
    private readonly record struct NotePartial(bool Active, float StepC, float StepS, Vector<float> LaneC, Vector<float> LaneS);

    private struct Voice
    {
        public byte Channel, Note, State;
        public bool IsKeyDown, IsSustained;
        public uint Age;
        public float Amplitude, Env, AttackProgress, UpperHarmonicEnv, HammerEnv, PanLeft, PanRight;
        public int HammerNoiseIndex;
    }

    private static readonly float[] HammerNoiseTable = BuildHammerNoiseTable();
    private static readonly Vector<float> LaneIndices1Based = BuildLaneIndices1Based();

    private readonly Lock _consumerLock = new();
    private readonly long[] _cmdSeq = Enumerable.Range(0, CommandRingSize).Select(static i => (long)i).ToArray();
    private readonly uint[] _cmdData = new uint[CommandRingSize];
    private readonly NotePartial[] _notePartials = new NotePartial[ZeroNotePartialIdx + 1];
    private readonly ExpRamp[] _noteDecay = new ExpRamp[MidiNoteCount], _noteUpper = new ExpRamp[MidiNoteCount];
    private readonly float[] _hammerLpTable = new float[HammerNoiseSize + DspChunkFrames];
    private readonly Voice[] _voices = new Voice[MaxVoices];
    private readonly float[] _oscC = new float[ZeroVoicePartialIdx + 1], _oscS = new float[ZeroVoicePartialIdx + 1];
    private readonly float[] _baseGain = new float[ZeroVoicePartialIdx], _gain = new float[ZeroVoicePartialIdx];
    private readonly Vector<float>[] _laneC = new Vector<float>[ZeroVoicePartialIdx + 1], _laneS = new Vector<float>[ZeroVoicePartialIdx + 1];
    private readonly bool[] _sustainPedalDown = new bool[MidiChannelCount], _sustainShadow = new bool[MidiChannelCount];

    private long _enqueuePos, _dequeuePos, _clipEvents;
    private ulong _activeMask;
    private int _sampleRate;
    private float _masterVolume = 0.85f, _attackStep;
    private ExpRamp _releaseRamp, _stealRamp, _hammerRamp;
    private uint _voiceAgeCounter;

    /// <summary>Initializes a new <see cref="BuiltInPianoSynth"/> at the specified <paramref name="sampleRate"/>.</summary>
    public BuiltInPianoSynth(int sampleRate = DefaultSampleRate)
    {
        ValidateSampleRate(sampleRate);
        _sampleRate = sampleRate;
        _notePartials[ZeroNotePartialIdx] = new NotePartial(false, 1.0f, 0.0f, Vector<float>.Zero, Vector<float>.Zero);
        RecomputeRateCoefficients();
    }

    /// <summary>Gets the current output sample rate in Hz.</summary>
    public int SampleRate => Volatile.Read(ref _sampleRate);
    /// <summary>Gets the total count of rendered stereo frames where pre-soft-clip headroom exceeded 1.0.</summary>
    public long ClipEvents => Interlocked.Read(ref _clipEvents);
    /// <summary>Gets or sets the master output gain multiplier clamped to [0.0, 1.5].</summary>
    public float MasterVolume
    {
        get => Volatile.Read(ref _masterVolume);
        set => Volatile.Write(ref _masterVolume, float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.5f) : 0.85f);
    }

    /// <summary>Gets the number of voices currently sounding or releasing.</summary>
    public int ActiveVoiceCount
    {
        get
        {
            lock (_consumerLock)
            {
                DrainCommandsLocked();
                return BitOperations.PopCount(_activeMask);
            }
        }
    }

    /// <summary>Updates the synthesizer sample rate and recalculates active voice phase increments without dropping held notes.</summary>
    public void SetSampleRate(int sampleRate)
    {
        ValidateSampleRate(sampleRate);
        lock (_consumerLock)
        {
            DrainCommandsLocked();
            if (_sampleRate == sampleRate)
                return;
            Volatile.Write(ref _sampleRate, sampleRate);
            RecomputeRateCoefficients();
            for (ulong m = _activeMask; m != 0; m &= m - 1)
            {
                int v = BitOperations.TrailingZeroCount(m);
                BindVoicePartialGains(v, _voices[v].Note);
            }
        }
    }

    /// <summary>Returns whether CC64 sustain pedal is currently held down on <paramref name="channel"/>.</summary>
    public bool IsSustainDown(int channel) => Volatile.Read(ref _sustainShadow[Math.Clamp(channel, 0, MidiChannelCount - 1)]);

    /// <summary>Triggers a piano note onset, or releases the note when <paramref name="velocity"/> is 0 or less.</summary>
    public void NoteOn(int channel, int note, int velocity)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1), n = Math.Clamp(note, 0, MidiNoteCount - 1), vel = Math.Clamp(velocity, 0, 127);
        EnqueueOrApply((vel <= 0 ? CmdNoteOff : CmdNoteOn) | ((uint)ch << 16) | ((uint)n << 8) | (uint)vel);
    }

    /// <summary>Releases a held key on <paramref name="channel"/>, holding in slow sustain decay if CC64 is active.</summary>
    public void NoteOff(int channel, int note) =>
        EnqueueOrApply(CmdNoteOff | ((uint)Math.Clamp(channel, 0, MidiChannelCount - 1) << 16) | ((uint)Math.Clamp(note, 0, MidiNoteCount - 1) << 8));

    /// <summary>Processes a MIDI Control Change message (CC64 damper sustain, CC120/123 silence, CC121 reset).</summary>
    public void ControlChange(int channel, int controller, int value)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1), cc = Math.Clamp(controller, 0, 127), val = Math.Clamp(value, 0, 127);
        if (cc == 64)
            Volatile.Write(ref _sustainShadow[ch], val >= 64);
        else if (cc is 120 or 121 or 123)
            Volatile.Write(ref _sustainShadow[ch], false);
        EnqueueOrApply(CmdControlChange | ((uint)ch << 16) | ((uint)cc << 8) | (uint)val);
    }

    /// <summary>Transitions all active voices across all channels to fast damper release and clears sustain pedals.</summary>
    public void SendAllNotesOff()
    {
        ClearSustainShadow();
        EnqueueOrApply(CmdAllNotesOff);
    }

    /// <summary>Immediately clears all voices, sustain state, and diagnostic counters.</summary>
    public void Reset()
    {
        lock (_consumerLock)
        {
            DrainCommandsLocked();
            _activeMask = 0;
            Array.Clear(_voices);
            Array.Clear(_sustainPedalDown);
            ClearSustainShadow();
            _voiceAgeCounter = 0;
        }
        Interlocked.Exchange(ref _clipEvents, 0);
    }

    /// <summary>Renders <paramref name="frameCount"/> interleaved stereo float samples in [-1, 1] without heap allocations.</summary>
    public void Render(Span<float> interleavedStereo, int frameCount)
    {
        int sampleCount = ValidateRenderArgs(interleavedStereo, frameCount);
        if (sampleCount == 0)
            return;

        Span<float> mixL = stackalloc float[DspChunkFrames], mixR = stackalloc float[DspChunkFrames], upperBuf = stackalloc float[DspChunkFrames];
        lock (_consumerLock)
        {
            DrainCommandsLocked();
            if (_activeMask == 0)
            {
                interleavedStereo.Slice(0, sampleCount).Clear();
                return;
            }

            float masterGain = BaseHeadroomGain * Volatile.Read(ref _masterVolume);
            long localClips = 0;
            for (int offset = 0; offset < frameCount;)
            {
                int chunk = Math.Min(DspChunkFrames, frameCount - offset);
                Span<float> dst = interleavedStereo.Slice(offset * 2, chunk * 2);
                if (_activeMask == 0)
                    dst.Clear();
                else
                {
                    Span<float> chunkL = mixL.Slice(0, chunk), chunkR = mixR.Slice(0, chunk);
                    chunkL.Clear();
                    chunkR.Clear();
                    RenderChunkLocked(chunkL, chunkR, upperBuf.Slice(0, chunk), chunk);
                    localClips += SoftClipAndInterleave(chunkL, chunkR, dst, masterGain);
                }
                offset += chunk;
            }
            if (localClips > 0)
                Interlocked.Add(ref _clipEvents, localClips);
        }
    }

    /// <summary>Renders <paramref name="frameCount"/> interleaved stereo 16-bit PCM samples without heap allocations.</summary>
    public void RenderInt16(Span<short> interleavedStereo, int frameCount)
    {
        if (ValidateRenderArgs(interleavedStereo, frameCount) == 0)
            return;
        Span<float> floatChunk = stackalloc float[DspChunkFrames * 2];
        for (int offset = 0; offset < frameCount;)
        {
            int chunk = Math.Min(DspChunkFrames, frameCount - offset);
            Span<float> fSpan = floatChunk.Slice(0, chunk * 2);
            Render(fSpan, chunk);
            ConvertFloatToInt16(fSpan, interleavedStereo.Slice(offset * 2, chunk * 2));
            offset += chunk;
        }
    }

    internal static int ValidateRenderArgs<T>(Span<T> interleavedStereo, int frameCount)
    {
        if (frameCount < 0)
            throw new ArgumentOutOfRangeException(nameof(frameCount), frameCount, "Frame count cannot be negative.");
        int sampleCount = checked(frameCount * 2);
        if (interleavedStereo.Length < sampleCount)
            throw new ArgumentException("Destination buffer is smaller than frameCount * 2.", nameof(interleavedStereo));
        return sampleCount;
    }

    internal static void ValidateSampleRate(int sampleRate)
    {
        if (sampleRate < MinSampleRate || sampleRate > MaxSampleRate)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, $"Sample rate must be between {MinSampleRate} and {MaxSampleRate} Hz.");
    }

    internal static void ConvertFloatToInt16(ReadOnlySpan<float> source, Span<short> destination)
    {
        int i = 0;
        if (Avx2.IsSupported && source.Length >= 16)
        {
            Vector256<float> scale = Vector256.Create(32767.0f), minV = Vector256.Create(-1.0f), maxV = Vector256.Create(1.0f), infV = Vector256.Create(float.PositiveInfinity);
            for (int end = source.Length - 16; i <= end; i += 16)
            {
                Vector256<float> a = Vector256.Create(source.Slice(i, 8)), b = Vector256.Create(source.Slice(i + 8, 8));
                a = Avx.And(Avx.CompareLessThan(Vector256.Abs(a), infV), a);
                b = Avx.And(Avx.CompareLessThan(Vector256.Abs(b), infV), b);
                Vector256<int> ia = Avx.ConvertToVector256Int32(Avx.Multiply(Avx.Min(Avx.Max(a, minV), maxV), scale));
                Vector256<int> ib = Avx.ConvertToVector256Int32(Avx.Multiply(Avx.Min(Avx.Max(b, minV), maxV), scale));
                Avx2.Permute4x64(Avx2.PackSignedSaturate(ia, ib).AsInt64(), 0xD8).AsInt16().CopyTo(destination.Slice(i, 16));
            }
        }
        for (; i < source.Length; i++)
        {
            float s = source[i];
            destination[i] = float.IsFinite(s) ? (short)Math.Clamp((int)MathF.Round(s * 32767.0f), short.MinValue, short.MaxValue) : (short)0;
        }
    }

    private void ClearSustainShadow()
    {
        for (int ch = 0; ch < MidiChannelCount; ch++)
            Volatile.Write(ref _sustainShadow[ch], false);
    }

    private void EnqueueOrApply(uint cmd)
    {
        while (true)
        {
            long pos = Volatile.Read(ref _enqueuePos);
            int idx = (int)(pos & CommandRingMask);
            long diff = Volatile.Read(ref _cmdSeq[idx]) - pos;
            if (diff == 0)
            {
                if (Interlocked.CompareExchange(ref _enqueuePos, pos + 1, pos) == pos)
                {
                    _cmdData[idx] = cmd;
                    Volatile.Write(ref _cmdSeq[idx], pos + 1);
                    return;
                }
            }
            else if (diff < 0)
            {
                lock (_consumerLock)
                {
                    DrainCommandsLocked();
                    ApplyCommandLocked(cmd);
                }
                return;
            }
        }
    }

    private void DrainCommandsLocked()
    {
        while (true)
        {
            long pos = _dequeuePos;
            int idx = (int)(pos & CommandRingMask);
            if (Volatile.Read(ref _cmdSeq[idx]) != pos + 1)
                return;
            uint cmd = _cmdData[idx];
            Volatile.Write(ref _cmdSeq[idx], pos + CommandRingSize);
            _dequeuePos = pos + 1;
            ApplyCommandLocked(cmd);
        }
    }

    private void ApplyCommandLocked(uint cmd)
    {
        uint kind = cmd & 0xFF000000u;
        int ch = (int)((cmd >> 16) & 0x0Fu), d1 = (int)((cmd >> 8) & 0x7Fu), d2 = (int)(cmd & 0x7Fu);
        if (kind == CmdNoteOn)
        {
            TransitionVoicesLocked(VoiceCrossfadeSteal, chFilter: ch, noteFilter: d1);
            InitializeVoiceLocked(AllocateVoiceSlotLocked(), (byte)ch, (byte)d1, (byte)d2);
        }
        else if (kind == CmdNoteOff)
        {
            bool pedalDown = _sustainPedalDown[ch];
            for (ulong m = _activeMask; m != 0; m &= m - 1)
            {
                ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
                if (v.State == VoiceActive && v.Channel == ch && v.Note == d1 && v.IsKeyDown)
                {
                    (v.IsKeyDown, v.IsSustained) = (false, pedalDown);
                    if (!pedalDown)
                        v.State = VoiceFastRelease;
                }
            }
        }
        else if (kind == CmdControlChange)
        {
            if (d1 == 64 && _sustainPedalDown[ch] != (d2 >= 64))
            {
                _sustainPedalDown[ch] = d2 >= 64;
                if (!_sustainPedalDown[ch])
                    TransitionVoicesLocked(VoiceFastRelease, chFilter: ch, sustainedOnly: true);
            }
            else if (d1 is 120 or 123)
            {
                _sustainPedalDown[ch] = false;
                TransitionVoicesLocked(d1 == 120 ? VoiceCrossfadeSteal : VoiceFastRelease, chFilter: ch);
            }
            else if (d1 == 121)
            {
                _sustainPedalDown[ch] = false;
                TransitionVoicesLocked(VoiceFastRelease, chFilter: ch, sustainedOnly: true);
            }
        }
        else if (kind == CmdAllNotesOff)
        {
            Array.Clear(_sustainPedalDown);
            TransitionVoicesLocked(VoiceFastRelease, activeOnly: true);
        }
    }

    private void TransitionVoicesLocked(byte targetState, int chFilter = -1, int noteFilter = -1, bool activeOnly = false, bool sustainedOnly = false)
    {
        for (ulong m = _activeMask; m != 0; m &= m - 1)
        {
            ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
            if ((chFilter >= 0 && v.Channel != chFilter) || (noteFilter >= 0 && v.Note != noteFilter)
                || (activeOnly && v.State != VoiceActive) || (sustainedOnly && (v.State != VoiceActive || v.IsKeyDown || !v.IsSustained)))
                continue;
            (v.IsKeyDown, v.IsSustained, v.State) = (false, false, targetState);
        }
    }

    private void RenderChunkLocked(Span<float> mixL, Span<float> mixR, Span<float> upperBuf, int chunkFrames)
    {
        float attackStep = _attackStep;
        for (ulong mask = _activeMask; mask != 0; mask &= mask - 1)
        {
            int vi = BitOperations.TrailingZeroCount(mask);
            ref Voice v = ref _voices[vi];
            ref readonly ExpRamp envRamp = ref (v.State == VoiceActive ? ref _noteDecay[v.Note] : ref (v.State == VoiceFastRelease ? ref _releaseRamp : ref _stealRamp));

            int renderFrames = chunkFrames;
            bool killVoice = false;
            if (v.AttackProgress >= 1.0f && v.Env * envRamp.Mul < VoiceCutoffThreshold)
            {
                FreeVoiceLocked(vi);
                continue;
            }
            if (v.Env * envRamp.ChunkMul < VoiceCutoffThreshold)
            {
                int minCut = v.AttackProgress >= 1.0f ? 0 : (int)MathF.Ceiling((1.0f - v.AttackProgress) / attackStep);
                int cut = Math.Max(minCut, (int)MathF.Floor(MathF.Log(VoiceCutoffThreshold / v.Env) / MathF.Log(envRamp.Mul)));
                if (cut < chunkFrames)
                    (renderFrames, killVoice) = (Math.Max(0, cut), true);
            }
            if (renderFrames == 0)
            {
                if (killVoice)
                    FreeVoiceLocked(vi);
                continue;
            }

            int pBase = vi * PartialCount, nBase = v.Note * PartialCount;
            bool hasUpper = SynthesizeUpperPartials(pBase, nBase, upperBuf, renderFrames, !killVoice);
            SynthesizeFundamentalAndMix(ref v, pBase, nBase, mixL, mixR, upperBuf, renderFrames, hasUpper, !killVoice, in envRamp, attackStep);
            if (killVoice)
                FreeVoiceLocked(vi);
            else if (v.AttackProgress < 1.0f)
                v.AttackProgress = MathF.Min(1.0f, v.AttackProgress + (attackStep * renderFrames));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SynthesizeUpperPartials(int pBase, int nBase, Span<float> upperBuf, int frames, bool saveState)
    {
        if (_gain[pBase + 1] == 0.0f)
            return false;
        upperBuf.Clear();
        bool has3 = _gain[pBase + 2] != 0.0f;
        AccumulatePartialPair(pBase + 1, nBase + 1, has3 ? pBase + 2 : ZeroVoicePartialIdx, has3 ? nBase + 2 : ZeroNotePartialIdx, upperBuf, frames, saveState);
        if (_gain[pBase + 3] != 0.0f)
        {
            bool has5 = _gain[pBase + 4] != 0.0f;
            AccumulatePartialPair(pBase + 3, nBase + 3, has5 ? pBase + 4 : ZeroVoicePartialIdx, has5 ? nBase + 4 : ZeroNotePartialIdx, upperBuf, frames, saveState);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulatePartialPair(int idxA, int nIdxA, int idxB, int nIdxB, Span<float> dst, int frames, bool saveState)
    {
        int w = Vector<float>.Count, f = 0;
        InitPartialOsc(idxA, nIdxA, out Vector<float> cA, out Vector<float> sA, out Vector<float> scA, out Vector<float> ssA);
        InitPartialOsc(idxB, nIdxB, out Vector<float> cB, out Vector<float> sB, out Vector<float> scB, out Vector<float> ssB);
        for (int simdEnd = frames - w; f <= simdEnd; f += w)
        {
            (new Vector<float>(dst.Slice(f, w)) + sA + sB).CopyTo(dst.Slice(f, w));
            StepQuadrature(ref cA, ref sA, scA, ssA);
            StepQuadrature(ref cB, ref sB, scB, ssB);
        }
        int rem = frames - f;
        for (int lane = 0; lane < rem; lane++)
            dst[f + lane] += sA[lane] + sB[lane];
        if (saveState)
        {
            SavePartialOsc(idxA, cA[rem], sA[rem]);
            if (idxB < ZeroVoicePartialIdx)
                SavePartialOsc(idxB, cB[rem], sB[rem]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SynthesizeFundamentalAndMix(
        ref Voice v, int pBase, int nBase, Span<float> mixL, Span<float> mixR, ReadOnlySpan<float> upperBuf,
        int frames, bool hasUpper, bool saveState, in ExpRamp envRamp, float attackStep)
    {
        int w = Vector<float>.Count, f = 0, simdEnd = frames - w;
        bool has1 = _gain[pBase] != 0.0f, hasHammer = v.HammerEnv > 1e-4f, hasAttack = v.AttackProgress < 1.0f;
        Vector<float> c1 = default, s1 = default, sc1 = default, ss1 = default;
        if (has1)
            InitPartialOsc(pBase, nBase, out c1, out s1, out sc1, out ss1);

        ref readonly ExpRamp upperRamp = ref _noteUpper[v.Note];
        Vector<float> envVec = new Vector<float>(v.Env) * envRamp.Lane, envStepVec = new(envRamp.StepW);
        Vector<float> upperVec = new Vector<float>(v.UpperHarmonicEnv) * upperRamp.Lane, upperStepVec = new(upperRamp.StepW);
        Vector<float> ampPanL = new(v.Amplitude * v.PanLeft), ampPanR = new(v.Amplitude * v.PanRight);
        Vector<float> attackVec = hasAttack ? new Vector<float>(v.AttackProgress) + (LaneIndices1Based * new Vector<float>(attackStep)) : Vector<float>.One;
        Vector<float> attackStepVec = new(attackStep * w), hammerStepVec = new(_hammerRamp.StepW);
        int noiseIdx = v.HammerNoiseIndex & HammerNoiseMask;
        ReadOnlySpan<float> hammerSrc = _hammerLpTable.AsSpan(noiseIdx, frames);
        Vector<float> hammerVec = hasHammer ? new Vector<float>(v.HammerEnv) * _hammerRamp.Lane : Vector<float>.Zero;

        if (!hasAttack && !hasHammer && hasUpper && has1)
        {
            for (; f <= simdEnd; f += w)
            {
                Vector<float> sample = (s1 + (new Vector<float>(upperBuf.Slice(f, w)) * upperVec)) * envVec;
                (new Vector<float>(mixL.Slice(f, w)) + (sample * ampPanL)).CopyTo(mixL.Slice(f, w));
                (new Vector<float>(mixR.Slice(f, w)) + (sample * ampPanR)).CopyTo(mixR.Slice(f, w));
                StepQuadrature(ref c1, ref s1, sc1, ss1);
                envVec *= envStepVec;
                upperVec *= upperStepVec;
            }
        }
        else
        {
            for (; f <= simdEnd; f += w)
            {
                Vector<float> tone = has1 ? s1 : Vector<float>.Zero;
                if (hasUpper)
                    tone += new Vector<float>(upperBuf.Slice(f, w)) * upperVec;
                if (hasHammer)
                {
                    tone += new Vector<float>(hammerSrc.Slice(f, w)) * hammerVec;
                    hammerVec *= hammerStepVec;
                }
                Vector<float> sample = tone * (hasAttack ? envVec * Vector.Min(Vector<float>.One, attackVec) : envVec);
                (new Vector<float>(mixL.Slice(f, w)) + (sample * ampPanL)).CopyTo(mixL.Slice(f, w));
                (new Vector<float>(mixR.Slice(f, w)) + (sample * ampPanR)).CopyTo(mixR.Slice(f, w));
                if (has1)
                    StepQuadrature(ref c1, ref s1, sc1, ss1);
                envVec *= envStepVec;
                upperVec *= upperStepVec;
                if (hasAttack)
                    attackVec += attackStepVec;
            }
        }

        int rem = frames - f;
        if (rem > 0)
        {
            Vector<float> att = hasAttack ? Vector.Min(Vector<float>.One, attackVec) : Vector<float>.One;
            for (int lane = 0; lane < rem; lane++)
            {
                float t = (has1 ? s1[lane] : 0.0f) + (hasUpper ? upperBuf[f + lane] * upperVec[lane] : 0.0f) + (hasHammer ? hammerSrc[f + lane] * hammerVec[lane] : 0.0f);
                float sample = t * envVec[lane] * att[lane] * v.Amplitude;
                mixL[f + lane] += sample * v.PanLeft;
                mixR[f + lane] += sample * v.PanRight;
            }
        }

        if (saveState)
        {
            if (has1)
                SavePartialOsc(pBase, c1[rem], s1[rem]);
            v.Env = rem > 0 ? envVec[rem - 1] : (envVec[0] / envRamp.Mul);
            v.UpperHarmonicEnv = rem > 0 ? upperVec[rem - 1] : (upperVec[0] / upperRamp.Mul);
            if (hasHammer)
            {
                float hEnd = rem > 0 ? hammerVec[rem - 1] : (hammerVec[0] / _hammerRamp.Mul);
                v.HammerEnv = hEnd > 1e-4f ? hEnd : 0.0f;
                v.HammerNoiseIndex = (noiseIdx + frames) & HammerNoiseMask;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InitPartialOsc(int idx, int nIdx, out Vector<float> cVec, out Vector<float> sVec, out Vector<float> scVec, out Vector<float> ssVec)
    {
        Vector<float> c0 = new(_oscC[idx]), s0 = new(_oscS[idx]), lc = _laneC[idx], ls = _laneS[idx];
        (cVec, sVec) = ((c0 * lc) - (s0 * ls), (s0 * lc) + (c0 * ls));
        ref readonly NotePartial np = ref _notePartials[nIdx];
        (scVec, ssVec) = (new Vector<float>(np.StepC), new Vector<float>(np.StepS));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SavePartialOsc(int idx, float cEnd, float sEnd)
    {
        float magSq = (cEnd * cEnd) + (sEnd * sEnd);
        if (magSq > 1e-20f)
        {
            float inv = 1.0f / MathF.Sqrt(magSq);
            (_oscC[idx], _oscS[idx]) = (cEnd * inv, sEnd * inv);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepQuadrature(ref Vector<float> c, ref Vector<float> s, Vector<float> stepC, Vector<float> stepS) =>
        (c, s) = ((c * stepC) - (s * stepS), (s * stepC) + (c * stepS));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector<float> FastTanhSimd(Vector<float> x)
    {
        Vector<float> clamped = Vector.Min(Vector.Max(x, new Vector<float>(-4.97f)), new Vector<float>(4.97f)), x2 = clamped * clamped;
        Vector<float> num = clamped * (new Vector<float>(135135.0f) + (x2 * (new Vector<float>(17325.0f) + (x2 * (new Vector<float>(378.0f) + x2)))));
        Vector<float> den = new Vector<float>(135135.0f) + (x2 * (new Vector<float>(62370.0f) + (x2 * (new Vector<float>(3150.0f) + (new Vector<float>(28.0f) * x2)))));
        return Vector.Min(Vector.Max(num / den, new Vector<float>(-1.0f)), Vector<float>.One);
    }

    private static long SoftClipAndInterleave(ReadOnlySpan<float> mixL, ReadOnlySpan<float> mixR, Span<float> dst, float masterGain)
    {
        int frames = mixL.Length, w = Vector<float>.Count, f = 0;
        Vector<float> gainVec = new(masterGain), oneVec = Vector<float>.One, infVec = new(float.PositiveInfinity);
        Vector<int> clipAcc = Vector<int>.Zero;

        for (int simdEnd = frames - w; f <= simdEnd; f += w)
        {
            Vector<float> rawL = new Vector<float>(mixL.Slice(f, w)) * gainVec, rawR = new Vector<float>(mixR.Slice(f, w)) * gainVec;
            Vector<float> absL = Vector.Abs(rawL), absR = Vector.Abs(rawR);
            rawL = Vector.ConditionalSelect(Vector.LessThan(absL, infVec), rawL, Vector<float>.Zero);
            rawR = Vector.ConditionalSelect(Vector.LessThan(absR, infVec), rawR, Vector<float>.Zero);
            clipAcc -= Vector.BitwiseOr(Vector.GreaterThan(absL, oneVec), Vector.GreaterThan(absR, oneVec));

            Vector<float> outL = FastTanhSimd(rawL), outR = FastTanhSimd(rawR);
            if (Avx.IsSupported && w == 8)
            {
                Vector256<float> l = outL.AsVector256(), r = outR.AsVector256(), lo = Avx.UnpackLow(l, r), hi = Avx.UnpackHigh(l, r);
                Avx.Permute2x128(lo, hi, 0x20).CopyTo(dst.Slice(f * 2, 8));
                Avx.Permute2x128(lo, hi, 0x31).CopyTo(dst.Slice((f * 2) + 8, 8));
            }
            else
            {
                for (int lane = 0; lane < w; lane++)
                    (dst[(f + lane) * 2], dst[((f + lane) * 2) + 1]) = (outL[lane], outR[lane]);
            }
        }

        long clips = Vector.Sum(clipAcc);
        for (; f < frames; f++)
        {
            float rawL = mixL[f] * masterGain, rawR = mixR[f] * masterGain;
            if (MathF.Abs(rawL) > 1.0f || MathF.Abs(rawR) > 1.0f)
                clips++;
            dst[f * 2] = float.IsFinite(rawL) ? Math.Clamp(MathF.Tanh(rawL), -1.0f, 1.0f) : 0.0f;
            dst[(f * 2) + 1] = float.IsFinite(rawR) ? Math.Clamp(MathF.Tanh(rawR), -1.0f, 1.0f) : 0.0f;
        }
        return clips;
    }

    private void FreeVoiceLocked(int vi) => (_voices[vi], _activeMask) = (default, _activeMask & ~(1UL << vi));

    private void RecomputeRateCoefficients()
    {
        int sr = _sampleRate, w = Vector<float>.Count;
        _releaseRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (DamperReleaseTimeSeconds * sr)));
        _stealRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (CrossfadeStealSeconds * sr)));
        _hammerRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (0.009f * sr)));
        _attackStep = 1.0f / Math.Max(1.0f, AttackTimeSeconds * sr);

        float alpha = Math.Clamp(2.0f * MathF.PI * 1800.0f / sr, 0.05f, 0.85f), lp = 0.0f;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < HammerNoiseSize; i++)
            {
                lp += alpha * (HammerNoiseTable[i] - lp);
                if (pass == 1)
                    _hammerLpTable[i] = lp;
            }
        }
        Array.Copy(_hammerLpTable, 0, _hammerLpTable, HammerNoiseSize, DspChunkFrames);

        float nyquistGuard = sr * 0.46f, decaySlope = MathF.Log(0.1f) / 60.0f;
        Span<float> lc = stackalloc float[w], ls = stackalloc float[w];
        for (int note = 0; note < MidiNoteCount; note++)
        {
            float f0 = (float)(440.0 * Math.Pow(2.0, (note - 69) / 12.0)), b = Math.Clamp(0.00008f * MathF.Pow(2.0f, (note - 48) / 24.0f), 0.00003f, 0.0025f);
            for (int h = 1; h <= PartialCount; h++)
            {
                float freq = f0 * h * MathF.Sqrt(1.0f + (b * h * h));
                if (freq < nyquistGuard)
                {
                    (float rs, float rc) = MathF.SinCos(2.0f * MathF.PI * freq / sr);
                    float c = 1.0f, s = 0.0f;
                    for (int lane = 0; lane < w; lane++)
                    {
                        (lc[lane], ls[lane]) = (c, s);
                        (c, s) = ((c * rc) - (s * rs), (s * rc) + (c * rs));
                    }
                    _notePartials[(note * PartialCount) + h - 1] = new NotePartial(true, c, s, new Vector<float>(lc), new Vector<float>(ls));
                }
                else
                    _notePartials[(note * PartialCount) + h - 1] = new NotePartial(false, 1.0f, 0.0f, Vector<float>.Zero, Vector<float>.Zero);
            }
            float decaySeconds = Math.Clamp(4.5f * MathF.Exp((note - 36) * decaySlope), 0.25f, 6.5f);
            _noteDecay[note] = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (decaySeconds * sr)));
            _noteUpper[note] = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (Math.Max(0.12f, decaySeconds * 0.42f) * sr)));
        }
    }

    private static ExpRamp BuildExpRamp(float mul)
    {
        Span<float> buf = stackalloc float[Vector<float>.Count];
        float cur = 1.0f;
        for (int i = 0; i < buf.Length; i++)
            buf[i] = cur *= mul;
        return new ExpRamp(mul, cur, MathF.Pow(mul, DspChunkFrames), new Vector<float>(buf));
    }

    private int AllocateVoiceSlotLocked()
    {
        if (~_activeMask != 0)
            return BitOperations.TrailingZeroCount(~_activeMask);
        int bestSlot = 0, bestTier = 3;
        double bestScore = double.MaxValue;
        for (int i = 0; i < MaxVoices; i++)
        {
            ref readonly Voice v = ref _voices[i];
            int tier = !v.IsKeyDown ? (v.IsSustained ? 1 : 0) : 2;
            double score = tier == 0 ? v.Age : (double)v.Env * v.Amplitude;
            if (tier < bestTier || (tier == bestTier && (tier == 0 ? score <= bestScore : score < bestScore)))
                (bestSlot, bestTier, bestScore) = (i, tier, score);
        }
        return bestSlot;
    }

    private void InitializeVoiceLocked(int vi, byte channel, byte note, byte velocity)
    {
        float velNorm = velocity / 127.0f, brightness = 0.20f + (0.80f * velNorm);
        float registerBright = Math.Clamp(1.0f - ((note - 36) / 96.0f), 0.25f, 1.0f);
        (float panR, float panL) = MathF.SinCos((Math.Clamp((note - 60) / 110.0f, -0.35f, 0.35f) + 1.0f) * (MathF.PI * 0.25f));

        ref Voice v = ref _voices[vi];
        v = default;
        (v.Channel, v.Note, v.State, v.IsKeyDown, v.Age) = (channel, note, VoiceActive, true, ++_voiceAgeCounter);
        (v.Amplitude, v.Env, v.UpperHarmonicEnv, v.HammerEnv, v.HammerNoiseIndex, v.PanLeft, v.PanRight) =
            (MathF.Pow(velNorm, 1.6f), 1.0f, 1.0f, 0.22f * velNorm, (note * 31 + velocity * 17) & HammerNoiseMask, panL, panR);

        int pBase = vi * PartialCount;
        for (int h = 0; h < PartialCount; h++)
            (_oscC[pBase + h], _oscS[pBase + h]) = (1.0f, 0.0f);
        _baseGain[pBase] = 1.0f;
        _baseGain[pBase + 1] = 0.42f * (0.45f + (0.55f * brightness));
        _baseGain[pBase + 2] = 0.24f * brightness * registerBright;
        _baseGain[pBase + 3] = 0.14f * brightness * brightness * registerBright;
        _baseGain[pBase + 4] = 0.08f * brightness * brightness * registerBright;

        BindVoicePartialGains(vi, note);
        _activeMask |= 1UL << vi;
    }

    private void BindVoicePartialGains(int vi, int note)
    {
        int pBase = vi * PartialCount, nBase = note * PartialCount;
        for (int h = 0; h < PartialCount; h++)
        {
            int pIdx = pBase + h;
            ref readonly NotePartial np = ref _notePartials[nBase + h];
            if (np.Active)
            {
                // CE-22b: always restore gain from _baseGain when sampleRate rises back above Nyquist.
                float g = _baseGain[pIdx];
                Vector<float> gVec = new(g);
                (_gain[pIdx], _laneC[pIdx], _laneS[pIdx]) = (g, np.LaneC * gVec, np.LaneS * gVec);
            }
            else
                (_gain[pIdx], _laneC[pIdx], _laneS[pIdx]) = (0.0f, Vector<float>.Zero, Vector<float>.Zero);
        }
    }

    private static Vector<float> BuildLaneIndices1Based()
    {
        Span<float> buf = stackalloc float[Vector<float>.Count];
        for (int i = 0; i < buf.Length; i++)
            buf[i] = i + 1;
        return new Vector<float>(buf);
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
}
