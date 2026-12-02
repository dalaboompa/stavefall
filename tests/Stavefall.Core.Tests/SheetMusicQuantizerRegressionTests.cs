using System.Reflection;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class SheetMusicQuantizerRegressionTests
{
    [Fact]
    public void BUG08_Quantize_PartialBarlineCrossingChord_ExposesAccurateNoteheadContinuationWithoutUiCompensation()
    {
        const int ppqn = 480;
        const long fullBarTicks = 1920;

        // Bar 1 beat 4: C4 (60, ends at barline 1920) + G4 (67, crosses barline to 2400).
        // Bar 2 beat 1: E4 (64, newly attacked at 1920) alongside tied continuation of G4 (67).
        var song = new SongModel(
            Id: "bug08-partial-tie",
            Title: "Partial Barline Tie",
            FilePath: "bug08.mid",
            MidiFormat: 0,
            Ppqn: ppqn,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 3, 0, 63.7, 60, 67, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 1440, 480, 1500.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 67, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 64, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, fullBarTicks, 0.0, 2000.0, 4, 4),
                new BarMarker(2, fullBarTicks, fullBarTicks, 2000.0, 4000.0, 4, 4)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        Assert.Equal(2, score.Measures.Count);
        QuantizedChordEvent bar1Last = score.Measures[0].TrebleEvents[^1];
        QuantizedChordEvent bar2First = score.Measures[1].TrebleEvents[0];

        Assert.True(bar1Last.IsTiedToNext);
        Assert.True(bar2First.IsTiedFromPrevious);

        PropertyInfo? tiedToNextProp = typeof(QuantizedNotehead).GetProperty("IsTiedToNext");
        PropertyInfo? tiedFromPrevProp = typeof(QuantizedNotehead).GetProperty("IsTiedFromPrevious");
        Assert.NotNull(tiedToNextProp);
        Assert.NotNull(tiedFromPrevProp);

        QuantizedNotehead bar1C4 = Assert.Single(bar1Last.Noteheads, h => h.SongNoteIndex == 0 && h.MidiNoteNumber == 60);
        QuantizedNotehead bar1G4 = Assert.Single(bar1Last.Noteheads, h => h.SongNoteIndex == 1 && h.MidiNoteNumber == 67);
        QuantizedNotehead bar2G4 = Assert.Single(bar2First.Noteheads, h => h.SongNoteIndex == 1 && h.MidiNoteNumber == 67);
        QuantizedNotehead bar2E4 = Assert.Single(bar2First.Noteheads, h => h.SongNoteIndex == 2 && h.MidiNoteNumber == 64);

        Assert.False((bool)tiedToNextProp!.GetValue(bar1C4)!);
        Assert.True((bool)tiedToNextProp.GetValue(bar1G4)!);
        Assert.True((bool)tiedFromPrevProp!.GetValue(bar2G4)!);
        Assert.False((bool)tiedFromPrevProp.GetValue(bar2E4)!);
    }

    [Fact]
    public void BUG17_Quantize_ExtremeDurationTicks_DoesNotOverflowToOneSlot()
    {
        var song = new SongModel(
            Id: "bug17-overflow",
            Title: "Extreme Duration Overflow",
            FilePath: "bug17.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 0, 300_000_000_000L, 0.0, 2000.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        QuantizedChordEvent ev = Assert.Single(score.Measures[0].TrebleEvents);
        Assert.Equal(16, ev.SlotLength);
        Assert.Equal(NoteDurationKind.Whole, ev.DurationKind);
    }

    [Fact]
    public void BUG18_Quantize_Bar2MixedAttackAndIncomingTie_PreservesIncomingTie()
    {
        const int ppqn = 480;
        const long fullBarTicks = 1920;

        var song = new SongModel(
            Id: "bug18-mixed-tie-in",
            Title: "Mixed Attack and Incoming Tie",
            FilePath: "bug18.mid",
            MidiFormat: 0,
            Ppqn: ppqn,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 2, 0, 63.5, 60, 67, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 67, 100, 1440, 960, 1500.0, 1000.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 60, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, fullBarTicks, 0.0, 2000.0, 4, 4),
                new BarMarker(2, fullBarTicks, fullBarTicks, 2000.0, 4000.0, 4, 4)
            ]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        Assert.Equal(2, score.Measures.Count);
        QuantizedChordEvent bar2First = score.Measures[1].TrebleEvents[0];
        Assert.True(bar2First.IsTiedFromPrevious);
        Assert.Contains(bar2First.Noteheads, h => h.MidiNoteNumber == 67);
        Assert.Contains(bar2First.Noteheads, h => h.MidiNoteNumber == 60);
    }
}
