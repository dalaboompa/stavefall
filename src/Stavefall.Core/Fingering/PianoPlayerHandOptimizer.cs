using System.Buffers;
using Stavefall.Core.Models;

namespace Stavefall.Core.Fingering;

/// <summary>Immutable note event supplied to <see cref="PianoPlayerHandOptimizer"/>.</summary>
public readonly record struct PianoPlayerNoteInput(
    int SourceNoteIndex, int MidiPitch, double KeyPositionCm, bool IsBlackKey,
    double TimeBeats, double DurationBeats, int BarNumber,
    bool IsChord, int ChordId, int ChordMemberIndex, int NotesInChord, byte AnchoredFinger);

/// <summary>Optimization output produced by <see cref="PianoPlayerHandOptimizer"/> for one input note.</summary>
public readonly record struct PianoPlayerNoteOutput(int SourceNoteIndex, byte Finger, double Cost, bool IsAnchored);

/// <summary>
/// Single-hand dynamic finger-velocity optimizer faithfully ported from <c>marcomusy/pianoplayer</c> v3.0.2 (<c>pianoplayer/hand.py</c>).
/// Uses exact 5-state Viterbi DP with sliding-window edge caching when posture memory is disabled, and incremental
/// branch-and-bound DFS when posture memory or non-contiguous chords are active.
/// </summary>
public sealed class PianoPlayerHandOptimizer
{
    private const int WindowLength = 9, MinWindowDepth = 3, CancellationPollMask = 0x3FF;
    private const double AutoDepthTimeHorizonBeats = 3.5, SentinelVelocity = 1.0e10, InfCost = 1.0e30, RelocationAlphaDefault = 0.3, BaseMaxFollowLagCm = 2.5, BaseMinFingerGapCm = 0.15;
    private static readonly double[] BaseFingerRestCm = [0.0, -7.0, -2.8, 0.0, 2.8, 5.6], FingerWeights = [0.0, 1.1, 1.0, 1.1, 0.9, 0.8], BlackDenoms = [0.0, 1.1 * 0.3, 1.0, 1.1 * 1.1, 0.9 * 0.8, 0.8 * 0.7];

    private readonly HandAssignment _hand;
    private readonly HandSize _handSize;
    private readonly double _sizeFactor, _relocationAlpha = RelocationAlphaDefault, _maxSpanCm, _maxFollowLagCm, _minFingerGapCm;
    private readonly int _depth;
    private readonly bool _isAutoDepth, _preservePostureMemory, _useUpstreamChordStretchQuirk;
    private readonly double[] _fingerRestCm = new double[6], _fingerPositions = new double[6];
    private bool _hasPositionState;
    private int _searchEvalCounter;

    /// <summary>Initializes a new single-hand optimizer.</summary>
    public PianoPlayerHandOptimizer(
        HandAssignment hand, HandSize handSize = HandSize.M, int depth = AutoFingeringOptions.DefaultDepth,
        bool preservePostureMemory = false, bool useUpstreamChordStretchQuirk = false)
    {
        if (hand is not (HandAssignment.Right or HandAssignment.Left))
        {
            throw new ArgumentOutOfRangeException(nameof(hand), hand, "Hand must be Right or Left.");
        }
        _hand = hand;
        _handSize = Enum.IsDefined(handSize) ? handSize : HandSize.M;
        _sizeFactor = HandSizeMetadata.GetSizeFactor(_handSize);
        _isAutoDepth = depth <= 0;
        _depth = _isAutoDepth ? WindowLength : Math.Clamp(depth, AutoFingeringOptions.MinManualDepth, AutoFingeringOptions.MaxManualDepth);
        (_preservePostureMemory, _useUpstreamChordStretchQuirk) = (preservePostureMemory, useUpstreamChordStretchQuirk);
        (_maxSpanCm, _maxFollowLagCm, _minFingerGapCm) = (HandSizeMetadata.BaseMaxSpanCm * _sizeFactor, BaseMaxFollowLagCm * _sizeFactor, BaseMinFingerGapCm * _sizeFactor);
        for (int f = 1; f <= 5; f++)
        {
            _fingerRestCm[f] = BaseFingerRestCm[f] * _sizeFactor;
        }
        Array.Copy(_fingerRestCm, _fingerPositions, 6);
    }

    /// <summary>Gets which hand this optimizer models (<see cref="HandAssignment.Right"/> or <see cref="HandAssignment.Left"/>).</summary>
    public HandAssignment Hand => _hand;
    /// <summary>Gets the configured <see cref="HandSize"/> preset.</summary>
    public HandSize HandSize => _handSize;
    /// <summary>Gets the linear scaling factor corresponding to <see cref="HandSize"/>.</summary>
    public double SizeFactor => _sizeFactor;
    /// <summary>Gets the configured lookahead depth (<c>9</c> when <see cref="IsAutoDepth"/> is <see langword="true"/>, otherwise <c>5..9</c>).</summary>
    public int Depth => _depth;
    /// <summary>Gets a value indicating whether lookahead depth is dynamically chosen from note timing and chord size.</summary>
    public bool IsAutoDepth => _isAutoDepth;
    /// <summary>Gets a value indicating whether finger posture memory blending is enabled.</summary>
    public bool PreservePostureMemory => _preservePostureMemory;
    /// <summary>Gets the posture-memory blend weight (<c>0.3</c> default, matching upstream <c>relocation_alpha</c>).</summary>
    public double RelocationAlpha => _relocationAlpha;
    /// <summary>Gets a value indicating whether upstream's inverted chord-stretch scaling (<c>|dx| * hf / 0.8</c>) is enabled.</summary>
    public bool UseUpstreamChordStretchQuirk => _useUpstreamChordStretchQuirk;
    /// <summary>Gets the maximum allowed thumb-to-pinky span in centimeters when posture memory is active.</summary>
    public double MaxSpanCm => _maxSpanCm;
    /// <summary>Gets the maximum follow lag in centimeters when posture memory is active.</summary>
    public double MaxFollowLagCm => _maxFollowLagCm;
    /// <summary>Gets the minimum inter-finger separation gap in centimeters when posture memory is active.</summary>
    public double MinFingerGapCm => _minFingerGapCm;

    /// <summary>Generates fingering assignments for <paramref name="notes"/> within the optional inclusive bar bounds.</summary>
    public PianoPlayerNoteOutput[] Generate(
        ReadOnlySpan<PianoPlayerNoteInput> notes, int? startBar = null, int? endBar = null,
        Action<int, int, int>? progressCallback = null, CancellationToken cancellationToken = default)
    {
        int nTotal = notes.Length;
        if (nTotal == 0)
        {
            return [];
        }
        bool isLeft = _hand == HandAssignment.Left, chordsContiguous = true, hasSeenChord = false, prevIsChord = false;
        int effectiveTotal = 0, prevChordId = 0, maxChordId = 0;
        WorkingNote[] work = ArrayPool<WorkingNote>.Shared.Rent(nTotal);
        try
        {
            for (int i = 0; i < nTotal; i++)
            {
                PianoPlayerNoteInput s = notes[i];
                if (s.IsChord)
                {
                    if (!hasSeenChord)
                    {
                        (hasSeenChord, maxChordId) = (true, s.ChordId);
                    }
                    else if (prevIsChord && s.ChordId == prevChordId)
                    {
                        chordsContiguous &= s.MidiPitch > work[i - 1].MidiPitch;
                    }
                    else if (s.ChordId > maxChordId)
                    {
                        maxChordId = s.ChordId;
                    }
                    else
                    {
                        chordsContiguous = false;
                    }
                    prevChordId = s.ChordId;
                }
                prevIsChord = s.IsChord;
                work[i] = new WorkingNote(s.SourceNoteIndex, s.MidiPitch, isLeft ? -s.KeyPositionCm : s.KeyPositionCm, s.IsBlackKey, s.TimeBeats, s.DurationBeats, s.BarNumber, s.IsChord, s.ChordId, s.ChordMemberIndex, s.NotesInChord, s.AnchoredFinger is >= 1 and <= 5 ? s.AnchoredFinger : (byte)0);
                if (IsInBarRange(s.BarNumber, startBar, endBar))
                {
                    effectiveTotal++;
                }
            }

            Array.Copy(_fingerRestCm, _fingerPositions, 6);
            _hasPositionState = false;
            _searchEvalCounter = 0;
            bool canUseViterbi = !_preservePostureMemory && chordsContiguous, currentAutoDepth = _isAutoDepth;
            int currentDepth = Math.Clamp(_depth, MinWindowDepth, WindowLength), outLen = 0, processedCount = 0;
            bool isShortManualDepth = !_isAutoDepth && currentDepth < WindowLength;
            int tailPopThreshold = isShortManualDepth ? nTotal - currentDepth : nTotal - 10;
            byte startFinger = 0;
            double vel = 0.0;

            Span<byte> outSeq = stackalloc byte[WindowLength];
            Span<WorkingNote> window = stackalloc WorkingNote[WindowLength];
            Span<double> edgeCosts = canUseViterbi ? stackalloc double[8 * 25] : Span<double>.Empty;
            Span<byte> edgeSkips = canUseViterbi ? stackalloc byte[8 * 6] : Span<byte>.Empty;
            Span<int> edgeTags = canUseViterbi ? stackalloc int[8] : Span<int>.Empty;
            if (canUseViterbi)
            {
                edgeTags.Fill(int.MinValue);
            }

            int firstInRangeIdx = -1;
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
                if (firstInRangeIdx < 0)
                {
                    firstInRangeIdx = i;
                    // Seed entry finger & posture from immediately preceding boundary note when optimizing a partial bar range.
                    if (startBar.HasValue && i > 0 && work[i - 1].AnchoredFinger is >= 1 and <= 5)
                    {
                        byte prevFinger = work[i - 1].AnchoredFinger;
                        outSeq[0] = prevFinger;
                        SetFingersPositions(outSeq, work.AsSpan(i - 1, 1), 0, _fingerPositions, forceRelaxed: true);
                        _hasPositionState = true;
                        if (work[i].AnchoredFinger == 0 && (work[i].Time - work[i - 1].Time) <= AutoDepthTimeHorizonBeats)
                        {
                            int entrySliceLen = Math.Min(WindowLength, nTotal - (i - 1));
                            work.AsSpan(i - 1, entrySliceLen).CopyTo(window);
                            if (entrySliceLen < WindowLength)
                            {
                                window[entrySliceLen..].Fill(window[entrySliceLen - 1]);
                            }
                            int entryDepth = currentDepth;
                            _ = OptimizeSequence(window, i - 1, entrySliceLen, prevFinger, currentAutoDepth, ref entryDepth, outSeq, canUseViterbi, edgeCosts, edgeSkips, edgeTags, cancellationToken);
                            if (outSeq[1] is >= 1 and <= 5)
                            {
                                startFinger = outSeq[1];
                            }
                        }
                    }
                }
                processedCount++;
                if (i > nTotal - 11 && currentAutoDepth)
                {
                    (currentAutoDepth, currentDepth) = (false, Math.Clamp(nTotal - i, MinWindowDepth, WindowLength));
                }
                int sliceLen = Math.Min(WindowLength, nTotal - i);
                work.AsSpan(i, sliceLen).CopyTo(window);
                if (sliceLen < WindowLength)
                {
                    window[sliceLen..].Fill(window[sliceLen - 1]);
                }

                byte anchored = work[i].AnchoredFinger, bestFinger;
                if (anchored is >= 1 and <= 5)
                {
                    bestFinger = anchored;
                    vel = OptimizeSequence(window, i, sliceLen, anchored, currentAutoDepth, ref currentDepth, outSeq, canUseViterbi, edgeCosts, edgeSkips, edgeTags, cancellationToken);
                    (outLen, startFinger) = (isShortManualDepth ? currentDepth : WindowLength, outSeq[1]);
                }
                else if (i > tailPopThreshold && outLen > 1 && outSeq[1] is >= 1 and <= 5)
                {
                    bestFinger = outSeq[1];
                    for (int k = 1; k < outLen - 1; k++)
                    {
                        outSeq[k] = outSeq[k + 1];
                    }
                    outLen--;
                    startFinger = outLen > 1 && outSeq[1] is >= 1 and <= 5 ? outSeq[1] : (isShortManualDepth ? (byte)0 : bestFinger);
                    outSeq[0] = bestFinger = EnforceChordGroupConsistency(work, nTotal, i, bestFinger, isLeft, chordsContiguous);
                }
                else
                {
                    vel = OptimizeSequence(window, i, sliceLen, startFinger, currentAutoDepth, ref currentDepth, outSeq, canUseViterbi, edgeCosts, edgeSkips, edgeTags, cancellationToken);
                    outLen = isShortManualDepth ? currentDepth : WindowLength;
                    startFinger = outSeq[1] is >= 1 and <= 5 ? outSeq[1] : outSeq[0];
                    outSeq[0] = bestFinger = EnforceChordGroupConsistency(work, nTotal, i, outSeq[0], isLeft, chordsContiguous);
                }
                (work[i].AssignedFinger, work[i].Cost) = (bestFinger, vel);
                if (_preservePostureMemory || !_hasPositionState)
                {
                    SetFingersPositions(outSeq, window, 0, _fingerPositions, !_hasPositionState);
                    _hasPositionState = true;
                }
                progressCallback?.Invoke(processedCount, effectiveTotal, barNum);
            }

            var results = new PianoPlayerNoteOutput[nTotal];
            for (int i = 0; i < nTotal; i++)
            {
                results[i] = new PianoPlayerNoteOutput(work[i].SourceNoteIndex, work[i].AssignedFinger, work[i].Cost, work[i].AnchoredFinger is >= 1 and <= 5);
            }
            return results;
        }
        finally
        {
            ArrayPool<WorkingNote>.Shared.Return(work, clearArray: false);
        }
    }

    internal static bool IsInBarRange(int barNumber, int? startBar, int? endBar)
        => barNumber <= 0 || ((!startBar.HasValue || barNumber >= startBar.Value) && (!endBar.HasValue || barNumber <= endBar.Value));

    private double OptimizeSequence(
        ReadOnlySpan<WorkingNote> window, int baseIndex, int sliceLen, byte startFinger, bool autoDepth, ref int activeDepth,
        Span<byte> bestFingering, bool canUseViterbi, Span<double> edgeCosts, Span<byte> edgeSkips, Span<int> edgeTags, CancellationToken ct)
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
                for (int d = 4; d <= WindowLength; d++)
                {
                    depth = d;
                    if (window[d - 1].Time - window[0].Time > AutoDepthTimeHorizonBeats)
                    {
                        break;
                    }
                }
            }
            activeDepth = depth;
        }
        bestFingering.Clear();
        bool isLeft = _hand == HandAssignment.Left;
        double minVel = SolveWindow(window, baseIndex, sliceLen, depth, startFinger, isLeft, canUseViterbi, edgeCosts, edgeSkips, edgeTags, bestFingering, ct);
        if (!_useUpstreamChordStretchQuirk && minVel >= SentinelVelocity && window[0].IsChord && startFinger != 0 && window[0].AnchoredFinger == 0)
        {
            minVel = SolveWindow(window, baseIndex, sliceLen, depth, 0, isLeft, canUseViterbi, edgeCosts, edgeSkips, edgeTags, bestFingering, ct);
        }
        if (minVel >= SentinelVelocity)
        {
            FillFallbackFingering(window, startFinger, isLeft, bestFingering);
            minVel = ComputeAverageVelocity(bestFingering, window, depth, isLeft);
        }
        return minVel;
    }

    private double SolveWindow(ReadOnlySpan<WorkingNote> window, int baseIndex, int sliceLen, int depth, byte startFinger, bool isLeft, bool canUseViterbi, Span<double> edgeCosts, Span<byte> edgeSkips, Span<int> edgeTags, Span<byte> bestFingering, CancellationToken ct)
        => canUseViterbi ? SolveViterbi(window, baseIndex, sliceLen, depth, startFinger, isLeft, edgeCosts, edgeSkips, edgeTags, bestFingering) : SolveBranchAndBound(window, depth, startFinger, isLeft, bestFingering, ct);

    private void FillFallbackFingering(ReadOnlySpan<WorkingNote> window, byte startFinger, bool isLeft, Span<byte> bestFingering)
    {
        if (_useUpstreamChordStretchQuirk || !window[0].IsChord)
        {
            bestFingering.Fill(startFinger is >= 1 and <= 5 ? startFinger : (byte)3);
            return;
        }
        int chordId = window[0].ChordId, memberOffset = window[0].ChordMemberIndex, totalMembers = Math.Max(1, window[0].NotesInChord), usedMask = 0;
        int lastInWindow = 0;
        for (int k = 0; k < WindowLength; k++)
        {
            if (window[k].IsChord && window[k].ChordId == chordId)
            {
                lastInWindow = k;
                if (window[k].AnchoredFinger is >= 1 and <= 5)
                {
                    usedMask |= 1 << window[k].AnchoredFinger;
                }
            }
        }
        double firstX = window[0].X, lastX = window[lastInWindow].X, spanX = lastX - firstX;
        int remainingMembers = Math.Max(1, totalMembers - memberOffset);

        for (int k = 0; k < WindowLength; k++)
        {
            if (window[k].IsChord && window[k].ChordId == chordId)
            {
                if (window[k].AnchoredFinger is >= 1 and <= 5)
                {
                    bestFingering[k] = window[k].AnchoredFinger;
                    continue;
                }
                int idxInChord = window[k].ChordMemberIndex;
                byte preferred;
                if (totalMembers == 1)
                {
                    preferred = isLeft ? (byte)5 : (byte)1;
                }
                else if (idxInChord == 0)
                {
                    preferred = isLeft ? (byte)5 : (byte)1;
                }
                else if (idxInChord >= totalMembers - 1)
                {
                    preferred = isLeft ? (byte)1 : (byte)5;
                }
                else
                {
                    double t = Math.Abs(spanX) > 1e-6 && remainingMembers > 1
                        ? Math.Clamp((window[k].X - firstX) / spanX, 0.0, 1.0)
                        : (double)idxInChord / (totalMembers - 1);
                    int mapped = isLeft
                        ? (int)Math.Round(5.0 - (t * 4.0), MidpointRounding.AwayFromZero)
                        : (int)Math.Round(1.0 + (t * 4.0), MidpointRounding.AwayFromZero);
                    preferred = (byte)Math.Clamp(mapped, 1, 5);
                }
                byte chosen = PickNonCollidingChordFinger(preferred, usedMask);
                bestFingering[k] = chosen;
                usedMask |= 1 << chosen;
            }
            else
            {
                bestFingering[k] = k > 0 ? bestFingering[k - 1] : (startFinger is >= 1 and <= 5 ? startFinger : (byte)3);
            }
        }
    }

    private static byte PickNonCollidingChordFinger(byte preferred, int forbiddenMask)
    {
        if ((forbiddenMask & (1 << preferred)) == 0)
        {
            return preferred;
        }
        byte best = preferred;
        int bestDist = int.MaxValue;
        for (byte c = 1; c <= 5; c++)
        {
            int d = Math.Abs(c - preferred);
            if ((forbiddenMask & (1 << c)) == 0 && (d < bestDist || (d == bestDist && c < best)))
            {
                (bestDist, best) = (d, c);
            }
        }
        return best;
    }

    private double SolveViterbi(
        ReadOnlySpan<WorkingNote> window, int baseIndex, int sliceLen, int depth, byte startFinger, bool isLeft,
        Span<double> edgeCosts, Span<byte> edgeSkips, Span<int> edgeTags, Span<byte> bestFingering)
    {
        Span<double> prevCost = stackalloc double[6], currCost = stackalloc double[6];
        Span<uint> prevPath = stackalloc uint[6], currPath = stackalloc uint[6];
        prevCost.Fill(InfCost);
        (byte f0Min, byte f0Max) = startFinger is >= 1 and <= 5 ? (startFinger, startFinger) : ((byte)1, (byte)5);
        for (byte f = f0Min; f <= f0Max; f++)
        {
            (prevCost[f], prevPath[f]) = (0.0, f);
        }

        for (int i = 1; i < depth; i++)
        {
            int tag = i < sliceLen ? (baseIndex + i) : -(baseIndex + sliceLen), slot = tag >= 0 ? (tag & 7) : 7;
            if (edgeTags[slot] != tag)
            {
                edgeTags[slot] = tag;
                FillEdgeTransition(in window[i - 1], in window[i], isLeft, edgeCosts.Slice(slot * 25, 25), edgeSkips.Slice(slot * 6, 6));
            }
            ReadOnlySpan<double> costs = edgeCosts.Slice(slot * 25, 25);
            ReadOnlySpan<byte> skips = edgeSkips.Slice(slot * 6, 6);
            byte fixedFb = window[i].AnchoredFinger is >= 1 and <= 5 ? window[i].AnchoredFinger : (byte)0;
            (byte fbMin, byte fbMax) = fixedFb != 0 ? (fixedFb, fixedFb) : ((byte)1, (byte)5);
            currCost.Fill(InfCost);
            for (byte fa = 1; fa <= 5; fa++)
            {
                double pc = prevCost[fa];
                byte allowed = skips[fa];
                if (pc >= InfCost || allowed == 0)
                {
                    continue;
                }
                int row = (fa - 1) * 5;
                uint prefix = prevPath[fa] << 3;
                for (byte fb = fbMin; fb <= fbMax; fb++)
                {
                    if ((allowed & (1 << fb)) == 0)
                    {
                        continue;
                    }
                    double c = pc + costs[row + (fb - 1)];
                    uint p = prefix | fb;
                    if (c < currCost[fb] || (c == currCost[fb] && p < currPath[fb]))
                    {
                        (currCost[fb], currPath[fb]) = (c, p);
                    }
                }
            }
            // If an explicit user/MusicXML anchor is unreachable under strict ShouldSkip (e.g., deliberate 1->1 substitution), relax the edge with a penalty instead of abandoning the whole window.
            if (fixedFb != 0 && currCost[fixedFb] >= InfCost)
            {
                double dt = Math.Abs(window[i].Time - window[i - 1].Time) + 0.1;
                double anchorDenom = (window[i].IsBlack ? BlackDenoms : FingerWeights)[fixedFb];
                for (byte fa = 1; fa <= 5; fa++)
                {
                    double pc = prevCost[fa];
                    if (pc >= InfCost)
                    {
                        continue;
                    }
                    double c = pc + 1.0e5 + (Math.Abs(window[i].X - ((_fingerRestCm[fixedFb] - _fingerRestCm[fa]) + window[i - 1].X)) / dt) / anchorDenom;
                    uint p = (prevPath[fa] << 3) | fixedFb;
                    if (c < currCost[fixedFb] || (c == currCost[fixedFb] && p < currPath[fixedFb]))
                    {
                        (currCost[fixedFb], currPath[fixedFb]) = (c, p);
                    }
                }
            }
            currCost.CopyTo(prevCost);
            currPath.CopyTo(prevPath);
        }

        double bestVel = SentinelVelocity, denom = depth - 1;
        uint bestPath = uint.MaxValue;
        for (byte f = 1; f <= 5; f++)
        {
            if (prevCost[f] < InfCost && prevCost[f] / denom is double vel && (vel < bestVel || (vel == bestVel && prevPath[f] < bestPath)))
            {
                (bestVel, bestPath) = (vel, prevPath[f]);
            }
        }
        if (bestVel >= SentinelVelocity)
        {
            return SentinelVelocity;
        }
        for (int k = depth - 1; k >= 0; k--, bestPath >>= 3)
        {
            bestFingering[k] = (byte)(bestPath & 7u);
        }
        return bestVel;
    }

    private void FillEdgeTransition(in WorkingNote na, in WorkingNote nb, bool isLeft, Span<double> costMatrix, Span<byte> allowedMasks)
    {
        double dt = Math.Abs(nb.Time - na.Time) + 0.1;
        double[] denoms = nb.IsBlack ? BlackDenoms : FingerWeights, rest = _fingerRestCm;
        for (byte fa = 1; fa <= 5; fa++)
        {
            byte mask = 0;
            int row = (fa - 1) * 5;
            for (byte fb = 1; fb <= 5; fb++)
            {
                if (!ShouldSkip(fa, fb, in na, in nb, _sizeFactor, isLeft, _useUpstreamChordStretchQuirk))
                {
                    mask |= (byte)(1 << fb);
                    costMatrix[row + (fb - 1)] = (Math.Abs(nb.X - ((rest[fb] - rest[fa]) + na.X)) / dt) / denoms[fb];
                }
            }
            allowedMasks[fa] = mask;
        }
    }

    private double SolveBranchAndBound(ReadOnlySpan<WorkingNote> window, int depth, byte startFinger, bool isLeft, Span<byte> bestFingering, CancellationToken ct)
    {
        Span<byte> skipMasks = stackalloc byte[WindowLength * 6], chordAnchor = stackalloc byte[WindowLength], candidate = stackalloc byte[WindowLength];
        Span<double> stepDt = stackalloc double[WindowLength], posStack = stackalloc double[WindowLength * 6];
        for (int i = 1; i < depth; i++)
        {
            stepDt[i] = Math.Abs(window[i].Time - window[i - 1].Time) + 0.1;
            chordAnchor[i] = window[i].AnchoredFinger is >= 1 and <= 5 ? window[i].AnchoredFinger : (byte)0;
            for (byte fa = 1; fa <= 5; fa++)
            {
                byte mask = 0;
                for (byte fb = 1; fb <= 5; fb++)
                {
                    if (!ShouldSkip(fa, fb, in window[i - 1], in window[i], _sizeFactor, isLeft, _useUpstreamChordStretchQuirk))
                    {
                        mask |= (byte)(1 << fb);
                    }
                }
                skipMasks[(i * 6) + fa] = mask;
            }
        }
        double minVel = SentinelVelocity, invSteps = 1.0 / (depth - 1);
        (byte f0Min, byte f0Max) = startFinger is >= 1 and <= 5 ? (startFinger, startFinger) : ((byte)1, (byte)5);
        for (byte f0 = f0Min; f0 <= f0Max; f0++)
        {
            candidate[0] = f0;
            _fingerPositions.AsSpan().CopyTo(posStack[..6]);
            SetFingersPositions(candidate, window, 0, posStack[..6], false);
            BacktrackBounded(1, depth, 0.0, 0.0, invSteps, isLeft, window, skipMasks, stepDt, chordAnchor, posStack, candidate, bestFingering, ref minVel, ct);
        }
        return minVel;
    }

    private void BacktrackBounded(
        int level, int depth, double vSum, double chordPenalty, double invSteps, bool isLeft,
        ReadOnlySpan<WorkingNote> window, ReadOnlySpan<byte> skipMasks, ReadOnlySpan<double> stepDt, ReadOnlySpan<byte> chordAnchor,
        Span<double> posStack, Span<byte> candidate, Span<byte> bestFingering, ref double minVel, CancellationToken ct)
    {
        if ((++_searchEvalCounter & CancellationPollMask) == 0)
        {
            ct.ThrowIfCancellationRequested();
        }
        if (level == depth)
        {
            double vel = (vSum / (depth - 1)) + chordPenalty;
            if (vel < minVel)
            {
                candidate[..depth].CopyTo(bestFingering);
                minVel = vel;
            }
            return;
        }
        byte allowed = skipMasks[(level * 6) + candidate[level - 1]];
        byte fixedFb = chordAnchor[level];
        bool relaxedAnchor = fixedFb != 0 && (allowed & (1 << fixedFb)) == 0;
        if (allowed == 0 && !relaxedAnchor)
        {
            return;
        }
        (byte fbMin, byte fbMax) = fixedFb != 0 ? (fixedFb, fixedFb) : ((byte)1, (byte)5);
        ref readonly WorkingNote nb = ref window[level];
        double dt = stepDt[level];
        double[] denoms = nb.IsBlack ? BlackDenoms : FingerWeights;
        ReadOnlySpan<double> prevPos = posStack.Slice((level - 1) * 6, 6);
        Span<double> currPos = posStack.Slice(level * 6, 6);
        for (byte fb = fbMin; fb <= fbMax; fb++)
        {
            bool isRelaxed = relaxedAnchor && fb == fixedFb;
            if (!isRelaxed && (allowed & (1 << fb)) == 0)
            {
                continue;
            }
            double nextSum = vSum + (Math.Abs(nb.X - prevPos[fb]) / dt) / denoms[fb];
            double nextPenalty = (nb.IsChord ? chordPenalty + ComputeIncrementalChordPenalty(level, fb, in nb, window, candidate, isLeft) : chordPenalty) + (isRelaxed ? 1.0e5 : 0.0);
            if ((nextSum * invSteps) + nextPenalty > minVel + 1e-12)
            {
                continue;
            }
            candidate[level] = fb;
            if (level + 1 < depth)
            {
                prevPos.CopyTo(currPos);
                SetFingersPositions(candidate, window, level, currPos, false);
            }
            BacktrackBounded(level + 1, depth, nextSum, nextPenalty, invSteps, isLeft, window, skipMasks, stepDt, chordAnchor, posStack, candidate, bestFingering, ref minVel, ct);
        }
    }

    private static double ComputeIncrementalChordPenalty(int level, byte fi, in WorkingNote current, ReadOnlySpan<WorkingNote> notes, ReadOnlySpan<byte> fingering, bool isLeft)
    {
        double penalty = 0.0;
        for (int p = 0; p < level; p++)
        {
            ref readonly WorkingNote prior = ref notes[p];
            byte pf = fingering[p];
            if (prior.IsChord && prior.ChordId == current.ChordId && pf is >= 1 and <= 5)
            {
                penalty += fi == pf && current.MidiPitch != prior.MidiPitch ? 1.0e6 : ComputeChordOrderPenalty(current.MidiPitch, fi, prior.MidiPitch, pf, isLeft) > 0 ? 2.0e5 : 0.0;
            }
        }
        return penalty;
    }

    private double ComputeAverageVelocity(ReadOnlySpan<byte> fingering, ReadOnlySpan<WorkingNote> notes, int depth, bool isLeft)
    {
        double chordPenalty = 0.0, vmean = 0.0;
        for (int i = 0; i < depth; i++)
        {
            if (notes[i].IsChord)
            {
                chordPenalty += fingering[i] is < 1 or > 5 ? 1.0e6 : ComputeIncrementalChordPenalty(i, fingering[i], in notes[i], notes, fingering, isLeft);
            }
        }
        Span<double> pos = stackalloc double[6];
        _fingerPositions.AsSpan().CopyTo(pos);
        SetFingersPositions(fingering, notes, 0, pos, false);
        for (int i = 1; i < depth; i++)
        {
            ref readonly WorkingNote nb = ref notes[i];
            vmean += (Math.Abs(nb.X - pos[fingering[i]]) / (Math.Abs(nb.Time - notes[i - 1].Time) + 0.1)) / (nb.IsBlack ? BlackDenoms : FingerWeights)[fingering[i]];
            SetFingersPositions(fingering, notes, i, pos, false);
        }
        return (vmean / (depth - 1)) + chordPenalty;
    }

    private void SetFingersPositions(ReadOnlySpan<byte> fings, ReadOnlySpan<WorkingNote> notes, int index, Span<double> pos, bool forceRelaxed)
    {
        byte fi = fings[index];
        if (fi is < 1 or > 5)
        {
            return;
        }
        double noteX = notes[index].X, ifx = _fingerRestCm[fi];
        if (forceRelaxed || !_preservePostureMemory)
        {
            for (int j = 1; j <= 5; j++)
            {
                pos[j] = (_fingerRestCm[j] - ifx) + noteX;
            }
            pos[fi] = noteX;
            return;
        }
        for (int j = 1; j <= 5; j++)
        {
            double target = (_fingerRestCm[j] - ifx) + noteX;
            pos[j] = j == fi ? noteX : target + Math.Clamp((RelocationAlphaDefault * pos[j]) + ((1.0 - RelocationAlphaDefault) * target) - target, -_maxFollowLagCm, _maxFollowLagCm);
        }
        pos[fi] = noteX;
        // Sweep outward from anchored finger fi so finger order stays strictly monotonic without moving pos[fi].
        for (int j = fi - 1; j >= 1; j--)
        {
            pos[j] = Math.Min(pos[j], pos[j + 1] - _minFingerGapCm);
        }
        for (int j = fi + 1; j <= 5; j++)
        {
            pos[j] = Math.Max(pos[j], pos[j - 1] + _minFingerGapCm);
        }
        double totalSpan = pos[5] - pos[1];
        if (totalSpan > _maxSpanCm && totalSpan > 1e-9)
        {
            // Scale excess span proportionally about pos[fi] so monotonicity and outer finger spread remain intact.
            double scale = _maxSpanCm / totalSpan;
            for (int j = 1; j <= 5; j++)
            {
                if (j != fi)
                {
                    pos[j] = noteX + ((pos[j] - noteX) * scale);
                }
            }
            for (int j = fi - 1; j >= 1; j--)
            {
                pos[j] = Math.Min(pos[j], pos[j + 1] - _minFingerGapCm);
            }
            for (int j = fi + 1; j <= 5; j++)
            {
                pos[j] = Math.Max(pos[j], pos[j - 1] + _minFingerGapCm);
            }
        }
        pos[fi] = noteX;
    }

    internal static bool ShouldSkip(byte fa, byte fb, in WorkingNote na, in WorkingNote nb, double hf, bool isLeft, bool useUpstreamChordStretchQuirk)
    {
        double xba = nb.X - na.X;
        if (!na.IsChord && !nb.IsChord)
        {
            return (fa == fb && xba != 0.0 && na.Duration < 4.0)
                || (fa > 1 ? (fb > 1 && (fb - fa) * xba < 0.0) || (fb == 1 && nb.IsBlack && xba > 0.0) : na.IsBlack && xba < 0.0 && fb > 1 && na.Duration < 2.0);
        }
        if (na.IsChord && nb.IsChord && na.ChordId == nb.ChordId)
        {
            if (fa == fb || (isLeft ? fa < fb : fa > fb))
            {
                return true;
            }
            double axba = useUpstreamChordStretchQuirk ? Math.Abs(xba) * hf / 0.8 : Math.Abs(xba) * 0.8 / hf;
            double threshold = (fa < fb ? (fa, fb) : (fb, fa)) switch
            {
                (3, 4) or (4, 5) => 5.0,
                (2, 3) => 6.0,
                (2, 4) => 7.0,
                (3, 5) => 8.0,
                (2, 5) => 11.0,
                (1, 2) => 12.0,
                (1, 3) => 14.0,
                (1, 4) => 16.0,
                (1, 5) when !useUpstreamChordStretchQuirk => 17.5,
                _ => 0.0
            };
            return threshold > 0.0 && axba > threshold;
        }
        return false;
    }

    private static byte EnforceChordGroupConsistency(WorkingNote[] work, int count, int index, byte finger, bool isLeft, bool chordsContiguous)
    {
        if (finger is < 1 or > 5 || !work[index].IsChord)
        {
            return finger;
        }
        Span<int> peerPitches = stackalloc int[16];
        Span<byte> peerFingers = stackalloc byte[16];
        List<(int Pitch, byte Finger)>? overflow = null;
        int chordId = work[index].ChordId, notePitch = work[index].MidiPitch, usedMask = 0, reservedAhead = 0, peerCount = 0;
        for (int p = chordsContiguous ? index - 1 : 0; chordsContiguous ? p >= 0 : p < index; p += chordsContiguous ? -1 : 1)
        {
            ref readonly WorkingNote prev = ref work[p];
            if (!prev.IsChord || prev.ChordId != chordId)
            {
                if (chordsContiguous)
                {
                    break;
                }
                continue;
            }
            if (prev.AssignedFinger is >= 1 and <= 5)
            {
                usedMask |= 1 << prev.AssignedFinger;
                if (peerCount < 16)
                {
                    (peerPitches[peerCount], peerFingers[peerCount++]) = (prev.MidiPitch, prev.AssignedFinger);
                }
                else
                {
                    (overflow ??= []).Add((prev.MidiPitch, prev.AssignedFinger));
                }
            }
        }
        for (int f = index + 1; f < count; f++)
        {
            ref readonly WorkingNote next = ref work[f];
            if (!next.IsChord || next.ChordId != chordId)
            {
                if (chordsContiguous)
                {
                    break;
                }
                continue;
            }
            if (next.AnchoredFinger is >= 1 and <= 5)
            {
                reservedAhead |= 1 << next.AnchoredFinger;
            }
        }
        int forbidden = usedMask | reservedAhead;
        if ((peerCount == 0 && (reservedAhead & (1 << finger)) == 0) || (forbidden & 0b111110) == 0b111110)
        {
            return finger;
        }
        int bestPen = int.MaxValue, bestDist = int.MaxValue;
        byte bestCand = finger;
        for (byte cand = 1; cand <= 5; cand++)
        {
            if ((forbidden & (1 << cand)) != 0)
            {
                continue;
            }
            int pen = 0, dist = Math.Abs(cand - finger);
            for (int k = 0; k < peerCount; k++)
            {
                pen += ComputeChordOrderPenalty(notePitch, cand, peerPitches[k], peerFingers[k], isLeft);
            }
            if (overflow is not null)
            {
                for (int k = 0; k < overflow.Count; k++)
                {
                    pen += ComputeChordOrderPenalty(notePitch, cand, overflow[k].Pitch, overflow[k].Finger, isLeft);
                }
            }
            if (pen < bestPen || (pen == bestPen && (dist < bestDist || (dist == bestDist && cand < bestCand))))
            {
                (bestPen, bestDist, bestCand) = (pen, dist, cand);
            }
        }
        return bestCand;
    }

    private static int ComputeChordOrderPenalty(int notePitch, byte cand, int peerPitch, byte peerFinger, bool isLeft)
    {
        int pitchDiff = notePitch - peerPitch, signedDiff = isLeft ? (peerFinger - cand) : (cand - peerFinger);
        return pitchDiff != 0 && ((pitchDiff > 0 && signedDiff <= 0) || (pitchDiff < 0 && signedDiff >= 0)) ? 100 + Math.Abs(signedDiff) : 0;
    }

    internal struct WorkingNote(int sourceNoteIndex, int midiPitch, double x, bool isBlack, double time, double duration, int barNumber, bool isChord, int chordId, int chordMemberIndex, int notesInChord, byte anchoredFinger)
    {
        public int SourceNoteIndex = sourceNoteIndex, MidiPitch = midiPitch, BarNumber = barNumber, ChordId = chordId, ChordMemberIndex = chordMemberIndex, NotesInChord = notesInChord;
        public double X = x, Time = time, Duration = duration, Cost;
        public bool IsBlack = isBlack, IsChord = isChord;
        public byte AnchoredFinger = anchoredFinger, AssignedFinger = anchoredFinger;
    }
}
