using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;

namespace Stavefall.Core.Notation;

/// <summary>Streaming, zero-DOM MusicXML (<c>.musicxml</c>, <c>.xml</c>) and compressed MusicXML (<c>.mxl</c>) parser producing <see cref="SongModel"/>.</summary>
public sealed class MusicXmlImporter
{
    private const int DefaultPpqn = 480, DefaultVelocity = 80, MaxZipEntries = 2048, MaxStaffClefsPerPart = 32, MaxRepeatPasses = 4;
    private const long DefaultMaxInputBytes = 16L * 1024 * 1024, MaxContainerXmlBytes = 1024L * 1024;
    private const double MaxSingleDurationQuarters = 4096.0;
    private const long MaxTotalTicks = (long)SongTimelineBuilder.MaxBarCount * 4L * DefaultPpqn * 4L;
    private const string LogCategory = "MusicXmlImport", OutOfRangeDurationError = "This MusicXML file contains an out-of-range duration or measure length.";
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly MidiImportLimits _limits;
    private readonly long _maxUncompressedXmlBytes;
    private readonly int _maxXmlElementCount;

    /// <summary>Initializes a new instance of <see cref="MusicXmlImporter"/>.</summary>
    public MusicXmlImporter(MidiImportLimits? limits = null)
    {
        _limits = limits ?? new MidiImportLimits { MaxFileSizeBytes = DefaultMaxInputBytes };
        _limits.Validate();
        _maxUncompressedXmlBytes = Math.Clamp(_limits.MaxFileSizeBytes * 8L, _limits.MaxFileSizeBytes, 32L * 1024 * 1024);
        _maxXmlElementCount = (int)Math.Min(int.MaxValue, Math.Max(250_000L, _limits.MaxTrackEventCount * 8L));
    }

    /// <summary>Gets the resource limits enforced by this importer.</summary>
    public MidiImportLimits Limits => _limits;

    /// <summary>Imports a MusicXML (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>) file from disk.</summary>
    public SongImportResult ImportFile(string filePath)
        => SongTimelineBuilder.ImportFileWithChecks(filePath, "MusicXML", LogCategory, _limits.MaxFileSizeBytes, len => BuildTooLargeMsg(len, _limits.MaxFileSizeBytes), s => ImportStream(s, filePath));

    /// <summary>Imports a MusicXML (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>) document from a readable stream.</summary>
    public SongImportResult ImportStream(Stream stream, string fileNameOrPath, string? songIdOverride = null)
    {
        if (stream is null || !stream.CanRead)
        {
            return SongImportResult.Failure(stream is null ? "MusicXML stream cannot be null." : "MusicXML stream is not readable.");
        }
        string safeName = fileNameOrPath ?? string.Empty, songId = songIdOverride ?? string.Empty;
        byte[]? rentedInput = null, rentedScore = null;
        try
        {
            if (!SongTimelineBuilder.TryReadBoundedPooled(stream, _limits.MaxFileSizeBytes, out rentedInput, out int inputLen, out long observed))
            {
                if (observed == 0)
                {
                    return SongImportResult.Failure("The MusicXML file is empty (0 bytes).");
                }
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MusicXML stream '{Path.GetFileName(safeName)}' ({observed:N0} bytes)."));
                return SongImportResult.Failure(BuildTooLargeMsg(observed, _limits.MaxFileSizeBytes));
            }
            string ext = Path.GetExtension(safeName);
            byte[] xmlBuf = rentedInput!;
            int xmlLen = inputLen;
            if (ext.Equals(".mxl", StringComparison.OrdinalIgnoreCase) || (ext.Length == 0 && rentedInput.AsSpan(0, inputLen).StartsWith("PK\x03\x04"u8)))
            {
                if (!TryExtractScoreFromMxl(rentedInput!, inputLen, out rentedScore, out xmlLen, out string? mxlErr))
                {
                    return SongImportResult.Failure(mxlErr!);
                }
                xmlBuf = rentedScore!;
            }
            if (xmlLen <= _maxUncompressedXmlBytes)
            {
                using var fastCtx = new ParseContext(_limits, _maxXmlElementCount);
                if (TryParseScoreUtf8(xmlBuf.AsSpan(0, xmlLen), false, fastCtx, out string? domainErr))
                {
                    return domainErr is not null ? SongImportResult.Failure(domainErr) : FinalizeSong(fastCtx, safeName, songId);
                }
            }
            byte[] normalized = NormalizeXmlWithSafeReader(xmlBuf, xmlLen);
            if (normalized.Length == 0)
            {
                return SongImportResult.Failure("MusicXML document has no root element.");
            }
            using var fallbackCtx = new ParseContext(_limits, _maxXmlElementCount);
            return TryParseScoreUtf8(normalized, true, fallbackCtx, out string? err)
                ? (err is not null ? SongImportResult.Failure(err) : FinalizeSong(fallbackCtx, safeName, songId))
                : SongImportResult.Failure("Invalid or unreadable MusicXML file: unexpected XML structure.");
        }
        catch (OutOfMemoryException ex)
        {
            AppLog.Error(LogCategory, $"Out of memory while importing MusicXML '{Path.GetFileName(safeName)}'.", ex);
            return SongImportResult.Failure("This MusicXML file is too large to import within the available memory.");
        }
        catch (XmlException ex)
        {
            return SongImportResult.Failure($"Invalid XML in MusicXML file: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException or ObjectDisposedException or ArithmeticException or InvalidOperationException)
        {
            return SongImportResult.Failure($"Invalid or unreadable MusicXML file: {ex.Message}");
        }
        finally
        {
            if (rentedScore is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedScore, clearArray: false);
            }
            if (rentedInput is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedInput, clearArray: false);
            }
        }
    }

    private static XmlReader CreateSafeReader(Stream stream, long maxBytes)
        => XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true, MaxCharactersFromEntities = 1024, MaxCharactersInDocument = Math.Max(1024L, maxBytes) });

    private byte[] NormalizeXmlWithSafeReader(byte[] xmlBuf, int xmlLen)
    {
        using var src = new MemoryStream(xmlBuf, 0, xmlLen, writable: false);
        using XmlReader r = CreateSafeReader(src, _maxUncompressedXmlBytes);
        if (r.MoveToContent() != XmlNodeType.Element)
        {
            return [];
        }
        using var dst = new BoundedMemoryStream(Math.Min(xmlLen, 65536), _maxUncompressedXmlBytes);
        int elements = 0;
        using (var w = XmlWriter.Create(dst, new XmlWriterSettings { Encoding = Utf8NoBom, OmitXmlDeclaration = true, CheckCharacters = false }))
        {
            do
            {
                if (r.NodeType == XmlNodeType.Element)
                {
                    if (++elements > _maxXmlElementCount)
                    {
                        throw new InvalidDataException($"This MusicXML file contains too many XML elements (more than {_maxXmlElementCount:N0}).");
                    }
                    bool empty = r.IsEmptyElement;
                    w.WriteStartElement(r.LocalName);
                    if (r.MoveToFirstAttribute())
                    {
                        do
                        {
                            if (r.Prefix != "xmlns" && r.LocalName != "xmlns")
                            {
                                w.WriteAttributeString(r.LocalName, r.Value);
                            }
                        }
                        while (r.MoveToNextAttribute());
                    }
                    if (empty)
                    {
                        w.WriteEndElement();
                    }
                }
                else if (r.NodeType == XmlNodeType.EndElement)
                {
                    w.WriteEndElement();
                }
                else if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
                {
                    w.WriteString(r.Value);
                }
            }
            while (r.Read());
        }
        return dst.ToArray();
    }

    private sealed class BoundedMemoryStream(int capacity, long maxBytes) : MemoryStream(capacity)
    {
        private void EnsureWithinBound(int count)
        {
            if (Position + count > maxBytes)
            {
                throw new InvalidDataException(BuildTooLargeMsg(Position + count, maxBytes));
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWithinBound(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWithinBound(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureWithinBound(1);
            base.WriteByte(value);
        }
    }

    private bool TryExtractScoreFromMxl(byte[] zipBytes, int zipLen, out byte[]? scoreBuf, out int scoreLen, out string? error)
    {
        (scoreBuf, scoreLen) = (null, 0);
        using var ms = new MemoryStream(zipBytes, 0, zipLen, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > MaxZipEntries)
        {
            error = "Invalid or unsafe MXL archive: too many entries.";
            return false;
        }
        foreach (ZipArchiveEntry e in archive.Entries)
        {
            if (!IsSafeArchivePath(e.FullName))
            {
                error = $"Unsafe path entry in MXL archive: '{e.FullName}'.";
                return false;
            }
        }
        if (FindArchiveEntry(archive, "META-INF/container.xml") is not { } containerEntry)
        {
            error = "Invalid MXL archive: missing META-INF/container.xml.";
            return false;
        }
        string? rootFilePath;
        byte[]? containerBuf = null;
        try
        {
            if (!TryReadArchiveEntryPooled(containerEntry, MaxContainerXmlBytes, out containerBuf, out int cLen, out string? cErr))
            {
                error = cErr ?? "Unable to read META-INF/container.xml from MXL archive.";
                return false;
            }
            using var cs = new MemoryStream(containerBuf!, 0, cLen, writable: false);
            using XmlReader cr = CreateSafeReader(cs, MaxContainerXmlBytes);
            rootFilePath = ExtractRootFilePath(cr);
        }
        finally
        {
            if (containerBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(containerBuf, clearArray: false);
            }
        }
        if (string.IsNullOrWhiteSpace(rootFilePath) || !TryNormalizeArchivePath(rootFilePath, out string normalizedRootPath))
        {
            error = string.IsNullOrWhiteSpace(rootFilePath) ? "Invalid MXL container.xml: missing <rootfile full-path=\"...\">." : $"Unsafe rootfile path in MXL container.xml: '{rootFilePath}'.";
            return false;
        }
        return FindArchiveEntry(archive, normalizedRootPath) is { } scoreEntry
            ? TryReadArchiveEntryPooled(scoreEntry, _maxUncompressedXmlBytes, out scoreBuf, out scoreLen, out error)
            : Fail($"Invalid MXL archive: rootfile '{rootFilePath}' was not found.", out error);
        static bool Fail(string msg, out string? err)
        {
            err = msg;
            return false;
        }
    }

    private enum Region : byte
    {
        None, Measure, Note, Pitch, Notations, Technical, Attrs, Time, Key, Clef, Dir, Metro, Backup, Forward, Barline
    }

    private enum Tag : byte
    {
        Other, ScorePartwise, ScoreTimewise, WorkTitle, MovementTitle, ScorePart, PartName, Part, Measure,
        Note, Grace, Chord, Rest, Unpitched, Duration, Staff, Voice, Tie, Pitch, Step, Octave, Alter, Notations, Tied, Technical, Fingering,
        Attributes, Divisions, Staves, Time, Beats, BeatType, Key, Fifths, Mode, Clef, Sign,
        Direction, Offset, Sound, Metronome, PerMinute, BeatUnit, BeatUnitDot, Pedal, Backup, Forward,
        Barline, Repeat, Ending
    }

    private static Tag ClassifyTag(ReadOnlySpan<byte> n) => n.Length switch
    {
        3 => n.SequenceEqual("tie"u8) ? Tag.Tie : n.SequenceEqual("key"u8) ? Tag.Key : Tag.Other,
        4 => n[0] switch
        {
            (byte)'n' when n.SequenceEqual("note"u8) => Tag.Note,
            (byte)'s' when n.SequenceEqual("step"u8) => Tag.Step,
            (byte)'s' when n.SequenceEqual("sign"u8) => Tag.Sign,
            (byte)'p' when n.SequenceEqual("part"u8) => Tag.Part,
            (byte)'r' when n.SequenceEqual("rest"u8) => Tag.Rest,
            (byte)'t' when n.SequenceEqual("tied"u8) => Tag.Tied,
            (byte)'t' when n.SequenceEqual("time"u8) => Tag.Time,
            (byte)'m' when n.SequenceEqual("mode"u8) => Tag.Mode,
            (byte)'c' when n.SequenceEqual("clef"u8) => Tag.Clef,
            _ => Tag.Other
        },
        5 => n[0] switch
        {
            (byte)'p' when n.SequenceEqual("pitch"u8) => Tag.Pitch,
            (byte)'p' when n.SequenceEqual("pedal"u8) => Tag.Pedal,
            (byte)'s' when n.SequenceEqual("staff"u8) => Tag.Staff,
            (byte)'s' when n.SequenceEqual("sound"u8) => Tag.Sound,
            (byte)'v' when n.SequenceEqual("voice"u8) => Tag.Voice,
            (byte)'c' when n.SequenceEqual("chord"u8) => Tag.Chord,
            (byte)'g' when n.SequenceEqual("grace"u8) => Tag.Grace,
            (byte)'a' when n.SequenceEqual("alter"u8) => Tag.Alter,
            (byte)'b' when n.SequenceEqual("beats"u8) => Tag.Beats,
            _ => Tag.Other
        },
        6 => n[0] switch
        {
            (byte)'o' when n.SequenceEqual("octave"u8) => Tag.Octave,
            (byte)'o' when n.SequenceEqual("offset"u8) => Tag.Offset,
            (byte)'b' when n.SequenceEqual("backup"u8) => Tag.Backup,
            (byte)'s' when n.SequenceEqual("staves"u8) => Tag.Staves,
            (byte)'f' when n.SequenceEqual("fifths"u8) => Tag.Fifths,
            (byte)'r' when n.SequenceEqual("repeat"u8) => Tag.Repeat,
            (byte)'e' when n.SequenceEqual("ending"u8) => Tag.Ending,
            _ => Tag.Other
        },
        7 => n.SequenceEqual("measure"u8) ? Tag.Measure : n.SequenceEqual("forward"u8) ? Tag.Forward : n.SequenceEqual("barline"u8) ? Tag.Barline : Tag.Other,
        8 => n.SequenceEqual("duration"u8) ? Tag.Duration : Tag.Other,
        9 => n[0] switch
        {
            (byte)'d' when n.SequenceEqual("divisions"u8) => Tag.Divisions,
            (byte)'d' when n.SequenceEqual("direction"u8) => Tag.Direction,
            (byte)'n' when n.SequenceEqual("notations"u8) => Tag.Notations,
            (byte)'t' when n.SequenceEqual("technical"u8) => Tag.Technical,
            (byte)'f' when n.SequenceEqual("fingering"u8) => Tag.Fingering,
            (byte)'u' when n.SequenceEqual("unpitched"u8) => Tag.Unpitched,
            (byte)'b' when n.SequenceEqual("beat-type"u8) => Tag.BeatType,
            (byte)'b' when n.SequenceEqual("beat-unit"u8) => Tag.BeatUnit,
            (byte)'p' when n.SequenceEqual("part-name"u8) => Tag.PartName,
            (byte)'m' when n.SequenceEqual("metronome"u8) => Tag.Metronome,
            _ => Tag.Other
        },
        10 => n.SequenceEqual("attributes"u8) ? Tag.Attributes : n.SequenceEqual("score-part"u8) ? Tag.ScorePart : n.SequenceEqual("work-title"u8) ? Tag.WorkTitle : n.SequenceEqual("per-minute"u8) ? Tag.PerMinute : Tag.Other,
        13 => n.SequenceEqual("beat-unit-dot"u8) ? Tag.BeatUnitDot : Tag.Other,
        14 => n.SequenceEqual("score-partwise"u8) ? Tag.ScorePartwise : n.SequenceEqual("score-timewise"u8) ? Tag.ScoreTimewise : n.SequenceEqual("movement-title"u8) ? Tag.MovementTitle : Tag.Other,
        _ => Tag.Other
    };

    private static bool TryParseScoreUtf8(ReadOnlySpan<byte> utf8, bool allowEntities, ParseContext ctx, out string? domainError)
    {
        domainError = null;
        if (utf8.Length < 4 || (utf8[0] == 0xFF && utf8[1] == 0xFE) || (utf8[0] == 0xFE && utf8[1] == 0xFF))
        {
            return false;
        }
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
        {
            utf8 = utf8[3..];
        }
        if (utf8.IndexOf((byte)0) >= 0 || (!allowEntities && utf8.IndexOf((byte)'&') >= 0))
        {
            return false;
        }

        int pos = 0, depth = 0, elementCount = 0;
        Span<int> tagStarts = stackalloc int[48], tagLens = stackalloc int[48];
        bool rootOpened = false, rootClosed = false, isTimewise = false, curImplicit = false, curRepeatFwd = false, curRepeatBack = false;
        int curRepeatTimes = 2;
        uint curMeasureEndingMask = 0;
        string? curScorePartId = null, dUnit = null;
        PartState? curPart = null;
        Region reg = Region.None;
        double cursorQ = 0, lastNonChordQ = 0, maxCursorQ = 0, nDurDivs = 0, dOffDivs = 0;
        bool nGrace = false, nChord = false, nRest = false, nHasPitch = false, nHasOct = false, nTieS = false, nTieE = false, nNTieS = false, nNTieE = false, aMinor = false;
        char nStep = '\0';
        int nOct = 0, nAlt = 0, nStaff = 1, nVoice = 1, aClefStaff = 1, dMetroDots = 0;
        byte nFing = 0, dPedalKind = 0;
        int? aBeats = null, aBeatType = null, aFifths = null, dSoundVel = null, dSoundPedalVal = null;
        long? dSoundUs = null, dMetroUs = null;
        double? dPerMin = null;

        while (pos < utf8.Length)
        {
            int lt = utf8[pos..].IndexOf((byte)'<');
            if (lt < 0)
            {
                return rootClosed && utf8[pos..].Trim(" \t\r\n"u8).IsEmpty;
            }
            if (!rootOpened && !utf8.Slice(pos, lt).Trim(" \t\r\n"u8).IsEmpty)
            {
                return false;
            }
            int textStart = pos, textLen = lt;
            pos += lt + 1;
            if (pos >= utf8.Length)
            {
                return false;
            }
            byte next = utf8[pos];
            if (next is (byte)'?' or (byte)'!')
            {
                // If non-whitespace text precedes a comment inside an element, fall back to XmlReader so text is never truncated.
                if (rootOpened && !utf8.Slice(textStart, textLen).Trim(" \t\r\n"u8).IsEmpty)
                {
                    return false;
                }
                if (!SkipPrologOrComment(utf8, ref pos))
                {
                    return false;
                }
                continue;
            }

            if (next == (byte)'/')
            {
                int gt = utf8[++pos..].IndexOf((byte)'>');
                if (gt < 0 || depth <= 0)
                {
                    return false;
                }
                ReadOnlySpan<byte> closeName = utf8.Slice(pos, gt).Trim(" \t\r\n"u8);
                pos += gt + 1;
                if (!closeName.SequenceEqual(utf8.Slice(tagStarts[--depth], tagLens[depth])))
                {
                    return false;
                }
                Tag tag = ClassifyTag(closeName);
                ReadOnlySpan<byte> rawTxt = utf8.Slice(textStart, textLen), txt = rawTxt.Trim(" \t\r\n"u8);
                if (depth == 0)
                {
                    rootClosed = true;
                }
                else if (reg == Region.Pitch)
                {
                    if (depth == 4)
                    {
                        reg = Region.Note;
                    }
                    else if (tag == Tag.Step && txt.Length > 0)
                    {
                        nStep = char.ToUpperInvariant((char)txt[0]);
                    }
                    else if (tag == Tag.Octave && Utf8Parser.TryParse(txt, out int oct, out int oc) && oc == txt.Length)
                    {
                        (nOct, nHasOct) = (oct, true);
                    }
                    else if (tag == Tag.Alter && TryParseUtf8Double(txt, out double av))
                    {
                        nAlt = (int)Math.Round(av, MidpointRounding.AwayFromZero);
                    }
                }
                else if (reg is Region.Note or Region.Notations or Region.Technical)
                {
                    if (depth == 3)
                    {
                        reg = Region.Measure;
                        if (!CommitNote(curPart!, ref cursorQ, ref lastNonChordQ, ref maxCursorQ, nGrace, nChord, nRest, nHasPitch, nHasOct, nStep, nOct, nAlt, nStaff, nVoice, nDurDivs, nFing, nTieS, nTieE, nNTieS, nNTieE, ctx, out domainError))
                        {
                            return true;
                        }
                    }
                    else if (reg == Region.Technical && depth == 5)
                    {
                        reg = Region.Notations;
                    }
                    else if (reg == Region.Notations && depth == 4)
                    {
                        reg = Region.Note;
                    }
                    else if (reg == Region.Technical && tag == Tag.Fingering && nFing == 0)
                    {
                        nFing = txt.Length == 1 && txt[0] is >= (byte)'1' and <= (byte)'5' ? (byte)(txt[0] - (byte)'0') : ParseFingeringText(DecodeUtf8Text(txt));
                    }
                    else if (reg == Region.Note && depth == 4 && tag == Tag.Duration && TryParseUtf8Double(txt, out double dv) && dv > 0.0)
                    {
                        nDurDivs = dv;
                    }
                    else if (reg == Region.Note && depth == 4 && tag == Tag.Staff && TryParseUtf8PosInt(txt, out int sv))
                    {
                        nStaff = Math.Min(sv, MaxStaffClefsPerPart);
                    }
                    else if (reg == Region.Note && depth == 4 && tag == Tag.Voice && txt.Length > 0)
                    {
                        nVoice = TryParseUtf8PosInt(txt, out int vv) ? vv : StringComparer.Ordinal.GetHashCode(DecodeUtf8Text(txt));
                    }
                }
                else if (reg is Region.Attrs or Region.Time or Region.Key or Region.Clef)
                {
                    if (depth == 3)
                    {
                        reg = Region.Measure;
                    }
                    else if (depth == 4 && reg != Region.Attrs)
                    {
                        if (reg == Region.Time && aBeats is > 0 && aBeatType is > 0)
                        {
                            (curPart!.CurrentBeats, curPart.CurrentBeatType) = (aBeats.Value, aBeatType.Value);
                            if (curPart.PartIndex == 0 && ctx.TimeSigs.Count < ctx.Limits.MaxTrackEventCount)
                            {
                                ctx.TimeSigs.Add(new RawMetaEvent(curPart.MeasureStartTick, 0, ctx.TimeSigs.Count, aBeats.Value, aBeatType.Value));
                            }
                        }
                        else if (reg == Region.Key && aFifths.HasValue && curPart!.PartIndex == 0 && ctx.KeySigs.Count < ctx.Limits.MaxTrackEventCount)
                        {
                            ctx.KeySigs.Add(new RawMetaEvent(curPart.MeasureStartTick, 0, ctx.KeySigs.Count, Math.Clamp(aFifths.Value, -7, 7), aMinor ? 1 : 0));
                        }
                        reg = Region.Attrs;
                    }
                    else if (reg == Region.Time && tag == Tag.Beats && TryParseUtf8Beats(txt, out int b))
                    {
                        aBeats = b;
                    }
                    else if (reg == Region.Time && tag == Tag.BeatType && TryParseUtf8PosInt(txt, out int bt))
                    {
                        aBeatType = bt;
                    }
                    else if (reg == Region.Key && tag == Tag.Fifths && Utf8Parser.TryParse(txt, out int f, out int fc) && fc == txt.Length)
                    {
                        aFifths = f;
                    }
                    else if (reg == Region.Key && tag == Tag.Mode)
                    {
                        aMinor = EqualsAsciiIgnoreCase(txt, "minor"u8);
                    }
                    else if (reg == Region.Clef && tag == Tag.Sign && txt.Length > 0)
                    {
                        if (curPart!.StaffClefs.Count < MaxStaffClefsPerPart || curPart.StaffClefs.ContainsKey(aClefStaff))
                        {
                            curPart.StaffClefs[aClefStaff] = DecodeUtf8Text(txt).ToUpperInvariant();
                        }
                    }
                    else if (reg == Region.Attrs && depth == 4 && tag == Tag.Divisions && TryParseUtf8PosInt(txt, out int div))
                    {
                        curPart!.Divisions = div;
                    }
                    else if (reg == Region.Attrs && depth == 4 && tag == Tag.Staves && TryParseUtf8PosInt(txt, out int st))
                    {
                        curPart!.DeclaredStaves = Math.Clamp(Math.Max(curPart.DeclaredStaves, st), 1, MaxStaffClefsPerPart);
                    }
                }
                else if (reg is Region.Dir or Region.Metro)
                {
                    if (depth == 3)
                    {
                        reg = Region.Measure;
                        CommitDirection(curPart!, cursorQ, dOffDivs, dSoundVel, dSoundUs, dMetroUs, dPedalKind, dSoundPedalVal, ctx);
                    }
                    else if (reg == Region.Metro && depth == 5)
                    {
                        reg = Region.Dir;
                        double dotFactor = dMetroDots <= 0 ? 1.0 : 2.0 - Math.Pow(0.5, Math.Min(dMetroDots, 4));
                        if (dPerMin is > 0.0 && dPerMin.Value * BeatUnitToQuarterFactor(dUnit) * dotFactor is double qBpm && double.IsFinite(qBpm) && qBpm > 0.0)
                        {
                            dMetroUs = Math.Clamp((long)Math.Round(60_000_000.0 / qBpm), 1_000L, 10_000_000L);
                        }
                    }
                    else if (reg == Region.Metro && tag == Tag.PerMinute && TryParseUtf8Double(txt, out double pm))
                    {
                        dPerMin = pm;
                    }
                    else if (reg == Region.Metro && tag == Tag.BeatUnit && txt.Length > 0)
                    {
                        dUnit = DecodeUtf8Text(txt);
                    }
                    else if (reg == Region.Dir && depth == 4 && tag == Tag.Offset && TryParseUtf8Double(txt, out double ov))
                    {
                        dOffDivs = ov;
                    }
                }
                else if (reg == Region.Barline)
                {
                    if (depth == 3)
                    {
                        reg = Region.Measure;
                    }
                }
                else if (reg is Region.Backup or Region.Forward)
                {
                    if (depth == 3)
                    {
                        reg = Region.Measure;
                    }
                    else if (tag == Tag.Duration && TryParseUtf8Double(txt, out double dur) && dur > 0.0)
                    {
                        double dq = dur / Math.Max(1, curPart!.Divisions);
                        if (reg == Region.Backup)
                        {
                            cursorQ = Math.Max(0.0, cursorQ - dq);
                        }
                        else if (!double.IsFinite(dq) || dq > MaxSingleDurationQuarters || cursorQ + dq > MaxSingleDurationQuarters)
                        {
                            domainError = OutOfRangeDurationError;
                            return true;
                        }
                        else
                        {
                            maxCursorQ = Math.Max(maxCursorQ, cursorQ += dq);
                        }
                    }
                }
                else if (reg == Region.Measure && depth == 2)
                {
                    reg = Region.None;
                    if (!CommitMeasure(curPart!, curImplicit, maxCursorQ, curRepeatFwd, curRepeatBack, curRepeatTimes, curMeasureEndingMask, ctx, out domainError))
                    {
                        return true;
                    }
                    if (isTimewise)
                    {
                        curPart = null;
                    }
                }
                else if (depth == 1 && !isTimewise && tag == Tag.Part)
                {
                    curPart = null;
                }
                else if (depth == 1 && tag == Tag.MovementTitle)
                {
                    ctx.MovementTitle ??= SongTimelineBuilder.SanitizeDisplayText(DecodeUtf8Text(rawTxt));
                }
                else if (depth == 2 && tag == Tag.WorkTitle)
                {
                    ctx.WorkTitle = SongTimelineBuilder.SanitizeDisplayText(DecodeUtf8Text(txt));
                }
                else if (depth == 2 && tag == Tag.ScorePart)
                {
                    curScorePartId = null;
                }
                else if (depth == 3 && curScorePartId is not null && tag == Tag.PartName && txt.Length > 0 && ctx.PartNamesById.Count < ctx.Limits.MaxTrackCount * 4)
                {
                    ctx.PartNamesById[curScorePartId] = SongTimelineBuilder.SanitizeDisplayText(DecodeUtf8Text(txt));
                }
                continue;
            }

            if (rootClosed)
            {
                return false;
            }
            if (++elementCount > ctx.MaxXmlElementCount)
            {
                domainError = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many XML elements (more than {ctx.MaxXmlElementCount:N0}).");
                return true;
            }
            int tagStart = pos, gtIdx = FindTagEnd(utf8, pos);
            if (gtIdx < 0)
            {
                return false;
            }
            bool selfClosing = gtIdx > pos && utf8[gtIdx - 1] == (byte)'/';
            int bodyEnd = selfClosing ? gtIdx - 1 : gtIdx, nameEnd = tagStart;
            while (nameEnd < bodyEnd && utf8[nameEnd] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                if (utf8[nameEnd++] == (byte)':')
                {
                    return false;
                }
            }
            if (nameEnd == tagStart)
            {
                return false;
            }
            ReadOnlySpan<byte> name = utf8.Slice(tagStart, nameEnd - tagStart), attrs = nameEnd < bodyEnd ? utf8.Slice(nameEnd, bodyEnd - nameEnd) : ReadOnlySpan<byte>.Empty;
            Tag openTag = ClassifyTag(name);
            pos = gtIdx + 1;

            if (!rootOpened)
            {
                if (openTag is not (Tag.ScorePartwise or Tag.ScoreTimewise))
                {
                    domainError = $"Not a MusicXML score: unexpected root element <{Encoding.UTF8.GetString(name)}> (expected <score-partwise> or <score-timewise>).";
                    return true;
                }
                (rootOpened, isTimewise, rootClosed) = (true, openTag == Tag.ScoreTimewise, selfClosing);
                if (!selfClosing)
                {
                    (tagStarts[depth], tagLens[depth]) = (tagStart, name.Length);
                    depth++;
                }
                continue;
            }
            if (!selfClosing)
            {
                if (depth >= 48)
                {
                    return false;
                }
                (tagStarts[depth], tagLens[depth]) = (tagStart, name.Length);
                depth++;
            }
            int d = selfClosing ? depth : depth - 1;

            if (reg is Region.Note or Region.Notations)
            {
                if (reg == Region.Note && d == 4)
                {
                    switch (openTag)
                    {
                        case Tag.Grace:
                            nGrace = true;
                            break;
                        case Tag.Chord:
                            nChord = true;
                            break;
                        case Tag.Rest or Tag.Unpitched:
                            nRest = true;
                            break;
                        case Tag.Tie when TryGetUtf8Attr(attrs, "type"u8, out ReadOnlySpan<byte> tt):
                            nTieS |= EqualsAsciiIgnoreCase(tt, "start"u8);
                            nTieE |= EqualsAsciiIgnoreCase(tt, "stop"u8);
                            break;
                        case Tag.Pitch when !selfClosing:
                            (reg, nHasPitch) = (Region.Pitch, true);
                            break;
                        case Tag.Notations when !selfClosing:
                            reg = Region.Notations;
                            break;
                    }
                }
                else if (reg == Region.Notations && d == 5)
                {
                    if (openTag == Tag.Tied && TryGetUtf8Attr(attrs, "type"u8, out ReadOnlySpan<byte> nt))
                    {
                        nNTieS |= EqualsAsciiIgnoreCase(nt, "start"u8);
                        nNTieE |= EqualsAsciiIgnoreCase(nt, "stop"u8);
                    }
                    else if (openTag == Tag.Technical && !selfClosing)
                    {
                        reg = Region.Technical;
                    }
                }
            }
            else if (reg == Region.Measure && d == 3)
            {
                switch (openTag)
                {
                    case Tag.Note when !selfClosing:
                        (reg, nGrace, nChord, nRest, nHasPitch, nHasOct, nTieS, nTieE, nNTieS, nNTieE, nStep, nOct, nAlt, nStaff, nVoice, nDurDivs, nFing) = (Region.Note, false, false, false, false, false, false, false, false, false, '\0', 0, 0, 1, 1, 0.0, 0);
                        break;
                    case Tag.Attributes when !selfClosing:
                        reg = Region.Attrs;
                        break;
                    case Tag.Direction when !selfClosing:
                        (reg, dOffDivs, dSoundVel, dSoundUs, dMetroUs, dPedalKind, dSoundPedalVal) = (Region.Dir, 0.0, null, null, null, 0, null);
                        break;
                    case Tag.Barline when !selfClosing:
                        reg = Region.Barline;
                        break;
                    case Tag.Backup when !selfClosing:
                        reg = Region.Backup;
                        break;
                    case Tag.Forward when !selfClosing:
                        reg = Region.Forward;
                        break;
                    case Tag.Sound:
                        if (!TryQuartersToTicks(cursorQ, out long offTicks))
                        {
                            domainError = OutOfRangeDurationError;
                            return true;
                        }
                        ParseUtf8SoundAttrs(attrs, Math.Max(0L, curPart!.MeasureStartTick + offTicks), curPart, ctx);
                        break;
                }
            }
            else if (reg == Region.Barline && d == 4 && curPart is { PartIndex: 0 })
            {
                if (openTag == Tag.Repeat && TryGetUtf8Attr(attrs, "direction"u8, out ReadOnlySpan<byte> dir))
                {
                    if (EqualsAsciiIgnoreCase(dir, "forward"u8))
                    {
                        curRepeatFwd = true;
                    }
                    else if (EqualsAsciiIgnoreCase(dir, "backward"u8))
                    {
                        curRepeatBack = true;
                        if (TryGetUtf8Attr(attrs, "times"u8, out ReadOnlySpan<byte> tv) && TryParseUtf8PosInt(tv, out int times))
                        {
                            curRepeatTimes = Math.Clamp(times, 2, MaxRepeatPasses);
                        }
                    }
                }
                else if (openTag == Tag.Ending && TryGetUtf8Attr(attrs, "type"u8, out ReadOnlySpan<byte> et))
                {
                    uint parsedMask = TryGetUtf8Attr(attrs, "number"u8, out ReadOnlySpan<byte> en) ? ParseEndingMask(en) : 0u;
                    if (EqualsAsciiIgnoreCase(et, "start"u8))
                    {
                        curPart.ActiveEndingMask = parsedMask;
                        curMeasureEndingMask |= parsedMask;
                    }
                    else if (EqualsAsciiIgnoreCase(et, "stop"u8) || EqualsAsciiIgnoreCase(et, "discontinue"u8))
                    {
                        curMeasureEndingMask |= parsedMask;
                        curPart.ActiveEndingMask = 0;
                    }
                }
            }
            else if (reg == Region.Attrs && d == 4 && !selfClosing)
            {
                switch (openTag)
                {
                    case Tag.Time:
                        (reg, aBeats, aBeatType) = (Region.Time, null, null);
                        break;
                    case Tag.Key:
                        (reg, aFifths, aMinor) = (Region.Key, null, false);
                        break;
                    case Tag.Clef:
                        reg = Region.Clef;
                        aClefStaff = TryGetUtf8Attr(attrs, "number"u8, out ReadOnlySpan<byte> cn) && TryParseUtf8PosInt(cn, out int n) ? Math.Min(n, MaxStaffClefsPerPart) : 1;
                        break;
                }
            }
            else if (reg is Region.Dir or Region.Metro)
            {
                if (openTag == Tag.Sound)
                {
                    if (TryGetUtf8Attr(attrs, "tempo"u8, out ReadOnlySpan<byte> tv) && TryParseUtf8Double(tv, out double tempo) && tempo > 0.0)
                    {
                        dSoundUs = Math.Clamp((long)Math.Round(60_000_000.0 / tempo), 1_000L, 10_000_000L);
                    }
                    if (TryGetUtf8Attr(attrs, "dynamics"u8, out ReadOnlySpan<byte> dv) && TryParseUtf8Double(dv, out double dyn) && dyn > 0.0)
                    {
                        dSoundVel = Math.Clamp((int)Math.Round(dyn * 0.9), 1, 127);
                    }
                    if (TryGetUtf8Attr(attrs, "damper-pedal"u8, out ReadOnlySpan<byte> dp) && TryParseDamperPedalAttr(dp, out int dpVal))
                    {
                        dSoundPedalVal = dpVal;
                    }
                }
                else if (openTag == Tag.Pedal && TryGetUtf8Attr(attrs, "type"u8, out ReadOnlySpan<byte> pt))
                {
                    if (EqualsAsciiIgnoreCase(pt, "start"u8) || EqualsAsciiIgnoreCase(pt, "sustain"u8) || EqualsAsciiIgnoreCase(pt, "resume"u8))
                    {
                        dPedalKind = 1;
                    }
                    else if (EqualsAsciiIgnoreCase(pt, "stop"u8))
                    {
                        dPedalKind = 2;
                    }
                    else if (EqualsAsciiIgnoreCase(pt, "change"u8))
                    {
                        dPedalKind = 3;
                    }
                }
                else if (d == 5 && openTag == Tag.Metronome && !selfClosing)
                {
                    (reg, dPerMin, dUnit, dMetroDots) = (Region.Metro, null, null, 0);
                }
                else if (reg == Region.Metro && openTag == Tag.BeatUnitDot)
                {
                    dMetroDots++;
                }
            }
            else if (d == 1 && !isTimewise && openTag == Tag.Part && !selfClosing)
            {
                if (!ctx.TryGetOrCreatePart(TryGetUtf8Attr(attrs, "id"u8, out ReadOnlySpan<byte> pid) ? DecodeUtf8Text(pid) : null, out curPart, out domainError))
                {
                    return true;
                }
            }
            else if (d == 1 && isTimewise && openTag == Tag.Measure && !selfClosing)
            {
                curImplicit = IsPickupMeasureAttrs(attrs);
            }
            else if (d == 2 && ((!isTimewise && curPart is not null && openTag == Tag.Measure) || (isTimewise && openTag == Tag.Part)))
            {
                if (isTimewise)
                {
                    if (!ctx.TryGetOrCreatePart(TryGetUtf8Attr(attrs, "id"u8, out ReadOnlySpan<byte> pid) ? DecodeUtf8Text(pid) : null, out curPart, out domainError))
                    {
                        return true;
                    }
                }
                else
                {
                    curImplicit = IsPickupMeasureAttrs(attrs);
                }
                int mIdx = curPart!.MeasureIndex++;
                if (curPart.MeasureIndex > SongTimelineBuilder.MaxBarCount)
                {
                    domainError = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file exceeds the maximum supported bar count ({SongTimelineBuilder.MaxBarCount:N0} bars).");
                    return true;
                }
                ctx.MeasureCount = Math.Max(ctx.MeasureCount, curPart.MeasureIndex);
                if (curPart.PartIndex > 0 && mIdx < ctx.Measures.Count)
                {
                    curPart.MeasureStartTick = ctx.Measures[mIdx].StartTick;
                }
                (cursorQ, lastNonChordQ, maxCursorQ, curRepeatFwd, curRepeatBack, curRepeatTimes, curMeasureEndingMask) = (0.0, 0.0, 0.0, false, false, 2, curPart.ActiveEndingMask);
                if (selfClosing)
                {
                    if (!CommitMeasure(curPart, curImplicit, 0.0, false, false, 2, curMeasureEndingMask, ctx, out domainError))
                    {
                        return true;
                    }
                    if (isTimewise)
                    {
                        curPart = null;
                    }
                }
                else
                {
                    reg = Region.Measure;
                }
            }
            else if (d == 2 && openTag == Tag.ScorePart && !selfClosing && TryGetUtf8Attr(attrs, "id"u8, out ReadOnlySpan<byte> spId) && spId.Length > 0)
            {
                curScorePartId = DecodeUtf8Text(spId);
            }
        }
        return rootClosed && depth == 0;
    }

    private static bool IsPickupMeasureAttrs(ReadOnlySpan<byte> attrs)
        => (TryGetUtf8Attr(attrs, "implicit"u8, out ReadOnlySpan<byte> imp) && EqualsAsciiIgnoreCase(imp, "yes"u8))
            || (TryGetUtf8Attr(attrs, "number"u8, out ReadOnlySpan<byte> num) && num.Trim(" \t\r\n"u8).SequenceEqual("0"u8));

    private static bool TryParseUtf8Beats(ReadOnlySpan<byte> s, out int beats)
    {
        s = s.Trim(" \t\r\n"u8);
        if (TryParseUtf8PosInt(s, out beats))
        {
            return true;
        }
        int plus = s.IndexOf((byte)'+');
        if (plus < 0)
        {
            beats = 0;
            return false;
        }
        long sum = 0;
        ReadOnlySpan<byte> rem = s;
        while (!rem.IsEmpty)
        {
            int nextPlus = rem.IndexOf((byte)'+');
            ReadOnlySpan<byte> part = nextPlus >= 0 ? rem[..nextPlus] : rem;
            if (!TryParseUtf8PosInt(part, out int v))
            {
                beats = 0;
                return false;
            }
            sum += v;
            if (sum > 64)
            {
                beats = 0;
                return false;
            }
            rem = nextPlus >= 0 ? rem[(nextPlus + 1)..] : ReadOnlySpan<byte>.Empty;
        }
        beats = (int)sum;
        return beats > 0;
    }

    private static uint ParseEndingMask(ReadOnlySpan<byte> s)
    {
        uint mask = 0;
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && s[i] is not (>= (byte)'0' and <= (byte)'9'))
            {
                i++;
            }
            int num = 0, digits = 0;
            while (i < s.Length && s[i] is >= (byte)'0' and <= (byte)'9')
            {
                if (digits < 2)
                {
                    num = (num * 10) + (s[i] - (byte)'0');
                }
                digits++;
                i++;
            }
            if (digits > 0 && num is >= 1 and <= 16)
            {
                mask |= 1u << num;
            }
        }
        return mask;
    }

    private static bool TryParseDamperPedalAttr(ReadOnlySpan<byte> s, out int value)
    {
        s = s.Trim(" \t\r\n"u8);
        if (EqualsAsciiIgnoreCase(s, "yes"u8))
        {
            value = 127;
            return true;
        }
        if (EqualsAsciiIgnoreCase(s, "no"u8))
        {
            value = 0;
            return true;
        }
        if (TryParseUtf8Double(s, out double numeric))
        {
            value = Math.Clamp((int)Math.Round(numeric), 0, 127);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool SkipPrologOrComment(ReadOnlySpan<byte> utf8, ref int pos)
    {
        if (utf8[pos] == (byte)'?')
        {
            int end = utf8[pos..].IndexOf("?>"u8);
            if (end < 0 || (utf8.Slice(pos, end).IndexOf("encoding"u8) >= 0 && utf8.Slice(pos, end).IndexOf("UTF-8"u8) < 0 && utf8.Slice(pos, end).IndexOf("utf-8"u8) < 0))
            {
                return false;
            }
            pos += end + 2;
            return true;
        }
        if (utf8[pos..].StartsWith("!--"u8))
        {
            int end = utf8[(pos + 3)..].IndexOf("-->"u8);
            if (end < 0)
            {
                return false;
            }
            pos += end + 6;
            return true;
        }
        if (utf8[pos..].StartsWith("!DOCTYPE"u8))
        {
            int end = utf8[pos..].IndexOf((byte)'>');
            if (end < 0 || utf8.Slice(pos, end).IndexOf((byte)'[') >= 0)
            {
                return false;
            }
            pos += end + 1;
            return true;
        }
        return false;
    }

    private static string DecodeUtf8Text(ReadOnlySpan<byte> utf8) => utf8.IndexOf((byte)'&') >= 0 ? WebUtility.HtmlDecode(Encoding.UTF8.GetString(utf8)) : Encoding.UTF8.GetString(utf8);

    private static int FindTagEnd(ReadOnlySpan<byte> utf8, int start)
    {
        byte quote = 0;
        for (int i = start; i < utf8.Length; i++)
        {
            byte b = utf8[i];
            if (quote != 0)
            {
                if (b == quote)
                {
                    quote = 0;
                }
            }
            else if (b is (byte)'"' or (byte)'\'')
            {
                quote = b;
            }
            else if (b is (byte)'>' or (byte)'<')
            {
                return b == (byte)'>' ? i : -1;
            }
        }
        return -1;
    }

    private static bool TryGetUtf8Attr(ReadOnlySpan<byte> attrs, ReadOnlySpan<byte> attrName, out ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < attrs.Length;)
        {
            while (i < attrs.Length && attrs[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
            }
            int nameStart = i;
            while (i < attrs.Length && attrs[i] is not ((byte)'=' or (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                i++;
            }
            ReadOnlySpan<byte> curName = attrs.Slice(nameStart, i - nameStart);
            while (i < attrs.Length && attrs[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
            }
            if (i >= attrs.Length || attrs[i++] != (byte)'=')
            {
                break;
            }
            while (i < attrs.Length && attrs[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
            }
            if (i >= attrs.Length)
            {
                break;
            }
            byte quote = attrs[i++];
            if (quote is not ((byte)'"' or (byte)'\''))
            {
                break;
            }
            int valStart = i, valLen = attrs[i..].IndexOf(quote);
            if (valLen < 0)
            {
                break;
            }
            i += valLen + 1;
            if (curName.SequenceEqual(attrName))
            {
                value = attrs.Slice(valStart, valLen);
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> lowerB)
    {
        if (a.Length != lowerB.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if ((a[i] | 0x20) != lowerB[i])
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryParseUtf8PosInt(ReadOnlySpan<byte> s, out int v)
    {
        s = s.Trim(" \t\r\n"u8);
        return Utf8Parser.TryParse(s, out v, out int c) && c == s.Length && v > 0;
    }

    private static bool TryParseUtf8Double(ReadOnlySpan<byte> s, out double v)
    {
        s = s.Trim(" \t\r\n"u8);
        return Utf8Parser.TryParse(s, out v, out int c) && c == s.Length && double.IsFinite(v);
    }

    private static void ParseUtf8SoundAttrs(ReadOnlySpan<byte> attrs, long tick, PartState part, ParseContext ctx)
    {
        if (TryGetUtf8Attr(attrs, "tempo"u8, out ReadOnlySpan<byte> tv) && TryParseUtf8Double(tv, out double tempo) && tempo > 0.0 && ctx.Tempos.Count < ctx.Limits.MaxTrackEventCount)
        {
            ctx.Tempos.Add(new RawMetaEvent(tick, 0, ctx.Tempos.Count, Math.Clamp((long)Math.Round(60_000_000.0 / tempo), 1_000L, 10_000_000L), 0));
        }
        if (TryGetUtf8Attr(attrs, "dynamics"u8, out ReadOnlySpan<byte> dv) && TryParseUtf8Double(dv, out double dyn) && dyn > 0.0)
        {
            part.CurrentVelocity = Math.Clamp((int)Math.Round(dyn * 0.9), 1, 127);
        }
        if (TryGetUtf8Attr(attrs, "damper-pedal"u8, out ReadOnlySpan<byte> dp) && TryParseDamperPedalAttr(dp, out int dpVal) && ctx.ControlChanges.Count < ctx.Limits.MaxTrackEventCount)
        {
            ctx.ControlChanges.Add(new RawXmlControlChange(tick, part.PartIndex, ctx.ControlChanges.Count, 64, (byte)dpVal, Math.Max(0, part.MeasureIndex - 1)));
        }
    }

    private static SongImportResult FinalizeSong(ParseContext ctx, string fileNameOrPath, string songId)
    {
        if (ctx.PartCount == 0 || ctx.MeasureCount == 0 || ctx.NoteCount == 0)
        {
            return SongImportResult.Failure(ctx.PartCount == 0 || ctx.MeasureCount == 0 ? "This MusicXML file contains no parts or measures." : "This MusicXML file contains no playable notes.");
        }
        if (!TryUnrollRepeats(ctx, out string? unrollErr))
        {
            return SongImportResult.Failure(unrollErr!);
        }

        TempoChange[] tempoChanges = SongTimelineBuilder.BuildTempoChanges(ctx.Tempos, DefaultPpqn);
        TimeSignatureChange[] timeSignatures = SongTimelineBuilder.BuildTimeSignatures(ctx.TimeSigs, DefaultPpqn, tempoChanges);
        KeySignatureChange[] keySignatures = SongTimelineBuilder.BuildKeySignatures(ctx.KeySigs, DefaultPpqn, tempoChanges);
        NormalizeTrackOrder(ctx.TrackSpecs, ctx.Notes, ctx.NoteCount);
        SongTrack[] tracks = BuildTracks(ctx.TrackSpecs, ctx.Notes, ctx.NoteCount);
        SongControlChange[] controlChanges = BuildControlChanges(ctx.ControlChanges, ctx.TrackSpecs, tempoChanges);

        Array.Sort(ctx.Notes, 0, ctx.NoteCount, RawXmlNoteComparer.Instance);
        var sortedNotes = new SongNote[ctx.NoteCount];
        Dictionary<int, byte>? noteFingerings = null;
        long maxNoteEndTick = 0;
        int tempoCursor = 0;
        double ppqnMsFactor = DefaultPpqn * 1000.0;
        bool singleNonClefTrack = tracks.Length == 1 && !tracks[0].HasExplicitClefHand;

        for (int i = 0; i < ctx.NoteCount; i++)
        {
            RawXmlNote n = ctx.Notes[i];
            long endTick = n.StartTick + n.DurationTicks;
            maxNoteEndTick = Math.Max(maxNoteEndTick, endTick);
            double startMs = SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, n.StartTick, ppqnMsFactor);
            double endMs = SongTimelineBuilder.ComputeNoteEndMs(tempoChanges, tempoCursor, endTick, n.DurationTicks, startMs, ppqnMsFactor);
            HandAssignment hand = singleNonClefTrack ? (n.NoteNumber >= SongTimelineBuilder.MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left) : tracks[n.TrackIndex].DefaultHand;
            int ch = n.TrackIndex % 15;
            if (ch >= 9)
            {
                ch++;
            }
            sortedNotes[i] = new SongNote(i, n.TrackIndex, ch, n.NoteNumber, n.Velocity, n.StartTick, n.DurationTicks, startMs, Math.Max(0.0, endMs - startMs), hand);
            if (n.Fingering != 0)
            {
                (noteFingerings ??= [])[i] = n.Fingering;
            }
        }

        long totalTicks = Math.Max(maxNoteEndTick, ctx.Measures.Count > 0 ? ctx.Measures[^1].StartTick + ctx.Measures[^1].LengthTicks : 0L);
        if (!TryBuildBars(ctx.Measures, totalTicks, tempoChanges, timeSignatures, out BarMarker[] bars))
        {
            return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MusicXML file exceeds the maximum supported bar count ({SongTimelineBuilder.MaxBarCount:N0} bars)."));
        }
        return SongImportResult.Success(new SongModel(songId, SongTimelineBuilder.ResolveTitle(ctx.WorkTitle ?? ctx.MovementTitle, Path.GetFileNameWithoutExtension(fileNameOrPath), tracks), fileNameOrPath, 1, DefaultPpqn, SongTimelineBuilder.TickToTimeMs(totalTicks, DefaultPpqn, tempoChanges), totalTicks, 0, tracks, sortedNotes, tempoChanges, timeSignatures, keySignatures, bars)
        {
            NoteFingerings = noteFingerings,
            ControlChanges = controlChanges
        });
    }

    private static bool TryUnrollRepeats(ParseContext ctx, out string? error)
    {
        error = null;
        int mCount = ctx.Measures.Count;
        if (mCount == 0)
        {
            return true;
        }
        bool hasAnyRepeatOrEnding = false;
        for (int i = 0; i < mCount; i++)
        {
            RawXmlMeasure m = ctx.Measures[i];
            if (m.RepeatForward || m.RepeatBackward || m.EndingMask != 0)
            {
                hasAnyRepeatOrEnding = true;
                break;
            }
        }
        if (!hasAnyRepeatOrEnding)
        {
            return true;
        }

        int maxUnrolledBars = Math.Min(SongTimelineBuilder.MaxBarCount, Math.Max(mCount * MaxRepeatPasses, 256));
        var playOrder = new List<int>(Math.Min(maxUnrolledBars, mCount * 2));
        var repeatVisits = new int[mCount];
        int repeatStart = 0, passNumber = 1;

        for (int mIdx = 0; mIdx < mCount && playOrder.Count < maxUnrolledBars; mIdx++)
        {
            RawXmlMeasure m = ctx.Measures[mIdx];
            if (m.RepeatForward && mIdx > repeatStart)
            {
                repeatStart = mIdx;
                passNumber = 1;
            }
            if (m.EndingMask != 0 && (m.EndingMask & (1u << Math.Min(passNumber, 16))) == 0)
            {
                continue;
            }
            playOrder.Add(mIdx);
            if (m.RepeatBackward)
            {
                int allowedRepeats = Math.Clamp(m.RepeatTimes - 1, 1, MaxRepeatPasses - 1);
                if (repeatVisits[mIdx] < allowedRepeats)
                {
                    repeatVisits[mIdx]++;
                    passNumber++;
                    mIdx = repeatStart - 1;
                    continue;
                }
                passNumber = 1;
                repeatStart = mIdx + 1;
            }
            else if (m.EndingMask != 0 && passNumber > 1 && (mIdx + 1 >= mCount || (ctx.Measures[mIdx + 1].EndingMask & (1u << Math.Min(passNumber, 16))) == 0))
            {
                passNumber = 1;
                repeatStart = mIdx + 1;
            }
        }

        if (playOrder.Count == 0)
        {
            return true;
        }

        var notesByMeasure = new List<int>[mCount];
        for (int i = 0; i < ctx.NoteCount; i++)
        {
            int mi = Math.Clamp(ctx.Notes[i].MeasureIndex, 0, mCount - 1);
            (notesByMeasure[mi] ??= []).Add(i);
        }
        var ccsByMeasure = new List<int>[mCount];
        for (int i = 0; i < ctx.ControlChanges.Count; i++)
        {
            int mi = Math.Clamp(ctx.ControlChanges[i].MeasureIndex, 0, mCount - 1);
            (ccsByMeasure[mi] ??= []).Add(i);
        }

        var newMeasures = new List<RawXmlMeasure>(playOrder.Count);
        var newTempos = new List<RawMetaEvent>(ctx.Tempos.Count);
        var newTimeSigs = new List<RawMetaEvent>(ctx.TimeSigs.Count);
        var newKeySigs = new List<RawMetaEvent>(ctx.KeySigs.Count);
        var newCcs = new List<RawXmlControlChange>(ctx.ControlChanges.Count);
        RawXmlNote[] newNotes = ArrayPool<RawXmlNote>.Shared.Rent(Math.Min(ctx.Limits.MaxNoteCount, Math.Max(512, ctx.NoteCount * 2)));
        int newNoteCount = 0;
        long outTick = 0;
        bool transferred = false;

        try
        {
            for (int p = 0; p < playOrder.Count; p++)
            {
                int srcIdx = playOrder[p];
                RawXmlMeasure src = ctx.Measures[srcIdx];
                if (outTick > MaxTotalTicks - src.LengthTicks)
                {
                    error = OutOfRangeDurationError;
                    return false;
                }
                long tickDelta = outTick - src.StartTick;
                long srcEnd = src.StartTick + src.LengthTicks;
                newMeasures.Add(new RawXmlMeasure(p + 1, outTick, src.LengthTicks, src.Numerator, src.Denominator, false, false, 2, 0));

                CopyMetaSlice(ctx.Tempos, src.StartTick, srcEnd, tickDelta, newTempos, ctx.Limits.MaxTrackEventCount);
                CopyMetaSlice(ctx.TimeSigs, src.StartTick, srcEnd, tickDelta, newTimeSigs, ctx.Limits.MaxTrackEventCount);
                CopyMetaSlice(ctx.KeySigs, src.StartTick, srcEnd, tickDelta, newKeySigs, ctx.Limits.MaxTrackEventCount);

                if (notesByMeasure[srcIdx] is { } srcNoteIndices)
                {
                    for (int k = 0; k < srcNoteIndices.Count; k++)
                    {
                        if (newNoteCount >= ctx.Limits.MaxNoteCount)
                        {
                            error = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many notes after unrolling repeats (more than {ctx.Limits.MaxNoteCount:N0}).");
                            return false;
                        }
                        if (newNoteCount == newNotes.Length)
                        {
                            SongTimelineBuilder.GrowPooled(ref newNotes, newNoteCount, ctx.Limits.MaxNoteCount);
                        }
                        RawXmlNote orig = ctx.Notes[srcNoteIndices[k]];
                        orig.StartTick = Math.Max(0L, orig.StartTick + tickDelta);
                        orig.Sequence = newNoteCount;
                        orig.MeasureIndex = p;
                        newNotes[newNoteCount++] = orig;
                    }
                }
                if (ccsByMeasure[srcIdx] is { } srcCcIndices)
                {
                    for (int k = 0; k < srcCcIndices.Count && newCcs.Count < ctx.Limits.MaxTrackEventCount; k++)
                    {
                        RawXmlControlChange cc = ctx.ControlChanges[srcCcIndices[k]];
                        newCcs.Add(cc with
                        {
                            Tick = Math.Max(0L, cc.Tick + tickDelta),
                            Sequence = newCcs.Count,
                            MeasureIndex = p
                        });
                    }
                }
                outTick += src.LengthTicks;
            }

            ArrayPool<RawXmlNote>.Shared.Return(ctx.Notes, clearArray: false);
            ctx.Notes = newNotes;
            ctx.NoteCount = newNoteCount;
            transferred = true;
        }
        finally
        {
            if (!transferred)
            {
                ArrayPool<RawXmlNote>.Shared.Return(newNotes, clearArray: false);
            }
        }
        ctx.Measures.Clear();
        ctx.Measures.AddRange(newMeasures);
        ctx.Tempos.Clear();
        ctx.Tempos.AddRange(newTempos);
        ctx.TimeSigs.Clear();
        ctx.TimeSigs.AddRange(newTimeSigs);
        ctx.KeySigs.Clear();
        ctx.KeySigs.AddRange(newKeySigs);
        ctx.ControlChanges.Clear();
        ctx.ControlChanges.AddRange(newCcs);
        return true;

        static void CopyMetaSlice(List<RawMetaEvent> srcEvents, long startTick, long endTick, long delta, List<RawMetaEvent> dest, int maxEvents)
        {
            for (int i = 0; i < srcEvents.Count && dest.Count < maxEvents; i++)
            {
                RawMetaEvent ev = srcEvents[i];
                if (ev.Tick >= startTick && ev.Tick < endTick)
                {
                    dest.Add(new RawMetaEvent(Math.Max(0L, ev.Tick + delta), ev.TrackIndex, dest.Count, ev.ArgA, ev.ArgB));
                }
            }
        }
    }

    private static SongControlChange[] BuildControlChanges(List<RawXmlControlChange> rawCcs, List<RawTrackSpec> trackSpecs, TempoChange[] tempoChanges)
    {
        if (rawCcs.Count == 0)
        {
            return [];
        }
        rawCcs.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c1 && c1 != 0 ? c1 : a.Sequence.CompareTo(b.Sequence));
        var result = new List<SongControlChange>(rawCcs.Count);
        int cursor = 0;
        double ppqnMsFactor = DefaultPpqn * 1000.0;
        for (int i = 0; i < rawCcs.Count; i++)
        {
            RawXmlControlChange cc = rawCcs[i];
            double ms = SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref cursor, cc.Tick, ppqnMsFactor);
            bool matchedTrack = false;
            for (int t = 0; t < trackSpecs.Count; t++)
            {
                if (trackSpecs[t].PartIndex == cc.PartIndex)
                {
                    int ch = t % 15;
                    if (ch >= 9)
                    {
                        ch++;
                    }
                    result.Add(new SongControlChange(cc.Tick, ms, ch, cc.Controller, cc.Value));
                    matchedTrack = true;
                }
            }
            if (!matchedTrack)
            {
                result.Add(new SongControlChange(cc.Tick, ms, 0, cc.Controller, cc.Value));
            }
        }
        return result.ToArray();
    }

    private static bool CommitMeasure(PartState part, bool isImplicit, double maxCursorQ, bool repeatFwd, bool repeatBack, int repeatTimes, uint endingMask, ParseContext ctx, out string? error)
    {
        error = null;
        if (!TryQuartersToTicks(maxCursorQ, out long actualTicks))
        {
            error = OutOfRangeDurationError;
            return false;
        }
        long fullBarTicks = Math.Max(1L, (long)part.CurrentBeats * DefaultPpqn * 4 / part.CurrentBeatType);
        long barLenTicks = isImplicit && actualTicks > 0 && actualTicks < fullBarTicks ? actualTicks : Math.Max(fullBarTicks, actualTicks);
        if (barLenTicks > (long)(MaxSingleDurationQuarters * DefaultPpqn) || part.MeasureStartTick > MaxTotalTicks - barLenTicks)
        {
            error = OutOfRangeDurationError;
            return false;
        }
        if (part.PartIndex == 0)
        {
            if (ctx.Measures.Count >= SongTimelineBuilder.MaxBarCount)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file exceeds the maximum supported bar count ({SongTimelineBuilder.MaxBarCount:N0} bars).");
                return false;
            }
            ctx.Measures.Add(new RawXmlMeasure(part.MeasureIndex, part.MeasureStartTick, barLenTicks, part.CurrentBeats, part.CurrentBeatType, repeatFwd, repeatBack, repeatTimes, endingMask));
        }
        part.MeasureStartTick += barLenTicks;
        return true;
    }

    private static bool CommitNote(
        PartState part, ref double cursorQ, ref double lastNonChordQ, ref double maxCursorQ,
        bool isGrace, bool isChord, bool isRest, bool hasPitch, bool hasOctave, char step, int octave, int alter,
        int staffNum, int voiceNum, double durDivs, byte fingering, bool tieStart, bool tieStop, bool notTieStart, bool notTieStop,
        ParseContext ctx, out string? error)
    {
        error = null;
        if (isGrace)
        {
            return true;
        }
        double durQ = durDivs / Math.Max(1, part.Divisions);
        if (!double.IsFinite(durQ) || durQ > MaxSingleDurationQuarters)
        {
            error = OutOfRangeDurationError;
            return false;
        }
        double startQ = isChord ? lastNonChordQ : cursorQ;
        if (!isChord)
        {
            lastNonChordQ = startQ;
            if (cursorQ + durQ > MaxSingleDurationQuarters)
            {
                error = OutOfRangeDurationError;
                return false;
            }
            maxCursorQ = Math.Max(maxCursorQ, cursorQ += durQ);
        }
        int stepOffset = step switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => -1
        };
        if (isRest || !hasPitch || !hasOctave || stepOffset < 0)
        {
            return true;
        }
        int midiNote = Math.Clamp(12 * (octave + 1) + stepOffset + alter, 0, 127);
        if (!tieStart && !tieStop)
        {
            (tieStart, tieStop) = (notTieStart, notTieStop);
        }
        if (!TryQuartersToTicks(startQ, out long startOff) || !TryQuartersToTicks(startQ + durQ, out long endOff))
        {
            error = OutOfRangeDurationError;
            return false;
        }
        long startTick = part.MeasureStartTick + startOff, endTick = part.MeasureStartTick + endOff;
        if (tieStop && ctx.TryMergeAdjacentTie(part.PartIndex, voiceNum, midiNote, startTick, endTick, fingering, tieStart))
        {
            return true;
        }
        if (ctx.NoteCount >= ctx.Limits.MaxNoteCount)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many notes (more than {ctx.Limits.MaxNoteCount:N0}).");
            return false;
        }
        if (!ctx.TryGetOrCreateTrackIndex(part.PartIndex, staffNum, part.Name, part.DeclaredStaves, part.StaffClefs, out int trackIdx, out error))
        {
            return false;
        }
        int rawIdx = ctx.AddNote(new RawXmlNote(startTick, Math.Max(0L, endTick - startTick), trackIdx, midiNote, part.CurrentVelocity, ctx.NoteCount, fingering, Math.Max(0, part.MeasureIndex - 1)));
        if (tieStart)
        {
            ctx.OpenTies[(part.PartIndex, voiceNum, midiNote)] = new OpenTieEntry(rawIdx, endTick);
        }
        return true;
    }

    private static void CommitDirection(PartState part, double cursorQ, double offsetDivs, int? soundVel, long? soundTempoUs, long? metroTempoUs, byte pedalKind, int? soundPedalVal, ParseContext ctx)
    {
        long dirTick = TryQuartersToTicks(Math.Max(0.0, cursorQ + (offsetDivs / Math.Max(1, part.Divisions))), out long off) ? Math.Max(0L, part.MeasureStartTick + off) : part.MeasureStartTick;
        if (soundVel.HasValue)
        {
            part.CurrentVelocity = soundVel.Value;
        }
        // Prefer explicit <sound tempo> over <metronome> when both appear in the same <direction>.
        long? chosenTempoUs = soundTempoUs ?? metroTempoUs;
        if (chosenTempoUs.HasValue && ctx.Tempos.Count < ctx.Limits.MaxTrackEventCount)
        {
            ctx.Tempos.Add(new RawMetaEvent(dirTick, 0, ctx.Tempos.Count, chosenTempoUs.Value, 0));
        }
        int mIdx = Math.Max(0, part.MeasureIndex - 1);
        if (pedalKind != 0 && ctx.ControlChanges.Count < ctx.Limits.MaxTrackEventCount)
        {
            if (pedalKind == 1)
            {
                ctx.ControlChanges.Add(new RawXmlControlChange(dirTick, part.PartIndex, ctx.ControlChanges.Count, 64, 127, mIdx));
            }
            else if (pedalKind == 2)
            {
                ctx.ControlChanges.Add(new RawXmlControlChange(dirTick, part.PartIndex, ctx.ControlChanges.Count, 64, 0, mIdx));
            }
            else if (pedalKind == 3)
            {
                ctx.ControlChanges.Add(new RawXmlControlChange(dirTick, part.PartIndex, ctx.ControlChanges.Count, 64, 0, mIdx));
                if (ctx.ControlChanges.Count < ctx.Limits.MaxTrackEventCount)
                {
                    ctx.ControlChanges.Add(new RawXmlControlChange(dirTick, part.PartIndex, ctx.ControlChanges.Count, 64, 127, mIdx));
                }
            }
        }
        else if (soundPedalVal.HasValue && ctx.ControlChanges.Count < ctx.Limits.MaxTrackEventCount)
        {
            ctx.ControlChanges.Add(new RawXmlControlChange(dirTick, part.PartIndex, ctx.ControlChanges.Count, 64, (byte)soundPedalVal.Value, mIdx));
        }
    }

    private static byte ParseFingeringText(string? raw)
        => raw.AsSpan().Trim() is var t && int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) && d is >= 1 and <= 5 ? (byte)d
            : t.Length == 1 && t[0] is >= '\u2460' and <= '\u2464' ? (byte)(t[0] - '\u2460' + 1) : (byte)0;

    private static void NormalizeTrackOrder(List<RawTrackSpec> specs, RawXmlNote[] notes, int noteCount)
    {
        if (specs.Count <= 1)
        {
            return;
        }
        bool sorted = true;
        for (int i = 1; i < specs.Count && sorted; i++)
        {
            sorted = CompareSpecs(specs[i - 1], specs[i]) <= 0;
        }
        if (sorted)
        {
            return;
        }
        var ordered = new List<RawTrackSpec>(specs);
        ordered.Sort(CompareSpecs);
        int[] remap = new int[specs.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            remap[ordered[i].TrackIndex] = i;
            ordered[i] = ordered[i] with
            {
                TrackIndex = i
            };
        }
        specs.Clear();
        specs.AddRange(ordered);
        for (int i = 0; i < noteCount; i++)
        {
            notes[i].TrackIndex = remap[notes[i].TrackIndex];
        }
        static int CompareSpecs(RawTrackSpec a, RawTrackSpec b) => a.PartIndex.CompareTo(b.PartIndex) is int c && c != 0 ? c : a.StaffNumber.CompareTo(b.StaffNumber);
    }

    private static SongTrack[] BuildTracks(List<RawTrackSpec> specs, RawXmlNote[] notes, int noteCount)
    {
        int count = specs.Count;
        int[] counts = new int[count], minP = new int[count], maxP = new int[count];
        long[] sums = new long[count];
        Array.Fill(minP, int.MaxValue);
        Array.Fill(maxP, int.MinValue);
        for (int i = 0; i < noteCount; i++)
        {
            int t = notes[i].TrackIndex, p = notes[i].NoteNumber;
            (counts[t], sums[t], minP[t], maxP[t]) = (counts[t] + 1, sums[t] + p, Math.Min(minP[t], p), Math.Max(maxP[t], p));
        }
        var tracks = new SongTrack[count];
        for (int i = 0; i < count; i++)
        {
            int c = counts[i];
            double avg = c > 0 ? (double)sums[i] / c : 0.0;
            RawTrackSpec s = specs[i];
            bool hasExplicitClef = (s.DeclaredStaves >= 2 && s.StaffNumber is 1 or 2)
                || string.Equals(s.ClefSign, "F", StringComparison.Ordinal)
                || string.Equals(s.ClefSign, "G", StringComparison.Ordinal);
            HandAssignment hand = c == 0 ? HandAssignment.Ignored
                : s.DeclaredStaves >= 2 && s.StaffNumber is 1 or 2 ? (s.StaffNumber == 1 ? HandAssignment.Right : HandAssignment.Left)
                : string.Equals(s.ClefSign, "F", StringComparison.Ordinal) ? HandAssignment.Left
                : string.Equals(s.ClefSign, "G", StringComparison.Ordinal) ? HandAssignment.Right
                : avg >= SongTimelineBuilder.MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left;
            tracks[i] = new SongTrack(i, s.Name, c, 0, avg, c > 0 ? minP[i] : 0, c > 0 ? maxP[i] : 0, hand)
            {
                HasExplicitClefHand = hasExplicitClef && c > 0
            };
        }
        return tracks;
    }

    private static bool TryBuildBars(List<RawXmlMeasure> rawMeasures, long totalTicks, TempoChange[] tempoChanges, TimeSignatureChange[] timeSignatures, out BarMarker[] bars)
    {
        var list = new List<BarMarker>(Math.Max(1, rawMeasures.Count));
        long lastEndTick = 0;
        int tempoCursor = 0;
        double ppqnMsFactor = DefaultPpqn * 1000.0;
        for (int i = 0; i < rawMeasures.Count; i++)
        {
            if (list.Count >= SongTimelineBuilder.MaxBarCount)
            {
                bars = [];
                return false;
            }
            RawXmlMeasure m = rawMeasures[i];
            long endTick = m.StartTick + m.LengthTicks;
            list.Add(new BarMarker(m.BarNumber, m.StartTick, m.LengthTicks, SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, m.StartTick, ppqnMsFactor), SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, endTick, ppqnMsFactor), m.Numerator, m.Denominator));
            lastEndTick = endTick;
        }
        TimeSignatureChange lastTs = timeSignatures[^1];
        long fallbackTicks = Math.Max(1L, (long)lastTs.Numerator * DefaultPpqn * 4 / lastTs.Denominator);
        while (lastEndTick < totalTicks)
        {
            if (list.Count >= SongTimelineBuilder.MaxBarCount)
            {
                bars = [];
                return false;
            }
            long nextEnd = lastEndTick + fallbackTicks;
            list.Add(new BarMarker(list.Count + 1, lastEndTick, fallbackTicks, SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, lastEndTick, ppqnMsFactor), SongTimelineBuilder.AdvanceTempoCursorMs(tempoChanges, ref tempoCursor, nextEnd, ppqnMsFactor), lastTs.Numerator, lastTs.Denominator));
            lastEndTick = nextEnd;
        }
        bars = list.ToArray();
        return true;
    }

    private static string? ExtractRootFilePath(XmlReader reader)
    {
        if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "container")
        {
            return null;
        }
        string? firstPath = null;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rootfile" && reader.GetAttribute("full-path")?.Trim() is { Length: > 0 } fp)
            {
                firstPath ??= fp;
                if (reader.GetAttribute("media-type")?.Contains("musicxml", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return fp;
                }
            }
        }
        return firstPath;
    }

    private static bool TryReadArchiveEntryPooled(ZipArchiveEntry entry, long maxBytes, out byte[]? buffer, out int length, out string? error)
    {
        if (entry.Length > maxBytes)
        {
            (buffer, length, error) = (null, 0, BuildTooLargeMsg(entry.Length, maxBytes));
            return false;
        }
        using Stream s = entry.Open();
        if (!SongTimelineBuilder.TryReadBoundedPooled(s, maxBytes, out buffer, out length, out long obs))
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
                buffer = null;
            }
            error = obs == 0 ? $"MXL entry '{entry.FullName}' is empty." : BuildTooLargeMsg(obs, maxBytes);
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryNormalizeArchivePath(string path, out string normalized)
    {
        normalized = string.Empty;
        if (!IsSafeArchivePath(path))
        {
            return false;
        }
        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            return false;
        }
        if (!IsSafeArchivePath(unescaped))
        {
            return false;
        }
        string cleaned = unescaped.Replace('\\', '/');
        while (cleaned.StartsWith("./", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..];
        }
        cleaned = cleaned.TrimStart('/');
        if (cleaned.Length == 0 || !IsSafeArchivePath(cleaned))
        {
            return false;
        }
        normalized = cleaned;
        return true;
    }

    private static bool IsSafeArchivePath(string path)
        => !string.IsNullOrWhiteSpace(path) && !path.StartsWith('/') && !path.StartsWith('\\') && !path.Contains(':', StringComparison.Ordinal) && !path.Contains('\0') && !path.Replace('\\', '/').Split('/').Contains("..");

    private static ZipArchiveEntry? FindArchiveEntry(ZipArchive archive, string targetPath)
    {
        string norm = targetPath.Replace('\\', '/');
        while (norm.StartsWith("./", StringComparison.Ordinal))
        {
            norm = norm[2..];
        }
        norm = norm.TrimStart('/');
        ZipArchiveEntry? ci = null;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string eNorm = entry.FullName.Replace('\\', '/');
            while (eNorm.StartsWith("./", StringComparison.Ordinal))
            {
                eNorm = eNorm[2..];
            }
            eNorm = eNorm.TrimStart('/');
            if (string.Equals(eNorm, norm, StringComparison.Ordinal))
            {
                return entry;
            }
            ci ??= string.Equals(eNorm, norm, StringComparison.OrdinalIgnoreCase) ? entry : null;
        }
        return ci;
    }

    private static double BeatUnitToQuarterFactor(string? unit) => unit?.ToLowerInvariant() switch
    {
        "breve" => 8.0,
        "whole" => 4.0,
        "half" => 2.0,
        "eighth" => 0.5,
        "16th" => 0.25,
        "32nd" => 0.125,
        "64th" => 0.0625,
        "128th" => 0.03125,
        _ => 1.0
    };

    private static bool TryQuartersToTicks(double quarters, out long ticks)
    {
        if (!double.IsFinite(quarters) || quarters > MaxSingleDurationQuarters)
        {
            ticks = 0;
            return false;
        }
        ticks = quarters <= 0.0 ? 0L : (long)Math.Round(quarters * DefaultPpqn, MidpointRounding.AwayFromZero);
        return true;
    }

    private static string BuildTooLargeMsg(long actualBytes, long maxBytes)
        => actualBytes <= maxBytes + 1
            ? $"This MusicXML file exceeds the maximum supported size ({SongTimelineBuilder.FormatBytes(maxBytes)})."
            : $"This MusicXML file is too large ({SongTimelineBuilder.FormatBytes(actualBytes)}; the maximum supported size is {SongTimelineBuilder.FormatBytes(maxBytes)}).";

    private sealed class PartState(int partIndex, string name)
    {
        public readonly int PartIndex = partIndex;
        public readonly string Name = name;
        public readonly Dictionary<int, string> StaffClefs = [];
        public int Divisions = 1, CurrentBeats = 4, CurrentBeatType = 4, DeclaredStaves = 1, CurrentVelocity = DefaultVelocity, MeasureIndex;
        public long MeasureStartTick;
        public uint ActiveEndingMask;
    }

    private sealed class ParseContext(MidiImportLimits limits, int maxXmlElementCount) : IDisposable
    {
        private const long MaxTieGapTicks = 8;

        public readonly MidiImportLimits Limits = limits;
        public readonly int MaxXmlElementCount = maxXmlElementCount;
        public readonly Dictionary<string, string> PartNamesById = new(StringComparer.Ordinal);
        public readonly Dictionary<string, PartState> PartsById = new(StringComparer.Ordinal);
        public readonly List<RawMetaEvent> Tempos = new(4), TimeSigs = new(4), KeySigs = new(4);
        public readonly List<RawXmlControlChange> ControlChanges = new(16);
        public readonly List<RawXmlMeasure> Measures = new(64);
        public readonly List<RawTrackSpec> TrackSpecs = new(4);
        public readonly Dictionary<(int PartIndex, int StaffNumber), int> TrackIndexMap = [];
        public readonly Dictionary<(int PartIndex, int Voice, int MidiNote), OpenTieEntry> OpenTies = [];
        public RawXmlNote[] Notes = ArrayPool<RawXmlNote>.Shared.Rent(512);
        public int NoteCount, PartCount, MeasureCount;
        public string? WorkTitle, MovementTitle;
        private int _anonPartSeq;

        public bool TryGetOrCreatePart(string? id, out PartState? part, out string? error)
        {
            error = null;
            string key = string.IsNullOrWhiteSpace(id) ? string.Create(CultureInfo.InvariantCulture, $"__part_{++_anonPartSeq}") : id;
            if (!PartsById.TryGetValue(key, out part))
            {
                if (PartsById.Count >= Limits.MaxTrackCount)
                {
                    error = string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many parts (more than {Limits.MaxTrackCount:N0}).");
                    return false;
                }
                int idx = PartCount++;
                PartsById[key] = part = new PartState(idx, PartNamesById.TryGetValue(key, out string? n) ? n : string.Create(CultureInfo.InvariantCulture, $"Part {idx + 1}"));
            }
            return true;
        }

        public int AddNote(RawXmlNote note)
        {
            if (NoteCount == Notes.Length)
            {
                SongTimelineBuilder.GrowPooled(ref Notes, NoteCount);
            }
            Notes[NoteCount] = note;
            return NoteCount++;
        }

        public bool TryMergeAdjacentTie(int partIdx, int voice, int midiNote, long startTick, long endTick, byte fingering, bool continuesTie)
        {
            var key = (partIdx, voice, midiNote);
            bool found = OpenTies.TryGetValue(key, out OpenTieEntry tie);
            if (!found)
            {
                // Cross-staff tie fallback when the receiving staff switched <voice>.
                foreach (KeyValuePair<(int PartIndex, int Voice, int MidiNote), OpenTieEntry> kvp in OpenTies)
                {
                    if (kvp.Key.PartIndex == partIdx && kvp.Key.MidiNote == midiNote && Math.Abs(kvp.Value.EndTick - startTick) <= MaxTieGapTicks)
                    {
                        key = kvp.Key;
                        tie = kvp.Value;
                        found = true;
                        break;
                    }
                }
            }
            if (!found)
            {
                return false;
            }
            if (Math.Abs(tie.EndTick - startTick) > MaxTieGapTicks)
            {
                OpenTies.Remove(key);
                return false;
            }
            ref RawXmlNote existing = ref Notes[tie.RawNoteIndex];
            long newEnd = Math.Max(existing.StartTick + existing.DurationTicks, Math.Max(startTick, endTick));
            existing.DurationTicks = Math.Max(0L, newEnd - existing.StartTick);
            if (existing.Fingering == 0 && fingering != 0)
            {
                existing.Fingering = fingering;
            }
            OpenTies.Remove(key);
            if (continuesTie)
            {
                OpenTies[(partIdx, voice, midiNote)] = new OpenTieEntry(tie.RawNoteIndex, newEnd);
            }
            return true;
        }

        public bool TryGetOrCreateTrackIndex(int partIdx, int staffNum, string partName, int declaredStaves, Dictionary<int, string> staffClefs, out int trackIdx, out string? error)
        {
            error = null;
            var key = (partIdx, staffNum);
            if (TrackIndexMap.TryGetValue(key, out trackIdx))
            {
                RawTrackSpec cur = TrackSpecs[trackIdx];
                string? clef = cur.ClefSign ?? (staffClefs.TryGetValue(staffNum, out string? c) ? c : null);
                if (clef != cur.ClefSign || declaredStaves > cur.DeclaredStaves)
                {
                    TrackSpecs[trackIdx] = cur with
                    {
                        ClefSign = clef,
                        DeclaredStaves = Math.Max(cur.DeclaredStaves, declaredStaves)
                    };
                }
                return true;
            }
            if (TrackSpecs.Count >= Limits.MaxTrackCount)
            {
                (trackIdx, error) = (-1, string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many tracks (more than {Limits.MaxTrackCount:N0})."));
                return false;
            }
            trackIdx = TrackSpecs.Count;
            staffClefs.TryGetValue(staffNum, out string? clefSign);
            string trackName = declaredStaves >= 2
                ? (staffNum == 1 ? "Right Hand" : staffNum == 2 ? "Left Hand" : string.Create(CultureInfo.InvariantCulture, $"{partName} (Staff {staffNum})"))
                : (string.IsNullOrWhiteSpace(partName) ? string.Create(CultureInfo.InvariantCulture, $"Track {trackIdx + 1}") : partName);
            TrackIndexMap[key] = trackIdx;
            TrackSpecs.Add(new RawTrackSpec(trackIdx, partIdx, trackName, staffNum, declaredStaves, clefSign));
            return true;
        }

        public void Dispose()
        {
            if (Notes is not null)
            {
                ArrayPool<RawXmlNote>.Shared.Return(Notes, clearArray: false);
                Notes = null!;
            }
        }
    }

    private readonly record struct RawTrackSpec(int TrackIndex, int PartIndex, string Name, int StaffNumber, int DeclaredStaves, string? ClefSign);
    private readonly record struct RawXmlMeasure(int BarNumber, long StartTick, long LengthTicks, int Numerator, int Denominator, bool RepeatForward, bool RepeatBackward, int RepeatTimes, uint EndingMask);
    private readonly record struct RawXmlControlChange(long Tick, int PartIndex, int Sequence, byte Controller, byte Value, int MeasureIndex);
    private readonly record struct OpenTieEntry(int RawNoteIndex, long EndTick);
    private struct RawXmlNote(long startTick, long durationTicks, int trackIndex, int noteNumber, int velocity, int sequence, byte fingering, int measureIndex)
    {
        public long StartTick = startTick, DurationTicks = durationTicks;
        public int TrackIndex = trackIndex, NoteNumber = noteNumber, Velocity = velocity, Sequence = sequence, MeasureIndex = measureIndex;
        public byte Fingering = fingering;
    }

    private sealed class RawXmlNoteComparer : IComparer<RawXmlNote>
    {
        public static readonly RawXmlNoteComparer Instance = new();
        public int Compare(RawXmlNote a, RawXmlNote b)
            => a.StartTick.CompareTo(b.StartTick) is int c1 && c1 != 0 ? c1 : a.TrackIndex.CompareTo(b.TrackIndex) is int c2 && c2 != 0 ? c2 : a.NoteNumber.CompareTo(b.NoteNumber) is int c3 && c3 != 0 ? c3 : a.Sequence.CompareTo(b.Sequence);
    }
}
