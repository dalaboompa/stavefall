using System.Buffers;
using Stavefall.Core.Models;

namespace Stavefall.Core.Engine;

/// <summary>Contains resolved per-note and per-track hand assignments produced by <see cref="HandSplitter"/>.</summary>
public sealed record HandSplitResult(IReadOnlyList<HandAssignment> NoteHands, IReadOnlyDictionary<int, HandAssignment> TrackHands, bool UsesPitchSplit, int EffectiveSplitPoint);

/// <summary>Resolves right/left/ignored hand assignments for tracks and notes using median pitch, pitch splitting, and overrides.</summary>
public static class HandSplitter
{
    /// <summary>Default MIDI pitch split point for single-track files (60 = Middle C / C4).</summary>
    public const int DefaultSplitPoint = 60;
    /// <summary>Zero-based MIDI channel reserved for percussion (Channel 10 in 1-based numbering).</summary>
    public const int DrumChannelZeroBased = 9;

    /// <summary>Computes track and note hand assignments for <paramref name="song"/>.</summary>
    public static HandSplitResult Split(SongModel song, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides = null, int splitPoint = DefaultSplitPoint)
    {
        ArgumentNullException.ThrowIfNull(song);
        int clampedSplit = Math.Clamp(splitPoint, 0, 127);
        var noteHands = new HandAssignment[song.Notes.Count];
        Dictionary<int, HandAssignment> trackHands = ComputeAssignments(song, noteHands, trackHandOverrides, clampedSplit, out bool usesPitchSplit);
        return new HandSplitResult(noteHands, trackHands, usesPitchSplit, clampedSplit);
    }

    internal static Dictionary<int, HandAssignment> ComputeAssignments(
        SongModel song,
        HandAssignment[] noteHandsDestination,
        IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides,
        int clampedSplitPoint,
        out bool usesPitchSplit)
    {
        ReadOnlySpan<SongTrack> tracks = song.TracksSpan;
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        int trackCount = tracks.Length;

        bool canUseFastPath = trackCount is >= 1 and <= 16;
        for (int t = 0; canUseFastPath && t < trackCount; t++)
        {
            if (tracks[t].TrackIndex != t)
            {
                canUseFastPath = false;
            }
        }

        if (canUseFastPath && TryComputeAssignmentsFastPath(trackCount, notes, noteHandsDestination, trackHandOverrides, clampedSplitPoint, out usesPitchSplit, out Dictionary<int, HandAssignment>? fast))
        {
            return fast!;
        }

        return ComputeAssignmentsFallback(tracks, notes, noteHandsDestination, trackHandOverrides, clampedSplitPoint, out usesPitchSplit);
    }

    private static bool TryComputeAssignmentsFastPath(
        int trackCount,
        ReadOnlySpan<SongNote> notes,
        HandAssignment[] noteHandsDestination,
        IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides,
        int clampedSplitPoint,
        out bool usesPitchSplit,
        out Dictionary<int, HandAssignment>? trackHandsResult)
    {
        int histLength = trackCount * 128;
        int[] histograms = ArrayPool<int>.Shared.Rent(histLength);
        try
        {
            histograms.AsSpan(0, histLength).Clear();
            Span<int> trackCounts = stackalloc int[16];
            for (int i = 0; i < notes.Length; i++)
            {
                SongNote note = notes[i];
                if (note.Channel == DrumChannelZeroBased)
                {
                    continue;
                }
                if ((uint)note.TrackIndex >= (uint)trackCount || (uint)note.NoteNumber >= 128u)
                {
                    usesPitchSplit = false;
                    trackHandsResult = null;
                    return false;
                }
                histograms[(note.TrackIndex << 7) + note.NoteNumber]++;
                trackCounts[note.TrackIndex]++;
            }

            Span<int> melodicIndices = stackalloc int[16];
            Span<double> melodicMedians = stackalloc double[16];
            Span<HandAssignment> resolved = stackalloc HandAssignment[16];
            int melodicCount = 0;
            var trackHands = new Dictionary<int, HandAssignment>(trackCount);

            for (int t = 0; t < trackCount; t++)
            {
                int count = trackCounts[t];
                if (count == 0)
                {
                    resolved[t] = HandAssignment.Ignored;
                    trackHands[t] = HandAssignment.Ignored;
                    continue;
                }
                melodicIndices[melodicCount] = t;
                melodicMedians[melodicCount++] = ComputeMedianFromHistogram(histograms.AsSpan(t << 7, 128), count);
            }

            AssignMelodicTrackHands(melodicIndices[..melodicCount], melodicMedians[..melodicCount], resolved, trackHands);

            bool singleTrackOverridden = false;
            if (trackHandOverrides is not null)
            {
                foreach (KeyValuePair<int, HandAssignment> kvp in trackHandOverrides)
                {
                    if (!Enum.IsDefined(kvp.Value) || (uint)kvp.Key >= (uint)trackCount)
                    {
                        continue;
                    }
                    resolved[kvp.Key] = kvp.Value;
                    trackHands[kvp.Key] = kvp.Value;
                    if (melodicCount == 1 && kvp.Key == melodicIndices[0])
                    {
                        singleTrackOverridden = true;
                    }
                }
            }

            usesPitchSplit = melodicCount == 1 && !singleTrackOverridden;
            for (int i = 0; i < notes.Length; i++)
            {
                SongNote note = notes[i];
                noteHandsDestination[i] = note.Channel == DrumChannelZeroBased
                    ? HandAssignment.Ignored
                    : (usesPitchSplit ? (note.NoteNumber >= clampedSplitPoint ? HandAssignment.Right : HandAssignment.Left) : resolved[note.TrackIndex]);
            }

            trackHandsResult = trackHands;
            return true;
        }
        finally { ArrayPool<int>.Shared.Return(histograms, clearArray: false); }
    }

    private static void AssignMelodicTrackHands(
        ReadOnlySpan<int> melodicIndices,
        ReadOnlySpan<double> melodicMedians,
        Span<HandAssignment> resolved,
        Dictionary<int, HandAssignment> trackHands)
    {
        if (melodicIndices.Length == 1)
        {
            int t0 = melodicIndices[0];
            if (!resolved.IsEmpty)
            {
                resolved[t0] = HandAssignment.Right;
            }
            trackHands[t0] = HandAssignment.Right;
        }
        else if (melodicIndices.Length == 2)
        {
            bool firstRight = melodicMedians[0] >= melodicMedians[1];
            HandAssignment h0 = firstRight ? HandAssignment.Right : HandAssignment.Left;
            HandAssignment h1 = firstRight ? HandAssignment.Left : HandAssignment.Right;
            int t0 = melodicIndices[0], t1 = melodicIndices[1];
            if (!resolved.IsEmpty)
            {
                resolved[t0] = h0;
                resolved[t1] = h1;
            }
            trackHands[t0] = h0;
            trackHands[t1] = h1;
        }
        else
        {
            for (int i = 0; i < melodicIndices.Length; i++)
            {
                int t = melodicIndices[i];
                HandAssignment h = melodicMedians[i] >= DefaultSplitPoint ? HandAssignment.Right : HandAssignment.Left;
                if (!resolved.IsEmpty)
                {
                    resolved[t] = h;
                }
                trackHands[t] = h;
            }
        }
    }

    private static double ComputeMedianFromHistogram(ReadOnlySpan<int> histogram, int totalCount)
    {
        int pos1 = (totalCount + 1) >> 1;
        int pos2 = (totalCount & 1) == 1 ? pos1 : pos1 + 1;
        int p1 = -1, p2 = 0, running = 0;
        for (int p = 0; p < 128; p++)
        {
            running += histogram[p];
            if (p1 < 0 && running >= pos1)
            {
                p1 = p;
            }
            if (running >= pos2)
            {
                p2 = p;
                break;
            }
        }

        return p1 < 0 ? 0.0 : (p1 + p2) * 0.5;
    }

    private static Dictionary<int, HandAssignment> ComputeAssignmentsFallback(
        ReadOnlySpan<SongTrack> tracks,
        ReadOnlySpan<SongNote> notes,
        HandAssignment[] noteHandsDestination,
        IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides,
        int clampedSplitPoint,
        out bool usesPitchSplit)
    {
        var trackPitches = new Dictionary<int, List<int>>(tracks.Length);
        for (int i = 0; i < tracks.Length; i++)
        {
            trackPitches[tracks[i].TrackIndex] = [];
        }
        for (int i = 0; i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if (note.Channel == DrumChannelZeroBased)
            {
                continue;
            }
            if (!trackPitches.TryGetValue(note.TrackIndex, out List<int>? list))
            {
                list = [];
                trackPitches[note.TrackIndex] = list;
            }
            list.Add(note.NoteNumber);
        }

        var melodicIndices = new List<int>(trackPitches.Count);
        var melodicMedians = new List<double>(trackPitches.Count);
        var trackHands = new Dictionary<int, HandAssignment>(trackPitches.Count);

        foreach (KeyValuePair<int, List<int>> kvp in trackPitches.OrderBy(static k => k.Key))
        {
            if (kvp.Value.Count == 0)
            {
                trackHands[kvp.Key] = HandAssignment.Ignored;
                continue;
            }
            kvp.Value.Sort();
            int mid = kvp.Value.Count / 2;
            double median = (kvp.Value.Count & 1) == 1 ? kvp.Value[mid] : (kvp.Value[mid - 1] + kvp.Value[mid]) * 0.5;
            melodicIndices.Add(kvp.Key);
            melodicMedians.Add(median);
        }

        AssignMelodicTrackHands(melodicIndices.ToArray(), melodicMedians.ToArray(), Span<HandAssignment>.Empty, trackHands);

        bool singleMelodicTrack = melodicIndices.Count == 1;
        bool singleTrackOverridden = false;
        if (trackHandOverrides is not null)
        {
            foreach (KeyValuePair<int, HandAssignment> kvp in trackHandOverrides)
            {
                if (!Enum.IsDefined(kvp.Value) || !trackHands.ContainsKey(kvp.Key))
                {
                    continue;
                }
                trackHands[kvp.Key] = kvp.Value;
                if (singleMelodicTrack && kvp.Key == melodicIndices[0])
                {
                    singleTrackOverridden = true;
                }
            }
        }

        usesPitchSplit = singleMelodicTrack && !singleTrackOverridden;
        for (int i = 0; i < notes.Length; i++)
        {
            SongNote note = notes[i];
            if (note.Channel == DrumChannelZeroBased)
            {
                noteHandsDestination[i] = HandAssignment.Ignored;
            }
            else if (trackHandOverrides is not null && trackHandOverrides.TryGetValue(note.TrackIndex, out HandAssignment explicitHand) && Enum.IsDefined(explicitHand))
            {
                noteHandsDestination[i] = explicitHand;
            }
            else if (singleMelodicTrack)
            {
                noteHandsDestination[i] = note.NoteNumber >= clampedSplitPoint ? HandAssignment.Right : HandAssignment.Left;
            }
            else
            {
                noteHandsDestination[i] = trackHands.TryGetValue(note.TrackIndex, out HandAssignment assigned) ? assigned : HandAssignment.Ignored;
            }
        }

        return trackHands;
    }

    /// <summary>Determines whether a note with <paramref name="noteHand"/> is actively practiced under <paramref name="practiceHand"/>.</summary>
    public static bool IsHandActive(HandAssignment noteHand, PracticeHand practiceHand)
        => noteHand != HandAssignment.Ignored && practiceHand switch
        {
            PracticeHand.Both => true,
            PracticeHand.Right => noteHand == HandAssignment.Right,
            PracticeHand.Left => noteHand == HandAssignment.Left,
            _ => false
        };

    /// <summary>Determines whether a note with <paramref name="noteHand"/> should be auto-played through MIDI output.</summary>
    public static bool ShouldAutoPlay(HandAssignment noteHand, PracticeMode mode, PracticeHand practiceHand, bool autoPlayInactiveHand)
    {
        if (noteHand == HandAssignment.Ignored)
        {
            return false;
        }
        bool isActive = IsHandActive(noteHand, practiceHand);
        return mode switch
        {
            PracticeMode.Listen => isActive || autoPlayInactiveHand,
            PracticeMode.PlayAlong or PracticeMode.Wait => !isActive && autoPlayInactiveHand,
            _ => false
        };
    }
}
