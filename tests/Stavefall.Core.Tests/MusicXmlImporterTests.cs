using System.IO.Compression;
using System.Text;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class MusicXmlImporterTests : IDisposable
{
    private readonly string _scratchDir;
    private readonly MusicXmlImporter _importer = new();

    public MusicXmlImporterTests()
    {
        _scratchDir = Path.Combine(AppContext.BaseDirectory, "test_scratch_musicxml", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchDir))
        {
            Directory.Delete(_scratchDir, recursive: true);
        }
    }

    [Fact]
    public void ImportFile_GrandStaffMusicXml_ParsesMetadataChordsTiesClefsAndFingerings()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE score-partwise PUBLIC "-//Recordare//DTD MusicXML 3.1 Partwise//EN" "http://www.musicxml.org/dtds/partwise.dtd">
            <score-partwise version="3.1">
              <work><work-title>Grand Staff Etude</work-title></work>
              <part-list>
                <score-part id="P1"><part-name>Piano</part-name></score-part>
              </part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>2</divisions>
                    <key><fifths>1</fifths><mode>major</mode></key>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                    <staves>2</staves>
                    <clef number="1"><sign>G</sign><line>2</line></clef>
                    <clef number="2"><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <direction placement="above">
                    <sound tempo="120"/>
                  </direction>
                  <note>
                    <pitch><step>E</step><octave>4</octave></pitch>
                    <duration>2</duration>
                    <staff>1</staff>
                    <notations><technical><fingering>3</fingering></technical></notations>
                  </note>
                  <note>
                    <chord/>
                    <pitch><step>G</step><octave>4</octave></pitch>
                    <duration>2</duration>
                    <staff>1</staff>
                    <notations><technical><fingering>5</fingering></technical></notations>
                  </note>
                  <note>
                    <pitch><step>F</step><alter>1</alter><octave>4</octave></pitch>
                    <duration>6</duration>
                    <tie type="start"/>
                    <staff>1</staff>
                    <notations><technical><fingering>4</fingering></technical></notations>
                  </note>
                  <backup><duration>8</duration></backup>
                  <note>
                    <pitch><step>C</step><octave>3</octave></pitch>
                    <duration>8</duration>
                    <staff>2</staff>
                    <notations><technical><fingering>5</fingering></technical></notations>
                  </note>
                </measure>
                <measure number="2">
                  <note>
                    <pitch><step>F</step><alter>1</alter><octave>4</octave></pitch>
                    <duration>4</duration>
                    <tie type="stop"/>
                    <staff>1</staff>
                  </note>
                  <forward><duration>4</duration></forward>
                  <backup><duration>8</duration></backup>
                  <note>
                    <pitch><step>G</step><octave>2</octave></pitch>
                    <duration>8</duration>
                    <staff>2</staff>
                    <notations><technical><fingering>1</fingering></technical></notations>
                  </note>
                </measure>
              </part>
            </score-partwise>
            """;

        string path = Path.Combine(_scratchDir, "grand_staff.musicxml");
        File.WriteAllText(path, xml, Encoding.UTF8);

        SongImportResult result = _importer.ImportFile(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal("Grand Staff Etude", song.Title);
        Assert.Equal(480, song.Ppqn);
        Assert.Equal(2, song.Tracks.Count);
        Assert.Equal("Right Hand", song.Tracks[0].Name);
        Assert.Equal(HandAssignment.Right, song.Tracks[0].DefaultHand);
        Assert.Equal("Left Hand", song.Tracks[1].Name);
        Assert.Equal(HandAssignment.Left, song.Tracks[1].DefaultHand);

        // Bar 1: C3 (LH), E4+G4 chord (RH), F#4 tied across barline (RH); Bar 2: G2 (LH) = 5 merged notes.
        Assert.Equal(5, song.Notes.Count);
        Assert.Equal(2, song.Bars.Count);
        Assert.Equal((sbyte)1, song.KeySignatures[0].Fifths);
        Assert.False(song.KeySignatures[0].IsMinor);
        Assert.Equal(120.0, song.TempoChanges[0].BeatsPerMinute, precision: 2);

        // Verify chord notes share start tick 0.
        SongNote e4 = Assert.Single(song.Notes, static n => n.NoteNumber == 64);
        SongNote g4 = Assert.Single(song.Notes, static n => n.NoteNumber == 67);
        Assert.Equal(0L, e4.StartTick);
        Assert.Equal(0L, g4.StartTick);
        Assert.Equal(480L, e4.DurationTicks);

        // Verify tied F#4 (MIDI 66) merges 6 + 4 divisions at div=2 -> 5 quarter notes = 2400 ticks.
        SongNote fSharp4 = Assert.Single(song.Notes, static n => n.NoteNumber == 66);
        Assert.Equal(480L, fSharp4.StartTick);
        Assert.Equal(2400L, fSharp4.DurationTicks);

        // Verify fingerings 1..5 mapped to sorted SongNote indices.
        Assert.NotNull(song.NoteFingerings);
        Assert.Equal((byte)3, song.NoteFingerings![e4.Index]);
        Assert.Equal((byte)5, song.NoteFingerings[g4.Index]);
        Assert.Equal((byte)4, song.NoteFingerings[fSharp4.Index]);

        SongNote c3 = Assert.Single(song.Notes, static n => n.NoteNumber == 48);
        SongNote g2 = Assert.Single(song.Notes, static n => n.NoteNumber == 43);
        Assert.Equal((byte)5, song.NoteFingerings[c3.Index]);
        Assert.Equal((byte)1, song.NoteFingerings[g2.Index]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song);
        Assert.Equal(2, score.Measures.Count);
    }

    [Fact]
    public void ImportFile_MxlZipContainer_ExtractsRootfileViaContainerXml()
    {
        const string scoreXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="4.0">
              <movement-title>Compressed MXL Piece</movement-title>
              <part-list>
                <score-part id="P1"><part-name>RH</part-name></score-part>
                <score-part id="P2"><part-name>LH</part-name></score-part>
              </part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <time><beats>3</beats><beat-type>4</beat-type></time>
                    <key><fifths>-3</fifths><mode>minor</mode></key>
                    <clef><sign>G</sign><line>2</line></clef>
                  </attributes>
                  <direction><direction-type><metronome><beat-unit>quarter</beat-unit><per-minute>90</per-minute></metronome></direction-type></direction>
                  <note><pitch><step>C</step><octave>5</octave></pitch><duration>3</duration><notations><technical><fingering>2</fingering></technical></notations></note>
                </measure>
              </part>
              <part id="P2">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <clef><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <note><pitch><step>C</step><octave>3</octave></pitch><duration>3</duration></note>
                </measure>
              </part>
            </score-partwise>
            """;

        string mxlPath = Path.Combine(_scratchDir, "piece.mxl");
        WriteMxlArchive(mxlPath, "scores/main_score.musicxml", scoreXml);

        SongImportResult result = _importer.ImportFile(mxlPath);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal("Compressed MXL Piece", song.Title);
        Assert.Equal(2, song.Tracks.Count);
        Assert.Equal(HandAssignment.Right, song.Tracks[0].DefaultHand);
        Assert.Equal(HandAssignment.Left, song.Tracks[1].DefaultHand);
        Assert.Equal((sbyte)-3, song.KeySignatures[0].Fifths);
        Assert.True(song.KeySignatures[0].IsMinor);
        Assert.Equal(3, song.TimeSignatures[0].Numerator);
        Assert.Equal(4, song.TimeSignatures[0].Denominator);
        Assert.Equal(90.0, song.TempoChanges[0].BeatsPerMinute, precision: 2);
        Assert.Equal(2000.0, song.DurationMs, precision: 2);
        Assert.NotNull(song.NoteFingerings);
        SongNote c5 = Assert.Single(song.Notes, static n => n.NoteNumber == 72);
        Assert.Equal((byte)2, song.NoteFingerings![c5.Index]);
    }

    [Fact]
    public void ImportFile_XmlExtensionAndTimewiseRoot_ImportsCleanly()
    {
        const string timewiseXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-timewise version="3.1">
              <work><work-title>Timewise Study</work-title></work>
              <part-list>
                <score-part id="P1"><part-name>Melody</part-name></score-part>
              </part-list>
              <measure number="1">
                <part id="P1">
                  <attributes>
                    <divisions>1</divisions>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                    <clef><sign>G</sign><line>2</line></clef>
                  </attributes>
                  <note><pitch><step>C</step><octave>4</octave></pitch><duration>2</duration></note>
                  <note><pitch><step>D</step><octave>4</octave></pitch><duration>2</duration></note>
                </part>
              </measure>
            </score-timewise>
            """;

        string path = Path.Combine(_scratchDir, "timewise.xml");
        File.WriteAllText(path, timewiseXml, Encoding.UTF8);

        SongImportResult result = _importer.ImportFile(path);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("Timewise Study", result.Song!.Title);
        Assert.Equal(2, result.Song.Notes.Count);
        Assert.Equal(60, result.Song.Notes[0].NoteNumber);
        Assert.Equal(62, result.Song.Notes[1].NoteNumber);
    }

    [Fact]
    public void ImportFile_KeyTimeTempoChangesAndChainedThreeNoteTie_ComputesExactValues()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <key><fifths>0</fifths><mode>major</mode></key>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                  </attributes>
                  <sound tempo="120"/>
                  <note>
                    <pitch><step>A</step><octave>4</octave></pitch>
                    <duration>4</duration>
                    <tie type="start"/>
                    <notations><technical><fingering>1</fingering></technical></notations>
                  </note>
                </measure>
                <measure number="2">
                  <attributes>
                    <key><fifths>-1</fifths><mode>minor</mode></key>
                    <time><beats>3</beats><beat-type>4</beat-type></time>
                  </attributes>
                  <direction><sound tempo="60"/></direction>
                  <note>
                    <pitch><step>A</step><octave>4</octave></pitch>
                    <duration>3</duration>
                    <tie type="stop"/>
                    <tie type="start"/>
                  </note>
                </measure>
                <measure number="3">
                  <note>
                    <pitch><step>A</step><octave>4</octave></pitch>
                    <duration>2</duration>
                    <tie type="stop"/>
                  </note>
                  <note>
                    <pitch><step>B</step><alter>-1</alter><octave>4</octave></pitch>
                    <duration>1</duration>
                    <notations><technical><fingering>0</fingering></technical></notations>
                  </note>
                </measure>
              </part>
            </score-partwise>
            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        SongImportResult result = _importer.ImportStream(ms, "Modulation.musicxml", songIdOverride: "song-42");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal("song-42", song.Id);
        Assert.Equal("Modulation", song.Title);

        Assert.Equal(2, song.TempoChanges.Count);
        Assert.Equal(0L, song.TempoChanges[0].Tick);
        Assert.Equal(120.0, song.TempoChanges[0].BeatsPerMinute, precision: 2);
        Assert.Equal(1920L, song.TempoChanges[1].Tick);
        Assert.Equal(60.0, song.TempoChanges[1].BeatsPerMinute, precision: 2);

        Assert.Equal(2, song.TimeSignatures.Count);
        Assert.Equal((4, 4), (song.TimeSignatures[0].Numerator, song.TimeSignatures[0].Denominator));
        Assert.Equal((3, 4), (song.TimeSignatures[1].Numerator, song.TimeSignatures[1].Denominator));

        Assert.Equal(2, song.KeySignatures.Count);
        Assert.Equal((sbyte)0, song.KeySignatures[0].Fifths);
        Assert.Equal((sbyte)-1, song.KeySignatures[1].Fifths);
        Assert.True(song.KeySignatures[1].IsMinor);

        // Chained tie: 4 + 3 + 2 = 9 quarter notes = 4320 ticks; 2000 ms (bar 1) + 5000 ms (5 quarters @ 60 BPM) = 7000 ms.
        Assert.Equal(2, song.Notes.Count);
        SongNote tiedA4 = song.Notes[0];
        Assert.Equal(69, tiedA4.NoteNumber);
        Assert.Equal(4320L, tiedA4.DurationTicks);
        Assert.Equal(7000.0, tiedA4.DurationMs, precision: 2);

        // Out-of-range fingering '0' on Bb4 is ignored; valid fingering '1' on A4 is retained.
        Assert.NotNull(song.NoteFingerings);
        Assert.Single(song.NoteFingerings!);
        Assert.Equal((byte)1, song.NoteFingerings[tiedA4.Index]);
    }

    [Fact]
    public void ImportFile_InvalidAndMaliciousInputs_ReturnFailureWithoutThrowing()
    {
        // 1. Unrelated XML root element
        string unrelatedXmlPath = Path.Combine(_scratchDir, "unrelated.xml");
        File.WriteAllText(unrelatedXmlPath, "<html><body>Not MusicXML</body></html>", Encoding.UTF8);
        SongImportResult unrelated = _importer.ImportFile(unrelatedXmlPath);
        Assert.False(unrelated.IsSuccess);
        Assert.Contains("score-partwise", unrelated.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 2. Malformed XML
        string badXmlPath = Path.Combine(_scratchDir, "bad.musicxml");
        File.WriteAllText(badXmlPath, "<score-partwise><unclosed>", Encoding.UTF8);
        SongImportResult badXml = _importer.ImportFile(badXmlPath);
        Assert.False(badXml.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(badXml.ErrorMessage));

        // 3. MXL missing META-INF/container.xml
        string noContainerMxl = Path.Combine(_scratchDir, "no_container.mxl");
        using (var zip = ZipFile.Open(noContainerMxl, ZipArchiveMode.Create))
        {
            ZipArchiveEntry e = zip.CreateEntry("score.musicxml");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("<score-partwise/>");
        }
        SongImportResult noContainer = _importer.ImportFile(noContainerMxl);
        Assert.False(noContainer.IsSuccess);
        Assert.Contains("container.xml", noContainer.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 4. MXL path traversal in container.xml
        string traversalMxl = Path.Combine(_scratchDir, "traversal.mxl");
        WriteMxlArchive(traversalMxl, "../outside.musicxml", "<score-partwise/>");
        SongImportResult traversal = _importer.ImportFile(traversalMxl);
        Assert.False(traversal.IsSuccess);
        Assert.Contains("Unsafe", traversal.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // 5. MXL uncompressed size bomb rejected by tight limits
        string bombMxl = Path.Combine(_scratchDir, "bomb.mxl");
        var padding = new string(' ', 16_000);
        string largeXml = $"<score-partwise>{padding}<part-list><score-part id=\"P1\"><part-name>P</part-name></score-part></part-list><part id=\"P1\"><measure number=\"1\"><note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration></note></measure></part></score-partwise>";
        WriteMxlArchive(bombMxl, "score.musicxml", largeXml);
        var strictImporter = new MusicXmlImporter(new MidiImportLimits { MaxFileSizeBytes = 1024 });
        SongImportResult bomb = strictImporter.ImportFile(bombMxl);
        Assert.False(bomb.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(bomb.ErrorMessage));

        // 6. Missing / empty file
        Assert.False(_importer.ImportFile(Path.Combine(_scratchDir, "missing.musicxml")).IsSuccess);
        string emptyPath = Path.Combine(_scratchDir, "empty.musicxml");
        File.WriteAllBytes(emptyPath, []);
        Assert.False(_importer.ImportFile(emptyPath).IsSuccess);
    }

    [Fact]
    public void ImportFile_BassStaffAppearingBeforeTrebleStaff_PreservesStaffOrderAndHandAssignments()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <score-partwise version="3.1">
              <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
              <part id="P1">
                <measure number="1">
                  <attributes>
                    <divisions>1</divisions>
                    <time><beats>4</beats><beat-type>4</beat-type></time>
                    <staves>2</staves>
                    <clef number="1"><sign>G</sign><line>2</line></clef>
                    <clef number="2"><sign>F</sign><line>4</line></clef>
                  </attributes>
                  <note><rest/><duration>4</duration><staff>1</staff></note>
                  <backup><duration>4</duration></backup>
                  <note><pitch><step>C</step><octave>3</octave></pitch><duration>4</duration><staff>2</staff></note>
                </measure>
                <measure number="2">
                  <note><pitch><step>E</step><octave>4</octave></pitch><duration>4</duration><staff>1</staff></note>
                  <backup><duration>4</duration></backup>
                  <note><pitch><step>G</step><octave>2</octave></pitch><duration>4</duration><staff>2</staff></note>
                </measure>
              </part>
            </score-partwise>
            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        SongImportResult result = _importer.ImportStream(ms, "bass_first.musicxml");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        SongModel song = result.Song!;
        Assert.Equal(2, song.Tracks.Count);
        Assert.Equal("Right Hand", song.Tracks[0].Name);
        Assert.Equal(HandAssignment.Right, song.Tracks[0].DefaultHand);
        Assert.Equal("Left Hand", song.Tracks[1].Name);
        Assert.Equal(HandAssignment.Left, song.Tracks[1].DefaultHand);
    }

    private static void WriteMxlArchive(string mxlPath, string rootFilePath, string scoreXml)
    {
        string containerXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <container>
              <rootfiles>
                <rootfile full-path="{rootFilePath}" media-type="application/vnd.recordare.musicxml+xml"/>
              </rootfiles>
            </container>
            """;

        using var zip = ZipFile.Open(mxlPath, ZipArchiveMode.Create);
        ZipArchiveEntry containerEntry = zip.CreateEntry("META-INF/container.xml");
        using (var cw = new StreamWriter(containerEntry.Open(), Encoding.UTF8))
        {
            cw.Write(containerXml);
        }

        string normalizedEntry = rootFilePath.Replace('\\', '/').TrimStart('/');
        if (!normalizedEntry.Contains("..", StringComparison.Ordinal))
        {
            ZipArchiveEntry scoreEntry = zip.CreateEntry(normalizedEntry);
            using var sw = new StreamWriter(scoreEntry.Open(), Encoding.UTF8);
            sw.Write(scoreXml);
        }
    }
}
