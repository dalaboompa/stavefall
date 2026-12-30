using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Stavefall.Core.Models;

namespace Stavefall.Core.Notation;

/// <summary>Quantizes a <see cref="SongModel"/> into a grand-staff <see cref="QuantizedScore"/>.</summary>
public static class SheetMusicQuantizer
{
    private const int MaxFallbackBarCount = 100_000, MaxSlotsPerMeasure = 256, FlatFingeringThreshold = 131_072;
    private static readonly int[] NaturalPitchClasses = [0, 2, 4, 5, 7, 9, 11], SharpOrderLetters = [3, 0, 4, 1, 5, 2, 6], FlatOrderLetters = [6, 2, 5, 1, 4, 0, 3], NaturalLetterForPitchClass = [0, -1, 1, -1, 2, 3, -1, 4, -1, 5, -1, 6];
    private static readonly sbyte[] KeyAltsLut = BuildKeyAltsLut();
    private static readonly PitchSpelling[] SpellingLut = BuildSpellingLut(), MinorSpellingLut = BuildMinorSpellingLut();

    /// <summary>Quantizes <paramref name="song"/> using each note's <see cref="SongNote.DefaultHand"/>.</summary>
    public static QuantizedScore Quantize(SongModel song, QuantizationGrid grid = QuantizationGrid.Sixteenth, IReadOnlyDictionary<int, byte>? noteFingeringsOverride = null)
        => SongTimelineBuilder.WithDefaultHands(song, (grid, noteFingeringsOverride), static (s, h, st) => QuantizeFromSpan(s, h, st.grid, st.noteFingeringsOverride));

    /// <summary>Quantizes <paramref name="song"/> using an explicit per-note <paramref name="noteHands"/> list.</summary>
    public static QuantizedScore Quantize(SongModel song, IReadOnlyList<HandAssignment> noteHands, QuantizationGrid grid = QuantizationGrid.Sixteenth, IReadOnlyDictionary<int, byte>? noteFingeringsOverride = null)
        => SongTimelineBuilder.WithHandsList(song, noteHands, (grid, noteFingeringsOverride), static (s, h, st) => QuantizeFromSpan(s, h, st.grid, st.noteFingeringsOverride));

    /// <summary>Quantizes <paramref name="song"/> from a <see cref="ReadOnlySpan{T}"/> of hand assignments.</summary>
    public static QuantizedScore QuantizeFromSpan(SongModel song, ReadOnlySpan<HandAssignment> noteHands, QuantizationGrid grid = QuantizationGrid.Sixteenth, IReadOnlyDictionary<int, byte>? noteFingeringsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        if (!Enum.IsDefined(grid))
        {
            throw new ArgumentOutOfRangeException(nameof(grid));
        }
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (noteHands.Length != notes.Length)
        {
            throw new ArgumentException($"Expected {notes.Length} hand assignments to match song notes, got {noteHands.Length}.", nameof(noteHands));
        }
        ReadOnlySpan<BarMarker> bars = ResolveBars(song, out BarMarker[]? rentedBars);
        if (bars.Length == 0)
        {
            return new QuantizedScore(song.Id, song.Title, grid, song.DurationMs, Array.Empty<QuantizedMeasure>(), 0);
        }

        int measureCount = bars.Length;
        double baseTps = Math.Max(1.0, Math.Max(1, song.Ppqn) * 4.0 / (int)grid);
        IReadOnlyDictionary<int, byte>? effFingerings = noteFingeringsOverride ?? song.NoteFingerings;

        int[] intPool = ArrayPool<int>.Shared.Rent(measureCount * 6);
        double[] mTps = ArrayPool<double>.Shared.Rent(measureCount);
        TaggedPlacement[] temp = ArrayPool<TaggedPlacement>.Shared.Rent(Math.Max(1, notes.Length));
        NotePlacement[]? sorted = null;
        byte[]? flatFing = null;
        QuantizerScratch scratch = QuantizerScratch.Acquire(out bool scratchPooled);
        try
        {
            Span<int> slotsPerM = intPool.AsSpan(0, measureCount), trebleCnt = intPool.AsSpan(measureCount, measureCount), bassCnt = intPool.AsSpan(measureCount * 2, measureCount);
            Span<int> trebleOff = intPool.AsSpan(measureCount * 3, measureCount), bassOff = intPool.AsSpan(measureCount * 4, measureCount), slotScales = intPool.AsSpan(measureCount * 5, measureCount);
            trebleCnt.Clear();
            bassCnt.Clear();
            slotScales.Fill(1);
            scratch.TrebleTieCarry.Clear();
            scratch.BassTieCarry.Clear();

            if (effFingerings is { Count: > 0 } && notes.Length > 0 && notes.Length <= FlatFingeringThreshold)
            {
                flatFing = ArrayPool<byte>.Shared.Rent(notes.Length);
                flatFing.AsSpan(0, notes.Length).Clear();
                foreach (KeyValuePair<int, byte> kvp in effFingerings)
                {
                    if ((uint)kvp.Key < (uint)notes.Length && kvp.Value is >= 1 and <= 5)
                    {
                        flatFing[kvp.Key] = kvp.Value;
                    }
                }
            }

            Dictionary<(int MeasureIdx, bool IsBass, int BeatIdx), byte>? tripletBeats = DetectTripletBeats(bars, notes, noteHands, song.Ppqn, grid, baseTps, slotScales);

            for (int m = 0; m < measureCount; m++)
            {
                int raw = RoundClampedSlots(bars[m].LengthTicks / baseTps);
                int scale = slotScales[m];
                if (scale == 3 && raw * 3 <= MaxSlotsPerMeasure)
                {
                    slotsPerM[m] = raw * 3;
                    mTps[m] = baseTps / 3.0;
                }
                else
                {
                    slotScales[m] = 1;
                    slotsPerM[m] = Math.Min(raw, MaxSlotsPerMeasure);
                    mTps[m] = raw > MaxSlotsPerMeasure ? Math.Max(baseTps, (double)bars[m].LengthTicks / MaxSlotsPerMeasure) : baseTps;
                }
            }

            int measureCursor = 0, placedCount = 0;
            for (int i = 0; i < notes.Length; i++)
            {
                HandAssignment hand = noteHands[i];
                if (hand == HandAssignment.Ignored)
                {
                    continue;
                }
                SongNote note = notes[i];
                measureCursor = FindMeasureIndexForTick(bars, note.StartTick, measureCursor);
                int targetM = measureCursor;
                bool isBass = hand == HandAssignment.Left;
                int scale = slotScales[targetM];
                double tps = mTps[targetM];
                int slot, desiredSlots;

                if (scale == 3)
                {
                    BarMarker tb = bars[targetM];
                    double beatTicks = Math.Max(1.0, song.Ppqn * 4.0 / Math.Max(1, tb.Denominator));
                    int baseBeatSlots = Math.Max(1, (int)grid / Math.Max(1, tb.Denominator));
                    int scaledBeatSlots = baseBeatSlots * 3;
                    int beatIdx = Math.Max(0, (int)Math.Floor((note.StartTick - tb.StartTick + 1e-6) / beatTicks));
                    if (tripletBeats is not null && tripletBeats.TryGetValue((targetM, isBass, beatIdx), out byte subdiv) && subdiv > 0)
                    {
                        int triStepSlots = Math.Max(1, scaledBeatSlots / subdiv);
                        double beatStartTick = tb.StartTick + (beatIdx * beatTicks);
                        int k = Math.Clamp((int)Math.Round(((note.StartTick - beatStartTick) / beatTicks) * subdiv, MidpointRounding.AwayFromZero), 0, subdiv);
                        slot = (beatIdx * scaledBeatSlots) + (k * triStepSlots);
                        double triStepTicks = beatTicks / subdiv;
                        int triUnits = Math.Max(1, (int)Math.Round(Math.Max(0L, note.DurationTicks) / triStepTicks, MidpointRounding.AwayFromZero));
                        desiredSlots = triUnits * triStepSlots;
                    }
                    else
                    {
                        double rawBin = Math.Round((note.StartTick - tb.StartTick) / baseTps, MidpointRounding.AwayFromZero);
                        int binSlot = rawBin >= int.MaxValue / 3 ? int.MaxValue / 3 : rawBin <= 0.0 ? 0 : (int)rawBin;
                        slot = binSlot * 3;
                        desiredSlots = RoundClampedSlots(Math.Max(0L, note.DurationTicks) / baseTps) * 3;
                    }
                }
                else
                {
                    double rawSlot = Math.Round((note.StartTick - bars[targetM].StartTick) / tps, MidpointRounding.AwayFromZero);
                    slot = rawSlot >= int.MaxValue ? int.MaxValue : rawSlot <= 0.0 ? 0 : (int)rawSlot;
                    desiredSlots = RoundClampedSlots(Math.Max(0L, note.DurationTicks) / tps);
                }

                if (slot >= slotsPerM[targetM])
                {
                    long barEndTick = bars[targetM].StartTick + bars[targetM].LengthTicks;
                    if (targetM + 1 < measureCount && note.EndTick > barEndTick)
                    {
                        targetM++;
                        slot = 0;
                        tps = mTps[targetM];
                        scale = slotScales[targetM];
                        desiredSlots = scale == 3
                            ? RoundClampedSlots(Math.Max(0L, note.DurationTicks) / baseTps) * 3
                            : RoundClampedSlots(Math.Max(0L, note.DurationTicks) / tps);
                    }
                    else
                    {
                        slot = Math.Max(0, slotsPerM[targetM] - scale);
                    }
                }
                temp[placedCount++] = new TaggedPlacement(targetM, isBass, new NotePlacement(i, Math.Clamp(note.NoteNumber, 0, 127), hand, slot, Math.Max(1, desiredSlots), note.EndTick, false));
                (isBass ? ref bassCnt[targetM] : ref trebleCnt[targetM])++;
            }

            for (int m = 0, runOff = 0; m < measureCount; m++)
            {
                trebleOff[m] = runOff;
                runOff += trebleCnt[m];
                bassOff[m] = runOff;
                runOff += bassCnt[m];
            }
            sorted = ArrayPool<NotePlacement>.Shared.Rent(Math.Max(1, placedCount));
            for (int i = 0; i < placedCount; i++)
            {
                TaggedPlacement tp = temp[i];
                sorted[(tp.IsBass ? ref bassOff[tp.MeasureIndex] : ref trebleOff[tp.MeasureIndex])++] = tp.Placement;
            }
            for (int m = 0; m < measureCount; m++)
            {
                trebleOff[m] -= trebleCnt[m];
                bassOff[m] -= bassCnt[m];
            }

            var measures = new QuantizedMeasure[measureCount];
            int totalHeads = 0, prevNum = 0, prevDen = 0, keyCursor = 0;
            sbyte prevFifths = 0;
            ReadOnlySpan<KeySignatureChange> keySigs = song.KeySignaturesSpan;
            ReadOnlySpan<byte> fingSpan = flatFing is not null ? flatFing.AsSpan(0, notes.Length) : ReadOnlySpan<byte>.Empty;

            for (int m = 0; m < measureCount; m++)
            {
                BarMarker bar = bars[m];
                while (keyCursor + 1 < keySigs.Length && keySigs[keyCursor + 1].Tick <= bar.StartTick)
                {
                    keyCursor++;
                }
                bool hasKey = keySigs.Length > 0 && keySigs[keyCursor].Tick <= bar.StartTick, keyIsMinor = hasKey && keySigs[keyCursor].IsMinor, hasNext = m + 1 < measureCount;
                sbyte keyFifths = hasKey ? (sbyte)Math.Clamp((int)keySigs[keyCursor].Fifths, -7, 7) : (sbyte)0;
                int baseBeatSlots = bar.Numerator >= 6 && bar.Numerator % 3 == 0 && bar.Denominator == 8 ? Math.Max(1, 3 * (int)grid / 8) : Math.Max(1, (int)grid / Math.Max(1, bar.Denominator));
                int scale = slotScales[m], nextScale = hasNext ? slotScales[m + 1] : 1;
                int beatSlots = baseBeatSlots * scale;
                double tps = mTps[m], nextTps = hasNext ? mTps[m + 1] : tps;

                (QuantizedChordEvent[] trEv, QuantizedBeamGroup[] trBm, int trH) = QuantizeStaff(bar, m, slotsPerM[m], tps, nextTps, scale, nextScale, beatSlots, grid, StaffKind.Treble, keyFifths, keyIsMinor, effFingerings, fingSpan, sorted, trebleOff[m], trebleCnt[m], scratch.TrebleTieCarry, hasNext, tripletBeats, scratch);
                (QuantizedChordEvent[] bsEv, QuantizedBeamGroup[] bsBm, int bsH) = QuantizeStaff(bar, m, slotsPerM[m], tps, nextTps, scale, nextScale, beatSlots, grid, StaffKind.Bass, keyFifths, keyIsMinor, effFingerings, fingSpan, sorted, bassOff[m], bassCnt[m], scratch.BassTieCarry, hasNext, tripletBeats, scratch);

                totalHeads += trH + bsH;
                measures[m] = new QuantizedMeasure(
                    bar.BarNumber, bar.StartTick, bar.LengthTicks, bar.StartTimeMs, bar.EndTimeMs,
                    bar.Numerator, bar.Denominator, m == 0 || bar.Numerator != prevNum || bar.Denominator != prevDen,
                    keyFifths, m == 0 ? (sbyte)0 : prevFifths, keyIsMinor, (m == 0 && keyFifths != 0) || (m > 0 && keyFifths != prevFifths),
                    slotsPerM[m], tps, trEv, bsEv, trBm, bsBm);
                (prevNum, prevDen, prevFifths) = (bar.Numerator, bar.Denominator, keyFifths);
            }
            return new QuantizedScore(song.Id, song.Title, grid, song.DurationMs, measures, totalHeads);
        }
        finally
        {
            QuantizerScratch.Release(scratch, scratchPooled);
            ArrayPool<int>.Shared.Return(intPool, clearArray: false);
            ArrayPool<double>.Shared.Return(mTps, clearArray: false);
            ArrayPool<TaggedPlacement>.Shared.Return(temp, clearArray: false);
            if (sorted is not null)
            {
                ArrayPool<NotePlacement>.Shared.Return(sorted, clearArray: false);
            }
            if (flatFing is not null)
            {
                ArrayPool<byte>.Shared.Return(flatFing, clearArray: false);
            }
            if (rentedBars is not null)
            {
                ArrayPool<BarMarker>.Shared.Return(rentedBars, clearArray: true);
            }
        }
    }

    /// <summary>Computes the diatonic <c>StaffStep</c> for <paramref name="midiNoteNumber"/> on <paramref name="staff"/>.</summary>
    public static int ComputeStaffStep(int midiNoteNumber, StaffKind staff, sbyte keyFifths, out int letter, out int alteration)
        => ComputeStaffStepInternal(midiNoteNumber, staff, keyFifths, false, out letter, out alteration, out _);

    /// <summary>Computes the diatonic <c>StaffStep</c> for <paramref name="midiNoteNumber"/> on <paramref name="staff"/>, applying minor-key harmonic/melodic spelling when <paramref name="keyIsMinor"/> is <see langword="true"/>.</summary>
    public static int ComputeStaffStep(int midiNoteNumber, StaffKind staff, sbyte keyFifths, bool keyIsMinor, out int letter, out int alteration)
        => ComputeStaffStepInternal(midiNoteNumber, staff, keyFifths, keyIsMinor, out letter, out alteration, out _);

    private static Dictionary<(int MeasureIdx, bool IsBass, int BeatIdx), byte>? DetectTripletBeats(
        ReadOnlySpan<BarMarker> bars, ReadOnlySpan<SongNote> notes, ReadOnlySpan<HandAssignment> noteHands,
        int ppqn, QuantizationGrid grid, double baseTps, Span<int> slotScales)
    {
        if (ppqn <= 0 || notes.Length == 0 || grid is not (QuantizationGrid.Eighth or QuantizationGrid.Sixteenth or QuantizationGrid.ThirtySecond))
        {
            return null;
        }
        Dictionary<(int MeasureIdx, bool IsBass, int BeatIdx), byte>? detected = null;
        int noteCursor = 0;
        Span<double> trebleOnsets = stackalloc double[16];
        Span<double> bassOnsets = stackalloc double[16];

        for (int m = 0; m < bars.Length; m++)
        {
            BarMarker bar = bars[m];
            long barEndTick = bar.StartTick + bar.LengthTicks;
            while (noteCursor < notes.Length && notes[noteCursor].StartTick < bar.StartTick)
            {
                noteCursor++;
            }
            int mStart = noteCursor;
            while (noteCursor < notes.Length && notes[noteCursor].StartTick < barEndTick)
            {
                noteCursor++;
            }
            int mEnd = noteCursor;
            if (mEnd - mStart < 2 || bar.Denominator is not (2 or 4))
            {
                continue;
            }
            int rawSlots = RoundClampedSlots(bar.LengthTicks / baseTps);
            if (rawSlots * 3 > MaxSlotsPerMeasure)
            {
                continue;
            }
            double beatTicks = ppqn * 4.0 / bar.Denominator;
            int binarySubdivs = Math.Max(1, (int)grid / bar.Denominator);
            double binaryStep = beatTicks / binarySubdivs;
            int beatCount = Math.Max(1, bar.Numerator);

            for (int b = 0; b < beatCount; b++)
            {
                double bStart = bar.StartTick + (b * beatTicks);
                double bEnd = bStart + beatTicks;
                int tCount = 0, bCount = 0;
                for (int i = mStart; i < mEnd; i++)
                {
                    HandAssignment h = noteHands[i];
                    if (h == HandAssignment.Ignored)
                    {
                        continue;
                    }
                    double tick = notes[i].StartTick;
                    if (tick < bStart - 1e-6 || tick >= bEnd - 1e-6)
                    {
                        continue;
                    }
                    double rel = Math.Max(0.0, tick - bStart);
                    if (h == HandAssignment.Left)
                    {
                        AddDistinctOnset(bassOnsets, ref bCount, rel);
                    }
                    else
                    {
                        AddDistinctOnset(trebleOnsets, ref tCount, rel);
                    }
                }
                if (TryClassifyTripletBeat(trebleOnsets[..tCount], beatTicks, binaryStep, grid, out byte tSub))
                {
                    (detected ??= [])[(m, false, b)] = tSub;
                    slotScales[m] = 3;
                }
                if (TryClassifyTripletBeat(bassOnsets[..bCount], beatTicks, binaryStep, grid, out byte bSub))
                {
                    (detected ??= [])[(m, true, b)] = bSub;
                    slotScales[m] = 3;
                }
            }
        }
        return detected;
    }

    private static void AddDistinctOnset(Span<double> buf, ref int count, double relTick)
    {
        for (int i = 0; i < count; i++)
        {
            if (Math.Abs(buf[i] - relTick) <= 2.0)
            {
                return;
            }
        }
        if (count < buf.Length)
        {
            buf[count++] = relTick;
        }
    }

    private static bool TryClassifyTripletBeat(ReadOnlySpan<double> onsets, double beatTicks, double binaryStep, QuantizationGrid grid, out byte subdiv)
    {
        subdiv = 0;
        if (onsets.Length < 2 || onsets.Length > 6)
        {
            return false;
        }
        double binSumSq = 0.0, maxBinErr = 0.0;
        for (int i = 0; i < onsets.Length; i++)
        {
            double nearest = Math.Round(onsets[i] / binaryStep, MidpointRounding.AwayFromZero) * binaryStep;
            double err = Math.Abs(onsets[i] - nearest);
            binSumSq += err * err;
            maxBinErr = Math.Max(maxBinErr, err);
        }
        if (maxBinErr <= binaryStep * 0.12)
        {
            return false;
        }
        double rmsBin = Math.Sqrt(binSumSq / onsets.Length);

        byte candSub = onsets.Length <= 3 ? (byte)3 : grid >= QuantizationGrid.Sixteenth ? (byte)6 : (byte)0;
        if (candSub == 0)
        {
            return false;
        }
        double triStep = beatTicks / candSub;
        double triSumSq = 0.0, maxTriErr = 0.0;
        bool hasTernaryPoint = false;
        for (int i = 0; i < onsets.Length; i++)
        {
            int k = (int)Math.Round(onsets[i] / triStep, MidpointRounding.AwayFromZero);
            double err = Math.Abs(onsets[i] - (k * triStep));
            triSumSq += err * err;
            maxTriErr = Math.Max(maxTriErr, err);
            if (k % 3 != 0)
            {
                hasTernaryPoint = true;
            }
        }
        double rmsTri = Math.Sqrt(triSumSq / onsets.Length);
        if (hasTernaryPoint && maxTriErr <= triStep * 0.16 && rmsTri < rmsBin * 0.45)
        {
            subdiv = candSub;
            return true;
        }
        return false;
    }

    private static (QuantizedChordEvent[] Events, QuantizedBeamGroup[] Beams, int Heads) QuantizeStaff(
        BarMarker bar, int measureIdx, int barSlots, double tps, double nextTps, int slotScale, int nextSlotScale, int beatSlots, QuantizationGrid grid, StaffKind staff, sbyte keyFifths, bool keyIsMinor,
        IReadOnlyDictionary<int, byte>? noteFingerings, ReadOnlySpan<byte> flatFingerings, NotePlacement[] sorted, int offset, int count, List<NotePlacement> tieCarry, bool hasNext,
        Dictionary<(int MeasureIdx, bool IsBass, int BeatIdx), byte>? tripletBeats, QuantizerScratch scratch)
    {
        List<NotePlacement> bucket = scratch.CurrentBucket;
        bucket.Clear();
        for (int k = 0; k < count; k++)
        {
            bucket.Add(sorted[offset + k]);
        }
        bucket.AddRange(tieCarry);
        tieCarry.Clear();
        if (bucket.Count == 0)
        {
            return ([new QuantizedChordEvent(true, true, 0, barSlots, bar.StartTimeMs, bar.EndTimeMs, NoteDurationKind.Whole, false, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>())], Array.Empty<QuantizedBeamGroup>(), 0);
        }

        bool isBass = staff == StaffKind.Bass;
        int beatCount = Math.Max(1, (barSlots + Math.Max(1, beatSlots) - 1) / Math.Max(1, beatSlots));
        Span<byte> beatTripletSubdivs = beatCount <= 64 ? stackalloc byte[beatCount] : new byte[beatCount];
        Span<int> beatTupletGroupIds = beatCount <= 64 ? stackalloc int[beatCount] : new int[beatCount];
        beatTripletSubdivs.Clear();
        beatTupletGroupIds.Fill(-1);
        int nextTupletGroupId = 0;
        if (slotScale == 3 && tripletBeats is not null)
        {
            for (int b = 0; b < beatCount; b++)
            {
                if (tripletBeats.TryGetValue((measureIdx, isBass, b), out byte sub) && sub > 0)
                {
                    beatTripletSubdivs[b] = sub;
                    beatTupletGroupIds[b] = nextTupletGroupId++;
                }
            }
        }

        CollectionsMarshal.AsSpan(bucket).Sort(NotePlacementComparer.Instance);
        List<(int Slot, int StartIdx, int Count)> slotStarts = scratch.SlotStarts;
        slotStarts.Clear();
        for (int idx = 0; idx < bucket.Count;)
        {
            int slot = bucket[idx].StartSlot, start = idx;
            while (idx < bucket.Count && bucket[idx].StartSlot == slot)
            {
                idx++;
            }
            slotStarts.Add((slot, start, idx - start));
        }

        ReadOnlySpan<sbyte> keyAlts = KeyAltsLut.AsSpan((Math.Clamp((int)keyFifths, -7, 7) + 7) * 7, 7);
        scratch.ResetMeasureAlterations();
        List<ChordEventDraft> drafts = scratch.EventDrafts;
        drafts.Clear();
        List<NotePlacement> distinct = scratch.DistinctNotes;
        List<RawNoteheadDraft> rawHeads = scratch.RawHeads;
        List<SlotSegment> segs = scratch.Segments;
        List<NotePlacement>? nextBucket = hasNext ? tieCarry : null;
        int noteheadTotal = 0, cursorSlot = 0;
        long barEndTick = bar.StartTick + bar.LengthTicks;

        for (int g = 0; g < slotStarts.Count; g++)
        {
            (int slot, int startIdx, int grpCount) = slotStarts[g];
            if (slot > cursorSlot)
            {
                EmitRestSpan(drafts, bar, barSlots, beatSlots, slotScale, grid, cursorSlot, slot, beatTripletSubdivs, beatTupletGroupIds);
                cursorSlot = slot;
            }
            int nextSlot = g + 1 < slotStarts.Count ? slotStarts[g + 1].Slot : barSlots, maxAvail = Math.Max(1, nextSlot - slot), maxDesired = 1;
            distinct.Clear();
            for (int k = 0; k < grpCount; k++)
            {
                NotePlacement cand = bucket[startIdx + k];
                maxDesired = Math.Max(maxDesired, cand.DesiredSlots);
                if (distinct.Count > 0 && distinct[^1].MidiNoteNumber == cand.MidiNoteNumber)
                {
                    NotePlacement prev = distinct[^1];
                    if ((!cand.IsTiedFromPrevious && prev.IsTiedFromPrevious) || (cand.IsTiedFromPrevious == prev.IsTiedFromPrevious && cand.EndTick > prev.EndTick))
                    {
                        distinct[^1] = cand;
                    }
                }
                else
                {
                    distinct.Add(cand);
                }
            }

            int chordSlots = Math.Min(maxDesired, maxAvail);
            // Only emit cross-bar ties when this event actually reaches the barline, preventing orphaned untied ghost noteheads on Bar N+1 beat 1.
            bool reachesBarEnd = slot + chordSlots == barSlots;
            bool tiesAcrossBar = false;
            rawHeads.Clear();
            for (int k = 0; k < distinct.Count; k++)
            {
                NotePlacement p = distinct[k];
                bool isTiedOut = reachesBarEnd && nextBucket is not null && ((double)p.EndTick - barEndTick) >= tps * 0.5 && (nextSlot == barSlots || !HasLaterSamePitchInMeasure(bucket, slotStarts, g + 1, p.MidiNoteNumber));
                if (isTiedOut)
                {
                    tiesAcrossBar = true;
                    int nextDesired = RoundClampedSlots(((double)p.EndTick - barEndTick) / nextTps);
                    if (nextSlotScale == 3 && (tripletBeats is null || !tripletBeats.ContainsKey((measureIdx + 1, isBass, 0))))
                    {
                        nextDesired = Math.Max(3, ((nextDesired + 1) / 3) * 3);
                    }
                    nextBucket!.Add(new NotePlacement(p.SongNoteIndex, p.MidiNoteNumber, p.Hand, 0, nextDesired, p.EndTick, true));
                }
                int step = ComputeStaffStepInternal(p.MidiNoteNumber, staff, keyFifths, keyIsMinor, out int letter, out int alt, out int octave), dIdx = octave * 7 + letter;
                int activeAlt = scratch.TryGetMeasureAlteration(dIdx, out int prevAlt) ? prevAlt : keyAlts[letter];
                AccidentalKind acc = AccidentalKind.None;
                if (!p.IsTiedFromPrevious && activeAlt != alt)
                {
                    acc = alt == 1 ? AccidentalKind.Sharp : alt == -1 ? AccidentalKind.Flat : AccidentalKind.Natural;
                    scratch.SetMeasureAlteration(dIdx, (sbyte)alt);
                }
                rawHeads.Add(new RawNoteheadDraft(p.SongNoteIndex, p.MidiNoteNumber, p.Hand, step, acc, p.IsTiedFromPrevious, isTiedOut));
            }

            CollectionsMarshal.AsSpan(rawHeads).Sort(RawNoteheadComparer.Instance);
            DecomposeSlots(slot, chordSlots, beatSlots, barSlots, bar.Numerator, slotScale, grid, beatTripletSubdivs, beatTupletGroupIds, segs);
            bool multiSeg = segs.Count > 1, prevDisplaced = false, anyTiedIn = false;
            var firstHeads = new QuantizedNotehead[rawHeads.Count];
            for (int k = 0; k < rawHeads.Count; k++)
            {
                RawNoteheadDraft raw = rawHeads[k];
                anyTiedIn |= raw.IsTiedIn;
                bool displace = k > 0 && raw.StaffStep - firstHeads[k - 1].StaffStep <= 1 && !prevDisplaced;
                prevDisplaced = displace;
                byte? fing = raw.IsTiedIn ? null
                    : !flatFingerings.IsEmpty ? ((uint)raw.SongNoteIndex < (uint)flatFingerings.Length && flatFingerings[raw.SongNoteIndex] != 0 ? flatFingerings[raw.SongNoteIndex] : null)
                    : noteFingerings is not null && noteFingerings.TryGetValue(raw.SongNoteIndex, out byte rf) && rf is >= 1 and <= 5 ? rf : null;
                firstHeads[k] = new QuantizedNotehead(raw.SongNoteIndex, raw.MidiNoteNumber, raw.Hand, raw.StaffStep, raw.Accidental, displace) { IsTiedFromPrevious = raw.IsTiedIn, IsTiedToNext = multiSeg || raw.IsTiedOut, Fingering = fing };
            }

            int minStep = firstHeads[0].StaffStep, maxStep = firstHeads[^1].StaffStep, segCursor = slot;
            StemDirection stemDir = (minStep + maxStep) >= 8 ? StemDirection.Down : StemDirection.Up;
            for (int s = 0; s < segs.Count; s++)
            {
                SlotSegment seg = segs[s];
                bool firstSeg = s == 0, lastSeg = s == segs.Count - 1;
                QuantizedNotehead[] segHeads = firstSeg ? firstHeads : new QuantizedNotehead[firstHeads.Length];
                if (!firstSeg)
                {
                    for (int k = 0; k < firstHeads.Length; k++)
                    {
                        segHeads[k] = firstHeads[k] with
                        {
                            Accidental = AccidentalKind.None,
                            IsTiedFromPrevious = true,
                            IsTiedToNext = !lastSeg || rawHeads[k].IsTiedOut,
                            Fingering = null
                        };
                    }
                }
                drafts.Add(new ChordEventDraft(false, false, segCursor, seg.Slots, SlotToMs(bar, barSlots, segCursor), SlotToMs(bar, barSlots, segCursor + seg.Slots), seg.Kind, seg.IsDotted, !firstSeg || anyTiedIn, !lastSeg || tiesAcrossBar, stemDir, minStep, maxStep, -1, segHeads, seg.TupletActual, seg.TupletNormal, seg.TupletGroupId));
                noteheadTotal += segHeads.Length;
                segCursor += seg.Slots;
            }
            cursorSlot = slot + chordSlots;
        }
        if (cursorSlot < barSlots)
        {
            EmitRestSpan(drafts, bar, barSlots, beatSlots, slotScale, grid, cursorSlot, barSlots, beatTripletSubdivs, beatTupletGroupIds);
        }

        List<QuantizedBeamGroup> beams = scratch.BeamsScratch;
        beams.Clear();
        Span<ChordEventDraft> draftSpan = CollectionsMarshal.AsSpan(drafts);
        ComputeBeamGroups(draftSpan, beatSlots, beams);
        var events = new QuantizedChordEvent[draftSpan.Length];
        for (int i = 0; i < draftSpan.Length; i++)
        {
            ref readonly ChordEventDraft d = ref draftSpan[i];
            events[i] = new QuantizedChordEvent(d.IsRest, d.IsWholeMeasureRest, d.StartSlot, d.SlotLength, d.StartTimeMs, d.EndTimeMs, d.DurationKind, d.IsDotted, d.IsTiedFromPrevious, d.IsTiedToNext, d.StemDirection, d.MinStaffStep, d.MaxStaffStep, d.BeamGroupId, d.Noteheads)
            {
                TupletActual = d.TupletActual,
                TupletNormal = d.TupletNormal,
                TupletGroupId = d.TupletGroupId
            };
        }
        return (events, beams.Count == 0 ? Array.Empty<QuantizedBeamGroup>() : beams.ToArray(), noteheadTotal);
    }

    private static int RoundClampedSlots(double value) => Math.Round(value, MidpointRounding.AwayFromZero) is double r && r >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)r);

    private static int ComputeStaffStepInternal(int midiNoteNumber, StaffKind staff, sbyte keyFifths, bool keyIsMinor, out int letter, out int alteration, out int octave)
    {
        int p = Math.Clamp(midiNoteNumber, 0, 127), f = Math.Clamp((int)keyFifths, -7, 7);
        PitchSpelling sp = (keyIsMinor ? MinorSpellingLut : SpellingLut)[(f + 7) * 12 + (p % 12)];
        (letter, alteration, octave) = (sp.Letter, sp.Alteration, (p / 12) - 1 + sp.OctaveDelta);
        return (octave * 7 + letter) - (staff == StaffKind.Treble ? 30 : 18);
    }

    private static sbyte[] BuildKeyAltsLut()
    {
        var lut = new sbyte[15 * 7];
        for (int fifths = -7; fifths <= 7; fifths++)
        {
            int[] order = fifths >= 0 ? SharpOrderLetters : FlatOrderLetters;
            for (int i = 0; i < Math.Abs(fifths); i++)
            {
                lut[(fifths + 7) * 7 + order[i]] = fifths >= 0 ? (sbyte)1 : (sbyte)-1;
            }
        }
        return lut;
    }

    private static PitchSpelling[] BuildSpellingLut()
    {
        var lut = new PitchSpelling[15 * 12];
        for (int fifths = -7; fifths <= 7; fifths++)
        {
            int keyRow = (fifths + 7) * 7, outRow = (fifths + 7) * 12;
            for (int pc = 0; pc < 12; pc++)
            {
                bool matched = false;
                for (int l = 0; l < 7; l++)
                {
                    int alt = KeyAltsLut[keyRow + l], rawPc = NaturalPitchClasses[l] + alt;
                    if (((rawPc % 12) + 12) % 12 == pc)
                    {
                        lut[outRow + pc] = new PitchSpelling((sbyte)l, (sbyte)alt, rawPc >= 12 ? (sbyte)-1 : rawPc < 0 ? (sbyte)1 : (sbyte)0);
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    int nat = NaturalLetterForPitchClass[pc];
                    lut[outRow + pc] = nat >= 0 ? new PitchSpelling((sbyte)nat, 0, 0) : fifths >= 0 ? new PitchSpelling((sbyte)NaturalLetterForPitchClass[(pc + 11) % 12], 1, 0) : new PitchSpelling((sbyte)NaturalLetterForPitchClass[(pc + 1) % 12], -1, 0);
                }
            }
        }
        return lut;
    }

    private static PitchSpelling[] BuildMinorSpellingLut()
    {
        var lut = (PitchSpelling[])SpellingLut.Clone();
        for (int fifths = -7; fifths <= 7; fifths++)
        {
            int keyRow = (fifths + 7) * 7, outRow = (fifths + 7) * 12, tonic = (((fifths + 7) * 4 + 5) % 7 + 7) % 7;
            for (int off = 5; off <= 6; off++)
            {
                int l = (tonic + off) % 7, raised = KeyAltsLut[keyRow + l] + 1;
                if (raised <= 1)
                {
                    int rawPc = NaturalPitchClasses[l] + raised;
                    lut[outRow + (((rawPc % 12) + 12) % 12)] = new PitchSpelling((sbyte)l, (sbyte)raised, rawPc >= 12 ? (sbyte)-1 : rawPc < 0 ? (sbyte)1 : (sbyte)0);
                }
            }
        }
        return lut;
    }

    private static ReadOnlySpan<BarMarker> ResolveBars(SongModel song, out BarMarker[]? rentedBars)
    {
        rentedBars = null;
        if (song.BarsSpan.Length > 0 || song.NotesSpan.Length == 0)
        {
            return song.BarsSpan;
        }
        long barTicks = 4L * Math.Max(1, song.Ppqn), totalTicks = Math.Max(barTicks, song.TotalTicks);
        int count = (int)Math.Min((totalTicks / barTicks) + (totalTicks % barTicks > 0 ? 1L : 0L), MaxFallbackBarCount);
        long capped = Math.Min(totalTicks, (long)count * barTicks), tick = 0;
        rentedBars = ArrayPool<BarMarker>.Shared.Rent(count);
        for (int i = 0; i < count; i++)
        {
            long len = Math.Min(barTicks, capped - tick);
            rentedBars[i] = new BarMarker(i + 1, tick, len, song.TickToTimeMs(tick), song.TickToTimeMs(tick + len), 4, 4);
            tick += len;
        }
        return rentedBars.AsSpan(0, count);
    }

    private static int FindMeasureIndexForTick(ReadOnlySpan<BarMarker> bars, long tick, int hintIndex)
    {
        int idx = Math.Clamp(hintIndex, 0, bars.Length - 1);
        if (tick < bars[idx].StartTick)
        {
            idx = 0;
        }
        while (idx + 1 < bars.Length && tick >= bars[idx + 1].StartTick)
        {
            idx++;
        }
        return idx;
    }

    private static bool HasLaterSamePitchInMeasure(List<NotePlacement> bucket, List<(int Slot, int StartIdx, int Count)> slotStarts, int startGroup, int midiPitch)
    {
        for (int g = startGroup; g < slotStarts.Count; g++)
        {
            (_, int startIdx, int count) = slotStarts[g];
            for (int k = 0; k < count; k++)
            {
                if (bucket[startIdx + k].MidiNoteNumber == midiPitch)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void EmitRestSpan(
        List<ChordEventDraft> events, BarMarker bar, int slotsPerMeasure, int beatSlots, int slotScale, QuantizationGrid grid,
        int startSlot, int endSlot, ReadOnlySpan<byte> beatTripletSubdivs, ReadOnlySpan<int> beatTupletGroupIds)
    {
        if (slotScale == 3)
        {
            int cur = startSlot;
            int safeBeat = Math.Max(1, beatSlots);
            while (cur < endSlot)
            {
                int beatIdx = cur / safeBeat;
                int beatEnd = Math.Min(endSlot, (beatIdx + 1) * safeBeat);
                byte subdiv = (uint)beatIdx < (uint)beatTripletSubdivs.Length ? beatTripletSubdivs[beatIdx] : (byte)0;
                if (subdiv > 0)
                {
                    int triStep = Math.Max(1, safeBeat / subdiv);
                    NoteDurationKind triKind = subdiv == 3 ? NoteDurationKind.Eighth : NoteDurationKind.Sixteenth;
                    int groupId = beatTupletGroupIds[beatIdx];
                    while (cur < beatEnd)
                    {
                        int rem = beatEnd - cur;
                        int step = rem >= triStep ? triStep : rem;
                        events.Add(new ChordEventDraft(true, false, cur, step, SlotToMs(bar, slotsPerMeasure, cur), SlotToMs(bar, slotsPerMeasure, cur + step), triKind, false, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>(), 3, 2, groupId));
                        cur += step;
                    }
                    continue;
                }

                // Extend across consecutive binary beats.
                int binEnd = beatEnd;
                while (binEnd < endSlot)
                {
                    int nb = binEnd / safeBeat;
                    if ((uint)nb < (uint)beatTripletSubdivs.Length && beatTripletSubdivs[nb] > 0)
                    {
                        break;
                    }
                    binEnd = Math.Min(endSlot, (nb + 1) * safeBeat);
                }

                if (cur % 3 == 0 && binEnd % 3 == 0)
                {
                    EmitBinaryRestSpan(events, bar, slotsPerMeasure, safeBeat / 3, grid, cur / 3, binEnd / 3, scale: 3);
                    cur = binEnd;
                }
                else
                {
                    int alignEnd = Math.Min(binEnd, cur + (3 - (cur % 3)));
                    int step = Math.Max(1, alignEnd - cur);
                    events.Add(new ChordEventDraft(true, false, cur, step, SlotToMs(bar, slotsPerMeasure, cur), SlotToMs(bar, slotsPerMeasure, cur + step), NoteDurationKind.ThirtySecond, false, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>(), 0, 0, -1));
                    cur += step;
                }
            }
            return;
        }

        EmitBinaryRestSpan(events, bar, slotsPerMeasure, beatSlots, grid, startSlot, endSlot, scale: 1);
    }

    private static void EmitBinaryRestSpan(List<ChordEventDraft> events, BarMarker bar, int scaledSlotsPerMeasure, int binaryBeatSlots, QuantizationGrid grid, int startBinSlot, int endBinSlot, int scale)
    {
        int u = 32 / (int)grid;
        int binBarSlots = Math.Max(1, scaledSlotsPerMeasure / scale);
        int safeBeat = Math.Max(1, binaryBeatSlots);
        bool isFourFour = bar.Numerator == 4 && bar.Denominator == 4 && binBarSlots == safeBeat * 4;
        bool isCompoundEight = bar.Numerator >= 6 && bar.Numerator % 3 == 0 && bar.Denominator == 8;
        int eighthBinSlots = Math.Max(1, (int)grid / 8);

        for (int cur = startBinSlot; cur < endBinSlot;)
        {
            int rem = endBinSlot - cur, offsetInBeat = cur % safeBeat;
            int maxChunk;
            if (isCompoundEight && offsetInBeat != 0)
            {
                int remInBeat = safeBeat - offsetInBeat;
                int offsetInEighth = offsetInBeat % eighthBinSlots;
                maxChunk = offsetInEighth != 0 ? Math.Min(rem, eighthBinSlots - offsetInEighth) : Math.Min(rem, Math.Min(remInBeat, eighthBinSlots));
            }
            else if (offsetInBeat != 0)
            {
                maxChunk = Math.Min(rem, safeBeat - offsetInBeat);
            }
            else if (isFourFour && cur == 0 && rem < binBarSlots)
            {
                // Standard 4/4 engraving forbids dotted-half rests crossing beat 3.
                maxChunk = Math.Min(rem, safeBeat * 2);
            }
            else
            {
                maxChunk = cur % (safeBeat * 2) == 0 ? rem : Math.Min(rem, safeBeat);
            }

            (int chosen, NoteDurationKind kind, bool dotted) = PickLargestStandardChunk(maxChunk, u);
            int sStart = cur * scale, sLen = chosen * scale;
            events.Add(new ChordEventDraft(true, false, sStart, sLen, SlotToMs(bar, scaledSlotsPerMeasure, sStart), SlotToMs(bar, scaledSlotsPerMeasure, sStart + sLen), kind, dotted, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>(), 0, 0, -1));
            cur += chosen;
        }
    }

    private static void DecomposeSlots(
        int startSlot, int totalSlots, int beatSlots, int slotsPerMeasure, int numerator, int slotScale, QuantizationGrid grid,
        ReadOnlySpan<byte> beatTripletSubdivs, ReadOnlySpan<int> beatTupletGroupIds, List<SlotSegment> result)
    {
        result.Clear();
        int cur = startSlot, end = startSlot + Math.Max(1, totalSlots);
        int safeBeat = Math.Max(1, beatSlots);

        if (slotScale == 3)
        {
            while (cur < end)
            {
                int beatIdx = cur / safeBeat;
                int beatEnd = Math.Min(end, (beatIdx + 1) * safeBeat);
                byte subdiv = (uint)beatIdx < (uint)beatTripletSubdivs.Length ? beatTripletSubdivs[beatIdx] : (byte)0;
                if (subdiv > 0)
                {
                    int triStep = Math.Max(1, safeBeat / subdiv);
                    NoteDurationKind singleKind = subdiv == 3 ? NoteDurationKind.Eighth : NoteDurationKind.Sixteenth;
                    NoteDurationKind doubleKind = subdiv == 3 ? NoteDurationKind.Quarter : NoteDurationKind.Eighth;
                    int groupId = beatTupletGroupIds[beatIdx];
                    while (cur < beatEnd)
                    {
                        int rem = beatEnd - cur;
                        if (rem >= triStep * 2 && (cur % safeBeat) == 0)
                        {
                            result.Add(new SlotSegment(triStep * 2, doubleKind, false, 3, 2, groupId));
                            cur += triStep * 2;
                        }
                        else if (rem >= triStep)
                        {
                            result.Add(new SlotSegment(triStep, singleKind, false, 3, 2, groupId));
                            cur += triStep;
                        }
                        else
                        {
                            result.Add(new SlotSegment(rem, singleKind, false, 3, 2, groupId));
                            cur += rem;
                        }
                    }
                    continue;
                }

                int binEnd = beatEnd;
                while (binEnd < end)
                {
                    int nb = binEnd / safeBeat;
                    if ((uint)nb < (uint)beatTripletSubdivs.Length && beatTripletSubdivs[nb] > 0)
                    {
                        break;
                    }
                    binEnd = Math.Min(end, (nb + 1) * safeBeat);
                }
                if (cur % 3 == 0 && binEnd % 3 == 0)
                {
                    DecomposeBinarySpan(cur / 3, (binEnd - cur) / 3, safeBeat / 3, slotsPerMeasure / 3, numerator, grid, scale: 3, result);
                    cur = binEnd;
                }
                else
                {
                    int rem = binEnd - cur;
                    result.Add(new SlotSegment(rem, NoteDurationKind.ThirtySecond, false, 0, 0, -1));
                    cur = binEnd;
                }
            }
            return;
        }

        DecomposeBinarySpan(startSlot, Math.Max(1, totalSlots), safeBeat, slotsPerMeasure, numerator, grid, scale: 1, result);
    }

    private static void DecomposeBinarySpan(int startSlot, int totalSlots, int beatSlots, int slotsPerMeasure, int numerator, QuantizationGrid grid, int scale, List<SlotSegment> result)
    {
        int u = 32 / (int)grid;
        int cur = startSlot, end = startSlot + Math.Max(1, totalSlots);
        int halfBar = numerator == 4 && slotsPerMeasure == beatSlots * 4 ? beatSlots * 2 : -1;

        while (cur < end)
        {
            int rem = end - cur;
            int maxChunk = rem;

            // Split notes crossing the invisible mid-measure barline in 4/4 (except whole/dotted-half starting on beat 1 or clean beat-2 half syncopation).
            if (halfBar > 0 && cur > 0 && cur < halfBar && end > halfBar)
            {
                bool isCleanBeat2Half = cur == beatSlots && rem == beatSlots * 2;
                if (!isCleanBeat2Half)
                {
                    maxChunk = Math.Min(maxChunk, halfBar - cur);
                }
            }

            // Split awkward offbeat starts (e.g. 2nd/4th sixteenth of a beat) at the next beat boundary so beats remain readable.
            int offInBeat = cur % beatSlots;
            if (offInBeat != 0 && cur + maxChunk > cur + (beatSlots - offInBeat))
            {
                bool isCleanEighthSyncopation = (beatSlots & 1) == 0 && offInBeat == beatSlots / 2 && rem == beatSlots;
                if (!isCleanEighthSyncopation)
                {
                    maxChunk = Math.Min(maxChunk, beatSlots - offInBeat);
                }
            }

            (int chosen, NoteDurationKind kind, bool dotted) = PickLargestStandardChunk(maxChunk, u);
            result.Add(new SlotSegment(chosen * scale, kind, dotted, 0, 0, -1));
            cur += chosen;
        }
    }

    private static (int Slots, NoteDurationKind Kind, bool IsDotted) PickLargestStandardChunk(int maxSlots, int unitsPerSlot)
    {
        int u = Math.Max(1, unitsPerSlot), clamped = Math.Clamp(maxSlots, 1, 32 / u), topBit = 1 << (31 - BitOperations.LeadingZeroCount((uint)clamped)), half = topBit >> 1;
        bool dotted = half > 0 && clamped >= topBit + half && (topBit * u) < 32;
        return (dotted ? topBit + half : topBit, (NoteDurationKind)(32 / (topBit * u)), dotted);
    }

    private static void ComputeBeamGroups(Span<ChordEventDraft> events, int beatSlots, List<QuantizedBeamGroup> beams)
    {
        int groupId = 0, safeBeat = Math.Max(1, beatSlots);
        for (int i = 0; i < events.Length;)
        {
            if (!IsBeamable(in events[i]))
            {
                i++;
                continue;
            }
            int beat = events[i].StartSlot / safeBeat, start = i, minS = events[i].MinStaffStep, maxS = events[i].MaxStaffStep, maxB = BeamCount(events[i].DurationKind), end = i + 1;
            while (end < events.Length && IsBeamable(in events[end]) && events[end].StartSlot / safeBeat == beat)
            {
                (minS, maxS, maxB) = (Math.Min(minS, events[end].MinStaffStep), Math.Max(maxS, events[end].MaxStaffStep), Math.Max(maxB, BeamCount(events[end].DurationKind)));
                end++;
            }
            if (end - start >= 2)
            {
                StemDirection stem = (minS + maxS) >= 8 ? StemDirection.Down : StemDirection.Up;
                for (int k = start; k < end; k++)
                {
                    (events[k].BeamGroupId, events[k].StemDirection) = (groupId, stem);
                }
                beams.Add(new QuantizedBeamGroup(groupId++, maxB, stem, start, end - 1));
            }
            i = end;
        }
    }

    private static bool IsBeamable(in ChordEventDraft e) => !e.IsRest && e.DurationKind is NoteDurationKind.Eighth or NoteDurationKind.Sixteenth or NoteDurationKind.ThirtySecond;
    private static int BeamCount(NoteDurationKind k) => k switch { NoteDurationKind.Eighth => 1, NoteDurationKind.Sixteenth => 2, NoteDurationKind.ThirtySecond => 3, _ => 0 };
    private static double SlotToMs(BarMarker bar, int slotsPerMeasure, int slot) => bar.StartTimeMs + (bar.EndTimeMs - bar.StartTimeMs) * Math.Clamp((double)slot / Math.Max(1, slotsPerMeasure), 0.0, 1.0);

    private readonly record struct PitchSpelling(sbyte Letter, sbyte Alteration, sbyte OctaveDelta);
    private readonly record struct NotePlacement(int SongNoteIndex, int MidiNoteNumber, HandAssignment Hand, int StartSlot, int DesiredSlots, long EndTick, bool IsTiedFromPrevious);
    private readonly record struct TaggedPlacement(int MeasureIndex, bool IsBass, NotePlacement Placement);
    private readonly record struct RawNoteheadDraft(int SongNoteIndex, int MidiNoteNumber, HandAssignment Hand, int StaffStep, AccidentalKind Accidental, bool IsTiedIn, bool IsTiedOut);
    private readonly record struct SlotSegment(int Slots, NoteDurationKind Kind, bool IsDotted, int TupletActual, int TupletNormal, int TupletGroupId);

    private struct ChordEventDraft(bool isRest, bool isWholeMeasureRest, int startSlot, int slotLength, double startTimeMs, double endTimeMs, NoteDurationKind durationKind, bool isDotted, bool isTiedFromPrevious, bool isTiedToNext, StemDirection stemDirection, int minStaffStep, int maxStaffStep, int beamGroupId, QuantizedNotehead[] noteheads, int tupletActual, int tupletNormal, int tupletGroupId)
    {
        public bool IsRest = isRest, IsWholeMeasureRest = isWholeMeasureRest, IsDotted = isDotted, IsTiedFromPrevious = isTiedFromPrevious, IsTiedToNext = isTiedToNext;
        public int StartSlot = startSlot, SlotLength = slotLength, MinStaffStep = minStaffStep, MaxStaffStep = maxStaffStep, BeamGroupId = beamGroupId, TupletActual = tupletActual, TupletNormal = tupletNormal, TupletGroupId = tupletGroupId;
        public double StartTimeMs = startTimeMs, EndTimeMs = endTimeMs;
        public NoteDurationKind DurationKind = durationKind;
        public StemDirection StemDirection = stemDirection;
        public QuantizedNotehead[] Noteheads = noteheads;
    }

    private sealed class NotePlacementComparer : IComparer<NotePlacement>
    {
        public static readonly NotePlacementComparer Instance = new();
        public int Compare(NotePlacement a, NotePlacement b) => a.StartSlot.CompareTo(b.StartSlot) is int c1 && c1 != 0 ? c1 : a.MidiNoteNumber.CompareTo(b.MidiNoteNumber) is int c2 && c2 != 0 ? c2 : a.SongNoteIndex.CompareTo(b.SongNoteIndex);
    }

    private sealed class RawNoteheadComparer : IComparer<RawNoteheadDraft>
    {
        public static readonly RawNoteheadComparer Instance = new();
        public int Compare(RawNoteheadDraft a, RawNoteheadDraft b) => a.StaffStep.CompareTo(b.StaffStep) is int c && c != 0 ? c : a.MidiNoteNumber.CompareTo(b.MidiNoteNumber);
    }

    private sealed class QuantizerScratch
    {
        private const int TableSize = 80, Offset = 8, MaxCap = 4096;
        [ThreadStatic] private static QuantizerScratch? t_instance;
        private bool _inUse;
        private readonly int[] _stamp = new int[TableSize];
        private readonly sbyte[] _vals = new sbyte[TableSize];
        private int _curStamp = 1;

        public readonly List<NotePlacement> CurrentBucket = new(64), TrebleTieCarry = new(16), BassTieCarry = new(16), DistinctNotes = new(16);
        public readonly List<(int Slot, int StartIdx, int Count)> SlotStarts = new(32);
        public readonly List<RawNoteheadDraft> RawHeads = new(16);
        public readonly List<SlotSegment> Segments = new(8);
        public readonly List<ChordEventDraft> EventDrafts = new(32);
        public readonly List<QuantizedBeamGroup> BeamsScratch = new(16);

        public static QuantizerScratch Acquire(out bool isPooled)
        {
            if (t_instance is { _inUse: false } ex)
            {
                ex._inUse = isPooled = true;
                return ex;
            }
            if (t_instance is null)
            {
                t_instance = new QuantizerScratch { _inUse = true };
                isPooled = true;
                return t_instance;
            }
            isPooled = false;
            return new QuantizerScratch();
        }

        public static void Release(QuantizerScratch s, bool isPooled)
        {
            Trim(s.CurrentBucket, 64);
            Trim(s.TrebleTieCarry, 16);
            Trim(s.BassTieCarry, 16);
            Trim(s.SlotStarts, 32);
            Trim(s.DistinctNotes, 16);
            Trim(s.RawHeads, 16);
            Trim(s.Segments, 4);
            Trim(s.EventDrafts, 32);
            Trim(s.BeamsScratch, 16);
            if (isPooled)
            {
                s._inUse = false;
            }
            static void Trim<T>(List<T> list, int defCap)
            {
                list.Clear();
                if (list.Capacity > MaxCap)
                {
                    list.Capacity = defCap;
                }
            }
        }

        public void ResetMeasureAlterations()
        {
            if (++_curStamp == int.MaxValue)
            {
                Array.Clear(_stamp);
                _curStamp = 1;
            }
        }

        public bool TryGetMeasureAlteration(int dIdx, out int alt)
        {
            int slot = dIdx + Offset;
            bool hit = (uint)slot < TableSize && _stamp[slot] == _curStamp;
            alt = hit ? _vals[slot] : 0;
            return hit;
        }

        public void SetMeasureAlteration(int dIdx, sbyte alt)
        {
            int slot = dIdx + Offset;
            if ((uint)slot < TableSize)
            {
                (_stamp[slot], _vals[slot]) = (_curStamp, alt);
            }
        }
    }
}
