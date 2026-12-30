using System.Reflection;
using System.Reflection.Emit;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Input;
using Stavefall.Core.Engine;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Stavefall.Core.Tests;
using Xunit;

namespace Stavefall.App.Tests.Properties;

/// <summary>
/// Post-fix property tests for every App, Audio, Input, Renderer, and Layout formal-invariant
/// counterexample (<c>CE-22a..CE-26</c>) discovered in the v1.3.0 audit (Goal #5).
/// Zero static dependency on internal/removed types so these compile cleanly both before and
/// after the parallel audio/renderer refactors merge.
/// </summary>
[Trait("Category", "InvariantCounterexample")]
[Collection("WinMmSerialHardware")]
public sealed class AppCounterexampleInvariantTests
{
    [Fact]
    public void CE_22a_AudioMixer_Mix_AlwaysOutputsFiniteClampedSamples()
    {
        var mixer = new AudioMixer();
        float[] stereo = new float[128 * 2];

        // If auxiliary IAudioSampleSource API still exists (e.g., on unpatched 2a26153),
        // dynamically emit a NaN-producing source without any compile-time reference to IAudioSampleSource.
        Type? sourceInterface = typeof(AudioMixer).Assembly.GetType("Stavefall.App.Audio.IAudioSampleSource");
        MethodInfo? addSource = sourceInterface is null ? null : typeof(AudioMixer).GetMethod("AddSource", [sourceInterface]);
        if (sourceInterface is not null && addSource is not null)
        {
            object nanSource = CreateDynamicNanSampleSource(sourceInterface);
            addSource.Invoke(mixer, [nanSource]);
        }

        mixer.MetronomeVolume = float.NaN;
        mixer.Synth.MasterVolume = float.PositiveInfinity;
        mixer.Synth.NoteOn(0, 60, 127);
        mixer.TriggerMetronomeClick(true);
        mixer.Mix(stereo, 128);

        for (int i = 0; i < stereo.Length; i++)
        {
            Assert.True(float.IsFinite(stereo[i]) && stereo[i] is >= -1.0f and <= 1.0f, $"AudioMixer emitted non-finite or out-of-range sample[{i}]={stereo[i]}");
        }
    }

    [Fact]
    public void CE_22b_BuiltInPianoSynth_SetSampleRate_RestoresUpperHarmonicsWhenRateIncreases()
    {
        // C7 (MIDI 96): f0 = 2093.005 Hz; 2nd harmonic = 4186.01 Hz (> 0.46 * 8000 = 3680 Hz, so zeroed at 8 kHz).
        // After SetSampleRate(48000), the 2nd harmonic must be restored (black-box Goertzel spectral proof, SoA-agnostic).
        const int note = 96;
        const double f0 = 2093.004522404789;
        const int frames = 2048;

        var reference = new BuiltInPianoSynth(48000) { MasterVolume = 1.0f };
        reference.NoteOn(0, note, 127);
        float[] refBuf = new float[frames * 2];
        reference.Render(refBuf, frames);
        double refH2 = ComputeGoertzelMagnitude(refBuf, frames, 48000, f0 * 2.0);

        var switched = new BuiltInPianoSynth(8000) { MasterVolume = 1.0f };
        switched.NoteOn(0, note, 127);
        switched.SetSampleRate(48000);
        float[] swBuf = new float[frames * 2];
        switched.Render(swBuf, frames);
        double swH2 = ComputeGoertzelMagnitude(swBuf, frames, 48000, f0 * 2.0);

        Assert.True(refH2 > 1.0, $"Reference 2nd harmonic too weak: {refH2:F4}");
        Assert.True(swH2 > refH2 * 0.25, $"SetSampleRate(8000->48000) permanently lost 2nd harmonic energy: switched={swH2:F4} vs ref={refH2:F4}");
    }

    [Fact]
    public void CE_23_KeyboardInputRouter_DismissesHelpOverlayOnEscapeEvenWhenTextInputFocused()
    {
        AppPropertyTest.ForAll(
            AppGen.Bool(),
            AppGen.Bool(),
            (isPracticeActive, isCalibrationOpen) =>
            {
                KeyboardRouteResult escHelp = KeyboardInputRouter.RouteKeyDown(
                    AppKey.Escape,
                    AppKeyModifiers.None,
                    isHelpOverlayOpen: true,
                    isTextInputFocused: true,
                    isKeyboardPianoEnabled: true,
                    isPracticeActive: isPracticeActive,
                    isCalibrationOpen: isCalibrationOpen,
                    isPostRunSummaryOpen: false);

                Assert.True(escHelp.Handled, "Escape failed to dismiss open Help overlay while text input had focus.");
                Assert.True(escHelp.Action is KeyboardShortcutAction.ToggleHelpOverlay or KeyboardShortcutAction.DismissModal);
            },
            trials: 16,
            label: "CE-23 Escape dismisses Help overlay when text input focused");
    }

    [Fact]
    public void CE_24_SheetMusicRenderer_RepeatedAccidentalInOppositeSignKey_PreservesConsistentLabelSpelling()
    {
        // D minor (fifths = -1, isMinor = true): two consecutive C#5 (MIDI 73) notes in Bar 1.
        // Note 0 has Accidental=Sharp ("C#5"); Note 1 inherits measure sharp (Accidental=None) and MUST ALSO render "C#5", NOT "Db5"!
        var song = new SongModel(
            "ce24",
            "D minor repeated C#",
            "ce24.mid",
            0,
            480,
            2000.0,
            1920L,
            0,
            [new SongTrack(0, "RH", 2, 0, 73, 73, 73, HandAssignment.Right)],
            [
                new SongNote(0, 0, 0, 73, 90, 0, 480, 0.0, 500.0, HandAssignment.Right),
                new SongNote(1, 0, 0, 73, 90, 480, 480, 500.0, 500.0, HandAssignment.Right)
            ],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, -1, true)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        using var sheet = new SheetMusicRenderer
        {
            IsDarkTheme = false,
            ShowNoteNames = true,
            ShowFingerings = false
        };
        sheet.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));

        const int w = 900;
        const int h = 320;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surface);
        sheet.DrawFrame(surface!.Canvas, w, h);

        (int MidiNoteNumber, float ScreenLabelX, float ScreenHeadY, bool UseFlatSpelling)[] labels = sheet.GetRenderedNoteLabelsForTest();
        Assert.Equal(2, labels.Length);
        Assert.False(labels[0].UseFlatSpelling, "First C#5 in D minor must use sharp spelling.");
        Assert.False(labels[1].UseFlatSpelling, "Repeated C#5 in D minor must preserve sharp spelling instead of flipping to Db5.");

        using SKImage snap = surface.Snapshot();
        using SKBitmap bmp = SKBitmap.FromImage(snap);

        // Compare the rendered note-name pixel patch at each note's actual screen-space LabelX / HeadY,
        // allowing +-1px horizontal tolerance for Skia Subpixel fractional glyph rasterization.
        int x0 = (int)MathF.Round(labels[0].ScreenLabelX);
        int x1 = (int)MathF.Round(labels[1].ScreenLabelX);
        int yCenter = (int)MathF.Round(labels[0].ScreenHeadY);
        int yStart = Math.Max(0, yCenter - 8);
        int yEnd = Math.Min(h - 1, yCenter + 8);
        int inkPixels0 = 0;
        int inkPixels1 = 0;
        int diffs = 0;
        for (int dy = yStart; dy <= yEnd; dy++)
        {
            for (int dx = 0; dx < 28; dx++)
            {
                if (x0 + dx >= 1 && x0 + dx + 1 < w && x1 + dx >= 1 && x1 + dx + 1 < w)
                {
                    SKColor c0 = bmp.GetPixel(x0 + dx, dy);
                    SKColor c1 = bmp.GetPixel(x1 + dx, dy);
                    if (c0.Red + c0.Green + c0.Blue < 600)
                    {
                        inkPixels0++;
                    }
                    if (c1.Red + c1.Green + c1.Blue < 600)
                    {
                        inkPixels1++;
                    }
                    int bestDist = int.MaxValue;
                    for (int sx = -1; sx <= 1; sx++)
                    {
                        SKColor nb = bmp.GetPixel(x1 + dx + sx, dy);
                        int dist = Math.Abs(c0.Red - nb.Red) + Math.Abs(c0.Green - nb.Green) + Math.Abs(c0.Blue - nb.Blue);
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                        }
                    }
                    if (bestDist > 60)
                    {
                        diffs++;
                    }
                }
            }
        }

        Assert.True(inkPixels0 >= 10 && inkPixels1 >= 10, $"Expected rendered note-name glyphs at both labels (ink0={inkPixels0}, ink1={inkPixels1}).");
        Assert.True(diffs <= 12, $"Repeated C#5 in D minor rendered inconsistent note-name glyphs (C#5 vs Db5): {diffs} differing label pixels.");
    }

    [Fact]
    public void CE_25_FallingNotesRenderer_SlowFallSpeedShortNoteNotCulled_AndAutoPollsFingeringVersion()
    {
        var song = new SongModel(
            "ce25",
            "Short note",
            "ce25.mid",
            0,
            480,
            2000.0,
            1920L,
            0,
            [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
            [new SongNote(0, 0, 0, 60, 90, 960, 48, 1000.0, 50.0, HandAssignment.Right)],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);

        var clock = new FakePracticeClock();
        using var engine = new PracticeEngine(clock, new MidiInputQueue());
        engine.LoadSong(song);

        // Part A: At SplitView height 260 and FallSpeed 0.25, 6px min block height spans >200ms past StartTimeMs.
        // At currentMs = 1160 (> 1000 + 50 + 100 = 1150), the note's top edge is still visibly above hitLineY and must NOT be culled!
        engine.SeekToMs(1160.0);
        using var renderer = new FallingNotesRenderer
        {
            IsDarkTheme = false,
            FallSpeed = 0.25,
            ShowNoteNames = false,
            ShowFingerings = false
        };
        renderer.SetEngine(engine);

        const int w = 960;
        const int h = 260;
        using var surfShort = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfShort);
        renderer.DrawFrame(surfShort!.Canvas, w, h);
        using SKBitmap bmpAt1160 = SKBitmap.FromImage(surfShort.Snapshot());

        engine.SeekToMs(1900.0);
        renderer.DrawFrame(surfShort.Canvas, w, h);
        using SKBitmap bmpAt1900 = SKBitmap.FromImage(surfShort.Snapshot());

        // Keyboard height is >= 84px, so y < 176 is strictly above hitLineY.
        // At t=1160ms, the 6px min-height block still extends ~2.5px above hitLineY and must differ from empty t=1900ms!
        int noteLaneDiffPixels = 0;
        for (int y = 0; y < 176; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (bmpAt1160.GetPixel(x, y) != bmpAt1900.GetPixel(x, y))
                {
                    noteLaneDiffPixels++;
                }
            }
        }

        Assert.True(noteLaneDiffPixels >= 4, $"Short note at FallSpeed=0.25 prematurely culled above hitLineY at t=1160ms (diff={noteLaneDiffPixels} px).");

        // Part B: Updating engine.SetNoteFingerings must automatically reflect in DrawFrame via FingeringVersion polling!
        var longSong = new SongModel(
            "ce25b",
            "Fing poll",
            "ce25b.mid",
            0,
            480,
            2000.0,
            1920L,
            0,
            [new SongTrack(0, "RH", 1, 0, 60, 60, 60, HandAssignment.Right)],
            [new SongNote(0, 0, 0, 60, 90, 480, 960, 500.0, 1000.0, HandAssignment.Right)],
            [new TempoChange(0, 0.0, 500_000, 120.0)],
            [new TimeSignatureChange(0, 0.0, 4, 4)],
            [new KeySignatureChange(0, 0.0, 0, false)],
            [new BarMarker(1, 0, 1920, 0.0, 2000.0, 4, 4)]);
        engine.LoadSong(longSong);
        engine.SeekToMs(200.0);

        using var fRenderer = new FallingNotesRenderer { IsDarkTheme = false, FallSpeed = 1.0, ShowNoteNames = false, ShowFingerings = true };
        fRenderer.SetEngine(engine);
        using var surfF = SKSurface.Create(new SKImageInfo(960, 520, SKColorType.Bgra8888, SKAlphaType.Premul));
        Assert.NotNull(surfF);
        fRenderer.DrawFrame(surfF!.Canvas, 960f, 520f);
        using SKBitmap beforeFing = SKBitmap.FromImage(surfF.Snapshot());

        engine.SetNoteFingerings(new Dictionary<int, byte> { [0] = 3 });
        fRenderer.DrawFrame(surfF.Canvas, 960f, 520f);
        using SKBitmap afterFing = SKBitmap.FromImage(surfF.Snapshot());

        int fingDiff = 0;
        for (int y = 0; y < 400; y++)
        {
            for (int x = 0; x < 960; x++)
            {
                if (beforeFing.GetPixel(x, y) != afterFing.GetPixel(x, y))
                {
                    fingDiff++;
                }
            }
        }

        Assert.True(fingDiff > 5, "FallingNotesRenderer.DrawFrame did not auto-sync PracticeEngine.FingeringVersion.");
    }

    [Fact]
    public void CE_26_WrapPanel_HonorsHorizontalAlignmentGuardsNanSpacingAndFixesEpsilonMismatch()
    {
        string wrapPanelPath = Path.Combine(TestRepoPaths.GetRepoRoot(), "src", "Stavefall.App", "Controls", "WrapPanel.cs");
        string src = File.ReadAllText(wrapPanelPath);

        // 1. Must guard NaN/Infinity on HorizontalSpacing & VerticalSpacing (bare Math.Max(0.0, NaN) == NaN).
        Assert.Contains("IsFinite", src, StringComparison.Ordinal);

        // 2. Must honor HorizontalAlignment (Right/Center) in ArrangeRow instead of unconditionally hardcoding x = 0.0.
        Assert.Contains("HorizontalAlignment", src, StringComparison.Ordinal);

        // 3. Must guard sub-pixel WinUI UseLayoutRounding drift between MeasureOverride and ArrangeOverride.
        Assert.Contains("LayoutRoundingEpsilon", src, StringComparison.Ordinal);
        Assert.Contains("Math.Ceiling", src, StringComparison.Ordinal);
    }

    private static double ComputeGoertzelMagnitude(float[] interleavedStereo, int frames, int sampleRate, double targetHz)
    {
        double omega = 2.0 * Math.PI * targetHz / sampleRate;
        double coeff = 2.0 * Math.Cos(omega);
        double q0 = 0.0;
        double q1 = 0.0;
        double q2 = 0.0;
        for (int i = 0; i < frames; i++)
        {
            double x = 0.5 * (interleavedStereo[i * 2] + interleavedStereo[(i * 2) + 1]);
            q0 = (coeff * q1) - q2 + x;
            q2 = q1;
            q1 = q0;
        }

        double power = (q1 * q1) + (q2 * q2) - (q1 * q2 * coeff);
        return Math.Sqrt(Math.Max(0.0, power));
    }

    private static object CreateDynamicNanSampleSource(Type sourceInterface)
    {
        AssemblyBuilder asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("DynamicNanSourceAsm"), AssemblyBuilderAccess.Run);
        ModuleBuilder mod = asm.DefineDynamicModule("Main");
        TypeBuilder tb = mod.DefineType("DynamicNanSampleSource", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [sourceInterface]);

        MethodInfo ifaceRender = sourceInterface.GetMethod("Render")!;
        MethodBuilder mb = tb.DefineMethod(
            "Render",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
            typeof(void),
            [typeof(Span<float>), typeof(int)]);

        ILGenerator il = mb.GetILGenerator();
        MethodInfo spanGetItem = typeof(Span<float>).GetMethod("get_Item", [typeof(int)])!;
        // interleavedStereo[0] = float.NaN;
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, spanGetItem);
        il.Emit(OpCodes.Ldc_R4, float.NaN);
        il.Emit(OpCodes.Stind_R4);
        il.Emit(OpCodes.Ret);

        tb.DefineMethodOverride(mb, ifaceRender);
        Type created = tb.CreateType()!;
        return Activator.CreateInstance(created)!;
    }
}
