using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class RendererDpiAndRegressionTests
{
    [Fact]
    public void SkiaRenderers_AtFractional15xDpi_RenderWithZeroSteadyStateAllocations()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.Play();
        clock.AdvanceMs(250.0);
        engine.Update(clock.NowTicks);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(song, engine.Snapshot.NoteHands, QuantizationGrid.Sixteenth);

        using var falling = new FallingNotesRenderer { ShowNoteNames = true, IsDarkTheme = false };
        falling.SetEngine(engine);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = false };
        timeline.SetEngine(engine);

        using var sheet = new SheetMusicRenderer { ShowNoteNames = true, IsDarkTheme = false };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
        chart.SetRuns(
            [
                new PracticeRunResult("r1", song.Id, song.Title, DateTime.UtcNow, PracticeMode.PlayAlong, PracticeHand.Both, false, null, null, 100, 91.0, 10, 9, 0, 1, 0, 0, 9, new Dictionary<int, int>())
            ],
            91.0);

        const float scale = 1.5f;
        using var surface = SKSurface.Create(new SKImageInfo(1600, 500, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        SKCanvas canvas = surface.Canvas;
        canvas.Scale(scale, scale);

        falling.DrawFrame(canvas, 824.3f, 218.7f);
        timeline.DrawFrame(canvas, 712.3f, 38.0f);
        sheet.DrawFrame(canvas, 824.3f, 178.7f);
        chart.DrawFrame(canvas, 620.3f, 220.7f);

        long fBefore = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(canvas, 824.3f, 218.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - fBefore);

        long tBefore = GC.GetAllocatedBytesForCurrentThread();
        timeline.DrawFrame(canvas, 712.3f, 38.0f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - tBefore);

        long sBefore = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(canvas, 824.3f, 178.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - sBefore);

        long cBefore = GC.GetAllocatedBytesForCurrentThread();
        chart.DrawFrame(canvas, 620.3f, 220.7f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - cBefore);
    }

    [Fact]
    public void SheetMusicRenderer_HeightSweepBelowAndAbove600_TriggersZeroLayoutRebuilds()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "simple_two_hands.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1920, 1200, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        sheet.DrawFrame(surface.Canvas, 1280f, 160f);
        int rebuildsAfterWarmup = sheet.LayoutRebuildCountForTest;
        int chunkRebuildsAfterWarmup = sheet.ChunkCacheRebuildCountForTest;

        for (int h = 161; h <= 180; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1280f, h);
        }
        for (int h = 721; h <= 740; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1280f, h);
        }
        for (int h = 1081; h <= 1100; h++)
        {
            sheet.DrawFrame(surface.Canvas, 1920f, h);
        }

        Assert.Equal(rebuildsAfterWarmup, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunkRebuildsAfterWarmup, sheet.ChunkCacheRebuildCountForTest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void R1_AccuracyChartRenderer_EmptyStateText_IsCenteredInCard(bool isDarkTheme)
    {
        using var chart = new AccuracyChartRenderer { IsDarkTheme = isDarkTheme };
        chart.SetRuns([], bestScore: null);

        const int width = 800;
        const int height = 220;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        chart.DrawFrame(surface!.Canvas, width, height);

        using SKImage snap = surface.Snapshot();
        using SKPixmap pix = snap.PeekPixels();

        SKColor bg = isDarkTheme ? new SKColor(0x24, 0x24, 0x24) : new SKColor(0xF6, 0xF7, 0xF9);
        SKColor grid = isDarkTheme ? new SKColor(0x30, 0x30, 0x30) : new SKColor(0xE8, 0xEB, 0xF0);

        int minX = width, maxX = -1, minY = height, maxY = -1;
        for (int y = 40; y < height - 40; y++)
        {
            for (int x = 60; x < width - 30; x++)
            {
                SKColor c = pix.GetPixelColor(x, y);
                bool isBgOrGrid = (Math.Abs(c.Red - bg.Red) <= 2 && Math.Abs(c.Green - bg.Green) <= 2 && Math.Abs(c.Blue - bg.Blue) <= 2)
                    || (Math.Abs(c.Red - grid.Red) <= 2 && Math.Abs(c.Green - grid.Green) <= 2 && Math.Abs(c.Blue - grid.Blue) <= 2);
                if (!isBgOrGrid)
                {
                    if (x < minX)
                        minX = x;
                    if (x > maxX)
                        maxX = x;
                    if (y < minY)
                        minY = y;
                    if (y > maxY)
                        maxY = y;
                }
            }
        }

        Assert.True(maxX > minX && maxY > minY, "Expected empty-state text pixels in AccuracyChartRenderer.");
        Assert.True(Math.Abs(minX - ((width - 1) - maxX)) <= 6.0);
        Assert.True(Math.Abs(minY - ((height - 1) - maxY)) <= 6.0);
    }

    [Theory]
    [InlineData(false, 1.0)]
    [InlineData(true, 1.0)]
    [InlineData(false, 1.25)]
    [InlineData(true, 1.5)]
    [InlineData(false, 2.0)]
    [InlineData(true, 2.5)]
    public void R2_WhiteKeyPressAndFlashDecay_CausesZeroWhiteLineFlashOnNonAdjacentBlackKeys_AndZeroAlloc(
        bool isDarkTheme,
        double dpiScale)
    {
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);

        using var control = new FallingNotesRenderer { IsDarkTheme = isDarkTheme, ShowNoteNames = true };
        control.SetEngine(engine);

        const float width = 1072.3f;
        const float height = 360f;
        int pxW = (int)MathF.Ceiling(width * (float)dpiScale);
        int pxH = (int)MathF.Ceiling(height * (float)dpiScale);

        using var baseSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var pressSurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var decaySurface = SKSurface.Create(new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul));

        baseSurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        pressSurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        decaySurface!.Canvas.Scale((float)dpiScale, (float)dpiScale);
        control.DrawFrame(baseSurface.Canvas, width, height);
        control.DrawFrame(baseSurface.Canvas, width, height);

        using SKImage baseImg = baseSurface.Snapshot();
        using SKPixmap basePix = baseImg.PeekPixels();

        float kbH = Math.Clamp(height * 0.22f, 88f, 140f);
        float hitLineY = Math.Max(40f, height - kbH);
        float whiteW = width / 52f;
        float blackW = whiteW * 0.60f;
        float blackH = kbH * 0.62f;

        int[] testWhitePitches = [21, 60, 64, 107, 108];
        foreach (int pitch in testWhitePitches)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, (byte)pitch, 100, MidiEventKind.NoteOn));
        }
        engine.Update(clock.NowTicks);

        control.DrawFrame(pressSurface.Canvas, width, height);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        control.DrawFrame(pressSurface.Canvas, width, height);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

        using (SKImage pressImg = pressSurface.Snapshot())
        using (SKPixmap pressPix = pressImg.PeekPixels())
        {
            AssertNonAdjacentBlackKeysUnchanged(basePix, pressPix, testWhitePitches, width, hitLineY, whiteW, blackW, blackH, (float)dpiScale, $"ActivePress({isDarkTheme},{dpiScale}x)");

            int c4WhiteIdx = GetWhiteKeyIndex(60);
            int c4MidY = (int)MathF.Round((hitLineY + kbH * 0.78f) * (float)dpiScale);
            int c4StartX = (int)MathF.Ceiling((c4WhiteIdx * whiteW + 2f) * (float)dpiScale);
            int c4EndX = (int)MathF.Floor(((c4WhiteIdx + 1) * whiteW - 2f) * (float)dpiScale);
            SKColor restingWhite = isDarkTheme ? new SKColor(0xEC, 0xEF, 0xF3) : new SKColor(0xFF, 0xFF, 0xFF);
            for (int x = c4StartX; x <= c4EndX; x++)
            {
                Assert.NotEqual(restingWhite, pressPix.GetPixelColor(x, c4MidY));
            }
        }

        foreach (int pitch in testWhitePitches)
        {
            queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x80, (byte)pitch, 0, MidiEventKind.NoteOff));
        }
        clock.AdvanceMs(60.0);
        engine.Update(clock.NowTicks);
        control.DrawFrame(pressSurface.Canvas, width, height);
        using (SKImage flashImg = pressSurface.Snapshot())
        using (SKPixmap flashPix = flashImg.PeekPixels())
        {
            AssertNonAdjacentBlackKeysUnchanged(basePix, flashPix, testWhitePitches, width, hitLineY, whiteW, blackW, blackH, (float)dpiScale, $"FlashDecay({isDarkTheme},{dpiScale}x)");
        }

        clock.AdvanceMs(500.0);
        engine.Update(clock.NowTicks);
        control.DrawFrame(decaySurface.Canvas, width, height);
        using (SKImage settledImg = decaySurface.Snapshot())
        using (SKPixmap settledPix = settledImg.PeekPixels())
        {
            int kbStartY = (int)MathF.Ceiling((hitLineY + 2f) * (float)dpiScale);
            int kbEndY = (int)MathF.Floor((height - 2f) * (float)dpiScale);
            int diffCount = 0;
            for (int y = kbStartY; y < kbEndY; y++)
            {
                for (int x = 2; x < pxW - 2; x++)
                {
                    if (basePix.GetPixelColor(x, y) != settledPix.GetPixelColor(x, y))
                    {
                        diffCount++;
                    }
                }
            }
            Assert.Equal(0, diffCount);
        }
    }

    [Fact]
    public void R3_TopTimelineRenderer_AtStartAndEnd_PlayheadDotUnclippedAndClearsBarOneLabel()
    {
        string samplePath = Path.Combine(TestRepoPaths.GetRepoRoot(), "samples", "tempo_and_meter_changes.mid");
        SongModel song = new MidiFileImporter().Import(samplePath).Song!;

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        using var timeline = new TopTimelineRenderer { IsDarkTheme = false };
        timeline.SetEngine(engine);

        const int width = 600, height = 40;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        engine.SeekToMs(0.0);
        timeline.DrawFrame(surface!.Canvas, width, height);
        using (SKImage startImg = surface.Snapshot())
        using (SKPixmap startPix = startImg.PeekPixels())
        {
            for (int y = 1; y < 10; y++)
            {
                SKColor c = startPix.GetPixelColor(0, y);
                Assert.False(c.Red > c.Blue + 40);
            }
            SKColor centerPixel = startPix.GetPixelColor(6, 5);
            Assert.True(centerPixel.Red > centerPixel.Blue + 40);

            SKColor gapPixel = startPix.GetPixelColor(11, 8);
            Assert.False(gapPixel.Red < 120 && gapPixel.Green < 120 && gapPixel.Blue < 120);
        }

        engine.SeekToMs(song.DurationMs);
        timeline.DrawFrame(surface.Canvas, width, height);
        using (SKImage endImg = surface.Snapshot())
        using (SKPixmap endPix = endImg.PeekPixels())
        {
            for (int y = 1; y < 10; y++)
            {
                SKColor c = endPix.GetPixelColor(width - 1, y);
                Assert.False(c.Red > c.Blue + 40);
            }
            SKColor endCenter = endPix.GetPixelColor(width - 6, 5);
            Assert.True(endCenter.Red > endCenter.Blue + 40);
        }
    }

    [Theory]
    [InlineData(60f)]
    [InlineData(96f)]
    public void R3_FallingNotesRenderer_SmallHeight_ClampsKeyboardInsideBoundsWithoutBottomClipping(float height)
    {
        using var control = new FallingNotesRenderer { IsDarkTheme = false, ShowNoteNames = false, IsKeyboardOnly = false };

        const float width = 600f;
        using var surface = SKSurface.Create(new SKImageInfo((int)width, (int)height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        control.DrawFrame(surface!.Canvas, width, height);

        using SKImage img = surface.Snapshot();
        using SKPixmap pix = img.PeekPixels();

        SKColor bg = new(0xF4, 0xF5, 0xF7);
        int whiteKeyPixelsNearBottom = 0;
        int yCheck = (int)height - 3;
        for (int x = 10; x < (int)width - 10; x += 12)
        {
            SKColor c = pix.GetPixelColor(x, yCheck);
            if (c.Red == 255 && c.Green == 255 && c.Blue == 255 && c != bg)
            {
                whiteKeyPixelsNearBottom++;
            }
        }
        Assert.True(whiteKeyPixelsNearBottom >= 10);
    }

    private static void AssertNonAdjacentBlackKeysUnchanged(
        SKPixmap basePix, SKPixmap testPix, int[] pressedWhitePitches,
        float width, float hitLineY, float whiteW, float blackW, float blackH, float scale, string label)
    {
        var pressedSet = new HashSet<int>(pressedWhitePitches);
        int whiteIdx = 0;
        for (int p = FallingNotesRenderer.MinPianoPitch; p <= FallingNotesRenderer.MaxPianoPitch; p++)
        {
            if (!SkiaRenderCache.IsBlackKeyTable[p])
            {
                whiteIdx++;
                continue;
            }
            if (pressedSet.Contains(p - 1) || pressedSet.Contains(p + 1))
            {
                continue;
            }
            float bx = whiteIdx * whiteW - blackW * 0.5f;
            int x0 = Math.Clamp((int)MathF.Ceiling((bx + 1.5f) * scale), 0, basePix.Width - 1);
            int x1 = Math.Clamp((int)MathF.Floor((bx + blackW - 1.5f) * scale), x0, basePix.Width);
            int y0 = Math.Clamp((int)MathF.Ceiling((hitLineY + 2f) * scale), 0, basePix.Height - 1);
            int y1 = Math.Clamp((int)MathF.Floor((hitLineY + blackH - 2f) * scale), y0, basePix.Height);

            int diff = 0;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    if (basePix.GetPixelColor(x, y) != testPix.GetPixelColor(x, y))
                    {
                        diff++;
                    }
                }
            }
            Assert.True(diff == 0, $"{label} black key pitch {p} (non-adjacent) had {diff} flashed pixels (width={width}).");
        }
    }

    private static int GetWhiteKeyIndex(int pitch)
    {
        int count = 0;
        for (int p = FallingNotesRenderer.MinPianoPitch; p < pitch; p++)
        {
            if (!SkiaRenderCache.IsBlackKeyTable[p])
            {
                count++;
            }
        }
        return count;
    }
}
