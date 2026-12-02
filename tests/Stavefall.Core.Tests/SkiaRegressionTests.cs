using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

[Collection("WinMmSerialHardware")]
public sealed class SkiaRegressionTests
{
    [AvaloniaFact]
    public async Task BUG13_SheetMusicControl_BackgroundChunkRecording_ZeroSteadyAllocAndFullChunkParity()
    {
        SongModel song = CreateSong(barCount: 240);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(
            song,
            engine.Snapshot.NoteHands,
            QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Cold first frame schedules MC-2 background workers.
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        await WaitForAllChunksAsync(sheet, expectedChunks: 120);
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);

        Assert.Equal(120, sheet.RecordedChunkCountForTest);

        long before = GC.GetAllocatedBytesForCurrentThread();
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);
        long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, alloc);

        // Pixel parity against synchronous fresh control.
        using var fresh = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        fresh.SetEngine(engine);
        fresh.NotifyScoreChanged(score);
        using var freshSurface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(freshSurface);
        fresh.DrawFrame(freshSurface.Canvas, 1280f, 360f);

        using SKImage imgA = surface.Snapshot();
        using SKImage imgB = freshSurface.Snapshot();
        using SKPixmap pixA = imgA.PeekPixels();
        using SKPixmap pixB = imgB.PeekPixels();
        Assert.True(pixA.GetPixelSpan().SequenceEqual(pixB.GetPixelSpan()));

        // Warmed theme-toggle 120-chunk rebuild must avoid per-measure SKTextBlob.Create allocations.
        long minRebuildAlloc = long.MaxValue;
        for (int pass = 0; pass < 2; pass++)
        {
            long totalBefore = GC.GetTotalAllocatedBytes(precise: true);
            sheet.IsDarkTheme = !sheet.IsDarkTheme;
            sheet.DrawFrame(surface.Canvas, 1280f, 360f);
            await WaitForAllChunksAsync(sheet, expectedChunks: 120);
            long rebuildAlloc = GC.GetTotalAllocatedBytes(precise: true) - totalBefore;
            if (rebuildAlloc < minRebuildAlloc)
            {
                minRebuildAlloc = rebuildAlloc;
            }
        }

        Assert.True(
            minRebuildAlloc < 280_000L,
            $"Background 120-chunk rebuild allocated {minRebuildAlloc} B (expected < 280,000 B without per-measure SKTextBlob.Create).");
    }

    [AvaloniaFact]
    public async Task BUG37_SheetMusicControl_ConcurrentPropertyAndEngineMutationsWithDrawFrame_NeverThrowsOrCorruptsState()
    {
        SongModel song = CreateSong(barCount: 24);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);

        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(
            song,
            engine.Snapshot.NoteHands,
            QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface.Canvas, 1280f, 360f);

        using var cts = new CancellationTokenSource();
        Exception? renderFailure = null;
        int renderedFrames = 0;

        Task renderTask = Task.Run(() =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    sheet.DrawFrame(surface.Canvas, 1280f, 360f);
                    Interlocked.Increment(ref renderedFrames);
                }
            }
            catch (Exception ex)
            {
                renderFailure = ex;
            }
        });

        try
        {
            for (int i = 0; i < 200; i++)
            {
                sheet.IsDarkTheme = (i & 1) == 0;
                sheet.ShowNoteNames = (i & 2) == 0;
                sheet.RightHandHexColor = (i & 1) == 0 ? "#FF5722" : "#2196F3";
                sheet.LeftHandHexColor = (i & 1) == 0 ? "#4CAF50" : "#9C27B0";
                sheet.SetEngine((i & 1) == 0 ? engine : null);
                await Task.Yield();
            }
        }
        finally
        {
            cts.Cancel();
            await renderTask;
        }

        Assert.Null(renderFailure);
        Assert.True(Volatile.Read(ref renderedFrames) > 0);
    }

    [AvaloniaFact]
    public void BUG38_SheetMusicControl_DrawFrame_DoesNotMutateManualScrollOffsetX()
    {
        SongModel song = CreateSong(barCount: 24);
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        QuantizedScore score = SheetMusicQuantizer.QuantizeFromSpan(
            song,
            engine.Snapshot.NoteHands,
            QuantizationGrid.Sixteenth);

        var sheet = new SheetMusicControl { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        var window = new Window { Width = 1280, Height = 360, Content = sheet };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using var surface = SKSurface.Create(new SKImageInfo(1280, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            sheet.DrawFrame(surface.Canvas, 1280f, 360f);

            // Pan rightward past the start (autoScrollX == 0 -> ManualScrollOffsetX becomes negative).
            var pointer = new Avalonia.Input.Pointer(1, Avalonia.Input.PointerType.Mouse, isPrimary: true);
            var wheel = new Avalonia.Input.PointerWheelEventArgs(
                sheet,
                pointer,
                window,
                new Point(400, 180),
                100UL,
                new Avalonia.Input.PointerPointProperties(RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.Other),
                Avalonia.Input.KeyModifiers.None,
                new Vector(2.0, 0.0))
            {
                RoutedEvent = Avalonia.Input.InputElement.PointerWheelChangedEvent
            };
            sheet.RaiseEvent(wheel);

            float offsetBefore = sheet.ManualScrollOffsetXForTest;
            Assert.True(offsetBefore < -10f, $"Expected negative manual pan offset before DrawFrame, got {offsetBefore}.");

            sheet.DrawFrame(surface.Canvas, 1280f, 360f);

            Assert.Equal(offsetBefore, sheet.ManualScrollOffsetXForTest);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitForAllChunksAsync(SheetMusicControl sheet, int expectedChunks)
    {
        var sw = Stopwatch.StartNew();
        while (sheet.RecordedChunkCountForTest < expectedChunks && sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(5);
        }

        Assert.Equal(expectedChunks, sheet.RecordedChunkCountForTest);
    }

    private static SongModel CreateSong(int barCount)
    {
        var notes = new List<SongNote>(barCount * 2);
        var bars = new List<BarMarker>(barCount);
        for (int b = 0; b < barCount; b++)
        {
            long startTick = b * 1920L;
            double startMs = b * 2000.0;
            bars.Add(new BarMarker(b + 1, startTick, 1920, startMs, 2000.0, 4, 4));
            notes.Add(new SongNote(b * 2, 0, 0, 60 + (b % 5), 100, startTick, 480, startMs, 500.0, HandAssignment.Right));
            notes.Add(new SongNote(b * 2 + 1, 1, 0, 48 + (b % 5), 95, startTick + 960, 480, startMs + 1000.0, 500.0, HandAssignment.Left));
        }

        return new SongModel(
            Id: $"bug13-{barCount}bars",
            Title: $"BUG13 {barCount} Bars",
            FilePath: "bug13.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 1, 0, 62.0, 60, 64, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 0, 50.0, 48, 52, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: bars);
    }
}
