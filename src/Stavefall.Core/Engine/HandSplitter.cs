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

    /// <summary>Determines whether a note with <paramref name="noteHand"/> is actively played by the user under <paramref name="practiceHand"/>.</summary>
    public static bool IsHandActive(HandAssignment noteHand, PracticeHand practiceHand)
        => noteHand != HandAssignment.Ignored && (practiceHand == PracticeHand.Both || (practiceHand == PracticeHand.Right && noteHand == HandAssignment.Right) || (practiceHand == PracticeHand.Left && noteHand == HandAssignment.Left));

    /// <summary>Determines whether a note with <paramref name="noteHand"/> should be auto-played by the engine.</summary>
    public static bool ShouldAutoPlay(HandAssignment noteHand, PracticeMode mode, PracticeHand practiceHand, bool autoPlayInactiveHand)
        => noteHand != HandAssignment.Ignored && (mode == PracticeMode.Listen ? (IsHandActive(noteHand, practiceHand) || autoPlayInactiveHand) : (!IsHandActive(noteHand, practiceHand) && autoPlayInactiveHand));

    internal static Dictionary<int, HandAssignment> ComputeAssignments(
        SongModel song, HandAssignment[] noteHandsDestination, IReadOnlyDictionary<int, HandAssignment>? trackHandOverrides,
        int clampedSplitPoint, out bool usesPitchSplit)
    {
        ReadOnlySpan<SongTrack> tracks = song.TracksSpan;
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        int trackCount = tracks.Length;

        bool contiguous = trackCount >= 1;
        for (int t = 0; contiguous && t < trackCount; t++)
        {
            contiguous = tracks[t].TrackIndex == t;
        }
        for (int i = 0; contiguous && i < notes.Length; i++)
        {
            contiguous = notes[i].Channel == DrumChannelZeroBased || ((uint)notes[i].TrackIndex < (uint)trackCount && (uint)notes[i].NoteNumber < 128u);
        }

        Dictionary<int, int>? slotMap = null;
        int[]? slotTrackIds = null;
        string?[]? slotNames = null;
        bool[]? slotExplicitClef = null;
        HandAssignment[]? slotDefaultHands = null;
        int slotCount = trackCount;

        if (!contiguous)
        {
            slotMap = new Dictionary<int, int>(trackCount);
            var ids = new List<int>(trackCount);
            var names = new List<string?>(trackCount);
            var explicitClefs = new List<bool>(trackCount);
            var defaultHands = new List<HandAssignment>(trackCount);
            for (int i = 0; i < trackCount; i++)
            {
                if (slotMap.TryAdd(tracks[i].TrackIndex, ids.Count))
                {
                    ids.Add(tracks[i].TrackIndex);
                    names.Add(tracks[i].Name);
                    explicitClefs.Add(tracks[i].HasExplicitClefHand);
                    defaultHands.Add(tracks[i].DefaultHand);
                }
            }
            for (int i = 0; i < notes.Length; i++)
            {
                if (notes[i].Channel != DrumChannelZeroBased && slotMap.TryAdd(notes[i].TrackIndex, ids.Count))
                {
                    ids.Add(notes[i].TrackIndex);
                    names.Add(null);
                    explicitClefs.Add(false);
                    defaultHands.Add(HandAssignment.Right);
                }
            }
            slotCount = ids.Count;
            slotTrackIds = ids.ToArray();
            slotNames = names.ToArray();
            slotExplicitClef = explicitClefs.ToArray();
            slotDefaultHands = defaultHands.ToArray();
            int[] order = new int[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                order[i] = i;
            }
            Array.Sort(slotTrackIds, order);
            var sortedNames = new string?[slotCount];
            var sortedClefs = new bool[slotCount];
            var sortedDefaults = new HandAssignment[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                int orig = order[i];
                sortedNames[i] = slotNames[orig];
                sortedClefs[i] = slotExplicitClef[orig];
                sortedDefaults[i] = slotDefaultHands[orig];
                slotMap[slotTrackIds[i]] = i;
            }
            (slotNames, slotExplicitClef, slotDefaultHands) = (sortedNames, sortedClefs, sortedDefaults);
        }

        int histLen = Math.Max(1, slotCount * 128);
        int[] histograms = ArrayPool<int>.Shared.Rent(histLen);
        int[]? rentedCounts = slotCount > 32 ? ArrayPool<int>.Shared.Rent(slotCount) : null;
        int[]? rentedMelSlots = slotCount > 32 ? ArrayPool<int>.Shared.Rent(slotCount) : null;
        double[]? rentedMedians = slotCount > 32 ? ArrayPool<double>.Shared.Rent(slotCount) : null;
        HandAssignment[]? rentedResolved = slotCount > 32 ? ArrayPool<HandAssignment>.Shared.Rent(slotCount) : null;

        try
        {
            histograms.AsSpan(0, histLen).Clear();
            Span<int> counts = rentedCounts is not null ? rentedCounts.AsSpan(0, slotCount) : stackalloc int[slotCount];
            Span<int> melodicSlots = rentedMelSlots is not null ? rentedMelSlots.AsSpan(0, slotCount) : stackalloc int[slotCount];
            Span<double> melodicMedians = rentedMedians is not null ? rentedMedians.AsSpan(0, slotCount) : stackalloc double[slotCount];
            Span<HandAssignment> resolved = rentedResolved is not null ? rentedResolved.AsSpan(0, slotCount) : stackalloc HandAssignment[slotCount];
            counts.Clear();

            for (int i = 0; i < notes.Length; i++)
            {
                SongNote note = notes[i];
                if (note.Channel == DrumChannelZeroBased)
                {
                    continue;
                }
                int slot = contiguous ? note.TrackIndex : slotMap![note.TrackIndex];
                histograms[(slot << 7) + Math.Clamp(note.NoteNumber, 0, 127)]++;
                counts[slot]++;
            }

            int melodicCount = 0;
            var trackHands = new Dictionary<int, HandAssignment>(slotCount);
            for (int s = 0; s < slotCount; s++)
            {
                int tid = contiguous ? s : slotTrackIds![s];
                if (counts[s] == 0)
                {
                    resolved[s] = trackHands[tid] = HandAssignment.Ignored;
                }
                else
                {
                    melodicSlots[melodicCount] = s;
                    melodicMedians[melodicCount++] = SongTimelineBuilder.ComputeMedianFromHistogram(histograms.AsSpan(s << 7, 128), counts[s]);
                }
            }

            bool singleTrackHasExplicitClef = false;
            if (melodicCount == 1)
            {
                int s0 = melodicSlots[0];
                bool hasClef = contiguous ? tracks[s0].HasExplicitClefHand : slotExplicitClef![s0];
                HandAssignment clefHand = contiguous ? tracks[s0].DefaultHand : slotDefaultHands![s0];
                if (hasClef && clefHand is HandAssignment.Right or HandAssignment.Left)
                {
                    singleTrackHasExplicitClef = true;
                    resolved[s0] = trackHands[contiguous ? s0 : slotTrackIds![s0]] = clefHand;
                }
                else
                {
                    resolved[s0] = trackHands[contiguous ? s0 : slotTrackIds![s0]] = HandAssignment.Right;
                }
            }
            else if (melodicCount == 2)
            {
                int s0 = melodicSlots[0], s1 = melodicSlots[1];
                HandAssignment? n0 = SongTimelineBuilder.TryParseExplicitHandName(contiguous ? tracks[s0].Name : slotNames![s0]);
                HandAssignment? n1 = SongTimelineBuilder.TryParseExplicitHandName(contiguous ? tracks[s1].Name : slotNames![s1]);
                bool clef0 = contiguous ? tracks[s0].HasExplicitClefHand : slotExplicitClef![s0];
                bool clef1 = contiguous ? tracks[s1].HasExplicitClefHand : slotExplicitClef![s1];
                HandAssignment def0 = contiguous ? tracks[s0].DefaultHand : slotDefaultHands![s0];
                HandAssignment def1 = contiguous ? tracks[s1].DefaultHand : slotDefaultHands![s1];
                bool firstRight = n0.HasValue && n1.HasValue && n0.Value != n1.Value
                    ? n0.Value == HandAssignment.Right
                    : n0.HasValue && !n1.HasValue
                        ? n0.Value == HandAssignment.Right
                        : !n0.HasValue && n1.HasValue
                            ? n1.Value != HandAssignment.Right
                            : clef0 && clef1 && def0 != def1 && def0 is HandAssignment.Right or HandAssignment.Left && def1 is HandAssignment.Right or HandAssignment.Left
                                ? def0 == HandAssignment.Right
                                : melodicMedians[0] >= melodicMedians[1];
                resolved[s0] = trackHands[contiguous ? s0 : slotTrackIds![s0]] = firstRight ? HandAssignment.Right : HandAssignment.Left;
                resolved[s1] = trackHands[contiguous ? s1 : slotTrackIds![s1]] = firstRight ? HandAssignment.Left : HandAssignment.Right;
            }
            else
            {
                for (int i = 0; i < melodicCount; i++)
                {
                    int s = melodicSlots[i];
                    bool hasClef = contiguous ? tracks[s].HasExplicitClefHand : slotExplicitClef![s];
                    HandAssignment defHand = contiguous ? tracks[s].DefaultHand : slotDefaultHands![s];
                    HandAssignment h = SongTimelineBuilder.TryParseExplicitHandName(contiguous ? tracks[s].Name : slotNames![s])
                        ?? (hasClef && defHand is HandAssignment.Right or HandAssignment.Left ? defHand : (melodicMedians[i] >= DefaultSplitPoint ? HandAssignment.Right : HandAssignment.Left));
                    resolved[s] = trackHands[contiguous ? s : slotTrackIds![s]] = h;
                }
            }

            bool singleTrackOverridden = false;
            if (trackHandOverrides is not null)
            {
                foreach (KeyValuePair<int, HandAssignment> kvp in trackHandOverrides)
                {
                    if (!Enum.IsDefined(kvp.Value))
                    {
                        continue;
                    }
                    int slot = contiguous ? ((uint)kvp.Key < (uint)slotCount ? kvp.Key : -1) : (slotMap!.TryGetValue(kvp.Key, out int mapped) ? mapped : -1);
                    if (slot < 0)
                    {
                        continue;
                    }
                    resolved[slot] = trackHands[kvp.Key] = kvp.Value;
                    if (melodicCount == 1 && slot == melodicSlots[0])
                    {
                        singleTrackOverridden = true;
                    }
                }
            }

            usesPitchSplit = melodicCount == 1 && !singleTrackOverridden && !singleTrackHasExplicitClef;
            for (int i = 0; i < notes.Length; i++)
            {
                SongNote note = notes[i];
                noteHandsDestination[i] = note.Channel == DrumChannelZeroBased
                    ? HandAssignment.Ignored
                    : usesPitchSplit
                        ? (note.NoteNumber >= clampedSplitPoint ? HandAssignment.Right : HandAssignment.Left)
                        : contiguous
                            ? resolved[note.TrackIndex]
                            : (slotMap!.TryGetValue(note.TrackIndex, out int s) ? resolved[s] : HandAssignment.Ignored);
            }
            return trackHands;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(histograms, clearArray: false);
            if (rentedCounts is not null)
            {
                ArrayPool<int>.Shared.Return(rentedCounts, clearArray: false);
                ArrayPool<int>.Shared.Return(rentedMelSlots!, clearArray: false);
                ArrayPool<double>.Shared.Return(rentedMedians!, clearArray: false);
                ArrayPool<HandAssignment>.Shared.Return(rentedResolved!, clearArray: false);
            }
        }
    }
}
