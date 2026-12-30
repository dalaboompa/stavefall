using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Stavefall.App.Audio;

/// <summary>
/// Pure-managed, zero-allocation polyphonic piano synthesizer with velocity-sensitive harmonic
/// timbre, pitch-dependent string decay, continuous half-pedal CC64 sustain, CC66 sostenuto,
/// CC67 soft pedal, de-clicked loudness-sorted voice stealing, SIMD quadrature synthesis, and
/// soft-clipped stereo output.
/// </summary>
public sealed class BuiltInPianoSynth
{
    /// <summary>Maximum simultaneous polyphony.</summary>
    public const int MaxVoices = 64;
    /// <summary>Default output sample rate in Hz.</summary>
    public const int DefaultSampleRate = 48000;
    /// <summary>Minimum supported output sample rate in Hz.</summary>
    public const int MinSampleRate = 8000;
    /// <summary>Maximum supported output sample rate in Hz (supports hi-res USB DACs up to 384 kHz).</summary>
    public const int MaxSampleRate = 384000;

    private const int MidiChannelCount = 16, MidiNoteCount = 128, PartialCount = 5;
    private const int ZeroVoicePartialIdx = MaxVoices * PartialCount, ZeroNotePartialIdx = MidiNoteCount * PartialCount;
    private const int HammerNoiseSize = 1024, HammerNoiseMask = HammerNoiseSize - 1, DspChunkFrames = 512;
    private const int CommandRingSize = 4096, CommandRingMask = CommandRingSize - 1;
    private const int HalfPedalRampCount = 64;
    private const float AttackTimeSeconds = 0.0020f, DamperReleaseTimeSeconds = 0.080f, CrossfadeStealSeconds = 0.0035f;
    private const float Decay60DbFactor = 6.907755f, BaseHeadroomGain = 0.38f, VoiceCutoffThreshold = 1e-5f;
    private const byte VoiceFree = 0, VoiceActive = 1, VoiceFastRelease = 2, VoiceCrossfadeSteal = 3, VoiceHalfPedalRelease = 4;
    private const uint CmdNoteOn = 1u << 24, CmdNoteOff = 2u << 24, CmdControlChange = 3u << 24, CmdAllNotesOff = 4u << 24;

    private readonly record struct ExpRamp(float Mul, float StepW, float ChunkMul, Vector<float> Lane);
    private readonly record struct NotePartial(bool Active, float StepC, float StepS, Vector<float> LaneC, Vector<float> LaneS);

    private sealed class RateCoefficients(
        int sampleRate, NotePartial[] notePartials, ExpRamp[] noteDecay, ExpRamp[] noteUpper,
        ExpRamp[] halfPedalRamps, float[] hammerLpTable, float attackStep,
        ExpRamp releaseRamp, ExpRamp stealRamp, ExpRamp hammerRamp)
    {
        public readonly int SampleRate = sampleRate;
        public readonly NotePartial[] NotePartials = notePartials;
        public readonly ExpRamp[] NoteDecay = noteDecay;
        public readonly ExpRamp[] NoteUpper = noteUpper;
        public readonly ExpRamp[] HalfPedalRamps = halfPedalRamps;
        public readonly float[] HammerLpTable = hammerLpTable;
        public readonly float AttackStep = attackStep;
        public readonly ExpRamp ReleaseRamp = releaseRamp;
        public readonly ExpRamp StealRamp = stealRamp;
        public readonly ExpRamp HammerRamp = hammerRamp;
    }

    private struct Voice
    {
        public byte Channel, Note, State, SustainDepth;
        public bool IsKeyDown, IsSustained, IsSostenuto;
        public uint Age;
        public float Amplitude, Env, AttackProgress, UpperHarmonicEnv, HammerEnv, PanLeft, PanRight;
        public int HammerNoiseIndex;
    }

    private static readonly float[] HammerNoiseTable = BuildHammerNoiseTable();
    private static readonly Vector<float> LaneIndices1Based = BuildLaneIndices1Based();

    private readonly Lock _consumerLock = new();
    private readonly long[] _cmdSeq = Enumerable.Range(0, CommandRingSize).Select(static i => (long)i).ToArray();
    private readonly uint[] _cmdData = new uint[CommandRingSize];
    private readonly Voice[] _voices = new Voice[MaxVoices];
    private readonly float[] _oscC = new float[ZeroVoicePartialIdx + 1], _oscS = new float[ZeroVoicePartialIdx + 1];
    private readonly float[] _baseGain = new float[ZeroVoicePartialIdx], _gain = new float[ZeroVoicePartialIdx];
    private readonly Vector<float>[] _laneC = new Vector<float>[ZeroVoicePartialIdx + 1], _laneS = new Vector<float>[ZeroVoicePartialIdx + 1];
    private readonly byte[] _sustainLevel = new byte[MidiChannelCount];
    private readonly int[] _sustainLevelSnapshot = new int[MidiChannelCount];
    private readonly bool[] _sostenutoPedalDown = new bool[MidiChannelCount];
    private readonly int[] _sostenutoSnapshot = new int[MidiChannelCount];
    private readonly byte[] _softPedalLevel = new byte[MidiChannelCount];
    private readonly int[] _softPedalSnapshot = new int[MidiChannelCount];

    private RateCoefficients _rates;
    private long _enqueuePos, _dequeuePos, _clipEvents;
    private ulong _activeMask;
    private int _sampleRate, _activeVoiceCountSnapshot, _hasDeclickEnergy;
    private float _masterVolume = 0.85f, _declickL, _declickR;
    private uint _voiceAgeCounter;
    private Action? _activityCallback;

    /// <summary>Initializes a new <see cref="BuiltInPianoSynth"/> at the specified <paramref name="sampleRate"/>.</summary>
    public BuiltInPianoSynth(int sampleRate = DefaultSampleRate)
    {
        ValidateSampleRate(sampleRate);
        _sampleRate = sampleRate;
        _rates = BuildRateCoefficients(sampleRate);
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

    /// <summary>Gets the number of voices currently sounding or releasing without blocking an active audio render.</summary>
    public int ActiveVoiceCount
    {
        get
        {
            TryDrainCommandsNonBlocking();
            return Volatile.Read(ref _activeVoiceCountSnapshot);
        }
    }

    internal bool HasAudioActivity =>
        Volatile.Read(ref _activeVoiceCountSnapshot) > 0
        || Volatile.Read(ref _hasDeclickEnergy) != 0
        || Volatile.Read(ref _enqueuePos) != Volatile.Read(ref _dequeuePos);

    internal void SetActivityCallback(Action? callback) => Volatile.Write(ref _activityCallback, callback);

    /// <summary>Updates the synthesizer sample rate and recalculates active voice phase increments without holding the audio lock during table construction.</summary>
    public void SetSampleRate(int sampleRate)
    {
        ValidateSampleRate(sampleRate);
        if (Volatile.Read(ref _sampleRate) == sampleRate)
            return;

        RateCoefficients nextRates = BuildRateCoefficients(sampleRate);
        lock (_consumerLock)
        {
            DrainCommandsLocked();
            if (_rates.SampleRate == sampleRate)
                return;
            _rates = nextRates;
            Volatile.Write(ref _sampleRate, sampleRate);
            for (ulong m = _activeMask; m != 0; m &= m - 1)
            {
                int v = BitOperations.TrailingZeroCount(m);
                BindVoicePartialGains(v, _voices[v].Note, nextRates);
            }
        }
    }

    /// <summary>Returns whether CC64 sustain pedal is currently held at full sustain (&gt;= 64) on <paramref name="channel"/>.</summary>
    public bool IsSustainDown(int channel) => GetSustainLevel(channel) >= 64;

    /// <summary>Returns the current CC64 damper pedal position (0–127) on <paramref name="channel"/>.</summary>
    public int GetSustainLevel(int channel)
    {
        TryDrainCommandsNonBlocking();
        return Volatile.Read(ref _sustainLevelSnapshot[Math.Clamp(channel, 0, MidiChannelCount - 1)]);
    }

    /// <summary>Returns whether CC66 sostenuto pedal is currently held down on <paramref name="channel"/>.</summary>
    public bool IsSostenutoDown(int channel)
    {
        TryDrainCommandsNonBlocking();
        return Volatile.Read(ref _sostenutoSnapshot[Math.Clamp(channel, 0, MidiChannelCount - 1)]) != 0;
    }

    /// <summary>Returns whether CC67 soft (una corda) pedal is currently held down (&gt;= 64) on <paramref name="channel"/>.</summary>
    public bool IsSoftPedalDown(int channel)
    {
        TryDrainCommandsNonBlocking();
        return Volatile.Read(ref _softPedalSnapshot[Math.Clamp(channel, 0, MidiChannelCount - 1)]) >= 64;
    }

    /// <summary>Triggers a piano note onset, or releases the note when <paramref name="velocity"/> is 0 or less.</summary>
    public void NoteOn(int channel, int note, int velocity)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1), n = Math.Clamp(note, 0, MidiNoteCount - 1), vel = Math.Clamp(velocity, 0, 127);
        EnqueueCommand((vel <= 0 ? CmdNoteOff : CmdNoteOn) | ((uint)ch << 16) | ((uint)n << 8) | (uint)vel);
        if (vel > 0)
            Volatile.Read(ref _activityCallback)?.Invoke();
    }

    /// <summary>Releases a held key on <paramref name="channel"/>, holding in sustain/half-pedal/sostenuto decay as appropriate.</summary>
    public void NoteOff(int channel, int note) =>
        EnqueueCommand(CmdNoteOff | ((uint)Math.Clamp(channel, 0, MidiChannelCount - 1) << 16) | ((uint)Math.Clamp(note, 0, MidiNoteCount - 1) << 8));

    /// <summary>Processes a MIDI Control Change message (CC64 continuous sustain, CC66 sostenuto, CC67 soft pedal, CC120/123 silence, CC121 reset).</summary>
    public void ControlChange(int channel, int controller, int value)
    {
        int ch = Math.Clamp(channel, 0, MidiChannelCount - 1), cc = Math.Clamp(controller, 0, 127), val = Math.Clamp(value, 0, 127);
        EnqueueCommand(CmdControlChange | ((uint)ch << 16) | ((uint)cc << 8) | (uint)val);
    }

    /// <summary>Transitions all active voices across all channels to fast damper release and clears all pedals.</summary>
    public void SendAllNotesOff() => EnqueueCommand(CmdAllNotesOff);

    /// <summary>Immediately clears all voices, pedal states, de-click accumulators, and diagnostic counters.</summary>
    public void Reset()
    {
        lock (_consumerLock)
        {
            DrainCommandsLocked();
            _activeMask = 0;
            Volatile.Write(ref _activeVoiceCountSnapshot, 0);
            Array.Clear(_voices);
            ClearAllPedalsLocked();
            _declickL = _declickR = 0.0f;
            Volatile.Write(ref _hasDeclickEnergy, 0);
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
            if (_activeMask == 0 && Volatile.Read(ref _hasDeclickEnergy) == 0)
            {
                interleavedStereo.Slice(0, sampleCount).Clear();
                return;
            }

            RateCoefficients rates = _rates;
            float masterGain = BaseHeadroomGain * Volatile.Read(ref _masterVolume);
            long localClips = 0;
            for (int offset = 0; offset < frameCount;)
            {
                int chunk = Math.Min(DspChunkFrames, frameCount - offset);
                Span<float> dst = interleavedStereo.Slice(offset * 2, chunk * 2);
                if (_activeMask == 0 && Volatile.Read(ref _hasDeclickEnergy) == 0)
                    dst.Clear();
                else
                {
                    Span<float> chunkL = mixL.Slice(0, chunk), chunkR = mixR.Slice(0, chunk);
                    chunkL.Clear();
                    chunkR.Clear();
                    RenderChunkLocked(chunkL, chunkR, upperBuf.Slice(0, chunk), chunk, rates);
                    localClips += SoftClipAndInterleave(chunkL, chunkR, dst, masterGain);
                }
                offset += chunk;
            }
            Volatile.Write(ref _activeVoiceCountSnapshot, BitOperations.PopCount(_activeMask));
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

    private void TryDrainCommandsNonBlocking()
    {
        if (_consumerLock.TryEnter())
        {
            try
            {
                DrainCommandsLocked();
            }
            finally
            {
                _consumerLock.Exit();
            }
        }
    }

    private void ClearChannelPedalsLocked(int ch)
    {
        _sustainLevel[ch] = 0;
        Volatile.Write(ref _sustainLevelSnapshot[ch], 0);
        _sostenutoPedalDown[ch] = false;
        Volatile.Write(ref _sostenutoSnapshot[ch], 0);
        _softPedalLevel[ch] = 0;
        Volatile.Write(ref _softPedalSnapshot[ch], 0);
    }

    private void ClearAllPedalsLocked()
    {
        for (int ch = 0; ch < MidiChannelCount; ch++)
            ClearChannelPedalsLocked(ch);
    }

    private void EnqueueCommand(uint cmd)
    {
        var spin = default(SpinWait);
        for (int attempt = 0; attempt < 64; attempt++)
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
                // Ring is full: drop redundant non-critical continuous CCs rather than blocking or reordering!
                uint kind = cmd & 0xFF000000u;
                int cc = (int)((cmd >> 8) & 0x7Fu);
                int val = (int)(cmd & 0x7Fu);
                if (kind == CmdControlChange && cc != 120 && cc != 121 && cc != 123 && !(cc == 64 && val == 0))
                    return;
                if (attempt >= 8 && _consumerLock.TryEnter())
                {
                    try
                    {
                        DrainCommandsLocked();
                    }
                    finally
                    {
                        _consumerLock.Exit();
                    }
                    continue;
                }
                spin.SpinOnce();
            }
            else
            {
                spin.SpinOnce();
            }
        }

        // Fallback for extreme burst (>4096 critical commands without Render): drain strictly in FIFO order,
        // then enqueue through the ring so commands NEVER apply out-of-order ahead of uncommitted slots.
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
                    DrainCommandsLocked();
            }
            else
            {
                spin.SpinOnce();
            }
        }
    }

    private void DrainCommandsLocked()
    {
        bool appliedAny = false;
        while (true)
        {
            long pos = Volatile.Read(ref _dequeuePos);
            int idx = (int)(pos & CommandRingMask);
            if (Volatile.Read(ref _cmdSeq[idx]) != pos + 1)
                break;
            uint cmd = _cmdData[idx];
            Volatile.Write(ref _cmdSeq[idx], pos + CommandRingSize);
            Volatile.Write(ref _dequeuePos, pos + 1);
            ApplyCommandLocked(cmd);
            appliedAny = true;
        }
        if (appliedAny)
            Volatile.Write(ref _activeVoiceCountSnapshot, BitOperations.PopCount(_activeMask));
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
            byte sustainLevel = _sustainLevel[ch];
            for (ulong m = _activeMask; m != 0; m &= m - 1)
            {
                ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
                if (v.State == VoiceActive && v.Channel == ch && v.Note == d1 && v.IsKeyDown)
                {
                    v.IsKeyDown = false;
                    if (v.IsSostenuto)
                        continue;
                    if (sustainLevel >= 64)
                    {
                        v.IsSustained = true;
                        v.SustainDepth = sustainLevel;
                    }
                    else if (sustainLevel > 0)
                    {
                        v.IsSustained = true;
                        v.SustainDepth = sustainLevel;
                        v.State = VoiceHalfPedalRelease;
                    }
                    else
                    {
                        v.IsSustained = false;
                        v.SustainDepth = 0;
                        v.State = VoiceFastRelease;
                    }
                }
            }
        }
        else if (kind == CmdControlChange)
        {
            if (d1 == 64)
            {
                byte newLevel = (byte)d2;
                if (_sustainLevel[ch] != newLevel)
                {
                    _sustainLevel[ch] = newLevel;
                    Volatile.Write(ref _sustainLevelSnapshot[ch], newLevel);
                    for (ulong m = _activeMask; m != 0; m &= m - 1)
                    {
                        ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
                        if (v.Channel != ch || v.IsKeyDown || v.IsSostenuto || v.State == VoiceCrossfadeSteal)
                            continue;
                        if (newLevel >= 64)
                        {
                            v.IsSustained = true;
                            v.SustainDepth = newLevel;
                            v.State = VoiceActive;
                        }
                        else if (newLevel > 0)
                        {
                            v.IsSustained = true;
                            v.SustainDepth = newLevel;
                            v.State = VoiceHalfPedalRelease;
                        }
                        else if (v.IsSustained || v.State == VoiceHalfPedalRelease)
                        {
                            v.IsSustained = false;
                            v.SustainDepth = 0;
                            v.State = VoiceFastRelease;
                        }
                    }
                }
            }
            else if (d1 == 66)
            {
                bool down = d2 >= 64;
                if (_sostenutoPedalDown[ch] != down)
                {
                    _sostenutoPedalDown[ch] = down;
                    Volatile.Write(ref _sostenutoSnapshot[ch], down ? 1 : 0);
                    if (down)
                    {
                        for (ulong m = _activeMask; m != 0; m &= m - 1)
                        {
                            ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
                            if (v.Channel == ch && v.State == VoiceActive && v.IsKeyDown)
                                v.IsSostenuto = true;
                        }
                    }
                    else
                    {
                        byte sustainLevel = _sustainLevel[ch];
                        for (ulong m = _activeMask; m != 0; m &= m - 1)
                        {
                            ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
                            if (v.Channel != ch || !v.IsSostenuto)
                                continue;
                            v.IsSostenuto = false;
                            if (v.IsKeyDown || v.State == VoiceCrossfadeSteal)
                                continue;
                            if (sustainLevel >= 64)
                            {
                                v.IsSustained = true;
                                v.SustainDepth = sustainLevel;
                                v.State = VoiceActive;
                            }
                            else if (sustainLevel > 0)
                            {
                                v.IsSustained = true;
                                v.SustainDepth = sustainLevel;
                                v.State = VoiceHalfPedalRelease;
                            }
                            else
                            {
                                v.IsSustained = false;
                                v.SustainDepth = 0;
                                v.State = VoiceFastRelease;
                            }
                        }
                    }
                }
            }
            else if (d1 == 67)
            {
                _softPedalLevel[ch] = (byte)d2;
                Volatile.Write(ref _softPedalSnapshot[ch], d2);
            }
            else if (d1 is 120 or 123)
            {
                ClearChannelPedalsLocked(ch);
                TransitionVoicesLocked(d1 == 120 ? VoiceCrossfadeSteal : VoiceFastRelease, chFilter: ch);
            }
            else if (d1 == 121)
            {
                ClearChannelPedalsLocked(ch);
                TransitionVoicesLocked(VoiceFastRelease, chFilter: ch, sustainedOnly: true);
            }
        }
        else if (kind == CmdAllNotesOff)
        {
            ClearAllPedalsLocked();
            TransitionVoicesLocked(VoiceFastRelease, activeOnly: true);
        }
    }

    private void TransitionVoicesLocked(byte targetState, int chFilter = -1, int noteFilter = -1, bool activeOnly = false, bool sustainedOnly = false)
    {
        for (ulong m = _activeMask; m != 0; m &= m - 1)
        {
            ref Voice v = ref _voices[BitOperations.TrailingZeroCount(m)];
            if ((chFilter >= 0 && v.Channel != chFilter) || (noteFilter >= 0 && v.Note != noteFilter)
                || (activeOnly && v.State is not (VoiceActive or VoiceHalfPedalRelease))
                || (sustainedOnly && (v.State is not (VoiceActive or VoiceHalfPedalRelease) || v.IsKeyDown || (!v.IsSustained && !v.IsSostenuto))))
                continue;
            (v.IsKeyDown, v.IsSustained, v.IsSostenuto, v.SustainDepth, v.State) = (false, false, false, 0, targetState);
        }
    }

    private void RenderChunkLocked(Span<float> mixL, Span<float> mixR, Span<float> upperBuf, int chunkFrames, RateCoefficients rates)
    {
        float dcL = _declickL, dcR = _declickR;
        if (MathF.Abs(dcL) > VoiceCutoffThreshold || MathF.Abs(dcR) > VoiceCutoffThreshold)
        {
            float mul = rates.StealRamp.Mul;
            for (int f = 0; f < chunkFrames; f++)
            {
                mixL[f] += dcL;
                mixR[f] += dcR;
                dcL *= mul;
                dcR *= mul;
            }
            if (MathF.Abs(dcL) <= VoiceCutoffThreshold && MathF.Abs(dcR) <= VoiceCutoffThreshold)
            {
                dcL = dcR = 0.0f;
                Volatile.Write(ref _hasDeclickEnergy, 0);
            }
            (_declickL, _declickR) = (dcL, dcR);
        }

        float attackStep = rates.AttackStep;
        for (ulong mask = _activeMask; mask != 0; mask &= mask - 1)
        {
            int vi = BitOperations.TrailingZeroCount(mask);
            ref Voice v = ref _voices[vi];
            ref readonly ExpRamp envRamp = ref (v.State == VoiceActive
                ? ref rates.NoteDecay[v.Note]
                : ref (v.State == VoiceHalfPedalRelease
                    ? ref rates.HalfPedalRamps[Math.Clamp((int)v.SustainDepth, 1, HalfPedalRampCount - 1)]
                    : ref (v.State == VoiceFastRelease ? ref rates.ReleaseRamp : ref rates.StealRamp)));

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
            bool hasUpper = SynthesizeUpperPartials(pBase, nBase, upperBuf, renderFrames, !killVoice, rates.NotePartials);
            SynthesizeFundamentalAndMix(ref v, pBase, nBase, mixL, mixR, upperBuf, renderFrames, hasUpper, !killVoice, in envRamp, attackStep, rates);
            if (killVoice)
                FreeVoiceLocked(vi);
            else if (v.AttackProgress < 1.0f)
                v.AttackProgress = MathF.Min(1.0f, v.AttackProgress + (attackStep * renderFrames));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SynthesizeUpperPartials(int pBase, int nBase, Span<float> upperBuf, int frames, bool saveState, NotePartial[] notePartials)
    {
        if (_gain[pBase + 1] == 0.0f)
            return false;
        upperBuf.Clear();
        bool has3 = _gain[pBase + 2] != 0.0f;
        AccumulatePartialPair(pBase + 1, nBase + 1, has3 ? pBase + 2 : ZeroVoicePartialIdx, has3 ? nBase + 2 : ZeroNotePartialIdx, upperBuf, frames, saveState, notePartials);
        if (_gain[pBase + 3] != 0.0f)
        {
            bool has5 = _gain[pBase + 4] != 0.0f;
            AccumulatePartialPair(pBase + 3, nBase + 3, has5 ? pBase + 4 : ZeroVoicePartialIdx, has5 ? nBase + 4 : ZeroNotePartialIdx, upperBuf, frames, saveState, notePartials);
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulatePartialPair(int idxA, int nIdxA, int idxB, int nIdxB, Span<float> dst, int frames, bool saveState, NotePartial[] notePartials)
    {
        int w = Vector<float>.Count, f = 0;
        InitPartialOsc(idxA, nIdxA, notePartials, out Vector<float> cA, out Vector<float> sA, out Vector<float> scA, out Vector<float> ssA);
        InitPartialOsc(idxB, nIdxB, notePartials, out Vector<float> cB, out Vector<float> sB, out Vector<float> scB, out Vector<float> ssB);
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
        int frames, bool hasUpper, bool saveState, in ExpRamp envRamp, float attackStep, RateCoefficients rates)
    {
        int w = Vector<float>.Count, f = 0, simdEnd = frames - w;
        bool has1 = _gain[pBase] != 0.0f, hasHammer = v.HammerEnv > 1e-4f, hasAttack = v.AttackProgress < 1.0f;
        Vector<float> c1 = default, s1 = default, sc1 = default, ss1 = default;
        if (has1)
            InitPartialOsc(pBase, nBase, rates.NotePartials, out c1, out s1, out sc1, out ss1);

        ref readonly ExpRamp upperRamp = ref rates.NoteUpper[v.Note];
        Vector<float> envVec = new Vector<float>(v.Env) * envRamp.Lane, envStepVec = new(envRamp.StepW);
        Vector<float> upperVec = new Vector<float>(v.UpperHarmonicEnv) * upperRamp.Lane, upperStepVec = new(upperRamp.StepW);
        Vector<float> ampPanL = new(v.Amplitude * v.PanLeft), ampPanR = new(v.Amplitude * v.PanRight);
        Vector<float> attackVec = hasAttack ? new Vector<float>(v.AttackProgress) + (LaneIndices1Based * new Vector<float>(attackStep)) : Vector<float>.One;
        Vector<float> attackStepVec = new(attackStep * w), hammerStepVec = new(rates.HammerRamp.StepW);
        int noiseIdx = v.HammerNoiseIndex & HammerNoiseMask;
        ReadOnlySpan<float> hammerSrc = rates.HammerLpTable.AsSpan(noiseIdx, frames);
        Vector<float> hammerVec = hasHammer ? new Vector<float>(v.HammerEnv) * rates.HammerRamp.Lane : Vector<float>.Zero;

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
                float hEnd = rem > 0 ? hammerVec[rem - 1] : (hammerVec[0] / rates.HammerRamp.Mul);
                v.HammerEnv = hEnd > 1e-4f ? hEnd : 0.0f;
                v.HammerNoiseIndex = (noiseIdx + frames) & HammerNoiseMask;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InitPartialOsc(int idx, int nIdx, NotePartial[] notePartials, out Vector<float> cVec, out Vector<float> sVec, out Vector<float> scVec, out Vector<float> ssVec)
    {
        Vector<float> c0 = new(_oscC[idx]), s0 = new(_oscS[idx]), lc = _laneC[idx], ls = _laneS[idx];
        (cVec, sVec) = ((c0 * lc) - (s0 * ls), (s0 * lc) + (c0 * ls));
        ref readonly NotePartial np = ref notePartials[nIdx];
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
            rawL = Vector.ConditionalSelect(Vector.LessThan(Vector.Abs(rawL), infVec), rawL, Vector<float>.Zero);
            rawR = Vector.ConditionalSelect(Vector.LessThan(Vector.Abs(rawR), infVec), rawR, Vector<float>.Zero);
            clipAcc -= Vector.BitwiseOr(Vector.GreaterThan(Vector.Abs(rawL), oneVec), Vector.GreaterThan(Vector.Abs(rawR), oneVec));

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
            bool finiteL = float.IsFinite(rawL), finiteR = float.IsFinite(rawR);
            if ((finiteL && MathF.Abs(rawL) > 1.0f) || (finiteR && MathF.Abs(rawR) > 1.0f))
                clips++;
            dst[f * 2] = finiteL ? Math.Clamp(MathF.Tanh(rawL), -1.0f, 1.0f) : 0.0f;
            dst[(f * 2) + 1] = finiteR ? Math.Clamp(MathF.Tanh(rawR), -1.0f, 1.0f) : 0.0f;
        }
        return clips;
    }

    private void FreeVoiceLocked(int vi) => (_voices[vi], _activeMask) = (default, _activeMask & ~(1UL << vi));

    private static RateCoefficients BuildRateCoefficients(int sr)
    {
        int w = Vector<float>.Count;
        ExpRamp releaseRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (DamperReleaseTimeSeconds * sr)));
        ExpRamp stealRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (CrossfadeStealSeconds * sr)));
        ExpRamp hammerRamp = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (0.009f * sr)));
        float attackStep = 1.0f / Math.Max(1.0f, AttackTimeSeconds * sr);

        var halfPedalRamps = new ExpRamp[HalfPedalRampCount];
        halfPedalRamps[0] = releaseRamp;
        for (int depth = 1; depth < HalfPedalRampCount; depth++)
        {
            // Log-linear interpolation from 0.095s (depth=1) to 1.60s (depth=63) for realistic continuous half-pedal damping.
            float frac = (depth - 1) / (float)(HalfPedalRampCount - 2);
            float decaySec = 0.095f * MathF.Pow(1.60f / 0.095f, frac);
            halfPedalRamps[depth] = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (decaySec * sr)));
        }

        var hammerLpTable = new float[HammerNoiseSize + DspChunkFrames];
        float alpha = Math.Clamp(2.0f * MathF.PI * 1800.0f / sr, 0.05f, 0.85f), lp = 0.0f;
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < HammerNoiseSize; i++)
            {
                lp += alpha * (HammerNoiseTable[i] - lp);
                if (pass == 1)
                    hammerLpTable[i] = lp;
            }
        }
        Array.Copy(hammerLpTable, 0, hammerLpTable, HammerNoiseSize, DspChunkFrames);

        var notePartials = new NotePartial[ZeroNotePartialIdx + 1];
        notePartials[ZeroNotePartialIdx] = new NotePartial(false, 1.0f, 0.0f, Vector<float>.Zero, Vector<float>.Zero);
        var noteDecay = new ExpRamp[MidiNoteCount];
        var noteUpper = new ExpRamp[MidiNoteCount];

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
                    notePartials[(note * PartialCount) + h - 1] = new NotePartial(true, c, s, new Vector<float>(lc), new Vector<float>(ls));
                }
                else
                    notePartials[(note * PartialCount) + h - 1] = new NotePartial(false, 1.0f, 0.0f, Vector<float>.Zero, Vector<float>.Zero);
            }
            float decaySeconds = Math.Clamp(4.5f * MathF.Exp((note - 36) * decaySlope), 0.25f, 6.5f);
            noteDecay[note] = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (decaySeconds * sr)));
            noteUpper[note] = BuildExpRamp(MathF.Exp(-Decay60DbFactor / (Math.Max(0.12f, decaySeconds * 0.42f) * sr)));
        }

        return new RateCoefficients(sr, notePartials, noteDecay, noteUpper, halfPedalRamps, hammerLpTable, attackStep, releaseRamp, stealRamp, hammerRamp);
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
        uint bestAge = uint.MaxValue;
        for (int i = 0; i < MaxVoices; i++)
        {
            ref readonly Voice v = ref _voices[i];
            int tier = !v.IsKeyDown ? ((v.IsSustained || v.IsSostenuto) ? 1 : 0) : 2;
            double score = (double)v.Env * v.Amplitude;
            if (tier < bestTier || (tier == bestTier && (score < bestScore || (score == bestScore && v.Age < bestAge))))
                (bestSlot, bestTier, bestScore, bestAge) = (i, tier, score, v.Age);
        }
        return bestSlot;
    }

    private void AccumulateVictimDeclickLocked(int vi)
    {
        ref readonly Voice victim = ref _voices[vi];
        int pBase = vi * PartialCount;
        float fundamental = _oscS[pBase] * _gain[pBase];
        float upper = (_oscS[pBase + 1] * _gain[pBase + 1])
            + (_oscS[pBase + 2] * _gain[pBase + 2])
            + (_oscS[pBase + 3] * _gain[pBase + 3])
            + (_oscS[pBase + 4] * _gain[pBase + 4]);
        float hammer = victim.HammerEnv > 1e-4f
            ? _rates.HammerLpTable[victim.HammerNoiseIndex & HammerNoiseMask] * victim.HammerEnv
            : 0.0f;
        float att = victim.AttackProgress < 1.0f ? victim.AttackProgress : 1.0f;
        float sample = (fundamental + (upper * victim.UpperHarmonicEnv) + hammer) * victim.Env * att * victim.Amplitude;
        if (float.IsFinite(sample))
        {
            _declickL += sample * victim.PanLeft;
            _declickR += sample * victim.PanRight;
            if (MathF.Abs(_declickL) > VoiceCutoffThreshold || MathF.Abs(_declickR) > VoiceCutoffThreshold)
                Volatile.Write(ref _hasDeclickEnergy, 1);
        }
    }

    private void InitializeVoiceLocked(int vi, byte channel, byte note, byte velocity)
    {
        if ((_activeMask & (1UL << vi)) != 0)
            AccumulateVictimDeclickLocked(vi);

        float velNorm = velocity / 127.0f;
        float softNorm = _softPedalLevel[channel] / 127.0f;
        float softAmpScale = 1.0f - (0.28f * softNorm);
        float brightness = (0.20f + (0.80f * velNorm)) * (1.0f - (0.35f * softNorm));
        float registerBright = Math.Clamp(1.0f - ((note - 36) / 96.0f), 0.25f, 1.0f);
        (float panR, float panL) = MathF.SinCos((Math.Clamp((note - 60) / 110.0f, -0.35f, 0.35f) + 1.0f) * (MathF.PI * 0.25f));

        ref Voice v = ref _voices[vi];
        v = default;
        (v.Channel, v.Note, v.State, v.IsKeyDown, v.Age) = (channel, note, VoiceActive, true, ++_voiceAgeCounter);
        (v.Amplitude, v.Env, v.UpperHarmonicEnv, v.HammerEnv, v.HammerNoiseIndex, v.PanLeft, v.PanRight) =
            (MathF.Pow(velNorm, 1.6f) * softAmpScale, 1.0f, 1.0f, 0.22f * velNorm * softAmpScale, (note * 31 + velocity * 17) & HammerNoiseMask, panL, panR);

        int pBase = vi * PartialCount;
        for (int h = 0; h < PartialCount; h++)
            (_oscC[pBase + h], _oscS[pBase + h]) = (1.0f, 0.0f);
        _baseGain[pBase] = 1.0f;
        _baseGain[pBase + 1] = 0.42f * (0.45f + (0.55f * brightness));
        _baseGain[pBase + 2] = 0.24f * brightness * registerBright;
        _baseGain[pBase + 3] = 0.14f * brightness * brightness * registerBright;
        _baseGain[pBase + 4] = 0.08f * brightness * brightness * registerBright;

        BindVoicePartialGains(vi, note, _rates);
        _activeMask |= 1UL << vi;
    }

    private void BindVoicePartialGains(int vi, int note, RateCoefficients rates)
    {
        int pBase = vi * PartialCount, nBase = note * PartialCount;
        for (int h = 0; h < PartialCount; h++)
        {
            int pIdx = pBase + h;
            ref readonly NotePartial np = ref rates.NotePartials[nBase + h];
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
