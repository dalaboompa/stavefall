using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Stavefall.Core.Engine;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests.Properties;

/// <summary>
/// Post-fix property tests for every Core formal-invariant counterexample (<c>CE-01..CE-21</c>)
/// discovered in the v1.3.0 audit (Goal #5). Each test falsifies with a minimal shrunken witness
/// on unpatched v1.2.0 / <c>2a26153</c> and turns 100% green once the Core fixes land.
/// </summary>
[Trait("Category", "InvariantCounterexample")]
public sealed class CounterexampleInvariantTests : IDisposable
{
    private readonly string _scratchRoot;

    public CounterexampleInvariantTests()
    {
        _scratchRoot = Path.Combine(
            AppContext.BaseDirectory,
            "test_scratch_core_ce",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_scratchRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_scratchRoot))
        {
            try
            {
                Directory.Delete(_scratchRoot, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void CE_01_MusicXml_UnclosedTie_DoesNotMergeNonAdjacentNotesAcrossRests()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 3),
            Gen.OneOf("C", "D", "E", "G"),
            (restBeatsBar2, step) =>
            {
                string xml = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <score-partwise version="3.1">
                      <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
                      <part id="P1">
                        <measure number="1">
                          <attributes><divisions>1</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>
                          <note><pitch><step>{step}</step><octave>4</octave></pitch><duration>1</duration><tie type="start"/></note>
                          <note><rest/><duration>3</duration></note>
                        </measure>
                        <measure number="2">
                          <note><rest/><duration>{restBeatsBar2}</duration></note>
                          <note><pitch><step>{step}</step><octave>4</octave></pitch><duration>1</duration><tie type="stop"/></note>
                        </measure>
                      </part>
                    </score-partwise>
                    """;

                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = new MusicXmlImporter().ImportStream(ms, "ce01.musicxml");
                Assert.True(res.IsSuccess);
                Assert.Equal(2, res.Song!.Notes.Count);
                Assert.Equal(480L, res.Song.Notes[0].DurationTicks);
            },
            trials: 40,
            label: "CE-01 MusicXML unclosed-tie adjacency");
    }

    [Fact]
    public void CE_02_MusicXml_MoreThan15Tracks_NeverAssignsMelodicNotesToDrumChannel9()
    {
        PropertyTest.ForAll(
            Gen.Int(25, 42),
            partCount =>
            {
                string xml = StavefallGenerators.BuildPartwiseMusicXml(partCount);
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = new MusicXmlImporter().ImportStream(ms, "ce02.musicxml");
                Assert.True(res.IsSuccess);

                SongModel song = res.Song!;
                Assert.All(song.Notes, static n => Assert.NotEqual(9, n.Channel));
                HandSplitResult split = HandSplitter.Split(song);
                Assert.All(split.NoteHands, static h => Assert.NotEqual(HandAssignment.Ignored, h));
            },
            trials: 20,
            label: "CE-02 MusicXML channel-9 collision");
    }

    [Fact]
    public void CE_03_MusicXml_ExtremeForwardDuration_DoesNotOverflowTicksOrCollapseDurations()
    {
        PropertyTest.ForAll(
            Gen.OneOf("1e19", "1e18", "9e17"),
            extremeDur =>
            {
                string xml = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <score-partwise version="3.1">
                      <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
                      <part id="P1">
                        <measure number="1">
                          <attributes><divisions>1</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>
                          <forward><duration>{extremeDur}</duration></forward>
                          <note><pitch><step>C</step><octave>4</octave></pitch><duration>1</duration></note>
                          <note><pitch><step>D</step><octave>4</octave></pitch><duration>1</duration></note>
                        </measure>
                      </part>
                    </score-partwise>
                    """;

                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = new MusicXmlImporter().ImportStream(ms, "ce03.musicxml");
                if (res.IsSuccess && res.Song is not null)
                {
                    // If accepted, ticks must remain strictly non-overflowed and positive durations preserved.
                    Assert.All(res.Song.Notes, static n =>
                    {
                        Assert.InRange(n.StartTick, 0L, long.MaxValue / 2);
                        Assert.True(n.DurationTicks > 0, $"Note duration collapsed to {n.DurationTicks}");
                        Assert.True(n.EndTick > n.StartTick);
                    });
                    Assert.All(res.Song.Bars, static b => Assert.InRange(b.LengthTicks, 1L, 480L * 4096L));
                }
            },
            trials: 12,
            label: "CE-03 MusicXML QuartersToTicks overflow");
    }

    [Fact]
    public void CE_04_MusicXml_DualSameClefGrandStaff_PreservesStaff2AsLeftHand()
    {
        PropertyTest.ForAll(
            Gen.OneOf(("G", 2), ("F", 4)),
            clef =>
            {
                string xml = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <score-partwise version="3.1">
                      <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
                      <part id="P1">
                        <measure number="1">
                          <attributes>
                            <divisions>1</divisions><staves>2</staves>
                            <clef number="1"><sign>{clef.Item1}</sign><line>{clef.Item2}</line></clef>
                            <clef number="2"><sign>{clef.Item1}</sign><line>{clef.Item2}</line></clef>
                          </attributes>
                          <note><pitch><step>C</step><octave>5</octave></pitch><duration>4</duration><staff>1</staff></note>
                          <backup><duration>4</duration></backup>
                          <note><pitch><step>C</step><octave>4</octave></pitch><duration>4</duration><staff>2</staff></note>
                        </measure>
                      </part>
                    </score-partwise>
                    """;

                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = new MusicXmlImporter().ImportStream(ms, "ce04.musicxml");
                Assert.True(res.IsSuccess);
                Assert.Equal(2, res.Song!.Tracks.Count);
                Assert.Equal(HandAssignment.Right, res.Song.Tracks[0].DefaultHand);
                Assert.Equal(HandAssignment.Left, res.Song.Tracks[1].DefaultHand);
            },
            trials: 10,
            label: "CE-04 MusicXML dual same-clef grand staff");
    }

    [Fact]
    public void CE_05_MusicXml_ScoreTimewise_ImplicitPickupMeasure_HonorsPickupDuration()
    {
        PropertyTest.ForAll(
            Gen.Int(1, 3),
            pickupBeats =>
            {
                string xml = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <score-timewise version="3.1">
                      <part-list><score-part id="P1"><part-name>Piano</part-name></score-part></part-list>
                      <measure number="0" implicit="yes">
                        <part id="P1">
                          <attributes><divisions>1</divisions><time><beats>4</beats><beat-type>4</beat-type></time></attributes>
                          <note><pitch><step>G</step><octave>4</octave></pitch><duration>{pickupBeats}</duration></note>
                        </part>
                      </measure>
                    </score-timewise>
                    """;

                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = new MusicXmlImporter().ImportStream(ms, "ce05.musicxml");
                Assert.True(res.IsSuccess);
                Assert.Equal(pickupBeats * 480L, res.Song!.Bars[0].LengthTicks);
            },
            trials: 12,
            label: "CE-05 MusicXML score-timewise pickup");
    }

    [Fact]
    public void CE_06_MusicXml_EnforcesMidiImportLimitsMaxTrackCount()
    {
        PropertyTest.ForAll(
            Gen.Int(4, 16),
            maxTracks =>
            {
                string xml = StavefallGenerators.BuildPartwiseMusicXml(maxTracks + 4);
                var importer = new MusicXmlImporter(new MidiImportLimits { MaxTrackCount = maxTracks });
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
                SongImportResult res = importer.ImportStream(ms, "ce06.musicxml");
                Assert.False(res.IsSuccess);
            },
            trials: 15,
            label: "CE-06 MusicXML MaxTrackCount enforcement");
    }

    [Fact]
    public void CE_07_MidiFileImporterAndHandSplitter_AgreeOnTwoTrackSkewedPitchDistribution()
    {
        PropertyTest.ForAll(
            Gen.Int(45, 55),
            Gen.Int(90, 108),
            (lowPitch, highPitch) =>
            {
                // Track 0 has 3 low notes + 2 high notes (median=lowPitch < 60, mean > 60).
                // Track 1 has 5 middle-C notes (median=60, mean=60).
                // Importer default hand and HandSplitter.Split must agree!
                using var ms = new MemoryStream();
                ms.Write("MThd"u8);
                ms.Write([0, 0, 0, 6, 0, 1, 0, 2, 0x01, 0xE0]);

                byte[][] trackPitches =
                [
                    [(byte)lowPitch, (byte)lowPitch, (byte)lowPitch, (byte)highPitch, (byte)highPitch],
                    [60, 60, 60, 60, 60]
                ];

                for (int t = 0; t < 2; t++)
                {
                    using var trk = new MemoryStream();
                    foreach (byte p in trackPitches[t])
                    {
                        trk.Write([0x00, (byte)(0x90 | t), p, 90, 0x3C, (byte)(0x80 | t), p, 0]);
                    }

                    trk.Write([0x00, 0xFF, 0x2F, 0x00]);
                    byte[] tb = trk.ToArray();
                    ms.Write("MTrk"u8);
                    ms.Write([(byte)(tb.Length >> 24), (byte)(tb.Length >> 16), (byte)(tb.Length >> 8), (byte)tb.Length]);
                    ms.Write(tb);
                }

                SongImportResult res = new MidiFileImporter().Import(new MemoryStream(ms.ToArray()), "ce07.mid");
                Assert.True(res.IsSuccess);
                SongModel song = res.Song!;
                HandSplitResult split = HandSplitter.Split(song);

                Assert.Equal(split.TrackHands[0], song.Tracks[0].DefaultHand);
                Assert.Equal(split.TrackHands[1], song.Tracks[1].DefaultHand);
            },
            trials: 40,
            label: "CE-07 MidiFileImporter vs HandSplitter agreement");
    }

    [Fact]
    public void CE_08a_SheetMusicQuantizer_SameSlotUnison_PreservesLongestDurationAndBarlineTie()
    {
        PropertyTest.ForAll(
            Gen.Int(60, 84),
            Gen.Int(10, 40),
            (pitch, shortDur) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce08a",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, pitch, 80, 0, shortDur, 0.0, shortDur, HandAssignment.Right),
                        new SongNote(1, 0, 0, pitch, 80, shortDur, 2400, shortDur, 2500.0, HandAssignment.Right)
                    ]);
                QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
                Assert.True(score.Measures[0].TrebleEvents[0].IsTiedToNext);
                Assert.False(score.Measures[1].TrebleEvents[0].IsWholeMeasureRest);
            },
            trials: 40,
            label: "CE-08a Quantizer same-slot unison longest duration");
    }

    [Fact]
    public void CE_08b_SheetMusicQuantizer_CapsPathologicalMeasureSlotsSafely()
    {
        PropertyTest.ForAll(
            Gen.Long(1_000_000L, 1_000_000_000L),
            hugeBarTicks =>
            {
                var song = new SongModel(
                    "ce08b",
                    "CE08b",
                    "ce08b.mid",
                    0,
                    480,
                    2000.0,
                    hugeBarTicks,
                    0,
                    [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
                    [new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    [new BarMarker(1, 0, hugeBarTicks, 0.0, 2000.0, 4, 4)]);

                QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
                Assert.True(score.Measures[0].SlotsPerMeasure <= 2048, $"Uncapped SlotsPerMeasure={score.Measures[0].SlotsPerMeasure}");
                Assert.True(score.Measures[0].TrebleEvents.Count <= 256, $"Rest explosion: {score.Measures[0].TrebleEvents.Count} events in 1 bar");
            },
            trials: 12,
            label: "CE-08b Quantizer pathological measure slot cap");
    }

    [Fact]
    public void CE_09_AutoFingerer_AnchoredChordMember_NeverCollidesWithSiblingFinger()
    {
        PropertyTest.ForAll(
            Gen.Int(55, 76),
            Gen.Int(2, 7),
            Gen.OneOf((byte)1, (byte)2, (byte)3, (byte)4, (byte)5),
            (basePitch, interval, anchoredFinger) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce09",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, basePitch, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, basePitch + interval, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)
                    ],
                    noteFingerings: new Dictionary<int, byte> { [1] = anchoredFinger });

                AutoFingeringResult res = PianoPlayerAutoFingerer.Generate(
                    song,
                    new AutoFingeringOptions { ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors });

                Assert.Equal(anchoredFinger, res.Fingerings[1]);
                Assert.NotEqual(res.Fingerings[0], res.Fingerings[1]);
            },
            trials: 60,
            label: "CE-09 Anchored chord sibling collision");
    }

    [Fact]
    public void CE_10_AutoFingerer_UnisonAnchor_NotDiscardedByLongerUnanchoredUnison()
    {
        PropertyTest.ForAll(
            Gen.Int(55, 84),
            Gen.OneOf((byte)2, (byte)3, (byte)4, (byte)5),
            (pitch, anchor) =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce10",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, pitch, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, pitch, 80, 0, 240, 0.0, 250.0, HandAssignment.Right)
                    ],
                    noteFingerings: new Dictionary<int, byte> { [1] = anchor });

                AutoFingeringResult res = PianoPlayerAutoFingerer.Generate(
                    song,
                    new AutoFingeringOptions { ExistingPolicy = ExistingFingeringPolicy.KeepAsAnchors });

                Assert.Equal(anchor, res.Fingerings[1]);
                Assert.Equal(anchor, res.Fingerings[0]);
                Assert.True(res.AnchoredNoteCount >= 1);
            },
            trials: 50,
            label: "CE-10 Unison anchor priority");
    }

    [Fact]
    public void CE_11_AutoFingerer_ProgressMatchesAnnotated_ReplaceAllClearsIgnored_AndBarNumberSafe()
    {
        // (a) Progress TotalNotes >= AnnotatedNoteCount & (b) ReplaceAll clears stale fingerings on Ignored notes.
        SongModel dupSong = StavefallGenerators.BuildSongFromNotes(
            "ce11a",
            480,
            1,
            [
                new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(2, 0, 9, 36, 80, 0, 480, 0.0, 500.0, HandAssignment.Ignored)
            ],
            noteFingerings: new Dictionary<int, byte> { [2] = 5 });

        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right, HandAssignment.Ignored];
        int reportedTotal = 0;
        var progress = new SyncProgress<AutoFingeringProgress>(p => reportedTotal = p.TotalNotes);
        AutoFingeringResult res = PianoPlayerAutoFingerer.Generate(
            dupSong,
            hands,
            new AutoFingeringOptions { ExistingPolicy = ExistingFingeringPolicy.ReplaceAll },
            progress);

        Assert.True(res.AnnotatedNoteCount <= reportedTotal, $"AnnotatedNoteCount ({res.AnnotatedNoteCount}) > progress.TotalNotes ({reportedTotal})");
        Assert.False(res.Fingerings.ContainsKey(2), "ReplaceAll left stale fingering on Ignored note.");

        // (c) Empty-Bars huge StartTick must never overflow CurrentBarNumber to negative int.
        var hugeNoBars = new SongModel(
            "ce11b",
            "NoBars",
            "nb.mid",
            0,
            480,
            1000.0,
            1000L,
            0,
            [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
            [new SongNote(0, 0, 0, 60, 80, 5_000_000_000_000L, 480, 0.0, 500.0, HandAssignment.Right)],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            []);
        int reportedBar = 0;
        _ = PianoPlayerAutoFingerer.Generate(hugeNoBars, new AutoFingeringOptions(), new SyncProgress<AutoFingeringProgress>(p => reportedBar = p.CurrentBarNumber));
        Assert.True(reportedBar >= 1, $"Bar number overflowed to {reportedBar}");
    }

    [Fact]
    public void CE_12_NoteGrader_LatePressAbsorption_CoversChordCompanionsPastSearchStartIndex()
    {
        PropertyTest.ForAll(
            Gen.Int(160, 290),
            Gen.Int(60, 76),
            (lateMs, rootPitch) =>
            {
                int compPitch = rootPitch + 4;
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce12",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, rootPitch, 80, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, compPitch, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)
                    ]);
                var grader = new NoteGrader(new GradingWindows(50, 100, 150, 0.0));
                grader.Reset(2, 1);
                HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
                int searchIdx = 0;

                // Note 0 stays Pending (searchIdx == 0); slightly-late press on Note 1 must be absorbed, NOT counted as WrongNote!
                _ = grader.ProcessNoteOn(song, hands, PracticeHand.Right, compPitch, lateMs, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _);
                Assert.Equal(0, grader.WrongNoteCount);
            },
            trials: 50,
            label: "CE-12 Chord companion late-press absorption");
    }

    [Fact]
    public void CE_13_NoteGrader_StartChordNoLatency_DoesNotEarlyBreakPastLaterPerfectHit()
    {
        PropertyTest.ForAll(
            Gen.Int(-300, -180),
            latencyMs =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce13",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, 60, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, 64, 80, 48, 240, 50.0, 250.0, HandAssignment.Right)
                    ]);
                var grader = new NoteGrader(new GradingWindows(50, 100, 150, latencyMs));
                grader.Reset(2, 1);
                grader.SetStartChordNoLatencyEndMs(0.0);
                HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
                int searchIdx = 0;

                // Input time puts Note 1 (50ms) dead-center Perfect (adjusted = 50ms -> delta=0),
                // while Note 0 (0ms, no-latency) has delta = inputTime < -150ms.
                double inputTimeMs = 50.0 + latencyMs;
                bool hit = grader.ProcessNoteOn(song, hands, PracticeHand.Right, 64, inputTimeMs, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out int matched, out NoteGrade grade);
                Assert.True(hit);
                Assert.Equal(1, matched);
                Assert.Equal(NoteGrade.Perfect, grade);
            },
            trials: 40,
            label: "CE-13 StartChordNoLatency early-break");
    }

    [Fact]
    public void CE_14_NoteGrader_RewindFrom_PreservesWrongNoteCountAndComboPast65536WrongNotes()
    {
        SongModel song = StavefallGenerators.BuildSongFromNotes(
            "ce14",
            480,
            1,
            [
                new SongNote(0, 0, 0, 60, 80, 0, 240, 0.0, 250.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 80, 480, 240, 500.0, 250.0, HandAssignment.Right)
            ]);
        var grader = new NoteGrader(new GradingWindows(50, 100, 150, 0.0));
        grader.Reset(2, 2);
        HandAssignment[] hands = [HandAssignment.Right, HandAssignment.Right];
        int searchIdx = 0;

        for (int i = 0; i < 65_536; i++)
        {
            grader.ProcessNoteOn(song, hands, PracticeHand.Right, 70, 10.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _);
        }

        grader.ProcessNoteOn(song, hands, PracticeHand.Right, 60, 20.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _);
        grader.ProcessNoteOn(song, hands, PracticeHand.Right, 70, 40.0, 0.0, 1.0, false, 0, 0, 1, ref searchIdx, out _, out _);
        Assert.Equal(0, grader.Combo);

        grader.RewindFrom(1, 500.0, song);
        Assert.Equal(0, grader.Combo);

        grader.RewindFrom(0, 0.0, song);
        Assert.Equal(0, grader.WrongNoteCount);
    }

    [Fact]
    public void CE_15_MetronomeScheduler_CountIn_Uses120BpmBeforeDelayedFirstTempoChange()
    {
        PropertyTest.ForAll(
            Gen.Int(200, 300),
            delayedBpm =>
            {
                long usPerQ = (long)Math.Round(60_000_000.0 / delayedBpm);
                var song = new SongModel(
                    "ce15",
                    "TempoDelay",
                    "t.mid",
                    0,
                    480,
                    4000.0,
                    3840L,
                    0,
                    [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
                    [new SongNote(0, 0, 0, 60, 80, 0, 480, 0.0, 500.0, HandAssignment.Right)],
                    [new TempoChange(1920, 2000.0, usPerQ, delayedBpm)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

                var clock = new FakePracticeClock();
                using var engine = new PracticeEngine(clock, new MidiInputQueue());
                engine.LoadSong(song);
                engine.SetCountInEnabled(true);
                engine.SetMode(PracticeMode.Listen);
                engine.Play();

                // Bar 1 is 120 BPM (2000ms), so at 1300ms engine must STILL be CountingIn (not already Playing at 200..300 BPM!).
                clock.AdvanceMs(1300.0);
                engine.Update(clock.NowTicks);
                Assert.Equal(PracticeState.CountingIn, engine.Snapshot.State);
            },
            trials: 30,
            label: "CE-15 Metronome count-in 120 BPM prefix");
    }

    [Fact]
    public void CE_16_SpeedTrainer_EvaluatePass_ClampsCurrentTempoPercentToValidRange()
    {
        PropertyTest.ForAll(
            Gen.OneOf(-100, -50, 0, 10, 200, 999),
            badTempo =>
            {
                var st = new SpeedTrainer();
                st.Configure(enabled: true, thresholdPercent: 90.0, startTempoPercent: 60);
                _ = st.EvaluatePass(100.0, 10, currentTempoPercent: badTempo, out int nextTempo);
                Assert.InRange(nextTempo, SpeedTrainer.MinTempoPercent, SpeedTrainer.MaxTempoPercent);
                Assert.InRange(st.CurrentTempoPercent, SpeedTrainer.MinTempoPercent, SpeedTrainer.MaxTempoPercent);
            },
            trials: 30,
            label: "CE-16 SpeedTrainer tempo clamping");
    }

    [Fact]
    public void CE_17_PracticeEngine_SubscriberCallingStopOnLoopWrap_HaltsPostStopNoteDispatch()
    {
        PropertyTest.ForAll(
            Gen.Int(10, 200),
            overshootMs =>
            {
                SongModel song = StavefallGenerators.BuildSongFromNotes(
                    "ce17",
                    480,
                    1,
                    [
                        new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                        new SongNote(1, 0, 0, 64, 90, 480, 480, 500.0, 500.0, HandAssignment.Right)
                    ]);
                var clock = new FakePracticeClock();
                var output = new FakeMidiOutput();
                using var engine = new PracticeEngine(clock, new MidiInputQueue(), output);
                engine.LoadSong(song);
                engine.SetMode(PracticeMode.Listen);
                engine.SetLoopBars(1, 1);

                int eventsAtStop = -1;
                engine.LoopPassCompleted += _ =>
                {
                    engine.Stop();
                    eventsAtStop = output.SentMessages.Count;
                };

                engine.Play();
                clock.AdvanceMs(2000.0 + overshootMs);
                engine.Update(clock.NowTicks);

                Assert.Equal(PracticeState.Stopped, engine.Snapshot.State);
                Assert.True(eventsAtStop >= 0);
                Assert.Empty(output.SentMessages.Skip(eventsAtStop));
            },
            trials: 30,
            label: "CE-17 Post-Stop loop-wrap dispatch");
    }

    [Fact]
    public void CE_18_StavefallJsonContext_ReadEnum_RejectsWhitespacePaddedIntegerStrings()
    {
        PropertyTest.ForAll(
            Gen.OneOf(" 1 ", "\t1", " 0", "2 "),
            paddedNum =>
            {
                string json = $"{{\"outputMode\":\"{paddedNum}\"}}";
                Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, StavefallJsonContext.Default.AppSettings));
            },
            trials: 20,
            label: "CE-18 Enum whitespace-integer bypass");
    }

    [Fact]
    public void CE_19_LibraryService_UpdateHandPreferences_ValidatesOverridesWithoutSelfCorruptingIndex()
    {
        string sampleMid = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "c_major_scale.mid");
        PropertyTest.ForAll(
            Gen.OneOf(-5, -1, 100),
            badTrackKey =>
            {
                string dir = Path.Combine(_scratchRoot, "ce19_" + Guid.NewGuid().ToString("N"));
                var svc = new LibraryService(dir);
                SongImportResult imp = svc.ImportFile(sampleMid);
                Assert.True(imp.IsSuccess);
                string id = imp.Song!.Id;

                _ = svc.UpdateHandPreferences(id, new Dictionary<int, HandAssignment> { [badTrackKey] = HandAssignment.Right }, null);
                svc.InvalidateCache();

                // Cold reload must NEVER quarantine the index or lose the imported song!
                IReadOnlyList<LibraryEntry> reloaded = svc.GetAll();
                Assert.Single(reloaded);
                Assert.Equal(id, reloaded[0].Id);
                Assert.Empty(Directory.GetFiles(dir, "*.corrupt.*.bak"));
            },
            trials: 12,
            label: "CE-19 LibraryService UpdateHandPreferences validation");
    }

    [Fact]
    public void CE_20a_DataExport_RestoreDataBackup_RejectsDisallowedExtensionsAndRemovesOrphans()
    {
        string dir = Path.Combine(_scratchRoot, "ce20a_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(dir, "data");
        string libDir = Path.Combine(dataDir, "Library");
        string fingDir = Path.Combine(libDir, "Fingerings");
        Directory.CreateDirectory(fingDir);
        File.WriteAllText(Path.Combine(libDir, "orphan.mid"), "old");
        File.WriteAllText(Path.Combine(fingDir, "stale.fingerings.json"), "{\"0\":5}");

        // 1. Disallowed executable inside Library/ must be rejected.
        string evilZip = Path.Combine(dir, "evil.zip");
        using (ZipArchive z = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("settings.json").Open()))
            {
                sw.Write("{}");
            }

            using (var sw = new StreamWriter(z.CreateEntry("Library/payload.exe").Open()))
            {
                sw.Write("MZ");
            }
        }

        Assert.Throws<InvalidDataException>(() => DataExport.RestoreDataBackup(evilZip, dataDir, overwriteExisting: true));
        Assert.False(File.Exists(Path.Combine(libDir, "payload.exe")));

        // 2. Clean backup restore with overwriteExisting=true must clean up pre-existing orphans & stale sidecars.
        string cleanZip = Path.Combine(dir, "clean.zip");
        using (ZipArchive z = ZipFile.Open(cleanZip, ZipArchiveMode.Create))
        {
            using (var sw = new StreamWriter(z.CreateEntry("settings.json").Open()))
            {
                sw.Write(JsonSerializer.Serialize(new AppSettings { SplitPoint = 48 }, StavefallJsonContext.Default.AppSettings));
            }

            using (var sw = new StreamWriter(z.CreateEntry("Library/library.json").Open()))
            {
                sw.Write("[]");
            }
        }

        _ = DataExport.RestoreDataBackup(cleanZip, dataDir, overwriteExisting: true);
        Assert.False(File.Exists(Path.Combine(libDir, "orphan.mid")));
        Assert.False(File.Exists(Path.Combine(fingDir, "stale.fingerings.json")));
    }

    [Fact]
    public void CE_20b_DataExport_WriteHistoryCsv_NeutralizesLeadingNewlineFormulaInjection()
    {
        PropertyTest.ForAll(
            Gen.OneOf("\n=CMD('calc')", "\n+1+1", "\n@SUM(A1:A2)"),
            title =>
            {
                using var sw = new StringWriter();
                var run = new PracticeRunResult(
                    "r1",
                    "s1",
                    title,
                    DateTime.UtcNow,
                    PracticeMode.PlayAlong,
                    PracticeHand.Both,
                    false,
                    null,
                    null,
                    100,
                    100.0,
                    1,
                    1,
                    0,
                    0,
                    0,
                    0,
                    1,
                    new Dictionary<int, int>());
                DataExport.WriteHistoryCsv(sw, [run]);
                string csv = sw.ToString();
                Assert.DoesNotContain("\"\n", csv, StringComparison.Ordinal);
            },
            trials: 12,
            label: "CE-20b CSV leading LF formula neutralization");
    }

    [Fact]
    public void CE_21_StoragePathCoordinator_CrossCoordinatorReentrantFlush_DoesNotDeadlock()
    {
        string dir = Path.Combine(_scratchRoot, "ce21_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        StoragePathCoordinator coordA = StoragePathCoordinator.ForPath(Path.Combine(dir, "a.json"));
        StoragePathCoordinator coordB = StoragePathCoordinator.ForPath(Path.Combine(dir, "b.json"));

        bool innerFlushSucceeded = false;
        using var done = new ManualResetEventSlim(false);

        coordA.EnqueueFireAndForget(() =>
        {
            coordB.EnqueueFireAndForget(() =>
            {
                innerFlushSucceeded = coordA.Flush(TimeSpan.FromMilliseconds(400));
                done.Set();
            });
            done.Wait(TimeSpan.FromSeconds(2));
        });

        Assert.True(coordA.Flush(TimeSpan.FromSeconds(3)));
        Assert.True(innerFlushSucceeded, "Cross-coordinator re-entrant Flush deadlocked (ActiveCoordinatorNode.Parent severed).");
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
