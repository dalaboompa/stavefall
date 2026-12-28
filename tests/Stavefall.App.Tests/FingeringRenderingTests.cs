using System.Reflection;
using Microsoft.UI.Xaml;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Verifies fingering visibility toggles, effective fingering overrides, coexistence with note names,
/// WCAG AA contrast across Light/Dark/High Contrast themes, and zero per-frame managed allocations
/// for <see cref="SheetMusicRenderer"/> and <see cref="FallingNotesRenderer"/>.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class FingeringRenderingTests
{
    private const int FallingWidth = 1280;
    private const int FallingHeight = 520;
    private const int SheetWidth = 960;
    private const int SheetHeight = 320;

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(true, "nightsky")]
    [InlineData(false, "desert")]
    public void SheetMusicRenderer_ShowFingeringsToggle_ChangesFingeringPixelsWithoutRequantizing_AndAllocatesZeroBytes(
        bool isDark,
        string contrastMode)
    {
        ContrastColors? contrast = ResolveContrast(contrastMode);
        SongModel song = CreateGrandStaffFingeredSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 3,
            [2] = 5,
            [3] = 5,
            [4] = 2
        });
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        int invalidationCount = 0;
        using var sheet = new SheetMusicRenderer(() => Interlocked.Increment(ref invalidationCount))
        {
            IsDarkTheme = isDark,
            Contrast = contrast,
            ShowNoteNames = true
        };
        Assert.True(sheet.ShowFingerings);

        sheet.NotifyScoreChanged(score);
        using var surface = SKSurface.Create(new SKImageInfo(SheetWidth, SheetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Warm up with ShowFingerings = true and measure steady-state allocations.
        sheet.DrawFrame(surface!.Canvas, SheetWidth, SheetHeight);
        sheet.DrawFrame(surface.Canvas, SheetWidth, SheetHeight);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(sheet, surface.Canvas, SheetWidth, SheetHeight));
        using SKBitmap withFingerings = SnapshotBitmap(surface);

        int layoutRebuildsBefore = sheet.LayoutRebuildCountForTest;
        int chunkRebuildsBefore = sheet.ChunkCacheRebuildCountForTest;
        int invalidationsBefore = invalidationCount;

        // Toggle ShowFingerings off: must invalidate without rebuilding score layout or chunk caches.
        sheet.ShowFingerings = false;
        Assert.False(sheet.ShowFingerings);
        Assert.Equal(invalidationsBefore + 1, invalidationCount);
        Assert.Equal(layoutRebuildsBefore, sheet.LayoutRebuildCountForTest);
        Assert.Equal(chunkRebuildsBefore, sheet.ChunkCacheRebuildCountForTest);

        // Setting false again is a no-op (no redundant invalidation).
        sheet.ShowFingerings = false;
        Assert.Equal(invalidationsBefore + 1, invalidationCount);

        // First draw immediately after toggle must also allocate 0 managed bytes.
        Assert.Equal(0L, MeasureSteadyDrawAlloc(sheet, surface.Canvas, SheetWidth, SheetHeight));
        using SKBitmap withoutFingerings = SnapshotBitmap(surface);

        // Verify distinct fingering pixels above treble staff (y < 84) and below bass staff (y > 236).
        int aboveTrebleDiff = CountDifferingPixels(withFingerings, withoutFingerings, 60, 520, 16, 84);
        int belowBassDiff = CountDifferingPixels(withFingerings, withoutFingerings, 60, 520, 236, 308);
        Assert.True(aboveTrebleDiff > 10, $"Expected treble fingering pixels above staff, found {aboveTrebleDiff}.");
        Assert.True(belowBassDiff > 10, $"Expected bass fingering pixels below staff, found {belowBassDiff}.");

        // Toggle ShowFingerings back on: must restore original pixels cleanly with 0 managed bytes allocated.
        sheet.ShowFingerings = true;
        Assert.Equal(invalidationsBefore + 2, invalidationCount);
        Assert.Equal(layoutRebuildsBefore, sheet.LayoutRebuildCountForTest);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(sheet, surface.Canvas, SheetWidth, SheetHeight));
        using SKBitmap restored = SnapshotBitmap(surface);

        Assert.Equal(0, CountDifferingPixels(withFingerings, restored, 0, SheetWidth, 0, SheetHeight));
    }

    [Fact]
    public async Task SheetMusicRenderer_ShowFingerings_ConcurrentToggleWithDrawFrame_DoesNotThrowOrDeadlock()
    {
        SongModel song = CreateGrandStaffFingeredSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 2,
            [2] = 3,
            [3] = 4,
            [4] = 5
        });
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(SheetWidth, SheetHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface!.Canvas, SheetWidth, SheetHeight);

        using var cts = new CancellationTokenSource();
        Task toggler = Task.Run(() =>
        {
            for (int i = 0; i < 400 && !cts.IsCancellationRequested; i++)
            {
                sheet.ShowFingerings = (i & 1) == 0;
            }
        });

        for (int i = 0; i < 60; i++)
        {
            sheet.DrawFrame(surface.Canvas, SheetWidth, SheetHeight);
        }

        await toggler;
        sheet.ShowFingerings = true;
        sheet.DrawFrame(surface.Canvas, SheetWidth, SheetHeight);
    }

    [Fact]
    public void FallingNotesRenderer_ShowFingerings_RendersWithAndWithoutNoteNames_WithoutOverlap()
    {
        SongModel song = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 1, // Tall white RH C4 (60), 500ms
            [1] = 3, // Tall black RH F#4 (66), 500ms
            [2] = 5, // Tall white LH G3 (55), 500ms
            [3] = 2  // Short white RH E4 (64), 100ms
        });

        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(song);
        using var _engine = engine;

        using var renderer = new FallingNotesRenderer
        {
            IsDarkTheme = true,
            FallSpeed = 1.0,
            ShowNoteNames = false
        };
        Assert.True(renderer.ShowFingerings);
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // 1. ShowNoteNames = false: compare ShowFingerings true vs false across tall white, tall black, LH, and short blocks.
        renderer.ShowFingerings = true;
        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        using SKBitmap fingeringsOnly = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap plainBlocks = SnapshotBitmap(surface);

        foreach (int pitch in new[] { 60, 66, 55, 64 })
        {
            SKRectI col = GetKeyBlockSearchRect(renderer, pitch);
            int diff = CountDifferingPixels(fingeringsOnly, plainBlocks, col.Left, col.Right, col.Top, col.Bottom);
            Assert.True(diff >= 8, $"Expected fingering pixels on MIDI {pitch} block with ShowNoteNames=false, found {diff}.");
        }

        // 2. ShowNoteNames = true: verify BOTH fingering (upper zone) and note name (lower zone) render cleanly without overlap on tall blocks.
        renderer.ShowNoteNames = true;
        renderer.ShowFingerings = true;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap bothEnabled = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap namesOnly = SnapshotBitmap(surface);

        // Tall white C4 block (start=500ms, dur=500ms, lookahead=2500ms):
        // At 1280x520, hitLineY ~ 405.6, pixelsPerMs ~ 0.1622 => bottomY ~ 324.5, topY ~ 243.4, blockH ~ 81px.
        SKRectI c4Col = GetKeyBlockSearchRect(renderer, 60);
        Assert.True(
            CountDifferingPixels(bothEnabled, namesOnly, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 15,
            "Expected fingering pixels to change tall C4 block when both ShowNoteNames and ShowFingerings are enabled.");

        // Check vertical separation inside the C4 block against plainBlocks (solid fill):
        // Upper band [topY+2 .. topY+26] has fingering, lower band [bottomY-24 .. bottomY-2] has note name,
        // and the middle band [midY-6 .. midY+6] must remain clean solid block fill (zero overlap!).
        (int blockTop, int blockBottom) = FindBlockVerticalSpan(plainBlocks, c4Col.Left + (c4Col.Width / 2), c4Col.Top, c4Col.Bottom);
        int blockHeight = blockBottom - blockTop + 1;
        Assert.True(blockHeight >= 60, $"Expected tall C4 block >= 60px, measured {blockHeight}px.");

        int upperInk = CountDifferingPixels(bothEnabled, plainBlocks, c4Col.Left + 1, c4Col.Right - 1, blockTop + 2, blockTop + 26);
        int middleInk = CountDifferingPixels(bothEnabled, plainBlocks, c4Col.Left + 1, c4Col.Right - 1, blockTop + (blockHeight / 2) - 5, blockTop + (blockHeight / 2) + 5);
        int lowerInk = CountDifferingPixels(bothEnabled, plainBlocks, c4Col.Left + 1, c4Col.Right - 1, blockBottom - 24, blockBottom - 2);

        Assert.True(upperInk >= 12, $"Expected fingering pixels in upper zone of C4 block, found {upperInk}.");
        Assert.Equal(0, middleInk);
        Assert.True(lowerInk >= 12, $"Expected note-name pixels in lower zone of C4 block, found {lowerInk}.");

        // Tall black F#4 block (66) at 1280w is narrower than the widest sharp pitch-class tier ("G#"), so note name is omitted
        // and the fingering centers cleanly inside the black-key block.
        SKRectI fs4Col = GetKeyBlockSearchRect(renderer, 66);
        int blackCenteredInk = CountDifferingPixels(bothEnabled, plainBlocks, fs4Col.Left + 1, fs4Col.Right - 1, fs4Col.Top, fs4Col.Bottom);
        Assert.True(blackCenteredInk >= 8, $"Expected centered fingering pixels on narrow 1280w F#4 block, found {blackCenteredInk}.");

        // At 1920w, black keys are wide enough (~20px) for both fingering (upper) and sharp pitch-class label (lower) with zero overlap.
        const int wideW = 1920;
        using var wideSurface = SKSurface.Create(new SKImageInfo(wideW, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(wideSurface);
        renderer.ShowNoteNames = false;
        renderer.ShowFingerings = false;
        renderer.DrawFrame(wideSurface!.Canvas, wideW, FallingHeight);
        using SKBitmap widePlain = SnapshotBitmap(wideSurface);

        renderer.ShowNoteNames = true;
        renderer.ShowFingerings = true;
        renderer.DrawFrame(wideSurface.Canvas, wideW, FallingHeight);
        using SKBitmap wideBoth = SnapshotBitmap(wideSurface);

        SKRectI wideFs4Col = GetKeyBlockSearchRect(renderer, 66, wideW);
        (int blackTop, int blackBottom) = FindBlockVerticalSpan(widePlain, wideFs4Col.Left + (wideFs4Col.Width / 2), wideFs4Col.Top, wideFs4Col.Bottom);
        int blackHeight = blackBottom - blackTop + 1;
        Assert.True(blackHeight >= 60, $"Expected tall 1920w F#4 block >= 60px, measured {blackHeight}px.");

        int blackUpperInk = CountDifferingPixels(wideBoth, widePlain, wideFs4Col.Left + 1, wideFs4Col.Right - 1, blackTop + 2, blackTop + 26);
        int blackMiddleInk = CountDifferingPixels(wideBoth, widePlain, wideFs4Col.Left + 1, wideFs4Col.Right - 1, blackTop + (blackHeight / 2) - 5, blackTop + (blackHeight / 2) + 5);
        int blackLowerInk = CountDifferingPixels(wideBoth, widePlain, wideFs4Col.Left + 1, wideFs4Col.Right - 1, blackBottom - 24, blackBottom - 2);

        Assert.True(blackUpperInk >= 8, $"Expected fingering pixels in upper zone of 1920w F#4 block, found {blackUpperInk}.");
        Assert.Equal(0, blackMiddleInk);
        Assert.True(blackLowerInk >= 8, $"Expected note-name pixels in lower zone of 1920w F#4 block, found {blackLowerInk}.");

        // Restore 1280w layout and check short E4 block (64, 100ms ~ 16px tall) shows fingering cleanly when both are enabled.
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        SKRectI e4Col = GetKeyBlockSearchRect(renderer, 64);
        int shortDiff = CountDifferingPixels(bothEnabled, plainBlocks, e4Col.Left + 1, e4Col.Right - 1, e4Col.Top, e4Col.Bottom);
        Assert.True(shortDiff >= 8, $"Expected fingering pixels on short E4 block, found {shortDiff}.");
    }

    [Fact]
    public void FallingNotesRenderer_SetEffectiveNoteFingerings_OverridesClearsAndResetsOnSongSwitch()
    {
        SongModel song1 = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 5
        });
        SongModel song2 = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 4
        }) with
        {
            Id = "falling-song-2",
            Title = "Falling Song 2"
        };

        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(song1);
        using var _engine = engine;

        int invalidations = 0;
        using var renderer = new FallingNotesRenderer(() => Interlocked.Increment(ref invalidations))
        {
            IsDarkTheme = true,
            ShowNoteNames = false,
            ShowFingerings = true
        };
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Baseline: renders song1.NoteFingerings ([0]=1, [1]=5).
        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        using SKBitmap initialFromSong = SnapshotBitmap(surface);

        // Render reference with ShowFingerings = false (no fingerings).
        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap noFingeringsRef = SnapshotBitmap(surface);
        renderer.ShowFingerings = true;

        SKRectI c4Col = GetKeyBlockSearchRect(renderer, 60);
        SKRectI fs4Col = GetKeyBlockSearchRect(renderer, 66);
        Assert.True(CountDifferingPixels(initialFromSong, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 8);
        Assert.True(CountDifferingPixels(initialFromSong, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom) >= 8);

        // Override with explicit dictionary ([0]=3 only): C4 changes from 1->3 and F#4 clears.
        int invBeforeOverride = invalidations;
        renderer.SetEffectiveNoteFingerings(new Dictionary<int, byte> { [0] = 3 });
        Assert.True(invalidations > invBeforeOverride);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap overridden = SnapshotBitmap(surface);

        Assert.True(CountDifferingPixels(initialFromSong, overridden, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 5);
        Assert.True(CountDifferingPixels(overridden, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 8);
        Assert.Equal(0, CountDifferingPixels(overridden, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom));

        // Explicit null MUST clear all fingerings even though song1.NoteFingerings is non-null.
        renderer.SetEffectiveNoteFingerings(null);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap clearedByNull = SnapshotBitmap(surface);
        Assert.Equal(0, CountDifferingPixels(clearedByNull, noFingeringsRef, 0, FallingWidth, 0, FallingHeight));

        // Explicit empty dictionary MUST also clear all fingerings unambiguously.
        renderer.SetEffectiveNoteFingerings(new Dictionary<int, byte> { [0] = 2 });
        renderer.SetEffectiveNoteFingerings(new Dictionary<int, byte>());
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap clearedByEmpty = SnapshotBitmap(surface);
        Assert.Equal(0, CountDifferingPixels(clearedByEmpty, noFingeringsRef, 0, FallingWidth, 0, FallingHeight));

        // Switching to song2 resets the override and renders song2.NoteFingerings ([0]=4).
        engine.LoadSong(song2);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(0);
        renderer.NotifySongChanged(song2);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap song2Frame = SnapshotBitmap(surface);

        Assert.True(CountDifferingPixels(song2Frame, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 8);
        Assert.Equal(0, CountDifferingPixels(song2Frame, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom));
    }

    [Fact]
    public void FallingNotesRenderer_SetEffectiveNoteFingerings_AfterEngineLoadWithoutNotifySongChanged_PreservesOverride()
    {
        SongModel song = CreateFallingNotesTestSong(new Dictionary<int, byte> { [0] = 1 });
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue());

        using var renderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = false, ShowFingerings = true };
        renderer.SetEngine(engine); // Engine has no song yet.

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(clock.NowTicks);

        // Caller clears effective fingerings before NotifySongChanged or DrawFrame runs.
        renderer.SetEffectiveNoteFingerings(null);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        using SKBitmap clearedFrame = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap refNoFingerings = SnapshotBitmap(surface);

        Assert.Equal(0, CountDifferingPixels(clearedFrame, refNoFingerings, 0, FallingWidth, 0, FallingHeight));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FallingNotesRenderer_SetEffectiveNoteFingerings_PreLoadNullOrEmpty_ClearsInitialSongFingeringsSymmetrically_AndResetsOnNextSong(
        bool passNull)
    {
        SongModel song1 = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 5
        });
        SongModel song2 = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 4
        }) with
        {
            Id = "preload-song-2",
            Title = "Preload Song 2"
        };

        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(song1);
        using var _engine = engine;

        using var renderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = false, ShowFingerings = true };

        // Call SetEffectiveNoteFingerings(null or empty) BEFORE SetEngine/NotifySongChanged.
        renderer.SetEffectiveNoteFingerings(passNull ? null : new Dictionary<int, byte>());
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        using SKBitmap preLoadCleared = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap refNoFingerings = SnapshotBitmap(surface);

        // Both pre-load null and pre-load empty dict must suppress song1's built-in MusicXML fingerings identically.
        Assert.Equal(0, CountDifferingPixels(preLoadCleared, refNoFingerings, 0, FallingWidth, 0, FallingHeight));

        // Switching to a different song (song2) resets the consumed override and renders song2.NoteFingerings.
        renderer.ShowFingerings = true;
        engine.LoadSong(song2);
        engine.SetMode(PracticeMode.Listen);
        engine.Play();
        engine.Update(0);
        renderer.NotifySongChanged(song2);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap song2Frame = SnapshotBitmap(surface);

        SKRectI c4Col = GetKeyBlockSearchRect(renderer, 60);
        Assert.True(CountDifferingPixels(song2Frame, refNoFingerings, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 8);
    }

    [Fact]
    public void FallingNotesRenderer_SyncSong_ReadsEngineEffectiveNoteFingerings_OnSetEngineSongSwitchClearAndReverseAttach()
    {
        SongModel midiSong = CreateFallingNotesTestSong(noteFingerings: null);
        SongModel musicXmlSong = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 5
        }) with
        {
            Id = "sync-xml-song",
            Title = "Sync MusicXML Song"
        };
        SongModel thirdSong = CreateFallingNotesTestSong(noteFingerings: null) with
        {
            Id = "sync-third-song",
            Title = "Sync Third Song"
        };

        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(midiSong);
        using var _engine = engine;

        // 1. Apply engine fingerings BEFORE SetEngine — renderer must read _engine.EffectiveNoteFingerings without SetEffectiveNoteFingerings.
        engine.SetNoteFingerings(new Dictionary<int, byte>
        {
            [0] = 2,
            [2] = 5
        });

        using var renderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = false, ShowFingerings = true };
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(renderer, surface.Canvas, FallingWidth, FallingHeight));
        using SKBitmap attachedFromEngine = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap noFingeringsRef = SnapshotBitmap(surface);
        renderer.ShowFingerings = true;

        SKRectI c4Col = GetKeyBlockSearchRect(renderer, 60);
        SKRectI fs4Col = GetKeyBlockSearchRect(renderer, 66);
        SKRectI g3Col = GetKeyBlockSearchRect(renderer, 55);
        Assert.True(CountDifferingPixels(attachedFromEngine, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom) >= 8);
        Assert.True(CountDifferingPixels(attachedFromEngine, noFingeringsRef, g3Col.Left, g3Col.Right, g3Col.Top, g3Col.Bottom) >= 8);
        Assert.Equal(0, CountDifferingPixels(attachedFromEngine, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom));

        // 2. Load a MusicXML song and clear fingerings in the engine BEFORE NotifySongChanged — cleared MusicXML must stay suppressed.
        engine.LoadSong(musicXmlSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(0);
        engine.ClearNoteFingerings();
        renderer.NotifySongChanged(musicXmlSong);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap clearedXmlFrame = SnapshotBitmap(surface);
        Assert.Equal(0, CountDifferingPixels(clearedXmlFrame, noFingeringsRef, 0, FallingWidth, 0, FallingHeight));

        // 3. Switch to thirdSong + apply engine fingerings and draw directly without NotifySongChanged or SetEffectiveNoteFingerings.
        engine.LoadSong(thirdSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(0);
        engine.SetNoteFingerings(new Dictionary<int, byte> { [1] = 4 });
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap lazyDrawSyncFrame = SnapshotBitmap(surface);

        Assert.Equal(0, CountDifferingPixels(lazyDrawSyncFrame, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom));
        Assert.True(CountDifferingPixels(lazyDrawSyncFrame, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom) >= 8);

        // 4. Reverse order: NotifySongChanged(thirdSong) on a fresh renderer BEFORE SetEngine(engine) still syncs _engine.EffectiveNoteFingerings.
        using var reverseRenderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = false, ShowFingerings = true };
        reverseRenderer.NotifySongChanged(thirdSong);
        reverseRenderer.SetEngine(engine);
        reverseRenderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap reverseAttachedFrame = SnapshotBitmap(surface);

        Assert.Equal(0, CountDifferingPixels(reverseAttachedFrame, noFingeringsRef, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom));
        Assert.True(CountDifferingPixels(reverseAttachedFrame, noFingeringsRef, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom) >= 8);
    }

    [Fact]
    public void FallingNotesRenderer_InvalidFingeringValues_AreIgnoredCleanly()
    {
        SongModel song = CreateFallingNotesTestSong(noteFingerings: null);
        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(song);
        using var _engine = engine;

        using var renderer = new FallingNotesRenderer
        {
            IsDarkTheme = true,
            ShowNoteNames = false,
            ShowFingerings = true
        };
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        using SKBitmap baseline = SnapshotBitmap(surface);

        // Only invalid values (0, 6, 255, negative key, out-of-range key): must render identically to no fingerings.
        renderer.SetEffectiveNoteFingerings(new Dictionary<int, byte>
        {
            [-1] = 1,
            [0] = 0,
            [1] = 6,
            [2] = 255,
            [999] = 3
        });
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap allInvalid = SnapshotBitmap(surface);
        Assert.Equal(0, CountDifferingPixels(baseline, allInvalid, 0, FallingWidth, 0, FallingHeight));

        // Mixed valid + invalid: only the valid note (index 1, MIDI 66) gets a fingering glyph.
        renderer.SetEffectiveNoteFingerings(new Dictionary<int, byte>
        {
            [0] = 0,
            [1] = 4,
            [2] = 7
        });
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap mixed = SnapshotBitmap(surface);

        SKRectI c4Col = GetKeyBlockSearchRect(renderer, 60);
        SKRectI fs4Col = GetKeyBlockSearchRect(renderer, 66);
        SKRectI g3Col = GetKeyBlockSearchRect(renderer, 55);
        Assert.Equal(0, CountDifferingPixels(baseline, mixed, c4Col.Left, c4Col.Right, c4Col.Top, c4Col.Bottom));
        Assert.True(CountDifferingPixels(baseline, mixed, fs4Col.Left, fs4Col.Right, fs4Col.Top, fs4Col.Bottom) >= 8);
        Assert.Equal(0, CountDifferingPixels(baseline, mixed, g3Col.Left, g3Col.Right, g3Col.Top, g3Col.Bottom));
    }

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(true, "nightsky")]
    [InlineData(false, "desert")]
    public void FallingNotesRenderer_Fingerings_LightDarkAndHighContrast_MeetWcagContrast_AndAllocateZeroBytes(
        bool isDark,
        string contrastMode)
    {
        ContrastColors? contrast = ResolveContrast(contrastMode);
        SongModel song = CreateFallingNotesTestSong(new Dictionary<int, byte>
        {
            [0] = 1,
            [1] = 2,
            [2] = 5,
            [3] = 3
        });
        (PracticeEngine engine, FakePracticeClock _) = CreateListeningEngine(song);
        using var _engine = engine;

        using var renderer = new FallingNotesRenderer
        {
            IsDarkTheme = isDark,
            Contrast = contrast,
            ShowNoteNames = true,
            ShowFingerings = true,
            FallSpeed = 1.0
        };
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Warm up once, then measure steady-state DrawFrame allocations with fingerings + note names active.
        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(renderer, surface.Canvas, FallingWidth, FallingHeight));

        // Toggling ShowFingerings off and back on after warm-up must also allocate 0 managed bytes (pre-cached blobs!).
        renderer.ShowFingerings = false;
        Assert.Equal(0L, MeasureSteadyDrawAlloc(renderer, surface.Canvas, FallingWidth, FallingHeight));
        renderer.ShowFingerings = true;
        Assert.Equal(0L, MeasureSteadyDrawAlloc(renderer, surface.Canvas, FallingWidth, FallingHeight));

        // Compare fingered vs unfingered with ShowNoteNames = false to verify WCAG AA >= 4.5:1 ink contrast on RH & LH blocks.
        renderer.ShowNoteNames = false;
        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap plainBlocks = SnapshotBitmap(surface);

        renderer.ShowFingerings = true;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap fingeredBlocks = SnapshotBitmap(surface);

        foreach (int pitch in new[] { 60, 55 }) // RH white C4 & LH white G3
        {
            SKRectI col = GetKeyBlockSearchRect(renderer, pitch);
            (int blockTop, int blockBottom) = FindBlockVerticalSpan(plainBlocks, col.Left + (col.Width / 2), col.Top, col.Bottom);
            SKColor surfaceColor = plainBlocks.GetPixel(col.Left + (col.Width / 2), blockTop + 4);

            double maxContrast = 0.0;
            int highContrastPixels = 0;
            for (int y = blockTop + 2; y <= blockBottom - 2; y++)
            {
                for (int x = col.Left + 1; x <= col.Right - 1; x++)
                {
                    SKColor fg = fingeredBlocks.GetPixel(x, y);
                    SKColor bg = plainBlocks.GetPixel(x, y);
                    if (fg == bg)
                    {
                        continue;
                    }
                    double ratio = ContrastColors.ContrastRatio(fg, surfaceColor);
                    if (ratio > maxContrast)
                    {
                        maxContrast = ratio;
                    }
                    if (ratio >= 4.5)
                    {
                        highContrastPixels++;
                    }
                }
            }

            Assert.True(
                highContrastPixels >= 4 && maxContrast >= 4.5,
                $"Expected >= 4.5:1 WCAG AA fingering ink on MIDI {pitch} (dark={isDark}, contrast={contrastMode}), maxRatio={maxContrast:F2}, highContrastPixels={highContrastPixels}.");
        }
    }

    [Fact]
    public void FallingNotesRenderer_MissedBlockWithFingering_PreservesMissCrossAndRendersAboveWithZeroAlloc()
    {
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue());
        var song = new SongModel(
            Id: "missed-fingering",
            Title: "Missed Fingering",
            FilePath: "missed-fingering.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 1, 0, 64.0, 64, 64, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 64, 100, 0, 1440, 0.0, 1500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 2400, 0.0, 2500.0, 4, 4)])
        {
            NoteFingerings = new Dictionary<int, byte> { [0] = 3 }
        };

        engine.LoadSong(song);
        engine.SetMode(PracticeMode.PlayAlong);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(320.0);
        engine.Update(clock.NowTicks);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.NoteGrades[0]);

        using var renderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = true, ShowFingerings = true };
        renderer.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(FallingWidth, FallingHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        renderer.DrawFrame(surface!.Canvas, FallingWidth, FallingHeight);
        Assert.Equal(0L, MeasureSteadyDrawAlloc(renderer, surface.Canvas, FallingWidth, FallingHeight));
        using SKBitmap withFingering = SnapshotBitmap(surface);

        renderer.ShowFingerings = false;
        renderer.DrawFrame(surface.Canvas, FallingWidth, FallingHeight);
        using SKBitmap withoutFingering = SnapshotBitmap(surface);

        (float x, float w, float hitLineY) = renderer.GetKeyColumnForTest(64);
        int left = (int)MathF.Floor(x) + 1;
        int right = (int)MathF.Ceiling(x + w) - 1;
        int missZoneTop = (int)MathF.Floor(hitLineY - Math.Min(w - 2f, 18f));

        // Miss cross region at the bottom of the missed block must remain 100% untouched by fingering rendering.
        Assert.Equal(0, CountDifferingPixels(withFingering, withoutFingering, left, right, missZoneTop, (int)MathF.Floor(hitLineY)));

        // Above the miss cross region, fingering pixels must appear cleanly.
        Assert.True(CountDifferingPixels(withFingering, withoutFingering, left, right, 0, missZoneTop - 1) >= 10);
    }

    [Fact]
    public void WinUiControls_ExposeExpectedPublicFingeringDependencyPropertiesAndMethods()
    {
        FieldInfo? sheetDp = typeof(SheetMusicControl).GetField("ShowFingeringsProperty", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(sheetDp);
        Assert.Equal(typeof(DependencyProperty), sheetDp!.FieldType);
        Assert.True(sheetDp.IsInitOnly);

        PropertyInfo? sheetProp = typeof(SheetMusicControl).GetProperty(nameof(SheetMusicControl.ShowFingerings), BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(sheetProp);
        Assert.Equal(typeof(bool), sheetProp!.PropertyType);
        Assert.True(sheetProp.CanRead && sheetProp.CanWrite);

        FieldInfo? fallingDp = typeof(FallingNotesControl).GetField("ShowFingeringsProperty", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(fallingDp);
        Assert.Equal(typeof(DependencyProperty), fallingDp!.FieldType);
        Assert.True(fallingDp.IsInitOnly);

        PropertyInfo? fallingProp = typeof(FallingNotesControl).GetProperty(nameof(FallingNotesControl.ShowFingerings), BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(fallingProp);
        Assert.Equal(typeof(bool), fallingProp!.PropertyType);
        Assert.True(fallingProp.CanRead && fallingProp.CanWrite);

        MethodInfo? setEffective = typeof(FallingNotesControl).GetMethod(
            nameof(FallingNotesControl.SetEffectiveNoteFingerings),
            BindingFlags.Public | BindingFlags.Instance,
            [typeof(IReadOnlyDictionary<int, byte>)]);
        Assert.NotNull(setEffective);
    }

    private static ContrastColors? ResolveContrast(string mode) => mode switch
    {
        "nightsky" => ContrastColors.NightSky,
        "desert" => ContrastColors.Desert,
        _ => null
    };

    private static SongModel CreateGrandStaffFingeredSong(IReadOnlyDictionary<int, byte>? noteFingerings) =>
        new(
            Id: "sheet-fingering-toggle",
            Title: "Sheet Fingering Toggle",
            FilePath: "sheet-fingering-toggle.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 4000.0,
            TotalTicks: 3840,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 3, 0, 68.0, 64, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 0, 48.0, 43, 52, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 64, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 67, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(2, 0, 0, 72, 100, 1920, 480, 2000.0, 500.0, HandAssignment.Right),
                new SongNote(3, 1, 0, 43, 100, 0, 480, 0.0, 500.0, HandAssignment.Left),
                new SongNote(4, 1, 0, 52, 100, 480, 480, 500.0, 500.0, HandAssignment.Left)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars:
            [
                new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4),
                new BarMarker(2, 1920, 1920, 2000.0, 4000.0, 4, 4)
            ])
        {
            NoteFingerings = noteFingerings
        };

    private static SongModel CreateFallingNotesTestSong(IReadOnlyDictionary<int, byte>? noteFingerings) =>
        new(
            Id: "falling-fingering-test",
            Title: "Falling Fingering Test",
            FilePath: "falling-fingering-test.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2500.0,
            TotalTicks: 2400,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 3, 0, 63.0, 60, 66, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 0, 55.0, 55, 55, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 60, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 66, 100, 480, 480, 500.0, 500.0, HandAssignment.Right),
                new SongNote(2, 1, 0, 55, 100, 480, 480, 500.0, 500.0, HandAssignment.Left),
                new SongNote(3, 0, 0, 64, 100, 480, 96, 500.0, 100.0, HandAssignment.Right)
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: [new BarMarker(1, 0, 2400, 0.0, 2500.0, 4, 4)])
        {
            NoteFingerings = noteFingerings
        };

    private static (PracticeEngine Engine, FakePracticeClock Clock) CreateListeningEngine(SongModel song)
    {
        var clock = new FakePracticeClock();
        var engine = new PracticeEngine(clock, new MidiInputQueue());
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(clock.NowTicks);
        return (engine, clock);
    }

    private static SKRectI GetKeyBlockSearchRect(FallingNotesRenderer renderer, int pitch, int canvasWidth = FallingWidth)
    {
        (float x, float w, float hitLineY) = renderer.GetKeyColumnForTest(pitch);
        int left = Math.Max(0, (int)MathF.Floor(x + 1f));
        int right = Math.Min(canvasWidth - 1, (int)MathF.Ceiling(x + w - 1f));
        int bottom = Math.Max(1, (int)MathF.Floor(hitLineY) - 2);
        return new SKRectI(left, 2, right, bottom);
    }

    private static (int Top, int Bottom) FindBlockVerticalSpan(SKBitmap plainBlocks, int sampleX, int minY, int maxY)
    {
        SKColor bg = plainBlocks.GetPixel(sampleX, minY);
        int top = -1;
        int bottom = -1;
        for (int y = minY; y <= maxY; y++)
        {
            SKColor c = plainBlocks.GetPixel(sampleX, y);
            if (ColorDistance(c, bg) > 25)
            {
                if (top < 0)
                {
                    top = y;
                }
                bottom = y;
            }
        }
        Assert.True(top >= 0 && bottom > top, $"Could not locate falling note block at x={sampleX}.");
        return (top, bottom);
    }

    private static long MeasureSteadyDrawAlloc(SheetMusicRenderer renderer, SKCanvas canvas, float width, float height)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        renderer.DrawFrame(canvas, width, height);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static long MeasureSteadyDrawAlloc(FallingNotesRenderer renderer, SKCanvas canvas, float width, float height)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        renderer.DrawFrame(canvas, width, height);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static SKBitmap SnapshotBitmap(SKSurface surface)
    {
        using SKImage img = surface.Snapshot();
        return SKBitmap.FromImage(img);
    }

    private static int CountDifferingPixels(SKBitmap a, SKBitmap b, int minX, int maxX, int minY, int maxY)
    {
        int x0 = Math.Max(0, minX);
        int x1 = Math.Min(Math.Min(a.Width, b.Width) - 1, maxX);
        int y0 = Math.Max(0, minY);
        int y1 = Math.Min(Math.Min(a.Height, b.Height) - 1, maxY);
        int diff = 0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                if (a.GetPixel(x, y) != b.GetPixel(x, y))
                {
                    diff++;
                }
            }
        }
        return diff;
    }

    private static int ColorDistance(SKColor a, SKColor b) =>
        Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
}
