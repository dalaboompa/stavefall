using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Models;

namespace Stavefall.Core.Midi;

/// <summary>Parses Standard MIDI Files (Type 0 and Type 1) using zero-allocation span decoding into <see cref="SongModel"/>.</summary>
public sealed class MidiFileImporter
{
    private const int DrumChannelZeroBased = 9, QueueSlotCount = 2048, ParallelTrackCountThreshold = 2, MaxTrackParseParallelism = 4;
    private const long ParallelTrackBytesThreshold = 10_000;
    private const string LogCategory = "MidiImport";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly MidiImportLimits _limits;

    /// <summary>Initializes a new instance of <see cref="MidiFileImporter"/>.</summary>
    public MidiFileImporter(MidiImportLimits? limits = null)
    {
        _limits = limits ?? MidiImportLimits.Default;
        _limits.Validate();
    }

    /// <summary>Gets the resource limits enforced by this importer.</summary>
    public MidiImportLimits Limits => _limits;

    /// <summary>Imports a Standard MIDI File from disk.</summary>
    public SongImportResult Import(string filePath, bool includeDrumChannel = false)
        => SongTimelineBuilder.ImportFileWithChecks(
            filePath, "MIDI", LogCategory, _limits.MaxFileSizeBytes, BuildFileTooLargeMessage,
            s => Import(s, Path.GetFileNameWithoutExtension(filePath), filePath, includeDrumChannel));

    /// <summary>Imports a Standard MIDI File from a readable stream.</summary>
    public SongImportResult Import(Stream stream, string displayName, string sourcePath = "", bool includeDrumChannel = false)
    {
        if (stream is null)
        {
            return SongImportResult.Failure("MIDI stream cannot be null.");
        }
        try
        {
            return ImportCore(stream, displayName, sourcePath, includeDrumChannel);
        }
        catch (OutOfMemoryException ex)
        {
            AppLog.Error(LogCategory, $"Out of memory while importing MIDI '{displayName}'.", ex);
            return SongImportResult.Failure("This MIDI file is too large to import within the available memory. Please choose a smaller file.");
        }
    }

    private SongImportResult ImportCore(Stream stream, string displayName, string sourcePath, bool includeDrumChannel)
    {
        byte[]? rentedBytes = null;
        TrackSlice[]? trackSlices = null;
        RawNote[]? rawNotes = null;
        try
        {
            if (!stream.CanRead)
            {
                return SongImportResult.Failure("MIDI stream is not readable.");
            }
            if (!SongTimelineBuilder.TryReadBoundedPooled(stream, _limits.MaxFileSizeBytes, out rentedBytes, out int dataLen, out long observed))
            {
                if (observed == 0)
                {
                    return SongImportResult.Failure("The MIDI file is empty (0 bytes).");
                }
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MIDI stream '{displayName}' ({observed:N0} bytes)."));
                return SongImportResult.Failure(BuildFileTooLargeMessage(observed));
            }

            ReadOnlySpan<byte> data = rentedBytes.AsSpan(0, dataLen);
            if (!TryParseSmfHeaderAndTracks(data, out int midiFormat, out int ppqn, out trackSlices, out int trackCount, out long totalTrackBytes, out SongImportResult? headerErr))
            {
                return headerErr!;
            }

            RawTrackData[] rawTracks = trackCount > 0 ? new RawTrackData[trackCount] : [];
            List<RawMetaEvent> rawTempos = new(4), rawTimeSigs = new(4), rawKeySigs = new(4);
            var rawCcs = new List<RawControlChange>(16);
            int noteCount = 0, excludedDrums = 0;
            long eventCounter = 0;

            if (midiFormat == 1 && trackCount >= ParallelTrackCountThreshold && totalTrackBytes >= ParallelTrackBytesThreshold)
            {
                rawNotes = ParseTracksInParallel(rentedBytes!, trackSlices!, trackCount, includeDrumChannel, ref eventCounter, rawTracks, rawTempos, rawTimeSigs, rawKeySigs, rawCcs, out noteCount, out excludedDrums);
            }
            else
            {
                int[] head = ArrayPool<int>.Shared.Rent(QueueSlotCount), tail = ArrayPool<int>.Shared.Rent(QueueSlotCount);
                PendingNoteOn[] pending = ArrayPool<PendingNoteOn>.Shared.Rent(256);
                rawNotes = ArrayPool<RawNote>.Shared.Rent(512);
                try
                {
                    List<RawMetaEvent>? seqT = rawTempos, seqM = rawTimeSigs, seqK = rawKeySigs;
                    List<RawControlChange>? seqCc = rawCcs;
                    for (int t = 0; t < trackCount; t++)
                    {
                        rawTracks[t] = ParseTrackSpan(data.Slice(trackSlices![t].Offset, trackSlices[t].Length), t, includeDrumChannel, false, _limits.MaxTrackEventCount, ref eventCounter, head, tail, ref pending, ref rawNotes, ref noteCount, ref excludedDrums, ref seqT, ref seqM, ref seqK, ref seqCc);
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(head, clearArray: false);
                    ArrayPool<int>.Shared.Return(tail, clearArray: false);
                    ArrayPool<PendingNoteOn>.Shared.Return(pending, clearArray: false);
                }
            }

            if (noteCount == 0 || rawNotes is null)
            {
                return SongImportResult.Failure(excludedDrums > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"This MIDI file contains only percussion notes on MIDI channel 10 ({excludedDrums} note(s)), which are excluded by default. No melodic notes remain to practice.")
                    : "This MIDI file contains no playable notes.");
            }
            if (noteCount > _limits.MaxNoteCount)
            {
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected MIDI '{displayName}' with {noteCount:N0} playable notes."));
                return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file contains too many notes ({noteCount:N0}; the maximum supported is {_limits.MaxNoteCount:N0}). The file is rejected to protect application memory."));
            }

            TempoChange[] tempoChanges = SongTimelineBuilder.BuildTempoChanges(rawTempos, ppqn);
            TimeSignatureChange[] timeSigs = SongTimelineBuilder.BuildTimeSignatures(rawTimeSigs, ppqn, tempoChanges);
            KeySignatureChange[] keySigs = SongTimelineBuilder.BuildKeySignatures(rawKeySigs, ppqn, tempoChanges);
            SongControlChange[] controlChanges = BuildControlChanges(rawCcs, ppqn, tempoChanges);
            SongTrack[] tracks = AssignDefaultTrackHands(rawTracks, out HandAssignment[] trackHands, out int melodicCount);

            Array.Sort(rawNotes, 0, noteCount, RawNoteComparer.Instance);
            var sortedNotes = new SongNote[noteCount];
            long maxEndTick = 0;
            int tempoCursor = 0;
            double ppqnMsFactor = ppqn * 1000.0;

            for (int i = 0; i < noteCount; i++)
            {
                RawNote n = rawNotes[i];
                long endTick = n.StartTick > long.MaxValue - n.DurationTicks ? long.MaxValue : n.StartTick + n.DurationTicks;
                double startMs = SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, n.StartTick, ppqnMsFactor);
                double endMs = SongTimelineBuilder.ComputeNoteEndMs(tempoChanges, tempoCursor, endTick, n.DurationTicks, startMs, ppqnMsFactor);
                HandAssignment hand = melodicCount == 1 || (uint)n.TrackIndex >= (uint)trackHands.Length
                    ? (n.NoteNumber >= SongTimelineBuilder.MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left)
                    : trackHands[n.TrackIndex];
                sortedNotes[i] = new SongNote(i, n.TrackIndex, n.Channel, n.NoteNumber, n.Velocity, n.StartTick, n.DurationTicks, startMs, Math.Max(0.0, endMs - startMs), hand);
                maxEndTick = Math.Max(maxEndTick, endTick);
            }

            if (!SongTimelineBuilder.TryBuildBarMarkers(maxEndTick, ppqn, tempoChanges, timeSigs, out BarMarker[] bars))
            {
                return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file exceeds the maximum supported bar count ({SongTimelineBuilder.MaxBarCount:N0} bars)."));
            }

            string? warning = excludedDrums > 0 ? string.Create(CultureInfo.InvariantCulture, $"Excluded {excludedDrums} drum note(s) on MIDI channel 10.") : null;
            return SongImportResult.Success(new SongModel(string.Empty, SongTimelineBuilder.ResolveTitle(displayName, null, tracks), sourcePath, midiFormat, ppqn, SongTimelineBuilder.TickToTimeMs(maxEndTick, ppqn, tempoChanges), maxEndTick, excludedDrums, tracks, sortedNotes, tempoChanges, timeSigs, keySigs, bars)
            {
                ControlChanges = controlChanges
            }, warning);
        }
        catch (MidiImportLimitExceededException ex)
        {
            AppLog.Warn(LogCategory, $"Rejected pathological MIDI '{displayName}': {ex.Message}");
            return SongImportResult.Failure(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException or ObjectDisposedException or ArithmeticException or InvalidOperationException)
        {
            return SongImportResult.Failure($"Invalid or unreadable MIDI file: {ex.Message}");
        }
        finally
        {
            if (rawNotes is not null)
            {
                ArrayPool<RawNote>.Shared.Return(rawNotes, clearArray: false);
            }
            if (trackSlices is not null)
            {
                ArrayPool<TrackSlice>.Shared.Return(trackSlices, clearArray: false);
            }
            if (rentedBytes is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBytes, clearArray: false);
            }
        }
    }

    private RawNote[]? ParseTracksInParallel(
        byte[] backing, TrackSlice[] slices, int trackCount, bool includeDrums, ref long eventCounter,
        RawTrackData[] rawTracks, List<RawMetaEvent> tempos, List<RawMetaEvent> timeSigs, List<RawMetaEvent> keySigs, List<RawControlChange> ccs,
        out int noteCount, out int excludedDrums)
    {
        var results = new TrackParseResult[trackCount];
        long sharedEvents = eventCounter;
        try
        {
            try
            {
                Parallel.For(0, trackCount, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(trackCount, Math.Min(Environment.ProcessorCount, MaxTrackParseParallelism)) },
                    t => results[t] = ParseTrackParallel(backing.AsSpan(slices[t].Offset, slices[t].Length), t, includeDrums, _limits.MaxTrackEventCount, ref sharedEvents));
            }
            catch (AggregateException aex)
            {
                AggregateException flat = aex.Flatten();
                ExceptionDispatchInfo.Capture(flat.InnerExceptions.FirstOrDefault(static e => e is OutOfMemoryException or MidiImportLimitExceededException) ?? flat.InnerExceptions[0]).Throw();
            }

            eventCounter = sharedEvents;
            noteCount = excludedDrums = 0;
            for (int t = 0; t < trackCount; t++)
            {
                TrackParseResult r = results[t];
                rawTracks[t] = r.TrackData;
                noteCount += r.NoteCount;
                excludedDrums += r.ExcludedDrumCount;
                if (r.Tempos is { Count: > 0 })
                {
                    tempos.AddRange(r.Tempos);
                }
                if (r.TimeSigs is { Count: > 0 })
                {
                    timeSigs.AddRange(r.TimeSigs);
                }
                if (r.KeySigs is { Count: > 0 })
                {
                    keySigs.AddRange(r.KeySigs);
                }
                if (r.ControlChanges is { Count: > 0 })
                {
                    ccs.AddRange(r.ControlChanges);
                }
            }
            if (noteCount == 0)
            {
                return null;
            }
            RawNote[] merged = ArrayPool<RawNote>.Shared.Rent(noteCount);
            for (int t = 0, offset = 0; t < trackCount; t++)
            {
                if (results[t].Notes is { } tn && results[t].NoteCount > 0)
                {
                    Array.Copy(tn, 0, merged, offset, results[t].NoteCount);
                    offset += results[t].NoteCount;
                }
            }
            return merged;
        }
        finally
        {
            for (int t = 0; t < trackCount; t++)
            {
                if (results[t].Notes is { } tn)
                {
                    ArrayPool<RawNote>.Shared.Return(tn, clearArray: false);
                }
            }
        }
    }

    private string BuildFileTooLargeMessage(long actualBytes)
        => actualBytes <= _limits.MaxFileSizeBytes + 1
            ? $"This MIDI file is too large (exceeds the maximum supported size of {SongTimelineBuilder.FormatBytes(_limits.MaxFileSizeBytes)}). The file is rejected to protect application memory."
            : $"This MIDI file is too large ({SongTimelineBuilder.FormatBytes(actualBytes)}; the maximum supported size is {SongTimelineBuilder.FormatBytes(_limits.MaxFileSizeBytes)}). The file is rejected to protect application memory.";

    private bool TryParseSmfHeaderAndTracks(ReadOnlySpan<byte> data, out int midiFormat, out int ppqn, out TrackSlice[] trackSlices, out int trackCount, out long totalTrackBytes, out SongImportResult? error)
    {
        midiFormat = ppqn = trackCount = 0;
        totalTrackBytes = 0;
        trackSlices = ArrayPool<TrackSlice>.Shared.Rent(16);
        if (data.Length < 14 || !data[..4].SequenceEqual("MThd"u8))
        {
            error = SongImportResult.Failure("Invalid or unreadable MIDI file: Missing MThd header chunk.");
            return false;
        }
        uint headerLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        if (headerLen < 6 || 8L + headerLen > data.Length)
        {
            error = SongImportResult.Failure("Invalid or unreadable MIDI file: Truncated MThd header chunk.");
            return false;
        }
        midiFormat = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(8, 2));
        if (midiFormat is not (0 or 1))
        {
            error = SongImportResult.Failure(midiFormat == 2
                ? "MIDI Format 2 (multi-sequence) is not supported. Please use a Type 0 or Type 1 MIDI file."
                : string.Create(CultureInfo.InvariantCulture, $"MIDI Format {midiFormat} is not supported. Please use a Type 0 or Type 1 MIDI file."));
            return false;
        }
        ushort declaredTracks = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(10, 2));
        ushort division = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        if ((division & 0x8000) != 0 || division == 0)
        {
            error = SongImportResult.Failure("Unsupported MIDI time division (only ticks-per-quarter-note MIDI files are supported).");
            return false;
        }

        ppqn = division;
        for (int pos = 8 + (int)headerLen; pos < data.Length;)
        {
            if (declaredTracks > 0 && trackCount >= declaredTracks && IsAllZeroBytes(data[pos..]))
            {
                break;
            }
            if (pos + 8 > data.Length)
            {
                error = SongImportResult.Failure("Invalid or unreadable MIDI file: Truncated chunk header.");
                return false;
            }
            uint len = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
            long nextPos = (long)pos + 8 + len;
            if (nextPos > data.Length)
            {
                error = SongImportResult.Failure("Invalid or unreadable MIDI file: Truncated chunk payload.");
                return false;
            }
            if (data.Slice(pos, 4).SequenceEqual("MTrk"u8))
            {
                if (++trackCount > _limits.MaxTrackCount)
                {
                    error = SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file has too many tracks (more than {_limits.MaxTrackCount:N0}). The file is rejected to protect application memory."));
                    return false;
                }
                if (trackCount > trackSlices.Length)
                {
                    SongTimelineBuilder.GrowPooled(ref trackSlices, trackCount - 1);
                }
                trackSlices[trackCount - 1] = new TrackSlice(pos + 8, (int)len);
                totalTrackBytes += len;
            }
            pos = (int)nextPos;
        }
        error = null;
        return true;
    }

    private static TrackParseResult ParseTrackParallel(ReadOnlySpan<byte> span, int trackIndex, bool includeDrums, int maxEvents, ref long sharedEvents)
    {
        int[] head = ArrayPool<int>.Shared.Rent(QueueSlotCount), tail = ArrayPool<int>.Shared.Rent(QueueSlotCount);
        PendingNoteOn[] pending = ArrayPool<PendingNoteOn>.Shared.Rent(256);
        RawNote[] notes = ArrayPool<RawNote>.Shared.Rent(512);
        int noteCount = 0, excludedDrums = 0;
        List<RawMetaEvent>? t = null, ts = null, ks = null;
        List<RawControlChange>? cc = null;
        try
        {
            return new TrackParseResult(ParseTrackSpan(span, trackIndex, includeDrums, true, maxEvents, ref sharedEvents, head, tail, ref pending, ref notes, ref noteCount, ref excludedDrums, ref t, ref ts, ref ks, ref cc), notes, noteCount, excludedDrums, t, ts, ks, cc);
        }
        catch
        {
            ArrayPool<RawNote>.Shared.Return(notes, clearArray: false);
            throw;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(head, clearArray: false);
            ArrayPool<int>.Shared.Return(tail, clearArray: false);
            ArrayPool<PendingNoteOn>.Shared.Return(pending, clearArray: false);
        }
    }

    private static RawTrackData ParseTrackSpan(
        ReadOnlySpan<byte> track, int trackIndex, bool includeDrums, bool isParallel, int maxEvents, ref long eventCounter,
        int[] head, int[] tail, ref PendingNoteOn[] pending, ref RawNote[] rawNotes, ref int noteCount, ref int excludedDrums,
        ref List<RawMetaEvent>? tempos, ref List<RawMetaEvent>? timeSigs, ref List<RawMetaEvent>? keySigs, ref List<RawControlChange>? ccs)
    {
        head.AsSpan(0, QueueSlotCount).Fill(-1);
        Span<int> pitchHist = stackalloc int[128];
        int pendingAlloc = 0, freeHead = -1, trackNotes = 0, trackDrums = 0, minP = int.MaxValue, maxP = int.MinValue, pos = 0, eventSeq = 0, localBatch = 0;
        long pitchSum = 0, tick = 0;
        string? trackName = null;
        byte runningStatus = 0;

        while (pos < track.Length)
        {
            tick += ReadVarLenInt(track, ref pos);
            if (pos >= track.Length)
            {
                throw new InvalidDataException("Unexpected end of MIDI track.");
            }
            byte first = track[pos], status = first >= 0x80 ? track[pos++] : runningStatus != 0 ? runningStatus : throw new InvalidDataException("Missing MIDI running status byte.");
            if (first >= 0x80)
            {
                runningStatus = status < 0xF0 ? status : (byte)0;
            }

            int seq = eventSeq++;
            if (isParallel ? (++localBatch == 256 && ((localBatch = 0) == 0) && Interlocked.Add(ref eventCounter, 256) > maxEvents) : (++eventCounter > maxEvents))
            {
                throw TooManyEvents(maxEvents);
            }

            if (status == 0xFF)
            {
                byte metaType = pos < track.Length ? track[pos++] : throw new InvalidDataException("Truncated MIDI meta event.");
                int metaLen = ReadVarLenInt(track, ref pos);
                if ((uint)metaLen > (uint)(track.Length - pos))
                {
                    throw new InvalidDataException("Truncated MIDI meta payload.");
                }
                ReadOnlySpan<byte> payload = track.Slice(pos, metaLen);
                pos += metaLen;
                if (metaType == 0x2F)
                {
                    break;
                }
                if (metaType == 0x51)
                {
                    long usPerQ = metaLen == 3 ? ((long)payload[0] << 16) | ((long)payload[1] << 8) | payload[2] : throw new InvalidDataException("Invalid SetTempo meta event length.");
                    (tempos ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, usPerQ > 0 ? usPerQ : throw new InvalidDataException("Tempo microseconds per quarter note must be positive."), 0));
                }
                else if (metaType == 0x58)
                {
                    if (metaLen < 4)
                    {
                        throw new InvalidDataException("Invalid TimeSignature meta event length.");
                    }
                    int num = payload[0] > 0 ? payload[0] : throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Time signature numerator is zero or negative ({payload[0]})."));
                    int den = payload[1] <= 7 ? (1 << payload[1]) : 4;
                    (timeSigs ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, num, den));
                }
                else if (metaType == 0x59)
                {
                    if (metaLen < 2)
                    {
                        throw new InvalidDataException("Invalid KeySignature meta event length.");
                    }
                    (keySigs ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, Math.Clamp((sbyte)payload[0], (sbyte)-7, (sbyte)7), payload[1] != 0 ? 1 : 0));
                }
                else if (metaType == 0x03 && trackName is null && DecodeMidiText(payload).Trim('\0', ' ', '\t', '\r', '\n') is { Length: > 0 } cleaned)
                {
                    trackName = cleaned;
                }
            }
            else if (status is 0xF0 or 0xF7)
            {
                int sysexLen = ReadVarLenInt(track, ref pos);
                if ((uint)sysexLen > (uint)(track.Length - pos))
                {
                    throw new InvalidDataException("Truncated SysEx payload.");
                }
                pos += sysexLen;
            }
            else if (status >= 0xF1)
            {
                throw new InvalidDataException($"Unsupported MIDI system byte 0x{status:X2}.");
            }
            else
            {
                byte msgType = (byte)(status & 0xF0);
                int need = msgType is 0xC0 or 0xD0 ? 1 : 2;
                if (pos + need > track.Length)
                {
                    throw new InvalidDataException("Truncated channel message.");
                }
                if (need == 1)
                {
                    pos++;
                    continue;
                }
                int ch = status & 0x0F, note = track[pos] & 0x7F;
                byte vel = (byte)(track[pos + 1] & 0x7F);
                pos += 2;

                if (msgType == 0x90 && vel > 0)
                {
                    int key = (ch << 7) | note, slot;
                    if (freeHead >= 0)
                    {
                        (slot, freeHead) = (freeHead, pending[freeHead].Next);
                    }
                    else
                    {
                        if (pendingAlloc == pending.Length)
                        {
                            SongTimelineBuilder.GrowPooled(ref pending, pendingAlloc);
                        }
                        slot = pendingAlloc++;
                    }
                    pending[slot] = new PendingNoteOn(tick, vel, -1);
                    if (head[key] < 0)
                    {
                        head[key] = tail[key] = slot;
                    }
                    else
                    {
                        pending[tail[key]].Next = slot;
                        tail[key] = slot;
                    }
                }
                else if (msgType is 0x80 or 0x90)
                {
                    ClosePendingNote((ch << 7) | note, ch, note, trackIndex, tick, includeDrums, head, tail, pending, ref freeHead, ref rawNotes, ref noteCount, ref excludedDrums, ref trackNotes, ref trackDrums, ref pitchSum, ref minP, ref maxP, pitchHist);
                }
                else if (msgType == 0xB0 && note == 64 && (includeDrums || ch != DrumChannelZeroBased))
                {
                    (ccs ??= new List<RawControlChange>(16)).Add(new RawControlChange(tick, trackIndex, seq, ch, 64, vel));
                }
            }
        }

        for (int key = 0; key < QueueSlotCount; key++)
        {
            while (head[key] >= 0)
            {
                ClosePendingNote(key, key >> 7, key & 0x7F, trackIndex, Math.Max(pending[head[key]].StartTick + 1L, tick), includeDrums, head, tail, pending, ref freeHead, ref rawNotes, ref noteCount, ref excludedDrums, ref trackNotes, ref trackDrums, ref pitchSum, ref minP, ref maxP, pitchHist);
            }
        }
        if (isParallel && localBatch > 0 && Interlocked.Add(ref eventCounter, localBatch) > maxEvents)
        {
            throw TooManyEvents(maxEvents);
        }

        double median = trackNotes > 0 ? SongTimelineBuilder.ComputeMedianFromHistogram(pitchHist, trackNotes) : 0.0;
        return new RawTrackData(trackIndex, trackName ?? string.Create(CultureInfo.InvariantCulture, $"Track {trackIndex + 1}"), trackNotes, trackDrums, trackNotes > 0 ? (double)pitchSum / trackNotes : 0.0, median, trackNotes > 0 ? minP : 0, trackNotes > 0 ? maxP : 0);
    }

    private static bool IsAllZeroBytes(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 0)
            {
                return false;
            }
        }
        return true;
    }

    private static string DecodeMidiText(ReadOnlySpan<byte> payload)
    {
        try
        {
            return StrictUtf8.GetString(payload);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(payload);
        }
    }

    private static MidiImportLimitExceededException TooManyEvents(int maxEvents)
        => new(string.Create(CultureInfo.InvariantCulture, $"This MIDI file contains too many MIDI events (more than {maxEvents:N0}). The file is rejected to protect application memory."));

    private static int ReadVarLenInt(ReadOnlySpan<byte> data, ref int pos)
    {
        int value = 0;
        for (int i = 0; i < 4; i++)
        {
            byte b = pos < data.Length ? data[pos++] : throw new InvalidDataException("Unexpected end of MIDI variable-length quantity.");
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }
        throw new InvalidDataException("MIDI variable-length quantity exceeds 4 bytes.");
    }

    private static void ClosePendingNote(
        int key, int channel, int noteNumber, int trackIndex, long tick, bool includeDrums,
        int[] head, int[] tail, PendingNoteOn[] pending, ref int freeHead, ref RawNote[] rawNotes, ref int noteCount,
        ref int excludedDrums, ref int trackNotes, ref int trackDrums, ref long pitchSum, ref int minP, ref int maxP, Span<int> pitchHist)
    {
        int slot = head[key];
        if (slot < 0)
        {
            return;
        }
        if ((head[key] = pending[slot].Next) < 0)
        {
            tail[key] = -1;
        }
        long startTick = pending[slot].StartTick;
        byte vel = pending[slot].Velocity;
        pending[slot].Next = freeHead;
        freeHead = slot;

        if (!includeDrums && channel == DrumChannelZeroBased)
        {
            excludedDrums++;
            trackDrums++;
            return;
        }
        if (noteCount == rawNotes.Length)
        {
            SongTimelineBuilder.GrowPooled(ref rawNotes, noteCount);
        }
        rawNotes[noteCount] = new RawNote(startTick, Math.Max(0L, tick - startTick), trackIndex, channel, noteNumber, vel, noteCount);
        noteCount++;
        trackNotes++;
        pitchSum += noteNumber;
        pitchHist[noteNumber]++;
        minP = Math.Min(minP, noteNumber);
        maxP = Math.Max(maxP, noteNumber);
    }

    private static SongControlChange[] BuildControlChanges(List<RawControlChange> rawEvents, int ppqn, TempoChange[] tempoChanges)
    {
        if (rawEvents.Count == 0)
        {
            return [];
        }
        rawEvents.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c1 && c1 != 0 ? c1 : a.TrackIndex.CompareTo(b.TrackIndex) is int c2 && c2 != 0 ? c2 : a.EventSeq.CompareTo(b.EventSeq));
        var result = new SongControlChange[rawEvents.Count];
        int cursor = 0;
        double ppqnMsFactor = ppqn * 1000.0;
        for (int i = 0; i < rawEvents.Count; i++)
        {
            RawControlChange cc = rawEvents[i];
            result[i] = new SongControlChange(cc.Tick, SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref cursor, cc.Tick, ppqnMsFactor), cc.Channel, cc.Controller, cc.Value);
        }
        return result;
    }

    private static SongTrack[] AssignDefaultTrackHands(RawTrackData[] rawTracks, out HandAssignment[] trackHands, out int melodicCount)
    {
        trackHands = new HandAssignment[rawTracks.Length];
        melodicCount = 0;
        int first = -1, second = -1;
        for (int i = 0; i < rawTracks.Length; i++)
        {
            if (rawTracks[i].NoteCount == 0)
            {
                trackHands[i] = HandAssignment.Ignored;
            }
            else if (melodicCount++ == 0)
            {
                first = i;
            }
            else if (second < 0)
            {
                second = i;
            }
        }
        if (melodicCount == 1)
        {
            trackHands[first] = HandAssignment.Right;
        }
        else if (melodicCount == 2)
        {
            HandAssignment? n0 = SongTimelineBuilder.TryParseExplicitHandName(rawTracks[first].Name), n1 = SongTimelineBuilder.TryParseExplicitHandName(rawTracks[second].Name);
            bool firstRight = n0.HasValue && n1.HasValue && n0.Value != n1.Value ? n0.Value == HandAssignment.Right : rawTracks[first].MedianPitch >= rawTracks[second].MedianPitch;
            (trackHands[first], trackHands[second]) = firstRight ? (HandAssignment.Right, HandAssignment.Left) : (HandAssignment.Left, HandAssignment.Right);
        }
        else if (melodicCount > 2)
        {
            for (int i = 0; i < rawTracks.Length; i++)
            {
                if (rawTracks[i].NoteCount > 0)
                {
                    trackHands[i] = SongTimelineBuilder.TryParseExplicitHandName(rawTracks[i].Name) ?? (rawTracks[i].MedianPitch >= SongTimelineBuilder.MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left);
                }
            }
        }
        var tracks = new SongTrack[rawTracks.Length];
        for (int i = 0; i < rawTracks.Length; i++)
        {
            RawTrackData t = rawTracks[i];
            tracks[i] = new SongTrack(t.TrackIndex, t.Name, t.NoteCount, t.DrumNoteCount, t.AveragePitch, t.MinPitch, t.MaxPitch, trackHands[i]);
        }
        return tracks;
    }

    private readonly record struct TrackSlice(int Offset, int Length);
    private struct PendingNoteOn(long startTick, byte velocity, int next)
    {
        public long StartTick = startTick;
        public byte Velocity = velocity;
        public int Next = next;
    }
    private readonly record struct RawTrackData(int TrackIndex, string Name, int NoteCount, int DrumNoteCount, double AveragePitch, double MedianPitch, int MinPitch, int MaxPitch);
    private readonly record struct RawNote(long StartTick, long DurationTicks, int TrackIndex, int Channel, int NoteNumber, int Velocity, int Sequence);
    private readonly record struct RawControlChange(long Tick, int TrackIndex, int EventSeq, int Channel, byte Controller, byte Value);
    private readonly record struct TrackParseResult(RawTrackData TrackData, RawNote[]? Notes, int NoteCount, int ExcludedDrumCount, List<RawMetaEvent>? Tempos, List<RawMetaEvent>? TimeSigs, List<RawMetaEvent>? KeySigs, List<RawControlChange>? ControlChanges);

    private sealed class RawNoteComparer : IComparer<RawNote>
    {
        public static readonly RawNoteComparer Instance = new();
        public int Compare(RawNote a, RawNote b)
            => a.StartTick.CompareTo(b.StartTick) is int c1 && c1 != 0 ? c1
            : a.TrackIndex.CompareTo(b.TrackIndex) is int c2 && c2 != 0 ? c2
            : a.NoteNumber.CompareTo(b.NoteNumber) is int c3 && c3 != 0 ? c3
            : a.Channel.CompareTo(b.Channel) is int c4 && c4 != 0 ? c4 : a.Sequence.CompareTo(b.Sequence);
    }
}
