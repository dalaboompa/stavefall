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
    {
        var defaultZero = new TimeSignatureChange(0L, 0.0, 4, 4);
        int unique = rawEvents.Count == 0 ? 0 : SortAndFilterMeta(rawEvents, false, 4, 4);
        if (unique == 0)
        {
            return [defaultZero];
        }

        // Only suppress redundant same-meter 0x58 events when they land on an exact bar boundary of the running meter.
        // Non-barline same-meter events (e.g., 1-beat anacrusis/pickup followed by 4/4 barline reset) MUST be preserved.
        int eff = 0;
        long activeNum = 4, anchorTick = 0;
        int activeDen = 4;
        for (int i = 0; i < unique; i++)
        {
            RawMetaEvent ev = rawEvents[i];
            if (ev.Tick > 0 && ev.ArgA == activeNum && ev.ArgB == activeDen)
            {
                long fullBarTicks = Math.Max(1L, activeNum * ppqn * 4L / Math.Max(1, activeDen));
                if ((ev.Tick - anchorTick) % fullBarTicks == 0)
                {
                    continue;
                }
            }
            (activeNum, activeDen, anchorTick) = (ev.ArgA, ev.ArgB, ev.Tick);
            rawEvents[eff++] = ev;
        }

        if (eff == 0)
        {
            return [defaultZero];
        }
        bool needsZero = rawEvents[0].Tick > 0;
        var result = new TimeSignatureChange[eff + (needsZero ? 1 : 0)];
        int outIdx = 0, cursor = 0;
        double ppqnMsFactor = ppqn * 1000.0;
        if (needsZero)
        {
            result[outIdx++] = defaultZero;
        }
        for (int i = 0; i < eff; i++)
        {
            RawMetaEvent ev = rawEvents[i];
            result[outIdx++] = new TimeSignatureChange(ev.Tick, AdvanceTempoCursorMs(tempoChanges, ref cursor, ev.Tick, ppqnMsFactor), (int)ev.ArgA, ev.ArgB);
        }
        return result;
    }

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
        long coverageEnd = Math.Max(1L, maxNoteEndTick), tick = 0, segStartTick = 0, segBarIndex = 0;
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
            int prevTsIdx = tsIdx;
            while (tsIdx + 1 < timeSignatures.Length && timeSignatures[tsIdx + 1].Tick <= tick)
            {
                tsIdx++;
            }
            if (tsIdx != prevTsIdx)
            {
                segStartTick = tick;
                segBarIndex = 0;
            }
            TimeSignatureChange ts = timeSignatures[tsIdx];
            long nextBarTick = segStartTick + (long)Math.Round((segBarIndex + 1L) * (double)ts.Numerator * ppqn * 4.0 / Math.Max(1, ts.Denominator), MidpointRounding.AwayFromZero);
            nextBarTick = Math.Max(tick + 1L, nextBarTick);
            long endTick = tsIdx + 1 < timeSignatures.Length && timeSignatures[tsIdx + 1].Tick > tick ? Math.Min(nextBarTick, timeSignatures[tsIdx + 1].Tick) : nextBarTick;
            double endMs = AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, endTick, ppqnMsFactor);
            bars.Add(new BarMarker(barNum++, tick, endTick - tick, startMs, endMs, ts.Numerator, ts.Denominator));
            (tick, startMs) = (endTick, endMs);
            segBarIndex++;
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
    {
        if (name?.Trim() is not { Length: > 0 } t)
        {
            return null;
        }
        bool isRight = t.Equals("RH", StringComparison.OrdinalIgnoreCase)
            || t.Equals("R.H.", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Right", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Treble", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Upper", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Right Hand", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Piano Right", StringComparison.OrdinalIgnoreCase)
            || ContainsTokenIgnoreCase(t, "RH")
            || ContainsTokenIgnoreCase(t, "Treble");
        bool isLeft = t.Equals("LH", StringComparison.OrdinalIgnoreCase)
            || t.Equals("L.H.", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Left", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Bass", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Lower", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Left Hand", StringComparison.OrdinalIgnoreCase)
            || t.Contains("Piano Left", StringComparison.OrdinalIgnoreCase)
            || ContainsTokenIgnoreCase(t, "LH")
            || ContainsTokenIgnoreCase(t, "Bass");
        return isRight == isLeft ? null : isRight ? HandAssignment.Right : HandAssignment.Left;
    }

    private static bool ContainsTokenIgnoreCase(string text, string token)
    {
        int start = 0;
        while ((start = text.IndexOf(token, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = start == 0 || !char.IsLetterOrDigit(text[start - 1]);
            int end = start + token.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }
            start = end;
        }
        return false;
    }

    internal static string SanitizeDisplayText(string? raw, int maxLength = 256)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }
        ReadOnlySpan<char> src = raw.AsSpan().Trim();
        int cap = Math.Min(src.Length, maxLength);
        Span<char> buf = cap <= 256 ? stackalloc char[cap] : new char[cap];
        int len = 0;
        bool prevSpace = false;
        for (int i = 0; i < src.Length && len < cap; i++)
        {
            char c = src[i];
            if (c is '\r' or '\n' or '\t' or '\0' || char.IsControl(c))
            {
                if (!prevSpace && len > 0)
                {
                    buf[len++] = ' ';
                    prevSpace = true;
                }
                continue;
            }
            buf[len++] = c;
            prevSpace = c == ' ';
        }
        return new string(buf[..len]).Trim();
    }

    internal static string ResolveTitle(string? explicitTitle, string? fallbackDisplayName, SongTrack[] tracks)
    {
        string cleanedExplicit = SanitizeDisplayText(explicitTitle);
        if (cleanedExplicit.Length > 0)
        {
            return cleanedExplicit;
        }
        string cleanedFallback = SanitizeDisplayText(fallbackDisplayName);
        if (cleanedFallback.Length > 0)
        {
            return cleanedFallback;
        }
        for (int i = 0; i < tracks.Length; i++)
        {
            string cleanedTrack = SanitizeDisplayText(tracks[i].Name);
            if (cleanedTrack.Length > 0 && !cleanedTrack.StartsWith("Track ", StringComparison.Ordinal))
            {
                return cleanedTrack;
            }
        }
        return "Untitled Song";
    }

    internal static string FormatBytes(long bytes)
        => bytes >= 1024L * 1024L
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.##} MiB")
            : bytes >= 1024L
                ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.##} KiB")
                : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0L, bytes)} B");
}
