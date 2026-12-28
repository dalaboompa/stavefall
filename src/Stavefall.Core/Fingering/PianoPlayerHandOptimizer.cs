using Stavefall.Core.Models;

namespace Stavefall.Core.Fingering;

/// <summary>Immutable note event supplied to <see cref="PianoPlayerHandOptimizer"/>.</summary>
public readonly record struct PianoPlayerNoteInput(
    int SourceNoteIndex,
    int MidiPitch,
    double KeyPositionCm,
    bool IsBlackKey,
    double TimeBeats,
    double DurationBeats,
    int BarNumber,
    bool IsChord,
    int ChordId,
    int ChordMemberIndex,
    int NotesInChord,
    byte AnchoredFinger);

/// <summary>Optimization output produced by <see cref="PianoPlayerHandOptimizer"/> for one input note.</summary>
public readonly record struct PianoPlayerNoteOutput(
    int SourceNoteIndex,
    byte Finger,
    double Cost,
    bool IsAnchored);

/// <summary>
/// Single-hand dynamic finger-velocity optimizer faithfully ported from <c>marcomusy/pianoplayer</c> v3.0.2 (<c>pianoplayer/hand.py</c>).
/// </summary>
public sealed class PianoPlayerHandOptimizer
{
    private const int WindowLength = 9;
    private const int MinWindowDepth = 3;
    private const double AutoDepthTimeHorizonBeats = 3.5;
    private const double SentinelVelocity = 1.0e10;
    private const double RelocationAlphaDefault = 0.3;
    private const double BaseMaxFollowLagCm = 2.5;
    private const double BaseMinFingerGapCm = 0.15;
    private const int CancellationPollMask = 0x3FF;

    // 1-indexed arrays so finger ids 1..5 map directly (slot 0 is unused), matching pianoplayer/hand.py.
    private static readonly double[] BaseFingerRestCm = [0.0, -7.0, -2.8, 0.0, 2.8, 5.6];
    private static readonly double[] FingerWeights = [0.0, 1.1, 1.0, 1.1, 0.9, 0.8];
    private static readonly double[] BlackKeyFactors = [0.0, 0.3, 1.0, 1.1, 0.8, 0.7];

    private readonly double[] _fingerRestCm = new double[6];
    private readonly double[] _fingerPositions = new double[6];
    private bool _hasPositionState;
    private int _searchEvalCounter;

    /// <summary>Initializes a new single-hand optimizer.</summary>
    public PianoPlayerHandOptimizer(
        HandAssignment hand,
        HandSize handSize = HandSize.M,
        int depth = AutoFingeringOptions.DefaultDepth,
        bool preservePostureMemory = false,
        bool useUpstreamChordStretchQuirk = false)
    {
        if (hand is not (HandAssignment.Right or HandAssignment.Left))
        {
            throw new ArgumentOutOfRangeException(nameof(hand), hand, "Hand must be Right or Left.");
        }

        Hand = hand;
        HandSize = Enum.IsDefined(handSize) ? handSize : HandSize.M;
        SizeFactor = HandSizeMetadata.GetSizeFactor(HandSize);
        IsAutoDepth = depth <= 0;
        Depth = IsAutoDepth ? WindowLength : Math.Clamp(depth, AutoFingeringOptions.MinManualDepth, AutoFingeringOptions.MaxManualDepth);
        PreservePostureMemory = preservePostureMemory;
        UseUpstreamChordStretchQuirk = useUpstreamChordStretchQuirk;
        RelocationAlpha = RelocationAlphaDefault;
        MaxSpanCm = HandSizeMetadata.BaseMaxSpanCm * SizeFactor;
        MaxFollowLagCm = BaseMaxFollowLagCm * SizeFactor;
        MinFingerGapCm = BaseMinFingerGapCm * SizeFactor;

        for (int f = 1; f <= 5; f++)
        {
            _fingerRestCm[f] = BaseFingerRestCm[f] * SizeFactor;
        }
        Array.Copy(_fingerRestCm, _fingerPositions, 6);
    }

    /// <summary>Gets which hand this optimizer models (<see cref="HandAssignment.Right"/> or <see cref="HandAssignment.Left"/>).</summary>
    public HandAssignment Hand
    {
        get;
    }

    /// <summary>Gets the configured <see cref="HandSize"/> preset.</summary>
    public HandSize HandSize
    {
        get;
    }

    /// <summary>Gets the linear scaling factor corresponding to <see cref="HandSize"/>.</summary>
    public double SizeFactor
    {
        get;
    }

    /// <summary>Gets the configured lookahead depth (<c>9</c> when <see cref="IsAutoDepth"/> is <see langword="true"/>, otherwise <c>5..9</c>).</summary>
    public int Depth
    {
        get;
    }

    /// <summary>Gets a value indicating whether lookahead depth is dynamically chosen from note timing and chord size.</summary>
    public bool IsAutoDepth
    {
        get;
    }

    /// <summary>Gets a value indicating whether finger posture memory blending is enabled.</summary>
    public bool PreservePostureMemory
    {
        get;
    }

    /// <summary>Gets the posture-memory blend weight (<c>0.3</c> default, matching upstream <c>relocation_alpha</c>).</summary>
    public double RelocationAlpha
    {
        get;
    }

    /// <summary>Gets a value indicating whether upstream's inverted chord-stretch scaling (<c>|dx| * hf / 0.8</c>) is enabled.</summary>
    public bool UseUpstreamChordStretchQuirk
    {
        get;
    }

    /// <summary>Gets the maximum allowed thumb-to-pinky span in centimeters when posture memory is active.</summary>
    public double MaxSpanCm
    {
        get;
    }

    /// <summary>Gets the maximum follow lag in centimeters when posture memory is active.</summary>
    public double MaxFollowLagCm
    {
        get;
    }

    /// <summary>Gets the minimum inter-finger separation gap in centimeters when posture memory is active.</summary>
    public double MinFingerGapCm
    {
        get;
    }

    /// <summary>Generates fingering assignments for <paramref name="notes"/> within the optional inclusive bar bounds.</summary>
    public PianoPlayerNoteOutput[] Generate(
        ReadOnlySpan<PianoPlayerNoteInput> notes,
        int? startBar = null,
        int? endBar = null,
        Action<int, int, int>? progressCallback = null,
        CancellationToken cancellationToken = default)
    {
        int nTotal = notes.Length;
        if (nTotal == 0)
        {
            return [];
        }

        bool isLeft = Hand == HandAssignment.Left;
        var work = new WorkingNote[nTotal];
        int effectiveTotal = 0;
        bool chordsContiguous = true;
        bool hasSeenAnyChord = false;
        bool prevIsChord = false;
        int prevChordId = 0;
        int maxChordId = 0;

        for (int i = 0; i < nTotal; i++)
        {
            PianoPlayerNoteInput src = notes[i];
            byte anchor = src.AnchoredFinger is >= 1 and <= 5 ? src.AnchoredFinger : (byte)0;
            if (src.IsChord)
            {
                if (!hasSeenAnyChord)
                {
                    hasSeenAnyChord = true;
                    maxChordId = src.ChordId;
                }
                else if (prevIsChord && src.ChordId == prevChordId)
                {
                    // Same contiguous chord group.
                }
                else if (src.ChordId > maxChordId)
                {
                    maxChordId = src.ChordId;
                }
                else
                {
                    chordsContiguous = false;
                }
                prevChordId = src.ChordId;
            }
            prevIsChord = src.IsChord;

            work[i] = new WorkingNote
            {
                SourceNoteIndex = src.SourceNoteIndex,
                MidiPitch = src.MidiPitch,
                X = isLeft ? -src.KeyPositionCm : src.KeyPositionCm,
                IsBlack = src.IsBlackKey,
                Time = src.TimeBeats,
                Duration = src.DurationBeats,
                BarNumber = src.BarNumber,
                IsChord = src.IsChord,
                ChordId = src.ChordId,
                ChordMemberIndex = src.ChordMemberIndex,
                NotesInChord = src.NotesInChord,
                AnchoredFinger = anchor,
                AssignedFinger = anchor,
                Cost = 0.0
            };

            if (IsInBarRange(src.BarNumber, startBar, endBar))
            {
                effectiveTotal++;
            }
        }

        Array.Copy(_fingerRestCm, _fingerPositions, 6);
        _hasPositionState = false;
        _searchEvalCounter = 0;

        bool currentAutoDepth = IsAutoDepth;
        int currentDepth = Math.Clamp(Depth, MinWindowDepth, WindowLength);
        bool isShortManualDepth = !IsAutoDepth && currentDepth < WindowLength;
        int tailPopThreshold = isShortManualDepth ? nTotal - currentDepth : nTotal - 10;
        byte startFinger = 0;
        Span<byte> outSeq = stackalloc byte[WindowLength];
        int outLen = 0;
        double vel = 0.0;
        int processedCount = 0;

        Span<WorkingNote> window = stackalloc WorkingNote[WindowLength];

        for (int i = 0; i < nTotal; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int barNum = work[i].BarNumber;
            if (barNum > 0)
            {
                if (startBar.HasValue && barNum < startBar.Value)
                {
                    continue;
                }
                if (endBar.HasValue && barNum > endBar.Value)
                {
                    break;
                }
            }

            processedCount++;

            if (i > nTotal - 11 && currentAutoDepth)
            {
                currentAutoDepth = false;
                currentDepth = Math.Clamp(nTotal - i, MinWindowDepth, WindowLength);
            }

            int sliceLen = Math.Min(WindowLength, nTotal - i);
            for (int w = 0; w < sliceLen; w++)
            {
                window[w] = work[i + w];
            }
            WorkingNote tailPad = window[sliceLen - 1];
            for (int w = sliceLen; w < WindowLength; w++)
            {
                window[w] = tailPad;
            }

            byte anchored = work[i].AnchoredFinger;
            if (anchored is >= 1 and <= 5)
            {
                work[i].AssignedFinger = anchored;
                vel = OptimizeSequence(window, anchored, currentAutoDepth, ref currentDepth, outSeq, cancellationToken);
                outLen = isShortManualDepth ? currentDepth : WindowLength;
                startFinger = outSeq[1];
                SetFingersPositions(outSeq, window, 0, _fingerPositions, forceRelaxed: !_hasPositionState);
                _hasPositionState = true;
                work[i].Cost = vel;
                progressCallback?.Invoke(processedCount, effectiveTotal, barNum);
                continue;
            }

            byte bestFinger;
            if (i > tailPopThreshold && outLen > 1 && outSeq[1] is >= 1 and <= 5)
            {
                bestFinger = outSeq[1];
                for (int k = 1; k < outLen - 1; k++)
                {
                    outSeq[k] = outSeq[k + 1];
                }
                outLen--;
                outSeq[0] = bestFinger;
                startFinger = outLen > 1 && outSeq[1] is >= 1 and <= 5
                    ? outSeq[1]
                    : (isShortManualDepth ? (byte)0 : bestFinger);
            }
            else
            {
                vel = OptimizeSequence(window, startFinger, currentAutoDepth, ref currentDepth, outSeq, cancellationToken);
                outLen = isShortManualDepth ? currentDepth : WindowLength;
                bestFinger = outSeq[0];
                startFinger = outSeq[1] is >= 1 and <= 5 ? outSeq[1] : outSeq[0];
            }

            bestFinger = EnforceChordGroupConsistency(work, i, bestFinger, isLeft, chordsContiguous);
            outSeq[0] = bestFinger;
            work[i].AssignedFinger = bestFinger;
            SetFingersPositions(outSeq, window, 0, _fingerPositions, forceRelaxed: !_hasPositionState);
            _hasPositionState = true;
            work[i].Cost = vel;

            progressCallback?.Invoke(processedCount, effectiveTotal, barNum);
        }

        var results = new PianoPlayerNoteOutput[nTotal];
        for (int i = 0; i < nTotal; i++)
        {
            results[i] = new PianoPlayerNoteOutput(
                work[i].SourceNoteIndex,
                work[i].AssignedFinger,
                work[i].Cost,
                work[i].AnchoredFinger is >= 1 and <= 5);
        }

        return results;
    }

    internal static bool IsInBarRange(int barNumber, int? startBar, int? endBar)
    {
        if (barNumber <= 0)
        {
            return true;
        }
        if (startBar.HasValue && barNumber < startBar.Value)
        {
            return false;
        }
        if (endBar.HasValue && barNumber > endBar.Value)
        {
            return false;
        }
        return true;
    }

    private double OptimizeSequence(
        ReadOnlySpan<WorkingNote> window,
        byte startFinger,
        bool autoDepth,
        ref int activeDepth,
        Span<byte> bestFingering,
        CancellationToken cancellationToken)
    {
        int depth = activeDepth;
        if (autoDepth)
        {
            if (window[0].IsChord)
            {
                depth = Math.Clamp(window[0].NotesInChord - window[0].ChordMemberIndex + 1, MinWindowDepth, WindowLength);
            }
            else
            {
                double tn0 = window[0].Time;
                for (int d = 4; d <= WindowLength; d++)
                {
                    depth = d;
                    if (window[d - 1].Time - tn0 > AutoDepthTimeHorizonBeats)
                    {
                        break;
                    }
                }
            }
            activeDepth = depth;
        }

        bestFingering.Clear();
        Span<byte> candidate = stackalloc byte[WindowLength];
        double minVel = SentinelVelocity;
        bool isLeft = Hand == HandAssignment.Left;

        Backtrack(0, depth, startFinger, isLeft, window, candidate, bestFingering, ref minVel, cancellationToken);

        if (!UseUpstreamChordStretchQuirk && minVel >= SentinelVelocity && window[0].IsChord && startFinger != 0 && window[0].AnchoredFinger == 0)
        {
            Backtrack(0, depth, startFinger: 0, isLeft, window, candidate, bestFingering, ref minVel, cancellationToken);
        }

        if (minVel >= SentinelVelocity)
        {
            if (!UseUpstreamChordStretchQuirk && window[0].IsChord)
            {
                int chordId = window[0].ChordId;
                int memberOffset = window[0].ChordMemberIndex;
                byte anchorOrStart = window[0].AnchoredFinger is >= 1 and <= 5 ? window[0].AnchoredFinger : (byte)0;
                byte baseFinger = anchorOrStart != 0
                    ? anchorOrStart
                    : (byte)(isLeft ? Math.Clamp(5 - memberOffset, 1, 5) : Math.Clamp(1 + memberOffset, 1, 5));

                for (int k = 0; k < WindowLength; k++)
                {
                    if (window[k].IsChord && window[k].ChordId == chordId)
                    {
                        int offset = window[k].ChordMemberIndex - memberOffset;
                        bestFingering[k] = (byte)(isLeft
                            ? Math.Clamp(baseFinger - offset, 1, 5)
                            : Math.Clamp(baseFinger + offset, 1, 5));
                    }
                    else
                    {
                        bestFingering[k] = k > 0 ? bestFingering[k - 1] : baseFinger;
                    }
                }
            }
            else
            {
                byte fallback = startFinger is >= 1 and <= 5 ? startFinger : (byte)3;
                bestFingering.Fill(fallback);
            }
            minVel = ComputeAverageVelocity(bestFingering, window, depth, isLeft);
        }

        return minVel;
    }

    private void Backtrack(
        int level,
        int depth,
        byte startFinger,
        bool isLeft,
        ReadOnlySpan<WorkingNote> window,
        Span<byte> candidate,
        Span<byte> bestFingering,
        ref double minVel,
        CancellationToken cancellationToken)
    {
        if (level == depth)
        {
            if ((++_searchEvalCounter & CancellationPollMask) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            double vel = ComputeAverageVelocity(candidate, window, depth, isLeft);
            if (vel < minVel)
            {
                candidate.CopyTo(bestFingering);
                minVel = vel;
            }
            return;
        }

        byte minChoice = level == 0 && startFinger is >= 1 and <= 5 ? startFinger : (byte)1;
        byte maxChoice = level == 0 && startFinger is >= 1 and <= 5 ? startFinger : (byte)5;

        for (byte finger = minChoice; finger <= maxChoice; finger++)
        {
            if (level > 0 && ShouldSkip(candidate[level - 1], finger, in window[level - 1], in window[level], SizeFactor, isLeft, UseUpstreamChordStretchQuirk))
            {
                continue;
            }

            candidate[level] = finger;
            Backtrack(level + 1, depth, startFinger, isLeft, window, candidate, bestFingering, ref minVel, cancellationToken);
        }
    }

    private double ComputeAverageVelocity(
        ReadOnlySpan<byte> fingering,
        ReadOnlySpan<WorkingNote> notes,
        int depth,
        bool isLeft)
    {
        double chordPenalty = 0.0;
        for (int i = 0; i < depth; i++)
        {
            ref readonly WorkingNote current = ref notes[i];
            if (!current.IsChord)
            {
                continue;
            }

            byte fi = fingering[i];
            if (fi is < 1 or > 5)
            {
                chordPenalty += 1.0e6;
                continue;
            }

            for (int p = 0; p < i; p++)
            {
                ref readonly WorkingNote prior = ref notes[p];
                if (!prior.IsChord || prior.ChordId != current.ChordId)
                {
                    continue;
                }

                byte pf = fingering[p];
                if (pf is < 1 or > 5)
                {
                    continue;
                }

                if (fi == pf && current.MidiPitch != prior.MidiPitch)
                {
                    chordPenalty += 1.0e6;
                    continue;
                }

                if (!isLeft)
                {
                    if ((current.MidiPitch > prior.MidiPitch && fi <= pf)
                        || (current.MidiPitch < prior.MidiPitch && fi >= pf))
                    {
                        chordPenalty += 2.0e5;
                    }
                }
                else
                {
                    if ((current.MidiPitch > prior.MidiPitch && fi >= pf)
                        || (current.MidiPitch < prior.MidiPitch && fi <= pf))
                    {
                        chordPenalty += 2.0e5;
                    }
                }
            }
        }

        Span<double> fingerPos = stackalloc double[6];
        _fingerPositions.AsSpan().CopyTo(fingerPos);
        SetFingersPositions(fingering, notes, 0, fingerPos, forceRelaxed: false);

        double vmean = 0.0;
        for (int i = 1; i < depth; i++)
        {
            ref readonly WorkingNote na = ref notes[i - 1];
            ref readonly WorkingNote nb = ref notes[i];
            byte fb = fingering[i];
            double dx = Math.Abs(nb.X - fingerPos[fb]);
            double dt = Math.Abs(nb.Time - na.Time) + 0.1;
            double v = dx / dt;

            double weight = FingerWeights[fb];
            if (nb.IsBlack)
            {
                v /= weight * BlackKeyFactors[fb];
            }
            else
            {
                v /= weight;
            }

            vmean += v;
            SetFingersPositions(fingering, notes, i, fingerPos, forceRelaxed: false);
        }

        return (vmean / (depth - 1)) + chordPenalty;
    }

    private void SetFingersPositions(
        ReadOnlySpan<byte> fings,
        ReadOnlySpan<WorkingNote> notes,
        int index,
        Span<double> fingerPositions,
        bool forceRelaxed)
    {
        byte fi = fings[index];
        if (fi is < 1 or > 5)
        {
            return;
        }

        double noteX = notes[index].X;
        double ifx = _fingerRestCm[fi];

        if (forceRelaxed || !PreservePostureMemory)
        {
            for (int j = 1; j <= 5; j++)
            {
                fingerPositions[j] = (_fingerRestCm[j] - ifx) + noteX;
            }
            fingerPositions[fi] = noteX;
            return;
        }

        Span<double> targets = stackalloc double[6];
        for (int j = 1; j <= 5; j++)
        {
            targets[j] = (_fingerRestCm[j] - ifx) + noteX;
        }

        for (int j = 1; j <= 5; j++)
        {
            if (j == fi)
            {
                fingerPositions[j] = noteX;
            }
            else
            {
                fingerPositions[j] = (RelocationAlpha * fingerPositions[j]) + ((1.0 - RelocationAlpha) * targets[j]);
            }
        }

        ApplyPositionConstraints(fingerPositions, fi, noteX, targets);
    }

    private void ApplyPositionConstraints(
        Span<double> fingerPositions,
        byte activeFinger,
        double noteX,
        ReadOnlySpan<double> targets)
    {
        for (int j = 1; j <= 5; j++)
        {
            if (j == activeFinger)
            {
                continue;
            }

            double lag = fingerPositions[j] - targets[j];
            if (lag > MaxFollowLagCm)
            {
                fingerPositions[j] = targets[j] + MaxFollowLagCm;
            }
            else if (lag < -MaxFollowLagCm)
            {
                fingerPositions[j] = targets[j] - MaxFollowLagCm;
            }
        }

        for (int j = 2; j <= 5; j++)
        {
            double minAllowed = fingerPositions[j - 1] + MinFingerGapCm;
            if (fingerPositions[j] < minAllowed)
            {
                fingerPositions[j] = minAllowed;
            }
        }

        double span = fingerPositions[5] - fingerPositions[1];
        if (span > MaxSpanCm)
        {
            double limit = MaxSpanCm / 2.0;
            for (int j = 1; j <= 5; j++)
            {
                if (j == activeFinger)
                {
                    continue;
                }

                double off = fingerPositions[j] - noteX;
                if (off > limit)
                {
                    fingerPositions[j] = noteX + limit;
                }
                else if (off < -limit)
                {
                    fingerPositions[j] = noteX - limit;
                }
            }
        }

        fingerPositions[activeFinger] = noteX;
    }

    internal static bool ShouldSkip(
        byte fa,
        byte fb,
        in WorkingNote na,
        in WorkingNote nb,
        double hf,
        bool isLeft,
        bool useUpstreamChordStretchQuirk)
    {
        double xba = nb.X - na.X;

        if (!na.IsChord && !nb.IsChord)
        {
            if (fa == fb && xba != 0.0 && na.Duration < 4.0)
            {
                return true;
            }

            if (fa > 1)
            {
                if (fb > 1 && (fb - fa) * xba < 0.0)
                {
                    return true;
                }
                if (fb == 1 && nb.IsBlack && xba > 0.0)
                {
                    return true;
                }
            }
            else if (na.IsBlack && xba < 0.0 && fb > 1 && na.Duration < 2.0)
            {
                return true;
            }
        }
        else if (na.IsChord && nb.IsChord && na.ChordId == nb.ChordId)
        {
            if (fa == fb)
            {
                return true;
            }
            if (fa < fb && isLeft)
            {
                return true;
            }
            if (fa > fb && !isLeft)
            {
                return true;
            }

            double axba = useUpstreamChordStretchQuirk
                ? Math.Abs(xba) * hf / 0.8
                : Math.Abs(xba) * 0.8 / hf;

            int minF = fa < fb ? fa : fb;
            int maxF = fa < fb ? fb : fa;
            double threshold = GetChordStretchThresholdCm(minF, maxF);
            if (threshold > 0.0 && axba > threshold)
            {
                return true;
            }
        }

        return false;
    }

    private static double GetChordStretchThresholdCm(int minFinger, int maxFinger)
        => (minFinger, maxFinger) switch
        {
            (3, 4) => 5.0,
            (4, 5) => 5.0,
            (2, 3) => 6.0,
            (2, 4) => 7.0,
            (3, 5) => 8.0,
            (2, 5) => 11.0,
            (1, 2) => 12.0,
            (1, 3) => 14.0,
            (1, 4) => 16.0,
            _ => 0.0
        };

    private static byte EnforceChordGroupConsistency(WorkingNote[] work, int index, byte finger, bool isLeft, bool chordsContiguous)
    {
        if (finger is < 1 or > 5 || !work[index].IsChord)
        {
            return finger;
        }

        const int StackPeerCapacity = 16;
        Span<int> peerPitches = stackalloc int[StackPeerCapacity];
        Span<byte> peerFingers = stackalloc byte[StackPeerCapacity];
        List<(int Pitch, byte Finger)>? overflowPeers = null;

        int chordId = work[index].ChordId;
        int notePitch = work[index].MidiPitch;
        int usedMask = 0;
        int peerCount = 0;

        if (chordsContiguous)
        {
            for (int p = index - 1; p >= 0; p--)
            {
                ref readonly WorkingNote prev = ref work[p];
                if (!prev.IsChord || prev.ChordId != chordId)
                {
                    break;
                }

                byte pf = prev.AssignedFinger;
                if (pf is < 1 or > 5)
                {
                    continue;
                }

                usedMask |= 1 << pf;
                if (peerCount < StackPeerCapacity)
                {
                    peerPitches[peerCount] = prev.MidiPitch;
                    peerFingers[peerCount] = pf;
                    peerCount++;
                }
                else
                {
                    (overflowPeers ??= []).Add((prev.MidiPitch, pf));
                }
            }
        }
        else
        {
            for (int p = 0; p < index; p++)
            {
                ref readonly WorkingNote prev = ref work[p];
                if (!prev.IsChord || prev.ChordId != chordId)
                {
                    continue;
                }

                byte pf = prev.AssignedFinger;
                if (pf is < 1 or > 5)
                {
                    continue;
                }

                usedMask |= 1 << pf;
                if (peerCount < StackPeerCapacity)
                {
                    peerPitches[peerCount] = prev.MidiPitch;
                    peerFingers[peerCount] = pf;
                    peerCount++;
                }
                else
                {
                    (overflowPeers ??= []).Add((prev.MidiPitch, pf));
                }
            }
        }

        if (peerCount == 0)
        {
            return finger;
        }

        bool anyUnused = (usedMask & 0b111110) != 0b111110;
        if (!anyUnused)
        {
            return finger;
        }

        int bestPenalty = int.MaxValue;
        int bestDist = int.MaxValue;
        byte bestCand = finger;

        for (byte cand = 1; cand <= 5; cand++)
        {
            if ((usedMask & (1 << cand)) != 0)
            {
                continue;
            }

            int penalty = 0;
            for (int k = 0; k < peerCount; k++)
            {
                penalty += ComputeChordOrderPenalty(notePitch, cand, peerPitches[k], peerFingers[k], isLeft);
            }

            if (overflowPeers is not null)
            {
                for (int k = 0; k < overflowPeers.Count; k++)
                {
                    (int pp, byte pf) = overflowPeers[k];
                    penalty += ComputeChordOrderPenalty(notePitch, cand, pp, pf, isLeft);
                }
            }

            int dist = Math.Abs(cand - finger);
            if (penalty < bestPenalty
                || (penalty == bestPenalty && dist < bestDist)
                || (penalty == bestPenalty && dist == bestDist && cand < bestCand))
            {
                bestPenalty = penalty;
                bestDist = dist;
                bestCand = cand;
            }
        }

        return bestCand;
    }

    private static int ComputeChordOrderPenalty(int notePitch, byte cand, int peerPitch, byte peerFinger, bool isLeft)
    {
        if (!isLeft)
        {
            if (notePitch > peerPitch && cand <= peerFinger)
            {
                return 100 + (peerFinger - cand);
            }
            if (notePitch < peerPitch && cand >= peerFinger)
            {
                return 100 + (cand - peerFinger);
            }
        }
        else
        {
            if (notePitch > peerPitch && cand >= peerFinger)
            {
                return 100 + (cand - peerFinger);
            }
            if (notePitch < peerPitch && cand <= peerFinger)
            {
                return 100 + (peerFinger - cand);
            }
        }

        return 0;
    }

    internal struct WorkingNote
    {
        public int SourceNoteIndex;
        public int MidiPitch;
        public double X;
        public bool IsBlack;
        public double Time;
        public double Duration;
        public int BarNumber;
        public bool IsChord;
        public int ChordId;
        public int ChordMemberIndex;
        public int NotesInChord;
        public byte AnchoredFinger;
        public byte AssignedFinger;
        public double Cost;
    }
}
