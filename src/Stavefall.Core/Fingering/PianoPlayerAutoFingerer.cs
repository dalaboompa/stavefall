using Stavefall.Core.Models;

namespace Stavefall.Core.Fingering;

/// <summary>Generates automatic piano fingerings (<c>1..5</c>) for a <see cref="SongModel"/> using a faithful C# port of <c>marcomusy/pianoplayer</c> v3.0.2.</summary>
public static class PianoPlayerAutoFingerer
{
    private const int ParallelHandNoteThreshold = 256;
    private const double HumanizedChordToleranceMs = 15.0;

    /// <summary>Generates fingerings for <paramref name="song"/> using each note's <see cref="SongNote.DefaultHand"/>.</summary>
    public static AutoFingeringResult Generate(SongModel song, AutoFingeringOptions? options = null, IProgress<AutoFingeringProgress>? progress = null, CancellationToken cancellationToken = default)
        => SongTimelineBuilder.WithDefaultHands(song, (options, progress, cancellationToken), static (s, h, st) => Generate(s, h, st.options, st.progress, st.cancellationToken));

    /// <summary>Generates fingerings for <paramref name="song"/> using an explicit per-note <paramref name="handAssignments"/> list.</summary>
    public static AutoFingeringResult Generate(SongModel song, IReadOnlyList<HandAssignment> handAssignments, AutoFingeringOptions? options = null, IProgress<AutoFingeringProgress>? progress = null, CancellationToken cancellationToken = default)
        => SongTimelineBuilder.WithHandsList(song, handAssignments, (options, progress, cancellationToken), static (s, h, st) => Generate(s, h, st.options, st.progress, st.cancellationToken));

    /// <summary>Generates fingerings for <paramref name="song"/> using resolved per-note <paramref name="handAssignments"/>.</summary>
    public static AutoFingeringResult Generate(SongModel song, ReadOnlySpan<HandAssignment> handAssignments, AutoFingeringOptions? options = null, IProgress<AutoFingeringProgress>? progress = null, CancellationToken cancellationToken = default)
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
                0,
                0,
                0,
                0,
                normalized.HandSize,
                normalized.Depth,
                normalized.HandScope,
                normalized.ExistingPolicy,
                normalized.StartBar,
                normalized.EndBar);
        }

        bool runRight = normalized.HandScope is AutoFingeringHandScope.BothHands or AutoFingeringHandScope.RightOnly;
        bool runLeft = normalized.HandScope is AutoFingeringHandScope.BothHands or AutoFingeringHandScope.LeftOnly;
        int ppqn = Math.Max(1, song.Ppqn), barCursor = 0;
        ReadOnlySpan<BarMarker> bars = song.BarsSpan;
        long fallbackBarTicks = 4L * ppqn;
        List<int> rightIndices = new(runRight ? notes.Length / 2 : 0), leftIndices = new(runLeft ? notes.Length / 2 : 0);
        var noteBarNumbers = new int[notes.Length];

        for (int i = 0; i < notes.Length; i++)
        {
            long startTick = notes[i].StartTick;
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
                noteBarNumbers[i] = bars[barCursor].BarNumber;
            }
            else
            {
                noteBarNumbers[i] = startTick <= 0 ? 1 : (int)Math.Min((long)int.MaxValue, 1L + (startTick / fallbackBarTicks));
            }
            if (handAssignments[i] == HandAssignment.Right && runRight)
            {
                rightIndices.Add(i);
            }
            else if (handAssignments[i] == HandAssignment.Left && runLeft)
            {
                leftIndices.Add(i);
            }
        }

        bool keepAnchors = normalized.ExistingPolicy == ExistingFingeringPolicy.KeepAsAnchors;
        HandSequenceBuild rightBuild = runRight ? BuildHandSequence(notes, rightIndices, noteBarNumbers, ppqn, normalized, existing, keepAnchors) : HandSequenceBuild.Empty;
        HandSequenceBuild leftBuild = runLeft ? BuildHandSequence(notes, leftIndices, noteBarNumbers, ppqn, normalized, existing, keepAnchors) : HandSequenceBuild.Empty;
        int totalToProcess = rightBuild.TotalInRange + leftBuild.TotalInRange;

        var outputFingerings = new Dictionary<int, byte>(notes.Length);
        if (existing is { Count: > 0 })
        {
            bool dropIgnored = !keepAnchors && runRight && runLeft;
            foreach (KeyValuePair<int, byte> kvp in existing)
            {
                if ((uint)kvp.Key < (uint)notes.Length && kvp.Value is >= 1 and <= 5)
                {
                    HandAssignment h = handAssignments[kvp.Key];
                    bool targeted = (h == HandAssignment.Right && runRight) || (h == HandAssignment.Left && runLeft) || (h == HandAssignment.Ignored && dropIgnored);
                    if (!targeted || !PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[kvp.Key], normalized.StartBar, normalized.EndBar))
                    {
                        outputFingerings[kvp.Key] = kvp.Value;
                    }
                }
            }
        }

        PianoPlayerNoteOutput[]? rightOutputs = null, leftOutputs = null;
        bool hasRight = runRight && rightBuild.TotalInRange > 0, hasLeft = runLeft && leftBuild.TotalInRange > 0;
        if (hasRight && hasLeft && (rightBuild.Notes.Length + leftBuild.Notes.Length) >= ParallelHandNoteThreshold)
        {
            int step = Math.Max(1, totalToProcess / 200);
            ParallelProgressTracker? tracker = progress is not null ? new ParallelProgressTracker(progress, totalToProcess, step) : null;
            Action<int, int, int>? rhCb = tracker is not null ? tracker.CreateHandCallback(HandAssignment.Right, rightBuild.TotalInRange - rightBuild.InRangeCount) : null;
            Action<int, int, int>? lhCb = tracker is not null ? tracker.CreateHandCallback(HandAssignment.Left, leftBuild.TotalInRange - leftBuild.InRangeCount) : null;
            Parallel.Invoke(
                new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 2 },
                () => rightOutputs = RunHandOptimizer(HandAssignment.Right, normalized, rightBuild.Notes, rhCb, cancellationToken),
                () => leftOutputs = RunHandOptimizer(HandAssignment.Left, normalized, leftBuild.Notes, lhCb, cancellationToken));
        }
        else
        {
            int step = Math.Max(1, totalToProcess / 200);
            if (hasRight)
            {
                rightOutputs = RunHandOptimizer(HandAssignment.Right, normalized, rightBuild.Notes, CreateProgressReporter(HandAssignment.Right, progress, rightBuild, 0, totalToProcess, step), cancellationToken);
            }
            if (hasLeft)
            {
                leftOutputs = RunHandOptimizer(HandAssignment.Left, normalized, leftBuild.Notes, CreateProgressReporter(HandAssignment.Left, progress, leftBuild, hasRight ? rightBuild.TotalInRange : 0, totalToProcess, step), cancellationToken);
            }
        }

        int rightCount = 0, leftCount = 0, anchoredCount = 0;
        if (rightOutputs is not null)
        {
            ApplyHandOutputs(rightOutputs, rightBuild.DuplicateMappings, noteBarNumbers, normalized, outputFingerings, ref rightCount, ref anchoredCount);
        }
        if (leftOutputs is not null)
        {
            ApplyHandOutputs(leftOutputs, leftBuild.DuplicateMappings, noteBarNumbers, normalized, outputFingerings, ref leftCount, ref anchoredCount);
        }
        return new AutoFingeringResult(
            outputFingerings,
            rightCount + leftCount,
            anchoredCount,
            rightCount,
            leftCount,
            normalized.HandSize,
            normalized.Depth,
            normalized.HandScope,
            normalized.ExistingPolicy,
            normalized.StartBar,
            normalized.EndBar);
    }

    private static PianoPlayerNoteOutput[] RunHandOptimizer(HandAssignment hand, AutoFingeringOptions o, PianoPlayerNoteInput[] notes, Action<int, int, int>? cb, CancellationToken ct)
        => new PianoPlayerHandOptimizer(hand, o.HandSize, o.Depth, o.PreservePostureMemory, o.UseUpstreamChordStretchQuirk).Generate(notes, o.StartBar, o.EndBar, cb, ct);

    private static Action<int, int, int>? CreateProgressReporter(HandAssignment hand, IProgress<AutoFingeringProgress>? progress, HandSequenceBuild build, int offset, int total, int step)
    {
        if (progress is null)
        {
            return null;
        }
        int extraDups = build.TotalInRange - build.InRangeCount, lastReported = offset;
        return (done, handTotal, bar) =>
        {
            int overall = offset + done + (done == handTotal ? extraDups : 0);
            if (done == 1 || done == handTotal || overall == total || (overall - lastReported) >= step)
            {
                lastReported = overall;
                progress.Report(new AutoFingeringProgress(hand, overall, total, bar));
            }
        };
    }

    private static HandSequenceBuild BuildHandSequence(
        ReadOnlySpan<SongNote> notes, List<int> handNoteIndices, int[] noteBarNumbers, int ppqn,
        AutoFingeringOptions options, IReadOnlyDictionary<int, byte>? existing, bool keepAnchors)
    {
        if (handNoteIndices.Count == 0)
        {
            return HandSequenceBuild.Empty;
        }
        var sequence = new List<PianoPlayerNoteInput>(handNoteIndices.Count);
        List<(int Primary, int Dup)>? dups = null;
        var scratch = new List<int>(8);
        int nextChordId = 0, inRangeCount = 0, inRangeDupCount = 0;
        double stagger = options.ChordNoteStaggerBeats;

        for (int cursor = 0; cursor < handNoteIndices.Count;)
        {
            SongNote firstNote = notes[handNoteIndices[cursor]];
            long onsetTick = firstNote.StartTick;
            double onsetMs = firstNote.StartTimeMs;
            int groupEnd = cursor + 1;
            while (groupEnd < handNoteIndices.Count)
            {
                SongNote cand = notes[handNoteIndices[groupEnd]];
                if (cand.StartTick == onsetTick)
                {
                    groupEnd++;
                    continue;
                }
                double dtMs = cand.StartTimeMs - onsetMs;
                if (dtMs >= 0.0 && dtMs <= HumanizedChordToleranceMs
                    && cand.NoteNumber != firstNote.NoteNumber
                    && cand.StartTick < firstNote.EndTick
                    && firstNote.DurationMs > 0.0 && dtMs < firstNote.DurationMs * 0.5)
                {
                    groupEnd++;
                    continue;
                }
                break;
            }
            scratch.Clear();
            if (groupEnd - cursor == 1)
            {
                scratch.Add(handNoteIndices[cursor]);
            }
            else
            {
                for (int k = cursor; k < groupEnd; k++)
                {
                    int candIdx = handNoteIndices[k], slot = -1;
                    SongNote cand = notes[candIdx];
                    for (int u = 0; u < scratch.Count; u++)
                    {
                        if (notes[scratch[u]].NoteNumber == cand.NoteNumber)
                        {
                            slot = u;
                            break;
                        }
                    }
                    if (slot < 0)
                    {
                        scratch.Add(candIdx);
                        continue;
                    }
                    int incIdx = scratch[slot];
                    bool candAnc = GetAnchor(candIdx, existing, keepAnchors) != 0, incAnc = GetAnchor(incIdx, existing, keepAnchors) != 0;
                    bool replace = (candAnc && !incAnc) || (candAnc == incAnc && cand.DurationTicks > notes[incIdx].DurationTicks);
                    if (PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[replace ? incIdx : candIdx], options.StartBar, options.EndBar))
                    {
                        inRangeDupCount++;
                    }
                    if (replace)
                    {
                        scratch[slot] = candIdx;
                        (dups ??= []).Add((candIdx, incIdx));
                    }
                    else
                    {
                        (dups ??= []).Add((incIdx, candIdx));
                    }
                }
                for (int a = 1; a < scratch.Count; a++)
                {
                    int keyIdx = scratch[a], keyPitch = notes[keyIdx].NoteNumber, b = a - 1;
                    while (b >= 0 && (notes[scratch[b]].NoteNumber > keyPitch || (notes[scratch[b]].NoteNumber == keyPitch && scratch[b] > keyIdx)))
                    {
                        scratch[b + 1] = scratch[b--];
                    }
                    scratch[b + 1] = keyIdx;
                }
            }

            int count = scratch.Count, chordId = count > 1 ? nextChordId++ : 0;
            bool isChord = count > 1;
            double onsetBeats = onsetTick / (double)ppqn;
            for (int j = 0; j < count; j++)
            {
                int noteIdx = scratch[j], barNum = noteBarNumbers[noteIdx];
                SongNote note = notes[noteIdx];
                bool inRange = PianoPlayerHandOptimizer.IsInBarRange(barNum, options.StartBar, options.EndBar);
                if (inRange)
                {
                    inRangeCount++;
                }
                // Preserve out-of-range existing fingerings as read-only boundary anchors so partial bar ranges connect smoothly at entry and exit barlines.
                byte anchor = inRange ? GetAnchor(noteIdx, existing, keepAnchors) : GetAnchor(noteIdx, existing, keepAnchors: true);
                double durBeats = Math.Max(0.0, note.DurationTicks / (double)ppqn);
                sequence.Add(new PianoPlayerNoteInput(
                    noteIdx, note.NoteNumber, PianoPlayerKeyboard.GetKeyPositionCm(note.NoteNumber), PianoPlayerKeyboard.IsBlackKey(note.NoteNumber),
                    isChord ? onsetBeats - (stagger * (count - j - 1)) : onsetBeats, isChord ? durBeats + (stagger * (count - 1)) : durBeats,
                    barNum, isChord, chordId, j, count, anchor));
            }
            cursor = groupEnd;
        }
        return new HandSequenceBuild(sequence.ToArray(), dups, inRangeCount, inRangeCount + inRangeDupCount);
    }

    private static byte GetAnchor(int noteIndex, IReadOnlyDictionary<int, byte>? existing, bool keepAnchors)
        => keepAnchors && existing is not null && existing.TryGetValue(noteIndex, out byte finger) && finger is >= 1 and <= 5 ? finger : (byte)0;

    private static void ApplyHandOutputs(
        PianoPlayerNoteOutput[] outputs, List<(int Primary, int Dup)>? dups, int[] noteBarNumbers,
        AutoFingeringOptions options, Dictionary<int, byte> destination, ref int handCount, ref int anchoredCount)
    {
        for (int i = 0; i < outputs.Length; i++)
        {
            PianoPlayerNoteOutput item = outputs[i];
            if (PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[item.SourceNoteIndex], options.StartBar, options.EndBar) && item.Finger is >= 1 and <= 5)
            {
                destination[item.SourceNoteIndex] = item.Finger;
                handCount++;
                if (item.IsAnchored)
                {
                    anchoredCount++;
                }
            }
        }
        if (dups is not null)
        {
            for (int i = dups.Count - 1; i >= 0; i--)
            {
                (int primaryIdx, int dupIdx) = dups[i];
                if (PianoPlayerHandOptimizer.IsInBarRange(noteBarNumbers[dupIdx], options.StartBar, options.EndBar) && destination.TryGetValue(primaryIdx, out byte finger) && finger is >= 1 and <= 5)
                {
                    destination[dupIdx] = finger;
                    handCount++;
                }
            }
        }
    }

    private sealed class ParallelProgressTracker(IProgress<AutoFingeringProgress> progress, int total, int step)
    {
        private readonly Lock _sync = new();
        private int _completed;
        private int _lastReported;

        public Action<int, int, int> CreateHandCallback(HandAssignment hand, int extraDups)
        {
            int handPrevDone = 0;
            return (done, handTotal, bar) =>
            {
                int delta = Math.Max(0, done - handPrevDone);
                handPrevDone = done;
                if (done == handTotal && extraDups > 0)
                {
                    delta += extraDups;
                }
                if (delta <= 0)
                {
                    return;
                }
                lock (_sync)
                {
                    int overall = Math.Min(total, _completed += delta);
                    if (_lastReported == 0 || overall == total || (overall - _lastReported) >= step)
                    {
                        _lastReported = overall;
                        progress.Report(new AutoFingeringProgress(hand, overall, total, bar));
                    }
                }
            };
        }
    }

    private readonly record struct HandSequenceBuild(PianoPlayerNoteInput[] Notes, List<(int Primary, int Dup)>? DuplicateMappings, int InRangeCount, int TotalInRange)
    {
        public static readonly HandSequenceBuild Empty = new([], null, 0, 0);
    }
}
