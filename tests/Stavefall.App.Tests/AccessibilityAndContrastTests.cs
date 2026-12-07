using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using SkiaSharp;
using Stavefall.App.Controls;
using Stavefall.App.Theming;
using Stavefall.Core.Engine;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.Core.Tests;

/// <summary>
/// Verifies R2/R4/R5 accessibility and Skia rendering invariants: custom Skia <see cref="AutomationPeer"/> contracts,
/// WCAG AA 4.5:1 contrast, key-signature cancellation naturals, fingering rendering, chunk eviction, and zero-blob label metrics.
/// </summary>
[Collection("WinMmSerialHardware")]
public sealed partial class AccessibilityAndContrastTests
{
    [Theory]
    [InlineData(0xFF2563EB, 0xFF1F1F1F)] // RH blue on Dark paper
    [InlineData(0xFF16A34A, 0xFFFFFFFF)] // LH green on Light paper
    [InlineData(0xFFFCE100, 0xFFFFFFFF)] // Wait amber on Light paper
    [InlineData(0xFF9D5D00, 0xFF1F1F1F)] // Dark amber on Dark paper
    [InlineData(0xFF6CCB5F, 0xFFFFFFFF)] // Success green on Light paper
    [InlineData(0xFFFF99A4, 0xFFFFFFFF)] // Miss pink on Light paper
    [InlineData(0xFF1E3A8A, 0xFF1F1F1F)] // Dark navy on Dark paper
    [InlineData(0x5F2563EB, 0xFFFFFFFF)] // Translucent inactive RH on Light paper
    [InlineData(0x5F16A34A, 0xFF1F1F1F)] // Translucent inactive LH on Dark paper
    public void EnsureMinimumContrast_MeetsWcagAA_AcrossLightAndDarkSurfaces(uint fgArgb, uint bgArgb)
    {
        var fg = new SKColor(fgArgb);
        var bg = new SKColor(bgArgb);

        SKColor adjusted = ContrastColors.EnsureMinimumContrast(fg, bg, 4.5);
        double ratio = ContrastColors.ContrastRatio(adjusted, bg);

        Assert.True(
            ratio >= 4.5,
            $"Expected >= 4.5:1 contrast for fg=#{fgArgb:X8} on bg=#{bgArgb:X8}, got {ratio:F2} (adjusted=#{((uint)adjusted):X8}).");
    }

    [Fact]
    public void EnsureMinimumContrast_PreservesHighContrastSystemForegrounds()
    {
        foreach (ContrastColors hc in new[] { ContrastColors.NightSky, ContrastColors.Desert })
        {
            var bg = new SKColor(hc.Window);
            foreach (uint roleArgb in new[] { hc.WindowText, hc.Highlight, hc.HotLight })
            {
                var fg = new SKColor(roleArgb);
                SKColor result = ContrastColors.EnsureMinimumContrast(fg, bg, 4.5);
                Assert.Equal(fg, result);
                Assert.True(ContrastColors.ContrastRatio(result, bg) >= 4.5);
            }
        }
    }

    [Theory]
    [InlineData(false, "#FCE100")] // Bright yellow on white Light paper
    [InlineData(true, "#1E3A8A")]  // Dark navy on dark paper
    public void SheetMusicRenderer_TenPxPitchLabels_AdjustLowContrastHandColor_AndAllocateZeroBytes(bool isDark, string lowContrastHex)
    {
        var song = new SongModel(
            Id: "sheet-contrast",
            Title: "Sheet Contrast",
            FilePath: "sheet-contrast.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", 1, 0, 60.0, 60, 60, HandAssignment.Right)],
            Notes: [new SongNote(0, 0, 0, 60, 100, 0, 480, 0.0, 500.0, HandAssignment.Right)],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);
        using var withNames = new SheetMusicRenderer
        {
            IsDarkTheme = isDark,
            ShowNoteNames = true,
            RightHandHexColor = lowContrastHex
        };
        using var withoutNames = new SheetMusicRenderer
        {
            IsDarkTheme = isDark,
            ShowNoteNames = false,
            RightHandHexColor = lowContrastHex
        };
        withNames.NotifyScoreChanged(score);
        withoutNames.NotifyScoreChanged(score);

        using var surfWith = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWithout = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfWith);
        Assert.NotNull(surfWithout);

        withNames.DrawFrame(surfWith!.Canvas, 800f, 320f);
        withoutNames.DrawFrame(surfWithout!.Canvas, 800f, 320f);

        // Steady-state frame with contrast adjustment must allocate 0 managed bytes.
        long before = GC.GetAllocatedBytesForCurrentThread();
        withNames.DrawFrame(surfWith.Canvas, 800f, 320f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        using SKImage imgWith = surfWith.Snapshot();
        using SKImage imgWithout = surfWithout.Snapshot();
        using SKPixmap pixWith = imgWith.PeekPixels();
        using SKPixmap pixWithout = imgWithout.PeekPixels();

        SKColor paperBg = isDark ? new SKColor(0x1F, 0x1F, 0x1F) : new SKColor(0xFF, 0xFF, 0xFF);
        int readableLabelPixels = 0;
        for (int y = 90; y < 220; y++)
        {
            for (int x = 60; x < 240; x++)
            {
                SKColor a = pixWith.GetPixelColor(x, y);
                SKColor b = pixWithout.GetPixelColor(x, y);
                if (a != b && ContrastColors.ContrastRatio(a, paperBg) >= 4.5)
                {
                    readableLabelPixels++;
                }
            }
        }

        Assert.True(readableLabelPixels > 5, $"Expected readable >= 4.5:1 10px pitch label pixels, found {readableLabelPixels}.");
    }

    [Theory]
    [InlineData(2, 0, 2, 0, true)]     // D major (2#) -> C major (0): 2 naturals
    [InlineData(-3, 0, 3, 0, true)]    // Eb major (3b) -> C major (0): 3 naturals
    [InlineData(4, 2, 2, 2, false)]    // E major (4#) -> D major (2#): 2 sharps then 2 naturals
    [InlineData(-3, -1, 2, 1, false)]  // Eb major (3b) -> F major (1b): 1 flat then 2 naturals
    [InlineData(1, -1, 1, 1, true)]    // G major (1#) -> F major (1b): 1 natural then 1 flat
    [InlineData(-2, 3, 2, 3, true)]    // Bb major (2b) -> A major (3#): 2 naturals then 3 sharps
    [InlineData(0, 2, 0, 2, false)]    // C major (0) -> D major (2#): 0 naturals, 2 sharps
    public void SheetMusicRenderer_KeySignatureTransitionPlan_EmitsCancellationNaturals(
        sbyte prevFifths,
        sbyte newFifths,
        int expectedNaturals,
        int expectedAccidentals,
        bool expectedNaturalsFirst)
    {
        SheetMusicRenderer.KeySignatureRenderPlan plan = SheetMusicRenderer.ComputeKeySignaturePlan(prevFifths, newFifths);

        Assert.Equal(expectedNaturals, plan.NaturalCount);
        Assert.Equal(expectedAccidentals, plan.AccidentalCount);
        Assert.Equal(expectedNaturalsFirst, plan.NaturalsFirst);
    }

    [Fact]
    public void SheetMusicRenderer_KeySignatureReductionAndPolaritySwap_RendersCancellationPixels()
    {
        static SongModel BuildModulatingSong(bool withModulation)
        {
            var bars = new List<BarMarker>();
            var notes = new List<SongNote>();
            for (int b = 0; b < 4; b++)
            {
                long startTick = b * 1920L;
                double startMs = b * 2000.0;
                bars.Add(new BarMarker(b + 1, startTick, 1920, startMs, startMs + 2000.0, 4, 4));
                notes.Add(new SongNote(b, 0, 0, 65, 90, startTick + 480, 480, startMs + 500.0, 500.0, HandAssignment.Right));
            }

            KeySignatureChange[] keys = withModulation
                ?
                [
                    new KeySignatureChange(0, 0.0, -3, false),     // Bar 1: Eb major (3b)
                    new KeySignatureChange(1920, 2000.0, -1, false), // Bar 2: F major (1b) -> 1 flat + 2 naturals
                    new KeySignatureChange(3840, 4000.0, 1, false),  // Bar 3: G major (1#) -> 1 natural + 1 sharp
                    new KeySignatureChange(5760, 6000.0, 0, false)   // Bar 4: C major (0) -> 1 natural
                ]
                : [new KeySignatureChange(0, 0.0, -3, false)];

            return new SongModel(
                Id: withModulation ? "key-mod" : "key-static",
                Title: "Key Sig Mod",
                FilePath: "key-mod.mid",
                MidiFormat: 0,
                Ppqn: 480,
                DurationMs: 8000.0,
                TotalTicks: 7680,
                ExcludedDrumNoteCount: 0,
                Tracks: [new SongTrack(0, "RH", 4, 0, 65.0, 65, 65, HandAssignment.Right)],
                Notes: notes,
                TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
                TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
                KeySignatures: keys,
                Bars: bars);
        }

        using var modSheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        using var staticSheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = false };
        modSheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(BuildModulatingSong(true), QuantizationGrid.Sixteenth));
        staticSheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(BuildModulatingSong(false), QuantizationGrid.Sixteenth));

        using var surfMod = SKSurface.Create(new SKImageInfo(1280, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfStatic = SKSurface.Create(new SKImageInfo(1280, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfMod);
        Assert.NotNull(surfStatic);

        modSheet.DrawFrame(surfMod!.Canvas, 1280f, 320f);
        staticSheet.DrawFrame(surfStatic!.Canvas, 1280f, 320f);

        using SKImage imgMod = surfMod.Snapshot();
        using SKImage imgStatic = surfStatic.Snapshot();
        using SKPixmap pixMod = imgMod.PeekPixels();
        using SKPixmap pixStatic = imgStatic.PeekPixels();

        int diffPixels = 0;
        for (int y = 0; y < 320; y++)
        {
            for (int x = 150; x < 1200; x++)
            {
                if (pixMod.GetPixelColor(x, y) != pixStatic.GetPixelColor(x, y))
                {
                    diffPixels++;
                }
            }
        }

        Assert.True(diffPixels > 100, $"Expected cancellation natural and key-change pixels in bars 2..4, found {diffPixels}.");
    }

    [Fact]
    public void SheetMusicRenderer_FingeringsOneThroughFive_RenderAboveTrebleAndBelowBass_WithZeroSteadyAlloc()
    {
        var song = new SongModel(
            Id: "fingering-render",
            Title: "Fingering Render",
            FilePath: "fingering-render.mid",
            MidiFormat: 1,
            Ppqn: 480,
            DurationMs: 2000.0,
            TotalTicks: 1920,
            ExcludedDrumNoteCount: 0,
            Tracks:
            [
                new SongTrack(0, "RH", 2, 0, 69.0, 64, 72, HandAssignment.Right),
                new SongTrack(1, "LH", 2, 0, 48.0, 43, 52, HandAssignment.Left)
            ],
            Notes:
            [
                new SongNote(0, 0, 0, 64, 100, 0, 480, 0.0, 500.0, HandAssignment.Right),    // Treble E4
                new SongNote(1, 0, 0, 72, 100, 480, 480, 500.0, 500.0, HandAssignment.Right), // Treble C5 (stem down)
                new SongNote(2, 1, 0, 43, 100, 0, 480, 0.0, 500.0, HandAssignment.Left),     // Bass G2
                new SongNote(3, 1, 0, 52, 100, 480, 480, 500.0, 500.0, HandAssignment.Left)   // Bass E3
            ],
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)])
        {
            NoteFingerings = new Dictionary<int, byte>
            {
                [0] = 1,
                [1] = 5,
                [2] = 5,
                [3] = 2
            }
        };

        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        using var withFingerings = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        using var withoutFingerings = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        SongModel songWithoutFingerings = song with
        {
            NoteFingerings = null
        };
        withFingerings.NotifyScoreChanged(score);
        withoutFingerings.NotifyScoreChanged(SheetMusicQuantizer.Quantize(songWithoutFingerings, QuantizationGrid.Sixteenth));

        using var surfWith = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var surfWithout = SKSurface.Create(new SKImageInfo(800, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfWith);
        Assert.NotNull(surfWithout);

        withFingerings.DrawFrame(surfWith!.Canvas, 800f, 320f);
        withoutFingerings.DrawFrame(surfWithout!.Canvas, 800f, 320f);

        long before = GC.GetAllocatedBytesForCurrentThread();
        withFingerings.DrawFrame(surfWith.Canvas, 800f, 320f);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);

        using SKImage imgWith = surfWith.Snapshot();
        using SKImage imgWithout = surfWithout.Snapshot();
        using SKPixmap pixWith = imgWith.PeekPixels();
        using SKPixmap pixWithout = imgWithout.PeekPixels();

        // At height 320, s = 9.5: trebleTopY ~ 86.4, bassBottomY ~ 233.6.
        // Verify distinct fingering pixels both above treble staff (y < 84) and below bass staff (y > 236).
        int aboveTrebleDiff = 0;
        int belowBassDiff = 0;
        for (int x = 60; x < 360; x++)
        {
            for (int y = 20; y < 84; y++)
            {
                if (pixWith.GetPixelColor(x, y) != pixWithout.GetPixelColor(x, y))
                {
                    aboveTrebleDiff++;
                }
            }
            for (int y = 236; y < 305; y++)
            {
                if (pixWith.GetPixelColor(x, y) != pixWithout.GetPixelColor(x, y))
                {
                    belowBassDiff++;
                }
            }
        }

        Assert.True(aboveTrebleDiff > 10, $"Expected treble fingering pixels above staff, found {aboveTrebleDiff}.");
        Assert.True(belowBassDiff > 10, $"Expected bass fingering pixels below staff, found {belowBassDiff}.");
    }

    [Fact]
    public void SheetMusicRenderer_MaxRetainedChunksIsCappedAt48_AndEvictsFurthestFromPlayhead()
    {
        Assert.True(SheetMusicRenderer.MaxRetainedChunks <= 48);
        Assert.Equal(48, SheetMusicRenderer.MaxRetainedChunks);

        const int barCount = 160; // 80 chunks (> 48)
        var notes = new List<SongNote>(barCount);
        var bars = new List<BarMarker>(barCount);
        for (int b = 0; b < barCount; b++)
        {
            long startTick = b * 1920L;
            double startMs = b * 2000.0;
            bars.Add(new BarMarker(b + 1, startTick, 1920, startMs, startMs + 2000.0, 4, 4));
            notes.Add(new SongNote(b, 0, 0, 60 + (b % 7), 90, startTick, 480, startMs, 500.0, HandAssignment.Right));
        }

        var song = new SongModel(
            Id: "chunk-evict-48",
            Title: "Chunk Evict 48",
            FilePath: "chunk-evict.mid",
            MidiFormat: 0,
            Ppqn: 480,
            DurationMs: barCount * 2000.0,
            TotalTicks: barCount * 1920L,
            ExcludedDrumNoteCount: 0,
            Tracks: [new SongTrack(0, "RH", barCount, 0, 63.0, 60, 66, HandAssignment.Right)],
            Notes: notes,
            TempoChanges: [new TempoChange(0, 0.0, 500_000, 120.0)],
            TimeSignatures: [new TimeSignatureChange(0, 0.0, 4, 4)],
            KeySignatures: [new KeySignatureChange(0, 0.0, 0, false)],
            Bars: bars);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock);
        engine.LoadSong(song);
        engine.SetMode(PracticeMode.Listen);
        QuantizedScore score = SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth);

        using var sheet = new SheetMusicRenderer { IsDarkTheme = false, ShowNoteNames = true };
        sheet.SetEngine(engine);
        sheet.NotifyScoreChanged(score);

        using var surface = SKSurface.Create(new SKImageInfo(1280, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);

        // Draw at bar 1 -> background workers fill up to MaxRetainedChunks (48).
        sheet.DrawFrame(surface!.Canvas, 1280f, 320f);
        object cache = typeof(SheetMusicRenderer).GetField("_chunkCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sheet)!;
        Type cacheType = cache.GetType();
        FieldInfo activeWorkersField = cacheType.GetField("ActiveWorkers")!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while ((int)activeWorkersField.GetValue(cache)! > 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.InRange(sheet.RecordedChunkCountForTest, 1, 48);

        // Seek near end of score (bar 151 = chunk 75) and step across tail bars.
        for (int b = 140; b < 158; b += 2)
        {
            engine.SeekToMs(b * 2000.0);
            sheet.DrawFrame(surface.Canvas, 1280f, 320f);
        }

        var pics = (SKPicture?[])cacheType.GetField("Pictures")!.GetValue(cache)!;
        var claims = (int[])cacheType.GetField("ClaimStates")!.GetValue(cache)!;
        int resident = (int)cacheType.GetField("ResidentCount")!.GetValue(cache)!;

        Assert.InRange(resident, 1, 48);
        Assert.Equal(resident, sheet.RecordedChunkCountForTest);
        Assert.NotNull(pics[75]); // Playhead chunk is resident
        Assert.Null(pics[0]);     // Furthest chunk (distance 75) was evicted
        for (int i = 0; i < claims.Length; i++)
        {
            Assert.False(claims[i] == 1 && pics[i] is null, $"Leaked claim state at chunk {i}.");
        }
    }

    [Fact]
    public void FallingNotesRenderer_LabelTierWidths_PrecomputesC0ToG9_WithZeroBlobAllocations()
    {
        // C0 (MIDI 12) through G9 (MIDI 127) are precomputed in static lookup tables.
        for (int pitch = 12; pitch <= 127; pitch++)
        {
            float fullW = FallingNotesRenderer.GetPrecomputedPitchWidthForTest(pitch, compact: false);
            float compactW = FallingNotesRenderer.GetPrecomputedPitchWidthForTest(pitch, compact: true);
            Assert.True(fullW > 0f, $"Missing precomputed full width for MIDI {pitch}.");
            Assert.True(compactW > 0f && compactW <= fullW, $"Invalid compact width {compactW} vs full {fullW} for MIDI {pitch}.");
        }

        // Calling Measure with FluentSkiaTypography.SharedUiTypeface at 12px/10px hits cached table with 0 managed bytes.
        using var sharedFull = new SKFont(FluentSkiaTypography.SharedUiTypeface, FallingNotesRenderer.LabelFontSize);
        using var sharedCompact = new SKFont(FluentSkiaTypography.SharedUiTypeface, FallingNotesRenderer.CompactLabelFontSize);
        _ = FallingNotesRenderer.MeasureLabelTiersForTest(sharedFull, sharedCompact);

        long beforeShared = GC.GetAllocatedBytesForCurrentThread();
        FallingNotesRenderer.LabelTierWidths sharedTiers = FallingNotesRenderer.MeasureLabelTiersForTest(sharedFull, sharedCompact);
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeShared);
        Assert.True(sharedTiers.FullNatural > sharedTiers.CompactNatural);
        Assert.True(sharedTiers.CompactNatural > sharedTiers.PitchClassNatural);
        Assert.True(sharedTiers.PitchClassNatural > 0f);

        // Even with fresh custom-size SKFont instances, Measure uses SKFont.MeasureText (no SKTextBlob allocations).
        using var customFull = new SKFont(FluentSkiaTypography.SharedUiTypeface, 14f);
        using var customCompact = new SKFont(FluentSkiaTypography.SharedUiTypeface, 11f);
        FallingNotesRenderer.LabelTierWidths customTiers = FallingNotesRenderer.MeasureLabelTiersForTest(customFull, customCompact);
        Assert.True(customTiers.FullSharp > customTiers.CompactSharp);
        Assert.True(customTiers.FullNatural > sharedTiers.FullNatural);

        string fallingSource = File.ReadAllText(Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Controls", "FallingNotesControl.cs"));
        int tiersIdx = fallingSource.IndexOf("internal readonly record struct LabelTierWidths", StringComparison.Ordinal);
        int tiersEndIdx = fallingSource.IndexOf("private SKColor ResolveKeyFillColor", tiersIdx, StringComparison.Ordinal);
        Assert.True(tiersIdx > 0 && tiersEndIdx > tiersIdx);
        string tiersBlock = string.Join(
            '\n',
            fallingSource[tiersIdx..tiersEndIdx]
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("CreateTextBlob", tiersBlock, StringComparison.Ordinal);
        Assert.DoesNotContain("SKTextBlob", tiersBlock, StringComparison.Ordinal);
        Assert.Contains("MeasureText", tiersBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void SkiaCanvasControls_AndPeers_ExposeValidAutomationPeerContractsAndLiveSummaries()
    {
        Type[] controlTypes =
        [
            typeof(FallingNotesControl),
            typeof(SheetMusicControl),
            typeof(TopTimelineControl),
            typeof(AccuracyChartControl)
        ];
        Type[] peerTypes =
        [
            typeof(FallingNotesAutomationPeer),
            typeof(SheetMusicAutomationPeer),
            typeof(TopTimelineAutomationPeer),
            typeof(AccuracyChartAutomationPeer)
        ];

        for (int i = 0; i < controlTypes.Length; i++)
        {
            MethodInfo? onCreate = controlTypes[i].GetMethod("OnCreateAutomationPeer", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(onCreate);
            Assert.Equal(controlTypes[i], onCreate!.DeclaringType);
            Assert.True(typeof(FrameworkElementAutomationPeer).IsAssignableFrom(peerTypes[i]));
            Assert.NotNull(peerTypes[i].GetConstructor([controlTypes[i]]));
        }

        Assert.True(typeof(IRangeValueProvider).IsAssignableFrom(typeof(TopTimelineAutomationPeer)));

        // Verify live accessible name & help text builders without requiring a WinUI XAML window thread.
        var fallingSnap = new FallingNotesRenderer.FallingNotesAccessibilitySnapshot(
            HasSong: true,
            SongTitle: "Fur Elise",
            Mode: PracticeMode.Wait,
            Hand: PracticeHand.Right,
            CurrentBarNumber: 4,
            IsKeyboardOnly: false,
            IsWaitingForChord: true,
            WaitRemainingPitchCount: 2,
            IsSustainPressed: true,
            IsCountingIn: false,
            CountInBeatIndex: 0,
            CountInTotalBeats: 0,
            TempoPercent: 85);
        string fallingName = FallingNotesAutomationPeer.BuildAccessibleName("Falling notes", fallingSnap);
        string fallingHelp = FallingNotesAutomationPeer.BuildHelpText(null, fallingSnap);
        Assert.Contains("Fur Elise", fallingName, StringComparison.Ordinal);
        Assert.Contains("Wait", fallingName, StringComparison.Ordinal);
        Assert.Contains("Right hand", fallingName, StringComparison.Ordinal);
        Assert.Contains("Bar 4", fallingName, StringComparison.Ordinal);
        Assert.Contains("85% tempo", fallingName, StringComparison.Ordinal);
        Assert.Contains("2 note(s) remaining", fallingHelp, StringComparison.Ordinal);

        var sheetSnap = new SheetMusicRenderer.SheetMusicAccessibilitySnapshot(
            HasScore: true,
            SongTitle: "Prelude in C",
            KeyFifths: 2,
            KeyIsMinor: false,
            TimeNumerator: 3,
            TimeDenominator: 4,
            CurrentBarNumber: 7,
            MeasureCount: 24,
            ActiveHand: PracticeHand.Both,
            Mode: PracticeMode.PlayAlong,
            IsWaitingForChord: false);
        string sheetName = SheetMusicAutomationPeer.BuildAccessibleName("Grand staff", sheetSnap);
        Assert.Contains("Prelude in C", sheetName, StringComparison.Ordinal);
        Assert.Contains("D major (2 sharps)", sheetName, StringComparison.Ordinal);
        Assert.Contains("3/4 time", sheetName, StringComparison.Ordinal);
        Assert.Contains("Bar 7 of 24", sheetName, StringComparison.Ordinal);

        var timelineSnap = new TopTimelineAccessibilitySnapshot(
            HasSong: true,
            SongTitle: "Scale",
            CurrentSongMs: 12_000,
            DurationMs: 65_000,
            TempoPercent: 90,
            CurrentBarNumber: 5,
            TotalBars: 16,
            IsLoopEnabled: true,
            LoopStartBar: 4,
            LoopEndBar: 8);
        string timelineName = TopTimelineAutomationPeer.BuildAccessibleName("Song overview timeline", timelineSnap);
        Assert.Contains("00:12 of 01:05", timelineName, StringComparison.Ordinal);
        Assert.Contains("Bar 5 of 16", timelineName, StringComparison.Ordinal);
        Assert.Contains("Loop bars 4 to 8", timelineName, StringComparison.Ordinal);

        var chartSnap = new AccuracyChartAccessibilitySnapshot(
            SessionCount: 6,
            LatestAccuracyPercent: 94.5,
            AverageAccuracyPercent: 89.2,
            BestAccuracyPercent: 97.0,
            LatestSongTitle: "Minuet in G");
        string chartName = AccuracyChartAutomationPeer.BuildAccessibleName("Accuracy chart", chartSnap);
        Assert.Contains("6 sessions", chartName, StringComparison.Ordinal);
        Assert.Contains("94.5%", chartName, StringComparison.Ordinal);
        Assert.Contains("89.2%", chartName, StringComparison.Ordinal);
        Assert.Contains("97.0%", chartName, StringComparison.Ordinal);
    }

    [Fact]
    public void OwnedXamlViews_UseThemeResources_LiveRegions_AndUniquePlayButtonName()
    {
        string viewsDir = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Views");
        string[] xamlFiles =
        [
            Path.Combine(viewsDir, "LibraryView.xaml"),
            Path.Combine(viewsDir, "PracticeView.xaml"),
            Path.Combine(viewsDir, "CalibrationDialog.xaml"),
            Path.Combine(viewsDir, "ShortcutsHelpOverlay.xaml")
        ];

        foreach (string path in xamlFiles)
        {
            string raw = File.ReadAllText(path);
            MatchCollection hexMatches = HexColorLiteral().Matches(raw);
            Assert.True(
                hexMatches.Count == 0,
                $"Hardcoded hex color literal found in {Path.GetFileName(path)}: {string.Join(", ", hexMatches.Select(m => m.Value))}");
        }

        XDocument libraryDoc = XDocument.Load(Path.Combine(viewsDir, "LibraryView.xaml"));
        XElement infoBar = libraryDoc.Descendants().Single(e => e.Name.LocalName == "InfoBar");
        Assert.Equal("Polite", infoBar.Attribute("AutomationProperties.LiveSetting")?.Value);

        XElement inlinePlayButton = libraryDoc.Descendants()
            .Single(e => e.Name.LocalName == "Button" && e.Attribute("Click")?.Value == "OnInlinePracticeClick");
        string? playName = inlinePlayButton.Attribute("AutomationProperties.Name")?.Value;
        Assert.NotNull(playName);
        Assert.Contains("x:Bind", playName, StringComparison.Ordinal);
        Assert.Contains("Title", playName, StringComparison.Ordinal);
        Assert.NotEqual("Practice song", playName);
    }

    [GeneratedRegex(@"#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})\b")]
    private static partial Regex HexColorLiteral();
}
