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
    private const int DefaultUsPerQuarter = 500_000, DrumChannelZeroBased = 9, MiddleCMidiNote = 60, MaxBarCount = 100_000, QueueSlotCount = 2048;
    private const int ParallelTrackCountThreshold = 2, MaxTrackParseParallelism = 4;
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
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return SongImportResult.Failure("MIDI file path cannot be empty.");
        }
        if (!File.Exists(filePath))
        {
            return SongImportResult.Failure($"MIDI file not found: {filePath}");
        }

        try
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length == 0)
            {
                return SongImportResult.Failure("The MIDI file is empty (0 bytes).");
            }
            if (fileInfo.Length > _limits.MaxFileSizeBytes)
            {
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MIDI file '{Path.GetFileName(filePath)}' ({fileInfo.Length:N0} bytes)."));
                return SongImportResult.Failure(BuildFileTooLargeMessage(fileInfo.Length));
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Import(stream, Path.GetFileNameWithoutExtension(filePath), filePath, includeDrumChannel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Warn(LogCategory, $"Unable to open MIDI file '{Path.GetFileName(filePath)}'.", ex);
            return SongImportResult.Failure($"Unable to open MIDI file: {ex.Message}");
        }
    }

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
            if (!TryReadBoundedPooled(stream, _limits.MaxFileSizeBytes, out rentedBytes, out int dataLength, out long observedLength))
            {
                if (observedLength == 0)
                {
                    return SongImportResult.Failure("The MIDI file is empty (0 bytes).");
                }
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MIDI stream '{displayName}' ({observedLength:N0} bytes)."));
                return SongImportResult.Failure(BuildFileTooLargeMessage(observedLength));
            }

            if (dataLength == 0)
            {
                return SongImportResult.Failure("The MIDI file is empty (0 bytes).");
            }
            ReadOnlySpan<byte> data = rentedBytes.AsSpan(0, dataLength);
            if (!TryParseSmfHeaderAndTracks(data, out int midiFormat, out int ppqn, out trackSlices, out int trackCount, out long totalTrackBytes, out SongImportResult? headerError))
            {
                return headerError!;
            }

            RawTrackData[] rawTracks = trackCount > 0 ? new RawTrackData[trackCount] : [];
            var rawTempos = new List<RawMetaEvent>(4);
            var rawTimeSigs = new List<RawMetaEvent>(4);
            var rawKeySigs = new List<RawMetaEvent>(4);
            var rawControlChanges = new List<RawControlChange>(16);
            int noteCount = 0, excludedDrumCount = 0;
            long eventCounter = 0;

            if (midiFormat == 1 && trackCount >= ParallelTrackCountThreshold && totalTrackBytes >= ParallelTrackBytesThreshold)
            {
                var trackResults = new TrackParseResult[trackCount];
                try
                {
                    try
                    {
                        byte[] backing = rentedBytes!;
                        TrackSlice[] slices = trackSlices!;
                        Parallel.For(0, trackCount, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(trackCount, Math.Min(Environment.ProcessorCount, MaxTrackParseParallelism)) },
                            t => trackResults[t] = ParseTrackParallel(backing.AsSpan(slices[t].Offset, slices[t].Length), t, includeDrumChannel, _limits.MaxTrackEventCount, ref eventCounter));
                    }
                    catch (AggregateException aex)
                    {
                        AggregateException flat = aex.Flatten();
                        Exception inner = flat.InnerExceptions.FirstOrDefault(static e => e is OutOfMemoryException or MidiImportLimitExceededException) ?? flat.InnerExceptions[0];
                        ExceptionDispatchInfo.Capture(inner).Throw();
                    }

                    for (int t = 0; t < trackCount; t++)
                    {
                        rawTracks[t] = trackResults[t].TrackData;
                        noteCount += trackResults[t].NoteCount;
                        excludedDrumCount += trackResults[t].ExcludedDrumCount;
                        if (trackResults[t].Tempos is { Count: > 0 } ts)
                        {
                            rawTempos.AddRange(ts);
                        }
                        if (trackResults[t].TimeSigs is { Count: > 0 } ms)
                        {
                            rawTimeSigs.AddRange(ms);
                        }
                        if (trackResults[t].KeySigs is { Count: > 0 } ks)
                        {
                            rawKeySigs.AddRange(ks);
                        }
                        if (trackResults[t].ControlChanges is { Count: > 0 } ccs)
                        {
                            rawControlChanges.AddRange(ccs);
                        }
                    }

                    if (noteCount > 0)
                    {
                        rawNotes = ArrayPool<RawNote>.Shared.Rent(noteCount);
                        int offset = 0;
                        for (int t = 0; t < trackCount; t++)
                        {
                            if (trackResults[t].Notes is { } tn && trackResults[t].NoteCount > 0)
                            {
                                Array.Copy(tn, 0, rawNotes, offset, trackResults[t].NoteCount);
                                offset += trackResults[t].NoteCount;
                            }
                        }
                    }
                }
                finally
                {
                    for (int t = 0; t < trackCount; t++)
                    {
                        if (trackResults[t].Notes is { } tn)
                        {
                            ArrayPool<RawNote>.Shared.Return(tn, clearArray: false);
                        }
                    }
                }
            }
            else
            {
                int[] head = ArrayPool<int>.Shared.Rent(QueueSlotCount), tail = ArrayPool<int>.Shared.Rent(QueueSlotCount);
                PendingNoteOn[] pending = ArrayPool<PendingNoteOn>.Shared.Rent(256);
                rawNotes = ArrayPool<RawNote>.Shared.Rent(512);
                try
                {
                    List<RawMetaEvent>? seqT = rawTempos, seqM = rawTimeSigs, seqK = rawKeySigs;
                    List<RawControlChange>? seqCc = rawControlChanges;
                    for (int t = 0; t < trackCount; t++)
                    {
                        rawTracks[t] = ParseTrackSpan(
                            data.Slice(trackSlices![t].Offset, trackSlices[t].Length), t, includeDrumChannel, false, _limits.MaxTrackEventCount, ref eventCounter,
                            head, tail, ref pending, ref rawNotes, ref noteCount, ref excludedDrumCount, ref seqT, ref seqM, ref seqK, ref seqCc);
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
                return excludedDrumCount > 0
                    ? SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file contains only percussion notes on MIDI channel 10 ({excludedDrumCount} note(s)), which are excluded by default. No melodic notes remain to practice."))
                    : SongImportResult.Failure("This MIDI file contains no playable notes.");
            }

            if (noteCount > _limits.MaxNoteCount)
            {
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected MIDI '{displayName}' with {noteCount:N0} playable notes."));
                return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file contains too many notes ({noteCount:N0}; the maximum supported is {_limits.MaxNoteCount:N0}). The file is rejected to protect application memory."));
            }

            TempoChange[] tempoChanges = BuildTempoChanges(rawTempos, ppqn);
            TimeSignatureChange[] timeSignatures = BuildTimeSignatures(rawTimeSigs, ppqn, tempoChanges);
            KeySignatureChange[] keySignatures = BuildKeySignatures(rawKeySigs, ppqn, tempoChanges);
            SongControlChange[] controlChanges = BuildControlChanges(rawControlChanges, ppqn, tempoChanges);
            SongTrack[] tracks = AssignDefaultTrackHands(rawTracks, out HandAssignment[] trackHands, out int melodicTrackCount);
            bool singleMelodicTrack = melodicTrackCount == 1;

            Array.Sort(rawNotes, 0, noteCount, RawNoteComparer.Instance);
            var sortedNotes = new SongNote[noteCount];
            long maxNoteEndTick = 0;
            int tempoCursor = 0;
            double ppqnMsFactor = ppqn * 1000.0;

            for (int i = 0; i < noteCount; i++)
            {
                RawNote n = rawNotes[i];
                long startTick = n.StartTick, durationTicks = n.DurationTicks;
                long endTick = startTick > long.MaxValue - durationTicks ? long.MaxValue : startTick + durationTicks;
                double startTimeMs = AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, startTick, ppqnMsFactor);
                double endTimeMs = durationTicks == 0 ? startTimeMs
                    : tempoCursor + 1 >= tempoChanges.Length || endTick < tempoChanges[tempoCursor + 1].Tick
                        ? ComputeSegMs(tempoChanges[tempoCursor], endTick, ppqnMsFactor)
                        : ComputeSegMs(tempoChanges[FindTempoSegmentIndex(tempoChanges, tempoCursor + 1, endTick)], endTick, ppqnMsFactor);

                HandAssignment hand = singleMelodicTrack || (uint)n.TrackIndex >= (uint)trackHands.Length
                    ? (n.NoteNumber >= MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left)
                    : trackHands[n.TrackIndex];

                sortedNotes[i] = new SongNote(i, n.TrackIndex, n.Channel, n.NoteNumber, n.Velocity, startTick, durationTicks, startTimeMs, Math.Max(0.0, endTimeMs - startTimeMs), hand);
                if (endTick > maxNoteEndTick)
                {
                    maxNoteEndTick = endTick;
                }
            }

            double durationMs = TickToTimeMs(maxNoteEndTick, ppqn, tempoChanges);
            if (!TryBuildBarMarkers(maxNoteEndTick, ppqn, tempoChanges, timeSignatures, out BarMarker[] bars))
            {
                return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MIDI file exceeds the maximum supported bar count ({MaxBarCount:N0} bars)."));
            }

            string? warning = excludedDrumCount > 0 ? string.Create(CultureInfo.InvariantCulture, $"Excluded {excludedDrumCount} drum note(s) on MIDI channel 10.") : null;
            return SongImportResult.Success(
                new SongModel(string.Empty, ResolveTitle(displayName, tracks), sourcePath, midiFormat, ppqn, durationMs, maxNoteEndTick, excludedDrumCount, tracks, sortedNotes, tempoChanges, timeSignatures, keySignatures, bars)
                {
                    ControlChanges = controlChanges
                },
                warning);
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

    private string BuildFileTooLargeMessage(long actualBytes)
        => $"This MIDI file is too large ({FormatBytes(actualBytes)}; the maximum supported size is {FormatBytes(_limits.MaxFileSizeBytes)}). The file is rejected to protect application memory.";

    private static string FormatBytes(long bytes)
        => bytes >= 1024 * 1024 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.##} MiB") : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.##} KiB");

    private static void GrowPooled<T>(ref T[] array, int copyCount, int maxCap = int.MaxValue)
    {
        T[] grown = ArrayPool<T>.Shared.Rent((int)Math.Min((long)array.Length * 2, maxCap));
        Array.Copy(array, grown, copyCount);
        ArrayPool<T>.Shared.Return(array, clearArray: false);
        array = grown;
    }

    private static bool TryReadBoundedPooled(Stream stream, long maxBytes, out byte[]? buffer, out int length, out long observedLength)
    {
        if (stream.CanSeek)
        {
            long remaining = Math.Max(0L, stream.Length - stream.Position);
            if (remaining == 0 || remaining > maxBytes)
            {
                buffer = null;
                length = 0;
                observedLength = remaining;
                return false;
            }

            buffer = ArrayPool<byte>.Shared.Rent((int)remaining);
            int total = 0;
            while (total < remaining)
            {
                int read = stream.Read(buffer, total, (int)remaining - total);
                if (read <= 0)
                {
                    break;
                }
                total += read;
            }
            length = total;
            observedLength = total;
            return true;
        }

        buffer = ArrayPool<byte>.Shared.Rent(65536);
        int nonSeekTotal = 0, cap = (int)Math.Min(maxBytes, Array.MaxLength);
        while (true)
        {
            if (nonSeekTotal >= maxBytes)
            {
                Span<byte> probe = stackalloc byte[1];
                if (stream.Read(probe) > 0)
                {
                    length = 0;
                    observedLength = nonSeekTotal + 1L;
                    return false;
                }
                break;
            }

            if (nonSeekTotal == buffer.Length)
            {
                GrowPooled(ref buffer, nonSeekTotal, cap);
            }
            int read = stream.Read(buffer, nonSeekTotal, (int)Math.Min(buffer.Length - nonSeekTotal, maxBytes - nonSeekTotal));
            if (read <= 0)
            {
                break;
            }
            nonSeekTotal += read;
        }

        length = nonSeekTotal;
        observedLength = nonSeekTotal;
        return true;
    }

    private bool TryParseSmfHeaderAndTracks(ReadOnlySpan<byte> data, out int midiFormat, out int ppqn, out TrackSlice[] trackSlices, out int trackCount, out long totalTrackBytes, out SongImportResult? error)
    {
        midiFormat = 0;
        ppqn = 0;
        trackCount = 0;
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
            error = SongImportResult.Failure("MIDI Format 2 (multi-sequence) is not supported. Please use a Type 0 or Type 1 MIDI file.");
            return false;
        }

        ushort division = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(12, 2));
        if ((division & 0x8000) != 0 || division == 0)
        {
            error = SongImportResult.Failure("Unsupported MIDI time division (only ticks-per-quarter-note MIDI files are supported).");
            return false;
        }

        ppqn = division;
        int pos = 8 + (int)headerLen;
        while (pos < data.Length)
        {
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
                    GrowPooled(ref trackSlices, trackCount - 1);
                }
                trackSlices[trackCount - 1] = new TrackSlice(pos + 8, (int)len);
                totalTrackBytes += len;
            }

            pos = (int)nextPos;
        }

        error = null;
        return true;
    }

    private static TrackParseResult ParseTrackParallel(ReadOnlySpan<byte> trackSpan, int trackIndex, bool includeDrumChannel, int maxEvents, ref long sharedEventCount)
    {
        int[] head = ArrayPool<int>.Shared.Rent(QueueSlotCount), tail = ArrayPool<int>.Shared.Rent(QueueSlotCount);
        PendingNoteOn[] pending = ArrayPool<PendingNoteOn>.Shared.Rent(256);
        RawNote[] localNotes = ArrayPool<RawNote>.Shared.Rent(512);
        int noteCount = 0, excludedDrumCount = 0;
        List<RawMetaEvent>? tempos = null, timeSigs = null, keySigs = null;
        List<RawControlChange>? controlChanges = null;

        try
        {
            RawTrackData td = ParseTrackSpan(trackSpan, trackIndex, includeDrumChannel, true, maxEvents, ref sharedEventCount, head, tail, ref pending, ref localNotes, ref noteCount, ref excludedDrumCount, ref tempos, ref timeSigs, ref keySigs, ref controlChanges);
            return new TrackParseResult(td, localNotes, noteCount, excludedDrumCount, tempos, timeSigs, keySigs, controlChanges);
        }
        catch { ArrayPool<RawNote>.Shared.Return(localNotes, clearArray: false); throw; }
        finally
        {
            ArrayPool<int>.Shared.Return(head, clearArray: false);
            ArrayPool<int>.Shared.Return(tail, clearArray: false);
            ArrayPool<PendingNoteOn>.Shared.Return(pending, clearArray: false);
        }
    }

    private static RawTrackData ParseTrackSpan(
        ReadOnlySpan<byte> track, int trackIndex, bool includeDrumChannel, bool isParallel, int maxEvents, ref long eventCounter,
        int[] head, int[] tail, ref PendingNoteOn[] pending, ref RawNote[] rawNotes, ref int noteCount, ref int excludedDrumCount,
        ref List<RawMetaEvent>? rawTempos, ref List<RawMetaEvent>? rawTimeSigs, ref List<RawMetaEvent>? rawKeySigs,
        ref List<RawControlChange>? rawControlChanges)
    {
        head.AsSpan(0, QueueSlotCount).Fill(-1);
        int pendingAllocated = 0, freeHead = -1, trackNoteCount = 0, trackDrumCount = 0, minPitch = int.MaxValue, maxPitch = int.MinValue, pos = 0, eventSeq = 0, localBatch = 0;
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
            byte first = track[pos], status;
            if (first >= 0x80)
            {
                status = first;
                pos++;
                runningStatus = status < 0xF0 ? status : (byte)0;
            }
            else if (runningStatus != 0)
            {
                status = runningStatus;
            }
            else
            {
                throw new InvalidDataException("Missing MIDI running status byte.");
            }

            int seq = eventSeq++;
            if (isParallel)
            {
                if (++localBatch == 256)
                {
                    localBatch = 0;
                    if (Interlocked.Add(ref eventCounter, 256) > maxEvents)
                    {
                        throw TooManyEvents(maxEvents);
                    }
                }
            }
            else if (++eventCounter > maxEvents)
            {
                throw TooManyEvents(maxEvents);
            }

            if (status == 0xFF)
            {
                if (pos >= track.Length)
                {
                    throw new InvalidDataException("Truncated MIDI meta event.");
                }
                byte metaType = track[pos++];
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
                    if (metaLen != 3)
                    {
                        throw new InvalidDataException("Invalid SetTempo meta event length.");
                    }
                    long usPerQ = ((long)payload[0] << 16) | ((long)payload[1] << 8) | payload[2];
                    if (usPerQ <= 0)
                    {
                        throw new InvalidDataException("Tempo microseconds per quarter note must be positive.");
                    }
                    (rawTempos ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, usPerQ, 0));
                }
                else if (metaType == 0x58)
                {
                    if (metaLen < 4)
                    {
                        throw new InvalidDataException("Invalid TimeSignature meta event length.");
                    }
                    int num = payload[0];
                    if (num <= 0)
                    {
                        throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"Time signature numerator is zero or negative ({num})."));
                    }
                    int den = payload[1] < 31 ? (1 << payload[1]) : 0;
                    if (den <= 0 || (den & (den - 1)) != 0)
                    {
                        num = 4;
                        den = 4;
                    }
                    (rawTimeSigs ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, num, den));
                }
                else if (metaType == 0x59)
                {
                    if (metaLen < 2)
                    {
                        throw new InvalidDataException("Invalid KeySignature meta event length.");
                    }
                    (rawKeySigs ??= new List<RawMetaEvent>(4)).Add(new RawMetaEvent(tick, trackIndex, seq, Math.Clamp((sbyte)payload[0], (sbyte)-7, (sbyte)7), payload[1] != 0 ? 1 : 0));
                }
                else if (metaType == 0x03 && trackName is null)
                {
                    string cleaned = DecodeMidiText(payload).Trim('\0', ' ', '\t', '\r', '\n');
                    if (!string.IsNullOrEmpty(cleaned))
                    {
                        trackName = cleaned;
                    }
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
                if (msgType is 0xC0 or 0xD0)
                {
                    if (pos >= track.Length)
                    {
                        throw new InvalidDataException("Truncated channel message.");
                    }
                    pos++;
                    continue;
                }
                if (pos + 2 > track.Length)
                {
                    throw new InvalidDataException("Truncated channel message.");
                }
                int channel = status & 0x0F, noteNumber = track[pos] & 0x7F;
                byte velocity = (byte)(track[pos + 1] & 0x7F);
                pos += 2;

                if (msgType == 0x90 && velocity > 0)
                {
                    int key = (channel << 7) | noteNumber, slotIdx;
                    if (freeHead >= 0)
                    {
                        slotIdx = freeHead;
                        freeHead = pending[slotIdx].Next;
                    }
                    else
                    {
                        if (pendingAllocated == pending.Length)
                        {
                            GrowPooled(ref pending, pendingAllocated);
                        }
                        slotIdx = pendingAllocated++;
                    }
                    pending[slotIdx] = new PendingNoteOn(tick, velocity, -1);
                    if (head[key] < 0)
                    {
                        head[key] = slotIdx;
                        tail[key] = slotIdx;
                    }
                    else
                    {
                        pending[tail[key]].Next = slotIdx;
                        tail[key] = slotIdx;
                    }
                }
                else if (msgType is 0x80 or 0x90)
                {
                    ClosePendingNote((channel << 7) | noteNumber, channel, noteNumber, trackIndex, tick, includeDrumChannel, head, tail, pending, ref freeHead, ref rawNotes, ref noteCount, ref excludedDrumCount, ref trackNoteCount, ref trackDrumCount, ref pitchSum, ref minPitch, ref maxPitch);
                }
                else if (msgType == 0xB0 && noteNumber == 64 && (includeDrumChannel || channel != DrumChannelZeroBased))
                {
                    (rawControlChanges ??= new List<RawControlChange>(16)).Add(new RawControlChange(tick, trackIndex, seq, channel, 64, velocity));
                }
            }
        }

        for (int key = 0; key < QueueSlotCount; key++)
        {
            while (head[key] >= 0)
            {
                int channel = key >> 7;
                int noteNumber = key & 0x7F;
                long endTick = Math.Max(pending[head[key]].StartTick + 1L, tick);
                ClosePendingNote(key, channel, noteNumber, trackIndex, endTick, includeDrumChannel, head, tail, pending, ref freeHead, ref rawNotes, ref noteCount, ref excludedDrumCount, ref trackNoteCount, ref trackDrumCount, ref pitchSum, ref minPitch, ref maxPitch);
            }
        }

        if (isParallel && localBatch > 0 && Interlocked.Add(ref eventCounter, localBatch) > maxEvents)
        {
            throw TooManyEvents(maxEvents);
        }
        return new RawTrackData(trackIndex, trackName ?? string.Create(CultureInfo.InvariantCulture, $"Track {trackIndex + 1}"), trackNoteCount, trackDrumCount, trackNoteCount > 0 ? (double)pitchSum / trackNoteCount : 0.0, trackNoteCount > 0 ? minPitch : 0, trackNoteCount > 0 ? maxPitch : 0);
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
            if (pos >= data.Length)
            {
                throw new InvalidDataException("Unexpected end of MIDI variable-length quantity.");
            }
            byte b = data[pos++];
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException("MIDI variable-length quantity exceeds 4 bytes.");
    }

    private static void ClosePendingNote(
        int key, int channel, int noteNumber, int trackIndex, long tick, bool includeDrumChannel,
        int[] head, int[] tail, PendingNoteOn[] pending, ref int freeHead, ref RawNote[] rawNotes, ref int noteCount,
        ref int excludedDrumCount, ref int trackNoteCount, ref int trackDrumCount, ref long pitchSum, ref int minPitch, ref int maxPitch)
    {
        int slotIdx = head[key];
        if (slotIdx < 0)
        {
            return;
        }
        head[key] = pending[slotIdx].Next;
        if (head[key] < 0)
        {
            tail[key] = -1;
        }
        long startTick = pending[slotIdx].StartTick;
        byte velocity = pending[slotIdx].Velocity;
        pending[slotIdx].Next = freeHead;
        freeHead = slotIdx;

        if (!includeDrumChannel && channel == DrumChannelZeroBased)
        {
            excludedDrumCount++;
            trackDrumCount++;
            return;
        }
        if (noteCount == rawNotes.Length)
        {
            GrowPooled(ref rawNotes, noteCount);
        }
        rawNotes[noteCount] = new RawNote(startTick, Math.Max(0L, tick - startTick), trackIndex, channel, noteNumber, velocity, noteCount);
        noteCount++;
        trackNoteCount++;
        pitchSum += noteNumber;
        minPitch = Math.Min(minPitch, noteNumber);
        maxPitch = Math.Max(maxPitch, noteNumber);
    }

    private static int SortAndFilterMeta(List<RawMetaEvent> events, bool dedupeRedundant, long initA, int initB)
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

        int effective = 0;
        long activeA = initA;
        int activeB = initB;
        for (int i = 0; i < unique; i++)
        {
            RawMetaEvent ev = events[i];
            if (ev.Tick > 0 && ev.ArgA == activeA && ev.ArgB == activeB)
            {
                continue;
            }
            activeA = ev.ArgA;
            activeB = ev.ArgB;
            events[effective++] = ev;
        }

        return effective;
    }

    private static double ComputeSegMs(TempoChange seg, long tick, double ppqnMsFactor)
        => tick <= 0 || ppqnMsFactor <= 0.0 ? 0.0 : seg.TimeMs + (double)(tick - seg.Tick) * seg.MicrosecondsPerQuarterNote / ppqnMsFactor;

    private static double AdvanceTempoCursorMs(TempoChange[] tempoChanges, ref int cursor, long tick, double ppqnMsFactor)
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

    private static TempoChange[] BuildTempoChanges(List<RawMetaEvent> rawEvents, int ppqn)
    {
        if (rawEvents.Count == 0)
        {
            return [new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter)];
        }
        int count = SortAndFilterMeta(rawEvents, true, DefaultUsPerQuarter, 0);
        if (count == 0)
        {
            return [new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter)];
        }

        bool needsZero = rawEvents[0].Tick > 0;
        var result = new TempoChange[count + (needsZero ? 1 : 0)];
        int outIdx = 0;
        if (needsZero)
        {
            result[outIdx++] = new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter);
        }
        double ppqnMsFactor = ppqn * 1000.0;
        for (int i = 0; i < count; i++)
        {
            RawMetaEvent ev = rawEvents[i];
            double timeMs = outIdx > 0 ? ComputeSegMs(result[outIdx - 1], ev.Tick, ppqnMsFactor) : 0.0;
            result[outIdx++] = new TempoChange(ev.Tick, timeMs, ev.ArgA, 60_000_000.0 / ev.ArgA);
        }

        return result;
    }

    private static TimeSignatureChange[] BuildTimeSignatures(List<RawMetaEvent> rawEvents, int ppqn, TempoChange[] tempoChanges)
    {
        if (rawEvents.Count == 0)
        {
            return [new TimeSignatureChange(0L, 0.0, 4, 4)];
        }
        int count = SortAndFilterMeta(rawEvents, true, 4, 4);
        if (count == 0)
        {
            return [new TimeSignatureChange(0L, 0.0, 4, 4)];
        }

        bool needsZero = rawEvents[0].Tick > 0;
        var result = new TimeSignatureChange[count + (needsZero ? 1 : 0)];
        int outIdx = 0, cursor = 0;
        double ppqnMsFactor = ppqn * 1000.0;
        if (needsZero)
        {
            result[outIdx++] = new TimeSignatureChange(0L, 0.0, 4, 4);
        }
        for (int i = 0; i < count; i++)
        {
            result[outIdx++] = new TimeSignatureChange(rawEvents[i].Tick, AdvanceTempoCursorMs(tempoChanges, ref cursor, rawEvents[i].Tick, ppqnMsFactor), (int)rawEvents[i].ArgA, rawEvents[i].ArgB);
        }
        return result;
    }

    private static KeySignatureChange[] BuildKeySignatures(List<RawMetaEvent> rawEvents, int ppqn, TempoChange[] tempoChanges)
    {
        if (rawEvents.Count == 0)
        {
            return [new KeySignatureChange(0L, 0.0, 0, false)];
        }
        int count = SortAndFilterMeta(rawEvents, false, 0, 0);
        bool needsZero = rawEvents[0].Tick > 0;
        var result = new KeySignatureChange[count + (needsZero ? 1 : 0)];
        int outIdx = 0, cursor = 0;
        double ppqnMsFactor = ppqn * 1000.0;
        if (needsZero)
        {
            result[outIdx++] = new KeySignatureChange(0L, 0.0, 0, false);
        }
        for (int i = 0; i < count; i++)
        {
            result[outIdx++] = new KeySignatureChange(rawEvents[i].Tick, AdvanceTempoCursorMs(tempoChanges, ref cursor, rawEvents[i].Tick, ppqnMsFactor), (sbyte)rawEvents[i].ArgA, rawEvents[i].ArgB != 0);
        }
        return result;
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
            result[i] = new SongControlChange(cc.Tick, AdvanceTempoCursorMs(tempoChanges, ref cursor, cc.Tick, ppqnMsFactor), cc.Channel, cc.Controller, cc.Value);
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
            if (rawTracks[i].NoteCount > 0)
            {
                melodicCount++;
                if (first < 0)
                {
                    first = i;
                }
                else if (second < 0)
                {
                    second = i;
                }
            }
            else
            {
                trackHands[i] = HandAssignment.Ignored;
            }
        }

        if (melodicCount == 1)
        {
            trackHands[first] = HandAssignment.Right;
        }
        else if (melodicCount == 2)
        {
            bool fh = rawTracks[first].AveragePitch >= rawTracks[second].AveragePitch;
            trackHands[first] = fh ? HandAssignment.Right : HandAssignment.Left;
            trackHands[second] = fh ? HandAssignment.Left : HandAssignment.Right;
        }
        else if (melodicCount > 2)
        {
            for (int i = 0; i < rawTracks.Length; i++)
            {
                if (rawTracks[i].NoteCount > 0)
                {
                    trackHands[i] = rawTracks[i].AveragePitch >= MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left;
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

    private static bool TryBuildBarMarkers(long maxNoteEndTick, int ppqn, TempoChange[] tempoChanges, TimeSignatureChange[] timeSignatures, out BarMarker[] barMarkers)
    {
        long coverageEndTick = Math.Max(1L, maxNoteEndTick), tick = 0;
        var bars = new List<BarMarker>((int)Math.Min(MaxBarCount, Math.Max(4L, coverageEndTick / Math.Max(1L, 4L * ppqn) + 2)));
        double startTimeMs = 0.0, ppqnMsFactor = ppqn * 1000.0;
        int barNumber = 1, tsIndex = 0, tempoCursor = 0;

        while (tick < coverageEndTick)
        {
            if (bars.Count >= MaxBarCount)
            {
                barMarkers = [];
                return false;
            }
            while (tsIndex + 1 < timeSignatures.Length && timeSignatures[tsIndex + 1].Tick <= tick)
            {
                tsIndex++;
            }
            TimeSignatureChange ts = timeSignatures[tsIndex];
            long ticksPerBar = Math.Max(1L, (long)ts.Numerator * ppqn * 4 / ts.Denominator);
            long barEndTick = tsIndex + 1 < timeSignatures.Length ? Math.Min(tick + ticksPerBar, timeSignatures[tsIndex + 1].Tick) : tick + ticksPerBar;
            if (barEndTick <= tick)
            {
                barEndTick = tick + ticksPerBar;
            }
            double endTimeMs = AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, barEndTick, ppqnMsFactor);
            bars.Add(new BarMarker(barNumber++, tick, barEndTick - tick, startTimeMs, endTimeMs, ts.Numerator, ts.Denominator));
            tick = barEndTick;
            startTimeMs = endTimeMs;
        }

        barMarkers = bars.ToArray();
        return true;
    }

    private static int FindTempoSegmentIndex(TempoChange[] tempoChanges, int minIndex, long tick)
    {
        int lo = minIndex, hi = tempoChanges.Length - 1, index = Math.Max(0, minIndex - 1);
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (tempoChanges[mid].Tick <= tick)
            {
                index = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return index;
    }

    private static double TickToTimeMs(long tick, int ppqn, TempoChange[] tempoChanges)
        => tick <= 0 || ppqn <= 0 ? 0.0 : ComputeSegMs(tempoChanges[tempoChanges.Length == 1 ? 0 : FindTempoSegmentIndex(tempoChanges, 0, tick)], tick, ppqn * 1000.0);

    private static string ResolveTitle(string displayName, SongTrack[] tracks)
    {
        string trimmed = (displayName ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            return trimmed;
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

    private readonly record struct TrackSlice(int Offset, int Length);
    private struct PendingNoteOn(long startTick, byte velocity, int next)
    {
        public long StartTick = startTick; public byte Velocity = velocity; public int Next = next;
    }
    private readonly record struct RawTrackData(int TrackIndex, string Name, int NoteCount, int DrumNoteCount, double AveragePitch, int MinPitch, int MaxPitch);
    private readonly record struct RawNote(long StartTick, long DurationTicks, int TrackIndex, int Channel, int NoteNumber, int Velocity, int Sequence);
    private readonly record struct RawMetaEvent(long Tick, int TrackIndex, int EventSeq, long ArgA, int ArgB);
    private readonly record struct RawControlChange(long Tick, int TrackIndex, int EventSeq, int Channel, byte Controller, byte Value);
    private struct TrackParseResult(RawTrackData td, RawNote[]? notes, int nc, int dc, List<RawMetaEvent>? t, List<RawMetaEvent>? ts, List<RawMetaEvent>? ks, List<RawControlChange>? cc)
    {
        public RawTrackData TrackData = td; public RawNote[]? Notes = notes; public int NoteCount = nc, ExcludedDrumCount = dc;
        public List<RawMetaEvent>? Tempos = t, TimeSigs = ts, KeySigs = ks;
        public List<RawControlChange>? ControlChanges = cc;
    }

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
