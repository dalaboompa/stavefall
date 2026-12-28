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

        int[] intPool = ArrayPool<int>.Shared.Rent(measureCount * 5);
        double[] mTps = ArrayPool<double>.Shared.Rent(measureCount);
        TaggedPlacement[] temp = ArrayPool<TaggedPlacement>.Shared.Rent(Math.Max(1, notes.Length));
        NotePlacement[]? sorted = null;
        byte[]? flatFing = null;
        QuantizerScratch scratch = QuantizerScratch.Acquire(out bool scratchPooled);
        try
        {
            Span<int> slotsPerM = intPool.AsSpan(0, measureCount), trebleCnt = intPool.AsSpan(measureCount, measureCount), bassCnt = intPool.AsSpan(measureCount * 2, measureCount);
            Span<int> trebleOff = intPool.AsSpan(measureCount * 3, measureCount), bassOff = intPool.AsSpan(measureCount * 4, measureCount);
            trebleCnt.Clear();
            bassCnt.Clear();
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

            for (int m = 0; m < measureCount; m++)
            {
                int raw = RoundClampedSlots(bars[m].LengthTicks / baseTps);
                slotsPerM[m] = Math.Min(raw, MaxSlotsPerMeasure);
                mTps[m] = raw > MaxSlotsPerMeasure ? Math.Max(baseTps, (double)bars[m].LengthTicks / MaxSlotsPerMeasure) : baseTps;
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
                double tps = mTps[targetM], rawSlot = Math.Round((note.StartTick - bars[targetM].StartTick) / tps, MidpointRounding.AwayFromZero);
                int slot = rawSlot >= int.MaxValue ? int.MaxValue : rawSlot <= 0.0 ? 0 : (int)rawSlot;
                if (slot >= slotsPerM[targetM])
                {
                    if (targetM + 1 < measureCount)
                    {
                        (targetM, slot, tps) = (targetM + 1, 0, mTps[targetM + 1]);
                    }
                    else
                    {
                        slot = slotsPerM[targetM] - 1;
                    }
                }
                bool isBass = hand == HandAssignment.Left;
                temp[placedCount++] = new TaggedPlacement(targetM, isBass, new NotePlacement(i, Math.Clamp(note.NoteNumber, 0, 127), hand, slot, RoundClampedSlots(Math.Max(0L, note.DurationTicks) / tps), note.EndTick, false));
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
                int beatSlots = bar.Numerator >= 6 && bar.Numerator % 3 == 0 && bar.Denominator == 8 ? Math.Max(1, 3 * (int)grid / 8) : Math.Max(1, (int)grid / Math.Max(1, bar.Denominator));
                double tps = mTps[m], nextTps = hasNext ? mTps[m + 1] : tps;

                (QuantizedChordEvent[] trEv, QuantizedBeamGroup[] trBm, int trH) = QuantizeStaff(bar, slotsPerM[m], tps, nextTps, beatSlots, grid, StaffKind.Treble, keyFifths, keyIsMinor, effFingerings, fingSpan, sorted, trebleOff[m], trebleCnt[m], scratch.TrebleTieCarry, hasNext, scratch);
                (QuantizedChordEvent[] bsEv, QuantizedBeamGroup[] bsBm, int bsH) = QuantizeStaff(bar, slotsPerM[m], tps, nextTps, beatSlots, grid, StaffKind.Bass, keyFifths, keyIsMinor, effFingerings, fingSpan, sorted, bassOff[m], bassCnt[m], scratch.BassTieCarry, hasNext, scratch);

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

    private static (QuantizedChordEvent[] Events, QuantizedBeamGroup[] Beams, int Heads) QuantizeStaff(
        BarMarker bar, int barSlots, double tps, double nextTps, int beatSlots, QuantizationGrid grid, StaffKind staff, sbyte keyFifths, bool keyIsMinor,
        IReadOnlyDictionary<int, byte>? noteFingerings, ReadOnlySpan<byte> flatFingerings, NotePlacement[] sorted, int offset, int count, List<NotePlacement> tieCarry, bool hasNext, QuantizerScratch scratch)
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
        List<(int Slots, NoteDurationKind Kind, bool IsDotted)> segs = scratch.Segments;
        List<NotePlacement>? nextBucket = hasNext ? tieCarry : null;
        int noteheadTotal = 0, cursorSlot = 0;
        long barEndTick = bar.StartTick + bar.LengthTicks;

        for (int g = 0; g < slotStarts.Count; g++)
        {
            (int slot, int startIdx, int grpCount) = slotStarts[g];
            if (slot > cursorSlot)
            {
                EmitRestSpan(drafts, bar, barSlots, beatSlots, grid, cursorSlot, slot);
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
            bool tiesAcrossBar = false;
            rawHeads.Clear();
            for (int k = 0; k < distinct.Count; k++)
            {
                NotePlacement p = distinct[k];
                bool isTiedOut = nextBucket is not null && ((double)p.EndTick - barEndTick) >= tps * 0.5 && (nextSlot == barSlots || !HasLaterSamePitchInMeasure(bucket, slotStarts, g + 1, p.MidiNoteNumber));
                if (isTiedOut)
                {
                    tiesAcrossBar = true;
                    nextBucket!.Add(new NotePlacement(p.SongNoteIndex, p.MidiNoteNumber, p.Hand, 0, RoundClampedSlots(((double)p.EndTick - barEndTick) / nextTps), p.EndTick, true));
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
            DecomposeSlots(chordSlots, grid, segs);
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
                (int segSlots, NoteDurationKind durKind, bool isDotted) = segs[s];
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
                drafts.Add(new ChordEventDraft(false, false, segCursor, segSlots, SlotToMs(bar, barSlots, segCursor), SlotToMs(bar, barSlots, segCursor + segSlots), durKind, isDotted, !firstSeg || anyTiedIn, !lastSeg || tiesAcrossBar, stemDir, minStep, maxStep, -1, segHeads));
                noteheadTotal += segHeads.Length;
                segCursor += segSlots;
            }
            cursorSlot = slot + chordSlots;
        }
        if (cursorSlot < barSlots)
        {
            EmitRestSpan(drafts, bar, barSlots, beatSlots, grid, cursorSlot, barSlots);
        }

        List<QuantizedBeamGroup> beams = scratch.BeamsScratch;
        beams.Clear();
        Span<ChordEventDraft> draftSpan = CollectionsMarshal.AsSpan(drafts);
        ComputeBeamGroups(draftSpan, beatSlots, beams);
        var events = new QuantizedChordEvent[draftSpan.Length];
        for (int i = 0; i < draftSpan.Length; i++)
        {
            ref readonly ChordEventDraft d = ref draftSpan[i];
            events[i] = new QuantizedChordEvent(d.IsRest, d.IsWholeMeasureRest, d.StartSlot, d.SlotLength, d.StartTimeMs, d.EndTimeMs, d.DurationKind, d.IsDotted, d.IsTiedFromPrevious, d.IsTiedToNext, d.StemDirection, d.MinStaffStep, d.MaxStaffStep, d.BeamGroupId, d.Noteheads);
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

    private static void EmitRestSpan(List<ChordEventDraft> events, BarMarker bar, int slotsPerMeasure, int beatSlots, QuantizationGrid grid, int startSlot, int endSlot)
    {
        int u = 32 / (int)grid;
        for (int cur = startSlot; cur < endSlot;)
        {
            int rem = endSlot - cur, offsetInBeat = cur % beatSlots;
            int maxChunk = offsetInBeat != 0 ? Math.Min(rem, beatSlots - offsetInBeat) : cur % (beatSlots * 2) == 0 ? rem : Math.Min(rem, beatSlots);
            (int chosen, NoteDurationKind kind, bool dotted) = PickLargestStandardChunk(maxChunk, u);
            events.Add(new ChordEventDraft(true, false, cur, chosen, SlotToMs(bar, slotsPerMeasure, cur), SlotToMs(bar, slotsPerMeasure, cur + chosen), kind, dotted, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>()));
            cur += chosen;
        }
    }

    private static void DecomposeSlots(int totalSlots, QuantizationGrid grid, List<(int Slots, NoteDurationKind Kind, bool IsDotted)> result)
    {
        result.Clear();
        for (int u = 32 / (int)grid, rem = Math.Max(1, totalSlots); rem > 0;)
        {
            (int chosen, NoteDurationKind kind, bool dotted) = PickLargestStandardChunk(rem, u);
            result.Add((chosen, kind, dotted));
            rem -= chosen;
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

    private struct ChordEventDraft(bool isRest, bool isWholeMeasureRest, int startSlot, int slotLength, double startTimeMs, double endTimeMs, NoteDurationKind durationKind, bool isDotted, bool isTiedFromPrevious, bool isTiedToNext, StemDirection stemDirection, int minStaffStep, int maxStaffStep, int beamGroupId, QuantizedNotehead[] noteheads)
    {
        public bool IsRest = isRest, IsWholeMeasureRest = isWholeMeasureRest, IsDotted = isDotted, IsTiedFromPrevious = isTiedFromPrevious, IsTiedToNext = isTiedToNext;
        public int StartSlot = startSlot, SlotLength = slotLength, MinStaffStep = minStaffStep, MaxStaffStep = maxStaffStep, BeamGroupId = beamGroupId;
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
        public readonly List<(int Slots, NoteDurationKind Kind, bool IsDotted)> Segments = new(4);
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
