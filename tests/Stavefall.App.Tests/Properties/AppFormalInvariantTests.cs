using System.Collections.Specialized;
using SkiaSharp;
using Stavefall.App.Audio;
using Stavefall.App.Controls;
using Stavefall.App.Platform;
using Stavefall.App.Theming;
using Stavefall.App.ViewModels;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;
using Xunit;

namespace Stavefall.App.Tests.Properties;

/// <summary>
/// Machine-checked exhaustive finite-domain proofs and randomized invariant verifications
/// for provable App, Audio, Renderer, and UI invariants (Goal #5: PROOF-4, 7, 11, 12, 19).
/// </summary>
public sealed class AppFormalInvariantTests
{
    [Fact]
    public void PROOF_04_ContrastColors_EnsureMinimumContrast_UniversalWcagAAOver46656ColorPairs()
    {
        byte[] channelGrid = [0, 51, 102, 153, 204, 255];
        double minRatio = double.MaxValue;
        int checkedPairs = 0;

        foreach (byte fr in channelGrid)
        {
            foreach (byte fg in channelGrid)
            {
                foreach (byte fb in channelGrid)
                {
                    foreach (byte br in channelGrid)
                    {
                        foreach (byte bg in channelGrid)
                        {
                            foreach (byte bb in channelGrid)
                            {
                                var fgColor = new SKColor(fr, fg, fb, 180);
                                var bgColor = new SKColor(br, bg, bb, 255);
                                SKColor adjusted = ContrastColors.EnsureMinimumContrast(fgColor, bgColor, 4.5);
                                double ratio = ContrastColors.ContrastRatio(adjusted, bgColor);

                                Assert.True(ratio >= 4.5 - 1e-9, $"WCAG AA violated: fg={fgColor}, bg={bgColor}, adjusted={adjusted}, ratio={ratio:F4}");
                                Assert.True(adjusted.Alpha >= fgColor.Alpha, $"Alpha unexpectedly dropped below input: {adjusted.Alpha} < {fgColor.Alpha}");
                                if (ratio < minRatio)
                                {
                                    minRatio = ratio;
                                }

                                checkedPairs++;
                            }
                        }
                    }
                }
            }
        }

        Assert.Equal(46_656, checkedPairs);
        Assert.True(minRatio >= 4.5 - 1e-9);
    }

    [Fact]
    public void PROOF_07_BuiltInPianoSynth_BoundedVoicesFiniteClampedOutputAndFiniteTerminationAcrossAllNotesAndRates()
    {
        int[] sampleRates = [8000, 22050, 44100, 48000, 96000, 192000];
        float[] buffer = new float[512 * 2];

        foreach (int sampleRate in sampleRates)
        {
            var synth = new BuiltInPianoSynth(sampleRate) { MasterVolume = 1.5f };

            for (int midiNote = 0; midiNote < 128; midiNote++)
            {
                synth.NoteOn(midiNote & 0x0F, midiNote, 127);
                Assert.InRange(synth.ActiveVoiceCount, 1, BuiltInPianoSynth.MaxVoices);
            }

            // Warm-up then measure zero steady-state allocations and finite [-1, 1] output.
            synth.Render(buffer, 512);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            synth.Render(buffer, 512);
            Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

            for (int i = 0; i < buffer.Length; i++)
            {
                Assert.True(float.IsFinite(buffer[i]) && buffer[i] is >= -1.0f and <= 1.0f, $"Out-of-bounds sample {buffer[i]} at sr={sampleRate}");
            }

            synth.SendAllNotesOff();
            int chunks = (sampleRate / 512) + 4;
            for (int c = 0; c < chunks; c++)
            {
                synth.Render(buffer, 512);
            }

            Assert.Equal(0, synth.ActiveVoiceCount);
        }
    }

    [Fact]
    public void PROOF_11_BatchObservableCollection_SyncTo_ExactSequenceEquivalenceAndZeroEventNoOp()
    {
        var collection = new BatchObservableCollection<int>();
        int changeEvents = 0;
        ((INotifyCollectionChanged)collection).CollectionChanged += (_, _) => changeEvents++;

        var rng = new AppDeterministicRng(0x57A0EFA3);
        for (int t = 0; t < 500; t++)
        {
            int len = rng.NextInt(0, 24);
            var target = new List<int>(len);
            for (int i = 0; i < len; i++)
            {
                int v = rng.NextInt(0, 18);
                if (!target.Contains(v))
                {
                    target.Add(v);
                }
            }

            collection.SyncTo(target);
            Assert.Equal(target.Count, collection.Count);
            Assert.True(collection.SequenceEqual(target));

            // Idempotent re-sync must emit 0 CollectionChanged events!
            int before = changeEvents;
            collection.SyncTo(target);
            Assert.Equal(before, changeEvents);
        }
    }

    [Fact]
    public async Task PROOF_12_UiDialogGate_MutualExclusionAndExceptionSafeRelease()
    {
        var gate = new UiDialogGate();
        int maxConcurrent = 0;
        int current = 0;

        for (int round = 0; round < 20; round++)
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool shouldThrow = (round % 3) == 0;

            Task<int?> ownerTask = gate.RunExclusiveAsync(async () =>
            {
                int c = Interlocked.Increment(ref current);
                maxConcurrent = Math.Max(maxConcurrent, c);
                started.TrySetResult(true);
                await release.Task;
                Interlocked.Decrement(ref current);
                if (shouldThrow)
                {
                    throw new InvalidOperationException("dialog fault");
                }

                return 42;
            });

            await started.Task;
            Assert.True(gate.IsDialogOpen);

            // 8 concurrent contenders must all return null immediately.
            Task<int?>[] contenders = Enumerable.Range(0, 8)
                .Select(_ => gate.RunExclusiveAsync(() => Task.FromResult(99)))
                .ToArray();
            int?[] contenderResults = await Task.WhenAll(contenders);
            Assert.All(contenderResults, static r => Assert.Null(r));

            release.TrySetResult(true);
            if (shouldThrow)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => ownerTask);
            }
            else
            {
                Assert.Equal(42, await ownerTask);
            }

            Assert.False(gate.IsDialogOpen);
        }

        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public void PROOF_19_SheetMusicRenderer_CursorAndCameraDocX_C0ContinuousAndMonotonic()
    {
        AppPropertyTest.ForAll(
            AppGen.Int(2, 8),
            AppGen.Int(2, 6),
            (barCount, notesPerBar) =>
            {
                var notes = new List<SongNote>(barCount * notesPerBar);
                var bars = new BarMarker[barCount];
                int idx = 0;
                for (int b = 0; b < barCount; b++)
                {
                    long barStart = b * 1920L;
                    bars[b] = new BarMarker(b + 1, barStart, 1920L, b * 2000.0, (b + 1) * 2000.0, 4, 4);
                    long step = 1920L / notesPerBar;
                    for (int k = 0; k < notesPerBar; k++)
                    {
                        long tick = barStart + (k * step);
                        double ms = tick * 2000.0 / 1920.0;
                        notes.Add(new SongNote(idx++, 0, 0, 60 + ((b + k) % 12), 85, tick, step, ms, step * 2000.0 / 1920.0, HandAssignment.Right));
                    }
                }

                var song = new SongModel(
                    "proof19",
                    "Proof 19",
                    "p19.mid",
                    0,
                    480,
                    barCount * 2000.0,
                    barCount * 1920L,
                    0,
                    [new SongTrack(0, "RH", notes.Count, 0, 65, 60, 72, HandAssignment.Right)],
                    [.. notes],
                    [new TempoChange(0, 0.0, 500_000, 120.0)],
                    [new TimeSignatureChange(0, 0.0, 4, 4)],
                    [new KeySignatureChange(0, 0.0, 0, false)],
                    bars);

                using var renderer = new SheetMusicRenderer { ShowNoteNames = true };
                renderer.NotifyScoreChanged(SheetMusicQuantizer.Quantize(song, QuantizationGrid.Sixteenth));
                using var surface = SKSurface.Create(new SKImageInfo(900, 320, SKColorType.Bgra8888, SKAlphaType.Premul));
                Assert.NotNull(surface);
                renderer.DrawFrame(surface!.Canvas, 900f, 320f);

                float prevCursor = float.NegativeInfinity;
                float prevCamera = float.NegativeInfinity;
                for (int b = 1; b < barCount; b++)
                {
                    double boundaryMs = b * 2000.0;
                    (float cBefore, float camBefore) = renderer.GetCursorAndCameraDocXForTest(boundaryMs - 0.5);
                    (float cAt, float camAt) = renderer.GetCursorAndCameraDocXForTest(boundaryMs);
                    (float cAfter, float camAfter) = renderer.GetCursorAndCameraDocXForTest(boundaryMs + 0.5);

                    Assert.True(MathF.Abs(cAt - cBefore) < 2.0f, $"Cursor jump across bar {b}: {cBefore} -> {cAt}");
                    Assert.True(MathF.Abs(cAfter - cAt) < 2.0f, $"Cursor jump after bar {b}: {cAt} -> {cAfter}");
                    Assert.True(MathF.Abs(camAt - camBefore) < 2.0f, $"Camera jump across bar {b}: {camBefore} -> {camAt}");
                    Assert.True(cBefore >= prevCursor - 1e-3f && cAt >= cBefore - 1e-3f && cAfter >= cAt - 1e-3f);
                    Assert.True(camBefore >= prevCamera - 1e-3f && camAt >= camBefore - 1e-3f && camAfter >= camAt - 1e-3f);

                    prevCursor = cAfter;
                    prevCamera = camAfter;
                }
            },
            trials: 25,
            label: "PROOF-19 SheetMusicRenderer C0 continuity");
    }
}
