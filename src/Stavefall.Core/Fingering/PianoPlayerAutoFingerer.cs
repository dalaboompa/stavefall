using System.Buffers;
using System.Runtime.InteropServices;
using Stavefall.Core.Models;

namespace Stavefall.Core.Fingering;

/// <summary>
/// Generates automatic piano fingerings (<c>1..5</c>) for a <see cref="SongModel"/> using a faithful C# port
/// of the <c>marcomusy/pianoplayer</c> v3.0.2 dynamic finger-velocity optimization algorithm.
/// </summary>
public static class PianoPlayerAutoFingerer
{
    /// <summary>Generates fingerings for <paramref name="song"/> using each note's <see cref="SongNote.DefaultHand"/>.</summary>
    public static AutoFingeringResult Generate(
        SongModel song,
        AutoFingeringOptions? options = null,
        IProgress<AutoFingeringProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (notes.Length == 0)
        {
            return Generate(song, ReadOnlySpan<HandAssignment>.Empty, options, progress, cancellationToken);
        }

        HandAssignment[] rented = ArrayPool<HandAssignment>.Shared.Rent(notes.Length);
        try
        {
            for (int i = 0; i < notes.Length; i++)
            {
                rented[i] = notes[i].DefaultHand;
            }
            return Generate(song, rented.AsSpan(0, notes.Length), options, progress, cancellationToken);
        }
        finally
        {
            ArrayPool<HandAssignment>.Shared.Return(rented, clearArray: false);
        }
    }

    /// <summary>Generates fingerings for <paramref name="song"/> using an explicit per-note <paramref name="handAssignments"/> list.</summary>
    public static AutoFingeringResult Generate(
        SongModel song,
        IReadOnlyList<HandAssignment> handAssignments,
        AutoFingeringOptions? options = null,
        IProgress<AutoFingeringProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(handAssignments);

        int expectedCount = song.NotesSpan.Length;
        if (handAssignments.Count != expectedCount)
        {
            throw new ArgumentException($"Expected {expectedCount} hand assignments to match song notes, got {handAssignments.Count}.", nameof(handAssignments));
        }

        if (handAssignments is HandAssignment[] array)
        {
            return Generate(song, array.AsSpan(), options, progress, cancellationToken);
        }

        if (handAssignments is List<HandAssignment> list)
        {
            return Generate(song, CollectionsMarshal.AsSpan(list), options, progress, cancellationToken);
        }

        if (expectedCount == 0)
        {
            return Generate(song, ReadOnlySpan<HandAssignment>.Empty, options, progress, cancellationToken);
        }

        HandAssignment[] buffer = ArrayPool<HandAssignment>.Shared.Rent(expectedCount);
        try
        {
            for (int i = 0; i < expectedCount; i++)
            {
                buffer[i] = handAssignments[i];
            }
            return Generate(song, buffer.AsSpan(0, expectedCount), options, progress, cancellationToken);
        }
        finally
        {
            ArrayPool<HandAssignment>.Shared.Return(buffer, clearArray: false);
        }
    }

    /// <summary>Generates fingerings for <paramref name="song"/> using resolved per-note <paramref name="handAssignments"/>.</summary>
    public static AutoFingeringResult Generate(
        SongModel song,
        ReadOnlySpan<HandAssignment> handAssignments,
        AutoFingeringOptions? options = null,
        IProgress<AutoFingeringProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (handAssignments.Length != notes.Length)
        {
            throw new ArgumentException($"Expected {notes.Length} hand assignments to match song notes, got {handAssignments.Length}.", nameof(handAssignments));
        }

        cancellationToken.ThrowIfCancellationRequested();
        AutoFingeringOptions normalized = (options ?? new AutoFingeringOptions()).Normalize();
        IReadOnlyDictionary<int, byte>? existing = normalized.ExistingFingerings ?? song.NoteFingerings;

        if (notes.Length == 0)
        {
            return new AutoFingeringResult(
                new Dictionary<int, byte>(0),
                AnnotatedNoteCount: 0,
                AnchoredNoteCount: 0,
                RightHandCount: 0,
                LeftHandCount: 0,
                HandSize: normalized.HandSize,
                Depth: normalized.Depth);
        }

        bool runRight = normalized.HandScope is AutoFingeringHandScope.BothHands or AutoFingeringHandScope.RightOnly;
        bool runLeft = normalized.HandScope is AutoFingeringHandScope.BothHands or AutoFingeringHandScope.LeftOnly;

        int ppqn = Math.Max(1, song.Ppqn);
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        long fallbackBarTicks = 4L * ppqn;

        var rightIndices = new List<int>(runRight ? notes.Length / 2 : 0);
        var leftIndices = new List<int>(runLeft ? notes.Length / 2 : 0);
        var noteBarNumbers = new int[notes.Length];

        int barCursor = 0;
        for (int i = 0; i < notes.Length; i++)
        {
            long startTick = notes[i].StartTick;
            int barNum;
            if (bars.Length > 0)
            {
                while (barCursor + 1 < bars.Length && bars[barCursor + 1].StartTick <= startTick)
                {
                    barCursor++;
                }
                while (barCursor > 0 && bars[barCursor].StartTick > startTick)
                {
                    barCursor--;
                }
                barNum = bars[barCursor].BarNumber;
            }
            else
            {
                barNum = startTick <= 0 ? 1 : 1 + (int)(startTick / fallbackBarTicks);
            }

            noteBarNumbers[i] = barNum;

            HandAssignment hand = handAssignments[i];
            if (hand == HandAssignment.Right && runRight)
            {
                rightIndices.Add(i);
            }
            else if (hand == HandAssignment.Left && runLeft)
            {
                leftIndices.Add(i);
            }
        }

        bool keepAnchors = normalized.ExistingPolicy == ExistingFingeringPolicy.KeepAsAnchors;

        HandSequenceBuild rightBuild = runRight
            ? BuildHandSequence(notes, rightIndices, noteBarNumbers, ppqn, normalized, existing, keepAnchors)
            : HandSequenceBuild.Empty;
        HandSequenceBuild leftBuild = runLeft
            ? BuildHandSequence(notes, leftIndices, noteBarNumbers, ppqn, normalized, existing, keepAnchors)
            : HandSequenceBuild.Empty;

        int totalToProcess = rightBuild.InRangeCount + leftBuild.InRangeCount;

        // Preserve existing valid fingerings outside the targeted hand(s) and bar range.
        var outputFingerings = new Dictionary<int, byte>(notes.Length);
        if (existing is { Count: > 0 })
        {
            foreach (KeyValuePair<int, byte> kvp in existing)
            {
                if ((uint)kvp.Key >= (uint)notes.Length || kvp.Value is < 1 or > 5)
                {
                    continue;
                }

                HandAssignment hand = handAssignments[kvp.Key];
                bool handTargeted = (hand == HandAssignment.Right && runRight) || (hand == HandAssignment.Left && runLeft);
                bool barTargeted = PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[kvp.Key], normalized.StartBar, normalized.EndBar);

                if (!handTargeted || !barTargeted)
                {
                    outputFingerings[kvp.Key] = kvp.Value;
                }
            }
        }

        int rightCount = 0;
        int leftCount = 0;
        int anchoredCount = 0;
        int progressOffset = 0;
        int progressReportStep = Math.Max(1, totalToProcess / 200);
        int lastReportedProcessed = 0;

        if (runRight && rightBuild.Notes.Length > 0)
        {
            var rightOptimizer = new PianoPlayerHandOptimizer(
                HandAssignment.Right,
                normalized.HandSize,
                normalized.Depth,
                normalized.PreservePostureMemory,
                normalized.UseUpstreamChordStretchQuirk);

            Action<int, int, int>? reportRight = progress is null
                ? null
                : (done, handTotal, bar) =>
                {
                    int overallDone = progressOffset + done;
                    if (done == 1 || done == handTotal || overallDone == totalToProcess || (overallDone - lastReportedProcessed) >= progressReportStep)
                    {
                        lastReportedProcessed = overallDone;
                        progress.Report(new AutoFingeringProgress(HandAssignment.Right, overallDone, totalToProcess, bar));
                    }
                };

            PianoPlayerNoteOutput[] rightOutputs = rightOptimizer.Generate(
                rightBuild.Notes,
                normalized.StartBar,
                normalized.EndBar,
                reportRight,
                cancellationToken);

            ApplyHandOutputs(rightOutputs, rightBuild.DuplicateMappings, noteBarNumbers, normalized, outputFingerings, ref rightCount, ref anchoredCount);
            progressOffset += rightBuild.InRangeCount;
        }

        if (runLeft && leftBuild.Notes.Length > 0)
        {
            var leftOptimizer = new PianoPlayerHandOptimizer(
                HandAssignment.Left,
                normalized.HandSize,
                normalized.Depth,
                normalized.PreservePostureMemory,
                normalized.UseUpstreamChordStretchQuirk);

            Action<int, int, int>? reportLeft = progress is null
                ? null
                : (done, handTotal, bar) =>
                {
                    int overallDone = progressOffset + done;
                    if (done == 1 || done == handTotal || overallDone == totalToProcess || (overallDone - lastReportedProcessed) >= progressReportStep)
                    {
                        lastReportedProcessed = overallDone;
                        progress.Report(new AutoFingeringProgress(HandAssignment.Left, overallDone, totalToProcess, bar));
                    }
                };

            PianoPlayerNoteOutput[] leftOutputs = leftOptimizer.Generate(
                leftBuild.Notes,
                normalized.StartBar,
                normalized.EndBar,
                reportLeft,
                cancellationToken);

            ApplyHandOutputs(leftOutputs, leftBuild.DuplicateMappings, noteBarNumbers, normalized, outputFingerings, ref leftCount, ref anchoredCount);
        }

        return new AutoFingeringResult(
            outputFingerings,
            AnnotatedNoteCount: rightCount + leftCount,
            AnchoredNoteCount: anchoredCount,
            RightHandCount: rightCount,
            LeftHandCount: leftCount,
            HandSize: normalized.HandSize,
            Depth: normalized.Depth);
    }

    private static HandSequenceBuild BuildHandSequence(
        ReadOnlySpan<SongNote> notes,
        List<int> handNoteIndices,
        int[] noteBarNumbers,
        int ppqn,
        AutoFingeringOptions options,
        IReadOnlyDictionary<int, byte>? existing,
        bool keepAnchors)
    {
        if (handNoteIndices.Count == 0)
        {
            return HandSequenceBuild.Empty;
        }

        var sequence = new List<PianoPlayerNoteInput>(handNoteIndices.Count);
        List<(int PrimaryNoteIndex, int DuplicateNoteIndex)>? duplicateMappings = null;
        var uniquePitchScratch = new List<int>(8);
        int nextChordId = 0;
        int inRangeCount = 0;
        double stagger = options.ChordNoteStaggerBeats;

        int cursor = 0;
        while (cursor < handNoteIndices.Count)
        {
            long onsetTick = notes[handNoteIndices[cursor]].StartTick;
            int groupEnd = cursor + 1;
            while (groupEnd < handNoteIndices.Count && notes[handNoteIndices[groupEnd]].StartTick == onsetTick)
            {
                groupEnd++;
            }

            uniquePitchScratch.Clear();
            if (groupEnd - cursor == 1)
            {
                uniquePitchScratch.Add(handNoteIndices[cursor]);
            }
            else
            {
                // Deduplicate same-onset, same-pitch unisons (keeping longest duration, tie-breaking on anchor),
                // then sort distinct pitches ascending (low -> high) as expected by PianoPlayerHandOptimizer.
                for (int k = cursor; k < groupEnd; k++)
                {
                    int candidateIdx = handNoteIndices[k];
                    SongNote candidate = notes[candidateIdx];
                    int existingSlot = -1;
                    for (int u = 0; u < uniquePitchScratch.Count; u++)
                    {
                        if (notes[uniquePitchScratch[u]].NoteNumber == candidate.NoteNumber)
                        {
                            existingSlot = u;
                            break;
                        }
                    }

                    if (existingSlot < 0)
                    {
                        uniquePitchScratch.Add(candidateIdx);
                        continue;
                    }

                    int incumbentIdx = uniquePitchScratch[existingSlot];
                    SongNote incumbent = notes[incumbentIdx];
                    byte candidateAnchor = GetAnchor(candidateIdx, existing, keepAnchors);
                    byte incumbentAnchor = GetAnchor(incumbentIdx, existing, keepAnchors);

                    bool replace = candidate.DurationTicks > incumbent.DurationTicks
                        || (candidate.DurationTicks == incumbent.DurationTicks && candidateAnchor != 0 && incumbentAnchor == 0);

                    if (replace)
                    {
                        uniquePitchScratch[existingSlot] = candidateIdx;
                        (duplicateMappings ??= []).Add((candidateIdx, incumbentIdx));
                    }
                    else
                    {
                        (duplicateMappings ??= []).Add((incumbentIdx, candidateIdx));
                    }
                }

                // Insertion sort ascending by (MidiNoteNumber, SourceNoteIndex).
                for (int a = 1; a < uniquePitchScratch.Count; a++)
                {
                    int keyIdx = uniquePitchScratch[a];
                    int keyPitch = notes[keyIdx].NoteNumber;
                    int b = a - 1;
                    while (b >= 0)
                    {
                        int prevIdx = uniquePitchScratch[b];
                        int prevPitch = notes[prevIdx].NoteNumber;
                        if (prevPitch < keyPitch || (prevPitch == keyPitch && prevIdx <= keyIdx))
                        {
                            break;
                        }
                        uniquePitchScratch[b + 1] = prevIdx;
                        b--;
                    }
                    uniquePitchScratch[b + 1] = keyIdx;
                }
            }

            int count = uniquePitchScratch.Count;
            bool isChord = count > 1;
            int chordId = isChord ? nextChordId++ : 0;
            double onsetBeats = onsetTick / (double)ppqn;

            for (int j = 0; j < count; j++)
            {
                int noteIdx = uniquePitchScratch[j];
                SongNote note = notes[noteIdx];
                int barNum = noteBarNumbers[noteIdx];
                bool inRange = PianoPlayerHandOptimizer.IsInBarRange(barNum, options.StartBar, options.EndBar);
                if (inRange)
                {
                    inRangeCount++;
                }

                double durationBeats = Math.Max(0.0, note.DurationTicks / (double)ppqn);
                double staggeredTime = isChord ? onsetBeats - (stagger * (count - j - 1)) : onsetBeats;
                double staggeredDuration = isChord ? durationBeats + (stagger * (count - 1)) : durationBeats;
                byte anchor = inRange ? GetAnchor(noteIdx, existing, keepAnchors) : (byte)0;

                sequence.Add(new PianoPlayerNoteInput(
                    SourceNoteIndex: noteIdx,
                    MidiPitch: note.NoteNumber,
                    KeyPositionCm: PianoPlayerKeyboard.GetKeyPositionCm(note.NoteNumber),
                    IsBlackKey: PianoPlayerKeyboard.IsBlackKey(note.NoteNumber),
                    TimeBeats: staggeredTime,
                    DurationBeats: staggeredDuration,
                    BarNumber: barNum,
                    IsChord: isChord,
                    ChordId: chordId,
                    ChordMemberIndex: j,
                    NotesInChord: count,
                    AnchoredFinger: anchor));
            }

            cursor = groupEnd;
        }

        return new HandSequenceBuild(sequence.ToArray(), duplicateMappings, inRangeCount);
    }

    private static byte GetAnchor(int noteIndex, IReadOnlyDictionary<int, byte>? existing, bool keepAnchors)
        => keepAnchors && existing is not null && existing.TryGetValue(noteIndex, out byte finger) && finger is >= 1 and <= 5
            ? finger
            : (byte)0;

    private static void ApplyHandOutputs(
        PianoPlayerNoteOutput[] outputs,
        List<(int PrimaryNoteIndex, int DuplicateNoteIndex)>? duplicateMappings,
        int[] noteBarNumbers,
        AutoFingeringOptions options,
        Dictionary<int, byte> destination,
        ref int handCount,
        ref int anchoredCount)
    {
        for (int i = 0; i < outputs.Length; i++)
        {
            PianoPlayerNoteOutput item = outputs[i];
            if (!PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[item.SourceNoteIndex], options.StartBar, options.EndBar))
            {
                continue;
            }

            if (item.Finger is < 1 or > 5)
            {
                continue;
            }

            destination[item.SourceNoteIndex] = item.Finger;
            handCount++;
            if (item.IsAnchored)
            {
                anchoredCount++;
            }
        }

        if (duplicateMappings is not null)
        {
            for (int i = duplicateMappings.Count - 1; i >= 0; i--)
            {
                (int primaryIdx, int duplicateIdx) = duplicateMappings[i];
                if (!PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[duplicateIdx], options.StartBar, options.EndBar))
                {
                    continue;
                }

                if (destination.TryGetValue(primaryIdx, out byte finger) && finger is >= 1 and <= 5)
                {
                    destination[duplicateIdx] = finger;
                    handCount++;
                }
            }
        }
    }

    private readonly record struct HandSequenceBuild(
        PianoPlayerNoteInput[] Notes,
        List<(int PrimaryNoteIndex, int DuplicateNoteIndex)>? DuplicateMappings,
        int InRangeCount)
    {
        public static readonly HandSequenceBuild Empty = new([], null, 0);
    }
}
