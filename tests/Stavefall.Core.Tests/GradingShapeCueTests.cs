using Avalonia.Headless.XUnit;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Grading feedback must not rely on colour alone (WCAG 1.4.1 Use of Color). These tests check that each
/// colour state on the keyboard and the falling blocks also carries a shape: a ring for a key to play, a dot
/// for a held chord key, a cross for a wrong key and a cross on a missed block.
/// </summary>
public sealed class GradingShapeCueTests
{
    private const int Width = 1280, Height = 360;

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void WaitMode_TargetKeyShowsHollowRing_HeldKeyShowsFilledDot(bool isDarkTheme)
    {
        (PracticeEngine engine, FakePracticeClock clock, MidiInputQueue queue) = CreateEngine(PracticeMode.Wait);
        engine.Play();
        clock.AdvanceMs(50.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);

        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.WaitSatisfiedKeys[60]);
        Assert.True(engine.Snapshot.WaitTargetKeys[64] && !engine.Snapshot.WaitSatisfiedKeys[64]);

        using var control = new FallingNotesControl { IsDarkTheme = isDarkTheme, ShowNoteNames = true };
        control.SetEngine(engine);
        using SKBitmap frame = Render(control);

        // Target (E4): a ring, so the centre keeps the key colour and the rim differs from it.
        Assert.True(control.TryGetKeyMarkerCenterForTest(64, out float tx, out float ty, out float tr));
        SKColor targetCentre = frame.GetPixel((int)tx, (int)ty);
        Assert.True(ContainsColorFarFrom(frame, tx, ty, tr + 1.5f, targetCentre), "Wait target key E4 has no ring marker.");
        Assert.True(IsClose(targetCentre, frame.GetPixel((int)(tx + tr * 0.25f), (int)ty)), "Wait target ring should be hollow.");

        // Held chord key (C4): a filled dot, so the centre differs from the key colour just outside the dot.
        Assert.True(control.TryGetKeyMarkerCenterForTest(60, out float sx, out float sy, out float sr));
        SKColor heldCentre = frame.GetPixel((int)sx, (int)sy);
        SKColor heldKey = frame.GetPixel((int)(sx + sr + 3f), (int)sy);
        Assert.False(IsClose(heldCentre, heldKey), "Held chord key C4 has no filled dot.");

        // A key with no state (G4) stays plain.
        Assert.True(control.TryGetKeyMarkerCenterForTest(67, out float px, out float py, out float pr));
        Assert.False(ContainsColorFarFrom(frame, px, py, pr + 1.5f, frame.GetPixel((int)px, (int)py)), "Idle key G4 should have no marker.");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlayAlong_WrongKeyShowsCross_AndMissedBlockShowsCross(bool isDarkTheme)
    {
        (PracticeEngine engine, FakePracticeClock clock, MidiInputQueue queue) = CreateEngine(PracticeMode.PlayAlong);
        engine.Play();

        // Let the C4+E4 chord expire unplayed (miss), then hold a wrong key (C#4).
        clock.AdvanceMs(320.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 61, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[61]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.KeyLastGrade[61]);

        using var control = new FallingNotesControl { IsDarkTheme = isDarkTheme, ShowNoteNames = false };
        control.SetEngine(engine);
        using SKBitmap frame = Render(control);

        // Wrong key: the two strokes of the cross meet at the centre.
        Assert.True(control.TryGetKeyMarkerCenterForTest(61, out float wx, out float wy, out float wr));
        SKColor keyColour = frame.GetPixel((int)wx, (int)(wy - wr - 3f));
        Assert.False(IsClose(frame.GetPixel((int)wx, (int)wy), keyColour), "Wrong key C#4 has no cross marker.");

        // Missed block (G4 lane is idle, so use the E4 block): the cross sits at the bottom of the part above the hit line.
        (float x, float w, float hitLineY) = control.GetKeyColumnForTest(64);
        float blockW = w - 2f, side = Math.Min(blockW, 18f), cx = x + 1f + blockW * 0.5f, cy = hitLineY - side * 0.5f;
        SKColor blockFill = frame.GetPixel((int)cx, (int)(hitLineY - side - 6f));
        Assert.True(ContainsColorFarFrom(frame, cx, cy, side * 0.3f, blockFill), "Missed E4 block has no cross marker.");
    }

    private static (PracticeEngine Engine, FakePracticeClock Clock, MidiInputQueue Queue) CreateEngine(PracticeMode mode)
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        var engine = new PracticeEngine(clock, queue);
        var song = new SongModel(
            Id: "shape-cue-test",
            Title: "Shape Cue Test",
            FilePath: "shape-cue-test.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "Piano", 1, 0, 62.0, 60, 64, HandAssignment.Right)],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 0, 960, 0.0, 1000.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 64, 100, 0, 960, 0.0, 1000.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
        engine.LoadSong(song);
        engine.SetMode(mode);
        engine.SetCountInEnabled(false);
        return (engine, clock, queue);
    }

    private static SKBitmap Render(FallingNotesControl control)
    {
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        surface.Canvas.Clear(SKColors.Transparent);
        control.DrawFrame(surface.Canvas, Width, Height);
        using SKImage image = surface.Snapshot();
        return SKBitmap.FromImage(image);
    }

    private static bool ContainsColorFarFrom(SKBitmap frame, float cx, float cy, float radius, SKColor reference)
    {
        int r = (int)Math.Ceiling(radius);
        for (int y = (int)cy - r; y <= (int)cy + r; y++)
        {
            for (int x = (int)cx - r; x <= (int)cx + r; x++)
            {
                if (x >= 0 && y >= 0 && x < frame.Width && y < frame.Height && !IsClose(frame.GetPixel(x, y), reference, 60))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsClose(SKColor a, SKColor b, int tolerance = 24)
        => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue) <= tolerance;
}
