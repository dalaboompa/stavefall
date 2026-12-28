using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Models;

internal readonly record struct RawMetaEvent(long Tick, int TrackIndex, int EventSeq, long ArgA, int ArgB);

/// <summary>Shared timeline, tempo-map, bar-marker, histogram, span-adapter, and bounded-I/O helpers for Core pipelines.</summary>
internal static class SongTimelineBuilder
{
    internal const int DefaultUsPerQuarter = 500_000, MiddleCMidiNote = 60, MaxBarCount = 100_000;

    internal static void GrowPooled<T>(ref T[] array, int copyCount, int maxCap = int.MaxValue)
    {
        T[] grown = ArrayPool<T>.Shared.Rent((int)Math.Min((long)array.Length * 2, maxCap));
        Array.Copy(array, grown, copyCount);
        ArrayPool<T>.Shared.Return(array, clearArray: false);
        array = grown;
    }

    internal static SongImportResult ImportFileWithChecks(
        string filePath, string kindLabel, string logCategory, long maxBytes,
        Func<long, string> tooLargeMessage, Func<Stream, SongImportResult> importStream)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return SongImportResult.Failure($"{kindLabel} file path cannot be empty.");
        }
        if (!File.Exists(filePath))
        {
            return SongImportResult.Failure($"{kindLabel} file not found: {filePath}");
        }
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length == 0)
            {
                return SongImportResult.Failure($"The {kindLabel} file is empty (0 bytes).");
            }
            if (info.Length > maxBytes)
            {
                AppLog.Warn(logCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized {kindLabel} file '{Path.GetFileName(filePath)}' ({info.Length:N0} bytes)."));
                return SongImportResult.Failure(tooLargeMessage(info.Length));
            }
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return importStream(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Warn(logCategory, $"Unable to open {kindLabel} file '{Path.GetFileName(filePath)}'.", ex);
            return SongImportResult.Failure($"Unable to open {kindLabel} file: {ex.Message}");
        }
    }

    internal delegate TResult SpanHandAction<TState, TResult>(SongModel song, ReadOnlySpan<HandAssignment> hands, TState state);

    internal static TResult WithDefaultHands<TState, TResult>(SongModel song, TState state, SpanHandAction<TState, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(song);
        ReadOnlySpan<SongNote> notes = song.NotesSpan;
        if (notes.Length == 0)
        {
            return action(song, ReadOnlySpan<HandAssignment>.Empty, state);
        }
        HandAssignment[] rented = ArrayPool<HandAssignment>.Shared.Rent(notes.Length);
        try
        {
            for (int i = 0; i < notes.Length; i++)
            {
                rented[i] = notes[i].DefaultHand;
            }
            return action(song, rented.AsSpan(0, notes.Length), state);
        }
        finally
        {
            ArrayPool<HandAssignment>.Shared.Return(rented, clearArray: false);
        }
    }

    internal static TResult WithHandsList<TState, TResult>(SongModel song, IReadOnlyList<HandAssignment> handList, TState state, SpanHandAction<TState, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(handList);
        int expected = song.NotesSpan.Length;
        if (handList.Count != expected)
        {
            throw new ArgumentException($"Expected {expected} hand assignments to match song notes, got {handList.Count}.", nameof(handList));
        }
        if (handList is HandAssignment[] arr)
        {
            return action(song, arr.AsSpan(), state);
        }
        if (handList is List<HandAssignment> list)
        {
            return action(song, CollectionsMarshal.AsSpan(list), state);
        }
        if (expected == 0)
        {
            return action(song, ReadOnlySpan<HandAssignment>.Empty, state);
        }
        HandAssignment[] rented = ArrayPool<HandAssignment>.Shared.Rent(expected);
        try
        {
            for (int i = 0; i < expected; i++)
            {
                rented[i] = handList[i];
            }
            return action(song, rented.AsSpan(0, expected), state);
        }
        finally
        {
            ArrayPool<HandAssignment>.Shared.Return(rented, clearArray: false);
        }
    }

    internal static bool TryReadBoundedPooled(Stream stream, long maxBytes, out byte[]? buffer, out int length, out long observedLength)
    {
        if (stream.CanSeek)
        {
            long rem = Math.Max(0L, stream.Length - stream.Position);
            if (rem == 0 || rem > maxBytes)
            {
                (buffer, length, observedLength) = (null, 0, rem);
                return false;
            }
            buffer = ArrayPool<byte>.Shared.Rent((int)rem);
            int total = 0, read;
            while (total < rem && (read = stream.Read(buffer, total, (int)rem - total)) > 0)
            {
                total += read;
            }
            (length, observedLength) = (total, total);
            return total > 0;
        }

        buffer = ArrayPool<byte>.Shared.Rent(65536);
        int pos = 0, cap = (int)Math.Min(maxBytes, Array.MaxLength);
        while (true)
        {
            if (pos >= maxBytes)
            {
                Span<byte> probe = stackalloc byte[1];
                if (stream.Read(probe) > 0)
                {
                    (length, observedLength) = (0, pos + 1L);
                    return false;
                }
                break;
            }
            if (pos == buffer.Length)
            {
                GrowPooled(ref buffer, pos, cap);
            }
            int read = stream.Read(buffer, pos, (int)Math.Min(buffer.Length - pos, maxBytes - pos));
            if (read <= 0)
            {
                break;
            }
            pos += read;
        }
        (length, observedLength) = (pos, pos);
        return pos > 0;
    }

    internal static int SortAndFilterMeta(List<RawMetaEvent> events, bool dedupeRedundant, long initA, int initB)
    {
        events.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c1 && c1 != 0 ? c1 : a.TrackIndex.CompareTo(b.TrackIndex) is int c2 && c2 != 0 ? c2 : a.EventSeq.CompareTo(b.EventSeq));
        int unique = 0;
        for (int i = 0; i < events.Count; i++)
        {
            if (i + 1 >= events.Count || events[i + 1].Tick != events[i].Tick)
            {
                events[unique++] = events[i];
            }
        }
        if (!dedupeRedundant)
        {
            return unique;
        }
        int eff = 0, activeB = initB;
        long activeA = initA;
        for (int i = 0; i < unique; i++)
        {
            RawMetaEvent ev = events[i];
            if (ev.Tick > 0 && ev.ArgA == activeA && ev.ArgB == activeB)
            {
                continue;
            }
            (activeA, activeB) = (ev.ArgA, ev.ArgB);
            events[eff++] = ev;
        }
        return eff;
    }

    internal static double ComputeSegMs(TempoChange seg, long tick, double ppqnMsFactor)
        => tick <= 0 || ppqnMsFactor <= 0.0 ? 0.0 : seg.TimeMs + (double)(tick - seg.Tick) * seg.MicrosecondsPerQuarterNote / ppqnMsFactor;

    internal static double AdvanceTempoCursorMs(TempoChange[] tempoChanges, ref int cursor, long tick, double ppqnMsFactor)
    {
        if (tick <= 0 || ppqnMsFactor <= 0.0)
        {
            return 0.0;
        }
        while (cursor + 1 < tempoChanges.Length && tempoChanges[cursor + 1].Tick <= tick)
        {
            cursor++;
        }
        return ComputeSegMs(tempoChanges[cursor], tick, ppqnMsFactor);
    }

    internal static double ComputeNoteEndMs(TempoChange[] tempoChanges, int tempoCursor, long endTick, long durationTicks, double startMs, double ppqnMsFactor)
        => durationTicks == 0 ? startMs
            : ComputeSegMs(tempoChanges[tempoCursor + 1 >= tempoChanges.Length || endTick < tempoChanges[tempoCursor + 1].Tick ? tempoCursor : FindTempoSegmentIndex(tempoChanges, tempoCursor + 1, endTick)], endTick, ppqnMsFactor);

    internal static int FindTempoSegmentIndex(ReadOnlySpan<TempoChange> tempoChanges, int minIndex, long tick)
    {
        int lo = minIndex, hi = tempoChanges.Length - 1, idx = Math.Max(0, minIndex - 1);
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (tempoChanges[mid].Tick <= tick)
            {
                idx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return idx;
    }

    internal static double TickToTimeMs(long tick, int ppqn, ReadOnlySpan<TempoChange> tempoChanges)
        => tick <= 0 || ppqn <= 0 ? 0.0
            : tempoChanges.Length == 0 || tick < tempoChanges[0].Tick
                ? (double)tick * DefaultUsPerQuarter / (ppqn * 1000.0)
                : Math.Max(0.0, ComputeSegMs(tempoChanges[tempoChanges.Length == 1 ? 0 : FindTempoSegmentIndex(tempoChanges, 0, tick)], tick, ppqn * 1000.0));

    internal static TempoChange[] BuildTempoChanges(List<RawMetaEvent> rawEvents, int ppqn)
    {
        int count = rawEvents.Count == 0 ? 0 : SortAndFilterMeta(rawEvents, true, DefaultUsPerQuarter, 0);
        var defaultZero = new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter);
        if (count == 0)
        {
            return [defaultZero];
        }
        bool needsZero = rawEvents[0].Tick > 0;
        var result = new TempoChange[count + (needsZero ? 1 : 0)];
        int outIdx = 0;
        if (needsZero)
        {
            result[outIdx++] = defaultZero;
        }
        double ppqnMsFactor = ppqn * 1000.0;
        for (int i = 0; i < count; i++)
        {
            RawMetaEvent ev = rawEvents[i];
            result[outIdx++] = new TempoChange(ev.Tick, outIdx > 1 ? ComputeSegMs(result[outIdx - 2], ev.Tick, ppqnMsFactor) : 0.0, ev.ArgA, 60_000_000.0 / ev.ArgA);
        }
        return result;
    }

    internal static TimeSignatureChange[] BuildTimeSignatures(List<RawMetaEvent> rawEvents, int ppqn, TempoChange[] tempoChanges)
        => BuildMetaTimeline(rawEvents, true, 4, 4, new TimeSignatureChange(0L, 0.0, 4, 4), ppqn, tempoChanges, static (ev, ms) => new TimeSignatureChange(ev.Tick, ms, (int)ev.ArgA, ev.ArgB));

    internal static KeySignatureChange[] BuildKeySignatures(List<RawMetaEvent> rawEvents, int ppqn, TempoChange[] tempoChanges)
        => BuildMetaTimeline(rawEvents, false, 0, 0, new KeySignatureChange(0L, 0.0, 0, false), ppqn, tempoChanges, static (ev, ms) => new KeySignatureChange(ev.Tick, ms, (sbyte)ev.ArgA, ev.ArgB != 0));

    private static T[] BuildMetaTimeline<T>(List<RawMetaEvent> rawEvents, bool dedupe, long initA, int initB, T defaultZero, int ppqn, TempoChange[] tempoChanges, Func<RawMetaEvent, double, T> factory)
    {
        int count = rawEvents.Count == 0 ? 0 : SortAndFilterMeta(rawEvents, dedupe, initA, initB);
        if (count == 0)
        {
            return [defaultZero];
        }
        bool needsZero = rawEvents[0].Tick > 0;
        var result = new T[count + (needsZero ? 1 : 0)];
        int outIdx = 0, cursor = 0;
        double ppqnMsFactor = ppqn * 1000.0;
        if (needsZero)
        {
            result[outIdx++] = defaultZero;
        }
        for (int i = 0; i < count; i++)
        {
            result[outIdx++] = factory(rawEvents[i], AdvanceTempoCursorMs(tempoChanges, ref cursor, rawEvents[i].Tick, ppqnMsFactor));
        }
        return result;
    }

    internal static bool TryBuildBarMarkers(long maxNoteEndTick, int ppqn, TempoChange[] tempoChanges, TimeSignatureChange[] timeSignatures, out BarMarker[] barMarkers)
    {
        long coverageEnd = Math.Max(1L, maxNoteEndTick), tick = 0;
        var bars = new List<BarMarker>((int)Math.Min(MaxBarCount, Math.Max(4L, coverageEnd / Math.Max(1L, 4L * ppqn) + 2)));
        double startMs = 0.0, ppqnMsFactor = ppqn * 1000.0;
        int barNum = 1, tsIdx = 0, tempoCursor = 0;

        while (tick < coverageEnd)
        {
            if (bars.Count >= MaxBarCount)
            {
                barMarkers = [];
                return false;
            }
            while (tsIdx + 1 < timeSignatures.Length && timeSignatures[tsIdx + 1].Tick <= tick)
            {
                tsIdx++;
            }
            TimeSignatureChange ts = timeSignatures[tsIdx];
            long tpb = Math.Max(1L, (long)ts.Numerator * ppqn * 4 / ts.Denominator);
            long endTick = tsIdx + 1 < timeSignatures.Length && timeSignatures[tsIdx + 1].Tick > tick ? Math.Min(tick + tpb, timeSignatures[tsIdx + 1].Tick) : tick + tpb;
            double endMs = AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, endTick, ppqnMsFactor);
            bars.Add(new BarMarker(barNum++, tick, endTick - tick, startMs, endMs, ts.Numerator, ts.Denominator));
            (tick, startMs) = (endTick, endMs);
        }
        barMarkers = bars.ToArray();
        return true;
    }

    internal static double ComputeMedianFromHistogram(ReadOnlySpan<int> histogram, int totalCount)
    {
        int pos1 = (totalCount + 1) >> 1, pos2 = (totalCount & 1) == 1 ? pos1 : pos1 + 1, p1 = -1, p2 = 0, running = 0;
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

    internal static HandAssignment? TryParseExplicitHandName(string? name)
        => name?.Trim() is not { Length: > 0 } t ? null
            : t.Equals("RH", StringComparison.OrdinalIgnoreCase) || t.Equals("R.H.", StringComparison.OrdinalIgnoreCase) || t.Contains("Right Hand", StringComparison.OrdinalIgnoreCase) ? HandAssignment.Right
            : t.Equals("LH", StringComparison.OrdinalIgnoreCase) || t.Equals("L.H.", StringComparison.OrdinalIgnoreCase) || t.Contains("Left Hand", StringComparison.OrdinalIgnoreCase) ? HandAssignment.Left : null;

    internal static string ResolveTitle(string? explicitTitle, string? fallbackDisplayName, SongTrack[] tracks)
    {
        if (!string.IsNullOrWhiteSpace(explicitTitle))
        {
            return explicitTitle.Trim();
        }
        if (!string.IsNullOrWhiteSpace(fallbackDisplayName))
        {
            return fallbackDisplayName.Trim();
        }
        for (int i = 0; i < tracks.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(tracks[i].Name) && !tracks[i].Name.StartsWith("Track ", StringComparison.Ordinal))
            {
                return tracks[i].Name;
            }
        }
        return "Untitled Song";
    }

    internal static string FormatBytes(long bytes)
        => bytes >= 1024 * 1024 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.##} MiB") : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.##} KiB");
}
