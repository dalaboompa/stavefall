using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Stavefall.Core.Models;

namespace Stavefall.Core.Notation;

/// <summary>Quantizes a <see cref="SongModel"/> into a grand-staff <see cref="QuantizedScore"/>.</summary>
public static class SheetMusicQuantizer
{
    private static readonly int[] NaturalPitchClasses = [0, 2, 4, 5, 7, 9, 11];
    private static readonly int[] SharpOrderLetters = [3, 0, 4, 1, 5, 2, 6];
    private static readonly int[] FlatOrderLetters = [6, 2, 5, 1, 4, 0, 3];
    private static readonly int[] NaturalLetterForPitchClass = [0, -1, 1, -1, 2, 3, -1, 4, -1, 5, -1, 6];
    private static readonly sbyte[] KeyAltsLut = BuildKeyAltsLut();
    private static readonly PitchSpelling[] SpellingLut = BuildSpellingLut();
    private static readonly PitchSpelling[] MinorSpellingLut = BuildMinorSpellingLut();

    /// <summary>Quantizes <paramref name="song"/> using each note's <see cref="SongNote.DefaultHand"/>.</summary>
    public static QuantizedScore Quantize(SongModel song, QuantizationGrid grid = QuantizationGrid.Sixteenth, IReadOnlyDictionary<int, byte>? noteFingeringsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (notes.Length == 0)
        {
            return QuantizeFromSpan(song, ReadOnlySpan<HandAssignment>.Empty, grid, noteFingeringsOverride);
        }

        HandAssignment[] rented = ArrayPool<HandAssignment>.Shared.Rent(notes.Length);
        try
        {
            for (int i = 0; i < notes.Length; i++)
            {
                rented[i] = notes[i].DefaultHand;
            }
            return QuantizeFromSpan(song, rented.AsSpan(0, notes.Length), grid, noteFingeringsOverride);
        }
        finally { ArrayPool<HandAssignment>.Shared.Return(rented, clearArray: false); }
    }

    /// <summary>Quantizes <paramref name="song"/> using an explicit per-note <paramref name="noteHands"/> list.</summary>
    public static QuantizedScore Quantize(SongModel song, IReadOnlyList<HandAssignment> noteHands, QuantizationGrid grid = QuantizationGrid.Sixteenth, IReadOnlyDictionary<int, byte>? noteFingeringsOverride = null)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(noteHands);
        int expectedCount = song.NotesSpan.Length;
        if (noteHands.Count != expectedCount)
        {
            throw new ArgumentException($"Expected {expectedCount} hand assignments to match song notes, got {noteHands.Count}.", nameof(noteHands));
        }
        if (noteHands is HandAssignment[] arr)
        {
            return QuantizeFromSpan(song, arr.AsSpan(), grid, noteFingeringsOverride);
        }
        if (noteHands is List<HandAssignment> list)
        {
            return QuantizeFromSpan(song, CollectionsMarshal.AsSpan(list), grid, noteFingeringsOverride);
        }
        if (expectedCount == 0)
        {
            return QuantizeFromSpan(song, ReadOnlySpan<HandAssignment>.Empty, grid, noteFingeringsOverride);
        }

        HandAssignment[] buffer = ArrayPool<HandAssignment>.Shared.Rent(expectedCount);
        try
        {
            for (int i = 0; i < expectedCount; i++)
            {
                buffer[i] = noteHands[i];
            }
            return QuantizeFromSpan(song, buffer.AsSpan(0, expectedCount), grid, noteFingeringsOverride);
        }
        finally { ArrayPool<HandAssignment>.Shared.Return(buffer, clearArray: false); }
    }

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
        int ppqn = Math.Max(1, song.Ppqn);
        double ticksPerSlot = Math.Max(1.0, ppqn * 4.0 / (int)grid);

        int[] slotsPerMeasure = ArrayPool<int>.Shared.Rent(measureCount);
        int[] trebleCounts = ArrayPool<int>.Shared.Rent(measureCount);
        int[] bassCounts = ArrayPool<int>.Shared.Rent(measureCount);
        int[] trebleOffsets = ArrayPool<int>.Shared.Rent(measureCount);
        int[] bassOffsets = ArrayPool<int>.Shared.Rent(measureCount);
        TaggedPlacement[] tempPlacements = ArrayPool<TaggedPlacement>.Shared.Rent(Math.Max(1, notes.Length));
        NotePlacement[]? sortedPlacements = null;
        QuantizerScratch scratch = QuantizerScratch.Acquire(out bool scratchPooled);

        try
        {
            trebleCounts.AsSpan(0, measureCount).Clear();
            bassCounts.AsSpan(0, measureCount).Clear();
            scratch.TrebleTieCarry.Clear();
            scratch.BassTieCarry.Clear();

            for (int m = 0; m < measureCount; m++)
            {
                slotsPerMeasure[m] = RoundClampedSlots(bars[m].LengthTicks / ticksPerSlot);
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
                double rawStartSlot = Math.Round((note.StartTick - bars[targetM].StartTick) / ticksPerSlot, MidpointRounding.AwayFromZero);
                int slot = rawStartSlot >= int.MaxValue ? int.MaxValue : rawStartSlot <= 0.0 ? 0 : (int)rawStartSlot;

                if (slot >= slotsPerMeasure[targetM])
                {
                    if (targetM + 1 < measureCount)
                    {
                        targetM++;
                        slot = 0;
                    }
                    else
                    {
                        slot = slotsPerMeasure[targetM] - 1;
                    }
                }

                int rawSlots = RoundClampedSlots(Math.Max(0L, note.DurationTicks) / ticksPerSlot);
                var placement = new NotePlacement(i, Math.Clamp(note.NoteNumber, 0, 127), hand, slot, rawSlots, note.EndTick, false);
                bool isBass = hand == HandAssignment.Left;
                tempPlacements[placedCount++] = new TaggedPlacement(targetM, isBass, placement);
                if (isBass)
                {
                    bassCounts[targetM]++;
                }
                else
                {
                    trebleCounts[targetM]++;
                }
            }

            int runningOffset = 0;
            for (int m = 0; m < measureCount; m++)
            {
                trebleOffsets[m] = runningOffset;
                runningOffset += trebleCounts[m];
                bassOffsets[m] = runningOffset;
                runningOffset += bassCounts[m];
            }

            sortedPlacements = ArrayPool<NotePlacement>.Shared.Rent(Math.Max(1, placedCount));
            for (int i = 0; i < placedCount; i++)
            {
                TaggedPlacement tp = tempPlacements[i];
                ref int offsetRef = ref tp.IsBass ? ref bassOffsets[tp.MeasureIndex] : ref trebleOffsets[tp.MeasureIndex];
                sortedPlacements[offsetRef++] = tp.Placement;
            }

            for (int m = 0; m < measureCount; m++)
            {
                trebleOffsets[m] -= trebleCounts[m];
                bassOffsets[m] -= bassCounts[m];
            }

            var measures = new QuantizedMeasure[measureCount];
            int totalNoteheads = 0, prevNum = 0, prevDen = 0, keyCursor = 0;
            sbyte prevFifths = 0;
            ReadOnlySpan<KeySignatureChange> keySigs = song.KeySignaturesSpan;

            for (int m = 0; m < measureCount; m++)
            {
                BarMarker bar = bars[m];
                int barSlots = slotsPerMeasure[m];
                while (keyCursor + 1 < keySigs.Length && keySigs[keyCursor + 1].Tick <= bar.StartTick)
                {
                    keyCursor++;
                }

                bool hasKey = keySigs.Length > 0 && keySigs[keyCursor].Tick <= bar.StartTick;
                sbyte keyFifths = hasKey ? (sbyte)Math.Clamp((int)keySigs[keyCursor].Fifths, -7, 7) : (sbyte)0;
                bool keyIsMinor = hasKey && keySigs[keyCursor].IsMinor;
                bool showTimeSig = m == 0 || bar.Numerator != prevNum || bar.Denominator != prevDen;
                bool showKeySig = (m == 0 && keyFifths != 0) || (m > 0 && keyFifths != prevFifths);
                int beatSlots = ComputeBeatSlots(bar.Numerator, bar.Denominator, grid);
                bool hasNext = m + 1 < measureCount;

                IReadOnlyDictionary<int, byte>? effectiveFingerings = noteFingeringsOverride ?? song.NoteFingerings;
                (QuantizedChordEvent[] trebleEvents, QuantizedBeamGroup[] trebleBeams, int trebleHeads) = QuantizeStaff(
                    bar, barSlots, ticksPerSlot, beatSlots, grid, StaffKind.Treble, keyFifths, keyIsMinor, effectiveFingerings,
                    sortedPlacements, trebleOffsets[m], trebleCounts[m], scratch.TrebleTieCarry, hasNext, scratch);
                (QuantizedChordEvent[] bassEvents, QuantizedBeamGroup[] bassBeams, int bassHeads) = QuantizeStaff(
                    bar, barSlots, ticksPerSlot, beatSlots, grid, StaffKind.Bass, keyFifths, keyIsMinor, effectiveFingerings,
                    sortedPlacements, bassOffsets[m], bassCounts[m], scratch.BassTieCarry, hasNext, scratch);

                totalNoteheads += trebleHeads + bassHeads;
                measures[m] = new QuantizedMeasure(
                    bar.BarNumber, bar.StartTick, bar.LengthTicks, bar.StartTimeMs, bar.EndTimeMs,
                    bar.Numerator, bar.Denominator, showTimeSig, keyFifths, m == 0 ? (sbyte)0 : prevFifths,
                    keyIsMinor, showKeySig, barSlots, ticksPerSlot, trebleEvents, bassEvents, trebleBeams, bassBeams);

                prevNum = bar.Numerator;
                prevDen = bar.Denominator;
                prevFifths = keyFifths;
            }

            return new QuantizedScore(song.Id, song.Title, grid, song.DurationMs, measures, totalNoteheads);
        }
        finally
        {
            QuantizerScratch.Release(scratch, scratchPooled);
            ArrayPool<int>.Shared.Return(slotsPerMeasure, clearArray: false);
            ArrayPool<int>.Shared.Return(trebleCounts, clearArray: false);
            ArrayPool<int>.Shared.Return(bassCounts, clearArray: false);
            ArrayPool<int>.Shared.Return(trebleOffsets, clearArray: false);
            ArrayPool<int>.Shared.Return(bassOffsets, clearArray: false);
            ArrayPool<TaggedPlacement>.Shared.Return(tempPlacements, clearArray: false);
            if (sortedPlacements is not null)
            {
                ArrayPool<NotePlacement>.Shared.Return(sortedPlacements, clearArray: false);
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
        BarMarker bar, int barSlots, double ticksPerSlot, int beatSlots, QuantizationGrid grid, StaffKind staff, sbyte keyFifths, bool keyIsMinor,
        IReadOnlyDictionary<int, byte>? noteFingerings, NotePlacement[] sortedPlacements, int offset, int count, List<NotePlacement> tieCarry, bool hasNextMeasure, QuantizerScratch scratch)
    {
        scratch.CurrentBucket.Clear();
        for (int k = 0; k < count; k++)
        {
            scratch.CurrentBucket.Add(sortedPlacements[offset + k]);
        }
        for (int k = 0; k < tieCarry.Count; k++)
        {
            scratch.CurrentBucket.Add(tieCarry[k]);
        }
        tieCarry.Clear();
        return BuildStaffEvents(bar, barSlots, ticksPerSlot, beatSlots, grid, staff, keyFifths, keyIsMinor, noteFingerings, scratch.CurrentBucket, hasNextMeasure ? tieCarry : null, scratch);
    }

    private static int RoundClampedSlots(double value)
    {
        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        return rounded >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)rounded);
    }

    private static int ComputeStaffStepInternal(int midiNoteNumber, StaffKind staff, sbyte keyFifths, bool keyIsMinor, out int letter, out int alteration, out int octave)
    {
        int clampedPitch = Math.Clamp(midiNoteNumber, 0, 127);
        int clampedFifths = Math.Clamp((int)keyFifths, -7, 7);
        PitchSpelling[] table = keyIsMinor ? MinorSpellingLut : SpellingLut;
        PitchSpelling spelling = table[(clampedFifths + 7) * 12 + (clampedPitch % 12)];
        letter = spelling.Letter;
        alteration = spelling.Alteration;
        octave = (clampedPitch / 12) - 1 + spelling.OctaveDelta;
        int diatonicIdx = octave * 7 + letter;
        return staff == StaffKind.Treble ? diatonicIdx - 30 : diatonicIdx - 18;
    }

    private static sbyte[] BuildKeyAltsLut()
    {
        var lut = new sbyte[15 * 7];
        for (int fifths = -7; fifths <= 7; fifths++)
        {
            int row = (fifths + 7) * 7;
            int[] order = fifths >= 0 ? SharpOrderLetters : FlatOrderLetters;
            sbyte alt = fifths >= 0 ? (sbyte)1 : (sbyte)-1;
            for (int i = 0; i < Math.Abs(fifths); i++)
            {
                lut[row + order[i]] = alt;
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
                bool matchedKey = false;
                for (int l = 0; l < 7; l++)
                {
                    int alt = KeyAltsLut[keyRow + l], rawPc = NaturalPitchClasses[l] + alt;
                    if (((rawPc % 12) + 12) % 12 == pc)
                    {
                        lut[outRow + pc] = new PitchSpelling((sbyte)l, (sbyte)alt, rawPc >= 12 ? (sbyte)-1 : rawPc < 0 ? (sbyte)1 : (sbyte)0);
                        matchedKey = true;
                        break;
                    }
                }

                if (!matchedKey)
                {
                    int naturalLetter = NaturalLetterForPitchClass[pc];
                    lut[outRow + pc] = naturalLetter >= 0
                        ? new PitchSpelling((sbyte)naturalLetter, 0, 0)
                        : fifths >= 0
                            ? new PitchSpelling((sbyte)NaturalLetterForPitchClass[(pc + 11) % 12], 1, 0)
                            : new PitchSpelling((sbyte)NaturalLetterForPitchClass[(pc + 1) % 12], -1, 0);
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
            int keyRow = (fifths + 7) * 7, outRow = (fifths + 7) * 12;
            int minorTonicLetter = (((fifths + 7) * 4 + 5) % 7 + 7) % 7;
            for (int stepOffset = 5; stepOffset <= 6; stepOffset++)
            {
                int letter = (minorTonicLetter + stepOffset) % 7;
                int raisedAlt = KeyAltsLut[keyRow + letter] + 1;
                if (raisedAlt <= 1)
                {
                    int rawPc = NaturalPitchClasses[letter] + raisedAlt;
                    int pc = ((rawPc % 12) + 12) % 12;
                    sbyte octDelta = rawPc >= 12 ? (sbyte)-1 : rawPc < 0 ? (sbyte)1 : (sbyte)0;
                    lut[outRow + pc] = new PitchSpelling((sbyte)letter, (sbyte)raisedAlt, octDelta);
                }
            }
        }

        return lut;
    }

    private const int MaxFallbackBarCount = 100_000;

    private static ReadOnlySpan<BarMarker> ResolveBars(SongModel song, out BarMarker[]? rentedBars)
    {
        if (song.BarsSpan.Length > 0)
        {
            rentedBars = null;
            return song.BarsSpan;
        }
        if (song.NotesSpan.Length == 0)
        {
            rentedBars = null;
            return ReadOnlySpan<BarMarker>.Empty;
        }

        long barTicks = 4L * Math.Max(1, song.Ppqn);
        long totalTicks = Math.Max(barTicks, song.TotalTicks);
        long rawCount = (totalTicks / barTicks) + (totalTicks % barTicks > 0 ? 1L : 0L);
        int count = (int)Math.Min(rawCount, MaxFallbackBarCount);
        long cappedTotalTicks = Math.Min(totalTicks, (long)count * barTicks);
        rentedBars = ArrayPool<BarMarker>.Shared.Rent(count);
        long tick = 0;
        for (int i = 0; i < count; i++)
        {
            long len = Math.Min(barTicks, cappedTotalTicks - tick);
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

    private static int ComputeBeatSlots(int numerator, int denominator, QuantizationGrid grid)
        => numerator >= 6 && numerator % 3 == 0 && denominator == 8
            ? Math.Max(1, 3 * (int)grid / 8)
            : Math.Max(1, (int)grid / Math.Max(1, denominator));

    private static (QuantizedChordEvent[] Events, QuantizedBeamGroup[] Beams, int NoteheadCount) BuildStaffEvents(
        BarMarker bar, int slotsPerMeasure, double ticksPerSlot, int beatSlots, QuantizationGrid grid, StaffKind staff, sbyte keyFifths, bool keyIsMinor,
        IReadOnlyDictionary<int, byte>? noteFingerings, List<NotePlacement> bucket, List<NotePlacement>? nextMeasureBucket, QuantizerScratch scratch)
    {
        if (bucket.Count == 0)
        {
            var wholeRest = new QuantizedChordEvent(true, true, 0, slotsPerMeasure, bar.StartTimeMs, bar.EndTimeMs, NoteDurationKind.Whole, false, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>());
            return ([wholeRest], Array.Empty<QuantizedBeamGroup>(), 0);
        }

        CollectionsMarshal.AsSpan(bucket).Sort(NotePlacementComparer.Instance);
        List<(int Slot, int StartIdx, int Count)> slotStarts = scratch.SlotStarts;
        slotStarts.Clear();
        int idx = 0;
        while (idx < bucket.Count)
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
        List<ChordEventDraft> eventDrafts = scratch.EventDrafts;
        eventDrafts.Clear();
        List<NotePlacement> distinctNotes = scratch.DistinctNotes;
        List<RawNoteheadDraft> rawHeads = scratch.RawHeads;
        List<(int Slots, NoteDurationKind Kind, bool IsDotted)> segments = scratch.Segments;

        int noteheadTotal = 0, cursorSlot = 0;
        long barEndTick = bar.StartTick + bar.LengthTicks;

        for (int g = 0; g < slotStarts.Count; g++)
        {
            (int slot, int startIdx, int count) = slotStarts[g];
            if (slot > cursorSlot)
            {
                EmitRestSpan(eventDrafts, bar, slotsPerMeasure, beatSlots, grid, cursorSlot, slot);
                cursorSlot = slot;
            }

            int nextSlot = g + 1 < slotStarts.Count ? slotStarts[g + 1].Slot : slotsPerMeasure;
            int maxAvailable = Math.Max(1, nextSlot - slot);
            int maxDesired = 1;
            distinctNotes.Clear();

            for (int k = 0; k < count; k++)
            {
                NotePlacement candidate = bucket[startIdx + k];
                if (candidate.DesiredSlots > maxDesired)
                {
                    maxDesired = candidate.DesiredSlots;
                }
                int dCount = distinctNotes.Count;
                if (dCount > 0 && distinctNotes[dCount - 1].MidiNoteNumber == candidate.MidiNoteNumber)
                {
                    if (!candidate.IsTiedFromPrevious && distinctNotes[dCount - 1].IsTiedFromPrevious)
                    {
                        distinctNotes[dCount - 1] = candidate;
                    }
                }
                else
                {
                    distinctNotes.Add(candidate);
                }
            }

            int chordSlots = Math.Min(maxDesired, maxAvailable);
            bool canCrossBarline = nextSlot == slotsPerMeasure && nextMeasureBucket is not null && maxDesired > maxAvailable;
            bool tiesAcrossBarline = false;

            rawHeads.Clear();
            for (int k = 0; k < distinctNotes.Count; k++)
            {
                NotePlacement p = distinctNotes[k];
                bool isTiedOut = canCrossBarline && ((double)p.EndTick - barEndTick) >= ticksPerSlot * 0.5;
                if (isTiedOut)
                {
                    tiesAcrossBarline = true;
                    nextMeasureBucket!.Add(new NotePlacement(p.SongNoteIndex, p.MidiNoteNumber, p.Hand, 0, RoundClampedSlots(((double)p.EndTick - barEndTick) / ticksPerSlot), p.EndTick, true));
                }

                int step = ComputeStaffStepInternal(p.MidiNoteNumber, staff, keyFifths, keyIsMinor, out int letter, out int alt, out int octave);
                int diatonicIndex = octave * 7 + letter;
                int activeAlt = scratch.TryGetMeasureAlteration(diatonicIndex, out int prevAlt) ? prevAlt : keyAlts[letter];
                AccidentalKind accidental = AccidentalKind.None;
                if (!p.IsTiedFromPrevious && activeAlt != alt)
                {
                    accidental = alt switch
                    {
                        1 => AccidentalKind.Sharp,
                        -1 => AccidentalKind.Flat,
                        _ => AccidentalKind.Natural
                    };
                    scratch.SetMeasureAlteration(diatonicIndex, (sbyte)alt);
                }

                rawHeads.Add(new RawNoteheadDraft(p.SongNoteIndex, p.MidiNoteNumber, p.Hand, step, accidental, p.IsTiedFromPrevious, isTiedOut));
            }

            CollectionsMarshal.AsSpan(rawHeads).Sort(RawNoteheadComparer.Instance);
            DecomposeSlots(chordSlots, grid, segments);
            bool multiSeg = segments.Count > 1;
            var firstHeads = new QuantizedNotehead[rawHeads.Count];
            bool prevDisplaced = false, anyTiedFromPrevious = false;
            for (int k = 0; k < rawHeads.Count; k++)
            {
                RawNoteheadDraft raw = rawHeads[k];
                anyTiedFromPrevious |= raw.IsTiedIn;
                bool displace = k > 0 && raw.StaffStep - firstHeads[k - 1].StaffStep <= 1 && !prevDisplaced;
                prevDisplaced = displace;
                byte? fingering = null;
                if (!raw.IsTiedIn && noteFingerings is not null && noteFingerings.TryGetValue(raw.SongNoteIndex, out byte rawFingering) && rawFingering is >= 1 and <= 5)
                {
                    fingering = rawFingering;
                }
                firstHeads[k] = new QuantizedNotehead(raw.SongNoteIndex, raw.MidiNoteNumber, raw.Hand, raw.StaffStep, raw.Accidental, displace)
                {
                    IsTiedFromPrevious = raw.IsTiedIn,
                    IsTiedToNext = multiSeg || raw.IsTiedOut,
                    Fingering = fingering
                };
            }

            int minStep = firstHeads[0].StaffStep, maxStep = firstHeads[^1].StaffStep;
            StemDirection stemDir = (minStep + maxStep) >= 8 ? StemDirection.Down : StemDirection.Up;
            int segCursor = slot;
            for (int s = 0; s < segments.Count; s++)
            {
                (int segSlots, NoteDurationKind durKind, bool isDotted) = segments[s];
                bool isFirstSeg = s == 0, isLastSeg = s == segments.Count - 1;
                QuantizedNotehead[] segHeads = firstHeads;
                if (!isFirstSeg)
                {
                    segHeads = new QuantizedNotehead[firstHeads.Length];
                    for (int k = 0; k < firstHeads.Length; k++)
                    {
                        segHeads[k] = firstHeads[k] with
                        {
                            Accidental = AccidentalKind.None,
                            IsTiedFromPrevious = true,
                            IsTiedToNext = !isLastSeg || rawHeads[k].IsTiedOut,
                            Fingering = null
                        };
                    }
                }

                eventDrafts.Add(new ChordEventDraft(
                    false, false, segCursor, segSlots, SlotToMs(bar, slotsPerMeasure, segCursor), SlotToMs(bar, slotsPerMeasure, segCursor + segSlots),
                    durKind, isDotted, isFirstSeg ? anyTiedFromPrevious : true, isLastSeg ? tiesAcrossBarline : true,
                    stemDir, minStep, maxStep, -1, segHeads));
                noteheadTotal += segHeads.Length;
                segCursor += segSlots;
            }

            cursorSlot = slot + chordSlots;
        }

        if (cursorSlot < slotsPerMeasure)
        {
            EmitRestSpan(eventDrafts, bar, slotsPerMeasure, beatSlots, grid, cursorSlot, slotsPerMeasure);
        }

        List<QuantizedBeamGroup> beamsScratch = scratch.BeamsScratch;
        beamsScratch.Clear();
        Span<ChordEventDraft> draftSpan = CollectionsMarshal.AsSpan(eventDrafts);
        ComputeBeamGroups(draftSpan, beatSlots, beamsScratch);

        var events = new QuantizedChordEvent[draftSpan.Length];
        for (int i = 0; i < draftSpan.Length; i++)
        {
            ref readonly ChordEventDraft d = ref draftSpan[i];
            events[i] = new QuantizedChordEvent(d.IsRest, d.IsWholeMeasureRest, d.StartSlot, d.SlotLength, d.StartTimeMs, d.EndTimeMs, d.DurationKind, d.IsDotted, d.IsTiedFromPrevious, d.IsTiedToNext, d.StemDirection, d.MinStaffStep, d.MaxStaffStep, d.BeamGroupId, d.Noteheads);
        }

        return (events, beamsScratch.Count == 0 ? Array.Empty<QuantizedBeamGroup>() : beamsScratch.ToArray(), noteheadTotal);
    }

    private static void EmitRestSpan(List<ChordEventDraft> events, BarMarker bar, int slotsPerMeasure, int beatSlots, QuantizationGrid grid, int startSlot, int endSlot)
    {
        int unitsPerSlot = 32 / (int)grid, cur = startSlot;
        while (cur < endSlot)
        {
            int rem = endSlot - cur, offsetInBeat = cur % beatSlots;
            int maxChunk = offsetInBeat != 0 ? Math.Min(rem, beatSlots - offsetInBeat) : cur % (beatSlots * 2) == 0 ? rem : Math.Min(rem, beatSlots);
            (int chosenSlots, NoteDurationKind kind, bool isDotted) = PickLargestStandardChunk(maxChunk, unitsPerSlot);
            events.Add(new ChordEventDraft(true, false, cur, chosenSlots, SlotToMs(bar, slotsPerMeasure, cur), SlotToMs(bar, slotsPerMeasure, cur + chosenSlots), kind, isDotted, false, false, StemDirection.Up, 0, 0, -1, Array.Empty<QuantizedNotehead>()));
            cur += chosenSlots;
        }
    }

    private static void DecomposeSlots(int totalSlots, QuantizationGrid grid, List<(int Slots, NoteDurationKind Kind, bool IsDotted)> result)
    {
        result.Clear();
        int unitsPerSlot = 32 / (int)grid, rem = Math.Max(1, totalSlots);
        while (rem > 0)
        {
            (int chosenSlots, NoteDurationKind kind, bool isDotted) = PickLargestStandardChunk(rem, unitsPerSlot);
            result.Add((chosenSlots, kind, isDotted));
            rem -= chosenSlots;
        }
    }

    private static (int Slots, NoteDurationKind Kind, bool IsDotted) PickLargestStandardChunk(int maxSlots, int unitsPerSlot)
    {
        int safeUnits = Math.Max(1, unitsPerSlot);
        int clamped = Math.Clamp(maxSlots, 1, 32 / safeUnits);
        int topBit = 1 << (31 - BitOperations.LeadingZeroCount((uint)clamped));
        int halfBit = topBit >> 1;
        bool isDotted = halfBit > 0 && clamped >= topBit + halfBit && (topBit * safeUnits) < 32;
        return (isDotted ? topBit + halfBit : topBit, (NoteDurationKind)(32 / (topBit * safeUnits)), isDotted);
    }

    private static void ComputeBeamGroups(Span<ChordEventDraft> events, int beatSlots, List<QuantizedBeamGroup> beams)
    {
        int groupId = 0, i = 0, safeBeatSlots = Math.Max(1, beatSlots);
        while (i < events.Length)
        {
            if (!IsBeamable(in events[i]))
            {
                i++;
                continue;
            }
            int beatIndex = events[i].StartSlot / safeBeatSlots, start = i, minStep = events[i].MinStaffStep, maxStep = events[i].MaxStaffStep, maxBeams = BeamCountForDuration(events[i].DurationKind), end = i + 1;
            while (end < events.Length && IsBeamable(in events[end]) && events[end].StartSlot / safeBeatSlots == beatIndex)
            {
                minStep = Math.Min(minStep, events[end].MinStaffStep);
                maxStep = Math.Max(maxStep, events[end].MaxStaffStep);
                maxBeams = Math.Max(maxBeams, BeamCountForDuration(events[end].DurationKind));
                end++;
            }

            if (end - start >= 2)
            {
                StemDirection unifiedStem = (minStep + maxStep) >= 8 ? StemDirection.Down : StemDirection.Up;
                for (int k = start; k < end; k++)
                {
                    events[k].BeamGroupId = groupId;
                    events[k].StemDirection = unifiedStem;
                }
                beams.Add(new QuantizedBeamGroup(groupId++, maxBeams, unifiedStem, start, end - 1));
            }

            i = end;
        }
    }

    private static bool IsBeamable(in ChordEventDraft evt) => !evt.IsRest && evt.DurationKind is NoteDurationKind.Eighth or NoteDurationKind.Sixteenth or NoteDurationKind.ThirtySecond;
    private static int BeamCountForDuration(NoteDurationKind kind) => kind switch { NoteDurationKind.Eighth => 1, NoteDurationKind.Sixteenth => 2, NoteDurationKind.ThirtySecond => 3, _ => 0 };
    private static double SlotToMs(BarMarker bar, int slotsPerMeasure, int slot) => bar.StartTimeMs + (bar.EndTimeMs - bar.StartTimeMs) * Math.Clamp((double)slot / Math.Max(1, slotsPerMeasure), 0.0, 1.0);

    private readonly record struct PitchSpelling(sbyte Letter, sbyte Alteration, sbyte OctaveDelta);
    private readonly record struct NotePlacement(int SongNoteIndex, int MidiNoteNumber, HandAssignment Hand, int StartSlot, int DesiredSlots, long EndTick, bool IsTiedFromPrevious);
    private readonly record struct TaggedPlacement(int MeasureIndex, bool IsBass, NotePlacement Placement);
    private readonly record struct RawNoteheadDraft(int SongNoteIndex, int MidiNoteNumber, HandAssignment Hand, int StaffStep, AccidentalKind Accidental, bool IsTiedIn, bool IsTiedOut);

    private struct ChordEventDraft(
        bool isRest, bool isWholeMeasureRest, int startSlot, int slotLength, double startTimeMs, double endTimeMs,
        NoteDurationKind durationKind, bool isDotted, bool isTiedFromPrevious, bool isTiedToNext,
        StemDirection stemDirection, int minStaffStep, int maxStaffStep, int beamGroupId, QuantizedNotehead[] noteheads)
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
        private const int AlterationTableSize = 80, DiatonicOffset = 8, MaxRetainedCapacity = 4096;
        [ThreadStatic] private static QuantizerScratch? t_instance;
        private bool _inUse;
        private readonly int[] _alteredStamp = new int[AlterationTableSize];
        private readonly sbyte[] _alteredValues = new sbyte[AlterationTableSize];
        private int _currentStamp = 1;

        public List<NotePlacement> CurrentBucket { get; } = new(64);
        public List<NotePlacement> TrebleTieCarry { get; } = new(16);
        public List<NotePlacement> BassTieCarry { get; } = new(16);
        public List<(int Slot, int StartIdx, int Count)> SlotStarts { get; } = new(32);
        public List<NotePlacement> DistinctNotes { get; } = new(16);
        public List<RawNoteheadDraft> RawHeads { get; } = new(16);
        public List<(int Slots, NoteDurationKind Kind, bool IsDotted)> Segments { get; } = new(4);
        public List<ChordEventDraft> EventDrafts { get; } = new(32);
        public List<QuantizedBeamGroup> BeamsScratch { get; } = new(16);

        public static QuantizerScratch Acquire(out bool isPooled)
        {
            QuantizerScratch? existing = t_instance;
            if (existing is not null && !existing._inUse)
            {
                existing._inUse = true;
                isPooled = true;
                return existing;
            }
            if (existing is null)
            {
                var created = new QuantizerScratch { _inUse = true };
                t_instance = created;
                isPooled = true;
                return created;
            }
            isPooled = false;
            return new QuantizerScratch();
        }

        public static void Release(QuantizerScratch scratch, bool isPooled)
        {
            scratch.CurrentBucket.Clear();
            scratch.TrebleTieCarry.Clear();
            scratch.BassTieCarry.Clear();
            scratch.SlotStarts.Clear();
            scratch.DistinctNotes.Clear();
            scratch.RawHeads.Clear();
            scratch.Segments.Clear();
            scratch.EventDrafts.Clear();
            scratch.BeamsScratch.Clear();
            if (!isPooled)
            {
                return;
            }
            if (scratch.CurrentBucket.Capacity > MaxRetainedCapacity || scratch.EventDrafts.Capacity > MaxRetainedCapacity || scratch.SlotStarts.Capacity > MaxRetainedCapacity)
            {
                t_instance = null;
            }
            scratch._inUse = false;
        }

        public void ResetMeasureAlterations()
        {
            if (_currentStamp == int.MaxValue)
            {
                Array.Clear(_alteredStamp);
                _currentStamp = 1;
            }
            else
            {
                _currentStamp++;
            }
        }

        public bool TryGetMeasureAlteration(int diatonicIndex, out int alteration)
        {
            int idx = diatonicIndex + DiatonicOffset;
            if ((uint)idx < AlterationTableSize && _alteredStamp[idx] == _currentStamp)
            {
                alteration = _alteredValues[idx];
                return true;
            }
            alteration = 0;
            return false;
        }

        public void SetMeasureAlteration(int diatonicIndex, sbyte alteration)
        {
            int idx = diatonicIndex + DiatonicOffset;
            if ((uint)idx < AlterationTableSize)
            {
                _alteredStamp[idx] = _currentStamp;
                _alteredValues[idx] = alteration;
            }
        }
    }
}
