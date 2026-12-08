using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Storage;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class SheetMusicLayoutAndOverlapTests
{
    private const string RhColorHex = "#2563EB";
    private const string LhColorHex = "#16A34A";

    [Theory]
    [InlineData(false, 1.0f)]
    [InlineData(true, 1.0f)]
    [InlineData(false, 1.25f)]
    [InlineData(true, 1.5f)]
    public void LeftGrandStaffBrace_DoesNotClipAtLeftEdge_AcrossThemesAndDpiScales(bool isDarkTheme, float dpiScale)
    {
        SongModel song = CreateGrandStaffSong(
            id: "brace-clip-check",
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 1, 1, 48, 90, 0, 480, 0.0, 500.0, HandAssignment.Left)
            ],
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            durationMs: 2000.0);

        const int logicalW = 800;
        const int logicalH = 320;
        int pixelW = (int)MathF.Ceiling(logicalW * dpiScale);
        int pixelH = (int)MathF.Ceiling(logicalH * dpiScale);

        using var sheet = new SheetMusicRenderer
        {
            IsDarkTheme = isDarkTheme,
            ShowNoteNames = true
        };
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));

        using var surface = SKSurface.Create(new SKImageInfo(pixelW, pixelH, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface!.Canvas;
        canvas.Scale(dpiScale, dpiScale);
        sheet.DrawFrame(canvas, logicalW, logicalH);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();
        SKColor bg = isDarkTheme ? new SKColor(0x1F, 0x1F, 0x1F) : new SKColor(0xFF, 0xFF, 0xFF);
        Assert.Equal(bg, pix.GetPixelColor(0, 0));

        // Leftmost columns x = 0..1 (< 2 * dpiScale) must never contain clipped brace ink.
        int guardCols = Math.Max(2, (int)MathF.Floor(2.0f * dpiScale));
        for (int x = 0; x < guardCols; x++)
        {
            for (int y = 0; y < pixelH; y++)
            {
                SKColor c = pix.GetPixelColor(x, y);
                Assert.True(
                    ColorDistance(c, bg) <= 4,
                    $"Found clipped left-edge pixel at (x={x}, y={y}) for dpi={dpiScale}, dark={isDarkTheme}: #{((uint)c):X8} vs bg #{((uint)bg):X8}.");
            }
        }

        // Verify the brace itself is drawn cleanly inside x in [2*dpi, 18*dpi] across upper, middle, and lower grand staff.
        float s = 9.5f;
        float trebleTopY = (logicalH - 15.5f * s) * 0.5f;
        float bassBottomY = trebleTopY + 15.5f * s;
        int xMin = (int)MathF.Floor(2.0f * dpiScale);
        int xMax = (int)MathF.Ceiling(18.0f * dpiScale);
        int upperYMin = (int)MathF.Floor((trebleTopY + 0.5f * s) * dpiScale);
        int upperYMax = (int)MathF.Ceiling((trebleTopY + 4.0f * s) * dpiScale);
        int midYMin = (int)MathF.Floor((trebleTopY + 6.0f * s) * dpiScale);
        int midYMax = (int)MathF.Ceiling((trebleTopY + 9.5f * s) * dpiScale);
        int lowerYMin = (int)MathF.Floor((bassBottomY - 4.0f * s) * dpiScale);
        int lowerYMax = (int)MathF.Ceiling((bassBottomY - 0.5f * s) * dpiScale);

        Assert.True(CountNonBgPixels(pix, bg, xMin, xMax, upperYMin, upperYMax) > 6, "Expected brace ink in upper grand staff.");
        Assert.True(CountNonBgPixels(pix, bg, xMin, xMax, midYMin, midYMax) > 6, "Expected brace belly ink in mid grand staff.");
        Assert.True(CountNonBgPixels(pix, bg, xMin, xMax, lowerYMin, lowerYMax) > 6, "Expected brace ink in lower grand staff.");
    }

    [Theory]
    [InlineData(60, 62, HandAssignment.Right)] // Treble stem-up harmonic 2nd: C4 + D4
    [InlineData(72, 74, HandAssignment.Right)] // Treble stem-down harmonic 2nd: C5 + D5
    [InlineData(42, 44, HandAssignment.Left)]  // Bass accidental harmonic 2nd: F#2 + G#2
    public void HarmonicSecond_NoteNameLabels_DoNotOverlapNoteheadsOrSiblingLabels(
        int pitchA,
        int pitchB,
        HandAssignment hand)
    {
        SongModel chordSong = CreateSingleStaffSong(
            id: $"harmonic-2nd-{pitchA}-{pitchB}",
            hand: hand,
            notes:
            [
                new SongNote(0, 0, 0, pitchA, 90, 0, 480, 0.0, 500.0, hand),
                new SongNote(1, 0, 0, pitchB, 90, 0, 480, 0.0, 500.0, hand)
            ]);
        SongModel singleASong = CreateSingleStaffSong(
            id: $"single-{pitchA}",
            hand: hand,
            notes: [new SongNote(0, 0, 0, pitchA, 90, 0, 480, 0.0, 500.0, hand)]);
        SongModel singleBSong = CreateSingleStaffSong(
            id: $"single-{pitchB}",
            hand: hand,
            notes: [new SongNote(0, 0, 0, pitchB, 90, 0, 480, 0.0, 500.0, hand)]);

        const int w = 800;
        const int h = 320;
        (int singleAMinX, int singleAMaxX, _, _) = MeasureDiffBoundingBox(singleASong, w, h, searchMinX: 60, searchMaxX: 300);
        (int singleBMinX, int singleBMaxX, _, _) = MeasureDiffBoundingBox(singleBSong, w, h, searchMinX: 60, searchMaxX: 300);
        int singleWidthA = singleAMaxX - singleAMinX + 1;
        int singleWidthB = singleBMaxX - singleBMinX + 1;
        Assert.True(singleWidthA >= 6 && singleWidthB >= 6);

        using var withoutNames = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = false,
            RightHandHexColor = RhColorHex,
            LeftHandHexColor = LhColorHex
        };
        using var withNames = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            RightHandHexColor = RhColorHex,
            LeftHandHexColor = LhColorHex
        };

        QuantizedScore score = SheetMusicQuantizer.Quantize(chordSong, QuantizationGrid.Sixteenth);
        withoutNames.NotifyScoreChanged(score);
        withNames.NotifyScoreChanged(score);

        using var surfWithout = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWith = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfWithout);
        Assert.NotNull(surfWith);

        withoutNames.DrawFrame(surfWithout!.Canvas, w, h);
        withNames.DrawFrame(surfWith!.Canvas, w, h);

        using SKImage imgWithout = surfWithout.Snapshot();
        using SKImage imgWith = surfWith.Snapshot();
        using SKPixmap pixWithout = imgWithout.PeekPixels();
        using SKPixmap pixWith = imgWith.PeekPixels();

        // Locate noteheads (including the displaced right notehead) via hand-colored pixels in pixWithout.
        int noteheadMaxX = int.MinValue;
        for (int y = 40; y < h - 20; y++)
        {
            for (int x = 60; x < 240; x++)
            {
                if (IsHandColored(pixWithout.GetPixelColor(x, y)))
                {
                    noteheadMaxX = Math.Max(noteheadMaxX, x);
                }
            }
        }
        Assert.True(noteheadMaxX > 60, "Expected notehead pixels in beat 1.");

        // Isolate note-name label pixels via pixWith != pixWithout.
        (int labelMinX, int labelMaxX, _, _, int labelDiffCount) = FindDiffBounds(pixWithout, pixWith, 60, 320, 40, h - 20);
        Assert.True(labelDiffCount > 20, $"Expected note-name label pixels, found {labelDiffCount}.");

        // 1. Neither label may overlap the displaced right notehead.
        Assert.True(
            labelMinX > noteheadMaxX,
            $"Harmonic-second label (minX={labelMinX}) overlapped notehead right edge (noteheadMaxX={noteheadMaxX}) for MIDI {pitchA}/{pitchB}.");

        // 2. Sibling labels must be staggered horizontally so their combined span is >= sum of single label widths.
        int chordLabelSpan = labelMaxX - labelMinX + 1;
        Assert.True(
            chordLabelSpan >= singleWidthA + singleWidthB,
            $"Harmonic-second sibling labels overlapped horizontally: combined span {chordLabelSpan}px < {singleWidthA}px + {singleWidthB}px.");
    }

    [Fact]
    public void DenseSixteenthAndThirtySecondMeasures_NoteLabelsDoNotOverlapAdjacentNotesOrBarline()
    {
        // Measure 1: 6 consecutive 16ths in 3/8 (like Fur Elise), Measure 2: 8 consecutive 32nds in 3/8, Measure 3: trailing bar.
        const int sixteenthTicks = 120; // 480 PPQN: quarter=480, eighth=240, sixteenth=120, 32nd=60
        const int thirtySecondTicks = 60;
        var notes = new List<SongNote>();
        int idx = 0;

        // Bar 1 (3/8 = 720 ticks = 750ms): 6 sixteenth notes
        int[] bar1Pitches = [76, 75, 76, 75, 76, 71]; // E5, D#5, E5, D#5, E5, B4
        for (int i = 0; i < bar1Pitches.Length; i++)
        {
            long tick = i * sixteenthTicks;
            double ms = tick * 500.0 / 480.0;
            notes.Add(new SongNote(idx++, 0, 0, bar1Pitches[i], 90, tick, sixteenthTicks, ms, 125.0, HandAssignment.Right));
        }

        // Bar 2 (3/8 = 720 ticks): 8 thirty-second notes starting at beat 1 (tick 720)
        int[] bar2Pitches = [60, 62, 64, 65, 67, 69, 71, 72];
        for (int i = 0; i < bar2Pitches.Length; i++)
        {
            long tick = 720 + i * thirtySecondTicks;
            double ms = tick * 500.0 / 480.0;
            notes.Add(new SongNote(idx++, 0, 0, bar2Pitches[i], 90, tick, thirtySecondTicks, ms, 62.5, HandAssignment.Right));
        }

        // Bar 3: anchor whole-ish note
        notes.Add(new SongNote(idx, 0, 0, 64, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Right));

        var song = new SongModel(
            Id: "dense-16th-32nd",
            Title: "Dense Subdivisions",
            FilePath: "dense.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2250.0,
            TotalTicks: 2160,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", notes.Count, 0, 69.0, 60, 76, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 3, 8)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 720, 0.0, 750.0, 3, 8),
                new BarMarker(2, 720, 720, 750.0, 1500.0, 3, 8),
                new BarMarker(3, 1440, 720, 1500.0, 2250.0, 3, 8)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.ThirtySecond);
        using var withNames = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            RightHandHexColor = RhColorHex
        };
        withNames.NotifyScoreChanged(score);

        const int w = 2400;
        const int h = 320;
        using var surfWith = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfWith);

        withNames.DrawFrame(surfWith!.Canvas, w, h);

        using SKImage imgWith = surfWith.Snapshot();
        using SKPixmap pixWith = imgWith.PeekPixels();

        // Locate Bar 1, Bar 2, Bar 3 measure barlines in pixWith (inter-staff gap y in [145, 175], well past sticky header x > 80).
        List<int> barlinesWith = FindInterStaffBarlineColumns(pixWith, minX: 80, maxX: w - 20, yMin: 145, yMax: 175);
        Assert.True(barlinesWith.Count >= 3, $"Expected at least 3 barline columns in pixWith, found {barlinesWith.Count}.");

        (int MidiNoteNumber, float HeadX, float AccidentalX, bool NeedsSecondDisplacement)[] positions =
            withNames.GetRenderedNotePositionsForTest();
        Assert.Equal(15, positions.Length);

        // Find note 0 (E5, no accidental) screen X to map HeadX/AccidentalX accurately into pixWith.
        int firstNoteScreenX = -1;
        for (int x = 80; x < 300; x++)
        {
            if (HasHandColoredInColumn(pixWith, x, 50, 145))
            {
                firstNoteScreenX = x;
                break;
            }
        }
        Assert.True(firstNoteScreenX > 80, "Expected first notehead in Bar 1.");
        float worldToScreenOffset = firstNoteScreenX - positions[0].HeadX;

        int bar1EndX = barlinesWith[0];
        int bar2EndX = barlinesWith[1];
        int bar3EndX = barlinesWith[2];

        int bar2FirstHeadX = (int)MathF.Floor(worldToScreenOffset + positions[6].HeadX);
        Assert.True(
            bar2FirstHeadX > bar1EndX + 2,
            $"Bar 2 first note (x={bar2FirstHeadX}) overlapped Bar 1 end barline (x={bar1EndX}).");

        // Verify every note's label is rendered and finishes cleanly before the next note's accidental/head or measure barline.
        for (int i = 0; i < positions.Length; i++)
        {
            int headMinX = (int)MathF.Floor(worldToScreenOffset + positions[i].HeadX);
            int labelSearchStartX = headMinX + 13;

            int nextBarrierX;
            bool isBeforeBarline = i == 5 || i == 13 || i == 14;
            if (i == 5)
            {
                nextBarrierX = bar1EndX;
            }
            else if (i == 13)
            {
                nextBarrierX = bar2EndX;
            }
            else if (i == 14)
            {
                nextBarrierX = bar3EndX;
            }
            else
            {
                // Note 1 (D#5) is the only note with a leading sharp accidental; all others have HeadX as left edge.
                float nextLeftWorldX = i + 1 == 1 ? positions[i + 1].AccidentalX : positions[i + 1].HeadX;
                nextBarrierX = (int)MathF.Floor(worldToScreenOffset + nextLeftWorldX);
            }

            Assert.True(
                nextBarrierX > labelSearchStartX + 6,
                $"Insufficient space after note {i} (labelSearchStartX={labelSearchStartX}, nextBarrierX={nextBarrierX}).");

            int labelPixels = CountHandColoredPixels(pixWith, labelSearchStartX, nextBarrierX - 1, 50, 145);
            Assert.True(labelPixels > 5, $"Expected note-name label pixels for note {i} in [{labelSearchStartX}, {nextBarrierX - 1}].");

            if (isBeforeBarline)
            {
                Assert.False(
                    HasHandColoredInColumn(pixWith, nextBarrierX - 1, 50, 145) || HasHandColoredInColumn(pixWith, nextBarrierX, 50, 145),
                    $"Note {i} label touched or crossed barline at x={nextBarrierX}.");
            }
            else
            {
                // Ensure a clean >=1px gap column between note i's label and note i+1's accidental/notehead.
                int gapStart = Math.Max(labelSearchStartX + 6, nextBarrierX - 3);
                bool hasCleanGap = false;
                for (int gx = gapStart; gx < nextBarrierX; gx++)
                {
                    if (!HasHandColoredInColumn(pixWith, gx, 50, 145))
                    {
                        hasCleanGap = true;
                        break;
                    }
                }
                Assert.True(
                    hasCleanGap,
                    $"Note {i} label collided with note {i + 1} (no clean column in [{gapStart}, {nextBarrierX - 1}]).");
            }
        }
    }

    [Fact]
    public void Beat1ChordAccidentals_KeyAndTimeSignatures_WaitHalo_AndBarNumber_DoNotOverlap()
    {
        // Part A: Bar 1 (4/4) beat-1 bass chord with sharps [F#2 (42), G#2 (44)] + Wait-mode halo vs Bar 1 empty-measure prefix.
        SongModel bar1PrefixSong = CreateGrandStaffSong(
            id: "bar1-prefix-only",
            notes: [],
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            durationMs: 2000.0);

        SongModel bar1ChordSong = CreateGrandStaffSong(
            id: "bar1-beat1-acc",
            notes:
            [
                new SongNote(0, 1, 1, 42, 90, 0, 480, 0.0, 500.0, HandAssignment.Left), // F#2
                new SongNote(1, 1, 1, 44, 90, 0, 480, 0.0, 500.0, HandAssignment.Left), // G#2
                new SongNote(2, 1, 1, 48, 90, 480, 480, 500.0, 500.0, HandAssignment.Left)
            ],
            bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)],
            durationMs: 2000.0);

        const int w = 1000;
        const int h = 320;
        using var surfPrefix = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfChord = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWait = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfPrefix);
        Assert.NotNull(surfChord);
        Assert.NotNull(surfWait);

        using var prefixRenderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        prefixRenderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(bar1PrefixSong, QuantizationGrid.Sixteenth));
        prefixRenderer.DrawFrame(surfPrefix!.Canvas, w, h);

        using var chordRenderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        chordRenderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(bar1ChordSong, QuantizationGrid.Sixteenth));
        chordRenderer.DrawFrame(surfChord!.Canvas, w, h);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(bar1ChordSong);
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks);
        Assert.Equal(PracticeState.WaitingForChord, engine.Snapshot.State);

        using var waitRenderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true, ShowsWaitingPill = false };
        waitRenderer.SetEngine(engine);
        waitRenderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(bar1ChordSong, QuantizationGrid.Sixteenth));
        waitRenderer.DrawFrame(surfWait!.Canvas, w, h);

        using SKImage imgPrefix = surfPrefix.Snapshot();
        using SKImage imgChord = surfChord.Snapshot();
        using SKImage imgWait = surfWait.Snapshot();
        using SKPixmap pixPrefix = imgPrefix.PeekPixels();
        using SKPixmap pixChord = imgChord.PeekPixels();
        using SKPixmap pixWait = imgWait.PeekPixels();

        // Locate Bar 1's 4/4 time signature in treble staff (after sticky header x >= 55, well before centered whole-measure rest).
        SKColor bg = new(0xFF, 0xFF, 0xFF);
        (int tsMinX, int tsMaxX) = FindNeutralInkHorizontalSpan(pixPrefix, bg, startX: 55, endX: 110, yMin: 86, yMax: 124, minPixelsPerColumn: 7);
        Assert.True(tsMinX > 55 && tsMaxX >= tsMinX + 4, $"Expected 4/4 time signature ink, got [{tsMinX}, {tsMaxX}].");

        // Verify every pixel of 4/4 time signature [tsMinX, tsMaxX] across both staves is untouched by beat-1 accidentals and Wait halo.
        for (int y = 80; y <= 240; y++)
        {
            for (int x = tsMinX; x <= tsMaxX; x++)
            {
                Assert.Equal(pixPrefix.GetPixelColor(x, y), pixChord.GetPixelColor(x, y));
                Assert.Equal(pixPrefix.GetPixelColor(x, y), pixWait.GetPixelColor(x, y));
            }
        }

        // Also confirm beat-1 chord + Wait halo pixels exist and start strictly right of tsMaxX.
        (int beat1ChordMinX, _, _, _, int chordDiffs) = FindDiffBounds(pixPrefix, pixChord, tsMinX, tsMaxX + 110, 180, 290);
        (int beat1WaitMinX, _, _, _, int waitDiffs) = FindDiffBounds(pixPrefix, pixWait, tsMinX, tsMaxX + 110, 180, 290);
        Assert.True(chordDiffs > 20 && beat1ChordMinX > tsMaxX);
        Assert.True(waitDiffs > 20 && beat1WaitMinX > tsMaxX);

        // Part B: Bar 2 modulating key (3#) + time signature (3/4) + bar number "2" + high treble accidentals [G#5 (80), C#6 (85)] at beat 1.
        static SongModel BuildModulatingBar2Song(bool includeBeat1Chord)
        {
            var notes = new List<SongNote>
            {
                new(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right) // Bar 1 beat 1
            };
            if (includeBeat1Chord)
            {
                notes.Add(new SongNote(1, 0, 0, 80, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)); // G#5
                notes.Add(new SongNote(2, 0, 0, 85, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)); // C#6
                notes.Add(new SongNote(3, 0, 0, 69, 90, 2400, 480, 2500.0, 500.0, HandAssignment.Right)); // Bar 2 beat 2
            }

            return new SongModel(
                Id: includeBeat1Chord ? "bar2-mod-chord" : "bar2-mod-prefix",
                Title: "Bar 2 Modulation",
                FilePath: "bar2-mod.mid",
                MidiFormat: 1,
                Ppqn: 480,
                DurationMs: 3500.0,
                TotalTicks: 3360,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "RH", notes.Count, 0, 72.0, 60, 85, HandAssignment.Right)],
                Notes: notes,
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures:
                [
                    new TimeSignatureChange(0, 0.0, 4, 4),
                    new TimeSignatureChange(1920, 2000.0, 3, 4)
                ],
                KeySignatures:
                [
                    new KeySignatureChange(0, 0.0, 0, false),
                    new KeySignatureChange(1920, 2000.0, 3, false) // A major (3#)
                ],
                Bars:
                [
                    new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                    new BarMarker(2, 1920, 1440, 2000.0, 3500.0, 3, 4)
                ]);
        }

        using var bar2PrefixRenderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        using var bar2ChordRenderer = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        bar2PrefixRenderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(BuildModulatingBar2Song(false), QuantizationGrid.Sixteenth));
        bar2ChordRenderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(BuildModulatingBar2Song(true), QuantizationGrid.Sixteenth));

        using var surfBar2Prefix = SKSurface.Create(new SKImageInfo(1200, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfBar2Chord = SKSurface.Create(new SKImageInfo(1200, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        bar2PrefixRenderer.DrawFrame(surfBar2Prefix!.Canvas, 1200f, h);
        bar2ChordRenderer.DrawFrame(surfBar2Chord!.Canvas, 1200f, h);

        using SKImage imgBar2Prefix = surfBar2Prefix.Snapshot();
        using SKImage imgBar2Chord = surfBar2Chord.Snapshot();
        using SKPixmap pixBar2Prefix = imgBar2Prefix.PeekPixels();
        using SKPixmap pixBar2Chord = imgBar2Chord.PeekPixels();

        List<int> barlines = FindInterStaffBarlineColumns(pixBar2Prefix, minX: 80, maxX: 1180, yMin: 145, yMax: 175);
        Assert.True(barlines.Count >= 2);
        int bar2StartX = barlines[0];

        // Locate Bar 2 prefix glyphs (3# + 3/4) inside [bar2StartX + 2, bar2StartX + 95] in pixBar2Prefix (before centered whole-measure rest).
        (int modPrefixMinX, int modPrefixMaxX) = FindNeutralInkHorizontalSpan(pixBar2Prefix, bg, bar2StartX + 2, bar2StartX + 95, yMin: 86, yMax: 124, minPixelsPerColumn: 7);
        Assert.True(modPrefixMinX > bar2StartX && modPrefixMaxX > modPrefixMinX + 15);

        // Locate Bar 2 bar-number "2" above treble staff (y in [65, 83], x near bar2StartX + 2..20).
        (int barNumMinX, int barNumMaxX) = FindNeutralInkHorizontalSpan(pixBar2Prefix, bg, bar2StartX + 1, bar2StartX + 24, yMin: 65, yMax: 84, minPixelsPerColumn: 1);
        Assert.True(barNumMinX > bar2StartX && barNumMaxX >= barNumMinX);

        // Verify Bar 2 key+time signatures and bar number "2" are 100% preserved in pixBar2Chord.
        for (int y = 86; y <= 240; y++)
        {
            for (int x = modPrefixMinX; x <= modPrefixMaxX; x++)
            {
                Assert.Equal(pixBar2Prefix.GetPixelColor(x, y), pixBar2Chord.GetPixelColor(x, y));
            }
        }
        for (int y = 65; y <= 84; y++)
        {
            for (int x = barNumMinX; x <= barNumMaxX; x++)
            {
                Assert.Equal(pixBar2Prefix.GetPixelColor(x, y), pixBar2Chord.GetPixelColor(x, y));
            }
        }
    }

    [Fact]
    public void ThreePlusAccidentalChords_AssignDistinctLanesAndClearNoteheads()
    {
        // 4 tight-interval sharps in treble: C#4 (61), D#4 (63), F#4 (66), G#4 (68)
        SongModel trebleChord = CreateSingleStaffSong(
            id: "4-acc-treble",
            hand: HandAssignment.Right,
            notes:
            [
                new SongNote(0, 0, 0, 61, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 63, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 66, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(3, 0, 0, 68, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)
            ]);

        // 3 tight-interval sharps in bass: C#3 (49), D#3 (51), F#3 (54)
        SongModel bassChord = CreateSingleStaffSong(
            id: "3-acc-bass",
            hand: HandAssignment.Left,
            notes:
            [
                new SongNote(0, 0, 0, 49, 100, 0, 480, 0.0, 500.0, HandAssignment.Left),
                new SongNote(1, 0, 0, 51, 100, 0, 480, 0.0, 500.0, HandAssignment.Left),
                new SongNote(2, 0, 0, 54, 100, 0, 480, 0.0, 500.0, HandAssignment.Left)
            ]);

        foreach ((SongModel song, int expectedNotes) in new[] { (trebleChord, 4), (bassChord, 3) })
        {
            using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
            sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));

            using var surface = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            sheet.DrawFrame(surface!.Canvas, 800f, 320f);

            (int MidiNoteNumber, float HeadX, float AccidentalX, bool NeedsSecondDisplacement)[] positions =
                sheet.GetRenderedNotePositionsForTest();
            Assert.Equal(expectedNotes, positions.Length);

            float leftmostHeadX = positions.Min(p => p.HeadX);
            foreach ((int midi, _, float accX, _) in positions)
            {
                Assert.True(
                    accX <= leftmostHeadX - 4.0f,
                    $"MIDI {midi} accidental ({accX:F2}) collided with leftmost notehead ({leftmostHeadX:F2}).");
            }

            // Vertically close accidentals (< 5 diatonic steps apart) must be placed in horizontally distinct lanes (>= 9px apart).
            // All notes in C#4-D#4-F#4-G#4 span 4 diatonic steps total, so every pair is within < 5 steps.
            for (int i = 0; i < positions.Length; i++)
            {
                for (int j = i + 1; j < positions.Length; j++)
                {
                    float dx = MathF.Abs(positions[i].AccidentalX - positions[j].AccidentalX);
                    Assert.True(
                        dx >= 9.0f,
                        $"Tight-interval accidentals MIDI {positions[i].MidiNoteNumber} ({positions[i].AccidentalX:F2}) and MIDI {positions[j].MidiNoteNumber} ({positions[j].AccidentalX:F2}) collided in same lane (dx={dx:F2}).");
                }
            }
        }
    }

    [Theory]
    [InlineData(1.0f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    public void SnappedBarlines_AlignTopAndBottomWithSnappedStaffLines_AcrossDpiScales(float dpiScale)
    {
        SongModel song = CreateGrandStaffSong(
            id: "barline-snap",
            notes:
            [
                new SongNote(0, 0, 0, 60, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 62, 90, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
            ],
            bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ],
            durationMs: 4000.0);

        const int logicalW = 800;
        const int logicalH = 320;
        int pixelW = (int)MathF.Ceiling(logicalW * dpiScale);
        int pixelH = (int)MathF.Ceiling(logicalH * dpiScale);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));

        using var surface = SKSurface.Create(new SKImageInfo(pixelW, pixelH, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface!.Canvas;
        canvas.Scale(dpiScale, dpiScale);
        sheet.DrawFrame(canvas, logicalW, logicalH);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();

        int interYMin = (int)MathF.Floor(140f * dpiScale);
        int interYMax = (int)MathF.Ceiling(180f * dpiScale);
        int topBandMin = (int)MathF.Floor(70f * dpiScale);
        int topBandMax = (int)MathF.Ceiling(110f * dpiScale);
        int botBandMin = (int)MathF.Floor(210f * dpiScale);
        int botBandMax = (int)MathF.Ceiling(250f * dpiScale);

        // 1. Check sticky-header left system barline against staff lines right beside it.
        List<int> headerBars = FindInterStaffBarlineColumns(
            pix,
            minX: (int)MathF.Floor(8f * dpiScale),
            maxX: (int)MathF.Ceiling(30f * dpiScale),
            yMin: interYMin,
            yMax: interYMax);
        Assert.NotEmpty(headerBars);
        int systemBarX = headerBars[0];
        int headerStaffProbeX = systemBarX + (int)MathF.Ceiling(4f * dpiScale);

        (int headerStaffTop, int headerStaffBot) = FindStaffOuterRowsAtColumn(pix, headerStaffProbeX, topBandMin, topBandMax, botBandMin, botBandMax);
        (int systemBarTop, int systemBarBot) = FindBarlineOuterRowsAtColumn(pix, systemBarX, topBandMin, topBandMax, botBandMin, botBandMax);
        Assert.Equal(headerStaffTop, systemBarTop);
        Assert.Equal(headerStaffBot, systemBarBot);

        // 2. Check measure-end barline against staff lines immediately to its left.
        List<int> measureBars = FindInterStaffBarlineColumns(
            pix,
            minX: (int)MathF.Floor(120f * dpiScale),
            maxX: pixelW - 20,
            yMin: interYMin,
            yMax: interYMax);
        Assert.NotEmpty(measureBars);
        int barlineX = measureBars[0];
        int measureStaffProbeX = barlineX - (int)MathF.Ceiling(6f * dpiScale);

        (int staffTop, int staffBot) = FindStaffOuterRowsAtColumn(pix, measureStaffProbeX, topBandMin, topBandMax, botBandMin, botBandMax);
        (int barTop, int barBot) = FindBarlineOuterRowsAtColumn(pix, barlineX, topBandMin, topBandMax, botBandMin, botBandMax);
        Assert.Equal(staffTop, barTop);
        Assert.Equal(staffBot, barBot);
    }

    [Theory]
    [InlineData(-3, 70, "Bb4", "A#4")] // Eb major: Bb4
    [InlineData(-3, 63, "Eb4", "D#4")] // Eb major: Eb4
    [InlineData(-3, 68, "Ab4", "G#4")] // Eb major: Ab4
    public void FlatKeyNotes_RenderFlatNoteNamesInsteadOfSharps(
        sbyte keyFifths,
        int midiPitch,
        string expectedFlatName,
        string unexpectedSharpName)
    {
        Assert.Equal(expectedFlatName, SkiaRenderCache.FlatNoteNames[midiPitch]);
        Assert.Equal(unexpectedSharpName, SkiaRenderCache.NoteNames[midiPitch]);

        SongModel flatKeySong = new(
            Id: $"flat-key-{midiPitch}",
            Title: "Flat Key",
            FilePath: "flat-key.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 1, 0, midiPitch, midiPitch, midiPitch, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, midiPitch, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, keyFifths, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        // Same MIDI pitch in B major (5#) renders the sharp enharmonic name for pixel comparison.
        SongModel sharpKeySong = flatKeySong with
        {
            Id = $"sharp-key-{midiPitch}",
            KeySignatures = [new KeySignatureChange(0, 0.0, 5, false)]
        };

        const int w = 800;
        const int h = 320;
        byte[] flatMask = CaptureNormalizedLabelMask(flatKeySong, w, h, out int flatW, out int flatH);
        _ = CaptureNormalizedLabelMask(sharpKeySong, w, h, out int sharpW, out int sharpH);

        byte[] refFlatMask = CaptureReferenceTextMask(expectedFlatName, out int refFlatW, out int refFlatH);
        byte[] refSharpMask = CaptureReferenceTextMask(unexpectedSharpName, out int refSharpW, out int refSharpH);

        Assert.InRange(flatW, refFlatW - 1, refFlatW + 1);
        Assert.InRange(flatH, refFlatH - 1, refFlatH + 1);
        Assert.InRange(sharpW, refSharpW - 1, refSharpW + 1);
        Assert.InRange(sharpH, refSharpH - 1, refSharpH + 1);

        int mismatchToFlat = CountMinAlignedMaskMismatches(flatMask, flatW, flatH, refFlatMask, refFlatW, refFlatH);
        int mismatchToSharp = CountMinAlignedMaskMismatches(flatMask, flatW, flatH, refSharpMask, refSharpW, refSharpH);
        Assert.True(
            mismatchToFlat < mismatchToSharp,
            $"Expected flat-key MIDI {midiPitch} label to match '{expectedFlatName}' (diff={mismatchToFlat}) closer than '{unexpectedSharpName}' (diff={mismatchToSharp}).");
    }

    [Fact]
    public async Task ComplexScore_SteadyStateDrawFrameAllocatesZeroBytes_AndShowNoteNamesToggleRebuildsSafely()
    {
        var notes = new List<SongNote>
        {
            // Bar 1 (Eb major, 4/4): bass harmonic second + treble 4-accidental chord
            new(0, 1, 1, 41, 90, 0, 480, 0.0, 500.0, HandAssignment.Left),
            new(1, 1, 1, 43, 90, 0, 480, 0.0, 500.0, HandAssignment.Left),
            new(2, 0, 0, 61, 95, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(3, 0, 0, 63, 95, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(4, 0, 0, 66, 95, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(5, 0, 0, 68, 95, 0, 480, 0.0, 500.0, HandAssignment.Right)
        };
        int idx = 6;
        for (int i = 0; i < 8; i++)
        {
            long tick = 1920 + i * 120;
            double ms = tick * 500.0 / 480.0;
            notes.Add(new SongNote(idx++, 0, 0, 69 + (i % 4), 90, tick, 120, ms, 125.0, HandAssignment.Right));
        }

        SongModel song = new(
            Id: "complex-zero-alloc",
            Title: "Complex Zero Alloc",
            FilePath: "complex.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 12, 0, 68.0, 61, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 1, 42.0, 41, 43, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, -3, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ])
        {
            NoteFingerings = new Dictionary<int, byte> { [0] = 5, [1] = 4, [2] = 1, [3] = 2, [4] = 3, [5] = 4 }
        };

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue(), settings: new AppSettings { PlayModeStartReadiness = PlayModeStartReadiness.WaitForFirstKey });
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.Play();
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);
        using var sheet = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            RightHandHexColor = RhColorHex,
            LeftHandHexColor = LhColorHex
        };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        const int w = 1280;
        const int h = 320;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Warm up initial render + chunk recording.
        sheet.DrawFrame(surface!.Canvas, w, h);
        sheet.DrawFrame(surface.Canvas, w, h);

        long allocWithNames = MeasureSteadyDrawAlloc(sheet, surface.Canvas, w, h);
        Assert.Equal(0L, allocWithNames);

        using SKBitmap withNamesBmp = CaptureBitmap(surface);
        int rebuildsBeforeToggle = sheet.LayoutRebuildCountForTest;

        // Toggle ShowNoteNames = false -> must rebuild layout & keep DrawFrame 0L.
        sheet.ShowNoteNames = false;
        Assert.True(sheet.LayoutRebuildCountForTest > rebuildsBeforeToggle);
        sheet.DrawFrame(surface.Canvas, w, h);
        sheet.DrawFrame(surface.Canvas, w, h);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(sheet, surface.Canvas, w, h));

        using SKBitmap withoutNamesBmp = CaptureBitmap(surface);
        Assert.True(CountDifferingPixels(withNamesBmp, withoutNamesBmp) > 50);

        // Toggle ShowNoteNames = true -> rebuilds again & restores 0L steady-state DrawFrame.
        int rebuildsAfterOff = sheet.LayoutRebuildCountForTest;
        sheet.ShowNoteNames = true;
        Assert.True(sheet.LayoutRebuildCountForTest > rebuildsAfterOff);
        sheet.DrawFrame(surface.Canvas, w, h);
        sheet.DrawFrame(surface.Canvas, w, h);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(sheet, surface.Canvas, w, h));

        using SKBitmap restoredBmp = CaptureBitmap(surface);
        Assert.Equal(0, CountDifferingPixels(withNamesBmp, restoredBmp));

        // Concurrent ShowNoteNames mutation alongside DrawFrame must never throw or deadlock.
        using var cts = new CancellationTokenSource();
        Exception? renderEx = null;
        Task renderLoop = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    sheet.DrawFrame(surface.Canvas, w, h);
                }
            }
            catch (Exception ex)
            {
                renderEx = ex;
            }
        });

        try
        {
            for (int i = 0; i < 60; i++)
            {
                sheet.ShowNoteNames = (i & 1) == 0;
                await Task.Yield();
            }
        }
        finally
        {
            cts.Cancel();
            await renderLoop;
        }

        Assert.Null(renderEx);
    }

    private static long MeasureSteadyDrawAlloc(SheetMusicRenderer sheet, SKCanvas canvas, float w, float h)
    {
        sheet.DrawFrame(canvas, w, h);
        long before = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, w, h);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static (int MinX, int MaxX, int MinY, int MaxY) MeasureDiffBoundingBox(
        SongModel song,
        int w,
        int h,
        int searchMinX,
        int searchMaxX)
    {
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        using var withoutNames = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = false,
            RightHandHexColor = RhColorHex,
            LeftHandHexColor = LhColorHex
        };
        using var withNames = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            RightHandHexColor = RhColorHex,
            LeftHandHexColor = LhColorHex
        };
        withoutNames.NotifyScoreChanged(score);
        withNames.NotifyScoreChanged(score);

        using var surfWithout = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWith = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        withoutNames.DrawFrame(surfWithout!.Canvas, w, h);
        withNames.DrawFrame(surfWith!.Canvas, w, h);

        using SKImage imgWithout = surfWithout.Snapshot();
        using SKImage imgWith = surfWith.Snapshot();
        (int minX, int maxX, int minY, int maxY, _) = FindDiffBounds(imgWithout.PeekPixels(), imgWith.PeekPixels(), searchMinX, searchMaxX, 40, h - 20);
        return (minX, maxX, minY, maxY);
    }

    private static byte[] CaptureNormalizedLabelMask(SongModel song, int w, int h, out int maskW, out int maskH)
    {
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        using var withoutNames = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false, RightHandHexColor = RhColorHex };
        using var withNames = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true, RightHandHexColor = RhColorHex };
        withoutNames.NotifyScoreChanged(score);
        withNames.NotifyScoreChanged(score);

        using var surfWithout = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWith = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        withoutNames.DrawFrame(surfWithout!.Canvas, w, h);
        withNames.DrawFrame(surfWith!.Canvas, w, h);

        using SKImage imgWithout = surfWithout.Snapshot();
        using SKImage imgWith = surfWith.Snapshot();
        using SKPixmap pixWithout = imgWithout.PeekPixels();
        using SKPixmap pixWith = imgWith.PeekPixels();

        (int minX, int maxX, int minY, int maxY, int count) = FindDiffBounds(pixWithout, pixWith, 60, 320, 40, h - 20);
        Assert.True(count > 10);

        maskW = maxX - minX + 1;
        maskH = maxY - minY + 1;
        var mask = new byte[maskW * maskH];
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (pixWith.GetPixelColor(x, y) != pixWithout.GetPixelColor(x, y))
                {
                    mask[(y - minY) * maskW + (x - minX)] = 1;
                }
            }
        }
        return mask;
    }

    private static byte[] CaptureReferenceTextMask(string text, out int maskW, out int maskH)
    {
        const int w = 96;
        const int h = 32;
        using var font = new SKFont(FluentSkiaTypography.SharedUiTypeface, 10f);
        using var blob = SKTextBlob.Create(text, font);
        Assert.NotNull(blob);

        using var surf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surf);
        SKCanvas canvas = surf!.Canvas;
        canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = new SKColor(0x25, 0x63, 0xEB), IsAntialias = true };
        canvas.DrawText(blob!, 8f, 20f, paint);

        using SKImage img = surf.Snapshot();
        using SKPixmap pix = img.PeekPixels();

        int minX = int.MaxValue;
        int maxX = int.MinValue;
        int minY = int.MaxValue;
        int maxY = int.MinValue;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (pix.GetPixelColor(x, y) != SKColors.White)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        maskW = maxX - minX + 1;
        maskH = maxY - minY + 1;
        var mask = new byte[maskW * maskH];
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (pix.GetPixelColor(x, y) != SKColors.White)
                {
                    mask[(y - minY) * maskW + (x - minX)] = 1;
                }
            }
        }
        return mask;
    }

    private static int CountMinAlignedMaskMismatches(byte[] a, int aw, int ah, byte[] b, int bw, int bh)
    {
        int best = int.MaxValue;
        int maxW = Math.Max(aw, bw) + 2;
        int maxH = Math.Max(ah, bh) + 2;
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int diff = 0;
                for (int y = -1; y < maxH; y++)
                {
                    for (int x = -1; x < maxW; x++)
                    {
                        byte va = x >= 0 && x < aw && y >= 0 && y < ah ? a[y * aw + x] : (byte)0;
                        int bx = x - dx;
                        int by = y - dy;
                        byte vb = bx >= 0 && bx < bw && by >= 0 && by < bh ? b[by * bw + bx] : (byte)0;
                        if (va != vb)
                        {
                            diff++;
                        }
                    }
                }
                if (diff < best)
                {
                    best = diff;
                }
            }
        }
        return best;
    }

    private static bool HasHandColoredInColumn(SKPixmap pix, int x, int yMin, int yMax)
    {
        for (int y = yMin; y <= yMax; y++)
        {
            if (IsHandColored(pix.GetPixelColor(x, y)))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountHandColoredPixels(SKPixmap pix, int xMin, int xMax, int yMin, int yMax)
    {
        int count = 0;
        for (int x = xMin; x <= xMax; x++)
        {
            for (int y = yMin; y <= yMax; y++)
            {
                if (IsHandColored(pix.GetPixelColor(x, y)))
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static List<int> FindInterStaffBarlineColumns(SKPixmap pix, int minX, int maxX, int yMin, int yMax)
    {
        var cols = new List<int>();
        int requiredRows = (yMax - yMin + 1) - 2;
        int prevCol = -10;
        for (int x = minX; x <= maxX; x++)
        {
            int darkCount = 0;
            for (int y = yMin; y <= yMax; y++)
            {
                SKColor c = pix.GetPixelColor(x, y);
                if (c.Red < 200 && c.Green < 200 && c.Blue < 200 && Math.Abs(c.Red - c.Blue) <= 40)
                {
                    darkCount++;
                }
            }

            if (darkCount >= requiredRows)
            {
                if (x > prevCol + 2)
                {
                    cols.Add(x);
                }
                prevCol = x;
            }
        }
        return cols;
    }

    private static (int MinX, int MaxX) FindNeutralInkHorizontalSpan(
        SKPixmap pix,
        SKColor bg,
        int startX,
        int endX,
        int yMin,
        int yMax,
        int minPixelsPerColumn)
    {
        int minX = int.MaxValue;
        int maxX = int.MinValue;
        for (int x = startX; x <= endX; x++)
        {
            int nonBgCount = 0;
            for (int y = yMin; y <= yMax; y++)
            {
                SKColor c = pix.GetPixelColor(x, y);
                if (c != bg && Math.Abs(c.Blue - c.Red) <= 45 && Math.Abs(c.Green - c.Red) <= 45)
                {
                    nonBgCount++;
                }
            }

            if (nonBgCount >= minPixelsPerColumn)
            {
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
            }
        }
        return minX <= maxX ? (minX, maxX) : (-1, -1);
    }

    private static (int TopRow, int BottomRow) FindStaffOuterRowsAtColumn(
        SKPixmap pix,
        int x,
        int topBandMin,
        int topBandMax,
        int botBandMin,
        int botBandMax)
    {
        int topRow = -1;
        for (int y = topBandMin; y <= topBandMax; y++)
        {
            SKColor c = pix.GetPixelColor(x, y);
            if (c.Red < 200 && c.Green < 200 && c.Blue < 200)
            {
                topRow = y;
                break;
            }
        }

        int botRow = -1;
        for (int y = botBandMax; y >= botBandMin; y--)
        {
            SKColor c = pix.GetPixelColor(x, y);
            if (c.Red < 200 && c.Green < 200 && c.Blue < 200)
            {
                botRow = y;
                break;
            }
        }

        Assert.True(topRow > 0 && botRow > topRow);
        return (topRow, botRow);
    }

    private static (int TopRow, int BottomRow) FindBarlineOuterRowsAtColumn(
        SKPixmap pix,
        int x,
        int topBandMin,
        int topBandMax,
        int botBandMin,
        int botBandMax)
    {
        int topRow = -1;
        for (int y = topBandMin; y <= topBandMax; y++)
        {
            SKColor c = pix.GetPixelColor(x, y);
            if (c.Red < 200 && c.Green < 200 && c.Blue < 200)
            {
                topRow = y;
                break;
            }
        }

        int botRow = -1;
        for (int y = botBandMax; y >= botBandMin; y--)
        {
            SKColor c = pix.GetPixelColor(x, y);
            if (c.Red < 200 && c.Green < 200 && c.Blue < 200)
            {
                botRow = y;
                break;
            }
        }

        Assert.True(topRow > 0 && botRow > topRow);
        return (topRow, botRow);
    }

    private static (int MinX, int MaxX, int MinY, int MaxY, int Count) FindDiffBounds(
        SKPixmap a,
        SKPixmap b,
        int startX,
        int endX,
        int yMin,
        int yMax)
    {
        int minX = int.MaxValue;
        int maxX = int.MinValue;
        int minY = int.MaxValue;
        int maxY = int.MinValue;
        int count = 0;

        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = startX; x <= endX; x++)
            {
                if (a.GetPixelColor(x, y) != b.GetPixelColor(x, y))
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                    count++;
                }
            }
        }

        return count > 0 ? (minX, maxX, minY, maxY, count) : (-1, -1, -1, -1, 0);
    }

    private static int CountNonBgPixels(SKPixmap pix, SKColor bg, int xMin, int xMax, int yMin, int yMax)
    {
        int count = 0;
        for (int y = yMin; y <= yMax; y++)
        {
            for (int x = xMin; x <= xMax; x++)
            {
                if (ColorDistance(pix.GetPixelColor(x, y), bg) > 12)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static bool IsHandColored(SKColor c) =>
        c.Blue - c.Red > 45 || c.Green - c.Red > 45;

    private static int ColorDistance(SKColor a, SKColor b) =>
        Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);

    [Fact]
    public void PlayheadAndCamera_AcrossAllMeasureBoundaries_AreContinuousAndMonotonic_ZeroSectionEntryJump()
    {
        // Multi-measure song exercising standard bars, dense 16th-note bar, key+time signature modulation, and whole-rest bar.
        var notes = new List<SongNote>
        {
            // Bar 1 (4/4, 0..2000ms): 4 quarter notes
            new(0, 0, 0, 64, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
            new(1, 0, 0, 62, 90, 480, 480, 500.0, 500.0, HandAssignment.Right),
            new(2, 0, 0, 60, 90, 960, 480, 1000.0, 500.0, HandAssignment.Right),
            new(3, 0, 0, 62, 90, 1440, 480, 1500.0, 500.0, HandAssignment.Right),
            // Bar 2 (4/4, 2000..4000ms): dense 16th notes through slot 15
            new(4, 0, 0, 64, 90, 1920, 120, 2000.0, 125.0, HandAssignment.Right),
            new(5, 0, 0, 66, 90, 2040, 120, 2125.0, 125.0, HandAssignment.Right),
            new(6, 0, 0, 67, 90, 3600, 120, 3750.0, 125.0, HandAssignment.Right),
            new(7, 0, 0, 69, 90, 3720, 120, 3875.0, 125.0, HandAssignment.Right),
            // Bar 3 (3/4, A major 3#, 4000..5500ms): modulating bar with large leading prefix
            new(8, 0, 0, 73, 90, 3840, 480, 4000.0, 500.0, HandAssignment.Right),
            new(9, 0, 0, 76, 90, 4320, 480, 4500.0, 500.0, HandAssignment.Right),
            new(10, 0, 0, 81, 90, 4800, 480, 5000.0, 500.0, HandAssignment.Right),
            // Bar 4 (3/4, 5500..7000ms): whole-measure rest (no notes)
            // Bar 5 (3/4, 7000..8500ms): closing chord
            new(11, 0, 0, 69, 90, 6720, 1440, 7000.0, 1500.0, HandAssignment.Right),
            new(12, 1, 1, 45, 90, 6720, 1440, 7000.0, 1500.0, HandAssignment.Left)
        };

        var song = new SongModel(
            Id: "measure-boundary-continuity",
            Title: "Measure Boundary Continuity",
            FilePath: "continuity.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 8500.0,
            TotalTicks: 8160,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 12, 0, 68.0, 60, 81, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 1, 45.0, 45, 45, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures:
            [
                new TimeSignatureChange(0, 0.0, 4, 4),
                new TimeSignatureChange(3840, 4000.0, 3, 4)
            ],
            KeySignatures:
            [
                new KeySignatureChange(0, 0.0, 0, false),
                new KeySignatureChange(3840, 4000.0, 3, false)
            ],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4),
                new BarMarker(3, 3840, 1440, 4000.0, 5500.0, 3, 4),
                new BarMarker(4, 5280, 1440, 5500.0, 7000.0, 3, 4),
                new BarMarker(5, 6720, 1440, 7000.0, 8500.0, 3, 4)
            ]);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 420, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface!.Canvas, 1280f, 420f);

        // 1. Exact C0 continuity at every barline for both playhead cursor and scrolling camera.
        double[] barBoundariesMs = [2000.0, 4000.0, 5500.0, 7000.0];
        foreach (double boundaryMs in barBoundariesMs)
        {
            (float curBefore, float camBefore) = sheet.GetCursorAndCameraDocXForTest(boundaryMs - 0.1);
            (float curAt, float camAt) = sheet.GetCursorAndCameraDocXForTest(boundaryMs);
            (float curAfter, float camAfter) = sheet.GetCursorAndCameraDocXForTest(boundaryMs + 0.1);

            Assert.True(
                MathF.Abs(curAt - curBefore) < 0.75f && MathF.Abs(curAfter - curAt) < 0.75f,
                $"Playhead jumped at barline {boundaryMs}ms: before={curBefore:F2}, at={curAt:F2}, after={curAfter:F2}.");
            Assert.True(
                MathF.Abs(camAt - camBefore) < 0.75f && MathF.Abs(camAfter - camAt) < 0.75f,
                $"Camera scroll target jumped at barline {boundaryMs}ms: before={camBefore:F2}, at={camAt:F2}, after={camAfter:F2}.");
        }

        // 2. Monotonically non-decreasing across the full song timeline.
        float prevCur = float.NegativeInfinity;
        float prevCam = float.NegativeInfinity;
        for (double t = 0.0; t <= 8500.0; t += 10.0)
        {
            (float cur, float cam) = sheet.GetCursorAndCameraDocXForTest(t);
            Assert.True(cur >= prevCur - 1e-3f, $"Playhead moved backwards at t={t}ms: {prevCur:F3} -> {cur:F3}.");
            Assert.True(cam >= prevCam - 1e-3f, $"Camera moved backwards at t={t}ms: {prevCam:F3} -> {cam:F3}.");
            prevCur = cur;
            prevCam = cam;
        }

        // 3. Playhead centers accurately on note onsets (including Bar 1 beat 1 and Bar 3 beat 1 after modulation).
        (int MidiNoteNumber, float HeadX, float AccidentalX, bool NeedsSecondDisplacement)[] rendered = sheet.GetRenderedNotePositionsForTest();
        Assert.True(rendered.Length >= 12);
        // Check Bar 1 beat 1 (note 0, t=0ms) and Bar 3 beat 1 (note 8, t=4000ms).
        (float curBar1, _) = sheet.GetCursorAndCameraDocXForTest(0.0);
        (float curBar3, _) = sheet.GetCursorAndCameraDocXForTest(4000.0);
        Assert.InRange(curBar1 - rendered[0].HeadX, 2.0f, 12.0f);
        Assert.InRange(curBar3 - rendered[8].HeadX, 2.0f, 12.0f);
    }

    [Fact]
    public void SheetMusicRenderer_CrossingMeasureBoundaryWhileScrolling_HasNoTeleportationGlitchAndZeroAlloc()
    {
        var bars = new BarMarker[8];
        var notes = new List<SongNote>();
        int idx = 0;
        for (int b = 0; b < bars.Length; b++)
        {
            long startTick = b * 1920L;
            double startMs = b * 2000.0;
            bars[b] = new BarMarker(b + 1, startTick, 1920L, startMs, startMs + 2000.0, 4, 4);
            for (int beat = 0; beat < 4; beat++)
            {
                notes.Add(new SongNote(idx++, 0, 0, 60 + ((b + beat) % 7), 90, startTick + beat * 480L, 480L, startMs + beat * 500.0, 500.0, HandAssignment.Right));
            }
            notes.Add(new SongNote(idx++, 1, 1, 48, 90, startTick, 1920L, startMs, 2000.0, HandAssignment.Left));
        }

        SongModel song = CreateGrandStaffSong("smooth-scroll-bars", notes, bars, 16_000.0);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));

        const int w = 960;
        const int h = 360;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Seek into active scrolling region right across the Bar 3 -> Bar 4 boundary (t = 6000ms).
        engine.SeekToMs(5999.0);
        sheet.DrawFrame(surface!.Canvas, w, h); // warm caches
        using SKBitmap bmpBefore = CaptureBitmap(surface);

        engine.SeekToMs(6000.5);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(surface.Canvas, w, h);
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        using SKBitmap bmpAfter = CaptureBitmap(surface);

        Assert.Equal(0L, allocDelta);

        // Over a 1.5ms step spanning the barline, scroll moves < 1px so almost the entire frame must remain unchanged.
        int diffPixels = CountDifferingPixels(bmpBefore, bmpAfter);
        double diffRatio = (double)diffPixels / (w * h);
        Assert.True(
            diffRatio < 0.03,
            $"Detected large frame jump across measure boundary (Bar 3 -> Bar 4): {diffPixels} differing pixels ({diffRatio:P2}).");
    }

    private static SKBitmap CaptureBitmap(SKSurface surface)
    {
        using SKImage img = surface.Snapshot();
        return SKBitmap.FromImage(img);
    }

    private static int CountDifferingPixels(SKBitmap a, SKBitmap b)
    {
        ReadOnlySpan<byte> spanA = a.GetPixelSpan();
        ReadOnlySpan<byte> spanB = b.GetPixelSpan();
        int len = Math.Min(spanA.Length, spanB.Length);
        int diff = 0;
        for (int i = 0; i + 3 < len; i += 4)
        {
            if (spanA[i] != spanB[i] || spanA[i + 1] != spanB[i + 1] || spanA[i + 2] != spanB[i + 2] || spanA[i + 3] != spanB[i + 3])
            {
                diff++;
            }
        }
        return diff;
    }

    private static SongModel CreateSingleStaffSong(string id, HandAssignment hand, IReadOnlyList<SongNote> notes)
    {
        int minPitch = notes.Min(n => n.NoteNumber);
        int maxPitch = notes.Max(n => n.NoteNumber);
        double avgPitch = notes.Average(n => n.NoteNumber);
        return new SongModel(
            Id: id,
            Title: id,
            FilePath: $"{id}.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, hand.ToString(), notes.Count, 0, avgPitch, minPitch, maxPitch, hand)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
    }

    private static SongModel CreateGrandStaffSong(
        string id,
        IReadOnlyList<SongNote> notes,
        IReadOnlyList<BarMarker> bars,
        double durationMs) =>
        new(
            Id: id,
            Title: id,
            FilePath: $"{id}.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: durationMs,
            TotalTicks: Math.Max(1920L, bars[^1].StartTick + bars[^1].LengthTicks),
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", notes.Count, 0, 64.0, 60, 76, HandAssignment.Right),
                new SongTrack(1, "LH", notes.Count, 1, 48.0, 40, 55, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);
}
