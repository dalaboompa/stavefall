using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Stavefall.Core.Diagnostics;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;

namespace Stavefall.Core.Notation;

/// <summary>Parses MusicXML (<c>.musicxml</c>, <c>.xml</c>) and compressed MusicXML (<c>.mxl</c>) files into <see cref="SongModel"/>.</summary>
public sealed class MusicXmlImporter
{
    private const int DefaultPpqn = 480;
    private const int DefaultUsPerQuarter = 500_000;
    private const int DefaultVelocity = 80;
    private const int MiddleCMidiNote = 60;
    private const int MaxBarCount = 100_000;
    private const int MaxZipEntries = 2048;
    private const long DefaultMaxInputBytes = 16L * 1024 * 1024;
    private const long MaxContainerXmlBytes = 1024L * 1024;
    private const string LogCategory = "MusicXmlImport";

    private readonly MidiImportLimits _limits;
    private readonly long _maxUncompressedXmlBytes;

    /// <summary>Initializes a new instance of <see cref="MusicXmlImporter"/>.</summary>
    public MusicXmlImporter(MidiImportLimits? limits = null)
    {
        _limits = limits ?? new MidiImportLimits
        {
            MaxFileSizeBytes = DefaultMaxInputBytes
        };
        _limits.Validate();
        _maxUncompressedXmlBytes = Math.Clamp(_limits.MaxFileSizeBytes * 8L, _limits.MaxFileSizeBytes, 32L * 1024 * 1024);
    }

    /// <summary>Gets the resource limits enforced by this importer.</summary>
    public MidiImportLimits Limits => _limits;

    /// <summary>Imports a MusicXML (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>) file from disk.</summary>
    public SongImportResult ImportFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return SongImportResult.Failure("MusicXML file path cannot be empty.");
        }
        if (!File.Exists(filePath))
        {
            return SongImportResult.Failure($"MusicXML file not found: {filePath}");
        }

        try
        {
            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length == 0)
            {
                return SongImportResult.Failure("The MusicXML file is empty (0 bytes).");
            }
            if (fileInfo.Length > _limits.MaxFileSizeBytes)
            {
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MusicXML file '{Path.GetFileName(filePath)}' ({fileInfo.Length:N0} bytes)."));
                return SongImportResult.Failure(BuildFileTooLargeMessage(fileInfo.Length, _limits.MaxFileSizeBytes));
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ImportStream(stream, filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            AppLog.Warn(LogCategory, $"Unable to open MusicXML file '{Path.GetFileName(filePath)}'.", ex);
            return SongImportResult.Failure($"Unable to open MusicXML file: {ex.Message}");
        }
    }

    /// <summary>Imports a MusicXML (<c>.musicxml</c>, <c>.mxl</c>, or <c>.xml</c>) document from a readable stream.</summary>
    public SongImportResult ImportStream(Stream stream, string fileNameOrPath, string? songIdOverride = null)
    {
        if (stream is null)
        {
            return SongImportResult.Failure("MusicXML stream cannot be null.");
        }
        if (!stream.CanRead)
        {
            return SongImportResult.Failure("MusicXML stream is not readable.");
        }

        string safeNameOrPath = fileNameOrPath ?? string.Empty;
        try
        {
            if (!TryReadBoundedBytes(stream, _limits.MaxFileSizeBytes, out byte[]? inputBytes, out long observedLength))
            {
                if (observedLength == 0)
                {
                    return SongImportResult.Failure("The MusicXML file is empty (0 bytes).");
                }
                AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Rejected oversized MusicXML stream '{Path.GetFileName(safeNameOrPath)}' ({observedLength:N0} bytes)."));
                return SongImportResult.Failure(BuildFileTooLargeMessage(observedLength, _limits.MaxFileSizeBytes));
            }

            if (inputBytes.Length == 0)
            {
                return SongImportResult.Failure("The MusicXML file is empty (0 bytes).");
            }

            string ext = Path.GetExtension(safeNameOrPath);
            bool treatAsMxl = string.Equals(ext, ".mxl", StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(ext) && HasZipSignature(inputBytes));

            XDocument doc;
            if (treatAsMxl)
            {
                if (!TryLoadDocumentFromMxl(inputBytes, out doc, out string? mxlError))
                {
                    return SongImportResult.Failure(mxlError!);
                }
            }
            else
            {
                using var xmlStream = new MemoryStream(inputBytes, writable: false);
                doc = LoadXmlDocumentSafely(xmlStream, _maxUncompressedXmlBytes);
            }

            return ParseScoreDocument(doc, safeNameOrPath, songIdOverride ?? string.Empty);
        }
        catch (OutOfMemoryException ex)
        {
            AppLog.Error(LogCategory, $"Out of memory while importing MusicXML '{Path.GetFileName(safeNameOrPath)}'.", ex);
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
    }

    private bool TryLoadDocumentFromMxl(byte[] zipBytes, out XDocument document, out string? errorMessage)
    {
        document = null!;
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        if (archive.Entries.Count > MaxZipEntries)
        {
            errorMessage = "Invalid or unsafe MXL archive: too many entries.";
            return false;
        }

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!IsSafeArchivePath(entry.FullName))
            {
                errorMessage = $"Unsafe path entry in MXL archive: '{entry.FullName}'.";
                return false;
            }
        }

        ZipArchiveEntry? containerEntry = FindArchiveEntry(archive, "META-INF/container.xml");
        if (containerEntry is null)
        {
            errorMessage = "Invalid MXL archive: missing META-INF/container.xml.";
            return false;
        }

        if (!TryReadArchiveEntryBytes(containerEntry, MaxContainerXmlBytes, out byte[] containerBytes, out string? containerReadError))
        {
            errorMessage = containerReadError ?? "Unable to read META-INF/container.xml from MXL archive.";
            return false;
        }

        XDocument containerDoc;
        using (var containerStream = new MemoryStream(containerBytes, writable: false))
        {
            containerDoc = LoadXmlDocumentSafely(containerStream, MaxContainerXmlBytes);
        }

        string? rootFilePath = ExtractRootFilePath(containerDoc);
        if (string.IsNullOrWhiteSpace(rootFilePath))
        {
            errorMessage = "Invalid MXL container.xml: missing <rootfile full-path=\"...\">.";
            return false;
        }

        if (!IsSafeArchivePath(rootFilePath))
        {
            errorMessage = $"Unsafe rootfile path in MXL container.xml: '{rootFilePath}'.";
            return false;
        }

        ZipArchiveEntry? scoreEntry = FindArchiveEntry(archive, rootFilePath);
        if (scoreEntry is null)
        {
            errorMessage = $"Invalid MXL archive: rootfile '{rootFilePath}' was not found.";
            return false;
        }

        if (!TryReadArchiveEntryBytes(scoreEntry, _maxUncompressedXmlBytes, out byte[] scoreBytes, out string? scoreReadError))
        {
            errorMessage = scoreReadError ?? "Unable to read MusicXML rootfile from MXL archive.";
            return false;
        }

        using var scoreStream = new MemoryStream(scoreBytes, writable: false);
        document = LoadXmlDocumentSafely(scoreStream, _maxUncompressedXmlBytes);
        errorMessage = null;
        return true;
    }

    private SongImportResult ParseScoreDocument(XDocument doc, string fileNameOrPath, string songId)
    {
        XElement? root = doc.Root;
        if (root is null)
        {
            return SongImportResult.Failure("MusicXML document has no root element.");
        }

        string rootName = root.Name.LocalName;
        bool isTimewise;
        if (string.Equals(rootName, "score-partwise", StringComparison.Ordinal))
        {
            isTimewise = false;
        }
        else if (string.Equals(rootName, "score-timewise", StringComparison.Ordinal))
        {
            isTimewise = true;
        }
        else
        {
            return SongImportResult.Failure($"Not a MusicXML score: unexpected root element <{rootName}> (expected <score-partwise> or <score-timewise>).");
        }

        Dictionary<string, string> partNamesById = ParsePartNames(root);
        List<RawPartInput> rawParts = isTimewise ? CollectTimewiseParts(root, partNamesById) : CollectPartwiseParts(root, partNamesById);
        if (rawParts.Count == 0)
        {
            return SongImportResult.Failure("This MusicXML file contains no parts or measures.");
        }

        var rawNotes = new List<RawXmlNote>();
        var rawTempos = new List<RawXmlTempo>();
        var rawTimeSigs = new List<RawXmlTimeSig>();
        var rawKeySigs = new List<RawXmlKeySig>();
        var rawMeasures = new List<RawXmlMeasure>();
        var trackSpecs = new List<RawTrackSpec>();
        var trackIndexMap = new Dictionary<(int PartIndex, int StaffNumber), int>();
        var openTies = new List<OpenTieEntry>();

        for (int partIdx = 0; partIdx < rawParts.Count; partIdx++)
        {
            RawPartInput part = rawParts[partIdx];
            int divisions = 1;
            int currentBeats = 4;
            int currentBeatType = 4;
            int declaredStaves = 1;
            int currentVelocity = DefaultVelocity;
            long measureStartTick = 0;
            var staffClefs = new Dictionary<int, string>();

            for (int mIdx = 0; mIdx < part.Measures.Count; mIdx++)
            {
                if (partIdx > 0 && mIdx < rawMeasures.Count)
                {
                    measureStartTick = rawMeasures[mIdx].StartTick;
                }

                XElement measureEl = part.Measures[mIdx];
                double cursorQuarters = 0.0;
                double lastNonChordStartQuarters = 0.0;
                double maxCursorQuarters = 0.0;
                bool isImplicitMeasure = string.Equals((string?)measureEl.Attribute("implicit"), "yes", StringComparison.OrdinalIgnoreCase);

                foreach (XElement child in measureEl.Elements())
                {
                    string localName = child.Name.LocalName;
                    if (string.Equals(localName, "attributes", StringComparison.Ordinal))
                    {
                        ParseAttributes(
                            child,
                            measureStartTick,
                            ref divisions,
                            ref currentBeats,
                            ref currentBeatType,
                            ref declaredStaves,
                            staffClefs,
                            partIdx == 0 ? rawTimeSigs : null,
                            partIdx == 0 ? rawKeySigs : null);
                    }
                    else if (string.Equals(localName, "direction", StringComparison.Ordinal))
                    {
                        double offsetDivs = ParseOptionalDouble(child.Element(child.Name.Namespace + "offset")?.Value ?? FindLocalElement(child, "offset")?.Value) ?? 0.0;
                        long dirTick = Math.Max(0L, measureStartTick + QuartersToTicks(cursorQuarters + offsetDivs / Math.Max(1, divisions)));
                        ParseDirection(child, dirTick, ref currentVelocity, rawTempos);
                    }
                    else if (string.Equals(localName, "sound", StringComparison.Ordinal))
                    {
                        long soundTick = Math.Max(0L, measureStartTick + QuartersToTicks(cursorQuarters));
                        ParseSoundElement(child, soundTick, ref currentVelocity, rawTempos);
                    }
                    else if (string.Equals(localName, "backup", StringComparison.Ordinal))
                    {
                        double dur = ParsePositiveDouble(FindLocalElement(child, "duration")?.Value);
                        cursorQuarters = Math.Max(0.0, cursorQuarters - dur / Math.Max(1, divisions));
                    }
                    else if (string.Equals(localName, "forward", StringComparison.Ordinal))
                    {
                        double dur = ParsePositiveDouble(FindLocalElement(child, "duration")?.Value);
                        cursorQuarters += dur / Math.Max(1, divisions);
                        if (cursorQuarters > maxCursorQuarters)
                        {
                            maxCursorQuarters = cursorQuarters;
                        }
                    }
                    else if (string.Equals(localName, "note", StringComparison.Ordinal))
                    {
                        if (FindLocalElement(child, "grace") is not null)
                        {
                            continue;
                        }

                        double durDivs = ParsePositiveDouble(FindLocalElement(child, "duration")?.Value);
                        double durQuarters = durDivs / Math.Max(1, divisions);
                        bool isChord = FindLocalElement(child, "chord") is not null;
                        double noteStartQuarters = isChord ? lastNonChordStartQuarters : cursorQuarters;

                        if (!isChord)
                        {
                            lastNonChordStartQuarters = noteStartQuarters;
                            cursorQuarters += durQuarters;
                            if (cursorQuarters > maxCursorQuarters)
                            {
                                maxCursorQuarters = cursorQuarters;
                            }
                        }

                        if (FindLocalElement(child, "rest") is not null || FindLocalElement(child, "unpitched") is not null)
                        {
                            continue;
                        }

                        if (!TryParseMidiPitch(child, out int midiNote))
                        {
                            continue;
                        }

                        int staffNumber = ParsePositiveInt(FindLocalElement(child, "staff")?.Value) ?? 1;
                        (bool hasTieStart, bool hasTieStop) = ParseTieFlags(child);
                        byte? fingering = ParseFingering(child);

                        long startTick = measureStartTick + QuartersToTicks(noteStartQuarters);
                        long endTick = measureStartTick + QuartersToTicks(noteStartQuarters + durQuarters);
                        long durationTicks = Math.Max(0L, endTick - startTick);

                        if (hasTieStop && TryMergeTie(openTies, rawNotes, partIdx, staffNumber, midiNote, startTick, endTick, fingering, hasTieStart))
                        {
                            continue;
                        }

                        if (rawNotes.Count >= _limits.MaxNoteCount)
                        {
                            return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MusicXML file contains too many notes (more than {_limits.MaxNoteCount:N0})."));
                        }

                        int trackIdx = GetOrCreateTrackIndex(trackIndexMap, trackSpecs, partIdx, staffNumber, part.Name, declaredStaves, staffClefs);
                        if (staffClefs.TryGetValue(staffNumber, out string? latestClef) && trackSpecs[trackIdx].ClefSign is null)
                        {
                            trackSpecs[trackIdx] = trackSpecs[trackIdx] with
                            {
                                ClefSign = latestClef
                            };
                        }
                        int noteRawIdx = rawNotes.Count;
                        rawNotes.Add(new RawXmlNote(
                            startTick,
                            durationTicks,
                            trackIdx,
                            midiNote,
                            currentVelocity,
                            noteRawIdx,
                            fingering));

                        if (hasTieStart)
                        {
                            openTies.Add(new OpenTieEntry(partIdx, staffNumber, midiNote, noteRawIdx, endTick));
                        }
                    }
                }

                long fullBarTicks = Math.Max(1L, (long)currentBeats * DefaultPpqn * 4 / currentBeatType);
                long actualMeasureTicks = QuartersToTicks(maxCursorQuarters);
                long barLengthTicks = isImplicitMeasure && actualMeasureTicks > 0 && actualMeasureTicks < fullBarTicks
                    ? actualMeasureTicks
                    : Math.Max(fullBarTicks, actualMeasureTicks);

                if (partIdx == 0)
                {
                    if (rawMeasures.Count >= MaxBarCount)
                    {
                        return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MusicXML file exceeds the maximum supported bar count ({MaxBarCount:N0} bars)."));
                    }
                    rawMeasures.Add(new RawXmlMeasure(mIdx + 1, measureStartTick, barLengthTicks, currentBeats, currentBeatType));
                }

                measureStartTick += barLengthTicks;
            }
        }

        if (rawNotes.Count == 0)
        {
            return SongImportResult.Failure("This MusicXML file contains no playable notes.");
        }

        TempoChange[] tempoChanges = BuildTempoChanges(rawTempos);
        TimeSignatureChange[] timeSignatures = BuildTimeSignatures(rawTimeSigs, tempoChanges);
        KeySignatureChange[] keySignatures = BuildKeySignatures(rawKeySigs, tempoChanges);

        // Normalize track ordering deterministically by (PartIndex, StaffNumber) so Staff 1 (RH) precedes Staff 2 (LH).
        NormalizeTrackOrder(trackSpecs, rawNotes);

        // Compute track statistics and initial hand assignments from clef/staff metadata and pitch averages.
        SongTrack[] tracks = BuildTracks(trackSpecs, rawNotes);

        // Sort notes chronologically, then by track and pitch, and remap fingerings to sorted note indices.
        rawNotes.Sort(RawXmlNoteComparer.Instance);
        var sortedNotes = new SongNote[rawNotes.Count];
        Dictionary<int, byte>? noteFingerings = null;
        long maxNoteEndTick = 0;

        for (int i = 0; i < rawNotes.Count; i++)
        {
            RawXmlNote n = rawNotes[i];
            long endTick = n.StartTick + n.DurationTicks;
            if (endTick > maxNoteEndTick)
            {
                maxNoteEndTick = endTick;
            }

            double startMs = TickToTimeMs(n.StartTick, tempoChanges);
            double endMs = n.DurationTicks == 0 ? startMs : TickToTimeMs(endTick, tempoChanges);
            HandAssignment hand = tracks.Length == 1
                ? (n.NoteNumber >= MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left)
                : tracks[n.TrackIndex].DefaultHand;
            int channel = tracks[n.TrackIndex].TrackIndex >= 9 ? tracks[n.TrackIndex].TrackIndex + 1 : tracks[n.TrackIndex].TrackIndex;

            sortedNotes[i] = new SongNote(
                i,
                n.TrackIndex,
                channel & 0x0F,
                n.NoteNumber,
                n.Velocity,
                n.StartTick,
                n.DurationTicks,
                startMs,
                Math.Max(0.0, endMs - startMs),
                hand);

            if (n.Fingering.HasValue)
            {
                noteFingerings ??= new Dictionary<int, byte>();
                noteFingerings[i] = n.Fingering.Value;
            }
        }

        long totalTicks = Math.Max(maxNoteEndTick, rawMeasures.Count > 0 ? rawMeasures[^1].StartTick + rawMeasures[^1].LengthTicks : 0L);
        if (!TryBuildBars(rawMeasures, totalTicks, tempoChanges, timeSignatures, out BarMarker[] bars))
        {
            return SongImportResult.Failure(string.Create(CultureInfo.InvariantCulture, $"This MusicXML file exceeds the maximum supported bar count ({MaxBarCount:N0} bars)."));
        }

        double durationMs = TickToTimeMs(totalTicks, tempoChanges);
        string title = ResolveTitle(root, fileNameOrPath, tracks);

        var model = new SongModel(
            songId,
            title,
            fileNameOrPath,
            1,
            DefaultPpqn,
            durationMs,
            totalTicks,
            0,
            tracks,
            sortedNotes,
            tempoChanges,
            timeSignatures,
            keySignatures,
            bars)
        {
            NoteFingerings = noteFingerings
        };

        return SongImportResult.Success(model);
    }

    private static XDocument LoadXmlDocumentSafely(Stream stream, long maxBytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = Math.Max(1024L, maxBytes)
        };
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    private static bool TryReadBoundedBytes(Stream stream, long maxBytes, out byte[] bytes, out long observedLength)
    {
        if (stream.CanSeek)
        {
            long remaining = Math.Max(0L, stream.Length - stream.Position);
            if (remaining == 0 || remaining > maxBytes)
            {
                bytes = [];
                observedLength = remaining;
                return false;
            }

            bytes = new byte[(int)remaining];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0)
                {
                    break;
                }
                offset += read;
            }
            if (offset != bytes.Length)
            {
                Array.Resize(ref bytes, offset);
            }
            observedLength = offset;
            return offset > 0;
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            int toRead = (int)Math.Min(buffer.Length, maxBytes - total + 1);
            int read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                break;
            }
            total += read;
            if (total > maxBytes)
            {
                bytes = [];
                observedLength = total;
                return false;
            }
            ms.Write(buffer, 0, read);
        }

        bytes = ms.ToArray();
        observedLength = bytes.Length;
        return bytes.Length > 0;
    }

    private static bool TryReadArchiveEntryBytes(ZipArchiveEntry entry, long maxUncompressedBytes, out byte[] bytes, out string? errorMessage)
    {
        if (entry.Length > maxUncompressedBytes)
        {
            bytes = [];
            errorMessage = BuildFileTooLargeMessage(entry.Length, maxUncompressedBytes);
            return false;
        }

        using Stream entryStream = entry.Open();
        if (!TryReadBoundedBytes(entryStream, maxUncompressedBytes, out bytes, out long observed))
        {
            errorMessage = observed == 0
                ? $"MXL entry '{entry.FullName}' is empty."
                : BuildFileTooLargeMessage(observed, maxUncompressedBytes);
            return false;
        }

        errorMessage = null;
        return true;
    }

    private static bool HasZipSignature(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04;

    private static bool IsSafeArchivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        if (path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = path.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i] == "..")
            {
                return false;
            }
        }
        return true;
    }

    private static ZipArchiveEntry? FindArchiveEntry(ZipArchive archive, string targetPath)
    {
        string normalizedTarget = targetPath.Replace('\\', '/').TrimStart('/');
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), normalizedTarget, StringComparison.Ordinal))
            {
                return entry;
            }
        }
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(entry.FullName.Replace('\\', '/').TrimStart('/'), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }
        return null;
    }

    private static string? ExtractRootFilePath(XDocument containerDoc)
    {
        XElement? root = containerDoc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "container", StringComparison.Ordinal))
        {
            return null;
        }

        string? firstPath = null;
        foreach (XElement el in root.Descendants())
        {
            if (!string.Equals(el.Name.LocalName, "rootfile", StringComparison.Ordinal))
            {
                continue;
            }

            string? fullPath = (string?)el.Attribute("full-path");
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                continue;
            }

            firstPath ??= fullPath.Trim();
            string? mediaType = (string?)el.Attribute("media-type");
            if (!string.IsNullOrWhiteSpace(mediaType) && mediaType.Contains("musicxml", StringComparison.OrdinalIgnoreCase))
            {
                return fullPath.Trim();
            }
        }

        return firstPath;
    }

    private static Dictionary<string, string> ParsePartNames(XElement root)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        XElement? partList = FindLocalElement(root, "part-list");
        if (partList is null)
        {
            return names;
        }

        foreach (XElement child in partList.Elements())
        {
            if (!string.Equals(child.Name.LocalName, "score-part", StringComparison.Ordinal))
            {
                continue;
            }
            string? id = (string?)child.Attribute("id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }
            string? name = FindLocalElement(child, "part-name")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                names[id] = name;
            }
        }

        return names;
    }

    private static List<RawPartInput> CollectPartwiseParts(XElement root, Dictionary<string, string> partNamesById)
    {
        var parts = new List<RawPartInput>();
        int idx = 0;
        foreach (XElement el in root.Elements())
        {
            if (!string.Equals(el.Name.LocalName, "part", StringComparison.Ordinal))
            {
                continue;
            }
            idx++;
            string? id = (string?)el.Attribute("id");
            string name = id is not null && partNamesById.TryGetValue(id, out string? n) ? n : string.Create(CultureInfo.InvariantCulture, $"Part {idx}");
            var measures = new List<XElement>();
            foreach (XElement m in el.Elements())
            {
                if (string.Equals(m.Name.LocalName, "measure", StringComparison.Ordinal))
                {
                    measures.Add(m);
                }
            }
            if (measures.Count > 0)
            {
                parts.Add(new RawPartInput(name, measures));
            }
        }
        return parts;
    }

    private static List<RawPartInput> CollectTimewiseParts(XElement root, Dictionary<string, string> partNamesById)
    {
        var partMeasures = new Dictionary<string, List<XElement>>(StringComparer.Ordinal);
        var partOrder = new List<string>();
        int anonymousIdx = 0;

        foreach (XElement measureEl in root.Elements())
        {
            if (!string.Equals(measureEl.Name.LocalName, "measure", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (XElement partEl in measureEl.Elements())
            {
                if (!string.Equals(partEl.Name.LocalName, "part", StringComparison.Ordinal))
                {
                    continue;
                }
                string id = (string?)partEl.Attribute("id") ?? string.Create(CultureInfo.InvariantCulture, $"__part_{++anonymousIdx}");
                if (!partMeasures.TryGetValue(id, out List<XElement>? list))
                {
                    list = [];
                    partMeasures[id] = list;
                    partOrder.Add(id);
                }
                list.Add(partEl);
            }
        }

        var parts = new List<RawPartInput>(partOrder.Count);
        for (int i = 0; i < partOrder.Count; i++)
        {
            string id = partOrder[i];
            string name = partNamesById.TryGetValue(id, out string? n) ? n : string.Create(CultureInfo.InvariantCulture, $"Part {i + 1}");
            parts.Add(new RawPartInput(name, partMeasures[id]));
        }
        return parts;
    }

    private static void ParseAttributes(
        XElement attributesEl,
        long tick,
        ref int divisions,
        ref int currentBeats,
        ref int currentBeatType,
        ref int declaredStaves,
        Dictionary<int, string> staffClefs,
        List<RawXmlTimeSig>? rawTimeSigs,
        List<RawXmlKeySig>? rawKeySigs)
    {
        if (ParsePositiveInt(FindLocalElement(attributesEl, "divisions")?.Value) is int div)
        {
            divisions = div;
        }

        if (ParsePositiveInt(FindLocalElement(attributesEl, "staves")?.Value) is int staves)
        {
            declaredStaves = Math.Max(declaredStaves, staves);
        }

        foreach (XElement child in attributesEl.Elements())
        {
            string name = child.Name.LocalName;
            if (string.Equals(name, "time", StringComparison.Ordinal))
            {
                int? beats = ParsePositiveInt(FindLocalElement(child, "beats")?.Value);
                int? beatType = ParsePositiveInt(FindLocalElement(child, "beat-type")?.Value);
                if (beats.HasValue && beatType.HasValue && beatType.Value > 0)
                {
                    currentBeats = beats.Value;
                    currentBeatType = beatType.Value;
                    rawTimeSigs?.Add(new RawXmlTimeSig(tick, rawTimeSigs.Count, currentBeats, currentBeatType));
                }
            }
            else if (string.Equals(name, "key", StringComparison.Ordinal))
            {
                if (int.TryParse(FindLocalElement(child, "fifths")?.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fifths))
                {
                    string? mode = FindLocalElement(child, "mode")?.Value?.Trim();
                    bool isMinor = string.Equals(mode, "minor", StringComparison.OrdinalIgnoreCase);
                    rawKeySigs?.Add(new RawXmlKeySig(tick, rawKeySigs.Count, (sbyte)Math.Clamp(fifths, -7, 7), isMinor));
                }
            }
            else if (string.Equals(name, "clef", StringComparison.Ordinal))
            {
                int staffNum = ParsePositiveInt((string?)child.Attribute("number")) ?? 1;
                string? sign = FindLocalElement(child, "sign")?.Value?.Trim();
                if (!string.IsNullOrEmpty(sign))
                {
                    staffClefs[staffNum] = sign.ToUpperInvariant();
                }
            }
        }
    }

    private static void ParseDirection(XElement directionEl, long tick, ref int currentVelocity, List<RawXmlTempo> rawTempos)
    {
        foreach (XElement el in directionEl.Descendants())
        {
            string localName = el.Name.LocalName;
            if (string.Equals(localName, "sound", StringComparison.Ordinal))
            {
                ParseSoundElement(el, tick, ref currentVelocity, rawTempos);
            }
            else if (string.Equals(localName, "metronome", StringComparison.Ordinal))
            {
                double? perMinute = ParseOptionalDouble(FindLocalElement(el, "per-minute")?.Value);
                if (perMinute.HasValue && double.IsFinite(perMinute.Value) && perMinute.Value > 0.0)
                {
                    string? unit = FindLocalElement(el, "beat-unit")?.Value?.Trim();
                    double factor = BeatUnitToQuarterFactor(unit);
                    if (FindLocalElement(el, "beat-unit-dot") is not null)
                    {
                        factor *= 1.5;
                    }
                    double quarterBpm = perMinute.Value * factor;
                    if (double.IsFinite(quarterBpm) && quarterBpm > 0.0)
                    {
                        long usPerQ = Math.Clamp((long)Math.Round(60_000_000.0 / quarterBpm), 1_000L, 10_000_000L);
                        rawTempos.Add(new RawXmlTempo(tick, rawTempos.Count, usPerQ));
                    }
                }
            }
        }
    }

    private static void ParseSoundElement(XElement soundEl, long tick, ref int currentVelocity, List<RawXmlTempo> rawTempos)
    {
        if (ParseOptionalDouble((string?)soundEl.Attribute("tempo")) is double tempo && double.IsFinite(tempo) && tempo > 0.0)
        {
            long usPerQ = Math.Clamp((long)Math.Round(60_000_000.0 / tempo), 1_000L, 10_000_000L);
            rawTempos.Add(new RawXmlTempo(tick, rawTempos.Count, usPerQ));
        }

        if (ParseOptionalDouble((string?)soundEl.Attribute("dynamics")) is double dynamics && double.IsFinite(dynamics) && dynamics > 0.0)
        {
            currentVelocity = Math.Clamp((int)Math.Round(dynamics * 0.9), 1, 127);
        }
    }

    private static double BeatUnitToQuarterFactor(string? unit)
        => unit?.ToLowerInvariant() switch
        {
            "whole" => 4.0,
            "half" => 2.0,
            "quarter" => 1.0,
            "eighth" => 0.5,
            "16th" => 0.25,
            "32nd" => 0.125,
            _ => 1.0
        };

    private static bool TryParseMidiPitch(XElement noteEl, out int midiNote)
    {
        midiNote = 0;
        XElement? pitchEl = FindLocalElement(noteEl, "pitch");
        if (pitchEl is null)
        {
            return false;
        }

        string? stepText = FindLocalElement(pitchEl, "step")?.Value?.Trim();
        if (string.IsNullOrEmpty(stepText))
        {
            return false;
        }

        int stepOffset = char.ToUpperInvariant(stepText[0]) switch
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
        if (stepOffset < 0)
        {
            return false;
        }

        if (!int.TryParse(FindLocalElement(pitchEl, "octave")?.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int octave))
        {
            return false;
        }

        int alter = 0;
        if (ParseOptionalDouble(FindLocalElement(pitchEl, "alter")?.Value) is double alterVal && double.IsFinite(alterVal))
        {
            alter = (int)Math.Round(alterVal, MidpointRounding.AwayFromZero);
        }

        midiNote = Math.Clamp(12 * (octave + 1) + stepOffset + alter, 0, 127);
        return true;
    }

    private static (bool HasTieStart, bool HasTieStop) ParseTieFlags(XElement noteEl)
    {
        bool start = false, stop = false;
        foreach (XElement el in noteEl.Elements())
        {
            if (string.Equals(el.Name.LocalName, "tie", StringComparison.Ordinal))
            {
                string? type = (string?)el.Attribute("type");
                if (string.Equals(type, "start", StringComparison.OrdinalIgnoreCase))
                {
                    start = true;
                }
                else if (string.Equals(type, "stop", StringComparison.OrdinalIgnoreCase))
                {
                    stop = true;
                }
            }
        }

        if (!start && !stop && FindLocalElement(noteEl, "notations") is XElement notations)
        {
            foreach (XElement el in notations.Elements())
            {
                if (string.Equals(el.Name.LocalName, "tied", StringComparison.Ordinal))
                {
                    string? type = (string?)el.Attribute("type");
                    if (string.Equals(type, "start", StringComparison.OrdinalIgnoreCase))
                    {
                        start = true;
                    }
                    else if (string.Equals(type, "stop", StringComparison.OrdinalIgnoreCase))
                    {
                        stop = true;
                    }
                }
            }
        }

        return (start, stop);
    }

    private static byte? ParseFingering(XElement noteEl)
    {
        XElement? notations = FindLocalElement(noteEl, "notations");
        if (notations is null)
        {
            return null;
        }

        foreach (XElement tech in notations.Elements())
        {
            if (!string.Equals(tech.Name.LocalName, "technical", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (XElement fg in tech.Elements())
            {
                if (!string.Equals(fg.Name.LocalName, "fingering", StringComparison.Ordinal))
                {
                    continue;
                }
                string text = fg.Value.Trim();
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int digit) && digit is >= 1 and <= 5)
                {
                    return (byte)digit;
                }
                if (text.Length == 1 && text[0] is >= '\u2460' and <= '\u2464')
                {
                    return (byte)(text[0] - '\u2460' + 1);
                }
            }
        }

        return null;
    }

    private static bool TryMergeTie(
        List<OpenTieEntry> openTies,
        List<RawXmlNote> rawNotes,
        int partIndex,
        int staffNumber,
        int midiNote,
        long startTick,
        long endTick,
        byte? continuationFingering,
        bool continuesTie)
    {
        int matchIdx = -1;
        for (int i = openTies.Count - 1; i >= 0; i--)
        {
            OpenTieEntry entry = openTies[i];
            if (entry.PartIndex == partIndex && entry.StaffNumber == staffNumber && entry.MidiNote == midiNote)
            {
                matchIdx = i;
                break;
            }
        }

        if (matchIdx < 0)
        {
            for (int i = openTies.Count - 1; i >= 0; i--)
            {
                OpenTieEntry entry = openTies[i];
                if (entry.PartIndex == partIndex && entry.MidiNote == midiNote)
                {
                    matchIdx = i;
                    break;
                }
            }
        }

        if (matchIdx < 0)
        {
            return false;
        }

        OpenTieEntry tie = openTies[matchIdx];
        RawXmlNote existing = rawNotes[tie.RawNoteIndex];
        long newEndTick = Math.Max(existing.StartTick + existing.DurationTicks, Math.Max(startTick, endTick));
        rawNotes[tie.RawNoteIndex] = existing with
        {
            DurationTicks = Math.Max(0L, newEndTick - existing.StartTick),
            Fingering = existing.Fingering ?? continuationFingering
        };

        if (continuesTie)
        {
            openTies[matchIdx] = tie with
            {
                EndTick = newEndTick
            };
        }
        else
        {
            openTies.RemoveAt(matchIdx);
        }

        return true;
    }

    private static int GetOrCreateTrackIndex(
        Dictionary<(int PartIndex, int StaffNumber), int> trackIndexMap,
        List<RawTrackSpec> trackSpecs,
        int partIdx,
        int staffNumber,
        string partName,
        int declaredStaves,
        Dictionary<int, string> staffClefs)
    {
        var key = (partIdx, staffNumber);
        if (trackIndexMap.TryGetValue(key, out int existingIdx))
        {
            return existingIdx;
        }

        int trackIdx = trackSpecs.Count;
        staffClefs.TryGetValue(staffNumber, out string? clefSign);
        string trackName = declaredStaves >= 2
            ? (staffNumber == 1 ? "Right Hand" : staffNumber == 2 ? "Left Hand" : string.Create(CultureInfo.InvariantCulture, $"{partName} (Staff {staffNumber})"))
            : (string.IsNullOrWhiteSpace(partName) ? string.Create(CultureInfo.InvariantCulture, $"Track {trackIdx + 1}") : partName);

        trackIndexMap[key] = trackIdx;
        trackSpecs.Add(new RawTrackSpec(trackIdx, partIdx, trackName, staffNumber, clefSign));
        return trackIdx;
    }

    private static void NormalizeTrackOrder(List<RawTrackSpec> specs, List<RawXmlNote> notes)
    {
        if (specs.Count <= 1)
        {
            return;
        }

        bool alreadySorted = true;
        for (int i = 1; i < specs.Count; i++)
        {
            if (CompareSpecs(specs[i - 1], specs[i]) > 0)
            {
                alreadySorted = false;
                break;
            }
        }
        if (alreadySorted)
        {
            return;
        }

        var ordered = new List<RawTrackSpec>(specs);
        ordered.Sort(CompareSpecs);

        int[] remap = new int[specs.Count];
        for (int newIdx = 0; newIdx < ordered.Count; newIdx++)
        {
            remap[ordered[newIdx].TrackIndex] = newIdx;
            ordered[newIdx] = ordered[newIdx] with
            {
                TrackIndex = newIdx
            };
        }

        specs.Clear();
        specs.AddRange(ordered);

        for (int i = 0; i < notes.Count; i++)
        {
            RawXmlNote n = notes[i];
            notes[i] = n with
            {
                TrackIndex = remap[n.TrackIndex]
            };
        }

        static int CompareSpecs(RawTrackSpec a, RawTrackSpec b)
            => a.PartIndex.CompareTo(b.PartIndex) is int c1 && c1 != 0 ? c1
            : a.StaffNumber.CompareTo(b.StaffNumber);
    }

    private static SongTrack[] BuildTracks(List<RawTrackSpec> specs, List<RawXmlNote> notes)
    {
        int count = specs.Count;
        int[] counts = new int[count];
        int[] minPitches = new int[count];
        int[] maxPitches = new int[count];
        long[] pitchSums = new long[count];
        Array.Fill(minPitches, int.MaxValue);
        Array.Fill(maxPitches, int.MinValue);

        for (int i = 0; i < notes.Count; i++)
        {
            RawXmlNote n = notes[i];
            int t = n.TrackIndex;
            counts[t]++;
            pitchSums[t] += n.NoteNumber;
            if (n.NoteNumber < minPitches[t])
            {
                minPitches[t] = n.NoteNumber;
            }
            if (n.NoteNumber > maxPitches[t])
            {
                maxPitches[t] = n.NoteNumber;
            }
        }

        var tracks = new SongTrack[count];
        for (int i = 0; i < count; i++)
        {
            int c = counts[i];
            double avg = c > 0 ? (double)pitchSums[i] / c : 0.0;
            HandAssignment hand;
            if (c == 0)
            {
                hand = HandAssignment.Ignored;
            }
            else if (string.Equals(specs[i].ClefSign, "F", StringComparison.Ordinal))
            {
                hand = HandAssignment.Left;
            }
            else if (string.Equals(specs[i].ClefSign, "G", StringComparison.Ordinal))
            {
                hand = HandAssignment.Right;
            }
            else if (count == 2)
            {
                hand = specs[i].StaffNumber == 2 ? HandAssignment.Left
                    : specs[i].StaffNumber == 1 ? HandAssignment.Right
                    : (avg >= MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left);
            }
            else
            {
                hand = avg >= MiddleCMidiNote ? HandAssignment.Right : HandAssignment.Left;
            }

            tracks[i] = new SongTrack(
                i,
                specs[i].Name,
                c,
                0,
                avg,
                c > 0 ? minPitches[i] : 0,
                c > 0 ? maxPitches[i] : 0,
                hand);
        }

        return tracks;
    }

    private static TempoChange[] BuildTempoChanges(List<RawXmlTempo> rawTempos)
    {
        if (rawTempos.Count == 0)
        {
            return [new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter)];
        }

        rawTempos.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c && c != 0 ? c : a.Seq.CompareTo(b.Seq));

        var deduped = new List<RawXmlTempo>(rawTempos.Count);
        for (int i = 0; i < rawTempos.Count; i++)
        {
            if (i + 1 >= rawTempos.Count || rawTempos[i + 1].Tick != rawTempos[i].Tick)
            {
                deduped.Add(rawTempos[i]);
            }
        }

        bool needsZero = deduped[0].Tick > 0;
        var result = new List<TempoChange>(deduped.Count + (needsZero ? 1 : 0));
        if (needsZero)
        {
            result.Add(new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter));
        }

        long activeUs = DefaultUsPerQuarter;
        double ppqnMsFactor = DefaultPpqn * 1000.0;
        for (int i = 0; i < deduped.Count; i++)
        {
            RawXmlTempo t = deduped[i];
            if (t.Tick > 0 && t.UsPerQuarter == activeUs)
            {
                continue;
            }
            activeUs = t.UsPerQuarter;
            double ms = result.Count == 0
                ? (double)t.Tick * DefaultUsPerQuarter / ppqnMsFactor
                : result[^1].TimeMs + (double)(t.Tick - result[^1].Tick) * result[^1].MicrosecondsPerQuarterNote / ppqnMsFactor;
            result.Add(new TempoChange(t.Tick, ms, t.UsPerQuarter, 60_000_000.0 / t.UsPerQuarter));
        }

        return result.Count == 0
            ? [new TempoChange(0L, 0.0, DefaultUsPerQuarter, 60_000_000.0 / DefaultUsPerQuarter)]
            : result.ToArray();
    }

    private static TimeSignatureChange[] BuildTimeSignatures(List<RawXmlTimeSig> rawTimeSigs, TempoChange[] tempoChanges)
    {
        if (rawTimeSigs.Count == 0)
        {
            return [new TimeSignatureChange(0L, 0.0, 4, 4)];
        }

        rawTimeSigs.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c && c != 0 ? c : a.Seq.CompareTo(b.Seq));

        var deduped = new List<RawXmlTimeSig>(rawTimeSigs.Count);
        for (int i = 0; i < rawTimeSigs.Count; i++)
        {
            if (i + 1 >= rawTimeSigs.Count || rawTimeSigs[i + 1].Tick != rawTimeSigs[i].Tick)
            {
                deduped.Add(rawTimeSigs[i]);
            }
        }

        bool needsZero = deduped[0].Tick > 0;
        var result = new List<TimeSignatureChange>(deduped.Count + (needsZero ? 1 : 0));
        if (needsZero)
        {
            result.Add(new TimeSignatureChange(0L, 0.0, 4, 4));
        }

        int activeNum = 4, activeDen = 4;
        for (int i = 0; i < deduped.Count; i++)
        {
            RawXmlTimeSig ts = deduped[i];
            if (ts.Tick > 0 && ts.Numerator == activeNum && ts.Denominator == activeDen)
            {
                continue;
            }
            activeNum = ts.Numerator;
            activeDen = ts.Denominator;
            result.Add(new TimeSignatureChange(ts.Tick, TickToTimeMs(ts.Tick, tempoChanges), ts.Numerator, ts.Denominator));
        }

        return result.Count == 0 ? [new TimeSignatureChange(0L, 0.0, 4, 4)] : result.ToArray();
    }

    private static KeySignatureChange[] BuildKeySignatures(List<RawXmlKeySig> rawKeySigs, TempoChange[] tempoChanges)
    {
        if (rawKeySigs.Count == 0)
        {
            return [new KeySignatureChange(0L, 0.0, 0, false)];
        }

        rawKeySigs.Sort(static (a, b) => a.Tick.CompareTo(b.Tick) is int c && c != 0 ? c : a.Seq.CompareTo(b.Seq));

        var deduped = new List<RawXmlKeySig>(rawKeySigs.Count);
        for (int i = 0; i < rawKeySigs.Count; i++)
        {
            if (i + 1 >= rawKeySigs.Count || rawKeySigs[i + 1].Tick != rawKeySigs[i].Tick)
            {
                deduped.Add(rawKeySigs[i]);
            }
        }

        bool needsZero = deduped[0].Tick > 0;
        var result = new List<KeySignatureChange>(deduped.Count + (needsZero ? 1 : 0));
        if (needsZero)
        {
            result.Add(new KeySignatureChange(0L, 0.0, 0, false));
        }

        for (int i = 0; i < deduped.Count; i++)
        {
            RawXmlKeySig ks = deduped[i];
            result.Add(new KeySignatureChange(ks.Tick, TickToTimeMs(ks.Tick, tempoChanges), ks.Fifths, ks.IsMinor));
        }

        return result.ToArray();
    }

    private static bool TryBuildBars(
        List<RawXmlMeasure> rawMeasures,
        long totalTicks,
        TempoChange[] tempoChanges,
        TimeSignatureChange[] timeSignatures,
        out BarMarker[] bars)
    {
        var list = new List<BarMarker>(Math.Max(1, rawMeasures.Count));
        long lastEndTick = 0;
        for (int i = 0; i < rawMeasures.Count; i++)
        {
            if (list.Count >= MaxBarCount)
            {
                bars = [];
                return false;
            }
            RawXmlMeasure m = rawMeasures[i];
            long endTick = m.StartTick + m.LengthTicks;
            list.Add(new BarMarker(
                m.BarNumber,
                m.StartTick,
                m.LengthTicks,
                TickToTimeMs(m.StartTick, tempoChanges),
                TickToTimeMs(endTick, tempoChanges),
                m.Numerator,
                m.Denominator));
            lastEndTick = endTick;
        }

        int barNumber = list.Count + 1;
        TimeSignatureChange lastTs = timeSignatures[^1];
        long fallbackBarTicks = Math.Max(1L, (long)lastTs.Numerator * DefaultPpqn * 4 / lastTs.Denominator);
        while (lastEndTick < totalTicks)
        {
            if (list.Count >= MaxBarCount)
            {
                bars = [];
                return false;
            }
            long nextEnd = lastEndTick + fallbackBarTicks;
            list.Add(new BarMarker(
                barNumber++,
                lastEndTick,
                fallbackBarTicks,
                TickToTimeMs(lastEndTick, tempoChanges),
                TickToTimeMs(nextEnd, tempoChanges),
                lastTs.Numerator,
                lastTs.Denominator));
            lastEndTick = nextEnd;
        }

        bars = list.ToArray();
        return true;
    }

    private static double TickToTimeMs(long tick, TempoChange[] tempoChanges)
    {
        if (tick <= 0)
        {
            return 0.0;
        }

        double ppqnMsFactor = DefaultPpqn * 1000.0;
        if (tempoChanges.Length == 0 || tick < tempoChanges[0].Tick)
        {
            return (double)tick * DefaultUsPerQuarter / ppqnMsFactor;
        }

        int lo = 0, hi = tempoChanges.Length - 1, idx = 0;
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

        TempoChange seg = tempoChanges[idx];
        return seg.TimeMs + (double)(tick - seg.Tick) * seg.MicrosecondsPerQuarterNote / ppqnMsFactor;
    }

    private static string ResolveTitle(XElement root, string fileNameOrPath, SongTrack[] tracks)
    {
        string? workTitle = FindLocalElement(FindLocalElement(root, "work"), "work-title")?.Value?.Trim();
        if (!string.IsNullOrEmpty(workTitle))
        {
            return workTitle;
        }

        string? movementTitle = FindLocalElement(root, "movement-title")?.Value?.Trim();
        if (!string.IsNullOrEmpty(movementTitle))
        {
            return movementTitle;
        }

        string fileTitle = Path.GetFileNameWithoutExtension(fileNameOrPath ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(fileTitle))
        {
            return fileTitle;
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

    private static XElement? FindLocalElement(XElement? parent, string localName)
    {
        if (parent is null)
        {
            return null;
        }
        foreach (XElement el in parent.Elements())
        {
            if (string.Equals(el.Name.LocalName, localName, StringComparison.Ordinal))
            {
                return el;
            }
        }
        return null;
    }

    private static long QuartersToTicks(double quarters)
        => quarters <= 0.0 ? 0L : (long)Math.Round(quarters * DefaultPpqn, MidpointRounding.AwayFromZero);

    private static int? ParsePositiveInt(string? raw)
        => int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > 0 ? v : null;

    private static double ParsePositiveDouble(string? raw)
        => double.TryParse(raw?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) && v > 0.0 ? v : 0.0;

    private static double? ParseOptionalDouble(string? raw)
        => double.TryParse(raw?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    private static string BuildFileTooLargeMessage(long actualBytes, long maxBytes)
        => $"This MusicXML file is too large ({FormatBytes(actualBytes)}; the maximum supported size is {FormatBytes(maxBytes)}).";

    private static string FormatBytes(long bytes)
        => bytes >= 1024 * 1024
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.##} MiB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.##} KiB");

    private sealed record RawPartInput(string Name, List<XElement> Measures);
    private sealed record RawTrackSpec(int TrackIndex, int PartIndex, string Name, int StaffNumber, string? ClefSign);
    private sealed record RawXmlNote(long StartTick, long DurationTicks, int TrackIndex, int NoteNumber, int Velocity, int Sequence, byte? Fingering);
    private sealed record RawXmlTempo(long Tick, int Seq, long UsPerQuarter);
    private sealed record RawXmlTimeSig(long Tick, int Seq, int Numerator, int Denominator);
    private sealed record RawXmlKeySig(long Tick, int Seq, sbyte Fifths, bool IsMinor);
    private sealed record RawXmlMeasure(int BarNumber, long StartTick, long LengthTicks, int Numerator, int Denominator);
    private sealed record OpenTieEntry(int PartIndex, int StaffNumber, int MidiNote, int RawNoteIndex, long EndTick);

    private sealed class RawXmlNoteComparer : IComparer<RawXmlNote>
    {
        public static readonly RawXmlNoteComparer Instance = new();

        public int Compare(RawXmlNote? a, RawXmlNote? b)
        {
            if (ReferenceEquals(a, b))
            {
                return 0;
            }
            if (a is null)
            {
                return -1;
            }
            if (b is null)
            {
                return 1;
            }

            return a.StartTick.CompareTo(b.StartTick) is int c1 && c1 != 0 ? c1
                : a.TrackIndex.CompareTo(b.TrackIndex) is int c2 && c2 != 0 ? c2
                : a.NoteNumber.CompareTo(b.NoteNumber) is int c3 && c3 != 0 ? c3
                : a.Sequence.CompareTo(b.Sequence);
        }
    }
}
