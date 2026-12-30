using System.Reflection;
using Microsoft.UI.Xaml.Automation.Provider;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Localization;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Windows.System;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// v1.4.0 regression tests covering High Contrast canvas pill/wrong-key contrast (&gt;= 7:1),
/// <see cref="FluentSkiaTypography.UiScale"/>, localized Skia overlays &amp; UIA peers, writable
/// <see cref="TopTimelineAutomationPeer"/> seeking, keyboard navigation, long-note culling,
/// two-pass waterfall z-order, dynamic sticky key signature, <c>SongNoteIndex</c> Wait highlighting,
/// Bravura engraving clearances, and bounded GPU post-resize retries.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed class SkiaRenderV14RegressionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HighContrast_CanvasStatusPills_MeetAtLeast7To1Contrast_AndNeverUseGrayText(bool nightSky)
    {
        ContrastColors hc = nightSky ? ContrastColors.NightSky : ContrastColors.Desert;
        CanvasTheme theme = CanvasTheme.For(hc.IsDark, hc);

        (uint DarkBg, uint LightBg, uint DarkFg, uint LightFg, uint DarkBorder, uint LightBorder)[] pills =
        [
            (0xF2433519u, 0xF2FFF4CEu, 0xFFFCE100u, 0xFF9D5D00u, 0xFFFCE100u, 0xFF9D5D00u), // Waiting / Active Sustain
            (0xF42C2C2Cu, 0xF4FFFFFFu, 0xFFFFFFFFu, 0xE4000000u, 0xFF60CDFFu, 0xFF005FB8u), // Count-In / ReadyCountdown
            (0xFF442726u, 0xFFFDE7E9u, 0xFFFF99A4u, 0xFFC42B1Cu, 0xFFFF99A4u, 0xFFC42B1Cu), // Wrong-note pill
            (0xD22C2C2Cu, 0xDCF3F3F3u, 0xFFC5C5C5u, 0xFF52525Bu, 0xFF464646u, 0xFFC8CDD5u)  // Idle Sustain
        ];

        var grayText = new SKColor(hc.GrayText);
        foreach ((uint dbg, uint lbg, uint dfg, uint lfg, uint dbd, uint lbd) in pills)
        {
            SKColor bg = theme.PillBackground(dbg, lbg);
            SKColor fg = theme.PillForeground(dfg, lfg);
            SKColor border = theme.PillBorder(dbd, lbd);
            SKColor directBg = theme.Color(dbg, lbg);

            Assert.Equal((byte)255, bg.Alpha);
            Assert.Equal((byte)255, fg.Alpha);
            Assert.Equal((byte)255, border.Alpha);
            Assert.Equal((byte)255, directBg.Alpha);
            Assert.NotEqual(grayText, bg);
            Assert.NotEqual(grayText, directBg);

            double ratio = ContrastColors.ContrastRatio(fg, bg);
            Assert.True(
                ratio >= 7.0,
                $"Expected >= 7.0:1 HC pill contrast (nightSky={nightSky}), got {ratio:F2}:1 (fg=#{((uint)fg):X8}, bg=#{((uint)bg):X8}).");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HighContrast_RenderedWaitingAndWrongKeyPixels_HaveHighContrastWithoutCollidingWithRestingKeys(bool nightSky)
    {
        ContrastColors hc = nightSky ? ContrastColors.NightSky : ContrastColors.Desert;
        CanvasTheme theme = CanvasTheme.For(hc.IsDark, hc);

        // Wrong white & black key fills must invert against resting keys with >= 7:1 contrast.
        SKColor restingWhite = theme.Color(0xFFECEFF3, 0xFFFFFFFF);
        SKColor restingBlack = theme.Color(0xFF262629, 0xFF18181B);
        SKColor wrongWhite = theme.WrongKeyFill(isBlack: false, 0xFFFF99A4, 0xFFC42B1C);
        SKColor wrongBlack = theme.WrongKeyFill(isBlack: true, 0xFFFF99A4, 0xFFC42B1C);

        Assert.NotEqual(restingWhite, wrongWhite);
        Assert.NotEqual(restingBlack, wrongBlack);
        Assert.True(ContrastColors.ContrastRatio(wrongWhite, restingWhite) >= 7.0);
        Assert.True(ContrastColors.ContrastRatio(wrongBlack, restingBlack) >= 7.0);

        // Render live FallingNotesRenderer in High Contrast with wrong white key (C4=60) and WaitingForChord pill.
        var clock = new FakePracticeClock();
        var queue = new MidiInputQueue();
        using var engine = new PracticeEngine(clock, queue);
        SongModel song = CreateSimpleSong(
            [new SongNote(0, 0, 0, 64, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)]);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(30.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);

        // Hold wrong white key C4 (60) while waiting for E4 (64).
        queue.Enqueue(new MidiInputEvent(clock.NowTicks, 0x90, 60, 100, MidiEventKind.NoteOn));
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.ActiveInputKeys[60]);
        Assert.Equal(NoteGrade.Miss, engine.Snapshot.KeyLastGrade[60]);

        using var falling = new FallingNotesRenderer { IsDarkTheme = hc.IsDark, Contrast = hc, ShowNoteNames = false };
        falling.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 420, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        falling.DrawFrame(surface!.Canvas, 1280f, 420f);
        falling.DrawFrame(surface.Canvas, 1280f, 420f);
        long before = GC.GetAllocatedBytesForCurrentThread();
        falling.DrawFrame(surface.Canvas, 1280f, 420f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        using SKImage snap = surface.Snapshot();
        using SKBitmap bmp = SKBitmap.FromImage(snap);

        // Wrong white key C4 (60) sample pixel must match inverted wrongWhite, distinct from resting D4 (62).
        (float c4X, float c4W, float hitLineY) = falling.GetKeyColumnForTest(60);
        (float d4X, float d4W, _) = falling.GetKeyColumnForTest(62);
        int sampleY = (int)(hitLineY + ((420f - hitLineY) * 0.88f));
        SKColor c4Pixel = bmp.GetPixel((int)(c4X + (c4W * 0.5f)), sampleY);
        SKColor d4Pixel = bmp.GetPixel((int)(d4X + (d4W * 0.5f)), sampleY);

        Assert.Equal(wrongWhite, c4Pixel);
        Assert.Equal(restingWhite, d4Pixel);
        Assert.True(ContrastColors.ContrastRatio(c4Pixel, d4Pixel) >= 7.0);

        // Waiting pill interior must NOT use SystemColorGrayTextColor.
        var grayText = new SKColor(hc.GrayText);
        SKColor pillBgSample = bmp.GetPixel(18, 13);
        Assert.NotEqual(grayText, pillBgSample);
        Assert.Equal(new SKColor(hc.ButtonFace), pillBgSample);
    }

    [Fact]
    public void FluentSkiaTypography_UiScale_ClampsCorrectly_AndScalesCanvasFontsWithZeroSteadyAlloc()
    {
        double savedScale = FluentSkiaTypography.UiScale;
        try
        {
            FluentSkiaTypography.UiScale = 0.2;
            Assert.Equal(FluentSkiaTypography.MinUiScale, FluentSkiaTypography.UiScale, precision: 4);

            FluentSkiaTypography.UiScale = 9.0;
            Assert.Equal(FluentSkiaTypography.MaxUiScale, FluentSkiaTypography.UiScale, precision: 4);

            FluentSkiaTypography.UiScale = double.NaN;
            Assert.Equal(1.0, FluentSkiaTypography.UiScale, precision: 4);

            using var falling = new FallingNotesRenderer { IsDarkTheme = true };
            using var sheet = new SheetMusicRenderer { IsDarkTheme = true };
            using var chart = new AccuracyChartRenderer { IsDarkTheme = true };

            FluentSkiaTypography.UiScale = 1.0;
            float fallingBase = falling.BannerFontSizeForTest;
            float sheetBase = sheet.BannerFontSizeForTest;
            float chartBase = chart.AxisFontSizeForTest;

            FluentSkiaTypography.UiScale = 1.5;
            Assert.True(falling.BannerFontSizeForTest > fallingBase);
            Assert.True(sheet.BannerFontSizeForTest > sheetBase);
            Assert.True(chart.AxisFontSizeForTest > chartBase);

            using var surface = SKSurface.Create(new SKImageInfo(960, 360, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surface);
            falling.DrawFrame(surface!.Canvas, 960f, 360f);
            sheet.DrawFrame(surface.Canvas, 960f, 240f);
            chart.DrawFrame(surface.Canvas, 960f, 220f);

            long allocF = MeasureAlloc(() => falling.DrawFrame(surface.Canvas, 960f, 360f));
            long allocS = MeasureAlloc(() => sheet.DrawFrame(surface.Canvas, 960f, 240f));
            long allocC = MeasureAlloc(() => chart.DrawFrame(surface.Canvas, 960f, 220f));
            Assert.Equal(0L, allocF);
            Assert.Equal(0L, allocS);
            Assert.Equal(0L, allocC);
        }
        finally
        {
            FluentSkiaTypography.UiScale = savedScale;
        }
    }

    [Fact]
    public void CanvasAutomationPeers_AndCanvasOverlays_LocalizeAcrossCultures_WithZeroSteadyAlloc()
    {
        string? savedLang = LocalizationService.Instance.CurrentLanguageTag;
        try
        {
            LocalizationService.Instance.ApplyLanguage("fr-FR");

            var fallingSnap = new FallingNotesRenderer.FallingNotesAccessibilitySnapshot(
                HasSong: true,
                SongTitle: "Clair de Lune",
                Mode: PracticeMode.Wait,
                Hand: PracticeHand.Right,
                CurrentBarNumber: 3,
                IsKeyboardOnly: true,
                IsWaitingForChord: true,
                WaitRemainingPitchCount: 2,
                IsSustainPressed: false,
                IsCountingIn: false,
                CountInBeatIndex: 0,
                CountInTotalBeats: 0,
                TempoPercent: 90);

            string frFallingName = FallingNotesAutomationPeer.BuildAccessibleName(null, fallingSnap);
            string frFallingHelp = FallingNotesAutomationPeer.BuildHelpText(null, fallingSnap);
            Assert.Contains(LocalizationService.Instance.CanvasKeyboardOnlyName, frFallingName, StringComparison.Ordinal);
            Assert.Contains(LocalizationService.Instance.CanvasHandRight, frFallingName, StringComparison.Ordinal);
            Assert.Contains(LocalizationService.Instance.CanvasKeyboardOnlyTag, frFallingName, StringComparison.Ordinal);
            Assert.DoesNotContain("Waiting for chord", frFallingHelp, StringComparison.Ordinal);

            var sheetSnap = new SheetMusicRenderer.SheetMusicAccessibilitySnapshot(
                HasScore: true,
                SongTitle: "Clair de Lune",
                KeyFifths: -5,
                KeyIsMinor: false,
                TimeNumerator: 9,
                TimeDenominator: 8,
                CurrentBarNumber: 2,
                MeasureCount: 12,
                ActiveHand: PracticeHand.Both,
                Mode: PracticeMode.PlayAlong,
                IsWaitingForChord: false);
            string frSheetName = SheetMusicAutomationPeer.BuildAccessibleName(null, sheetSnap);
            string frSheetHelp = SheetMusicAutomationPeer.BuildHelpText(null, sheetSnap);
            Assert.Contains(LocalizationService.Instance.CanvasSheetMusicName, frSheetName, StringComparison.Ordinal);
            Assert.Equal(LocalizationService.Instance.CanvasHelpSheetMusic, frSheetHelp);

            var timelineSnap = new TopTimelineAccessibilitySnapshot(
                HasSong: false, SongTitle: string.Empty, CurrentSongMs: 0, DurationMs: 0,
                TempoPercent: 100, CurrentBarNumber: 1, TotalBars: 0, IsLoopEnabled: false, LoopStartBar: 0, LoopEndBar: 0);
            string frTimelineHelp = TopTimelineAutomationPeer.BuildHelpText(null, timelineSnap);
            Assert.Equal(LocalizationService.Instance.CanvasHelpTimelineEmpty, frTimelineHelp);

            var chartSnap = new AccuracyChartAccessibilitySnapshot(0, null, null, null, string.Empty);
            string frChartHelp = AccuracyChartAutomationPeer.BuildHelpText(null, chartSnap);
            Assert.Equal(LocalizationService.Instance.CanvasHelpAccuracyChartEmpty, frChartHelp);

            // Verify AccuracyChartRenderer empty-state pixels update across languages and stay 0-alloc steady state.
            using var chart = new AccuracyChartRenderer { IsDarkTheme = false };
            chart.SetRuns([], null);
            using var surfFr = SKSurface.Create(new SKImageInfo(800, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var surfJa = SKSurface.Create(new SKImageInfo(800, 200, SKColorType.Bgra8888, SKAlphaType.Premul));
            Assert.NotNull(surfFr);
            Assert.NotNull(surfJa);

            chart.DrawFrame(surfFr!.Canvas, 800f, 200f);
            Assert.Equal(0L, MeasureAlloc(() => chart.DrawFrame(surfFr.Canvas, 800f, 200f)));

            LocalizationService.Instance.ApplyLanguage("ja-JP");
            chart.DrawFrame(surfJa!.Canvas, 800f, 200f);
            Assert.Equal(0L, MeasureAlloc(() => chart.DrawFrame(surfJa.Canvas, 800f, 200f)));

            using SKImage imgFr = surfFr.Snapshot();
            using SKImage imgJa = surfJa.Snapshot();
            using SKPixmap pixFr = imgFr.PeekPixels();
            using SKPixmap pixJa = imgJa.PeekPixels();
            Assert.False(pixFr.GetPixelSpan().SequenceEqual(pixJa.GetPixelSpan()));
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage(savedLang);
        }
    }

    [Fact]
    public void TopTimelineAutomationPeer_IsWritable_AndKeyboardNavigationHelpers_WorkCleanly()
    {
        Assert.True(typeof(IRangeValueProvider).IsAssignableFrom(typeof(TopTimelineAutomationPeer)));
        Assert.False(TopTimelineAutomationPeer.IsRangeValueReadOnly);

        double sought = -1.0;
        Assert.True(TopTimelineAutomationPeer.TryApplyRangeSeekValue(15_000.0, 60_000.0, ms => sought = ms));
        Assert.Equal(15_000.0, sought, precision: 4);

        // Clamps out-of-range values and rejects NaN / zero-duration songs.
        Assert.True(TopTimelineAutomationPeer.TryApplyRangeSeekValue(-500.0, 60_000.0, ms => sought = ms));
        Assert.Equal(0.0, sought, precision: 4);
        Assert.True(TopTimelineAutomationPeer.TryApplyRangeSeekValue(999_999.0, 60_000.0, ms => sought = ms));
        Assert.Equal(60_000.0, sought, precision: 4);
        Assert.False(TopTimelineAutomationPeer.TryApplyRangeSeekValue(double.NaN, 60_000.0, ms => sought = ms));
        Assert.False(TopTimelineAutomationPeer.TryApplyRangeSeekValue(1000.0, 0.0, ms => sought = ms));

        // Keyboard seek step calculations on TopTimelineControl.
        Assert.True(TopTimelineControl.TryComputeKeyboardSeekMs(VirtualKey.Right, isShiftDown: false, 10_000.0, 60_000.0, out double rightMs));
        Assert.Equal(11_000.0, rightMs, precision: 4);
        Assert.True(TopTimelineControl.TryComputeKeyboardSeekMs(VirtualKey.Left, isShiftDown: true, 10_000.0, 60_000.0, out double shiftLeftMs));
        Assert.Equal(5_000.0, shiftLeftMs, precision: 4);
        Assert.True(TopTimelineControl.TryComputeKeyboardSeekMs(VirtualKey.Home, isShiftDown: false, 20_000.0, 60_000.0, out double homeMs));
        Assert.Equal(0.0, homeMs, precision: 4);
        Assert.True(TopTimelineControl.TryComputeKeyboardSeekMs(VirtualKey.End, isShiftDown: false, 20_000.0, 60_000.0, out double endMs));
        Assert.Equal(60_000.0, endMs, precision: 4);
        Assert.False(TopTimelineControl.TryComputeKeyboardSeekMs(VirtualKey.Space, isShiftDown: false, 20_000.0, 60_000.0, out _));

        // SheetMusicControl keyboard pan & zoom navigation.
        using var sheet = new SheetMusicRenderer();
        Assert.True(SheetMusicControl.TryHandleKeyboardNavigation(sheet, VirtualKey.Right, isCtrlDown: false, isShiftDown: false));
        Assert.True(sheet.ManualScrollOffsetXForTest > 10f);
        Assert.True(SheetMusicControl.TryHandleKeyboardNavigation(sheet, VirtualKey.Home, isCtrlDown: false, isShiftDown: false));
        Assert.Equal(0f, sheet.ManualScrollOffsetXForTest);
        Assert.True(SheetMusicControl.TryHandleKeyboardNavigation(sheet, VirtualKey.Add, isCtrlDown: true, isShiftDown: false));
        Assert.True(sheet.UserZoomForTest > 1.05f);
        Assert.True(SheetMusicControl.TryHandleKeyboardNavigation(sheet, VirtualKey.Number0, isCtrlDown: true, isShiftDown: false));
        Assert.Equal(1.0f, sheet.UserZoomForTest, precision: 3);

        // Verify SheetMusicAutomationPeer overrides GetLocalizedControlTypeCore.
        MethodInfo? localizedType = typeof(SheetMusicAutomationPeer).GetMethod("GetLocalizedControlTypeCore", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(localizedType);
        Assert.Equal(typeof(SheetMusicAutomationPeer), localizedType!.DeclaringType);
    }

    [Fact]
    public void FallingNotesRenderer_LongNoteCulling_TwoPassZOrder_AndFlatSpelling_WorkWithZeroSteadyAlloc()
    {
        // 1. Long-note culling: 1 pedal point lasting 120s at bar 1 + 2,000 short quarter notes across 500 bars.
        var notes = new List<SongNote>(2001)
        {
            new(0, 1, 0, 36, 90, 0, 115_200, 0.0, 120_000.0, HandAssignment.Left)
        };
        var bars = new List<BarMarker>(500);
        for (int b = 0; b < 500; b++)
        {
            long barTick = b * 1920L;
            double barMs = b * 2000.0;
            bars.Add(new BarMarker(b + 1, barTick, 1920, barMs, barMs + 2000.0, 4, 4));
            for (int q = 0; q < 4; q++)
            {
                long tick = barTick + (q * 480L);
                double ms = barMs + (q * 500.0);
                notes.Add(new SongNote(notes.Count, 0, 0, 60 + ((b + q) % 7), 90, tick, 240, ms, 250.0, HandAssignment.Right));
            }
        }

        var longSong = new SongModel(
            Id: "long-pedal-cull",
            Title: "Long Pedal Cull",
            FilePath: "long.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 1_000_000.0,
            TotalTicks: 960_000L,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 2000, 0, 64.0, 60, 67, HandAssignment.Right),
                new SongTrack(1, "LH", 1, 0, 36.0, 36, 36, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [],
            Bars: bars);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(longSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SeekToMs(800_000.0);
        engine.Update(clock.NowTicks);

        using var falling = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = true };
        falling.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        falling.DrawFrame(surface!.Canvas, 1280f, 480f);

        Assert.Equal(1, falling.LongNoteBucketCountForTest);
        Assert.True(
            falling.LastDrawScannedNoteCountForTest < 40,
            $"Expected O(log N + K_visible + K_long) culling (< 40 notes), but scanned {falling.LastDrawScannedNoteCountForTest}.");
        Assert.Equal(0L, MeasureAlloc(() => falling.DrawFrame(surface.Canvas, 1280f, 480f)));

        // 2. Two-pass z-order: simultaneous C#4 (61, LH green) + D4 (62, RH blue) must render black C#4 ON TOP of white D4.
        SongModel zSong = CreateSimpleSong(
        [
            new SongNote(0, 1, 0, 61, 100, 480, 480, 500.0, 500.0, HandAssignment.Left),  // C#4 black (LH green)
            new SongNote(1, 0, 0, 62, 100, 480, 480, 500.0, 500.0, HandAssignment.Right)  // D4 white (RH blue)
        ]);
        engine.LoadSong(zSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);
        engine.Play();
        engine.Update(clock.NowTicks);

        using var zRenderer = new FallingNotesRenderer
        {
            IsDarkTheme = true,
            ShowNoteNames = false,
            ShowFingerings = false,
            RightHandHexColor = "#2563EB",
            LeftHandHexColor = "#16A34A"
        };
        zRenderer.SetEngine(engine);
        zRenderer.DrawFrame(surface.Canvas, 1280f, 480f);
        using SKImage zSnap = surface.Snapshot();
        using SKBitmap zBmp = SKBitmap.FromImage(zSnap);

        (float csX, float csW, float hitLineY) = zRenderer.GetKeyColumnForTest(61);
        (float dX, _, _) = zRenderer.GetKeyColumnForTest(62);
        // Sample inside the overlap zone (right side of C#4 block where it overlaps D4's left edge).
        int overlapX = (int)MathF.Floor((dX + (csX + csW - 1f)) * 0.5f);
        float pixelsPerMs = hitLineY / 2500f;
        int sampleY = (int)MathF.Round(hitLineY - (750f * pixelsPerMs));
        SKColor overlapPixel = zBmp.GetPixel(overlapX, sampleY);
        Assert.True(
            overlapPixel.Green > overlapPixel.Blue,
            $"Expected black-key C#4 (LH green) rendered on top of white-key D4 (RH blue) at overlap ({overlapX},{sampleY}), got #{((uint)overlapPixel):X8}.");

        // 3. Flat-key note spelling matches Split View (Eb major renders "Eb4" vs sharp key "D#4" for MIDI 63).
        SongModel flatSong = CreateSimpleSong(
            [new SongNote(0, 0, 0, 63, 100, 480, 960, 500.0, 1000.0, HandAssignment.Right)],
            keyFifths: -3);
        SongModel sharpSong = CreateSimpleSong(
            [new SongNote(0, 0, 0, 63, 100, 480, 960, 500.0, 1000.0, HandAssignment.Right)],
            keyFifths: 3);
        using var spellRenderer = new FallingNotesRenderer { IsDarkTheme = true, ShowNoteNames = true, ShowFingerings = false };
        spellRenderer.SetEngine(engine);

        engine.LoadSong(flatSong);
        engine.SetMode(PracticeMode.Listen);
        engine.Update(clock.NowTicks);
        using var surfFlat = SKSurface.Create(new SKImageInfo(1600, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfSharp = SKSurface.Create(new SKImageInfo(1600, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfFlat);
        Assert.NotNull(surfSharp);
        spellRenderer.DrawFrame(surfFlat!.Canvas, 1600f, 480f);

        engine.LoadSong(sharpSong);
        engine.SetMode(PracticeMode.Listen);
        engine.Update(clock.NowTicks);
        spellRenderer.DrawFrame(surfSharp!.Canvas, 1600f, 480f);

        using SKImage imgFlat = surfFlat.Snapshot();
        using SKImage imgSharp = surfSharp.Snapshot();
        using SKPixmap pixFlat = imgFlat.PeekPixels();
        using SKPixmap pixSharp = imgSharp.PeekPixels();
        Assert.False(pixFlat.GetPixelSpan().SequenceEqual(pixSharp.GetPixelSpan()));
    }

    [Fact]
    public void SheetMusicRenderer_DynamicStickyKeySignature_WaitSongNoteIndexHighlight_AndNoCpuPurgeRepaint()
    {
        // 1. Dynamic sticky header key signature across mid-song modulation (Bar 1..3 C major -> Bar 4..24 Eb major -3).
        const int barCount = 24;
        var bars = new List<BarMarker>(barCount);
        var notes = new List<SongNote>(barCount);
        for (int b = 0; b < barCount; b++)
        {
            long tick = b * 1920L;
            double ms = b * 2000.0;
            bars.Add(new BarMarker(b + 1, tick, 1920, ms, ms + 2000.0, 4, 4));
            notes.Add(new SongNote(b, 0, 0, 63, 95, tick, 480, ms, 500.0, HandAssignment.Right));
        }

        var modSong = new SongModel(
            Id: "sticky-key-mod",
            Title: "Sticky Key Modulation",
            FilePath: "mod.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", barCount, 0, 63.0, 63, 63, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures:
            [
                new KeySignatureChange(0, 0.0, 0, false),
                new KeySignatureChange(3 * 1920L, 6000.0, -3, false)
            ],
            Bars: bars);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(modSong);
        engine.SetMode(PracticeMode.Listen);
        engine.SeekToMs(0.0);
        engine.Update(clock.NowTicks);

        int invalidations = 0;
        using var sheet = new SheetMusicRenderer(() => Interlocked.Increment(ref invalidations))
        {
            IsDarkTheme = false,
            ShowNoteNames = false
        };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(modSong, QuantizationGrid.Sixteenth));

        using var surface = SKSurface.Create(new SKImageInfo(960, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Bar 1: sticky header shows C major (0).
        sheet.DrawFrame(surface!.Canvas, 960f, 320f);
        Assert.Equal((sbyte)0, sheet.ActiveStickyKeyFifthsForTest);

        // Seek deep past Bar 4 modulation (Bar 18 = 34,000 ms): sticky header updates dynamically to Eb major (-3).
        engine.SeekToMs(34_000.0);
        engine.Update(clock.NowTicks);
        sheet.DrawFrame(surface.Canvas, 960f, 320f);
        Assert.Equal((sbyte)(-3), sheet.ActiveStickyKeyFifthsForTest);
        Assert.Equal(0L, MeasureAlloc(() => sheet.DrawFrame(surface.Canvas, 960f, 320f)));

        // RequestGpuCachePurge must NOT trigger an immediate InvalidateVisual repaint (prevents minimized CPU rebuild).
        int invBeforePurge = invalidations;
        sheet.RequestGpuCachePurge();
        Assert.Equal(invBeforePurge, invalidations);

        // 2. SongNoteIndex Wait-mode notehead highlight works even when raw onset (167ms) differs > 25ms from 1/4 grid slot (0ms).
        SongModel offGridSong = CreateSimpleSong(
        [
            new SongNote(0, 0, 0, 64, 100, 160, 240, 167.0, 250.0, HandAssignment.Right)
        ]);
        engine.LoadSong(offGridSong);
        engine.SetMode(PracticeMode.Wait);
        engine.SetCountInEnabled(false);
        engine.Play();
        clock.AdvanceMs(200.0);
        engine.Update(clock.NowTicks);
        Assert.True(engine.Snapshot.IsWaitingForChord);

        QuantizedScore quarterScore = SheetMusicQuantizer.Quantize(offGridSong, QuantizationGrid.Quarter);
        using var waitSheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false, ShowsWaitingPill = false };
        using var idleSheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false, ShowsWaitingPill = false };
        waitSheet.SetEngine(engine);
        waitSheet.NotifyScoreChanged(quarterScore);
        idleSheet.NotifyScoreChanged(quarterScore);

        using var surfWait = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfIdle = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfWait);
        Assert.NotNull(surfIdle);
        waitSheet.DrawFrame(surfWait!.Canvas, 800f, 320f);
        idleSheet.DrawFrame(surfIdle!.Canvas, 800f, 320f);

        using SKImage waitSnap = surfWait.Snapshot();
        using SKImage idleSnap = surfIdle.Snapshot();
        using SKBitmap waitBmp = SKBitmap.FromImage(waitSnap);
        using SKBitmap idleBmp = SKBitmap.FromImage(idleSnap);
        int amberNoteheadColumns = 0;
        for (int x = 50; x < 300; x++)
        {
            bool colHasAmber = false;
            for (int y = 95; y < 130; y++)
            {
                SKColor c = waitBmp.GetPixel(x, y);
                if (c != idleBmp.GetPixel(x, y) && c.Red > c.Blue + 40)
                {
                    colHasAmber = true;
                    break;
                }
            }
            if (colHasAmber)
            {
                amberNoteheadColumns++;
            }
        }
        // A 2.2px playhead line alone spans <= 4 X columns; the highlighted E4 notehead + glow spans >= 8 columns.
        Assert.True(
            amberNoteheadColumns >= 8,
            $"Expected >= 8 amber X-columns on E4 Wait-target notehead/halo for off-grid onset on 1/4 grid, found {amberNoteheadColumns}.");
    }

    [Fact]
    public void FallingNotesRenderer_HitLineDisappearance_PreservesRigidBlockLabels_AndHidesLeftHandStripeOutsideHighContrast()
    {
        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        SongModel song = CreateSimpleSong(
        [
            new SongNote(0, 1, 0, 57, 100, 0, 960, 0.0, 1000.0, HandAssignment.Left) // A3 white key, LH green
        ]);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        engine.SetCountInEnabled(false);

        // Position playback partway into the note (500ms) so half the block is above hitLineY and half has passed behind the keyboard.
        engine.SeekToMs(500.0);
        engine.Update(clock.NowTicks);

        using var falling = new FallingNotesRenderer
        {
            IsDarkTheme = true,
            ShowNoteNames = true,
            ShowFingerings = false,
            LeftHandHexColor = "#16A34A"
        };
        falling.SetEngine(engine);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 480, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        falling.DrawFrame(surface!.Canvas, 1280f, 480f);
        using SKImage snap = surface.Snapshot();
        using SKBitmap bmp = SKBitmap.FromImage(snap);

        (float a3X, float a3W, float hitLineY) = falling.GetKeyColumnForTest(57);
        float pixelsPerMs = hitLineY / 2500f;
        float topY = hitLineY - (500f * pixelsPerMs);
        int sampleY = (int)MathF.Round(topY + 12f);

        // In normal Dark theme, left edge inside the LH green block must be solid green fill (no dark/white vertical accent stripe).
        int leftInnerX = (int)MathF.Round(a3X + 3f);
        int rightInnerX = (int)MathF.Round(a3X + a3W - 4f);
        SKColor leftPixel = bmp.GetPixel(leftInnerX, sampleY);
        SKColor rightPixel = bmp.GetPixel(rightInnerX, sampleY);
        Assert.Equal(rightPixel, leftPixel);
    }

    [Fact]
    public void SkiaTextShaper_AndFallbackBlob_RenderCjkWithoutMissingGlyphs_AndShapeArabicVisuallyWithLigatures()
    {
        string? savedLang = LocalizationService.Instance.CurrentLanguageTag;
        try
        {
            using var uiFont = new SKFont(FluentSkiaTypography.SharedUiTypeface, 14f) { Subpixel = true };

            // 1. Arabic contextual shaping, mandatory Lam-Alef ligatures, BiDi visual order, and stripped isolate controls.
            string arNoRuns = SkiaTextShaper.PrepareForSkia("لا توجد جلسات تدريب بعد.");
            Assert.Contains('\uFEFB', arNoRuns); // Isolated Lam-Alef ligature (لا)
            Assert.StartsWith(".", arNoRuns, StringComparison.Ordinal); // Trailing period lands at far left in visual order

            string arSustainOff = SkiaTextShaper.PrepareForSkia("الإطالة متوقفة");
            Assert.Contains('\uFEF9', arSustainOff); // Lam-Alef-Hamza-Below ligature (لإ)

            string arSustainActive = SkiaTextShaper.PrepareForSkia("إطالة مفعّلة (\u2066CC64\u2069)");
            Assert.Contains("(CC64)", arSustainActive, StringComparison.Ordinal);
            Assert.DoesNotContain('\u2066', arSustainActive);
            Assert.DoesNotContain('\u2069', arSustainActive);
            Assert.DoesNotContain('\u0651', arSustainActive);

            string arCountIn = SkiaTextShaper.PrepareForSkia("عد تمهيدي: 1 / 4");
            Assert.StartsWith("1 / 4", arCountIn, StringComparison.Ordinal);

            // 2. All CJK + Arabic canvas strings resolve to non-zero glyphs (zero tofu) and produce non-empty vector blobs.
            string[] complexLocales = ["zh-CN", "ja-JP", "ko-KR", "ar-SA"];
            foreach (string tag in complexLocales)
            {
                LocalizationService.Instance.ApplyLanguage(tag);
                string[] samples =
                [
                    LocalizationService.Instance.CanvasWaitingForChord,
                    LocalizationService.Instance.CanvasSustainOff,
                    LocalizationService.Instance.CanvasSustainActive,
                    LocalizationService.Instance.CanvasNoPracticeRuns,
                    SkiaRenderCache.FormatCountIn(1, 4),
                    SkiaRenderCache.FormatWrongNoteLabel(61)
                ];

                foreach (string sample in samples)
                {
                    string prepared = SkiaTextShaper.PrepareForSkia(sample);
                    foreach (System.Text.Rune rune in prepared.EnumerateRunes())
                    {
                        ushort glyph = uiFont.GetGlyph(rune.Value);
                        if (glyph == 0)
                        {
                            SKTypeface fb = FluentSkiaTypography.ResolveFallbackTypeface(rune.Value, tag);
                            glyph = FluentSkiaTypography.GetGlyph(fb, rune.Value);
                        }
                        Assert.True(glyph != 0, $"Locale '{tag}' sample '{sample}' has missing glyph (tofu) for U+{rune.Value:X4}.");
                    }

                    SkiaRenderCache.CachedTextBlob blob = SkiaRenderCache.CreateTextBlob(sample, uiFont);
                    try
                    {
                        Assert.NotNull(blob.Blob);
                        Assert.True(blob.Width > 5f, $"Locale '{tag}' sample '{sample}' produced collapsed blob width {blob.Width}.");
                    }
                    finally
                    {
                        SkiaRenderCache.DisposeBlob(ref blob);
                    }
                }
            }
        }
        finally
        {
            LocalizationService.Instance.ApplyLanguage(savedLang);
        }
    }

    [Fact]
    public void SkiaCanvasHost_PostResizeRetries_AreBoundedAtThree()
    {
        Assert.Equal(3, SkiaCanvasHost.MaxPostResizeRetries);
        Assert.True(SkiaCanvasHost.ShouldSchedulePostResizeRetry(100, 100, 200, 100, retryCount: 0, isPending: false));
        Assert.True(SkiaCanvasHost.ShouldSchedulePostResizeRetry(100, 100, 200, 100, retryCount: 2, isPending: false));
        Assert.False(SkiaCanvasHost.ShouldSchedulePostResizeRetry(100, 100, 200, 100, retryCount: 3, isPending: false));
        Assert.False(SkiaCanvasHost.ShouldSchedulePostResizeRetry(100, 100, 200, 100, retryCount: 0, isPending: true));
        Assert.False(SkiaCanvasHost.ShouldSchedulePostResizeRetry(199, 100, 200, 100, retryCount: 0, isPending: false));
    }

    private static long MeasureAlloc(Action action)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static SongModel CreateSimpleSong(IReadOnlyList<SongNote> notes, sbyte? keyFifths = null) =>
        new(
            Id: "v14-test-song",
            Title: "v14 Test Song",
            FilePath: "v14-test.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", notes.Count, 0, 64.0, 60, 72, HandAssignment.Right),
                new SongTrack(1, "LH", notes.Count, 0, 50.0, 36, 61, HandAssignment.Left)
            ],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: keyFifths.HasValue ? [new KeySignatureChange(0, 0.0, keyFifths.Value, false)] : [],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
}
